namespace MonitorModule.Models;

/// <summary>一次采样的不可变快照，事件推送与主动拉取共用同一类型。</summary>
public sealed record SampleSnapshot(
    DateTimeOffset At,
    double CpuUsage,
    double MemoryUsage,
    double DiskUsage,
    double? GpuUsage,
    float? BatteryPercent,
    bool IsCharging,
    double NetworkDownloadBytesPerSecond,
    double NetworkUploadBytesPerSecond,
    TimeSpan Uptime,
    string CpuName,
    string GpuName);

/// <summary>采样更新事件参数。</summary>
public sealed class SampleUpdatedEventArgs(SampleSnapshot snapshot) : EventArgs
{
    public SampleSnapshot Snapshot { get; } = snapshot;
}

/// <summary>非致命采样异常参数，供界面记录而不弹窗。</summary>
public sealed class MonitorFaultedEventArgs(string source, Exception exception) : EventArgs
{
    public string Source { get; } = source;
    public Exception Exception { get; } = exception;
}
