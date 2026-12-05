using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace MonitorModule.Native;

// ==== GPU 利用率（PDH） ====
// 常规调用用 LibraryImport；只有取格式化数组的函数保留 DllImport：
// 它是两段式变长缓冲，源生成器不支持 SizeParamIndex 与运行时长度数组。
internal static partial class PdhApi
{
    [LibraryImport("pdh.dll", EntryPoint = "PdhOpenQueryW", StringMarshalling = StringMarshalling.Utf16)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
    internal static partial int OpenQuery(string? dataSource, uint userData, out nint query);

    [LibraryImport("pdh.dll", EntryPoint = "PdhAddEnglishCounterW", StringMarshalling = StringMarshalling.Utf16)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
    internal static partial int AddEnglishCounter(nint query, string path, uint userData, out nint counter);

    [LibraryImport("pdh.dll", EntryPoint = "PdhCloseQuery")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
    internal static partial int CloseQuery(nint query);

    [LibraryImport("pdh.dll", EntryPoint = "PdhCollectQueryData")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
    internal static partial int CollectQueryData(nint query);

    // ==== 为什么这里保留 DllImport ====
    // SYSLIB1054 建议改用 LibraryImport，但源生成器不支持用 SizeParamIndex 指向的
    // 运行时变长缓冲；这个函数必须靠两段式调用分配 byte[]，所以无法迁移。
#pragma warning disable SYSLIB1054
    [DllImport("pdh.dll", EntryPoint = "PdhGetFormattedCounterArrayW", CharSet = CharSet.Unicode)]
    internal static extern int GetFormattedCounterArray(
        nint counter,
        uint format,
        ref uint bufferSize,
        out uint itemCount,
        [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] byte[]? buffer);
#pragma warning restore SYSLIB1054

    // CStatus 在数据联合之前，8 字节对齐使联合从偏移 8 开始，整体 16 字节。
    [StructLayout(LayoutKind.Explicit, Size = 16)]
    internal struct PdhFmtCounterValue
    {
        [FieldOffset(0)] public uint CStatus;
        [FieldOffset(8)] public double DoubleValue;
        [FieldOffset(8)] public int LongValue;
        [FieldOffset(8)] public long LargeValue;
    }

    // 官方 PDH_FMT_COUNTERVALUE_ITEM_W：指针 + 内嵌 PDH_FMT_COUNTERVALUE，x64 共 24 字节。
    [StructLayout(LayoutKind.Sequential)]
    internal struct PdhFmtCounterValueItem
    {
        public IntPtr Name;
        public PdhFmtCounterValue Value;
    }
}
