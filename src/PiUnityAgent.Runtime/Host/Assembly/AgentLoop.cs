using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Types;

// 只为消歧：本文件的类叫 AgentLoop，Core 里那个 static partial class 也叫 AgentLoop。
// 本文件**不引 using PiUnityAgent.Core.Agent;**（引了迟早有人把两个当成同一个），要它的类型就写这个别名。
using CoreAgent = PiUnityAgent.Core.Agent;

namespace PiUnityAgent.Runtime.Host.Assembly;

// 六步里的第 ⑤ 步（18 §二）：AgentLoop(session, context, tools, guards, options, host, dispatcher, models) 的落点。
// 类名与 PiUnityAgent.Core.Agent.AgentLoop（static partial class）撞，靠两点消歧：本类在 Host.Assembly 命名空间、
// 且是 internal——不写 using PiUnityAgent.Core.Agent; 就不会有歧义。内部件，不进公共 API。
//
// P5.4 起它真的会跑：RunAsync 的九步是 spec §4.2（顺序即契约），RunResult 的算法是 §4.6.1。
// 事件与状态接线（§4.6 的 7 种事件、Phase 迁移、流式 partial、DroppedEventCount）在 ⑥ / ⑧ 与 EmitAsync 里；
// AbortAsync / WaitForIdleAsync（§4.7 / §4.8）、队列消费与 PendingAtEnd（§4.6.1 末行）还没接，
// 各处的注释写明"哪一步留给了谁"。

