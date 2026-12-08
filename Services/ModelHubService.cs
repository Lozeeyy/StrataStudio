using System.Collections.Concurrent;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using StrataStudio.Models;

namespace StrataStudio.Services;

public sealed partial class ModelHubService : IDisposable
{
    private readonly StorageService _storage;
    private readonly HardwareMonitor _hardware;
    private readonly HttpClient _apiHttp;
    private readonly HttpClient _dlHttp;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _activeDownloads = new();
    private readonly ConcurrentDictionary<string, RepoSnapshot> _repoCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan RepoCacheTtl = TimeSpan.FromMinutes(15);

    private sealed record RepoFileEntry(string Path, long Size);
    private sealed record RepoSnapshot(
        string RepoId,
        List<RepoFileEntry> Files,
        double GgufTotalB,
        string GgufArch,
        DateTime FetchedUtc);

    private sealed record AnalyzedRepo(
        List<QuantItem> SortedQuants,
        int BestIndex,
        RepoFileEntry BestMmproj,
        bool IsNative,
        bool IsMoe);

    public event Action<object>? OnDownloadProgress;

    public ModelHubService(StorageService storage, HardwareMonitor hardware)
    {
        _storage = storage;
        _hardware = hardware;
        _apiHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        _apiHttp.DefaultRequestHeaders.UserAgent.ParseAdd("StrataStudio/1.0");
        _dlHttp = new HttpClient { Timeout = TimeSpan.FromHours(4) };
        _dlHttp.DefaultRequestHeaders.UserAgent.ParseAdd("StrataStudio/1.0");
    }

    public sealed record HardwareFit(string Tier, string Label, string Explanation, int Score);

    public static HardwareFit EvaluateHardwareFit(long sizeBytes, bool isMoe, HardwareStats hw)
    {
        var vramGb = Math.Max(0, hw.VramTotalMb) / 1024.0;
        var ramGb = hw.RamTotalGb > 0 ? hw.RamTotalGb : 16.0;
        var sizeGb = sizeBytes / (1024.0 * 1024.0 * 1024.0);
        var gpuLabel = string.IsNullOrWhiteSpace(hw.GpuName) ? "GPU" : hw.GpuName;

        // CPU-only / integrated graphics (no dedicated VRAM)
        if (vramGb < 1.5)
        {
            if (sizeGb <= ramGb * 0.42 && sizeGb <= 6.0)
            {
                return new HardwareFit(
                    "recommended",
                    "★ Recommended (CPU)",
                    $"Fits comfortably in {ramGb:F0} GB system RAM with generous room for OS and context.",
                    96);
            }
            if (sizeGb <= ramGb * 0.65)
            {
                return new HardwareFit(
                    "fits_gpu",
                    "✓ Fits RAM (CPU)",
                    $"Fits in {ramGb:F0} GB system RAM (CPU inference; expect ~8–20 tok/s on smaller quants).",
                    78);
            }
            if (sizeGb <= ramGb * 0.85)
            {
                return new HardwareFit(
                    "tight",
                    "⚠ Tight on RAM",
                    $"Uses most of {ramGb:F0} GB system RAM ({sizeGb:F1} GB model).",
                    35);
            }
            return new HardwareFit(
                "too_large",
                "✕ Too Large",
                $"Needs ~{sizeGb:F1} GB, exceeding {ramGb:F0} GB system RAM.",
                5);
        }

        if (sizeGb <= vramGb * 0.78 && sizeGb >= 1.5)
        {
            return new HardwareFit(
                "recommended",
                "★ Recommended",
                $"Fits 100% in {vramGb:F1} GB VRAM on {gpuLabel} with plenty of room for 32K–64K KV cache.",
                100);
        }
        if (sizeGb <= vramGb * 0.94)
        {
            return new HardwareFit(
                "fits_gpu",
                "✓ Fits GPU",
                $"Fits cleanly inside {vramGb:F1} GB VRAM (use q8/q4 KV cache for longer context).",
                84);
        }
        if (isMoe && sizeGb <= vramGb + ramGb * 0.68)
        {
            return new HardwareFit(
                "recommended",
                "★ Recommended (MoE)",
                $"Active experts fit in {vramGb:F1} GB VRAM while cold MoE experts stream cleanly from {ramGb:F0} GB RAM.",
                90);
        }
        if (isMoe && sizeGb <= vramGb + ramGb * 0.99)
        {
            return new HardwareFit(
                "hybrid",
                "⚡ Hybrid MoE (mmap)",
                $"Attention, shared experts & hot routed experts sit in {vramGb:F1} GB VRAM while cold experts stream via RAM/mmap (~{Math.Max(0.5, sizeGb - vramGb * 0.85):F1} GB).",
                72);
        }
        if (isMoe && sizeGb <= vramGb + ramGb * 1.15)
        {
            return new HardwareFit(
                "tight",
                "⚠ Tight MoE (NVMe mmap)",
                $"Slightly exceeds RAM ({sizeGb:F1} GB vs {vramGb + ramGb:F1} GB total); cold experts occasionally page from NVMe SSD.",
                45);
        }
        if (sizeGb <= vramGb + ramGb * 0.68)
        {
            return new HardwareFit(
                "hybrid",
                "⚡ Hybrid GPU+RAM",
                $"Offloads most layers to GPU and spills ~{Math.Max(0.5, sizeGb - vramGb * 0.85):F1} GB to system RAM.",
                65);
        }
        if (sizeGb <= vramGb + ramGb * 0.90)
        {
            return new HardwareFit(
                "tight",
                "⚠ Tight on RAM",
                $"Uses nearly all available VRAM + RAM ({sizeGb:F1} GB vs {vramGb + ramGb:F1} GB total).",
                35);
        }

        return new HardwareFit(
            "too_large",
            "✕ Too Large",
            $"Needs ~{sizeGb:F1} GB, exceeding this PC's {vramGb:F1} GB VRAM + {ramGb:F0} GB RAM.",
            5);
    }

    private sealed record CuratedEntry(
        string RepoId,
        string Title,
        HardwareFit Fit,
        object Payload);

    private static object BuildHardwareSummary(HardwareStats hw, IReadOnlyList<CuratedEntry>? picks = null)
    {
        var vramGb = Math.Max(0, hw.VramTotalMb) / 1024.0;
        var ramGb = hw.RamTotalGb > 0 ? hw.RamTotalGb : 16.0;
        var gpuName = string.IsNullOrWhiteSpace(hw.GpuName) ? "CPU / Integrated GPU" : hw.GpuName;
        var hasDiscreteGpu = vramGb >= 1.5;

        var topNames = (picks ?? [])
            .Take(2)
            .Select(p => p.RepoId)
            .ToList();
        var topPickSummary = topNames.Count > 0
            ? $"Smartest fitting picks for your PC: {string.Join(" · ", topNames)}."
            : "Browse models below and check each quant's memory bar before downloading.";

        string sweetSpot;
        string title;
        if (hasDiscreteGpu)
        {
            var maxSoloGb = vramGb * 0.82;
            sweetSpot = $"Best full-GPU GGUF size: <= {maxSoloGb:F1} GB · MoE hybrid mmap up to ~{vramGb + ramGb * 0.85:F0} GB.";
            title = $"Recommended for {gpuName} ({vramGb:F1} GB VRAM · {ramGb:F0} GB RAM)";
        }
        else
        {
            var maxCpuGb = Math.Min(6.0, ramGb * 0.45);
            sweetSpot = $"CPU/iGPU mode: target compact 2B–4B GGUFs <= {maxCpuGb:F1} GB (fits cleanly in {ramGb:F0} GB RAM).";
            title = $"Recommended for {gpuName} ({ramGb:F0} GB System RAM)";
        }

        return new
        {
            gpuName,
            vramTotalMb = Math.Max(0, hw.VramTotalMb),
            vramGb = Math.Round(vramGb, 1),
            ramTotalGb = Math.Round(ramGb, 1),
            sweetSpotText = sweetSpot,
            notificationTitle = title,
            notificationBody = $"{topPickSummary} {sweetSpot}"
        };
    }

    public async Task<object> GetRecommendedModelsAsync(CancellationToken ct = default)
    {
        var hw = await _hardware.GetStatsAsync();
        var picks = await BuildCuratedEntriesAsync(hw, ct);

        return new
        {
            hardware = BuildHardwareSummary(hw, picks),
            models = picks.Select(p => p.Payload).ToList()
        };
    }

    private sealed record QuantOption(string Quant, long EstBytes);

    private sealed record CuratedSpec(
        string RepoId,
        string Title,
        string Family,
        string Backend,
        string Category,
        bool IsMoe,
        string Reason,
        QuantOption[] Quants);

