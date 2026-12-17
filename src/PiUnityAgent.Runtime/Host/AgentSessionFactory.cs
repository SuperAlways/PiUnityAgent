using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Host.Assembly;
using PiUnityAgent.Runtime.Host.Assembly.BuiltinTools;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Host;

// 六步装配的唯一入口（18 §二 L86-119 / spec §4.2）：把五个内部件按依赖顺序串成 AgentSession。
// 顺序由依赖决定（18 §二 L82）：Session 依赖 Entry；Context 依赖 Session；Tools 依赖 ITool；
// guards 挂在工具执行点上（必须在 tools 之后、loop 之前）；Loop 依赖前四个；扩展在 tools / context 之后、
// 收口之前注册——早一步它没有可挂的聚合，晚一步收口对象已经算过初始工具表。
// 本阶段（P5.1）五个部件都是空壳，所以"装对了"唯一可观测的证据就是 AssemblyTrace 里<b>九个</b>名字的顺序。
// P5.2 起第 ② 步多了一件事：store 里有文件就整份读回来（LoadFrom），于是这一步第一次真的碰盘。
// P5.3 起多了第 ①' 步 events（EventDispatcher）：装配序列里它紧跟 store——它的两个下游（loop / extensions）
// 都在它之后造，收口对象是最后一个拿到它的。

