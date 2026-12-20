using MonitorModule.Models;

namespace MonitorModule;

/// <summary>
/// 采样服务契约：事件推送供界面订阅，拉取接口供首帧与手动诊断使用。
/// 每个指标都有独立读取入口，界面不再必须依赖合并快照。
/// </summary>
public interface ISamplingService : IDisposable
{
    event EventHandler<SampleUpdatedEventArgs>? SampleUpdated;
    event EventHandler<MonitorFaultedEventArgs>? MonitorFaulted;

    /// <summary>
    /// 硬件能力探测结果发生变化时触发（插入/拔出蓝牙或无线网卡、默认音频端点出现或消失等），
    /// 可能来自后台线程，订阅方需自行切回界面线程；用于动态增删监控列与刷新设置开关。
    /// </summary>
    event EventHandler? AvailabilityChanged;

    /// <summary>采样周期，支持 1~5 秒内任意值，超出范围钳到 1 秒；不持久化。</summary>
    TimeSpan Interval { get; set; }

    /// <summary>当前参与监控的指标集合；不在集合内的指标不会被采集。</summary>
    IReadOnlySet<MetricKind> EnabledMetrics { get; }

    /// <summary>设置参与监控的指标；关闭的指标停止采集，其差分基准会被重置。</summary>
    void SetEnabledMetrics(IEnumerable<MetricKind> metrics);

    /// <summary>重启采样时钟，使所有指标从同一拍重新开始刷新。</summary>
    void ResetClock();

    /// <summary>读取最近一次缓存快照，不触发采集、不触发事件。</summary>
    SampleSnapshot GetSnapshot();

    /// <summary>立即同步采集一次启用的指标，更新缓存但不触发事件。</summary>
    SampleSnapshot CollectOnce();

    /// <summary>读取最近一次 CPU 占用率（0~1）。</summary>
    double GetCpuUsage();

    /// <summary>读取最近一次内存占用率（0~1）。</summary>
    double GetMemoryUsage();

    /// <summary>读取最近一次磁盘占用率（0~1）。</summary>
    double GetDiskUsage();

    /// <summary>读取最近一次各物理 GPU 的利用率；无数据时为空列表。</summary>
    IReadOnlyList<double?> GetGpuUsages();

    /// <summary>读取最近一次全部 GPU 中的最大利用率；无数据时为 null。</summary>
    double? GetMaxGpuUsage();

    /// <summary>
    /// 曾经采到有效占用率的 GPU 索引（按适配器目录索引，升序、单调累积）。
    /// DXGI 目录可能列出两块同名卡，其中只有一块在 PDH 里有引擎实例，另一块恒为 null；
    /// 该集合让界面只展示能正常采样的卡。用"曾有效"而非"当前有效"是因为单拍可能因空闲无实例，
    /// 累积口径避免下拉项逐拍闪现。空集合表示尚无有效采样（计数器未就绪），界面应回退展示全部。
    /// </summary>
    IReadOnlyList<int> ActiveGpuIndices { get; }

    /// <summary>有效 GPU 集合的修订号；新增有效索引时自增，供界面按需重建列表。</summary>
    int GpuActiveRevision { get; }

    /// <summary>读取最近一次电池状态；无电池时百分比为 null。</summary>
    (float? Percent, bool Charging) GetBattery();

    /// <summary>读取最近一次网速（字节/秒）。</summary>
    (double DownloadBytesPerSecond, double UploadBytesPerSecond) GetNetworkRate();

    /// <summary>
    /// 硬件是否支持该监控项：音量无音频输出端点、亮度无可用显示控制、蓝牙/Wi-Fi 无对应无线电时为 false，
    /// 界面据此隐藏该列并把设置开关置灰；其余指标恒为 true（电池由界面按 GetBattery 判定）。
    /// 探测在后台按间隔重做，尚未探测成功（Unknown）时按可用返回，不会因一次探测失败把功能永久藏起来。
    /// </summary>
    bool IsMetricAvailable(MetricKind kind);

    /// <summary>
    /// 主动检测某项监控能力：当前系统不具备时抛 <see cref="MonitoringNotSupportedException"/>，
    /// 由宿主决定如何降级（例如禁用对应监控列）。"读不到"不算能力缺失，不会抛。
    /// </summary>
    void EnsureFeatureSupported(MetricKind kind);

    /// <summary>查询某项监控能力是否受当前系统支持；不抛异常，适合界面直接绑定。</summary>
    bool IsFeatureSupported(MetricKind kind);

    /// <summary>
    /// 读取最近一次主音量（0~1）；无音频输出设备或读取失败时为 null，界面据此显示"—"。
    /// 静音时返回的仍是静音前的刻度，需结合 <see cref="GetMuted"/> 判断。
    /// </summary>
    double? GetVolume();

    /// <summary>读取最近一次静音态；尚未采到或读取失败时为 null。</summary>
    bool? GetMuted();

    /// <summary>读取最近一次屏幕亮度（0~1）；无亮度控制（典型为台式机外接显示器）时为 null。</summary>
    double? GetBrightness();

    /// <summary>读取最近一次蓝牙无线电开关状态；无蓝牙硬件时为 null。</summary>
    bool? GetBluetoothOn();

    /// <summary>读取最近一次 Wi‑Fi 无线电开关状态；无无线网卡时为 null。</summary>
    bool? GetWifiOn();

    /// <summary>是否已冻结。冻结期间不采集、不推送事件，缓存读数保持为最后一帧。</summary>
    bool IsFrozen { get; }

    /// <summary>
    /// 冻结采样：停止后台循环，但保留缓存与最后一次读数，<c>CollectOnce()</c> 也改为直接返回缓存。
    /// 典型用途是窗口收进托盘、或遇到无法恢复的错误后需要把界面定格。可重复调用。
    /// </summary>
    void Freeze();

    /// <summary>
    /// 解除冻结：只有冻结前正在运行的服务才会重新启动采样，从未启动过的实例不会被拉起来。
    /// 恢复时清空差分基准，第一拍不会出现把冻结时长算进去的尖峰。未冻结时无操作。
    /// </summary>
    void Resume();

    void Start();
    void Stop();
}
