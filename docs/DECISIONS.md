# DECISIONS · 决策登记簿

> **状态**：v1.15（2026-11-28 建立，2026-12-04 增至 182 条）
> **用途**：记录"我们决定过什么"。**与文档正文冲突时以本表为准**——正文可以过时，本表不行；**但本表服从 `PRINCIPLES`（指导思想与第一性需求）**，与本表冲突说明原则不清或决策有错，要停下来讨论。
> **写法**：一行一条，只写结论、出处、状态。不写理由展开（理由在正文），不写影响范围（那是正文的事）。
> **维护**：新结论追加编号；结论被推翻时不删，状态改「已废，见 D-0NN」。

---

## 一、有效决策

### A 范围与形态

| 编号 | 结论 | 出处 | 状态 |
|---|---|---|---|
| D-001 | 范围锁定：**太吾绘卷的 AI 运行时**，不做通用 AI 游戏框架 | 12 | 有效 |
| D-002 | 服务对象：**药老**（重构）+ **说书人**（新建）；江湖有灵为验收标尺；WorldTalk 与其他游戏不做 | 12 / 13 | 有效 |
| D-003 | 平台：**仅 Windows 桌面**；移动端、WebGL 不做 | 12 / 14 | 有效 |
| D-004 | 形态：**先行框架**，面向未知第三方 mod 作者；能力要带、扩展位要留，不做最小产品 | 13 锚点一 | 有效 |
| D-005 | 第一性期许：把「agent 怎么跑」做成一份，让 mod 只写「这个角色会什么」 | 15 §九 | 有效 |
| D-006 | 「通用」与「可扩展」分开：跨游戏通用不做，别人能在上面写业务必须做 | 13 | 有效 |
| D-007 | 验收标尺：只改提示词 / 工具 / skill（走扩展），能把江湖有灵的后端逻辑重构过来（UI 关联除外） | 13 锚点四 | 有效 |

### B 交付与分层

| 编号 | 结论 | 出处 | 状态 |
|---|---|---|---|
| D-010 | 交付：`netstandard2.1`，**两种形式都给、作者自选**——① **DLL**（`Ai` / `Core` / `Runtime`）给“只想用”的作者；② **源码**（含 `Hosts.Unity`，因为 MonoBehaviour 在 Editor 里拖不上 DLL）给“要改”的作者。**不是包，mod 场景默认源码引入**：作者可读、可改、可 fork | 13 锚点二 / 15 / `PRINCIPLES` §2.6 | **v1.3 修正（原为“三 DLL + Host 源码”）** |
| D-011 | 三层：**Mod 宿主**（会什么）/ **能力 Host**（怎么接）/ **Runtime**（怎么跑） | 15 §一 | 有效 |
| D-012 | 硬边界：**Runtime 不 import UnityEngine**；破了这条，1232 个单测全废 | 15 | 有效 |
| D-013 | 能力 Host 只提供四样：**文件、传输、主线程编组、快照** | 15 §二 | 有效 |
| D-014 | ~~Runtime 七模块：Session / Context / Loop / Tools / Security / Maintenance / Extensions~~ **已废（D-160）**：`Loop`/`Tools` 已在 `Core` 有代码；七模块是功能分类、不表达依赖方向。改为五级能力 + Runtime 三层 | 15 §三 | **已废，见 D-160** |
| D-015 | Runtime 主链：`Trigger → Loop →（Context / Tools / Security）→ Session`；Maintenance 走旁路，Extensions 横切。**模块名已废（见 D-160），主链语义不变** | 15 §三 | **部分修正** |
| D-016 | seam 判据：**现在有没有第二个真实实现**；有则 seam，没有则 core + 参数 | 15 附注 | 有效 |
| D-017 | 可换**算法**，不可换**数据结构**；数据结构一换，插件就拿不到工作所需的信息 | 15 附注 | 有效 |
| D-160 | **框架分五级纵向能力：`Ai → Core → R1 事实 → R2 契约 → R3 装配`，依赖严格单向。`Host` 是横向出口，不是"第 0 层"**（判据：Net8 与 Unity 实现不同的是 Host，两边一样的是能力层）。`UnityLlmTransport` 是通讯**实现**不是**接口**，接口在 `Ai`，所以它不占"第 0 级"。Runtime 内三层为**一个工程的三个目录**（`Facts/` `Session/` `Assembly/`），不拆 csproj；**`Runtime/` 下不许再有 `Core/` 目录**（该词在 pi 里已指两样：`pi-agent-core` 包、`coding-agent/src/core` 目录） | `27` §4 / §5 | **新增** |
| D-161 | **作者区与 `samples/` 不是层**。作者区（提示词 / 工具 / 技能 / 钩子 / UI / 业务）只依赖注册面，不被框架依赖；`samples/` 是作者区的参考答案，只依赖注册面，可整目录删除且框架一行不改。**因此"脚手架"与"组件"不是第 4/5 层**——之前六级一根线是把"能力层"和"作者代码"混在一起 | `27` §6 / `26` §〇 | **新增** |
| D-162 | **Runtime 内三层的判据是"改错的代价"，不是抽象高低**：R1 改错 → 玩家存档读不出来；R2 改错 → 所有 mod 编译失败；R3 改错 → 改一行 options（作者自己承担）。三层梯度本质是"磁盘格式 / 编译契约 / 启动配置" | `27` §3 | **新增** |
| D-164 | **样例升进 R2 的条件：两个以上 mod 各自实现过，且需要互通。** 否则永远留在 `samples/`。"需要互通"是关键——`Checkpoints` 用的人再多，锚点也不需要互通（各存各的 `label` entry），所以永不升格。**样例工程形态：独立 csproj `PiUnityAgent.Samples`，作者只复制子目录进去**（目录形态会把样例编进 `Runtime.dll`，与删除边界冲突） | `27` §6.2 / `25` §2.1 | **新增** |

### C 线程

| 编号 | 结论 | 出处 | 状态 |
|---|---|---|---|
| D-020 | loop **永远在后台 Task**；碰 Unity 的工具由框架自动编组到主线程，mod 不感知线程 | 14 §七 | 有效 |
| D-021 | 后台**只持有纯数据**，不持有任何 Unity 对象引用 | 14 §五 #1 | 有效 |
| D-022 | **不共享「可变」集合**：小状态用不可变对象 + `Volatile` 换引用；追加型列表用 **copy-on-write 快照**，只在定稿时发布；流式增量走队列。UI 只持有 `sessionId` + 队列 + **只读引用** | `19` §五/§六 | **v3 修正** |
| D-023 | 工具**串行**执行 + `operation_id` + 重启对账 | 14 §五 #3 | 有效 |
| D-024 | **心跳 + checkpoint**，checkpoint 存 state 不存 trace | 14 §五 #4 | 有效 |
| D-025 | 每步边界检查 `CancellationToken` | 14 §五 #5 | 有效 |
| D-026 | 结构化日志带 `threadId / sessionId / stepId / operationId` | 14 §五 #6 | 有效 |
| D-027 | 监督者模式：主线程当 supervisor，崩溃从 session 拉起；**连续崩溃 3 次放弃** | 14 §六 | 有效 |
| D-028 | `RunAsync` 返回 `Task<RunResult>`，**不返回 `IAsyncEnumerable`**；事件走 `Subscribe`。否则主线程 `await foreach` 会被 SynchronizationContext 拽回主线程 | 17 / 15 | 有效 |
| D-029 | 不提供「主线程协程驱动」作为默认；协程切片只作为可选驱动，且不进 Runtime 接口 | 14 §七 | 有效 |

### D 装配与聚合

| 编号 | 结论 | 出处 | 状态 |
|---|---|---|---|
| D-030 | **七个聚合 + 一个装配层**：Event / Entry / Session / Context / Tools / Loop / Security（横切、pi 里 0 行、属新建）+ AgentSession。**AgentSession 是装配层，不是聚合** | 16 / 17 | 有效 |
| D-031 | **权威是 entries，不是 messages**；messages 每次请求从 entries 重投影，不维护「权威 messages 数组」 | 15 §五 | 有效 |
| D-032 | 三个词分工：**装配**（造对象，t0 一次）/ **注册**（往已造对象挂东西，t0 中间，运行期可追加）/ **组装**（重算数据，t1 每轮） | 18 §一 | 有效 |
| D-033 | 四个时刻：t0-a 框架侧 / t0-b 业务侧 / t0-c 恢复 / t1 轮次侧 | 18 §一 | **v3 修正** |
| D-034 | 装配**六步**；**注册扩展插在第 ⑤ 步**（tools/context 之后、AgentSession 之前）。早了没东西可挂，晚了工具表已算完 | 17 §二 | 有效 |
| D-035 | 只暴露 `GetOrCreateSessionAsync`，**不暴露 `Create`**；`_live` 按 key 索引；Host 是创建者不是 options 字段 | 17 §二 | 有效 |
| D-036 | 六聚合建造顺序不可换：Store → Session → Context/Tools → Loop →（Guards）→ AgentSession | 17 §二 | 有效 |
| D-037 | 恢复三情况：**新开 / 续上 / 崩溃恢复**；崩溃恢复 fail-closed——有未完成 `operation_id` 先对账，对不上不开跑 | 17 §四 | 有效 |
| D-038 | `Context` 与 `Compaction` **合成一个模块**：压缩是组装的一个分支，不做成两条往返 | 15 §七 | 有效 |
| D-039 | 触发抽象为 `IAgentTrigger`：加新触发不改 loop 签名（替代江湖有灵 `ProcessTurn` 的 12 参数 + `npcInitiated`） | 15 §六 | 有效 |

### E 配置与字段

| 编号 | 结论 | 出处 | 状态 |
|---|---|---|---|
| D-040 | `AgentSessionOptions` 为**点菜单**，装配 17 项为**后厨配料**；对外只给点菜单 | 17 §三 | 有效 |
| D-041 | **没有全局设置态**：每个 session 的配置就是它的全部配置，不做「不填查全局」的隐式回退 | 17 §三 | 有效 |
| D-042 | `PiSettings` **保留**，但必须是**不可变 record**，显式 `ToOptions()` 展开（避免一个 mod 六个场景重写六遍 Model） | 17 §三 | **v2 修正** |
| D-043 | `ISessionStore` **保留为 seam**（树状 / 串状两个真实实现） | 17 §三 | **v2 修正** |
| D-044 | `ModelRuntime` **砍**：属于 Ai 层；换 provider 只改 `Model` | 17 §三 | 有效 |
| D-045 | `baseToolsOverride` **不要字段**：用**同名覆盖**（先装内置工具，再装 `options.Tools`，同名后者覆盖前者） | 17 §三 | **v2 修正** |
| D-046 | 框架**内置 6 个基础文件工具**：read / write / edit / glob / grep / ls（约 2,650 行）；其余编码工具（bash / powershell / TUI renderers）砍 | 16 / 17 | **v2 修正** |
| D-047 | ~~工具面按**现场**裁剪（`IToolFace`）~~ **已废（D-145）**：`IToolFace` 随 `Face` 字段一并删除，改为 `SetActiveTools` + 事件驱动。“顺序必须一致否则前缀缓存全废”这条要求**仍然有效**，但责任移到 loop（见 D-145） | 读江湖有灵 | **已废，见 D-145** |
| D-048 | 工具面只随**物理现场**变（距离 / 生死 / 身份 / 单聊群聊 / 发起方），**不随对话话题变**；入口不接收玩家输入，用类型堵死「按话题裁剪」 | 读江湖有灵 | 有效 |
| D-049 | `IResourceSource` 是 **per-session**，不是 per-cwd（药老与说书人同目录不同人设） | 17 §三 | 有效 |

### F 事件与点位

