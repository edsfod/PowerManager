# 提案：v3 单 EXE 模块化单体、提权硬件服务与秒级实时遥测架构

- **状态**：`Proposed`（规划中，**尚未实施**）
- **日期**：2026-12-02
- **现行真相源**：当前已落地的 v2 架构见 [ARCHITECTURE.md](../../ARCHITECTURE.md)、[docs/design.md](../design.md) 与 [ADR-0006](../adr/0006-csharp-architecture-ipc-and-data-dir.md)
- **关联路线图**：[docs/roadmap.md](../roadmap.md) §一（高频实时遥测与功耗/多点温度曲线）

> **阅读边界提示**：本文档仅用于沉淀未来 v3 演进蓝图，**不构成当前 v2 版本的验收需求或已生效契约**。真正启动 v3 开发时，应先将关键架构取舍沉淀为 `docs/adr/0007-*.md`（标明取代 `ADR-0006` 中 S4U 任务条款），待代码落地验收后再升格合入 `docs/design.md` 与 `ARCHITECTURE.md`。

---

## 一、 背景与演进动因

v2.5 通过 `WaitForEcStateRefreshAsync`、`FileSystemWatcher`、非提权直读 `BatteryStatus` 与三级 EC 传感器剪枝，已经把“普通权限进程 ↔ 文件队列（`requests/*.json` + `state.json`）↔ S4U 计划任务短进程”这条跨进程接缝上的已知竞态全部补牢。但 v2 架构仍存在三条无法绕过的物理上限：

1. **无法支撑高频实时遥测**：未来若在 UI 中引入秒级温度/功耗折线图，不可能每 1 秒通过 `schtasks` 冷启动一次 `.NET` S4U 进程。
2. **文件接力天然缺少同步错误语义**：`UI / Agent` 通过 `schtasks /Run` 触发提权任务属于单向投递，若提权侧发生 EC 校验异常或写盘失败，调用方只能靠超时感知，无法同步获得结构化错误回执；且 `Agent` 依赖 `FileSystemWatcher` 间接感知冲高状态变更。
3. **产物与部署偏分散**：当前发布目录包含 4 个独立 `.exe`（`Agent`、`BatteryCharge`、`UI`、`pmctl`）与 2 个 Windows 计划任务，安装、迁移目录与日常排障的心智负担偏高。

v3 的核心目标是在**不破坏现有硬件隔离、权限红线与零轮询底线**的前提下，一次性根治跨进程接缝、收敛部署形态，并为秒级遥测与后续功能拓展铺平道路。

---

## 二、 核心架构模式：模块化单体 + 多角色单文件二进制 + 特权分离

v3 将**“代码/部署形态”**与**“运行时进程拓扑”**解耦设计：

1. **代码结构：模块化单体（Modular Monolith）**
   - 保持现有编译期分层类库边界不变：`PowerManager.Core`（纯函数核心、策略表、模型、契约）← `PowerManager.Platform`（通用 Win32/WMI/IPC/持久化）与 `PowerManager.Hardware.<Model>`（机型硬件适配器），以及彼此独立的业务模块类库 `PowerManager.Service`、`PowerManager.Agent`、`PowerManager.UI`（其中仅 `PowerManager.Service` 引用 `Hardware.<Model>`，`Agent` 与 `UI` 仍在编译期严禁接触硬件适配器）。
   - 最顶层 `PowerManager.Host`（生成 `PowerManager.exe`）仅作极薄的启动参数分发入口（不含业务逻辑），从而在单 EXE 形态下依然守住编译期硬件隔离不变量；`Core` 与 `Hardware.MateBook` 现有纯函数与编解码代码无需重写。
