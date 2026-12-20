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
/// <summary>SamplingService 的电池部分：百分比、充电状态与无电池能力判定。</summary>
public sealed partial class SamplingService
{
    private float? _batteryPercent;
    private bool _isCharging;

    public (float? Percent, bool Charging) GetBattery()
    {
        lock (_valueGate)
        {
            return (_batteryPercent, _isCharging);
        }
    }
    private (float? Percent, bool Charging) ReadBattery()
    {
        if (SystemApi.GetSystemPowerStatus(out SystemApi.SystemPowerStatus status) == 0)
        {
            return (null, false);
        }

        // BatteryFlag 128（NoSystemBattery）是"本机没有电池"，属能力缺失：标记一次并通知宿主，
        // 电池列随之隐藏、设置开关置灰；之后不再当"这一拍读不到"处理。
        if (status.BatteryFlag == 128)
        {
            if (_batteryAvailability != MetricAvailability.Unavailable)
            {
                MarkUnsupported([MetricKind.Battery]);
            }

            return (null, false);
        }

        // BatteryLifePercent 255 只是"百分比暂时未知"，下一拍可能就有值，不能据此判能力缺失。
        if (status.BatteryLifePercent == 255)
        {
            return (null, false);
        }

        return (Math.Clamp(status.BatteryLifePercent, 0f, 100f), status.ACLineStatus == 1);
    }

    /// <summary>
    /// 探测电池能力：无系统电池（BatteryFlag = 128）为能力缺失；GetSystemPowerStatus 本身失败
    /// 只算"这一拍读不到"（Unknown），不下结论。
    /// </summary>
    private static MetricAvailability ProbeBattery()
    {
        if (SystemApi.GetSystemPowerStatus(out SystemApi.SystemPowerStatus status) == 0)
        {
            return MetricAvailability.Unknown;
        }

        // BatteryFlag 128 = NoSystemBattery；255 = 状态未知，不能据此判能力缺失。
        return status.BatteryFlag == 128
            ? MetricAvailability.Unavailable
            : MetricAvailability.Available;
    }

    private void CollectBattery(HashSet<MetricKind> enabled)
    {
        // 电池不走「已启用且可用」门控：GetSystemPowerStatus 是微秒级调用，每拍读才能让
        // 可拆卸电池插回后立刻恢复（否则要等 30 秒能力重探）。
        if (!enabled.Contains(MetricKind.Battery))
        {
            return;
        }

        (float? percent, bool charging) = ReadBattery();
        lock (_valueGate)
        {
            _batteryPercent = percent;
            _isCharging = charging;
        }
    }
}
