using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace MonitorModule.Native;

// ==== 系统主音量（winmm） ====
// waveOutGetVolume 的 WAVE_MAPPER 传 0 即取默认输出设备的主音量；
// 返回值低 16 位为左声道、高 16 位为右声道，0x0000~0xFFFF 线性映射到 0~1。
internal static partial class AudioApi
{
    [LibraryImport("winmm.dll", EntryPoint = "waveOutGetNumDevs")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
    internal static partial uint WaveOutGetNumDevs();

    [LibraryImport("winmm.dll", EntryPoint = "waveOutGetVolume")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
    internal static partial uint WaveOutGetVolume(nint hwo, out uint pdwVolume);
}
