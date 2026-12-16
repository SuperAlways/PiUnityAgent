using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Host.Assembly;

/// <summary>模型控制五成员的落点 + 三槽与边界应用（spec §4.6 / §4.7、<c>23</c> 附三）。</summary>
/// <remarks>
/// <para><b>为什么独立成一个类</b>：<c>AgentLoop</c> 的 <c>_gate</c> 是「有 run 在跑」的唯一原子判据，本类不碰它
/// ——「现在该立刻生效还是排队」由 loop 判（<c>_gate.Wait(0)</c>），本类只提供 <c>*Now</c> / <c>*Queued</c> 两条路
/// （spec §4.7）。这样控制面的状态与 run 门是两个东西，不会互相套锁。</para>
/// <para><b>自有锁</b>：<see cref="_lock"/> 只保护本类的字段与三槽（主线程调 <c>Set*</c>、loop 线程调
/// <c>SyncResolved</c> / <c>ApplyPendingAsync</c>）。<b>锁内不做任何 IO、不 <c>await</c>、不 <c>Publish</c>、不追加 entry</b>：
/// <c>Publish</c> 会回调订阅者、<c>AppendSync</c> 会拿 <c>SessionFacts</c> 自己的锁，把它们放进 <see cref="_lock"/>
/// 只会制造锁顺序问题。</para>
/// <para><b>记账路径</b>：<c>*Now</c> 与 <c>SyncResolved</c> 走 <see cref="SessionFacts.AppendSync"/>（同步成员没有 await，
/// 索引立刻可见）；<c>ApplyPendingAsync</c> 走 <c>await facts.AppendAsync(..., CancellationToken.None)</c>
/// （边界在 run 的异步路径上；不用调用方的 token——写 entry 一旦开始就不该被取消，spec §4.8-5）。</para>
/// <para><b>不变量</b>：① 校验失败不排队、不写 entry、不发事件、不改状态；② 同值（<c>_current == model</c>）恒
/// <see cref="ModelChangeStatus.AppliedNow"/> 且无副作用；③ 应用顺序「改 <c>_current</c> → 写 entry → 改 <c>Status</c>
/// → 发事件」，订阅者读 <see cref="SessionState.Status"/> 时看到的是应用后的值；④ 模型切换后档位按新模型 clamp，
/// 变了才走 <c>thinking_level_change</c> 那条路。</para>
/// </remarks>
internal sealed class ModelController
{
    private const string RejectNotResolved = "model not found or no credentials";
    private const string RejectOutsideScope = "model outside ModelScope";
    private const string RejectLockedProvider = "ModelPolicy.Required locks the provider";

    private readonly SessionFacts _facts;
    private readonly SessionState _state;
    private readonly EventDispatcher _events;
    private readonly AgentSessionOptions _options;
    private readonly IModelPort? _models;

    /// <summary>本类全部状态与三槽的锁（<b>不是</b> <c>AgentLoop._gate</c>；锁内不 await / 不 Publish / 不追加 entry）。</summary>
    private readonly object _lock = new object();

    /// <summary>当前模型（分支最后一条 <c>model_change</c> / assistant 的物理模型；④ 解析成功后由 <see cref="SyncResolved"/> 回写）。</summary>
    /// <remarks>P5.9 起它是<b>选择</b>：物理 ref 或已注册虚拟 ref；路由后的物理模型绝不回写这里（spec §4.7）。</remarks>
    private ModelRef? _current;

    /// <summary>最近一次成功解析 / 路由到的物理模型 id（<see cref="LastPhysicalModelId"/> 的后备字段，锁内读写）。</summary>
    private string? _lastPhysicalModelId;

    /// <summary>最近一次有效档位（初值 = 分支扫描结果 / <c>options.ThinkingLevel</c>）。</summary>
    private ThinkingLevel _thinking;

    /// <summary>当前生效的生成参数（初值 = <c>options.Model?.Params</c>，之后是 mask 合并后的值）。</summary>
    private GenerationParams _params;

    /// <summary>允许切换的模型集合；空 = 不限（总是 <c>ToArray()</c> 出来的副本）。</summary>
    private ModelRef[] _scope;

    // —— 三槽（run 中排队的控制；同槽后写覆盖前写，跨槽不合并）——
    private ModelRef? _pendingModel;
    private ThinkingLevel? _pendingThinking;
    private GenerationParams? _pendingParams;

