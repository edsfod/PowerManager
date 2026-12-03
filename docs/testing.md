# 测试与验收指南（Testing）

本文档定义 `PowerManager` 的**测试分层、自动化验收门禁、实机与高负载核验清单以及新增测试规范**；需求规格见 [requirements.md](requirements.md)，架构与代码地图见 [ARCHITECTURE.md](../ARCHITECTURE.md)。

---

## 一、 测试分层总览

| 层级 | 工具 / 入口 | 运行条件 | 覆盖目标 |
|---|---|---|---|
| **1. 纯函数与 UI 后端单元测试** | `dotnet test PowerManager.sln` | 无硬件依赖、无需管理员 | 策略计算、睡眠/过热/休眠状态机、闹钟规划、醒来摘要、冲高回落、EC 采样规划、WMI 编解码、JSON Schema 兼容、UI 视图格式化/RPC 桥接与生产产物剥离验证 |
| **2. 平台与 IPC 集成测试** | `dotnet test PowerManager.sln`（`AgentNamedPipeIntegrationTests`、`PlatformStorageAndXmlTests`） | 普通用户、本地回环管道 | 单用户 SID ACL 管道回环、4 路并发监听、慢客户端不阻塞、响应超时取消排队、原子存储、`WaitForEcStateRefreshAsync` 与日志轮换 |
| **3. UI 几何、稳定度与语义配色矩阵** | `python scripts/verify_ui_layout.py` | 系统自带 Edge（单实例隔离 CDP） | 消费 C# 真实 `UiStateView` JSON + `scripts/ui_layout_audit.js`，以 `WindowWidthAnimator.cs` 尺寸常量为单一来源，在**浅/深双主题**下执行 6 视口 × 10 状态（含 `boost+slow`、`run+forced+boost`）+ 双主题语义配色分离 + 9 项交互状态机（共 131 项）校验：零溢出/重叠/压扁、内部间距防撕裂、冲高跨状态零跳动、Toast 非遮挡与草稿零 IPC，失败自动截屏 |
| **4. 真实 WebView2 宿主审计** | `PowerManager.UI.exe --dry-run --smoke-test --smoke-audit-script scripts/ui_layout_audit.js` | 普通用户、WebView2 Runtime | 在真实 WinForms 边框、系统 DPI 与 WebView2 渲染下验证资源加载、RPC 往返及默认/草稿/主动睡眠态几何不变量（退出码 `0`） |
| **5. 文档一致性校验** | `python scripts/verify_doc_traceability.py` | Python 3 | 校验 `docs/requirements.md` 与 `docs/design.md` §七 需求追踪矩阵 100% 双向一致 |
| **6. 实机端到端与高负载核验** | `python scripts/verify_e2e_runtime.py`、`scripts/verify_power_boundaries.py`、`scripts/verify_wmi_readonly.py`、`pmctl status` | 实机（部分需管理员） | `Agent` `AboveNormal` 优先级与连通性、`Battery-ChargeLimit` 真实拉起与 `state.json` 落盘耗时、S0/S3 与 WMI 边界、三份错误日志零新增 |

---

## 二、 提交前必跑自动化门禁

通过统一分层测试入口一键执行（发布前须跑通 `--tier full`）：

```powershell
# 快速层（编译 + 142 项 xUnit + 23/23 文档追踪）
python scripts/test_all.py --tier fast

# UI 层（fast + 131 项双主题 UI 几何/稳定度/配色/交互矩阵 + 真实 WebView2 宿主布局审计）
python scripts/test_all.py --tier ui

# 全量发布层（ui + 实机端到端 verify_e2e_runtime.py；需先运行 scripts/publish.ps1）
python scripts/test_all.py --tier full
```

