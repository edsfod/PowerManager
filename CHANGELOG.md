# 变更日志（Changelog）

本文件按时间倒序记录项目的架构演进、规则变更与历史迁移。

---

## v2.5.2 — 2026-12-02（根治 UI 布局与宽屏抖动、双向确认与冲高取消、Agent 达标触发修复及 1A+2A 测试体系重构）
- **根治 UI 重叠、进度条压扁与宽屏缩放抖动**：
  - 移除 [styles.css](src/PowerManager.UI/web/styles.css) 中 `.battery-card` 与遥测区的 `min-height: 0` 压扁陷阱，改为 `.battery-top`（`flex: 1.35 0 auto`）与 `#boost-off`（`flex: 1 0 auto`）上下按比例同步伸缩，并将 `.meter + .scale`、`.telemetry-stats + .pm-stats` 绑定为语义组（`.meter` 锁定 `flex-shrink: 0`）；
  - 将 `main` 的 `max-width` 改为固定 `px/vw` 并将 `:has()` 密度微调限定在窄屏（`< 880px`），彻底消除宽屏切“保持运行”时的左右宽度跳动与字号缩放。
- **双向模式安全确认与冲高中途取消（`NFR-03`、`CHG-02`）**：
  - [app.js](src/PowerManager.UI/web/app.js) 与 [index.html](src/PowerManager.UI/web/index.html) 将“保持运行 → 点击普通”升级为对称待确认草稿态（虚线框 + 提示剩余倒计时 + 预览普通规则 + `取消`/`确认切回`，取消或关窗零 IPC，防止误触中断进行中任务）；
  - 全链路新增单次冲高中途取消：`EcTaskRequestKind.CancelBoost`、`ChargeDecisionEngine.Decide(..., cancelBoost: true)`、`BatteryCharge --cancel-boost`、`pmctl boost cancel`、`WebRpcBridge` `cancel_boost` 及界面 `#boost-on` 内联二次确认按钮“结束冲高”（立即回落至 `75%–80%`）。
- **文档与代码一致性对齐（零轮询修复）**：
  - **D1**：[ChargeDecisionEngine.cs](src/PowerManager.Core/Logic/ChargeDecisionEngine.cs) 新增纯函数 `ShouldTriggerForTargetReached`，[AgentController.cs](src/PowerManager.Agent/AgentController.cs) 在收到系统电量变化推送时（零轮询，配 15 秒冷却）检查非 5% 倍数冲高目标（`96%–99%`）达标并立即触发 `Battery-ChargeLimit` 打标 `FullSinceUtc`；
  - **D2**：保持运行到期且合盖统一走 1 分钟普通合盖延迟队列（与手动切普通完全一致）；
  - **D3**：[DisplayAndInputInterop.cs](src/PowerManager.Platform/Win32/DisplayAndInputInterop.cs) 新增 `IsSessionLocked()`（`WTSQuerySessionInformationW`），启动时初始化 `WakeSummaryCoordinator` 锁屏态；
  - **D4/D5**：补正 [docs/design.md](docs/design.md) 依赖列表与启动参数及 [README.md](README.md) `pmctl` 子命令说明。
- **测试体系重构（1A 生产/测试分离 + 2A 单一数据源 + 补齐编排层盲区）**：
  - **1A**：[PowerManager.UI.csproj](src/PowerManager.UI/PowerManager.UI.csproj) 与 [EmbeddedWebAssets.cs](src/PowerManager.UI/EmbeddedWebAssets.cs) 生产打包彻底剥离 `mock.js` 与测试代码；几何不变量审计脚本独立为 [scripts/ui_layout_audit.js](scripts/ui_layout_audit.js)，测试时动态注入；
  - **2A + 盲区补齐**：新增 [UiBackendAndFormatterTests.cs](tests/PowerManager.Tests/UiBackendAndFormatterTests.cs)、[UiFixtureFactory.cs](tests/PowerManager.Tests/UiFixtureFactory.cs)、[AgentOrchestrationTests.cs](tests/PowerManager.Tests/AgentOrchestrationTests.cs)、[BatteryChargeAndCliTests.cs](tests/PowerManager.Tests/BatteryChargeAndCliTests.cs)（xUnit 增至 **141 项**，`Agent` 行覆盖提至 **70.8%**、`BatteryCharge` 提至 **86.8%**、`Core` **96.4%**）；重写 [scripts/verify_ui_layout.py](scripts/verify_ui_layout.py) 基于真实 C# `UiStateView` JSON + 隔离 Edge CDP 校验 **56 项** 几何不变量与完整交互状态机；新增 [scripts/test_all.py](scripts/test_all.py)（`--tier fast|ui|full`）统一门禁。