    /// <summary>装配：从当前分支扫出初值（模型 / 档位），参数取 <c>options.Model?.Params</c>，scope 为空。</summary>
    /// <param name="facts">会话事实底座（索引 + 诊断 + 追加）。</param>
    /// <param name="state">运行态（<c>Status</c> 的模型 / 档位 / scope 字段由这里写）。</param>
    /// <param name="events">事件分发器（<c>ModelChanged</c> / <c>ThinkingChanged</c> / <c>EntryAppended</c>）。</param>
    /// <param name="options">会话装配选项（<c>Model</c> 的策略 / 基线参数 / 开放掩码，<c>ThinkingLevel</c> 兜底档位）。</param>
    /// <param name="models">模型端口；<c>null</c> = 所有解析都失败（<c>SetModel</c> 恒 <c>Rejected</c>）。</param>
    /// <exception cref="ArgumentNullException"><paramref name="facts"/> / <paramref name="state"/> / <paramref name="events"/> / <paramref name="options"/> 为 <c>null</c>。</exception>
    internal ModelController(
        SessionFacts facts,
        SessionState state,
        EventDispatcher events,
        AgentSessionOptions options,
        IModelPort? models)
    {
        _facts = facts ?? throw new ArgumentNullException(nameof(facts));
        _state = state ?? throw new ArgumentNullException(nameof(state));
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _models = models;

        Projector.ScanState(facts.Index.Path, options.ThinkingLevel, out var thinking, out var model,
            r => VirtualModelRouter.IsRegisteredVirtual(_models, r));
        _current = model;
        _thinking = thinking;
        _params = options.Model?.Params ?? new GenerationParams();
        _scope = Array.Empty<ModelRef>();

        // Status 一开始就有档位（spec §4.6 初值）：先于任何 Set* 调用，UI 不会读到 0 值。
        _state.SetThinkingLevel(_thinking);
    }

    /// <summary>最近一次有效档位（锁内读；模型不支持思考时是「最近一次设定」而不是模型真在想的档位，spec §7.4）。</summary>
    internal ThinkingLevel EffectiveThinking
    {
        get
        {
            lock (_lock) return _thinking;
        }
    }

    /// <summary>当前生效的生成参数（锁内读；<see cref="GenerationParams"/> 不可变，返回引用即快照——R17 的 <c>ParamsHash</c> 用）。</summary>
    internal GenerationParams CurrentParams
    {
        get
        {
            lock (_lock) return _params;
        }
    }

    /// <summary>最近一次成功解析 / 路由到的物理模型 id（虚拟选择下用于 <c>CompactionResult.ModelUsed</c>；锁内读）。</summary>
    internal string? LastPhysicalModelId
    {
        get
        {
            lock (_lock) return _lastPhysicalModelId;
        }
    }

    /// <summary>当前选择若是已注册虚拟模型则返回它的 ref 与定义（锁内取 <c>_current</c>）；否则 <c>false</c>。</summary>
    /// <param name="selection">选中的虚拟 ref（仅返回 <c>true</c> 时有效）。</param>
    /// <param name="definition">选中的虚拟定义（仅返回 <c>true</c> 时有效）。</param>
    /// <remarks>锁内调 <see cref="IVirtualModelPort.FindVirtualModel"/> 安全：<c>ModelRuntime</c> 的锁是另一把、不回调本类。</remarks>
    internal bool TryGetVirtualSelection(out ModelRef selection, out VirtualModelDefinition definition)
    {
        lock (_lock)
        {
            if (_current is ModelRef current
                && (_models as IVirtualModelPort)?.FindVirtualModel(current) is { } def)
            {
                selection = current;
                definition = def;
                return true;
            }
        }

        selection = default;
        definition = null!;
        return false;
    }

