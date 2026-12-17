# PROGRESS · 进展与路线

> **v3.12 改动（2026-12-17 Unity 真机验收收口——真实 API × 5 编辑器）**：**Unity 真机验收完成、`TODO #55` 关**——`tests/unity-verify/` 增真实 API 模式（`RealGatewayTransport`：`https://api.deepseek.com` → 网关 `/v1` + 请求体 `model` 改名，内层仍真 `UnityWebRequestTransport`；`VerifyRunner` 环境变量 `PIUA_REAL` / `PIUA_API_KEY` / `PIUA_GATEWAY` / `PIUA_MODEL` 开关与行为级断言；**T10**：模型调 `write` → `read` 的 `/work/real_note.md` 真磁盘闭环）与 10 份结果（`results/real-api/`）。**5 编辑器 × Mono/IL2CPP = 10 个 Player 用真实 API（`deepseek-v4.1-flash`）各跑 T1–T10：9 格 10/10**（2022.3.62f3c1 原版 / 2022.3.62t20 团结 / 6000.3.28f1 / 6000.6.8f1 的 Mono+IL2CPP，及 2021.3.45f1c2 Mono）；**2021.3.45f1c2 IL2CPP 6/10**——T4/T5/T7/T10 失败系 Unity 2021.3 IL2CPP AOT 引擎限制（`System.Text.Json` 反射元数据实例化 `JsonPropertyInfo<Nullable<ModelThinkingLevel>>` 无 AOT 代码；试 `EditorUserBuildSettings.il2CppCodeGeneration=OptimizeSpeed` 与 `link.xml` 均无效；同 DLL 2021.3 Mono 与 2022.3+/6000.x IL2CPP 全过），非 PiUnityAgent 缺陷；**原版 Unity 2022.3.62f3c1 许可已恢复并验 10/10（Mono+IL2CPP）**。T4 首 partial 0.56–1.08s vs 总 2.9–10.5s、T6 Abort 16–17ms、T5 帧推进 137–237。**仓库 `dotnet` 代码/测试未动**：全仓仍 **2142**（Ai 1234 / Core 98 / Runtime 775 / Probe 5 / Hosts 26 / Hosts.Net8 4）/ `Runtime` 92 源 / 事件 22/24 不变；`DECISIONS` 401 → **402**（v1.50，+D-411）；`docs/TODO` v2.19（#55 关；#48/#54/#56 不变）。**下一步：按 `00` 进入阶段 4–6（Net8 双进程 RPC / 药老迁移验证 / 说书人导演扩展）。**
> **v3.11 改动（P6 · 工作区与文件工具收口，2026-12-17）**：**P6 全部 17 个 task 落成**——① 内置五文件工具 + `run_command` 落 `Runtime/Host/Assembly/BuiltinTools/`（13 源文件：`WorkspacePathResolver` / `BuiltinTools` / `ReadTool` / `LsTool` / `GrepTool` / `FindTool` / `WriteTool` / `RunCommandTool` / `Truncate` / `GlobMatcher` / `FileMutationQueue` / `WorkspaceQuota` / `ImageSniffer`；`Source = Builtin`、D-045 同名原位覆盖）；② 两处新宿主可选接口：`IWorkspaceRootSource`（`/work/` 物理根，`HostCore` 实现；不实现 → 不注册文件工具）、`ISecretProtector`（`Net8Host` DPAPI，`ProtectedData` 4.4.0；不实现 → 凭据只内存）；③ `ICommandRunner` + `CommandContext` / `CommandRunResult`（mod 实现面 **8 → 9**、`AgentSessionOptions` **11 → 12** `CommandRunner`）；④ `ArtifactStore` 提前到工厂与 `AgentLoop` 共用（`read(artifact://)` 经 `IArtifactStore.ReadAsync`）；⑤ 加密凭据 `EncryptedCredentialStore`（`<root>/auth.json` 整条 `Credential` 密文 + 外层 base64）+ `SessionHost` 接线（`TODO #47` 关）；⑥ 会话轮转 `SessionRotation`（32 MB 阈值、先写 `<key>.<n>.archive.jsonl` 读回校验行数 + header 再删主档；`GetHistoryAsync` 先主后档 n 降序；>64 MB `GetHealthAsync.Detail` 提示 + 诊断 Warning）+ `SessionFacts.ResetAfterRotation`（`TODO #22` 关）；⑦ `SessionFacts` 收紧落盘顺序（`AppendFresh` / `AppendFreshAt` 盖章即进索引 + 一条 FIFO 写链；`AppendAsync` 失败 / OCE 仅当 leaf 时 `RemoveIfLeaf` 回滚；`AppendSync` 不再等飞追加；`FlushAsync` 等链尾吞历史 fault）；⑧ 到期断言改写（D-279）：`AgentSessionOptions` 11 → 12、`F2` 8 → 9、`Hosts.Tests` T52 消息条目 2 → 3；`F2` 豁免 `BuiltinTools` 命名空间仅 `ITool` + 反向断言。**实测**：`dotnet build -v q --nologo` **0 警告 0 错误**；`Ai.Tests` **1234** / `Core.Tests` **98** / `Runtime.Tests` **775**（715 → +60）/ `Probe.Tests` **5** / `Hosts.Tests` **26**（24 → +2）/ `Hosts.Net8.Tests` **4**（3 → +1）→ 全仓 **2142**（2079 → +63）；`Runtime` 源文件 **92**（73 → +19）；事件仍 **22/24**（`TODO #54` 不变）；`DECISIONS` 389 → **401** 条（v1.49，D-399~D-410 十二条）；`TODO #47` `#22` 关（`#48` / `#55` 半关 / `#56` 不变）。**收口小修**：T17 `WriteToolTests` 并发读写改走 `FileMutationQueue`（队外裸读 Windows 偶发共享冲突）；注释四处清理（`IWorkspaceRootSource` 悬空 cref、三处「8 个实现面」→ 9、`TestHost` 四 → 五样）。**下一步：P6 收口后原版 Unity 2022.3 真机待许可（`#55` 半关）/ `#48` / `#54` / `#56` 挂账；按 `00` 路线进入阶段 4–6（Net8 双进程 RPC / 药老迁移验证 / 说书人导演扩展）**。
> **v3.10 改动（2026-12-17 Unity 真机验收补跑——团结引擎）**：原版 Unity 2022.3.62f3c1 许可过期（`UnityEntitlementLicense.xml` 离线有效期 2026-12-10 到期、Hub 无登录态 → `No valid Unity Editor license found`），改用**团结引擎 Tuanjie 1.11.3（2022.3.62t20，Unity 2022.3 中国版分支）** Win64 独立 Player 的 **Mono / IL2CPP** 两条后端，对 spec §9.3 八条人工清单做自动验收：新增 `tests/unity-verify/`（不进 slnx / dotnet build）——`VerifyRunner` 九项（T1 DIM / T2 `PiUnityHostBehaviour` 挂载 + `persistentDataPath` 落盘 + 事件 ≤1 帧 / T3 域 B via `behaviour.Update` 泵 / T4 UWR 真流式非整块缓冲 / T5 run 期主线程工具 + `WaitingMainThread` / T6 `AbortAsync` / T7 `SetWorldAsync` / T8 `Destroy` 停泵 / T9 D-012 无 `UnityEngine` 引用）、`VerifyTools`、`RewriteTransport`、`VerifyBuild`（Mono / IL2CPP）、`sse_server.py`、`results/`。**结果**：Mono **9/9 PASS**、IL2CPP **9/9 PASS**（IL2CPP 下 `ITool.ReconcileAsync` 的 DIM 可用 → D-277 修法不需要）。**不是原版 Unity 2022.3 的实测**（`TODO #55` 半关：团结引擎已验，原版留待许可）。另记两处验收工程侧坑（SSE 需 `Transfer-Encoding: chunked`；会话文件懒创建需首条 user/assistant message 才建文件）。全仓测试 / 源文件 / 事件数不变（2079 / 73 源 / 22/24）；`DECISIONS` 388 → **389**（v1.48，+D-398）。**下一步 P6 · 工作区与文件工具**。
> **v3.9 改动（P5.9 Hosts 与端到端完成——P5 十阶段全部收口）**：**Hosts 与端到端落成**——新增 `src/PiUnityAgent.Hosts` 公共件 8 源文件（`RootedFileStore` / `QueueMainThread` / `DelegateSnapshotSource` / `FetchLlmTransport` / `TransportFetch` 迁入 / `HostCore` / `Unity/UnityHost` / `Polyfills/IsExternalInit.cs`）+ `Hosts.Net8` 2（`Net8Host` / `HttpClientFetch`）+ `Hosts.Unity/PiUnityHostBehaviour.cs` 79 行 C# 9 胶水源码 + `README.md`（不进 slnx）+ `samples/` 6 文件（L1 `EncyclopediaTool` / L2 `ToolPolicyExtension` / L3 `UiProjector` + `IsExternalInit.cs` / csproj / README）；`Runtime` 新件 4（`IFramePumpHost.cs` / `IWorldGenerationSource.cs` / `Watchdog.cs` / `VirtualModelRouter.cs`）**69 → 73 源文件**、改 18（帧泵 / 域 B 主线程编组 / `WorldGeneration` / 看门狗 / 虚拟模型路由四接点 + `Direct` + 折叠谓词 / `SetModel(虚拟)` 接受）；新宿主可选接口 `IFramePump` / `IFramePumpHost` / `IWorldGenerationSource` + mod 空标记接口 `IMainThreadTool`（实现面 **7 → 8**）；`TODO #17` 复核**保留三层**（关）+ `#55` Unity 真机未跑 + `#56` 三项 `PiSettings` 字段无消费者；`Ai` 计划外修复 `a42511a`（非 strict 工具 schema 每次请求 `DeepClone`，+2 回归）。**实测**：`build` 0 警告 0 错误；`Ai.Tests` **1234** / `Core.Tests` **98** / `Runtime.Tests` **715**（671 → +44）/ `Probe.Tests` **5** / `Hosts.Net8.Tests` **3** / 新 `Hosts.Tests` **24** → 全仓 **2079**；`AgentSession.cs` `throw new NotImplementedException` **0**（`NotImplementedException` 仅 remarks 注释 1 处）；事件生产者仍 **22/24**（缺 `CommandStarted` / `CommandEnded`，`TODO` #54）；`DECISIONS` 367 → **388** 条（v1.47，D-377~D-397 二十一条）。**下一步 P6 · 工作区与文件工具（+ 真机验收）**。
> **v3.8 改动（P5.8 健康与运维完成）**：**9 个成员可用**（`_session.supervisor` 2：`GetHealthAsync` / `GetCrashesAsync`；`diagnostics` 1：`BuildDiagnosticsAsync`；`quarantine` 1：`ResolveQuarantineAsync`；`retry` 2：`SetAutoRetryEnabled` / `AbortRetryAsync`；`warm` 1：`SetCacheWarmingMode`；`inject` 1：`InjectMessageAsync`；`stats` 1：`GetSessionStatsAsync`），**`throw` 9 → 0**（`AgentSessionSkeletonTests` 台账 55 / 0 剩；`AgentSession.cs` 无 `throw new NotImplementedException`，`NotImplementedException` 仅注释一处）；新件 8（全在 `Host/Assembly/`）：`Supervisor`（`Evaluate` 六级判定 + `HealthChanged` 差分）、`CrashLog`（`crashes.json` 5 条 / 7 天 / `TakeUnnotifiedAsync`）、`Quarantine`（预写 / 三态扫描 / `RecoverAsync` / `ResolveAsync` / 计数）、`RetryController`（四类分类 / 退避 / 心跳分段 sleep）、`ContextSnapshotRecorder`（R17 三哈希 + 四字段比对）、`CacheWarmer`（状态机 + 定时器 + 钩子 + 续命）、`DiagnosticsBuilder`（8 字段 + 脱敏三条）、`SessionStatsReader`（当前分支聚合）；改 16：`AgentLoop`（重试外环 `RunContinueAsync` / 心跳泵 / 注入队列 + flush / `PrepareRequest` 调 R17 / `AbortAsync` 完整报告 / 预热挂点 / `ResolveQuarantineAsync` / `BeginClosing(reason)`）、`Projector`（`context_edit` 编辑表 + `ExcludeFromContext` 跳过、`SkippedKinds` 去掉 `ContextEdit`）、`ToolRegistry`（顶层 `Accumulative` 预写 + 隔离暂停 + `ExecuteRecoveredAsync` + `AttachInjector`）、`ToolContext`、`ExtensionRegistry`（注入转发）、`SessionState`（`Beat` + 7 个新 setter）、`ModelController`（`CurrentParams`）、`Compactor`（`HasPendingRequests`）、`AgentSessionFactory`（第 ⑧ 步后恢复扫描 + `SessionStarted` / `CrashDetected` + 下传 `PiSettings` / `CrashLog`）、`SessionHost`（`_crashLog` + `_settings` + 关闭原因）、`AgentSession`（9 行转发 + `BeginClosing(reason)`）、`AgentSessionOptions`（`HealthPolicy` 4 + `PiSettings` 5）、`EntryKinds`（`CustomMessageEntry.ExcludeFromContext`）、`AgentStatus`（第 33 存值 `CacheWarming`）、`SessionDtos`（`Diagnostics` 8 字段）、`RuntimeDtos`（`RetryPolicy.RetryOn` 防御性复制）。**三处公共形状只补字段**（`AgentStatus` 33 存值、`CustomMessageEntry` 6 字段、`Diagnostics` 8 字段）；`D1` / `D4` / `A1`・`A2` / `G1` 同批改写、P5.7 两条 `NotSupportedException` 断言按新语义改写（不放宽，D-279）；`TODO` #36 / #52 / #53 关。有生产者的事件 15 → **22**（+`SessionStarted` / `SessionClosing` / `RetryScheduled` / `RetryStarted` / `RetryEnded` / `CrashDetected` / `HealthChanged`；`CommandStarted` / `CommandEnded` 仍无生产者，`TODO` #54）；写保护实现 `tool_pending` / `tool_dispatched` / `tool_quarantine` 三个 `customType` 写者，R17 实现 `model_context_snapshot` 写者，`UsageEntry` 新写者 `cache_warm`。`Runtime.Tests` **532 → 671**（+139），全仓 **2009**（1870 → +139；Ai 1232 / Core 98 / Runtime 671 / Probe 5 / Hosts 3），`build` 0 警告 0 错误；`Runtime` 源文件 **61 → 69**。`DECISIONS` **367 条**（v1.46，P5.8 新增 D-356~D-376）。
> **v3.7 改动（P5.7 扩展与注册面完成）**：**3 个成员可用**（`_assembly.register` 2：`RegisterExtensionAsync` / `HasExtensionHandlers`；`_assembly.ReloadAsync` 1）+ **`IExtensionHost` 19 成员全部可用**（8 注册 / 1 订阅 / 6 拦截 / 3 原语 / 1 只读）；新件 4（全在 `Host/Assembly/`）：`ExtensionRegistry`（长寿注册表：8 面表 / 6 链 / 扩展订阅 / 原语 / 目录贡献 / 注册事务——串行 + 等 run 门 + undo 回滚 + `DisposeAsync`）、`RepeatGuard`（R16：默认常量 3 / 5 / 豁免、相邻计数、劝告 / 终止）、`ResultGate`（`OnAfterToolCall` 接力链 → `ToolResultGate`）、`CanonicalJson`（36 §七 八条规则）；改：`ExtensionHost`（空壳 → 每扩展短命窗口）、`ToolResultGate`（+`tool_result_invalid`）、`ToolRegistry`（`AddTool` / `AddGuard` COW 动态注册 + `SourceName`）、`ContextAssembler`（目录三栏合成 + `RestoreSections`）、`Compactor`（`SetBeforeCompactHook` + `CurrentStrategy`）、`AgentLoop`（`AttachExtensions` / 两个空闲租约 / `BeforeToolCall` 链 R16→Guard→扩展 / `PrepareRequest` 劝告注入 + 思考档位 / `OnBeforeNavigate` + `DriftNote`）、`SessionFacts`（`GetCustomEntries`）、`ToolContext`、`EventDispatcher`（`isExtension` + `HasExtensionSubscriber`）、`ModelRuntime`（虚拟模型注册表）、`AgentSession`（3 行转发）、`AgentSessionFactory`（第 ⑧ 步装配 `ExtensionRegistry` + `options.Extensions`）、`SessionHost`（remarks）。`throw` 12 → **9**（全 P5.8）；有生产者的事件 14 → **15**（+`MessageInjected`）；11 种 entry 新增 1 个写者（`custom_message`）。`Runtime.Tests` **455 → 532**（+77），全仓 **1870**（1793 → +77；Ai 1232 / Core 98 / Runtime 532 / Probe 5 / Hosts 3），`build` 0 警告；`Runtime` 源文件 **57 → 61**。`DECISIONS` **346 条**（v1.45，P5.7 新增 D-329~D-355）。
> **v3.5 改动（P5.6 上下文与压缩完成）**：**8 个成员可用**（`_session.compactor` 4 / `_facts.projector` 2 / `_facts.index.NavigateTreeAsync` 1 / `_assembly.resources` 1）；新件 7：`ResourceScanner`（`IResourceSource.Roots` → `ResourceCatalog` + `ResourceDiagnostic`）、`TokenEstimator`（混合估算）、`Compactor`（4 成员 + 自动压缩 + abort + 策略口）、`DefaultCompactionStrategy`（回合起点切 + 序列化 + 模板 + LLM 调用）、`BranchSummarizer`（收集 / 漂移计数 / 摘要 + Abort）、`ToolResultGate`（R18a 16 KB 闸门）、`ArtifactStore`（`IArtifactStore` 实现）；改：`ContextAssembler`（空壳 → 四段 + 配额截断 + 预览/用量）、`Projector`（按 compaction 裁切 + `compaction` / `branch_summary` 产出 + 摘要 `<summary>` 包裹）、`AgentLoop`（⑤ 四段、`HasCompactionSystemSnapshot`、`TurnEnd` 写 `ContextTokens`、`AfterToolCall` 闸门、`_runDepth`、⑧ 自动压缩、空闲信号）、`SessionState` / `SessionFacts`（`AppendWithParent*`）/ `ModelController`（`ResolveCurrentModel` / `SyncBranch`）/ `ToolRegistry`（`IsAccumulative`）/ `EntryIndex`（`PathTo` / `SetLeaf` / `AppendFreshAt` / `FindCommonAncestor`）、`Types/SessionDtos`（`ContextPreview` 4 字段）、`AgentSession`（8 行转发）。`throw` 20 → **12**（P5.7 3 / P5.8 9）；有生产者的事件 11 → **14**（+`CompactionStarted`/`CompactionEnded`/`Navigated`）；11 种 entry 新增 2 个写者（`compaction` / `branch_summary`）。`Runtime.Tests` **369 → 455**（+84），全仓 **1793**（1707 → +84），`build` 0 警告；`Runtime` 源文件 **50 → 57**。
> **v3.4 改动（P5.5 模型与工具完成）**：**13 个成员可用**（`_session.model` 5 / `_session.tools` 1 / `_assembly.tools` 2 / `_assembly.catalog` 3 / `_assembly.gateway` 1 / `_assembly.credentials` 1）；新件五个：`ModelMapping`（`Ai.Models` ↔ 窄接口字段映射）、`ModelRuntime`（`IModelPort` + 四个窄接口，挂 `SessionHost`）、`ModelController`（三槽 + 模型控制五成员）、`ToolAdapter`（`ITool` → `Core.AgentTool`）、`ToolContext`（`IToolContext` 8 成员 + 嵌套递归器）。`AgentLoop` 接模型（④ 解析链、`PrepareNextTurn` 控制槽、StreamFn 生成参数）与工具（`context.Tools`、Guard → `BeforeToolCall`、`ToolStarted`/`ToolEnded`、`NestedCalls`）；`ToolRegistry` 7 参 ctor（注册 / 合并 / active / `ToolInfo`）；`SessionFacts` 加 `AppendSync` + 写门。`throw` 33 → **20**（P5.6 8 / P5.7 3 / P5.8 9）；有生产者的事件 7 → **11**（+`ToolStarted`/`ToolEnded`/`ModelChanged`/`ThinkingChanged`）；11 种 entry 新增 3 个写者（`model_change` / `thinking_level_change` / `custom`）。`Runtime.Tests` **293 → 369**（+76），全仓 **1707**（1631 → +76），`build` 0 警告；`Runtime` 源文件 **45 → 50**。
> **v3.3 改动（P5.4 会话外壳完成）**：`RunAsync` 第一次能跑完一轮——`AgentLoop` 长成 run driver（投影 → `Core.AgentLoop` → `RunResult`）；新件四个：`SessionState`（COW `Messages` + 不可变 `Status` + `Phase` 迁移）、`TriggerQueue`（两队列四节 + `QueuePolicy` + `PendingAtEnd`）、`Projector`（`20` §6 四步链，压缩/分支/重试三支留空并记诊断）、`IModelPort`（模型注入口，P5.5 填）。**13 个成员可用**；**7 种事件有生产者**；`DisposeAsync` 五步接线。`Runtime.Tests` **201 → 293**（+92），全仓 **1631**，`build` 0 警告；`Runtime` 源文件 **41 → 45**。
> **v3.2 改动（P5.3 事件分发完成）**：`Subscribe` 从 `throw` 变可用——`EventQueue`（有界 1024 丢最旧 + `Seq` 同锁分配，**空洞 = 丢事件**）+ `EventDispatcher`（`Drain(64)` + 分发前 `kinds` 过滤 + 连续 5 次自动退订 + 作废语义）。`events` 插为装配第 2 步（**9 步**）。补了 `AgentStatus.DroppedEventCount`（第 32 存值）与 `HealthIssue.EventBacklog`（第 7 值）——`21` §7.3 一直要求、P5.0 漏了（D-285）。**21 条 T 断言** + 终审 fix wave 补的 2 条接线断言，`Runtime.Tests` **201**，全仓 **1539**，`build` 0 警告。
> **v3.1 改动（P5.2 · R1 事实层完成）**：`_facts` 7 个成员全部可用——`FileEntry` 零字段根 + 12 判别符、`JsonlSessionStore`（坏行跳过 / header 校验 / 关键条目 fsync）、`EntryIndex`（孤儿不级联 / `Path` 跳过 `SessionInfo`）、`JsonlExporter`。**D-283 定线形状**（camelCase + `timestamp` 线名 + `Message.Role` 四个 `[JsonIgnore]`——缺了会抛 `InvalidOperationException`）。`Runtime.Tests` **176**，全仓 **1514**，`build` 0 警告。
> **v3.0 改动（P5.1 完成）**：`Runtime` 第一次有实现类——`SessionHost` / `AgentSessionFactory` / 五个装配件 / `AgentSession`（55 成员空壳）。`IPiUnityHost` 四子接口有了 12 个成员（`24-b` §五 判给 P5.1）。**122 条断言**（`Runtime.Tests`），`build` 0 警告。**D-279 的两条到期断言已改写；D-280 的 7 个 mod 实现面已落地成扫描。**
> **v2.0 改动（P5.0 完成）**：`Runtime` 契约层落地——**55 个成员 / 24 种事件 / 11 种 entry / 19 个扩展成员冻结**，110 余个类型零**实现** class（除 `IsExternalInit` polyfill），**87 条断言**全绿（64 条形状断言 + 23 条 `Type_exists` 编译门）。`build` 0 警告。**P5.1 起写实现。**
> **状态**：**v3.12（2026-12-17：Unity 真机验收收口——真实 API × 5 编辑器 × Mono/IL2CPP 10 个 Player 跑 T1–T10：9 格 10/10，2021.3.45f1 IL2CPP 6/10 为引擎 AOT 限制；原版 Unity 2022.3.62f3c1 已验 10/10；`TODO #55` 关；全仓 2142 / 92 源 / 22/24 事件 / `DECISIONS` 402 条；下一步按 `00` 进入阶段 4–6）**。这份文档回答四个问题：**我们现在在哪一段、已经定死了什么、下一步做什么、有哪些已知风险。**
> 原状态行（**v3.11（2026-12-17：P6 · 工作区与文件工具收口——五内置文件工具 + `run_command` + `IWorkspaceRootSource` / `ISecretProtector` / `ICommandRunner`（mod 实现面 9、`AgentSessionOptions` 12）+ `SessionFacts` 一条 FIFO 写链 + `auth.json` 密文 + `SessionRotation` 归档分页；全仓 2142 / 92 源 / 22/24 事件 / `DECISIONS` 401 条；`TODO #47` `#22` 关；下一步原版 Unity 待许可（#55 半关）/ #48 / #54 / #56 挂账，按 `00` 进入阶段 4–6）**。这份文档回答四个问题：**我们现在在哪一段、已经定死了什么、下一步做什么、有哪些已知风险。**
> 原状态行（**v3.9（2026-12-16：**P5.9 Hosts 与端到端完成——P5 全部收口**——`Hosts` 公共件 + `Net8Host` / `UnityHost` 纯核 + `Hosts.Unity` 胶水源码 + `samples/` L1–L3；`Runtime` 73 源文件 / `Runtime.Tests` 715；`Hosts.Tests` 24；全仓 2079；`throw` 清零（0 剩），22 种事件有生产者（24 中缺 `CommandStarted` / `CommandEnded`，`TODO` #54），`DECISIONS` 388 条；下一步 P6 · 工作区与文件工具（+ 真机验收））**。这份文档回答四个问题：**我们现在在哪一段、已经定死了什么、下一步做什么、有哪些已知风险。**
> 原状态行（v3.8（2026-12-16：**P5.8 健康与运维完成**——9 个成员可用，`throw` 清零（0 剩），22 种事件有生产者（24 中缺 `CommandStarted` / `CommandEnded`，`TODO` #54），`Runtime.Tests` 671 条全绿、69 源文件、全仓 2009；下一步 P5.9 → P6）**。这份文档回答四个问题：**我们现在在哪一段、已经定死了什么、下一步做什么、有哪些已知风险。**
> 原状态行（v3.7（2026-12-16：**P5.7 扩展与注册面完成**——3 个成员 + `IExtensionHost` 19 成员可用，`throw` 剩 9 个（全 P5.8），15 种事件有生产者，`Runtime.Tests` 532 条全绿、61 源文件、全仓 1870；下一步 P5.8 → P5.9 → P6）**。这份文档回答四个问题：**我们现在在哪一段、已经定死了什么、下一步做什么、有哪些已知风险。**
> 原状态行（v3.5（2026-12-15：**P5.6 上下文与压缩完成**——8 个成员可用，`throw` 剩 12 个，14 种事件有生产者，`Runtime.Tests` 455 条全绿、57 源文件；下一步 P5.7 / P5.8 可并行）**。这份文档回答四个问题：**我们现在在哪一段、已经定死了什么、下一步做什么、有哪些已知风险。**
> 原状态行（v3.4（2026-12-15：**P5.5 模型与工具完成**——13 个成员可用，`throw` 剩 20 个，11 种事件有生产者，`Runtime.Tests` 369 条全绿、50 源文件；下一步 P5.6 / P5.7 / P5.8 可并行）**。这份文档回答四个问题：**我们现在在哪一段、已经定死了什么、下一步做什么、有哪些已知风险。**
> 原状态行（v3.3（2026-12-14：**P5.4 会话外壳完成**——`RunAsync` 能跑完一轮，13 个成员可用、7 种事件有生产者；P5.3 在 v3.2 交付）**。这份文档回答四个问题：**我们现在在哪一段、已经定死了什么、下一步做什么、有哪些已知风险。**
> 原状态行（v3.2：**P5.3 事件分发完成**——`Subscribe` 可用，24 种事件能按序/有界/跨线程送达；P5.2 在 v3.1 交付）**。这份文档回答四个问题：**我们现在在哪一段、已经定死了什么、下一步做什么、有哪些已知风险。**
> 原状态行（v3.1：**P5.2 · R1 事实层完成**——`_facts` 7 个成员可用，entries 能落盘能读回；P5.0/P5.1 已在 v3.0 交付）**。这份文档回答四个问题：**我们现在在哪一段、已经定死了什么、下一步做什么、有哪些已知风险。**
> 原状态行（v2.0，2026-12-13：**P5.0 契约编译完成**——`Runtime` 首次有真实代码；B 类扫完；两条会改形状的账已判）**。这份文档回答四个问题：**我们现在在哪一段、已经定死了什么、下一步做什么、有哪些已知风险。**
> **v1.9 改动**：**D-265** `WorldId` 归 Host（`ISessionHost` 3 → 5 成员）；**D-266** `RunToolAsync` 补进 Control（**54 → 55**）。**P5 拆分：[`39`](39-P5实施拆分.md) 十阶段三里程碑**。**文档侧全部收口；下一步 `writing-plans`（逐阶段）→ P5**（v2.0 已完成第一步）。
> **v1.8 改动（B 类扫除）**：§一 `Runtime` **337 行/4 测试 → 665 行/5 测试**；§二 **203 条决策 → 255 条**；**§4.8 标「已被推翻」**（"P4 降级、直接薄切片"当天就被纠正了）；全文 **12 处「53 成员」→ 54**。**A1~A10 与 B 类全部收口，下一步只有 `writing-plans` → P5。**
> **与其它导航的分工**：`README` = 有什么文档（索引）；`TODO` = 还没落定的具体条目；**本文 = 阶段与顺序**（现在走到哪、为什么是这个顺序）。三者不重复。
> **维护规则**：每完成**一轮讨论**（不是"一个阶段"）就回来改三处——
> ① **`DECISIONS`**：新结论先拿编号（正文只引用编号，不重复理由）；
> ② **本文** §一（一句话现状）/ §一之二（快照）/ §四（下一步）；
> ③ **`TODO`**：条目状态变了吗（已修的划掉，**别留 🔴**）。
> **判据**：**如果一份正文改了而这三处没动，下一轮就会有人（包括未来的你）按旧状态做判断。**
> **反例**：`#11` 在 `2026-12-04` 就修了（`5ce0ceb`），但 `TODO` §1.1 一直写「🔴 带 bug」、`DECISIONS` D-177 写「未改代码」、`README` 写「带一个已知 bug」——**三处同时错了一周**，直到 `2026-12-12` 才被发现。