## v2.5.1 — 2026-12-02（开窗后台静默刷新 EC 读数）
- **开窗自动刷新 EC 读数**：
  - [MainForm.cs](src/PowerManager.UI/MainForm.cs) 与 [UiBackendService.cs](src/PowerManager.UI/UiBackendService.cs) 在每次打开界面时后台非阻塞触发一次 `ui-open` EC 刷新（10 秒内刚更新过或 `--dry-run`/`--smoke-test` 时跳过，不卡首屏、不弹多余提示），落盘后由 `state.json` `FileSystemWatcher` 自动同步更新“上次更新”时间与 4 项 EC 遥测，依然保持零周期轮询。

## v2.5.0 — 2026-12-02（实时无提权功率直读、EC 分级加速、跨进程接缝全量修补、竖版可读性优化与 v3 架构提案）
- **实时状态刷新与非提权 `BatteryStatus` 直读**：
  - [MainForm.cs](src/PowerManager.UI/MainForm.cs) 同时订阅 `SystemEvents.PowerModeChanged`（插拔电/唤醒 250 ms 防抖刷新电源模式与实时 `BatteryStatus`）与 `battery-charge/state.json` 的 `FileSystemWatcher`（EC 任务落盘后 150 ms 防抖精确推送刷新），全程零轮询且彻底取代固定延迟猜测。
  - 新增 [WindowsBatteryWmiReader.cs](src/PowerManager.Platform/Win32/WindowsBatteryWmiReader.cs)，在普通用户权限下直读 Windows 标准 `root\wmi:BatteryStatus` 实时充/放电功率（~46 ms，配 2 秒超时降级），[UiBackendService.cs](src/PowerManager.UI/UiBackendService.cs) 与 [pmctl](src/PowerManager.Cli/Program.cs) 并行直读实时功率，`state.json.win` 退居兜底备份。
- **跨进程文件接缝与竞态全量修复**：
  - [AtomicFileStore.cs](src/PowerManager.Platform/Storage/AtomicFileStore.cs) 新增 `WaitForEcStateRefreshAsync`（附 2 项回归单测）：等待请求文件已删除**且** `state.json` 的 `UpdatedAtUtc` 晚于触发前快照后再返回（超时 6.5 秒明确报失败，不再弹出假成功），根治点击“刷新读数”与“开始冲高”慢一拍的竞态。
  - [AgentController.cs](src/PowerManager.Agent/AgentController.cs) 与 [AgentAlarmScheduler.cs](src/PowerManager.Agent/AgentAlarmScheduler.cs) 新增事件驱动 `FileSystemWatcher` 监听 `state.json` 变更，在 UI 发起冲高、到达目标写入 `FullSinceUtc` 或回落完毕后立即重算单一 Waitable Timer，并为到期回落触发增加 15 秒防重入冷却。
  - [UiStateFormatter.cs](src/PowerManager.UI/UiStateFormatter.cs) 在实时拔电态将充电电流归零并收紧慢充判定条件，消除拔电后残留旧 `ChargeMa` 造成的“充电电流飙升”错觉与误报；[app.js](src/PowerManager.UI/web/app.js) 为 `refresh()` 增加单调 `refreshSeq` 代际号防止并发刷新乱序覆盖；[BatteryCharge/Program.cs](src/PowerManager.BatteryCharge/Program.cs) 在 EC 采集完成后重读 OS 供电状态与当前时间戳再落盘。
- **EC WMI 采集三级剪枝与复用加速**：
  - 新增 [EcSensorSamplingPlanner.cs](src/PowerManager.Core/Logic/EcSensorSamplingPlanner.cs)（附 5 项单测，单元测试总数增至 102 项）：首次全扫 `0..15` 自发现有效传感器、常规仅扫有效集合（23 → 10 次）、`≤ 60 秒` 高频连续刷新走快路径仅扫最热前 2 路并合并慢变缓存（降至 6 次，降幅 74%）；[MateBookChargeHardwareAdapter.cs](src/PowerManager.Hardware.MateBook/MateBookChargeHardwareAdapter.cs) 复用单条 WMI 实例及入参对象，并移除重复 `03 11` 与未消费调试寄存器。
