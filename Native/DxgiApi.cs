using System.Runtime.InteropServices;

namespace MonitorModule.Native;

// ==== DXGI 适配器枚举 ====
// GPU 占用率（PDH 实例 luid）与 GPU 名称需要同一套适配器顺序；PDH 实例名中的
// luid_ 与 DXGI AdapterLuid 一一对应，因此用 DXGI 作为唯一的适配器目录来源。
// COM 通过 vtable 指针手动调用，不引入额外的互操作程序集。
internal static unsafe partial class DxgiApi
{
    public const uint AdapterFlagSoftware = 2;

    // 空指针防护用的返回码：句柄/虚表/函数指针无效时不解引用，直接报错。
    private const int EPointer = unchecked((int)0x80004003);

    [StructLayout(LayoutKind.Sequential)]
    internal struct Luid
    {
        public uint LowPart;
        public int HighPart;

        public readonly ulong Value => ((ulong)(uint)HighPart << 32) | LowPart;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct AdapterDesc1
    {
        public const int DescriptionLength = 128;

        public fixed char Description[DescriptionLength];
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public Luid AdapterLuid;
        public uint Flags;
    }

    // IDXGIFactory1 的接口 ID。
    private static readonly Guid Factory1Iid = new("770aae78-f26f-4dba-a829-253c83d1b387");

    // riid 与 ppFactory 都用裸指针显式传递：之前 in/ref Guid 在部分运行时版本下
    // 会被按值编组，导致 native 侧读到垃圾 GUID 而返回 E_NOINTERFACE；指针语义
    // 完全由调用方掌控，不存在编组歧义。返回 int 等效 PreserveSig。
    [LibraryImport("dxgi.dll", EntryPoint = "CreateDXGIFactory1")]
    private static partial int CreateDXGIFactory1(Guid* riid, nint* ppFactory);

    internal static int CreateFactory1(out nint factory)
    {
        // 局部变量的地址在 P/Invoke 过程中稳定，无需 fixed。
        Guid iid = Factory1Iid;
        nint pFactory = nint.Zero;
        int hr = CreateDXGIFactory1(&iid, &pFactory);
        factory = pFactory;
        return hr;
    }

    internal static int EnumAdapters1(nint factory, uint index, out nint adapter)
    {
        adapter = nint.Zero;
        if (factory == nint.Zero)
        {
            return EPointer;
        }

        nint vtbl = *(nint*)factory;
        if (vtbl == nint.Zero)
        {
            return EPointer;
        }

        var fn = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)(*(nint**)(vtbl + 12 * sizeof(nint*)));
        if (fn == null)
        {
            return EPointer;
        }

        fixed (nint* pAdapter = &adapter)
        {
            return fn(factory, index, pAdapter);
        }
    }

    internal static int GetDesc1(nint adapter, out AdapterDesc1 desc)
    {
        desc = default;
        if (adapter == nint.Zero)
        {
            return EPointer;
        }

        nint vtbl = *(nint*)adapter;
        if (vtbl == nint.Zero)
        {
            return EPointer;
        }

        var fn = (delegate* unmanaged[Stdcall]<nint, AdapterDesc1*, int>)(*(nint**)(vtbl + 10 * sizeof(nint*)));
        if (fn == null)
        {
            return EPointer;
        }

        fixed (AdapterDesc1* pDesc = &desc)
        {
            return fn(adapter, pDesc);
        }
    }

    /// <summary>读取适配器描述字符串；Description 是 fixed buffer，需要在引用上取指针。
    /// 终止符只在 128 字符内查找，native 数据异常时也绝不越界读。</summary>
    internal static string ReadDescription(ref AdapterDesc1 desc)
    {
        fixed (char* p = desc.Description)
        {
            int length = 0;
            while (length < AdapterDesc1.DescriptionLength && p[length] != '\0')
            {
                length++;
            }

            return new string(p, 0, length);
        }
    }

    internal static void Release(nint comObject)
    {
        // 释放路径是防御重点：零句柄/损坏句柄直接忽略，绝不解引用。
        if (comObject == nint.Zero)
        {
            return;
        }

        nint vtbl = *(nint*)comObject;
        if (vtbl == nint.Zero)
        {
            return;
        }

        var fn = (delegate* unmanaged[Stdcall]<nint, uint>)(*(nint**)(vtbl + 2 * sizeof(nint*)));
        if (fn == null)
        {
            return;
        }

        _ = fn(comObject);
    }

    // 适配器目录基本静态（热插拔 eGPU 极罕见），首次枚举后缓存，供 PDH 解析与名称查询共用。
    private static IReadOnlyList<(ulong Luid, string Description)>? _cachedAdapters;
    private static readonly Lock _catalogGate = new();

    internal static IReadOnlyList<(ulong Luid, string Description)> GetHardwareAdaptersCached()
    {
        lock (_catalogGate)
        {
            _cachedAdapters ??= TryGetHardwareAdapters(out List<(ulong Luid, string Description)> adapters)
                    ? adapters
                    : [];

            return _cachedAdapters;
        }
    }

    /// <summary>
    /// 枚举全部硬件适配器（排除软件渲染器），按 DXGI 适配器索引排列。
    /// 这个顺序与 PDH GPU Engine 实例 phys_N 索引一致。
    /// </summary>
    internal static bool TryGetHardwareAdapters(out List<(ulong Luid, string Description)> adapters)
    {
        adapters = [];
        try
        {
            if (CreateFactory1(out nint factory) != 0 || factory == nint.Zero)
            {
                return false;
            }

            try
            {
                for (uint index = 0; ; index++)
                {
                    if (EnumAdapters1(factory, index, out nint adapter) != 0)
                    {
                        break;
                    }

                    try
                    {
                        if (GetDesc1(adapter, out AdapterDesc1 desc) != 0)
                        {
                            continue;
                        }

                        if ((desc.Flags & AdapterFlagSoftware) != 0)
                        {
                            continue;
                        }

                        string name = ReadDescription(ref desc).Trim();
                        adapters.Add((desc.AdapterLuid.Value, string.IsNullOrWhiteSpace(name) ? $"GPU {index}" : name));
                    }
                    finally
                    {
                        Release(adapter);
                    }
                }

                return adapters.Count > 0;
            }
            finally
            {
                Release(factory);
            }
        }
        catch
        {
            adapters = [];
            return false;
        }
    }
}
