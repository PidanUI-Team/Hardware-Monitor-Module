using MonitorModule.Models;

namespace MonitorModule;

/// <summary>
/// 当前系统不具备某项监控能力（例如没有 Windows.Devices.Radios 契约、缺少 WinRT 激活入口、
/// 无线电服务未安装）。与"这一拍读失败"是两回事：读失败按 null 走"显示 —"，
/// 能力缺失只能由宿主降级——禁用对应监控列，而不是每拍重试一次注定失败的操作。
/// </summary>
public sealed class MonitoringNotSupportedException : PlatformNotSupportedException
{
    public MonitoringNotSupportedException(
        IReadOnlyList<MetricKind> metrics,
        string reason,
        Exception? innerException = null)
        : base(reason, innerException)
    {
        Metrics = metrics;
        Reason = reason;
    }

    /// <summary>受影响的指标；调用方据此禁用对应监控列。</summary>
    public IReadOnlyList<MetricKind> Metrics { get; }

    /// <summary>面向日志的原因描述（已包含 HRESULT）。</summary>
    public string Reason { get; }
}
