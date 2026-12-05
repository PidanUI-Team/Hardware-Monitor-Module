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
    private IReadOnlyList<string>? _gpuNames;

    public string CpuName => _cpuName ??= ReadCpuName();

    public IReadOnlyList<string> GpuNames => _gpuNames ??= ReadGpuNames();

    private static string ReadCpuName()
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(
                @"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            return key?.GetValue("ProcessorNameString") as string ?? "unknown";
        }
        catch
        {
            return "unknown";
        }
    }

    // 显存按注册表实际存储形态解析：常见为 REG_QWORD，部分驱动写成 8 字节小端
    // REG_BINARY（此前只认 REG_QWORD 会导致多卡机型按 0 参与排序、选错显卡），少数为 DWORD。
    private static long ReadVramBytes(RegistryKey key)
    {
        object? value = key.GetValue("HardwareInformation.qwMemorySize");
        return value switch
        {
            long qword => qword,
            int dword => dword,
            byte[] bytes when bytes.Length == 8 => BitConverter.ToInt64(bytes, 0),
            byte[] bytes when bytes.Length == 4 => BitConverter.ToInt32(bytes, 0),
            _ => 0,
        };
    }

    private static IReadOnlyList<string> ReadGpuNames()
    {
        try
        {
            const string path = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
            using RegistryKey? root = Registry.LocalMachine.OpenSubKey(path);
            if (root is null)
            {
                return [];
            }

            List<(string Name, long Vram)> adapters = [];
            foreach (string name in root.GetSubKeyNames())
            {
                using RegistryKey? key = root.OpenSubKey(name);
                if (key is null)
                {
                    continue;
                }

                if (key.GetValue("DriverDesc") is not string desc || string.IsNullOrWhiteSpace(desc))
                {
                    continue;
                }

                adapters.Add((desc, ReadVramBytes(key)));
            }

            // 显存最大的排最前，核显 + 独显机型独显优先；显存信息缺失（按 0 计）的
            // 保持注册表枚举顺序排在末尾。
            return adapters
                .OrderByDescending(item => item.Vram)
                .Select(item => item.Name)
                .ToList();
        }
        catch
        {
            return [];
        }
    }
}
