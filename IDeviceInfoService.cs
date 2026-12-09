namespace MonitorModule;

/// <summary>硬件名称查询契约：与采样解耦，按需单独获取。</summary>
public interface IDeviceInfoService
{
    /// <summary>CPU 型号名，注册表读取失败时回退为 "unknown"。</summary>
    string CpuName { get; }

    /// <summary>
    /// 所有显卡的型号名。优先来自 DXGI 硬件适配器枚举，索引与 <c>GpuUsages</c> 一一对应；
    /// DXGI 不可用时回退注册表按顺序枚举（此时顺序不保证与占用率数组对齐）。全部失败时为空集合。
    /// </summary>
    IReadOnlyList<string> GpuNames { get; }
}
