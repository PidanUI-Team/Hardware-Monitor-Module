# MonitorModule · 通用硬件监控模块

一个与界面完全解耦的 Windows 硬件采样类库，可从任意 .NET 10 应用（控制台、WPF、WinForms、后台服务）中引用。模块只负责“读取系统指标并交付快照”，不提供窗口、不读写配置、不写注册表；CPU / GPU 型号名属于静态信息，不随采样快照推送，需要时通过 `IDeviceInfoService` 单独获取。

> 要改这个模块的代码，先读 [AGENTS.md](AGENTS.md)：互操作槽位、能力语义、线程与性能约定都记在那里，本文只讲怎么用。


- 目标框架：`net10.0-windows`（不带 Windows SDK 版本号），C# 14
- 依赖：.NET 基础类库 + NuGet `System.Management`（WMI 亮度查询，依赖反射）；系统 DLL 使用 `kernel32.dll` / `pdh.dll` / `ole32.dll`（CoreAudio 激活）/ `combase.dll`（WinRT 激活）等，CoreAudio 与蓝牙/Wi‑Fi 的 WinRT 接口都走裸指针 vtable 调用，不引 CsWinRT 投影（`Microsoft.Windows.SDK.NET.dll`，约 23.7 MB）
- 平台：由 .NET 10 运行时决定（Windows 10 及以上）；蓝牙/Wi‑Fi 所需的能力在运行时探测——系统没有 `Windows.Devices.Radios` 契约或缺少 WinRT 激活入口时抛 `MonitoringNotSupportedException`，由调用方禁用对应列；当前在 x64 上验证
- 版本：`MonitorModule.csproj` 的 `AssemblyVersion`（当前 `1.2.0.0`），由 SDK 生成程序集属性；`AssemblyInfo.cs` 只声明支持平台
- 裁剪 / AOT：已关闭（`IsTrimmable=False`、`IsAotCompatible=False`）——WMI 走反射，无法裁剪或 NativeAOT

## 提供的指标

`SampleSnapshot` 是一次采样的不可变记录，事件推送与主动拉取共用同一类型。

| 字段 | 类型 | 口径 | 数据来源 |
| --- | --- | --- | --- |
| `CpuUsage` | `double` | 0~1 | `GetSystemTimes` 两次采样差分 |
| `MemoryUsage` | `double` | 0~1 | `GlobalMemoryStatusEx`，物理内存占用率 |
| `DiskUsage` | `double` | 0~1 | `DriveInfo` 汇总所有固定磁盘的容量与 `TotalFreeSpace` 空闲空间（不受用户配额影响） |
| `GpuUsages` | `IReadOnlyList<double?>` | 每块 0~1，该拍无数据为 `null`，不可用时为空列表 | PDH `\GPU Engine(*)\Utilization Percentage`，按实例的 LUID 归属到 DXGI 硬件适配器，每卡内按引擎类型跨进程求和取最大 |
| `MaxGpuUsage` | `double?` | 0~1，不可用时为 `null` | `GpuUsages` 中可用值的最大值（旧单值口径） |
| `NetworkDownloadBytesPerSecond` | `double` | 字节/秒 | 所有非回环网卡 IPv4 接收字节差分，除以两次采样实际耗时，回绕按 0 处理 |
| `NetworkUploadBytesPerSecond` | `double` | 字节/秒 | 所有非回环网卡 IPv4 发送字节差分，除以两次采样实际耗时，回绕按 0 处理 |
| `BatteryPercent` | `float?` | 0~100，台式机为 `null` | `GetSystemPowerStatus` |
| `IsCharging` | `bool` | 是否接通电源 | `GetSystemPowerStatus` |
| `At` | `DateTimeOffset` | 采样时刻 | 本地时钟 |
| `Uptime` | `TimeSpan` | **系统**开机时长（非进程运行时长） | `Environment.TickCount64` |

GPU 利用率按实例名中的 LUID 归属到 DXGI 硬件适配器，多显卡机器每块卡一个独立值（`GpuUsages`，顺序与 `IDeviceInfoService.GpuNames` 一致）；单卡兼容旧口径可读 `MaxGpuUsage`，它是各卡可用值中的最大值，**所有卡都没有数据时为 `null`，不会伪装成 0%**。**不依赖 NVIDIA 驱动，也不读取温度**。

GPU 每拍都刷新，不做跨帧沿用：引擎全部为 0% 的卡返回 `0`（真实的空闲态），该拍没有引擎实例的卡返回 `null`，整个计数器不可用时 `GpuUsages` 为空列表，调用方按占位符显示即可。

