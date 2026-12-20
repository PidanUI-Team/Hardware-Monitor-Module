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
/// <summary>SamplingService 的网络部分：网卡枚举、IPv4 字节差分与速率换算。</summary>
public sealed partial class SamplingService
{
    private double _networkDown;
    private double _networkUp;
    private (ulong Rx, ulong Tx, long TickMs)? _networkPrevious;
    // 网卡列表基本静态：只在地址变更时重建，避免每拍重新枚举适配器。
    private IReadOnlyList<NetworkInterface> _networkInterfaces = [];

    // 虚拟网卡会把宿主机流量重复计一遍，按描述关键字排除；真实拨号/VPN 流量由物理网卡承载。
    private static readonly string[] VirtualAdapterKeywords =
        ["virtual", "hyper-v", "vmware", "virtualbox", "tap-", "pseudo", "loopback", "wan miniport"];
    public (double DownloadBytesPerSecond, double UploadBytesPerSecond) GetNetworkRate()
    {
        lock (_valueGate)
        {
            return (_networkDown, _networkUp);
        }
    }

    private (double Down, double Up) ReadNetworkRate()
    {
        try
        {
            long nowTick = Environment.TickCount64;
            ulong rx = 0;
            ulong tx = 0;

            // 列表由 NetworkAddressChanged 整表替换，这里读引用即可；为空时补建一次。
            IReadOnlyList<NetworkInterface> interfaces = _networkInterfaces;
            if (interfaces.Count == 0)
            {
                RefreshNetworkInterfaces();
                interfaces = _networkInterfaces;
            }

            foreach (NetworkInterface nic in interfaces)
            {
                try
                {
                    IPv4InterfaceStatistics stats = nic.GetIPv4Statistics();
                    rx += (ulong)stats.BytesReceived;
                    tx += (ulong)stats.BytesSent;
                }
                catch
                {
                    // 网卡可能在枚举之后被拔出：跳过单张卡，不影响其余网卡。
                }
            }

            lock (_valueGate)
            {
                (ulong Rx, ulong Tx, long TickMs)? previous = _networkPrevious;
                _networkPrevious = (rx, tx, nowTick);
                if (previous is null)
                {
                    return (0, 0);
                }

                // 字节差分除以两次采样的实际耗时，换算为字节/秒；
                // 采样间隔 1~5 秒或 CollectOnce 与定时器混用时口径都成立。
                double elapsedSeconds = (nowTick - previous.Value.TickMs) / 1000.0;
                if (elapsedSeconds <= 0)
                {
                    return (0, 0);
                }

                // 计数器回绕或网卡重置时差值为负，按 0 处理（与 Python 版一致）。
                double down = (rx >= previous.Value.Rx ? rx - previous.Value.Rx : 0) / elapsedSeconds;
                double up = (tx >= previous.Value.Tx ? tx - previous.Value.Tx : 0) / elapsedSeconds;
                return (Math.Max(0, down), Math.Max(0, up));
            }
        }
        catch
        {
            return (0, 0);
        }
    }

    /// <summary>
    /// 按固定间隔重做硬件能力探测（电池、音量端点、亮度 WMI、无线电），界面据此隐藏列并置灰开关。
    /// 只在后台采样线程调用：WMI 与 WinRT 探测都不该出现在 UI 线程上。

    // ==== 网卡列表 ====
    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        try
        {
            RefreshNetworkInterfaces();
        }
        catch
        {
            // 事件在系统线程触发，枚举失败时保留旧列表。
        }
    }

    /// <summary>重建参与统计的网卡列表：只保留已连接、非隧道、非虚拟适配器。</summary>
    private void RefreshNetworkInterfaces()
    {
        List<NetworkInterface> counted = [];
        foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (!IsCountedInterface(nic))
            {
                continue;
            }

            counted.Add(nic);
        }

        _networkInterfaces = counted;
    }

    /// <summary>
    /// 虚拟适配器会把宿主机流量再计一遍（Hyper-V vEthernet 最典型），已断开/隧道网卡只会引入噪声，
    /// 三者都排除后再做差分，避免网速虚高与回绕。
    /// </summary>
    private static bool IsCountedInterface(NetworkInterface nic)
    {
        try
        {
            if (nic.OperationalStatus != OperationalStatus.Up)
            {
                return false;
            }

            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
            {
                return false;
            }

            string description = nic.Description;
            foreach (string keyword in VirtualAdapterKeywords)
            {
                if (description.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private void CollectNetwork(HashSet<MetricKind> enabled)
    {
        if (!enabled.Contains(MetricKind.Network))
        {
            return;
        }

        (double down, double up) = ReadNetworkRate();
        lock (_valueGate)
        {
            _networkDown = down;
            _networkUp = up;
        }
    }
}
