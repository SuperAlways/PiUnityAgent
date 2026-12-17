# TODO · 设计期待办（谁负责什么）

> **用途**：把“这次不讨论”的东西挂起来，并指明**归属文档**。没有归属的，写“待定”，不许沉默。
> **规则**：每完成一份文档，回来把对应行的状态改掉；新增待办必须同时填“归属”。
> **状态**：v2.19（2026-12-17 Unity 真机验收收口：**#55 标已完成**——`tests/unity-verify/` 增真实 API 模式（`RealGatewayTransport` + T10 write→read 真磁盘闭环）与 5 编辑器 × Mono/IL2CPP 10 个 Player 实跑 T1–T10：**9 格 10/10**，2021.3.45f1 IL2CPP 6/10（T4/T5/T7/T10 失败系 Unity 2021.3 IL2CPP AOT 引擎限制：`System.Text.Json` 反射元数据实例化 `JsonPropertyInfo<Nullable<ModelThinkingLevel>>` 无 AOT 代码；试 `OptimizeSpeed` 与 `link.xml` 无效；同 DLL 在 2021.3 Mono 与 2022.3+/6000.x IL2CPP 全过）；**原版 Unity 2022.3.62f3c1 许可已恢复并验 10/10（Mono+IL2CPP）**；**#48 / #54 / #56 不变**）。v2.18（2026-12-17 P6 收口：**#47 标已完成**——加密凭据落盘：宿主可选接口 `ISecretProtector`（2 成员）+ `EncryptedCredentialStore`（`<WorkspaceRoot>/auth.json` 整条 `Credential` 密文 + 外层 base64，明文 key 不落盘；`Protect` 返 null → 内存生效不写文件；`Unprotect` 返 null → 跳过该条）+ `SessionHost` 接线（宿主同时给根与保护器才接，否则 `InMemoryCredentialStore`）；`Net8Host` 用 Windows DPAPI（`ProtectedData` 4.4.0，CurrentUser）；**#22 标已完成**——会话轮转：`SessionRotation`（主档 > 32 MB 在打开会话装配完成后轮转：先写 `<key>.<n>.archive.jsonl` 并读回校验行数 + header，成功才删主档、新主档新 `SessionId`；失败清残留归档、主档不动、不阻断打开）+ `GetHistoryAsync` 先主后档（n 降序、归档按需读）+ 主档 > 64 MB → `GetHealthAsync.Detail` 提示 + 诊断 Warning（不改 `Verdict` / `Issue`、不加 `HealthIssue` 值）；**#48 不变**（仍挂账待裁）、**#54 不变**（仍无入口；事件仍 22/24）、**#55 不变**（🟡 半关：团结引擎已验，原版 Unity 2022.3 待许可）、**#56 不变**（三项 `PiSettings` 字段仍无消费者）；#35 不变）。v2.17（2026-12-17 补跑 Unity 真机验收：**#55 已在团结引擎 2022.3.62t20（Unity 2022.3 内核）Win64 Player 上把 Mono + IL2CPP 两条后端各跑 9/9 PASS**（`tests/unity-verify/`，spec §11.4）；原版 Unity 2022.3 因 `UnityEntitlementLicense.xml` 离线有效期 2026-12-10 到期仍待许可）。v2.16（2026-12-16 P5.9 收口：**#17 标已完成**——`27` §4.4 复核结论**保留三层**（三问答案均「能」，不合并；D-391）；**新增 #55**「Unity 真机验收未跑（spec §9.3 8 条人工清单）」；**新增 #56**「`PiSettings.ColdAfter` / `MaxConcurrentRuns` / `IdleThreadTimeout` 仍无消费者（P5 未收）」；**#47 不变**（仍 P6 结转）、**#48 不变**（仍挂账待裁）、**#54 不变**（仍无入口；事件仍 22/24）；#22 不变（P6 结转））。v2.15（2026-12-16 P5.8 收口：**#36 标已完成**——`Diagnostics` 8 字段（`Environment` / `ConfigSummary` / `Crashes` / `ResourceDiagnostics` / `PendingWriteCount` / `UnresolvedQuarantineCount` / `RecentContextSnapshots` 最近 5 条 / `LogTail` 恒空，D-361；`D1` 改写）；**#52 标已完成**——裁「两件事」：`HealthPolicy` 补第 4 字段 `MaxConsecutiveFailures = 3`（失败上限 ≠ 重启上限，`MaxRestarts` 留 P5.9；D-359）；**#53 标已完成**——`PiSettings` 补第 5 字段 `RetryPolicy`（`RetryPolicy = new()`，`SessionHost` 内部下传，`AgentSessionOptions` 11 字段不动；D-359）；**#54 不变**（`CommandStarted` / `CommandEnded` 仍无生产者）；**记实**：`UsageEntry` 唯一的新写者是缓存预热（`UsageEntry{Kind="cache_warm"}`，预热成功时写；统计聚合同时读 assistant `Usage` 与 `UsageEntry`；D-375）；#47 不变（仍 P6 结转））。v2.14（2026-12-16 P5.7 收口：**#51 标已完成**——`ResourceCatalog.Prompts` 仍用 `ResourceItem`（`SourcePath = IPromptTemplate.SourceId`、`ModelVisible = true`；`IPromptTemplate` 只落注册 + 目录，D-345）；**新增 #54**——命令执行器（`TryDispatchCommandAsync`）/ 模板展开执行无入口、十阶段未认领；**#47 不变**，仍 P6 结转）。v2.13（2026-12-15 P5.6 收口：**#39 标已完成**——`ContextPreview` 4 字段 `(SystemPrompt, Messages, Tools, Sections)`（D-306，`24-b` 已定稿）；**#47 不变**，仍 P6 结转）。v2.12（2026-12-15 P5.5 收口：**#47** 补状态——P5.5 已做适配 + 内存 store，加密落盘 → P6 结转；**#51 不动**，仍待 P5.7 复核；`37` 的 `CredentialStore` 形态更正为 `interface`）。v2.11（2026-12-13 **收口 #43 / #49 两条会改形状的账**）。**本次改动**：**D-265** `WorldId` 归 Host 级（`ISessionHost` 3 → 5 成员，不影响 54）；**D-266** `RunToolAsync` 补进 Control 面（**54 → 55**）、`GetPendingMessagesAsync` 不补。**从此 P5 可以开工——两条会改形状的账都清了。** v2.10（2026-12-13 A8/A9/A10 收口后新增 #49 ~ #50）。 `23` v2.18 / `24` v0.9 / `24-b` v1.1 / `26` v0.6 / `27` / `31` §六 / `PROGRESS` 同步）后挂两条——**`#49` `WorldId` 没有生产端**（A9 挖出的真缺口，会改 `18` 的接口形状）、`#50` `ToolInvocation.Arguments` 的类型（`24-b` 只写了"已净化已校验"没写类型）。**同时收口两条过期待定**：`21` §十一-1 与 `27` §3.2 的"`IAgentTrigger` 全文零定义"（`19` A.4a 早就补了）。v2.9（2026-12-13 A7 收口后新增 #44 ~ #48）：新建 `37-四个窄接口.md`（4 个窄接口定档，D-242~D-251；`19` v5.34 / `24` v0.8 / `35` v1.2 / `PRINCIPLES` v1.7 / `24-b` 同步）后挂五条——`#44` OAuth 登录要不要进 `ICredentialStore`（判"本期不加"）、`#45` `AgentSessionOptions.LlmGateway` 这个 seam 够不够、`#46` `ModelPricing` 要不要 `Tiers`（判"不要"）、**`#47` 加密凭据存储的实现落点**（`Ai.FileCredentialStore` 是明文，Runtime 不能直接用）、`#48` `RefreshModelsAsync` 失败的 diagnostic 走哪条通道。**同时补强一条**：`#8` 的结论被 D-242 落实（`19` B.6.5 那份 `GetThinkingLevels(ModelRef)` 已删）。v2.8（2026-12-13 A6 收口后新增 #39 ~ #43）。

