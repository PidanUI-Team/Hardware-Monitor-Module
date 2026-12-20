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
/// <summary>SamplingService 的亮度部分：WMI 亮度读取、能力探测与三态判定。</summary>
public sealed partial class SamplingService
{
    private double? _brightness;
    // 亮度 WMI 查询对象复用，避免每拍新建 searcher 与其元数据解析。
    private ManagementObjectSearcher? _brightnessSearcher;
    // searcher 不是线程安全的：采集线程、30 秒重探、宿主的 EnsureFeatureSupported 都可能走到这里。
    private readonly object _brightnessGate = new();
    // WMI 类/命名空间缺失属平台级缺失，确认后不再重探。
    private bool _brightnessUnsupported;
    public double? GetBrightness()
    {
        lock (_valueGate)
        {
            return _brightness;
        }
    }

    /// <summary>
    /// 探测亮度控制能力并顺便返回当前值：
    /// 读到值 = 可用；类可查询但没有实例 = 不可用（本机无亮度控制，显示器拓扑变化后可恢复）；
    /// WMI 类/命名空间不存在 = 不可用且永久标记（平台级缺失，重探也不会成功）；
    /// 其它异常（提供程序忙、对象失效）= 未知，丢掉缓存的 searcher 下一拍重建。
    /// </summary>
    private (double? Value, MetricAvailability Availability) ProbeBrightness()
    {
        if (_brightnessUnsupported)
        {
            return (null, MetricAvailability.Unavailable);
        }

        // searcher 会被采集线程、30 秒重探线程与宿主的 EnsureFeatureSupported 同时访问。
        lock (_brightnessGate)
        {
            try
            {
                // 复用同一个 searcher：WMI 的每拍查询仍要走一次，但省掉对象构造与元数据解析。
                _brightnessSearcher ??= new ManagementObjectSearcher(
                    "root\\WMI", "SELECT CurrentBrightness FROM WmiMonitorBrightness");
                using ManagementObjectCollection results = _brightnessSearcher.Get();
                foreach (ManagementBaseObject item in results)
                {
                    using (item)
                    {
                        if (item["CurrentBrightness"] is { } raw)
                        {
                            double percent = Convert.ToDouble(raw, CultureInfo.InvariantCulture);
                            return (Math.Clamp(percent / 100.0, 0, 1), MetricAvailability.Available);
                        }
                    }
                }

                // 类存在但没有实例：本机没有可调亮度的内置屏（典型为台式机或仅外接显示器）。
                return (null, MetricAvailability.Unavailable);
            }
            catch (ManagementException ex) when (IsMissingWmiProvider(ex))
            {
                // WMI 类或命名空间根本不存在：系统层面没有亮度提供程序，之后不再重探。
                _brightnessUnsupported = true;
                _brightnessSearcher?.Dispose();
                _brightnessSearcher = null;
                return (null, MetricAvailability.Unavailable);
            }
            catch (PlatformNotSupportedException)
            {
                // 运行环境不支持 System.Management（被裁剪等），同属能力缺失。
                _brightnessUnsupported = true;
                _brightnessSearcher?.Dispose();
                _brightnessSearcher = null;
                return (null, MetricAvailability.Unavailable);
            }
            catch
            {
                // 提供程序缺失或对象已失效：丢掉缓存的 searcher，下一拍重建，避免一直复用坏对象。
                _brightnessSearcher?.Dispose();
                _brightnessSearcher = null;
                return (null, MetricAvailability.Unknown);
            }
        }
    }

    /// <summary>WMI 类/命名空间/对象不存在：属于"本机没有这项能力"，而不是这一拍读失败。</summary>
    private static bool IsMissingWmiProvider(ManagementException ex)
        => ex.ErrorCode is ManagementStatus.InvalidClass
            or ManagementStatus.InvalidNamespace
            or ManagementStatus.NotFound;

    /// <summary>读取当前屏幕亮度（0~1）；无亮度实例或读取失败时为 null，界面显示"—"。</summary>
    private double? ReadBrightness()
    {
        (double? value, MetricAvailability availability) = ProbeBrightness();
        if (availability == MetricAvailability.Unavailable)
        {
            // 首次确认不可用时通知宿主隐藏亮度列；状态不变则不会重复触发。
            MarkUnsupported([MetricKind.Brightness]);
        }

        return value;
    }

    private void CollectBrightness(HashSet<MetricKind> enabled)
    {
        if (!enabled.Contains(MetricKind.Brightness) || !IsMetricAvailable(MetricKind.Brightness))
        {
            return;
        }

        double? value = ReadBrightness();
        lock (_valueGate)
        {
            _brightness = value;
        }
    }
}