    private async Task<List<CuratedEntry>> BuildCuratedEntriesAsync(HardwareStats hw, CancellationToken ct = default)
    {
        // Curated catalog using real verified Hugging Face GGUF sizes & multi-quant ladders
        var specs = new CuratedSpec[]
        {
            new(
                "unsloth/Qwen3.8-27B-GGUF",
                "Qwen 3.8 27B (Native Heavyweight Coder)",
                "qwen38",
                "rustingstrata",
                "native",
                false,
                "Flagship dense native 27B coder & thinker; automatically picks UD-Q4_K_M/UD-Q6_K_XL on 16–32 GB+ or UD-Q3_K_XL/UD-Q4_K_M on 8+16 GB.",
                [
                    new("UD-Q6_K_XL", 24_800_000_000L),
                    new("UD-Q4_K_M", 16_570_000_000L),
                    new("UD-IQ4_XS", 14_400_000_000L),
                    new("UD-Q3_K_XL", 13_330_000_000L)
                ]),
            new(
                "huihui-ai/Huihui-Qwen3.8-27B-abliterated-GGUF",
                "Qwen 3.8 27B Abliterated (Uncensored Native)",
                "qwen38",
                "rustingstrata",
                "abliterated",
                false,
                "Top-ranked uncensored dense 27B model (4.5M+ downloads); runs natively on RustingStrata with high-IQ Q4/IQ4/Q3_K_XL options.",
                [
                    new("UD-Q6_K_XL", 24_820_000_000L),
                    new("UD-DW-Q4_K_M", 16_550_000_000L),
                    new("UD-IQ4_XS", 14_400_000_000L),
                    new("UD-Q3_K_XL", 13_330_000_000L),
                    new("UD-IQ2_S", 8_430_000_000L)
                ]),
            new(
                "unsloth/Qwen3-30B-A3B-GGUF",
                "Qwen 3 30B-A3B (Sparse MoE · 3B Active)",
                "qwen3",
                "llamacpp",
                "moe",
                true,
                "Sweet-spot 30B MoE (3B active): retains full Q4_K_M / IQ4_XS 4-bit accuracy while staying fast via hybrid GPU+RAM on 8+16 GB or GPU on 24 GB.",
                [
                    new("Q6_K", 25_230_000_000L),
                    new("Q4_K_M", 18_550_000_000L),
                    new("IQ4_XS", 16_430_000_000L)
                ]),
            new(
                "unsloth/Qwen4-35B-A3B-GGUF",
                "Qwen 4 35B-A3B (Native MoE · Thinking & Tools)",
                "qwen4",
                "rustingstrata",
                "moe",
                true,
                "35B-A3B sparse MoE (3B active) running natively on RustingStrata; uses UD-Q4_K_M on 32–48 GB+ rigs or fast UD-IQ2_XS on 8+16 GB.",
                [
                    new("UD-Q4_K_M", 35_190_000_000L),
                    new("UD-IQ4_XS", 32_040_000_000L),
                    new("UD-IQ2_XS", 24_470_000_000L),
                    new("UD-IQ1_S", 21_270_000_000L)
                ]),
            new(
                "SC117/Qwen4-35B-A3B-abliterated-UD-GGUF",
                "Qwen 4 35B-A3B Abliterated (Uncensored Native MoE)",
                "qwen4",
                "rustingstrata",
                "abliterated",
                true,
                "Uncensored Qwen 4 35B-A3B MoE running natively on RustingStrata with 3B active experts and fast hybrid mmap.",
                [
                    new("UD-Q4_K_M", 35_190_000_000L),
                    new("UD-IQ4_XS", 32_040_000_000L),
                    new("UD-IQ2_XS", 24_470_000_000L),
                    new("UD-IQ1_S", 21_270_000_000L)
                ]),
            new(
                "unsloth/Qwen3-32B-GGUF",
                "Qwen 3 32B (Dense Reasoning & Coding)",
                "qwen3",
                "llamacpp",
                "reasoning",
                false,
                "Dense 32B powerhouse (~17.7–19.8 GB); best on 24 GB+ VRAM or high-RAM systems.",
                [
                    new("Q4_K_M", 19_760_000_000L),
                    new("IQ4_XS", 17_720_000_000L)
                ]),
            new(
                "unsloth/Devstral-Small-2505-GGUF",
                "Devstral Small 24B (Software Engineering)",
                "mistral",
                "llamacpp",
                "coding",
                false,
                "Mistral's agentic software-engineering model (~13.4 GB Q4_K_M; full GPU on 16–24 GB VRAM).",
                [
                    new("Q4_K_M", 14_330_000_000L)
                ]),
            new(
                "unsloth/Qwen3-14B-GGUF",
                "Qwen 3 14B (Deep Logic & Architecture)",
                "qwen3",
                "llamacpp",
                "reasoning",
                false,
                "High-accuracy 14B architecture & coding model (~8.4 GB Q4_K_M; full GPU on 12 GB+, hybrid on 8 GB).",
                [
                    new("Q6_K", 12_130_000_000L),
                    new("Q4_K_M", 9_000_000_000L),
                    new("IQ4_XS", 8_050_000_000L)
                ]),
            new(
                "mradermacher/Qwen3-14B-abliterated-GGUF",
                "Qwen 3 14B Abliterated (Uncensored)",
                "qwen3",
                "llamacpp",
                "abliterated",
                false,
                "Uncensored Qwen 3 14B retaining strong coding & tool accuracy at Q4_K_M / IQ4_XS.",
                [
                    new("Q6_K", 12_130_000_000L),
                    new("Q4_K_M", 9_000_000_000L),
                    new("IQ4_XS", 8_050_000_000L)
                ]),
            new(
                "unsloth/gemma-3-12b-it-GGUF",
                "Gemma 3 12B Instruct (Vision + General)",
                "gemma",
                "llamacpp",
                "medium",
                false,
                "Clean instruction following with Vision mmproj (~6.8 GB Q4_K_M; full GPU on 10–12 GB+).",
                [
                    new("Q4_K_M", 7_300_000_000L)
                ]),
            new(
                "unsloth/Qwen3.5-9B-GGUF",
                "Qwen 3.5 9B (Native Agent & Vision)",
                "qwen35",
                "rustingstrata",
                "native",
                false,
                "Native RustingStrata 9B model (~5.3 GB Q4_K_M) running 100% on 8 GB+ GPUs with room for 64K context.",
                [
                    new("Q6_K", 7_620_000_000L),
                    new("Q4_K_M", 5_680_000_000L)
                ]),
            new(
                "mradermacher/Huihui-Qwen3.5-9B-abliterated-GGUF",
                "Qwen 3.5 9B Abliterated (Fast Native Uncensored)",
                "qwen35",
                "rustingstrata",
                "abliterated",
                false,
                "Best full-VRAM uncensored native pick for 8 GB GPUs (~5.2 GB Q4_K_M); zero IQ compromise vs 2-bit quants.",
                [
                    new("Q6_K", 7_570_000_000L),
                    new("Q4_K_M", 5_630_000_000L)
                ]),
            new(
                "unsloth/Qwen3-8B-GGUF",
                "Qwen 3 8B (All-Round Coding & Thinking)",
                "qwen3",
                "llamacpp",
                "coding",
                false,
                "Strong everyday thinking + tool model (~4.7 GB Q4_K_M) running 100% on 6–8 GB+ GPUs.",
                [
                    new("Q6_K", 6_760_000_000L),
                    new("Q4_K_M", 5_030_000_000L)
                ]),
            new(
                "mradermacher/Qwen3-8B-abliterated-GGUF",
                "Qwen 3 8B Abliterated (Full VRAM Uncensored)",
                "qwen3",
                "llamacpp",
                "abliterated",
                false,
                "Uncensored 8B model (~4.7 GB Q4_K_M) running 100% in 6–8 GB VRAM at full speed.",
                [
                    new("Q4_K_M", 5_030_000_000L)
                ]),
            new(
                "unsloth/DeepSeek-R1-0528-Qwen3-8B-GGUF",
                "DeepSeek-R1 Qwen3 8B Distill",
                "deepseek",
                "llamacpp",
                "reasoning",
                false,
                "Focused step-by-step reasoning distill (~4.7 GB Q4_K_M) sized for 6–8 GB+ GPUs.",
                [
                    new("Q4_K_M", 5_030_000_000L)
                ]),
            new(
                "unsloth/Qwen2.5-Coder-7B-Instruct-GGUF",
                "Qwen 2.5 Coder 7B Instruct",
                "qwen2",
                "llamacpp",
                "coding",
                false,
                "Fast, reliable coding specialist (~4.4 GB Q4_K_M) fitting cleanly inside 6–8 GB VRAM.",
                [
                    new("Q4_K_M", 4_680_000_000L)
                ]),
            new(
                "unsloth/Qwen3.5-4B-GGUF",
                "Qwen 3.5 4B (Fast Native · Compact)",
                "qwen35",
                "rustingstrata",
                "native",
                false,
                "Runs natively on RustingStrata at high speed on 4 GB+ GPUs or CPU-only systems.",
                [
                    new("Q4_K_M", 2_740_000_000L)
                ]),
            new(
                "mradermacher/Huihui-Qwen3.5-4B-abliterated-GGUF",
                "Qwen 3.5 4B Abliterated (Compact Native)",
                "qwen35",
                "rustingstrata",
                "abliterated",
                false,
                "Compact uncensored native model (~2.5 GB Q4_K_M) for 4 GB GPUs or CPU-only PCs.",
                [
                    new("Q4_K_M", 2_710_000_000L)
                ]),
            new(
                "unsloth/Qwen3-4B-GGUF",
                "Qwen 3 4B (Lightweight Thinking & Tools)",
                "qwen3",
                "llamacpp",
                "small",
                false,
                "Fast universal starter (~2.3 GB Q4_K_M) ideal for 4 GB VRAM or CPU/laptops.",
                [
                    new("Q4_K_M", 2_500_000_000L)
                ]),
            new(
                "unsloth/Qwen3.8-Flash-Next-GGUF",
                "Qwen 3.8 Flash Next (Workstation MoE)",
                "qwen38",
                "rustingstrata",
                "native",
                true,
                "Ultra-large workstation MoE (~61.8 GB minimum) for 64 GB+ RAM / multi-GPU rigs.",
                [
                    new("UD-IQ1_S", 66_380_000_000L)
                ])
        };

        // Hydrate curated repos in parallel so sizes, IQ, and tok/s match live HF files (falls back cleanly if offline)
        await HydrateRepoSnapshotsAsync(specs.Select(s => s.RepoId), ct);

        var allEntries = new List<(int RankScore, string Tier, CuratedEntry Entry)>();
        foreach (var s in specs)
        {
            var isNative = s.Backend == "rustingstrata";
            var isMoe = s.IsMoe;
            string bestQuant;
            long bestBytes;
            HardwareFit bestFit;
            SpeedEstimate bestSpd;
            IqEstimate bestIq;
            bool isLiveVerified = false;

            if (_repoCache.TryGetValue(s.RepoId, out var snap) && snap.Files.Count > 0)
            {
                var analyzed = AnalyzeSnapshotQuants(s.RepoId, snap, hw);
                if (analyzed.SortedQuants.Count > 0)
                {
                    var bIdx = analyzed.BestIndex >= 0 ? analyzed.BestIndex : 0;
                    var q = analyzed.SortedQuants[bIdx];
                    bestQuant = q.QuantLabel;
                    bestBytes = q.TotalBytes;
                    bestFit = EvaluateHardwareFit(bestBytes, analyzed.IsMoe, hw);
                    var ggufB = snap.GgufTotalB > 0 ? snap.GgufTotalB : (double?)null;
                    bestSpd = EstimateTokPerSec(bestBytes, analyzed.IsMoe, s.RepoId, bestQuant, analyzed.IsNative, hw, ggufB);
                    bestIq = EstimateEffectiveIq(s.RepoId, bestQuant, analyzed.IsMoe, ggufB);
                    isMoe = analyzed.IsMoe;
                    isNative = analyzed.IsNative;
                    isLiveVerified = true;
                }
                else
                {
                    (bestQuant, bestBytes, bestFit, bestSpd, bestIq) = PickFallbackCuratedQuant(s, hw, isNative);
                }
            }
            else
            {
                (bestQuant, bestBytes, bestFit, bestSpd, bestIq) = PickFallbackCuratedQuant(s, hw, isNative);
            }

            var item = (object)new
            {
                repoId = s.RepoId,
                title = s.Title,
                author = s.RepoId.Split('/')[0],
                family = s.Family,
                engineBackend = isNative ? "rustingstrata" : "llamacpp",
                category = s.Category,
                isMoe,
                isCurated = true,
                isLiveVerified,
                downloads = 0,
                likes = 0,
                recommendedQuant = bestQuant,
                effectiveIq = bestIq.EffectiveIq,
                quantRetentionPct = bestIq.RetentionPct,
                iqTier = bestIq.Tier,
                estSizeGb = Math.Round(bestBytes / 1073741824.0, 1),
                estTokLabel = bestSpd.Label,
                estTokMin = bestSpd.MinTok,
                estTokMax = bestSpd.MaxTok,
                speedTier = bestSpd.Tier,
                capabilities = InferCapabilities(s.RepoId, s.Reason, isMoe),
                summary = s.Reason,
                fitTier = bestFit.Tier,
                fitLabel = bestFit.Label,
                fitExplanation = bestFit.Explanation,
                fitScore = bestFit.Score
            };

            var speedAdj = bestSpd.Tier switch
            {
                "fast" => 45,
                "good" => 28,
                "slow" => -18,
                _ => -110
            };
            var fitAdj = bestFit.Tier == "recommended" ? 18 : (bestFit.Tier == "fits_gpu" ? 12 : 0);
            var nativeBonus = isNative ? 6 : 0;
            var rankScore = bestIq.EffectiveIq * 10 + speedAdj + fitAdj + nativeBonus;

            allEntries.Add((rankScore, bestFit.Tier, new CuratedEntry(s.RepoId, s.Title, bestFit, item)));
        }

        // Only recommend models that genuinely fit the user's machine (never "too_large" or "tight" unless ultra-low RAM)
        var fitting = allEntries
            .Where(x => x.Tier is "recommended" or "fits_gpu" or "hybrid")
            .OrderByDescending(x => x.RankScore)
            .Select(x => x.Entry)
            .ToList();

        if (fitting.Count == 0)
        {
            return allEntries
                .OrderBy(x => ((dynamic)x.Entry.Payload).estSizeGb)
                .Take(3)
                .Select(x => x.Entry)
                .ToList();
        }
        return fitting;
    }

