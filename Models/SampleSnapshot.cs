namespace MonitorModule.Models;

/// <summary>一次采样的不可变快照，事件推送与主动拉取共用同一类型。</summary>
public sealed record SampleSnapshot(
    DateTimeOffset At,
    double CpuUsage,
    double MemoryUsage,
    double DiskUsage,
    /// <summary>每个物理适配器的 GPU 利用率（按 PDH 实例的 phys 索引排列）；该拍无数据的卡为 null，计数器不可用时为空列表。</summary>
    IReadOnlyList<double?> GpuUsages,
    float? BatteryPercent,
    bool IsCharging,
    double NetworkDownloadBytesPerSecond,
    double NetworkUploadBytesPerSecond,
    TimeSpan Uptime)
{
    /// <summary>全部物理适配器中可用的最大利用率，等价于旧单值口径；无任何可用数据时为 null。</summary>
    public double? MaxGpuUsage
    {
        get
        {
            if (GpuUsages.Count == 0)
            {
                return null;
            }

            // 有卡但该拍全部无数据（驱动重置 / 计数器空窗）时要保持 null，不能退化成 0。
            double? max = null;
            foreach (double? value in GpuUsages)
            {
                if (value is double v && (max is null || v > max))
                {
                    max = v;
                }
            }

            return max;
        }
    }
}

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