---

## 一、一句话现状

> **2026-12-17 Unity 真机验收收口**：`tests/unity-verify/` 增真实 API 模式（`RealGatewayTransport` + T10 write→read 真磁盘闭环）；5 编辑器 × Mono/IL2CPP 10 个 Player 用真实 API（`deepseek-v4.1-flash`）跑 T1–T10：**9 格 10/10**，2021.3.45f1 IL2CPP 6/10（T4/T5/T7/T10 失败系 Unity 2021.3 IL2CPP AOT 引擎限制，非框架缺陷）；原版 Unity 2022.3.62f3c1 许可已恢复并 10/10；`TODO #55` 关。 **`Ai` 与 `Core` 已完成 v1.8 对齐（2026-12-05 收尾）；`Runtime` 的设计文档 `17`–`29` 全部定稿、`24-a` 骨架表已出；「Runtime 的需求界定」已通过全量拆解江湖有灵完成（2026-12-12）。2026-12-13 收口了三块：① 写保护块（`23` v2.15 / `24` v0.4 / `19` v5.30，D-204~D-207，成员 53 → 54）；② 扩展形状与事件数（新开 `35-扩展形状.md`，`18` v3.16 / `21` v1.6 / `24` v0.5 / `26` 同步，D-208~D-215，事件 38 → **24**、拦截点 **6**）；③ **R16–R18 定档**（新开 `36-OGA四条落地.md`，`35` v1.1 / `24` v0.6 / `20` v0.19 / `28` v1.3 / `29` v1.3 / `09` / `oga/90` / `jianghu/90` 同步，D-216~D-233，注册面 7 → **8**、`IExtensionHost` 18 → **19**）。四条全部落 R2，**不改 `Core`、不新增 entry 类型、不改 55 个成员**。**P6 · 工作区与文件工具已收口（2026-12-17）**——`Runtime.Tests` **775** 条全绿、`Runtime` **92 源文件**、`Hosts.Tests` **26**、`Hosts.Net8.Tests` **4**、`Ai.Tests` 1234、`Core.Tests` 98、`Probe.Tests` 5、全仓 **2142**；`build` 0 警告 0 错误；内置五文件工具 + `run_command`（`BuiltinTools/` 13 源文件）、`IWorkspaceRootSource` / `ISecretProtector` / `ICommandRunner`（mod 实现面 **9**、`AgentSessionOptions` **12 字段**）、`SessionFacts` 一条 FIFO 写链、`auth.json` 密文（DPAPI）、`SessionRotation` + 归档分页 + >64 MB 提示全落；`throw` **0** 剩，事件仍 **22/24**（`TODO` #54）；`TODO #47` `#22` 关（`#48` / `#54` / `#56` 挂账）；`DECISIONS` **402 条**（v1.50）。**下一步**：按 `00` 路线进入阶段 4–6（Net8 双进程 RPC / 药老迁移验证 / 说书人导演扩展）。此前 P5.9 的 Hosts 与端到端已完成、P5 十阶段全部收口（`Runtime.Tests` **715** 条全绿、`Runtime` **73 源文件**、`Hosts` 8 源文件 / `Hosts.Net8` 2 / `Hosts.Unity` 胶水 79 行 / `samples` 6 文件、`Hosts.Tests` **24**、全仓 **2079**；`build` 0 警告 0 错误；`throw` **0** 剩，22 种事件有生产者（24 中缺 `CommandStarted` / `CommandEnded`，`TODO` #54）；帧泵 / 域 B 主线程编组 / `WorldGeneration` / 看门狗 / 虚拟模型路由四接点 / `samples` L1–L3 全落；`TODO #17` 复核保留三层；`39` P5.9 行；`DECISIONS` v1.47 / 388 条；**Unity 真机验收未跑**（`TODO` #55）；`PiSettings.ColdAfter` / `MaxConcurrentRuns` / `IdleThreadTimeout` 仍无消费者（`TODO` #56））；P5.8 的健康与运维在 v3.8 交付（`Runtime.Tests` 671、69 源文件；9 个成员可用，`throw` → 0）；P5.7 的扩展与注册面在 v3.7 交付（`Runtime.Tests` 532、61 源文件；3 个成员 + `IExtensionHost` 19 成员可用，`throw` 12 → 9，15 种事件有生产者）；P5.6 的上下文与压缩在 v3.5 交付（`Runtime.Tests` 455、57 源文件；8 个成员可用，`throw` 20 → 12）；P5.5 的模型与工具、P5.4 的会话外壳（`RunAsync` 能跑完一轮）、P5.2 的 R1 事实层与 P5.3 的事件分发在 v3.1–v3.4 交付（entries 能落盘、能读回、能分页、能出分叉点，24 种事件能按序/有界/跨线程送达）。**

