using System.Diagnostics;
using System.Linq;
using SysCenter.Models;

namespace SysCenter.Services;

public class ProcessMonitorService
{
    private readonly Dictionary<int, TimeSpan> _lastCpuTimes = new();
    private readonly Stopwatch _sw = Stopwatch.StartNew();
    private double _lastTime;

    private static readonly HashSet<string> ProtectedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "Registry", "Memory Compression",
        "csrss", "wininit", "services", "lsass", "smss", "winlogon"
    };

    public List<ProcessInfoItem> GetTopProcesses(int top = 10)
    {
        var result = new List<ProcessInfoItem>();
        double now = _sw.Elapsed.TotalSeconds;
        double elapsedMs = (now - _lastTime) * 1000.0;
        if (elapsedMs < 200) elapsedMs = 1000;

        var newCpuTimes = new Dictionary<int, TimeSpan>();

        Process[] processes;
        try { processes = Process.GetProcesses(); }
        catch { return result; }

        foreach (var p in processes)
        {
            try
            {
                int pid = p.Id;
                string name = p.ProcessName;

                double ramMb = 0;
                try { ramMb = p.WorkingSet64 / 1024.0 / 1024.0; } catch { }

                double cpuPercent = 0;
                try
                {
                    var cpuTime = p.TotalProcessorTime;
                    newCpuTimes[pid] = cpuTime;

                    if (_lastCpuTimes.TryGetValue(pid, out var prev))
                    {
                        double deltaMs = (cpuTime - prev).TotalMilliseconds;
                        if (deltaMs < 0) deltaMs = 0;
                        cpuPercent = Math.Clamp(
                            deltaMs / (elapsedMs * Math.Max(1, Environment.ProcessorCount)) * 100.0,
                            0, 100);
                    }
                }
                catch { }

                bool canKill = pid > 4 && !ProtectedNames.Contains(name);

                result.Add(new ProcessInfoItem
                {
                    ProcessName = name,
                    Pid = pid,
                    CpuPercent = cpuPercent,
                    RamMb = ramMb,
                    CanKill = canKill
                });
            }
            catch { }
            finally
            {
                try { p.Dispose(); } catch { }
            }
        }

        _lastCpuTimes.Clear();
        foreach (var kv in newCpuTimes) _lastCpuTimes[kv.Key] = kv.Value;
        _lastTime = now;

        return result
            .OrderByDescending(x => x.CpuPercent)
            .ThenByDescending(x => x.RamMb)
            .Take(top)
            .ToList();
    }
}