2. **部署形态：多角色单文件主程序（Multi-call Binary）**
   - 主程序收敛为单一可执行文件 **`PowerManager.exe`**（`WinExe`，双击无黑框），按启动参数分发到不同角色：
     - `PowerManager.exe`（无参）：启动普通权限桌面 **UI**（内置服务状态引导与一键安装/卸载入口）；
     - `PowerManager.exe --service`：以 **Windows Service** 常驻运行（提权硬件 Broker）；
     - `PowerManager.exe --agent`：以普通用户登录后常驻运行（Session 1 睡眠/电源模式/Toast 调度）；
     - `PowerManager.exe --install` / `--uninstall`：自提权注册或卸载服务、开机自启与快捷方式。
   - **终端 CLI 子系统取舍**：Windows PE 头区分 `WinExe`（GUI）与 `Exe`（Console），`WinExe` 在 PowerShell/CMD 中无法同步阻塞等待与重定向输出（见 [ADR-0006](../adr/0006-csharp-architecture-ipc-and-data-dir.md)）。若仍保留终端命令体验，可保留一个极薄的 `pmctl.exe`（约百 KB）转发 Named Pipe；若彻底放弃 CLI 则可达到严格意义的纯单 EXE。
3. **运行时拓扑：特权分离（Privilege Separation）的 2–3 进程模型**

```text
┌─────────────────────────────────────────────────────────────────────────┐
│ Session 1（当前登录用户，普通权限，不弹 UAC）                              │
│                                                                         │
│  ┌───────────────────────────┐       Named Pipe (Agent)                 │
│  │ PowerManager.exe (UI)     │◄─────────────────────────►┌────────────┐ │
│  │ 按需启动，关窗即释放内存    │                          │PowerManager│ │
│  │ WebView2 + 折线图前端      │                          │ --agent    │ │
│  └─────────────┬─────────────┘                          │ (常驻调度) │ │
│                │                                        └─────┬──────┘ │
└────────────────┼──────────────────────────────────────────────┼────────┘
                 │  Named Pipe (Hardware, 仅限当前用户 SID ACL)  │
                 ▼                                              ▼
┌─────────────────────────────────────────────────────────────────────────┐
│ Session 0（提权 Windows Service，AboveNormal 优先级）                     │
│  ┌───────────────────────────────────────────────────────────────────┐  │
│  │ PowerManager.exe --service（极薄提权硬件 Broker）                   │  │
│  │ • 独占 WMI/EC 连接（单通道串行，零进程竞争）                        │  │
│  │ • 充电阈值保护 + 冲高状态机 + 崩溃恢复备份（state.json）            │  │
│  │ • 按需高频采样器 + 内存环形缓冲区（仅在有订阅者时启动，无订阅零轮询） │  │
│  └───────────────────────────────────────────────────────────────────┘  │
└─────────────────────────────────────────────────────────────────────────┘
```

