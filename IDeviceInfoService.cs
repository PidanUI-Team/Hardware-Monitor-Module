namespace MonitorModule;

/// <summary>硬件名称查询契约：与采样解耦，按需单独获取。</summary>
public interface IDeviceInfoService
{
    /// <summary>CPU 型号名，注册表读取失败时回退为 "CPU"。</summary>
    string CpuName { get; }

    /// <summary>显存最大的 GPU 型号名，注册表读取失败时回退为 "GPU"。</summary>
    string GpuName { get; }
}