`MetricKind`（`Cpu` / `Memory` / `Gpu` / `Disk` / `Battery` / `Network` / `Volume` / `Brightness` / `Bluetooth` / `Wifi`）只是给 UI 组织指标列用的枚举，不属于采样快照字段。

### 扩展指标（独立读取）

以下四项不放进 `SampleSnapshot`，通过 `ISamplingService` 的独立入口读取；`IsMetricAvailable(MetricKind)` 告知当前硬件是否具备采样能力（与是否启用该监控项无关），不可用时对应 Getter 返回 `null`/`false` 上方的约定使 UI 可隐藏该列并置灰开关：

| 指标 | 入口 | 取值 | 不可用条件 | 数据来源 |
| --- | --- | --- | --- | --- |
| 音量 | `GetVolume()` / `GetMuted()` | 0~1 或 `null` / `bool?` | 无默认输出端点（无音频设备的虚拟机/服务器） | CoreAudio `IAudioEndpointVolume.GetMasterVolumeLevelScalar` + `GetMute`（`EDataFlow.Render` + `ERole.Console` 默认端点，缓存 5 秒；读不到返回 `null` 而不是 0；静音时刻度仍是静音前值，需配合 `GetMuted()`；**不用** `waveOutGetVolume`——Win10/11 上它常恒返回满刻度或“不支持”） |
| 亮度 | `GetBrightness()` | 0~1 或 `null` | 无亮度调节设备（台式机外接显示器常见） | WMI `root\WMI` `WmiMonitorBrightness.CurrentBrightness`（`System.Management`，searcher 复用，异常时丢弃重建） |
| 蓝牙开关 | `GetBluetoothOn()` | `bool?` | 无蓝牙无线电 / 系统无 Radios 契约 | `Native/RadioInterop`：`RoGetActivationFactory("Windows.Devices.Radios.Radio", IRadioStatics)` → `GetRadiosAsync` → vtable 取 `Kind`/`State`（`Kind == Bluetooth`，`State == On`） |
| Wi‑Fi 开关 | `GetWifiOn()` | `bool?` | 无无线网卡 / 系统无 Radios 契约 | 同上，一次枚举同时服务两个指标（`Kind == WiFi`，`State == On`） |

蓝牙 / Wi‑Fi 只取开/关状态。能力探测不依赖 `EnabledMetrics`，但**不在构造期执行**（WMI 与 WinRT 探测会拖慢启动）：构造期只采一次电池，之后由后台采样线程每 30 秒重探一次，结果变化时抛 `AvailabilityChanged`，UI 据此增删列、刷新置灰。可用性是三态 `MetricAvailability { Unknown, Available, Unavailable }`，`Unknown` 按可用返回——探测失败时宁可让用户手动打开看到“—”，也不把功能永久藏起来。

**能力缺失与读失败分开表达**：系统层面没有这项能力时抛 `MonitoringNotSupportedException`（`Metrics` 带受影响的指标），`SamplingService` 收到后置为不可用并触发 `AvailabilityChanged`，界面禁用对应监控列；宿主也可以主动调 `EnsureFeatureSupported(MetricKind)` 检测、`IsFeatureSupported(MetricKind)` 查询。判据：

- **电池**：`GetSystemPowerStatus` 的 `BatteryFlag == 128`（`NoSystemBattery`，台式机）。`BatteryLifePercent == 255` 只是“百分比暂时未知”，不算缺失。
- **亮度**：`root\WMI` 的 `WmiMonitorBrightness` 类/命名空间不存在（`ManagementStatus.InvalidClass` / `InvalidNamespace`），或类存在但没有任何实例（台式机、仅外接显示器）。
- **蓝牙 / Wi‑Fi**：系统没有 `Windows.Devices.Radios` 契约，或缺 `combase.dll` 激活入口 / WinRT 初始化失败。

硬件不存在或这一拍卡死只按 `null` 处理，不抛异常——这类情况下一拍还能恢复。电池与“亮度有类但无实例”**不设永久标记**（可拆卸电池插回、显示器拓扑变化后 30 秒内自动恢复）；只有 WMI 类/命名空间缺失与无线电契约缺失才永久不再重探。

采集按「已启用 且 `IsMetricAvailable`」门控：不可用或被隐藏的指标不会每秒白跑。电池是例外——每拍都读一次（`GetSystemPowerStatus` 是微秒级调用），这样可拆卸电池插回时不必等 30 秒重探。无线电读取带 1 秒超时（超时那一拍直接放弃，不让卡死的无线电服务拖住整条采样循环），读到与超时后拿到的 `IRadio` / `IVectorView` / `IAsyncOperation` 都会 `Release` 掉，避免 COM 引用堆积。

