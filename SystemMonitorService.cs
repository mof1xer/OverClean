using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using SysCenter.Models;

namespace SysCenter.Services;

public class SystemMonitorService
{
    private long _prevRecv, _prevSend;
    private bool _hasNet;
    private readonly Stopwatch _sw = Stopwatch.StartNew();
    private double _prevNetTime;

    private DateTime _lastPingStart = DateTime.MinValue;
    private long _lastPingMs = -1;
    private Task<long> _pingTask;

    public MetricsSnapshot Sample()
    {
        var snap = new MetricsSnapshot();

        snap.CpuPercent = CpuLoadSampler.GetCpuLoad();

        try
        {
            var m = new NativeMethods.MEMORYSTATUSEX
            {
                dwLength = (uint)Marshal.SizeOf<NativeMethods.MEMORYSTATUSEX>()
            };

            if (NativeMethods.GlobalMemoryStatusEx(ref m))
            {
                snap.RamTotalGb = m.ullTotalPhys / 1024.0 / 1024 / 1024;
                snap.RamUsedGb = (m.ullTotalPhys - m.ullAvailPhys) / 1024.0 / 1024 / 1024;
                snap.RamPercent = snap.RamTotalGb > 0
                    ? snap.RamUsedGb * 100.0 / snap.RamTotalGb
                    : 0;
            }
        }
        catch { }

        try
        {
            var root = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
            var di = new DriveInfo(root);
            if (di.IsReady)
            {
                snap.DiskFreeGb = di.AvailableFreeSpace / 1024.0 / 1024 / 1024;
                snap.DiskTotalGb = di.TotalSize / 1024.0 / 1024 / 1024;
            }
        }
        catch { }

        try
        {
            long recv = 0, send = 0;
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;

                var s = ni.GetIPStatistics();
                recv += s.BytesReceived;
                send += s.BytesSent;
            }

            double now = _sw.Elapsed.TotalSeconds;
            if (_hasNet && now > _prevNetTime)
            {
                double dt = now - _prevNetTime;
                snap.NetRecvKbps = Math.Max(0, (recv - _prevRecv) / dt / 1024.0);
                snap.NetSendKbps = Math.Max(0, (send - _prevSend) / dt / 1024.0);
            }

            _prevRecv = recv;
            _prevSend = send;
            _prevNetTime = now;
            _hasNet = true;
        }
        catch { }

        if ((DateTime.UtcNow - _lastPingStart).TotalSeconds >= 2.5 &&
            (_pingTask == null || _pingTask.IsCompleted))
        {
            _lastPingStart = DateTime.UtcNow;
            _pingTask = Task.Run(async () =>
            {
                try
                {
                    using var ping = new Ping();
                    var reply = await ping.SendPingAsync("8.8.8.8", 1200);
                    return reply.Status == IPStatus.Success ? reply.RoundtripTime : -1L;
                }
                catch
                {
                    return -1L;
                }
            });

            _ = _pingTask.ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully) _lastPingMs = t.Result;
            });
        }

        snap.PingMs = _lastPingMs;
        return snap;
    }
}