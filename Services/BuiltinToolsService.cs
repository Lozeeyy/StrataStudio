using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using StrataStudio.Models;

namespace StrataStudio.Services;

public sealed class BuiltinToolsService : IDisposable
{
    private const int MaxShellOutputChars = 6000;
    private const int MaxSearchOutputChars = 3800;

    private static readonly Regex AnsiRegex = new(@"\x1b\[[0-9;?]*[ -/]*[@-~]", RegexOptions.Compiled);
    private static readonly Regex HtmlTagRegex = new(@"<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex ClixmlTagRegex = new(@"<S\s+S=""([^""]+)"">([\s\S]*?)</S>", RegexOptions.Compiled);
    private static readonly Lazy<Dictionary<string, string>?> VsDevEnvCache =
        new(LoadVsDevEnvironment, LazyThreadSafetyMode.ExecutionAndPublication);

    private sealed class BackgroundTaskEntry
    {
        public required string TaskId { get; init; }
        public required int Pid { get; init; }
        public required int Port { get; init; }
        public required string Command { get; init; }
        public required string Cwd { get; init; }
        public required Process Proc { get; init; }
        public required CancellationTokenSource Cts { get; init; }
        public StringBuilder Output { get; } = new();
        public object OutputLock { get; } = new();
    }

    private readonly StorageService _storage;
    private readonly ConcurrentDictionary<int, Process> _activeProcs = new();
    private readonly ConcurrentDictionary<string, (Process Proc, CancellationTokenSource Cts)> _runningTasks = new();
    private readonly ConcurrentDictionary<string, BackgroundTaskEntry> _backgroundTasks = new();
    private readonly SocketsHttpHandler _httpHandler;
    private readonly HttpClient _http;
    private int _taskSeq;

    public event Action<object>? OnTaskEvent;

    public BuiltinToolsService(StorageService storage)
    {
        _storage = storage;
        _httpHandler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };
        _http = new HttpClient(_httpHandler)
        {
            Timeout = TimeSpan.FromSeconds(10)
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("StrataStudio/1.0 (LocalDevAssistant)");
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        _ = Task.Run(CleanupStaleTempProfiles);
    }

    public bool IsBuiltInServer(string? serverName) =>
        string.Equals(serverName, "shell", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(serverName, "web", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(serverName, "code", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(serverName, "browser", StringComparison.OrdinalIgnoreCase);

    public bool CancelTask(string taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId) || !_runningTasks.TryGetValue(taskId, out var entry))
        {
            return false;
        }
        try { entry.Cts.Cancel(); } catch { }
        try { entry.Proc.Kill(entireProcessTree: true); } catch { }
        return true;
    }

    private void EmitTaskEvent(object payload)
    {
        try { OnTaskEvent?.Invoke(payload); } catch { }
    }

    public List<McpServerStatus> GetStatuses(HashSet<string> disabled)
    {
        var list = new List<McpServerStatus>();

        var shellDisabled = disabled.Contains("shell");
        var shellSchema = JsonDocument.Parse("""
        {
          "type": "object",
          "properties": {
            "command": { "type": "string", "description": "Shell command to execute." },
            "cwd": { "type": "string", "description": "Working directory (defaults to active workspace)." },
            "shell": { "type": "string", "enum": ["powershell", "cmd"], "description": "Optional shell (default: powershell). PowerShell already has VS BuildTools (cl, cmake, msbuild, ninja) pre-loaded." },
            "timeout_sec": { "type": "integer", "description": "Timeout in seconds for foreground commands (default 60, max 120)." },
            "background": { "type": "boolean", "description": "Set true to launch a persistent background dev server or daemon that stays alive across turns (tracked in Strata Studio's Tasks panel with live logs and auto-cleanup on app exit)." },
            "ready_port": { "type": "integer", "description": "Optional localhost TCP port to wait for when background=true (e.g. 8462). Automatically stops any previous managed server on the same port and waits until the port accepts connections." }
          },
          "required": ["command"]
        }
        """).RootElement.Clone();

        var stopBgSchema = JsonDocument.Parse("""
        {
          "type": "object",
          "properties": {
            "task_id": { "type": "string", "description": "Managed background task ID to stop (e.g. bg-3)." },
            "port": { "type": "integer", "description": "Stop the managed background server listening on this port." },
            "all": { "type": "boolean", "description": "Set true to stop all running managed background servers." }
          }
        }
        """).RootElement.Clone();

        list.Add(new McpServerStatus
        {
            Name = "shell",
            Enabled = !shellDisabled,
            State = shellDisabled ? "disabled" : "ready",
            ToolCount = shellDisabled ? 0 : 2,
            Tools = shellDisabled
                ? []
                :
                [
                    new McpToolInfo
                    {
                        QualifiedName = "shell__run_command",
                        ServerName = "shell",
                        ToolName = "run_command",
                        Description = "Run a Windows PowerShell command (VS BuildTools — cl, cmake, msbuild, ninja — is pre-loaded on PATH; use ';' not '&&', or set shell='cmd'). Set background=true (with optional ready_port) for persistent dev servers that must stay running across turns.",
                        InputSchema = shellSchema
                    },
                    new McpToolInfo
                    {
                        QualifiedName = "shell__stop_background",
                        ServerName = "shell",
                        ToolName = "stop_background",
                        Description = "List or stop managed background servers started via shell__run_command with background=true (filter by task_id, port, or all=true).",
                        InputSchema = stopBgSchema
                    }
                ]
        });

        var webDisabled = disabled.Contains("web");
        var webSchema = JsonDocument.Parse("""
        {
          "type": "object",
          "properties": {
            "query": { "type": "string", "description": "Search query keywords." },
            "scope": { "type": "string", "enum": ["general", "code", "wiki"], "description": "Search focus (default: general)." },
            "max_results": { "type": "integer", "description": "Max results (default 6, max 10)." }
          },
          "required": ["query"]
        }
        """).RootElement.Clone();

        list.Add(new McpServerStatus
        {
            Name = "web",
            Enabled = !webDisabled,
            State = webDisabled ? "disabled" : "ready",
            ToolCount = webDisabled ? 0 : 1,
            Tools = webDisabled
                ? []
                :
                [
                    new McpToolInfo
                    {
                        QualifiedName = "web__search",
                        ServerName = "web",
                        ToolName = "search",
                        Description = "Search public web/docs/code APIs (DuckDuckGo IA, Wikipedia, StackOverflow, GitHub, Hacker News) for verified URLs and concise snippets before calling fetch__fetch.",
                        InputSchema = webSchema
                    }
                ]
        });

        var codeDisabled = disabled.Contains("code");
        var codeSchema = JsonDocument.Parse("""
        {
          "type": "object",
          "properties": {
            "pattern": { "type": "string", "description": "Regex or literal text to search for." },
            "path": { "type": "string", "description": "Optional directory or file path (defaults to active workspace)." },
            "glob": { "type": "string", "description": "Optional filename filter e.g. *.cs or *.cpp,*.h." },
            "case_sensitive": { "type": "boolean", "description": "Case-sensitive match (default: false)." },
            "max_results": { "type": "integer", "description": "Max matching lines to return (default 30, max 60)." }
          },
          "required": ["pattern"]
        }
        """).RootElement.Clone();

        list.Add(new McpServerStatus
        {
            Name = "code",
            Enabled = !codeDisabled,
            State = codeDisabled ? "disabled" : "ready",
            ToolCount = codeDisabled ? 0 : 1,
            Tools = codeDisabled
                ? []
                :
                [
                    new McpToolInfo
                    {
                        QualifiedName = "code__search",
                        ServerName = "code",
                        ToolName = "search",
                        Description = "Fast regex/literal code search across workspace files (like ripgrep). Skips .git/node_modules/bin/obj/binaries and returns compact path:line:match results.",
                        InputSchema = codeSchema
                    }
                ]
        });

        var browserDisabled = disabled.Contains("browser");
        var browserSchema = JsonDocument.Parse("""
        {
          "type": "object",
          "properties": {
            "url": { "type": "string", "description": "URL (e.g. http://127.0.0.1:8420/) OR a local .html file / folder path (e.g. C:\\path\\to\\index.html) — local paths are served automatically via a temporary no-cache HTTP server with no external server needed." },
            "wait_ms": { "type": "integer", "description": "Wait duration in ms after page load before sampling DOM/Canvas (default 1800, range 300-8000)." },
            "click_selectors": {
              "type": "array",
              "items": { "type": "string" },
              "description": "Optional CSS selectors to click sequentially (up to 5) using realistic pointer+click events to verify interactive controls."
            },
            "eval_js": {
              "type": "string",
              "description": "Optional JS expression (may return a value or Promise) evaluated after load and click_selectors to inspect app state without spawning custom browser scripts."
            }
          },
          "required": ["url"]
        }
        """).RootElement.Clone();

        list.Add(new McpServerStatus
        {
            Name = "browser",
            Enabled = !browserDisabled,
            State = browserDisabled ? "disabled" : "ready",
            ToolCount = browserDisabled ? 0 : 1,
            Tools = browserDisabled
                ? []
                :
                [
                    new McpToolInfo
                    {
                        QualifiedName = "browser__check_page",
                        ServerName = "browser",
                        ToolName = "check_page",
                        Description = "Open a local or web URL in headless Microsoft Edge (with HTTP cache disabled, emoji-safe JSON, and GPU-free mode) and verify runtime health: captures JS console errors, uncaught exceptions, HTTP 4xx/5xx failures, DOM summary, and Canvas rendering/animation. Optional click_selectors fires pointer+click events; optional eval_js inspects live state.",
                        InputSchema = browserSchema
                    }
                ]
        });

        return list;
    }

    public Task<McpCallResult> CallToolAsync(string serverName, string toolName, JsonElement arguments, string? defaultCwd, CancellationToken ct)
    {
        if (string.Equals(serverName, "shell", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(toolName, "run_command", StringComparison.OrdinalIgnoreCase))
        {
            return RunShellCommandAsync(arguments, defaultCwd, ct);
        }

        if (string.Equals(serverName, "shell", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(toolName, "stop_background", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(StopBackgroundShell(arguments));
        }

        if (string.Equals(serverName, "web", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(toolName, "search", StringComparison.OrdinalIgnoreCase))
        {
            return RunWebSearchAsync(arguments, ct);
        }

        if (string.Equals(serverName, "code", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(toolName, "search", StringComparison.OrdinalIgnoreCase))
        {
            return Task.Run(() => RunCodeSearch(arguments, defaultCwd, ct), ct);
        }

        if (string.Equals(serverName, "browser", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(toolName, "check_page", StringComparison.OrdinalIgnoreCase))
        {
            return RunBrowserCheckPageAsync(arguments, ct);
        }

        return Task.FromResult(new McpCallResult
        {
            Content = $"Unknown built-in tool: {serverName}__{toolName}",
            IsError = true,
            DurationMs = 0
        });
    }

    private async Task<McpCallResult> RunShellCommandAsync(JsonElement arguments, string? defaultCwd, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var command = GetStringArg(arguments, "command");
        if (string.IsNullOrWhiteSpace(command))
        {
            return new McpCallResult { Content = "Missing required 'command' parameter.", IsError = true, DurationMs = 0 };
        }

        var requestedCwd = GetStringArg(arguments, "cwd");
        var cwd = ResolveWorkingDirectory(requestedCwd, defaultCwd);
        var timeoutSec = Math.Clamp(GetIntArg(arguments, "timeout_sec", 60), 5, 120);
        var isBackground = GetBoolArg(arguments, "background", false);
        var readyPort = Math.Clamp(GetIntArg(arguments, "ready_port", 0), 0, 65535);
        var shellMode = GetStringArg(arguments, "shell").Trim().ToLowerInvariant();
        var useCmd = shellMode == "cmd";

        var psi = new ProcessStartInfo
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        if (useCmd)
        {
            var singleLine = command.Replace("\r\n", " & ").Replace('\n', '&');
            psi.FileName = "cmd.exe";
            psi.Arguments = $"/d /c \"{singleLine}\"";
        }
        else
        {
            var wrapped = "$ProgressPreference = 'SilentlyContinue'; $OutputEncoding = [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false); " + command;
            var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(wrapped));
            psi.FileName = "powershell.exe";
            psi.Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}";
        }

        ApplyToolchainPath(psi);

        if (isBackground)
        {
            return await StartBackgroundShellAsync(psi, command, cwd, readyPort, sw, ct);
        }

        var proc = new Process { StartInfo = psi };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var taskId = $"shell-{Interlocked.Increment(ref _taskSeq)}";
        using var userCancelCts = new CancellationTokenSource();
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSec));
        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct, userCancelCts.Token, timeoutCts.Token);

        var startedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var timedOut = false;
        var cancelledByUser = false;
        var exitCode = -1;

        try
        {
            if (!proc.Start())
            {
                return new McpCallResult { Content = "Failed to start shell process.", IsError = true, DurationMs = sw.ElapsedMilliseconds };
            }

            _activeProcs[proc.Id] = proc;
            _runningTasks[taskId] = (proc, userCancelCts);

            EmitTaskEvent(new
            {
                kind = "started",
                taskId,
                tool = "shell__run_command",
                title = Truncate(command.Trim().Replace("\r\n", " ").Replace('\n', ' '), 90),
                command,
                cwd,
                startedAt = startedAtMs
            });

            var outTask = ReadStreamBoundedAsync(proc.StandardOutput, stdout, 32000, chunk =>
            {
                if (!string.IsNullOrEmpty(chunk))
                {
                    EmitTaskEvent(new { kind = "output", taskId, stream = "stdout", chunk });
                }
            });
            var errTask = ReadStreamBoundedAsync(proc.StandardError, stderr, 32000, chunk =>
            {
                if (!string.IsNullOrEmpty(chunk))
                {
                    EmitTaskEvent(new { kind = "output", taskId, stream = "stderr", chunk });
                }
            });

            try
            {
                await proc.WaitForExitAsync(waitCts.Token);
            }
            catch (OperationCanceledException)
            {
                cancelledByUser = userCancelCts.IsCancellationRequested;
                timedOut = !ct.IsCancellationRequested && !cancelledByUser && timeoutCts.IsCancellationRequested;
                try { proc.Kill(entireProcessTree: true); } catch { }
            }

            try { await Task.WhenAll(outTask, errTask).WaitAsync(TimeSpan.FromSeconds(2)); } catch { }

            sw.Stop();
            exitCode = (timedOut || cancelledByUser) ? -1 : proc.ExitCode;
            var header = cancelledByUser
                ? $"Exit code: CANCELLED by user ({sw.ElapsedMilliseconds}ms) | CWD: {cwd}"
                : timedOut
                    ? $"Exit code: TIMEOUT after {timeoutSec}s ({sw.ElapsedMilliseconds}ms) | CWD: {cwd}"
                    : $"Exit code: {exitCode} ({sw.ElapsedMilliseconds}ms) | CWD: {cwd}";

            var outText = CleanShellText(stdout.ToString());
            var errText = CleanShellText(stderr.ToString());
            var body = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(outText)) body.Append(outText.TrimEnd());
            if (!string.IsNullOrWhiteSpace(errText))
            {
                if (body.Length > 0) body.AppendLine().AppendLine("--- STDERR ---");
                body.Append(errText.TrimEnd());
            }

            var combined = body.ToString();
            if (combined.Length > MaxShellOutputChars)
            {
                var omitted = combined.Length - (2200 + 3600);
                combined = string.Concat(
                    combined.AsSpan(0, 2200),
                    $"\n... [{omitted} chars omitted] ...\n",
                    combined.AsSpan(combined.Length - 3600));
            }

            var full = string.IsNullOrWhiteSpace(combined) ? header : $"{header}\n{combined}";
            var isErr = timedOut || cancelledByUser || exitCode != 0;

            EmitTaskEvent(new
            {
                kind = "finished",
                taskId,
                exitCode,
                timedOut,
                cancelled = cancelledByUser,
                isError = isErr,
                durationMs = sw.ElapsedMilliseconds
            });

            return new McpCallResult
            {
                Content = full,
                IsError = isErr,
                DurationMs = sw.ElapsedMilliseconds
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            EmitTaskEvent(new
            {
                kind = "finished",
                taskId,
                exitCode = -1,
                timedOut = false,
                cancelled = cancelledByUser,
                isError = true,
                durationMs = sw.ElapsedMilliseconds
            });
            return new McpCallResult { Content = $"Shell execution error: {ex.Message}", IsError = true, DurationMs = sw.ElapsedMilliseconds };
        }
        finally
        {
            _runningTasks.TryRemove(taskId, out _);
            try { _activeProcs.TryRemove(proc.Id, out _); } catch { }
            proc.Dispose();
        }
    }

    private async Task<McpCallResult> StartBackgroundShellAsync(
        ProcessStartInfo psi,
        string command,
        string cwd,
        int readyPort,
        Stopwatch sw,
        CancellationToken ct)
    {
        if (readyPort > 0)
        {
            foreach (var old in _backgroundTasks.Values.Where(b => b.Port == readyPort).ToList())
            {
                KillBackgroundEntry(old);
            }
            await Task.Delay(250, ct);
        }

        var taskId = $"bg-{Interlocked.Increment(ref _taskSeq)}";
        var proc = new Process { StartInfo = psi };
        var cts = new CancellationTokenSource();
        var startedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        try
        {
            if (!proc.Start())
            {
                proc.Dispose();
                cts.Dispose();
                return new McpCallResult { Content = "Failed to start background process.", IsError = true, DurationMs = sw.ElapsedMilliseconds };
            }

            var entry = new BackgroundTaskEntry
            {
                TaskId = taskId,
                Pid = proc.Id,
                Port = readyPort,
                Command = command,
                Cwd = cwd,
                Proc = proc,
                Cts = cts
            };

            _activeProcs[proc.Id] = proc;
            _runningTasks[taskId] = (proc, cts);
            _backgroundTasks[taskId] = entry;

            EmitTaskEvent(new
            {
                kind = "started",
                taskId,
                tool = "shell__run_command (background)",
                title = Truncate(command.Trim().Replace("\r\n", " ").Replace('\n', ' '), 90),
                command,
                cwd,
                startedAt = startedAtMs
            });

            void AppendBgChunk(string chunk, string stream)
            {
                if (string.IsNullOrEmpty(chunk)) return;
                lock (entry.OutputLock)
                {
                    if (entry.Output.Length > 14000)
                    {
                        var tail = entry.Output.ToString(entry.Output.Length - 7000, 7000);
                        entry.Output.Clear();
                        entry.Output.Append(tail);
                    }
                    entry.Output.Append(chunk);
                }
                EmitTaskEvent(new { kind = "output", taskId, stream, chunk });
            }

            var outTask = ReadStreamBoundedAsync(proc.StandardOutput, new StringBuilder(), 4096, c => AppendBgChunk(c, "stdout"));
            var errTask = ReadStreamBoundedAsync(proc.StandardError, new StringBuilder(), 4096, c => AppendBgChunk(c, "stderr"));

            _ = Task.Run(async () =>
            {
                var bgSw = Stopwatch.StartNew();
                try { await proc.WaitForExitAsync(CancellationToken.None); } catch { }
                try { await Task.WhenAll(outTask, errTask).WaitAsync(TimeSpan.FromSeconds(1)); } catch { }
                bgSw.Stop();
                var code = -1;
                try { code = proc.ExitCode; } catch { }
                _backgroundTasks.TryRemove(taskId, out _);
                _runningTasks.TryRemove(taskId, out _);
                try { _activeProcs.TryRemove(entry.Pid, out _); } catch { }
                EmitTaskEvent(new
                {
                    kind = "finished",
                    taskId,
                    exitCode = code,
                    timedOut = false,
                    cancelled = cts.IsCancellationRequested,
                    isError = code != 0 && !cts.IsCancellationRequested,
                    durationMs = bgSw.ElapsedMilliseconds
                });
                try { proc.Dispose(); } catch { }
                try { cts.Dispose(); } catch { }
            });

            bool portReady = false;
            if (readyPort > 0)
            {
                var deadline = DateTime.UtcNow.AddSeconds(8);
                while (DateTime.UtcNow < deadline && !proc.HasExited && !ct.IsCancellationRequested)
                {
                    if (await IsLocalPortOpenAsync(readyPort))
                    {
                        portReady = true;
                        break;
                    }
                    await Task.Delay(150, ct);
                }
            }
            else
            {
                await Task.Delay(1200, ct);
            }

            sw.Stop();
            string startupOut;
            lock (entry.OutputLock) startupOut = entry.Output.ToString().Trim();
            if (startupOut.Length > 2500) startupOut = startupOut[^2500..];

            if (proc.HasExited)
            {
                var exitCode = -1;
                try { exitCode = proc.ExitCode; } catch { }
                return new McpCallResult
                {
                    Content = $"Background process exited prematurely (exit code {exitCode}) | task_id={taskId}\n{startupOut}".TrimEnd(),
                    IsError = true,
                    DurationMs = sw.ElapsedMilliseconds
                };
            }

            var sb = new StringBuilder();
            sb.Append($"Background process started | task_id={taskId} | PID={entry.Pid}");
            if (readyPort > 0)
            {
                sb.Append(portReady
                    ? $" | port {readyPort} READY -> http://127.0.0.1:{readyPort}/"
                    : $" | port {readyPort} not yet open after 8s (process still running; check logs/Tasks tab)");
            }
            sb.AppendLine();
            sb.AppendLine($"Stop cleanly later via shell__stop_background (task_id=\"{taskId}\"{(readyPort > 0 ? $" or port={readyPort}" : "")}). Stays alive across turns until stopped.");
            if (!string.IsNullOrWhiteSpace(startupOut))
            {
                sb.AppendLine("Startup output:");
                sb.AppendLine(startupOut);
            }
            return new McpCallResult
            {
                Content = sb.ToString().TrimEnd(),
                IsError = false,
                DurationMs = sw.ElapsedMilliseconds
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new McpCallResult
            {
                Content = $"Background launch failed: {ex.Message}",
                IsError = true,
                DurationMs = sw.ElapsedMilliseconds
            };
        }
    }

    private McpCallResult StopBackgroundShell(JsonElement arguments)
    {
        var taskId = GetStringArg(arguments, "task_id").Trim();
        var port = GetIntArg(arguments, "port", 0);
        var stopAll = GetBoolArg(arguments, "all", false);

        if (string.IsNullOrEmpty(taskId) && port <= 0 && !stopAll)
        {
            if (_backgroundTasks.IsEmpty)
            {
                return new McpCallResult { Content = "No managed background processes are currently running.", IsError = false, DurationMs = 0 };
            }
            var lines = _backgroundTasks.Values.Select(b =>
                $"  - {b.TaskId} | PID={b.Pid} | port={(b.Port > 0 ? b.Port : 0)} | {Truncate(b.Command.Replace('\n', ' '), 80)}");
            return new McpCallResult
            {
                Content = $"Active managed background processes ({_backgroundTasks.Count}):\n{string.Join("\n", lines)}",
                IsError = false,
                DurationMs = 0
            };
        }

        var targets = _backgroundTasks.Values.Where(b =>
            stopAll ||
            (!string.IsNullOrEmpty(taskId) && string.Equals(b.TaskId, taskId, StringComparison.OrdinalIgnoreCase)) ||
            (port > 0 && b.Port == port)).ToList();

        if (targets.Count == 0)
        {
            return new McpCallResult
            {
                Content = "No matching running background process found.",
                IsError = false,
                DurationMs = 0
            };
        }

        var stopped = new List<string>();
        foreach (var entry in targets)
        {
            KillBackgroundEntry(entry);
            stopped.Add($"{entry.TaskId} (PID={entry.Pid}{(entry.Port > 0 ? $", port={entry.Port}" : "")})");
        }

        return new McpCallResult
        {
            Content = $"Stopped {stopped.Count} managed background process(es): {string.Join(", ", stopped)}",
            IsError = false,
            DurationMs = 0
        };
    }

    private void KillBackgroundEntry(BackgroundTaskEntry entry)
    {
        _backgroundTasks.TryRemove(entry.TaskId, out _);
        _runningTasks.TryRemove(entry.TaskId, out _);
        try { _activeProcs.TryRemove(entry.Pid, out _); } catch { }
        try { entry.Cts.Cancel(); } catch { }
        try { if (!entry.Proc.HasExited) entry.Proc.Kill(entireProcessTree: true); } catch { }
    }

    private static async Task<bool> IsLocalPortOpenAsync(int port)
    {
        try
        {
            using var client = new TcpClient();
            using var cts = new CancellationTokenSource(350);
            await client.ConnectAsync(IPAddress.Loopback, port, cts.Token);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task ReadStreamBoundedAsync(StreamReader reader, StringBuilder sb, int maxCaptureChars, Action<string>? onChunk = null)
    {
        var buffer = new char[2048];
        while (true)
        {
            var n = await reader.ReadAsync(buffer, 0, buffer.Length);
            if (n <= 0) break;
            var chunk = CleanShellText(new string(buffer, 0, n));
            onChunk?.Invoke(chunk);
            if (sb.Length < maxCaptureChars)
            {
                sb.Append(buffer, 0, Math.Min(n, maxCaptureChars - sb.Length));
            }
            else if (sb.Length >= maxCaptureChars)
            {
                // Keep capturing latest tail once overflowed by rolling the buffer
                var rawChunk = new string(buffer, 0, n);
                var keepTail = sb.ToString(Math.Max(0, sb.Length - (maxCaptureChars / 2)), Math.Min(sb.Length, maxCaptureChars / 2));
                sb.Clear();
                sb.Append(keepTail).Append(rawChunk);
            }
        }
    }

    private static string CleanShellText(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        var text = AnsiRegex.Replace(raw, "").Replace("\r\n", "\n");
        if (text.Contains("#< CLIXML", StringComparison.Ordinal))
        {
            var matches = ClixmlTagRegex.Matches(text);
            if (matches.Count > 0)
            {
                var sb = new StringBuilder();
                foreach (Match m in matches)
                {
                    var decoded = WebUtility.HtmlDecode(m.Groups[2].Value)
                        .Replace("_x000D__x000A_", "\n")
                        .Replace("_x000D_", "\r")
                        .Replace("_x000A_", "\n")
                        .Replace("_x0009_", "\t");
                    sb.Append(decoded);
                }
                var extracted = sb.ToString().Trim();
                if (!string.IsNullOrEmpty(extracted)) return extracted;
            }
            text = HtmlTagRegex.Replace(text.Replace("#< CLIXML", ""), "").Trim();
        }
        return text;
    }

    private string ResolveWorkingDirectory(string? requestedCwd, string? defaultCwd)
    {
        if (!string.IsNullOrWhiteSpace(requestedCwd) && Directory.Exists(requestedCwd))
        {
            return Path.GetFullPath(requestedCwd);
        }
        if (!string.IsNullOrWhiteSpace(defaultCwd) && Directory.Exists(defaultCwd))
        {
            return Path.GetFullPath(defaultCwd);
        }
        if (Directory.Exists(_storage.DefaultWorkspaceDir))
        {
            return Path.GetFullPath(_storage.DefaultWorkspaceDir);
        }
        return Environment.CurrentDirectory;
    }

    private static string? FindVsDevCmd()
    {
        var candidates = new List<string>();
        var roots = new[]
        {
            @"C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools",
            @"C:\Program Files\Microsoft Visual Studio\2022\Community",
            @"C:\Program Files\Microsoft Visual Studio\2022\Professional",
            @"C:\Program Files\Microsoft Visual Studio\2022\Enterprise"
        };
        foreach (var r in roots)
        {
            var devCmd = Path.Combine(r, "Common7", "Tools", "VsDevCmd.bat");
            if (File.Exists(devCmd)) candidates.Add(devCmd);
        }

        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var vswhere = Path.Combine(pf86, "Microsoft Visual Studio", "Installer", "vswhere.exe");
        if (File.Exists(vswhere))
        {
            try
            {
                using var p = Process.Start(new ProcessStartInfo
                {
                    FileName = vswhere,
                    Arguments = "-all -products * -property installationPath",
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
                var outText = p?.StandardOutput.ReadToEnd() ?? "";
                p?.WaitForExit(3000);
                foreach (var line in outText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var devCmd = Path.Combine(line, "Common7", "Tools", "VsDevCmd.bat");
                    if (File.Exists(devCmd) && !candidates.Contains(devCmd, StringComparer.OrdinalIgnoreCase))
                    {
                        candidates.Add(devCmd);
                    }
                }
            }
            catch { }
        }

        // Prefer an install that includes VC++ MSVC tools (cl.exe / INCLUDE / LIB)
        foreach (var devCmd in candidates)
        {
            var installRoot = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(devCmd)!, "..", ".."));
            if (Directory.Exists(Path.Combine(installRoot, "VC", "Tools", "MSVC")))
            {
                return devCmd;
            }
        }

        return candidates.FirstOrDefault();
    }

    private static Dictionary<string, string>? LoadVsDevEnvironment()
    {
        var vsDevCmd = FindVsDevCmd();
        if (string.IsNullOrEmpty(vsDevCmd)) return null;

        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/d /c \"call \"{vsDevCmd}\" -arch=amd64 -no_logo >nul 2>&1 && set\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8
            });
            if (p == null) return null;

            var output = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(15000) || p.ExitCode != 0 || string.IsNullOrWhiteSpace(output))
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                return null;
            }

            var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rawLine in output.Split('\n'))
            {
                var line = rawLine.TrimEnd('\r');
                var eqIdx = line.IndexOf('=');
                if (eqIdx <= 0) continue;
                var key = line[..eqIdx];
                var val = line[(eqIdx + 1)..];
                env[key] = val;
            }
            return env.Count > 0 ? env : null;
        }
        catch
        {
            return null;
        }
    }

