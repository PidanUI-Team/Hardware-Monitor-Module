using System.Runtime.Versioning;
using Microsoft.Win32;
using MonitorModule.Native;

namespace MonitorModule;

/// <summary>
/// 硬件名称查询：CPU 从注册表读取，GPU 首选 DXGI 适配器枚举（与占用率数组同序），
/// 首次访问时读取并缓存。名称是静态信息，不随采样快照推送，需要时单独获取即可。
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
        // 首选 DXGI 适配器目录：顺序与占用率数组（GpuUsages）同源同序，名称可直接对应。
        if (DxgiApi.GetHardwareAdaptersCached() is { Count: > 0 } adapters)
        {
            return adapters.Select(item => item.Description).ToList();
        }

        // DXGI 不可用时回退注册表枚举；顺序可能与占用率数组不一致，仅保底可读。
        return ReadGpuNamesFromRegistry();
    }

    private static IReadOnlyList<string> ReadGpuNamesFromRegistry()
    {
        try
        {
            const string path = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
            using RegistryKey? root = Registry.LocalMachine.OpenSubKey(path);
            if (root is null)
            {
                return [];
            }

            List<string> names = [];
            foreach (string name in root.GetSubKeyNames())
            {
                // 设备实例键是纯数字（0000、0001…）；Properties / Configuration 等
                // 管理键直接跳过，其中部分键（如 Configuration）非管理员无权读取。
                if (!uint.TryParse(name, out _))
                {
                    continue;
                }

                // 逐键容错：单个键打开或读取失败（权限不足 / 被并发删除）只跳过该键，
                // 不能让整个枚举落入外层 catch 返回空集合。
                RegistryKey? key = null;
                try
                {
                    key = root.OpenSubKey(name);
                    if (key is not null
                        && key.GetValue("DriverDesc") is string desc
                        && !string.IsNullOrWhiteSpace(desc))
                    {
                        names.Add(desc);
                    }
                }
                catch
                {
                    // 忽略该键，继续枚举其余显卡。
                }
                finally
                {
                    key?.Dispose();
                }
            }

            return names;
        }
        catch
        {
            return [];
        }
    }
}