| 层 | 代码 | 文档 | 状态 |
|---|---|---|---|
| `Ai`（对标 `pi-ai`） | ✅ 22.9k 行 | `PRINCIPLES` §6 的偏离清单 | **已对齐 v1.8**（19 个提交，`51d304d`–`8e4e27d`） |
| `Core`（对标 `pi-agent-core`） | ✅ 2.5k 行 · 98 单测 | `upstream/` 巡检基线 | **已对齐 v1.8**（#9986 修完） |
| **`Runtime`**（对标 `coding-agent` 的 core） | ✅ **契约层 + 装配骨架 + R1 事实层 + 事件分发 + 会话外壳 + 模型与工具 + 上下文与压缩 + 扩展与注册面 + 健康与运维 + Hosts 与端到端 + 工作区与文件工具（92 源文件 + 2 测试宿主；含 `BuiltinTools/` 13 + `IWorkspaceRootSource` / `ISecretProtector` / `ICommandRunner` / `CommandDtos` / `EncryptedCredentialStore` / `SessionRotation`）；另 `Hosts` 公共件 8 源文件 / `Hosts.Net8` 2 / `Hosts.Unity` 胶水 + `samples/` L1–L3）** | `17`–`29` + `30`/`31` | **P5.0–P5.9 完成（P5 十阶段全部收口）+ P6 工作区与文件工具完成（2026-12-17）**：55 成员冻结 → `SessionHost` 能返回对象 → entries 能落盘读回分页出分叉点 → 事件能按序/有界/跨线程送达 → **一条 run 能跑通 `Core` 的 loop** → **模型能换、工具能被模型调用** → **上下文可四段装配 / 可预览 / 可压缩 / 可回退** → **mod 写 `IExtension` 可注册 / 订阅 / 拦截 / 用原语** → **崩了能看见、不确定的写能裁决、重试与预热可控** → **`Hosts` / `Net8Host` / `UnityHost` 四样落地、帧泵 / 域 B / `WorldGeneration` / 看门狗 / 虚拟模型路由接上、`samples/` 可复制**（`throw` 9 → **0**，55 成员全可用，22/24 事件有生产者，`Runtime.Tests` 715 / `Hosts.Tests` 24 / 全仓 2079）；**P6 已收口（2026-12-17）**：五内置文件工具 + `run_command` / `IWorkspaceRootSource` / `ISecretProtector` / `ICommandRunner`（实现面 9、字段 12）/ `SessionFacts` 写链 / `auth.json` 密文 / `SessionRotation`；`Runtime.Tests` 775 / `Hosts.Tests` 26 / `Hosts.Net8.Tests` 4 / 全仓 2142（`DECISIONS` 402 条 v1.50；`TODO #47` `#22` `#55` 关；Unity 真机验收：5 编辑器 × Mono/IL2CPP 真实 API 10 个 Player，9 格 10/10、2021.3.45f1 IL2CPP 6/10 为引擎 AOT 限制）；**下一步**：按 `00` 进入阶段 4–6（Net8 双进程 RPC / 药老迁移验证 / 说书人导演扩展）；`#48` / `#54` / `#56` 挂账 |

