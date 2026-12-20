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
/// <summary>SamplingService 的无线电部分：蓝牙 / Wi-Fi 开关状态（手写 WinRT 激活）。</summary>
public sealed partial class SamplingService
{
    private bool? _bluetoothOn;
    private bool? _wifiOn;

    // 系统级能力缺失（没有 Radios 契约 / 缺 combase 入口）：一旦确认就不再重试，
    // 否则每拍都会抛一次注定失败的异常，白白占用采样线程。
    private bool _bluetoothUnsupported;
    private bool _wifiUnsupported;

    /// <summary>无线电读取超时：蓝牙/Wi-Fi 服务卡死时不能把整条采样循环拖住。</summary>
    private static readonly TimeSpan RadioReadTimeout = TimeSpan.FromSeconds(1);
    public bool? GetBluetoothOn()
    {
        lock (_valueGate)
        {
            return _bluetoothOn;
        }
    }

    public bool? GetWifiOn()
    {
        lock (_valueGate)
        {
            return _wifiOn;
        }
    }

    /// <summary>
    /// 读取蓝牙/Wi-Fi 无线电开关状态：null 表示该种类硬件不存在（不可用）。
    /// 走手写的 WinRT 激活（RadioInterop：激活工厂 + vtable 调用），带 1 秒超时——
    /// 无线电服务卡死时本拍直接放弃，不会把整条采样循环永久拖住；
    /// 超时路径在内部就释放了已拿到的对象，不会每拍泄漏一份 COM 引用。
    /// </summary>
    private (bool? BluetoothOn, bool? WifiOn) ReadRadios()
    {
        if (_bluetoothUnsupported && _wifiUnsupported)
        {
            return (null, null);
        }

        try
        {
            return RadioInterop.ReadStates(RadioReadTimeout);
        }
        catch (MonitoringNotSupportedException ex)
        {
            // 能力缺失不是"这一拍读失败"：标记为永久不可用并抛给界面，对应列会被禁用。
            MarkUnsupported(ex.Metrics);
            return (null, null);
        }
        catch
        {
            // 无线电服务未启动 / 权限不足 / 进程架构与系统不匹配时按"未知"处理，界面隐藏或显示“—”。
            return (null, null);
        }
    }

    private void CollectRadios(HashSet<MetricKind> enabled)
    {
        bool wantsBluetooth = enabled.Contains(MetricKind.Bluetooth) && IsMetricAvailable(MetricKind.Bluetooth);
        bool wantsWifi = enabled.Contains(MetricKind.Wifi) && IsMetricAvailable(MetricKind.Wifi);
        if (!wantsBluetooth && !wantsWifi)
        {
            return;
        }

        // 一次原无线电快照同时服务于蓝牙与 Wi-Fi：两者状态来自同一个 Radio.GetRadiosAsync 结果。
        (bool? bluetoothOn, bool? wifiOn) = ReadRadios();
        lock (_valueGate)
        {
            if (wantsBluetooth)
            {
                _bluetoothOn = bluetoothOn;
            }

            if (wantsWifi)
            {
                _wifiOn = wifiOn;
            }
        }
    }
}