## 硬件型号名称

CPU / GPU 型号名是静态信息，不放在每秒一次的采样快照里，通过 `IDeviceInfoService` 单独获取：

```csharp
using MonitorModule;

IDeviceInfoService info = new DeviceInfoService();
Console.WriteLine($"{info.CpuName} · {string.Join(" / ", info.GpuNames)}");
```

首次访问对应属性时读取并缓存：CPU 取注册表 `HARDWARE\DESCRIPTION\System\CentralProcessor\0` 的 `ProcessorNameString`，读取失败回退为 `"unknown"`；GPU 首选 DXGI 适配器枚举（`EnumAdapters1` + `GetDesc1`），顺序与采样快照的 `GpuUsages` 索引一一对齐，可直接用于“按卡切换显示”；DXGI 不可用时回退注册表枚举显卡类驱动项（逐键容错，管理键无权访问只跳过），但顺序不再与占用率数组对齐。

## 调用方法

### 1. 引用项目

在调用方 csproj 中加入项目引用：

```xml
<ItemGroup>
  <ProjectReference Include="..\MonitorModule\MonitorModule.csproj" />
</ItemGroup>
```

或使用命令行：

```bash
dotnet add reference ../MonitorModule/MonitorModule.csproj
```

### 2. 事件订阅（推荐）

```csharp
using MonitorModule;

using ISamplingService sampling = new SamplingService();

sampling.SampleUpdated += (_, e) =>
{
    var s = e.Snapshot;
    Console.WriteLine($"CPU {s.CpuUsage:P0} · 内存 {s.MemoryUsage:P0} · 下行 {s.NetworkDownloadBytesPerSecond / 1024:0} KB/s · 上行 {s.NetworkUploadBytesPerSecond / 1024:0} KB/s");
};
sampling.MonitorFaulted += (_, e) =>
    Console.Error.WriteLine($"[{e.Source}] {e.Exception.Message}");
sampling.AvailabilityChanged += (_, _) =>
    Console.WriteLine("硬件能力变化：可重新查询 IsMetricAvailable() 增删监控列");

sampling.Interval = TimeSpan.FromSeconds(2); // 有效范围 1~5 秒，超出钳到 1 秒
sampling.Start();                            // 幂等，重复调用无副作用

// ... 应用运行期间保持采样对象存活 ...

sampling.Stop();
```

`SampleUpdated`、`MonitorFaulted` 与 `AvailabilityChanged` 都在后台线程触发。WPF / WinForms 调用方必须切回 UI 线程（如 `Dispatcher.InvokeAsync` / `BeginInvoke`）后再更新控件。

### 3. 冻结与恢复

窗口收进托盘、或需要把界面读数定格时，可以临时冻结采样而不销毁服务：

```csharp
sampling.Freeze();   // 停止后台循环，缓存与最后一次读数保持不动
sampling.Resume();   // 恢复采样，第一拍不会因跨越冻结时长而出现尖峰
```

冻结期间 `SampleUpdated` 不再触发，`CollectOnce()` 直接返回冻结前的那一帧，`GetSnapshot()` 也仍然可读——界面上呈现的就是"定格"效果。二者都幂等，重复调用无副作用。

### 4. 主动拉取

```csharp
using MonitorModule;
using MonitorModule.Models;

using var sampling = new SamplingService();

SampleSnapshot first = sampling.GetSnapshot();  // 读缓存，不采集、不发事件
SampleSnapshot fresh = sampling.CollectOnce();  // 同步采集一次，更新缓存但不发事件

Console.WriteLine(Format(fresh));

static string Format(SampleSnapshot s) =>
    $"CPU {s.CpuUsage:P0} · GPU {(s.MaxGpuUsage is { } g ? g.ToString("P0") : "—")}";
```

构造函数会先同步采一帧填充缓存，因此正常情况下 `GetSnapshot()` 不会为空；若首帧采集全部失败，它会抛出 `InvalidOperationException`，调用方应做好兜底。

### 5. 依赖注入

模块本身不强制任何容器，但可以透明地交给 DI 管理。本仓库的 WPF 应用即采用单例注册：

```csharp
services.AddSingleton<ISamplingService, SamplingService>();
```

随后在启动阶段调用 `Start()`，退出阶段调用 `Stop()` / `Dispose()`。建议整个进程只保留**一个** `SamplingService` 实例：CPU 与网速都是差分值，多实例各自推进计数器会互相干扰。

## 行为约定

