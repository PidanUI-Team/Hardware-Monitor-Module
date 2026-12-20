# AGENTS.md · MonitorModule 开发约定

给改这个模块的人（和 AI 代理）看的。**怎么调用**见 [README.md](README.md)；这里只记
"为什么这样写"和"改的时候别踩哪些坑"。两者重叠时以本文为准。

## 1. 边界

- 只读采样：不建窗口、不读配置、不写注册表、不弹框。任何"顺手提示用户"的逻辑都不属于这里。
- 除**能力缺失**（§4）外，指标读取一律失败降级，不把异常抛给调用方。
- 进程内只应存在一个 `SamplingService`：CPU 与网速是差分值，多实例会各自推进计数器、互相干扰。

## 2. 目标框架与平台

- `net10.0-windows`，**不带** Windows SDK 版本号。写成 `net10.0-windows10.0.x` 会把
  `Microsoft.Windows.SDK.NET.dll`（23.7 MB）重新带进产物，这是本项目最贵的一次教训。
- 不设 `SupportedOSPlatformVersion`：它必须 ≤ 平台版本，设成 `10.0.19041.0` 就只能保留
  SDK 版本号。实际下限由 .NET 10 运行时决定。
- 能力缺失不靠系统版本号挡，靠运行时探测（§4）。`AssemblyInfo.cs` 只声明
  `[assembly: SupportedOSPlatform("windows")]`，不带版本。

## 3. 互操作

### 3.1 P/Invoke

- 统一 `[LibraryImport]` 源生成 + `[UnmanagedCallConv(CallConvs = [typeof(CallConvStdcall)])]`。
- 结构体保持 blittable；需要精确布局时用 `[StructLayout(LayoutKind.Explicit, Size = …)]`
  （例：`PdhFmtCounterValue` 的 16 字节布局）。
- 缓冲参数用裸指针而非 `byte[] + [Out]`：后者会让源生成器在调用后把整块缓冲再拷回托管数组
  （> 85 KB 还会落 LOH），指针则让 native 只写调用方 `fixed` 钉住的复用缓冲，零拷贝、无数组语义错位。
- 变长缓冲用两段式：先传 `null` 探测长度，再传实缓冲取数据（`PdhGetFormattedCounterArrayW`）。

### 3.2 COM（CoreAudio / DXGI）

- **不用** `[ComImport]` + 内置 COM 互操作。`ref Guid` / `out object` 的运行期编组在部分运行时
  配置下会按值传递或把接口拆错，表现为 `E_NOINTERFACE` 或读到垃圾值。
- 一律手写 vtable：`*(nint**)instance` 取表 → `*(nint*)(vtbl + slot * sizeof(nint))` 取函数指针
  → 转 `delegate* unmanaged[Stdcall]<…>` 调用。参数怎么传完全由代码决定，不存在编组歧义。
- 调用前做防御校验：句柄 / 虚表 / 函数指针非空才调；无效时返回错误码而不是解引用
  （`DxgiApi` 的 `EPointer`）。

### 3.3 WinRT（蓝牙 / Wi‑Fi）

只为读两个布尔值不值得引 CsWinRT 投影（23.7 MB），所以由 `Native/RadioInterop.cs` 手写激活：
`RoGetActivationFactory("Windows.Devices.Radios.Radio", IRadioStatics)` → `GetRadiosAsync`
→ `GetResults` → `IVectorView<Radio>` → `Kind` / `State`。事件、`SetStateAsync`、
`FromIdAsync`、`RequestAccessAsync` 一律不实现。

**槽位规则（最容易踩的坑）**：WinRT 的 `requires` **不展开 vtable**。每个接口指针的 vtable 固定是
IUnknown 3 + IInspectable 3 + 自身方法；基接口（`IAsyncInfo`、`IIterable`）的方法不在这张表里，
必须 `QueryInterface` 拿到基接口指针再调。按"展开"算偏移会整体错位——实测把 `GetResults` 算到 13、
`get_Size` 算到 8，结果在未完成时调用非 `GetResults` 槽位直接 AV。

实测槽位（6 起，`QueryInterface` 在最前）：

| 接口 | 6 | 7 | 8 | 9 | 10 | 11 |
| --- | --- | --- | --- | --- | --- | --- |
| `IRadioStatics` | GetRadiosAsync | GetDeviceSelector | FromIdAsync | RequestAccessAsync | — | — |
| `IAsyncOperation<T>` | put_Completed | get_Completed | GetResults | — | — | — |
| `IAsyncInfo` | get_Id | get_Status | get_ErrorCode | Cancel | Close | — |
| `IVectorView<T>` | GetAt | get_Size | IndexOf | GetMany | — | — |
| `IRadio` | SetStateAsync | add_StateChanged | remove_StateChanged | get_State | get_Name | get_Kind |