---

## 一、挂起（按依赖排序）

### 1.1 未完成（真账）

| # | 事项 | 归属 | 状态 |
|---|---|---|---|
| ~~**11**~~ | ~~**`Core` 的 abort 漏 `tool_result`**~~ | `23` §6.1 + `Core` 代码 | ✅ **已修 `5ce0ceb`**（2026-12-07 核实） |
| **12** | **参照版本落后**：本地 pi 停在 `v1.5.0`，上游已 `v1.8.0`（3581 提交）；Pi.NET 上游已对齐 v1.8.0，本地停在 11-05 | 本文 §1.3 | 🟠 已建本地分支 |
| **13** | **`agent-session.ts` 的 351 行改动未逐块审**（4479 → 4616 行，30 余处小改）。已确认**公开成员无增删、事件类型逐字相同**，但内部行为改动未逐条看 | `19` / `21` | 🟡 已核接口，未核行为 |
| **14** | **`24` §九-3 已判**：`ReloadAsync` 后**不发事件**（pi 没有 `resources_reloaded`；它做的是重发 `session_start`，而我们的 Reload 不动扩展，语义更窄）→ 让 UI 自己重拉 | `24` §九 | ✅ 已判（不发） |
| ~~**15**~~ | ~~**`24-b` DTO 细节**~~ | `24` / **`24-b`** | ✅ **已交付**（2026-12-13，A6）→ [`24-b-DTO汇总.md`](24-b-DTO汇总.md)。**实测与账上差得多**：类型总量"约 85" → **150 个名字**；事件 payload"已全部定义" → **20/24 零定义**；零形状"3 个" → **8 个**（5 个已定，3 个挂账/转出）。**三条纪律**：只抄不改 / 冲突留裁决 / 零形状先判该不该定 |
| **16** | `18` **四项类型成员**：`ISessionStore` / `IToolGuard` / `IResourceSource` / `IExtension` 只给了名字。**A6 进展**：`IToolGuard` ✅（`24` §8.3.1 已定稿）/ `IExtension` ✅（`24` §8.3.4 已定稿）；**`IResourceSource` ✅ 已定**（D-269②：按 `29` §七 的 `Roots` 版，`19` B.6.7 版作废；原写"🟡 两处形状冲突"）→ 拆成 **#41**；`ISessionStore` ⬜ 仍只有名字 | `24-b` / **#41** | 🟡 3/4 定 + 1 挂（`ISessionStore` 待 P5.2） |
| ~~**17**~~ | ~~**`27` §4.4 失效条件**：`Runtime` 写完后回看 R2/R3 这条线有没拦住过真实改动；一次都没有就合并成两层~~ | `27` / 实现期 | ✅ **已完成（P5.9，2026-12-16）**：复核结论**保留三层**（三问答案均「能」：UI 逻辑写进投影被 `Projector` 纯函数拦 / mod 特判写进 session 被扩展拦截外置拦 / 装配顺序变更靠 R3 归属认出）；`27` §4.4 已标「P5.9 复核：保留三层」；D-391 |
| **19** | **`ErrorMessage` 无上界**（`AnthropicMessages.cs:266` 的 `$"{StatusCode}: {errorBody}"` 全文进消息，无截断）。**已核：目前没有任何 UI 消费方**——`AgentState.ErrorMessage`（`AgentState.cs:135`）被写入，但读它的只有测试；UI 还不存在（Runtime 0 个 `.cs`）。所以"截不截断"**现在没有依据可判**。Pi.NET 的做法：只在 Mistral 处截 4000（`MaxMistralErrorBodyChars`）、遥测截 500。**⚠️ 触发条件：`20` §7 的 UI 投影定稿时一起定**——那时才知道 UI 会不会渲染它、渲染成什么 | `Ai` / `20` §7 | ⬜ **等 UI 投影，不阻塞当前**
| **21** | **`PORTING.md` §3 有 3 条既有的假 🟡**（`AgentSession.cs` / `ExtensionLoader.cs` / `PackageManager.cs` 均不存在），不在 Task 3 处理的 18 条 ⬜ 内。同类问题：**状态列与「我们的文件」列都需按代码重核**，不只是 ⬜ 行 | `PORTING.md` | ⬜ 文档欠账 |
| **22** | **session 无轮转**：`08` §七之一 要求"超限轮转或拒绝"，但 `20` 没有轮转设计，单文件可无限增长（估算 15–58 MB/年，极端挂机会到几百 MB）。**2026-12-06 更新**：`docs/jianghu/14-L4-2` 给出了更好的方案——**热冷分离**：主文件只留近期（有上界），被摘要覆盖的原文移到 `*.archive.jsonl`（只追加、不可变），**先写归档并校验成功，才允许从主文件删除**；`GetHistoryAsync` 分页先读主文件、读完再读归档。比"按大小轮转"语义更干净（移走的都是"已有摘要替代"的）。**倾向改为这个方案**，但仍待 Runtime 阶段验证。**要做的**：`GetHealthAsync` 在单文件 > 64 MB 时报一条 warn | `20` / Runtime | ✅ **已完成（P6，2026-12-17）**：裁「按大小轮转 + 热冷分档」——`Host/SessionRotation.cs`：主档 > **32 MB**（`RotationThresholdBytes`，`internal static` 可调、测试隔离并行并还原）→ **只在打开已有会话时**（装配完成、含 `Quarantine.RecoverAsync` 写保护恢复扫描之后；`SessionHost` 拿 `SessionRotation.Gate` 串行）轮转：读主档 → 写同目录 `<sanitizedKey>.<n>.archive.jsonl`（`n` 从 1 起取第一个未占用；**`k.1` 最旧 … `k.n` 最新 → 主档**）→ 读回校验（行数相等 + 首行 header 可解析）→ 成功才 `DeleteAsync` 主档并 `SessionFacts.ResetAfterRotation()`（新 `SessionId`、链从 root 起）；校验 / 写失败 → 删残留归档、主档不动、不阻断打开（记诊断）。`GetHistoryAsync` 先主后档：主档翻尽或为空 → 按 `n` 降序读归档（按需读，不预载内存索引；游标可在归档）。主档 > **64 MB** → `GetHealthAsync.Detail` 附 `session file is <n> MB (exceeds 64 MB; rotation pending)` + `BuildDiagnosticsAsync` 的 `ResourceDiagnostics` 一条 `Warning`（不改 `Verdict` / `Issue`、不加 `HealthIssue` 值）。断言：`SessionRotationTests` T28–T30（+ 阈值不触发 / 校验失败）。`39` §三之三结转行已填结果；`#35`（R17 snapshot 进归档）仍挂待需求 |
| **23** | **`ITool` 签名的两处收口**（A1 登记，未私改）：① `Parameters` —— `23` 写 `JsonObject`、`24` §8.2.1 写 `JsonNode`，**建议 `JsonObject`**（`Core.AgentTool.Parameters` 实测就是 `JsonObject`）；② 返回类型 —— `23` 写"`ToolResult` 是 `AgentToolResult` 的工厂"、`24` 按 D-192 直接返回 `AgentToolResult`，**以 `24` 为准**，`26` 的 L1/L2 示例还在写 `ToolResult.Text(...)`，要一并改 | `24` §8.2.1 / `23` §5.3 / `26` | ✅ **已收口（A10 / D-260·261·262）** |
| **24** | **写保护的五项待定**（`23` §十）：entries 追加写的 flush 策略（`tool_dispatched` 丢了就是把"不确定"误判成"确定没派发"）/ 隔离记录跨存档（`SessionKey` 变了作废还是继承）/ 误声明 `Idempotent` 的代价（运行时查不出来，只有作者能查，要不要进 `Diagnostics`）/ `ReconcileAsync` 的跨线程细节 / `ResolveQuarantineAsync` 与并发（建议要求空闲） | `23` §十 | ⬜ 实现期前要定 |
| ~~**25**~~ | ~~成员 53 → 54 的计数同步~~ | ✅ **已扫完（2026-12-13，B11）**，且 **一次扫到 55**（D-266）——`08` / `15` / `17` / `25` / `27` / `30` / `PROGRESS` / `README` / `jianghu/README` / `oga/README` 全部同步；`30` 的迁移四分 **自造 7 → 8**、`Admin 8 → 9`、`Control 22 → 23` | `34` §4.2 | ✅ **已扫** |
| **26** | **成功结果的作者面工厂**：`Core.Tools.AgentToolResult` 只有 `FromError(...)`，**成功结果要自己 `new` + 手写 `ContentBlock[]` / `TextContent`**（`26` L1 已按真实形状改）。**要不要在 R2 补 `ToolResults.Text(...)` 之类的工厂**——补在 R2，不动 `Core`（`Core` 与 pi-agent-core 逐文件对齐，加静态工厂是偏离，要举证）。判据：每个工具都要写 5 行样板 = 作者面缺陷 | `26` L1 / `24` §8.2.1 | ⬜ 待定 |
| **27** | **pi 的 `tool_call` 扩展点到底能不能改参数**：`18` 附录 B 记"可阻止、可改参数"，而 `Core`（对齐 pi-agent-core）的 `beforeToolCall` **不能**（`BeforeToolCallResult` 无 args 字段）。两者是 pi 的两层，**不能互相推论**。影响 D-210 差异 1 | `35` §3.1 / §十一-1 | ⬜ 待核（并入 #13 的逐块审） |
| **28** | **pi 的 38 事件清单**：`docs/upstream/` 两份报告都没有 `AgentSessionEvent` 的并集，所以"哪 14 个没搬、为什么"现在无法逐条判。**在拿到清单之前，任何"我们漏了某个事件"的结论都是猜测** | `35` §八 / §十一-2 | ⬜ 待补（与 #27 同批） |
| ~~**29**~~ | ~~**拦截点依赖的五个类型零形状**~~：`CompactProposal` / `CompactDecision` / `NavigateProposal` / `NavigateDecision` / `CustomEntrySnapshot` | `24-b` §3.2 | ✅ **已收口**（2026-12-13，A6 / D-239）。**四个拦截点类型已新定**。**`CustomEntrySnapshot` 其实早有形状**（`19` A.4f：`EntryId` / `TimestampUtcTicks` / `Data`）——**本条把它算进"零形状"是错账**，已改 |
| **30** | **`OnThinkingLevelSelect` 的"只改强度"怎么在框架侧强制**（D-210）：签名上只给 `ModelThinkingLevel?` 是第一道；运行时把 `AgentRequestUpdate.Model` 断言为 null 是第二道。第二道不做的话，mod 换个签名写法就能换模型 | `35` §3.3 / §十一-3 | ⬜ 实现期 |
| **31** | **被 `Core` 预检拒绝的四种失败要不要机器码**（D-226）：`tool_execution_denied` / `tool_not_found` / `tool_arguments_invalid` / `tool_run_inactive` 现在**只有文本理由，可读不可统计**（`Core` 在预检阶段就构造好结果，`BeforeToolCallResult` 无 `Details` 字段，R2 无权写）。两条备选：① R2 落 `toolResult` entry 时补 `details.code`（一处改动、不改 `Core`，但落盘 entry 与 `Core` 的 `ToolResultMessage` 不一致）；② 按 `Core` 的固定文案细分（耦合文案、脆弱）。**先不做**——等统计需求真实出现 | `36` §十二-1 | ⬜ 待需求 |
| **32** | **三个数值待实测**：① 单条 `toolResult` 的 **16 KB** 上限（D-225，按"典型总预算 14K–32K"推的）；② R16 的 **3 / 5** 阈值（D-218，按"病 B 通常 2–3 次、病 A 5+ 次"推的）；③ artifacts 的 **1MB / 32MB / 200** 配额（D-227）。**都要实测江湖有灵 61 个工具的典型结果大小与重复调用分布** | `36` §十二-2/4/6 | ⬜ 待实测 |
| **33** | **`Details` 要不要第二道闸**：`Details` 不进框架闸门（mod 自律保持小）。若某个 mod 的 `Details` 很大，session 仍会涨——`Details` 的消费者是 mod 自己的 UI，框架不知道它的形状 | `36` §十二-3 | ⬜ 待需求 |
| **34** | **`ContextHash` 含不含现场段**（D-221 已判"要"）：现场段是"它为什么突然改口"最常见的原因，收窄等于把 R17 的价值砍一半。代价是每 run 写一条（约 400 字节，与上下文大小无关）。**要复核膨胀**——锚点三下每 run 约 1 条；假设 600 次 run/天会到 87 MB/年（高估），20 次/天约 2.9 MB/年 | `36` §4.4 / §十二-5 | ⬜ 待复核 |
| **35** | **R17 的 snapshot 要不要进 `TODO #22` 的热冷归档**：旧 snapshot 无常驻消费者（只有排障时才查），是"可归档"类的典型。`#22` 已倾向热冷分离 | `36` §十二-7 / `TODO` #22 | ⬜ 待 Runtime |
| **36** | **`Diagnostics.RecentContextSnapshots` 的字段**：`Diagnostics` 本身零形状（`24` §八 第 3 类）。`36` 只规定"最多 5 条、只含哈希 + 计数 + 模型名，不含原文" | `36` §4.5 / §十二-8 / `24-b` | ✅ **已完成（P5.8，2026-12-16）**：`Diagnostics` **8 字段** `(Environment, ConfigSummary, Crashes, ResourceDiagnostics, PendingWriteCount, UnresolvedQuarantineCount, RecentContextSnapshots, LogTail)`；`RecentContextSnapshots` = 当前分支最近 **5** 条 `model_context_snapshot`（旧→新，只五字段：`ContextHash` / `MessageCount` / `ToolsHash` / `ModelName` / `ParamsHash`）；`LogTail` **本期恒空**（trace 管线归 P6）；脱敏三条照 pi（D-361）。**⇒ `TODO` #36 关**。附带记实：**`UsageEntry` 唯一的新写者是 `cache_warm`**（预热成功写 `UsageEntry{Kind="cache_warm", Provider, Model, Usage}`，不发事件；统计聚合同时读 assistant `Usage` 与 `UsageEntry`） |
| **37** | **R16 的 advisory 文案要不要给 mod 覆盖**：现在文案是框架的（`IExactToolRepeatPolicy` 只有 3 个成员，不给 `AdvisoryText`——`29` §九「不为想象建抽象层」）。药老 / 说书人的语气可能不同，但要等真实需求 | `36` §3.3 | ⬜ 待需求 |
| **38** | **artifacts 的检查时机**：现在定的是"写入前检查 + session 冷存（Cold）时检查一次"，不搞后台定时器。若冷存不发生（有人一直看着），淘汰就不会触发 | `36` §6.3 | ⬜ 实现期 |
| **39** | **`ContextPreview` 的形状**：A6 挂账。`BuildContextPreviewAsync` 是唯一消费者；`19` B.6.3 只给了**内容清单**（完整 system prompt + 工具表 + 分段 token），不是字段。**等 `29` 的四段结构定完再定** | `24-b` §五 / `19` B.6.3 | ✅ **已完成（P5.6）**：**4 字段** `(string SystemPrompt, IReadOnlyList<Message> Messages, IReadOnlyList<ToolInfo> Tools, IReadOnlyList<SectionUsage> Sections)`（D-306；`24-b` §二 / §五 定稿，`D1` 拆两半）；`Messages` 不含 system |
| **40** | **`SessionInfoEntry` 的 `ParentId` 怎么共存**（D-241）：`19` B.6.1 要"state-only，不带 `ParentId`，不参与会话树"（pi 带 `parentId` 会让"改名"变成树节点、污染 `navigateTree`）；薄切片源码里它 `: SessionEntry` **继承了必填的 `ParentId`**。两条路：① 不继承 `SessionEntry`（但就不是"11 种 entry 之一"了）；② 继承但给 `ParentId` 一个"不参与树"的标记。**影响落盘格式** | `24-b` §4.1 / `19` B.6.1 | ✅ **已收口（D-268⑦）**：继承 `SessionEntry`，`ParentId` 可空、投影按 `EntryKind` 跳过 |
| **41** | **`IResourceSource` 两处形状冲突**：`19` B.6.7 是 4 个 `Read*` 方法（`ReadPersonas` / `ReadWorldBooks` / `ReadSkills` / `ReadPrompts`）+ `ResourceBlob(Path, Content)`；`29` §七 **只有 `IReadOnlyList<ResourceRoot> Roots`** + `ResourceRoot(Prefix, Directory)`。**倾向 `29`**——四个方法把"资源分类"写进了接口（加一类资源就要改接口），与"框架不管来源怎么组织，只管读出来的是什么"矛盾。**`TODO` #16 记的"1/4 有形状"实际是"两处形状冲突"** | `24-b` §六-1 / `19` B.6.7 / `29` §七 | ✅ **已收口（D-269②）**：按 `29` §七 的 `Roots` 版，`19` B.6.7 版作废 |
| **42** | **`AgentStatus.ResourceErrorCount` 是不是第 30 个漏抄字段**：`19` B.6.7 已定决策 3 写 `Status.ResourceErrorCount`（**int**，"每帧带诊断列表太重；0 表示正常，点开再看"），而 §四 的完整定义里**没有**。A6 已把存值从 27 补到 29（`ContextPercent` / `HasPendingCommandOutput`），**这条待判** | `24-b` §3.4 勘误 / `19` B.6.7 | ✅ **已收口（D-267①）**：算，`int`，存值 31 |
| ~~**43**~~ | ~~两个账外成员会不会改 54~~ | ✅ **已收口（D-266，2026-12-13）**：**`RunToolAsync` 补进 Control 面**（54 → **55**）、**`GetPendingMessagesAsync` 不补**（`GetQueued()` 按 `Slot` 过滤即得）。`RunToolAsync` **面归属也改了**——原在 `IToolCatalogRead`，但它执行工具、可能写世界，按面的判据必须在 Control | `19` A.4 / `24` §4.2 / `DECISIONS` D-266 | ✅ **已收口** |
| **44** | **OAuth 登录要不要进 `ICredentialStore`**：`Ai` 的 `Models.LoginAsync(providerId, AuthType, AuthInteraction, LoginOptions?, CT)` 支持 OAuth（`AnthropicOAuth` / `OpenRouterOAuth`），但窄接口只有 `SetApiKeyAsync`。OAuth 登录要 `AuthInteraction`（`AuthPrompt` 四种：Text / Secret / Select / ManualCode；`AuthEvent` 三种：Info / AuthUrl / DeviceCode）——**这是设置面板的 UI 职责，不是接口职责**。**A7 判"本期不加"** → OAuth 能力在 Runtime 层断开；补不补待定 | `37` §十二-1 | ⬜ 待裁决 |
| **45** | **`AgentSessionOptions.LlmGateway` 这个 seam 够不够**：`PRINCIPLES` §2.1 替换点表的精神是"作者想换掉它 → 先留 seam，漏一个 seam 的代价是作者被迫 fork"。**装配期注入满足"可换"**，但 mod 想在**运行期**换网关（多 provider 轮换）就没有路。A7 判"装配期够"（`PRINCIPLES` 推论 6：`ILlmGateway` 属"组装一次产品"）。**但这条与 D-247 相连** —— 若哪天判"mod 要能接自研 provider"，seam 就得从 options 升到注册面（8 → 9） | `37` §4.3 / §十二-2 | ⬜ 待裁决 |
| **46** | **`ModelPricing` 要不要 `Tiers`**：`Ai` 的 `ModelCost` 带 `ModelCostTier(inputTokensAbove, ...)`（阶梯价）。A7 判"不要"——`ModelInfo` 会从 9 字段膨胀成一张价格表。**但代价**：mod 要按阶梯价算成本就得自己读 `Ai`，而那要穿过窄接口 | `37` §七 / §十二-3 | ⬜ 待裁决 |
| **47** | **加密凭据存储的实现落点**：`Ai.FileCredentialStore` 是**明文 JSON**（D-250），Runtime 不能直接用。两条路：① 包一层加密（DPAPI）再落盘；② Runtime 自己实现 `CredentialStore`（`Ai` 的是 `interface`，可实现——P5.5 收口更正，原写 `abstract record`）。**`jianghu/13` §5 判"该补"，理由是安全默认值缺口**——玩家会把配置发给别人求助。**A7 只改文档不改 `Ai`**，实现待 P5 | `37` §九 矛盾 3 / §十二-4 | ✅ **已完成（P6，2026-12-17）**：裁「① 包一层加密」——新可选宿主接口 **`ISecretProtector`**（`Protect` / `Unprotect`，返 null = 无加密能力 / 失败）+ `Host/Assembly/EncryptedCredentialStore.cs`（`<WorkspaceRoot>/auth.json`，`{"version":1,"credentials":{"<providerId>":"<base64(Protect(credentialJson))>"}}`；`Protect` 返 null → 内存生效、不写文件、不抛错、旧内容不动；`Unprotect` 返 null → 当无此凭据）；`SessionHost` 只在宿主同时实现 `IWorkspaceRootSource` + `ISecretProtector` 时接它，否则 `InMemoryCredentialStore`（**绝不**明文落盘）；`Net8Host : HostCore, ISecretProtector` 用 Windows DPAPI（`System.Security.Cryptography.ProtectedData` 4.4.0，CurrentUser；非 Windows → null）；`Hosts.Unity/README.md` 给 Unity 侧 AES-GCM 示例（不进构建）。断言：`EncryptedCredentialStoreTests` T26/T27（有 protector → `auth.json` 无明文、密文可解、新 `SessionHost` 重读同 root 可用；无 protector → 不建 `auth.json`；`Unprotect` 失败 → 当无凭据）+ `Hosts.Net8.Tests` DPAPI 往返（4 条）。`39` §三之三结转行已填结果。（此前记录：P5.5 已做适配 + 内存 store、不落盘 → P6 结转；P5.9 不变，仍 P6） |
| **48** | **`RefreshModelsAsync` 失败"产一条 diagnostic"走哪条通道**：`19` A.5b 边界 3 写"失败保留缓存 + 产一条 diagnostic"，但 diagnostic **不是 24 种事件之一**（`21` 是事件表的唯一权威）。走 `Diagnostics`（`BuildDiagnosticsAsync`；`Diagnostics` 8 字段已在 P5.8 落地、`TODO` #36 已关）还是加一种事件（会改 24）？ | `37` §十二-6 / `19` A.5b | ⬜ 待裁决（**P5.9（2026-12-16）：仍挂账、未裁**） |
| ~~**49**~~ | ~~`WorldId` 没有生产端~~ | ✅ **已收口（D-265，2026-12-13）**：`WorldId` 归 **Host 级**——`ISessionHost` 加 `string WorldId { get; }` + `Task SetWorldAsync(string, CT)`（3 → 5 成员）。**三条候选两条否**：放 `AgentSessionOptions` 会串档（同档 6 场景给 6 遍，漏一个就串档，`20` §10.4 警告"写错人而且不报错"）；放 `PiSettings` 会把"配置"和"运行时事实"混一起。`17` §二之三 10 原话"这一步由 Host 做"。**`ISessionHost` 不在 54 里，54 不受影响** | `18` / `DECISIONS` D-265 | ✅ **已收口** |
| **50** | **`ToolInvocation.Arguments` 的类型**：`24-b` §4.3 只写了"已净化、已校验"，**没写类型**。`Core.AgentTool.Execute` 实测收 `JsonNode? args`（`Func<string, JsonNode?, CancellationToken, AgentToolUpdateCallback?, Task<AgentToolResult>>`），所以 `Arguments` 应是 `JsonNode?`——**与 `Parameters` 的 `JsonObject` 不同**，因为 `Arguments` 是运行时数据（可能校验失败、可能是 null），`Parameters` 是声明 | `24-b` §4.3 / `24` §8.2.1 | ✅ **已收口（D-268⑤）**：`JsonNode?`，代码已落地 |
| **51** | **`ResourceCatalog.Prompts` 用 `ResourceItem` 会丢 `Content`**（P5.0 Task 5 的现判）：`19` L550 说"`PromptTemplates` → `Prompts`，同一份数据"，但 `PromptTemplate` 全仓零形状，造它等于把 `IPromptTemplate` 复制成第二份冻结形状，所以 Task 5 选了 `ResourceItem`（有 `Name`/`Description`/`SourcePath`/`ModelVisible`，**没有 prompt 正文**）。**当前不是静默丢失**——靠 `SourcePath` 延迟读；但**「同一份数据」这句话不再逐字成立**。**复核点挂 P5.7**（原写 Task 7，Task 7 已过且未复核）：`IPromptTemplate` 建好后，判断 `Prompts` 该用 `ResourceItem`（延迟读）还是 `PromptTemplate`（带 `Content`） | P5.7 | ✅ **已完成（P5.7，2026-12-16）**：判 **仍用 `ResourceItem`**（`SourcePath = IPromptTemplate.SourceId`、`ModelVisible = true`）——`ResourceCatalog.Prompts` 是目录列不是正文通道；`IPromptTemplate` 只落 `RegisterPromptTemplate` + 目录（D-345） |
| **53** | **`PiSettings` 要不要加 `RetryPolicy` 字段**：`24-b` §4.3 / `19` A.4d 定了 `RetryPolicy` 的 6 字段（P5.0 终审发现它没落地，已补类型），`23` L1368 说它"进 `PiSettings`（per-root）"——而 `18` 的 `PiSettings` 表格只有 **4 字段**（`ColdAfter` / `MaxConcurrentRuns` / `HealthPolicy` / `IdleThreadTimeout`），没有它。**是加第 5 个字段，还是把 `AutoRetryEnabled` 这个 bool 换成整个 `RetryPolicy`**（后者会改 `AgentStatus` 的 31 字段账）。**判据在 P5.1 装配**：`PiSettings.ToOptions()` 展开时若要给每个 session 一份重试策略，就必须有地方放它 | `23` L1368 / `18` §PiSettings / **P5.1** | ✅ **已完成（P5.8，2026-12-16）**：裁「**加第 5 个字段**」——`PiSettings.RetryPolicy = new()`（6 字段照 `19` A.4d；`RetryOn` `init` 防御性复制、`null` → 空集；`AutoRetryEnabled` 仍留在 `AgentStatus`，其初值 = `policy.Enabled`）；经 `SessionHost` → `AgentSessionFactory` → `AgentLoop` 内部下传，`AgentSessionOptions` 11 字段不改；`18` 表已回改，`D4` 改写为 5 / 4 字段（D-359） |
| **52** | **`HealthPolicy` 少一个「失败上限」字段**：`18` L331 说 `HealthPolicy` = 「心跳超时 / 失败上限 / 重启上限 / Abort 超时」**四个**阈值，而 P5.0 Task 8 落下的 `HealthPolicy` 只有**三个**（`HeartbeatTimeout` / `MaxRestarts` / `AbortTimeout`）——把「失败上限」与「重启上限」并成了 `MaxRestarts`。**这个合并没有任何决策记录**（`AgentSessionOptions.cs` 的注释引 `D-268⑦`，但 D-268⑦ 是 `SessionInfoEntry.ParentId`，**引错了**）。两条路：① 两者确实是同一个计数器（`14` L166「连续崩溃 3 次 → 放弃」只给了一个数）→ 回改 `18` 的表格 + 记 DECISIONS；② 是两件事（连续失败 N 次**触发一次重启** vs 重启 M 次后**放弃**）→ `HealthPolicy` 补第 4 个字段。**判据在 P5.8**：写健康判定时会知道要不要两个数——**那时必须回答，不许继续并着** | `18` L331 / `19` §B.6.10 / **P5.8** | ✅ **已完成（P5.8，2026-12-16）**：裁「**两件事**」——`HealthPolicy` 补第 4 字段 `MaxConsecutiveFailures = 3`（喂 `Supervisor.Evaluate` 的 `Faulted / RepeatedFailure`）；`MaxRestarts = 3` 留给 P5.9 线程重启（`14` 的「连续崩溃 3 次 → 放弃」）；`18` 表已回改，`D4` 改写为 `PiSettings` 5 / `HealthPolicy` 4（D-359） |
| **54** | **命令执行器（`TryDispatchCommandAsync`）/ 模板展开执行**：55 成员没有命令派发入口、也没有模板展开执行入口；十阶段未认领。P5.7 只落 `RegisterCommand` / `RegisterPromptTemplate` + `ResourceCatalog.Commands` 目录列（`IsExpand` 两档）；匹配 / 冲突规则已定（同名先注册者胜 + 诊断），执行器形状未定 | `18` §三之二·补 / P5.7 spec §7.14 | ⬜ **无阶段认领**（收口登记；**P5.9（2026-12-16）：仍无入口，事件仍 22/24**） |
| **55** | **Unity 真机验收**（spec §9.3 8 条人工清单；5 编辑器 × Mono/IL2CPP 已验） | `39` P5.9 / spec §9.3 / `Hosts.Unity/README` | ✅ **已完成（2026-12-17）**——`tests/unity-verify/`：**Mock SSE**（团结 2022.3.62t20 Mono+IL2CPP 各 9/9）+ **真实 API**（`deepseek-v4.1-flash`，5 编辑器 × Mono/IL2CPP = 10 个 Player，T1–T10，spec §11.4 / §11.5）：**9 格 10/10**（2022.3.62f3c1 原版 / 2022.3.62t20 团结 / 6000.3.28f1 / 6000.6.8f1 的 Mono+IL2CPP，及 2021.3.45f1c2 Mono）；**2021.3.45f1c2 IL2CPP 6/10**（T4/T5/T7/T10 失败为 Unity 2021.3 IL2CPP AOT 引擎限制：`JsonPropertyInfo<Nullable<ModelThinkingLevel>>` 无 AOT 代码，试 `OptimizeSpeed` 与 `link.xml` 无效，同 DLL 2021.3 Mono 与 2022.3+/6000.x IL2CPP 全过；非 PiUnityAgent 缺陷）；原版 Unity 2022.3.62f3c1 许可已恢复并 10/10；T4 首 partial 0.56–1.08s vs 总 2.9–10.5s、T6 16–17ms、T10 write→read 真磁盘闭环 |
| **56** | **`PiSettings.ColdAfter` / `MaxConcurrentRuns` / `IdleThreadTimeout` 仍无消费者**：冷存（`ColdAfter`）/ 全局并发上限（`MaxConcurrentRuns`）/ 专用线程（`IdleThreadTimeout`）三项机制在 P5 内未实现（不属 P5.9 验收，不发明机制）；三字段仍在 `PiSettings`（5 字段：`ColdAfter` / `MaxConcurrentRuns` / `HealthPolicy` / `IdleThreadTimeout` / `RetryPolicy`） | `18` §二 `PiSettings` / `39` P5.9 | ⬜ **P5 未收**（P6 或后续裁决） |

