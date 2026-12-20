using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace MonitorModule.Native;

// ==== 系统主音量（CoreAudio） ====
// Win10/11 的主音量由 audio engine 施加在默认输出端点上，legacy waveOut 的"波形"音量
// 常恒返回满刻度（0xFFFFFFFF，同时也是"不支持"的返回值），因此改读 IAudioEndpointVolume
// 的 GetMasterVolumeLevelScalar（0~1）。
//
// 这里刻意不用 ComImport + 内置 COM 互操作：内置互操作会为 ref Guid、out object 等参数
// 生成运行期编组桩，在部分运行时/裁剪配置下会按值传递或把 IUnknown 拆成 IDispatch，
// 结果是 E_NOINTERFACE 或读到垃圾值（DxgiApi 也踩过同样的坑）。全部改走裸指针调用后，
// 参数怎么传、返回什么，完全由这里决定，不存在编组歧义。
[SupportedOSPlatform("windows")]
internal static unsafe partial class AudioEndpointApi
{
    private const int ClsCtxAll = 23;

    // IUnknown 三个槽位 + 各接口自身方法：槽位号与原生 vtable 顺序严格一一对应。
    private const int SlotRelease = 2;
    private const int SlotActivate = 3;                       // IMMDevice（IUnknown 之后第 1 个方法）
    private const int SlotGetDefaultAudioEndpoint = 4;        // IMMDeviceEnumerator（EnumAudioEndpoints 占 3）
    // IAudioEndpointVolume：3 Register、4 Unregister、5 GetChannelCount、6 SetMasterVolumeLevel、
    // 7 SetMasterVolumeLevelScalar、8 GetMasterVolumeLevel、9 GetMasterVolumeLevelScalar、
    // 10 SetChannelVolumeLevel、11 SetChannelVolumeLevelScalar、12 GetChannelVolumeLevel、
    // 13 GetChannelVolumeLevelScalar、14 SetMute、15 GetMute。
    private const int SlotGetMasterVolumeLevelScalar = 9;
    private const int SlotGetMute = 15;


    /// <summary>端点缓存有效期：切换默认输出设备（插拔耳机）后最多滞后这么久才换到新端点。</summary>
    private static readonly TimeSpan EndpointTtl = TimeSpan.FromSeconds(5);

    /// <summary>解析失败后的退避时长：无音频设备的机器不会每拍都去激活一次 COM。</summary>
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    private static readonly Guid ClsidEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IidEnumerator = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    private static readonly Guid IidEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");

    private static readonly Lock Gate = new();

    [ThreadStatic]
    private static bool _comInitialized;

    private static nint _enumerator;
    private static nint _volume;
    private static long _resolvedAtTicks;
    private static long _retryAfterTicks;

