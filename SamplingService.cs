using System.Diagnostics;
using System.Globalization;
using System.Management;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using MonitorModule.Models;
using MonitorModule.Native;
using Windows.Devices.Radios;

namespace MonitorModule;

/// <summary>
/// 系统指标采样服务：后台循环只采集启用的指标，每个指标有独立缓存与读取入口。
/// </summary>
[SupportedOSPlatform("windows10.0.10240")]
public sealed class SamplingService : ISamplingService
{
    private readonly Lock _gate = new();
    private readonly Lock _publishGate = new();
    private readonly SemaphoreSlim _collectGate = new(1, 1);
    private readonly PdhGpuProbe _gpuProbe = new();
    private readonly object _valueGate = new();

    private SampleSnapshot? _last;
    private CancellationTokenSource? _cts;
    private Task? _worker;
    private TimeSpan _interval = TimeSpan.FromSeconds(1);

    // 冻结期间不推进采样、不发事件，但缓存原样保留，界面继续显示最后一帧读数。
    // volatile：采样循环在发布事件前跨线程读取，配合 _publishGate 确保冻结返回后不再有新事件。
    private volatile bool _frozen;
    // 冻结前是否在跑：只有"冻结过的运行中服务"才允许恢复，避免把从未启动的实例拉起来。
    private bool _frozenWasRunning;

    // 默认全部启用；ConfigService 会在初始化后按用户配置覆盖。
    private HashSet<MetricKind> _enabledMetrics = Enum.GetValues<MetricKind>().ToHashSet();

    // 每个指标独立缓存，界面按需读取，不再依赖合并快照。
    private double _cpuUsage;
    private double _memoryUsage;
    private double _diskUsage;
    private IReadOnlyList<double?> _gpuUsages = [];
    // 曾采到有效值的 GPU 索引，单调累积：单拍空闲无引擎实例不代表该卡降级，不能据此拉黑。
    private readonly HashSet<int> _activeGpuIndices = [];
    private int _gpuActiveRevision;
    private float? _batteryPercent;
    private bool _isCharging;
    private double _networkDown;
    private double _networkUp;
    private double _volume;
    private double? _brightness;
    private bool? _bluetoothOn;
    private bool? _wifiOn;

    // 能力探测在构造期完成（与是否启用该监控项无关）：设置面板据此隐藏不可用的列并置灰开关。
    private readonly bool _brightnessAvailable;
    private readonly bool _bluetoothAvailable;
    private readonly bool _wifiAvailable;

    private (ulong Idle, ulong Total)? _cpuPrevious;
    private (ulong Rx, ulong Tx, long TickMs)? _networkPrevious;
    // 网卡列表基本静态：只在地址变更时重建，避免每拍重新枚举适配器。
    private IReadOnlyList<NetworkInterface> _networkInterfaces = [];
    private bool _disposed;

    // 虚拟网卡会把宿主机流量重复计一遍，按描述关键字排除；真实拨号/VPN 流量由物理网卡承载。
    private static readonly string[] VirtualAdapterKeywords =
        ["virtual", "hyper-v", "vmware", "virtualbox", "tap-", "pseudo", "loopback", "wan miniport"];

    public SamplingService()
    {
        // 网卡列表先建好，首帧就有有效基线；地址变更时由事件重建。
        try
        {
            RefreshNetworkInterfaces();
        }
        catch
        {
            // 枚举失败时留空列表，后续 tick 会重试。
        }

        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;

        // 能力探测与是否启用该监控项无关：界面要据此隐藏列、置灰开关，初次打开设置时就得是已知状态。
        _brightnessAvailable = ReadBrightness() is not null;
        (bool? bluetoothOn, bool? wifiOn) = ReadRadios();
        _bluetoothAvailable = bluetoothOn.HasValue;
        _wifiAvailable = wifiOn.HasValue;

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
            // 先停旧循环并等待它真正退出，再起新循环，避免新旧两个 PeriodicTimer 短时并存重复采样。
            Task? worker = null;
            bool wasRunning;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                wasRunning = _cts is not null;
                if (wasRunning)
                {
                    worker = StopCore();
                }

                _interval = value < TimeSpan.FromSeconds(1) || value > TimeSpan.FromSeconds(5)
                    ? TimeSpan.FromSeconds(1)
                    : value;
            }

            if (!wasRunning)
            {
                return;
            }

            WaitForWorker(worker);
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                // 等待期间可能被冻结或停止：只在其仍处于运行态时重新拉起。
                if (!_frozen && _cts is null)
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
        Task? worker = null;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            // 冻结期间只重置差分基准：绝不在冻结状态下把后台循环重新拉起来。
            if (_frozen)
            {
                ResetDifferentialBaselines();
                return;
            }