    /// <summary>Direct 路由（压缩摘要 / 分支摘要，spec §4.7）：虚拟选择走 <see cref="ModelRouteReason.Direct"/>，物理选择等价旧 <see cref="ResolveCurrentModel"/>。</summary>
    /// <param name="messages">摘要策略投影出的消息（原样进 <see cref="ModelRouteRequest.Messages"/>）。</param>
    /// <param name="ct">取消：透传给 router。</param>
    /// <returns>物理模型 + 档位（虚拟选择下是按物理模型 clamp 后的档位；物理选择下是当前有效档位）。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="messages"/> 为 <c>null</c>。</exception>
    /// <exception cref="VirtualModelRouteException">虚拟路由失败（原样上抛，由调用方收口成压缩失败 / 摘要 null）。</exception>
    /// <remarks>
    /// <para><b>Direct 不读不写 state</b>：<c>state: null</c>、<c>previous: null</c>、<c>failed: null</c>，且 <c>RouteAsync</c> 在
    /// <c>Reason == Direct</c> 时不写 <c>virtual_model_state</c>。</para>
    /// <para><b>物理选择不调 Route</b>：直接返回 <see cref="ResolveCurrentModel"/> 与 <see cref="EffectiveThinking"/>（与旧路径等价）。</para>
    /// <para>虚拟选择成功时记 <c>_lastPhysicalModelId = routed.Physical.Id</c>（不再依赖 <c>ResolveCurrentModel()</c>）。</para>
    /// </remarks>
    internal async Task<DirectModelResolution> ResolveDirectModelAsync(IReadOnlyList<Message> messages, CancellationToken ct)
    {
        if (messages is null) throw new ArgumentNullException(nameof(messages));

        if (TryGetVirtualSelection(out var selection, out var def))
        {
            var routed = await VirtualModelRouter.RouteAsync(
                def,
                selection,
                EffectiveThinking,
                ModelRouteReason.Direct,
                messages,
                previous: null,
                state: null,
                failed: null,
                _models!,
                _facts,
                ct).ConfigureAwait(false);

            lock (_lock) _lastPhysicalModelId = routed.Physical.Id;
            return new DirectModelResolution(routed.Physical, routed.Thinking);
        }

        // 物理选择：与旧 ResolveCurrentModel 等价（不调 Route）；成功解析同样记最近物理模型 id（ModelUsed 不再为 null）。
        var physical = ResolveCurrentModel();
        if (physical is not null)
        {
            lock (_lock) _lastPhysicalModelId = physical.Id;
        }

        return new DirectModelResolution(physical, EffectiveThinking);
    }

    /// <summary>解析当前模型：锁内取 <c>_current ?? _options.Model?.Default</c>，再交给端口 <c>Resolve</c>（没有端口 → <c>null</c>）。</summary>
    /// <returns>可跑的 <see cref="Model"/>；解析不出或没有端口时为 <c>null</c>。</returns>
    /// <remarks>
    /// <para><b>与私有 <see cref="ResolveCurrent"/> 的区别</b>：新会话还没有 <c>_current</c>（没写过 <c>model_change</c>、
    /// 也还没跑过第一轮 ④）时，这里退回 <c>options.Model?.Default</c>——即"玩家什么都没选时该跑哪个模型"；
    /// 并以 <c>preferred == null</c> 调端口（由端口决定默认模型）。<see cref="ResolveCurrent"/> 只认已写回的 <c>_current</c>。</para>
    /// <para>锁内只读字段，<c>Resolve</c> 在锁外调（不把外部实现拉进本类的锁）。</para>
    /// </remarks>
    internal Model? ResolveCurrentModel()
    {
        ModelRef? preferred;
        lock (_lock) preferred = _current ?? _options.Model?.Default;

        return _models?.Resolve(preferred);
    }

    /// <summary>按分支扫描结果同步档位与模型：档位恒更新，<paramref name="model"/> 为 <c>null</c> 时<b>保留</b>原 <c>_current</c>。</summary>
    /// <param name="thinking">分支上最近一次有效档位（或 <c>options.ThinkingLevel</c>）。</param>
    /// <param name="model">分支上最近一次模型线索；<c>null</c> = 无线索（不覆盖当前模型）。</param>
    /// <remarks>
    /// <para><b>不记账、不发事件、不改 Status</b>：只同步本类的两个状态字段（与 <see cref="SyncResolved"/> 同款，
    /// 供导航 / 恢复后把控制面拉回分支真实值）。</para>
    /// <para><b><c>null</c> 保留原值</b>（plan 裁决 R6）：无模型线索的分支不该把"刚解析出的模型"清掉。</para>
    /// </remarks>
    internal void SyncBranch(ThinkingLevel thinking, ModelRef? model)
    {
        lock (_lock)
        {
            _thinking = thinking;
            if (model is not null) _current = model;
        }
    }

