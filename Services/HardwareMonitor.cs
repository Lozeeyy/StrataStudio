using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using StrataStudio.Models;

namespace StrataStudio.Services;

public sealed partial class HardwareMonitor
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private HardwareStats? _cachedStats;
    private DateTime _cachedAtUtc = DateTime.MinValue;
    private bool? _nvidiaSmiAvailable;
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    public async Task<HardwareStats> GetStatsAsync()
    {
        var cached = _cachedStats;
        if (cached is not null && (DateTime.UtcNow - _cachedAtUtc).TotalMilliseconds < 2200)
        {
            return cached;
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_cachedStats is not null && (DateTime.UtcNow - _cachedAtUtc).TotalMilliseconds < 2200)
            {
                return _cachedStats;
            }

            var stats = new HardwareStats { GpuName = "", VramTotalMb = 0 };

            var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref mem))
            {
                var totalGb = mem.ullTotalPhys / (1024.0 * 1024.0 * 1024.0);
                var availGb = mem.ullAvailPhys / (1024.0 * 1024.0 * 1024.0);
                stats.RamTotalGb = Math.Round(totalGb, 2);
                stats.RamUsedGb = Math.Round(totalGb - availGb, 2);
            }

            var foundNvidia = false;
            if (_nvidiaSmiAvailable != false)
            {
                Process? proc = null;
                try
                {
                    proc = new Process
                    {
                        StartInfo = new ProcessStartInfo
                        {
                            FileName = "nvidia-smi",
                            Arguments = "--query-gpu=name,memory.used,memory.total,utilization.gpu,temperature.gpu --format=csv,noheader,nounits",
                            UseShellExecute = false,
                            RedirectStandardOutput = true,
                            RedirectStandardError = true,
                            CreateNoWindow = true
                        }
                    };
                    proc.Start();
                    using var cts = new CancellationTokenSource(2000);
                    var outputTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
                    await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                    var output = await outputTask.ConfigureAwait(false);
                    _nvidiaSmiAvailable = true;

                    var line = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
                    if (!string.IsNullOrEmpty(line))
                    {
                        var parts = line.Split(',', StringSplitOptions.TrimEntries);
                        if (parts.Length >= 5)
                        {
                            stats.GpuName = parts[0];
                            if (int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var used)) stats.VramUsedMb = used;
                            if (int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var total)) stats.VramTotalMb = total;
                            if (int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var util)) stats.GpuUtilPct = util;
                            if (int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var temp)) stats.GpuTempC = temp;
                            foundNvidia = stats.VramTotalMb > 0;
                        }
                    }
                }
                catch (Win32Exception)
                {
                    _nvidiaSmiAvailable = false;
                }
                catch
                {
                    try { if (proc is { HasExited: false }) proc.Kill(entireProcessTree: true); } catch { }
                }
                finally
                {
                    proc?.Dispose();
                }
            }

            if (!foundNvidia)
            {
                var (regName, regVramMb) = TryReadWindowsGpuFromRegistry();
                if (!string.IsNullOrWhiteSpace(regName) && regVramMb >= 1024)
                {
                    stats.GpuName = regName;
                    stats.VramTotalMb = regVramMb;
                }
                else if (string.IsNullOrWhiteSpace(stats.GpuName))
                {
                    stats.GpuName = !string.IsNullOrWhiteSpace(regName)
                        ? $"{regName} (Shared Memory)"
                        : "CPU / Integrated GPU";
                    stats.VramTotalMb = 0;
                }
            }

            _cachedStats = stats;
            _cachedAtUtc = DateTime.UtcNow;
            return stats;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static (string Name, int VramMb) TryReadWindowsGpuFromRegistry()
    {
        const string classKeyPath = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
        string bestName = "";
        int bestVramMb = 0;

        try
        {
            using var classKey = Registry.LocalMachine.OpenSubKey(classKeyPath);
            if (classKey is null) return ("", 0);

            foreach (var subName in classKey.GetSubKeyNames())
            {
                if (!int.TryParse(subName, out _)) continue;
                using var sub = classKey.OpenSubKey(subName);
                if (sub is null) continue;

                var desc = sub.GetValue("DriverDesc") as string;
                if (string.IsNullOrWhiteSpace(desc)) continue;
                if (desc.Contains("Microsoft Basic", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("Parsec", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("Virtual", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                long bytes = 0;
                var qwVal = sub.GetValue("HardwareInformation.qwMemorySize");
                if (qwVal is long lVal) bytes = lVal;
                else if (qwVal is int iVal) bytes = (uint)iVal;
                else if (qwVal is byte[] bVal && bVal.Length >= 8) bytes = BitConverter.ToInt64(bVal, 0);

                if (bytes <= 0)
                {
                    var dwVal = sub.GetValue("HardwareInformation.MemorySize");
                    if (dwVal is int di) bytes = (uint)di;
                    else if (dwVal is long dl) bytes = dl;
                    else if (dwVal is byte[] db && db.Length >= 4) bytes = BitConverter.ToUInt32(db, 0);
                }

                var vramMb = (int)Math.Clamp(bytes / (1024L * 1024L), 0, 262_144);
                if (vramMb > bestVramMb || (string.IsNullOrEmpty(bestName) && vramMb == bestVramMb))
                {
                    bestVramMb = vramMb;
                    bestName = desc.Trim();
                }
            }
        }
        catch { }

        return (bestName, bestVramMb);
    }
}
