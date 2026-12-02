# 测试与验收指南（Testing）

本文档定义 `PowerManager` 的**测试分层、自动化验收门禁、实机与高负载核验清单以及新增测试规范**；需求规格见 [requirements.md](requirements.md)，架构与代码地图见 [ARCHITECTURE.md](../ARCHITECTURE.md)。

---

## 一、 测试分层总览

| 层级 | 工具 / 入口 | 运行条件 | 覆盖目标 |
|---|---|---|---|
| **1. 纯函数单元测试** | `dotnet test PowerManager.sln` | 无硬件依赖、无需管理员 | 策略计算、睡眠/过热/休眠状态机、闹钟规划、醒来摘要、冲高回落、WMI 编解码、JSON Schema 向后兼容 |
| **2. 平台与 IPC 集成测试** | `dotnet test PowerManager.sln`（`AgentNamedPipeIntegrationTests`、`PlatformStorageAndXmlTests`） | 普通用户、本地回环管道 | 单用户 SID ACL 管道回环、4 路并发监听、慢客户端不阻塞、响应超时取消排队、原子存储与日志轮换 |
| **3. UI 布局与交互自动化** | `python scripts/verify_ui_layout.py` | 系统自带 Microsoft Edge（无头模式） | 最小尺寸/默认紧凑/展开 `960px`/拉宽自动展开/窄高窗/最大化共 11 组场景：零滚动条、全高贴底、折叠按钮可见性与点击展开/收起交互 |
| **4. 宿主冒烟测试** | `PowerManager.UI.exe --dry-run --smoke-test` | 普通用户、WebView2 Runtime | 验证内嵌静态资源加载、WebView2 初始化、首帧渲染与 JSON-RPC 往返（退出码 `0`） |
| **5. 文档一致性校验** | `python scripts/verify_doc_traceability.py` | Python 3 | 校验 `docs/requirements.md` 与 `docs/design.md` §七 需求追踪矩阵 100% 双向一致 |
| **6. 实机端到端与高负载核验** | `python scripts/verify_e2e_runtime.py`、`scripts/verify_power_boundaries.py`、`scripts/verify_wmi_readonly.py`、`pmctl status` | 实机（部分需管理员） | `Agent` `AboveNormal` 优先级与连通性、`Battery-ChargeLimit` 真实拉起与 `state.json` 落盘耗时、S0/S3 与 WMI 边界、三份错误日志零新增 |

---

## 二、 提交前必跑自动化门禁

所有代码或文档改动在提交与发布前，须全部通过以下门禁：

```powershell
# 1. 全量编译（0 Warning / 0 Error）
dotnet build PowerManager.sln --nologo -v minimal

# 2. 全量单元与集成测试（当前 102 项）
dotnet test PowerManager.sln --nologo --no-build

# 3. 需求与设计双向追踪校验（当前 23/23）
python scripts/verify_doc_traceability.py

# 4. UI 布局、零滚动条与展开/收起交互校验（当前 11/11）
python scripts/verify_ui_layout.py

# 5. 发布后 UI 宿主冒烟测试（退出码 0）
.\dist\PowerManager.UI.exe --dry-run --smoke-test

# 6. 发布后实机端到端校验（验证 Agent 优先级、pmctl 连通性、Battery-ChargeLimit 真实消费请求与 state.json 更新）
python scripts/verify_e2e_runtime.py
```

### 1. 单元与集成测试套件（`tests/PowerManager.Tests/`）
- `PowerModeCalculatorTests.cs`：普通/保持运行超时参数、Windows 电源模式阈值（50%）、保持运行时长范围（`0` 与 `1–24`h）、电量每变 5% 触发判定。
- `SleepGuardEngineTests.cs`：普通合盖 1 分钟、通勤 32 分钟闲置接管、40 °C 过热与开盖活动跳过、2 分钟休眠兜底与拒绝重试、合盖意外唤醒兜底。
- `WakeAlarmPlannerTests.cs`：单一 Waitable Timer 最早到期时刻汇总与 `> 30s` 冻结判定。
- `WakeSummaryFormatterTests.cs`：事件日志窗口判定（休眠 / 睡眠 / 醒着）、原因过滤（排除 `Reason=20/25`）与附加备注拼装。
- `ChargeDecisionEngineTests.cs`：日常 `75–80%` 与临时冲高 4 种自动回落条件。
- `EcSensorSamplingPlannerTests.cs`：首次全量自发现、常规有效集合扫描、`≤ 60 秒` 快路径最热前 2 路采样与慢变传感器合并。
- `MateBookWmiCodecTests.cs`：`03 10` / `03 11` / `02 0C 15` WMI 指令帧编解码边界。
- `SchemaCompatibilityTests.cs`：`original.json`、`mode.json`、`state.json`、`prefs.json` 跨版本反序列化兼容。
- `PlatformStorageAndXmlTests.cs`：原子写、请求白名单校验与拒绝重解析点、**`WaitForEcStateRefreshAsync` 等待 `state.json` 真实更新与超时返回**、日志轮换、Toast XML 构造。
- `AgentNamedPipeIntegrationTests.cs`：管道正常往返、异常恢复、非法 JSON 容错、顺序与并发客户端、缺失管道超时、**响应超时抛出 `AgentResponseTimeoutException` 并取消服务端排队处理器**、**卡住的慢客户端不阻塞其余监听实例**。

### 2. UI 自动化校验矩阵（`scripts/verify_ui_layout.py`）
基于无头 Edge Blink 引擎与 `mock.js` 审计模式，逐项校验 11 组视口与交互：
- **零滚动条底线**：`scrollHeight <= clientHeight` 且 `main.scrollHeight <= clientHeight`；
- **全高贴底（无上下黑边）**：`.battery-card` 底边距视口底部 `0–28px`（含 `min-580x640`、`compact-640x760`、`tall-640x900`、`max-1440x912`、`max-1920x1040`）；
- **展开/收起交互与宽屏联动**：
  - `click-toggle-expand`：在 `640px` 下点击 `#rules-toggle` 后进入展开态且折叠按钮可见；
  - `drag-wide-920x760-auto`：拉宽至 `>= 880px`（无 `expanded` 参数）时规则面板自动展开且折叠按钮仍可见；
  - `click-toggle-collapse`：展开态点击 `#rules-toggle` 后收起面板；
  - `max-1440x912-run` / `max-1920x1040-draft`：最大化态自动展开且隐藏折叠按钮。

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