    private static (string Quant, long EstBytes, HardwareFit Fit, SpeedEstimate Spd, IqEstimate Iq) PickFallbackCuratedQuant(CuratedSpec s, HardwareStats hw, bool isNative)
    {
        var evaluatedOpts = s.Quants.Select(opt =>
        {
            var fit = EvaluateHardwareFit(opt.EstBytes, s.IsMoe, hw);
            var spd = EstimateTokPerSec(opt.EstBytes, s.IsMoe, s.RepoId, opt.Quant, isNative, hw);
            var iq = EstimateEffectiveIq(s.RepoId, opt.Quant, s.IsMoe);
            var comp = ComputeCompositeQuantScore(fit, spd, iq);
            return (opt, fit, spd, iq, comp);
        }).ToList();

        var best = evaluatedOpts
            .Where(x => x.fit.Tier is "recommended" or "fits_gpu" or "hybrid")
            .OrderByDescending(x => x.comp)
            .ThenBy(x => x.opt.EstBytes)
            .FirstOrDefault();

        if (best.opt is null)
        {
            best = evaluatedOpts.OrderBy(x => x.opt.EstBytes).First();
        }

        return (best.opt.Quant, best.opt.EstBytes, best.fit, best.spd, best.iq);
    }

    public async Task<object> SearchModelsAsync(string query, string category, string sort = "downloads", CancellationToken ct = default)
    {
        var hw = await _hardware.GetStatsAsync();
        var cat = (category ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(query) && cat == "recommended")
        {
            return await GetRecommendedModelsAsync(ct);
        }

        var trimmedQuery = query?.Trim() ?? "";
        var sortNorm = (sort ?? "downloads").Trim().ToLowerInvariant();
        var hfSort = sortNorm switch
        {
            "likes" => "likes",
            "recent" or "lastmodified" => "lastModified",
            _ => "downloads"
        };

        string[] queries;
        int limitPerQuery;
        if (!string.IsNullOrEmpty(trimmedQuery))
        {
            queries = [trimmedQuery];
            limitPerQuery = 32;
        }
        else
        {
            (queries, limitPerQuery) = cat switch
            {
                "abliterated" => (new[] { "abliterated", "uncensored" }, 18),
                "native" => (new[] { "Qwen4", "Qwen3.8", "Qwen3.5" }, 14),
                "coding" => (new[] { "Coder", "Devstral" }, 18),
                "reasoning" => (new[] { "DeepSeek-R1", "QwQ", "Thinking" }, 14),
                "vision" => (new[] { "VL", "gemma-3" }, 16),
                "small" => (new[] { "8B", "7B", "4B" }, 14),
                "medium" => (new[] { "14B", "12B" }, 18),
                "moe" => (new[] { "A3B", "MoE" }, 18),
                _ => (new[] { "" }, 45) // "popular" or default: most popular/downloaded GGUFs
            };
        }

        var tasks = queries.Select(async q =>
        {
            var searchParam = string.IsNullOrWhiteSpace(q) ? "" : $"search={Uri.EscapeDataString(q)}&";
            var url = $"https://huggingface.co/api/models?{searchParam}filter=gguf&sort={hfSort}&direction=-1&limit={limitPerQuery}&expand[]=siblings&expand[]=gguf&expand[]=downloads&expand[]=likes&expand[]=tags&expand[]=pipeline_tag";
            try
            {
                var json = await _apiHttp.GetStringAsync(url, ct);
                return ParseHfRawArray(json);
            }
            catch
            {
                return new List<HfRawCandidate>();
            }
        });

        var batches = await Task.WhenAll(tasks);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var merged = new List<HfRawCandidate>();
        foreach (var batch in batches)
        {
            foreach (var candidate in batch)
            {
                if (seen.Add(candidate.RepoId))
                {
                    merged.Add(candidate);
                }
            }
        }

        IEnumerable<HfRawCandidate> preOrdered = hfSort switch
        {
            "likes" => merged.OrderByDescending(x => x.Likes).ThenByDescending(x => x.Downloads),
            "lastModified" => merged,
            _ => merged.OrderByDescending(x => x.Downloads).ThenByDescending(x => x.Likes)
        };

        var topCandidates = preOrdered.Take(24).ToList();

        // Hydrate real HF file byte sizes + gguf metadata in parallel (~300ms batch, 0ms when cached)
        await HydrateRepoSnapshotsAsync(topCandidates.Select(c => c.RepoId), ct);

        var hydratedEntries = new List<HfHydratedEntry>();
        foreach (var c in topCandidates)
        {
            _repoCache.TryGetValue(c.RepoId, out var snap);
            hydratedEntries.Add(BuildSearchEntryPayload(c, snap, cat, hw));
        }

        IEnumerable<HfHydratedEntry> finalOrdered = sortNorm switch
        {
            "best_pc" => hydratedEntries
                .OrderByDescending(x => x.FitsPc)
                .ThenByDescending(x => x.PcRankScore)
                .ThenByDescending(x => x.Downloads),
            "fastest" => hydratedEntries
                .OrderByDescending(x => x.FitsPc)
                .ThenByDescending(x => x.EstTokMax)
                .ThenByDescending(x => x.EffectiveIq),
            "likes" => hydratedEntries.OrderByDescending(x => x.Likes).ThenByDescending(x => x.Downloads),
            "recent" or "lastmodified" => hydratedEntries,
            _ => hydratedEntries.OrderByDescending(x => x.Downloads).ThenByDescending(x => x.Likes)
        };

        var items = finalOrdered.Select(x => x.Payload).ToList();

        return new
        {
            hardware = BuildHardwareSummary(hw),
            models = items
        };
    }

    private sealed record HfRawCandidate(
        string RepoId,
        long Downloads,
        long Likes,
        string TagBlob,
        double GgufTotalB,
        string GgufArch,
        List<string> SiblingGgufs);