/// <summary>智能体循环：一个会话的运行件（<c>18</c> §二 第 ⑤ 步；spec §4.2 的九步）。</summary>
/// <remarks>
/// <para><b>为什么是 run driver 而不是新建一个 <c>RunCoordinator</c></b>（spec §7.12）：<c>18</c> 的装配伪代码里
/// 它本来就是运行件，只是 P5.1 先交了个空壳。拆成两个类会让"存引用"与"真跑"各持一半，装配链与释放顺序都要多一处。</para>
/// <para><b>不驱动 <c>Core.Agent</c> 门面</b>（spec §7.1）：那个门面的队列是私有字段、<c>Messages</c> 是活数组，
/// 我们要的 <c>PendingAtEnd</c> 与队列快照拿不到，维护镜像就等于有两个真相。这里直接调
/// <c>Core.AgentLoop.RunAsync</c>，队列与 transcript 的唯一真相都留在本层。</para>
/// <para><b>线程：所有状态写入都在 loop 线程</b>。单 runner 锁（<see cref="_gate"/>）保证同一时刻只有一个 run，
/// 而 <see cref="SessionState"/> 的 setter 是"读—改—写"三步、不是原子操作——所以本类<b>只能在拿到门之后</b>碰它们，
/// 这也是下面每个 <c>State.Xxx(...)</c> 都在 try 块里的原因，不是随手缩进。</para>
/// <para><b>七个依赖只存引用</b>：<see cref="ContextAssembler"/> / <see cref="ToolRegistry"/> / <c>guards</c> /
/// <see cref="IPiUnityHost"/> 本段一个都不解引用（P5.5 才有工具与传输）；<paramref name="models"/> 可为 <c>null</c>
/// ——那时 ④ 抛（spec §7.5 的 fail-closed）。</para>
/// </remarks>
internal sealed class AgentLoop : IDisposable
{
    /// <summary>单 runner 锁（spec §4.2 ②）：一次 run 一个，第二个 run 排队等它。</summary>
    private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);

    private SessionFacts? _facts;
    private ContextAssembler? _context;
    private ToolRegistry? _tools;
    private IReadOnlyList<IToolGuard>? _guards;
    private AgentSessionOptions? _options;
    private IPiUnityHost? _host;
    private EventDispatcher? _dispatcher;
    private IModelPort? _models;
    private bool _closing;
    private bool _disposed;

    /// <summary>装配：只存引用（<paramref name="models"/> 可为 <c>null</c> = 没有模型来源）。</summary>
    /// <param name="facts">事实底座（索引 + 落盘）。</param>
    /// <param name="context">上下文装配件（本段不解引用）。</param>
    /// <param name="tools">工具册（本段不解引用，<c>Tools</c> 传 <c>null</c>）。</param>
    /// <param name="guards">写保护链（本段不解引用）。</param>
    /// <param name="options">会话装配输入：本段要 <c>SessionKey</c>（状态）、<c>SystemPrompt</c> 与 <c>ThinkingLevel</c>（投影）。</param>
    /// <param name="host">环境适配器（本段不解引用）。</param>
    /// <param name="events">事件分发器：<see cref="SessionState"/> 的 <c>PhaseChanged</c> 由它发；与 <see cref="ExtensionHost"/> /
    /// <see cref="Host.AgentSession"/> 拿的是<b>同一个实例</b>。</param>
    /// <param name="models">模型端口；<c>null</c> = 没有（P5.4 的生产路径，<c>RunAsync</c> 会抛）。</param>
    /// <remarks>
    /// <para><b>参数从 <c>ModelOptions?</c> 换成整份 <see cref="AgentSessionOptions"/></b>（spec §7.12）：本段要的不止模型，
    /// 还有 <c>SystemPrompt</c> 与 <c>ThinkingLevel</c>——再开两个参数只会让装配链多两处"传什么"。</para>
    /// <para><b>只有 <paramref name="options"/> 判空</b>：这一位以前是 <c>ModelOptions?</c>，"传 null"是合法写法；
    /// 现在它必填，残留的 <c>null</c> 必须在构造当场炸，不能等到第一次 run 的 ⑤ 才 <c>NullReferenceException</c>。</para>
    /// </remarks>
    internal AgentLoop(
        SessionFacts facts,
        ContextAssembler context,
        ToolRegistry tools,
        IReadOnlyList<IToolGuard> guards,
        AgentSessionOptions options,
        IPiUnityHost host,
        EventDispatcher events,
        IModelPort? models)
    {
        if (options is null) throw new ArgumentNullException(nameof(options));

        _facts = facts;
        _context = context;
        _tools = tools;
        _guards = guards;
        _options = options;
        _host = host;
        _dispatcher = events;
        _models = models;

        // SessionState 的 SessionKey 是业务键（D-256）：SessionFacts 不对外给 key，这里从 options 取（两者装配时同源）。
        State = new SessionState(options.SessionKey, events);
        Queue = new TriggerQueue();
    }

    /// <summary>本会话的运行态：<c>Messages</c> / <c>Status</c> / <c>Partial</c>（spec §4.4）。</summary>
    /// <remarks><b>写者只有本类</b>（在 <see cref="_gate"/> 之内）：<c>AgentSession</c> 只转发读面。</remarks>
    internal SessionState State { get; }

    /// <summary>两条待消费队列：steer / followUp（spec §4.3）。</summary>
    /// <remarks><b>本段不消费也不清空</b>：队列消费与 <c>PendingAtEnd</c> 是同一件事（§4.6.1 末行），还没接。</remarks>
    internal TriggerQueue Queue { get; }

    /// <summary>跑一次 run：投影 → <c>Core.AgentLoop.RunAsync</c> → <c>RunResult</c>（spec §4.2 的九步）。</summary>
    /// <param name="trigger">这次 run 的起因；<c>null</c> 当场抛。</param>
    /// <param name="ct">只取消<b>等门</b>（§4.11）：能停 run 的只有 <c>AbortAsync</c>，不是这个 token。</param>
    /// <returns>这次 run 的结局（<c>FinalText</c> / <c>Status</c> / <c>Usage</c> / <c>PendingAtEnd</c>）。</returns>
    /// <remarks>
    /// <para><b>closing 时抛，不返回 <c>Rejected</c></b>（spec §7.2）：<c>RunStatus</c> 只有 Completed / Aborted / Failed，
    /// 没有"没跑"这一档；把生命周期错误塞进 <c>RunResult</c> 会让"跑过但失败"与"根本没跑"变成同一个值。</para>
    /// <para><b>②′ 不是防御性代码</b>（spec §7.9）：关闸（<c>DisposeAsync</c> 的第 ① 步）不持门——它拿不到，门在正在跑的
    /// run 手里。于是"读到 <c>_closing == false</c> → 等门 → 关闸 → 拿到门"是一个真实窗口。只在 ① 判一次的话，排队的
    /// 第二个 run 会在 abort 之后、flush / dispose 期间开跑，而那时 <see cref="SessionFacts"/> 已经 Dispose（<c>_store</c>
    /// 置 null），append 静默变成纯内存。</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="trigger"/> 为 <c>null</c>。</exception>
    /// <exception cref="InvalidOperationException">会话正在关闭（① 或 ②′）；或没有可解析的模型（④）。</exception>
    internal async Task<RunResult> RunAsync(IAgentTrigger trigger, CancellationToken ct)
    {
        // ① 守卫（顺序按 §4.2）：closing 早失败——此时还没占门，直接抛不会让后来者多等一个来回。
        if (_closing) throw new InvalidOperationException("session is closing");
        if (trigger is null) throw new ArgumentNullException(nameof(trigger));

        // ② 等单 runner 锁。ct 的作用到此为止（§4.11）——它取消的是"排队"，不是这次 run。
        await _gate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            // ②′ 拿门后重判（spec §7.9 / §4.2）：关闸可能发生在"等门"期间。
            if (_closing) throw new InvalidOperationException("session is closing");

            var facts = _facts!;
            var options = _options!;
            var dispatcher = _dispatcher!;

            // ③ 本次 run 的取消源。本段没有任何东西会取消它（AbortAsync 归 §4.7），所以它不是"能中止的 run"，
            //    而是"④–⑧ 拿到的 token 从第一天起就是本次 run 的"——不能拿调用方的 ct：ct 只取消等门（§4.11），
            //    把它当 signal 传下去等于给调用方一个它不该有的 abort 权。
            using var run = new CancellationTokenSource();

            // ④ 取模型（§7.5 的 fail-closed）：没有端口、或端口解析不出，就都不跑——编一个内置默认模型比抛更糟，
            //    它会让"没配模型"看起来能跑。
            //    ★ §7.5 的第三条「options.Model.Default == null 也抛」不在这里硬判：null 的含义是"用默认"（§4.10），
            //      而"默认是哪个"只有端口实现答得出来（P5.5 的 ModelCatalog 读 settings）。硬判会把 P5.5 的
            //      "没指定就用全局默认"这条路永久堵死；而 P5.4 的生产路径**没有端口**，第一条已经让它一路抛。
            var model = _models?.Resolve(options.Model?.Default)
                ?? throw new InvalidOperationException(
                    "没有可用的模型：IModelPort 为 null 或解析不出（spec §7.5 的 fail-closed）");

            // ⑤ 投影：当前分支 → 模型看得到的消息 + 状态旁路（§4.5）。纯函数，不认识 store，诊断由这里落账。
            var projection = Projector.Project(facts.Index.Path, options.ThinkingLevel);

            foreach (var kind in projection.SkippedKinds)
            {
                // 不带正文（23 附六 的脱敏口径）：诊断包是给作者看的，而 entry 正文可能是玩家对话。
                facts.ReportDiagnostic("投影跳过 " + kind + "：本阶段没有该 kind 的正文（spec §4.5）");
            }

            // system 一律给一条，空串也给（31 发现 2 / 20 §11.3）：provider 侧"没有 system"与"system 是空串"
            // 是两种请求形状，后者才是 mod 说"我没有人设"时该发的那个。
            var system = new SystemMessage
            {
                Content = MessageContent.From(options.SystemPrompt ?? string.Empty),
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            };

            var published = new List<Message>(projection.Messages.Count + 1) { system };
            published.AddRange(projection.Messages);

            // ★ 三个动作的次序与所有权（这是本方法的硬约束，不是风格）：
            //   ① ResetTurns / SetPartial(null)：SessionState 的 setter 是「读—改—写」，不是原子操作——
            //      只有写者全在 loop 线程才安全，本方法就是那个写者（SessionState 的 remarks 已把这条约束写给调用方）。
            //   ② PublishMessages 接管入参引用：交出去之后一个元素都不许再改，所以下面给 Core 的是另一份副本。
            //   ③ 先发布、后开跑：prompt 是第一条消息时，UI 在 run 期间看到的 Messages 也必须已经有 system（§4.2 ⑤）。
            //   顺序也有出处：ResetTurns 在投影之后（投影不是一轮模型请求，不该占掉 1）、RunStarted 之前（订阅者读到的
            //   TurnIndex 必须属于新 run）。
            State.SetPartial(null);
            State.ResetTurns();
            State.PublishMessages(published);

            var context = new CoreAgent.AgentContext
            {
                // 另拷一份：Core 会往它里面加 prompt / assistant 消息，而 published 已是 State 的 COW 快照。
                Messages = new List<Message>(published),
                Tools = null,   // 本阶段无工具（P5.5）：ToolLoadout 因此不会插工具声明消息
            };

            // Status 的模型三件套 + 档位（§4.4 #12 / #13 / #21 / #14）。档位取投影的旁路——P5.4 没有
            // thinking_level_change 的生产者，两者相同；但写法按最终形状写，P5.6 接了压缩才不会漏。
            State.SetModel(model.Id, model.Provider, model.ContextWindow);
            State.SetThinkingLevel(projection.ThinkingLevel);

            // ⑥ RunStarted{Trigger, Slot=Direct} → PhaseChanged(Idle→Thinking)（§4.6 的第一行）。先发事件再迁移：
            //    订阅者在 RunStarted 回调里读到的还是"开始之前"的 Idle，紧接着的 PhaseChanged 才宣告 Thinking。
            dispatcher.Publish(
                AgentSessionEventKind.RunStarted,
                new RunStartedPayload { Trigger = trigger, Slot = QueueSlot.Direct });
            State.SetPhase(AgentPhase.Thinking);

            // ⑦ 调 Core 的循环。prompts 只调一次 ToMessages()（D-275）：调两次会让一条 prompt 变成两条消息。
            var prompts = trigger.ToMessages();

            var config = new CoreAgent.AgentLoopConfig
            {
                Model = model,
                // 我们的投影已经是 LLM 形（20 §6.7：custom_message 直接出 UserMessage），不需要再转一层。
                ConvertToLlm = messages => Task.FromResult(messages),
                ToolExecution = ToolExecutionMode.Sequential,   // 17 §二之四：先定死，本阶段没有工具
                StreamOptions = new SimpleStreamOptions
                {
                    SessionId = facts.SessionId,          // Ai 的服务端续接要它
                    Reasoning = projection.ThinkingLevel,  // 映射后的档位（§4.2 的表）
                },
            };

            AssistantMessage? lastAssistant = null;
            var usage = new Usage();
            Exception? failure = null;

            // emit：Core 的节拍 → spec §4.6 的事件表（TurnStart / MessageUpdate / MessageEnd / TurnEnd）。
            // 这个委托里抛出的任何异常（最要紧的是 AppendAsync 的落盘失败）都由下面 RunAsync 的 catch 接住，
            // 变成 RunResult.Failed —— 不逃出 RunAsync（§4.6「emit 抛了怎么办」）。
            async Task EmitAsync(CoreAgent.AgentEvent @event)
            {
                switch (@event)
                {
                    // RunStarted / RunEnded 不来自 Core（在 ⑥ / ⑧ 发）；AgentStart / AgentEnd 不映射（Core 的内部节拍）；
                    // ToolExecution* 归 P5.5；MessageStart 不发事件（它也不是流式开始的判据）。

                    case CoreAgent.AgentEvent.TurnStart:
                        // TurnIndex 每次 TurnStart +1（§4.4 #4）；载荷读回同一个值（与 AgentStatus.TurnIndex 同义）。
                        State.BeginTurn();
                        dispatcher.Publish(
                            AgentSessionEventKind.TurnStarted,
                            new TurnStartedPayload
                            {
                                TurnIndex = State.Status.TurnIndex,
                                // ModelRef 是 (Provider, ModelId) 的值记录，不是 Model 对象本身（§4.6）。
                                Model = new ModelRef(model.Provider, model.Id),
                            });
                        break;

                    // 属性模式顺带挡住 Message 为 null 的坏数据（模式不匹配，不抛）。
                    case CoreAgent.AgentEvent.MessageUpdate { Message: { } update }:
                        // 只有 delta 才进入 Streaming（§4.4）：MessageStart 不算——初始 prompt 也会 MessageStart。
                        // SetPhase 对同值是空操作（不发事件、不换引用），所以 PhaseChanged 只在第一条 delta 上发一次。
                        State.SetPartial(update);
                        State.SetPhase(AgentPhase.Streaming);
                        break;

                    case CoreAgent.AgentEvent.MessageEnd { Message: { } message }:
                    {
                        // ① COW 发布：UI 立刻看得见这条定稿消息（§7.3：①② 的顺序不能反，先让 UI 看到再落盘）。
                        State.AppendMessage(message);

                        // ② 落盘拿 id。★ 一律 CancellationToken.None（§7.10）：AppendAsync 开头就 ThrowIfCancellationRequested，
                        //    传 run 的 token 会让已经定稿的消息在写盘前抛出——"停在一个干净的地方"就变成"停在半条消息上"。
                        var entry = await facts.AppendAsync(new MessageEntry { Message = message }, CancellationToken.None)
                            .ConfigureAwait(false);

                        // ③ 两个事件都在落盘之后发：MessageId / EntryId 都要用盖过章的 entry.Id（§7.3），
                        //    且 MessageEnded 严格早于 EntryAppended（21 §五 的 Seq 连续性）。
                        //    角色规则（Fix round 1 的控制裁决）：User / Assistant / ToolResult → MessageEnded + EntryAppended；
                        //    SystemMessage → **只发 EntryAppended**（文件里确实多了一条）、不发 MessageEnded——
                        //    MessageRole 的四档（User / Assistant / ToolResult / Custom）里没有 System，DTO 表达不了，不编造映射。
                        var role = RoleOf(message);
                        if (role.HasValue)
                        {
                            dispatcher.Publish(
                                AgentSessionEventKind.MessageEnded,
                                new MessageEndedPayload
                                {
                                    MessageId = entry.Id,
                                    Role = role.Value,
                                    // 有无工具调用只对 assistant 有意义；其余消息恒 false（§4.6）。
                                    HasToolCalls = message is AssistantMessage assistant
                                        && assistant.Content.OfType<ToolCall>().Any(),
                                });
                        }

                        dispatcher.Publish(
                            AgentSessionEventKind.EntryAppended,
                            new EntrySummary
                            {
                                EntryId = entry.Id,
                                Kind = EntryKind.Message,
                                TimestampUtcTicks = entry.TimestampUtcTicks,
                            });

                        // ④ 定稿之后半成品清空（§4.6 的 MessageEnd 四步）。放在发事件之后：订阅者读 partial 时它还是这条。
                        State.SetPartial(null);

                        // 本 run 的用量与"最后一条 assistant"都从这条流上取（而不是取 RunAsync 的返回值）：
                        // 循环中途抛时没有返回值，而 RunResult 仍然要给出一份用量与一个终态。
                        if (message is AssistantMessage assistantMessage)
                        {
                            lastAssistant = assistantMessage;
                            usage = usage with
                            {
                                // 只累加 §4.6.1 点名的三个字段：RunResult 是"这次 run 花了多少"的口径，不是会话总账
                                // （总账在 SessionState.AddUsage，那是另一件事）。
                                Input = usage.Input + assistantMessage.Usage.Input,
                                Output = usage.Output + assistantMessage.Usage.Output,
                                TotalTokens = usage.TotalTokens + assistantMessage.Usage.TotalTokens,
                            };
                        }
                        break;
                    }

                    case CoreAgent.AgentEvent.TurnEnd { Message: { } turnMessage }:
                        // 会话总账（跨 run 累加）；本 run 的 RunResult.Usage 已在 assistant 的 MessageEnd 上累过，不在这里重复。
                        State.AddUsage(turnMessage.Usage);

                        // 先发 TurnEnded 再回 Thinking（§4.4：Streaming 的出口是 TurnEnd），与 ⑧ 的 RunEnded → Idle 同序。
                        dispatcher.Publish(
                            AgentSessionEventKind.TurnEnded,
                            new TurnEndedPayload
                            {
                                TurnIndex = State.Status.TurnIndex,
                                Usage = turnMessage.Usage,
                                // ToWire 是 Ai 的公开扩展方法：载荷里是字符串，不是枚举（§4.6）。
                                StopReason = turnMessage.StopReason.ToWire(),
                            });
                        State.SetPhase(AgentPhase.Thinking);
                        break;
                }
            }

            try
            {
                await CoreAgent.AgentLoop
                    .RunAsync(prompts, context, config, EmitAsync, run.Token, _models!.Stream)
                    .ConfigureAwait(false);
            }
            catch (Exception error)
            {
                // 不吞、也不重新抛（§4.6）：RunResult 就是"这次 run 怎么了"的报告载体；重新抛会让调用方
                // 拿不到已经累出来的 Usage 与终态。真正的异常文本进 LastError。
                failure = error;
            }

            // ⑧ 收尾：算 RunResult（§4.6.1 的三档）→ 发 RunEnded → Phase→Idle → 同步丢弃计数。
            //    清队列 + PendingAtEnd 归 §4.6.1 的末行——本段**不**清队列：清了却报空，等于把排队的句子静默丢掉。
            //    清 partial 放在这里兜底：正常路径在 MessageEnd 的 ④ 已清（SetPartial 幂等，重复清无害）；
            //    assistant 落盘抛错时 ④ 走不到，不在这里清就会留下"Phase=Idle 但 Partial 非 null"（违反 T23）。
            State.SetPartial(null);

            var status =
                run.IsCancellationRequested || lastAssistant?.StopReason == StopReason.Aborted ? RunStatus.Aborted
                : lastAssistant?.StopReason == StopReason.Error || failure is not null ? RunStatus.Failed
                : RunStatus.Completed;

            // Failed 取 assistant 的 ErrorMessage，没有就取异常消息；Aborted 不覆盖上一次的 LastError（abort 不是错误）。
            if (status == RunStatus.Failed) State.SetError(lastAssistant?.ErrorMessage ?? failure?.Message);

            State.SetLastUsedModel(model.Id);

            var result = new RunResult(status, FinalText(lastAssistant), usage, Array.Empty<QueuedTrigger>());
            dispatcher.Publish(AgentSessionEventKind.RunEnded, result);
            State.SetPhase(AgentPhase.Idle);

            // DroppedEventCount 在离散点同步（§4.4 #27）：run 收尾是"这一轮事件都发完了"的时刻。
            // 放在 Phase→Idle 之后读，才把最后一次 PhaseChanged 可能带来的丢弃也数进去。
            State.SetDroppedEventCount((int)dispatcher.DroppedCount);

            // ⑨ 返回。PendingAtEnd 本段恒空（队列消费还没接）。
            return result;
        }
        finally
        {
            // 放门：**唯一一次** Release，且只有真拿到门才会执行到这里（WaitAsync 抛时还没进 try）。
            // ④–⑦ 里任何一处抛——包括 emit 的落盘失败——都从这里走：门漏一次，这个会话此后再也跑不动。
            _gate.Release();
        }
    }

    /// <summary>最后一条 assistant 的正文（<c>TextContent</c> 拼接）；没有 assistant → <c>null</c>（§4.6.1）。</summary>
    /// <remarks>内容为空块时返回空串而不是 <c>null</c>：那是"模型回了但没说话"，与"没有回答"是两种局面。</remarks>
    private static string? FinalText(AssistantMessage? lastAssistant)
        => lastAssistant is null
            ? null
            : string.Concat(lastAssistant.Content.OfType<TextContent>().Select(text => text.Text));

    /// <summary>消息 → <see cref="MessageRole"/>；<see cref="SystemMessage"/> 返回 <c>null</c>（枚举只有四档，没有 System——D-267③）。</summary>
    /// <remarks>返回 <c>null</c> 时 <c>MessageEnd</c> 只发 <c>EntryAppended</c>、跳过 <c>MessageEnded</c>：
    /// 角色没有对应值时不编一个"最接近的"（Fix round 1 控制裁决）。</remarks>
    private static MessageRole? RoleOf(Message message) => message switch
    {
        UserMessage => MessageRole.User,
        AssistantMessage => MessageRole.Assistant,
        ToolResultMessage => MessageRole.ToolResult,
        _ => null,
    };

    /// <summary>幂等（重复调用不抛）：把八个字段置 <c>null</c>、置 <c>_disposed</c>，并<b>关闸</b>。</summary>
    /// <remarks>
    /// <para><b>不 <c>Dispose</c> 分发器</b>：它的生命周期归 <see cref="Host.AgentSession.DisposeAsync"/>（第 ③ 步），
    /// loop 只是三个持有者之一。<b>也不 <c>Dispose</c> 那把门</b>：正在跑的 run 还要 <c>Release</c> 它，
    /// 先拆门会让收尾抛 <see cref="ObjectDisposedException"/>——门没有非托管资源，不拆不会漏。</para>
    /// <para><b>置 <c>_closing</c></b>：拆完之后的 loop 是一个"指向空"的对象，此时 <c>RunAsync</c> 必须明确拒绝
    /// （<c>InvalidOperationException</c>），而不是在 ⑤ 上 <c>NullReferenceException</c>。规范的五步
    /// （<c>DisposeAsync</c> 先标 closing、再 abort、再等门）归 §4.9。</para>
    /// </remarks>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _closing = true;

        _facts = null;
        _context = null;
        _tools = null;
        _guards = null;
        _options = null;
        _host = null;
        _dispatcher = null;
        _models = null;
    }
}
