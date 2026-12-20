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
/// <summary>SamplingService 的能力可用性部分：三态探测、缺失异常与 30 秒重探。</summary>
public sealed partial class SamplingService
{
    // 能力探测不在构造期做：构造发生在 App 启动的 UI 线程上，WMI/WinRT 探测会拖慢启动。
    // 改由后台采样线程按固定间隔重做，Unknown 按"可用"处理，探测失败也不会把功能永久藏起来。
    private MetricAvailability _batteryAvailability = MetricAvailability.Unknown;
    private MetricAvailability _volumeAvailability = MetricAvailability.Unknown;
    private MetricAvailability _brightnessAvailability = MetricAvailability.Unknown;
    private MetricAvailability _bluetoothAvailability = MetricAvailability.Unknown;
    private MetricAvailability _wifiAvailability = MetricAvailability.Unknown;

    /// <summary>能力探测节流间隔：热插拔后最迟这么久自动出现/隐藏对应列。</summary>
    private static readonly TimeSpan AvailabilityProbeInterval = TimeSpan.FromSeconds(30);

    private long _lastAvailabilityProbeTicks;

    /// <summary>硬件能力探测结果；Unknown 表示尚未探测成功，界面上按可用处理。</summary>
    private enum MetricAvailability
    {
        Unknown,
        Available,
        Unavailable,
    }
    public bool IsMetricAvailable(MetricKind kind)
    {
        lock (_valueGate)
        {
            return kind switch
            {
                // Unknown 视作可用：探测失败时宁可让用户手动打开看到“—”，也不把功能永久藏起来。
                MetricKind.Battery => _batteryAvailability != MetricAvailability.Unavailable,
                MetricKind.Volume => _volumeAvailability != MetricAvailability.Unavailable,
                MetricKind.Brightness => _brightnessAvailability != MetricAvailability.Unavailable,
                MetricKind.Bluetooth => _bluetoothAvailability != MetricAvailability.Unavailable,
                MetricKind.Wifi => _wifiAvailability != MetricAvailability.Unavailable,
                _ => true,
            };
        }
    }

