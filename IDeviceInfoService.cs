namespace MonitorModule;

/// <summary>硬件名称查询契约：与采样解耦，按需单独获取。</summary>
public interface IDeviceInfoService
{
    /// <summary>CPU 型号名，注册表读取失败时回退为 "unknown"。</summary>
    string CpuName { get; }

    /// <summary>所有显卡的型号名，显存最大者排最前；注册表枚举失败时为空集合。</summary>
    IReadOnlyList<string> GpuNames { get; }
}