| 编号 | 结论 | 出处 | 状态 |
|---|---|---|---|
| D-050 | 事件**类型定义搬全**（38 个），`emit` 触发点按功能实现——不留永远不会执行的死代码 | 17 §三之二 | **v2 修正** |
| D-051 | 事件分两类：**通知型**（fire-and-forget，可合并到既有 `AgentEvent` 发射点）；**决策型**（有返回值、能改行为，必须在 loop 里显式插点） | 17 §三之二 | 有效 |
| D-052 | 决策型只有 4 类：`tool_call`（Guard 拦截）/ `before_provider_request` / `thinking_level_select` / `session_before_compact` | 17 §三之二 | 有效 |
| D-053 | `thinking_level_select` **现在做**（需求真实、成本一天），不后置 | 17 §三之二 | **v2 修正** |
| D-054 | 扩展点位四类够用：`ITool`（注册型）/ `IToolGuard`（拦截型）/ `IContextSection`（注册型）/ `ICompactionStrategy`（替换型） | 17 §三之二 | 有效 |
| D-163 | **事件类型正名：`AgentEvent → AgentSessionEvent`、`AgentEventKind → AgentSessionEventKind`**（Runtime 侧，23 种）。**起因**：`Core` 已有 `PiUnityAgent.Core.Agent.AgentEvent`（pi-agent-core 的 10 种，有代码），同名会让 mod 作者 `using` 两个命名空间直接撞。pi 原名本就分开（`AgentEvent` / `AgentSessionEvent`），**是我们合并错的**。同时 **`Crashed` → `CrashDetected`**（语义是"下次启动发现上次崩了"，崩的那一刻发不出事件）。牵连 `19` v5.27 / `21` v1.4 / `26` | `27` §8.2 / `21` v1.4 | **新增** |
| D-165 | **`custom` entry 不发 `EntryAppended`。** `custom` 是"只有写者能读"（`20` §8）；广播只会让其他订阅者收到"历史多了一条"却查不到，变成**静默困惑**。写者要确认写入成功有 `AppendEntry` 的返回值，要读回来有 `GetCustomEntries`。将来若出现"多扩展共享同一份 custom"，**应升成独立 entry 类型 + 明确可见性**，而不是放宽事件 | `21` §九 | **新增** |
| D-166 | **不补 `SessionClosed`，只有 `SessionClosing`。** 因为 `DisposeAsync` 第 5 步"发布终结"时订阅已作废，`SessionClosed` 无处可发；想在作废前发就是假消息。"关成功了吗"走 `DisposeAsync` 的返回值/异常，不走事件。**这是事件表唯一一处 Started/Ended 不成对的地方** | `21` §8.3 | **新增** |
| D-167 | **补 `PhaseChanged` 事件**（22 → 23 种）。`19` A.3b 早就把 `phase_change` 列为 mod 要收的事件，事件表里却没有——属漏项。payload 为 `From`/`To`（`AgentPhase`：Idle / Thinking / Streaming / ToolRunning / WaitingMainThread）。**风险记账**：`WaitingMainThread` 在一次工具调用里可能来回两次，若实测过密，改为“只在跨大类时发”（`21` 待定 4） | `21` v1.4 | **新增** |
| D-168 | **工具是三层，不是两层：`Ai.Tool`（声明）/ `Core.AgentTool`（执行，无 ctx）/ `R2.ITool`（作者面，带 `IToolContext`）。** 理由：`Core.AgentTool.Execute` 没有 ctx 参数，而 pi 的 `ctx` 本来是 `coding-agent` 的 `ctxFactory` 从产品层注入的——我们照搬时没搬那个可选参数，所以 ctx 入口只能在 R2 补。**作者只实现 `ITool`，永远不 `new AgentTool`**。同时统一三处不一致：`Parameters: JsonObject`（不是 `JsonNode`）、`ToolResult` 是 `AgentToolResult` 的工厂（不是第二个类型）、入参用 `ToolInvocation` | `23` §5.0 / `27` §8.1 | **新增** |
| D-169 | **`EntryAppended` 只带摘要，不带整条 entry**（偏离 pi）。三段：pi 的 TUI 收到整条直接渲染（单线程无编组成本）；我们不能照做——① 事件队列有界 1024，带正文内存不可控，② UI 从 `Messages` COW 快照同步取内容，根本不走事件，③ 真实消费者（导出/诊断）是低频可异步拉的。代价：非 UI 消费者多一次异步读 | `21` §9.2.1 | **新增** |
| D-170 | **嵌套工具照搬 pi**（`ctx.executeTool` + `ParentCallId` + `NestedCallRecorder`）。理由不是“想做”，是**数据结构已经在**：`Ai.Types.NestedToolCalls` / `ToolResultMessage.NestedCalls` 随 S1–S5 移植 pi-ai 一起搬来了，不做就是死字段（D-050）。**只补运行时，不动 Core**——pi 的 agent loop 也不知道嵌套调用，是 session 层做的 | `21` §9.2.2 / `23` 附一 | **新增** |
| D-171 | **重试三个时刻，不是两个**：`RetryScheduled`（排定）/ **`RetryStarted`（开始尝试）** / `RetryEnded`。v1.4 把中间那个挤掉了 → “3 秒后重试”和“正在重试”变成同一句话。**事件 23 → 24 种**。同时把糊字段 `Reason` 拆成 `Kind`（`RetryKind`：ModelRequest / Compaction / BranchSummary）+ `Cause`（失败原因，正交）。**不搬 pi 的 5 个 type**：C# 无判别联合，`attempt_start` 的两个变体本来就该用字段表达 | `21` v1.5 | **新增** |
| D-172 | **`queue_update` 不发，理由是“没有消费者”，不是“能拉”**。插话的发起方总是知道自己插了——mod 自己调 `EnqueueSteer` 知道；玩家在输入框插话，输入框是 mod 写的 UI，也知道。第三方扩展插话的情况不存在（每 mod 一个 root，`17` §二之二 3）。**判据从“能不能拉”换成“有没有人问”** | `21` §三 / §9.2.4 | **新增** |
| D-173 | **语言版本按“谁编译”分，不按“交付形态”分。** TFM（`netstandard2.1`）管的是**能用哪些类库**，`LangVersion` 管的是**能写哪些语法**，两者独立。三档：`Ai`/`Core`/`Runtime` 走 `dotnet build`（最新语法）；`Hosts.Unity` 与 **mod 自己写的代码**走 Unity 内置编译器（**C# 9**）。**推论：mod 会 `new` 的类型、会实现的接口，签名里不许出现 C# 10+ 特性**（`required` / `record struct` / `file class` / 集合表达式）。**`源码交付 ≠ 在 Unity 里编译`**——作者用 `dotnet build` 出三个 DLL，只把 `Hosts.Unity` 的 `.cs` 放进 Unity。既有实践已验：`UnityLlmTransport` 的 `unity/` 下 `required` 为 0 处，`src/` 下随意用。**polyfill 只解决“旧 TFM 认不认识这个特性”，解决不了“旧编译器认不认识这个关键字”**（`Ai/Polyfills/RequiredMembers.cs` 是前者） | `18` §三 / `27` 待定 10 | **新增** |
| D-174 | **`Admin` 面不拆接口，改为加"子类"列**：装配 3（`RegisterExtensionAsync` / `ReloadAsync` / `HasExtensionHandlers`）· 生命周期 1（`DisposeAsync`）· 运维 4（`ExportJsonlAsync` / `BuildDiagnosticsAsync` / `Credentials` / `ModelCatalogAdmin`）。**理由**：拆接口的收益是"概念清晰"，代价是"作者多记一个名字"，而作者根本不关心 `Credentials` 归哪个门（他只会 `session.Credentials`）。**概念清晰该落在文档里，不该落在接口数量上。** 代价：这一列必须一直维护，加成员时不知道该放哪个子类，就是该重新审视的时刻 | `24` §5 / §7.3 | **新增** |
| D-175 | **面与层是两个正交维度，`24-a` 的六列是"名字 / 签名 / 面 / 层 / 形态 / 委托目标"。** 三条判据：① **"层"判的是"判断逻辑归谁"，不是"这次数据最终落到哪"**——按后者判，53 个成员几乎全塌进 R1（都碰 entries/JSONL），表失去信息量；② **"形态"七档**（值 / 快照 / 内存 / 磁盘 / 跨线程 / 投递 / 订阅-能力），它决定 UI 怎么写；`Set` 开头的方法有两档语义（`SetModel` 投递等到轮次边界 vs `SetModelScope` 纯内存立即生效），必须写进 `26`；③ **"委托目标"是 `15` §四 硬规矩的机械检查器——填不出委托目标的成员，就是在 `AgentSession` 里写逻辑了，立刻违规**（唯一例外 `DisposeAsync`，但它的例外也可检查：每个子步骤都是别人的方法）。**同时修正 `19` A.9b**：`Status` 原挂在 `_facts` 上（错，它是运行态属 R2）；`_events` 改名 `_session`（职责不止事件） | `24` §二 / §7 | **新增** |
| D-176 | **参照版本策略：移植是快照不是订阅，要定期对齐。** 2026-12-04 首次对齐：`pi` 本地 `v1.5.0` → 上游 `v1.8.0`（3581 提交），**工作区保持 `v1.5.0` 不动**（`Core` 按它移植），另建本地分支 `upstream/v1.8.0` 指向 `origin/main`；`Pi.NET` 快进到 `955aa84`（**已对齐 v1.8.0**），旧版存 `baseline/before-v1.8`。**逐块核对结果（只看我们依赖的部分）**：投影四函数 **0 行改动**、事件类型 37 个**逐字相同**、`event-bus.ts` 未改、`AgentSession` 公开成员**无增删**（新增 10 个全私有）、`branch-summarization.ts` 17 行（支持导航到根，未采纳）、**`agent-loop.ts` 31 行含 1 个真 bug** → D-177。**结论：3581 个提交里对我们有实质影响的只有 31 行，所以对齐成本极低** | `TODO` §1.3 / `ANTI-PATTERNS` A-13 | **新增** |
| D-177 | **不变量：每一个 `tool_call` 都必须有对应的 `tool_result`。** 上游 v1.8.0 的 #9986 修正了我们 `Core` 带着的缺陷——abort 后 `break` 会让该批次"还没启动"的调用**永远没有 result**，而缺的 result **已写进 JSONL**，下次加载时主流的 provider 直接 400（`tool_calls must be followed by tool messages`）。**修法（3 行 + 删 2 行）**：删 `ToolExecution.cs:130`（顺序）与 `:195`（并行）两处 `break`；在 `PrepareToolCall` 入口加 `if (signal.IsCancellationRequested) return AbortedCall(toolCall);`（零件已存在，第 268 行）。**代价**：一次 abort 最多多写几条"什么都没做"的结果——**宁可多几条废结果，不可少一条真结果**。**✅ 已实施（`5ce0ceb`，2026-12-04）**：两处 `break` 已删，`PrepareToolCall` 入口已加 `AbortedCall` 预检（现于 `ToolExecution.cs` 的 3 处出现）；原改动清单留档在 `TODO` §1.4 | `23` §6.1 / `TODO` §1.4 / A-13 | **新增** |
| D-178 | **`ReloadAsync` 之后不发事件。** 原待定项问"要不要新造 `ResourcesReloaded`（则事件数 24 → 25）"。查上游：**pi 没有 `resources_reloaded`**——它的 `reload()` 做的是重发 `session_start`（v1.6.0 修复了此前不发的问题）。而我们的 `ReloadAsync` 语义更窄（只重读磁盘、不动扩展、会话没重启），所以**两个都不对**：既不该新造事件，也不该发 `SessionStarted`。**结论：不发，让 UI 自己重拉**（`GetResourceCatalogAsync` 等本来就是"换引用的观察者"，`24` §3.5） | `24` §九-3 | **新增** |
| D-179 | **`24` §5.3 的上游对应分三组，只列需要举证的两类。** 对照 `upstream/v1.8.0` 的 75 个公开成员 vs 我们 53 个：**A 组改名/合并 14 个**（`Status` 由 13 个 getter 合成、`GetQueued` 由两个列表合成、`SetQueuePolicy` 由两个 mode 合成、`InjectMessageAsync` ← `sendCustomMessage` 且扩展四字段等）；**B 组自造 5 个已确认**（`GetHealthAsync` / `GetCrashesAsync` / `GetRecentEntries` / `BuildContextPreviewAsync` / `DisplayName`——在 `agent-session.ts` 里 **0 命中**）+ **4 个待核**（`ListAvailableModelsAsync` / `SetGenerationParams` / `Credentials` / `ModelCatalogAdmin`，可能在 `modelRuntime` / `AuthStorage` / `ModelRegistry` 上，若如此则层归属要重判）；**C 组砍掉约 22 个，每个都有理由**。**判据：不给 53 行都填"移植源"——同名直通填了是噪音，要举证的只有改名/合并与自造** | `24` §5.3 | **新增** |
| D-180 | **一个不变、三个变。** 机制照搬（投影四步链、entry 格式、事件语义、关闭五步都不改）；三个变是**使用者**（pi 的开发者即使用者 → 我们是 mod 作者做给玩家）、**运行时**（TS 单线程 await 链 → Unity 跨线程 + 队列 + 不能靠重启做清理）、**交付**（npm 包 → 源码 + 编译期注册）。**只有"运行时"这个变需要逐条举证偏离**——它产生了 `17` §三的六条硬性差距（线程 / fs·fetch / 副作用 / 沙箱 / 扩展加载 / 活引用），其中五条要偏离、一条（沙箱）是"我们不需要 pi 的那个担心"。另外两个变是"照搬后放宽"，放宽的代价是**接口面变宽作者要选**、**责任转移到他身上** | `27` §1.1 | **新增** |
| D-181 | **两个身份，分界是 IoC。** 低层（`Ai`/`Core`/`R1`/`R2`）作者是**主程序作者**——他调框架（`runAgentLoop(...)`），没有注册面，要接线才能跑，必须改源码。`R3` 作者是**插件作者**——框架调他（`IExtension.Register(api)`），有六个注册面和两条原语，不改底层。**"扩展"这个词只属于 R3**；选低层做的事该叫"基于 SDK 自建"，混用会让作者在自己代码里发明一套注册表（江湖有灵的 `ToolRegistry` 就是这么长出来的）。**推论：Unity mod 从出生就是插件，R3 是默认档；选低层不是"更灵活"，是把框架的活接过去了** | `27` §1.2 | **新增** |
| D-182 | **三个差异，且它们不是并列的。** ① **产品**：pi 一个包就是一个产品（用完整产品，或 fork，没有中间选项）；我们是"一个完全体 + 可选下层 + 可删示例"。② **结构**：pi 是三个包；我们的五级是**把 pi 一个 `coding-agent` 包拆开**（`agent-session-services` → R3、`agent-session.ts` → R2、`compaction/` + `session-manager.ts` → R1），是"隐含分层显式化"，不是发明新层。③ **使用**：**L0–L2 是主路径**——pi 里根本没有"只写一小块"的位置。**因果关系：① 决定产品长什么样，② 是 ① 的手段，③ 是落到作者身上的结果**，不要当成三个独立卖点 | `27` §1.3 | **新增** |

