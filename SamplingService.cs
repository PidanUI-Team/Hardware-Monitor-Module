using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using MonitorModule.Models;
using MonitorModule.Native;

namespace MonitorModule;

/// <summary>
/// 系统指标采样服务：后台循环只采集启用的指标，每个指标有独立缓存与读取入口。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class SamplingService : ISamplingService
{
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _collectGate = new(1, 1);
    private readonly PdhGpuProbe _gpuProbe = new();
    private readonly object _valueGate = new();

    private SampleSnapshot? _last;
    private CancellationTokenSource? _cts;
    private Task? _worker;
    private TimeSpan _interval = TimeSpan.FromSeconds(1);

    // 默认全部启用；ConfigService 会在初始化后按用户配置覆盖。
    private HashSet<MetricKind> _enabledMetrics = Enum.GetValues<MetricKind>().ToHashSet();

    // 每个指标独立缓存，界面按需读取，不再依赖合并快照。
    private double _cpuUsage;
    private double _memoryUsage;
    private double _diskUsage;
    private IReadOnlyList<double?> _gpuUsages = [];
    private float? _batteryPercent;
    private bool _isCharging;
    private double _networkDown;
    private double _networkUp;

    private (ulong Idle, ulong Total)? _cpuPrevious;
    private (ulong Rx, ulong Tx, long TickMs)? _networkPrevious;
    // GPU 每 3 拍才刷新一次 PDH 查询；其余拍沿用最近一次有效值。
    private long _tick;
    private bool _disposed;

    public SamplingService()
    {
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
                ObjectDisposedException.ThrowIf(_disposed, this);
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

    public IReadOnlySet<MetricKind> EnabledMetrics
    {
        get
        {
            lock (_valueGate)
            {
                return new HashSet<MetricKind>(_enabledMetrics);
            }
        }
    }

    public void SetEnabledMetrics(IEnumerable<MetricKind> metrics)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
        }

        HashSet<MetricKind> enabled = metrics.ToHashSet();
        bool changed;
        lock (_valueGate)
        {
            changed = !_enabledMetrics.SetEquals(enabled);
            _enabledMetrics = enabled;
            // 关闭差分指标时清空基准，重新启用后不会出现跨越关闭时长的尖峰。
            if (!enabled.Contains(MetricKind.Cpu))
            {
                _cpuPrevious = null;
            }

            if (!enabled.Contains(MetricKind.Network))
            {
                _networkPrevious = null;
            }
        }

        // 列增减后重启时钟：新列从整拍起点开始计数，避免各列刷新节拍不一致。
        if (changed)
        {
            ResetClock();
        }
    }

    public void ResetClock()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // 尚未启动时无需重启；启动后先停旧 PeriodicTimer 再起新定时器。
            if (_cts is null)
            {
                return;
            }

            StopCore();
            StartCore();
        }
    }

    public SampleSnapshot GetSnapshot()
        => Volatile.Read(ref _last)
           ?? throw new InvalidOperationException("采样尚未初始化。");

    public SampleSnapshot CollectOnce()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
        }

        // 与定时器共用采集入口，但不发布事件，避免界面收到双份更新。
        if (!_collectGate.Wait(0))
        {
            return GetSnapshot();
        }

        try
        {
            return CollectCoreUnderGate();
        }
        finally
        {
            _collectGate.Release();
        }
    }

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

    public IReadOnlyList<double?> GetGpuUsages()
    {
        lock (_valueGate)
        {
            return _gpuUsages;
        }
    }

    public double? GetMaxGpuUsage()
    {
        lock (_valueGate)
        {
            if (_gpuUsages.Count == 0)
            {
                return null;
            }

            double max = 0;
            foreach (double? value in _gpuUsages)
            {
                if (value is double usage && usage > max)
                {
                    max = usage;
                }
            }

            return max;
        }
    }

    public (float? Percent, bool Charging) GetBattery()
    {
        lock (_valueGate)
        {
            return (_batteryPercent, _isCharging);
        }
    }

    public (double DownloadBytesPerSecond, double UploadBytesPerSecond) GetNetworkRate()
    {
        lock (_valueGate)
        {
            return (_networkDown, _networkUp);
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
            try
            {
                while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
                {
                    try
                    {
                        SampleSnapshot snapshot = CollectCore();
                        SampleUpdated?.Invoke(this, new SampleUpdatedEventArgs(snapshot));
                    }
                    catch (Exception ex)
                    {
                        // 单拍失败不影响后续采样，也不弹窗打断用户。
                        MonitorFaulted?.Invoke(this, new MonitorFaultedEventArgs("采样", ex));
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // 取消即正常退出，避免留下未观察的 Canceled Task。
            }
            catch (ObjectDisposedException)
            {
                // 与 Dispose 并发时 timer 可能已被释放，同样按退出处理。
            }
        }, CancellationToken.None);
    }

    private void StopCore()
    {
        CancellationTokenSource? cts = _cts;
        if (cts is null)
        {
            return;
        }

        _cts = null;
        Task? worker = _worker;
        _worker = null;
        try
        {
            cts.Cancel();
        }
        catch
        {
            // 取消失败时仍继续清理引用。
        }

        cts.Dispose();
        if (worker is not null)
        {
            try
            {
                // 等待当前拍结束，避免 Dispose 紧接着释放 _collectGate / _gpuProbe
                // 时 worker 还停在 CollectCore 里使用这些对象。
                _ = worker.Wait(TimeSpan.FromSeconds(2));
            }
            catch
            {
                // 等待超时或聚合异常都不阻塞退出清理。
            }
        }
    }

    // ==== 采集入口 ====
    private SampleSnapshot CollectCore()
    {
        if (!_collectGate.Wait(0))
        {
            SampleSnapshot? cached = Volatile.Read(ref _last);
            if (cached is not null)
            {
                return cached;
            }

            // 缓存尚未就绪（初始化失败后又被并发占用）时才真的抛错。
            throw new InvalidOperationException("采样被并发占用且缓存尚未就绪。");
        }

        try
        {
            return CollectCoreUnderGate();
        }
        finally
        {
            _collectGate.Release();
        }
    }

    /// <summary>调用方必须持有 _collectGate；只刷新当前启用的指标。</summary>
    private SampleSnapshot CollectCoreUnderGate()
    {
        HashSet<MetricKind> enabled = Volatile.Read(ref _enabledMetrics);
        long tick = Interlocked.Increment(ref _tick);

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

        if (enabled.Contains(MetricKind.Gpu) && tick % 3 == 0)
        {
            IReadOnlyList<double?> usages = _gpuProbe.TryGetUtilizations();
            if (usages.Count > 0)
            {
                lock (_valueGate)
                {
                    _gpuUsages = usages;
                }
            }
        }

        if (enabled.Contains(MetricKind.Battery))
        {
            (float? percent, bool charging) = ReadBattery();
            lock (_valueGate)
            {
                _batteryPercent = percent;
                _isCharging = charging;
            }
        }

        if (enabled.Contains(MetricKind.Network))
        {
            (double down, double up) = ReadNetworkRate();
            lock (_valueGate)
            {
                _networkDown = down;
                _networkUp = up;
            }
        }

        SampleSnapshot snapshot;
        lock (_valueGate)
        {
            snapshot = new SampleSnapshot(
                DateTimeOffset.Now,
                _cpuUsage,
                _memoryUsage,
                _diskUsage,
                _gpuUsages,
                _batteryPercent,
                _isCharging,
                _networkDown,
                _networkUp,
                TimeSpan.FromMilliseconds(Environment.TickCount64));
            Volatile.Write(ref _last, snapshot);
        }

        return snapshot;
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
            long nowTick = Environment.TickCount64;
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

            lock (_valueGate)
            {
                (ulong Rx, ulong Tx, long TickMs)? previous = _networkPrevious;
                _networkPrevious = (rx, tx, nowTick);
                if (previous is null)
                {
                    return (0, 0);
                }

                // 字节差分除以两次采样的实际耗时，换算为字节/秒；
                // 采样间隔 1~5 秒或 CollectOnce 与定时器混用时口径都成立。
                double elapsedSeconds = (nowTick - previous.Value.TickMs) / 1000.0;
                if (elapsedSeconds <= 0)
                {
                    return (0, 0);
                }

                // 计数器回绕或网卡重置时差值为负，按 0 处理（与 Python 版一致）。
                double down = (rx >= previous.Value.Rx ? rx - previous.Value.Rx : 0) / elapsedSeconds;
                double up = (tx >= previous.Value.Tx ? tx - previous.Value.Tx : 0) / elapsedSeconds;
                return (Math.Max(0, down), Math.Max(0, up));
            }
        }
        catch
        {
            return (0, 0);
        }
    }
}