- `IAsyncInfo` 的 IID 固定为 `00000036-0000-0000-C000-000000000046`。
- **未完成时调 `GetResults` 是未定义行为**（实测 AV）。必须先轮询 `IAsyncInfo::get_Status` 到
  `Completed`；`Canceled` / `Error` 都当无结果处理。
- 每个接口指针都要 `Release`（含超时路径），否则 COM 引用一直堆积。

## 4. 能力语义

- 可用性三态：`MetricAvailability { Unknown, Available, Unavailable }`；`Unknown` 按可用返回——
  一次探测失败不该把功能永久藏起来。
- 能力探测**不在构造期执行**（WMI / WinRT 探测会拖慢宿主启动），由后台采样线程每 30 秒重探一次，
  结果变化时抛 `AvailabilityChanged`（后台线程，订阅方自己切 UI 线程）。
- **能力缺失**与**读失败**必须分开表达：
  - 缺失：系统层面没有这项能力 → 抛 `MonitoringNotSupportedException`（`Metrics` 带受影响指标）。
  - 读失败：硬件暂时不存在、服务卡死、超时 → 返回 `null`/“—”，下一拍还能恢复，不抛。
- 各指标的缺失判据：
  - 电池：`BatteryFlag == 128`（`NoSystemBattery`，台式机）；`BatteryLifePercent == 255` 只是
    “百分比未知”，不算缺失。
  - 亮度：`root\WMI` 的 `WmiMonitorBrightness` 类/命名空间不存在（`InvalidClass` /
    `InvalidNamespace`），或类存在但没有任何实例（台式机、仅外接显示器）。
  - 蓝牙 / Wi‑Fi：没有 Radios 契约（`REGDB_E_CLASSNOTREG` / `E_NOINTERFACE`）、缺 `combase.dll`
    激活入口、WinRT 初始化失败。
- **永久缺失 vs 可恢复不可用**：只有平台级缺失（WMI 类/命名空间缺失、无 Radios 契约）才置
  `_xxxUnsupported` 永久标记、之后不再重探；电池缺失与“亮度有类无实例”只置 `Unavailable`，
  由 30 秒重探恢复（可拆卸电池插回、显示器拓扑变化）。
- 电池不参与「已启用且可用」门控：每拍都读一次 `GetSystemPowerStatus`（微秒级），否则电池热插入
  要等 30 秒才恢复；`ReadBattery` 在 `Unavailable` 时也不会重复发通知。
- 宿主主动检测用 `EnsureFeatureSupported(MetricKind)`（抛）/ `IsFeatureSupported(MetricKind)`（查询）。
  注意这两个入口会真的做一次探测（亮度是 WMI 查询，实测首次约 200 ms），不要放在每帧刷新路径里。

## 5. 采样与线程

- 唯一采集核心 `CollectCore()`：`SampleUpdated`、`GetSnapshot()`、`CollectOnce()` 都走它，
  由 `_collectGate` 串行化，避免 PDH 查询与差分状态被并发推进。
- 门控：「已启用 且 `IsMetricAvailable`」的指标才采，不可用/隐藏的指标不每秒白跑。
- 冻结：`Freeze()` 只取消后台 `PeriodicTimer`，不释放 PDH 句柄、不改写缓存；`Resume()` 仅对
  "冻结前确实在运行"的实例生效，`Start()` 在冻结期间直接返回；恢复时清空 CPU / 网速差分基准。
- 发布临界区 `_publishGate`：已进入采集的一拍若在冻结时刚完成，不再派发事件——保证
  `Freeze()` 返回后不会再有 `SampleUpdated`。
- 缓存值读写走 `_valueGate`；能力探测不持锁，避免 WMI / 无线电卡住界面读缓存。
- 等待后台循环退出（上限 2 秒）一律放在锁外，否则 UI 线程调 `Stop()` / `Dispose()` 会卡住。

## 6. 热路径性能

- 每拍尽量零分配：PDH 实例名直接在返回缓冲上切片（`Span`），`(LUID, 引擎类型)` 聚合表走
  `stackalloc`，格式化缓冲逐拍复用。