- **三种入口共用一条采集路径**：`SampleUpdated`、`GetSnapshot()`、`CollectOnce()` 最终都走同一个 `CollectCore()`，内部用信号量防重入，避免 PDH 查询与差分状态被并发推进。
- **周期**：默认 1 秒；`Interval` 接受 1~5 秒，超出范围钳到 1 秒。修改周期时若服务正在运行，会先停旧定时器再启新定时器。
- **容错**：单拍失败只触发 `MonitorFaulted`，不影响后续采样；各指标读取失败时降级为 `0` 或 `null`，不弹窗、不中断进程。
- **生命周期**：`Start()` 幂等；`Stop()` 在未启动时安全；`Dispose()` 会停止后台任务并释放 PDH 查询句柄，服务停止后不再读取计数器。`Stop()` / `Dispose()` 不会在调用线程上等待采样循环结束（等待发生在锁外且有上限），因此从 UI 线程调用也不会卡住界面。
- **冻结**：`Freeze()` / `Resume()` 幂等；冻结只会掐掉后台循环，不释放 PDH 句柄，也不改写缓存，所以恢复代价很低。恢复仅对"冻结前确实在运行"的实例生效，从未 `Start()` 过的实例不会被 `Resume()` 拉起；`Start()` 在冻结期间也不会抢占，冻结只能由 `Resume()` 解除。冻结与恢复都会清空 CPU / 网速差分基准，避免把冻结时长计入平均速率。
- **不持久化**：模块不写任何配置文件，刷新频率等设置由调用方自行保存。

## 目录结构

| 文件 | 职责 |
| --- | --- |
| `ISamplingService.cs` | 对外契约：事件、周期、拉取接口、能力检测、生命周期 |
| `SamplingService.cs` | 采样骨架：共享状态与锁、后台定时器、冻结/恢复、唯一采集入口 `CollectCore` |
| `SamplingService.SystemMetrics.cs` | CPU / 内存 / 磁盘 |
| `SamplingService.Gpu.cs` | GPU 逐卡利用率与有效卡集合 |
| `SamplingService.Battery.cs` | 电池百分比、充电状态与无电池判定 |
| `SamplingService.Network.cs` | 网卡枚举、IPv4 字节差分与速率换算 |
| `SamplingService.Volume.cs` | 主音量标量与静音态 |
| `SamplingService.Brightness.cs` | WMI 亮度读取与三态判定 |
| `SamplingService.Radio.cs` | 蓝牙 / Wi‑Fi 开关状态 |
| `SamplingService.Availability.cs` | 能力三态、缺失异常、30 秒重探 |
| `MonitoringNotSupportedException.cs` | 能力缺失异常（带受影响指标），由宿主捕获后禁用对应列 |
| `Models/SampleSnapshot.cs` | 快照与事件参数类型 |
| `Models/MetricKind.cs` | 指标列枚举（供 UI 使用） |
| `Native/SystemApi.cs` | `kernel32.dll` 系统信息 API 封装 |
| `Native/AudioEndpointApi.cs` | CoreAudio `IAudioEndpointVolume` 主音量与静音读取（vtable 裸指针调用，端点缓存 5 秒） |
| `Native/RadioInterop.cs` | 蓝牙 / Wi‑Fi 开关：手写 WinRT 激活（不引 CsWinRT 投影） |
| `Native/PdhApi.cs` / `PdhGpuProbe.cs` | PDH GPU 利用率查询与按卡解析 |
| `Native/DxgiApi.cs` | DXGI 适配器枚举（GPU 名称与占用率顺序的公共对齐源） |
| `AssemblyInfo.cs` | 仅声明支持平台（版本由 csproj 生成） |

系统 API 统一走 `[LibraryImport]`、COM / WinRT 一律手写 vtable 裸指针调用，缓冲参数用裸指针零拷贝；这些约定的原因、实测槽位表与验证方法见 [AGENTS.md](AGENTS.md) §3。

## 已知限制

- 仅支持 Windows；未在 ARM64 上验证。
- 磁盘 / 网络为汇总值：不区分单块磁盘、单张网卡；网络只统计 IPv4 字节数，排除回环、虚拟、隧道与未连接网卡（网卡列表在 `NetworkAddressChanged` 时重建），不含 IPv6。
- GPU 只有总利用率，不提供温度、显存占用或单进程细分；PDH 实例缺失的卡该拍为 `null`。
- PDH `GPU Engine` 计数器缺失时静默降级为空列表，调用方需显示为“—”。
- 默认按 1~5 秒采样；更短的周期需要自行修改 `Interval` 的钳制范围。

## 许可证

本项目基于 MIT License 开源，可自由使用、修改与分发。
