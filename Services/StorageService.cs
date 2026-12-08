using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using StrataStudio.Models;

namespace StrataStudio.Services;

public sealed partial class StorageService
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private readonly SemaphoreSlim _chatsWriteLock = new(1, 1);
    private readonly object _chatsQueueLock = new();
    private List<ChatSession>? _queuedChatsSnapshot;
    private Task _chatsDrainTask = Task.CompletedTask;

    public string StrataDataDir { get; }
    public string StudioDir { get; }
    public string PresetsTomlDir { get; }
    public string ModelsDir { get; }
    public string McpConfigPath { get; }
    public string McpServersDir { get; }
    public string SkillsDir { get; }
    public string DefaultWorkspaceDir { get; }

    private string PresetsPath => Path.Combine(StudioDir, "presets.json");
    private string ProjectsPath => Path.Combine(StudioDir, "projects.json");
    private string ChatsPath => Path.Combine(StudioDir, "chats.json");
    private string SettingsPath => Path.Combine(StudioDir, "settings.json");

    public StorageService()
    {
        var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        StrataDataDir = Path.Combine(localApp, "rusting_strata");
        StudioDir = Path.Combine(StrataDataDir, "studio");
        PresetsTomlDir = Path.Combine(StrataDataDir, "presets");
        ModelsDir = Path.Combine(StrataDataDir, "models");
        McpConfigPath = Path.Combine(StrataDataDir, "mcp.json");
        McpServersDir = Path.Combine(StrataDataDir, "mcp_servers");
        SkillsDir = Path.Combine(StudioDir, "skills");
        DefaultWorkspaceDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "StrataWorkspace");

        Directory.CreateDirectory(StudioDir);
        Directory.CreateDirectory(PresetsTomlDir);
        Directory.CreateDirectory(ModelsDir);
        Directory.CreateDirectory(McpServersDir);
        Directory.CreateDirectory(SkillsDir);
        Directory.CreateDirectory(DefaultWorkspaceDir);
    }

    public List<LocalModelInfo> ScanLocalModels()
    {
        var results = new List<LocalModelInfo>();
        if (!Directory.Exists(ModelsDir)) return results;

        var ggufFiles = Directory.GetFiles(ModelsDir, "*.gguf", SearchOption.AllDirectories)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var file in ggufFiles)
        {
            var fileName = Path.GetFileName(file);
            if (fileName.StartsWith("mmproj", StringComparison.OrdinalIgnoreCase)) continue;

            var shardMatch = ShardRegex().Match(fileName);
            if (shardMatch.Success && int.TryParse(shardMatch.Groups[1].Value, out var shardIdx) && shardIdx > 1)
            {
                continue;
            }

            var dir = Path.GetDirectoryName(file) ?? ModelsDir;
            var siblingGgufs = Directory.GetFiles(dir, "*.gguf");
            var hasMmproj = siblingGgufs.Any(f =>
                Path.GetFileName(f).StartsWith("mmproj", StringComparison.OrdinalIgnoreCase));

            long totalSize;
            if (shardMatch.Success)
            {
                var prefix = fileName[..shardMatch.Index];
                totalSize = siblingGgufs
                    .Where(f => Path.GetFileName(f).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    .Sum(f => new FileInfo(f).Length);
            }
            else
            {
                totalSize = new FileInfo(file).Length;
            }

            var displayName = shardMatch.Success
                ? fileName[..shardMatch.Index]
                : Path.GetFileNameWithoutExtension(fileName);

            results.Add(new LocalModelInfo
            {
                Name = displayName,
                Path = file,
                SizeBytes = totalSize,
                HasMmproj = hasMmproj
            });
        }

        return results;
    }

    public List<UnifiedPreset> LoadPresets()
    {
        if (File.Exists(PresetsPath))
        {
            try
            {
                var json = File.ReadAllText(PresetsPath, Encoding.UTF8);
                var loaded = JsonSerializer.Deserialize<List<UnifiedPreset>>(json, JsonOptions);
                if (loaded is { Count: > 0 }) return loaded;
            }
            catch
            {
                BackupCorruptFile(PresetsPath);
            }
        }

        var models = ScanLocalModels();
        var preferred = models.FirstOrDefault(m =>
            m.Name.Contains("Qwen4-35B-A3B", StringComparison.OrdinalIgnoreCase))
            ?? models.FirstOrDefault();
        var defaultPath = preferred?.Path ?? "";
        var autoThreads = Math.Clamp(Environment.ProcessorCount / 2, 4, 16);

        var seeded = new List<UnifiedPreset>
        {
            new()
            {
                Id = "default-balanced",
                Name = "Balanced",
                Description = "Everyday default: calibrated 64K context, low thinking effort, balanced sampling.",
                ModelPath = defaultPath,
                Ctx = 65536,
                Kv = "q8",
                Threads = autoThreads,
                Mtp = 0,
                Chunk = 4096,
                ShortThreshold = 129,
                CacheRam = 512,
                VramMargin = 512,
                ReasoningEffort = "low",
                SystemPrompt = "",
                Temperature = 0.7,
                TopP = 0.9,
                TopK = 20,
                MaxTokens = 8192,
                RepeatPenalty = 1.05
            },
            new()
            {
                Id = "deep-coding",
                Name = "Deep Coding",
                Description = "High thinking effort and low temperature for complex code, debugging, and math.",
                ModelPath = defaultPath,
                Ctx = 65536,
                Kv = "q8",
                Threads = autoThreads,
                Mtp = 0,
                Chunk = 4096,
                ShortThreshold = 129,
                CacheRam = 512,
                VramMargin = 512,
                ReasoningEffort = "high",
                SystemPrompt = "You are an expert software engineer. Provide clean, accurate, production-ready code and concise technical explanations.",
                Temperature = 0.2,
                TopP = 0.9,
                TopK = 20,
                MaxTokens = 12288,
                RepeatPenalty = 1.05
            },
            new()
            {
                Id = "fast-chat",
                Name = "Fast Chat",
                Description = "Instant replies with thinking disabled for quick Q&A and brainstorming.",
                ModelPath = defaultPath,
                Ctx = 65536,
                Kv = "q8",
                Threads = autoThreads,
                Mtp = 0,
                Chunk = 4096,
                ShortThreshold = 129,
                CacheRam = 512,
                VramMargin = 512,
                ReasoningEffort = "off",
                SystemPrompt = "",
                Temperature = 0.7,
                TopP = 0.9,
                TopK = 20,
                MaxTokens = 4096,
                RepeatPenalty = 1.05
            },
            new()
            {
                Id = "creative",
                Name = "Creative",
                Description = "Higher temperature and broader sampling for creative writing and ideation.",
                ModelPath = defaultPath,
                Ctx = 65536,
                Kv = "q8",
                Threads = autoThreads,
                Mtp = 0,
                Chunk = 4096,
                ShortThreshold = 129,
                CacheRam = 512,
                VramMargin = 512,
                ReasoningEffort = "off",
                SystemPrompt = "",
                Temperature = 0.85,
                TopP = 0.95,
                TopK = 40,
                MaxTokens = 8192,
                RepeatPenalty = 1.08
            }
        };

        SavePresets(seeded);
        foreach (var p in seeded) WritePresetToml(p);
        return seeded;
    }

    public void SavePresets(List<UnifiedPreset> presets)
    {
        WriteJsonAtomic(PresetsPath, presets, JsonOptions);
    }

    public string WritePresetToml(UnifiedPreset preset)
    {
        var safeId = SanitizeFileName(string.IsNullOrWhiteSpace(preset.Id) ? preset.Name : preset.Id);
        var tomlPath = Path.Combine(PresetsTomlDir, $"{safeId}.toml");
        var modelForward = preset.ModelPath.Replace('\\', '/').Replace("\"", "\\\"");

        var sb = new StringBuilder();
        sb.AppendLine($"# Strata Studio Unified Preset: {preset.Name}");
        sb.AppendLine($"model = \"{modelForward}\"");
        sb.AppendLine("gpu = true");
        sb.AppendLine($"ctx = {preset.Ctx}");
        sb.AppendLine($"kv = \"{preset.Kv}\"");
        sb.AppendLine($"cache_ram = {preset.CacheRam}");
        sb.AppendLine($"vram_margin = {preset.VramMargin}");
        sb.AppendLine($"threads = {preset.Threads}");
        sb.AppendLine($"reasoning_effort = \"{preset.ReasoningEffort}\"");
        sb.AppendLine($"chunk = {preset.Chunk}");
        sb.AppendLine($"mtp = {preset.Mtp}");
        sb.AppendLine($"short = {preset.ShortThreshold}");
        if (preset.PresencePenalty > 0)
            sb.AppendLine($"presence_penalty = {preset.PresencePenalty.ToString("0.##", CultureInfo.InvariantCulture)}");
        if (preset.DryMultiplier > 0)
            sb.AppendLine($"dry_multiplier = {preset.DryMultiplier.ToString("0.##", CultureInfo.InvariantCulture)}");
        if (preset.ThinkingBudget > 0)
            sb.AppendLine($"thinking_budget = {preset.ThinkingBudget}");

        File.WriteAllText(tomlPath, sb.ToString(), new UTF8Encoding(false));
        return tomlPath;
    }

    public StudioSettings LoadSettings(List<UnifiedPreset> presets)
    {
        if (File.Exists(SettingsPath))
        {
            try
            {
                var json = File.ReadAllText(SettingsPath, Encoding.UTF8);
                var doc = JsonDocument.Parse(json);
                var settings = JsonSerializer.Deserialize<StudioSettings>(json, JsonOptions);
                if (settings is not null && presets.Any(p => p.Id == settings.ActivePresetId))
                {
                    // Preserve new default ON flags when upgrading from pre-MCP settings.json
                    var root = doc.RootElement;
                    var upgraded = false;
                    if (!root.TryGetProperty("toolsEnabled", out _)) { settings.ToolsEnabled = true; upgraded = true; }
                    if (!root.TryGetProperty("autoApproveTools", out _)) { settings.AutoApproveTools = true; upgraded = true; }
                    if (!root.TryGetProperty("autoCompact", out _)) { settings.AutoCompact = true; upgraded = true; }
                    if (!root.TryGetProperty("autoCompactThresholdPct", out _) || settings.AutoCompactThresholdPct <= 0)
                    {
                        settings.AutoCompactThresholdPct = 72;
                        upgraded = true;
                    }
                    if (!root.TryGetProperty("maxAgentRounds", out _))
                    {
                        settings.MaxAgentRounds = 50;
                        upgraded = true;
                    }
                    if (!root.TryGetProperty("disabledMcpServers", out _))
                    {
                        settings.DisabledMcpServers = ["memory"];
                        upgraded = true;
                    }
                    if (!root.TryGetProperty("workflows", out _) || settings.Workflows is null || settings.Workflows.Count == 0)
                    {
                        settings.Workflows = DefaultWorkflows();
                        upgraded = true;
                    }
                    if (!root.TryGetProperty("progressDisplayMode", out _) || string.IsNullOrWhiteSpace(settings.ProgressDisplayMode))
                    {
                        settings.ProgressDisplayMode = "animation";
                        upgraded = true;
                    }
                    if (!root.TryGetProperty("optimizerKeepSamplers", out _))
                    {
                        settings.OptimizerKeepSamplers = true;
                        upgraded = true;
                    }
                    settings.DisabledMcpServers ??= ["memory"];
                    if (upgraded) SaveSettings(settings);
                    return settings;
                }
            }
            catch
            {
                BackupCorruptFile(SettingsPath);
            }
        }

        var fallback = new StudioSettings
        {
            ActivePresetId = presets.FirstOrDefault()?.Id ?? "",
            Port = 8080,
            ToolsEnabled = true,
            AutoApproveTools = true,
            AutoCompact = true,
            AutoCompactThresholdPct = 72,
            MaxAgentRounds = 50,
            VerifyBuilds = false,
            ProgressDisplayMode = "animation",
            OptimizerKeepSamplers = true,
            DisabledMcpServers = ["memory"],
            Workflows = DefaultWorkflows()
        };
        SaveSettings(fallback);
        return fallback;
    }

    public void SaveSettings(StudioSettings settings)
    {
        WriteJsonAtomic(SettingsPath, settings, JsonOptions);
    }

    public List<ProjectItem> LoadProjects()
    {
        if (!File.Exists(ProjectsPath)) return [];
        try
        {
            var json = File.ReadAllText(ProjectsPath, Encoding.UTF8);
            return JsonSerializer.Deserialize<List<ProjectItem>>(json, JsonOptions) ?? [];
        }
        catch
        {
            BackupCorruptFile(ProjectsPath);
            return [];
        }
    }

    public void SaveProjects(List<ProjectItem> projects)
    {
        WriteJsonAtomic(ProjectsPath, projects, JsonOptions);
    }

    public List<ChatSession> LoadChats()
    {
        if (!File.Exists(ChatsPath)) return [];
        try
        {
            var json = File.ReadAllText(ChatsPath, Encoding.UTF8);
            return JsonSerializer.Deserialize<List<ChatSession>>(json, JsonOptions) ?? [];
        }
        catch
        {
            BackupCorruptFile(ChatsPath);
            return [];
        }
    }

    public void SaveChats(List<ChatSession> chats)
    {
        WriteJsonAtomic(ChatsPath, chats, CompactJsonOptions);
    }

    public Task SaveChatsAsync(List<ChatSession> chatsSnapshot)
    {
        lock (_chatsQueueLock)
        {
            _queuedChatsSnapshot = chatsSnapshot;
            if (_chatsDrainTask.IsCompleted)
            {
                _chatsDrainTask = Task.Run(DrainChatsWritesAsync);
            }
            return _chatsDrainTask;
        }
    }

    private async Task DrainChatsWritesAsync()
    {
        while (true)
        {
            List<ChatSession>? snap;
            lock (_chatsQueueLock)
            {
                snap = _queuedChatsSnapshot;
                _queuedChatsSnapshot = null;
            }
            if (snap is null) break;

            await _chatsWriteLock.WaitAsync().ConfigureAwait(false);
            try
            {
                WriteJsonAtomic(ChatsPath, snap, CompactJsonOptions);
            }
            catch { }
            finally
            {
                _chatsWriteLock.Release();
            }
        }
    }

    public void FlushPendingSaves(int timeoutMs = 2500)
    {
        Task t;
        lock (_chatsQueueLock) t = _chatsDrainTask;
        try { t.Wait(timeoutMs); } catch { }
    }

    private static void WriteJsonAtomic<T>(string path, T value, JsonSerializerOptions options)
    {
        var json = JsonSerializer.Serialize(value, options);
        var tmpPath = path + ".tmp";
        File.WriteAllText(tmpPath, json, Encoding.UTF8);
        File.Move(tmpPath, path, overwrite: true);
    }

    private static void BackupCorruptFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var backup = $"{path}.corrupt-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
                File.Move(path, backup, overwrite: true);
            }
        }
        catch { }
    }

    public List<ProjectFileEntry> ListProjectFiles(string folderPath)
    {
        var entries = new List<ProjectFileEntry>();
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath)) return entries;

        var skipDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".git", "node_modules", "bin", "obj", ".vs", "target", "__pycache__", ".venv"
        };

        var rootFull = Path.GetFullPath(folderPath);
        var queue = new Queue<string>();
        queue.Enqueue(rootFull);

        while (queue.Count > 0 && entries.Count < 200)
        {
            var current = queue.Dequeue();
            try
            {
                foreach (var dir in Directory.GetDirectories(current))
                {
                    var name = Path.GetFileName(dir);
                    if (!skipDirs.Contains(name) && !name.StartsWith('.'))
                    {
                        queue.Enqueue(dir);
                    }
                }

                foreach (var file in Directory.GetFiles(current))
                {
                    if (entries.Count >= 200) break;
                    var info = new FileInfo(file);
                    entries.Add(new ProjectFileEntry
                    {
                        RelativePath = Path.GetRelativePath(rootFull, file).Replace('\\', '/'),
                        FullPath = file,
                        SizeBytes = info.Length
                    });
                }
            }
            catch
            {
                // Skip unreadable directories
            }
        }

        return entries.OrderBy(e => e.RelativePath, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public string ReadTextFileSafe(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException("File not found.", path);
        const int maxBytes = 256 * 1024;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var toRead = (int)Math.Min(info.Length, maxBytes);
        var buffer = new byte[toRead];
        var read = fs.Read(buffer, 0, toRead);
        var text = Encoding.UTF8.GetString(buffer, 0, read);
        if (info.Length > maxBytes)
        {
            text += $"\n\n... [truncated to {maxBytes / 1024} KB of {info.Length / 1024} KB]";
        }
        return text;
    }

    public string SaveFileToFolder(string folderPath, string relativeFilename, string content)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
        {
            throw new DirectoryNotFoundException("Project folder does not exist.");
        }

        var rootFull = Path.GetFullPath(folderPath);
        if (!rootFull.EndsWith(Path.DirectorySeparatorChar))
        {
            rootFull += Path.DirectorySeparatorChar;
        }

        var cleanRelative = relativeFilename.Trim().TrimStart('/', '\\');
        if (string.IsNullOrWhiteSpace(cleanRelative))
        {
            throw new ArgumentException("Filename cannot be empty.");
        }

        var targetFull = Path.GetFullPath(Path.Combine(rootFull, cleanRelative));
        if (!targetFull.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException("Target path escapes the project folder.");
        }

        var targetDir = Path.GetDirectoryName(targetFull);
        if (!string.IsNullOrEmpty(targetDir)) Directory.CreateDirectory(targetDir);

        File.WriteAllText(targetFull, content, new UTF8Encoding(false));
        return targetFull;
    }

    public (int DeletedFiles, long FreedBytes) DeleteLocalModel(string modelPath)
    {
        if (string.IsNullOrWhiteSpace(modelPath))
            throw new ArgumentException("Model path is required.");

        var fullPath = Path.GetFullPath(modelPath);
        var modelsRoot = Path.GetFullPath(ModelsDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(modelsRoot, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("Can only delete model files inside your local Strata models directory.");
        if (!File.Exists(fullPath))
            throw new FileNotFoundException("Model file not found.", fullPath);

        var dir = Path.GetDirectoryName(fullPath)!;
        var fileName = Path.GetFileName(fullPath);
        var shardMatch = ShardRegex().Match(fileName);
        var filesToDelete = new List<string>();

        if (shardMatch.Success)
        {
            var prefix = fileName[..shardMatch.Index];
            filesToDelete.AddRange(Directory.GetFiles(dir, "*.gguf")
                .Where(f => Path.GetFileName(f).StartsWith(prefix, StringComparison.OrdinalIgnoreCase)));
        }
        else
        {
            filesToDelete.Add(fullPath);
        }

        int deletedFiles = 0;
        long freedBytes = 0;
        foreach (var file in filesToDelete.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(file)) continue;
            var len = new FileInfo(file).Length;
            File.Delete(file);
            deletedFiles++;
            freedBytes += len;
        }

        var normDir = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar);
        var normRoot = Path.GetFullPath(ModelsDir).TrimEnd(Path.DirectorySeparatorChar);
        if (!string.Equals(normDir, normRoot, StringComparison.OrdinalIgnoreCase) && Directory.Exists(dir))
        {
            var remainingNonMmproj = Directory.GetFiles(dir, "*.gguf")
                .Where(f => !Path.GetFileName(f).StartsWith("mmproj", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (remainingNonMmproj.Count == 0)
            {
                foreach (var mm in Directory.GetFiles(dir, "mmproj*.gguf"))
                {
                    try
                    {
                        var len = new FileInfo(mm).Length;
                        File.Delete(mm);
                        deletedFiles++;
                        freedBytes += len;
                    }
                    catch { }
                }
                if (!Directory.EnumerateFileSystemEntries(dir).Any())
                {
                    try { Directory.Delete(dir, false); } catch { }
                }
            }
        }

        return (deletedFiles, freedBytes);
    }

    public static List<WorkflowTemplate> DefaultWorkflows() =>
    [
        new()
        {
            Id = "wf-review",
            Slash = "review",
            Title = "Code Review",
            Prompt = "Review the current workspace code (or git diff via shell__run_command if a git repo) for bugs, edge cases, security/resource issues, and maintainability. Use code__search and filesystem__read_text_file before reporting specific file paths, line numbers, and concrete fixes.",
            Scope = "global"
        },
        new()
        {
            Id = "wf-test",
            Slash = "test",
            Title = "Run Tests",
            Prompt = "Discover and run the project's test suite via shell__run_command. Summarize pass/fail results concisely; if tests fail, inspect the failing code with code__search, fix the root cause, and re-run to verify.",
            Scope = "global"
        },
        new()
        {
            Id = "wf-fix",
            Slash = "fix",
            Title = "Diagnose & Fix",
            Prompt = "Reproduce the build or runtime issue first via shell__run_command, locate the root cause cleanly with code__search, apply the minimal targeted fix, and verify the build/tests pass.",
            Scope = "global"
        },
        new()
        {
            Id = "wf-build",
            Slash = "build",
            Title = "Build Project",
            Prompt = "Detect the project build system and run a clean build via shell__run_command. Resolve any compiler or linker errors and re-run until the build succeeds.",
            Scope = "global"
        },
        new()
        {
            Id = "wf-explain",
            Slash = "explain",
            Title = "Explain Codebase",
            Prompt = "Map the repository's entry points, modules, and key data flows concisely using code__search and targeted file reads without rewriting any files.",
            Scope = "global"
        },
        new()
        {
            Id = "wf-refactor",
            Slash = "refactor",
            Title = "Clean Refactor",
            Prompt = "Identify duplicated or overly complex logic in the target area, simplify it cleanly without altering external behavior, and verify compilation and tests afterward.",
            Scope = "global"
        }
    ];

    public object ReadStrataRules(string? folderPath)
    {
        var dir = !string.IsNullOrWhiteSpace(folderPath) && Directory.Exists(folderPath)
            ? folderPath
            : DefaultWorkspaceDir;
        var path = Path.Combine(dir, "STRATA.md");
        if (!File.Exists(path))
        {
            return new { exists = false, path, content = "" };
        }
        var content = File.ReadAllText(path, Encoding.UTF8);
        if (content.Length > 8000)
        {
            content = content[..8000] + "\n... [truncated to 8000 chars]";
        }
        return new { exists = true, path, content };
    }

    public object CreateDefaultStrataRules(string? folderPath)
    {
        var dir = !string.IsNullOrWhiteSpace(folderPath) && Directory.Exists(folderPath)
            ? folderPath
            : DefaultWorkspaceDir;
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "STRATA.md");
        if (!File.Exists(path))
        {
            var starter = """
# Project Rules (STRATA.md)

## Overview
- Brief summary of what this project does.

## Build & Test Commands
- Build: `dotnet build` / `npm run build` / `cmake --build build`
- Test: `dotnet test` / `pytest` / `npm test`

## Coding Conventions
- Keep functions small, focused, and well-tested.
- Verify edits by running the project's build/test command via `shell__run_command`.
""";
            File.WriteAllText(path, starter.TrimStart(), new UTF8Encoding(false));
        }
        var content = File.ReadAllText(path, Encoding.UTF8);
        return new { exists = true, path, content };
    }

    public List<SkillItem> LoadSkills()
    {
        EnsureDefaultSkills();
        var list = new List<SkillItem>();
        if (!Directory.Exists(SkillsDir)) return list;

        foreach (var file in Directory.GetFiles(SkillsDir, "*.md").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var raw = File.ReadAllText(file, Encoding.UTF8).Replace("\r\n", "\n");
                var id = Path.GetFileNameWithoutExtension(file);
                var name = id;
                var desc = "";
                var triggers = new List<string>();
                var always = false;
                var body = raw.Trim();

                if (body.StartsWith("---\n", StringComparison.Ordinal))
                {
                    var endIdx = body.IndexOf("\n---", 4, StringComparison.Ordinal);
                    if (endIdx > 0)
                    {
                        var fm = body[4..endIdx];
                        body = body[(endIdx + 4)..].TrimStart('\n', ' ');
                        foreach (var line in fm.Split('\n'))
                        {
                            var colon = line.IndexOf(':');
                            if (colon <= 0) continue;
                            var k = line[..colon].Trim().ToLowerInvariant();
                            var v = line[(colon + 1)..].Trim();
                            switch (k)
                            {
                                case "name":
                                    if (!string.IsNullOrEmpty(v)) name = v;
                                    break;
                                case "description":
                                    desc = v;
                                    break;
                                case "triggers":
                                    foreach (var part in v.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                                    {
                                        if (string.Equals(part, "always", StringComparison.OrdinalIgnoreCase))
                                            always = true;
                                        else
                                            triggers.Add(part.ToLowerInvariant());
                                    }
                                    break;
                            }
                        }
                    }
                }

                if (body.Length > 12000)
                {
                    body = body[..12000] + "\n... [truncated]";
                }

                list.Add(new SkillItem
                {
                    Id = id,
                    Name = name,
                    Description = desc,
                    Triggers = triggers,
                    Always = always,
                    Content = body,
                    FilePath = file
                });
            }
            catch { }
        }

        return list
            .OrderByDescending(s => s.Always)
            .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private void EnsureDefaultSkills()
    {
        Directory.CreateDirectory(SkillsDir);
        var defaults = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["core-coding.md"] = """
---
name: Core Coding Discipline
description: Built-in baseline discipline for autonomous tool use, path safety, and real verification.
triggers: always
---
- Locate symbols fast with `code__search` before reading whole files.
- Always pass full absolute paths inside the active workspace to `filesystem__*` tools (never relative paths or guessed directories).
- Never claim code builds or works without executing a real build, test, or `browser__check_page` run after your final edit.
- Never narrate fake tool steps in text—emit actual tool calls.
- Keep edits minimal and verify exact file contents before calling `filesystem__edit_file`.
""",
            ["web-app-builder.md"] = """
---
name: Web App & Canvas Builder
description: Cross-checks ES imports, DOM IDs, centered canvas coords, and runs headless Edge runtime verification.
triggers: html, css, javascript, js, canvas, webgl, web app, browser, svg, react, frontend, game, sandbox, index.html, localhost
---
- Cross-check every ES module `import` against exports (including shared constants like `G`) and run `node --check` on every `.js` / `.mjs` file.
- Verify every `document.getElementById(...)` / `querySelector('#...')` ID actually exists in `index.html`.
- On `<canvas>`, center world-space drawing with `ctx.save(); ctx.translate(w / 2, h / 2); ... ctx.restore();` and match mouse/pointer coordinate conversion (`clientX - rect.left - rect.width / 2`, `clientY - rect.top - rect.height / 2`) if physics uses `(0, 0)` as origin.
- Never assume an HTTP 200 HTML response means the app runs! Start the local server briefly and call `browser__check_page` (passing `click_selectors` for buttons/presets) to confirm **0 JS console errors**, **0 failed network loads**, and `rendered=true` / `animating=true`.
- Do NOT leave a foreground blocking server running inside `shell__run_command`; run smoke checks in a short job, clean up temp ports, then tell the user the exact launch command.
""",
            ["cpp-msvc-build.md"] = """
---
name: C++ & MSVC Build Workflow
description: Uses pre-loaded VS BuildTools directly in PowerShell and avoids SDK header probing loops.
triggers: c++, cpp, cmake, msvc, cl.exe, win32, directx, overlay, dll, header, .h, .cpp
---
- PowerShell already has VS BuildTools (`cl.exe`, `cmake.exe`, `msbuild.exe`, `ninja.exe`, `INCLUDE`, `LIB`) pre-loaded on `PATH`—never run `vcvarsall.bat` or grep Windows SDK headers one-by-one.
- Build first (`cmake -B build -G Ninja` / `cmake --build build` / `cl ...`), read the exact compiler or linker errors, and fix all errors in a batch before rebuilding.
- When dynamically resolving Win32 functions via `GetProcAddress`, use `LoadLibraryW(L"gdi32.dll")` / `LoadLibraryW(L"dwmapi.dll")` (NOT `GetModuleHandleW`, which returns NULL if that DLL wasn't statically linked).
- For GUI test runs, check process survival cleanly without blocking indefinitely.
""",
            ["dotnet-desktop.md"] = """
---
name: .NET & C# Workflow
description: Builds, tests, and smoke-verifies .NET projects cleanly with dotnet CLI.
triggers: c#, csharp, dotnet, winforms, wpf, csproj, .net, asp.net, blazor
---
- Run `dotnet build` (and `dotnet test` if test projects exist) via `shell__run_command` to confirm 0 compiler errors before finishing.
- Ensure XAML/WinForms control names match code-behind references and verify runtime startup cleanly without leaving orphaned processes.
""",
            ["debug-and-verify.md"] = """
---
name: Debug & Verify First
description: Reproduces errors directly before editing and confirms the exact fix afterward.
triggers: fix, bug, error, crash, broken, fail, not working, blank, frozen, debug, issue, review
---
- Reproduce the exact failure first (build log, unit test, or `browser__check_page` for web pages) to get the true error message and line number.
- Read only the relevant file sections around the failure, apply a minimal targeted fix, and immediately re-run the same check to prove the issue is resolved.
"""
        };

        foreach (var kv in defaults)
        {
            var path = Path.Combine(SkillsDir, kv.Key);
            if (!File.Exists(path))
            {
                File.WriteAllText(path, kv.Value.TrimStart(), new UTF8Encoding(false));
            }
        }
    }

    private static string SanitizeFileName(string input)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(input.Length);
        foreach (var ch in input.Trim().ToLowerInvariant())
        {
            if (invalid.Contains(ch) || char.IsWhiteSpace(ch))
                sb.Append('-');
            else
                sb.Append(ch);
        }
        var result = sb.ToString().Trim('-');
        return string.IsNullOrEmpty(result) ? "preset" : result;
    }

    public string ResolveChatBaseFolder(ChatSession chat, IReadOnlyList<ProjectItem> projects)
    {
        if (!string.IsNullOrWhiteSpace(chat.ProjectId))
        {
            var proj = projects.FirstOrDefault(p => p.Id == chat.ProjectId);
            if (proj is not null && !string.IsNullOrWhiteSpace(proj.FolderPath) && Directory.Exists(proj.FolderPath))
            {
                return proj.FolderPath;
            }
        }
        return DefaultWorkspaceDir;
    }

    public void SaveChatToFolder(ChatSession chat, IReadOnlyList<ProjectItem> projects)
    {
        try
        {
            var baseDir = ResolveChatBaseFolder(chat, projects);
            var chatsDir = Path.Combine(baseDir, ".strata", "chats");
            Directory.CreateDirectory(chatsDir);
            var safeId = SanitizeFileName(string.IsNullOrWhiteSpace(chat.Id) ? $"chat-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}" : chat.Id);
            var filePath = Path.Combine(chatsDir, $"{safeId}.json");
            WriteJsonAtomic(filePath, chat, JsonOptions);
        }
        catch { }
    }

    public void DeleteChatFromFolders(string chatId, IReadOnlyList<ProjectItem> projects)
    {
        if (string.IsNullOrWhiteSpace(chatId)) return;
        var safeId = SanitizeFileName(chatId);
        var roots = new List<string> { DefaultWorkspaceDir };
        roots.AddRange(projects.Select(p => p.FolderPath).Where(f => !string.IsNullOrWhiteSpace(f)));

        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var p = Path.Combine(root, ".strata", "chats", $"{safeId}.json");
                if (File.Exists(p)) File.Delete(p);
            }
            catch { }
        }
    }

    public bool MergeFolderChatsIntoList(List<ChatSession> chats, IReadOnlyList<ProjectItem> projects)
    {
        var changed = false;
        var scanTargets = new List<(string? ProjectId, string Folder)> { (null, DefaultWorkspaceDir) };
        foreach (var proj in projects)
        {
            if (!string.IsNullOrWhiteSpace(proj.FolderPath) && Directory.Exists(proj.FolderPath))
            {
                scanTargets.Add((proj.Id, proj.FolderPath));
            }
        }

        foreach (var (projId, folder) in scanTargets)
        {
            var chatsDir = Path.Combine(folder, ".strata", "chats");
            if (!Directory.Exists(chatsDir)) continue;
            foreach (var file in Directory.GetFiles(chatsDir, "*.json"))
            {
                try
                {
                    var json = File.ReadAllText(file, Encoding.UTF8);
                    var loaded = JsonSerializer.Deserialize<ChatSession>(json, JsonOptions);
                    if (loaded is null || string.IsNullOrWhiteSpace(loaded.Id)) continue;
                    if (!string.IsNullOrWhiteSpace(projId)) loaded.ProjectId = projId;

                    var idx = chats.FindIndex(c => c.Id == loaded.Id);
                    if (idx < 0)
                    {
                        chats.Add(loaded);
                        changed = true;
                    }
                    else if (loaded.UpdatedAt > chats[idx].UpdatedAt)
                    {
                        chats[idx] = loaded;
                        changed = true;
                    }
                }
                catch { }
            }
        }

        if (changed)
        {
            chats.Sort((a, b) => b.UpdatedAt.CompareTo(a.UpdatedAt));
        }
        return changed;
    }

    [GeneratedRegex(@"-(\d+)-of-\d+\.gguf$", RegexOptions.IgnoreCase)]
    private static partial Regex ShardRegex();
}