**注意**：`Runtime` 是"暂定名"，语义已钉死为 `coding-agent` 的 core 部分（D-160）。

---

## 一之二、进度快照（2026-12-12）

> **⚠️ 最新交接见 [`交接-2026-12-13-流程偏离与恢复`](交接-2026-12-13-流程偏离与恢复.md)**——**必读**：记录了「跳步写代码」的偏离与恢复方案；**当时**的下一步是 P4.2（DTO）。**2026-12-13 末更新：A1–A10 / B 类 / P5.0 均已完成，下一步 P5.1。**
> 前一份见 [`交接-2026-12-12-P4.1完成`](交接-2026-12-12-P4.1完成.md)。
> 前一份见 [`交接-2026-12-06-设计期状态`](交接-2026-12-06-设计期状态.md)。

| 层 | 状态 | 说明 |
|---|---|---|
| **代码** | ✅ **封顶** | `Ai`/`Core` 对齐 v1.8（25 提交，1333 测试绿）；`Runtime` 仍 **0 个 `.cs`**；**`TODO` #11 已核实修复**（`5ce0ceb`，`AbortedCall` 三处 + 两个 `break` 已删） |
| **设计** | ✅ **`17`–`29` 齐** | 新增 `28`（工作区与文件工具）+ `29`（上下文装配）；`08` v1.1、`20` v0.18、`29` v1.2 |
| **接口** | 🟡 **半开** | `24` 的 55 成员 ✅；**`24-b` 的 DTO 已汇总**（A6，v1.1）；四项注册面类型 **1/4 有形状** |
| **需求界定** | ✅ **完成** | 江湖有灵全量拆解（21 份）+ OpenGameAgent 拆解（4 份）；**候选需求 R1–R19**，收敛到 **3 条机制 + 2 条约定 + 1 条实现约束 + 3 条待定档（R16–R18）** |
| **实现** | ⬜ 0% | 设计期，不动 |