- WMI searcher 复用，异常时丢弃重建——坏对象不能长期复用，但也不必每拍新建。
- `AudioEndpointApi` 默认端点缓存 5 秒、解析失败退避 5 秒，避免无音频设备的机器每拍激活一次 COM。
- 无线电读取带 1 秒超时；超时那一拍直接放弃，不让服务卡死拖住整条采样循环。

## 7. 目录

| 文件 | 职责 |
| --- | --- |
| `ISamplingService.cs` | 对外契约：事件、周期、拉取、能力检测、生命周期 |
| `SamplingService.cs` | 采样骨架：共享状态与锁、后台定时器、冻结/恢复、唯一采集入口 `CollectCore` |
| `SamplingService.SystemMetrics.cs` | CPU / 内存 / 磁盘 |
| `SamplingService.Gpu.cs` | GPU 逐卡利用率与有效卡集合 |
| `SamplingService.Battery.cs` | 电池比例、充电状态与无电池判定 |
| `SamplingService.Network.cs` | 网卡枚举、IPv4 差分与速率换算 |
| `SamplingService.Volume.cs` | 主音量与静音态 |
| `SamplingService.Brightness.cs` | WMI 亮度读取、能力探测 |
| `SamplingService.Radio.cs` | 蓝牙 / Wi‑Fi 开关状态 |
| `SamplingService.Availability.cs` | 能力三态、缺失异常、30 秒重探 |
| `MonitoringNotSupportedException.cs` | 能力缺失异常（带受影响指标） |
| `Models/SampleSnapshot.cs` | 快照与事件参数 |
| `Models/MetricKind.cs` | 指标列枚举（供 UI 组织列） |
| `Native/SystemApi.cs` | `kernel32.dll` 系统信息 |
| `Native/AudioEndpointApi.cs` | CoreAudio 主音量 / 静音（vtable） |
| `Native/RadioInterop.cs` | WinRT 手写激活，蓝牙 / Wi‑Fi 开关 |
| `Native/PdhApi.cs` / `PdhGpuProbe.cs` | PDH GPU 利用率查询与按卡解析 |
| `Native/DxgiApi.cs` | DXGI 适配器枚举（GPU 名称与占用率顺序的公共对齐源） |
| `AssemblyInfo.cs` | 仅声明支持平台；版本由 csproj 生成 |

### 拆分约定

每个监控项一个文件（`SamplingService.<指标>.cs`），成员分散在 partial 类里。新增或修改指标时三处要对齐：

1. Getter（`GetXxx`）——供宿主按列拉取；
2. `ReadXxx` / `ProbeXxx`——读取与能力判定，缓存字段放在本文件；
3. `CollectXxx(HashSet<MetricKind> enabled)`——在 `CollectCoreUnderGate` 里按顺序调用，内部自己判断启用与可用性。

共享状态（`_valueGate`、`_gate`、`_publishGate`、`_collectGate`、`_enabledMetrics`、`_last`、冻结标志）只留在主文件；指标文件不要再新增锁，读数一律写进自己的缓存字段。

## 8. 验证

- `dotnet build MonitorModule\MonitorModule.csproj -c Debug`：要求 0 警告 0 错误。
- **改动互操作必须实测，不能只看编译通过**：
  - WinRT：临时控制台项目引用本工程，反射调 `RadioInterop.ReadStates`（internal），
    结果应与本机 `netsh wlan show interfaces` 或 CsWinRT 投影对照一致；
  - COM：确认没有 `E_NOINTERFACE`，读数与系统设置一致（如音量条）。
- 发布检查：`dotnet publish` 到临时目录后确认产物里**没有** `Microsoft.Windows.SDK.NET.dll`
  与 `WinRT.Runtime.dll`；当前 win-x64 框架依赖发布为 12 个文件、约 1.2 MB。

## 9. 提交

- 约定式提交：`type(scope): 中文摘要`，正文用 `-` 列表写动机与影响；一次提交只做一件事，提交前构建通过。
- 本模块是独立仓库（主仓库的子模块），改动提交到它的 `master`；主仓库只更新子模块指针。

## 10. 已知限制

- 仅 Windows、仅 x64 验证过；未在 ARM64 上验证。
- 磁盘 / 网络是汇总值（不区分单盘、单网卡），网络只统计 IPv4，排除回环 / 虚拟 / 隧道 / 未连接网卡。
- GPU 只有总利用率，不读温度与显存；PDH 实例缺失的卡该拍为 `null`。
- 采样周期 1~5 秒，超出钳到 1 秒。
