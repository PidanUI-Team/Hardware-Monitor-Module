using System.Runtime.Versioning;
using Microsoft.Win32;

namespace MonitorModule;

/// <summary>
/// 硬件名称查询：从注册表读取 CPU / GPU 型号名，首次访问时读取并缓存。
/// 名称是静态信息，不随采样快照推送，需要时单独获取即可。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DeviceInfoService : IDeviceInfoService
{
    private string? _cpuName;
    private string? _gpuName;

    public string CpuName => _cpuName ??= ReadCpuName();

    public string GpuName => _gpuName ??= ReadGpuName();

    private static string ReadCpuName()
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(
                @"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            return key?.GetValue("ProcessorNameString") as string ?? "CPU";
        }
        catch
        {
            return "CPU";
        }
    }

    private static string ReadGpuName()
    {
        try
        {
            const string path = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
            using RegistryKey? root = Registry.LocalMachine.OpenSubKey(path);
            if (root is null)
            {
                return "GPU";
            }

            string? best = null;
            long bestMemory = -1;
            foreach (string name in root.GetSubKeyNames())
            {
                using RegistryKey? key = root.OpenSubKey(name);
                if (key is null)
                {
                    continue;
                }

                string? desc = key.GetValue("DriverDesc") as string;
                if (string.IsNullOrWhiteSpace(desc))
                {
                    continue;
                }

                long memory = key.GetValue("HardwareInformation.qwMemorySize") is long value ? value : 0;
                if (memory >= bestMemory)
                {
                    bestMemory = memory;
                    best = desc;
                }
            }

            return best ?? "GPU";
        }
        catch
        {
            return "GPU";
        }
    }
}
