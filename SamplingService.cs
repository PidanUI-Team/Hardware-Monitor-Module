using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using MonitorModule.Models;
using MonitorModule.Native;

namespace MonitorModule;

/// <summary>
/// 系统指标采样服务：唯一的 CollectCore 同时服务于后台事件与两个拉取入口。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class SamplingService : ISamplingService
{
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _collectGate = new(1, 1);
    private readonly PdhGpuProbe _gpuProbe = new();
    private readonly string _cpuName;
    private readonly string _gpuName;

    private SampleSnapshot? _last;
    private CancellationTokenSource? _cts;
    private Task? _worker;
    private TimeSpan _interval = TimeSpan.FromSeconds(1);
    private (ulong Idle, ulong Total)? _cpuPrevious;
    private (ulong Rx, ulong Tx)? _networkPrevious;
    private long _tick;
    private bool _disposed;

    public SamplingService()
    {
        _cpuName = ReadCpuName();
        _gpuName = ReadGpuName();

        // 首帧先取一次快照，界面初始化时无需等待定时器首拍。
        try
        {
            _last = CollectCore();
        }
        catch
        {
            // 采集失败不阻断启动，后续 tick 会重试。
        }
    }

    public event EventHandler<SampleUpdatedEventArgs>? SampleUpdated;
    public event EventHandler<MonitorFaultedEventArgs>? MonitorFaulted;

    public TimeSpan Interval
    {
        get
        {
            lock (_gate)
            {
                return _interval;
            }
        }
        set
        {
            // ==== 周期变更 ====
            // 先停旧定时器再起新定时器，避免两个 PeriodicTimer 同时推进差分状态。
            lock (_gate)
            {
                bool wasRunning = _cts is not null;
                if (wasRunning)
                {
                    StopCore();
                }

                _interval = value < TimeSpan.FromSeconds(1) || value > TimeSpan.FromSeconds(5)
                    ? TimeSpan.FromSeconds(1)
                    : value;

                if (wasRunning)
                {
                    StartCore();
                }
            }
        }
    }

    public SampleSnapshot GetSnapshot()
        => Volatile.Read(ref _last)
           ?? throw new InvalidOperationException("采样尚未初始化。");

    public SampleSnapshot CollectOnce()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // 与定时器共用采集入口，但不发布事件，避免界面收到双份更新。
        if (!_collectGate.Wait(0))
        {
            return GetSnapshot();
        }

        try
        {
            SampleSnapshot snapshot = CollectCore();
            Volatile.Write(ref _last, snapshot);
            return snapshot;
        }
        finally
        {
            _collectGate.Release();
        }
    }

    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_cts is not null)
            {
                return;
            }

            StartCore();
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            StopCore();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            StopCore();
            _disposed = true;
        }

        _collectGate.Dispose();
        _gpuProbe.Dispose();
        GC.SuppressFinalize(this);
    }

    // ==== 后台采样循环 ====
    // PeriodicTimer 不会累积漂移；取消后停在下一拍，退出时不会继续读 PDH 计数器。
    private void StartCore()
    {
        CancellationTokenSource cts = new();
        _cts = cts;
        CancellationToken token = cts.Token;
        TimeSpan interval = _interval;

        _worker = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(interval);
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                try
                {
                    SampleSnapshot snapshot = CollectCore();
                    Volatile.Write(ref _last, snapshot);
                    SampleUpdated?.Invoke(this, new SampleUpdatedEventArgs(snapshot));
                }
                catch (Exception ex)
                {
                    // 单拍失败不影响后续采样，也不弹窗打断用户。
                    MonitorFaulted?.Invoke(this, new MonitorFaultedEventArgs("采样", ex));
                }
            }
        }, token);
    }

    private void StopCore()
    {
        CancellationTokenSource? cts = _cts;
        if (cts is null)
        {
            return;
        }

        _cts = null;
        try
        {
            cts.Cancel();
        }
        catch
        {
            // 取消失败时仍继续清理引用。
        }

        cts.Dispose();
        _worker = null;
    }

    // ==== 唯一采集实现 ====
    private SampleSnapshot CollectCore()
    {
        if (!_collectGate.Wait(0))
        {
            return GetSnapshot();
        }

        try
        {
            long tick = Interlocked.Increment(ref _tick);
            double cpu = ReadCpuUsage();
            double memory = ReadMemoryUsage();
            double disk = ReadDiskUsage();
            var (battery, charging) = ReadBattery();
            var (down, up) = ReadNetworkRate();

            // GPU 利用率只取 PDH 的 GPU Engine 计数器，不依赖任何厂商驱动。
            double? gpuUsage = null;
            if (tick % 3 == 0)
            {
                gpuUsage = _gpuProbe.TryGetUtilization();
            }

            return new SampleSnapshot(
                DateTimeOffset.Now,
                cpu,
                memory,
                disk,
                gpuUsage,
                battery,
                charging,
                down,
                up,
                TimeSpan.FromMilliseconds(Environment.TickCount64),
                _cpuName,
                _gpuName);
        }
        finally
        {
            _collectGate.Release();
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
        var previous = _cpuPrevious;
        _cpuPrevious = current;
        if (previous is null)
        {
            return 0;
        }

        ulong idleDelta = current.Idle - Math.Min(previous.Value.Idle, current.Idle);
        ulong totalDelta = current.Total - Math.Min(previous.Value.Total, current.Total);
        return totalDelta == 0 ? 0 : Math.Clamp(1.0 - (double)idleDelta / totalDelta, 0, 1);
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
                free += (ulong)drive.AvailableFreeSpace;
            }

            return total == 0 ? 0 : Math.Clamp(1.0 - (double)free / total, 0, 1);
        }
        catch
        {
            return 0;
        }
    }

    private static (float? Percent, bool Charging) ReadBattery()
    {
        if (SystemApi.GetSystemPowerStatus(out SystemApi.SystemPowerStatus status) == 0)
        {
            return (null, false);
        }

        bool noBattery = status.BatteryFlag == 128 || status.BatteryLifePercent == 255;
        if (noBattery)
        {
            return (null, false);
        }

        return (Math.Clamp(status.BatteryLifePercent, 0f, 100f), status.ACLineStatus == 1);
    }

    private (double Down, double Up) ReadNetworkRate()
    {
        try
        {
            ulong rx = 0;
            ulong tx = 0;
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                IPv4InterfaceStatistics stats = nic.GetIPv4Statistics();
                rx += (ulong)stats.BytesReceived;
                tx += (ulong)stats.BytesSent;
            }

            var previous = _networkPrevious;
            _networkPrevious = (rx, tx);
            if (previous is null)
            {
                return (0, 0);
            }

            // 计数器回绕或网卡重置时差值为负，按 0 处理（与 Python 版一致）。
            double down = rx >= previous.Value.Rx ? rx - previous.Value.Rx : 0;
            double up = tx >= previous.Value.Tx ? tx - previous.Value.Tx : 0;
            return (Math.Max(0, down), Math.Max(0, up));
        }
        catch
        {
            return (0, 0);
        }
    }

    private static string ReadCpuName()
    {
        try
        {
            using Microsoft.Win32.RegistryKey? key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            return key?.GetValue("ProcessorNameString") as string ?? "CPU";
        }
        catch
        {
            return "CPU";
        }
    }

    private static string ReadGpuName()
    {
        try
        {
            const string path = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
            using Microsoft.Win32.RegistryKey? root = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(path);
            if (root is null)
            {
                return "GPU";
            }

            string? best = null;
            long bestMemory = -1;
            foreach (string name in root.GetSubKeyNames())
            {
                using Microsoft.Win32.RegistryKey? key = root.OpenSubKey(name);
                if (key is null)
                {
                    continue;
                }

                string? desc = key.GetValue("DriverDesc") as string;
                if (string.IsNullOrWhiteSpace(desc))
                {
                    continue;
                }

                long memory = key.GetValue("HardwareInformation.qwMemorySize") is long value ? value : 0;
                if (memory >= bestMemory)
                {
                    bestMemory = memory;
                    best = desc;
                }
            }

            return best ?? "GPU";
        }
        catch
        {
            return "GPU";
        }
    }
}