### 1.2 已清（原 v2.0 的 10 条 + 关账的 #18/#20）

| # | 原事项 | 现在在哪 |
|---|---|---|
| ~~1–3b~~ | `InjectMessage` 不在 ctx / `InjectedMessage` 缺字段 / `IExtensionApi` 无定义 / `AppendEntry` 只写不读 | ✅ `18` v3.10–v3.11 · `19` A.4e/f · `23` v2.9–v2.10 |
| ~~4~~ | `20` §6 模型投影 | ✅ 定稿（v0.14）；**12-04 复核：四函数在上游 v1.8.0 里 0 行改动** |
| ~~5~~ | `20` §7 UI 投影 | ✅ 改为「给 UI 的原料与通知」定稿（`ChatItem` 外置到 `samples/UiProjector`） |
| ~~6~~ | `20` §8 两投影分界 | ✅ 改为「三种可见性」定稿（只有 `custom` 谁都读不到） |
| ~~7~~ | 删除入口 `DeleteSessionAsync` / `DeleteScopeAsync` | ✅ `ISessionHost.DeleteAsync`（`18` v3.14）——删除归 host，不归 session 自己 |
| ~~8~~ | `GetThinkingLevels(ModelRef)` 是否站得住 | ✅ 定为 **`GetAvailableThinkingLevels()`**（Read 面，只依赖模型静态配置，不需要参数）。**A7 补强（D-242）**：`19` B.6.5 那份 4 成员 `IModelCatalog` 里还留着 `GetThinkingLevels(ModelRef)`，**已按本条删掉**；"任意模型支持哪些档位"改由 `ModelInfo.ThinkingLevels` 字段给（D-243） |
| ~~9~~ | `24` 接口定稿 | ✅ 已建 v0.2（24-a 骨架表 53 行） |
| ~~10~~ | `18` 四项类型待定 | 🟡 **拆成 #16**——名字已给，成员待 24-b |
| ~~18~~ | `Retry.Build` 无 `matchTimeout`（`Utils/Retry.cs:284`），35 条 alternation 在长错误消息上无刹车匹配 | ✅ 已修 `commit 7dfc59b`：`Retry.cs` 的 `MatchTimeout`(1s) + `IsRetryableAssistantError` 的 `catch (RegexMatchTimeoutException) => false`；测试 `Timeout_Returns_False_Not_Throw` |
| ~~20~~ | `PORTING.md` 的状态列已严重过期（`:41` 把 `openai-completions.ts` 标 ⬜，标称 3471 行） | ✅ 已核 `commit 6b6d706`：18 条 ⬜ 全部核实（6 ✅ / 12 ⬜），警告块已加在 `PORTING.md:8`，实测行数 **3520**（brief 的 3471 是 `90422e6` 旧值） |

