namespace MonitorModule.Models;

/// <summary>胶囊上常驻的指标列；电池列由硬件能力决定是否显示。</summary>
public enum MetricKind
{
    Cpu,
    Memory,
    Gpu,
    Disk,
    Battery,
    Network,
}
