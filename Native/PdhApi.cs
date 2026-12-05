using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace MonitorModule.Native;

// ==== GPU 利用率（PDH） ====
// 全部使用 LibraryImport 源生成：byte[] 是 blittable，生成器直接钉住数组传指针，
// 零运行时编组；变长缓冲由调用方两段式分配，与源生成不冲突。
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

    // 两段式变长缓冲：先传 null 探测所需长度，再传实缓冲取数据。
    // byte[] 是 blittable，源生成器钉住数组直传指针；传 null 时即传 NULL，
    // 不经过任何运行时反射封送。native 只写不读，显式 [Out] 固化数据方向。
    [LibraryImport("pdh.dll", EntryPoint = "PdhGetFormattedCounterArrayW")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
    internal static partial int GetFormattedCounterArray(
        nint counter,
        uint format,
        ref uint bufferSize,
        out uint itemCount,
        [Out] byte[]? buffer);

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