**严禁打破的安全与系统边界**：
- **提权二进制必须落在只读受保护目录**：提权 Windows Service 指向的 `PowerManager.exe` 及依赖 DLL **严禁直接指向桌面或普通用户可写的开发目录**，安装时必须部署至仅 `Administrators` / `SYSTEM` 可写的受保护路径（如 `C:\Program Files\PowerManager\`），杜绝低权限进程篡改二进制引发无 UAC 本地提权。
- **严禁把 WebView2 UI 合并进管理员进程**：渲染器提权安全面过大，且破坏桌面拖放与 UAC 隔离。
- **严禁把 `Agent` 合并进 Session 0 服务**：`PowerSetUserConfiguredAC/DCPowerMode`、桌面交互 Toast 通知与会话锁屏/解锁感知均强绑定当前登录用户的 Session 1 令牌。
- **提权 Pipe 严禁暴露原始字节、路径或命令透传**：只暴露强类型业务白名单 RPC，拒绝远程网络客户端（`PIPE_REJECT_REMOTE_CLIENTS`），所有阈值/时长参数在服务端强制二次校验。

---

## 三、 提权硬件服务 Broker 详细设计

### 1. Named Pipe 契约（`\\.\pipe\PowerManager.Hardware`）
- **访问控制（ACL）**：沿用并强化现有 [AgentNamedPipe.cs](../../src/PowerManager.Platform/Ipc/AgentNamedPipe.cs) 的安全管道构造——安装时记录授权用户 SID，管道启用 `PIPE_REJECT_REMOTE_CLIENTS` 且仅允许 **该用户 SID + `Administrators` + `LocalSystem`** 本地连接，拒绝其他本地账户与任何网络访问。
- **并发与超时**：4 路并发监听、读写 5 秒超时、客户端分离连接超时与响应超时，请求入队后由单一硬件工作线程串行访问 EC（彻底避免 ACPI `WMAA` 并发竞争）。
- **白名单 RPC 方法**：

| 方法 | 调用方 | 职责与返回 |
|---|---|---|
| `ping` | UI / Agent / pmctl | 健康检查、返回服务 PID、版本与当前有效传感器列表 |
| `get_snapshot` | UI / Agent / pmctl | 立即返回内存最新 `ChargeStateSnapshot`（零磁盘读、零 EC 阻塞） |
| `refresh_now` | UI / Agent / pmctl | 触发一次实时 EC 采集并**同步返回**最新快照或结构化错误（彻底消灭文件等待与假成功） |
| `request_boost` | UI / pmctl | 校验白名单边界，立即写 `03 10` + 校验 `03 11` + 更新冲高状态并**同步返回**结果；同时通知已订阅的 `Agent` 重算闹钟 |
| `enforce_thresholds` | Service 内部 / Agent | 校验并恢复 `75%–80%` 或执行冲高到期回落 |
| `subscribe_telemetry` / `get_history` | UI（折线图打开时） | 拉取内存环形缓冲区的近期时间序列（如最近 5 分钟每秒采样点），并在订阅存活期间按需开启高频采样 |

### 2. 分频采集与“无订阅零轮询”约束（兼容 `NFR-01`）
- **单通道串行 + 复用 WMI 实例**：服务启动时全扫 `0..15` 发现有效传感器（MateBook 14 2024 为 7 路），并保持单一复用的 `OemWMIMethod` 实例与入参对象（异常断开时自动重连）。
- **空闲常态（无 UI 实时曲线订阅）**：**严格零轮询**！仅响应开机/休眠恢复（`SERVICE_CONTROL_POWEREVENT`）、插拔电（`PBT_APMPOWERSTATUSCHANGE`）、或 `Agent`/`UI` 的按需 RPC。
- **实时曲线激活态（UI 窗口可见且开启曲线视图，带心跳/断连自动停止）**：
  - **高频通道（每 1–2 秒）**：仅采 4 个核心寄存器——最热核心传感器（`0` 号 CPU）、电池 NTC（`02 0C 15`）、整机功耗（`02 05 00`）、充电芯片电流（`02 0D 00`），配合无提权 `BatteryStatus` 充放电瓦数，单轮耗时 ~250–300 ms；
  - **低频通道（每 15–30 秒）**：补充刷新其余慢变板载传感器与 `03 11` 阈值健康校验；
  - **环形内存缓冲（Ring Buffer）**：内存中保留固定点数（例如 300 点 ≈ 5 分钟），**不落盘**，关闭 UI 窗口或超过心跳租约（如 10 秒）后立即停采并释放采样定时器。

### 3. `state.json` 职责降级
- 不再作为 `UI / Agent ↔ 硬件任务` 的实时通信总线；
- 仅在冲高状态变更、阈值写回与周期检查点时原子落盘，用于**重启/崩溃后的冲高状态机恢复**（`FullSinceUtc`、`ReachedTarget`、`DeadlineUtc`）。

---

## 四、 未来拓展性边界：何时加模块 vs 何时加进程

v3 采用“按边界固定进程数，按功能在进程内加模块”的演进策略，避免每加一个功能就增加新的 `.exe` 与 IPC 接缝：

| 未来功能（见 [roadmap.md](../roadmap.md)） | 拓展方式 | 归属进程 / 模块 |
|---|---|---|
| **秒级温度/功耗折线图** | 进程内加模块 | `Service`（分频采样器 + 环形缓冲）+ `UI`（前端折线图组件） |
| **电池健康度与充放电历史统计** | 进程内加模块 | `Core`（只读统计分析器）+ `UI` / `pmctl`（展示视图） |
| **交互式双向 Toast 通知** | 进程内加模块 | `Agent`（COM Activator / 协议回调处理）+ `Platform` |
| **自适应睡眠/温控策略** | 进程内加模块 | `Core`（纯函数策略引擎）+ `Agent`（事件驱动调度） |
| **接入其他品牌 Windows 笔记本** | 替换/新增类库 | 新增 `PowerManager.Hardware.<Model>` 注入 `Service` |
| **独立可复用的桌面 UI 壳** | 抽离共享类库 | 抽离 `PowerManager.DesktopHost` 供其他轻量工具复用 |

**只有跨越以下 3 条硬边界时，才允许引入新进程（并仍优先通过 `PowerManager.exe --<role>` 复用同一二进制）**：
1. **安全权限域不同**（提权硬件访问 vs 普通用户交互）；
2. **生命周期显著不同**（24 小时常驻几 MB 后台 vs 按需启停的百 MB WebView2 界面）；
3. **强故障隔离需求**（例如引入实验性第三方底层驱动插件，必须保证其崩溃不波及主睡眠保护与充电限位）。

---

## 五、 安装目录、数据权限与发布运维策略

1. **受保护安装目录与服务账户最小权限**：
   - 生产服务必须由 `--install` 部署至受保护的只读目录（默认 `C:\Program Files\PowerManager\`，仅 `Administrators` / `SYSTEM` 可写，普通用户与沙箱进程只读），与仓库开发输出目录 `dist/` 物理分离；
   - `ADR-0007` 阶段须实机核验 `OemWMIMethod.OemWMIfun` 所需的最低服务账户权限（若必须使用 `LocalSystem`，则必须同时满足受保护安装目录、严格单用户 SID Pipe ACL 与白名单 RPC 三重防线）。
2. **数据目录与跨账户 ACL**：
   - 服务运行在 Session 0 时，不依赖 `%LOCALAPPDATA%` 环境变量自动展开：若沿用用户数据目录，须通过显式 `--data-dir` 与 `--owner-sid` 并保持一致 ACL；更推荐将硬件服务持久态与日志放入 `C:\ProgramData\PowerManager\`（服务读写、授权用户只读），仅将 `ui/prefs.json`、`agent/` 与 `webview2/` 留在 `%LOCALAPPDATA%\PowerManager\`。具体切分在 `ADR-0007` 中拍板。
3. **升级与发布流（解决停服锁文件摩擦）**：
   - 生产升级流由提权 `--install` / `scripts/deploy.ps1` 统一执行：`Stop-Service` 释放文件锁 → 原子同步到 `C:\Program Files\PowerManager\` → `Start-Service`；
   - 开发调试期支持 `--console` / `--dry-run` 直接前台运行服务逻辑，无需每次重装或启停系统服务。
4. **优先级与恢复策略**：
   - `Service` 启动后同样设置 `ProcessPriorityClass.AboveNormal`，配置 Windows Service 失败恢复策略（前 3 次失败 10 秒/30 秒/60 秒自动重启），延续 `NFR-05` 高负载防饿死底线。

---

## 六、 v2 → v3 分阶段迁移路径

建议分 4 个独立可验收的里程碑推进，每阶段保持主干可编译、全单测通过：

1. **Phase 0（决策定稿）**：撰写 `docs/adr/0007-v3-hardware-service-and-single-exe.md`，敲定服务账户、数据目录 ACL 与 `pmctl.exe` 保留策略，并将 `ADR-0006` 对应条目更新为 `Superseded`。
2. **Phase 1（Hardware Service 外壳替换）**：新增 `PowerManager.Service` 宿主封装现有 `ChargeDecisionEngine` 与 `MateBookChargeHardwareAdapter`，上线 `\\.\pipe\PowerManager.Hardware` 同步 RPC；`Agent` 与 `UI` 切到 Pipe 调用，移除 `requests/*.json`、`WaitForEcStateRefreshAsync`、`FileSystemWatcher` 与 `Battery-ChargeLimit` 计划任务。
3. **Phase 2（单 EXE 收敛与自安装）**：引入统一入口 `PowerManager.exe`（`--service` / `--agent` / `--install` / 无参 UI），提供无损迁移逻辑保留 v2 用户的 `original.json`、`history.log` 与 `ec.log`。
4. **Phase 3（秒级实时折线图）**：在 `Service` 中启用按需订阅高频采样与内存环形缓冲，在 `UI` 中落地轻量零依赖 SVG/Canvas 实时功耗与多点温度折线图（延续零 Node 构建链与零滚动条底线），随后将最终设计升格合入 `docs/design.md`、`docs/ui-design.md` 与 `ARCHITECTURE.md`，并将本提案标记为 `Implemented`。