    /// <summary>空闲路径：校验 → 应用（改 <c>_current</c> / 写 <c>model_change</c> / 改 <c>Status</c> / 发事件 / clamp 档位）。</summary>
    /// <param name="model">目标模型。</param>
    /// <remarks>
    /// <para><b>校验顺序固定</b>（spec §7.6）：解析（目录 + 凭据）→ <c>ModelScope</c> → <c>ModelPolicy.Required</c>。
    /// 不在目录里的模型报「不在目录」比报「不在 scope」更准。</para>
    /// <para><b>先算 clamped 再发事件</b>（Ruling 2）：<c>ModelChanged.EffectiveThinking</c> 必须是新模型下的有效档位，
    /// 而 clamp 分支（<c>clamped != _thinking</c>）用的也是同一个值——先算出来，两处不可能分叉。</para>
    /// <para><b>返回值取应用后的实际档位</b>（<see cref="EffectiveThinking"/>）：若 clamp 生效，它就是降级后的值。</para>
    /// </remarks>
    internal ModelChangeOutcome SetModelNow(ModelRef model)
    {
        var reason = ValidateSetModel(model, out var resolved, out var virtualDef, out var from, out var thinking);
        if (reason is not null)
            return new ModelChangeOutcome(ModelChangeStatus.Rejected, from, model, thinking, reason);

        // 同值：不写 entry、不发事件（pi 的 modelsAreEqual 早退同意；spec §4.6）。
        if (from == model)
            return new ModelChangeOutcome(ModelChangeStatus.AppliedNow, model, model, thinking, null);

        var clamped = virtualDef is not null
            ? VirtualModelRouter.ClampSelectionThinking(thinking, virtualDef)
            : ModelMapping.Clamp(thinking, resolved!);

        lock (_lock) _current = model;

        var entry = _facts.AppendSync(new ModelChangeEntry { Provider = model.Provider, ModelId = model.ModelId });
        if (virtualDef is not null)
        {
            _state.SetModel(model.ModelId, model.Provider, virtualDef.ContextWindow ?? 0);
        }
        else
        {
            _state.SetModel(resolved!.Id, resolved.Provider, resolved.ContextWindow);
            lock (_lock) _lastPhysicalModelId = resolved.Id;
        }

        _events.Publish(AgentSessionEventKind.ModelChanged, new ModelChangedPayload
        {
            From = from,
            To = model,
            EffectiveThinking = clamped,
        });
        _events.Publish(AgentSessionEventKind.EntryAppended, new EntrySummary
        {
            EntryId = entry.Id,
            Kind = EntryKind.ModelChange,
            TimestampUtcTicks = entry.TimestampUtcTicks,
        });

        if (clamped != thinking) ApplyThinking(clamped);

        return new ModelChangeOutcome(ModelChangeStatus.AppliedNow, from, model, EffectiveThinking, null);
    }

    /// <summary>run 中路径：校验 → 写入待应用槽（不应用、不记账、不发事件）。</summary>
    /// <param name="model">目标模型。</param>
    /// <remarks>校验与同值语义与 <see cref="SetModelNow"/> 完全一致：被拒时<b>不碰槽</b>；同值返
    /// <see cref="ModelChangeStatus.AppliedNow"/> 且不碰槽（<c>Queued</c> 调用方也一样）。返回的
    /// <c>EffectiveThinkingLevel</c> 是「在目标模型下将会生效的档位」（<c>Clamp(_thinking, resolved)</c>）。</remarks>
    internal ModelChangeOutcome SetModelQueued(ModelRef model)
    {
        var reason = ValidateSetModel(model, out var resolved, out var virtualDef, out var from, out var thinking);
        if (reason is not null)
            return new ModelChangeOutcome(ModelChangeStatus.Rejected, from, model, thinking, reason);

        if (from == model)
            return new ModelChangeOutcome(ModelChangeStatus.AppliedNow, model, model, thinking, null);

        var clamped = virtualDef is not null
            ? VirtualModelRouter.ClampSelectionThinking(thinking, virtualDef)
            : ModelMapping.Clamp(thinking, resolved!);
        lock (_lock) _pendingModel = model;

        return new ModelChangeOutcome(ModelChangeStatus.Queued, from, model, clamped, null);
    }

    /// <summary>空闲路径：设档位（按当前模型 clamp；同值不写 entry、不发事件）。</summary>
    /// <param name="level">请求的档位。</param>
    /// <returns>实际生效的档位（clamp 后）。</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="level"/> 不是六档之一。</exception>
    internal ThinkingLevel SetThinkingLevelNow(ThinkingLevel level)
    {
        ThrowIfUndefined(level);

        var effective = ClampForSelection(level);
        ThinkingLevel current;
        lock (_lock) current = _thinking;
        if (effective == current) return effective;

        ApplyThinking(effective);
        return effective;
    }

    /// <summary>run 中路径：按当前模型 clamp 后写入待应用槽。</summary>
    /// <param name="level">请求的档位。</param>
    /// <returns>存入槽里的有效档位（clamp 后；边界应用时还会按新模型再 clamp 一次）。</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="level"/> 不是六档之一。</exception>
    internal ThinkingLevel SetThinkingLevelQueued(ThinkingLevel level)
    {
        ThrowIfUndefined(level);

        var effective = ClampForSelection(level);
        lock (_lock) _pendingThinking = effective;
        return effective;
    }

