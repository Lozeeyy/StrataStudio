using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using StrataStudio.Models;

namespace StrataStudio.Services;

public sealed partial class ModelOptimizerService : IDisposable
{
    private readonly StorageService _storage;
    private readonly HardwareMonitor _hardware;
    private readonly EngineManager _engine;
    private static readonly HttpClient OnlineHttp = CreateOnlineClient();
    private CancellationTokenSource? _cts;
    private Process? _activeProc;
    private readonly object _lock = new();

    public event Action<object>? OnProgress;
    public bool IsRunning { get; private set; }

    private static HttpClient CreateOnlineClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("StrataStudio/1.0");
        return c;
    }

    public ModelOptimizerService(StorageService storage, HardwareMonitor hardware, EngineManager engine)
    {
        _storage = storage;
        _hardware = hardware;
        _engine = engine;
    }

    public void Cancel()
    {
        lock (_lock)
        {
            try { _cts?.Cancel(); } catch { }
            try { _activeProc?.Kill(entireProcessTree: true); } catch { }
        }
    }

    private void Emit(object payload)
    {
        try { OnProgress?.Invoke(payload); } catch { }
    }

    public async Task<object> OptimizeAsync(string modelPath, int requestedCtx, string requestedKv, string mode, UnifiedPreset? restorePreset)
    {
        if (IsRunning) throw new InvalidOperationException("Auto-optimizer is already running.");
        if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
        {
            throw new FileNotFoundException("Model GGUF file not found.", modelPath);
        }

        var ggufInfo = GgufInspector.Inspect(modelPath);
        var isNativeStrata = GgufInspector.IsRustingStrataSupported(ggufInfo, modelPath);
        var targetBackend = isNativeStrata ? "rustingstrata" : "llamacpp";

        if (isNativeStrata && !File.Exists(_engine.ExecutablePath))
        {
            throw new FileNotFoundException("rustingstrata.exe not found.", _engine.ExecutablePath);
        }

        var normMode = (mode ?? "").Trim().ToLowerInvariant() switch
        {
            "speed" => "speed",
            "balanced" => "balanced",
            _ => "logic"
        };
        var modeLabel = normMode switch
        {
            "logic" => "Logic & Reasoning",
            "balanced" => "Balanced",
            _ => "Max Speed"
        };

        CancellationTokenSource localCts;
        lock (_lock)
        {
            IsRunning = true;
            _cts = new CancellationTokenSource();
            localCts = _cts;
        }
        var ct = localCts.Token;

        var results = new List<object>();
        BestConfig? best = null;

        try
        {
            Emit(new
            {
                done = false,
                pct = 4,
                stage = $"[{modeLabel}] Inspecting {ggufInfo.Architecture} ({targetBackend}) & looking up online settings...",
                results
            });

            var hw = await _hardware.GetStatsAsync();
            var logicalCores = Math.Max(4, Environment.ProcessorCount);
            var vramTotal = Math.Max(0, hw.VramTotalMb);
            var ramTotal = hw.RamTotalGb > 0 ? hw.RamTotalGb : 16.0;

            var onlineRec = await FetchOnlineRecommendedSettingsAsync(modelPath, ggufInfo, normMode, ct);
            var recEffort = normMode switch
            {
                "logic" => "high",
                "balanced" => "high",
                _ => "low"
            };
            var recTemp = onlineRec.Temperature;
            var recTopP = onlineRec.TopP;
            var recTopK = onlineRec.TopK;
            var recMinP = onlineRec.MinP;
            var recMaxTok = normMode == "speed" ? 8192 : 12288;
            var recRep = onlineRec.RepeatPenalty;
            var recPres = onlineRec.PresencePenalty;
            var recDry = normMode == "speed" ? 0.3 : 0.5;

            results.Add(new
            {
                isOnlineLookup = true,
                ok = true,
                ctx = ggufInfo.ContextLength ?? 65536,
                kv = requestedKv,
                note = onlineRec.Summary
            });

            int ctx;
            string kv;
            var defaultCap = ggufInfo.ContextLength is > 0 and < 65536 ? ggufInfo.ContextLength.Value : 65536;
            if (normMode == "logic")
            {
                ctx = requestedCtx > 0 ? requestedCtx : defaultCap;
                kv = string.Equals(requestedKv, "f16", StringComparison.OrdinalIgnoreCase) ? "f16" : "q8";
            }
            else if (normMode == "balanced")
            {
                var balDefault = vramTotal >= 7500 ? defaultCap : Math.Min(defaultCap, 32768);
                ctx = requestedCtx > 0 ? requestedCtx : balDefault;
                kv = !string.IsNullOrWhiteSpace(requestedKv) ? requestedKv : (vramTotal >= 7500 ? "q8" : "q4");
            }
            else
            {
                var spdDefault = Math.Min(defaultCap, 32768);
                ctx = requestedCtx > 0 ? Math.Min(requestedCtx, 32768) : spdDefault;
                kv = "q4";
            }

            if (ggufInfo.ContextLength is > 0 && ctx > ggufInfo.ContextLength.Value)
            {
                ctx = ggufInfo.ContextLength.Value;
            }

            var vramMargin = vramTotal <= 8500 ? 512 : 384;
            var cacheRam = ramTotal >= 24.0 ? 2048 : 512;

            Emit(new { done = false, pct = 12, stage = "Stopping active engine to free GPU VRAM...", results });
            await _engine.StopAsync();
            await Task.Delay(500, ct);

            var threadCandidates = new List<int>
            {
                Math.Max(4, (int)Math.Round(logicalCores * 0.7)),
                Math.Max(4, logicalCores / 2),
                Math.Max(4, logicalCores - 2)
            }.Distinct().ToList();

            if (!isNativeStrata)
            {
                var llamaCli = _engine.LlamaCliPath;
                if (!string.IsNullOrEmpty(llamaCli) && File.Exists(llamaCli))
                {
                    var idx = 0;
                    foreach (var threads in threadCandidates)
                    {
                        ct.ThrowIfCancellationRequested();
                        var label = $"llama.cpp t={threads} · ngl=99 · ctx={ctx / 1024}K · kv={kv}";
                        Emit(new { done = false, pct = 20 + idx * 22, stage = $"[{modeLabel}] Benchmarking {label}...", results, best });

                        var run = await BenchmarkLlamaCppAsync(llamaCli, modelPath, ctx, kv, threads, ct);
                        if (!run.Ok && run.LooksOom && ctx > 16384)
                        {
                            ctx = 16384;
                            kv = "q4";
                            Emit(new { done = false, pct = 35, stage = "llama.cpp VRAM tight — retrying 16K + q4...", results, best });
                            run = await BenchmarkLlamaCppAsync(llamaCli, modelPath, ctx, kv, threads, ct);
                        }

                        results.Add(new
                        {
                            threads,
                            mtp = 0,
                            ctx,
                            kv,
                            ok = run.Ok,
                            tokensPerSec = Math.Round(run.TokPerSec, 2),
                            durationMs = run.DurationMs,
                            note = run.Note
                        });

                        if (run.Ok && (best is null || run.TokPerSec > best.TokensPerSec))
                        {
                            best = new BestConfig(
                                ctx, kv, threads, 0, 4096, 129, cacheRam, vramMargin, Math.Round(run.TokPerSec, 2),
                                normMode, recEffort, recTemp, recTopP, recTopK, recMinP, recMaxTok, recRep,
                                recPres, recDry, targetBackend, onlineRec.Source, null, "");
                        }
                        idx++;
                    }
                }
                else
                {
                    var optThreads = Math.Max(4, logicalCores / 2);
                    var note = _engine.IsLlamaCppInstalled
                        ? $"Heuristic (llama-cli not alongside llama-server)"
                        : "Heuristic profile (install llama.cpp in Explore to run this model)";
                    results.Add(new
                    {
                        threads = optThreads,
                        mtp = 0,
                        ctx,
                        kv,
                        ok = true,
                        tokensPerSec = 0.0,
                        durationMs = 0L,
                        note
                    });
                    best = new BestConfig(
                        ctx, kv, optThreads, 0, 4096, 129, cacheRam, vramMargin, 0,
                        normMode, recEffort, recTemp, recTopP, recTopK, recMinP, recMaxTok, recRep,
                        recPres, recDry, targetBackend, onlineRec.Source, null, note);
                }
            }
            else
            {
                var totalSteps = threadCandidates.Count + 1;
                var completed = 0;

                foreach (var threads in threadCandidates)
                {
                    ct.ThrowIfCancellationRequested();
                    var label = $"t={threads} · mtp=0 · ctx={ctx / 1024}K · kv={kv}";
                    Emit(new { done = false, pct = 18 + (completed * 60 / totalSteps), stage = $"[{modeLabel}] Benchmarking {label}...", results, best });

                    var run = await BenchmarkCandidateAsync(modelPath, ctx, kv, threads, 0, 4096, 129, vramMargin, cacheRam, ct);

                    if (!run.Ok && run.LooksOom && results.Count(r => r.GetType().GetProperty("threads") != null) == 0)
                    {
                        if (normMode == "logic")
                        {
                            if (vramMargin > 256)
                            {
                                vramMargin = 256;
                                cacheRam = Math.Max(cacheRam, 2048);
                                Emit(new { done = false, pct = 22, stage = $"Preserving {ctx / 1024}K + {kv.ToUpperInvariant()} (reducing VRAM margin to 256 MB)...", results });
                                run = await BenchmarkCandidateAsync(modelPath, ctx, kv, threads, 0, 4096, 129, vramMargin, cacheRam, ct);
                            }
                            if (!run.Ok && run.LooksOom && string.Equals(kv, "f16", StringComparison.OrdinalIgnoreCase))
                            {
                                kv = "q8";
                                Emit(new { done = false, pct = 25, stage = $"Stepping KV f16 → q8 (keeping {ctx / 1024}K)...", results });
                                run = await BenchmarkCandidateAsync(modelPath, ctx, kv, threads, 0, 4096, 129, vramMargin, cacheRam, ct);
                            }
                            if (!run.Ok && run.LooksOom && ctx > 32768)
                            {
                                ctx = 32768;
                                Emit(new { done = false, pct = 28, stage = "Last resort: stepping 64K → 32K (keeping q8 KV)...", results });
                                run = await BenchmarkCandidateAsync(modelPath, ctx, kv, threads, 0, 4096, 129, vramMargin, cacheRam, ct);
                            }
                        }
                        else if (normMode == "balanced")
                        {
                            if (vramMargin > 256)
                            {
                                vramMargin = 256;
                                cacheRam = Math.Max(cacheRam, 2048);
                                run = await BenchmarkCandidateAsync(modelPath, ctx, kv, threads, 0, 4096, 129, vramMargin, cacheRam, ct);
                            }
                            if (!run.Ok && run.LooksOom && ctx > 32768)
                            {
                                ctx = 32768;
                                run = await BenchmarkCandidateAsync(modelPath, ctx, kv, threads, 0, 4096, 129, vramMargin, cacheRam, ct);
                            }
                            if (!run.Ok && run.LooksOom && !string.Equals(kv, "q4", StringComparison.OrdinalIgnoreCase))
                            {
                                kv = "q4";
                                run = await BenchmarkCandidateAsync(modelPath, ctx, kv, threads, 0, 4096, 129, vramMargin, cacheRam, ct);
                            }
                            if (!run.Ok && run.LooksOom && ctx > 16384)
                            {
                                ctx = 16384;
                                run = await BenchmarkCandidateAsync(modelPath, ctx, kv, threads, 0, 4096, 129, vramMargin, cacheRam, ct);
                            }
                        }
                        else
                        {
                            if (ctx > 16384)
                            {
                                ctx = 16384;
                                run = await BenchmarkCandidateAsync(modelPath, ctx, kv, threads, 0, 4096, 129, vramMargin, cacheRam, ct);
                            }
                            if (!run.Ok && run.LooksOom && !string.Equals(kv, "q2", StringComparison.OrdinalIgnoreCase))
                            {
                                kv = "q2";
                                run = await BenchmarkCandidateAsync(modelPath, ctx, kv, threads, 0, 4096, 129, vramMargin, cacheRam, ct);
                            }
                        }
                    }

                    results.Add(new
                    {
                        threads,
                        mtp = 0,
                        ctx,
                        kv,
                        ok = run.Ok,
                        tokensPerSec = Math.Round(run.TokPerSec, 2),
                        durationMs = run.DurationMs,
                        note = run.Note
                    });

                    if (run.Ok && (best is null || run.TokPerSec > best.TokensPerSec))
                    {
                        best = new BestConfig(
                            ctx, kv, threads, 0, 4096, 129, cacheRam, vramMargin, Math.Round(run.TokPerSec, 2),
                            normMode, recEffort, recTemp, recTopP, recTopK, recMinP, recMaxTok, recRep,
                            recPres, recDry, targetBackend, onlineRec.Source, null, "");
                    }

                    completed++;
                }

                if (best is not null)
                {
                    ct.ThrowIfCancellationRequested();
                    if (normMode == "logic")
                    {
                        Emit(new
                        {
                            done = false,
                            pct = 82,
                            stage = $"[Logic & Reasoning] Verifying reasoning quality at {best.Ctx / 1024}K · {best.Kv.ToUpperInvariant()} (mtp=0)...",
                            results,
                            best
                        });
                        var logicRun = await RunLogicCheckAsync(modelPath, best, ct);
                        results.Add(new
                        {
                            isLogicCheck = true,
                            threads = best.Threads,
                            mtp = 0,
                            ctx = best.Ctx,
                            kv = best.Kv,
                            ok = logicRun.Passed,
                            tokensPerSec = best.TokensPerSec,
                            durationMs = logicRun.DurationMs,
                            note = logicRun.Note
                        });
                        best = best with { LogicCheckPassed = logicRun.Passed, LogicCheckNote = logicRun.Note };
                    }
                    else
                    {
                        Emit(new
                        {
                            done = false,
                            pct = 82,
                            stage = $"Testing MTP=1 at t={best.Threads}...",
                            results,
                            best
                        });

                        var mtpRun = await BenchmarkCandidateAsync(modelPath, best.Ctx, best.Kv, best.Threads, 1, 4096, 129, best.VramMargin, best.CacheRam, ct);
                        results.Add(new
                        {
                            threads = best.Threads,
                            mtp = 1,
                            ctx = best.Ctx,
                            kv = best.Kv,
                            ok = mtpRun.Ok,
                            tokensPerSec = Math.Round(mtpRun.TokPerSec, 2),
                            durationMs = mtpRun.DurationMs,
                            note = mtpRun.Note
                        });

                        var mtpGain = normMode == "balanced" ? 1.05 : 1.03;
                        if (mtpRun.Ok && mtpRun.TokPerSec > best.TokensPerSec * mtpGain)
                        {
                            best = best with { Mtp = 1, TokensPerSec = Math.Round(mtpRun.TokPerSec, 2) };
                        }
                    }
                }
            }

            var finalBest = best ?? new BestConfig(
                ctx, kv, Math.Max(4, (int)Math.Round(logicalCores * 0.7)), 0, 4096, 129, cacheRam, vramMargin, 0,
                normMode, recEffort, recTemp, recTopP, recTopK, recMinP, recMaxTok, recRep,
                recPres, recDry, targetBackend, onlineRec.Source, null, "");

            var logicBadge = finalBest.LogicCheckPassed.HasValue
                ? (finalBest.LogicCheckPassed.Value ? " · Logic PASS" : " · Logic WARN")
                : "";
            var tokLabel = finalBest.TokensPerSec > 0 ? $" ({finalBest.TokensPerSec:F1} tok/s)" : "";
            var payload = new
            {
                done = true,
                cancelled = false,
                pct = 100,
                stage = $"[{modeLabel} · {finalBest.EngineBackend}] {finalBest.Threads}t · {finalBest.Ctx / 1024}K · {finalBest.Kv.ToUpperInvariant()} · temp={finalBest.Temperature:F2}{tokLabel}{logicBadge}",
                results,
                best = finalBest
            };
            Emit(payload);
            return payload;
        }
        catch (OperationCanceledException)
        {
            var payload = new { done = true, cancelled = true, pct = 100, stage = "Optimization cancelled.", results, best };
            Emit(payload);
            return payload;
        }
        finally
        {
            lock (_lock)
            {
                IsRunning = false;
                _cts?.Dispose();
                _cts = null;
            }
            if (restorePreset is not null)
            {
                _ = _engine.StartWithPresetAsync(restorePreset);
            }
        }
    }

    private sealed record OnlineSettingsRec(
        double Temperature,
        double TopP,
        int TopK,
        double MinP,
        double RepeatPenalty,
        double PresencePenalty,
        string Source,
        string Summary);

    private static async Task<OnlineSettingsRec> FetchOnlineRecommendedSettingsAsync(string modelPath, GgufInfo info, string normMode, CancellationToken ct)
    {
        var (defTemp, defTopP, defTopK, defMinP, defRep, defPres) = GetFamilyDefaults(info.Architecture, modelPath, normMode);

        try
        {
            var rawStem = Path.GetFileNameWithoutExtension(modelPath);
            var dirName = Path.GetFileName(Path.GetDirectoryName(modelPath) ?? "");
            var querySeed = !string.IsNullOrWhiteSpace(dirName) && !dirName.Equals("models", StringComparison.OrdinalIgnoreCase)
                ? dirName
                : (!string.IsNullOrWhiteSpace(info.Name) ? info.Name : rawStem);

            var cleanQuery = Regex.Replace(querySeed, @"[-_.](?:UD-)?(?:IQ\d_[A-Z]+|Q\d_[A-Z0-9_]+|BF16|F16|F32|GGUF|\d{5}-of-\d{5}).*$", "", RegexOptions.IgnoreCase)
                .Replace('-', ' ')
                .Trim();
            if (cleanQuery.Length < 3) cleanQuery = rawStem.Split('-', '_')[0];

            var url = $"https://huggingface.co/api/models?search={Uri.EscapeDataString(cleanQuery)}&filter=gguf&sort=downloads&direction=-1&limit=4";
            var json = await OnlineHttp.GetStringAsync(url, ct);
            using var doc = JsonDocument.Parse(json);

            string? topRepo = null;
            if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0)
            {
                topRepo = doc.RootElement[0].TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
            }

            if (string.IsNullOrEmpty(topRepo))
            {
                return new OnlineSettingsRec(defTemp, defTopP, defTopK, defMinP, defRep, defPres,
                    "Built-in family profile",
                    $"Family defaults ({info.Architecture}): temp={defTemp:F2}, top_p={defTopP:F2}, top_k={defTopK}, min_p={defMinP:F2}, pres={defPres:F1}");
            }

            double temp = defTemp, topP = defTopP, minP = defMinP, rep = defRep, pres = defPres;
            int topK = defTopK;
            var foundOnline = false;

            // 1. Check README.md for Unsloth / author recommended sampling parameters
            try
            {
                using var readmeResp = await OnlineHttp.GetAsync($"https://huggingface.co/{topRepo}/raw/main/README.md", ct);
                if (readmeResp.IsSuccessStatusCode)
                {
                    var readme = await readmeResp.Content.ReadAsStringAsync(ct);
                    if (readme.Length > 24000) readme = readme[..24000];

                    if (TryExtractDouble(readme, @"(?:temperature|temp)\s*[=:`""\s]+\s*([01](?:\.\d+)?)", out var rt) && rt is >= 0.1 and <= 1.5)
                    {
                        temp = rt;
                        foundOnline = true;
                    }
                    if (TryExtractDouble(readme, @"top_p\s*[=:`""\s]+\s*(0\.\d+|1\.0)", out var rp) && rp is >= 0.5 and <= 1.0)
                    {
                        topP = rp;
                        foundOnline = true;
                    }
                    if (TryExtractDouble(readme, @"top_k\s*[=:`""\s]+\s*(\d{1,3})", out var rk) && rk is >= 1 and <= 200)
                    {
                        topK = (int)rk;
                        foundOnline = true;
                    }
                    if (TryExtractDouble(readme, @"min_p\s*[=:`""\s]+\s*(0(?:\.\d+)?)", out var rmp) && rmp is >= 0 and <= 0.5)
                    {
                        minP = rmp;
                        foundOnline = true;
                    }
                    if (TryExtractDouble(readme, @"presence_penalty\s*[=:`""\s]+\s*([012](?:\.\d+)?)", out var rpres) && rpres is >= 0 and <= 2.0)
                    {
                        pres = rpres;
                        foundOnline = true;
                    }
                }
            }
            catch { }

            // 2. Fallback / supplement from generation_config.json if present
            if (!foundOnline)
            {
                try
                {
                    using var gcResp = await OnlineHttp.GetAsync($"https://huggingface.co/{topRepo}/raw/main/generation_config.json", ct);
                    if (gcResp.IsSuccessStatusCode)
                    {
                        var gcJson = await gcResp.Content.ReadAsStringAsync(ct);
                        using var gc = JsonDocument.Parse(gcJson);
                        if (gc.RootElement.TryGetProperty("temperature", out var tEl) && tEl.TryGetDouble(out var gt) && gt is >= 0.1 and <= 1.5)
                        {
                            temp = gt;
                            foundOnline = true;
                        }
                        if (gc.RootElement.TryGetProperty("top_p", out var pEl) && pEl.TryGetDouble(out var gp) && gp is >= 0.5 and <= 1.0)
                        {
                            topP = gp;
                            foundOnline = true;
                        }
                        if (gc.RootElement.TryGetProperty("top_k", out var kEl) && kEl.TryGetInt32(out var gk) && gk is >= 1 and <= 200)
                        {
                            topK = gk;
                            foundOnline = true;
                        }
                        if (gc.RootElement.TryGetProperty("min_p", out var mpEl) && mpEl.TryGetDouble(out var gmp) && gmp is >= 0 and <= 0.5)
                        {
                            minP = gmp;
                            foundOnline = true;
                        }
                    }
                }
                catch { }
            }

            var tag = foundOnline ? $"Online ({topRepo})" : $"Online check ({topRepo}) + family profile";
            return new OnlineSettingsRec(temp, topP, topK, minP, rep, pres, tag,
                $"{tag}: temp={temp:F2}, top_p={topP:F2}, top_k={topK}, min_p={minP:F2}, pres={pres:F1}");
        }
        catch
        {
            return new OnlineSettingsRec(defTemp, defTopP, defTopK, defMinP, defRep, defPres,
                "Offline family profile",
                $"Offline family defaults ({info.Architecture}): temp={defTemp:F2}, top_p={defTopP:F2}, top_k={defTopK}, min_p={defMinP:F2}, pres={defPres:F1}");
        }
    }

    private static (double Temp, double TopP, int TopK, double MinP, double Rep, double Pres) GetFamilyDefaults(string arch, string modelPath, string normMode)
    {
        var a = (arch + " " + Path.GetFileName(modelPath)).ToLowerInvariant();
        if (a.Contains("deepseek"))
            return (normMode == "logic" ? 0.5 : 0.6, 0.95, 40, 0.05, 1.05, 0.4);
        if (a.Contains("gemma"))
            return (normMode == "logic" ? 0.6 : 0.8, 0.95, 64, 0.05, 1.05, 0.4);
        if (a.Contains("llama"))
            return (normMode == "logic" ? 0.4 : 0.6, 0.9, 40, 0.05, 1.08, 0.3);
        if (a.Contains("mistral") || a.Contains("devstral"))
            return (normMode == "logic" ? 0.3 : 0.45, 0.95, 40, 0.05, 1.05, 0.3);
        if (a.Contains("phi"))
            return (normMode == "logic" ? 0.4 : 0.6, 0.9, 40, 0.05, 1.05, 0.3);
        // Qwen3 / 3.5 / 3.6 / 3.8 / 4 defaults (official Qwen thinking recommendation: 0.6–0.7, avoid low greedy temps)
        return (normMode == "logic" ? 0.6 : (normMode == "balanced" ? 0.65 : 0.7), 0.95, 20, 0.05, 1.05, 1.3);
    }

    private static bool TryExtractDouble(string text, string pattern, out double value)
    {
        value = 0;
        var m = Regex.Match(text, pattern, RegexOptions.IgnoreCase);
        return m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    private sealed record BenchmarkRun(bool Ok, double TokPerSec, long DurationMs, bool LooksOom, string Note);

    private sealed record LogicCheckRun(bool Passed, long DurationMs, string Note);

    private sealed record BestConfig(
        int Ctx,
        string Kv,
        int Threads,
        int Mtp,
        int Chunk,
        int ShortThreshold,
        int CacheRam,
        int VramMargin,
        double TokensPerSec,
        string Mode,
        string ReasoningEffort,
        double Temperature,
        double TopP,
        int TopK,
        double MinP,
        int MaxTokens,
        double RepeatPenalty,
        double PresencePenalty,
        double DryMultiplier,
        string EngineBackend,
        string OnlineSource,
        bool? LogicCheckPassed,
        string LogicCheckNote);

    private async Task<BenchmarkRun> BenchmarkLlamaCppAsync(
        string llamaCliPath,
        string modelPath,
        int ctx,
        string kv,
        int threads,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var psi = new ProcessStartInfo
        {
            FileName = llamaCliPath,
            Arguments = $"-m \"{modelPath}\" -ngl 99 -c {ctx} -t {threads} -n 48 --no-display-prompt -p \"Explain binary search in two concise sentences.\"",
            WorkingDirectory = Path.GetDirectoryName(llamaCliPath) ?? "",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        using var proc = new Process { StartInfo = psi };
        if (!proc.Start())
        {
            return new BenchmarkRun(false, 0, sw.ElapsedMilliseconds, false, "Failed to start llama-cli.exe");
        }

        lock (_lock) { _activeProc = proc; }
        try
        {
            var outTask = proc.StandardOutput.ReadToEndAsync(ct);
            var errTask = proc.StandardError.ReadToEndAsync(ct);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(45));
            await proc.WaitForExitAsync(timeoutCts.Token);
            sw.Stop();

            var combined = (await outTask) + "\n" + (await errTask);
            var looksOom = OomRegex().IsMatch(combined);
            if (proc.ExitCode != 0)
            {
                return new BenchmarkRun(false, 0, sw.ElapsedMilliseconds, looksOom, looksOom ? "VRAM OOM" : $"exit {proc.ExitCode}");
            }

            double tokPerSec = 0;
            var evalMatch = Regex.Match(combined, @"eval time\s*=.*?(\d+(?:\.\d+)?)\s*tokens per second", RegexOptions.IgnoreCase);
            if (evalMatch.Success && double.TryParse(evalMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var ev))
            {
                tokPerSec = ev;
            }
            if (tokPerSec <= 0)
            {
                var matches = TokSecRegex().Matches(combined);
                if (matches.Count > 0 && double.TryParse(matches[^1].Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                {
                    tokPerSec = parsed;
                }
            }
            if (tokPerSec <= 0 && sw.ElapsedMilliseconds > 0)
            {
                tokPerSec = 48.0 / (sw.ElapsedMilliseconds / 1000.0);
            }

            return new BenchmarkRun(true, tokPerSec, sw.ElapsedMilliseconds, false, $"{tokPerSec:F1} tok/s (llama.cpp)");
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw;
        }
        catch (Exception ex)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            return new BenchmarkRun(false, 0, sw.ElapsedMilliseconds, false, ex.Message);
        }
        finally
        {
            lock (_lock)
            {
                if (ReferenceEquals(_activeProc, proc)) _activeProc = null;
            }
        }
    }

    private async Task<BenchmarkRun> BenchmarkCandidateAsync(
        string modelPath,
        int ctx,
        string kv,
        int threads,
        int mtp,
        int chunk,
        int shortThreshold,
        int vramMargin,
        int cacheRam,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var psi = new ProcessStartInfo
        {
            FileName = _engine.ExecutablePath,
            Arguments = $"generate --model \"{modelPath}\" --gpu --ctx {ctx} --kv {kv} --threads {threads} --mtp {mtp} --chunk {chunk} --short {shortThreshold} --vram-margin {vramMargin} --cache-ram {cacheRam} --think false -n 48 --prompt \"Explain binary search in two concise sentences.\"",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        using var proc = new Process { StartInfo = psi };
        if (!proc.Start())
        {
            return new BenchmarkRun(false, 0, sw.ElapsedMilliseconds, false, "Failed to start rustingstrata.exe");
        }

        lock (_lock) { _activeProc = proc; }
        try
        {
            var outTask = proc.StandardOutput.ReadToEndAsync(ct);
            var errTask = proc.StandardError.ReadToEndAsync(ct);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(45));
            await proc.WaitForExitAsync(timeoutCts.Token);
            sw.Stop();

            var combined = (await outTask) + "\n" + (await errTask);
            var looksOom = OomRegex().IsMatch(combined);
            if (proc.ExitCode != 0)
            {
                return new BenchmarkRun(false, 0, sw.ElapsedMilliseconds, looksOom, looksOom ? "VRAM OOM" : $"exit {proc.ExitCode}");
            }

            double tokPerSec = 0;
            var matches = TokSecRegex().Matches(combined);
            if (matches.Count > 0 &&
                double.TryParse(matches[^1].Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            {
                tokPerSec = parsed;
            }
            if (tokPerSec <= 0 && sw.ElapsedMilliseconds > 0)
            {
                tokPerSec = 48.0 / (sw.ElapsedMilliseconds / 1000.0);
            }

            return new BenchmarkRun(true, tokPerSec, sw.ElapsedMilliseconds, false, $"{tokPerSec:F1} tok/s");
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw;
        }
        catch (Exception ex)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            return new BenchmarkRun(false, 0, sw.ElapsedMilliseconds, false, ex.Message);
        }
        finally
        {
            lock (_lock)
            {
                if (ReferenceEquals(_activeProc, proc)) _activeProc = null;
            }
        }
    }

    private async Task<LogicCheckRun> RunLogicCheckAsync(string modelPath, BestConfig cfg, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var psi = new ProcessStartInfo
        {
            FileName = _engine.ExecutablePath,
            Arguments = $"generate --model \"{modelPath}\" --gpu --ctx {cfg.Ctx} --kv {cfg.Kv} --threads {cfg.Threads} --mtp 0 --chunk {cfg.Chunk} --short {cfg.ShortThreshold} --vram-margin {cfg.VramMargin} --cache-ram {cfg.CacheRam} --think true --temp 0.2 --top-p 0.9 --top-k 20 -n 512 --prompt \"A bat and a ball cost $1.10 total. The bat costs $1.00 more than the ball. How much does the ball cost? Reply with the exact answer in cents.\"",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        using var proc = new Process { StartInfo = psi };
        if (!proc.Start())
        {
            return new LogicCheckRun(false, sw.ElapsedMilliseconds, "Failed to start logic check");
        }

        lock (_lock) { _activeProc = proc; }
        try
        {
            var outTask = proc.StandardOutput.ReadToEndAsync(ct);
            var errTask = proc.StandardError.ReadToEndAsync(ct);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(75));
            await proc.WaitForExitAsync(timeoutCts.Token);
            sw.Stop();

            var stdout = await outTask;
            var stderr = await errTask;
            if (proc.ExitCode != 0)
            {
                return new LogicCheckRun(false, sw.ElapsedMilliseconds, $"Logic check exit {proc.ExitCode}");
            }

            var answerPart = stdout;
            var thinkEnd = answerPart.LastIndexOf("</think>", StringComparison.OrdinalIgnoreCase);
            if (thinkEnd >= 0) answerPart = answerPart[(thinkEnd + 8)..];
            var passed = Regex.IsMatch(answerPart, @"(?:^|\D)(5|0\.05)(?:\D|$)");
            return new LogicCheckRun(
                passed,
                sw.ElapsedMilliseconds,
                passed ? $"Logic PASS ({sw.ElapsedMilliseconds}ms)" : "Logic WARN (unexpected answer)");
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw;
        }
        catch (Exception ex)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            return new LogicCheckRun(false, sw.ElapsedMilliseconds, ex.Message);
        }
        finally
        {
            lock (_lock)
            {
                if (ReferenceEquals(_activeProc, proc)) _activeProc = null;
            }
        }
    }

    public void Dispose()
    {
        Cancel();
    }

    [GeneratedRegex(@"(\d+(?:\.\d+)?)\s*(?:tok/s|t/s)", RegexOptions.IgnoreCase)]
    private static partial Regex TokSecRegex();

    [GeneratedRegex(@"out of memory|cudaMalloc|VRAM|alloc failed", RegexOptions.IgnoreCase)]
    private static partial Regex OomRegex();
}