### 1. 单元与集成测试套件（`tests/PowerManager.Tests/`，当前 142 项）
- `PowerModeCalculatorTests.cs`：普通/保持运行超时参数、Windows 电源模式阈值（50%）、保持运行时长范围（`0` 与 `1–24`h）、电量每变 5% 触发判定。
- `SleepGuardEngineTests.cs`：普通合盖 1 分钟、通勤 32 分钟闲置接管、40 °C 过热与开盖活动跳过、2 分钟休眠兜底与拒绝重试、合盖意外唤醒兜底。
- `WakeAlarmPlannerTests.cs`：单一 Waitable Timer 最早到期时刻汇总与 `> 30s` 冻结判定。
- `WakeSummaryFormatterTests.cs`：事件日志窗口判定（休眠 / 睡眠 / 醒着）、原因过滤（排除 `Reason=20/25`）与附加备注拼装。
- `ChargeDecisionEngineTests.cs`：日常 `75–80%` 与临时冲高 4 种自动回落条件。
- `EcSensorSamplingPlannerTests.cs`：首次全量自发现、常规有效集合扫描、`≤ 60 秒` 快路径最热前 2 路采样与慢变传感器合并。
- `MateBookWmiCodecTests.cs`：`03 10` / `03 11` / `02 0C 15` WMI 指令帧编解码边界。
- `SchemaCompatibilityTests.cs`：`original.json`、`mode.json`、`state.json`、`prefs.json` 跨版本反序列化兼容。
- `PlatformStorageAndXmlTests.cs`：原子写、请求白名单校验与拒绝重解析点、`WaitForEcStateRefreshAsync` 等待 `state.json` 真实更新与超时返回、日志轮换、Toast XML 构造。
- `AgentNamedPipeIntegrationTests.cs`：管道正常往返、异常恢复、非法 JSON 容错、顺序与并发客户端、缺失管道超时、响应超时抛出 `AgentResponseTimeoutException` 并取消服务端排队处理器、卡住的慢客户端不阻塞其余监听实例。
- `UiBackendAndFormatterTests.cs` + `UiFixtureFactory.cs`：拔电电流归零与 `slow` 保护、实时 `BatteryStatus` 覆盖缓存、回落/手动取消原因翻译、保持运行定时/不限时/过期格式化、`--dry-run` 请求隔离（含 `CancelBoost`）与回环管道读写、`WebRpcBridge` 10 项路由、生产 HTML 剥离 `mock.js` 与测试代码验证，以及基于真实 `PowerPolicy` + `UiStateFormatter` 导出 UI 布局测试所需的 `UiStateView` JSON 快照。
- `AgentOrchestrationTests.cs`：`AgentAlarmScheduler` 冲高达标检测（含 `96%–99%` 非 5% 步进目标）、到期回落判定、15 秒冷却钳位与冻结检测；`WakeSummaryCoordinator` 初始锁屏态暂存与短离开过滤；`AgentController` 干跑模式完整 Named Pipe IPC 生命周期与优雅退出。
- `BatteryChargeAndCliTests.cs`：`BatteryCharge` 队列 `Boost`/`CancelBoost` 优先级解析与干跑/互斥参数校验；`pmctl` 各子命令（`paths` / `boost` / `boost cancel` / `restore-original` / 非法参数退出码）验证。

### 2. UI 几何、稳定度、配色与交互矩阵（`scripts/verify_ui_layout.py` + `scripts/ui_layout_audit.js`）
采用**生产/测试分离**与**单一数据源**设计（仅检查“零溢出/零重叠”无法防止卡片折叠撕裂出大块空白、冲高跳动、Toast 遮挡或全页同色等问题，因此必须叠加以下正向布局与视觉不变量）：
- **单一数据源**：状态 JSON 由 `UiFixtureFactory` 经真实 C# `PowerPolicy` + `UiStateFormatter` 序列化产出，通过 CDP 注入的 `window.chrome.webview` JSON-RPC stub 直接驱动 `app.js` 生产链路（不经过 `mock.js`）；视口边界直接解析自 `WindowWidthAnimator.cs`，通过 CDP `Emulation.setDeviceMetricsOverride` 精确设定客户区尺寸。
- **双主题笛卡尔积矩阵 + 配色断言 + 交互状态机（当前 131 项）**：覆盖 **浅色 + 深色双主题** × 6 组视口（最小、默认紧凑、窄高、拉宽自动展开、展开态、最大化）× 10 种状态（`normal`、`run`、`draft`、`boost`、`boost+slow`、`forced`、`run+forced`、`run+forced+boost` 最满组合、`slow`、`offline`），叠加双主题语义配色角色分离断言及 9 项交互（展开/收起切换、普通→保持运行草稿/不限时/确认、保持运行→普通草稿零 IPC 取消与确认、保持运行改时长草稿、原地发起冲高与非遮挡 Toast、冲高中原地调整参数草稿/放弃/覆盖、冲高中内联二次确认取消、常驻离线启动入口）。
- **硬不变量（由 `scripts/ui_layout_audit.js` 与 `scripts/verify_ui_layout.py` 统一执行，Edge 矩阵与 WebView2 `--smoke-test` 共用）**：
  - 根容器与所有可见内部容器均无横/纵向溢出，且直接子元素不得越过父容器边界（杜绝 `min-height: 0` 掩盖内部溢出）；
  - 垂直堆叠链、跨区边界（遥测底部与 `hr`/冲高区）及网格/按钮组内兄弟元素严禁边界盒重叠；
  - **全高铺满与内部间距防撕裂（`CARD_BOTTOM_DEAD_SPACE` / `EXCESSIVE_VERTICAL_GAP`）**：`.battery-card` 底部到 `#boost-foot` 死区不得超过 `34px`（确保紧凑、宽屏与最大化全屏均纵向铺满），且 `.battery-top` / `.battery-card` / `#boost-section` 内部相邻块间距不得超过上限（紧凑/最小视口 `<= 44px`，高/最大化视口 `<= 54px`）；
  - **跨状态纵向稳定度（`BOOST_LAYOUT_SHIFT`）**：`normal` 切换至 `boost` / `boost+slow` 时，`#pct` / `.meter` / `.telemetry-stats` / `.pm-stats` 的 Y 坐标漂移不得超过 `14px`；
  - **Toast 非遮挡（`TOAST_OCCLUSION`）**：可见 Toast 不得超出视口或与顶栏、卡片、冲高状态文案、操作按钮边界盒相交；
  - **语义配色分离**：普通 vs 保持运行边框色、日常 `75–80%` vs 冲高区间色、只读电源模式 vs 主按钮色、危险确认按钮 vs 冲高主按钮色、主动睡眠告警 vs 保持运行色均须严格不同；
  - 进度条 `.meter`（`>= 5.5px`）、所有可见按钮/档位/滑条/卡片不得被压扁或超出视口，且全高贴底无大黑边；
  - 任意用例失败自动保存复现 PNG 截图到 `var/ui-audit-failures/`；`--screenshots <dir>` 必导出 `normal`、`run`、`draft`、`boost`、`boost+slow`、`run+forced+boost`（含浅/深双主题）关键状态图供目视复核。