    private static void ApplyToolchainPath(ProcessStartInfo psi)
    {
        var vsEnv = VsDevEnvCache.Value;
        string basePath = Environment.GetEnvironmentVariable("PATH") ?? "";

        if (vsEnv != null)
        {
            foreach (var kv in vsEnv)
            {
                if (string.Equals(kv.Key, "PROMPT", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(kv.Key, "CMDCMDLINE", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (string.Equals(kv.Key, "PATH", StringComparison.OrdinalIgnoreCase))
                {
                    basePath = string.IsNullOrEmpty(basePath) ? kv.Value : $"{kv.Value};{basePath}";
                    continue;
                }
                psi.Environment[kv.Key] = kv.Value;
            }
        }

        var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var extras = new[]
        {
            @"C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin",
            @"C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin",
            @"C:\Program Files\Microsoft Visual Studio\2022\Community\Common7\IDE\CommonExtensions\Microsoft\TeamFoundation\Team Explorer\Git\cmd",
            @"C:\Program Files\Microsoft Visual Studio\2022\Community\Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin",
            @"C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin",
            @"C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\Common7\IDE\CommonExtensions\Microsoft\CMake\Ninja",
            @"C:\Program Files\CMake\bin",
            Path.Combine(localApp, "Python", "pythoncore-3.14-64"),
            Path.Combine(localApp, "Python", "pythoncore-3.14-64", "Scripts")
        };

        var parts = basePath.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        var seen = new HashSet<string>(parts, StringComparer.OrdinalIgnoreCase);

        foreach (var dir in extras)
        {
            if (Directory.Exists(dir) && seen.Add(dir))
            {
                parts.Insert(0, dir);
            }
        }

        psi.Environment["PATH"] = string.Join(';', parts);
    }

    private sealed record SearchHit(string Source, string Title, string Url, string Snippet);

    private async Task<McpCallResult> RunWebSearchAsync(JsonElement arguments, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var query = GetStringArg(arguments, "query").Trim();
        if (string.IsNullOrWhiteSpace(query))
        {
            return new McpCallResult { Content = "Missing required 'query' parameter.", IsError = true, DurationMs = 0 };
        }

        var scope = GetStringArg(arguments, "scope").ToLowerInvariant();
        if (scope is not ("general" or "code" or "wiki")) scope = "general";
        var maxResults = Math.Clamp(GetIntArg(arguments, "max_results", 6), 1, 10);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(12));

        var buckets = scope switch
        {
            "code" => await Task.WhenAll(
                SearchStackOverflowAsync(query, cts.Token),
                SearchGitHubAsync(query, cts.Token),
                SearchHackerNewsAsync(query, cts.Token)),
            "wiki" => await Task.WhenAll(
                SearchWikipediaAsync(query, cts.Token),
                SearchDuckDuckGoAsync(query, cts.Token)),
            _ => await Task.WhenAll(
                SearchDuckDuckGoAsync(query, cts.Token),
                SearchWikipediaAsync(query, cts.Token),
                SearchHackerNewsAsync(query, cts.Token),
                SearchStackOverflowAsync(query, cts.Token),
                SearchGitHubAsync(query, cts.Token))
        };

        // Round-robin interleave across providers and deduplicate normalized URLs
        var merged = new List<SearchHit>();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var maxBucketLen = buckets.Max(b => b.Count);

        for (var idx = 0; idx < maxBucketLen && merged.Count < maxResults; idx++)
        {
            foreach (var bucket in buckets)
            {
                if (idx >= bucket.Count) continue;
                var hit = bucket[idx];
                var normUrl = hit.Url.Trim().TrimEnd('/');
                if (string.IsNullOrWhiteSpace(normUrl) || !seenUrls.Add(normUrl)) continue;
                merged.Add(hit);
                if (merged.Count >= maxResults) break;
            }
        }

        sw.Stop();
        if (merged.Count == 0)
        {
            return new McpCallResult
            {
                Content = $"No results found for \"{query}\" (scope: {scope}). Try broader keywords or scope='general'/'code'/'wiki'.",
                IsError = false,
                DurationMs = sw.ElapsedMilliseconds
            };
        }

        var sb = new StringBuilder();
        sb.AppendLine($"Search results for \"{query}\" (scope: {scope}, {merged.Count} results):");
        for (var i = 0; i < merged.Count; i++)
        {
            var h = merged[i];
            sb.AppendLine($"{i + 1}. [{h.Source}] {h.Title}");
            sb.AppendLine($"   URL: {h.Url}");
            if (!string.IsNullOrWhiteSpace(h.Snippet))
            {
                sb.AppendLine($"   {Truncate(h.Snippet, 180)}");
            }
        }

        var output = sb.ToString().TrimEnd();
        if (output.Length > MaxSearchOutputChars)
        {
            output = output[..MaxSearchOutputChars] + "\n... [truncated]";
        }

        return new McpCallResult
        {
            Content = output,
            IsError = false,
            DurationMs = sw.ElapsedMilliseconds
        };
    }

    private async Task<List<SearchHit>> SearchWikipediaAsync(string query, CancellationToken ct)
    {
        var hits = new List<SearchHit>();
        try
        {
            var url = $"https://en.wikipedia.org/w/api.php?action=query&list=search&srsearch={Uri.EscapeDataString(query)}&srlimit=4&format=json";
            using var doc = await GetJsonAsync(url, ct);
            if (doc is null) return hits;

            if (doc.RootElement.TryGetProperty("query", out var qEl) && qEl.TryGetProperty("search", out var arr))
            {
                foreach (var item in arr.EnumerateArray())
                {
                    var title = item.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? "" : "";
                    if (string.IsNullOrWhiteSpace(title)) continue;
                    var rawSnip = item.TryGetProperty("snippet", out var sEl) ? sEl.GetString() ?? "" : "";
                    var cleanSnip = StripHtml(rawSnip);
                    var pageUrl = $"https://en.wikipedia.org/wiki/{Uri.EscapeDataString(title.Replace(' ', '_'))}";
                    hits.Add(new SearchHit("Wikipedia", title, pageUrl, cleanSnip));
                }
            }
        }
        catch { }
        return hits;
    }

    private async Task<List<SearchHit>> SearchDuckDuckGoAsync(string query, CancellationToken ct)
    {
        var hits = new List<SearchHit>();
        try
        {
            var url = $"https://api.duckduckgo.com/?q={Uri.EscapeDataString(query)}&format=json&no_html=1&skip_disambig=1";
            using var doc = await GetJsonAsync(url, ct);
            if (doc is null) return hits;

            var root = doc.RootElement;
            var absUrl = root.TryGetProperty("AbstractURL", out var au) ? au.GetString() ?? "" : "";
            var absText = root.TryGetProperty("AbstractText", out var at) ? at.GetString() ?? "" : "";
            var heading = root.TryGetProperty("Heading", out var hd) ? hd.GetString() ?? "" : "";
            if (!string.IsNullOrWhiteSpace(absUrl) && !string.IsNullOrWhiteSpace(absText))
            {
                hits.Add(new SearchHit("DuckDuckGo", string.IsNullOrWhiteSpace(heading) ? query : heading, absUrl, StripHtml(absText)));
            }

            if (root.TryGetProperty("RelatedTopics", out var rel) && rel.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in rel.EnumerateArray())
                {
                    if (hits.Count >= 4) break;
                    if (item.TryGetProperty("FirstURL", out var fu) && item.TryGetProperty("Text", out var tx))
                    {
                        var fUrl = fu.GetString() ?? "";
                        var fText = tx.GetString() ?? "";
                        if (!string.IsNullOrWhiteSpace(fUrl) && !string.IsNullOrWhiteSpace(fText))
                        {
                            hits.Add(new SearchHit("DuckDuckGo", Truncate(StripHtml(fText), 72), fUrl, StripHtml(fText)));
                        }
                    }
                    else if (item.TryGetProperty("Topics", out var sub) && sub.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var subItem in sub.EnumerateArray())
                        {
                            if (hits.Count >= 4) break;
                            var fu2 = subItem.TryGetProperty("FirstURL", out var u2) ? u2.GetString() ?? "" : "";
                            var tx2 = subItem.TryGetProperty("Text", out var t2) ? t2.GetString() ?? "" : "";
                            if (!string.IsNullOrWhiteSpace(fu2) && !string.IsNullOrWhiteSpace(tx2))
                            {
                                hits.Add(new SearchHit("DuckDuckGo", Truncate(StripHtml(tx2), 72), fu2, StripHtml(tx2)));
                            }
                        }
                    }
                }
            }
        }
        catch { }
        return hits;
    }