/// <summary>六步装配（<c>18</c> §二 L86-119 / P5.1 spec §4.2）：<b>P5.1 唯一有逻辑的地方</b>。</summary>
/// <remarks>
/// <para><b>为什么单独一个类</b>：<c>SessionHost</c> 管"建 / 取 / 删 / 全关"（容器，有真实行为），
/// 装配是另一件事。混在一个类里，容器逻辑会被这里的五次构造淹掉，测试也只能整体验。</para>
/// <para><b>顺序就是契约</b>：九个 <c>trace?.Step(...)</c> 的名字——<c>store</c> / <c>events</c> / <c>session</c> /
/// <c>context</c> / <c>tools</c> / <c>guards</c> / <c>loop</c> / <c>extensions</c> / <c>agent</c>——由
/// <c>AssemblyOrderTests</c> 逐字断言。
/// <b>每步先记名字、再造对象</b>：所以记下的顺序 = 真实施工顺序，不是造完之后回填的清单。</para>
/// <para><b>生产路径传 <c>null</c></b>：<c>trace?.Step(...)</c> 在 <c>trace == null</c> 时不分配、不调用。
/// 它是 <c>39</c> 验收④的观测口（六个部件都是空壳，行为断言全是假的），不是给生产加的调试钩子。</para>
/// <para><b>失败倒序释放</b>：<c>finally</c> 里按"造出来的顺序"倒着 <c>Dispose</c>——挂在上面的先摘、被挂的后拆，
/// 与 <see cref="AgentSession.DisposeAsync"/> 的口径一致。成功后所有权移交给 <see cref="AgentSession"/>
/// （由它的 <c>DisposeAsync</c> 负责这六件），工厂不再碰。<c>events</c> 也进 <c>created</c>：它虽然是
/// <c>IDisposable</c> 且没有非托管资源，"造到一半失败就不还"仍是漏——失败路径上谁来还只该有一处判据（<c>created</c>）。</para>
/// <para><b>第 ⑧ 步造 <see cref="ExtensionRegistry"/>、接目录贡献、依序 <c>RegisterAsync(options.Extensions)</c></b>（P5.7）：
/// 注册失败原样上抛；失败倒序 Dispose 时 registry 最先拆（已含 <see cref="IExtension.DisposeAsync"/>）。</para>
/// <para><b>第 ⑧ 步之后、构造 <see cref="AgentSession"/> 之前做一次写保护三态恢复</b>（P5.8，spec §4.2.3）：
/// <see cref="Quarantine.RecoverAsync"/> 扫当前分支，把没闭环的工具调用补 journal 执行 / 对账 / 隔离；不新增 trace 步骤名，
/// 恢复期不发事件、逐调用容错（异常记诊断不阻断打开）。</para>
/// </remarks>
internal static class AgentSessionFactory
{
    /// <summary>按 <c>18</c> §二 的顺序造出会话；失败时把已造的件倒序释放。</summary>
    /// <remarks>
    /// <para><b>标 <c>async</c>：第 ② 步要读盘</b>（P5.2）。恢复一份已有会话 = <c>store.ReadAllAsync</c> 一次 IO，
    /// 本来就是 async 的一步。<b>P5.1 的注释写的是"P5.7 才 async 化"</b>——那时唯一的 await 点是扩展注册；
    /// P5.2 的 <c>LoadFrom</c> 把这一刻提前了，所以签名从现在起就是 async（<c>internal</c>，签名变更已 review）。</para>
    /// <para><b><paramref name="worldId"/> 只有 <c>SessionHost</c> 有</b>：header 的 <c>WorldId</c> 字段要它（<c>20</c> §1.1），
    /// 而工厂只拿得到 <c>options</c> / <c>host</c>——路径与档名都由容器算，工厂不猜。</para>
    /// <para><b><paramref name="ct"/> 在开工前检查一次</b>：装配本身不可取消（除了第 ② 步的读盘），但调用方的取消意图
    /// 应该在造对象<b>之前</b>生效——造到一半再取消，只能白造五个件再拆掉。</para>
    /// <para><b>失败仍是"倒序释放已造的件"</b>：<c>finally</c> 里的语义与 async 化之前逐字一致——
    /// <c>handedOff</c> 只在 <see cref="AgentSession"/> 构造成功之后才置位（那一行之前任何一步抛，五个件都还在工厂手里）。</para>
    /// <para><b><paramref name="models"/> 可选</b>（spec §4.2 / §4.10）：模型运行时由调用方注入（<c>SessionHost</c> 每容器一份）；
    /// 没注入（<c>null</c>）时工厂自建 <c>new ModelRuntime(host)</c>——P5.5 起装配链上没有"没有模型端口"的状态了，
    /// 但 options 缺 <c>ModelOptions.Default</c> 时 <c>Resolve(null)</c> 仍是 <c>null</c>，<c>RunAsync</c> 仍在 ④ fail-closed（spec §7.5）。
    /// 放在末位且带默认值：只测装配（不跑 run）的既有调用点不必改。</para>
    /// <para><b><paramref name="settings"/> 可选</b>（P5.8，spec §4.11）：<c>SessionHost</c> 把自己的 <c>PiSettings</c> 原样透传给
    /// <see cref="AgentLoop"/>（健康阈值 / 重试策略）；<c>null</c> = loop 取 <c>new PiSettings()</c> 的默认——同样放末位带默认值，
    /// 直接调工厂的既有测试不必改。</para>
    /// <para><b><paramref name="crashLog"/> 可选</b>（P5.8，spec §4.8.2）：<c>SessionHost</c> 每容器一份 <see cref="CrashLog"/> 原样下传
    /// （共享 <c>crashes.json</c>）；<c>null</c> = 自建 <c>new CrashLog(host.Files)</c>（直接调工厂的测试不必改）。</para>
    /// <para><b>末尾三件（P5.8，spec §4.8.3）</b>：构造 <see cref="AgentSession"/> 之后依次
    /// 发 <c>SessionStarted</c> → <c>TakeUnnotifiedAsync</c> 补发 <c>CrashDetected</c>（同 key 才置会话级崩溃标记）→
    /// 最后一句 <see cref="AgentLoop.MarkOpened"/>。事件在此已可入队（分发器随 agent 一起造好）。</para>
    /// </remarks>
    internal static async Task<IAgentSession> BuildAsync(
        string key,
        AgentSessionOptions options,
        string worldId,
        IPiUnityHost host,
        AssemblyTrace? trace,
        CancellationToken ct,
        ModelRuntime? models = null,
        PiSettings? settings = null,
        CrashLog? crashLog = null)
    {
        ct.ThrowIfCancellationRequested();

        // 已造出来的件，按造出来的顺序记；失败时倒着 Dispose。成功时整份移交给 AgentSession（它的 DisposeAsync 负责）。
        // events 也在里面：它在第一个（倒序拆时最后一个放），这样"失败路径由谁还"仍只有 created 一处判据。
        var created = new List<IDisposable>(6);
        var handedOff = false;

        try
        {
            // "store" —— 18 §二 第 ① 步：只解析 options.Store，不 new。
            // JsonlSessionStore 是 P5.2 的产物（D-043 seam），由 SessionHost 注入；直接调工厂的测试仍可传 null
            // ——"没有 store"是合法状态（会话不落盘）。
            trace?.Step("store");
            var store = options.Store;

            // "events" —— P5.3 的件：事件队列 + 订阅表。★ 传的是业务键 key（D-256），不是 sanitize 之后的文件名——
            // AgentSessionEvent.SessionKey 是业务键，与 store 的路径无关。同一个实例交给 loop / extensions / agent。
            trace?.Step("events");
            var events = new EventDispatcher(key);
            created.Add(events);

            // "session" —— 18 §二 第 ② 步：SessionFacts.Create(store, worldId, key, files)。
            // 第 4 个参数是导出用的 IFileStore（ISessionStore 的 6 个成员里没有整份写），工厂手里正好有 host.Files。
            trace?.Step("session");
            var facts = SessionFacts.Create(store, worldId, key, host.Files);
            created.Add(facts);

            // ★ SessionState 的构造点从 AgentLoop ctor 提前到这里（不记 trace，九步名不变）：第 ④ 步的
            // ToolRegistry 要写 Status.ActiveToolNames、第 ⑤ 步的 loop 要拿同一份 Status / Messages。与 events 同源用业务键 key。
            var state = new SessionState(key, events);

            // 存档世代（P5.9 spec §4.5 / G6）：宿主可选实现 IWorldGenerationSource；不实现 → 0（D-288 的默认值不变）。
            // 每次 run 起点由 AgentLoop.RunCoreAsync 再读一次（换档 / 过月后的世代反映到 Status）。
            state.SetWorldGeneration((host as IWorldGenerationSource)?.WorldGeneration ?? 0);

            // 恢复：文件在就先整份读出来（ReadAllAsync 的第 0 个元素是 header，LoadFrom 自己取它的 Id）。
            // Exists 只在这里问一次（裁决 9 只禁 SessionFacts 内部调它）——懒创建之后"文件在不在"由
            // SessionFacts 的 _headerWritten 自己记，不再问盘。
            var restored = false;
            if (options.Store is { Exists: true })
            {
                facts.LoadFrom(await options.Store.ReadAllAsync(ct).ConfigureAwait(false));
                restored = true;
            }

            // "context" —— 18 §二 第 ③ 步：Context 依赖 Session。
            trace?.Step("context");
            var context = new ContextAssembler(facts, options.Resources);
            created.Add(context);

            // P6 spec §4.9：ArtifactStore 提前到工厂造一份——read（artifact://）与 loop（工具结果闸门）共用同一实例。
            // 不新增 trace 步骤名：九步顺序（store / events / session / context / tools / guards / loop / extensions / agent）仍是契约。
            var artifacts = new ArtifactStore(host.Files, store?.Location);

            // "tools" —— 18 §二 第 ④ 步：内置 5 个文件工具（28 v1.4，P6 spec §4.9）；合并规则（D-045：同名原位覆盖）在 ToolRegistry 里。
            // 宿主可选实现 IWorkspaceRootSource 给 /work 物理根；不实现或根为空 → 不注册内置工具（既有宿主与测试零改动）。
            // guards 是第 ④' 步的列表（只是列表、没有可 Dispose 的东西，不进 created），但 ToolRegistry 的 ctor 要它，
            // 所以在这里先算；"guards" 的 trace 仍记在它自己的位置上（名字与顺序不变）。
            trace?.Step("tools");
            var guards = options.Guards ?? Array.Empty<IToolGuard>();
            var workspaceRoot = (host as IWorkspaceRootSource)?.WorkspaceRoot;
            IReadOnlyList<ITool> builtin = string.IsNullOrEmpty(workspaceRoot)
                ? Array.Empty<ITool>()
                : BuiltinTools.Create(workspaceRoot!, worldId, options.Resources, artifacts, options.CommandRunner);
            // 域 B 主线程编组（P5.9 spec §4.4）：宿主的主线程通道传进注册表；工厂路径恒传（生产里 IMainThread 恒非 null）。
            var tools = new ToolRegistry(builtin, options.Tools, facts, state, events, guards, key, host.MainThread);
            created.Add(tools);

            // "guards" —— 18 §二 第 ④' 步：必须在 tools 之后、loop 之前（它挂在工具执行点上）。
            // 它只是列表，没有可 Dispose 的东西，所以不进 created。
            trace?.Step("guards");

            // "loop" —— 18 §二：Loop 依赖前四个（facts / context / tools / guards）+ 环境接口。
            // 第 5 个参数是整份 options（loop 要 SystemPrompt 与 ThinkingLevel，不只是模型）；第 8 个是 IModelPort——
            // P5.5 起传的是 ModelRuntime（调用方注入的优先，没有就是这里新建的一份）；第 9 个是 SessionState——
            // 与 ToolRegistry 共用同一份（不再自己 new）。
            // 同一个 runtime 实例交给 loop（IModelPort 接缝）与 AgentSession（13 个成员的转发目标），不是两份。
            var runtime = models ?? new ModelRuntime(host);

            // 崩溃日志（P5.8 spec §4.8.2）：每容器一份（SessionHost 传入）；直接调工厂未传时自建一份（同一 host.Files 的 crashes.json）。
            var crashes = crashLog ?? new CrashLog(host.Files);

            trace?.Step("loop");
            var loop = new AgentLoop(
                facts, context, tools, guards, options, host, events, runtime, state, settings, crashLog: crashes, artifacts: artifacts);
            created.Add(loop);

            // 注入通道接线（P5.8 spec §4.6 / §7.2-22）：ToolContext.InjectMessageAsync → ToolRegistry → loop.InjectMessageAsync。
            tools.AttachInjector(loop.InjectMessageAsync);

            // "extensions" —— 18 §二 第 ⑤ 步：扩展注册表 + 目录贡献（P5.7）。
            // 必须在 tools / context 之后造（要往上挂东西）、在收口之前（收口时要算初始工具表）；
            // 目录贡献回调指回注册表：下一次 GetCatalogAsync 起三栏（提示词 / 命令 / 扩展）与冲突诊断由它合成。
            trace?.Step("extensions");
            var extensions = new ExtensionRegistry(facts, state, context, tools, events, loop, runtime);
            created.Add(extensions);
            context.AttachExtensionCatalog(extensions.BuildCatalogContribution);
            loop.AttachExtensions(extensions);

            // 第 ⑧ 步：依序注册 options.Extensions（P5.7）。RegisterAsync 自己持注册门与循环的注册租约；
            // 任一扩展初始化失败原样上抛，finally 按 created 倒序释放（registry 最先拆，已含 IExtension.DisposeAsync）。
            if (options.Extensions is { Count: > 0 })
            {
                foreach (var ext in options.Extensions)
                    await extensions.RegisterAsync(ext, ct).ConfigureAwait(false);
            }

            // 写保护 §B：三态恢复（spec §4.2.2–4.2.3）——第 ⑧ 步扩展注册完、构造 AgentSession 之前扫一次当前分支。
            // 不新增 trace 步骤名（沿用九步）；恢复期不发事件、逐调用容错（异常记诊断，不阻断打开）；
            // 恢复落盘用 CancellationToken.None（ct 只在 RecoverAsync 入口检查一次，与工厂「开工前检查一次」同口径）。
            await Quarantine.RecoverAsync(facts, tools, state, ct).ConfigureAwait(false);

            // "agent" —— 18 §二 第 ⑥ 步：收口。mod 唯一能看到的对象。
            trace?.Step("agent");
            var agent = new AgentSession(key, facts, context, tools, loop, extensions, events, options, runtime);

            // 生命周期事件（P5.8 spec §4.8.3）：装配完成（构造之后、MarkOpened 之前）先发 SessionStarted。
            agent.Publish(AgentSessionEventKind.SessionStarted, new SessionStartedPayload
            {
                SessionKey = key,
                SessionId = facts.SessionId,
                Origin = restored ? SessionOrigin.Restored : SessionOrigin.New,
                EntryCount = facts.RestoredEntryCount,
            });

            // 崩溃补发（spec §4.8.1 / §4.8.2 / §7.2-27）：取最新未通知且未过期的记录 → 发 CrashDetected →
            // 只有 SessionKey == 本会话 key 才置会话级 crashDetectedAtOpen（别的会话 / 已通知过的都不影响本会话健康）。
            var crash = await crashes
                .TakeUnnotifiedAsync(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ct)
                .ConfigureAwait(false);
            if (crash is not null)
            {
                agent.Publish(AgentSessionEventKind.CrashDetected, crash);
                if (string.Equals(crash.SessionKey, key, StringComparison.Ordinal))
                    loop.MarkCrashDetectedAtOpen();
            }

            // 装配完成（P5.8 spec §4.6）：注入从此"已打开"——空闲 TriggerTurn 立即后台起一轮，并放行装配期攒下的待起一轮。
            // 必须是构造 agent 之后、返回之前的最后一句。
            loop.MarkOpened();

            // 所有权移交：这六件此后由 agent.DisposeAsync 倒序释放，工厂的 finally 不再碰。
            handedOff = true;
            return agent;
        }
        finally
        {
            // 倒序 = extensions → loop → tools → context → facts → events，与 AgentSession.DisposeAsync 同序：
            // 先摘挂在别人身上的，再拆被挂的；分发器最后放（它是唯一"谁都不挂着"的共享件）。
            if (!handedOff)
            {
                // 逐件 try/catch（D-354 / spec §0 关二 #10）：一个部件（典型是 ExtensionRegistry 里的扩展
                // DisposeAsync）在收尾时抛不能挡住后面的部件，也不能顶替原始装配异常（如 InitializeAsync 的错）。
                for (var i = created.Count - 1; i >= 0; i--)
                {
                    try
                    {
                        created[i].Dispose();
                    }
                    catch
                    {
                        // 失败收尾 best-effort；原始装配异常优先。
                    }
                }
            }
        }
    }
}
