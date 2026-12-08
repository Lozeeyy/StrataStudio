using System.Text;

namespace StrataStudio.Services;

public sealed record GgufInfo(
    string Architecture,
    string Name,
    int? ContextLength,
    bool IsValidGguf);

/// <summary>
/// Read-only binary GGUF header parser that extracts architecture, model name,
/// and native context length in microseconds without loading weights.
/// </summary>
public static class GgufInspector
{
    private const uint GgufMagic = 0x46554747; // "GGUF" little-endian
    private const int MaxMetaEntriesToScan = 96;

    public static GgufInfo Inspect(string modelPath)
    {
        var fallbackName = Path.GetFileNameWithoutExtension(modelPath ?? "");
        if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
        {
            return new GgufInfo(InferArchitectureFromName(modelPath), fallbackName, null, false);
        }

        try
        {
            using var fs = new FileStream(modelPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: false);
            if (fs.Length < 24)
            {
                return new GgufInfo(InferArchitectureFromName(modelPath), fallbackName, null, false);
            }

            var magic = br.ReadUInt32();
            if (magic != GgufMagic)
            {
                return new GgufInfo(InferArchitectureFromName(modelPath), fallbackName, null, false);
            }

            var version = br.ReadUInt32();
            if (version is < 1 or > 5)
            {
                return new GgufInfo(InferArchitectureFromName(modelPath), fallbackName, null, false);
            }

            _ = br.ReadUInt64(); // tensor_count
            var kvCount = version >= 2 ? br.ReadUInt64() : br.ReadUInt32();
            var toRead = (int)Math.Min(kvCount, (ulong)MaxMetaEntriesToScan);

            string? arch = null;
            string? name = null;
            var contextCandidates = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            for (var i = 0; i < toRead && fs.Position < fs.Length - 8; i++)
            {
                var key = ReadGgufString(br, version, 256);
                if (key is null) break;
                var valType = br.ReadUInt32();

                if (string.Equals(key, "general.architecture", StringComparison.OrdinalIgnoreCase) && valType == 8)
                {
                    arch = ReadGgufString(br, version, 128);
                }
                else if (string.Equals(key, "general.name", StringComparison.OrdinalIgnoreCase) && valType == 8)
                {
                    name = ReadGgufString(br, version, 256);
                }
                else if (key.EndsWith(".context_length", StringComparison.OrdinalIgnoreCase) && valType is 4 or 5)
                {
                    var ctxVal = valType == 4 ? (int)Math.Min(int.MaxValue, br.ReadUInt32()) : br.ReadInt32();
                    if (ctxVal > 0) contextCandidates[key] = ctxVal;
                }
                else
                {
                    if (!SkipGgufValue(br, version, valType)) break;
                }

                if (!string.IsNullOrEmpty(arch) && !string.IsNullOrEmpty(name) &&
                    contextCandidates.ContainsKey($"{arch}.context_length"))
                {
                    break;
                }
            }

            arch ??= InferArchitectureFromName(modelPath);
            int? ctxLen = null;
            if (!string.IsNullOrEmpty(arch) && contextCandidates.TryGetValue($"{arch}.context_length", out var exactCtx))
            {
                ctxLen = exactCtx;
            }
            else if (contextCandidates.Count > 0)
            {
                ctxLen = contextCandidates.Values.First();
            }

            return new GgufInfo(arch, string.IsNullOrWhiteSpace(name) ? fallbackName : name, ctxLen, true);
        }
        catch
        {
            return new GgufInfo(InferArchitectureFromName(modelPath), fallbackName, null, false);
        }
    }

