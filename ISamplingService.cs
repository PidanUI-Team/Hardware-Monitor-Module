using MonitorModule.Models;

namespace MonitorModule;

/// <summary>
/// 采样服务契约：事件推送供界面订阅，拉取接口供首帧与手动诊断使用。
/// 三种入口共用同一个 CollectCore，避免 PDH 与网速差分状态被重复推进。
/// </summary>
public interface ISamplingService : IDisposable
{
    event EventHandler<SampleUpdatedEventArgs>? SampleUpdated;
    event EventHandler<MonitorFaultedEventArgs>? MonitorFaulted;

    /// <summary>采样周期，支持 1~5 秒内任意值，超出范围钳到 1 秒；不持久化。</summary>
    TimeSpan Interval { get; set; }

    /// <summary>读取最近一次缓存，不触发采集、不触发事件。</summary>
    SampleSnapshot GetSnapshot();

    /// <summary>立即同步采集一次，更新缓存但不触发事件。</summary>
    SampleSnapshot CollectOnce();

    void Start();
    void Stop();
}