### 1.3 参照版本（2026-12-04 对齐结果）

| 仓库 | 本地 | 远端 | 处置 |
|---|---|---|---|
| `pi`（TS） | `v1.5.0` `f9a2636`（11-02），detached HEAD | `origin/main` `153cf33`（12-04）= **v1.8.0** | 建本地分支 `upstream/v1.8.0` 指向 `origin/main`，**不动工作区**（仍停在 v1.5.0，因为 `Core` 是按它移植的） |
| `pi.net`（C#） | `2d6757b`（11-05） | `955aa84`（12-04，**对齐 v1.8.0**） | 直接快进 —— 它是我们 C# 移植源，越新越好 |

**逐块核对结论（v1.5.0 → v1.8.0）**：

| 我们依赖的 | 改动 | 结论 |
|---|---|---|
| 投影四函数（`session-manager.ts`） | **0 行** | ✅ `20` §6 全部有效 |
| 事件类型（37 个 `type:`） | **逐字相同** | ✅ `21` 的 24 种基础不变 |
| `event-bus.ts` | 没改 | ✅ 分发机制不变 |
| `AgentSession` 公开成员 | 名字集合**无增删**；新增 10 个全是私有 | ✅ `19` 的 53 个仍有依据 |
| `agent-loop.ts` | 31 行，**1 个行为修正** | ✅ **#11 已修 `5ce0ceb`** |
| `branch-summarization.ts` | 17 行（`targetId: string` → `newLeafId: string \| null`，支持导航到根） | 🟡 增强，未采纳 |
| `agent-session.ts` | +137 行，30 余处小改 | 🟡 **#13** |