    /// <summary>
    /// 主动检测某项监控能力：当前系统不具备时抛 <see cref="MonitoringNotSupportedException"/>，
    /// 由宿主决定如何降级（例如禁用对应监控列）。
    /// 注意"读不到"不算能力缺失——硬件不存在、服务暂时卡死只返回 null/“—”，不会抛。
    /// </summary>
    public void EnsureFeatureSupported(MetricKind kind)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        switch (kind)
        {
            case MetricKind.Battery:
                EnsureBatterySupported();
                break;

            case MetricKind.Brightness:
                EnsureBrightnessSupported();
                break;

            case MetricKind.Bluetooth:
            case MetricKind.Wifi:
                if (_bluetoothUnsupported || _wifiUnsupported)
                {
                    throw new MonitoringNotSupportedException([kind], "当前系统不支持无线电状态查询（此前已确认）。");
                }

                // 平台级缺失会在激活阶段抛异常，原样上抛；单纯读取失败返回 null，不抛。
                try
                {
                    _ = RadioInterop.ReadStates(RadioReadTimeout);
                }
                catch (MonitoringNotSupportedException ex)
                {
                    // 顺手记进永久不可用，避免调用方下一次探测又白跑一趟。
                    MarkUnsupported(ex.Metrics);
                    throw;
                }

                break;

            default:
                break;
        }
    }

    /// <summary>
    /// 探测本机是否存在系统电池：台式机等无电池机器属能力缺失，抛给宿主禁用电池列。
    /// 只有 GetSystemPowerStatus 本身失败（这一拍读不到）才不下结论。
    /// </summary>
    private void EnsureBatterySupported()
    {
        // 电池不设永久缺失标记：笔记本可拆卸电池热插入后应当立刻恢复，探测本身只是一次
        // GetSystemPowerStatus 调用，重试成本可以忽略。
        if (ProbeBattery() != MetricAvailability.Unavailable)
        {
            return;
        }

        MarkUnsupported([MetricKind.Battery]);
        throw new MonitoringNotSupportedException([MetricKind.Battery], "本机没有系统电池（台式机）。");
    }

    /// <summary>
    /// 探测系统亮度控制能力：WMI 类/命名空间缺失，或当前没有任何亮度实例（典型为台式机、
    /// 仅外接显示器）都属能力缺失，抛给宿主隐藏亮度列；这一拍查询失败（Unknown）不算。
    /// </summary>
    private void EnsureBrightnessSupported()
    {
        if (_brightnessUnsupported)
        {
            throw new MonitoringNotSupportedException(
                [MetricKind.Brightness],
                @"当前系统缺少 WMI 亮度控制提供程序（root\WMI:WmiMonitorBrightness）。");
        }

        (_, MetricAvailability availability) = ProbeBrightness();
        if (availability != MetricAvailability.Unavailable)
        {
            return;
        }

        MarkUnsupported([MetricKind.Brightness]);
        throw new MonitoringNotSupportedException(
            [MetricKind.Brightness],
            "本机没有可调节的系统亮度（典型为台式机或仅外接显示器）。");
    }

    /// <summary>查询某项监控能力是否受当前系统支持；不抛异常，供界面直接绑定。</summary>
    public bool IsFeatureSupported(MetricKind kind)
    {
        try
        {
            EnsureFeatureSupported(kind);
            return true;
        }
        catch (MonitoringNotSupportedException)
        {
            return false;
        }
    }


    private void RefreshAvailabilityIfDue()
    {
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastAvailabilityProbeTicks)
            < (long)AvailabilityProbeInterval.TotalMilliseconds)
        {
            return;
        }

        Interlocked.Exchange(ref _lastAvailabilityProbeTicks, now);

        // 探测本身不持锁：WMI/无线电可能耗时，不能挡住界面读缓存值。
        MetricAvailability battery = ProbeBattery();
        MetricAvailability volume = AudioEndpointApi.HasRenderEndpoint
            ? MetricAvailability.Available
            : MetricAvailability.Unavailable;
        MetricAvailability brightness = ProbeBrightness().Availability;
        (bool? bluetoothOn, bool? wifiOn) = ReadRadios();
        MetricAvailability bluetooth = bluetoothOn.HasValue
            ? MetricAvailability.Available
            : MetricAvailability.Unavailable;
        MetricAvailability wifi = wifiOn.HasValue
            ? MetricAvailability.Available
            : MetricAvailability.Unavailable;

        bool changed = false;
        lock (_valueGate)
        {
            changed |= SetAvailability(ref _batteryAvailability, battery);
            changed |= SetAvailability(ref _volumeAvailability, volume);
            changed |= SetAvailability(ref _brightnessAvailability, brightness);
            changed |= SetAvailability(ref _bluetoothAvailability, bluetooth);
            changed |= SetAvailability(ref _wifiAvailability, wifi);
        }

        if (changed)
        {
            // 可能在后台线程触发，订阅方需自行切回界面线程。
            AvailabilityChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private static bool SetAvailability(ref MetricAvailability field, MetricAvailability value)
    {
        if (field == value)
        {
            return false;
        }

        field = value;
        return true;
    }

    /// <summary>
    /// 记录"本机不具备该能力"：置为不可用并通知订阅方（界面据此禁用/移除监控列）。
    /// 只影响被点名的指标，其它指标的可用性不动。
    /// </summary>
    private void MarkUnsupported(IReadOnlyList<MetricKind> metrics)
    {
        bool changed = false;
        lock (_valueGate)
        {
            foreach (MetricKind metric in metrics)
            {
                switch (metric)
                {
                    case MetricKind.Battery:
                        // 不置永久标记：可拆卸电池插回后要能恢复（见 ProbeBattery）。
                        changed |= SetAvailability(ref _batteryAvailability, MetricAvailability.Unavailable);
                        break;

                    case MetricKind.Brightness:
                        // 永久标记由 ProbeBrightness 在平台级缺失时设置，这里只改可用性。
                        changed |= SetAvailability(ref _brightnessAvailability, MetricAvailability.Unavailable);
                        break;

                    case MetricKind.Bluetooth:
                        _bluetoothUnsupported = true;
                        changed |= SetAvailability(ref _bluetoothAvailability, MetricAvailability.Unavailable);
                        break;

                    case MetricKind.Wifi:
                        _wifiUnsupported = true;
                        changed |= SetAvailability(ref _wifiAvailability, MetricAvailability.Unavailable);
                        break;

                    default:
                        break;
                }
            }
        }

        if (changed)
        {
            // 可能在后台线程触发，订阅方需自行切回界面线程。
            AvailabilityChanged?.Invoke(this, EventArgs.Empty);
        }
    }

}