- **默认竖版窗口与字号舒适度优化**：
  - [WindowWidthAnimator.cs](src/PowerManager.UI/WindowWidthAnimator.cs) 将默认紧凑尺寸由 `720 × 740` 调为更修长的 **`640 × 800`**（最小尺寸 `580 × 680`，展开仍为 `960px`），[styles.css](src/PowerManager.UI/web/styles.css) 放大默认根字号与次级标签可读性（`1rem ≈ 13.4px`），[verify_ui_layout.py](scripts/verify_ui_layout.py) 11 项零滚动条与全高贴底校验全部通过。
- **文档体系拓展与实机端到端门禁（v2 对齐 + v3 蓝图解耦）**：
  - 新增 [verify_e2e_runtime.py](scripts/verify_e2e_runtime.py) 实机端到端验收脚本（校验 `Agent` `AboveNormal` 优先级、`pmctl` 连通性、`Battery-ChargeLimit` 真实消费请求与 `state.json` 落盘耗时、三份错误日志零新增，失败时自动转储 `TaskScheduler/Operational` 事件），并同步更新 [docs/testing.md](docs/testing.md)；修复 [verify_ui_layout.py](scripts/verify_ui_layout.py) 复用宿主 Edge 用户目录导致无头测试触发 Windows `4625` 凭据探测与账户临时锁定的问题（改为隔离临时 `--user-data-dir` + `--inprivate` + `--disable-sync`）。
  - 在 [docs/conventions.md](docs/conventions.md) §五与 [README.md](README.md) 正式确立 `docs/proposals/` 提案目录边界，并新增 [docs/proposals/v3-single-exe-and-hardware-service.md](docs/proposals/v3-single-exe-and-hardware-service.md) 沉淀未来 v3 单 EXE 模块化单体、提权 Hardware Service Broker 与秒级实时折线图的完整架构蓝图。

## v2.4.0 — 2026-12-02（高负载常驻稳定性与诊断日志、UI 全高零滚动条重构与测试文档）
- **高负载常驻可用性（`NFR-05`）**：
  - [install.ps1](install.ps1) 为 `PowerManager-Agent` 与 `Battery-ChargeLimit` 计划任务显式设置 `<Priority>3</Priority>`（`AboveNormal`，取代默认 `BelowNormal`），`AgentController` 启动时校验并记录 `AboveNormal` 进程优先级，避免 CPU 满载跑实验时被普通优先级任务饿死。
  - `AgentSystemActions.TriggerEcTask` 改为后台异步触发，[ScheduledTaskTrigger.cs](src/PowerManager.Platform/Ipc/ScheduledTaskTrigger.cs) 异步等待并在 5 秒超时后终止卡住的 `schtasks.exe` 子进程，彻底消除主消息循环阻塞。
  - [AgentNamedPipe.cs](src/PowerManager.Platform/Ipc/AgentNamedPipe.cs) 升级为 4 路并发监听与读写 5 秒超时，客户端分离连接超时与响应超时（抛出 `AgentResponseTimeoutException`），对端中途断开时自动取消排队请求；[AgentMessageWindow.cs](src/PowerManager.Platform/Win32/AgentMessageWindow.cs) 限制单批消息上限（32 条）防饥饿，并监听 `WM_QUERYENDSESSION`/`WM_ENDSESSION` 记录系统关机退出。
  - [UiBackendService.cs](src/PowerManager.UI/UiBackendService.cs) 区分 `未连接常驻` 与 `常驻响应超时`（`agent_busy`），模式切换首次连接超时时自动拉起计划任务并在 `Ping` 成功后重试一次。