    /// <summary>空闲路径：按 <c>options.Model.OpenToPlayer</c> 合并生成参数（不写 entry、不发事件）。</summary>
    /// <param name="p">玩家请求的值；<c>null</c> 字段 = 不改。</param>
    /// <returns>合并后的生效值。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="p"/> 为 <c>null</c>。</exception>
    internal GenerationParams SetGenerationParamsNow(GenerationParams p)
    {
        if (p is null) throw new ArgumentNullException(nameof(p));

        var effective = MergeWithBaseline(p);
        lock (_lock) _params = effective;
        return effective;
    }

    /// <summary>run 中路径：按 <c>options.Model.OpenToPlayer</c> 合并后写入待应用槽。</summary>
    /// <param name="p">玩家请求的值；<c>null</c> 字段 = 不改。</param>
    /// <returns>合并后存入槽里的值。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="p"/> 为 <c>null</c>。</exception>
    internal GenerationParams SetGenerationParamsQueued(GenerationParams p)
    {
        if (p is null) throw new ArgumentNullException(nameof(p));

        var effective = MergeWithBaseline(p);
        lock (_lock) _pendingParams = effective;
        return effective;
    }

    /// <summary>限定可切换的模型集合（存副本；空 = 不限；不校验模型是否存在，spec §4.6 ④）。</summary>
    /// <param name="scope">模型引用集合；存的是副本，调用方事后再改原数组不影响内部。</param>
    /// <returns>内部存的那份拷贝。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="scope"/> 为 <c>null</c>。</exception>
    internal IReadOnlyList<ModelRef> SetModelScope(IReadOnlyList<ModelRef> scope)
    {
        if (scope is null) throw new ArgumentNullException(nameof(scope));

        var copy = scope.ToArray();
        lock (_lock) _scope = copy;
        _state.SetModelScope(copy);
        return copy;
    }

    /// <summary>全部思考档位（恒六档 <c>Minimal → Max</c>；不因模型而变，也不碰锁，spec §4.6 ⑤）。</summary>
    internal IReadOnlyList<ThinkingLevel> GetAvailableThinkingLevels() => ModelMapping.AllThinkingLevels;

    /// <summary>④ 解析成功后回写当前模型（<b>不记账、不发事件、不改 Status</b>，spec §4.6）。</summary>
    /// <param name="resolved">本轮实际解析出的模型。</param>
    /// <exception cref="ArgumentNullException"><paramref name="resolved"/> 为 <c>null</c>。</exception>
    /// <remarks>新会话（没有 <c>model_change</c> entry、靠 <c>options.Model?.Default</c> 跑起来）第一次 run 之后
    /// <c>_current</c> 就有值了：<c>From</c> / 同值早退 / <c>Policy.Required</c> 的锁家 / 档位 clamp 基准都靠它。</remarks>
    internal void SyncResolved(Model resolved)
    {
        if (resolved is null) throw new ArgumentNullException(nameof(resolved));

        lock (_lock)
        {
            var selectionIsVirtual = _current is ModelRef cur
                && (_models as IVirtualModelPort)?.FindVirtualModel(cur) is not null;
            if (!selectionIsVirtual) _current = new ModelRef(resolved.Provider, resolved.Id);
            _lastPhysicalModelId = resolved.Id;
        }
    }

    /// <summary>路由成功后把 <c>Status.ContextWindow</c> 换成路由物理窗口（Name / Provider 仍保持虚拟选择，spec §4.7）。</summary>
    /// <param name="selection">当前选择（虚拟 ref；写 ModelName / ProviderName）。</param>
    /// <param name="contextWindow">路由物理模型的上下文窗口。</param>
    internal void SetRoutedContextWindow(ModelRef selection, int contextWindow)
        => _state.SetModel(selection.ModelId, selection.Provider, contextWindow);

