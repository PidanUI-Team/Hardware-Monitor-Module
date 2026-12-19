namespace MonitorModule.Models;

/// <summary>胶囊上可用的监控指标列；电池/亮度/蓝牙/Wi-Fi 由硬件能力决定是否可用。</summary>
public enum MetricKind
{
    Cpu,
    Memory,
    Gpu,
    Disk,
    Battery,
    Network,
    /// <summary>系统主音量（0~1）。</summary>
    Volume,
    /// <summary>屏幕亮度（0~1）；无亮度调节设备时不可用。</summary>
    Brightness,
    /// <summary>蓝牙无线电开关状态；无蓝牙硬件时不可用。</summary>
    Bluetooth,
    /// <summary>Wi‑Fi 无线电开关状态；无无线网卡时不可用。</summary>
    Wifi,
}