**唯一卡点**：`24-b`。它依赖四项注册面类型（`ISessionStore` / `IToolGuard` / `IResourceSource` / `IExtension`），其中 `IResourceSource` 已在 `29` §七 定形。

### 江湖有灵拆解的产出（2026-12-07 ~ 12-12）

**21 份文档**：`docs/jianghu/`（BFS 五层 `10`–`12`、L4 三段 `13`/`14`/`16`、专题 `17`–`20`、候选需求 `90`、疑问 `99`）。

**需求收敛**（`90` 的 R1–R15）：

| 结论 | 条目 |
|---|---|
| ✅ **进框架（机制）** | **R1** 参数净化 / **R2** 预写日志 + 稳定幂等键 / **R3** 跨会话调度（防 429） |
| ✅ **进框架（约定）** | **R9** 格式迁移规则 / **R13** UI 投影过滤规则 |
| 🟡 **实现约束** | **R15** `GetCurrentPartialAsync` 每帧最多构造一次 |
| ✅ **纯扩展** | R5 记忆（四个扩展点） |
| 🟡 待定 | R4 / R7 / R8 / R10 / R11 / R14（R14 降级为「框架 UI 内核的配置项」） |
| ❌ 不做 | R6 裁决 / R12 乐观并发（单写者已覆盖） |

**已落进框架设计的 7 条**：

| # | 结论 | 落点 |
|---|---|---|
| 1 | **`SideEffectKind`**（`None` / `Idempotent` / `Accumulative`） | `24` §六之二 |
| 2 | **预写日志用 `custom` entry**（零新增 entry 类型） | `20` §4.6 |
| 3 | **框架自动预写**（mod 只声明） | `24` §6.2.3 |
| 4 | **不需要 `CommittedExchangeId`**（我们执行完立即写 result） | `20` §4.6.5 |
| 5 | **现场分「可操作项 / 可查询项」** | `29` §3.1.1 |
| 6 | **技能（规则）与工具（能力）解耦** | `29` §3.1.2 |
| 7 | **UI 四条原则**（懒生成 / 立即安排 / 草稿抑制 / 重试清空 / 思考遮蔽） | `26` §三之二 / §三之四 |

**两个参照物各管一半**（结论未变）：
- **`pi` 提供思想**——怎么做框架（机制、能力边界、架构哲学）
- **江湖有灵提供需求**——框架要服务什么（真实产品倒推）

**判据不变**：`08` 的三条不算判据仍然成立——**"江湖有灵有"本身不算理由**，要问"它为什么需要"以及"这是不是所有 AI mod 都会需要"。

**待补的两条，现在的状态**：
1. **原子写分级** → ✅ **已落 `28` §4.0.1**（2026-12-14 回填：原来只有「两条落盘路径」，四象限 / `commit point` / 「任何写不许在主线程」这三样**声称已落、实际没落**；P5.2 判 flush 强度时才发现）
2. **`IToolGuard` 的用途** → 🟡 **部分覆盖**：`SetActiveTools` 能实现"禁掉某类工具"（从列表移除），但"**执行前拦截**"（工具在列表里但这次不许调）仍只有名字，无实现。**优先级降到低**——因为 `SideEffectKind` + 预写日志已覆盖"安全性"的主干

---

## 二、当前阶段：设计期的哪一段

按 `27` 的五级能力，**R1/R2/R3 的形状已定完（P0–P3），薄切片已落地（P4.5），现进入填充期（P5）**。

| 阶段 | 内容 | 状态 |
|---|---|---|
| **P0 判据** | `PRINCIPLES` / `DECISIONS` / `ANTI-PATTERNS` | ✅ 持续维护（**270 条决策** / 13 条反例） |
| **P1 前提** | `12` 范围 · `14` 线程 · `15` 方法 · `17` 总体架构 | ✅ 冻结 |
| **P2 契约** | `18` 装配 · `19` 55 成员 · `20` 会话与状态 · `21` 事件 · `23` 运行期 | ✅ **全部定稿** |
| **P3 收口** | `24-a` 骨架表 | ✅ v0.3 |
| **P4.2 DTO** | `24-b` 的只读 + 入参类型 | ✅ **已完成**（`24-b` v1.4） |
| P4.3–P4.6 | 差异/自造 · entry 字段 · 事件 payload | ⬜ 排在 P4.2 之后 |
| **P4.5 薄切片** | 665 行 | 🟡 **已做，但降级为「探针」**——结论可信，代码不作基线（见 `交接-2026-12-13` §五） |
| **P5 实现** | 写 `Runtime` | 🟡 **P5.0 契约编译已完成**（87 条断言 / 0 警告），P5.1 起写实现 |

**P2 → P3 的转折点**是 2026-12-04：`24` 用一张 55 行 × 六列的表，把"每个成员归哪层、怎么拿数据、转发给谁"一次算清，同时暴露了 `R2×Control=19` 扎堆和三处面层错位。

---

## 三、已经定死的东西（防止重复讨论）

**这一节是本文最重要的部分。** 下面每条都是讨论过、有决策编号的结论，**不要再重新讨论**；要推翻请先看 `DECISIONS` 里的理由。

### 3.1 分层（`27` / D-160~D-164 / D-174~D-175）

| 结论 | 编号 |
|---|---|
| 五级纵向能力：`Ai → Core → R1 事实 → R2 契约 → R3 装配`，依赖单向 | D-160 |
| **三个层各回答一个问题：有没有（R3）/ 对不对（R2）/ 留得住吗（R1）** | D-175 |
| 判据是**改错的代价**（坏存档 / 坏编译 / 改配置），不是抽象高低 | D-162 |
| **"层"判"判断逻辑归谁"，不是"数据最终落到哪"**——后者会让 55 个成员全塌进 R1 | D-175 |
| `Hosts` 是**横向出口**，不是第 0 层 | D-160 |
| 作者区与 `samples/` **不是层**：只依赖注册面、不被框架依赖、可整目录删 | D-161 |
| 样例升进 R2 的条件：两个以上 mod 各自实现**且需要互通** | D-164 |
| `Admin` 面**不拆接口**，加"子类"列（装配 3 / 生命周期 1 / 运维 4） | D-174 |

### 3.2 身份与迁移（`27` §1）

| 结论 | 编号 |
|---|---|
| **一个不变三个变**：机制照搬；使用者 / 运行时 / 交付三变，**只有"运行时"要逐条举证** | D-180 |
| **两个身份**：低层"你调框架"（封装），R3"框架调你"（扩展）——分界是 IoC | D-181 |
| **三个差异**：产品 / 结构 / 使用，且三者是因果链不是并列 | D-182 |
| `ITool` 是**必需的第三层**（`Core.AgentTool.Execute` 没有 `ctx`），不是重复造概念 | D-168 |

### 3.3 会话与状态（`20`）