    /// <summary>边界应用：一次性摘走三槽，按 <b>model → thinking → params</b> 的顺序应用。</summary>
    /// <returns>这次是否有任何变化、应用到的模型（没换/没解析出 = <c>null</c>）、应用后的有效档位。</returns>
    /// <remarks>
    /// <para><b>摘槽与清空在同一把锁里</b>：同槽后写覆盖前写；取出来的这一份就是本次要应用的全部，应用期间新排队的
    /// 控制留给下一次边界（不会丢、也不会被这次混进来）。</para>
    /// <para><b>失败不抛</b>：模型解析不出（目录没有 / 没凭据）时只记一条不带凭据与正文的诊断
    /// （<c>"模型切换未能应用：provider/modelId"</c>），不换状态、不记账、槽照样被消耗（不重放）。</para>
    /// <para><b>写 entry 走 <c>await AppendAsync(..., CancellationToken.None)</c></b>：边界在 run 的异步路径上；
    /// 不用调用方 token 是「写开始就不取消」的口径（spec §4.8-5）。</para>
    /// </remarks>
    internal async Task<PendingApplyOutcome> ApplyPendingAsync()
    {
        ModelRef? pendingModel;
        ThinkingLevel? pendingThinking;
        GenerationParams? pendingParams;

        lock (_lock)
        {
            pendingModel = _pendingModel;
            pendingThinking = _pendingThinking;
            pendingParams = _pendingParams;
            _pendingModel = null;
            _pendingThinking = null;
            _pendingParams = null;
        }

        var changed = false;
        Model? appliedModel = null;

        // ① model —— 先换模型，后面的 thinking 才能按新模型 clamp。
        if (pendingModel is ModelRef model)
        {
            var resolved = _models?.Resolve(model);
            VirtualModelDefinition? virtualDef = null;
            if (resolved is null) virtualDef = (_models as IVirtualModelPort)?.FindVirtualModel(model);

            if (resolved is null && virtualDef is null)
            {
                _facts.ReportDiagnostic("模型切换未能应用：" + model.ToDisplayString());
            }
            else
            {
                await ApplyModelAsync(model, resolved, virtualDef).ConfigureAwait(false);
                changed = true;
                appliedModel = resolved;   // 虚拟选择：null（调用方据 selection 路由；Task 8）
            }
        }

        // ② thinking —— 若排队了以它为准，再按（可能已经换过的）当前模型 clamp。
        if (pendingThinking is ThinkingLevel level)
        {
            var effective = ClampForSelection(level);
            if (effective != EffectiveThinking)
            {
                await ApplyThinkingAsync(effective).ConfigureAwait(false);
                changed = true;
            }
        }

        // ③ params —— 不记账、不发事件（23 附三 §五）。
        if (pendingParams is GenerationParams p)
        {
            lock (_lock) _params = p;
            changed = true;
        }

        return new PendingApplyOutcome(changed, appliedModel, EffectiveThinking);
    }

    /// <summary>把当前生成参数叠到一次流的选项上（<b>只覆盖已设置的字段</b>；不 exit 参数）。</summary>
    /// <param name="options">调用方给的流选项（原对象不被改）。</param>
    /// <returns>叠加后的新选项。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> 为 <c>null</c>。</exception>
    /// <remarks>
    /// <para><b>TopP / Stop 走 <c>SamplingParams</c></b>：<c>StreamOptions</c> 只有 <c>MaxTokens</c> / <c>Temperature</c>
    /// 两个命名属性，<c>top_p</c> / <c>stop</c> 用 provider 的裸参数名写进 JSON（与 <c>Ai</c> 的
    /// <c>ResolveSamplingParams</c> 同口径，spec §4.8 ⑦）。</para>
    /// <para><b>深拷再写</b>：调用方手里那份 <c>SamplingParams</c> 可能还要复用（重试/预热），就地改会串味。</para>
    /// <para><b>null 的字段不动原值</b>：没设置就原样返回（<c>with</c> 只在有字段要写时才做）。</para>
    /// </remarks>
    internal SimpleStreamOptions ApplyParamsTo(SimpleStreamOptions options)
    {
        if (options is null) throw new ArgumentNullException(nameof(options));

        GenerationParams p;
        lock (_lock) p = _params;

        if (p.MaxOutputTokens is int maxTokens)
            options = options with { MaxTokens = maxTokens };

        if (p.Temperature is float temperature)
            options = options with { Temperature = (double)temperature };

        if (p.TopP is not null || p.Stop is not null)
        {
            var sampling = options.SamplingParams?.DeepClone() as JsonObject ?? new JsonObject();

            if (p.TopP is float topP)
                sampling["top_p"] = (double)topP;

            if (p.Stop is not null)
            {
                var stop = new JsonArray();
                foreach (var item in p.Stop) stop.Add((JsonNode)item);
                sampling["stop"] = stop;
            }

            options = options with { SamplingParams = sampling };
        }

        return options;
    }