    // riid 与 ppv 都用裸指针：指针语义不会被运行时按值编组，杜绝 GUID 传错导致 E_NOINTERFACE。
    [LibraryImport("ole32.dll", EntryPoint = "CoCreateInstance")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
    private static partial int CoCreateInstance(Guid* clsid, nint outer, uint clsCtx, Guid* riid, nint* instance);

    [LibraryImport("ole32.dll", EntryPoint = "CoInitializeEx")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
    private static partial int CoInitializeEx(nint reserved, uint coInit);

    /// <summary>是否存在可用的默认扬声器端点；无音频设备的机器返回 false。</summary>
    internal static bool HasRenderEndpoint => TryGetEndpointVolume(out _);

    /// <summary>
    /// 读取主音量（0~1）与静音态；无输出设备或读取失败时返回 false。
    /// 静音时音量的标量值仍是"静音前"的刻度（如 0.45），调用方必须结合 muted 决定怎么显示。
    /// </summary>
    internal static bool TryGetVolumeAndMute(out double volume, out bool muted)
    {
        volume = 0;
        muted = false;
        if (!TryGetEndpointVolume(out nint endpoint) || endpoint == nint.Zero)
        {
            return false;
        }

        nint vtbl = *(nint*)endpoint;
        if (vtbl == nint.Zero)
        {
            return false;
        }

        var getLevel = (delegate* unmanaged[Stdcall]<nint, float*, int>)(*(nint**)(vtbl + SlotGetMasterVolumeLevelScalar * sizeof(nint)));
        var getMute = (delegate* unmanaged[Stdcall]<nint, int*, int>)(*(nint**)(vtbl + SlotGetMute * sizeof(nint)));
        if (getLevel == null || getMute == null)
        {
            return false;
        }

        float level = 0;
        if (getLevel(endpoint, &level) != 0)
        {
            return false;
        }

        // 原生返回值理论上已钳在 0~1，这里再钳一次，防止异常驱动给出 NaN/越界值污染界面。
        if (float.IsNaN(level))
        {
            return false;
        }

        volume = Math.Clamp(level, 0f, 1f);

        // GetMute 的 BOOL 是 4 字节 int（Win32 BOOL），非 0 即静音。
        // 静音读取失败不影响音量本身：按"未静音"返回，避免误显示成静音而挡住真实刻度。
        int mute = 0;
        muted = getMute(endpoint, &mute) == 0 && mute != 0;
        return true;
    }

    /// <summary>释放缓存的 COM 对象；采样服务释放时调用。</summary>
    internal static void Reset()
    {
        lock (Gate)
        {
            ReleaseEndpointVolume();
            Release(_enumerator);
            _enumerator = nint.Zero;
        }
    }

    private static bool TryGetEndpointVolume(out nint endpoint)
    {
        lock (Gate)
        {
            long now = Environment.TickCount64;
            if (_volume != nint.Zero && now - _resolvedAtTicks < (long)EndpointTtl.TotalMilliseconds)
            {
                endpoint = _volume;
                return true;
            }

            // 缓存过期先释放，跟随默认输出设备的切换。
            ReleaseEndpointVolume();
            if (now < _retryAfterTicks)
            {
                endpoint = nint.Zero;
                return false;
            }

            try
            {
                EnsureComInitialized();

                if (_enumerator == nint.Zero && !TryCreateEnumerator(out _enumerator))
                {
                    _retryAfterTicks = now + (long)RetryDelay.TotalMilliseconds;
                    endpoint = nint.Zero;
                    return false;
                }

                if (!TryGetDefaultRenderEndpoint(_enumerator, out nint device) || device == nint.Zero)
                {
                    // 没有默认扬声器（常见于无音频设备的虚拟机/服务器）。
                    _retryAfterTicks = now + (long)RetryDelay.TotalMilliseconds;
                    endpoint = nint.Zero;
                    return false;
                }

                try
                {
                    if (!TryActivateEndpointVolume(device, out nint volume) || volume == nint.Zero)
                    {
                        _retryAfterTicks = now + (long)RetryDelay.TotalMilliseconds;
                        endpoint = nint.Zero;
                        return false;
                    }

                    _volume = volume;
                    _resolvedAtTicks = now;
                    endpoint = volume;
                    return true;
                }
                finally
                {
                    Release(device);
                }
            }
            catch
            {
                _retryAfterTicks = now + (long)RetryDelay.TotalMilliseconds;
                endpoint = nint.Zero;
                return false;
            }
        }
    }

    /// <summary>CoCreateInstance 直接要 IMMDeviceEnumerator：一次调用拿到接口指针，不用 coclass 再强转。</summary>
    private static bool TryCreateEnumerator(out nint enumerator)
    {
        enumerator = nint.Zero;
        Guid clsid = ClsidEnumerator;
        Guid iid = IidEnumerator;
        nint instance = nint.Zero;
        if (CoCreateInstance(&clsid, nint.Zero, ClsCtxAll, &iid, &instance) != 0 || instance == nint.Zero)
        {
            return false;
        }

        enumerator = instance;
        return true;
    }

    private static bool TryGetDefaultRenderEndpoint(nint enumerator, out nint device)
    {
        device = nint.Zero;
        nint vtbl = enumerator == nint.Zero ? nint.Zero : *(nint*)enumerator;
        if (vtbl == nint.Zero)
        {
            return false;
        }

        var fn = (delegate* unmanaged[Stdcall]<nint, int, int, nint*, int>)(*(nint**)(vtbl + SlotGetDefaultAudioEndpoint * sizeof(nint)));
        if (fn == null)
        {
            return false;
        }

        // EDataFlow.Render = 0，ERole.Console = 0：按枚举值直接传 int，避免托管枚举的底层类型歧义。
        nint result = nint.Zero;
        if (fn(enumerator, 0, 0, &result) != 0)
        {
            return false;
        }

        device = result;
        return device != nint.Zero;
    }

    private static bool TryActivateEndpointVolume(nint device, out nint volume)
    {
        volume = nint.Zero;
        nint vtbl = device == nint.Zero ? nint.Zero : *(nint*)device;
        if (vtbl == nint.Zero)
        {
            return false;
        }

        var fn = (delegate* unmanaged[Stdcall]<nint, Guid*, uint, nint, nint*, int>)(*(nint**)(vtbl + SlotActivate * sizeof(nint)));
        if (fn == null)
        {
            return false;
        }

        Guid iid = IidEndpointVolume;
        nint result = nint.Zero;
        // pActivationParams = NULL：音频端点激活不需要激活参数。
        if (fn(device, &iid, ClsCtxAll, nint.Zero, &result) != 0)
        {
            return false;
        }

        volume = result;
        return volume != nint.Zero;
    }

    private static void ReleaseEndpointVolume()
    {
        if (_volume == nint.Zero)
        {
            return;
        }

        Release(_volume);
        _volume = nint.Zero;
        _resolvedAtTicks = 0;
    }

    /// <summary>调用 IUnknown::Release；空句柄或损坏句柄一律不解引用。</summary>
    private static void Release(nint comObject)
    {
        if (comObject == nint.Zero)
        {
            return;
        }

        nint vtbl = *(nint*)comObject;
        if (vtbl == nint.Zero)
        {
            return;
        }

        var fn = (delegate* unmanaged[Stdcall]<nint, uint>)(*(nint**)(vtbl + SlotRelease * sizeof(nint)));
        if (fn == null)
        {
            return;
        }

        _ = fn(comObject);
    }

    /// <summary>
    /// 裸指针调用本身不依赖套间，但 CoCreateInstance 要求线程先初始化 COM。
    /// 采样线程是线程池线程，没有现成的套间，这里按 MTA 初始化一次；
    /// 已是 STA 的线程会返回 RPC_E_CHANGED_MODE，保留原有套间即可，不影响后续指针调用。
    /// 故意不做 CoUninitialize：线程池线程会被复用，成对抵消反而可能在别的借用者用完后把套间拆掉。
    /// </summary>
    private static void EnsureComInitialized()
    {
        if (_comInitialized)
        {
            return;
        }

        _comInitialized = true;
        _ = CoInitializeEx(nint.Zero, 0);
    }
}