**当前卡点：#15（`24-b` 的 DTO）与 Runtime 的需求界定。** #11 已随 v1.8 对齐修完（commit `5ce0ceb`）；#18 已修（commit `7dfc59b`），**不再阻塞 Runtime 接线**。

### 1.4 #11 的修复记录（**已实施，留档**）

> **2026-12-07 核实**：`5ce0ceb` 已落地；`ToolExecution.cs` 的 `AbortedCall` 出现在 3 处（`PrepareToolCall` 入口 + 并行模式的取消分支），两个 `break` 已删。
> 下面保留原计划，供回溯「当时是怎么判的」。

**位置**：`src/PiUnityAgent.Core/Agent/ToolExecution.cs`

| 改哪 | 现在 | 改成 |
|---|---|---|
| **第 130 行**（顺序模式） | `if (signal.IsCancellationRequested) break;`<br>注释「已取消则不再执行后续调用（TS 585-587）」 | **删掉** |
| **第 195 行**（并行模式） | `if (signal.IsCancellationRequested) break;`<br>注释「被跳过的调用整条丢弃（无消息产出）」 | **删掉** |
| **`PrepareToolCall` 最前面**（第 285 行 `var tool = ...` 之前） | 无中止探测 | 加：`if (signal.IsCancellationRequested) return AbortedCall(toolCall);` |

