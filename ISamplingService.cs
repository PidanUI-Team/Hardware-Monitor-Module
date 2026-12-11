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

    /// <summary>读取最近一次电池状态；无电池时百分比为 null。</summary>
    (float? Percent, bool Charging) GetBattery();

    /// <summary>读取最近一次网速（字节/秒）。</summary>
    (double DownloadBytesPerSecond, double UploadBytesPerSecond) GetNetworkRate();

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