- **故障可诊断日志与持久化加固（`NFR-06`）**：
  - `PowerManager.Agent/Program.cs` 注册全局 `UnhandledException` 与 `UnobservedTaskException` 兜底写入 `agent/error.log`；`agent.log` 记录启动/退出 PID、进程优先级与关机信号；`agent/error.log` 记录慢 IPC（≥ 2s）、管道超时/异常与 EC 触发失败。
  - 新增 `ui/error.log`（`AppPaths.UiErrorLogPath`），记录界面连接失败、响应超时、连接恢复与切换通信错误；`RotatingUtcLogger` 增加 `TryWrite` 隔离磁盘 IO 异常；`AtomicFileStore` 为原子重命名增加退避重试，修复并发读取撞锁与残留 `.tmp` 文件问题。
- **UI 双向自适应、全高撑满与零滚动条重构（`NFR-04`）**：
  - 保留首次默认紧凑单栏（`720px`）与点击“规则与电源模式”平滑宽度展开/收起动画（`720px ↔ 960px`）；修复 `960px` 展开态折叠按钮消失的死锁（仅最大化态隐藏折叠按钮），并恢复手动拉宽至 `>= 880px` 自动展开规则面板与 4 列遥测/同行冲高同步联动。
  - 移除 `ResizeObserver` / `set_content_height`（消除切草稿态导致窗口外框跳动，RPC 契约精简为 9 项）；采用 `clamp()` 双向有界缩放 + `<main height: 100%>` + `.battery-card { flex: 1 }` 纵向撑满窗口，配合 `MinimumSize = 600×680` 实现任意拖拽宽高与最大化下彻底零滚动条、无截断、无上下黑边。
- **文档体系与测试门禁完善**：
  - 在 [docs/requirements.md](docs/requirements.md) 正式确立 `NFR-04` 零滚动条/双向自适应硬约束并新增 `NFR-05`、`NFR-06`（23/23 双向追踪通过）；明确 [docs/ui-design.md](docs/ui-design.md) 仅承载 UI 内部实现设计；新增 [docs/testing.md](docs/testing.md) 沉淀测试分层、自动化门禁与实机/高负载验收清单。
  - [AgentNamedPipeIntegrationTests.cs](tests/PowerManager.Tests/AgentNamedPipeIntegrationTests.cs) 新增响应超时取消与慢客户端隔离测试（单元测试增至 95 项）；[verify_ui_layout.py](scripts/verify_ui_layout.py) 升级为 11 项全高贴底、零滚动条、点击展开/收起与拉宽自动展开校验。

## v2.1.2 — 2026-11-25（边界缺陷修复、UI 交互与语义分组优化、单文档树收敛）
- **核心与交互缺陷修复**：
  - 修复前端进入保持运行草稿时 `0`（直到手动改回）被 `||` 误判回退为 `12` 小时的问题，以及 `set_mode` 失败时仍清空草稿、选中“直到手动改回”后直接点滑条原值不触发切换的边界问题。
  - 修复 CLI 切定时保持运行而 UI 偏好为 `0` 时滑条误显“直到手动改回”的问题（[UiStateFormatter.cs](src/PowerManager.UI/UiStateFormatter.cs) 优先由 `RunUntilUtc - ChangedAtUtc` 推导当前时长）。
  - 修复 [WakeSummaryCoordinator.cs](src/PowerManager.Agent/WakeSummaryCoordinator.cs) 中锁屏标志与待补发 Toast 之间的微小锁竞态。
  - 补齐 `pmctl mode` 用法提示中的 `0` 选项及 `WebRpcBridge` / `ARCHITECTURE.md` 中的 10 项 RPC 计数。
- **UI 体验与代码对齐**：
  - 宽屏（`>= 880px`）与最大化态隐藏规则折叠按钮且不再强行退出最大化；移除最大化态 `vh` 压缩/拉伸字号，全程保持固定基准字号跟随 Windows DPI。
  - 将 6 项电池指标按语义分为 **EC 硬件遥测（4 项：`2×2`/`4×1`）** 与 **Windows 电源模式（2 项：`2×1`）**；模式切换卡片改为语义 `<button role="radio">` 并补齐键盘焦点轮廓；清理 `styles.css` 未使用 Token 并让组件统一消费语义 Token；对齐 `mock.js` 文案与真实后端 `UiStateFormatter`。
- **文档体系收敛**：移除 `src/PowerManager.UI/docs/` 平行三件套，收敛为单一精简文档 [docs/ui-design.md](docs/ui-design.md)；在 [docs/requirements.md](docs/requirements.md) 新增 `NFR-03`、`NFR-04` 并纳入 [docs/design.md](docs/design.md) 与 `verify_doc_traceability.py`（21/21 双向追踪通过）。

