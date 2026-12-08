using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using StrataStudio.Models;
using StrataStudio.Services;

namespace StrataStudio;

public sealed partial class MainForm : Form
{
    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private readonly StorageService _storage = new();
    private readonly HardwareMonitor _hardware = new();
    private readonly EngineManager _engine;
    private readonly McpManager _mcp;
    private readonly ModelOptimizerService _optimizer;
    private readonly ModelHubService _modelHub;
    private readonly WebView2 _webView = new();

    private List<UnifiedPreset> _presets = [];
    private StudioSettings _settings = new();
    private List<ProjectItem> _projects = [];
    private List<ChatSession> _chats = [];

    public MainForm()
    {
        Text = "Strata Studio";
        Width = 1440;
        Height = 920;
        MinimumSize = new Size(1060, 680);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(12, 14, 20);
        try
        {
            var icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "strata.ico");
            if (File.Exists(icoPath))
                Icon = new Icon(icoPath);
            else
                Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        }
        catch { }

        _presets = _storage.LoadPresets();
        _settings = _storage.LoadSettings(_presets);
        _projects = _storage.LoadProjects();
        _chats = _storage.LoadChats();
        _engine = new EngineManager(_storage, _settings.Port);
        _mcp = new McpManager(_storage);
        _optimizer = new ModelOptimizerService(_storage, _hardware, _engine);
        _modelHub = new ModelHubService(_storage, _hardware);

        _webView.Dock = DockStyle.Fill;
        _webView.DefaultBackgroundColor = Color.FromArgb(12, 14, 20);
        Controls.Add(_webView);

        _engine.OnStatusChanged += status => PostEvent("engineStatus", status);
        _engine.OnLogLine += line => PostEvent("engineLog", line);
        _engine.OnLlamaInstallProgress += ev => PostEvent("llamaInstallEvent", ev);
        _mcp.OnStateChanged += mcpState => PostEvent("mcpState", mcpState);
        _mcp.OnTaskEvent += ev => PostEvent("taskEvent", ev);
        _optimizer.OnProgress += ev => PostEvent("optimizerEvent", ev);
        _modelHub.OnDownloadProgress += ev => PostEvent("modelDownloadEvent", ev);