    /// <summary>空闲路径的档位应用：改 <c>_thinking</c> → 写 <c>thinking_level_change</c>（小写线上名）→ 改 <c>Status</c> → 发事件。</summary>
    private void ApplyThinking(ThinkingLevel level)
    {
        lock (_lock) _thinking = level;

        var entry = _facts.AppendSync(new ThinkingLevelChangeEntry { ThinkingLevel = ModelMapping.WireOf(level) });
        _state.SetThinkingLevel(level);

        _events.Publish(AgentSessionEventKind.ThinkingChanged, new ThinkingChangedPayload { Level = level });
        _events.Publish(AgentSessionEventKind.EntryAppended, new EntrySummary
        {
            EntryId = entry.Id,
            Kind = EntryKind.ThinkingLevelChange,
            TimestampUtcTicks = entry.TimestampUtcTicks,
        });
    }

    /// <summary>边界路径的模型应用：与 <c>SetModelNow</c> 同序，写 entry 走 <c>await AppendAsync(..., CancellationToken.None)</c>。</summary>
    /// <param name="model">目标选择（物理或虚拟 ref）。</param>
    /// <param name="resolved">物理模型；虚拟选择时为 <c>null</c>。</param>
    /// <param name="def">虚拟定义；物理选择时为 <c>null</c>。</param>
    private async Task ApplyModelAsync(ModelRef model, Model? resolved, VirtualModelDefinition? def)
    {
        ModelRef? from;
        ThinkingLevel thinking;
        lock (_lock)
        {
            from = _current;
            thinking = _thinking;
        }

        var clamped = def is not null
            ? VirtualModelRouter.ClampSelectionThinking(thinking, def)
            : ModelMapping.Clamp(thinking, resolved!);

        lock (_lock) _current = model;

        var entry = await _facts.AppendAsync(
            new ModelChangeEntry { Provider = model.Provider, ModelId = model.ModelId },
            CancellationToken.None).ConfigureAwait(false);

        if (def is not null)
        {
            _state.SetModel(model.ModelId, model.Provider, def.ContextWindow ?? 0);
        }
        else
        {
            _state.SetModel(resolved!.Id, resolved.Provider, resolved.ContextWindow);
            lock (_lock) _lastPhysicalModelId = resolved.Id;
        }
        _events.Publish(AgentSessionEventKind.ModelChanged, new ModelChangedPayload
        {
            From = from,
            To = model,
            EffectiveThinking = clamped,
        });
        _events.Publish(AgentSessionEventKind.EntryAppended, new EntrySummary
        {
            EntryId = entry.Id,
            Kind = EntryKind.ModelChange,
            TimestampUtcTicks = entry.TimestampUtcTicks,
        });

        if (clamped != thinking) await ApplyThinkingAsync(clamped).ConfigureAwait(false);
    }

    /// <summary>边界路径的档位应用：与 <c>ApplyThinking</c> 同序，写 entry 走 <c>await AppendAsync(..., CancellationToken.None)</c>。</summary>
    private async Task ApplyThinkingAsync(ThinkingLevel level)
    {
        lock (_lock) _thinking = level;

        var entry = await _facts.AppendAsync(
            new ThinkingLevelChangeEntry { ThinkingLevel = ModelMapping.WireOf(level) },
            CancellationToken.None).ConfigureAwait(false);

        _state.SetThinkingLevel(level);
        _events.Publish(AgentSessionEventKind.ThinkingChanged, new ThinkingChangedPayload { Level = level });
        _events.Publish(AgentSessionEventKind.EntryAppended, new EntrySummary
        {
            EntryId = entry.Id,
            Kind = EntryKind.ThinkingLevelChange,
            TimestampUtcTicks = entry.TimestampUtcTicks,
        });
    }

    /// <summary><c>SetModel*</c> 的三条校验（解析 → scope → Required 锁家）；通过返回 <c>null</c>。</summary>
    /// <remarks>
    /// <para>校验只读、无副作用——失败时槽、索引、状态、事件队列都原样。</para>
    /// <para>P5.9 起 <see cref="_models"/>.Resolve 为 <c>null</c> 时再查虚拟注册表：命中虚拟定义即合法选择（<paramref name="resolved"/> 为
    /// <c>null</c>、<paramref name="virtualDef"/> 非 <c>null</c>）；两处都没有才是 <see cref="RejectNotResolved"/>。
    /// scope 与 <c>ModelPolicy.Required</c> 对虚拟 ref 按 <see cref="ModelRef"/> / provider 同口径。</para>
    /// </remarks>
    private string? ValidateSetModel(
        ModelRef model, out Model? resolved, out VirtualModelDefinition? virtualDef, out ModelRef? from, out ThinkingLevel thinking)
    {
        resolved = _models?.Resolve(model);
        virtualDef = null;
        if (resolved is null) virtualDef = (_models as IVirtualModelPort)?.FindVirtualModel(model);

        ModelRef[] scope;
        lock (_lock)
        {
            from = _current;
            thinking = _thinking;
            scope = _scope;
        }

        if (resolved is null && virtualDef is null) return RejectNotResolved;
        if (scope.Length > 0 && !scope.Contains(model)) return RejectOutsideScope;

        // 锁家 = mod 指定的默认 provider；没指定 Default 时以当前模型的 provider 为准（spec §7.6）。
        var lockProvider = _options.Model?.Default?.Provider ?? from?.Provider;
        if (_options.Model?.Policy == ModelPolicy.Required && model.Provider != lockProvider) return RejectLockedProvider;

        return null;
    }