## v2.1.1 — 2026-11-25（UI 子系统自治文档三件套、内容驱动窗口与对称布局、保持运行滑条与“直到手动改回”）
- **UI 子系统自治文档（`src/PowerManager.UI/docs/`）**：新增与顶层 `docs/` 严格对称的 `requirements.md`（`UI-01`–`UI-08`）、`conventions.md`（谨慎硬编码、单向尺寸所有权、视觉焦点唯一、安全放弃、空间对称与双门禁验收）与 `design.md`（布局架构、草稿状态机与需求追踪矩阵），同步更新顶层文档导航与契约链接。
- **内容驱动窗口与最大化识别**：移除自由窗口的硬编码业务高度与 `vh` 字号循环，通过 `ResizeObserver` → `set_content_height` RPC 与垂直中心锚点实现对称贴合及切换还原原位，并以 `scrollbar-gutter: stable` 消除点击左右抖动；新增 `window_state` 事件识别最大化态，按视口比例缩放并垂直居中。
- **对称指标网格与布局重构**：将 6 项电池指标改为平级对称卡片（紧凑态 `2 × 3`，宽屏 `>= 880px` 自动重组为 `3 × 2`）；模式卡片 `#runbar` 独立位于底部通栏以消除展开态右侧留白，宽屏下所有滑条受最大宽度约束并与快捷档位同行排布。
- **保持运行草稿确认与“直到手动改回”**：全链路放开保持运行时长至 `1–24` 小时连续整数及 `0`（直到手动改回，更新 `SLP-02` 与 93 项单元测试）；前端采用与临时冲高一致的“滑条 + 快捷档位 + 确认”草稿态，单焦点虚线边框不全局变色，未确认放弃零副作用。
- **自动化布局验收**：新增 `scripts/verify_ui_layout.py`（基于系统 Edge 无头 Blink 引擎），校验 8 组自由/最大化视口的固有高度与零垂直溢出。

## v2.1.0 — 2026-11-25（文档代码地图、核心模块拆分与集成测试加固）
- **顶层架构地图（[ARCHITECTURE.md](ARCHITECTURE.md)）**：新增顶层代码地图、编译期依赖不变量、三条跨进程主链路及按修改场景的最小阅读清单，并在 [README.md](README.md) 与 [docs/conventions.md](docs/conventions.md) 登记职责边界。
- **核心编排与 UI 模块拆分**：
  - `PowerManager.Agent` 从 `AgentController` 抽离出 `AgentSystemActions`（系统副作用与 dry-run）、`AgentAlarmScheduler`（闹钟汇总与冲高回落到期判断）与 `WakeSummaryCoordinator`（离开记录与锁屏暂存补发 Toast）。
  - `PowerManager.UI` 拆出 `UiModels`、`UiStateFormatter`（纯函数视图格式化）、`WebRpcBridge`（JSON-RPC 9 项桥接路由）、`WindowWidthAnimator`（DPI 尺寸与展开动画）及 `EmbeddedWebAssets`（内嵌静态资源拼装与 DWM 深浅色标题栏）；前端 `web/` 拆分为 `index.html`、`styles.css`、`mock.js`、`app.js`，零 Node 构建链，同时保留浏览器直接离线预览与单文件内嵌发布。
- **UI 契约与 IPC 测试补齐**：规范前端 Fluent Design Tokens 与独立离线 Mock 预览；新增 Named Pipe 端到端回环与多客户端并发集成测试（单元测试总数增至 92 项）；补充 `.gitattributes` 统一行尾。