### G 判定词与治理

| 编号 | 结论 | 出处 | 状态 |
|---|---|---|---|
| D-060 | **「后置」一词废弃**，改为三档：做 / 框架能承载 / 不做 | 16 附录 | **v2 修正** |
| D-061 | 「不做」只有两条判据：**场景永远不发生**；或**需求被别的机制覆盖**（须写清被谁覆盖） | 16 附录 | 有效 |
| D-062 | 「框架能承载」= 接口已够，缺的只是实现，加的时候不改框架（例：MCP、跨进程传输） | 16 附录 | 有效 |
| D-063 | **本表是唯一权威**；文档正文与登记簿冲突时，改正文不改本表 | 本文 | 有效 |
| D-064 | 改动前先列**连带清单**（这次改动影响哪几份文档），改完逐份核对 | 本文 | 有效 |
| D-065 | 结论被推翻时**标注而非删除**，状态写「已废，见 D-0NN」，保留演进痕迹 | 本文 | 有效 |

### H 文件工具与域边界

| 编号 | 结论 | 出处 | 状态 |
|---|---|---|---|
| D-066 | 文件工具必须有**沙箱根**：只允许 `SaveRoot` 之下；拒绝绝对路径逃逸、拒绝触碰存档与安装目录。pi 无此约束（`resolveToCwd` 放行 `~` 与任意绝对路径） | 读 pi tools | **新增** |
| D-067 | 六个基础文件工具 = **read / write / edit / ls / grep / find**（pi 没有 `glob`）。其中 `grep` / `find` **不照搬**：pi 依赖外部 `rg` / `fd` 且会联网下载，Unity 用 C# 重写；`read` 的图片解码交给 Host，Runtime 内不做 | 读 pi tools | **新增** |
| D-068 | **域分离**：六个文件工具只服务「mod 专属文档」（域 A，`SaveRoot` 之下）；游戏状态读写是另一套工具（域 B，带 `RunsOnMainThread`，由框架编组到主线程） | 读 pi tools | **新增** |
| D-069 | **文件 IO 不做 seam**：Runtime 直接用 `System.IO`（BCL，不碰 UnityEngine）；Host 只负责给出根路径（`persistentDataPath` 派生）与原子写策略。测试用临时目录，不引入 `IFileSystem` | 读 pi tools | **新增** |
| D-070 | **分支要完整做**：`navigateTree(targetId, { summarize })` + `leafId` 追踪 + `branch-summarization`（被放弃分支摘要成 `branch_summary` entry）+ `branch_summary` 消息类型，四件一起做，不许拆开。用于「试写两条线后择优」与「回退到某人发言前」 | 读 agent-session | **新增（推翻旧判）** |

### I 原则与接口面

