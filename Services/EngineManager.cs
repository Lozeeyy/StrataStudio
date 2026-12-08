using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;
using StrataStudio.Models;

namespace StrataStudio.Services;

public sealed class EngineManager : IDisposable
{
    private readonly StorageService _storage;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(2) };
    private readonly object _logLock = new();
    private readonly Queue<string> _logs = new();
    private const int MaxLogs = 300;

    private Process? _process;
    private EngineStatus _status = new();

    public event Action<EngineStatus>? OnStatusChanged;
    public event Action<string>? OnLogLine;
    public event Action<object>? OnLlamaInstallProgress;

    public string ExecutablePath { get; }
    public string LlamaDir { get; }
    public int Port { get; }

    public EngineManager(StorageService storage, int port = 8080)
    {
        _storage = storage;
        Port = port;
        var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        ExecutablePath = Path.Combine(localApp, "Programs", "RustingStrata", "rustingstrata.exe");
        LlamaDir = Path.Combine(localApp, "Programs", "LlamaCpp");
        _status.LlamaCppInstalled = LlamaServerPath is not null;
    }

    public string? LlamaServerPath => FindBinary("llama-server.exe");
    public string? LlamaCliPath => FindBinary("llama-cli.exe");
    public bool IsLlamaCppInstalled => LlamaServerPath is not null;
    public EngineStatus CurrentStatus => _status;

    private string? FindBinary(string exeName)
    {
        var inLocal = Path.Combine(LlamaDir, exeName);
        if (File.Exists(inLocal)) return inLocal;

        if (Directory.Exists(LlamaDir))
        {
            var nested = Directory.GetFiles(LlamaDir, exeName, SearchOption.AllDirectories).FirstOrDefault();
            if (!string.IsNullOrEmpty(nested)) return nested;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var candidate = Path.Combine(dir, exeName);
                if (File.Exists(candidate)) return candidate;
            }
            catch { }
        }
        return null;
    }

    public string ResolveBackend(UnifiedPreset preset)
    {
        var req = (preset.EngineBackend ?? "auto").Trim().ToLowerInvariant();
        if (req == "rustingstrata") return "rustingstrata";
        if (req == "llamacpp") return "llamacpp";

        var info = GgufInspector.Inspect(preset.ModelPath);
        if (GgufInspector.IsRustingStrataSupported(info, preset.ModelPath))
        {
            if (File.Exists(ExecutablePath)) return "rustingstrata";
            if (IsLlamaCppInstalled) return "llamacpp";
            return "rustingstrata";
        }
        return "llamacpp";
    }

    public List<string> GetLogsSnapshot()
    {
        lock (_logLock) return [.. _logs];
    }

    public static bool NeedsEngineRestart(UnifiedPreset? current, UnifiedPreset next)
    {
        if (current is null) return true;
        return !string.Equals(current.EngineBackend ?? "auto", next.EngineBackend ?? "auto", StringComparison.OrdinalIgnoreCase)
               || !string.Equals(current.ModelPath, next.ModelPath, StringComparison.OrdinalIgnoreCase)
               || current.Ctx != next.Ctx
               || !string.Equals(current.Kv, next.Kv, StringComparison.OrdinalIgnoreCase)
               || current.Threads != next.Threads
               || current.Mtp != next.Mtp
               || current.Chunk != next.Chunk
               || current.ShortThreshold != next.ShortThreshold
               || current.CacheRam != next.CacheRam
               || current.VramMargin != next.VramMargin
               || !string.Equals(current.ReasoningEffort, next.ReasoningEffort, StringComparison.OrdinalIgnoreCase);
    }

    public async Task<EngineStatus> StartWithPresetAsync(UnifiedPreset preset, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (string.IsNullOrWhiteSpace(preset.ModelPath) || !File.Exists(preset.ModelPath))
            {
                return SetStatus(new EngineStatus
                {
                    State = "error",
                    ActivePresetId = preset.Id,
                    LlamaCppInstalled = IsLlamaCppInstalled,
                    Error = "Selected model GGUF file was not found. Open Presets or Explore Models to choose one."
                });
            }

            var backend = ResolveBackend(preset);
            var modelName = Path.GetFileNameWithoutExtension(preset.ModelPath);

            if (backend == "rustingstrata" && !File.Exists(ExecutablePath))
            {
                return SetStatus(new EngineStatus
                {
                    State = "error",
                    EngineBackend = backend,
                    LlamaCppInstalled = IsLlamaCppInstalled,
                    ActivePresetId = preset.Id,
                    ActiveModelName = modelName,
                    Error = "No local inference runtime is installed yet. Click 'Explore' → 'Install llama.cpp' for 1-click setup."
                });
            }

            if (backend == "llamacpp" && LlamaServerPath is null)
            {
                return SetStatus(new EngineStatus
                {
                    State = "error",
                    EngineBackend = backend,
                    LlamaCppInstalled = false,
                    ActivePresetId = preset.Id,
                    ActiveModelName = modelName,
                    Error = "This GGUF architecture requires the universal llama.cpp engine. Click 'Explore' → 'Install llama.cpp' (or set Backend in Presets) for 1-click setup."
                });
            }

            await StopInternalAsync();

            string exeToRun;
            string argsToRun;
            string workDir;

            if (backend == "llamacpp")
            {
                exeToRun = LlamaServerPath!;
                workDir = Path.GetDirectoryName(exeToRun) ?? LlamaDir;
                var kvType = MapLlamaKv(preset.Kv);
                var mmproj = FindSiblingMmproj(preset.ModelPath);
                var mmprojArg = !string.IsNullOrEmpty(mmproj) ? $" --mmproj \"{mmproj}\"" : "";
                var threads = Math.Max(2, preset.Threads);
                argsToRun = $"-m \"{preset.ModelPath}\" --host 127.0.0.1 --port {Port} -c {preset.Ctx} -t {threads} -ngl 99 --flash-attn on --jinja --metrics --cache-type-k {kvType} --cache-type-v {kvType}{mmprojArg}";
                AppendLog($"[studio] Starting llama.cpp (universal) with preset '{preset.Name}': {exeToRun} {argsToRun}");
            }
            else
            {
                exeToRun = ExecutablePath;
                workDir = Path.GetDirectoryName(ExecutablePath) ?? _storage.StrataDataDir;
                var tomlPath = _storage.WritePresetToml(preset);
                argsToRun = $"serve --preset \"{tomlPath}\" --addr 127.0.0.1:{Port} --cors-origin \"*\"";
                AppendLog($"[studio] Starting rustingstrata.exe with preset '{preset.Name}' ({tomlPath})");
            }

            SetStatus(new EngineStatus
            {
                State = "starting",
                EngineBackend = backend,
                LlamaCppInstalled = IsLlamaCppInstalled,
                ActivePresetId = preset.Id,
                ActiveModelName = modelName,
                Ctx = preset.Ctx,
                Kv = preset.Kv,
                Threads = preset.Threads,
                Mtp = preset.Mtp,
                ReasoningEffort = preset.ReasoningEffort
            });

            var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = exeToRun,
                    Arguments = argsToRun,
                    WorkingDirectory = workDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                },
                EnableRaisingEvents = true
            };

            proc.OutputDataReceived += (_, e) =>
            {
                if (e.Data is not null) AppendLog(e.Data);
            };
            proc.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is not null) AppendLog(e.Data);
            };
            proc.Exited += (_, _) =>
            {
                if (ReferenceEquals(_process, proc) && _status.State is "running" or "starting")
                {
                    SetStatus(new EngineStatus
                    {
                        State = "stopped",
                        EngineBackend = backend,
                        LlamaCppInstalled = IsLlamaCppInstalled,
                        ActivePresetId = preset.Id,
                        ActiveModelName = modelName,
                        Ctx = preset.Ctx,
                        Kv = preset.Kv,
                        Threads = preset.Threads,
                        Mtp = preset.Mtp,
                        ReasoningEffort = preset.ReasoningEffort
                    });
                }
            };

            if (!proc.Start())
            {
                return SetStatus(new EngineStatus
                {
                    State = "error",
                    EngineBackend = backend,
                    LlamaCppInstalled = IsLlamaCppInstalled,
                    ActivePresetId = preset.Id,
                    ActiveModelName = modelName,
                    Error = $"Failed to start {Path.GetFileName(exeToRun)}."
                });
            }

            _process = proc;
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            var deadline = DateTime.UtcNow.AddSeconds(90);
            while (DateTime.UtcNow < deadline && !cancellationToken.IsCancellationRequested)
            {
                if (proc.HasExited)
                {
                    var tail = GetLogsSnapshot().TakeLast(4);
                    var msg = $"Engine exited with code {proc.ExitCode}. {string.Join(" | ", tail)}";
                    return SetStatus(new EngineStatus
                    {
                        State = "error",
                        EngineBackend = backend,
                        LlamaCppInstalled = IsLlamaCppInstalled,
                        ActivePresetId = preset.Id,
                        ActiveModelName = modelName,
                        Error = msg
                    });
                }

                try
                {
                    using var resp = await _http.GetAsync($"http://127.0.0.1:{Port}/health", cancellationToken);
                    if (resp.IsSuccessStatusCode)
                    {
                        return SetStatus(new EngineStatus
                        {
                            State = "running",
                            EngineBackend = backend,
                            LlamaCppInstalled = IsLlamaCppInstalled,
                            ActivePresetId = preset.Id,
                            ActiveModelName = modelName,
                            Ctx = preset.Ctx,
                            Kv = preset.Kv,
                            Threads = preset.Threads,
                            Mtp = preset.Mtp,
                            ReasoningEffort = preset.ReasoningEffort,
                            Pid = proc.Id
                        });
                    }
                }
                catch
                {
                    // Still loading weights/GPU kernels
                }

                await Task.Delay(500, cancellationToken);
            }

            return SetStatus(new EngineStatus
            {
                State = "error",
                EngineBackend = backend,
                LlamaCppInstalled = IsLlamaCppInstalled,
                ActivePresetId = preset.Id,
                ActiveModelName = modelName,
                Error = $"Timed out waiting for {Path.GetFileName(exeToRun)} /health endpoint."
            });
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<object> InstallLlamaCppAsync(string? gpuName = null, CancellationToken ct = default)
    {
        void Emit(int pct, string stage, bool done = false, bool ok = false)
        {
            try { OnLlamaInstallProgress?.Invoke(new { pct, stage, done, ok }); } catch { }
        }

        Emit(5, "Querying latest llama.cpp Windows release on GitHub...");
        using var dlHttp = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        dlHttp.DefaultRequestHeaders.UserAgent.ParseAdd("StrataStudio/1.0");

        var releaseJson = await dlHttp.GetStringAsync("https://api.github.com/repos/ggml-org/llama.cpp/releases/latest", ct);
        using var doc = JsonDocument.Parse(releaseJson);
        var tag = doc.RootElement.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? "latest" : "latest";

        var assets = doc.RootElement.GetProperty("assets").EnumerateArray().ToList();
        string? FindAssetUrl(params string[] patterns)
        {
            foreach (var pat in patterns)
            {
                var hit = assets.FirstOrDefault(a =>
                {
                    var name = a.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                    return name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                           name.Contains(pat, StringComparison.OrdinalIgnoreCase);
                });
                if (hit.ValueKind == JsonValueKind.Object && hit.TryGetProperty("browser_download_url", out var uEl))
                {
                    return uEl.GetString();
                }
            }
            return null;
        }

        var gLower = (gpuName ?? "").ToLowerInvariant();
        string? mainUrl;
        if (gLower.Contains("nvidia") || gLower.Contains("geforce") || gLower.Contains("rtx") || gLower.Contains("gtx"))
        {
            mainUrl = FindAssetUrl("bin-win-cuda-cu12.4-x64", "bin-win-cuda-12.4-x64", "bin-win-cuda-cu12", "bin-win-vulkan-x64", "bin-win-avx2-x64");
        }
        else if (gLower.Contains("amd") || gLower.Contains("radeon") || gLower.Contains("intel") || gLower.Contains("arc"))
        {
            mainUrl = FindAssetUrl("bin-win-vulkan-x64", "bin-win-avx2-x64");
        }
        else
        {
            mainUrl = FindAssetUrl("bin-win-avx2-x64", "bin-win-vulkan-x64");
        }
        if (string.IsNullOrEmpty(mainUrl))
        {
            throw new InvalidOperationException("No compatible Windows x64 zip found in the latest llama.cpp release.");
        }

        var urls = new List<(string Label, string Url)> { ($"llama.cpp ({tag})", mainUrl) };
        if (mainUrl.Contains("cuda", StringComparison.OrdinalIgnoreCase))
        {
            var cudartUrl = FindAssetUrl("cudart-llama-bin-win-cu12.4-x64", "cudart-llama-bin-win-cu12");
            if (!string.IsNullOrEmpty(cudartUrl))
            {
                urls.Add(("CUDA runtime DLLs", cudartUrl));
            }
        }

        Directory.CreateDirectory(LlamaDir);
        var tempZipDir = Path.Combine(_storage.StudioDir, "temp_llama");
        Directory.CreateDirectory(tempZipDir);

        try
        {
            for (var i = 0; i < urls.Count; i++)
            {
                var (label, url) = urls[i];
                var zipPath = Path.Combine(tempZipDir, $"pkg_{i}.zip");
                Emit(12 + i * 35, $"Downloading {label}...");

                using var resp = await dlHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                resp.EnsureSuccessStatusCode();
                var total = resp.Content.Headers.ContentLength ?? 0;

                await using (var src = await resp.Content.ReadAsStreamAsync(ct))
                await using (var dst = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    var buf = new byte[65536];
                    long readTotal = 0;
                    int n;
                    var lastPct = -1;
                    while ((n = await src.ReadAsync(buf, ct)) > 0)
                    {
                        await dst.WriteAsync(buf.AsMemory(0, n), ct);
                        readTotal += n;
                        if (total > 0)
                        {
                            var frac = (double)readTotal / total;
                            var pct = 12 + i * 35 + (int)(frac * 32);
                            if (pct != lastPct)
                            {
                                lastPct = pct;
                                Emit(pct, $"Downloading {label} ({readTotal / 1048576.0:F1} / {total / 1048576.0:F1} MB)...");
                            }
                        }
                    }
                }

                Emit(45 + i * 35, $"Extracting {label}...");
                ZipFile.ExtractToDirectory(zipPath, LlamaDir, overwriteFiles: true);
            }
        }
        finally
        {
            try { Directory.Delete(tempZipDir, true); } catch { }
        }

        var installedExe = LlamaServerPath;
        if (string.IsNullOrEmpty(installedExe))
        {
            throw new FileNotFoundException("llama-server.exe was not found after extracting archive.");
        }

        SetStatus(new EngineStatus
        {
            State = _status.State,
            EngineBackend = _status.EngineBackend,
            LlamaCppInstalled = true,
            ActivePresetId = _status.ActivePresetId,
            ActiveModelName = _status.ActiveModelName,
            Ctx = _status.Ctx,
            Kv = _status.Kv,
            Threads = _status.Threads,
            Mtp = _status.Mtp,
            ReasoningEffort = _status.ReasoningEffort,
            Pid = _status.Pid,
            Error = _status.Error
        });

        Emit(100, $"Installed llama.cpp {tag} ready ({installedExe})", done: true, ok: true);
        return new { installed = true, path = installedExe, tag };
    }

    public void UpdateActivePresetMetadata(UnifiedPreset preset)
    {
        if (_status.State != "running") return;
        SetStatus(new EngineStatus
        {
            State = _status.State,
            EngineBackend = _status.EngineBackend,
            LlamaCppInstalled = IsLlamaCppInstalled,
            ActivePresetId = preset.Id,
            ActiveModelName = Path.GetFileNameWithoutExtension(preset.ModelPath),
            Ctx = preset.Ctx,
            Kv = preset.Kv,
            Threads = preset.Threads,
            Mtp = preset.Mtp,
            ReasoningEffort = preset.ReasoningEffort,
            Pid = _status.Pid
        });
    }

    public async Task<EngineStatus> StopAsync()
    {
        await _gate.WaitAsync();
        try
        {
            await StopInternalAsync();
            return SetStatus(new EngineStatus
            {
                State = "stopped",
                EngineBackend = _status.EngineBackend,
                LlamaCppInstalled = IsLlamaCppInstalled,
                ActivePresetId = _status.ActivePresetId,
                ActiveModelName = _status.ActiveModelName,
                Ctx = _status.Ctx,
                Kv = _status.Kv,
                Threads = _status.Threads,
                Mtp = _status.Mtp,
                ReasoningEffort = _status.ReasoningEffort
            });
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task StopInternalAsync()
    {
        if (_process is not null)
        {
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                    await _process.WaitForExitAsync();
                }
            }
            catch { }
            finally
            {
                _process.Dispose();
                _process = null;
            }
        }

        foreach (var procName in new[] { "rustingstrata", "llama-server" })
        {
            foreach (var existing in Process.GetProcessesByName(procName))
            {
                try
                {
                    if (!existing.HasExited)
                    {
                        existing.Kill(entireProcessTree: true);
                        existing.WaitForExit(3000);
                    }
                }
                catch { }
                finally
                {
                    existing.Dispose();
                }
            }
        }
    }

    private static string MapLlamaKv(string kv) => (kv ?? "q8").Trim().ToLowerInvariant() switch
    {
        "f16" => "f16",
        "q4" or "q2" or "turbo4" => "q4_0",
        _ => "q8_0"
    };

    private static string? FindSiblingMmproj(string modelPath)
    {
        var dir = Path.GetDirectoryName(modelPath);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return null;
        return Directory.GetFiles(dir, "mmproj*.gguf").FirstOrDefault();
    }

    private void AppendLog(string line)
    {
        lock (_logLock)
        {
            _logs.Enqueue(line);
            while (_logs.Count > MaxLogs) _logs.Dequeue();
        }
        OnLogLine?.Invoke(line);
    }

    private EngineStatus SetStatus(EngineStatus status)
    {
        _status = status;
        OnStatusChanged?.Invoke(status);
        return status;
    }

    public void Dispose()
    {
        try
        {
            if (_process is { HasExited: false })
            {
                _process.Kill(entireProcessTree: true);
            }
        }
        catch { }
        _process?.Dispose();
        _http.Dispose();
        _gate.Dispose();
    }
}