            // 尚未启动时无需重启；启动后先停旧 PeriodicTimer，等待退出后再起新定时器。
            if (_cts is null)
            {
                return;
            }

            worker = StopCore();
        }

        // 等待放在锁外，避免阻塞 UI 线程；也避免新旧两个循环同时推进差分基准。
        WaitForWorker(worker);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_frozen && _cts is null)
            {
                StartCore();
            }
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

            // 冻结期间禁止主动采集，否则界面会拿到"冻结之后"的新数值。
            if (_frozen && Volatile.Read(ref _last) is { } frozenSnapshot)
            {
                return frozenSnapshot;
            }
        }

        // 与定时器共用采集入口，但不发布事件，避免界面收到双份更新。
        if (!TryEnterCollect())
        {
            return GetSnapshot();
        }

        try
        {
            return CollectCoreUnderGate();
        }
        finally
        {
            ExitCollect();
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

    public IReadOnlyList<int> ActiveGpuIndices
    {
        get
        {
            lock (_valueGate)
            {
                // 返回排序快照，避免把可变集合暴露给界面；顺序稳定便于与目录索引对应。
                int[] indices = new int[_activeGpuIndices.Count];
                _activeGpuIndices.CopyTo(indices);
                Array.Sort(indices);
                return indices;
            }
        }
    }

    public int GpuActiveRevision
    {
        get
        {
            lock (_valueGate)
            {
                return _gpuActiveRevision;
            }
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

            // 全部为 null 表示该拍没有可用数据，必须返回 null 让界面显示 "—"，
            // 不能退化成 0% 把"计数器失效"当成"显卡空闲"。
            double? max = null;
            foreach (double? value in _gpuUsages)
            {
                if (value is double usage && (max is null || usage > max))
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

    public bool IsMetricAvailable(MetricKind kind) => kind switch
    {
        MetricKind.Brightness => _brightnessAvailable,
        MetricKind.Bluetooth => _bluetoothAvailable,
        MetricKind.Wifi => _wifiAvailable,
        _ => true,
    };

    public double GetVolume()
    {
        lock (_valueGate)
        {
            return _volume;
        }
    }

    public double? GetBrightness()
    {
        lock (_valueGate)
        {
            return _brightness;
        }
    }

    public bool? GetBluetoothOn()
    {
        lock (_valueGate)
        {
            return _bluetoothOn;
        }
    }

    public bool? GetWifiOn()
    {
        lock (_valueGate)
        {
            return _wifiOn;
        }
    }

    public bool IsFrozen
    {
        get
        {
            lock (_gate)
            {
                return _frozen;
            }
        }
    }

    public void Freeze()
    {
        Task? worker;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_frozen)
            {
                return;
            }

            // 记录冻结前的运行状态：从未启动的实例被冻结后，恢复时也不能凭空开始采样。
            _frozenWasRunning = _cts is not null;
            _frozen = true;
            worker = StopCore();
        }

        // 等待放在锁外：冻结可能由界面线程触发，不能让后台循环的收尾阻塞 UI。
        WaitForWorker(worker);

        // 与发布临界区同步：即便旧循环刚采完一拍，也保证 Freeze 返回后不会再派发 SampleUpdated。
        lock (_publishGate)
        {
        }
    }

    public void Resume()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_frozen)
            {
                return;
            }

            bool restart = _frozenWasRunning;
            _frozen = false;
            _frozenWasRunning = false;

            // 冻结期间累计的差值没有意义，基准必须清空，恢复后第一拍才不会出现尖峰。
            ResetDifferentialBaselines();

            if (restart && _cts is null)
            {
                StartCore();
            }
        }
    }

    /// <summary>清空 CPU / 网速的差分基准，让下一次采集重新取基线而不是跨越冻结时长计算。</summary>
    private void ResetDifferentialBaselines()
    {
        lock (_valueGate)
        {
            _cpuPrevious = null;
            _networkPrevious = null;
        }
    }

    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            // 冻结状态下不允许被 Start 拉起，恢复只能走 Resume。
            if (_cts is not null || _frozen)
            {
                return;
            }

            StartCore();
        }
    }

    public void Stop()
    {
        Task? worker;
        lock (_gate)
        {
            worker = StopCore();
        }

        // 等待放在锁外：停止期间其它线程（例如界面线程）仍可安全读取缓存值。
        WaitForWorker(worker);
    }

    public void Dispose()
    {
        Task? worker;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            worker = StopCore();
        }

        // 等后台循环真正退出后再释放共享资源；等待放在锁外，不阻塞其它调用方。
        WaitForWorker(worker);
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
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
                    // 冻结与取消之间可能有一拍已经到点：此时直接丢弃，保证冻结后不再有事件进入界面。
                    if (IsFrozen)
                    {
                        continue;
                    }

                    try
                    {
                        SampleSnapshot snapshot = CollectCore();
                        // 与 Freeze 的发布临界区互斥：已进入采集的一拍若在冻结时刚完成，不再派发事件。
                        lock (_publishGate)
                        {
                            if (!_frozen)
                            {
                                SampleUpdated?.Invoke(this, new SampleUpdatedEventArgs(snapshot));
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        // 单拍失败不影响后续采样，也不弹窗打断用户。
                        if (!_frozen)
                        {
                            MonitorFaulted?.Invoke(this, new MonitorFaultedEventArgs("采样", ex));
                        }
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
            finally
            {
                // CTS 由后台循环负责释放：停止时只取消，不与仍在等待的 token 抢生命周期。
                cts.Dispose();
            }
        }, CancellationToken.None);
    }

    /// <summary>取消并摘下当前后台循环，返回需要等待的 Task；不等待，避免持锁阻塞 UI 线程。</summary>
    private Task? StopCore()
    {
        CancellationTokenSource? cts = _cts;
        if (cts is null)
        {
            return null;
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

        return worker;
    }

    /// <summary>等待后台循环退出，超时或聚合异常都不阻塞退出清理。</summary>
    private static void WaitForWorker(Task? worker)
    {
        if (worker is null)
        {
            return;
        }

        try
        {
            _ = worker.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // 超时或聚合异常都不阻塞退出清理。
        }
    }

    // ==== 采集入口 ====
    private SampleSnapshot CollectCore()
    {
        if (!TryEnterCollect())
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
            ExitCollect();
        }
    }

    /// <summary>抢采集门；与 Dispose 并发时信号量可能已释放，此时按"未抢到"处理。</summary>
    private bool TryEnterCollect()
    {
        try
        {
            return _collectGate.Wait(0);
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    private void ExitCollect()
    {
        try
        {
            _collectGate.Release();
        }
        catch (ObjectDisposedException)
        {
            // 与 Dispose 并发时信号量可能已释放，忽略即可。
        }
        catch (SemaphoreFullException)
        {
            // 重复释放说明状态已异常，不再放大影响。
        }
    }

    /// <summary>调用方必须持有 _collectGate；只刷新当前启用的指标。</summary>
    private SampleSnapshot CollectCoreUnderGate()
    {
        // 与 SetEnabledMetrics 用同一把锁读取：切换监控项时不会读到"新集合 + 旧差分基准"。
        HashSet<MetricKind> enabled;
        lock (_valueGate)
        {
            enabled = _enabledMetrics;
        }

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

        // GPU 每拍都查：节流会让 5 秒周期下的显卡读数滞后 15 秒，与"实时监控"的预期不符。
        if (enabled.Contains(MetricKind.Gpu))
        {
            IReadOnlyList<double?> usages = _gpuProbe.TryGetUtilizations();
            if (usages.Count > 0)
            {
                lock (_valueGate)
                {
                    _gpuUsages = usages;
                    // 记录曾给出有效值的卡；空拍（全 null）不新增，也不撤销既有记录。
                    for (int i = 0; i < usages.Count; i++)
                    {
                        if (usages[i].HasValue && _activeGpuIndices.Add(i))
                        {
                            _gpuActiveRevision++;
                        }
                    }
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

        if (enabled.Contains(MetricKind.Volume))
        {
            double volume = ReadVolume();
            lock (_valueGate)
            {
                _volume = volume;
            }
        }

        if (enabled.Contains(MetricKind.Brightness))
        {
            double? brightness = ReadBrightness();
            lock (_valueGate)
            {
                _brightness = brightness;
            }
        }

        if (enabled.Contains(MetricKind.Bluetooth) || enabled.Contains(MetricKind.Wifi))
        {
            // 一次原无线电快照同时服务于蓝牙与 Wi-Fi：两者状态来自同一个 Radio.GetRadiosAsync 结果。
            (bool? bluetoothOn, bool? wifiOn) = ReadRadios();
            lock (_valueGate)
            {
                if (enabled.Contains(MetricKind.Bluetooth))
                {
                    _bluetoothOn = bluetoothOn;
                }

                if (enabled.Contains(MetricKind.Wifi))
                {
                    _wifiOn = wifiOn;
                }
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

            // 列表由 NetworkAddressChanged 整表替换，这里读引用即可；为空时补建一次。
            IReadOnlyList<NetworkInterface> interfaces = _networkInterfaces;
            if (interfaces.Count == 0)
            {
                RefreshNetworkInterfaces();
                interfaces = _networkInterfaces;
            }

            foreach (NetworkInterface nic in interfaces)
            {
                try
                {
                    IPv4InterfaceStatistics stats = nic.GetIPv4Statistics();
                    rx += (ulong)stats.BytesReceived;
                    tx += (ulong)stats.BytesSent;
                }
                catch
                {
                    // 网卡可能在枚举之后被拔出：跳过单张卡，不影响其余网卡。
                }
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

    /// <summary>读取系统主音量（0~1）；无音频输出设备或读取失败时为 0。</summary>
    private static double ReadVolume()
    {
        try
        {
            if (AudioApi.WaveOutGetNumDevs() == 0)
            {
                return 0;
            }

            if (AudioApi.WaveOutGetVolume(0, out uint raw) != 0)
            {
                return 0;
            }

            // 低 16 位左声道、高 16 位右声道，各按 0xFFFF 线性映射到 0~1 后取平均。
            double left = (raw & 0xFFFF) / 65535.0;
            double right = ((raw >> 16) & 0xFFFF) / 65535.0;
            return Math.Clamp((left + right) / 2, 0, 1);
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>读取当前屏幕亮度（0~1）；WMI 无亮度实例（典型为台式机外接显示器）时为 null。</summary>
    private static double? ReadBrightness()
    {
        try
        {
            using ManagementObjectSearcher searcher = new(
                "root\\WMI", "SELECT CurrentBrightness FROM WmiMonitorBrightness");
            using ManagementObjectCollection results = searcher.Get();
            foreach (ManagementBaseObject item in results)
            {
                using (item)
                {
                    if (item["CurrentBrightness"] is { } raw)
                    {
                        double percent = Convert.ToDouble(raw, CultureInfo.InvariantCulture);
                        return Math.Clamp(percent / 100.0, 0, 1);
                    }
                }
            }
        }
        catch
        {
            // WMI 提供程序缺失（台式机通常没有 WmiMonitorBrightness）时返回 null，视为不具备亮度调节能力。
        }

        return null;
    }

    /// <summary>
    /// 读取蓝牙/Wi-Fi 无线电开关状态：null 表示该种类硬件不存在（不可用）。
    /// Radio 是 WinRT API；放到线程池执行避免在 UI 线程的同步上下文下同步等待造成死锁。
    /// </summary>
    private static (bool? BluetoothOn, bool? WifiOn) ReadRadios()
    {
        bool? bluetooth = null;
        bool? wifi = null;
        try
        {
            IReadOnlyList<Radio> radios = Task.Run(async () => await Radio.GetRadiosAsync())
                .GetAwaiter().GetResult();
            foreach (Radio radio in radios)
            {
                if (radio.Kind == RadioKind.Bluetooth)
                {
                    bluetooth = radio.State == RadioState.On;
                }
                else if (radio.Kind == RadioKind.WiFi)
                {
                    wifi = radio.State == RadioState.On;
                }
            }
        }
        catch
        {
            // 无线电服务未启动 / 进程架构与系统不匹配时按无硬件处理，界面隐藏对应列。
        }

        return (bluetooth, wifi);
    }

    // ==== 网卡列表 ====
    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        try
        {
            RefreshNetworkInterfaces();
        }
        catch
        {
            // 事件在系统线程触发，枚举失败时保留旧列表。
        }
    }

    /// <summary>重建参与统计的网卡列表：只保留已连接、非隧道、非虚拟适配器。</summary>
    private void RefreshNetworkInterfaces()
    {
        List<NetworkInterface> counted = [];
        foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (!IsCountedInterface(nic))
            {
                continue;
            }

            counted.Add(nic);
        }

        _networkInterfaces = counted;
    }

    /// <summary>
    /// 虚拟适配器会把宿主机流量再计一遍（Hyper-V vEthernet 最典型），已断开/隧道网卡只会引入噪声，
    /// 三者都排除后再做差分，避免网速虚高与回绕。
    /// </summary>
    private static bool IsCountedInterface(NetworkInterface nic)
    {
        try
        {
            if (nic.OperationalStatus != OperationalStatus.Up)
            {
                return false;
            }

            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
            {
                return false;
            }

            string description = nic.Description;
            foreach (string keyword in VirtualAdapterKeywords)
            {
                if (description.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return true;
        }
        catch
        {
            return false;
        }
    }
}