**已有的零件可以直接用**：`AbortedCall(toolCall)`（第 268 行）已经存在，产出 `AgentToolResult.FromError("Operation aborted")`。所以修复本身只有 3 行改动 + 删 2 行。

**Pi.NET 的对应实现**（可直接对照）：`pi.net/src/Pi.Agent/ToolExecution.cs:267`
```csharp
if (signal.IsCancellationRequested)
    return new PreparedCall.Blocked(toolCall, AgentToolResult.FromError("Operation aborted"), false);
```

**注意并行模式的一个副作用**：删掉第 195 行的 `break` 后，被中止的调用也会进 `slots`（走 `Ended` 分支），阶段三会为它们发 `ToolExecutionEnd`。**这正确**——事件与结果成对。

**要补的单测**：造一个 3 调用的批次，执行第 1 个时 abort，断言另外 2 个都有 `IsError = true` 的 result，且 `messages` 里 `toolCalls` 数与 `toolResult` 数相等。

---

## 二、明确不做（记账，不再讨论）

| 事项 | 理由 |
|---|---|
| `steer` 插进 token 流 | 暂停态场景够用；实时对话是另一个量级的问题 |
| HTML 导出 | 依赖 TUI 主题，玩家不看网页 |
| 动态加载扩展（`loader.ts`） | IL2CPP 是 AOT（D-067） |
| `CycleModel` / `CycleThinkingLevel` | 唯一调用者是 pi 的 TUI 快捷键；mod 用 `ListAvailableModelsAsync` + `SetModel` 三行即可（D-141） |
| ~~缓存预热~~ | **已撤回**（D-149）：玩家自己付 API 钱，与 coding 是同一需求；改成“内核给机制、默认 `Off`”（D-152） |
| ~~模型轮换 `scopedModels`~~ | **部分撤回**：`scopedModels` 保留为 `SetModelScope`（限制 `SetModel` 的合法输入）；只有 `CycleModel` 砍掉 |

