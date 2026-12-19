using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace MonitorModule.Native;

// ==== GPU 利用率（PDH） ====
// 全部使用 LibraryImport 源生成，参数一律用裸指针：byte[] + [Out] 会让源生成器在调用后
// 把整块缓冲再拷一遍回托管数组（大于 85KB 还会落 LOH），指针传入则 native 直接写进
// 调用方钉住的那块内存，既不拷贝也不会因为数组语义产生数据错位。
internal static unsafe partial class PdhApi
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
    // 缓冲以 byte* 传入，由调用方用 fixed 钉住复用的数组，native 只写不读。
    [LibraryImport("pdh.dll", EntryPoint = "PdhGetFormattedCounterArrayW")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
    internal static partial int GetFormattedCounterArray(
        nint counter,
        uint format,
        ref uint bufferSize,
        out uint itemCount,
        byte* buffer);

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