        Load += async (_, _) => await InitializeAsync();
        FormClosing += (_, _) =>
        {
            _storage.FlushPendingSaves();
            _modelHub.Dispose();
            _optimizer.Dispose();
            _mcp.Dispose();
            _engine.Dispose();
        };
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        var dark = 1;
        _ = DwmSetWindowAttribute(Handle, 20, ref dark, sizeof(int));
    }

    private async Task InitializeAsync()
    {
        try
        {
            var userDataFolder = Path.Combine(_storage.StudioDir, "webview2");
            Directory.CreateDirectory(userDataFolder);
            var env = await CoreWebView2Environment.CreateAsync(null, userDataFolder);
            await _webView.EnsureCoreWebView2Async(env);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Strata Studio requires the Microsoft Edge WebView2 Runtime to run.\n\nInstall it from Microsoft and relaunch Strata Studio.\n\nDetails: {ex.Message}",
                "Strata Studio — WebView2 Required",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            Close();
            return;
        }

        var wwwroot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        _webView.CoreWebView2.SetVirtualHostNameToFolderMapping(
            "stratastudio.local",
            wwwroot,
            CoreWebView2HostResourceAccessKind.Allow);

        _webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = true;
        _webView.CoreWebView2.Settings.IsStatusBarEnabled = false;
        _webView.CoreWebView2.WebMessageReceived += HandleWebMessageAsync;
        _webView.CoreWebView2.Navigate("https://stratastudio.local/index.html");

        var active = GetActivePreset();
        if (active is not null)
        {
            _ = _engine.StartWithPresetAsync(active);
        }
        _ = _mcp.ReloadAsync(_settings, _projects);
    }

    private async Task ClearWebViewDiskCacheAsync()
    {
        try
        {
            if (_webView.CoreWebView2?.Profile is not null)
            {
                await _webView.CoreWebView2.Profile.ClearBrowsingDataAsync(CoreWebView2BrowsingDataKinds.DiskCache);
            }
        }
        catch { }
    }

    private UnifiedPreset? GetActivePreset() =>
        _presets.FirstOrDefault(p => p.Id == _settings.ActivePresetId) ?? _presets.FirstOrDefault();

    private void PostEvent(string type, object payload)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try
        {
            BeginInvoke(() =>
            {
                if (IsDisposed || _webView.IsDisposed || _webView.CoreWebView2 is null) return;
                try
                {
                    var json = JsonSerializer.Serialize(new { @event = type, data = payload }, StorageService.JsonOptions);
                    _webView.CoreWebView2.PostWebMessageAsJson(json);
                }
                catch { }
            });
        }
        catch { }
    }

    private async void HandleWebMessageAsync(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string id = "";
        try
        {
            var req = JsonSerializer.Deserialize<RpcRequest>(e.WebMessageAsJson, StorageService.JsonOptions);
            if (req is null) return;
            id = req.Id;
            object? result = await DispatchAsync(req.Method, req.Params);
            SendResponse(new RpcResponse { Id = id, Ok = true, Data = result });
        }
        catch (Exception ex)
        {
            if (!string.IsNullOrEmpty(id))
            {
                SendResponse(new RpcResponse { Id = id, Ok = false, Error = ex.Message });
            }
        }
    }

    private void SendResponse(RpcResponse resp)
    {
        if (IsDisposed || _webView.IsDisposed || _webView.CoreWebView2 is null) return;
        try
        {
            var json = JsonSerializer.Serialize(resp, StorageService.JsonOptions);
            _webView.CoreWebView2.PostWebMessageAsJson(json);
        }
        catch { }
    }

    private async Task<object?> DispatchAsync(string method, JsonElement? p)
    {
        switch (method)
        {
            case "getInitialState":
            {
                if (_storage.MergeFolderChatsIntoList(_chats, _projects))
                {
                    _ = _storage.SaveChatsAsync([.. _chats]);
                }
                var models = _storage.ScanLocalModels();
                return new
                {
                    presets = _presets,
                    activePresetId = _settings.ActivePresetId,
                    studioSettings = _settings,
                    projects = _projects,
                    chats = _chats,
                    models,
                    engineStatus = _engine.CurrentStatus,
                    mcpServers = _mcp.GetStatuses(),
                    skills = _storage.LoadSkills(),
                    skillsDir = _storage.SkillsDir,
                    modelsDir = _storage.ModelsDir,
                    defaultWorkspaceDir = _storage.DefaultWorkspaceDir,
                    mcpConfigPath = _storage.McpConfigPath,
                    logs = _engine.GetLogsSnapshot(),
                    apiBaseUrl = $"http://127.0.0.1:{_engine.Port}"
                };
            }

            case "scanModels":
                return _storage.ScanLocalModels();

            case "getHardwareStats":
                return await _hardware.GetStatsAsync();

            case "getMcpState":
                return _mcp.GetStatuses();

            case "reloadMcp":
                return await _mcp.ReloadAsync(_settings, _projects);

            case "reloadSkills":
                return _storage.LoadSkills();

            case "openSkillsFolder":
            {
                Directory.CreateDirectory(_storage.SkillsDir);
                Process.Start(new ProcessStartInfo { FileName = _storage.SkillsDir, UseShellExecute = true });
                return new { opened = true, path = _storage.SkillsDir };
            }

            case "updateStudioSettings":
            {
                var incoming = p?.Deserialize<StudioSettings>(StorageService.JsonOptions)
                    ?? throw new ArgumentException("Invalid settings payload.");

                var prevDisabled = new HashSet<string>(_settings.DisabledMcpServers ?? [], StringComparer.OrdinalIgnoreCase);
                var nextDisabled = new HashSet<string>(incoming.DisabledMcpServers ?? [], StringComparer.OrdinalIgnoreCase);
                var mcpChanged = !prevDisabled.SetEquals(nextDisabled);

                _settings.ToolsEnabled = incoming.ToolsEnabled;
                _settings.AutoApproveTools = incoming.AutoApproveTools;
                _settings.AutoCompact = incoming.AutoCompact;
                _settings.AutoCompactThresholdPct = Math.Clamp(incoming.AutoCompactThresholdPct, 50, 95);
                _settings.MaxAgentRounds = incoming.MaxAgentRounds <= 0 ? 0 : Math.Clamp(incoming.MaxAgentRounds, 5, 1000);
                _settings.VerifyBuilds = incoming.VerifyBuilds;
                _settings.ProgressDisplayMode = string.Equals(incoming.ProgressDisplayMode, "time", StringComparison.OrdinalIgnoreCase) ? "time" : "animation";
                _settings.OptimizerKeepSamplers = incoming.OptimizerKeepSamplers;
                _settings.DisabledMcpServers = incoming.DisabledMcpServers ?? [];
                _settings.DisabledSkills = incoming.DisabledSkills ?? [];
                if (incoming.Workflows is not null)
                {
                    _settings.Workflows = incoming.Workflows;
                }
                _storage.SaveSettings(_settings);

                if (mcpChanged)
                {
                    _ = _mcp.ReloadAsync(_settings, _projects);
                }

                return _settings;
            }

            case "callMcpTool":
            {
                var name = GetRequiredString(p, "name");
                var args = p.HasValue && p.Value.TryGetProperty("arguments", out var argsEl)
                    ? argsEl.Clone()
                    : JsonDocument.Parse("{}").RootElement;
                var cwd = p.HasValue && p.Value.TryGetProperty("cwd", out var cwdEl) && cwdEl.ValueKind == JsonValueKind.String
                    ? cwdEl.GetString()
                    : null;
                return await _mcp.CallToolAsync(name, args, cwd);
            }

            case "cancelTask":
            {
                var taskId = GetRequiredString(p, "taskId");
                return new { cancelled = _mcp.CancelTask(taskId) };
            }

            case "runQuickShell":
            {
                var cmd = GetRequiredString(p, "command");
                var cwd = GetOptionalString(p, "cwd");
                var argsJson = JsonSerializer.SerializeToElement(new { command = cmd, cwd }, StorageService.JsonOptions);
                return await _mcp.CallToolAsync("shell__run_command", argsJson, cwd);
            }

            case "getStrataRules":
            {
                var folderPath = GetOptionalString(p, "folderPath");
                return _storage.ReadStrataRules(folderPath);
            }

            case "createStrataRules":
            {
                var folderPath = GetOptionalString(p, "folderPath");
                var res = _storage.CreateDefaultStrataRules(folderPath);
                try
                {
                    var doc = JsonSerializer.SerializeToElement(res, StorageService.JsonOptions);
                    if (doc.TryGetProperty("path", out var pathEl) && pathEl.GetString() is string rulePath && File.Exists(rulePath))
                    {
                        Process.Start(new ProcessStartInfo(rulePath) { UseShellExecute = true });
                    }
                }
                catch { }
                return res;
            }

            case "optimizeModel":
            {
                var modelPath = GetRequiredString(p, "modelPath");
                var reqCtx = p.HasValue && p.Value.TryGetProperty("ctx", out var ctxEl) && ctxEl.TryGetInt32(out var c) ? c : 0;
                var reqKv = GetOptionalString(p, "kv") ?? "";
                var mode = GetOptionalString(p, "mode") ?? "logic";
                return await _optimizer.OptimizeAsync(modelPath, reqCtx, reqKv, mode, GetActivePreset());
            }

            case "cancelOptimize":
            {
                _optimizer.Cancel();
                return new { cancelled = true };
            }

            case "savePreset":
            {
                var incoming = p?.Deserialize<UnifiedPreset>(StorageService.JsonOptions)
                    ?? throw new ArgumentException("Invalid preset payload.");
                if (string.IsNullOrWhiteSpace(incoming.Id))
                {
                    incoming.Id = $"preset-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
                }
                incoming.Ctx = Math.Clamp(incoming.Ctx <= 0 ? 65536 : incoming.Ctx, 2048, 1_048_576);
                incoming.MaxTokens = Math.Clamp(incoming.MaxTokens <= 0 ? 8192 : incoming.MaxTokens, 64, 1_048_576);

                var idx = _presets.FindIndex(x => x.Id == incoming.Id);
                var prevActive = GetActivePreset();
                if (idx >= 0) _presets[idx] = incoming;
                else _presets.Add(incoming);

                _storage.SavePresets(_presets);
                _storage.WritePresetToml(incoming);

                var needsRestart = incoming.Id == _settings.ActivePresetId
                    && EngineManager.NeedsEngineRestart(prevActive, incoming);

                return new { presets = _presets, saved = incoming, needsRestart };
            }

            case "deletePreset":
            {
                var presetId = GetRequiredString(p, "id");
                if (_presets.Count <= 1) throw new InvalidOperationException("Cannot delete the last remaining preset.");
                _presets.RemoveAll(x => x.Id == presetId);
                _storage.SavePresets(_presets);
                if (_settings.ActivePresetId == presetId)
                {
                    _settings.ActivePresetId = _presets[0].Id;
                    _storage.SaveSettings(_settings);
                }
                return new { presets = _presets, activePresetId = _settings.ActivePresetId };
            }

            case "applyPreset":
            {
                var presetId = GetRequiredString(p, "id");
                var forceRestart = p.HasValue && p.Value.TryGetProperty("forceRestart", out var fr) && fr.GetBoolean();
                var next = _presets.FirstOrDefault(x => x.Id == presetId)
                    ?? throw new KeyNotFoundException("Preset not found.");
                var prev = GetActivePreset();

                var restartNeeded = forceRestart
                    || _engine.CurrentStatus.State != "running"
                    || EngineManager.NeedsEngineRestart(prev, next);

                _settings.ActivePresetId = next.Id;
                _storage.SaveSettings(_settings);
                _storage.WritePresetToml(next);

                if (restartNeeded)
                {
                    _ = _engine.StartWithPresetAsync(next);
                }
                else
                {
                    _engine.UpdateActivePresetMetadata(next);
                }

                return new { activePresetId = next.Id, restarted = restartNeeded, engineStatus = _engine.CurrentStatus };
            }

            case "restartEngine":
            {
                var active = GetActivePreset() ?? throw new InvalidOperationException("No preset selected.");
                _ = _engine.StartWithPresetAsync(active);
                return new { started = true };
            }

            case "stopEngine":
                return await _engine.StopAsync();

            case "saveProjects":
            {
                _projects = p?.Deserialize<List<ProjectItem>>(StorageService.JsonOptions) ?? [];
                foreach (var proj in _projects)
                {
                    if (!string.IsNullOrWhiteSpace(proj.FolderPath))
                    {
                        Directory.CreateDirectory(proj.FolderPath);
                    }
                }
                _storage.SaveProjects(_projects);
                if (_storage.MergeFolderChatsIntoList(_chats, _projects))
                {
                    _ = _storage.SaveChatsAsync([.. _chats]);
                }
                var mcpServers = await _mcp.ReloadAsync(_settings, _projects);
                return new { saved = true, mcpServers, chats = _chats };
            }

            case "saveChat":
            {
                var incoming = p?.Deserialize<ChatSession>(StorageService.JsonOptions);
                if (incoming is null || string.IsNullOrWhiteSpace(incoming.Id))
                {
                    return new { saved = false };
                }
                var idx = _chats.FindIndex(c => c.Id == incoming.Id);
                if (idx >= 0) _chats[idx] = incoming;
                else _chats.Insert(0, incoming);
                _ = _storage.SaveChatsAsync([.. _chats]);
                var projSnap = _projects.ToList();
                _ = Task.Run(() => _storage.SaveChatToFolder(incoming, projSnap));
                return new { saved = true };
            }

            case "deleteChat":
            {
                var id = GetRequiredString(p, "id");
                _chats.RemoveAll(c => c.Id == id);
                _ = _storage.SaveChatsAsync([.. _chats]);
                var projSnap = _projects.ToList();
                _ = Task.Run(() => _storage.DeleteChatFromFolders(id, projSnap));
                return new { deleted = true };
            }

            case "saveChats":
            {
                _chats = p?.Deserialize<List<ChatSession>>(StorageService.JsonOptions) ?? [];
                _ = _storage.SaveChatsAsync([.. _chats]);
                return new { saved = true };
            }

            case "pickFolder":
            {
                using var dlg = new FolderBrowserDialog
                {
                    Description = "Select a project folder on your PC",
                    UseDescriptionForTitle = true,
                    ShowNewFolderButton = true
                };
                return dlg.ShowDialog(this) == DialogResult.OK ? dlg.SelectedPath : null;
            }

            case "pickFileToAttach":
            {
                using var dlg = new OpenFileDialog
                {
                    Title = "Attach a file or image",
                    Filter = "All Supported|*.txt;*.md;*.cs;*.py;*.js;*.ts;*.json;*.toml;*.yaml;*.yml;*.html;*.css;*.sql;*.ps1;*.rs;*.cpp;*.h;*.mq5;*.png;*.jpg;*.jpeg;*.webp|Images|*.png;*.jpg;*.jpeg;*.webp|All Files|*.*"
                };
                if (dlg.ShowDialog(this) != DialogResult.OK) return null;

                var ext = Path.GetExtension(dlg.FileName).ToLowerInvariant();
                var isImage = ext is ".png" or ".jpg" or ".jpeg" or ".webp";
                if (isImage)
                {
                    var bytes = await File.ReadAllBytesAsync(dlg.FileName);
                    var mime = ext switch
                    {
                        ".png" => "image/png",
                        ".webp" => "image/webp",
                        _ => "image/jpeg"
                    };
                    return new ChatAttachment
                    {
                        Name = Path.GetFileName(dlg.FileName),
                        IsImage = true,
                        Content = $"data:{mime};base64,{Convert.ToBase64String(bytes)}"
                    };
                }

                return new ChatAttachment
                {
                    Name = Path.GetFileName(dlg.FileName),
                    IsImage = false,
                    Content = _storage.ReadTextFileSafe(dlg.FileName)
                };
            }

            case "listProjectFiles":
            {
                var folder = GetRequiredString(p, "folderPath");
                return _storage.ListProjectFiles(folder);
            }

            case "readProjectFile":
            {
                var filePath = GetRequiredString(p, "fullPath");
                return new ChatAttachment
                {
                    Name = Path.GetFileName(filePath),
                    IsImage = false,
                    Content = _storage.ReadTextFileSafe(filePath)
                };
            }

            case "saveFileToProject":
            {
                var folder = GetRequiredString(p, "folderPath");
                var filename = GetRequiredString(p, "filename");
                var content = GetRequiredString(p, "content");
                var savedPath = _storage.SaveFileToFolder(folder, filename, content);
                return new { path = savedPath };
            }

            case "saveFileAs":
            {
                var suggested = GetOptionalString(p, "suggestedName") ?? "snippet.txt";
                var content = GetRequiredString(p, "content");
                using var dlg = new SaveFileDialog
                {
                    Title = "Save file",
                    FileName = suggested,
                    Filter = "All Files|*.*"
                };
                if (dlg.ShowDialog(this) != DialogResult.OK) return null;
                await File.WriteAllTextAsync(dlg.FileName, content);
                return new { path = dlg.FileName };
            }

            case "openInExplorer":
            {
                var selectFile = GetOptionalString(p, "selectFile");
                if (!string.IsNullOrWhiteSpace(selectFile) && File.Exists(selectFile))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{selectFile}\"") { UseShellExecute = true });
                    return new { opened = true };
                }

                var folder = GetOptionalString(p, "folderPath");
                if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
                }
                return new { opened = true };
            }

            case "openFileInEditor":
            {
                var fullPath = GetRequiredString(p, "fullPath");
                if (!File.Exists(fullPath)) throw new FileNotFoundException("File not found.", fullPath);
                Process.Start(new ProcessStartInfo(fullPath) { UseShellExecute = true });
                return new { opened = true };
            }

            case "getPreviewInfo":
            {
                var fullPath = GetRequiredString(p, "fullPath");
                var workspaceRoot = GetOptionalString(p, "workspaceRoot") ?? "";
                if (!File.Exists(fullPath)) throw new FileNotFoundException("File not found.", fullPath);

                await ClearWebViewDiskCacheAsync();

                var normFull = Path.GetFullPath(fullPath);
                var mapRoot = Path.GetDirectoryName(normFull)!;
                if (!string.IsNullOrWhiteSpace(workspaceRoot) && Directory.Exists(workspaceRoot))
                {
                    var normWs = Path.GetFullPath(workspaceRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    if (normFull.StartsWith(normWs + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    {
                        mapRoot = normWs;
                    }
                }

                _webView.CoreWebView2.SetVirtualHostNameToFolderMapping(
                    "workspace.stratastudio.local",
                    mapRoot,
                    CoreWebView2HostResourceAccessKind.Allow);

                var rel = Path.GetRelativePath(mapRoot, normFull).Replace('\\', '/');
                var encodedRel = string.Join("/", rel.Split('/').Select(Uri.EscapeDataString));
                var previewUrl = $"https://workspace.stratastudio.local/{encodedRel}?v={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";

                var ext = Path.GetExtension(normFull).ToLowerInvariant();
                var isHtml = ext is ".html" or ".htm";
                var isImage = ext is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".svg" or ".bmp" or ".ico";
                var isMarkdown = ext is ".md" or ".markdown";
                var isBinary = (isImage && ext != ".svg") || ext is ".exe" or ".dll" or ".bin" or ".zip" or ".gguf" or ".pdf" or ".mp3" or ".mp4" or ".wav";
                var content = isBinary ? "" : _storage.ReadTextFileSafe(normFull);

                return new
                {
                    fullPath = normFull,
                    name = Path.GetFileName(normFull),
                    ext,
                    sizeBytes = new FileInfo(normFull).Length,
                    url = previewUrl,
                    isHtml,
                    isImage,
                    isMarkdown,
                    isBinary,
                    content
                };
            }

            case "clearPreviewCache":
            {
                await ClearWebViewDiskCacheAsync();
                return new { cleared = true };
            }

            case "getEngineCapabilities":
            {
                var hw = await _hardware.GetStatsAsync();
                return new
                {
                    rustingStrataInstalled = File.Exists(_engine.ExecutablePath),
                    llamaCppInstalled = _engine.IsLlamaCppInstalled,
                    llamaServerPath = _engine.LlamaServerPath ?? "",
                    gpuName = hw.GpuName,
                    vramTotalMb = hw.VramTotalMb,
                    ramTotalGb = hw.RamTotalGb
                };
            }

            case "installLlamaCpp":
            {
                var hw = await _hardware.GetStatsAsync();
                return await _engine.InstallLlamaCppAsync(hw.GpuName);
            }

            case "getRecommendedModels":
                return await _modelHub.GetRecommendedModelsAsync();

            case "searchOnlineModels":
            {
                var query = GetOptionalString(p, "query") ?? "";
                var category = GetOptionalString(p, "category") ?? "";
                var sort = GetOptionalString(p, "sort") ?? "downloads";
                return await _modelHub.SearchModelsAsync(query, category, sort);
            }

            case "openExternalUrl":
            {
                var url = GetRequiredString(p, "url");
                if (!url.StartsWith("https://huggingface.co/", StringComparison.OrdinalIgnoreCase) &&
                    !url.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase) &&
                    !url.StartsWith("http://localhost", StringComparison.OrdinalIgnoreCase) &&
                    !url.StartsWith("https://localhost", StringComparison.OrdinalIgnoreCase) &&
                    !url.StartsWith("http://127.0.0.1", StringComparison.OrdinalIgnoreCase))
                {
                    throw new ArgumentException("Only Hugging Face, GitHub, or localhost URLs may be opened.");
                }
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                return new { opened = true };
            }

            case "getOnlineModelFiles":
            {
                var repoId = GetRequiredString(p, "repoId");
                return await _modelHub.GetModelFilesAsync(repoId);
            }

            case "downloadOnlineModel":
            {
                var repoId = GetRequiredString(p, "repoId");
                var quantLabel = GetOptionalString(p, "quantLabel") ?? "GGUF";
                var engineBackend = GetOptionalString(p, "engineBackend") ?? "llamacpp";
                var mmprojFile = GetOptionalString(p, "mmprojFile");
                var files = new List<string>();
                if (p.HasValue && p.Value.TryGetProperty("files", out var filesEl) && filesEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in filesEl.EnumerateArray())
                    {
                        if (item.GetString() is string s && !string.IsNullOrWhiteSpace(s))
                        {
                            files.Add(s);
                        }
                    }
                }
                var dlId = _modelHub.StartDownload(repoId, quantLabel, files, mmprojFile, engineBackend);
                return new { downloadId = dlId };
            }

            case "cancelModelDownload":
            {
                var dlId = GetRequiredString(p, "downloadId");
                return new { cancelled = _modelHub.CancelDownload(dlId) };
            }

            case "cleanupOrphanBrowsers":
            {
                var killed = await Task.Run(() => _mcp.CleanupOrphanTestBrowsers());
                return new { killed };
            }

            case "ejectModel":
            {
                await _engine.StopAsync();
                return new { ejected = true, engineStatus = _engine.CurrentStatus };
            }

            case "deleteLocalModel":
            {
                var modelPath = GetRequiredString(p, "modelPath");
                var active = GetActivePreset();
                if (active is not null && !string.IsNullOrWhiteSpace(active.ModelPath))
                {
                    var normTarget = Path.GetFullPath(modelPath);
                    var normActive = Path.GetFullPath(active.ModelPath);
                    var sameDir = string.Equals(Path.GetDirectoryName(normTarget), Path.GetDirectoryName(normActive), StringComparison.OrdinalIgnoreCase);
                    if (string.Equals(normTarget, normActive, StringComparison.OrdinalIgnoreCase) || sameDir)
                    {
                        await _engine.StopAsync();
                    }
                }

                var (deletedFiles, freedBytes) = _storage.DeleteLocalModel(modelPath);
                var models = _storage.ScanLocalModels();
                var fallbackPath = models.FirstOrDefault()?.Path ?? "";

                foreach (var preset in _presets)
                {
                    if (!string.IsNullOrWhiteSpace(preset.ModelPath) && !File.Exists(preset.ModelPath))
                    {
                        preset.ModelPath = fallbackPath;
                    }
                }
                _storage.SavePresets(_presets);

                return new
                {
                    deletedFiles,
                    freedBytes,
                    models,
                    presets = _presets,
                    engineStatus = _engine.CurrentStatus
                };
            }

            case "openModelsFolder":
            {
                Directory.CreateDirectory(_storage.ModelsDir);
                Process.Start(new ProcessStartInfo { FileName = _storage.ModelsDir, UseShellExecute = true });
                return new { opened = true, path = _storage.ModelsDir };
            }

            default:
                throw new NotSupportedException($"Unknown RPC method: {method}");
        }
    }

    private static string GetRequiredString(JsonElement? p, string key)
    {
        if (p.HasValue && p.Value.TryGetProperty(key, out var val) && val.ValueKind == JsonValueKind.String)
        {
            return val.GetString() ?? "";
        }
        throw new ArgumentException($"Missing required parameter '{key}'.");
    }

    private static string? GetOptionalString(JsonElement? p, string key) =>
        p.HasValue && p.Value.TryGetProperty(key, out var val) && val.ValueKind == JsonValueKind.String
            ? val.GetString()
            : null;
}