    private sealed record HfHydratedEntry(
        string RepoId,
        long Downloads,
        long Likes,
        bool FitsPc,
        int PcRankScore,
        int EstTokMax,
        int EffectiveIq,
        object Payload);

    private static List<HfRawCandidate> ParseHfRawArray(string json)
    {
        var list = new List<HfRawCandidate>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;

        foreach (var el in doc.RootElement.EnumerateArray())
        {
            var repoId = el.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
            if (string.IsNullOrWhiteSpace(repoId) || !repoId.Contains('/')) continue;

            var pipelineTag = el.TryGetProperty("pipeline_tag", out var ptEl) ? ptEl.GetString() ?? "" : "";
            var tagsList = new List<string>();
            if (el.TryGetProperty("tags", out var tagsEl) && tagsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var t in tagsEl.EnumerateArray())
                {
                    if (t.GetString() is string ts) tagsList.Add(ts);
                }
            }
            var tagBlob = string.Join(" ", tagsList);

            double ggufTotalB = 0;
            string ggufArch = "";
            if (el.TryGetProperty("gguf", out var ggufEl) && ggufEl.ValueKind == JsonValueKind.Object)
            {
                if (ggufEl.TryGetProperty("total", out var totEl) && totEl.TryGetDouble(out var tot) && tot > 0)
                {
                    ggufTotalB = tot / 1e9;
                }
                if (ggufEl.TryGetProperty("architecture", out var archEl))
                {
                    ggufArch = archEl.GetString() ?? "";
                }
            }

            if (IsNonChatGguf(repoId, pipelineTag, tagBlob, ggufArch)) continue;

            var downloads = el.TryGetProperty("downloads", out var dlEl) && dlEl.TryGetInt64(out var dl) ? dl : 0L;
            var likes = el.TryGetProperty("likes", out var lkEl) && lkEl.TryGetInt64(out var lk) ? lk : 0L;

            var siblingGgufs = new List<string>();
            if (el.TryGetProperty("siblings", out var sibEl) && sibEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in sibEl.EnumerateArray())
                {
                    var rfile = s.TryGetProperty("rfilename", out var rfEl) ? rfEl.GetString() ?? "" : "";
                    if (rfile.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
                    {
                        siblingGgufs.Add(rfile);
                    }
                }
            }

            list.Add(new HfRawCandidate(repoId, downloads, likes, tagBlob, ggufTotalB, ggufArch, siblingGgufs));
        }

