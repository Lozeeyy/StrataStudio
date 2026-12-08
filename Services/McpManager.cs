using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using StrataStudio.Models;

namespace StrataStudio.Services;

public sealed class McpManager : IDisposable
{
    private const int MaxToolResultChars = 8000;
    private readonly StorageService _storage;
    private readonly BuiltinToolsService _builtins;
    private readonly SemaphoreSlim _reloadGate = new(1, 1);
    private readonly Dictionary<string, McpStdioClient> _clients = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _enabledBuiltins = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string ServerName, string ToolName)> _toolMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<McpServerStatus> _statuses = [];
    private readonly object _stateLock = new();

    public event Action<List<McpServerStatus>>? OnStateChanged;
    public event Action<object>? OnTaskEvent;

    public McpManager(StorageService storage)
    {
        _storage = storage;
        _builtins = new BuiltinToolsService(storage);
        _builtins.OnTaskEvent += ev => OnTaskEvent?.Invoke(ev);
    }

    public bool CancelTask(string taskId) => _builtins.CancelTask(taskId);

    public int CleanupOrphanTestBrowsers() => _builtins.CleanupOrphanTestBrowsers();

    public List<McpServerStatus> GetStatuses()
    {
        lock (_stateLock) return [.. _statuses];
    }

    public McpConfigFile EnsureAndSyncConfig(List<ProjectItem> projects)
    {
        McpConfigFile config;
        if (File.Exists(_storage.McpConfigPath))
        {
            try
            {
                var json = File.ReadAllText(_storage.McpConfigPath, Encoding.UTF8);
                config = JsonSerializer.Deserialize<McpConfigFile>(json, StorageService.JsonOptions) ?? new McpConfigFile();
            }
            catch
            {
                config = new McpConfigFile();
            }
        }
        else
        {
            config = new McpConfigFile();
        }

        var nodeExe = FindNodeExecutable();
        var pythonExe = FindPythonExecutable();

        var fsScript = Path.Combine(_storage.McpServersDir, "node_modules", "@modelcontextprotocol", "server-filesystem", "dist", "index.js");
        var memScript = Path.Combine(_storage.McpServersDir, "node_modules", "@modelcontextprotocol", "server-memory", "dist", "index.js");
        var memFile = Path.Combine(_storage.StudioDir, "memory.json");

        if (!config.McpServers.ContainsKey("filesystem") && File.Exists(fsScript))
        {
            config.McpServers["filesystem"] = new McpServerEntry
            {
                Command = nodeExe,
                Args = [fsScript]
            };
        }

        if (!config.McpServers.ContainsKey("fetch") && !string.IsNullOrEmpty(pythonExe))
        {
            config.McpServers["fetch"] = new McpServerEntry
            {
                Command = pythonExe,
                Args = ["-m", "mcp_server_fetch"]
            };
        }

        if (!config.McpServers.ContainsKey("memory") && File.Exists(memScript))
        {
            config.McpServers["memory"] = new McpServerEntry
            {
                Command = nodeExe,
                Args = [memScript],
                Env = new Dictionary<string, string> { ["MEMORY_FILE_PATH"] = memFile }
            };
        }

        // Sync filesystem allowed roots with DefaultWorkspaceDir + all existing project folders
        if (config.McpServers.TryGetValue("filesystem", out var fsEntry))
        {
            var scriptArg = fsEntry.Args.FirstOrDefault() ?? fsScript;
            var roots = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void AddRoot(string dir)
            {
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return;
                var full = Path.GetFullPath(dir);
                if (seen.Add(full)) roots.Add(full);
            }

            AddRoot(_storage.DefaultWorkspaceDir);
            foreach (var proj in projects)
            {
                AddRoot(proj.FolderPath);
            }

            fsEntry.Args = [scriptArg, .. roots];
        }

        if (config.McpServers.TryGetValue("fetch", out var fetchEntry) &&
            !fetchEntry.Args.Any(a => a.Equals("--timeout-ms", StringComparison.OrdinalIgnoreCase)))
        {
            fetchEntry.Args.Add("--timeout-ms");
            fetchEntry.Args.Add("20000");
        }

        File.WriteAllText(
            _storage.McpConfigPath,
            JsonSerializer.Serialize(config, StorageService.JsonOptions),
            new UTF8Encoding(false));

        return config;
    }

    public async Task<List<McpServerStatus>> ReloadAsync(StudioSettings settings, List<ProjectItem> projects)
    {
        await _reloadGate.WaitAsync();
        try
        {
            StopAllClients();

            var config = EnsureAndSyncConfig(projects);
            var disabled = new HashSet<string>(settings.DisabledMcpServers ?? [], StringComparer.OrdinalIgnoreCase);

            var tasks = config.McpServers.Select(async kv =>
            {
                var name = kv.Key;
                var entry = kv.Value;

                if (disabled.Contains(name))
                {
                    return new McpServerStatus
                    {
                        Name = name,
                        Enabled = false,
                        State = "disabled",
                        ToolCount = 0,
                        Tools = []
                    };
                }

                var client = new McpStdioClient(name, entry);
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    var rawTools = await client.StartAndListToolsAsync(cts.Token);
                    var mappedTools = rawTools.Select(t => new McpToolInfo
                    {
                        QualifiedName = SanitizeToolName($"{name}__{t.Name}"),
                        ServerName = name,
                        ToolName = t.Name,
                        Description = t.Description,
                        InputSchema = t.InputSchema
                    }).ToList();

                    lock (_stateLock)
                    {
                        _clients[name] = client;
                        foreach (var mt in mappedTools)
                        {
                            _toolMap[mt.QualifiedName] = (name, mt.ToolName);
                        }
                    }

                    return new McpServerStatus
                    {
                        Name = name,
                        Enabled = true,
                        State = "ready",
                        ToolCount = mappedTools.Count,
                        Tools = mappedTools
                    };
                }
                catch (Exception ex)
                {
                    client.Dispose();
                    return new McpServerStatus
                    {
                        Name = name,
                        Enabled = true,
                        State = "error",
                        ToolCount = 0,
                        Error = ex.Message,
                        Tools = []
                    };
                }
            }).ToList();

            var builtinStatuses = _builtins.GetStatuses(disabled);
            lock (_stateLock)
            {
                _enabledBuiltins.Clear();
                foreach (var bs in builtinStatuses)
                {
                    if (!bs.Enabled) continue;
                    _enabledBuiltins.Add(bs.Name);
                    foreach (var mt in bs.Tools)
                    {
                        _toolMap[mt.QualifiedName] = (bs.Name, mt.ToolName);
                    }
                }
            }

            var results = await Task.WhenAll(tasks);
            var priority = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            {
                ["shell"] = 0,
                ["code"] = 1,
                ["filesystem"] = 2,
                ["web"] = 3,
                ["fetch"] = 4,
                ["memory"] = 5
            };
            var ordered = builtinStatuses
                .Concat(results)
                .OrderBy(r => priority.TryGetValue(r.Name, out var p) ? p : 99)
                .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            lock (_stateLock)
            {
                _statuses.Clear();
                _statuses.AddRange(ordered);
            }

            OnStateChanged?.Invoke(ordered);
            return ordered;
        }
        finally
        {
            _reloadGate.Release();
        }
    }

    public async Task<McpCallResult> CallToolAsync(string qualifiedName, JsonElement arguments, string? defaultCwd = null, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        McpStdioClient? client = null;
        string serverName;
        string toolName;
        bool builtinEnabled = false;

        lock (_stateLock)
        {
            if (_toolMap.TryGetValue(qualifiedName, out var mapped))
            {
                serverName = mapped.ServerName;
                toolName = mapped.ToolName;
                _clients.TryGetValue(serverName, out client);
                builtinEnabled = _enabledBuiltins.Contains(serverName);
            }
            else
            {
                var bareMatches = _toolMap.Values
                    .Where(v => string.Equals(v.ToolName, qualifiedName, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (bareMatches.Count == 1)
                {
                    serverName = bareMatches[0].ServerName;
                    toolName = bareMatches[0].ToolName;
                    _clients.TryGetValue(serverName, out client);
                    builtinEnabled = _enabledBuiltins.Contains(serverName);
                }
                else
                {
                    var sep = qualifiedName.IndexOf("__", StringComparison.Ordinal);
                    if (sep <= 0)
                    {
                        return new McpCallResult { Content = $"Unknown tool: {qualifiedName}", IsError = true, DurationMs = sw.ElapsedMilliseconds };
                    }
                    serverName = qualifiedName[..sep];
                    toolName = qualifiedName[(sep + 2)..];
                    _clients.TryGetValue(serverName, out client);
                    builtinEnabled = _enabledBuiltins.Contains(serverName);
                }
            }
        }

        if (_builtins.IsBuiltInServer(serverName))
        {
            if (!builtinEnabled)
            {
                return new McpCallResult
                {
                    Content = $"Built-in tool server '{serverName}' is disabled.",
                    IsError = true,
                    DurationMs = sw.ElapsedMilliseconds
                };
            }
            return await _builtins.CallToolAsync(serverName, toolName, arguments, defaultCwd, ct);
        }

        if (client is null)
        {
            return new McpCallResult
            {
                Content = $"MCP server for '{qualifiedName}' is not running.",
                IsError = true,
                DurationMs = sw.ElapsedMilliseconds
            };
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));
            var (text, isErr) = await client.CallToolAsync(toolName, arguments, timeoutCts.Token);
            if (text.Length > MaxToolResultChars)
            {
                text = text[..MaxToolResultChars] + $"\n\n... [output truncated to {MaxToolResultChars} chars to keep context compact]";
            }
            if (isErr &&
                string.Equals(serverName, "fetch", StringComparison.OrdinalIgnoreCase) &&
                (text.Contains("robots.txt", StringComparison.OrdinalIgnoreCase) ||
                 text.Contains("403", StringComparison.OrdinalIgnoreCase) ||
                 text.Contains("404", StringComparison.OrdinalIgnoreCase)))
            {
                text += "\n[Hint: Use web__search to find accessible verified URLs or official docs/APIs instead of guessing URLs or retrying blocked domains.]";
            }
            sw.Stop();
            return new McpCallResult { Content = text, IsError = isErr, DurationMs = sw.ElapsedMilliseconds };
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new McpCallResult { Content = $"Tool execution error: {ex.Message}", IsError = true, DurationMs = sw.ElapsedMilliseconds };
        }
    }

    private void StopAllClients()
    {
        List<McpStdioClient> toDispose;
        lock (_stateLock)
        {
            toDispose = [.. _clients.Values];
            _clients.Clear();
            _enabledBuiltins.Clear();
            _toolMap.Clear();
        }

        foreach (var c in toDispose)
        {
            try { c.Dispose(); } catch { }
        }
    }

    public void Dispose()
    {
        StopAllClients();
        _builtins.Dispose();
        _reloadGate.Dispose();
    }

    private static string SanitizeToolName(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            sb.Append(char.IsLetterOrDigit(ch) || ch == '_' || ch == '-' ? ch : '_');
        }
        return sb.ToString();
    }

    private static string FindNodeExecutable()
    {
        var standard = @"C:\Program Files\nodejs\node.exe";
        if (File.Exists(standard)) return standard;
        return FindOnPath("node.exe") ?? "node";
    }

    private static string? FindPythonExecutable()
    {
        var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var pyCoreDir = Path.Combine(localApp, "Python");
        if (Directory.Exists(pyCoreDir))
        {
            var candidate = Directory.GetFiles(pyCoreDir, "python.exe", SearchOption.AllDirectories)
                .OrderByDescending(p => p, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
            if (!string.IsNullOrEmpty(candidate)) return candidate;
        }

        var programsPy = Path.Combine(localApp, "Programs", "Python");
        if (Directory.Exists(programsPy))
        {
            var candidate = Directory.GetFiles(programsPy, "python.exe", SearchOption.AllDirectories)
                .OrderByDescending(p => p, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
            if (!string.IsNullOrEmpty(candidate)) return candidate;
        }

        return FindOnPath("python.exe");
    }

    private static string? FindOnPath(string exeName)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (dir.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase)) continue;
            var full = Path.Combine(dir, exeName);
            if (File.Exists(full)) return full;
        }
        return null;
    }

    private sealed class McpStdioClient : IDisposable
    {
        private readonly string _name;
        private readonly McpServerEntry _entry;
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
        private readonly StringBuilder _stderrTail = new();
        private Process? _proc;
        private int _nextId;
        private Task? _readerTask;

        public McpStdioClient(string name, McpServerEntry entry)
        {
            _name = name;
            _entry = entry;
        }

        public async Task<List<(string Name, string Description, JsonElement InputSchema)>> StartAndListToolsAsync(CancellationToken ct)
        {
            var psi = new ProcessStartInfo
            {
                FileName = _entry.Command,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            foreach (var arg in _entry.Args) psi.ArgumentList.Add(arg);
            if (_entry.Env is not null)
            {
                foreach (var kv in _entry.Env) psi.Environment[kv.Key] = kv.Value;
            }

            _proc = new Process { StartInfo = psi };
            if (!_proc.Start()) throw new InvalidOperationException($"Failed to launch {_entry.Command}");

            _proc.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is null) return;
                lock (_stderrTail)
                {
                    if (_stderrTail.Length > 2000) _stderrTail.Clear();
                    _stderrTail.AppendLine(e.Data);
                }
            };
            _proc.BeginErrorReadLine();

            _readerTask = Task.Run(() => ReadLoopAsync(_proc.StandardOutput), CancellationToken.None);

            await SendRequestAsync("initialize", new
            {
                protocolVersion = "2024-11-05",
                capabilities = new { },
                clientInfo = new { name = "StrataStudio", version = "1.0.0" }
            }, ct);

            await SendNotificationAsync("notifications/initialized", ct);

            var toolsResp = await SendRequestAsync("tools/list", new { }, ct);
            var tools = new List<(string, string, JsonElement)>();
            if (toolsResp.TryGetProperty("tools", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    var tName = item.GetProperty("name").GetString() ?? "";
                    var desc = item.TryGetProperty("description", out var d) ? (d.GetString() ?? "") : "";
                    var schema = item.TryGetProperty("inputSchema", out var s)
                        ? s.Clone()
                        : JsonDocument.Parse("{\"type\":\"object\",\"properties\":{}}").RootElement;
                    tools.Add((tName, desc, schema));
                }
            }
            return tools;
        }

        public async Task<(string Text, bool IsError)> CallToolAsync(string toolName, JsonElement arguments, CancellationToken ct)
        {
            var resp = await SendRequestAsync("tools/call", new { name = toolName, arguments }, ct);
            var isErr = resp.TryGetProperty("isError", out var errProp) && errProp.ValueKind == JsonValueKind.True;

            var sb = new StringBuilder();
            if (resp.TryGetProperty("content", out var contentArr) && contentArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var block in contentArr.EnumerateArray())
                {
                    if (block.TryGetProperty("text", out var txt))
                    {
                        if (sb.Length > 0) sb.AppendLine();
                        sb.Append(txt.GetString());
                    }
                    else
                    {
                        if (sb.Length > 0) sb.AppendLine();
                        sb.Append(block.GetRawText());
                    }
                }
            }
            else
            {
                sb.Append(resp.GetRawText());
            }

            return (sb.ToString(), isErr);
        }

        private async Task<JsonElement> SendRequestAsync(string method, object @params, CancellationToken ct)
        {
            if (_proc is null || _proc.HasExited)
            {
                throw new InvalidOperationException($"MCP server '{_name}' is not running. {GetStderr()}");
            }

            var id = Interlocked.Increment(ref _nextId);
            var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = tcs;

            var payload = JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params });

            await _writeLock.WaitAsync(ct);
            try
            {
                await _proc.StandardInput.WriteLineAsync(payload);
                await _proc.StandardInput.FlushAsync(ct);
            }
            finally
            {
                _writeLock.Release();
            }

            using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
            return await tcs.Task;
        }

        private async Task SendNotificationAsync(string method, CancellationToken ct)
        {
            if (_proc is null || _proc.HasExited) return;
            var payload = JsonSerializer.Serialize(new { jsonrpc = "2.0", method });
            await _writeLock.WaitAsync(ct);
            try
            {
                await _proc.StandardInput.WriteLineAsync(payload);
                await _proc.StandardInput.FlushAsync(ct);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        private async Task ReadLoopAsync(StreamReader reader)
        {
            try
            {
                while (true)
                {
                    var line = await reader.ReadLineAsync();
                    if (line is null) break;
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        var root = doc.RootElement;
                        if (!root.TryGetProperty("id", out var idProp) || idProp.ValueKind != JsonValueKind.Number)
                        {
                            continue;
                        }
                        var id = idProp.GetInt32();
                        if (!_pending.TryRemove(id, out var tcs)) continue;

                        if (root.TryGetProperty("error", out var errObj))
                        {
                            var msg = errObj.TryGetProperty("message", out var m) ? m.GetString() : errObj.GetRawText();
                            tcs.TrySetException(new InvalidOperationException(msg ?? "MCP error"));
                        }
                        else if (root.TryGetProperty("result", out var resultObj))
                        {
                            tcs.TrySetResult(resultObj.Clone());
                        }
                        else
                        {
                            tcs.TrySetResult(default);
                        }
                    }
                    catch
                    {
                        // Ignore non-JSON lines emitted by noisy packages
                    }
                }
            }
            catch { }
            finally
            {
                foreach (var kv in _pending)
                {
                    if (_pending.TryRemove(kv.Key, out var tcs))
                    {
                        tcs.TrySetException(new InvalidOperationException($"MCP server '{_name}' closed unexpectedly. {GetStderr()}"));
                    }
                }
            }
        }

        private string GetStderr()
        {
            lock (_stderrTail) return _stderrTail.ToString().Trim();
        }

        public void Dispose()
        {
            try
            {
                if (_proc is { HasExited: false }) _proc.Kill(entireProcessTree: true);
            }
            catch { }
            _proc?.Dispose();
            _writeLock.Dispose();
        }
    }
}
