# PiUnityAgent

> **Unity 游戏 AI mod 的类 pi 底座** —— 让 AI mod 只写自己的业务，不用再关心底层。

- **参照物**：[pi](https://github.com/earendil-works/pi) 的 `pi-ai` + `pi-agent-core` + `coding-agent` 的 core（**不搬** TUI / CLI / bash 外壳）
- **语言 / 生态**：纯 C#，**不依赖 Node / Python 运行时**
- **目标框架**：`Ai` / `Core` / `Runtime` = `netstandard2.1`（Unity 2021.2+）；`Hosts` = `netstandard2.1`（C# 9）；`Hosts.Net8` = `net8.0`
- **状态（2026-12-17）**：`Ai` / `Core` 已对齐上游 v1.8；**P5 十阶段（P5.0–P5.9）+ P6 工作区与文件工具全部收口**——`dotnet build` 0 警告 0 错误，全仓 **2142** 测试全绿（Ai 1234 / Core 98 / Runtime 775 / Probe 5 / Hosts 26 / Hosts.Net8 4）；`Runtime` 92 源文件；`DECISIONS` 402 条（v1.50）；Unity 真机验收：5 个编辑器（2021.3 / 2022.3 原版 / 团结 2022.3 / 6000.3 / 6000.6）× Mono/IL2CPP × **真实模型 API** 各跑 T1–T10，**9 格 10/10**，2021.3 IL2CPP 6/10（Unity 2021.3 AOT 已知限制，非框架缺陷）

---

## 一、一句话定位

游戏 mod 作者想做一个 AI 助手 / NPC / 叙事导演时，不应该从零实现：

- LLM 多 provider 调用与流式
- agent 循环与工具调用
- 会话持久化与上下文压缩
- 技能 / 案例 / 提示词的按需加载
- 扩展注册与生命周期
- Unity 主线程与游戏 API 的桥接

这些统一放进这个底座；mod 只写「我是谁、我能读什么、我能改什么、我的提示词是什么」。

---

## 二、不是什么

- **不是 pi 的 C# 翻译**（但要分清「搬 core」和「不搬外壳」）：
  - **搬**：`pi-ai`（→ `Ai`）、`pi-agent-core`（→ `Core`）、`coding-agent` 的 **core**（`agent-session.ts` 的 75 个公开成员 → 我们 55 个、11 种 entry、24 种事件、压缩与扩展形状 → `Runtime`）。
  - **不搬**：`coding-agent` 的**产品外壳**——TUI / CLI / bash / powershell / 编辑工具 / package manager / MCP / **JS 扩展宿主**（IL2CPP 不支持运行时加载程序集）。
  - **`Pi.NET` 的 `Pi.CodingAgent`** 是上述 core 的 C# 版；`docs/02` 实测过：net8.0 可用、netstandard2.1 全量移植不划算（约 256 个错误）。P5 期间只借它看「某个机制怎么用 C# 写」，不照搬类组织。
  - 判据见 [`docs/32-构建期判据链`](docs/32-构建期判据链.md)（借鉴纪律与四问闸门）。
- **不是某个具体 mod**：说书人、药老、NPC 对话 mod 都是它的上层扩展。
- **不是服务器框架**：面向游戏内 / 游戏旁的 mod 分发，不是云端 agent 平台。
- **不是「全能 agent」**：没有 shell（命令经 mod 的 `ICommandRunner` 转发）；默认不开放任意路径（文件工具锁在虚拟根 `/skills` `/lore` `/work`）；游戏写操作要求白名单 + 回读 + 幂等。

---

## 三、分层

```
┌──────────────────── 扩展层（各 mod 自己的业务，只依赖接口）────────────────────┐
│   ITool / IToolGuard / IExtension / IContextSection / ICompactionStrategy ...      │
└──────────────────────────────────▲────────────────────────────────────────────────┘
                                   │ 只依赖 Runtime 公开面（mod 实现面 9 个）
┌──────────────────────────────────┴────────────────────────────────────────────────┐
│  宿主适配器（Hosts / Hosts.Net8 / Hosts.Unity）                                      │
│  ├─ HostCore：IFileStore · IMainThread · ISnapshotSource · IFramePumpHost · 工作区根  │
│  ├─ Net8Host：HttpClient SSE + 凭据保护（Windows DPAPI）                              │
│  └─ UnityHost 纯核 + Hosts.Unity 胶水：UnityWebRequest SSE、MonoBehaviour 帧泵、      │
│     persistentDataPath、主线程编组                                                 │
└──────────────────────────────────▲────────────────────────────────────────────────┘
                                   │ 引用
┌──────────────────────────────────┴────────────────────────────────────────────────┐
│  PiUnityAgent.Ai + Core + Runtime（netstandard2.1，纯逻辑，可单测）                    │
│  消息 / 流式事件 / provider+鉴权 · Agent Loop · 会话树 / 11 种 entry / 事件分发        │
│  · 上下文装配与压缩 · 扩展 19 成员 / 6 拦截点 · 模型控制与工具 · 写保护 / 重试 / 看门狗 │
│  · 内置文件工具 read / ls / grep / find / write / run_command · 加密凭据 · 会话轮转    │
└─────────────────────────────────────────────────────────────────────────────────────┘
```

- **Core 是类库，不是进程**；「在下方」指依赖方向。
- 主流 Unity 游戏只用一个 Unity 宿主；太吾绘卷因 mod 框架特殊，多一个 .NET 8 宿主（前端 Master / 后端 Slaver，管道 RPC——双进程 RPC 属路线阶段 4，尚未实现）。
- 同一份 Core 编译进两个宿主；双宿主是部署拓扑，不是框架假设。
- **通讯层**：`Ai` 只依赖自有的 `FetchFunction` 端口；`third_party/UnityLlmTransport`（vendored）作为实现由 Hosts 消费，`Ai` 不直接依赖。详见 [`docs/07-通讯层集成契约`](docs/07-通讯层集成契约.md)。

---

## 四、主要能力一览

**P0（底座必需品）已全部有落点**：统一消息 / 流式事件、provider 抽象（OpenAI-compatible + Anthropic）、Agent Loop、工具注册与执行（含主线程工具编组）、会话持久化（JSONL append-only + 11 种 entry + 会话树 / 分叉）、上下文压缩、技能按需加载（虚拟根 + `read`）、重试降级与看门狗、纯逻辑可单测。

**P1 / P2 现状**：

| 档 | 能力 | 现状（2026-12-17） |
|---|---|---|
| P1 | 扩展生命周期 | ✅ `IExtension` / `IExtensionHost` 19 成员（8 注册面 + 1 订阅 + 6 拦截点 + 3 原语 + 1 只读） |
| P1 | token 估算 / 预算 | ✅ 估算 + 压缩阈值（`TokenEstimator`、自动压缩） |
| P1 | JSON Schema 防幻觉 | ✅ 工具 schema 校验 + R16 重复调用拦截（`IExactToolRepeatPolicy`） |
| P1 | 多 agent 编排 / provenance | ❌ 未做 |
| P2 | 多模态 | 🟡 `read` 图片 → `ImageContent`（入口已通） |
| P2 | 可观测性 | 🟡 `Diagnostics` 8 字段 / `SessionStats` / `CrashLog` / `AssemblyTrace` |
| P2 | RAG / 向量、本地模型 | ❌ 未做 |

硬约束见 [`docs/00-项目定位与边界`](docs/00-项目定位与边界.md)。

---

## 五、Unity 真机验收（2026-12-17）

`tests/unity-verify/`（不进 slnx / `dotnet build`）是 Unity 真机验收资产与结果留档：DLL + UWR 源码 + `PiUnityHostBehaviour.cs` + `VerifyRunner`（T1–T10）+ `RealGatewayTransport` + `VerifyBuild`（Mono / IL2CPP）。

真实模型 API（`deepseek-v4.1-flash`）下，5 个编辑器 × Mono/IL2CPP = 10 个 Win64 Player 各跑 T1–T10：

| 编辑器 | 版本 | Mono | IL2CPP |
|---|---|---|---|
| Unity 2021.3 | `2021.3.45f1c2` | **10/10** | **6/10** ⚠️ T4/T5/T7/T10（Unity 2021.3 AOT 引擎限制） |
| Unity 2022.3（原版） | `2022.3.62f3c1` | **10/10** | **10/10** |
| 团结引擎 1.11.3 | `2022.3.62t20` | **10/10** | **10/10** |
| Unity 6 | `6000.3.28f1` | **10/10** | **10/10** |
| Unity 6 | `6000.6.8f1` | **10/10** | **10/10** |

- **T1–T10 覆盖**：IL2CPP 下 `ITool.ReconcileAsync` DIM 可用；`PiUnityHostBehaviour` 挂载 + `persistentDataPath` 落盘 + 事件经 `behaviour.Update → Host.Pump()` ≤1 帧送达主线程；域 B 主线程工具经帧泵在 Update 线程执行；**UWR 真流式**（真实 API 首 partial 0.56–1.08s vs 总 2.9–10.5s，非整块缓冲）；run 期 `WaitingMainThread` 可观察（帧推进 137–237）；`AbortAsync`（16–17ms）；`SetWorldAsync` 换档；`Destroy` 停泵 + `DisposeAsync`；四个程序集无 `UnityEngine` 引用（D-012）；**T10**：模型调内置 `write` → `read` `/work/real_note.md` 的**真磁盘闭环**。
- **2021.3.45f1 IL2CPP 6/10 的已知限制**：`System.Text.Json` 反射元数据需要 `JsonPropertyInfo<Nullable<ModelThinkingLevel>>`，Unity 2021.3 IL2CPP 不为这种「反射创建的可空值类型闭合泛型」生成 AOT 代码（报 `no ahead of time (AOT) code was generated`）。试过 `OptimizeSpeed` 与 `link.xml` 均无效；同一套 DLL 在 2021.3 Mono 与 2022.3 / 6000.x 的 IL2CPP 全过——**判为引擎限制，不是 PiUnityAgent 缺陷**。
- Mock SSE 的 9/9（团结引擎 Mono + IL2CPP）与十份真实 API 结果都留在 `tests/unity-verify/results/`；复跑步骤见 [`tests/unity-verify/README.md`](tests/unity-verify/README.md)。Unity 接入见 [`src/PiUnityAgent.Hosts.Unity/README.md`](src/PiUnityAgent.Hosts.Unity/README.md)。

---

## 六、快速开始

```bash
# 构建（0 警告 0 错误）
dotnet build -v q --nologo

# 全仓测试（2142）
dotnet test --nologo
```

- **示例**：[`samples/`](samples/README.md) 有 L1–L3 三件可复制成品（只实现 `ITool` 的查询工具 / `IExtension` 工具策略拦截 / 流式 UI 投影 starter）——复制子目录即可，只依赖 `PiUnityAgent.Runtime`。另有开发期样例 D1 ToolDebugBridge（外部脚本经本地 hub 的出站 WS 直调会话工具 / 看上下文预览与 trace，不经过模型、不进 src/）。
- **Unity 接入**：把 `src/PiUnityAgent.{Ai,Core,Runtime,Hosts}/bin/Release/netstandard2.1/*.dll`、`third_party/UnityLlmTransport` 的两个 DLL、NuGet 依赖与 `PiUnityHostBehaviour.cs` + UWR 源码放进 Unity 工程（步骤见 [`src/PiUnityAgent.Hosts.Unity/README.md`](src/PiUnityAgent.Hosts.Unity/README.md)）。
- **文档入口**：[`docs/PROGRESS.md`](docs/PROGRESS.md)（先看：现在在哪 / 已定死什么 / 下一步 / 风险）· [`docs/README.md`](docs/README.md)（全索引）· [`docs/00-项目定位与边界.md`](docs/00-项目定位与边界.md) · [`docs/28-工作区与文件工具.md`](docs/28-工作区与文件工具.md) · [`docs/39-P5实施拆分.md`](docs/39-P5实施拆分.md) · [`docs/DECISIONS.md`](docs/DECISIONS.md)（402 条）· [`docs/TODO-设计待办.md`](docs/TODO-设计待办.md)。

---

## 七、仓库结构

```
PiUnityAgent/
├─ README.md / PORTING.md / PiUnityAgent.slnx
├─ docs/                          # 设计 / 契约 / 实施拆分 / 决策簿（160+ 篇，入口 docs/README.md）
├─ src/
│  ├─ PiUnityAgent.Ai/            # pi-ai 子集：消息 / 流式事件 / 工具 / provider / 鉴权（22.9k 行）
│  ├─ PiUnityAgent.Core/          # pi-agent-core：Agent Loop / 状态 / 工具执行
│  ├─ PiUnityAgent.Runtime/       # coding-agent 的 core：55 成员 × 三面 · 92 源文件（会话 / 上下文 /
│  │                              #   压缩 / 扩展 / 健康 / 内置文件工具 BuiltinTools/ / 加密凭据 / 轮转）
│  ├─ PiUnityAgent.Hosts/         # 宿主公共件：HostCore / RootedFileStore / QueueMainThread /
│  │                              #   FetchLlmTransport / TransportFetch / UnityHost 纯核
│  ├─ PiUnityAgent.Hosts.Net8/    # .NET 8 宿主：Net8Host（HttpClient + DPAPI）
│  ├─ PiUnityAgent.Hosts.Unity/   # Unity 胶水源码 PiUnityHostBehaviour.cs + README（不进 slnx）
│  └─ PiUnityAgent.Runtime.Probe/ # 薄切片探针（形状参考，非实现基线）
├─ samples/                       # L1_Encyclopedia / L2_ToolPolicy / L3_UiProjector（可编译的最小示例）/ D1_ToolDebugBridge（开发期调试桥）
├─ tests/
│  ├─ PiUnityAgent.Ai.Tests/         # 1234
│  ├─ PiUnityAgent.Core.Tests/       # 98
│  ├─ PiUnityAgent.Runtime.Tests/    # 775
│  ├─ PiUnityAgent.Runtime.Probe.Tests/ # 5
│  ├─ PiUnityAgent.Hosts.Tests/      # 26（含 L1–L3 样例与 T51–T57 端到端）
│  ├─ PiUnityAgent.Hosts.Net8.Tests/ # 4
│  └─ unity-verify/               # Unity 真机验收资产与结果留档（不进 slnx / dotnet 构建）
├─ third_party/UnityLlmTransport/  # vendored 通讯底座：UWR / HttpClient / SSE / 取消 / 超时 / 主线程
├─ scripts/ · sop/
```

命名约定：解决方案 `PiUnityAgent.slnx`；程序集 / 命名空间 `PiUnityAgent.{Ai,Core,Runtime,Hosts.*}`；扩展接口 `PiUnityAgent.Runtime.Contracts.IExtension`（mod 实现）/ `IExtensionHost`（框架提供）。

---

## 八、与现有项目的关系

| 项目 | 关系 |
|---|---|
| **说书人**（上层使用者，另一仓库） | 上层扩展之一：感知查询、导演循环、案例 skills、控制 Intent、发布闸 |
| **太吾药老** | 上层扩展之一：F8 问答、百晓册 skills、LightRAG 工具 |
| **UnityLlmTransport**（独立仓库） | 通讯底座：UWR / HttpClient / SSE / 取消 / 超时 / 主线程。按 B 方案，`Ai` 只依赖自有 Fetch 端口，Host 层适配器消费它；不直接依赖。见 [`docs/07`](docs/07-通讯层集成契约.md) |
| **江湖有灵 / WorldTalk** | 反编译参考；其领域能力作为扩展设计参照，不照抄代码 |

---

## 九、路线与当前状态（2026-12-17）

**已完成**：

- `Ai` / `Core` 对齐上游 v1.8（2026-12-05）。
- **P5 十阶段**（`P5.0` 契约编译 → `P5.1` 装配骨架 → `P5.2` 事实层 → `P5.3` 事件分发 → `P5.4` 会话外壳 → `P5.5` 模型与工具 → `P5.6` 上下文与压缩 → `P5.7` 扩展与注册面 → `P5.8` 健康与运维 → `P5.9` Hosts 与端到端）：55 个 `IAgentSession` 成员全部可用（`throw` 0 剩）、11 种 entry、24 种事件（22/24 有生产者；缺 `CommandStarted` / `CommandEnded`）、`IExtensionHost` 19 成员、mod 实现面 9、`AgentSessionOptions` 12 字段、`AgentStatus` 33 存值。
- **P6 工作区与文件工具**：内置 `read`（图片 + `artifact://`）/ `ls` / `grep`（1s 正则超时）/ `find` / `write`（只落 `/work`、原子写 + 降级、单文件写队列、64 KB / 8 MB / 500 三档配额）+ `run_command`（`ICommandRunner`）；`IWorkspaceRootSource` / `ISecretProtector`；`SessionFacts` 一条 FIFO 写链；`auth.json` 密文；`SessionRotation`（32 MB 轮转 + 归档分页 + >64 MB 健康提示）。
- **Unity 真机验收**：见上文——Mock SSE 9/9 + 真实 API 跨 5 编辑器（9 格 10/10）。

**挂账（`docs/TODO`）**：`#48` `RefreshModelsAsync` 失败 diagnostic 通道待裁；`#54` 命令执行 / 模板展开无入口（事件仍 22/24）；`#56` `PiSettings.ColdAfter` / `MaxConcurrentRuns` / `IdleThreadTimeout` 无消费者。

**下一步（`docs/00` 路线阶段 4–6）**：

1. **阶段 4**：Net8 Host 已完成基础（`Net8Host`），**双进程 RPC**（Master / Slaver 管道协议）未开始——它将补上「同一扩展在单宿主与双宿主都能跑」的框架级验收；
2. **阶段 5**：药老迁移验证（真实产品验证底座）；
3. **阶段 6**：说书人导演扩展。

---

## 十、边界声明

1. 反编译源码仅用于学习借鉴，不照抄业务逻辑。
2. 不评估 Node/Python 作为运行时；它们只能作为开发期参照或可选外部服务。
3. 目标是 mod 分发，不是服务器部署；任何需要玩家安装运行时/配置环境变量的方案都要标注。
4. 版本与生态变化快：所有候选结论以调研当日为准，需附版本号与日期。