        return list;
    }

    private static HfHydratedEntry BuildSearchEntryPayload(HfRawCandidate c, RepoSnapshot? snap, string cat, HardwareStats hw)
    {
        bool isLiveVerified = snap is not null && snap.Files.Count > 0;
        var effectiveTotalB = (snap?.GgufTotalB > 0 ? snap.GgufTotalB : c.GgufTotalB);
        var effectiveArch = !string.IsNullOrWhiteSpace(snap?.GgufArch) ? snap!.GgufArch : c.GgufArch;
        double? ggufTotalOpt = effectiveTotalB > 0 ? effectiveTotalB : null;

        bool isNative;
        bool isMoe;
        long estBytes;
        string? bestQuantLabel;
        HardwareFit fit;
        SpeedEstimate spd;
        IqEstimate iq;

        if (isLiveVerified)
        {
            var analyzed = AnalyzeSnapshotQuants(c.RepoId, snap!, hw);
            isNative = analyzed.IsNative;
            isMoe = analyzed.IsMoe;
            if (analyzed.SortedQuants.Count > 0)
            {
                var rep = analyzed.SortedQuants[analyzed.BestIndex >= 0 ? analyzed.BestIndex : 0];
                estBytes = rep.TotalBytes;
                bestQuantLabel = rep.QuantLabel;
                fit = EvaluateHardwareFit(estBytes, isMoe, hw);
                spd = EstimateTokPerSec(estBytes, isMoe, c.RepoId, bestQuantLabel, isNative, hw, ggufTotalOpt);
                iq = EstimateEffectiveIq(c.RepoId, bestQuantLabel, isMoe, ggufTotalOpt);
            }
            else
            {
                estBytes = EstimateBytesFromName(c.RepoId, isMoe, ggufTotalOpt);
                bestQuantLabel = null;
                fit = EvaluateHardwareFit(estBytes, isMoe, hw);
                spd = EstimateTokPerSec(estBytes, isMoe, c.RepoId, null, isNative, hw, ggufTotalOpt);
                iq = EstimateEffectiveIq(c.RepoId, null, isMoe, ggufTotalOpt);
            }
        }
        else
        {
            isNative = DetectIsNative(c.RepoId, effectiveArch);
            isMoe = DetectIsMoe(c.RepoId, effectiveArch);
            (estBytes, bestQuantLabel) = EstimateBestRepoQuantBytesFromNames(c.SiblingGgufs, c.RepoId, isMoe, isNative, hw, ggufTotalOpt);
            fit = EvaluateHardwareFit(estBytes, isMoe, hw);
            spd = EstimateTokPerSec(estBytes, isMoe, c.RepoId, bestQuantLabel, isNative, hw, ggufTotalOpt);
            iq = EstimateEffectiveIq(c.RepoId, bestQuantLabel, isMoe, ggufTotalOpt);
        }

        var fitsPc = fit.Tier is "recommended" or "fits_gpu" or "hybrid";
        var speedAdj = spd.Tier switch
        {
            "fast" => 45,
            "good" => 28,
            "slow" => -18,
            _ => -110
        };
        var fitAdj = fit.Tier == "recommended" ? 18 : (fit.Tier == "fits_gpu" ? 12 : (fit.Tier == "hybrid" ? 4 : -200));
        var pcRankScore = iq.EffectiveIq * 10 + speedAdj + fitAdj + (isNative ? 6 : 0);

        var payload = (object)new
        {
            repoId = c.RepoId,
            title = c.RepoId.Split('/').Last(),
            author = c.RepoId.Split('/')[0],
            family = InferFamily(c.RepoId),
            engineBackend = isNative ? "rustingstrata" : "llamacpp",
            category = cat,
            isMoe,
            isCurated = false,
            isLiveVerified,
            downloads = c.Downloads,
            likes = c.Likes,
            recommendedQuant = bestQuantLabel ?? "",
            effectiveIq = iq.EffectiveIq,
            quantRetentionPct = iq.RetentionPct,
            iqTier = iq.Tier,
            estSizeGb = Math.Round(estBytes / 1073741824.0, 1),
            estTokLabel = spd.Label,
            estTokMin = spd.MinTok,
            estTokMax = spd.MaxTok,
            speedTier = spd.Tier,
            capabilities = InferCapabilities(c.RepoId, c.TagBlob, isMoe),
            summary = isLiveVerified
                ? $"Live HF fit · Best quant: {bestQuantLabel ?? "GGUF"} ({Math.Round(estBytes / 1073741824.0, 1)} GB)"
                : "Click to inspect GGUF quantizations, VRAM fit & download options.",
            fitTier = fit.Tier,
            fitLabel = fit.Label,
            fitExplanation = fit.Explanation,
            fitScore = fit.Score
        };

        return new HfHydratedEntry(c.RepoId, c.Downloads, c.Likes, fitsPc, pcRankScore, spd.MaxTok, iq.EffectiveIq, payload);
    }

    private async Task HydrateRepoSnapshotsAsync(IEnumerable<string> repoIds, CancellationToken ct)
    {
        var pending = repoIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(id => !_repoCache.TryGetValue(id, out var cached) || DateTime.UtcNow - cached.FetchedUtc >= RepoCacheTtl)
            .ToList();

        if (pending.Count == 0) return;

        using var sem = new SemaphoreSlim(10);
        using var batchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        batchCts.CancelAfter(TimeSpan.FromMilliseconds(3800));

        var tasks = pending.Select(async id =>
        {
            try
            {
                await sem.WaitAsync(batchCts.Token);
                try
                {
                    await GetOrFetchRepoSnapshotAsync(id, batchCts.Token);
                }
                finally
                {
                    sem.Release();
                }
            }
            catch
            {
                // Partial results cleanly fall back to gguf.total estimation
            }
        });

        await Task.WhenAll(tasks);
    }

    private async Task<RepoSnapshot> GetOrFetchRepoSnapshotAsync(string repoId, CancellationToken ct)
    {
        if (_repoCache.TryGetValue(repoId, out var cached) &&
            DateTime.UtcNow - cached.FetchedUtc < RepoCacheTtl &&
            cached.Files.Count > 0)
        {
            return cached;
        }

        var files = new List<RepoFileEntry>();
        double ggufTotalB = 0;
        string ggufArch = "";

        try
        {
            var blobJson = await _apiHttp.GetStringAsync($"https://huggingface.co/api/models/{repoId}?blobs=true", ct);
            using var doc = JsonDocument.Parse(blobJson);
            var root = doc.RootElement;

            if (root.TryGetProperty("gguf", out var ggufEl) && ggufEl.ValueKind == JsonValueKind.Object)
            {
                if (ggufEl.TryGetProperty("total", out var totEl) && totEl.TryGetDouble(out var tot) && tot > 0)
                {
                    ggufTotalB = tot / 1e9;
                }
                if (ggufEl.TryGetProperty("architecture", out var archEl))
                {
                    ggufArch = archEl.GetString() ?? "";
                }
            }

            if (root.TryGetProperty("siblings", out var sibEl) && sibEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in sibEl.EnumerateArray())
                {
                    var path = s.TryGetProperty("rfilename", out var rfEl) ? rfEl.GetString() ?? "" : "";
                    if (!path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)) continue;

                    long size = 0;
                    if (s.TryGetProperty("lfs", out var lfsEl) && lfsEl.ValueKind == JsonValueKind.Object &&
                        lfsEl.TryGetProperty("size", out var lsEl) && lsEl.TryGetInt64(out var lfsSize))
                    {
                        size = lfsSize;
                    }
                    else if (s.TryGetProperty("size", out var sEl) && sEl.TryGetInt64(out var plainSize))
                    {
                        size = plainSize;
                    }

                    files.Add(new RepoFileEntry(path, size));
                }
            }
        }
        catch
        {
            // Fall through to /tree/main fallback
        }

        if (files.Count == 0 || files.All(f => f.Size <= 0))
        {
            files.Clear();
            string treeJson;
            try
            {
                treeJson = await _apiHttp.GetStringAsync($"https://huggingface.co/api/models/{repoId}/tree/main?recursive=true", ct);
            }
            catch
            {
                treeJson = await _apiHttp.GetStringAsync($"https://huggingface.co/api/models/{repoId}/tree/main", ct);
            }

            using var doc = JsonDocument.Parse(treeJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in doc.RootElement.EnumerateArray())
                {
                    var type = entry.TryGetProperty("type", out var tEl) ? tEl.GetString() : "";
                    if (!string.Equals(type, "file", StringComparison.OrdinalIgnoreCase)) continue;
                    var path = entry.TryGetProperty("path", out var pEl) ? pEl.GetString() ?? "" : "";
                    if (!path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)) continue;

                    long size = 0;
                    if (entry.TryGetProperty("lfs", out var lfsEl) && lfsEl.ValueKind == JsonValueKind.Object &&
                        lfsEl.TryGetProperty("size", out var lsEl) && lsEl.TryGetInt64(out var lfsSize))
                    {
                        size = lfsSize;
                    }
                    else if (entry.TryGetProperty("size", out var sEl) && sEl.TryGetInt64(out var plainSize))
                    {
                        size = plainSize;
                    }

                    files.Add(new RepoFileEntry(path, size));
                }
            }
        }

        var snapshot = new RepoSnapshot(repoId, files, ggufTotalB, ggufArch, DateTime.UtcNow);
        if (files.Count > 0)
        {
            _repoCache[repoId] = snapshot;
        }
        return snapshot;
    }

    private static bool DetectIsNative(string repoId, string? ggufArch)
    {
        return GgufInspector.IsRustingStrataSupported(
            new GgufInfo(ggufArch ?? "", "", null, !string.IsNullOrWhiteSpace(ggufArch)),
            repoId);
    }

    private static bool DetectIsMoe(string repoId, string? ggufArch)
    {
        var lower = repoId.ToLowerInvariant();
        if (lower.Contains("a3b") || lower.Contains("moe") || lower.Contains("30b-a") || lower.Contains("35b-a"))
            return true;
        var arch = (ggufArch ?? "").ToLowerInvariant();
        return arch.Contains("moe") || arch.Contains("qwen4exp") || arch.Contains("qwen3next") ||
               arch.Contains("deepseek2") || arch.Contains("mixtral");
    }

    private static AnalyzedRepo AnalyzeSnapshotQuants(
        string repoId,
        RepoSnapshot snapshot,
        HardwareStats hw,
        Dictionary<string, string>? localByFile = null)
    {
        var isNative = DetectIsNative(repoId, snapshot.GgufArch);
        var isMoe = DetectIsMoe(repoId, snapshot.GgufArch);
        double? ggufTotalB = snapshot.GgufTotalB > 0 ? snapshot.GgufTotalB : null;

        var mmprojFiles = snapshot.Files
            .Where(f => Path.GetFileName(f.Path).Contains("mmproj", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(f => Path.GetFileName(f.Path).Contains("BF16", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(f.Path).Contains("F16", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var bestMmproj = mmprojFiles.FirstOrDefault() ?? new RepoFileEntry("", 0);

        var groups = new Dictionary<string, List<RepoFileEntry>>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in snapshot.Files)
        {
            if (IsAuxiliaryGguf(f.Path)) continue;

            var shardMatch = ShardFileRegex().Match(f.Path);
            var key = shardMatch.Success ? f.Path[..shardMatch.Index] : f.Path;
            if (!groups.TryGetValue(key, out var list))
            {
                list = [];
                groups[key] = list;
            }
            list.Add(f);
        }

        var vramGb = (hw.VramTotalMb > 0 ? hw.VramTotalMb : 8192) / 1024.0;
        var ramGb = hw.RamTotalGb > 0 ? hw.RamTotalGb : 16.0;

        var quants = new List<QuantItem>();
        foreach (var kv in groups)
        {
            var filesOrdered = kv.Value.OrderBy(x => x.Path, StringComparer.OrdinalIgnoreCase).ToList();
            var totalBytes = filesOrdered.Sum(x => x.Size);
            var firstName = Path.GetFileName(filesOrdered[0].Path);
            var label = ExtractQuantLabel(firstName);
            if (totalBytes <= 0)
            {
                totalBytes = EstimateQuantBytesFromName(repoId, label, isMoe, ggufTotalB);
            }
            var fit = EvaluateHardwareFit(totalBytes, isMoe, hw);
            var spd = EstimateTokPerSec(totalBytes, isMoe, repoId, label, isNative, hw, ggufTotalB);
            var iq = EstimateEffectiveIq(repoId, label, isMoe, ggufTotalB);
            var sizeGb = totalBytes / (1024.0 * 1024.0 * 1024.0);
            var vramPct = Math.Clamp((int)Math.Round((sizeGb / Math.Max(1.0, vramGb)) * 100.0), 0, 200);
            var totalMemPct = Math.Clamp((int)Math.Round((sizeGb / Math.Max(1.0, vramGb + ramGb)) * 100.0), 0, 120);
            string? installedPath = null;
            localByFile?.TryGetValue(firstName, out installedPath);

            var compositeScore = ComputeCompositeQuantScore(fit, spd, iq);

            quants.Add(new QuantItem(
                label,
                GetQuantHint(label),
                filesOrdered.Select(x => x.Path).ToList(),
                totalBytes,
                Math.Round(sizeGb, 2),
                filesOrdered.Count,
                fit.Tier,
                fit.Label,
                fit.Explanation,
                spd.Label,
                spd.Tier,
                iq.EffectiveIq,
                iq.RetentionPct,
                iq.Tier,
                vramPct,
                totalMemPct,
                installedPath is not null,
                installedPath ?? "",
                compositeScore));
        }

        var sorted = quants
            .OrderByDescending(q => q.CompositeScore)
            .ThenBy(q => q.TotalBytes)
            .ToList();

        var bestIndex = sorted.FindIndex(q => q.FitTier is "recommended" or "fits_gpu" or "hybrid");

        return new AnalyzedRepo(sorted, bestIndex, bestMmproj, isNative, isMoe);
    }

    private static bool IsNonChatGguf(string repoId, string? pipelineTag, string tagBlob, string? ggufArch = null)
    {
        var arch = (ggufArch ?? "").Trim().ToLowerInvariant();
        if (arch is "audiocpp" or "whisper" or "clip" or "bert" or "nomic-bert" or "t5" or "flux" or "sdxl" or "wan" or "mimi" or "dac")
        {
            return true;
        }
        var pt = (pipelineTag ?? "").Trim().ToLowerInvariant();
        if (pt is "text-to-video" or "image-to-video" or "text-to-image" or "text-to-audio" or
            "text-to-speech" or "automatic-speech-recognition" or "feature-extraction" or
            "sentence-similarity" or "audio-to-audio" or "image-segmentation")
        {
            return true;
        }
        var lower = $"{repoId} {tagBlob}".ToLowerInvariant();
        return lower.Contains("audio.cpp") || lower.Contains("whisper") || lower.Contains("moss-music") ||
               lower.Contains("wan2") || lower.Contains("-i2v") || lower.Contains("-t2v") ||
               lower.Contains("animate-14b") || lower.Contains("flux.") || lower.Contains("sdxl") ||
               lower.Contains("z-image") || lower.Contains("-image-turbo") || lower.Contains("image-gen") ||
               lower.Contains("stable-diffusion") || lower.Contains("controlnet") ||
               lower.Contains("kokoro") || lower.Contains("orpheus-tts") ||
               lower.Contains("embed") || lower.Contains("rerank") || lower.Contains("bge-");
    }

    public async Task<object> GetModelFilesAsync(string repoId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(repoId) || !repoId.Contains('/'))
        {
            throw new ArgumentException("Invalid Hugging Face repository ID.");
        }

        var hwTask = _hardware.GetStatsAsync();
        var snapTask = GetOrFetchRepoSnapshotAsync(repoId, ct);
        await Task.WhenAll(hwTask, snapTask);
        var hw = hwTask.Result;
        var snap = snapTask.Result;

        var localModels = _storage.ScanLocalModels();
        var localByFile = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var lm in localModels)
        {
            localByFile[Path.GetFileName(lm.Path)] = lm.Path;
        }

        var analyzed = AnalyzeSnapshotQuants(repoId, snap, hw, localByFile);

        var outputQuants = analyzed.SortedQuants.Select((q, idx) => new
        {
            quantLabel = q.QuantLabel,
            quantHint = q.QuantHint,
            files = q.Files,
            totalBytes = q.TotalBytes,
            sizeGb = q.SizeGb,
            shardCount = q.ShardCount,
            fitTier = q.FitTier,
            fitLabel = q.FitLabel,
            fitExplanation = q.FitExplanation,
            estTokLabel = q.EstTokLabel,
            speedTier = q.SpeedTier,
            effectiveIq = q.EffectiveIq,
            quantRetentionPct = q.QuantRetentionPct,
            iqTier = q.IqTier,
            vramPct = q.VramPct,
            totalMemPct = q.TotalMemPct,
            isInstalled = q.IsInstalled,
            installedPath = q.InstalledPath,
            isBestPick = idx == analyzed.BestIndex
        }).ToList();

        return new
        {
            repoId,
            title = repoId.Split('/').Last(),
            author = repoId.Split('/')[0],
            engineBackend = analyzed.IsNative ? "rustingstrata" : "llamacpp",
            isMoe = analyzed.IsMoe,
            capabilities = InferCapabilities(repoId, analyzed.BestMmproj.Path, analyzed.IsMoe),
            hardware = BuildHardwareSummary(hw),
            mmprojFile = string.IsNullOrEmpty(analyzed.BestMmproj.Path) ? null : analyzed.BestMmproj.Path,
            mmprojBytes = analyzed.BestMmproj.Size,
            quants = outputQuants
        };
    }

    private sealed record QuantItem(
        string QuantLabel,
        string QuantHint,
        List<string> Files,
        long TotalBytes,
        double SizeGb,
        int ShardCount,
        string FitTier,
        string FitLabel,
        string FitExplanation,
        string EstTokLabel,
        string SpeedTier,
        int EffectiveIq,
        int QuantRetentionPct,
        string IqTier,
        int VramPct,
        int TotalMemPct,
        bool IsInstalled,
        string InstalledPath,
        int CompositeScore);

    private sealed record SpeedEstimate(int MinTok, int MaxTok, string Label, string Tier);

    private static SpeedEstimate EstimateTokPerSec(long sizeBytes, bool isMoe, string repoId, string? quantLabel, bool isNativeStrata, HardwareStats hw, double? ggufTotalB = null)
    {
        var vramGb = Math.Max(0, hw.VramTotalMb) / 1024.0;
        var ramGb = hw.RamTotalGb > 0 ? hw.RamTotalGb : 16.0;
        var sizeGb = Math.Max(0.4, sizeBytes / 1_073_741_824.0);
        var gpuBw = InferGpuBandwidthGbPerSec(hw.GpuName);
        var effectiveVramBw = gpuBw * 0.78;
        var ramBw = isNativeStrata && isMoe ? 56.0 : 40.0;

        var (totalB, activeB) = ExtractParamsFromName(repoId, isMoe, ggufTotalB);
        var bpw = !string.IsNullOrWhiteSpace(quantLabel) ? GetQuantBpw(quantLabel) : 5.0;

        double activeGb;
        if (isMoe)
        {
            var effActB = activeB > 0 ? activeB : Math.Max(2.5, totalB * 0.1);
            activeGb = effActB * (bpw / 8.0) + 0.16;
            activeGb = Math.Min(sizeGb * 0.5, activeGb);
        }
        else
        {
            activeGb = sizeGb;
        }

        double timePerTokenSec;
        bool isFullGpu = false;
        if (vramGb < 1.5)
        {
            // CPU-only / iGPU
            timePerTokenSec = sizeGb <= ramGb * 0.94
                ? activeGb / ramBw
                : (activeGb * 0.5 / ramBw) + (activeGb * 0.5 / 3.5);
        }
        else
        {
            var kvOverheadGb = isMoe ? 1.4 : 0.9;
            var usableVramGb = Math.Max(1.0, vramGb - kvOverheadGb);
            var physTotalGb = vramGb + ramGb * 0.98;
            isFullGpu = sizeGb <= usableVramGb;

            if (isFullGpu)
            {
                timePerTokenSec = activeGb / effectiveVramBw;
            }
            else if (isMoe && sizeGb <= physTotalGb)
            {
                var vramHitFrac = Math.Clamp((usableVramGb / Math.Max(3.0, sizeGb)) * 2.1, 0.35, isNativeStrata ? 0.88 : 0.72);
                timePerTokenSec = (activeGb * vramHitFrac / effectiveVramBw) + (activeGb * (1.0 - vramHitFrac) / ramBw);
            }
            else if (sizeGb <= physTotalGb)
            {
                var onGpuFrac = Math.Clamp(usableVramGb / sizeGb, 0.08, 0.92);
                timePerTokenSec = (activeGb * onGpuFrac / effectiveVramBw) + (activeGb * (1.0 - onGpuFrac) / ramBw);
            }
            else
            {
                var excessRatio = Math.Clamp((sizeGb - physTotalGb) / sizeGb, 0.02, 0.75);
                var nvmeBw = 3.5;
                var diskPart = activeGb * excessRatio * (isMoe ? 0.55 : 1.0);
                var memPart = Math.Max(0.1, activeGb - diskPart);
                var vramHitFrac = Math.Clamp((usableVramGb / Math.Max(3.0, sizeGb)) * 1.8, 0.20, 0.65);
                timePerTokenSec = ((memPart * vramHitFrac) / effectiveVramBw)
                                + ((memPart * (1.0 - vramHitFrac)) / ramBw)
                                + (diskPart / nvmeBw);
            }
        }

        var overhead = isFullGpu ? 0.0042 : (isMoe && isNativeStrata && vramGb >= 1.5 ? 0.0072 : 0.011);
        var rawTok = 1.0 / Math.Max(0.007, timePerTokenSec + overhead);
        var minTok = Math.Max(1, (int)Math.Floor(rawTok * 0.86));
        var maxTok = Math.Max(minTok + 1, (int)Math.Ceiling(rawTok * 1.14));

        string label;
        string tier;
        if (rawTok < 2.0)
        {
            label = "< 2 tok/s";
            tier = "very_slow";
        }
        else
        {
            label = $"~{minTok}–{maxTok} tok/s";
            tier = rawTok >= 28.0 ? "fast" : (rawTok >= 14.0 ? "good" : (rawTok >= 5.0 ? "slow" : "very_slow"));
        }
        return new SpeedEstimate(minTok, maxTok, label, tier);
    }

    private static double InferGpuBandwidthGbPerSec(string? gpuName)
    {
        var g = (gpuName ?? "").ToLowerInvariant();
        if (g.Contains("5090")) return 1792.0;
        if (g.Contains("5080")) return 960.0;
        if (g.Contains("5070") && g.Contains("laptop")) return 384.0;
        if (g.Contains("5070")) return 672.0;
        if (g.Contains("4090") && g.Contains("laptop")) return 576.0;
        if (g.Contains("4090")) return 1008.0;
        if (g.Contains("4080") && g.Contains("laptop")) return 432.0;
        if (g.Contains("4080")) return 716.0;
        if (g.Contains("4070") && g.Contains("laptop")) return 256.0;
        if (g.Contains("4070")) return 504.0;
        if (g.Contains("4060")) return 256.0;
        if (g.Contains("4050")) return 192.0;
        if (g.Contains("3090")) return 936.0;
        if (g.Contains("3080")) return 760.0;
        if (g.Contains("3070")) return 448.0;
        if (g.Contains("3060")) return 360.0;
        if (g.Contains("3050")) return 224.0;
        if (g.Contains("2080")) return 448.0;
        if (g.Contains("2070")) return 448.0;
        if (g.Contains("2060")) return 336.0;
        // AMD Radeon
        if (g.Contains("7900 xtx")) return 960.0;
        if (g.Contains("7900")) return 800.0;
        if (g.Contains("7800")) return 624.0;
        if (g.Contains("7700")) return 432.0;
        if (g.Contains("7600")) return 288.0;
        if (g.Contains("9070")) return 640.0;
        if (g.Contains("6900") || g.Contains("6800")) return 512.0;
        if (g.Contains("6700")) return 384.0;
        // Intel Arc
        if (g.Contains("a770") || g.Contains("a750")) return 512.0;
        if (g.Contains("b580") || g.Contains("b570")) return 456.0;
        return 256.0;
    }

    private static (double TotalB, double ActiveB) ExtractParamsFromName(string repoId, bool isMoe, double? ggufTotalB = null)
    {
        double totalB = 8.0;
        double activeB = 0.0;
        if (ggufTotalB is > 0.1)
        {
            totalB = ggufTotalB.Value;
        }
        else
        {
            var mTotal = Regex.Match(repoId, @"(\d+(?:\.\d+)?)\s*B\b", RegexOptions.IgnoreCase);
            if (mTotal.Success && double.TryParse(mTotal.Groups[1].Value, out var tb) && tb > 0)
            {
                totalB = tb;
            }
        }
        var mAct = Regex.Match(repoId, @"[-_]A(\d+(?:\.\d+)?)B\b", RegexOptions.IgnoreCase);
        if (mAct.Success && double.TryParse(mAct.Groups[1].Value, out var ab) && ab > 0)
        {
            activeB = ab;
        }
        else if (isMoe)
        {
            activeB = Math.Max(2.5, totalB * 0.1);
        }
        return (totalB, activeB);
    }

    private static (long Bytes, string? QuantLabel) EstimateBestRepoQuantBytesFromNames(
        List<string> siblingGgufs,
        string repoId,
        bool isMoe,
        bool isNative,
        HardwareStats hw,
        double? ggufTotalB = null)
    {
        if (siblingGgufs.Count > 0)
        {
            var seenStems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var candidateSizes = new List<(int Score, long Bytes, string QuantLabel)>();

            foreach (var rfile in siblingGgufs)
            {
                if (IsAuxiliaryGguf(rfile)) continue;

                var shardMatch = ShardFileRegex().Match(rfile);
                var stem = shardMatch.Success ? rfile[..shardMatch.Index] : rfile;
                if (!seenStems.Add(stem)) continue;

                var qLabel = ExtractQuantLabel(Path.GetFileName(rfile));
                var estBytes = EstimateQuantBytesFromName(repoId, qLabel, isMoe, ggufTotalB);
                var fit = EvaluateHardwareFit(estBytes, isMoe, hw);
                var spd = EstimateTokPerSec(estBytes, isMoe, repoId, qLabel, isNative, hw, ggufTotalB);
                var iq = EstimateEffectiveIq(repoId, qLabel, isMoe, ggufTotalB);
                var comp = ComputeCompositeQuantScore(fit, spd, iq);
                candidateSizes.Add((comp, estBytes, qLabel));
            }

            if (candidateSizes.Count > 0)
            {
                var best = candidateSizes.OrderByDescending(c => c.Score).ThenBy(c => c.Bytes).First();
                return (best.Bytes, best.QuantLabel);
            }
        }

        return (EstimateBytesFromName(repoId, isMoe, ggufTotalB), null);
    }

    private sealed record IqEstimate(int EffectiveIq, int RetentionPct, string Tier);

    private static double GetQuantQualityRetention(string? quantLabel)
    {
        var u = (quantLabel ?? "").ToUpperInvariant();
        if (u.Contains("BF16") || u.Contains("F16")) return 1.00;
        if (u.Contains("Q8")) return 0.995;
        if (u.Contains("Q6_K")) return 0.985;
        if (u.Contains("Q5_K") || u.Contains("Q5_0")) return 0.975;
        if (u.Contains("Q4_K_XL") || u.Contains("Q4_K_M") || u.Contains("MXFP4")) return 0.955;
        if (u.Contains("Q4_K_S") || u.Contains("Q4_0") || u.Contains("IQ4_NL")) return 0.945;
        if (u.Contains("IQ4_XS")) return 0.935;
        if (u.Contains("Q3_K_XL") || u.Contains("Q3_K_L")) return 0.910;
        if (u.Contains("Q3_K_M")) return 0.895;
        if (u.Contains("IQ3_M") || u.Contains("IQ3_S") || u.Contains("Q3_K_S")) return 0.875;
        if (u.Contains("IQ3_XXS") || u.Contains("IQ3_XS")) return 0.855;
        if (u.Contains("Q2_K_XL") || u.Contains("Q2_K")) return 0.815;
        if (u.Contains("IQ2_M") || u.Contains("IQ2_S")) return 0.795;
        if (u.Contains("IQ2_XXS")) return 0.740;
        if (u.Contains("IQ2_XS")) return 0.775;
        if (u.Contains("IQ1_M")) return 0.660;
        if (u.Contains("IQ1_S")) return 0.600;
        return 0.94;
    }

    private static double EstimateBaseModelIq(string repoId, bool isMoe, double? ggufTotalB = null)
    {
        var (totalB, _) = ExtractParamsFromName(repoId, isMoe, ggufTotalB);
        var lower = repoId.ToLowerInvariant();
        double baseIq;

        if (lower.Contains("qwen4"))
            baseIq = totalB >= 65 ? 99 : totalB >= 30 ? 94 : totalB >= 14 ? 91 : 84;
        else if (lower.Contains("qwen3.8") || lower.Contains("qwen38"))
            baseIq = lower.Contains("flash-next") || totalB >= 60 ? 97 : totalB >= 24 ? 92 : totalB >= 14 ? 88 : 82;
        else if (lower.Contains("qwen3.5") || lower.Contains("qwen35") || lower.Contains("qwen3.6") || lower.Contains("qwen36"))
            baseIq = totalB >= 24 ? 90 : totalB >= 8.5 ? 80 : totalB >= 3.5 ? 72 : 64;
        else if (lower.Contains("deepseek") && lower.Contains("r1"))
            baseIq = totalB >= 30 ? 89 : totalB >= 13 ? 83 : totalB >= 7 ? 77 : 68;
        else if (lower.Contains("qwen3"))
            baseIq = totalB >= 31 ? 89 : totalB >= 28 ? 87 : totalB >= 13 ? 83 : totalB >= 7.5 ? 76 : totalB >= 3.5 ? 68 : 60;
        else if (lower.Contains("devstral") || lower.Contains("mistral"))
            baseIq = totalB >= 22 ? 85 : totalB >= 11 ? 78 : 72;
        else if (lower.Contains("gemma-3") || lower.Contains("gemma3"))
            baseIq = totalB >= 24 ? 86 : totalB >= 11 ? 79 : totalB >= 3.5 ? 69 : 60;
        else if (lower.Contains("qwen2.5") && lower.Contains("coder"))
            baseIq = totalB >= 30 ? 86 : totalB >= 13 ? 81 : totalB >= 6.5 ? 74 : 66;
        else
            baseIq = Math.Clamp(52.0 + 12.5 * Math.Log2(Math.Max(1.5, totalB)) - (isMoe ? 2.0 : 0.0), 54.0, 95.0);

        if (lower.Contains("abliterated") || lower.Contains("uncensored") || lower.Contains("heretic"))
        {
            baseIq -= 1.0;
        }

        return baseIq;
    }

    private static IqEstimate EstimateEffectiveIq(string repoId, string? quantLabel, bool isMoe, double? ggufTotalB = null)
    {
        var ret = GetQuantQualityRetention(quantLabel);
        var eff = Math.Clamp((int)Math.Round(EstimateBaseModelIq(repoId, isMoe, ggufTotalB) * ret), 35, 99);
        var tier = eff >= 80 ? "high" : (eff >= 68 ? "mid" : "low");
        return new IqEstimate(eff, (int)Math.Round(ret * 100), tier);
    }

    private static int ComputeCompositeQuantScore(HardwareFit fit, SpeedEstimate spd, IqEstimate iq)
    {
        if (fit.Tier is "recommended" or "fits_gpu" or "hybrid")
        {
            var fitBonus = fit.Tier == "recommended" ? 45 : (fit.Tier == "fits_gpu" ? 30 : 10);
            var spdBonus = spd.Tier == "fast" ? 35 : (spd.Tier == "good" ? 20 : (spd.Tier == "slow" ? 0 : -65));
            return iq.EffectiveIq * 10 + fitBonus + spdBonus;
        }
        return fit.Score * 5 + iq.EffectiveIq * 2 - 400;
    }

    private static double GetQuantBpw(string quantLabel)
    {
        var u = (quantLabel ?? "").ToUpperInvariant();
        if (u.Contains("IQ1_S")) return 2.05;
        if (u.Contains("IQ1_M")) return 2.25;
        if (u.Contains("IQ2_XXS")) return 2.40;
        if (u.Contains("IQ2_XS")) return 2.65;
        if (u.Contains("IQ2_S")) return 2.85;
        if (u.Contains("IQ2_M") || u.Contains("Q2_K_XL")) return 3.15;
        if (u.Contains("Q2_K")) return 3.35;
        if (u.Contains("IQ3_XXS")) return 3.45;
        if (u.Contains("IQ3_XS")) return 3.70;
        if (u.Contains("IQ3_S") || u.Contains("IQ3_M") || u.Contains("Q3_K_S")) return 4.10;
        if (u.Contains("Q3_K_M") || u.Contains("Q3_K_XL")) return 4.35;
        if (u.Contains("Q3_K_L")) return 4.60;
        if (u.Contains("IQ4_XS")) return 4.55;
        if (u.Contains("IQ4_NL") || u.Contains("MXFP4")) return 4.75;
        if (u.Contains("Q4_0") || u.Contains("Q4_K_S")) return 4.90;
        if (u.Contains("Q4_K_M") || u.Contains("Q4_K_XL")) return 5.25;
        if (u.Contains("Q5_K_S")) return 5.65;
        if (u.Contains("Q5_K_M") || u.Contains("Q5_K_XL") || u.Contains("Q5_0")) return 5.95;
        if (u.Contains("Q6_K")) return 6.95;
        if (u.Contains("Q8")) return 8.75;
        if (u.Contains("BF16") || u.Contains("F16")) return 16.5;
        return 5.25;
    }

    private static long EstimateQuantBytesFromName(string repoId, string quantLabel, bool isMoe, double? ggufTotalB = null)
    {
        var (totalB, _) = ExtractParamsFromName(repoId, isMoe, ggufTotalB);
        var bpw = GetQuantBpw(quantLabel);
        var baseGb = totalB * (bpw / 8.0) + (isMoe ? 2.4 : 0.4);
        return (long)(baseGb * 1_073_741_824L);
    }

    private static bool IsAuxiliaryGguf(string repoRelativePath)
    {
        var norm = (repoRelativePath ?? "").Replace('\\', '/');
        var fname = Path.GetFileName(norm).ToLowerInvariant();
        var lowerPath = norm.ToLowerInvariant();

        if (fname.Contains("mmproj") || fname.Contains("imatrix") || fname.Contains("lora") ||
            fname.Contains("adapter") || fname.Contains("projector") ||
            fname.Contains("vocab-only") || fname.Contains("tokenizer"))
        {
            return true;
        }
        if (lowerPath.StartsWith("mtp/") || lowerPath.Contains("/mtp/") ||
            fname.StartsWith("mtp-") || fname.StartsWith("mtp_"))
        {
            return true;
        }
        if (lowerPath.StartsWith("ple/") || lowerPath.Contains("/ple/") ||
            fname.StartsWith("ple-") || fname.Contains("-ple.") || fname.Contains("_ple.") || fname.Contains("-ple-"))
        {
            return true;
        }
        if (fname.Contains("patch-") || fname.Contains("-patch") ||
            lowerPath.StartsWith("patch") || lowerPath.Contains("/patch"))
        {
            return true;
        }
        return false;
    }

    private static List<string> InferCapabilities(string repoId, string extraText, bool isMoe)
    {
        var blob = $"{repoId} {extraText}".ToLowerInvariant();
        var caps = new List<string>();
        if (blob.Contains("qwen3") || blob.Contains("qwen4") || blob.Contains("r1") || blob.Contains("qwq") || blob.Contains("thinking") || blob.Contains("reason"))
            caps.Add("Thinking");
        if (blob.Contains("instruct") || blob.Contains("coder") || blob.Contains("devstral") || blob.Contains("qwen3") || blob.Contains("qwen4"))
            caps.Add("Tools");
        if (blob.Contains("-vl") || blob.Contains("vision") || blob.Contains("gemma-3") || blob.Contains("mmproj") || blob.Contains("qwen3.5") || blob.Contains("qwen4"))
            caps.Add("Vision");
        if (isMoe) caps.Add("MoE");
        if (blob.Contains("abliterated") || blob.Contains("uncensored") || blob.Contains("heretic"))
            caps.Add("Abliterated");
        return caps.Distinct().ToList();
    }

    private static string GetQuantHint(string label)
    {
        var u = (label ?? "").ToUpperInvariant();
        if (u.Contains("IQ1") || u.Contains("IQ2") || u.Contains("Q2")) return "2-bit · Ultra Compact";
        if (u.Contains("IQ3") || u.Contains("Q3")) return "3-bit · Compact";
        if (u.Contains("Q4") || u.Contains("IQ4") || u.Contains("MXFP4")) return "4-bit · Balanced Quality/Speed";
        if (u.Contains("Q5")) return "5-bit · High Fidelity";
        if (u.Contains("Q6")) return "6-bit · Very High Fidelity";
        if (u.Contains("Q8")) return "8-bit · Near Lossless";
        if (u.Contains("BF16") || u.Contains("F16")) return "16-bit · Full Precision";
        return "GGUF Quant";
    }

    public string StartDownload(string repoId, string quantLabel, List<string> files, string? mmprojFile, string engineBackend)
    {
        if (string.IsNullOrWhiteSpace(repoId) || files is not { Count: > 0 })
        {
            throw new ArgumentException("Repository ID and file list are required.");
        }

        var downloadId = $"dl-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
        var cts = new CancellationTokenSource();
        _activeDownloads[downloadId] = cts;

        _ = Task.Run(async () =>
        {
            var allFiles = new List<string>(files);
            if (!string.IsNullOrWhiteSpace(mmprojFile) && !allFiles.Contains(mmprojFile, StringComparer.OrdinalIgnoreCase))
            {
                allFiles.Add(mmprojFile);
            }

            var safeFolder = string.Join("_", repoId.Split('/').Last().Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries));
            if (string.IsNullOrWhiteSpace(safeFolder)) safeFolder = "model";
            var destDir = Path.Combine(_storage.ModelsDir, safeFolder);
            Directory.CreateDirectory(destDir);

            string? primaryGgufPath = null;

            try
            {
                long grandDownloaded = 0;
                long grandTotal = 0;

                // Estimate total size cleanly via HEAD or fallback per file
                var sizes = new long[allFiles.Count];
                for (var i = 0; i < allFiles.Count; i++)
                {
                    try
                    {
                        using var headReq = new HttpRequestMessage(HttpMethod.Head, $"https://huggingface.co/{repoId}/resolve/main/{allFiles[i]}");
                        using var headResp = await _apiHttp.SendAsync(headReq, cts.Token);
                        if (headResp.Content.Headers.ContentLength is long cl && cl > 0)
                        {
                            sizes[i] = cl;
                        }
                    }
                    catch { }
                    grandTotal += sizes[i];
                }

                var startedAt = DateTime.UtcNow;

                for (var i = 0; i < allFiles.Count; i++)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    var relFile = allFiles[i];
                    var fileName = Path.GetFileName(relFile);
                    var finalPath = Path.Combine(destDir, fileName);
                    var partPath = finalPath + ".part";

                    if (i == 0) primaryGgufPath = finalPath;

                    if (File.Exists(finalPath) && sizes[i] > 0 && new FileInfo(finalPath).Length == sizes[i])
                    {
                        grandDownloaded += sizes[i];
                        continue;
                    }

                    var url = $"https://huggingface.co/{repoId}/resolve/main/{relFile}";
                    using var resp = await _dlHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                    resp.EnsureSuccessStatusCode();

                    if (sizes[i] <= 0 && resp.Content.Headers.ContentLength is long cl2 && cl2 > 0)
                    {
                        sizes[i] = cl2;
                        grandTotal = sizes.Sum();
                    }

                    await using (var src = await resp.Content.ReadAsStreamAsync(cts.Token))
                    await using (var dst = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 131072, useAsync: true))
                    {
                        var buf = new byte[131072];
                        int n;
                        var lastEmit = DateTime.MinValue;
                        while ((n = await src.ReadAsync(buf, cts.Token)) > 0)
                        {
                            await dst.WriteAsync(buf.AsMemory(0, n), cts.Token);
                            grandDownloaded += n;

                            var now = DateTime.UtcNow;
                            if ((now - lastEmit).TotalMilliseconds >= 350)
                            {
                                lastEmit = now;
                                var elapsed = Math.Max(0.2, (now - startedAt).TotalSeconds);
                                var speedMbps = (grandDownloaded / 1048576.0) / elapsed;
                                var pct = grandTotal > 0 ? Math.Clamp((int)Math.Round(grandDownloaded * 100.0 / grandTotal), 0, 99) : 0;
                                EmitProgress(new
                                {
                                    downloadId,
                                    repoId,
                                    quantLabel,
                                    engineBackend,
                                    fileIndex = i + 1,
                                    fileCount = allFiles.Count,
                                    currentFile = fileName,
                                    downloadedBytes = grandDownloaded,
                                    totalBytes = grandTotal,
                                    pct,
                                    speedMbps = Math.Round(speedMbps, 1),
                                    status = "downloading",
                                    savedPath = primaryGgufPath
                                });
                            }
                        }
                    }

                    if (File.Exists(finalPath)) File.Delete(finalPath);
                    File.Move(partPath, finalPath);
                }

                EmitProgress(new
                {
                    downloadId,
                    repoId,
                    quantLabel,
                    engineBackend,
                    fileIndex = allFiles.Count,
                    fileCount = allFiles.Count,
                    currentFile = Path.GetFileName(primaryGgufPath ?? ""),
                    downloadedBytes = grandDownloaded,
                    totalBytes = grandTotal > 0 ? grandTotal : grandDownloaded,
                    pct = 100,
                    speedMbps = 0.0,
                    status = "done",
                    savedPath = primaryGgufPath
                });
            }
            catch (OperationCanceledException)
            {
                CleanupPartFiles(destDir);
                EmitProgress(new
                {
                    downloadId,
                    repoId,
                    quantLabel,
                    status = "cancelled",
                    pct = 0
                });
            }
            catch (Exception ex)
            {
                CleanupPartFiles(destDir);
                EmitProgress(new
                {
                    downloadId,
                    repoId,
                    quantLabel,
                    status = "error",
                    error = ex.Message
                });
            }
            finally
            {
                _activeDownloads.TryRemove(downloadId, out _);
                cts.Dispose();
            }
        });

        return downloadId;
    }

    public bool CancelDownload(string downloadId)
    {
        if (_activeDownloads.TryGetValue(downloadId, out var cts))
        {
            try { cts.Cancel(); } catch { }
            return true;
        }
        return false;
    }

    private void EmitProgress(object payload)
    {
        try { OnDownloadProgress?.Invoke(payload); } catch { }
    }

    private static void CleanupPartFiles(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return;
            foreach (var part in Directory.GetFiles(dir, "*.part"))
            {
                try { File.Delete(part); } catch { }
            }
        }
        catch { }
    }

    private static string ExtractQuantLabel(string fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        stem = Regex.Replace(stem, @"-\d{5}-of-\d{5}$", "", RegexOptions.IgnoreCase);
        var m = Regex.Match(stem, @"(?:^|[-_.])((?:UD-)?(?:IQ\d_[A-Z0-9]+|Q\d+_[A-Z0-9_]+|BF16|F16|MXFP4_MOE))$", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : stem;
    }

    private static long EstimateBytesFromName(string name, bool isMoe = false, double? ggufTotalB = null)
    {
        if (ggufTotalB is > 0.1)
        {
            var baseGb = ggufTotalB.Value * 0.62 + (isMoe ? 2.4 : 0.4);
            return (long)(baseGb * 1_073_741_824L);
        }
        var m = Regex.Match(name, @"(\d+(?:\.\d+)?)\s*B\b", RegexOptions.IgnoreCase);
        if (m.Success && double.TryParse(m.Groups[1].Value, out var billions))
        {
            var baseGb = billions * 0.62 + (isMoe ? 2.4 : 0.4);
            return (long)(baseGb * 1_073_741_824L);
        }
        return 5_000_000_000L;
    }

    private static string InferFamily(string repoId)
    {
        var l = repoId.ToLowerInvariant();
        if (l.Contains("qwen4")) return "qwen4";
        if (l.Contains("qwen3.8")) return "qwen38";
        if (l.Contains("qwen3.5")) return "qwen35";
        if (l.Contains("qwen3")) return "qwen3";
        if (l.Contains("qwen2")) return "qwen2";
        if (l.Contains("gemma")) return "gemma";
        if (l.Contains("deepseek")) return "deepseek";
        if (l.Contains("devstral") || l.Contains("mistral")) return "mistral";
        if (l.Contains("llama")) return "llama";
        if (l.Contains("phi")) return "phi";
        return "gguf";
    }

    [GeneratedRegex(@"-\d{5}-of-\d{5}\.gguf$", RegexOptions.IgnoreCase)]
    private static partial Regex ShardFileRegex();

    public void Dispose()
    {
        foreach (var kv in _activeDownloads)
        {
            try { kv.Value.Cancel(); } catch { }
        }
        _apiHttp.Dispose();
        _dlHttp.Dispose();
    }
}