| 结论 | 编号 |
|---|---|
| 布局 `sessions/World_<worldId>/<key>.jsonl`；三层标识落在目录/文件名/header，**不是三层嵌套目录** | — |
| **11 种 entry 全搬，0 新增字段**（`Anchor` 外置为 `samples/Checkpoints`） | — |
| 投影输入是 **`窗口 + 基线`** 不是全量（唯一实质偏离） | D-135 |
| 投影四函数 + DTO **全部可挪 Pi.NET**，唯一改造点是输入形状 | — |
| **索引要全量（轻量元数据），窗口只决定"加载谁的完整内容"** | — |
| 六种内存结构；判据：**能从磁盘重算的不当状态，重算不出来的必须存** | — |
| **零个元数据文件**（`manifest` / `names.json` / `anchors.json` 全砍） | — |

### 3.4 事件（`21`）

| 结论 | 编号 |
|---|---|
| **24 种事件** = 7 转译 + 3 摘掉 + 17 新增 | — |
| 三条通道：`UiDelta`（字，高频可丢）/ `Messages`（态，COW）/ `Subscribe`（事，低频） | — |
| **离散发事件，连续读快照**；**名字有 event 不算数，看签名有没有返回值** | A-11 |
| `EntryAppended` **只带摘要**（队列有界 1024，带正文内存不可控；UI 从 `Messages` 取） | D-169 |
| 嵌套工具**照搬**（`NestedToolCalls` 已在 `Ai.Types`） | D-170 |
| 重试是**三个时刻**（排定 / 开始 / 结束），不是两个 | D-171 |
| `queue_update` 不发，理由是**没有消费者**（插话发起方总知道自己插了） | D-172 |
| **事件是指针不是载荷**——带"消费者下一步不会再问"的最小集合 | — |
| `custom` 不发 `EntryAppended`；不补 `SessionClosed` | D-165 / D-166 |

### 3.5 运行期（`23`）

| 结论 | 编号 |
|---|---|
| **每一个 `tool_call` 必须有对应的 `tool_result`**（上游 #9986） | D-177 |
| `AbortAsync` 一把抓、等一次 `TryCommit` 收口、**不接 `ct`** | — |
| `ITool` 的 `SideEffect` / `Replay` / `ReconcileAsync` 是 Unity 特有的**真偏离**（已举证）——**2026-12-13 更正**：这三个成员在 `Core.AgentTool` / `R2.ITool` 上，**不在 `ToolResult` 上**（`AgentToolResult` 只有 6 字段）。原表述把类型写错了（`38` §3.2 / D-263） | D-168 |
| 关闭五步顺序不能换；必须是 `IAsyncDisposable` | — |
| `ReloadAsync` 之后**不发事件**（pi 也没有 `resources_reloaded`） | D-178 |

### 3.6 语言与工程

| 结论 | 编号 |
|---|---|
| **语言版本按"谁编译"分**：`Ai`/`Core`/`Runtime` 走 `dotnet build`；`Hosts.Unity` 与 **mod 代码**走 Unity（**C# 9**） | D-173 |
| `AgentSessionOptions` 用**位置参数**不用 `required` | D-173 |
| **源码交付 ≠ 在 Unity 里编译**（作者 build 三个 DLL，只把 `Hosts.Unity` 的 `.cs` 放进 Unity） | D-173 |

### 3.7 从两个真实产品倒推的十二条（2026-12-12）

**前九条来自江湖有灵**（D-183~D-191），**后三条来自 OpenGameAgent**（D-200~D-202）：

> **来源**：`docs/jianghu/`（21 份文档 + R1–R15）。判据仍是 `08` 三问——**"它有"不算理由**。

| 结论 | 编号 |
|---|---|
| **工具声明副作用类型**（`None`/`Idempotent`/`Accumulative`），只有累加型才走预写日志 | D-183 |
| **预写日志用 `custom` entry**（`tool_pending`/`tool_dispatched`），**零新增 entry 类型** | D-184 |
| **框架自动预写，mod 只声明**（"执行工具之前"只有框架知道） | D-185 |
| **不需要 `CommittedExchangeId`**（我们执行完立即写 result，无「做完但没写」窗口） | D-186 |
| **「现场」段分「可操作项 / 可查询项」**：前者预加载前 N 项 + 指路（省一轮往返），后者零预加载 | D-187 |
| **技能（规则）与工具（能力）解耦**：判据是「不会」还是「不能」 | D-188 |
| **UI 四条原则**（懒生成 / 立即安排 / 草稿抑制 / 重试清空+思考遮蔽）——**mod 侧，不是框架机制** | D-189 |
| **跨会话资源调度进框架**（R3）：性质是「防 429 失败」不是「优化」，mod 看不到全局 | D-190 |
| **UI 投影过滤规则**（R13）：默认只显示 user/assistant 文本，过滤工具消息 | D-191 |
| **`ITool.ExecuteAsync` 收参数对象 `ToolInvocation`**（含稳定 `InputId`） | D-192 |
| **`IContextSection` 同步 / 只加不改 / 不碰 Unity API** | D-193 |
| **`CompactionPlan` 给完整 entries；声明保留点不声明删除集** | D-194 |
| **`IPromptTemplate` 用 `SourceId` 不用 `filePath`** | D-195 |
| **`IToolGuard` 收窄为「授权」，拒绝理由回给模型** | D-196 |
| **`ICommandContext` = `IToolContext` + `SetActiveTools` + `SetModel`** | D-197 |
| **`VirtualModelDefinition` 只定形状、实现后置** | D-198 |
| **`IExtension` 拆成 `IExtension`（2 成员）+ `IExtensionHost`（注册面）** | D-199 |
| **分析外部项目产出「判定表」**（场景必然 vs 产品选择）；源码引入 → 问题是「该不该」不是「能不能」 | D-200 |
| **功能改造与 pi 移植都要文件级 + 引用级解耦，可拆**（`Runtime` 与新改造必须守） | D-201 |
| **判据：「这个信息事后能重建吗？」**（coding 可重读，游戏状态不可重建 → 必须存快照） | D-202 |

---

## 四、下一步：P5 的十阶段（P4 六步已于 2026-12-13 走完）

> **当前状态（2026-12-17）**：**P6 · 工作区与文件工具已收口（P5 十阶段 + P6 全部完成）**（`Runtime.Tests` **775** 条全绿、`Hosts.Tests` **26**、`Hosts.Net8.Tests` **4**、`Ai.Tests` 1234、`Core.Tests` 98、`Probe.Tests` 5；全仓 **2142**；`build` 0 警告 0 错误；`Runtime` **92 源文件** + `Hosts` 8 / `Hosts.Net8` 2 / `Hosts.Unity` 胶水 / `samples` 6 文件），`throw` **0** 剩、22 种事件有生产者（24 中缺 `CommandStarted` / `CommandEnded`，`TODO` #54）、`DECISIONS` **402 条**（v1.50）；**Unity 真机验收已收口（2026-12-17，`#55` 关）**：5 编辑器 × Mono/IL2CPP 10 个 Player 用真实 API 跑 T1–T10，9 格 10/10，2021.3.45f1 IL2CPP 6/10 为引擎 AOT 限制；**下一步**：按 `00` 路线进入**阶段 4–6**（Net8 双进程 RPC / 药老迁移验证 / 说书人导演扩展）；`#48` / `#54` / `#56` 挂账。本节下面的「P4 六步」与「P5 十阶段」是**史实**——全部走完，留着是为了解释顺序为什么这样排。

