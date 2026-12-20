using System.Diagnostics;
using System.Globalization;
using System.Management;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using MonitorModule.Models;
using MonitorModule.Native;

namespace MonitorModule;
/// <summary>SamplingService 的 CPU / 内存 / 磁盘部分：读写各自独立，互不影响。</summary>
public sealed partial class SamplingService
{
    private double _cpuUsage;
    private double _memoryUsage;
    private double _diskUsage;
    private (ulong Idle, ulong Total)? _cpuPrevious;
    public double GetCpuUsage()
    {
        lock (_valueGate)
        {
            return _cpuUsage;
        }
    }

    public double GetMemoryUsage()
    {
        lock (_valueGate)
        {
            return _memoryUsage;
        }
    }

    public double GetDiskUsage()
    {
        lock (_valueGate)
        {
            return _diskUsage;
        }
    }

    // ==== 各指标读取 ====
    private double ReadCpuUsage()
    {
        if (SystemApi.GetSystemTimes(out SystemApi.FileTime idle, out SystemApi.FileTime kernel, out SystemApi.FileTime user) == 0)
        {
            return 0;
        }

        (ulong Idle, ulong Total) current = (idle.Value, kernel.Value + user.Value);
        lock (_valueGate)
        {
            (ulong Idle, ulong Total)? previous = _cpuPrevious;
            _cpuPrevious = current;
            if (previous is null)
            {
                return 0;
            }

            ulong idleDelta = current.Idle - Math.Min(previous.Value.Idle, current.Idle);
            ulong totalDelta = current.Total - Math.Min(previous.Value.Total, current.Total);
            return totalDelta == 0 ? 0 : Math.Clamp(1.0 - (double)idleDelta / totalDelta, 0, 1);
        }
    }

    private static double ReadMemoryUsage()
    {
        SystemApi.MemoryStatusEx status = new() { Length = (uint)Marshal.SizeOf<SystemApi.MemoryStatusEx>() };
        if (SystemApi.GlobalMemoryStatusEx(ref status) == 0 || status.TotalPhys == 0)
        {
            return 0;
        }

        return Math.Clamp(1.0 - (double)status.AvailPhys / status.TotalPhys, 0, 1);
    }

    private static double ReadDiskUsage()
    {
        try
        {
            ulong total = 0;
            ulong free = 0;
            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                if (!drive.IsReady || drive.DriveType != DriveType.Fixed)
                {
                    continue;
                }

                total += (ulong)drive.TotalSize;
                // TotalFreeSpace 是磁盘真实空闲；AvailableFreeSpace 受用户配额限制，
                // 在配额环境下会低估空闲、虚高占用率。
                free += (ulong)drive.TotalFreeSpace;
            }

            return total == 0 ? 0 : Math.Clamp(1.0 - (double)free / total, 0, 1);
        }
        catch
        {
            return 0;
        }
    }

    private void CollectSystemMetrics(HashSet<MetricKind> enabled)
    {
        if (enabled.Contains(MetricKind.Cpu))
        {
            double value = ReadCpuUsage();
            lock (_valueGate)
            {
                _cpuUsage = value;
            }
        }

        if (enabled.Contains(MetricKind.Memory))
        {
            double value = ReadMemoryUsage();
            lock (_valueGate)
            {
                _memoryUsage = value;
            }
        }

        if (enabled.Contains(MetricKind.Disk))
        {
            double value = ReadDiskUsage();
            lock (_valueGate)
            {
                _diskUsage = value;
            }
        }
    }
}
