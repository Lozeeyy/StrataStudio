using System.Text.Json;

namespace StrataStudio.Models;

public sealed class UnifiedPreset
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";

    // Engine & Hardware (.toml)
    public string EngineBackend { get; set; } = "auto"; // auto | rustingstrata | llamacpp
    public string ModelPath { get; set; } = "";
    public int Ctx { get; set; } = 65536;
    public string Kv { get; set; } = "q8";
    public int Threads { get; set; } = 14;
    public int Mtp { get; set; } = 0;
    public int Chunk { get; set; } = 4096;
    public int ShortThreshold { get; set; } = 129;
    public int CacheRam { get; set; } = 512;
    public int VramMargin { get; set; } = 512;
    public string ReasoningEffort { get; set; } = "low";

    // Chat & Sampler (Instant Apply)
    public string SystemPrompt { get; set; } = "";
    public double Temperature { get; set; } = 0.7;
    public double TopP { get; set; } = 0.9;
    public int TopK { get; set; } = 20;
    public double MinP { get; set; } = 0.05;
    public int MaxTokens { get; set; } = 8192;
    public double RepeatPenalty { get; set; } = 1.05;
    public double PresencePenalty { get; set; } = 1.3;
    public double DryMultiplier { get; set; } = 0.5;
    public int ThinkingBudget { get; set; } = 0; // 0 = auto by reasoning_effort
}

public sealed class WorkflowTemplate
{
    public string Id { get; set; } = "";
    public string Slash { get; set; } = "";
    public string Title { get; set; } = "";
    public string Prompt { get; set; } = "";
    public string Scope { get; set; } = "global";
}

public sealed class ProjectItem
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string FolderPath { get; set; } = "";
    public string Instructions { get; set; } = "";
    public long CreatedAt { get; set; }
    public List<WorkflowTemplate> Workflows { get; set; } = [];
}

public sealed class ChatAttachment
{
    public string Name { get; set; } = "";
    public bool IsImage { get; set; }
    public string Content { get; set; } = "";
}

public sealed class ToolCallRecord
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Arguments { get; set; } = "";
    public string? Result { get; set; }
    public bool IsError { get; set; }
    public long DurationMs { get; set; }
    public string Status { get; set; } = "done";
}

public sealed class ChatMessage
{
    public string Id { get; set; } = "";
    public string Role { get; set; } = "";
    public string Content { get; set; } = "";
    public string? Reasoning { get; set; }
    public string? ImageDataUrl { get; set; }
    public List<string>? AttachmentNames { get; set; }
    public List<ToolCallRecord>? ToolCalls { get; set; }
    public List<JsonElement>? Steps { get; set; }
    public bool IsCompactNotice { get; set; }
    public JsonElement? CompactInfo { get; set; }
    public bool PausedAtLimit { get; set; }
    public double? TokensPerSec { get; set; }
    public int? OutputTokens { get; set; }
    public long Timestamp { get; set; }
}

public sealed class ChatSession
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "New Chat";
    public string? ProjectId { get; set; }
    public string? PresetId { get; set; }
    public long UpdatedAt { get; set; }
    public string? CompactedSummary { get; set; }
    public int CompactedCount { get; set; }
    public int LastTotalTokens { get; set; }
    public List<ChatMessage> Messages { get; set; } = [];
}

public sealed class LocalModelInfo
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public long SizeBytes { get; set; }
    public bool HasMmproj { get; set; }
}

public sealed class EngineStatus
{
    public string State { get; set; } = "stopped";
    public string EngineBackend { get; set; } = "rustingstrata";
    public bool LlamaCppInstalled { get; set; }
    public string? ActivePresetId { get; set; }
    public string? ActiveModelName { get; set; }
    public int Ctx { get; set; }
    public string Kv { get; set; } = "q8";
    public int Threads { get; set; }
    public int Mtp { get; set; }
    public string ReasoningEffort { get; set; } = "low";
    public string? Error { get; set; }
    public int? Pid { get; set; }
}

public sealed class HardwareStats
{
    public string GpuName { get; set; } = "NVIDIA GPU";
    public int VramUsedMb { get; set; }
    public int VramTotalMb { get; set; }
    public int GpuUtilPct { get; set; }
    public int GpuTempC { get; set; }
    public double RamUsedGb { get; set; }
    public double RamTotalGb { get; set; }
}

public sealed class StudioSettings
{
    public string ActivePresetId { get; set; } = "";
    public int Port { get; set; } = 8080;
    public bool ToolsEnabled { get; set; } = true;
    public bool AutoApproveTools { get; set; } = true;
    public bool AutoCompact { get; set; } = true;
    public int AutoCompactThresholdPct { get; set; } = 72;
    public int MaxAgentRounds { get; set; } = 50;
    public bool VerifyBuilds { get; set; } = false;
    public string ProgressDisplayMode { get; set; } = "animation";
    public bool OptimizerKeepSamplers { get; set; } = true;
    public List<string> DisabledMcpServers { get; set; } = ["memory"];
    public List<string> DisabledSkills { get; set; } = [];
    public List<WorkflowTemplate> Workflows { get; set; } = [];
}

public sealed class SkillItem
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public List<string> Triggers { get; set; } = [];
    public bool Always { get; set; }
    public string Content { get; set; } = "";
    public string FilePath { get; set; } = "";
}

public sealed class McpServerEntry
{
    public string Command { get; set; } = "";
    public List<string> Args { get; set; } = [];
    public Dictionary<string, string>? Env { get; set; }
}

public sealed class McpConfigFile
{
    public Dictionary<string, McpServerEntry> McpServers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class McpToolInfo
{
    public string QualifiedName { get; set; } = "";
    public string ServerName { get; set; } = "";
    public string ToolName { get; set; } = "";
    public string Description { get; set; } = "";
    public JsonElement InputSchema { get; set; }
}

public sealed class McpServerStatus
{
    public string Name { get; set; } = "";
    public bool Enabled { get; set; }
    public string State { get; set; } = "stopped";
    public int ToolCount { get; set; }
    public string? Error { get; set; }
    public List<McpToolInfo> Tools { get; set; } = [];
}

public sealed class McpCallResult
{
    public string Content { get; set; } = "";
    public bool IsError { get; set; }
    public long DurationMs { get; set; }
}

public sealed class ProjectFileEntry
{
    public string RelativePath { get; set; } = "";
    public string FullPath { get; set; } = "";
    public long SizeBytes { get; set; }
}

public sealed class RpcRequest
{
    public string Id { get; set; } = "";
    public string Method { get; set; } = "";
    public JsonElement? Params { get; set; }
}

public sealed class RpcResponse
{
    public string Id { get; set; } = "";
    public bool Ok { get; set; }
    public object? Data { get; set; }
    public string? Error { get; set; }
}