> **⚠️ 2026-12-13 补充**：本文 §4.8 的"P4 降级、直接薄切片"顺序**已被推翻**（见 `交接-2026-12-13-流程偏离与恢复`）。当前顺序以 **[`34-文档通读复述与Runtime前置缺口`](34-文档通读复述与Runtime前置缺口.md) §五** 为准：`A1 ✅ → A2 ✅ → A3 ✅ + A4 ✅ → A5 ✅ → A6 ✅ → A7 ✅ → A8 ✅ / A9 ✅ / A10 ✅ → B 类 → writing-plans → P5`。下面 §4.1–§4.7 的**内容**（每步做什么、判据）仍有效，**顺序**以 `34` 为准。
>
> **两条账已判 + P5 已拆分（2026-12-13 末）**：**D-265** `WorldId` 归 Host 级（`ISessionHost` 3 → 5 成员，不影响 55）；**D-266** `RunToolAsync` 补进 Control 面、`GetPendingMessagesAsync` 不补——**对外成员 54 → 55**（`Control 22 → 23`，`R2 19 → 20`）。**P5 的拆分见 [`39-P5实施拆分`](39-P5实施拆分.md)**：十阶段三里程碑（M1 能构造 / M2 能跑一条 run / M3 全契约可用），下一步是**逐阶段 `writing-plans`**。
>
> **A8 / A9 / A10 收口（2026-12-13）**：新开 [`38-三项收口.md`](38-三项收口.md)（v1.0），**13 条决策 D-252~D-264**。**三项都不是"待定"，是"已经矛盾了但没人回来清理"**——和 A6 的 `AgentStatus` 四处、A7 的窄接口七处同一种病。**A8**：探针与契约有四处差异（最危险的是 `SystemTrigger` 同名不同形），`31` 新增 §六 写明，**不删不改探针，P5 从空目录写起**。**A9**：`08` 的存储 key 与业务键**撞了名字**（一个抛、一个 sanitize），更名 `StorageKey`；**并挖出 `WorldId` 没有生产端这个真缺口**（`TODO` #49，会改 `18` 的接口形状）。**A10**：账上写"两处"实际**三处**（`PrepareArguments` 入参类型）。**55 成员 / 24 事件 / 11 entry / 8 实现面接口 / `Core` / `Ai` 全部不变**；类型总数 +1（`StorageKey` 改名，不新增语义）。
>
> **A6 收口（2026-12-13）**：新开 [`24-b-DTO汇总.md`](24-b-DTO汇总.md)（v1.0），**8 条决策 D-234~D-241**。**实测与账上差得多**：类型总量"约 85" → **150 个名字**；事件 payload"已全部定义" → **20/24 零 `record` 定义**（`21` §4.2 是"关键字段"表，不是 C# 定义）；零形状"3 个" → **8 个**。**四处同名不同形已裁决**：`CompactionResult` 拆名 `CompactionOutput` / `AgentStatus` 四处合一（存值 27→29）/ `CompactionEntry` 文档与源码 / `IResourceSource` 两处（转 `TODO` #41）。**新定 5 个零形状**：`ModelRef`（12 处签名依赖）+ 四个拦截点类型。**55 成员 / 24 事件 / 11 entry / `Core` / `Ai` 全部不变。**
>
> **A7 收口（2026-12-13）**：新开 [`37-四个窄接口.md`](37-四个窄接口.md)（v1.0），**10 条决策 D-242~D-251**。**A7 不是"设计四个接口"，是"把 `Ai` 层已有的全量门面削成不给 mod 递刀的窄接口"** —— 账上"0/4，等 Pi.NET 对照"三个说法都错（`19` 里已有 7 处互相冲突的定义；对照物就在 `src/PiUnityAgent.Ai/Providers/` 3415 行；依赖类型 5 个零定义）。**被削掉的最重要一样是 `CredentialStore.ReadAsync` —— 明文凭据这条路从接口上就不存在**（D-244）。**`ILlmGateway` 是唯一从零设计的**：mod 侧旁路入口（"一次额外的 LLM 调用"），不是模型调用的替换点（D-246 / D-247）。**三条硬矛盾已裁决**：`24` 委托目标指向不存在的方法（D-248）/ `35` §七 的 `GetApiKey` 接线（D-249）/ 密钥加密（D-250，`Ai.FileCredentialStore` 是明文 → `TODO` #47）。**含一处自我推翻**：上一轮判"B.6.5 的 4 成员 `IModelCatalog` 是对的"——错（D-242）。**55 成员 / 24 事件 / 11 entry / 8 实现面接口全部不变。**
> **⚠️ A6 挂出一条会改 54 的账**（`TODO` #43，**已由 D-266 收口 → 55**）：`19` B.6.6 的 `RunToolAsync`（"本期做"，补 pi `hidden` 的能力缺口，**无替代**）+ B.6.4 的 `GetPendingMessagesAsync`——**两个都不在 A.3 的 23 个成员里，全仓无第二处引用**。**A6 不私判**，留给 A7 或单独裁决。
> **A3/A4 收口后对 P4.2 的影响**：① 事件 payload 从 38 个降到 **24 个**（`35` §八）；② `24-b` 要补 **5 个拦截点依赖的零形状类型**（`CompactProposal` / `CompactDecision` / `NavigateProposal` / `NavigateDecision` / `CustomEntrySnapshot`，`TODO` #29）；③ `IExtensionHost` 的 18 个成员已定（`24` §8.3.4）。

**前提两条**：
- **v1.8 对齐已收尾（2026-12-05）**：`Ai` 与 `Core` 都对齐到 `v1.8.0`；1329 单测绿；`#11` / `#18` 已修。
- **需求界定已完成（2026-12-12）**：江湖有灵全量拆解，15 条候选需求收敛到 3 机制 + 2 约定 + 1 约束。**`17`–`29` 不需要重写，只补三处。**

### 4.1 六步

| 步 | 做什么 | 产出 | 量 | 完成判据 |
|---|---|---|---|---|
| **P4.1** | **12 个接口定形状**（8 实现面 + 4 窄接口） | `24-b` 第一部分（**8/12 已定**：8 个实现面接口全部有形状，见 `24` §八之二/§八之三；剩 4 个窄接口等 P4.2） | 40–60 成员 | **mod 只实现一个接口，能不能做成一件事** |
| **P4.2** | **「可直接挪」那批**（四方对照，见 §4.6） | `24-b` 第二部分 | ~20 类型 | 每个类型标出：直接定 / 命名跟 pi / 以 pi 为准 / 缺口不补。**4 个可疑成员已核完**（`30` §4）：3 转发（层改 `Ai`）+ 1 自造 |
| **P4.3** | **差异 + 自造** | `24-b` 第三部分 | ~26 类型 | `08` 三问 + `D-155`（能不能用现有机制表达）；**含 `SideEffectKind` / `tool_pending` / `tool_dispatched`** |
| **P4.4** | **11 种 entry 字段** | `24-b` 第四部分 | 11 | 逐字核 `20` §4/§5 |
| **P4.5** | **薄切片**（300–500 行） | 代码 + **问题清单** | — | 55 成员有几个一次都没调到；**顺带验证 R16–R18 挂在哪** |
| **P4.6** | **24 种事件 payload** | `24-b` 第五部分 | 24 | 薄切片说「哪些事件真需要」 |
| **P5** | 写 `Runtime` | 8k+ 行 | — | — |

### 4.6 P4.2 的操作分工（**唯一的操作说明**）

> **五个维度，各管一段，缺一个都会出问题。**

| 决定什么 | 跟谁 | 依据 | 反例 |
|---|---|---|---|
| **类型 / 成员要不要有** | **我们的 `19`/`20`** | 55 成员是讨论定的 | 照 Pi.NET 补齐 → 引入了我们不需要的东西 |
| **类型叫什么、字段叫什么** | **pi 的 TS 原名** | `PORTING.md`「不参考业务语义」；`D-163`「pi 原名本就分开，是我们合并错的」 | 自己改名 → 和 `Core` 不一致 |
| **怎么写**（record / class / nullable / 模式匹配） | **Pi.NET** | `03` §1.2「只看 TS 与 C# 特性不同时它怎么处理」 | 硬翻 TS → 写出不惯用的 C# |
| **行为语义**（事件顺序 / 失败模式） | **pi**（**冲突以它为准**） | `03` §3.0 第 3 条 | 把 Pi.NET 当行为标准（它可能偏离上游或有 port 缺陷） |
| **缺口补不补** | **A/B/C 判据** | `upstream/README` §零：「C 缺口 + 不会咬人 = 不实现」 | 「Pi.NET 有所以我们要有」= D 类伪需求 |

**每个类型的判定流程**：

```
① 我们的 19/20 说要它吗？        → 不要就跳过
② pi 的 TS 里它叫什么？          → 命名照抄（只改大小写风格）
③ Pi.NET 的 C# 写法是什么？      → 语法结构照它
④ 字段和 pi 对得上吗？           → 对不上以 pi 为准
⑤ Pi.NET 没有这个类型？          → 先问「咬人吗」，不咬人就不补
```

**「参照 Pi.NET」的准确范围很窄**：

> **只在第 ③ 步用它——「这个 TS 特性在 C# 里怎么表达」。**
>
> **命名、字段、行为、要不要有，都不由它决定。**

### 4.7 P4.2 的对象范围（见 `30`）

| 类别 | 数量 | P4.2 要做什么 |
|---|---|---|
| **① 同名直通** | **30** | ✅ **本步的主要工作**：定它们的入参 / 返回类型 |
| ② 改名 / 合并 | 14 | ❌ 不需要——**签名已在 `24` 定稿**，只要定返回类型（在 ① 的范围里） |
| ③ 自造 | 9 | 🟡 只需核实 4 个可疑成员的归属 |

**所以 P4.2 只处理那 57%**——剩下 43% 已在 `19`/`24` 设计完。

### 4.8 计划修正（2026-12-13）：P4 降级，直接薄切片

> **⚠️ 本节已被推翻（2026-12-13 晚，B9）。** "P4 降级、直接薄切片"这个顺序在当天就被纠正了（见 `交接-2026-12-13-流程偏离与恢复`）——薄切片跑出来的结论是"**主干成立**"，但**代码不作基线**，P4 的文档工作（A1~A10）仍是必须的。**当前顺序以 [`34`](34-文档通读复述与Runtime前置缺口.md) §五 为准**：`A1 ✅ … A10 ✅ → B 类 ✅ → writing-plans → P5`。**本节保留作过程记录**，不要再按它排期。
>
> **起因**：用户问「这次界定是来做什么？这好像还不是开发环节」。

**关键区分**：

| 改什么 | 成本 | 谁受影响 |
|---|---|---|
| **改一个方法签名**（`GetHistoryAsync` 加参数） | **极高** | 所有调用点 + 实现 + 测试 + 文档 + mod |
| **改一个 DTO 字段**（`HistoryQuery` 加 `Kinds`） | **低** | 只有用到它的那一处 |

**所以「先定完 55 个签名」是对的（P3 已完成），「先定完 80 个 DTO」不是必须的。**

**新顺序**：

```
P3  ✅ 55 签名定完
 ↓
P4.5 薄切片（300–500 行）
   → 用到的 DTO 现定现用（约 8–10 个）
   → 跑通「RunAsync → 模型 → entry → 读回来」
 ↓
薄切片暴露的问题 → 回改
 ↓
剩下没用到的 DTO → 按需补
 ↓
P5 写 Runtime
```

**薄切片的约束（防止跑偏）**：

| 约束 | 内容 |
|---|---|
| **只走一条路** | `RunAsync("你好")` → 模型回一句 → 写 `message` entry → 读回来 |
| **不做** | 工具 / 压缩 / 分支 / 重试 / 扩展注册 / UI |
| **允许丑** | 不优化、不做错误处理、不做并发 |
| **必须跑通** | 一次真实调用（或用 `FauxProvider`） |

