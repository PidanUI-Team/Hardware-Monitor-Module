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
/// <summary>SamplingService 的音量部分：主音量标量与静音态。</summary>
public sealed partial class SamplingService
{
    private double? _volume;
    private bool? _muted;
    /// <summary>读取最近一次主音量（0~1）；无音频输出设备或读取失败时为 null。</summary>
    public double? GetVolume()
    {
        lock (_valueGate)
        {
            return _volume;
        }
    }

    /// <summary>读取最近一次静音态；尚未采到或读取失败时为 null。</summary>
    public bool? GetMuted()
    {
        lock (_valueGate)
        {
            return _muted;
        }
    }

    /// <summary>
    /// 读取系统主音量（0~1）与静音态；无音频输出设备或读取失败时两者都为 null。
    /// 静音读失败但音量读成功时，静音按 null 返回，界面按"未知静音"只显示刻度。
    /// </summary>
    private static (double? Volume, bool? Muted) ReadVolumeAndMute()
        => AudioEndpointApi.TryGetVolumeAndMute(out double volume, out bool muted)
            ? (volume, muted)
            : (null, null);

    private void CollectVolume(HashSet<MetricKind> enabled)
    {
        if (!enabled.Contains(MetricKind.Volume) || !IsMetricAvailable(MetricKind.Volume))
        {
            return;
        }

        // 读不到就给 null（界面显示"—"），不再把失败伪装成 0%。
        (double? volume, bool? muted) = ReadVolumeAndMute();
        lock (_valueGate)
        {
            _volume = volume;
            _muted = muted;
        }
    }
}