---

## 三、 实机与高负载验收清单

涉及计划任务、常驻调度、硬件 WMI 或发版时，在实机核验以下项目：

1. **计划任务与进程优先级（`NFR-05`）**：
   - 运行 `install.ps1` 后核验 `PowerManager-Agent` 与 `Battery-ChargeLimit` 的 `Settings.Priority` 均为 **`3`（`AboveNormal`）**，可执行路径指向 `dist/`；
   - 核验正在运行的 `PowerManager.Agent.exe` 的 `PriorityClass == AboveNormal`（`BasePriority == 10`）。
2. **高负载切换与诊断日志（`NFR-05`、`NFR-06`）**：
   - 在 CPU 满载场景下执行 `pmctl status` 与 UI 模式切换，确认响应及时、不因后台触发 `Battery-ChargeLimit` 而阻塞；
   - 核验 `%LOCALAPPDATA%\PowerManager\agent\agent.log` 包含启动 `pid`、`Agent process priority: AboveNormal` 与 `entering event loop`；
   - 故障排查路径：
     - `agent\error.log`：慢 IPC（`>= 2s`）、管道超时/异常、EC 触发超时与全局未捕获崩溃堆栈；
     - `ui\error.log`：连接常驻失败、响应超时、连接恢复与切换通信错误；
     - `battery-charge\error.log`：EC 读写或状态持久化异常。
3. **硬件与系统边界（独立脚本）**：
   - `python scripts/verify_power_boundaries.py check-s3`：确认现代待机与 S3 边界；
   - `python scripts/verify_wmi_readonly.py`：只读核验 `BatteryStatus` 与（管理员下）EC 传感器读数。
4. **UI 目视与实时交互核验**：
   - 首次打开为修长竖版紧凑单栏（`640 × 800`）；点击“规则与电源模式”平滑展开至 `960px`，再点平滑收回至 `640px`；
   - 上下拉动窗口边界时内容平滑缩放并始终撑满窗口，拉至最小尺寸不乱挤、无滚动条；
   - 拉宽超过 `880px` 自动展开规则面板与 4 列遥测，最大化铺满窗口且隐藏折叠按钮；
   - 前台打开窗口时插拔电源，确认 ~1 秒内自动刷新电源模式高亮与实时充/放电功率（拔电时充电电流立即归零），点击“刷新读数”一次即返回最新 EC 读数。

---

## 四、 新增与修改测试的规范

1. **改行为必补测试**：修复 bug 或新增交互/并发能力时，必须在对应测试层补充回归用例（例如 UI 断点或按钮交互改动必须补入 `verify_ui_layout.py`；IPC/超时/并发改动必须补入 `AgentNamedPipeIntegrationTests.cs`）。
2. **严禁污染生产数据**：单元测试与 `--dry-run` 验证必须使用临时目录或独立 `--pipe-name`，禁止读写 `%LOCALAPPDATA%\PowerManager` 或修改真实 Windows 电源方案。
3. **测试失败不得绕过**：若布局校验或单元测试失败，必须定位并修复根因，严禁放宽零滚动条底线或删除失败断言。
