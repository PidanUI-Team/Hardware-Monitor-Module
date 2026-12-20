using System.Runtime.Versioning;

// 模块本身不再声明具体 Windows 版本下限：目标框架是 net10.0-windows，
// 实际能跑的系统由 .NET 10 运行时决定；具体能力（蓝牙/Wi-Fi 的 Radios 契约等）
// 改为运行时探测，缺失时抛 MonitoringNotSupportedException 由宿主降级。
[assembly: SupportedOSPlatform("windows")]