**产出不是「能用的 Runtime」，是「55 个签名里哪些写不出来」的清单。**

**薄切片跑通后的确切顺序**（2026-12-13 补）：

```
P4.5 薄切片 ✅（665 行，5 测试绿；主干成立）
  ↓
① 补薄切片用到但未定的 DTO
    - SessionEntry：1 种 → 11 种（`20` §4/§5）
    - IAgentTrigger：字段
    - RunResult：字段
  ↓
② 填下一个功能（建议 Subscribe + 事件）
    伴随补它用到的 DTO（22 种事件 payload）
  ↓
③ 循环 ②：填一个功能 → 补一批 DTO
  ↓
P5 完成
```

**所以「P5 填充」和「DTO 补全」不是两个阶段，是同一个循环的两件事。**

### 4.2 三个顺序判断

| # | 判断 | 理由 |
|---|---|---|
| 1 | **接口（P4.1）在 DTO 之前** | **接口决定 DTO 的用法**（`ITool.Execute` 返回什么，决定 `AgentToolResult` 长什么样）。反过来的话会定出一堆「接口用不上」的字段。而且 mod 作者最先看的就是这 12 个接口 |
| 2 | **entry（P4.4）在事件（P4.6）之前** | 薄切片需要 entry（写进去、读回来），**不需要事件**——`MessageEnded` 一个就够 |
| 3 | **事件 payload 放在薄切片之后** | **事件是最容易过度设计的地方**——因为照抄了 pi 的 22 种。先定 24 种再验证，就是「先造 24 个，再发现只用 5 个」 |

### 4.3 三个止损点

| 止损 | 触发条件 | 动作 |
|---|---|---|
| **S1**（P4.1 后） | 12 个接口里，3 个以上「想不出谁会实现」 | **砍掉**，记进 `TODO` §二（明确不做） |
| **S2**（P4.5 后） | 55 成员里，10 个以上「一次都没调到」 | **重审 `19`**，可能要砍成员 |
| **S3**（P4.5 后） | 薄切片发现「跨线程队列根本没法用」 | **回 `14`**，线程方案要改 |

**S2 最可能触发**——55 个成员是照 pi 抄的，**pi 的 TUI 需要不等于 mod 需要**。

### 4.4 可并行与不可并行

- **P4.2 与 P4.3 可以并行**（看的是不同批次，不冲突）
- **P4.1 必须单独做**——接口变了，DTO 的用法也变

### 4.5 不做的事

不写投影验证代码（投影四函数可原样挪 Pi.NET，0 行改动，没有设计可验证）。

---

## 五、上游对齐状态（2026-12-04）

> **判定前提在 [`docs/upstream/README.md` §零](upstream/README.md)**——三条真需求（**A 不损坏 / B 真有用 / C 低成本可知**）+ 一条伪需求（"跟最新"，那是 Pi.NET 的产品定位）+ 三问三答的场景约束。
> **两条从这次学到的筛选规则**：
> ① **不能只按 CHANGELOG 筛**——它写 bug 与字段，不写重构，而我们的移植是逐文件快照，**重构会让文件对应关系失效**（我们的 `OpenAiCompletions.cs` 3471 行 vs 上游 1687 行 + 4 个新文件）。
> ② **「C 缺口」不等于「要修」**——要再加一列「我们的场景会不会咬人」。

| 仓库 | 本地 | 远端 |
|---|---|---|
| `pi`（TS） | 工作区 `v1.5.0`，分支 `upstream/v1.8.0` → `origin/main` | `153cf33`（= **v1.8.0**） |
| `pi.net`（C#） | `main` 已快进到 `955aa84`（**对齐 v1.8.0**），旧版存 `baseline/before-v1.8` | 同左 |

### 5.1 `Core`（`packages/agent`）：v1.5.0 → v1.8.0 只有 3 条

| # | 版本 | 内容 | 我们的处置 |
|---|---|---|---|
| 1 | v1.6.0 | **#9986 abort 后未启动调用没 result** | ✅ **已修 `5ce0ceb`**（`AbortedCall` 三处 + 两个 `break` 已删） |
| 2 | v1.6.1 | `streamProxy()` 每 chunk 重扫不完整行 → 大事件二次时间（#12224） | 🟡 先确认我们用不用 `streamProxy` |
| 3 | v1.5.1 | `streamProxy()` 转发 `disableContinuation`（#11545） | 🟡 同上 |

**该包的 CHANGELOG 把 1.5.0 之后全部变更加起来只有这 3 条**（其余版本无变更）。所以 `Core` 的对齐成本极低。

### 5.2 `Ai`（`packages/ai`）：210 文件 +10123/-2228，但多数与我们无关

**我们保留的 api**：`AnthropicMessages` / `GoogleGenerativeAi` / `OpenAiCompletions` / `OpenAiResponses`
**我们保留的 provider**：Anthropic / DeepSeek / Fireworks / Google / Groq / Minimax / Moonshot

**只看与这些相关的**：

| # | 优先级 | 内容 |
|---|---|---|
| 1 | 🔴 **P0** | **Groq 发 strict tool schema 导致 400 `missing properties`** → Groq 模型不再给 strict schema（v1.8.0） |
| 2 | 🔴 **P0** | **`openai-completions` 丢掉 signature-only 的 `reasoning.text` delta**（如 Claude 经 OpenRouter 的最后一个 thinking 签名块）；且连续 `reasoning_details` 不同 `index` 被错误合并（v1.8.0） |
| 3 | 🟠 P1 | `disableContinuation` 字段（v1.5.1）——**缓存预热必须设**，否则会污染真实对话的服务端续接状态（如 Anthropic message threads） |
| 4 | 🟠 P1 | `onResponse` 对**错误响应**和**每次重试**也触发（v1.6.1）——能读到失败请求的 `retry-after` |
| 5 | 🟠 P1 | `upstream_error: upstream SSE stream failed` 要自动重试（v1.8.0） |
| 6 | 🟠 P1 | Google `MALFORMED_RESPONSE` 要自动重试（v1.8.0） |
| 7 | 🟠 P1 | Google thought signature 的 URL-safe base64 在 replay 时被丢 → Gemini 3+ 每次工具调用后续答 400（v1.8.0） |
| 8 | 🟡 P2 | DeepSeek prompt 更新形式按模型区分（`deepseek-flash` 原地、`deepseek-v4-pro` 合并前置）（v1.8.0） |
| 9 | 🟡 P2 | Google `xhigh` thinking 映射失败（v1.6.1） |
| 10 | 🟡 P2 | `overflow` 新增识别 `decoded body exceeds N bytes`（v1.8.0） |
| 11 | 🟡 P2 | `retry` 新增 8 种可重试文案 / 状态码（含 Cloudflare 525、`api_error`、`admission ceiling`）（v1.8.0） |
| 12 | 🟡 P2 | SSE 解析抽成公共 `SseDecoder`（v1.8.0 新增文件）——增量解码，修大事件跨 chunk 的二次时间 |

**不相关的**：Bedrock / Copilot / OpenRouter 图像 / Qwen Token Plan / Ant Ling / Together / Baseten / Radius / `pi-decision` / `pi-image` / `Usage.imageOutput` / `aspectRatio` / `size`。

---

## 六、已知风险（按严重度）

| # | 风险 | 现在的影响 | 触发条件 |
|---|---|---|---|
| **1** | ~~**`Core` 的 #9986**：abort 时未启动的调用漏 `tool_result`~~ | ✅ **已修 `5ce0ceb`**，风险关闭 | — |
| **2** | ~~**说书人场景的需求是推演出来的**（无代码实证）~~ | ✅ **已缓解（2026-12-12）**：江湖有灵全量拆解提供了真实需求实证；**结论是「设计不需要重写，只补三处」**——说明原设计站得住 | — |
| **3** | 4 个成员可能是"别的对象的转发"（`Credentials` 等） | 层归属错误，编译依赖反向 | `24-b` 核准时 |
| **4** | `27` §4.4 的失效条件未验：R3 是否值得独立成层 | 可能白分一层 | `Runtime` 写完回看 |
| **5** | `Ai` 的 P0 三条未修 | Groq 调用失败 / thinking 签名丢失 / 上下文溢出检测不到 | 用到对应 provider |
| **6** | `Runtime` 一行代码都没有，而契约已有 179 条决策 | 🟡 **部分缓解（2026-12-12）**：拆解验证了主干（会话/工具/上下文/事件），但**仍有 3 条新结论只进了文档、没进 DTO**（`SideEffectKind` / `tool_pending` / `tool_dispatched`）——它们是「写 `24-b` 时才会暴露问题」的部分 | `24-b` 写完后回看 |

---

## 七、这一阶段的方法论（三次被验证）

| 教训 | 来自 |
|---|---|
| **移植是快照不是订阅**——定期对上游做"只看我们依赖的部分"的 diff | A-13：3581 个提交里只有 31 行相关，不做才贵 |
| **判断"要不要做"之前，先查数据结构在不在** | `NestedToolCalls` 已在 `Ai.Types`；Pi.NET 的投影四函数 0 行改动 |
| **"以为等价、其实是两件事"的混淆，只有被追问才会暴露** | TFM vs LangVersion（D-173）；"层"vs"数据去向"（D-175） |
| **文档里每出现一个方法名，都要能在接口定义里找到** | A-4 / A-12：`AppendEntry` 只写不读、`IAgentTrigger` 零定义 |