## v2.0.0 — 2026-11-24（C# .NET 10 重写完成并切换至生产）
- **架构与 IPC 落地（[ADR-0006](docs/adr/0006-csharp-architecture-ipc-and-data-dir.md)）**：实现 `PowerManager.Core`、`PowerManager.Platform`、`PowerManager.Hardware.MateBook` 三层共享类库与 `PowerManager.Agent.exe`、`PowerManager.BatteryCharge.exe`、`PowerManager.UI.exe`、`pmctl.exe` 四个独立可执行文件；采用单用户 SID ACL Named Pipe（`UI / pmctl ↔ Agent`）与 `<DataDir>/requests/*.json` 原子白名单请求队列（`→ Battery-ChargeLimit` S4U 计划任务），运行时数据统一迁至 `%LOCALAPPDATA%\PowerManager`。
- **交互与通知完善**：`PowerManager.UI` 基于 WinForms + WebView2 实现单实例防多开、按需刷新 EC 读数、主动睡眠状态提示、系统深浅色标题栏热切换、纯前端本地倒计时与数据目录快捷入口；WinRT Toast 补齐静音（`<audio silent="true"/>`）、`Tag`/`Group` 去重覆盖与圆形图标。
- **发布、验证与切换**：新增统一 Framework-Dependent 发布脚本（`scripts/publish.ps1`）与零 Python 安装脚本（`install.ps1`，支持 `-ImportOriginalFrom` 只读导入 v1 `original.json`）；86 项单元测试与 19/19 需求双向追踪全部通过，实机完成生产切换与模式切换、EC 刷新、合盖诱导睡眠与醒来 Toast 验收。
- **远期规划**：新增 [docs/roadmap.md](docs/roadmap.md) 沉淀高频遥测、自适应调度、电池健康统计、新机型适配与交互式双向 Toast 五项远期演进方向。

## 2026-11-24（文档体系与验证基线重构）
- **独立重构目录**：在 `PowerManager-v2` 中重建清晰的正交文档体系，彻底剥离需求、设计、决策、参考事实与排查历史。
- **区分无时间性与有时间性资料**：将长期有效的硬件/平台事实收拢至 `docs/reference/`（[wmi-ec-interface.md](docs/reference/wmi-ec-interface.md)、[windows-standby-and-toast.md](docs/reference/windows-standby-and-toast.md)）；将带日期的故障案卷归入 `docs/investigations/`。
- **建立决策与规范体系**：沉淀 5 份架构决策记录（`docs/adr/0001`–`0005`，含 C# .NET 10 技术栈选型）、工程与文档边界规范（[docs/conventions.md](docs/conventions.md)）及新机型移植指南（[docs/porting-guide.md](docs/porting-guide.md)）。
- **需求追踪与独立验证脚本**：将需求改为按域前缀编号（`SLP-*` / `PWR-*` / `CHG-*` / `NTF-*` / `NFR-*`），在 [docs/design.md](docs/design.md) 建立需求追踪矩阵，并新增 `scripts/verify_power_boundaries.py`、`scripts/verify_wmi_readonly.py` 与 `scripts/verify_doc_traceability.py`。

## 2026-11-22（事件驱动重写与独立成库）
- **仓库独立**：`battery-charge/` 与 WMI 反编译笔记从原 Config 仓库（`topics/machine/windows/`）迁出独立成库（迁出前历史保留在 Config 仓库 `09bfa6e` 及之前提交）。
- **全面事件驱动化**：废弃旧 `power-mode/` 每 30 秒轮询与 `battery-charge` 每 5 分钟定时触发（同时删除旧计划任务 `PowerManager-ModeWatch`），改为 Win32 电源/会话通知 + 单一 Waitable Timer，WMI 调用由 PowerShell 改为进程内 `comtypes`。
- **功能定型与合屏**：确定“普通 / 保持运行（定时回落）”双模式、禁用电源键、合盖超时 + 休眠兜底、醒来汇总 Toast 通知与电量每变 5% 记录；合并为单一 `ui` 与快捷方式 `PowerManager.lnk`。

## 2026-11-11（WMI 指令确认与任务触发修复）
- 通过反编译 ACPI `WmiTable.aml` 确认 `03 10`（`SBTT`）为真实阈值控制指令，只读不写 `0x12`（恢复充电）与 `0x15`（充电模式）。
- 结案并否决接入自适应充电算法，保留 EC 自身热保护降档。
- 将 `Battery-ChargeLimit` 计划任务改为 S4U 模式并增加开机与唤醒触发器，以应对系统重启后 EC 阈值复位为 `95–100` 的问题。

## 2026-11-08（基础保护原则确立）
- 确立充电保护约束：不提供永久 100% 充电入口，不设手动恢复阈值按钮，日常基准固定为 `75%–80%`。