| 编号 | 结论 | 出处 | 状态 |
|---|---|---|---|
| D-071 | **第 0 条原则：默认照搬原版 pi。** 每次偏离必须同时写明「pi 怎么做 / 我们为什么不能照做 / 偏离的代价」；没写理由的偏离不算决策。贴原版 ≠ 贴每一行——Unity 约束、业务差异、产品差异三类才允许偏 | 13 / 讨论 | **新增** |
| D-072 | 对外接口是**四向**：上（读·代理 / 听·事件 / 做·命令）、下（Core 引擎 / Session entries / Ai+Host）、横（Extensions / Guards）。上面三条服务「任何下游」，**不按 TUI 定制**——TUI 只是最挑剔的消费者 | 讨论 | **新增** |
| D-073 | 「输入」与「命令」分开：输入是 **Trigger**（`UserMessageTrigger(text)` / `MonthEndTrigger`），命令是**控制**（Run / Abort / Compact / Dispose）。两者都从「做」这条通道进来，但语义不同 | 讨论 | **新增** |
| D-074 | **砍实现，不砍能力**：技术生态不允许时（无 shell、不能起进程、不能动态加载），替换实现路径，保留能力与扩展点。例：`grep`/`find` 的外部 `rg`/`fd` 换成 C# 扫描；`executeBash` 换成 `ICommandRunner` 由 mod 接自己的命令系统 | 讨论 | **新增** |
| D-075 | **合并必须保语义**：把多个字段合成一个接口时，必须逐条列出被合并项的可观察行为，并声明「保留 / 等价替代 / 明确放弃 + 理由」。例：pi 的 5 种工具裁剪方式合成 `IToolFace` 时，通配、`+/-` 修饰、exclude 优先级、空表四种语义都要有交代 | 讨论 | **新增** |
| D-076 | **可适度冗余**：宁可保留一个当前没有消费者、但有默认值且不打扰使用者的能力/字段，也不要为了「干净」砍掉它。理由：DLL 一旦发布，加回能力是破坏性变更；冗余的成本是维护面，缺失的成本是版本不兼容。**边界**：冗余指「留能力」，不是「留抽象层」——为想象中的需求新建接口仍然禁止 | 讨论 | **新增** |
| D-077 | **六条硬性差距是唯一的「必改清单」**：① 后台 loop ② Host 代管 fs/fetch ③ 写保护 ④ 沙箱 ⑤ 传实例加载扩展 ⑥ 读面零共享。清单之外**默认照搬** pi；要改一条，先在本表立条并写明属于「Unity 约束 / 业务差异 / 产品差异」哪一类 | `17` | **新增** |
| D-078 | **`Face` 的定义**：工具面**裁剪器**，`Resolve()` 无参（scene 构造时定死），只裁不注册、不鉴权、不写描述；候选集 = 内置 6 个文件工具 + `options.Tools`（同名覆盖）。pi 的 5 种裁剪语义中：全量 / 白名单 / 空表保留，`+/-` 与 exclude 优先级用 `Resolve()` 内部等价实现，`deferred` 暴露级别**明确放弃** | `18` §三 | **新增** |
| D-079 | **跨线程数据按形态分五类，各有固定做法**：① 小状态 → 不可变对象 + `Volatile`；② 追加型列表 → **COW 快照，定稿才发布**；③ 保序增量 → 队列；④ 大对象 → 开跑前一次性拷贝；⑤ 按需读取 → 读盘/后台算。**贯穿一条：单写者原则**——每份数据只有一个线程能写 | `19` §六 | **新增** |
| D-080 | **`Messages` 给只读快照，`ChatItem` 归主线程**：前者是权威（后台写、COW 发布），后者是投影产物（主线程写，可随时重算），两者**不是副本关系、不需要同步**；`message_end` 用终态文本覆盖 `ChatItem`，是唯一一致性点 | `19` §五 | **新增** |
| D-081 | **先问“能不能安全地给”，再问“要不要给”**：判“砍”之前必须先找安全形态（不可变 / 窄接口 / 查询）。只有“找不到安全形态”才算第三闸成立。v2 误砍 `messages` / `modelRuntime` / `resourceLoader` 即因跳过了这一步 | `19` §一.3 | **新增** |
| D-082 | **文档层级：`PRINCIPLES` > `DECISIONS` > 设计正文 > `TODO`**。冲突时向上对齐：正文 vs 本表 → 改正文；本表 vs `PRINCIPLES` → 停下讨论（要么原则不清、要么决策有错） | `PRINCIPLES` §八 | **新增** |
| D-083 | **身份坐标「框架 = 产物 vs 框架 = 内核」**：pi 的使用者是 coding 开发者，**改造的是流程本身**，产物就是他自己的工具（**终点式扩展**）；我们的使用者是 AI mod / 游戏开发者，**封装的是产品**，产物是给玩家玩的东西，框架只是内核（**中间式扩展**）。因此接口必须"可再封装"——够全优于够省，框架不替 mod 决定对玩家暴露多少 | `PRINCIPLES` §二 | **v1.1 精确化** |
| D-084 | **单一职责靠分组实现，不靠减少成员**：`IAgentSession : ISessionRead, ISessionControl, ISessionAdmin`。成员一个不少，但 UI 只拿 `ISessionRead` 时物理上不可能误调 `Abort`——把误用变成编译错误 | `PRINCIPLES` §七.2 | **新增（待落 `19` v4）** |
| D-085 | **给网关，不给凭据**：`modelRuntime` 的三样能力分别处理——当前模型进快照、列模型给 `IModelCatalog`、发原始请求给 `ILlmGateway`，**但 `getAuth()` 永不出 Runtime**。**理由（v1.2 修正，不是"防 mod 窃取"）**：① 契约面积（44 → 3 个公开方法）；② 跨线程（`getAuth` 是 async 且返回可变凭据对象）；③ 99% 用不上。框架不假设 mod 恶意，只管"不偷发 / 不落盘 / 不误导" | `PRINCIPLES` §2.5 | **v1.2 修正理由** |
| D-086 | **重心在「外装配面」，不在「流程干预点」**：pi 的重心是 7 插槽 + 30 事件（用户要 DIY 流程）；我们的重心是 `AgentSessionOptions` + `SessionKey` + `Trigger` + `Tools` + `Face`（用户要组装产品）。干预点仍要有，但是**辅**。判据：新能力先问"它属于组装产品还是改造运行" | `PRINCIPLES` §二.3 推论 6 | **新增** |
| D-087 | **框架不预设最终体验，但对正确性负全责**：不决定"玩家看到什么"（不给 renderer、不假设 UI 形态），但"玩家看到的东西是否正确"是框架的责任。中间式扩展对可靠性的要求比 pi **更高**——mod 作者会把框架的每个缺陷放大给玩家，玩家不会区分是谁的锅 | `PRINCIPLES` §二.4 | **新增** |
| D-088 | **角色接口：5 使用面 + 5 实现面**。使用面（框架→mod）：`IPiUnityHost` / `IAgentSessionRead`（22）/ `IAgentSessionControl`（20）/ `IAgentSessionAdmin`（9）/ `IExtensionApi`（短期对象，仅 Register 期间可见）；实现面（mod→框架）：`ITool` / `IResourceSource` / `IToolGuard` / `ICompactionStrategy` / `IExtension`。**mod 作者只需认识 10 个接口**（v5.17：`IToolFace` 已随 `Face` 删除）；按"调用方拿它干什么"切，不按"一个方法一个接口"切 | `19` 附录 A / `PRINCIPLES` §7.2b | **v5.4 回调成员数** |
| D-089 | **责任边界：框架不假设 mod 恶意**。框架必做三件（不偷发 / 不落敏感信息 / 不误导），且全是"自己的行为"；mod 的行为（密钥传到哪、UI 怎么显示）由 mod 作者负责。**不做权限系统**——mod 是同进程 C# 代码，`new HttpClient()` / 读配置 / 反射都拦不住，.NET 可信沙箱已移除。所以"不给 `getAuth`"是**不提供最省力的路**，不是"禁止" | `PRINCIPLES` §2.5 | **新增** |
| D-090 | **模型目录是构建期快照，运行时不联网**（照搬 pi）：43 家 provider 的 `baseUrl` 与模型条目全部编译进 DLL；少数 OAuth 类 provider 才运行时刷新；用户自定义写 `models.json`。代价是**会过期**——对策三条：跟随 pi 发版重新生成（必做）、用户自定义覆盖（必做）、可选联网刷新（接口留位，第二期） | 读 `packages/ai/catalog` | **新增** |
| D-091 | **三级调用形态：静态 / Host / Session**。① 静态工具（纯文件、无运行时状态）：`SessionFiles.ReadSummary` / `ListKeys` / `PiSettings.Load`；② Host 实例（需 `_live` 表）：`GetOrCreateSessionAsync` / `PeekSessionAsync`；③ Session 实例（需会话状态）：`RunAsync` / `Messages` / `GetHistoryAsync`。判据：**方法需不需要"这一份"状态** | 讨论 | **新增** |
| D-092 | **写保护三层：意图 / 界标 / 收口**。① 意图已有（assistant `toolCalls` 在执行前就 append），缺的是**执行前的最终参数**（被 Guard 改写后）；② 界标 = 执行前先追加一行 `WriteAttempt{AttemptId, ArgsHash, AttemptedAt}` 并 **flush 落盘**，然后才允许进主线程；③ 收口 = 成功/失败都落 `tool_result`，失败不是"没有结果"。**只有界标能把"没开始"与"可能写了"分开**，这是全部价值所在 | `23-Security` §三 / §四 | **新增（v0 前瞻）** |
| D-093 | **`ReplayPolicy` 默认 `Unsafe`，且与 `SideEffect` 正交**。`SideEffect{None,Local,World}` 决定要不要走 journal 与隔离，`Replay{Safe,Unsafe}` 决定崩了能不能重跑；四象限任意组合都成立（`Local+Safe` 写日志 / `World+Unsafe` 加 goal / `Local+Unsafe` 删缓存）。默认安全会让"忘了声明"变成静默重复写，默认不安全只多一次隔离——**代价不对称，选便宜的那边** | `23-Security` §五 | **新增（v0 前瞻）** |
| D-094 | **框架不给 `TryCommit`，只固定顺序与收口**。`World` 写必须由 mod 在一个游戏事务边界内完成「前提复查 + 幂等去重 + 变更 + 读回证据」，边界形态取决于游戏 API，框架无权规定；`ReconcileAsync` 的**默认实现返回 `Unknown`**——沉默的默认值必须导向最保守的行为 | `23-Security` §五 / `PRINCIPLES` §2.5 | **新增（v0 前瞻）** |
| D-095 | **不确定的 World 写：对账 → 隔离 → 人裁决，绝不自动重放**。`Applied` 补 result 继续；`NotApplied` 可重试；`Unknown` 写 `quarantine` entry 并**暂停该 session 后续 World 写**（只读照常）。理由：模型接下来的每次写都建立在已不可信的世界认知上，继续写会把一处不确定放大成一片。`Retry` 只能人点 | `23-Security` §七 | **新增（v0 前瞻）** |
| D-096 | **journal 与 checkpoint 的分界判据**：一条记录若**只在进程死掉时有意义** → journal（工具级、短命、`tool_result` 后可删）；若**玩家会想回到这里** → checkpoint（段级、长命、可导航）。两者共用落盘通道但**不共用生命周期、不互相替代**。H 面必须回答的交叉点：checkpoint 拍下时，世界写是否已全部落定 | `23-Security` §九 | **新增（v0 前瞻）** |
| D-097 | **新概念在读面只定三件事：叫什么、长什么样、谁看得见**。已有概念（pi 有参照物）按“搬 / 改 / 砍”判；新增概念（无参照物）极易从“它长什么样”滑到“它怎么运作”，所以**实现一律挂下游，且当场写出归属**。反例：讨论 H 面检查点时滑到“锚点存哪 / 退役 / 重跑什么”，全属 `20`/`23` | `19` §B.6.9 / `PRINCIPLES` §六 | **新增** |
| D-098 | ~~**锚点只有“干净”的一种**~~ **已废（D-153）**：锚点概念整个外置，`CanAnchor` 删除。但“写前必须确认无未决写”这条要求仍然有效——它现在约束的是**示例扩展打点**与 `IsIdle` |
| D-099 | ~~**新增概念的接口分三段定**~~ **已废（D-153）**：锚点不再进读面。方法论本身仍可复用（新概念只定“叫什么/长什么样/谁看得见”） |
| D-100 | **I 面 = `14` 监督者机制的对外表达层**。`14` 定“谁发现、发现后怎么办”（机制：每帧查 `IsAlive` + `lastBeat` → 读 checkpoint 起新线程），I 面定“谁能看见、看见什么形状”（通道）。补三样原始值给不了的东西：**判定**（“等了 2 秒”在 `Idle` 与 `WaitingMainThread` 下含义相反，外部拿 `LastHeartbeatTicks` 判不出）、**崩溃历史**（进程重启后内存全丢）、**已放弃信号**（`Faulted` = 框架不再自己救，比崩溃更危险——它看起来正常）。**判定必须框架做**（阈值进 `HealthPolicy`/`18`；与 pi 相反，pi 给原始值让 TUI 自己判，因为它只有一个消费者）；**监督者必须在被监督者之外**（心跳由 loop 写、判定由主线程读，复用单写者模式）。**权责三分**：监督权=框架 / 知情权=mod 与玩家 / 裁决权=mod。崩溃记录借 pi `crash-log` 的限额 5 条 + 7 天过期 + `notified` 只通知一次；`bug-report`（375 行环境收集与拼 issue）砍——不上传，本地排障 | `19` §B.6.10 | **新增** |
| D-101 | **玩家斜杠命令分两档、两个注册方法**：**展开型** `RegisterPromptTemplate`（一句话→提示词，进 loop）/ **处理型** `RegisterCommand`（跑 mod 代码，不进 loop）。不合成“一方法+Kind 枚举”——两档返回值、权限、失败语义都不同，合成会逼 mod 作者填用不上的字段。`CommandContext` **不给 `RunAsync`**（命令可能在 run 中被触发 → 重入），要模型做事就返回 `Expand`。解析器归 Runtime（`TryDispatchCommandAsync` → `NotACommand`/`Expanded`/`Handled`），**何时调归 mod UI**——斜杠是呈现层约定，硬编码进 `RunAsync` 等于把某个 UI 约定写进内核。未命中当普通文本；同名**先注册者胜** + 产 `ResourceDiagnostic`，不抛异常。读面复用 `ResourceCatalog.Commands`，不新增成员 | `18` §三之二·补 / `19` §B.6.7 | **新增** |
| D-102 | **机制 / 策略 / 业务 三层划分**。**机制**（框架必须定，mod 定不了）：线程安全、投递结果（`Queued`/`Rejected`）、队列随 run 生死的归属、消费顺序（steer 先于 followUp）。**策略**（框架给接口，mod 定）：`QueueMode`（All / OneAtATime）、队列容量与溢出。**业务**（框架不管）：玩家怎么操作、连发怎么办、要不要提示。**判据**：一个决定如果“mod 改了不会破坏正确性”，它就是策略，必须给接口；如果“mod 改了会破坏正确性”，它才是机制，写死 | 讨论 / `23` | **新增** |
| D-103 | **三层可改性地图**：**契约**（改了破坏 mod 代码或存档：`IAgentSession*` 成员、entry 格式、`AgentStatus`、`ModelInfo`）/**插槽**（本来就给 mod 改：`ITool`/`IResourceSource`/`ICompactionStrategy`/`IExtension`/`IToolGuard`）/**实现**（随便改、自维护 fork：loop 步骤、重试退避、队列实现、线程回收）。源码交付下 `internal` 不再是边界，**这张图是框架的义务**。配套：**每个大件一个替换点**（`ILlmGateway`/`IResourceSource`/`ICompactionStrategy`/`ISessionStore`），漏一个 seam 的代价是作者被迫 fork | `PRINCIPLES` §2.6 | **新增** |
| D-104 | **每个 mod 一个 root，不做全局共享**。框架只认 `Initialize(root)` 传入的目录；`auth.json` / `models.json` / `settings.json` / `sessions` 全在 root 下，**`PiSettings` 是 per-root 而非进程级**。不提供跨 mod 发现。理由：全局配置 = **框架主动造跨 mod 读取通道**（不递刀，不是防恶意）；且卸载残留说不清。代价：玩家每个 mod 各填一次 key（“导入配置”是 mod 的产品决定）。**隔离是源码交付白送的**——不同程序集同名类型是不同类型，静态字段天然各一份 | `17` §二之二 3 | **新增** |
| D-105 | **配置变更走独立控制队列**，不混进 steer/followUp：① 不进上下文（模型永远不知道换过模型）；② **只保留最后一次**（后写覆盖，连点三次停在第三个）；③ 轮次边界**先于** steer 应用（模型选择影响本次请求）；④ **先应用再记账**（调用时写会留下假记录）。只有影响"这段对话怎么被理解"的才写 entry（模型 / 档位 / 人设），队列策略与开关不写 | `23` 附三 | **新增** |
| D-106 | **模型与参数的写接口全部同步投递**：`SetModel` / ~~`CycleModel`~~ / `SetThinkingLevel` / ~~`CycleThinkingLevel`~~ / `SetGenerationParams` / `SetQueuePolicy`（**两个 Cycle 已于 v5.16 砍掉，见 D-141**），返回 `ModelChangeOutcome{AppliedNow / Queued / Rejected}`。**`Rejected` 不抛异常**（不在 catalog / 没 key / 标记不可用都是可预料）；`SetThinkingLevel` 返回 **clamp 后**的值（修 pi 的“persist 写请求值”缺陷） | `19` A.4 / A.4b | **部分已废**（Cycle 部分，见 D-141） |
| D-107 | **三方协调的三个开关由 mod 声明，不由框架预设**：`ModelPolicy{Suggested, Required}`（玩家能否换 provider）/ `ParamsOpenToPlayer`（哪些请求参数开放给玩家改）/ `RestorePolicy{Fallback, Strict}`（原模型不可用时降级还是拒绝）。`GenerationParams` **不含 Thinking**——思考等级只走 `SetThinkingLevel` 一条路，避免两个来源改同一状态 | `19` A.4b / `18` §ModelOptions | **新增** |
| D-108 | **三个必需信息（baseUrl / model / key）来源不同，框架只负责组装**：`baseUrl` 框架内置（玩家可自定义覆盖）；`model` mod 建议、玩家选；**`key` 只有玩家填**（`admin` 面独有）。合并链：玩家 `models.json` > 内置目录；参数：框架默认 → mod `Params` → 玩家覆盖（仅限开放项）。**框架不“认证”，只“取 key、带 key、401 时报错”**；不做 OAuth 刷新（第一期）。组装的价值在适配差异（Bearer vs x-api-key、`max_tokens` vs `max_output_tokens`、SSE 格式） | `19` A.5b / 讨论 | **新增** |
| D-109 | **压缩是上下文预算管理，不是“总结对话”**。判据是“压完之后模型会不会做错事”，不是“摘要通不通顺”。由此默认**宁可少压**：压得不够立刻可见（报错），压过头不可见（模型自信地做错事）——不可见的错误贵一个数量级，所以阈值取保守（85%）。`CompactionMode{AfterRun 默认, Interrupt}`：默认不打断正在生成的回复；不让 mod 自己写 `WaitForIdle + Compact` 是因为两行之间有竞态 | `23` 附四 §1/§5 | **新增** |
| D-110 | ~~**两种数据形状两种处理**~~ **已废（D-139）**：`StateEntry` / `EventEntry` 不再是框架 entry，改为示例扩展的两种用法。判据本身仍有效（“能靠工具重新查到的 → State；查不到、只存在于叙事里的 → Event”），但它现在约束的是扩展作者，不是框架 | `23` 附四 §2 | **已废，见 D-139** |
| D-111 | **压缩不特殊处理 State/Event**（机制保持正交），只在压缩 entry 上做两件事：① 携带**精确复制**的世界状态快照（从区间内最后一条 `StateEntry` 抄，**绝不经过摘要模型**——LLM 会把“好感 40”写成“关系不错”）；② 产出**事件索引**段（一行一条）。副作用是好的：每份压缩 entry 自带完整状态，不依赖压过几次 | `23` 附四 §3 | **新增** |
| D-112 | **用检索代替驻留**：event 原文永不丢（留在 entries），靠框架内置只读工具 `list_session_events` / `read_session_events` 按需读；上下文只放**一级索引**（两级披露，与 skills 同一模式）。索引的作用是“告诉模型这里有东西”，不是传递信息。默认进工具表、可被 `Face` 裁掉；`read` 有硬上限（8 条 / 4k token） | `23` 附四 §4 | **新增** |
| D-113 | **分支导航是“补偿”不是“拒绝”**：世界退不回去，所以框架只做两件事——检测目标位置之后有无 World 写（查 toolResult deltas），有则插一条**中性说明**（“世界已发生变化（N 次）”）；语义交给 mod 的 `SessionBeforeNavigate`。开关 `WorldDriftPolicy{Notify 默认, Off}`。压缩阈值/策略走 `PiSettings.CompactionSettings`（按窗口百分比，不按绝对值） | `23` 附四 §7 | **新增** |
| D-114 | **三种“写”，三条路，不许混**：**配置变更**（`SetModel`/`SetQueuePolicy`/`SetAutoCompactionEnabled`）走控制队列，语义是**覆盖**（只留最后一次），失败返回 `Rejected`；**用户输入**（`EnqueueSteer/FollowUp`）走队列，语义是**排队**，返回 `Queued/Rejected`；**任务**（`CompactAsync`/`NavigateTreeAsync`）直接调用 + `Task`，语义是**执行**，返回带 `Status` 的结果。`AfterRun` 只决定“何时开始”，**不是合并成几次**——连点三次压缩是三次请求 | `23` 附四 §四之二 | **新增** |
| D-115 | **三个 entry 的字段是冻结契约**：`StateEntry{Fields, WorldDate}` / `EventEntry{Text, Kind, SourceCallId, Resolved}` / `CompactionEntry{Summary, WorldState, WorldStateFrom, EventIndex}`——落进 JSONL，老存档永远要用新版本读，**字段名与类型发布即冻结**。但**生成接口可以后置**：格式（落成什么样）不可改，接口（怎么产生）随时能改。判据：一条待定项若“改了不影响已冻结格式、不影响已定压缩规则”，就可后置 | `23` 附四 §四之三 | **新增** |
| D-116 | **`CompactAsync` 返回带 `CompactionStatus`**（`Completed` / `NothingToCompact` / `AlreadyCompacted` / `Cancelled` / `Failed`）：pi 把“太短”“已压过”当异常抛，迫使 mod 用 `try/catch` 判断业务分支。只有“session 已 Dispose”才抛异常。`AbortCompactionAsync` 返回 `Task` 并**等它真停**——压缩可能是正在进行的模型调用，设信号不等于已断 | `19` A.4c | **新增** |
| D-117 | **两个“串行”必须分开**：**执行位置串行**（World 工具都在主线程，一次一个）由引擎结构保证，**不需要声明**；**批次内顺序**（A 在 B 之前）由框架按 `toolCallId` 原始顺序入队保证，**是框架义务**。所以“给 World 工具标 sequential”是冗余的；真正需要标记的是文件工具（读改写的三步不能和同批写同一文件的工具并发）。**“串行”≠“有序”**——不按 id 顺序入队就会出现“先让他买刀、后给钱” | `17` §二之四 1 | **新增** |
| D-118 | **默认 `Sequential`，与 pi 相反**。pi 默认 `parallel`（90% 工具是纯文件操作）；我们一半是 World（必须串行）+ 一半是文件（毫秒级，并行收益近零）。默认串行的代价≈0，默认并行的风险是“一批三个写互相覆盖”——**不可见的错误贵一个数量级**。要并行需工具显式声明 `ExecutionMode = Parallel`（且必须无共享可变状态）。pi 的 parallel 模式下 preflight 与 finalize 仍顺序执行，只有 execute 并发 | `17` §二之四 2/3 / `23` 附一 | **新增** |
| D-119 | **共享文档：版本号 + 原子替换，不用读写锁**。四样保证：不出现半个文件（tmp → 同目录 rename）/ 不静默丢写（版本不匹配返回 `Conflict`，**不抛**）/ 不越界（`root/shared/` 下，拒绝 `../`）/ **不保证自动合并**（业务语义）。三条写路径按“算得快不快”选：短改 → `UpdateAsync`（per-key 锁）/ 长算 → `Read + Write(expectedVersion)`（乐观）/ 追加 → `AppendAsync`（天然无冲突，**优于版本号**）。不用读写锁的理由：锁会让 loop 挂在不确定的等待上（而 loop 要跳心跳），且挡不住 TOCTOU | `23` 附一之二 / `17` §二之四 5 | **新增** |
| D-120 | **重试的边界是「模型请求」，不是「整个 turn」**。工具执行有 journal，重试时不会重放；但若把整个 turn 当重试单位，就会变成「重新生成工具调用 → 再执行一次」= 重复写世界。所以重试只发生在 HTTP 层，与工具执行完全解耦。**哪些错误可重试是机制不是策略**：`RetryableError` 只有 `RateLimit/ServerError/Timeout/NetworkError` 四类，`AuthError(401/403)/BadRequest(400)/ModelNotFound(404)` **不在枚举里**（重试只会白烧钱），mod 调不了 | `23` 附五 1/2 / `19` A.4d | **新增** |
| D-121 | **会话名字不写 entry，写 `sessions/names.json`（偏离 pi）**。举证：① pi 追加 `session_info` entry，因为**它只有这一个存储**；② 名字不影响「这段对话怎么被理解」（`23` 附三判据），模型不需要知道会话叫什么；③ Cold 时 entries 已卸载，改个名字要加载整个文件；④ **会话列表页必然需要 index**，名字天然属于那里。偏离类型：**业务差异**（游戏有列表 UI，CLI 没有）。代价：改名历史丢失（可接受，trace 里仍有）。配套三文件三写者：`<key>.jsonl`（loop 写）/ `manifest.json`（loop 写）/ `names.json`（**主线程写**）——零锁 | `23` 附五 6 | **新增** |
| D-122 | **`Status.NextRetryAtTicks` + 退避期间必须跳心跳**。pi 不需要（终端不动就是信号），我们不行——主线程每帧查心跳，退避 30 秒不跳会被判卡死并重启，**把一次正常重试变成一次崩溃恢复**。实现：分段睡（每 ≤1 秒跳一次）+ `IsIdle` 含 `!IsRetrying`。加 `NextRetryAtTicks` 的理由：**等而可见**，否则重试和卡死在 UI 上无法区分 | `23` 附五 4 / `19` §四 | **新增** |
| D-123 | **三种所有权分开：创建权（mod）/ 持有权（框架 `Host._live`）/ 终结权（框架，mod 只发“我不再需要它”的信号）**。mod 有创建权**不等于**持有权——“我创建的所以我持有、我销毁”是错的。框架必须保证“任何时刻一个 key 最多一个对象、一个对象最多一个写者”，这个保证只有持有者做得到。**loop 同样不归 mod 管**：有 `RunAsync`/`Enqueue*`/`AbortAsync`/`Status`，没有线程句柄、没有暂停恢复、不感知线程回收。**冷存完全不可见**（不查询、不事件），mod 只会感受到“这次慢了一点”。九时刻表见 `17` §二之三 11 | `17` §二之三 11 | **新增** |
| D-124 | **所有 ctx 无条件短命**，比 pi 更彻底：`IExtensionApi` 在 `Register` 返回后立刻作废，`IToolContext` / `CommandContext` / 钩子参数各自在作用域结束时作废；之后再调任何成员抛 `ObjectDisposedException`。**理由**：pi 是**条件性失效**（`reload`/换 session 才 `invalidate`），必须写一大段话解释“什么时候别用”；条件越多记错的机会越多。我们改成零条件——**规则只有一条，没有“什么时候”**。**代价**：不能用“捕获 api 以后再用”。**换来**：错误从“旧 ctx 悄悄改新 session”变成“第一次调用就抛，栈里能看到哪一行捕获的”。配套：扩展想长期做事，只能**注册一个会被回调的点** | `18` §三之二 / `23` 附二 | **新增** |
| D-125 | **`reload` 只管磁盘，不动内存注册**（与 pi 相反）。`ReloadScope{Settings, Resources, Templates}`，**枚举里没有 `Extensions`**。理由：① 扩展是 mod 传的**对象实例**（pi 从磁盘加载所以必须重建 runner）；② 让扩展重新注册就得要求 `Register` 幂等，是凭空加约束；③ “改了 skill 文件”与“重新注册扩展”是两件事，混了会让 reload 变成半个重建。**三档操作**：改磁盘 → `ReloadAsync(scope)`；加扩展 → `RegisterExtensionAsync`；重建会话 → `DisposeAsync` + 新建。前置条件：要求空闲，否则抛 `InvalidOperationException`。同时**删掉 `IResourceCatalogRead.ReloadResourcesAsync`**（重载是写操作，不该在读接口上，也避免两个入口） | `19` A.5c | **新增** |
| D-126 | **数据出口的判据：mod 能不能用现有接口组合出来**——能组合就砍专用方法（能力不丢），不能组合才保留（只有框架能访问那份数据）。据此：`exportToJsonl` **留**（需要原始 entry 格式：header/parentId/类型，`GetHistoryAsync` 是消息投影）；`exportToHtml` **砍**（`GetHistoryAsync` + mod UI 可组合）；诊断包 **留**（环境/崩溃/资源诊断/未决隔离都是框架内部状态）；`summarizeForBugReport` **砍**（`RegisterCommand` + 一次 `RunAsync` 可组合）。砍两项的代价记账：mod 拿不到开箱即用的分享页/反馈命令 | `23` 附六 | **新增** |
| D-127 | **`ExportJsonlAsync` 三个语义**：① 导出**当前分支**不是整棵树（玩家看到的永远是根到叶一条路径，废弃分支留文件里可审计但不进导出）；② **要求空闲**（导出跑到一半的对话没有意义）；③ **走 loop 执行**（需要 `leafId`，只有 loop 有；`navigateTree` 之后文件最后一条不是当前叶子，所以不能靠“读文件最后一行”）。返回**文件路径**不返回内容（可能几 MB，不该过主线程）。**诊断包脱敏的理由变了**：pi 是“传到公网 issue”，我们是“玩家把包发给 mod 作者”——照样泄漏 key，所以照抄三条脱敏（敏感键名 / URL 抹除 / 递归抹配置）；**日志尾部 200 行必须收**（“AI 行为异常”光有环境信息查不了） | `23` 附六 3/4 | **新增** |
| D-128 | **`executeBash` 拆三职责，只有「记录」归框架**：① **执行**归 mod（`ICommandRunner` 实现面 seam）——pi 能跑 shell 因为它有 shell，我们没有，且各 mod 的“命令”完全不同（GM 指令 / DSL / 无）；② **记录**归框架 → `InjectMessageAsync`（写 entries 只有 loop 能写）；③ **流式** `onChunk` 砍（mod 自己的 UI 处理）。**砍 `RunCommandAsync` / `AbortCommandAsync`**。`Status.IsCommandRunning` **改语义**：不是“bash 在跑”，是“**斜杠命令 handler 正在跑**” | `23` 附七 1/2 | **新增** |
| D-129 | **`InjectMessageAsync` = 静默追加**：解决“玩家在对话之外做了一件事，AI 需要知道但不该多回一轮”。现有入口都不对——`Enqueue*` 会触发响应（它以为玩家在说话），`ITool` 结果只能在模型调用时产生。`InjectedMessage{Text, Source, ExcludeFromContext}`；`ExcludeFromContext` 照抄 pi（记 session 但不给模型）。**流式中排队到 `agent_end`**（`toolCall`/`toolResult` 之间不能插东西）。`hasPendingBashMessages` 砍（实现细节，`Task` 已表达时序）。**不保留 `RunCommandAsync` 的理由**：它保证不了任何事——mod 可绕过它直接调 runner | `23` 附七 3/4/5 / `19` A.4e | **新增** |
| D-130 | **`23` 更名「运行期与安全」，不拆**。原「安全前瞻」升为正文，装七块：写保护 / 关闭 / 控制队列 / 压缩 / 重试 / 导出 / 命令注入。**不拆的理由**：这七块互相引用很密（压缩要 flush、命令要注入、重试要心跳），拆开会变成满篇“见某某文档”。**改名是承认现实，不是扩张职责**——按 `15` §四 的六部分，`23` 本来只管「生命周期」，实际讨论中压缩/重试/命令/导出都落在这里，名字跟不上内容。文件同步改名 `23-Security-写保护与恢复-前瞻.md` → `23-运行期与安全.md` | 讨论 / `23` 头部 | **新增** |
| D-131 | **`Subscribe` 三条语义 + `21`/`22` 合并**。① 回调**在主线程触发**（loop 线程碰 `UnityEngine` 直接崩，且崩得随机）；② **随帧分发、延迟 ≤1 帧**（事件进队列，`Hosts.Unity.Update` 每帧抽）——这样**不增加跨线程次数**，并入第三次；③ **只收低频结构化事件**（`message_end` / `tool_end` / `phase_change` / `crashed`），高频 delta 走 `UiDelta`。**`21`（事件中枢）与 `22`（分发）合并**：前者问“值不值得存在”，后者问“怎么送到 UI”，是同一决定的正面和反面，分开写必然互相引用 | `19` A.3b / `17` §四 / §八 | **新增** |
| D-132 | **三条通道各管一段：`UiDelta` 管"字"、`Messages` 管"态"、`Subscribe` 管"事"**。老项目只有一条 `subscribe`，因为三个特权在单线程下都成立；我们三条有两条失效、一条要付代价——① 回调线程≠UI 线程（跨线程）；② 不能读活引用（必须 COW 快照）；③ **delta 每帧几千个**（跨线程就是几千次编组，主线程打满）。`UiDelta` **可合并、不可丢弃**（`Seq` 连续）、**不对外**（mod 拿到的是拼好的 `ChatItem`）。`ChatItem` 是**投影不是副本**——流式期间 `Messages` 为空，UI 必须有主线程自己的草稿；`message_end` 时被终态**覆盖**（不校验，因为终态含 `tool_calls`/`usage` 拼不出来） | `21` §一 | **新增** |
| D-133 | **事件收敛原则：离散的"发生了一件事"发事件，连续的"现在是什么值"读快照**。据此砍掉 `queue_update`（读 `Status.PendingMessageCount` 即可）、`message_update` / `tool_execution_update`（走 `UiDelta`）。最终 **22 种**事件（8 对 Started/Ended + 6 个单向）。**Payload 只带"这件事的事实"，不带"当前整个世界"**——`EntryAppended` 只带 `EntrySummary`（UI 去 `GetHistoryAsync` 拉内容），否则事件会变成大数据通道。**只有四类事件落盘**（`MessageEnded` / `ToolEnded` / `CompactionEnded` / `Navigated`），其余要查历史就重放 entries | `21` §三/§四/§五 | **新增** |
| D-134 | **投递语义四条**：① **回调在主线程**（`19` A.3b）；② **同一 Session 保序**（`Seq` 单调，跨 Session 不保证）；③ **有界队列 + 丢最旧**（容量 1024，绝不阻塞 loop——阻塞生产端等于卡死 Agent），**丢事件必须可观测**（`Status.DroppedEventCount` + `HealthIssue.EventBacklog`，否则"UI 有时不刷新"会变玄学）；④ **回调异常不传染**（每个订阅者 try/catch，连续失败 5 次自动退订）+ **每帧上限 64 条**（一次压缩能连发几十条，全挤一帧会掉帧） | `21` §六 | **新增** |
| D-135 | **不存在「把 session 加载进内存」这一步**——内存里只有三份派生，各自只读它需要的部分。**模型投影窗口**=最后一条 `compaction` 之后的 entries（大小由压缩阈值封顶，不是"常驻全量"）；**`AgentStatus`**=运行时值 + 末条 `model_change`；**UI 投影**=文件尾部 N 条（默认 50，上翻再读一块，关 UI 释放）。**pi 的做法是全量**（`loadEntriesFromFile` 流式读但全部 push 进数组，压缩不删旧 entry，数组只增不减）——它能这么做是因为 1 个会话 / 几千条 / 几小时；我们是 60 个会话 / 几十小时，Boehm 会被打穿。**读多写一**仍然安全：append-only 文件任何时刻读到的是某个完整前缀，最坏最后一行不完整 → **丢弃**（UI 有 delta 补） | `20` §9 | **新增** |
| D-136 | **Cold 时三份派生全释放，`AgentStatus` 降级为 `SessionSummary`**（`Key` / `Name` / `MessageCount` / `LastActiveAt` / `WorldDate`，落在 `manifest.json` + `names.json`）——**会话列表页永远不用唤醒 session**。**唤醒 = 重读文件 + 重算**，没有"恢复状态"这回事（状态从来没被存过）。唤醒失败三分：文件不存在 → 当新建 + diagnostic；**header 无效 → 抛错**（玩家的资产坏了必须知道）；中间某行坏 → 跳过 + diagnostic。**玩家看到原文、模型看到摘要**（压缩区间），UI 必须标出"AI 已遗忘" | `20` §9.4 / §12 | **新增** |
| D-137 | **pi 的 11 种 entry → 我们 10 种**：`message` 照搬但加四个元数据（`CustomType` / `Display` / `Summarizable` / `Details`）；`custom_message` **并进 `message`**（不作独立 entry 类型——`UserMessage` 是 sealed，加类型要改 4 个 provider 分派；且“谁塞的/要不要给玩家看/要不要进摘要”只有 session 层知道，是 session 概念不是 ai 概念）；`session_info` **砍**（名字走 `names.json`，一个事实一个家）；`context_edit` **照搬**（唯一用途是重试时摘掉失败的 assistant 尝试，append-only、不改原 entry）；其余 7 种照搬 | `20` §4 | **新增** |
| D-138 | **我们新增 0 种 entry**。原计划的 `StateEntry` / `EventEntry` / `CompactionEntry.WorldState` / `EventIndex` 全砍。~~**`Anchor` 不是 entry 类型**——它就是一条 `label` entry 的用途约定~~ **anchor 部分已废（D-153）**：锚点整个外置为示例扩展，`LabelEntry` 不加任何字段。**不加 `seq`**（`id` 是 UUIDv7，时间有序；JSONL 行号不可靠） | `20` §5 / `19` A.4c | **新增** |
| D-139 | **State / Event 外置为示例扩展，框架只给原语**。① 存：`AppendEntry(customType, data)`（新增第 7 个入口，非注册面；四个 ctx 都提供；`customType` 全局命名空间，约定 `<modId>.<用途>`，重名产 `ResourceDiagnostic`）；② 说：`MessageEntry` 带 `CustomType` 即 custom message；③ `Summarizable=false` 让状态快照**进上下文但不进摘要输入**（pi 没有这个标记，因为 pi 没有状态快照）。**代价要认**：框架不再保证“压缩后模型还知道世界什么样”，这个能力降级为示例扩展的责任，必须配官方示例 + 验收标准 | `18` v3.4 / `23` 附四 / `ANTI-PATTERNS` A-2 | **新增** |
| D-140 | **`CompactionEntry` 回归 pi 六字段**：`Summary` / `FirstKeptEntryId` / `TokensBefore` / `SystemBase` / `Source` / `Meta`（+ `Usage`）。原版漏了 `FirstKeptEntryId` / `TokensBefore` / `SystemBase` 三个必填项（没有切点无法定位、无法算压缩率、无法承接 prompt）而多了两个业务字段。**摘要输入的形状**：session 的 system prompt 一个 token 都不进（由 `SystemBase` 逐字快照承接）；`Summarizable=false` 的消息不进；thinking 全丢、tool result 截 2000 字符；**不校验输出格式**（consumer 是下一个 LLM，schema 校验会把“写得好但格式微偏”的摘要整条丢掉） | `23` 附四 v2.1 | **新增** |
| D-141 | **`CycleModel` / `CycleThinkingLevel` 砍**。它们在 pi 里的唯一调用者是 TUI 快捷键；我们没有 TUI。mod 要按钮 → `ListAvailableModelsAsync` + `SetModel` 三行即可。**判据：`pi 有这个` ≠ `这是内核能力`——先问“这个方法的调用者是谁”，只有 pi 自己的 TUI 就是 UI 层的东西**。`SetModelScope` 保留但语义改为“限制 `SetModel` 的合法输入” | `19` v5.16 / `ANTI-PATTERNS` A-5 | **新增** |
| D-142 | **工具集是两个集合：可执行集与声明集**。可执行集由 `SetActiveTools`/`defaultActive` 维护（持续存在的值，不每轮算）；loop 在每次请求前做两步：`declared = fold(transcript 里所有 ToolsAdded/Removed)` → `delta = 可执行集 − declared，非空才追加 SystemMessage`。**① 声明必须从 transcript 重放**（内存值在恢复/切分支/压缩后是错的）；**② 幂等**（集合没变就不写）；**③ 顺序稳定归 loop 管**（否则同集合每次算成“变了”，前缀缓存全废）。**D-145 后**：无 `Face`，无可执行集重算步骤 | `18` v3.5 / `23` 附一之三 | **已修订（v3.5 配套）** |
| D-143 | **`ModelInfo` / `ProviderInfo` / `AnchorInfo` 三个领域模型定形**。`ModelInfo` 含 `Ref` / `DisplayName` / `ContextWindow` / `MaxOutputTokens` / `SupportsThinking` / `SupportsTools` / `Pricing?`——**能力用字段不用方法**（静态事实读一次就够），**不含凭据与 baseUrl 覆盖**（那两样各有唯一的家）。删 `IModelCatalog.SupportsThinking()` 与 `Read.SupportsThinking()`（答案在字段里）。~~`AnchorInfo`~~ **已废（D-153）**：`AnchorInfo` 随 H 面整面撤回 | `19` A.4b / A.4c | **新增** |
| D-144 | **六项“被覆盖”的成员砍掉**（判据树第 3 步）：`PromptTemplates`（→ `ResourceCatalog.Prompts`）、`GetLastAssistantTextAsync`（→ `Messages`）、~~`GetAnchorAsync`（→ `GetAnchorsAsync`）~~（两者均随 D-153 撤回）、Read 与 Catalog 两份 `SupportsThinking`（→ `ModelInfo` 字段）、`CycleModel` / `CycleThinkingLevel`（→ D-141）。对外成员 **56 → 50**（Read 22 + Control 19 + Admin 9）。`PendingMessageCount` 扩为**三类之和**并新增 `PendingInjectedCount`（补 `hasPendingBashMessages` 砍掉的洞：注入排队时第三方订阅者看不见 `Task`） | `19` v5.16 | **新增** |
| D-145 | **删 `Face` 字段，工具集变更回到 `SetActiveTools`**（从 pi 搬回 Control 面）。理由：`Face` 预设了“工具面**必须**是每轮现算的函数”，而实际有三种做法（启动定一次 / 按事件改 / 不改）。`SetActiveTools` 三种都能表达，`Face` 只认一种，却占了 options 一位、每个 mod 都要理解。**业务需求（NPC 死了不能送礼）改走事件驱动**：监听世界变化 → `SetActiveTools`，比每轮算 256 种组合省。options `12 → 10`。**代价**：漏监听一个事件工具集就错，必须配「世界变化 → 要重算什么」清单 | `18` v3.5 / `23` 附一之三 | **新增** |
| D-146 | **删 `CheckpointPolicy` 字段**。打点时机是产品决策（说书人每章、江湖有灵过月），框架不替作者定。示例扩展监听 `TurnEnded` 自己打 label。~~**`Anchor` 不是独立概念**——它就一条 `LabelEntry`（`Kind = Anchor`）~~ **已废（D-153）**：连 `Kind` 一起撤，锚点外置为示例扩展 | `18` v3.5 / `19` A.4c / `20` §4 | **新增** |
| D-147 | **判据：options 字段与独立类型只许写“事实”，不许写“策略”**。事实 = 这个会话是什么（`SessionKey` / `SystemPrompt` / `Tools` / `Model` / `SaveRoot`）；策略 = 这个会话**应该**怎么跑（`Face` / `CheckpointPolicy` / 打点时机 / 工具集如何演变），一律下放示例扩展。**这条是 §2.3 推论 3「给能力不给决定」的可操作版**——原句太抽象，落到“对着字段表逐行问”才抓得住。~~`LabelEntry` 加 `Kind{Bookmark, Anchor}`~~ **已废（D-153）**：连 `Kind` 也撤了，entry 表一个字段都不加 | `PRINCIPLES` §2.3 / `ANTI-PATTERNS` A-6 | **新增** |
| D-148 | ~~**entry 表：pi 的 11 种全搬，只给 `label` 加一个 `Kind` 字段**~~ **已修订（D-153）**：`Kind` 撤回，改为「11 种全搬，**一个字段都不加**」。撤销此前两次改动：`custom_message` 不并入 `message`（合并理由必须是语义相同，不能是实现便利，见 `ANTI-PATTERNS` A-7）、`session_info` 不砍（mod 会改名，场景存在，见 A-8）。~~**唯一净新增是字段不是类型**~~ **已废（D-153）** | `20` §4 / §4.1 | **已修订，见 D-153** |
| D-149 | **缓存预热照搬 pi**，撤回“产品差异”的归档。内核给机制（`Off` / `Streaming` 默认 / `Idle` + pi 的决策公式与四个常量），**mod 在 `ModelOptions.CacheWarming` 给默认，玩家可 `SetCacheWarmingMode` 改**。判据：我们判断“不划算”是把三个 mod 的当前形态当成全体（A-8）；而玩家自己付 API 钱，与 coding 开发者是同一个需求 | `18` v3.6 / `19` A.4e2 / `23` §六之二 | **新增** |
| D-150 | **名字进 entries，不要 `names.json`**。`SetSessionName` 追加一条 `session_info` entry；三级兜底 `SessionName ?? DisplayName ?? Key 末段`。改名=追加（不改旧条目），不进上下文、不进 UI 对话流。**独立文件是第二处真相**，列表页扫末尾几条 entry 即可 | `20` §13.3 / `23` 附五 §六 / `19` A 面 | **新增** |
| D-151 | ~~**事件加 `CacheWarmingDecided`**（预热前一次，含 warmCost / missCost / 期望收益 / 建议动作），照搬 pi 的 `cache_warming_decision`；事件 `22 → 23` 种~~ **已废（D-156）**：它是**决策钩子**（要读返回值）不是 `AgentEvent`，`21` 的事件回到 **22 种**；归 `18` 决策点表第 5 项 | `21` v1.3 | **已废，见 D-156** |
| D-152 | **缓存预热的框架默认档 = `Off`**（机制照搬 pi，默认值不照搬）。pi 默认 `Streaming` 是因为它只服务一个 coding 场景（长 run、多工具往返、间隔接近 TTL）；我们要面对未知的第三方服务类型，**默认开等于替 mod 做了“愿意为续缓存花钱”这个决定**。判据：**默认值也是“决定”，内核默认取“不花钱 / 不产生副作用”的那一档**；mod 在 `ModelOptions.CacheWarming` 显式开启，玩家可 `SetCacheWarmingMode` 再改 | `18` v3.7 / `19` v5.20 / `23` §六之二 | **新增** |
| D-153 | **撤回 `label.Kind` 与 H 面（检查点）整面**：删 `GetAnchorsAsync` / `GetAnchorAsync` / `AnchorInfo` / `Status.CanAnchor` / `RunResult.CheckpointId`，`LabelEntry` 恢复成 pi 原样。**举证**：① pi 已有的三件就够（`LabelEntry` 起名、`NavigateTreeAsync` 回去、`tree-selector` 的 `labeled-only` 过滤）；② `Kind` 只省一次筛选，**省不了 mod 的语义存储**（“第 3 章的存档点”只能落 `custom` entry）；③ 它预设了“可回退点必须用 label 表达”（A-6 的毛病），而代价是改**会冻结的落盘格式**。锚点外置为 `samples/Checkpoints`。**`20` 的 entry 表由此变成「0 种 entry + 0 个字段」，100% 等于 pi** | `20` v0.11 / `19` v5.21 / `25` v0.2 | **新增** |
| D-154 | **补虚拟模型**（pi 有、我们误删）。`RegisterModelRouter(VirtualModelDefinition)` 是第 8 个入口；`ModelInfo.IsVirtual`；`route(request)` 四档 `reason`（User / Continuation / Retry / Direct）；状态存 branch 的 `custom` entry（`pi.virtual-model-state`）。**为什么是注册面不是 options 字段**：路由规则是**策略**（每请求现算，要看 reason/previous/state/messages），按“options 只放事实”不能进 options；**为什么不能外置**：`route()` 必须在发请求前被调用，扩展拿不到那个点。**误删原因**：`D-044` 砍 `ModelRuntime` 时被连带带走，而 `virtual-models.ts` 并不依赖 `ModelRuntime` | `18` v3.8 / `19` A.4e3 / `23` 附一之四 | **新增** |
| D-155 | **判据：偏移的方向由“能不能外置”决定，不由“重不重要”决定。** pi 有、我们砍了 → 若该能力**不能**用现有机制 + 示例扩展表达（要在别人的流程中间改状态），就是欠账，必须补（虚拟模型）；pi 没有、我们加了 → 若能外置，就是加戏，必须撤（`label.Kind` / `Anchor`）。**这条把“要不要偏离”变成当场能回答的问题**，是 §2.3 推论 3 与 §6.1 三分支的合并可操作版 | `PRINCIPLES` §6.1 / `25` §五 | **新增** |
| D-156 | **`CacheWarmingDecision` 是第 5 个决策点，不是 `AgentEvent`**（撤回 `21` v1.2 的加法）。四条语义照搬 pi：① 扩展抛异常 → 回退到框架决定，不阻断；② `Stop` 结束预热直到下一次真实请求；③ **允许双向覆盖**（框架说 Stop，扩展可说 Warm）；④ `ExtensionOverride` 暴露给 UI。**三种 stop reason 分开**（stopped by extension / below threshold / economics unavailable）。**触发时机只在预热定时器到点**，不是每轮请求前。`Status.CacheWarming.Decision` 补全 7 字段（Phase / WarmCost / MissCost / ContinuationProbability / ExpectedSavings / EconomicsAvailable / Action） | `18` v3.9 / `19` v5.23 / `23` §六之二 / `ANTI-PATTERNS` A-11 | **新增** |
| D-157 | **三面拆分保留，但判据改为「改不改状态」，且 ctx 是第四类面。** ① `Read` = 不改任何状态；`Control` = 改本次运行/会话状态；`Admin` = 改生命周期/装配/凭据。按此判据 **`NavigateTreeAsync` 从 Admin 移到 Control**（它移动 `leafId`，玩家会直接用）。② **`IExtensionApi` / `IToolContext` / `CommandContext` / 钩子参数是“不同时机的窄视图”，与“同一对象的三个面”是两个维度**——混成一张表就会漏消费者（v5.25 把扩展整个归成“注册期对象”，于是漏了“运行期要读状态”）。③ **“为什么窄”的理由重排**：机制保护（工具中调 `RunAsync` 会递归/破坏配对，与恶意无关）> 默认正确 > 意图声明；**“安全”降为顺带好处**——源码交付下作者能改，拿安全当理由自欺（且 `PRINCIPLES` §2.5 本就写明不假设恶意）。④ 与 pi 的差异表 `7 → 11` 项，补 `ctx 宽度` / `ui` / `会话内容` / `abort` | `18` v3.11 / `19` v5.25 / `ANTI-PATTERNS` A-12 | **新增** |
| D-158 | **框架不定义 UI 数据结构**（v5.26 / v0.13）。`ChatItem` / `ChatView` / 投影函数从内核移到 `samples/UiProjector`；`GetHistoryAsync` 返回 `SessionEntry` 分页（**原料**），新增 `GetRecentEntries(max, kinds)`。**理由**：UI 是主线程 + prefab + 样式，是 mod 的产品层；同一份对话，药老要气泡、说书人要文稿、江湖有灵要事件日志，框架定不了。**“一个都不用”必须是完整路径**：`RunAsync` → `RunResult.FinalText`（过月批处理）。**判据**：它的缺席会让结构塌一块吗（会 → 基础件）；它有默认行为吗（有 → 算心智成本）。三样原料（`Status` / `entries` / `UiDelta`）都是**拉取式**，不调即无，所以进内核几乎零成本 | `19` v5.26 / `20` §7 / `25` / `26` | **新增** |
| D-159 | **所有 UI 相关入口全部参数化**：首次加载条数 `GetRecentEntries(max=50)`、每页条数 `HistoryQuery.Limit=50`、**加载哪些 entry** `kinds` / `Kinds`（11 种 `EntryKind`）、文本过滤、**只订哪几类事件** `Subscribe(listener, kinds)`。**默认值一律取「不做事」那一档**（`null` = 全部），例外是 `50`（“总要看点什么”）。**不给“订阅 Status 的某几个字段”**——`Status` 是拉取式 record，读全量与读一个字段同价；订阅过滤只对推式（事件）有意义 | `19` v5.26 / `20` §7.3 | **新增** |

### J 从江湖有灵倒推的结论（2026-12-12）

> **来源**：`docs/jianghu/`（21 份拆解文档 + 15 条候选需求 R1–R15）。
> **判据**：仍然走 `08` 三问——**"江湖有灵有"不算理由**，要问"它为什么需要"和"是不是所有 AI mod 都会需要"。

| 编号 | 结论 | 出处 | 状态 |
|---|---|---|---|
| D-183 | **工具要声明副作用类型（`SideEffectKind`：`None` / `Idempotent` / `Accumulative`）。** 判据只有一条：**同一个操作做两次，结果会不会变**。只有 `Accumulative` 才走预写日志——**按需付出，不给 `read`/`write` 加负担**。默认 `Idempotent`（现有工具全是幂等的） | `24` §六之二 / `jianghu/18` | **新增** |
| D-184 | **预写日志用 `custom` entry，零新增 entry 类型。** 工具「意图」写成 `customType: "tool_pending"`，派发标记写成 `"tool_dispatched"`，结果仍走 `message`（`role: "toolResult"`）。**`AppendEntry(customType, data)` 早就存在**——`20` §5 的「0 种 entry」保持不变 | `20` §4.6 / `jianghu/18` | **新增** |
| D-185 | **框架自动预写，mod 只声明。** 「执行工具之前」这个时机只有框架知道（`D-103` 的判据「需要时机 → 进框架」）；mod 只写一行 `SideEffect = Accumulative` | `24` §6.2.3 | **新增** |
| D-186 | **我们不需要 `CommittedExchangeId`。** 江湖有灵需要它，因为它的「工具执行」和「对话提交」是两步；我们是「执行完立即写 `tool_result`」，**不存在「做完但没写」的窗口**。判据就是「有 `tool_pending` 无 `tool_result`」 | `20` §4.6.5 / `jianghu/18` §五 | **新增** |
| D-187 | **上下文「现场」段内部分两层：可操作项 / 可查询项。** 可操作项（能给的物品名、能传的武学名）**预加载前 N 项 + 指路**——名字现成，模型当轮就能动手，**省掉一整轮往返**；可查询项（关系网、生平、历史）**零预加载，只给工具名**。**截断上限按使用频率分配，不是一刀切**（可赠物品 800，可传技艺 320） | `29` §3.1.1 / `jianghu/14` §九 | **新增** |
| D-188 | **技能（规则）与工具（能力）解耦。** 千里传音时**工具集变、技能目录不变**——「赠药」的规矩还在，只是递不过去。判据：**「这件事是"不会"还是"不能"？」** 不会 → 改技能；不能 → 改工具集 | `29` §3.1.2 / `jianghu/20` | **新增** |
| D-189 | **UI 四条原则（mod 侧，不是框架机制）。** ① **懒生成**：不在玩家没看的时刻生成长文本；② **立即安排 + 事后结算**：优于「排队等过月」；③ **草稿抑制**：有工具的轮不流式显示正文（判据是「轮级」不是「消息级」）；④ **重试清空 + 思考遮蔽**。**框架只管给原料，怎么做体验是 mod 的事** | `26` §三之二 / §三之四 | **新增** |
| D-190 | **跨会话资源调度进框架（R3）。** 性质不是"优化"是**"防失败"**：60 个 session 同时跑 → 60 个并发请求 → 429 雪崩 → 全部重试 → 再雪崩。**mod 看不到别人的 session 在抢槽**，所以调度必须框架给（`RunAsync(..., priority)` + 框架调度器，可替换）。**我们现状：只有会话内队列，无并发上限，429 靠事后重试** | `jianghu/90` R3 | **新增** |
| D-191 | **UI 投影要一条过滤规则（R13）。** 江湖有灵的 `Turns` 只有文本，UI 不用过滤；我们的 session 含 `toolCall` / `toolResult`，**不过滤会让玩家看到 JSON**。默认规则：**UI 读面只显示 user/assistant 文本，过滤掉工具消息**；mod 可覆写 | `jianghu/90` R13 | **新增** |

| D-192 | **`ITool.ExecuteAsync` 收一个参数对象 `ToolInvocation`，不收散参数。** 里面四个字段：`ToolCallId`（provider 给）/ **`InputId`（框架给，稳定）** / `Name` / `Arguments`（已净化已校验）。**理由**：加字段不破坏签名——`InputId` 就是这次加进来的（R2 的幂等键，`ToolCallId` 重试时会变所以不能当幂等键）。返回类型直接复用已有的 `Core.Tools.AgentToolResult`（6 字段），不另造 | `24` §8.2.1 / `jianghu/18` | **新增** |
| D-193 | **`IContextSection.Build` 同步、只加不改、不碰 Unity API。** 三条硬约束：① 同步（装配在后台线程，异步会打乱分段顺序）；② 不能碰 Unity API（要数据从 `ctx` 拿快照）；③ 只加自己一段（改别人的会破坏前缀缓存、顺序不确定、无法审计）。**代价已知并接受**：不能做向量检索召回——关键词打分够用（江湖有灵就是关键词）。与 pi 的 `on("context_with_system")`（能改整个 messages）是**有意收窄**，不是能力缺失 | `24` §8.2.2 / `29` | **新增** |
| D-194 | **`CompactionPlan.EntriesToCompact` 给完整 `SessionEntry`，不只给 ID；并且声明「保留点」而不是「删除集」。** 理由一：`SummarizeAsync` 本来就要把原文喂给模型，原文已在内存，多一个引用不增加成本；理由二：**它是「压缩前提炼记忆」的唯一入口**（D-184 的落点）；理由三：删除集可能算错（漏删/多删），`FirstKeptEntryId` 是单点 | `24` §8.2.3 / `jianghu/17` | **新增** |
| D-195 | **`IPromptTemplate` 用 `SourceId`（如 `skills/review.md`）而不是 pi 的 `filePath`。** 理由：我们的资源是多 root（`29` §七），`filePath` 会泄露绝对路径且跨机器不稳定。**同时明确它和 `CommandDefinition` 的分工**：前者「展开文本成一条 user message」（无副作用），后者「执行代码」（可能有副作用） | `24` §8.2.4 / `29` §七 | **新增** |

| D-196 | **`IToolGuard` 的语义收窄为「授权」，不是万能拦截器。** 只判一件事：这次调用该不该放行。**拒绝要回给模型**（`IsError = true` 的 `toolResult`，带理由），不是静默拒绝——这是 `08` #11 三态的应用（「已尝试但被拒绝」是明确状态）。**划出去的**：工作区内外由工具自己的参数校验管；「禁掉某类工具」由 `SetActiveTools` 管；审计由 `toolResult` 管。对应江湖有灵的 `HighRiskActionAuthorization` | `24` §8.3.1 / `jianghu/19` | **新增** |
| D-197 | **`ICommandContext` = `IToolContext` + `SetActiveTools` + `SetModel`，不给 `exec` / `navigate` / `fork` / `withSession`。** 理由：无 shell（`28`）；导航与分支在 Admin 面，命令不该直接调；群聊是 mod 自己协调的。**`SetActiveTools` 必须给**——`/scene remote` 这类命令要能改工具集 | `24` §8.3.2 | **新增** |
| D-198 | **`VirtualModelDefinition` 只定形状，实现后置。** 形状照搬 pi 的四个字段（`Reason` / `Previous` / `Failed` / `State`）——它们是「自动降级 / 成本路由 / 能力路由」的基础。**后置理由**：依赖未定的 `model-runtime`，且大部分 mod 不需要。接口留着，将来补实现不改契约 | `24` §8.3.3 | **新增** |
| D-199 | **`IExtension` 拆成两个接口：`IExtension`（mod 实现，2 个成员）+ `IExtensionHost`（框架提供，注册面）。** 三条理由：① 分离「我要注册什么」和「你往这里注册」——否则 mod 作者会以为要重写 `Register*`；② **框架能控制注册时机**：`InitializeAsync` 返回后 `Register*` 全部抛异常，因为**运行中加工具会改 `tools` 数组 → 缓存失效**；③ 和 pi 一致（`(pi: ExtensionAPI) => { pi.registerTool(...) }`）。**`24` §六 的 8 个 `Register*` 仍是 `AgentSession` 的成员，不变**——`IExtensionHost` 是它们的受限视图（`D-157` 的窄视图） | `24` §8.3.4 / `D-157` | **新增** |

| D-200 | **分析外部项目产出的不是「要抄什么」，是「判定表」——区分「场景必然」与「产品选择」。** 判据：它依赖「游戏配合 / 进程外 / SQLite 权威」吗？都不依赖且是场景必然 → 框架引入；是它的产品选择 → 留扩展 / 留改源码（文档要说清怎么改）。**前提是「交付形态为源码引入」**——`AgentOptions` 的 20 个钩子对改源码的 mod 本来就可用，所以**问题不是「能不能做到」，是「该不该进框架」**。**因此「框架不引入」不等于「丢失」，只是留在第二三层**（不改源码 / 改源码 / 改造成 OGA 的样子）。已用同一判据判过江湖有灵的工具执行记录（场景必然 → 引入 `SideEffectKind` + `tool_pending`） | `docs/oga/README.md` §一~§五 | **新增** |
| D-201 | **功能改造与 pi 移植都要「文件级 + 引用级」解耦，保证可拆。** 四条规则：① **一个关注点一个文件**（不学 pi 的 `agent-session.ts` 4479 行；学 OGA 的 24 个小文件）② **模块间不直接引用**（通过接口 / 事件连接，删 A 不影响 B）③ **每个模块自带开关**（删文件 = 删功能，注册点集中一处）④ **对外契约不变**（53 成员不改，改造全在内部）。**适用范围**：`Runtime`（未写）与 OGA 式改造（待引入）**必须守**；`Core`/`Ai`（25k 行已对齐 v1.8）不强求，但新增内容要守。**推论**：文档也要跟着拆——每个机制独立成节，标明「依赖谁 / 被谁依赖 / 怎么删」，这样「要不要引入」读完一节就能决定 | `docs/oga/README.md` §六 | **新增** |

| D-202 | **判据补充：「这个信息事后能重建吗？」——能重建就不必存，不能重建就必须存。** coding 的上下文是**文件 + 对话**，开发者能重读文件，所以 pi 不需要「请求记录」；游戏的上下文含**游戏状态**，状态已往前走**不可重建**，所以必须存快照。**这条判据来自 R17 的分析**：pi 的 11 种 entry 能回答「用的哪个模型 / 说了什么 / 压缩了什么 / 哪条被改」，但**不能回答「这次请求实际发出了什么 messages / 当时工具集是什么 / 当时的 systemPrompt / 当时的参数」**——**它是「对话记录」不是「请求记录」**。**可回头检验 R1–R18 全部条目** | `docs/oga/README.md` §五之二 / `docs/oga/10` §2.7 | **新增** |

| D-203 | **`AgentSession` 的 53 个成员按「能不能迁移」四分：30 直通 / 14 改名合并 / 6 自造 / 3 转发。** 核实结果（2026-12-13）：**① 3 个是转发**——`ListAvailableModelsAsync`（pi 在 `ModelRuntime.getAvailableSnapshot()`）/ `Credentials`（`getAuth()`，`agent-session.ts:556/611`）/ `ModelCatalogAdmin`（`ModelRegistry` 由 `AgentSession` 内部 `new`，`:3723`），**层归属从 R3 改为 `Ai`**（按「层 = 判断逻辑归谁」）；**② 1 个是自造**——`SetGenerationParams`（pi 里 `temperature`/`topP`/`setGenerationParams` **全 0 命中**，它把生成参数当模型自带属性，不开放给使用者；我们需要它是因为**游戏场景要按场景调温度，而玩家付 API 钱**）。**另 5 个自造**：`GetHealthAsync` / `GetCrashesAsync` / `GetRecentEntries` / `BuildContextPreviewAsync` / `DisplayName`——全部服务「可观测性」，pi 不需要因为开发者就在进程旁边，我们需要因为使用者是 mod 作者、看不到运行现场。**所以「照 Pi.NET 抄 `AgentSession`」只能解决 63%，剩下 37% 必须按需求设计** | `30-AgentSession-迁移分类.md` / `24` §三/§四/§五 | **新增** |


---

## 二、已废决策

| 原结论 | 废于 | 替代 |
|---|---|---|
| 「扩展点位四个够用，不需要更多」 | 2026-11-28 | D-050 / D-054：类型定义搬全，触发点按功能 |
| 「`settingsManager` 砍掉」 | 2026-11-28 | D-042：保留为不可变 `PiSettings` |
| 「`sessionManager` 砍掉，内部造」 | 2026-11-28 | D-043：保留为 `ISessionStore` seam |
| 「`tools/` 4,927 行全砍」 | 2026-11-28 | D-046：留 6 个基础文件工具 |
| 「`branch-summarization` 不做，需求被 checkpoint 覆盖」 | 2026-11-28 | D-070：要做，且与 `navigateTree` 捆绑；「回退（作废）」与「分支（保留）」是两件事，都要 |
| 「`crash-log.ts` 砍」 | 2026-11-28 | 改为「改」：借限额与过期策略，实现重写（线程池异常它抓不到） |
| 「`sdk.ts` 砍」 | 2026-11-28 | 改为「改」：它是 `CreateSession` 的原型，不是 RPC |
| 用「coding 专属」标签直接判定不做 | 2026-11-28 | 标签无判据，改用 D-061 两条判据逐条论证 |

---

## 三、待回填（等 `19`–`23` 给答案）

| 待定项 | 由谁回答 | 回填后要更新的条目 |
|---|---|---|
| `IToolFace` 的精确签名（每轮调 / 每次 run 调） | `19` | D-047 |
| `IResourceSource` 的接口签名 | `19` | D-049 |
| `IExtension` / `IExtensionApi` 的注册面 | `19` | D-050 / D-054 |
| `IToolGuard` 的签名与插入位置（before / after 各在哪一步） | `23` | D-052 |
| ~~`CheckpointPolicy` 的取值~~ | — | **已废（D-146）**：字段已从 options 删除 |
| `ICompactionStrategy` 的签名 | `20` | D-038 / D-052 |
| ④ `Assemble` 的组装规则 | `20` + `21` | D-031 |
| `options.Store` 是否作为第 12 个字段（注入 `ISessionStore`） | `19` | D-040 / D-043 |

---

## 附录：判定词判据

| 判定 | 判据 | 反例（不该用这个词） |
|---|---|---|
| **搬** | 概念与结构都不变，只换语言 | `session-manager.ts` → 加 checkpoint 字段，就不是纯搬 |
| **改** | 概念保留，结构重写（Unity 生态或业务不同） | 把「整块重写且概念也换了」叫改 |
| **框架能承载** | 接口已够，加实现时不改框架 | 需要新增点位才能加 → 不是承载，是「现在不做」 |
| **不做** | 场景永远不发生，或需求被别的机制覆盖（写明被谁覆盖） | 用「coding 专属」「以后再说」当理由 |

---

## 附：本表的读法

- **想看「现在按什么做」** → 只读第一节
- **想知道「为什么不那样做」** → 第二节指向被废的结论，理由在对应文档正文
- **想知道「还有什么没定」** → 第三节
- **想判一个新问题** → 先查附录的判据，再查第一节有没有同类先例