**注意**：这张表里的“不做”必须是**永久**不发生。写成“我们现在不用”的，一律退回重判（`ANTI-PATTERNS` A-8）。

---

## 三、没有归属的（发现即登记）

| 事项 | 发现于 | 待定原因 |
|---|---|---|
| 暂无 | — | — |

---

## 四、历史：已落定的移交

v1 曾逐条追踪 20 多组“移出本次”的问题（做面 37 项、H 面、I 面、安全、并发、导出……）。它们现在都有答案了，散在各文档正文里：

| 曾经挂在这儿的 | 现在在哪 |
|---|---|
| 做面 37 项 → 7 组 | `19` §A.4（Control 21 个成员） |
| 读面 38 项 | `19` §A.3（Read 22 个成员） |
| H 检查点（2 读 + 1 派生） | **已撤回**（D-153），锚点外置为 `samples/Checkpoints` |
| I 健康（2 读 + 2 record） | `19` §B.6.10 |
| State / Event 的接口后置 | **已定**：外置为示例，`AppendEntry` + `InjectMessage` 两条原语（`26` §4.2） |
| 工具并发 / 共享文档 | `23` 附一 / 附一之二 |
| 生命周期与冷存 | `20` §12 / `17` §二之三 |
| 命令与消息注入 | `23` 附七 |
| 导出与诊断 | `23` 附六 |
| 重试与命名 | `23` 附五 |
| `CheckpointPolicy` / `Face` | **已删**（D-145 / D-146） |

**要查一件事现在归谁，先搜对应文档的正文，不要来这里翻。** 这份文件只记“还没落定的”。