    public static bool IsRustingStrataSupported(GgufInfo info, string modelPath)
    {
        var arch = (info.Architecture ?? "").Trim().ToLowerInvariant();
        if (arch.StartsWith("qwen35") || arch.StartsWith("qwen3_5") ||
            arch.StartsWith("qwen36") || arch.StartsWith("qwen3_6") ||
            arch.StartsWith("qwen38") || arch.StartsWith("qwen3_8") ||
            arch.StartsWith("qwen4") || arch.StartsWith("qwen3next") ||
            arch.StartsWith("inkling"))
        {
            return true;
        }
        if (!string.IsNullOrEmpty(arch) && arch != "unknown")
        {
            return false;
        }

        var file = Path.GetFileName(modelPath ?? "").ToLowerInvariant();
        return file.Contains("qwen3.5") || file.Contains("qwen35") ||
               file.Contains("qwen3.6") || file.Contains("qwen36") ||
               file.Contains("qwen3.8") || file.Contains("qwen38") ||
               file.Contains("qwen4") || file.Contains("qwen3next") ||
               file.Contains("inkling");
    }

    private static string InferArchitectureFromName(string? path)
    {
        var n = Path.GetFileName(path ?? "").ToLowerInvariant();
        if (n.Contains("qwen4")) return "qwen4";
        if (n.Contains("qwen3.8") || n.Contains("qwen38")) return "qwen38";
        if (n.Contains("qwen3.6") || n.Contains("qwen36")) return "qwen36";
        if (n.Contains("qwen3.5") || n.Contains("qwen35")) return "qwen35";
        if (n.Contains("inkling")) return "inkling";
        if (n.Contains("qwen3")) return "qwen3";
        if (n.Contains("qwen2")) return "qwen2";
        if (n.Contains("gemma")) return "gemma";
        if (n.Contains("llama")) return "llama";
        if (n.Contains("deepseek")) return "deepseek";
        if (n.Contains("mistral") || n.Contains("devstral")) return "mistral";
        if (n.Contains("phi")) return "phi";
        if (n.Contains("glm")) return "glm";
        return "unknown";
    }

    private static string? ReadGgufString(BinaryReader br, uint version, int maxBytes)
    {
        var len = version >= 2 ? br.ReadUInt64() : br.ReadUInt32();
        if (len > (ulong)Math.Max(maxBytes, 65536))
        {
            return null;
        }
        var n = (int)len;
        if (br.BaseStream.Position + n > br.BaseStream.Length) return null;
        var bytes = br.ReadBytes(n);
        return Encoding.UTF8.GetString(bytes);
    }

    private static bool SkipGgufValue(BinaryReader br, uint version, uint valType)
    {
        switch (valType)
        {
            case 0: // UINT8
            case 1: // INT8
            case 7: // BOOL
                br.BaseStream.Seek(1, SeekOrigin.Current);
                return true;
            case 2: // UINT16
            case 3: // INT16
                br.BaseStream.Seek(2, SeekOrigin.Current);
                return true;
            case 4: // UINT32
            case 5: // INT32
            case 6: // FLOAT32
                br.BaseStream.Seek(4, SeekOrigin.Current);
                return true;
            case 10: // UINT64
            case 11: // INT64
            case 12: // FLOAT64
                br.BaseStream.Seek(8, SeekOrigin.Current);
                return true;
            case 8: // STRING
            {
                var len = version >= 2 ? br.ReadUInt64() : br.ReadUInt32();
                if (len > 32_000_000 || br.BaseStream.Position + (long)len > br.BaseStream.Length) return false;
                br.BaseStream.Seek((long)len, SeekOrigin.Current);
                return true;
            }
            case 9: // ARRAY (e.g. huge tokenizer arrays — skip fast for fixed scalar elements)
            {
                var elemType = br.ReadUInt32();
                var count = version >= 2 ? br.ReadUInt64() : br.ReadUInt32();
                if (count > 5_000_000) return false;
                var fixedSize = elemType switch
                {
                    0 or 1 or 7 => 1L,
                    2 or 3 => 2L,
                    4 or 5 or 6 => 4L,
                    10 or 11 or 12 => 8L,
                    _ => -1L
                };
                if (fixedSize > 0)
                {
                    var skip = fixedSize * (long)count;
                    if (br.BaseStream.Position + skip > br.BaseStream.Length) return false;
                    br.BaseStream.Seek(skip, SeekOrigin.Current);
                    return true;
                }
                for (ulong i = 0; i < count; i++)
                {
                    if (!SkipGgufValue(br, version, elemType)) return false;
                }
                return true;
            }
            default:
                return false;
        }
    }
}