    private async Task<List<SearchHit>> SearchStackOverflowAsync(string query, CancellationToken ct)
    {
        var hits = new List<SearchHit>();
        try
        {
            var url = $"https://api.stackexchange.com/2.3/search/advanced?order=desc&sort=relevance&q={Uri.EscapeDataString(query)}&pagesize=4&site=stackoverflow";
            using var doc = await GetJsonAsync(url, ct);
            if (doc is null) return hits;

            if (doc.RootElement.TryGetProperty("items", out var arr))
            {
                foreach (var item in arr.EnumerateArray())
                {
                    var title = WebUtility.HtmlDecode(item.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "");
                    var link = item.TryGetProperty("link", out var l) ? l.GetString() ?? "" : "";
                    if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(link)) continue;
                    var score = item.TryGetProperty("score", out var sc) ? sc.GetInt32() : 0;
                    var ans = item.TryGetProperty("answer_count", out var ac) ? ac.GetInt32() : 0;
                    var answered = item.TryGetProperty("is_answered", out var ia) && ia.GetBoolean();
                    hits.Add(new SearchHit("StackOverflow", title, link, $"score={score}, answers={ans}, answered={answered}"));
                }
            }
        }
        catch { }
        return hits;
    }

    private async Task<List<SearchHit>> SearchGitHubAsync(string query, CancellationToken ct)
    {
        var hits = new List<SearchHit>();
        try
        {
            var url = $"https://api.github.com/search/repositories?q={Uri.EscapeDataString(query)}&per_page=4";
            using var doc = await GetJsonAsync(url, ct);
            if (doc is null) return hits;

            if (doc.RootElement.TryGetProperty("items", out var arr))
            {
                foreach (var item in arr.EnumerateArray())
                {
                    var name = item.TryGetProperty("full_name", out var n) ? n.GetString() ?? "" : "";
                    var htmlUrl = item.TryGetProperty("html_url", out var u) ? u.GetString() ?? "" : "";
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(htmlUrl)) continue;
                    var desc = item.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "";
                    var stars = item.TryGetProperty("stargazers_count", out var st) ? st.GetInt32() : 0;
                    var snip = string.IsNullOrWhiteSpace(desc) ? $"{stars} stars" : $"{stars}â˜… â€” {desc}";
                    hits.Add(new SearchHit("GitHub", name, htmlUrl, StripHtml(snip)));
                }
            }
        }
        catch { }
        return hits;
    }

    private async Task<List<SearchHit>> SearchHackerNewsAsync(string query, CancellationToken ct)
    {
        var hits = new List<SearchHit>();
        try
        {
            var url = $"https://hn.algolia.com/api/v1/search?query={Uri.EscapeDataString(query)}&hitsPerPage=4";
            using var doc = await GetJsonAsync(url, ct);
            if (doc is null) return hits;

            if (doc.RootElement.TryGetProperty("hits", out var arr))
            {
                foreach (var item in arr.EnumerateArray())
                {
                    var title = item.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
                    if (string.IsNullOrWhiteSpace(title)) continue;
                    var itemUrl = item.TryGetProperty("url", out var u) ? u.GetString() : null;
                    var oid = item.TryGetProperty("objectID", out var o) ? o.GetString() ?? "" : "";
                    var targetUrl = !string.IsNullOrWhiteSpace(itemUrl)
                        ? itemUrl!
                        : (string.IsNullOrWhiteSpace(oid) ? "" : $"https://news.ycombinator.com/item?id={oid}");
                    if (string.IsNullOrWhiteSpace(targetUrl)) continue;
                    var pts = item.TryGetProperty("points", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : 0;
                    var com = item.TryGetProperty("num_comments", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetInt32() : 0;
                    hits.Add(new SearchHit("HackerNews", title, targetUrl, $"{pts} points, {com} comments"));
                }
            }
        }
        catch { }
        return hits;
    }

    private async Task<JsonDocument?> GetJsonAsync(string url, CancellationToken ct)
    {
        using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        reqCts.CancelAfter(TimeSpan.FromSeconds(8));
        using var resp = await _http.GetAsync(url, reqCts.Token);
        if (!resp.IsSuccessStatusCode) return null;
        var stream = await resp.Content.ReadAsStreamAsync(reqCts.Token);
        return await JsonDocument.ParseAsync(stream, cancellationToken: reqCts.Token);
    }

    private static string StripHtml(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var noTags = HtmlTagRegex.Replace(raw, " ");
        return Regex.Replace(WebUtility.HtmlDecode(noTags), @"\s+", " ").Trim();
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..Math.Max(0, max - 1)] + "â€¦";

    private static string GetStringArg(JsonElement el, string prop)
    {
        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String)
        {
            return v.GetString() ?? "";
        }
        return "";
    }

    private static readonly HashSet<string> ExcludedSearchDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", "bin", "obj", ".vs", "dist", "build",
        "__pycache__", ".venv", "venv", "target", ".next", ".cache", "packages"
    };

    private static readonly HashSet<string> ExcludedBinaryExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".pdb", ".obj", ".lib", ".bin", ".gguf",
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".ico",
        ".zip", ".7z", ".tar", ".gz", ".pdf", ".mp4", ".mp3", ".wav",
        ".woff", ".woff2", ".ttf"
    };

    private McpCallResult RunCodeSearch(JsonElement arguments, string? defaultCwd, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var pattern = GetStringArg(arguments, "pattern");
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return new McpCallResult { Content = "Missing required 'pattern' parameter.", IsError = true, DurationMs = 0 };
        }

        var reqPath = GetStringArg(arguments, "path");
        var rootPath = !string.IsNullOrWhiteSpace(reqPath)
            ? Path.GetFullPath(reqPath)
            : ResolveWorkingDirectory(null, defaultCwd);

        var isFile = File.Exists(rootPath);
        if (!isFile && !Directory.Exists(rootPath))
        {
            return new McpCallResult { Content = $"Path not found: {rootPath}", IsError = true, DurationMs = sw.ElapsedMilliseconds };
        }

        var caseSensitive = GetBoolArg(arguments, "case_sensitive", false);
        var maxResults = Math.Clamp(GetIntArg(arguments, "max_results", 30), 1, 60);
        var globRaw = GetStringArg(arguments, "glob");
        var globRegex = BuildGlobRegex(globRaw);

        Regex rx;
        var opts = RegexOptions.Compiled | (caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase);
        try
        {
            rx = new Regex(pattern, opts, TimeSpan.FromSeconds(1));
        }
        catch
        {
            rx = new Regex(Regex.Escape(pattern), opts, TimeSpan.FromSeconds(1));
        }

        var hits = new List<string>();
        var matchedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        IEnumerable<string> EnumerateCandidateFiles()
        {
            if (isFile)
            {
                yield return rootPath;
                yield break;
            }

            var queue = new Queue<string>();
            queue.Enqueue(rootPath);
            var scanned = 0;

            while (queue.Count > 0 && scanned < 15000 && !ct.IsCancellationRequested)
            {
                var dir = queue.Dequeue();
                string[] subDirs;
                try { subDirs = Directory.GetDirectories(dir); }
                catch { continue; }

                foreach (var sd in subDirs)
                {
                    var name = Path.GetFileName(sd);
                    if (!ExcludedSearchDirs.Contains(name)) queue.Enqueue(sd);
                }

                string[] files;
                try { files = Directory.GetFiles(dir); }
                catch { continue; }

                foreach (var f in files)
                {
                    scanned++;
                    if (scanned > 15000) yield break;
                    var ext = Path.GetExtension(f);
                    if (ExcludedBinaryExts.Contains(ext)) continue;
                    var fn = Path.GetFileName(f);
                    if (globRegex is not null && !globRegex.IsMatch(fn)) continue;
                    yield return f;
                }
            }
        }

        foreach (var file in EnumerateCandidateFiles())
        {
            if (ct.IsCancellationRequested || hits.Count >= maxResults) break;
            try
            {
                var info = new FileInfo(file);
                if (!info.Exists || info.Length == 0 || info.Length > 1_500_000) continue;

                var rel = isFile ? Path.GetFileName(file) : Path.GetRelativePath(rootPath, file);
                var lineNo = 0;
                foreach (var line in File.ReadLines(file))
                {
                    lineNo++;
                    if (line.IndexOf('\0') >= 0) break; // binary guard
                    bool matched;
                    try { matched = rx.IsMatch(line); }
                    catch { matched = false; }

                    if (matched)
                    {
                        matchedFiles.Add(rel);
                        hits.Add($"{rel}:{lineNo}: {Truncate(line.Trim(), 180)}");
                        if (hits.Count >= maxResults) break;
                    }
                }
            }
            catch { }
        }

        sw.Stop();
        if (hits.Count == 0)
        {
            return new McpCallResult
            {
                Content = $"No matches for \"{pattern}\" in {rootPath} ({sw.ElapsedMilliseconds}ms).",
                IsError = false,
                DurationMs = sw.ElapsedMilliseconds
            };
        }

        var header = $"Found {hits.Count} match(es) across {matchedFiles.Count} file(s) in {sw.ElapsedMilliseconds}ms (root: {rootPath}):";
        var sb = new StringBuilder(header).AppendLine();
        foreach (var h in hits) sb.AppendLine(h);
        var text = sb.ToString().TrimEnd();
        if (text.Length > 4500)
        {
            text = text[..4500] + "\n... [output truncated to 4500 chars]";
        }
        return new McpCallResult { Content = text, IsError = false, DurationMs = sw.ElapsedMilliseconds };
    }

    private static Regex? BuildGlobRegex(string? globRaw)
    {
        if (string.IsNullOrWhiteSpace(globRaw)) return null;
        var parts = globRaw.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return null;
        var alts = parts.Select(p => "^" + Regex.Escape(p).Replace(@"\*", ".*").Replace(@"\?", ".") + "$");
        return new Regex(string.Join('|', alts), RegexOptions.Compiled | RegexOptions.IgnoreCase);
    }

    private static bool GetBoolArg(JsonElement el, string prop, bool fallback)
    {
        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v))
        {
            if (v.ValueKind == JsonValueKind.True) return true;
            if (v.ValueKind == JsonValueKind.False) return false;
        }
        return fallback;
    }

    private static int GetIntArg(JsonElement el, string prop, int fallback)
    {
        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n))
        {
            return n;
        }
        return fallback;
    }

    private static string? FindEdgeExecutable()
    {
        var candidates = new[]
        {
            @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Google\Chrome\Application\chrome.exe",
            @"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe"
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    private static int GetFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private async Task<McpCallResult> RunBrowserCheckPageAsync(JsonElement arguments, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var rawTarget = GetStringArg(arguments, "url").Trim();
        if (string.IsNullOrWhiteSpace(rawTarget))
        {
            return new McpCallResult { Content = "Missing required 'url' parameter.", IsError = true, DurationMs = 0 };
        }

        EphemeralStaticServer? ephemeralServer = null;
        string url = rawTarget;
        if (!TryResolveLocalStaticTarget(rawTarget, out var serveRoot, out var relFile, out var queryPart))
        {
            if (serveRoot is not null)
            {
                return new McpCallResult { Content = $"Local path not found: {rawTarget}", IsError = true, DurationMs = 0 };
            }
        }
        else
        {
            ephemeralServer = new EphemeralStaticServer(serveRoot!);
            var encodedRel = string.Join("/", relFile!.Split('/').Select(Uri.EscapeDataString));
            url = $"http://127.0.0.1:{ephemeralServer.Port}/{encodedRel}{queryPart}";
        }

        var edgeExe = FindEdgeExecutable();
        if (string.IsNullOrEmpty(edgeExe))
        {
            ephemeralServer?.Dispose();
            return new McpCallResult { Content = "Microsoft Edge / Chrome executable not found on this machine.", IsError = true, DurationMs = 0 };
        }

        var waitMs = Math.Clamp(GetIntArg(arguments, "wait_ms", 1800), 300, 8000);
        var evalJs = GetStringArg(arguments, "eval_js").Trim();
        var clickSelectors = new List<string>();
        if (arguments.ValueKind == JsonValueKind.Object &&
            arguments.TryGetProperty("click_selectors", out var csEl) &&
            csEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in csEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var s = item.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(s)) clickSelectors.Add(s);
                    if (clickSelectors.Count >= 5) break;
                }
            }
        }

        var port = GetFreeLoopbackPort();
        var profileDir = Path.Combine(Path.GetTempPath(), $"strata_cdp_{Guid.NewGuid():N}");
        Directory.CreateDirectory(profileDir);

        var taskId = $"browser-{Interlocked.Increment(ref _taskSeq)}";
        var startedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var psi = new ProcessStartInfo
        {
            FileName = edgeExe,
            Arguments = $"--headless=new --disable-gpu --disable-application-cache --disk-cache-size=1 --no-first-run --no-default-browser-check --disable-background-networking --mute-audio --window-size=1280,800 --remote-debugging-port={port} --user-data-dir=\"{profileDir}\" about:blank",
            RedirectStandardOutput = false,
            RedirectStandardError = false,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var proc = new Process { StartInfo = psi };
        using var ws = new ClientWebSocket();
        var exceptions = new List<string>();
        var consoleErrors = new List<string>();
        var consoleWarnings = new List<string>();
        var networkErrors = new List<string>();

        try
        {
            if (!proc.Start())
            {
                return new McpCallResult { Content = "Failed to launch headless Edge.", IsError = true, DurationMs = sw.ElapsedMilliseconds };
            }

            _activeProcs[proc.Id] = proc;
            EmitTaskEvent(new
            {
                kind = "started",
                taskId,
                tool = "browser__check_page",
                title = Truncate($"Inspect {url}", 90),
                command = url,
                cwd = "",
                startedAt = startedAtMs
            });

            using var overallCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            overallCts.CancelAfter(TimeSpan.FromSeconds(25));
            var opCt = overallCts.Token;

            string? wsUrl = null;
            for (int attempt = 0; attempt < 30 && !opCt.IsCancellationRequested; attempt++)
            {
                try
                {
                    var targetsJson = await _http.GetStringAsync($"http://127.0.0.1:{port}/json/list", opCt);
                    using var doc = JsonDocument.Parse(targetsJson);
                    foreach (var tgt in doc.RootElement.EnumerateArray())
                    {
                        var type = tgt.TryGetProperty("type", out var tEl) ? tEl.GetString() : "";
                        if (type == "page" && tgt.TryGetProperty("webSocketDebuggerUrl", out var wsEl))
                        {
                            wsUrl = wsEl.GetString();
                            if (!string.IsNullOrEmpty(wsUrl)) break;
                        }
                    }
                    if (!string.IsNullOrEmpty(wsUrl)) break;
                }
                catch { }
                await Task.Delay(200, opCt);
            }

            if (string.IsNullOrEmpty(wsUrl))
            {
                throw new TimeoutException("Headless Edge DevTools endpoint did not become ready.");
            }

            await ws.ConnectAsync(new Uri(wsUrl), opCt);

            var cdpSeq = 0;
            var pendingCdp = new ConcurrentDictionary<int, TaskCompletionSource<JsonElement>>();
            var loadEventTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var reqUrls = new ConcurrentDictionary<string, string>();
            var gate = new object();

            var pumpTask = Task.Run(async () =>
            {
                var buf = new byte[16384];
                var msgBuf = new MemoryStream();
                try
                {
                    while (ws.State == WebSocketState.Open && !opCt.IsCancellationRequested)
                    {
                        msgBuf.SetLength(0);
                        WebSocketReceiveResult r;
                        do
                        {
                            r = await ws.ReceiveAsync(buf, opCt);
                            if (r.MessageType == WebSocketMessageType.Close) return;
                            msgBuf.Write(buf, 0, r.Count);
                        } while (!r.EndOfMessage);

                        var rawJsonText = Encoding.UTF8.GetString(msgBuf.GetBuffer(), 0, (int)msgBuf.Length);
                        var jsonText = SanitizeJsonLoneSurrogates(rawJsonText);
                        using var doc = JsonDocument.Parse(jsonText);
                        var root = doc.RootElement;

                        if (root.TryGetProperty("id", out var idEl) && idEl.TryGetInt32(out var respId))
                        {
                            if (pendingCdp.TryRemove(respId, out var tcs))
                            {
                                tcs.TrySetResult(root.Clone());
                            }
                            continue;
                        }

                        if (!root.TryGetProperty("method", out var mEl)) continue;
                        var method = mEl.GetString() ?? "";
                        root.TryGetProperty("params", out var prm);

                        switch (method)
                        {
                            case "Page.loadEventFired":
                                loadEventTcs.TrySetResult();
                                break;

                            case "Runtime.exceptionThrown":
                            {
                                if (prm.TryGetProperty("exceptionDetails", out var ed))
                                {
                                    var txt = ed.TryGetProperty("text", out var te) ? te.GetString() : "Uncaught exception";
                                    var desc = ed.TryGetProperty("exception", out var exEl) && exEl.TryGetProperty("description", out var de)
                                        ? de.GetString() : "";
                                    var srcUrl = ed.TryGetProperty("url", out var ue) ? ue.GetString() : "";
                                    var lineNo = ed.TryGetProperty("lineNumber", out var le) && le.TryGetInt32(out var ln) ? ln + 1 : 0;
                                    var colNo = ed.TryGetProperty("columnNumber", out var ce) && ce.TryGetInt32(out var cn) ? cn + 1 : 0;
                                    var detail = !string.IsNullOrWhiteSpace(desc) ? desc : txt;
                                    var loc = !string.IsNullOrEmpty(srcUrl) ? $" ({srcUrl}:{lineNo}:{colNo})" : (lineNo > 0 ? $" (line {lineNo}:{colNo})" : "");
                                    lock (gate) { exceptions.Add($"{Truncate(detail?.Replace('\n', ' ') ?? "Exception", 220)}{loc}"); }
                                }
                                break;
                            }

                            case "Runtime.consoleAPICalled":
                            {
                                var cType = prm.TryGetProperty("type", out var ctEl) ? ctEl.GetString() : "";
                                if (cType is "error" or "assert" or "warning")
                                {
                                    var parts = new List<string>();
                                    if (prm.TryGetProperty("args", out var argsEl) && argsEl.ValueKind == JsonValueKind.Array)
                                    {
                                        foreach (var arg in argsEl.EnumerateArray())
                                        {
                                            if (arg.TryGetProperty("description", out var dEl) && dEl.ValueKind == JsonValueKind.String)
                                                parts.Add(dEl.GetString() ?? "");
                                            else if (arg.TryGetProperty("value", out var vEl))
                                                parts.Add(vEl.ToString());
                                        }
                                    }
                                    var msgLine = Truncate(string.Join(" ", parts).Replace('\n', ' '), 240);
                                    if (!string.IsNullOrWhiteSpace(msgLine))
                                    {
                                        lock (gate)
                                        {
                                            if (cType == "warning")
                                            {
                                                if (consoleWarnings.Count < 10) consoleWarnings.Add(msgLine);
                                            }
                                            else
                                            {
                                                consoleErrors.Add(msgLine);
                                            }
                                        }
                                    }
                                }
                                break;
                            }

                            case "Log.entryAdded":
                            {
                                if (prm.TryGetProperty("entry", out var entry))
                                {
                                    var lvl = entry.TryGetProperty("level", out var lvEl) ? lvEl.GetString() : "";
                                    var eUrl = entry.TryGetProperty("url", out var uEl) ? uEl.GetString() ?? "" : "";
                                    var eTxt = entry.TryGetProperty("text", out var tEl) ? tEl.GetString() ?? "" : "";
                                    if (lvl == "error" && !eUrl.EndsWith("/favicon.ico", StringComparison.OrdinalIgnoreCase))
                                    {
                                        lock (gate) { consoleErrors.Add(Truncate($"{eTxt} ({eUrl})", 220)); }
                                    }
                                }
                                break;
                            }

                            case "Network.requestWillBeSent":
                            {
                                var reqId = prm.TryGetProperty("requestId", out var rid) ? rid.GetString() : null;
                                var rUrl = prm.TryGetProperty("request", out var reqObj) && reqObj.TryGetProperty("url", out var uEl)
                                    ? uEl.GetString() : null;
                                if (!string.IsNullOrEmpty(reqId) && !string.IsNullOrEmpty(rUrl))
                                    reqUrls[reqId] = rUrl;
                                break;
                            }

                            case "Network.responseReceived":
                            {
                                if (prm.TryGetProperty("response", out var rObj))
                                {
                                    var status = rObj.TryGetProperty("status", out var stEl) && stEl.TryGetInt32(out var stCode) ? stCode : 200;
                                    var rUrl = rObj.TryGetProperty("url", out var uEl) ? uEl.GetString() ?? "" : "";
                                    if (status >= 400 && !rUrl.EndsWith("/favicon.ico", StringComparison.OrdinalIgnoreCase))
                                    {
                                        lock (gate) { networkErrors.Add($"HTTP {status} {rUrl}"); }
                                    }
                                }
                                break;
                            }

                            case "Network.loadingFailed":
                            {
                                var reqId = prm.TryGetProperty("requestId", out var rid) ? rid.GetString() ?? "" : "";
                                var errTxt = prm.TryGetProperty("errorText", out var eEl) ? eEl.GetString() ?? "Failed" : "Failed";
                                reqUrls.TryGetValue(reqId, out var rUrl);
                                if (!(rUrl ?? "").EndsWith("/favicon.ico", StringComparison.OrdinalIgnoreCase) && errTxt != "net::ERR_ABORTED")
                                {
                                    lock (gate) { networkErrors.Add($"{errTxt} {rUrl}".Trim()); }
                                }
                                break;
                            }
                        }
                    }
                }
                catch { }
            }, opCt);

            async Task<JsonElement> SendCdpAsync(string methodName, object? prms = null)
            {
                var id = Interlocked.Increment(ref cdpSeq);
                var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
                pendingCdp[id] = tcs;
                var cmdJson = JsonSerializer.Serialize(new { id, method = methodName, @params = prms ?? new { } });
                var bytes = Encoding.UTF8.GetBytes(cmdJson);
                await ws.SendAsync(bytes, WebSocketMessageType.Text, true, opCt);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(opCt);
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                using (timeout.Token.Register(() => tcs.TrySetCanceled()))
                {
                    return await tcs.Task;
                }
            }

            await SendCdpAsync("Runtime.enable");
            await SendCdpAsync("Log.enable");
            await SendCdpAsync("Page.enable");
            await SendCdpAsync("Network.enable");
            await SendCdpAsync("Network.setCacheDisabled", new { cacheDisabled = true });

            await SendCdpAsync("Page.navigate", new { url });
            try { await loadEventTcs.Task.WaitAsync(TimeSpan.FromSeconds(8), opCt); } catch { }
            await Task.Delay(waitMs, opCt);

            var clickResults = new List<string>();
            foreach (var sel in clickSelectors)
            {
                var selJson = JsonSerializer.Serialize(sel);
                var clickExpr = $$"""
                (async () => {
                  const el = document.querySelector({{selJson}});
                  if (!el) return 'MISSING';
                  const r = el.getBoundingClientRect();
                  const cx = r.left + r.width / 2, cy = r.top + r.height / 2;
                  const opts = { bubbles: true, cancelable: true, view: window, clientX: cx, clientY: cy, button: 0, buttons: 1 };
                  try { el.dispatchEvent(new PointerEvent('pointerdown', opts)); } catch {}
                  el.dispatchEvent(new MouseEvent('mousedown', opts));
                  try { el.dispatchEvent(new PointerEvent('pointerup', opts)); } catch {}
                  el.dispatchEvent(new MouseEvent('mouseup', opts));
                  el.click();
                  await new Promise(res => setTimeout(res, 60));
                  let ov = el;
                  for (let cur = el; cur && cur !== document.body; cur = cur.parentElement) {
                    const st = getComputedStyle(cur);
                    if (st.position === 'fixed' || (parseInt(st.zIndex, 10) || 0) >= 50) { ov = cur; break; }
                  }
                  const elCs = getComputedStyle(el);
                  const ovCs = getComputedStyle(ov);
                  const isVis = (cs, node) => cs.display !== 'none' && cs.visibility !== 'hidden' && parseFloat(cs.opacity) > 0.05 && node.getBoundingClientRect().width > 0;
                  const ovVis = isVis(ovCs, ov);
                  const elVis = isVis(elCs, el);
                  const hiddenClassBug = (ov.classList.contains('hidden') && ovCs.display !== 'none') || (el.classList.contains('hidden') && elCs.display !== 'none');
                  if (!ovVis || !elVis) return 'CLICKED (now hidden)';
                  const bugNote = hiddenClassBug ? ' [CSS specificity warning: class "hidden" overridden by display=' + ovCs.display + ']' : '';
                  return 'CLICKED (still visible; display=' + ovCs.display + ')' + bugNote;
                })()
                """;
                var cr = await SendCdpAsync("Runtime.evaluate", new { expression = clickExpr, awaitPromise = true, returnByValue = true });
                var val = cr.TryGetProperty("result", out var r1) && r1.TryGetProperty("result", out var r2) && r2.TryGetProperty("value", out var vEl)
                    ? vEl.GetString() ?? "ERR"
                    : "ERR";
                clickResults.Add($"{sel} -> {val}");
                await Task.Delay(250, opCt);
            }

            string? evalOutput = null;
            if (!string.IsNullOrWhiteSpace(evalJs))
            {
                var wrappedEval = $$"""
                (async () => {
                  try {
                    const __v = await (async () => { return ({{evalJs}}); })();
                    const __s = typeof __v === 'string' ? __v : JSON.stringify(__v);
                    return Array.from(String(__s ?? 'undefined')).slice(0, 1000).join('').replace(/[\uD800-\uDBFF](?![\uDC00-\uDFFF])|(?<![\uD800-\uDBFF])[\uDC00-\uDFFF]/g, '');
                  } catch (e) {
                    return 'EVAL_ERROR: ' + String(e);
                  }
                })()
                """;
                var er = await SendCdpAsync("Runtime.evaluate", new { expression = wrappedEval, awaitPromise = true, returnByValue = true });
                if (er.TryGetProperty("result", out var er1) && er1.TryGetProperty("result", out var er2) && er2.TryGetProperty("value", out var evEl))
                {
                    evalOutput = evEl.ValueKind == JsonValueKind.String ? evEl.GetString() : evEl.ToString();
                }
            }

            const string inspectExpr = """
            (async () => {
              const safeSlice = (s, n) => Array.from(String(s || '')).slice(0, n).join('').replace(/[\uD800-\uDBFF](?![\uDC00-\uDFFF])|(?<![\uD800-\uDBFF])[\uDC00-\uDFFF]/g, '');
              const snapCanvas = (c) => {
                try {
                  const oc = document.createElement('canvas');
                  oc.width = 16; oc.height = 16;
                  const ctx = oc.getContext('2d');
                  if (!ctx) return null;
                  ctx.drawImage(c, 0, 0, 16, 16);
                  const d = ctx.getImageData(0, 0, 16, 16).data;
                  const colors = new Set();
                  for (let i = 0; i < d.length; i += 4) {
                    colors.add((d[i] >> 4) + ',' + (d[i+1] >> 4) + ',' + (d[i+2] >> 4) + ',' + (d[i+3] >> 4));
                  }
                  return { data: d, distinctColors: colors.size };
                } catch (e) {
                  return { error: String(e) };
                }
              };
              const canvases = Array.from(document.querySelectorAll('canvas')).slice(0, 4);
              const before = canvases.map(c => snapCanvas(c));
              await new Promise(r => setTimeout(r, 260));
              const canvasReport = canvases.map((c, idx) => {
                const b = before[idx];
                const a = snapCanvas(c);
                let diff = 0;
                if (b?.data && a?.data) {
                  for (let i = 0; i < a.data.length; i++) {
                    if (Math.abs(a.data[i] - b.data[i]) > 2) diff++;
                  }
                }
                const rect = c.getBoundingClientRect();
                return {
                  id: c.id || ('canvas#' + idx),
                  width: Math.round(rect.width || c.width),
                  height: Math.round(rect.height || c.height),
                  distinctColors: a?.distinctColors ?? b?.distinctColors ?? 0,
                  rendered: (a?.distinctColors ?? 0) > 1,
                  animating: diff > 0,
                  pixelDiff: diff,
                  error: a?.error || b?.error || ''
                };
              });
              const blockingOverlays = [];
              const vw = Math.max(1, window.innerWidth), vh = Math.max(1, window.innerHeight);
              for (const el of document.querySelectorAll('*')) {
                if (blockingOverlays.length >= 4) break;
                const st = getComputedStyle(el);
                if (st.position !== 'fixed' && st.position !== 'absolute') continue;
                const z = parseInt(st.zIndex, 10) || 0;
                if (z < 50 || st.display === 'none' || st.visibility === 'hidden' || parseFloat(st.opacity) <= 0.05) continue;
                const rect = el.getBoundingClientRect();
                if (rect.width * rect.height < 0.35 * vw * vh) continue;
                const sel = el.id ? ('#' + el.id) : (el.tagName.toLowerCase() + (el.className && typeof el.className === 'string' ? '.' + el.className.trim().split(/\s+/).slice(0, 2).join('.') : ''));
                blockingOverlays.push({
                  selector: sel,
                  position: st.position,
                  display: st.display,
                  zIndex: z,
                  width: Math.round(rect.width),
                  height: Math.round(rect.height),
                  hasHiddenClass: el.classList.contains('hidden')
                });
              }
              return {
                title: safeSlice(document.title || '', 200),
                finalUrl: location.href,
                elementCount: document.querySelectorAll('*').length,
                bodyTextLen: (document.body?.innerText || '').trim().length,
                bodyPreview: safeSlice((document.body?.innerText || '').trim().replace(/\s+/g, ' '), 180),
                canvases: canvasReport,
                blockingOverlays
              };
            })()
            """;

            var inspectResp = await SendCdpAsync("Runtime.evaluate", new { expression = inspectExpr, awaitPromise = true, returnByValue = true });
            sw.Stop();

            List<string> exList, ceList, cwList, neList;
            lock (gate)
            {
                exList = exceptions.Distinct().Take(10).ToList();
                ceList = consoleErrors.Distinct().Take(10).ToList();
                cwList = consoleWarnings.Distinct().Take(5).ToList();
                neList = networkErrors.Distinct().Take(10).ToList();
            }

            var totalErrors = exList.Count + ceList.Count + neList.Count;
            var statusTag = totalErrors == 0 ? "PASS (0 runtime/network errors)" : $"FAIL ({totalErrors} runtime/network error(s))";

            var sb = new StringBuilder();
            sb.AppendLine($"Browser Check: {statusTag} | {url} ({sw.ElapsedMilliseconds}ms)");

            if (inspectResp.TryGetProperty("result", out var ir1) &&
                ir1.TryGetProperty("result", out var ir2) &&
                ir2.TryGetProperty("value", out var info) &&
                info.ValueKind == JsonValueKind.Object)
            {
                var title = info.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? "" : "";
                var elCnt = info.TryGetProperty("elementCount", out var ecEl) && ecEl.TryGetInt32(out var ec) ? ec : 0;
                var txtLen = info.TryGetProperty("bodyTextLen", out var blEl) && blEl.TryGetInt32(out var bl) ? bl : 0;
                var bodyPrev = info.TryGetProperty("bodyPreview", out var bpEl) ? bpEl.GetString() ?? "" : "";
                sb.AppendLine($"DOM: title=\"{title}\", elements={elCnt}, textChars={txtLen}" + (!string.IsNullOrEmpty(bodyPrev) ? $", preview=\"{bodyPrev}\"" : ""));

                if (info.TryGetProperty("canvases", out var cvEl) && cvEl.ValueKind == JsonValueKind.Array && cvEl.GetArrayLength() > 0)
                {
                    foreach (var cv in cvEl.EnumerateArray())
                    {
                        var cid = cv.TryGetProperty("id", out var idE) ? idE.GetString() : "canvas";
                        var w = cv.TryGetProperty("width", out var wE) ? wE.GetInt32() : 0;
                        var h = cv.TryGetProperty("height", out var hE) ? hE.GetInt32() : 0;
                        var colors = cv.TryGetProperty("distinctColors", out var dcE) ? dcE.GetInt32() : 0;
                        var rendered = cv.TryGetProperty("rendered", out var rE) && rE.GetBoolean();
                        var anim = cv.TryGetProperty("animating", out var aE) && aE.GetBoolean();
                        var diff = cv.TryGetProperty("pixelDiff", out var pE) ? pE.GetInt32() : 0;
                        sb.AppendLine($"Canvas [{cid}]: {w}x{h}, rendered={rendered} (distinctColors={colors}), animating={anim} (260ms pixelDiff={diff})");
                    }
                }

                if (info.TryGetProperty("blockingOverlays", out var ovEl) && ovEl.ValueKind == JsonValueKind.Array && ovEl.GetArrayLength() > 0)
                {
                    foreach (var ov in ovEl.EnumerateArray())
                    {
                        var sel = ov.TryGetProperty("selector", out var sE) ? sE.GetString() : "overlay";
                        var pos = ov.TryGetProperty("position", out var pE2) ? pE2.GetString() : "fixed";
                        var disp = ov.TryGetProperty("display", out var dE) ? dE.GetString() : "";
                        var z = ov.TryGetProperty("zIndex", out var zE) ? zE.GetInt32() : 0;
                        var w = ov.TryGetProperty("width", out var wE) ? wE.GetInt32() : 0;
                        var h = ov.TryGetProperty("height", out var hE) ? hE.GetInt32() : 0;
                        var hiddenBug = ov.TryGetProperty("hasHiddenClass", out var hbE) && hbE.GetBoolean();
                        var warn = hiddenBug ? $" [CSS BUG: element has class \"hidden\" but computed display is \"{disp}\" — an ID selector is overriding .hidden!]" : "";
                        sb.AppendLine($"Blocking Overlay: {sel} ({pos}, z={z}, {w}x{h}, display={disp}){warn}");
                    }
                }
            }

            if (clickResults.Count > 0)
            {
                sb.AppendLine($"Clicks tested: {string.Join("; ", clickResults)}");
            }
            if (evalOutput is not null)
            {
                sb.AppendLine($"Eval Result: {evalOutput}");
            }
            if (exList.Count > 0)
            {
                sb.AppendLine("JS Exceptions:");
                foreach (var x in exList) sb.AppendLine($"  - {x}");
            }
            if (ceList.Count > 0)
            {
                sb.AppendLine("Console Errors:");
                foreach (var x in ceList) sb.AppendLine($"  - {x}");
            }
            if (neList.Count > 0)
            {
                sb.AppendLine("Network Errors:");
                foreach (var x in neList) sb.AppendLine($"  - {x}");
            }
            if (cwList.Count > 0)
            {
                sb.AppendLine("Warnings:");
                foreach (var x in cwList) sb.AppendLine($"  - {x}");
            }

            try { if (ws.State == WebSocketState.Open) await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None); } catch { }
            try { await pumpTask.WaitAsync(TimeSpan.FromMilliseconds(300)); } catch { }

            EmitTaskEvent(new
            {
                kind = "finished",
                taskId,
                exitCode = totalErrors == 0 ? 0 : 1,
                timedOut = false,
                cancelled = false,
                isError = totalErrors > 0,
                durationMs = sw.ElapsedMilliseconds
            });

            return new McpCallResult
            {
                Content = sb.ToString().TrimEnd(),
                IsError = totalErrors > 0,
                DurationMs = sw.ElapsedMilliseconds
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            EmitTaskEvent(new
            {
                kind = "finished",
                taskId,
                exitCode = -1,
                timedOut = false,
                cancelled = ct.IsCancellationRequested,
                isError = true,
                durationMs = sw.ElapsedMilliseconds
            });
            return new McpCallResult
            {
                Content = $"Browser check failed: {ex.Message}",
                IsError = true,
                DurationMs = sw.ElapsedMilliseconds
            };
        }
        finally
        {
            try { ephemeralServer?.Dispose(); } catch { }
            try { _activeProcs.TryRemove(proc.Id, out _); } catch { }
            try { proc.Kill(entireProcessTree: true); } catch { }
            try { if (Directory.Exists(profileDir)) Directory.Delete(profileDir, true); } catch { }
        }
    }

    private static bool TryResolveLocalStaticTarget(string rawTarget, out string? serveRoot, out string? relFile, out string queryPart)
    {
        serveRoot = null;
        relFile = null;
        queryPart = "";

        if (rawTarget.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            rawTarget.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var work = rawTarget;
        var qIdx = work.IndexOf('?');
        if (qIdx >= 0)
        {
            queryPart = work[qIdx..];
            work = work[..qIdx];
        }

        if (work.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            if (Uri.TryCreate(work, UriKind.Absolute, out var u) && u.IsFile)
            {
                work = u.LocalPath;
            }
            else
            {
                work = Uri.UnescapeDataString(work["file://".Length..].TrimStart('/'));
            }
        }

        var looksLocal = Path.IsPathRooted(work) || File.Exists(work) || Directory.Exists(work);
        if (!looksLocal) return false;

        try
        {
            var full = Path.GetFullPath(work);
            if (File.Exists(full))
            {
                serveRoot = Path.GetDirectoryName(full)!;
                relFile = Path.GetFileName(full);
                return true;
            }
            if (Directory.Exists(full))
            {
                serveRoot = full;
                relFile = "index.html";
                return true;
            }
            serveRoot = full;
            return false;
        }
        catch
        {
            serveRoot = work;
            return false;
        }
    }

    private sealed class EphemeralStaticServer : IDisposable
    {
        private readonly string _root;
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();

        public int Port { get; }

        public EphemeralStaticServer(string rootDir)
        {
            _root = Path.GetFullPath(rootDir);
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    var client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                    _ = Task.Run(() => HandleClientAsync(client));
                }
                catch
                {
                    break;
                }
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    var reqLine = await reader.ReadLineAsync(_cts.Token).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(reqLine)) return;

                    var parts = reqLine.Split(' ');
                    var method = parts.Length > 0 ? parts[0].ToUpperInvariant() : "GET";
                    var rawUrl = parts.Length > 1 ? parts[1] : "/";

                    while (true)
                    {
                        var hdr = await reader.ReadLineAsync(_cts.Token).ConfigureAwait(false);
                        if (string.IsNullOrEmpty(hdr)) break;
                    }

                    var pathPart = rawUrl.Split('?')[0];
                    var rel = Uri.UnescapeDataString(pathPart).TrimStart('/');
                    if (string.IsNullOrEmpty(rel)) rel = "index.html";
                    var candidate = Path.GetFullPath(Path.Combine(_root, rel.Replace('/', Path.DirectorySeparatorChar)));
                    var rootWithSep = _root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

                    if ((!string.Equals(candidate, _root, StringComparison.OrdinalIgnoreCase) &&
                         !candidate.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase)) ||
                        !File.Exists(candidate))
                    {
                        var notFound = "HTTP/1.1 404 Not Found\r\nContent-Length: 9\r\nCache-Control: no-store\r\nConnection: close\r\n\r\nNot Found"u8.ToArray();
                        await stream.WriteAsync(notFound, _cts.Token).ConfigureAwait(false);
                        return;
                    }

                    var body = await File.ReadAllBytesAsync(candidate, _cts.Token).ConfigureAwait(false);
                    var mime = GetMimeType(Path.GetExtension(candidate));
                    var headerStr =
                        $"HTTP/1.1 200 OK\r\n" +
                        $"Content-Type: {mime}\r\n" +
                        $"Content-Length: {body.Length}\r\n" +
                        $"Cache-Control: no-store, no-cache, must-revalidate\r\n" +
                        $"Pragma: no-cache\r\n" +
                        $"Connection: close\r\n\r\n";
                    var headerBytes = Encoding.ASCII.GetBytes(headerStr);
                    await stream.WriteAsync(headerBytes, _cts.Token).ConfigureAwait(false);
                    if (method != "HEAD")
                    {
                        await stream.WriteAsync(body, _cts.Token).ConfigureAwait(false);
                    }
                }
                catch { }
            }
        }

        private static string GetMimeType(string ext) => ext.ToLowerInvariant() switch
        {
            ".html" or ".htm" => "text/html; charset=utf-8",
            ".js" or ".mjs" => "application/javascript; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".json" => "application/json; charset=utf-8",
            ".svg" => "image/svg+xml",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".ico" => "image/x-icon",
            ".wasm" => "application/wasm",
            ".mp3" => "audio/mpeg",
            ".wav" => "audio/wav",
            ".ogg" => "audio/ogg",
            ".woff2" => "font/woff2",
            ".woff" => "font/woff",
            ".ttf" => "font/ttf",
            ".txt" => "text/plain; charset=utf-8",
            _ => "application/octet-stream"
        };

        public void Dispose()
        {
            try { _cts.Cancel(); } catch { }
            try { _listener.Stop(); } catch { }
            _cts.Dispose();
        }
    }

    private static string SanitizeJsonLoneSurrogates(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return raw;
        StringBuilder? sb = null;
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < raw.Length && char.IsLowSurrogate(raw[i + 1]))
                {
                    sb?.Append(c).Append(raw[i + 1]);
                    i++;
                    continue;
                }
                sb ??= new StringBuilder(raw.Length).Append(raw, 0, i);
                sb.Append('\uFFFD');
            }
            else if (char.IsLowSurrogate(c))
            {
                sb ??= new StringBuilder(raw.Length).Append(raw, 0, i);
                sb.Append('\uFFFD');
            }
            else
            {
                sb?.Append(c);
            }
        }
        return sb?.ToString() ?? raw;
    }

    private static void CleanupStaleTempProfiles()
    {
        try
        {
            var tmp = Path.GetTempPath();
            foreach (var dir in Directory.GetDirectories(tmp, "strata_cdp_*"))
            {
                try
                {
                    if (DateTime.UtcNow - Directory.GetCreationTimeUtc(dir) > TimeSpan.FromMinutes(10))
                    {
                        Directory.Delete(dir, true);
                    }
                }
                catch { }
            }
        }
        catch { }
    }

    public int CleanupOrphanTestBrowsers()
    {
        try
        {
            const string script =
                "$procs = Get-CimInstance Win32_Process -Filter \"Name='msedge.exe'\" -ErrorAction SilentlyContinue | " +
                "Where-Object { $_.CommandLine -match 'strata_cdp_|edge-cdp|remote-debugging-port=' }; " +
                "$k = 0; foreach ($p in $procs) { try { Stop-Process -Id $p.ProcessId -Force -ErrorAction Stop; $k++ } catch {} }; " +
                "Write-Output $k";
            var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (proc is null) return 0;
            var output = proc.StandardOutput.ReadToEnd();
            if (!proc.WaitForExit(4000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
            }
            CleanupStaleTempProfiles();
            return int.TryParse(output.Trim(), out var count) ? count : 0;
        }
        catch
        {
            return 0;
        }
    }

    public void Dispose()
    {
        foreach (var bg in _backgroundTasks.Values)
        {
            try { bg.Cts.Cancel(); } catch { }
            try { bg.Proc.Kill(entireProcessTree: true); } catch { }
        }
        _backgroundTasks.Clear();
        foreach (var kv in _runningTasks)
        {
            try { kv.Value.Cts.Cancel(); } catch { }
            try { kv.Value.Proc.Kill(entireProcessTree: true); } catch { }
        }
        _runningTasks.Clear();
        foreach (var kv in _activeProcs)
        {
            try { kv.Value.Kill(entireProcessTree: true); } catch { }
            try { kv.Value.Dispose(); } catch { }
        }
        _activeProcs.Clear();
        CleanupStaleTempProfiles();
        _http.Dispose();
        _httpHandler.Dispose();
    }
}