    /// <summary>按当前选择 clamp 档位：虚拟选择按 <see cref="VirtualModelDefinition.ThinkingLevels"/>；物理选择按当前物理模型能力。</summary>
    /// <param name="level">请求的档位。</param>
    /// <returns>clamp 后的有效档位。</returns>
    private ThinkingLevel ClampForSelection(ThinkingLevel level)
    {
        ModelRef? current;
        lock (_lock) current = _current;

        if (current is ModelRef cur && (_models as IVirtualModelPort)?.FindVirtualModel(cur) is { } def)
            return VirtualModelRouter.ClampSelectionThinking(level, def);

        return ModelMapping.Clamp(level, ResolveCurrent());
    }

    /// <summary>当前模型解析成可跑的 <see cref="Model"/>（<c>_current == null</c> 或没有端口 → <c>null</c>）。</summary>
    private Model? ResolveCurrent()
    {
        ModelRef? current;
        lock (_lock) current = _current;

        return current is null ? null : _models?.Resolve(current);
    }

    /// <summary>按 mask 合并生成参数：mask 含该位且 <paramref name="p"/> 该字段非 null 才取 p，否则取基线（spec §7.5）。</summary>
    /// <remarks><c>p</c> 的 <c>null</c> 表示「不指定」，不能借它清基线——要清只能连基线一起换。</remarks>
    private GenerationParams MergeWithBaseline(GenerationParams p)
    {
        GenerationParams baseline;
        lock (_lock) baseline = _params;

        var mask = _options.Model?.OpenToPlayer ?? ParamMask.None;
        return new GenerationParams(
            (mask & ParamMask.MaxOutputTokens) != 0 && p.MaxOutputTokens is not null ? p.MaxOutputTokens : baseline.MaxOutputTokens,
            (mask & ParamMask.Temperature) != 0 && p.Temperature is not null ? p.Temperature : baseline.Temperature,
            (mask & ParamMask.TopP) != 0 && p.TopP is not null ? p.TopP : baseline.TopP,
            (mask & ParamMask.Stop) != 0 && p.Stop is not null ? p.Stop : baseline.Stop);
    }

    /// <summary>未定义的枚举值直接抛（<c>ThinkingLevel</c> 只有六档，<c>ModelMapping.WireOf</c> 同口径）。</summary>
    private static void ThrowIfUndefined(ThinkingLevel level)
    {
        switch (level)
        {
            case ThinkingLevel.Minimal:
            case ThinkingLevel.Low:
            case ThinkingLevel.Medium:
            case ThinkingLevel.High:
            case ThinkingLevel.XHigh:
            case ThinkingLevel.Max:
                return;
            default:
                throw new ArgumentOutOfRangeException(nameof(level), level, "未知的思考档位。");
        }
    }
}

/// <summary><see cref="ModelController.ApplyPendingAsync"/> 的结果：这次边界有没有变化、应用到的模型、应用后的有效档位。</summary>
/// <param name="Changed">本次是否应用了任何槽（<c>false</c> = 三槽全空，或排队的模型解析失败）。</param>
/// <param name="Model">本次应用到的已解析模型；没换模型 / 解析失败 / 虚拟选择时为 <c>null</c>（调用方据此决定要不要换请求的模型）。</param>
/// <param name="Thinking">应用后的有效档位（锁内读的 <c>EffectiveThinking</c>）。</param>
internal sealed record PendingApplyOutcome(bool Changed, Model? Model, ThinkingLevel Thinking);

/// <summary><see cref="ModelController.ResolveDirectModelAsync"/> 的结果：可直接发请求的物理模型 + 档位（spec §4.7 的 Direct 路由）。</summary>
/// <param name="Model">物理模型；物理选择解析不出时为 <c>null</c>（调用方按既有「no model available」路径处理）。</param>
/// <param name="Thinking">档位（虚拟选择下是按路由物理模型 clamp 后的档位；物理选择下是当前有效档位）。</param>
internal sealed record DirectModelResolution(Model? Model, ThinkingLevel Thinking);
