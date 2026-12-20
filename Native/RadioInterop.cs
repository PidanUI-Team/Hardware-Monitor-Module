using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using MonitorModule.Models;

namespace MonitorModule.Native;

// ==== 蓝牙 / Wi-Fi 无线电开关（Windows.Devices.Radios） ====
// 整个仓库只用到 Radio 契约里的"枚举设备 + 读 Kind/State"这一条路径。为此引用 CsWinRT 投影
// （Microsoft.Windows.SDK.NET.dll，约 23.7 MB，随 TFM 的 Windows 版本号一起带进产物）不划算，
// 这里只手写最小激活 + vtable 调用：
//   RoGetActivationFactory("Windows.Devices.Radios.Radio", IID_IRadioStatics)
//   → IRadioStatics::GetRadiosAsync → IAsyncOperation<IVectorView<Radio>>::GetResults
//   → IVectorView<Radio>::get_Size / GetAt → IRadio::get_Kind / get_State。
// 事件订阅、SetStateAsync、FromIdAsync、RequestAccessAsync 全部不实现（当前没人用）。
//
// 槽位规则（踩过的坑）：WinRT 的接口 requires 不展开 vtable。每个接口指针的 vtable 固定是
// IUnknown 3 个 + IInspectable 3 个 + 自身方法，基接口（IAsyncInfo、IIterable）的方法不在
// 这张表里，必须 QueryInterface 拿基接口指针再调。按"展开"去算偏移会整体错位：实测把
// IAsyncOperation 的 GetResults 算到 13、IVectorView 的 get_Size 算到 8，结果在未完成时
// 调用非 GetResults 槽位直接 AV。
[SupportedOSPlatform("windows")]
internal static unsafe partial class RadioInterop
{
    private const string RadioClassName = "Windows.Devices.Radios.Radio";

    /// <summary>IRadioStatics 的 IID，Windows.Devices.Radios 契约固定值。</summary>
    private static readonly Guid IidRadioStatics = new("5FB6A12E-67CB-46AE-AAE9-65919F86EFF4");

    /// <summary>IAsyncInfo 的 IID（Windows.Foundation），用来查询异步操作的状态。</summary>
    private static readonly Guid IidAsyncInfo = new("00000036-0000-0000-C000-000000000046");

    // IUnknown::QueryInterface / Release
    private const int SlotQueryInterface = 0;
    private const int SlotRelease = 2;

    // IRadioStatics：6 GetRadiosAsync、7 GetDeviceSelector、8 FromIdAsync、9 RequestAccessAsync。
    private const int SlotGetRadiosAsync = 6;

    // IAsyncOperation<T>：6 put_Completed、7 get_Completed、8 GetResults。
    private const int SlotAsyncOperationGetResults = 8;

    // IAsyncInfo：6 get_Id、7 get_Status、8 get_ErrorCode、9 Cancel、10 Close。
    private const int SlotAsyncInfoGetStatus = 7;

    // IVectorView<T>：6 GetAt、7 get_Size、8 IndexOf、9 GetMany（IIterable::First 在另一张表）。
    private const int SlotVectorViewGetAt = 6;
    private const int SlotVectorViewGetSize = 7;

    // IRadio：6 SetStateAsync、7 add_StateChanged、8 remove_StateChanged、9 get_State、10 get_Name、11 get_Kind。
    private const int SlotRadioGetState = 9;
    private const int SlotRadioGetKind = 11;

    // RO_INIT_MULTITHREADED；RPC_E_CHANGED_MODE 表示本线程已被别的套间模型初始化过。
    private const int RoInitMultithreaded = 1;
    private const int RpcChangedMode = unchecked((int)0x80010106);

    // 平台级"没有这个能力"的 HRESULT：类未注册（契约不存在）、接口不存在（契约版本过旧）。
    private const int RegdbClassNotRegistered = unchecked((int)0x80040154);
    private const int ENoInterface = unchecked((int)0x80004002);

    // Windows.Foundation.AsyncStatus：0 Started、1 Completed、2 Canceled、3 Error。
    private const int AsyncStatusStarted = 0;
    private const int AsyncStatusCompleted = 1;

    // Windows.Devices.Radios.RadioKind：0 Other、1 WiFi、2 MobileBroadband、3 Bluetooth、4 FM。
    private const int RadioKindWifi = 1;
    private const int RadioKindBluetooth = 3;

    // Windows.Devices.Radios.RadioState：0 Unknown、1 On、2 Off、3 Disabled。
    private const int RadioStateOn = 1;

    /// <summary>轮询异步完成的间隔：无线电枚举通常几十毫秒内完成，不必忙等。</summary>
    private const int PollIntervalMilliseconds = 10;

    [LibraryImport("combase.dll", EntryPoint = "RoInitialize")]
    private static partial int RoInitialize(int initType);

    [LibraryImport("combase.dll", EntryPoint = "RoUninitialize")]
    private static partial void RoUninitialize();

    [LibraryImport("combase.dll", EntryPoint = "RoGetActivationFactory")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
    private static partial int RoGetActivationFactory(nint activatableClassId, Guid* iid, nint* factory);

    [LibraryImport("combase.dll", EntryPoint = "WindowsCreateString")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
    private static partial int WindowsCreateString(nint sourceString, int length, nint* hstring);

    [LibraryImport("combase.dll", EntryPoint = "WindowsDeleteString")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]
    private static partial int WindowsDeleteString(nint hstring);

    /// <summary>
    /// 读取蓝牙 / Wi-Fi 的无线电开关状态：null 表示该种类硬件不存在或本轮读不到（界面隐藏或显示“—”）。
    /// 同步执行，最长阻塞 timeout；超时立即放弃并释放已拿到的对象，不会把采样循环永久拖住。
    /// 系统压根没有这个能力时抛 <see cref="MonitoringNotSupportedException"/>，由宿主禁用对应监控列。
    /// </summary>
    internal static (bool? BluetoothOn, bool? WifiOn) ReadStates(TimeSpan timeout)
    {
        try
        {
            return ReadStatesCore(timeout);
        }
        catch (MonitoringNotSupportedException)
        {
            throw;
        }
        catch (EntryPointNotFoundException ex)
        {
            throw NotSupported("当前系统缺少 WinRT 激活入口（combase.dll 未导出 RoGetActivationFactory）。", ex);
        }
        catch (DllNotFoundException ex)
        {
            throw NotSupported("当前系统缺少 combase.dll，无法查询无线电状态。", ex);
        }
    }

    private static (bool? BluetoothOn, bool? WifiOn) ReadStatesCore(TimeSpan timeout)
    {
        int hr = RoInitialize(RoInitMultithreaded);
        bool initialized = hr >= 0;
        if (!initialized && hr != RpcChangedMode)
        {
            throw NotSupported($"WinRT 初始化失败（0x{hr:X8}），无法查询无线电状态。");
        }

        try
        {
            nint classId = nint.Zero;
            fixed (char* className = RadioClassName)
            {
                hr = WindowsCreateString((nint)className, RadioClassName.Length, &classId);
            }

            if (hr < 0 || classId == nint.Zero)
            {
                throw NotSupported($"创建 WinRT 类名字符串失败（0x{hr:X8}）。");
            }

            try
            {
                Guid iid = IidRadioStatics;
                nint factory = nint.Zero;
                hr = RoGetActivationFactory(classId, &iid, &factory);
                if (hr < 0 || factory == nint.Zero)
                {
                    // 类未注册 / 接口不存在：这台系统没有 Radios 契约（老系统、精简系统），属于能力缺失。
                    if (hr == RegdbClassNotRegistered || hr == ENoInterface)
                    {
                        throw NotSupported($"当前系统未提供 Windows.Devices.Radios 契约（0x{hr:X8}）。");
                    }

                    // 其余失败按"这一拍读不到"处理，下一拍还能恢复。
                    return (null, null);
                }

                try
                {
                    return ReadFromFactory(factory, timeout);
                }
                finally
                {
                    Release(factory);
                }
            }
            finally
            {
                WindowsDeleteString(classId);
            }
        }
        finally
        {
            // RoInitialize 成功（含 S_FALSE，表示本线程已初始化）时引用计数要配对；
            // RPC_E_CHANGED_MODE 表示别人已用别的套间模型初始化过，这里没增加计数，不能减。
            if (initialized)
            {
                RoUninitialize();
            }
        }
    }

    private static (bool? BluetoothOn, bool? WifiOn) ReadFromFactory(nint factory, TimeSpan timeout)
    {
        var getRadiosAsync = (delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(factory, SlotGetRadiosAsync);
        if (getRadiosAsync == null)
        {
            return (null, null);
        }

        nint operation = nint.Zero;
        if (getRadiosAsync(factory, &operation) < 0 || operation == nint.Zero)
        {
            return (null, null);
        }

        try
        {
            if (!WaitForCompletion(operation, timeout))
            {
                return (null, null);
            }

            // 必须在状态为 Completed 之后取结果：未完成时调用 GetResults 属于未定义行为（实测 AV）。
            var getResults = (delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(operation, SlotAsyncOperationGetResults);
            if (getResults == null)
            {
                return (null, null);
            }

            nint view = nint.Zero;
            if (getResults(operation, &view) < 0 || view == nint.Zero)
            {
                return (null, null);
            }

            try
            {
                return ScanRadios(view);
            }
            finally
            {
                Release(view);
            }
        }
        finally
        {
            Release(operation);
        }
    }

    /// <summary>
    /// 轮询异步完成：IAsyncInfo 是 IAsyncOperation 的基接口（requires），不在同一张 vtable 上，
    /// 先 QueryInterface 拿 IAsyncInfo，再读它的 get_Status。
    /// </summary>
    private static bool WaitForCompletion(nint operation, TimeSpan timeout)
    {
        var queryInterface = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(operation, SlotQueryInterface);
        if (queryInterface == null)
        {
            return false;
        }

        Guid iid = IidAsyncInfo;
        nint info = nint.Zero;
        if (queryInterface(operation, &iid, &info) < 0 || info == nint.Zero)
        {
            return false;
        }

        try
        {
            var getStatus = (delegate* unmanaged[Stdcall]<nint, int*, int>)Slot(info, SlotAsyncInfoGetStatus);
            if (getStatus == null)
            {
                return false;
            }

            long deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
            while (true)
            {
                int status;
                if (getStatus(info, &status) < 0)
                {
                    return false;
                }

                if (status == AsyncStatusCompleted)
                {
                    return true;
                }

                // Canceled / Error 都是终态，没有结果可取。
                if (status != AsyncStatusStarted)
                {
                    return false;
                }

                if (Environment.TickCount64 >= deadline)
                {
                    return false;
                }

                Thread.Sleep(PollIntervalMilliseconds);
            }
        }
        finally
        {
            Release(info);
        }
    }

    private static (bool? BluetoothOn, bool? WifiOn) ScanRadios(nint view)
    {
        var getSize = (delegate* unmanaged[Stdcall]<nint, uint*, int>)Slot(view, SlotVectorViewGetSize);
        var getAt = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(view, SlotVectorViewGetAt);
        if (getSize == null || getAt == null)
        {
            return (null, null);
        }

        uint count;
        if (getSize(view, &count) < 0)
        {
            return (null, null);
        }

        bool? bluetooth = null;
        bool? wifi = null;

        for (uint index = 0; index < count; index++)
        {
            nint radio = nint.Zero;
            if (getAt(view, index, &radio) < 0 || radio == nint.Zero)
            {
                continue;
            }

            try
            {
                var getKind = (delegate* unmanaged[Stdcall]<nint, int*, int>)Slot(radio, SlotRadioGetKind);
                var getState = (delegate* unmanaged[Stdcall]<nint, int*, int>)Slot(radio, SlotRadioGetState);
                if (getKind == null || getState == null)
                {
                    continue;
                }

                int kind;
                if (getKind(radio, &kind) < 0)
                {
                    continue;
                }

                int state;
                if (getState(radio, &state) < 0)
                {
                    continue;
                }

                // 与投影写法保持一致：只有 On 算开，Off / Disabled / Unknown 都算关。
                if (kind == RadioKindBluetooth)
                {
                    bluetooth = state == RadioStateOn;
                }
                else if (kind == RadioKindWifi)
                {
                    wifi = state == RadioStateOn;
                }
            }
            finally
            {
                Release(radio);
            }
        }

        return (bluetooth, wifi);
    }

    /// <summary>构建"能力缺失"异常：一次激活同时决定蓝牙与 Wi-Fi 两个指标，两者一起标记。</summary>
    private static MonitoringNotSupportedException NotSupported(string reason, Exception? innerException = null)
        => new([MetricKind.Bluetooth, MetricKind.Wifi], reason, innerException);

    /// <summary>取实例 vtable 上指定槽位的函数指针；实例或 vtable 无效时返回 0。</summary>
    private static nint Slot(nint instance, int slot)
    {
        if (instance == nint.Zero)
        {
            return nint.Zero;
        }

        nint vtbl = *(nint*)instance;
        return vtbl == nint.Zero ? nint.Zero : *(nint*)(vtbl + slot * sizeof(nint));
    }

    private static void Release(nint instance)
    {
        var release = (delegate* unmanaged[Stdcall]<nint, uint>)Slot(instance, SlotRelease);
        if (release != null)
        {
            _ = release(instance);
        }
    }
}
