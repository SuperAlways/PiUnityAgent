using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Agent;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Host.Assembly;

// 六步里的第 ⑥ 步（18 §二）：扩展注册面的真实落点（P5.7；spec §4.3–§4.12、§4.15）。
// 本类持有全部扩展态（记录 / 模板 / 命令 / 冲突诊断 / 6 条拦截链 / R16 策略占位），ExtensionHost 只是每次
// InitializeAsync 的短命窗口（35 §7.2）。共享状态一律由 _lock 护；锁内不 await、不调外部回调、不 Publish；
// _context.InvalidateCatalog() 只在锁外调（锁序固定为 ContextAssembler → ExtensionRegistry）。

/// <summary>扩展注册表（<c>35</c> §七 / P5.7 spec §4.3–§4.12）：8 个注册面、事务式注册、6 条拦截链、3 个原语、目录贡献与 Reload。</summary>
/// <remarks>
/// <para><b>短命契约</b>（<c>35</c> §7.2）：<see cref="RegisterAsync"/> 给每个扩展造一个
/// <see cref="ExtensionHost"/> 窗口；<c>InitializeAsync</c> 返回后窗口关闭，8 个 <c>Register*</c> 抛
/// <see cref="ObjectDisposedException"/>（点名 <see cref="IExtensionHost"/>）；<c>On</c> / 6 个 <c>OnXxx</c> /
/// 3 个原语 / <see cref="Status"/> 不判窗口关闭，只受注册表本身的销毁状态约束（<see cref="ThrowIfDisposed"/>）。</para>
/// <para><b>事务</b>：<see cref="RegisterAsync"/> 持 <c>_registerGate</c> 与 <see cref="AgentLoop"/> 的注册租约串行执行；
/// 8 个注册面与 <c>On</c> / 6 个 <c>OnXxx</c> 每成功一次就往 <see cref="ExtensionRecord.Undo"/> 压一条撤销闭包，
/// 初始化抛异常时逆序执行并吞掉撤销异常，再尽力释放失败的扩展（原异常原样上抛）。</para>
/// <para><b>并发</b>：共享状态全在 <c>_lock</c> 内读写；锁内只做集合操作与换引用，不 <c>await</c>、不调外部提供的回调、
/// 不 <c>Publish</c>；<c>_context.InvalidateCatalog()</c> 一律在 <c>_lock</c> 外调（锁序：
/// <see cref="ContextAssembler"/> 的目录锁 → 本类的 <c>_lock</c>，反向不成立）。</para>
/// <para><b>销毁</b>：<see cref="Dispose"/> 幂等；锁内取快照并清表，锁外逆序同步等完每个扩展的
/// <see cref="IExtension.DisposeAsync"/>，后续扩展照常调完，第一个异常最后原样重抛。
/// <b>不置空依赖字段</b>（与 <see cref="ToolRegistry.Dispose"/> 同口径）：清空只会把还在飞的调用变成 NRE。</para>
/// </remarks>
internal sealed class ExtensionRegistry : IDisposable
{
    private readonly SessionFacts _facts;
    private readonly SessionState _state;
    private readonly ContextAssembler _context;
    private readonly ToolRegistry _tools;
    private readonly EventDispatcher _events;
    private readonly AgentLoop _loop;
    private readonly ModelRuntime? _models;

    /// <summary>护全部共享状态：记录 / 模板 / 命令 / 冲突诊断 / 6 条链 / R16 占位 / 各自的 Undo 列表 / ToolCount。</summary>
    private readonly object _lock = new object();

    /// <summary>注册串行门：同一时刻只允许一个 <see cref="RegisterAsync"/> 在跑（含它的注册租约）。</summary>
    private readonly SemaphoreSlim _registerGate = new SemaphoreSlim(1, 1);

    /// <summary>销毁标记。写者在 <c>_lock</c> 内，读侧（<see cref="ThrowIfDisposed"/>）在锁外——<c>volatile</c> 保证可见。</summary>
    private volatile bool _disposed;

    private readonly List<ExtensionRecord> _records = new List<ExtensionRecord>();
    private readonly List<IPromptTemplate> _templates = new List<IPromptTemplate>();
    private readonly List<CommandDefinition> _commands = new List<CommandDefinition>();
    private readonly List<ResourceDiagnostic> _conflictDiagnostics = new List<ResourceDiagnostic>();

    private readonly List<Func<BeforeToolCallContext, CancellationToken, ValueTask<BeforeToolCallResult?>>> _beforeToolCall =
        new List<Func<BeforeToolCallContext, CancellationToken, ValueTask<BeforeToolCallResult?>>>();
    private readonly List<Func<AfterToolCallContext, CancellationToken, ValueTask<AfterToolCallResult?>>> _afterToolCall =
        new List<Func<AfterToolCallContext, CancellationToken, ValueTask<AfterToolCallResult?>>>();
    private readonly List<Func<PrepareRequestContext, CancellationToken, ValueTask<ModelThinkingLevel?>>> _thinkingLevelSelect =
        new List<Func<PrepareRequestContext, CancellationToken, ValueTask<ModelThinkingLevel?>>>();
    private readonly List<Func<CompactProposal, CancellationToken, ValueTask<CompactDecision>>> _beforeCompact =
        new List<Func<CompactProposal, CancellationToken, ValueTask<CompactDecision>>>();
    private readonly List<Func<NavigateProposal, CancellationToken, ValueTask<NavigateDecision>>> _beforeNavigate =
        new List<Func<NavigateProposal, CancellationToken, ValueTask<NavigateDecision>>>();
    private readonly List<Func<CacheWarmingDecisionEvent, CacheWarmingDecisionEventResult>> _cacheWarmingDecision =
        new List<Func<CacheWarmingDecisionEvent, CacheWarmingDecisionEventResult>>();

    /// <summary>R16 策略是否已被占用（「至多一个」；<c>_lock</c> 内读写；撤销时清回 <c>false</c>）。</summary>
    private bool _hasRepeatPolicy;

    /// <summary>建一个空的扩展注册表：只存引用，不解引用（<paramref name="models"/> 可为 <c>null</c>）。</summary>
    /// <param name="facts">事实底座（诊断、自定义条目、注入消息的落点）。</param>
    /// <param name="state">会话运行态（<see cref="Status"/> 与 <c>ResourceErrorCount</c> 的落点）。</param>
    /// <param name="context">上下文装配件（分段注册与目录贡献的落点）。</param>
    /// <param name="tools">工具册（扩展工具的注册与 Guard 链的落点）。</param>
    /// <param name="events">事件分发器（扩展订阅 <see cref="Subscribe"/> 与注入事件的落点）。</param>
    /// <param name="loop">循环（注册租约、压缩策略、R16 策略的落点）。</param>
    /// <param name="models">模型运行时（虚拟模型路由的落点）；<c>null</c> = 没有，注册虚拟模型抛 <see cref="InvalidOperationException"/>。</param>
    internal ExtensionRegistry(
        SessionFacts facts,
        SessionState state,
        ContextAssembler context,
        ToolRegistry tools,
        EventDispatcher events,
        AgentLoop loop,
        ModelRuntime? models = null)
    {
        _facts = facts ?? throw new ArgumentNullException(nameof(facts));
        _state = state ?? throw new ArgumentNullException(nameof(state));
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _tools = tools ?? throw new ArgumentNullException(nameof(tools));
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _loop = loop ?? throw new ArgumentNullException(nameof(loop));
        _models = models;
    }

    // ═══════════════════════════════════════════════════════════════════
    // 事务注册
    // ═══════════════════════════════════════════════════════════════════

    /// <summary>注册一个扩展（<c>35</c> §7.2）：串行、持注册租约、失败回滚并尽力释放；成功后并入记录与目录。</summary>
    /// <param name="extension">要初始化的扩展。</param>
    /// <param name="ct">取消：传入门与 <see cref="IExtension.InitializeAsync"/>。</param>
    /// <remarks>
    /// <para><b>顺序</b>：参数 / 取消 / 销毁校验 → <c>_registerGate</c> → <see cref="AgentLoop.WaitRegistrationLeaseAsync"/>
    /// → 造 <see cref="ExtensionRecord"/> 与 <see cref="ExtensionHost"/> 窗口 → <c>InitializeAsync</c>。</para>
    /// <para><b>失败</b>：窗口关闭 + 逆序执行已压的撤销闭包（每条吞异常）+ 尽力 <see cref="IExtension.DisposeAsync"/>
    /// + 原异常原样上抛（不改类型、不换堆栈）。</para>
    /// <para><b>成功</b>：窗口关闭；锁内若注册表已销毁则在锁外回滚 + 释放并抛 <see cref="ObjectDisposedException"/>；
    /// 否则清空撤销列表、把记录并入 <c>_records</c>，最后在锁外让目录缓存失效。</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="extension"/> 为 <c>null</c>。</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> 已取消。</exception>
    /// <exception cref="ObjectDisposedException">注册表已销毁（或等待期间被销毁）。</exception>
    internal async Task RegisterAsync(IExtension extension, CancellationToken ct)
    {
        if (extension is null) throw new ArgumentNullException(nameof(extension));
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        // 重入守卫（D-353）：run / 压缩 / 导航 / 注册事务内的异步流里，会话门在调用方手里——等门（或等
        // _registerGate）会自锁，当场抛。放在等 _registerGate 之前，InitializeAsync 里的嵌套 RegisterAsync 也被拦下。
        if (_loop.IsGateReentrant)
            throw new InvalidOperationException("不能在 run 内注册扩展（门在 run 手里，等门会自锁）");

        await _registerGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var heldLease = false;
            try
            {
                using (await _loop.WaitRegistrationLeaseAsync(ct).ConfigureAwait(false))
                {
                    heldLease = true;

                    // 注册事务自身也计入持门深度（D-353）：必须放在 WaitRegistrationLeaseAsync 之后（那一步保留
                    // _runDepth > 0 的 run 内检查）；与 finally 的 −1 成对，覆盖整个 InitializeAsync / 回滚 / 释放。
                    _loop.EnterGateDepth();
                    try
                    {
                        var record = new ExtensionRecord(extension);
                        lock (_lock) record.DiagnosticBase = _conflictDiagnostics.Count;
                        var window = new ExtensionHost(this, record);
                        try
                        {
                            try
                            {
                                await extension.InitializeAsync(window, ct).ConfigureAwait(false);
                            }
                            catch
                            {
                                window.Close();
                                Rollback(record);
                                BestEffortDispose(extension);
                                throw;
                            }

                            window.Close();

                            bool disposed;
                            lock (_lock)
                            {
                                disposed = _disposed;
                                if (!disposed)
                                {
                                    record.Undo.Clear();
                                    _records.Add(record);
                                }
                            }

                            if (disposed)
                            {
                                Rollback(record);
                                BestEffortDispose(extension);
                                throw new ObjectDisposedException(nameof(ExtensionRegistry));
                            }

                            _context.InvalidateCatalog();
                        }
                        finally
                        {
                            window.Close();
                        }
                    }
                    finally
                    {
                        try
                        {
                            // 注入排队（P5.8 spec §4.6 + Finding 3）：注册期间（持门）排队的 custom_message 在释放注册租约
                            // （放门）前按序落盘，避免永远滞留在 _pendingInjected 里（否则 PendingMessageCount 非 0、IsIdle 恒假）。
                            // flush 失败吞掉记诊断：不盖过 InitializeAsync 的原始异常，也不阻断租约释放 / 放门后的 Pump。
                            await _loop.FlushPendingInjectedQuietAsync().ConfigureAwait(false);
                        }
                        finally
                        {
                            _loop.ExitGateDepth();
                        }
                    }
                }
            }
            finally
            {
                // 放门之后才起「待起一轮」的后台 run（Pump 内部判 _opened：装配期保留给 MarkOpened）。
                if (heldLease) _loop.PumpInjectedTurns();
            }
        }
        finally
        {
            _registerGate.Release();
        }
    }

    /// <summary>逆序执行并清空一条记录的撤销闭包（锁内取快照并清空，锁外执行；每条异常吞掉）。</summary>
    /// <remarks>同时把本次注册期间记下的冲突诊断（重名命令 / 模板、虚拟模型撞物理名）截断回
    /// <see cref="ExtensionRecord.DiagnosticBase"/>（D-355）：失败扩展的诊断不残留进目录。</remarks>
    private void Rollback(ExtensionRecord record)
    {
        List<Action> undo;
        bool diagnosticsTrimmed = false;
        lock (_lock)
        {
            undo = new List<Action>(record.Undo);
            record.Undo.Clear();

            if (_conflictDiagnostics.Count > record.DiagnosticBase)
            {
                _conflictDiagnostics.RemoveRange(record.DiagnosticBase, _conflictDiagnostics.Count - record.DiagnosticBase);
                diagnosticsTrimmed = true;
            }
        }

        // 冲突路径当时已 InvalidateCatalog；若注册期间目录被重新读过，这里再失效一次保证下次读不到残留诊断。
        if (diagnosticsTrimmed) _context.InvalidateCatalog();

        for (var i = undo.Count - 1; i >= 0; i--)
        {
            try
            {
                undo[i]();
            }
            catch
            {
                // 回滚是尽力而为：单条撤销失败不能挡住其余撤销，也不能盖过原异常。
            }
        }
    }

    /// <summary>尽力同步等完扩展的 <see cref="IExtension.DisposeAsync"/>（异常吞掉）。</summary>
    private static void BestEffortDispose(IExtension extension)
    {
        try
        {
            var vt = extension.DisposeAsync();
            if (!vt.IsCompletedSuccessfully) vt.AsTask().GetAwaiter().GetResult();
        }
        catch
        {
            // 失败路径上的释放只是收尾，不能盖过原异常。
        }
    }

    // ═══════════════════════════════════════════════════════════════════
    // 注册面 · 8 个
    // ═══════════════════════════════════════════════════════════════════

    /// <summary>注册一个扩展工具（<c>ToolSource.Extension</c>，来源名 = 扩展名）；成功压 undo 并让目录失效。</summary>
    /// <exception cref="ArgumentNullException"><paramref name="tool"/> 为 <c>null</c>。</exception>
    /// <exception cref="ArgumentException"><paramref name="tool"/> 的 <see cref="ITool.Name"/> 为空。</exception>
    /// <exception cref="ObjectDisposedException">注册表已销毁。</exception>
    internal void RegisterTool(ExtensionRecord record, ITool tool, bool defaultActive)
    {
        if (tool is null) throw new ArgumentNullException(nameof(tool));
        if (string.IsNullOrEmpty(tool.Name)) throw new ArgumentException("工具名不能为空", nameof(tool));
        ThrowIfDisposed();

        var undo = _tools.AddTool(tool, ToolSource.Extension, record.Name, defaultActive);
        lock (_lock)
        {
            record.Undo.Add(() =>
            {
                undo();
                lock (_lock) record.ToolCount--;
            });
            record.ToolCount++;
        }

        _context.InvalidateCatalog();
    }

    /// <summary>把一个护栏追加到 Guard 链尾（构造期 options 的护栏之后）；成功压 undo。</summary>
    /// <exception cref="ArgumentNullException"><paramref name="guard"/> 为 <c>null</c>。</exception>
    /// <exception cref="ObjectDisposedException">注册表已销毁。</exception>
    internal void RegisterToolGuard(ExtensionRecord record, IToolGuard guard)
    {
        if (guard is null) throw new ArgumentNullException(nameof(guard));
        ThrowIfDisposed();

        var undo = _tools.AddGuard(guard);
        lock (_lock) record.Undo.Add(undo);
    }

    /// <summary>注册一个提示词模板；同名（Ordinal）先注册者胜并记一条冲突诊断（不进表、不压 undo）。</summary>
    /// <exception cref="ArgumentNullException"><paramref name="template"/> 为 <c>null</c>。</exception>
    /// <exception cref="ArgumentException"><paramref name="template"/> 的 <see cref="IPromptTemplate.Name"/> 为空。</exception>
    /// <exception cref="ObjectDisposedException">注册表已销毁。</exception>
    internal void RegisterPromptTemplate(ExtensionRecord record, IPromptTemplate template)
    {
        if (template is null) throw new ArgumentNullException(nameof(template));
        if (string.IsNullOrEmpty(template.Name)) throw new ArgumentException("提示词模板名不能为空", nameof(template));
        ThrowIfDisposed();

        lock (_lock)
        {
            var duplicate = false;
            for (var i = 0; i < _templates.Count; i++)
            {
                if (!string.Equals(_templates[i].Name, template.Name, StringComparison.Ordinal)) continue;
                duplicate = true;
                break;
            }

            if (duplicate)
            {
                _conflictDiagnostics.Add(new ResourceDiagnostic(
                    string.Empty,
                    "提示词模板重名已忽略：" + template.Name + "（先注册者胜）",
                    DiagnosticSeverity.Warning));
            }
            else
            {
                _templates.Add(template);
                record.Undo.Add(() => { lock (_lock) RemoveSameInstance(_templates, template); });
            }
        }

        // 冲突也改了诊断栏：目录引用要换，下一次 GetCatalogAsync 才看得到新诊断。
        _context.InvalidateCatalog();
    }

    /// <summary>注册一个处理型命令；同名（Ordinal）先注册者胜并记一条冲突诊断（不进表、不压 undo）。</summary>
    /// <exception cref="ArgumentNullException"><paramref name="command"/> 为 <c>null</c>。</exception>
    /// <exception cref="ArgumentException"><paramref name="command"/> 的名称为空或 <see cref="CommandDefinition.Handler"/> 为 <c>null</c>。</exception>
    /// <exception cref="ObjectDisposedException">注册表已销毁。</exception>
    internal void RegisterCommand(ExtensionRecord record, CommandDefinition command)
    {
        if (command is null) throw new ArgumentNullException(nameof(command));
        if (string.IsNullOrEmpty(command.Name)) throw new ArgumentException("命令名不能为空", nameof(command));
        if (command.Handler is null) throw new ArgumentException("命令 Handler 不能为 null", nameof(command));
        ThrowIfDisposed();

        lock (_lock)
        {
            var duplicate = false;
            for (var i = 0; i < _commands.Count; i++)
            {
                if (!string.Equals(_commands[i].Name, command.Name, StringComparison.Ordinal)) continue;
                duplicate = true;
                break;
            }

            if (duplicate)
            {
                _conflictDiagnostics.Add(new ResourceDiagnostic(
                    string.Empty,
                    "命令重名已忽略：" + command.Name + "（先注册者胜）",
                    DiagnosticSeverity.Warning));
            }
            else
            {
                _commands.Add(command);
                record.Undo.Add(() => { lock (_lock) RemoveSameInstance(_commands, command); });
            }
        }

        // 冲突也改了诊断栏：目录引用要换，下一次 GetCatalogAsync 才看得到新诊断。
        _context.InvalidateCatalog();
    }

    /// <summary>注册一个上下文分段（只加不改；同名由 <see cref="ContextAssembler.AddSection"/> 原位覆盖）；成功压整体恢复快照的 undo。</summary>
    /// <exception cref="ArgumentNullException"><paramref name="section"/> 为 <c>null</c>。</exception>
    /// <exception cref="ObjectDisposedException">注册表已销毁。</exception>
    internal void RegisterContextSection(ExtensionRecord record, IContextSection section)
    {
        if (section is null) throw new ArgumentNullException(nameof(section));
        ThrowIfDisposed();

        var snapshot = _context.Sections;
        _context.AddSection(section);
        lock (_lock) record.Undo.Add(() => _context.RestoreSections(snapshot));
    }

    /// <summary>注册一个压缩策略（后注册者生效）；成功压恢复前一个策略的 undo。</summary>
    /// <exception cref="ArgumentNullException"><paramref name="strategy"/> 为 <c>null</c>。</exception>
    /// <exception cref="ObjectDisposedException">注册表或循环已销毁。</exception>
    internal void RegisterCompactionStrategy(ExtensionRecord record, ICompactionStrategy strategy)
    {
        if (strategy is null) throw new ArgumentNullException(nameof(strategy));
        ThrowIfDisposed();

        var previous = _loop.Compactor.CurrentStrategy;
        _loop.Compactor.SetStrategy(strategy);
        lock (_lock) record.Undo.Add(() => _loop.Compactor.SetStrategy(previous));
    }

    /// <summary>注册一个虚拟模型路由；与物理模型撞名时忽略并记冲突诊断（不压 undo）。</summary>
    /// <exception cref="ArgumentNullException"><paramref name="definition"/> 为 <c>null</c>。</exception>
    /// <exception cref="InvalidOperationException">没有注入 <see cref="ModelRuntime"/>。</exception>
    /// <exception cref="ArgumentException">定义不合法（由 <see cref="ModelRuntime.AddVirtualModel"/> 抛）。</exception>
    /// <exception cref="ObjectDisposedException">注册表已销毁。</exception>
    internal void RegisterModelRouter(ExtensionRecord record, VirtualModelDefinition definition)
    {
        if (definition is null) throw new ArgumentNullException(nameof(definition));
        ThrowIfDisposed();
        if (_models is null) throw new InvalidOperationException("没有 ModelRuntime 可注册虚拟模型");

        var added = _models.AddVirtualModel(definition);   // AE 让它冒泡
        if (!added)
        {
            lock (_lock)
            {
                _conflictDiagnostics.Add(new ResourceDiagnostic(
                    string.Empty,
                    "虚拟模型与物理模型重名已忽略：" + definition.Provider + "/" + definition.Id,
                    DiagnosticSeverity.Warning));
            }

            // 冲突诊断进了目录贡献：让目录缓存失效（与命令 / 模板重名同口径）。
            _context.InvalidateCatalog();
            return;
        }

        lock (_lock) record.Undo.Add(() => _models.RemoveVirtualModel(definition));
    }

    /// <summary>注册精确重复调用策略（<b>至多一个</b>）；换到 <see cref="AgentLoop.Repeat"/>，成功压恢复默认策略的 undo。</summary>
    /// <exception cref="ArgumentNullException"><paramref name="policy"/> 为 <c>null</c>。</exception>
    /// <exception cref="InvalidOperationException">已经注册过一个策略。</exception>
    /// <exception cref="ObjectDisposedException">注册表或循环已销毁。</exception>
    internal void RegisterExactToolRepeatPolicy(ExtensionRecord record, IExactToolRepeatPolicy policy)
    {
        if (policy is null) throw new ArgumentNullException(nameof(policy));
        ThrowIfDisposed();

        var repeat = _loop.Repeat;   // 先取（loop 已销毁在此抛），再占位
        lock (_lock)
        {
            if (_hasRepeatPolicy) throw new InvalidOperationException("RegisterExactToolRepeatPolicy 至多一个");
            _hasRepeatPolicy = true;
        }

        repeat.SetPolicy(policy);
        lock (_lock)
        {
            record.Undo.Add(() =>
            {
                repeat.SetPolicy(null);
                lock (_lock) _hasRepeatPolicy = false;
            });
        }
    }

    // ═══════════════════════════════════════════════════════════════════
    // 订阅 + 6 条拦截链注册
    // ═══════════════════════════════════════════════════════════════════

    /// <summary>订阅一类事件（<c>isExtension: true</c>，供 <see cref="HasHandlers"/> 判据）；成功压退订 undo。</summary>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> 为 <c>null</c>。</exception>
    /// <exception cref="ObjectDisposedException">注册表或事件分发器已销毁。</exception>
    internal IDisposable Subscribe(ExtensionRecord record, AgentSessionEventKind kind, Action<AgentSessionEvent> handler)
    {
        if (handler is null) throw new ArgumentNullException(nameof(handler));
        ThrowIfDisposed();

        var handle = _events.Subscribe(handler, new[] { kind }, isExtension: true);
        lock (_lock) record.Undo.Add(handle.Dispose);
        return handle;
    }

    /// <summary>注册工具执行前拦截（阻断型；按注册顺序串行，任一 <c>Block</c> 即短路）。</summary>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> 为 <c>null</c>。</exception>
    /// <exception cref="ObjectDisposedException">注册表已销毁。</exception>
    internal IDisposable RegisterBeforeToolCall(
        ExtensionRecord record,
        Func<BeforeToolCallContext, CancellationToken, ValueTask<BeforeToolCallResult?>> handler)
    {
        if (handler is null) throw new ArgumentNullException(nameof(handler));
        ThrowIfDisposed();

        lock (_lock)
        {
            _beforeToolCall.Add(handler);
            record.Undo.Add(() => { lock (_lock) _beforeToolCall.Remove(handler); });
        }

        return new ChainHandle<Func<BeforeToolCallContext, CancellationToken, ValueTask<BeforeToolCallResult?>>>(_lock, _beforeToolCall, handler);
    }

    /// <summary>注册工具执行后改写拦截（改写型；按注册顺序接力）。</summary>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> 为 <c>null</c>。</exception>
    /// <exception cref="ObjectDisposedException">注册表已销毁。</exception>
    internal IDisposable RegisterAfterToolCall(
        ExtensionRecord record,
        Func<AfterToolCallContext, CancellationToken, ValueTask<AfterToolCallResult?>> handler)
    {
        if (handler is null) throw new ArgumentNullException(nameof(handler));
        ThrowIfDisposed();

        lock (_lock)
        {
            _afterToolCall.Add(handler);
            record.Undo.Add(() => { lock (_lock) _afterToolCall.Remove(handler); });
        }

        return new ChainHandle<Func<AfterToolCallContext, CancellationToken, ValueTask<AfterToolCallResult?>>>(_lock, _afterToolCall, handler);
    }

    /// <summary>注册思考档位选择拦截（改写型；返回 <c>null</c> = 不表态）。</summary>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> 为 <c>null</c>。</exception>
    /// <exception cref="ObjectDisposedException">注册表已销毁。</exception>
    internal IDisposable RegisterThinkingLevelSelect(
        ExtensionRecord record,
        Func<PrepareRequestContext, CancellationToken, ValueTask<ModelThinkingLevel?>> handler)
    {
        if (handler is null) throw new ArgumentNullException(nameof(handler));
        ThrowIfDisposed();

        lock (_lock)
        {
            _thinkingLevelSelect.Add(handler);
            record.Undo.Add(() => { lock (_lock) _thinkingLevelSelect.Remove(handler); });
        }

        return new ChainHandle<Func<PrepareRequestContext, CancellationToken, ValueTask<ModelThinkingLevel?>>>(_lock, _thinkingLevelSelect, handler);
    }

    /// <summary>注册压缩前否决拦截（阻断型；只否决这一次）。</summary>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> 为 <c>null</c>。</exception>
    /// <exception cref="ObjectDisposedException">注册表已销毁。</exception>
    internal IDisposable RegisterBeforeCompact(
        ExtensionRecord record,
        Func<CompactProposal, CancellationToken, ValueTask<CompactDecision>> handler)
    {
        if (handler is null) throw new ArgumentNullException(nameof(handler));
        ThrowIfDisposed();

        lock (_lock)
        {
            _beforeCompact.Add(handler);
            record.Undo.Add(() => { lock (_lock) _beforeCompact.Remove(handler); });
        }

        return new ChainHandle<Func<CompactProposal, CancellationToken, ValueTask<CompactDecision>>>(_lock, _beforeCompact, handler);
    }

    /// <summary>注册叶子移动前拦截（阻断型；决定世界漂移说明怎么写）。</summary>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> 为 <c>null</c>。</exception>
    /// <exception cref="ObjectDisposedException">注册表已销毁。</exception>
    internal IDisposable RegisterBeforeNavigate(
        ExtensionRecord record,
        Func<NavigateProposal, CancellationToken, ValueTask<NavigateDecision>> handler)
    {
        if (handler is null) throw new ArgumentNullException(nameof(handler));
        ThrowIfDisposed();

        lock (_lock)
        {
            _beforeNavigate.Add(handler);
            record.Undo.Add(() => { lock (_lock) _beforeNavigate.Remove(handler); });
        }

        return new ChainHandle<Func<NavigateProposal, CancellationToken, ValueTask<NavigateDecision>>>(_lock, _beforeNavigate, handler);
    }

    /// <summary>注册缓存预热决策拦截（同步；框架建议可被扩展双向覆盖）。</summary>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> 为 <c>null</c>。</exception>
    /// <exception cref="ObjectDisposedException">注册表已销毁。</exception>
    internal IDisposable RegisterCacheWarmingDecision(
        ExtensionRecord record,
        Func<CacheWarmingDecisionEvent, CacheWarmingDecisionEventResult> handler)
    {
        if (handler is null) throw new ArgumentNullException(nameof(handler));
        ThrowIfDisposed();

        lock (_lock)
        {
            _cacheWarmingDecision.Add(handler);
            record.Undo.Add(() => { lock (_lock) _cacheWarmingDecision.Remove(handler); });
        }

        return new ChainHandle<Func<CacheWarmingDecisionEvent, CacheWarmingDecisionEventResult>>(_lock, _cacheWarmingDecision, handler);
    }

    // ═══════════════════════════════════════════════════════════════════
    // 6 条拦截链执行器（快照后在锁外按注册序串行；抛异常跳过并记诊断）
    // ═══════════════════════════════════════════════════════════════════

    /// <summary>工具执行前链：按注册序串行；首个 <c>Block = true</c> 立即返回并短路；非 Block 返回值忽略；全放行 → <c>null</c>。</summary>
    /// <exception cref="ObjectDisposedException">注册表已销毁。</exception>
    internal async Task<BeforeToolCallResult?> RunBeforeToolCallAsync(BeforeToolCallContext ctx, CancellationToken ct)
    {
        ThrowIfDisposed();
        Func<BeforeToolCallContext, CancellationToken, ValueTask<BeforeToolCallResult?>>[] handlers;
        lock (_lock) handlers = _beforeToolCall.Count == 0 ? Array.Empty<Func<BeforeToolCallContext, CancellationToken, ValueTask<BeforeToolCallResult?>>>() : _beforeToolCall.ToArray();
        if (handlers.Length == 0) return null;

        for (var i = 0; i < handlers.Length; i++)
        {
            BeforeToolCallResult? result;
            try
            {
                result = await handlers[i](ctx, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ReportHookFailure("OnBeforeToolCall", ex);
                continue;
            }

            if (result is { Block: true }) return result;
        }

        return null;
    }

    /// <summary>工具执行后链的快照（注册序，锁内 <c>ToArray()</c>）：由结果闸门按序消费。</summary>
    /// <exception cref="ObjectDisposedException">注册表已销毁。</exception>
    internal IReadOnlyList<Func<AfterToolCallContext, CancellationToken, ValueTask<AfterToolCallResult?>>> SnapshotAfterToolCallHandlers()
    {
        ThrowIfDisposed();
        lock (_lock) return _afterToolCall.ToArray();
    }

    /// <summary>思考档位链：每个 handler 收到 <c>req with { ThinkingLevel = current }</c>，非 <c>null</c> 接力；与入参同值 → <c>null</c>。</summary>
    /// <exception cref="ObjectDisposedException">注册表已销毁。</exception>
    internal async Task<ModelThinkingLevel?> SelectThinkingLevelAsync(PrepareRequestContext req, CancellationToken ct)
    {
        ThrowIfDisposed();
        Func<PrepareRequestContext, CancellationToken, ValueTask<ModelThinkingLevel?>>[] handlers;
        lock (_lock) handlers = _thinkingLevelSelect.Count == 0 ? Array.Empty<Func<PrepareRequestContext, CancellationToken, ValueTask<ModelThinkingLevel?>>>() : _thinkingLevelSelect.ToArray();
        if (handlers.Length == 0) return null;

        var current = req.ThinkingLevel;
        for (var i = 0; i < handlers.Length; i++)
        {
            ModelThinkingLevel? result;
            try
            {
                result = await handlers[i](req with { ThinkingLevel = current }, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ReportHookFailure("OnThinkingLevelSelect", ex);
                continue;
            }

            if (result is not null) current = result.Value;
        }

        return current == req.ThinkingLevel ? (ModelThinkingLevel?)null : current;
    }

    /// <summary>压缩前链：首个 <c>Allow = false</c> 立即返回并短路；全放行 → <c>null</c>。</summary>
    /// <exception cref="ObjectDisposedException">注册表已销毁。</exception>
    internal async Task<CompactDecision?> RunBeforeCompactAsync(CompactProposal proposal, CancellationToken ct)
    {
        ThrowIfDisposed();
        Func<CompactProposal, CancellationToken, ValueTask<CompactDecision>>[] handlers;
        lock (_lock) handlers = _beforeCompact.Count == 0 ? Array.Empty<Func<CompactProposal, CancellationToken, ValueTask<CompactDecision>>>() : _beforeCompact.ToArray();
        if (handlers.Length == 0) return null;

        for (var i = 0; i < handlers.Length; i++)
        {
            CompactDecision? decision;
            try
            {
                decision = await handlers[i](proposal, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ReportHookFailure("OnBeforeCompact", ex);
                continue;
            }

            if (decision is { Allow: false }) return decision;
        }

        return null;
    }

    /// <summary>导航前链：拒绝立即短路返回；放行时非空 <c>DriftNote</c> 后者覆盖前者；全放行无 note → <c>null</c>。</summary>
    /// <exception cref="ObjectDisposedException">注册表已销毁。</exception>
    internal async Task<NavigateDecision?> RunBeforeNavigateAsync(NavigateProposal proposal, CancellationToken ct)
    {
        ThrowIfDisposed();
        Func<NavigateProposal, CancellationToken, ValueTask<NavigateDecision>>[] handlers;
        lock (_lock) handlers = _beforeNavigate.Count == 0 ? Array.Empty<Func<NavigateProposal, CancellationToken, ValueTask<NavigateDecision>>>() : _beforeNavigate.ToArray();
        if (handlers.Length == 0) return null;

        string? note = null;
        for (var i = 0; i < handlers.Length; i++)
        {
            NavigateDecision? decision;
            try
            {
                decision = await handlers[i](proposal, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ReportHookFailure("OnBeforeNavigate", ex);
                continue;
            }

            if (decision is null) continue;
            if (!decision.Allow) return decision;
            if (!string.IsNullOrEmpty(decision.DriftNote)) note = decision.DriftNote;
        }

        return note is null ? null : new NavigateDecision { Allow = true, DriftNote = note };
    }

    /// <summary>预热决策链（同步）：最后一个非 <c>null</c> 返回值生效；抛异常跳过并记诊断；无表态 → <c>null</c>。</summary>
    /// <exception cref="ObjectDisposedException">注册表已销毁。</exception>
    internal CacheWarmingDecisionEventResult? EvaluateCacheWarmingDecision(CacheWarmingDecisionEvent evt)
    {
        ThrowIfDisposed();
        Func<CacheWarmingDecisionEvent, CacheWarmingDecisionEventResult>[] handlers;
        lock (_lock) handlers = _cacheWarmingDecision.Count == 0 ? Array.Empty<Func<CacheWarmingDecisionEvent, CacheWarmingDecisionEventResult>>() : _cacheWarmingDecision.ToArray();
        if (handlers.Length == 0) return null;

        CacheWarmingDecisionEventResult? last = null;
        for (var i = 0; i < handlers.Length; i++)
        {
            CacheWarmingDecisionEventResult? result;
            try
            {
                result = handlers[i](evt);
            }
            catch (Exception ex)
            {
                ReportHookFailure("OnCacheWarmingDecision", ex);
                continue;
            }

            if (result is not null) last = result;
        }

        return last;
    }

    /// <summary>拦截链 handler 抛异常的统一处理：记一条不带正文的诊断后跳过（<c>35</c> §五「异常不传染」）。</summary>
    private void ReportHookFailure(string hookName, Exception ex)
        => _facts.ReportDiagnostic("扩展 " + hookName + " 抛出异常已忽略：" + ex.GetType().Name);

    // ═══════════════════════════════════════════════════════════════════
    // 原语 · 3 个 + Status
    // ═══════════════════════════════════════════════════════════════════

    /// <summary>存一条扩展私有状态（立刻进索引，落盘排队）；<b>不发任何事件</b>、不进上下文。</summary>
    /// <exception cref="ArgumentNullException"><paramref name="customType"/> 为 <c>null</c>。</exception>
    /// <exception cref="ObjectDisposedException">注册表已销毁。</exception>
    internal void AppendEntry(string customType, JsonNode data)
    {
        ThrowIfDisposed();
        if (customType is null) throw new ArgumentNullException(nameof(customType));
        _facts.AppendSync(new CustomEntry { CustomType = customType, Data = data });
    }

    /// <summary>读回自己的抽屉：当前分支 + 指定 <paramref name="customType"/> + 最后 <paramref name="max"/> 条（旧→新）。</summary>
    /// <exception cref="ObjectDisposedException">注册表已销毁。</exception>
    internal IReadOnlyList<CustomEntrySnapshot> GetCustomEntries(string customType, int max)
    {
        ThrowIfDisposed();
        return _facts.GetCustomEntries(customType, max);
    }

    /// <summary>说一句话：落成 <c>custom_message</c> 并依次发 <c>EntryAppended</c> / <c>MessageInjected</c>（转发 loop 的同一路径）。</summary>
    /// <remarks>
    /// <para><b>P5.8 起不再有 <c>NotSupportedException</c> 边界</b>（spec §4.6）：三个入口（<c>AgentSession</c> /
    /// <see cref="IToolContext"/> / <see cref="IExtensionHost"/>）共用 <see cref="AgentLoop.InjectMessageAsync"/>——
    /// 空闲立即写、忙时排队、<c>ExcludeFromContext</c> 立即可写且投影跳过、<c>TriggerTurn</c> 由 loop 后台起一轮。</para>
    /// <para>窗口关闭后（<c>InitializeAsync</c> 返回）本方法<b>照样可用</b>（不是注册面 8 个）；只受注册表销毁状态约束。</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="msg"/> 为 <c>null</c>。</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> 已取消。</exception>
    /// <exception cref="InvalidOperationException">会话正在关闭（<c>session is closing</c>）。</exception>
    /// <exception cref="ObjectDisposedException">注册表已销毁。</exception>
    internal async Task InjectMessageAsync(InjectedMessage msg, CancellationToken ct)
    {
        ThrowIfDisposed();
        if (msg is null) throw new ArgumentNullException(nameof(msg));
        ct.ThrowIfCancellationRequested();

        await _loop.InjectMessageAsync(msg, ct).ConfigureAwait(false);
    }

    /// <summary>会话状态快照（扩展在 <c>InitializeAsync</c> 里判断"现在什么状态"）。</summary>
    /// <exception cref="ObjectDisposedException">注册表已销毁。</exception>
    internal AgentStatus Status
    {
        get
        {
            ThrowIfDisposed();
            return _state.Status;
        }
    }

    /// <summary>把一条 <see cref="InjectedMessage"/> 落成 <see cref="CustomMessageEntry"/>（<c>Details = null</c>）并发两条事件。</summary>
    /// <param name="facts">事实底座。</param>
    /// <param name="events">事件分发器（<c>EntryAppended</c> → <c>MessageInjected</c>）。</param>
    /// <param name="msg">注入消息。</param>
    /// <returns>盖过章的 <see cref="CustomMessageEntry"/>。</returns>
    /// <remarks>
    /// <para><b>P5.8 字段口径</b>（spec §4.6 / §7.2-16）：<c>ExcludeFromContext = true</c> 时
    /// <c>Summarizable</c> 无意义 → 短路写 <c>false</c>；<c>ExcludeFromContext</c> 只在 <c>true</c> 时存 <c>true</c>，
    /// 否则 <c>null</c>（正常投影）。<c>MessageInjected.TriggerTurn</c> 从此如实。</para>
    /// <para><b>仍静态共用</b>：R16 劝告（<c>PrepareRequest</c>）与 <see cref="AgentLoop"/> 的注入排队都走这里。</para>
    /// </remarks>
    internal static async Task<SessionEntry> AppendInjectedMessageAsync(SessionFacts facts, EventDispatcher events, InjectedMessage msg)
    {
        var entry = await facts.AppendAsync(new CustomMessageEntry
        {
            CustomType = msg.CustomType,
            Content = MessageContent.From(msg.Text ?? string.Empty),
            Display = msg.Display,
            Summarizable = msg.ExcludeFromContext ? false : msg.Summarizable,
            ExcludeFromContext = msg.ExcludeFromContext ? true : null,
        }, CancellationToken.None).ConfigureAwait(false);

        events.Publish(AgentSessionEventKind.EntryAppended, new EntrySummary
        {
            EntryId = entry.Id,
            Kind = EntryKind.CustomMessage,
            TimestampUtcTicks = entry.TimestampUtcTicks,
        });
        events.Publish(AgentSessionEventKind.MessageInjected, new MessageInjectedPayload
        {
            CustomType = msg.CustomType,
            Display = msg.Display,
            // Finding 6：与写入 entry 的短路口径一致——ExcludeFromContext 时 Summarizable 无意义（写 false）。
            Summarizable = msg.ExcludeFromContext ? false : msg.Summarizable,
            TriggerTurn = msg.TriggerTurn,
        });

        return entry;
    }

    /// <summary>指定事件类上是否还有活着的扩展订阅（经事件分发器的 <c>isExtension</c> 判据）。</summary>
    /// <exception cref="ObjectDisposedException">注册表已销毁。</exception>
    internal bool HasHandlers(AgentSessionEventKind kind)
    {
        ThrowIfDisposed();
        return _events.HasExtensionSubscriber(kind);
    }

    // ═══════════════════════════════════════════════════════════════════
    // Reload + 目录贡献
    // ═══════════════════════════════════════════════════════════════════

    /// <summary>按位重载（<c>19</c> A.5c）：<b>不发事件</b>；<c>scope == 0</c> 纯 no-op；要求会话空闲（持租约）。</summary>
    /// <param name="scope">重载范围（<see cref="ReloadScope"/> 的位组合；未知位抛 <see cref="ArgumentOutOfRangeException"/>）。</param>
    /// <param name="ct">取消：开工前检查一次。</param>
    /// <remarks>
    /// <list type="bullet">
    /// <item><c>Settings</c>：本阶段设置由宿主构造注入，不重读磁盘——只记一条诊断。</item>
    /// <item><c>Templates</c>：本阶段没有系统提示词模板的磁盘来源——只记一条诊断。</item>
    /// <item><c>Resources</c>：目录缓存失效 → 重新 <see cref="ContextAssembler.GetCatalogAsync"/> → 把非 <c>Info</c> 诊断条数写进
    /// <see cref="SessionState.SetResourceErrorCount"/>。</item>
    /// </list>
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> 已取消。</exception>
    /// <exception cref="ObjectDisposedException">注册表已销毁。</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="scope"/> 含未知位。</exception>
    /// <exception cref="InvalidOperationException">会话不空闲 / 正在关闭（来自 <see cref="AgentLoop.RequireIdleLease"/>）。</exception>
    internal async Task ReloadAsync(ReloadScope scope, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if ((scope & ~ReloadScope.All) != 0)
            throw new ArgumentOutOfRangeException(nameof(scope), scope, "未知的 ReloadScope 位");

        // 占空闲租约跑完重载，放门之后统一收尾（Finding 2/3）：重载期间排队的注入必须 flush + 起待起一轮，
        // 否则 PendingInjectedCount 滞留 → IsIdle 恒 false / WaitForIdleAsync 挂起。flush 异常吞掉记诊断。
        await _loop.RunWithIdleLeaseAsync(async () =>
        {
            if ((scope & ReloadScope.Settings) != 0)
                _facts.ReportDiagnostic("ReloadAsync(Settings)：设置由宿主构造注入，本阶段不重读磁盘");

            if ((scope & ReloadScope.Templates) != 0)
                _facts.ReportDiagnostic("ReloadAsync(Templates)：本阶段没有系统提示词模板的磁盘来源");

            if ((scope & ReloadScope.Resources) != 0)
            {
                _context.InvalidateCatalog();
                var catalog = await _context.GetCatalogAsync(ct).ConfigureAwait(false);
                _state.SetResourceErrorCount(catalog.Diagnostics.Count(d => d.Severity != DiagnosticSeverity.Info));
            }
        }).ConfigureAwait(false);
    }

    /// <summary>构造给 <see cref="ContextAssembler"/> 的目录贡献（锁内拷快照，锁外拼装）。</summary>
    /// <remarks>
    /// <para><c>Prompts</c>：每个模板 <c>new ResourceItem(Name, Description, SourceId, ModelVisible: true)</c>，按 <c>SourcePath</c> Ordinal 排序。</para>
    /// <para><c>Commands</c>：命令 <c>(Name, Description, ArgumentHint, false)</c> + 模板 <c>(..., true)</c>，按 <c>(Name, IsExpand)</c> Ordinal 排序（false 在前）。</para>
    /// <para><c>Extensions</c>：<c>_records</c> 顺序的 <c>new ExtensionInfo(Name, Version, ToolCount)</c>。</para>
    /// <para><c>Diagnostics</c>：冲突诊断快照。</para>
    /// </remarks>
    internal ExtensionCatalogContribution BuildCatalogContribution()
    {
        IPromptTemplate[] templates;
        CommandDefinition[] commands;
        ExtensionRecord[] records;
        ResourceDiagnostic[] diagnostics;
        lock (_lock)
        {
            templates = _templates.ToArray();
            commands = _commands.ToArray();
            records = _records.ToArray();
            diagnostics = _conflictDiagnostics.ToArray();
        }

        var prompts = new ResourceItem[templates.Length];
        for (var i = 0; i < templates.Length; i++)
        {
            var template = templates[i];
            prompts[i] = new ResourceItem(template.Name, template.Description, template.SourceId, ModelVisible: true);
        }

        Array.Sort(prompts, ComparePromptSourcePath);

        var commandList = new List<CommandInfo>(commands.Length + templates.Length);
        for (var i = 0; i < commands.Length; i++)
        {
            var command = commands[i];
            commandList.Add(new CommandInfo(command.Name, command.Description, command.ArgumentHint, false));
        }

        for (var i = 0; i < templates.Length; i++)
        {
            var template = templates[i];
            commandList.Add(new CommandInfo(template.Name, template.Description, template.ArgumentHint, true));
        }

        commandList.Sort(CompareCommandInfo);

        var extensions = new ExtensionInfo[records.Length];
        for (var i = 0; i < records.Length; i++)
        {
            var record = records[i];
            extensions[i] = new ExtensionInfo(record.Name, record.Version, record.ToolCount);
        }

        return new ExtensionCatalogContribution(prompts, commandList.ToArray(), extensions, diagnostics);
    }

    private static int ComparePromptSourcePath(ResourceItem left, ResourceItem right)
        => StringComparer.Ordinal.Compare(left.SourcePath, right.SourcePath);

    private static int CompareCommandInfo(CommandInfo left, CommandInfo right)
    {
        var byName = StringComparer.Ordinal.Compare(left.Name, right.Name);
        return byName != 0 ? byName : left.IsExpand.CompareTo(right.IsExpand);
    }

    /// <summary>已销毁则抛 <see cref="ObjectDisposedException"/>（点名 <see cref="ExtensionRegistry"/>）。</summary>
    internal void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(ExtensionRegistry));
    }

    /// <summary>销毁（幂等）：锁内置位并清表，锁外逆序同步等完每个扩展的 <see cref="IExtension.DisposeAsync"/>；第一个异常最后原样重抛。</summary>
    /// <remarks>后续扩展照常调完；第一个异常用 <see cref="ExceptionDispatchInfo"/> 保留原始堆栈。不置空依赖字段。</remarks>
    public void Dispose()
    {
        ExtensionRecord[] records;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            records = _records.ToArray();
            _records.Clear();
            _templates.Clear();
            _commands.Clear();
            _conflictDiagnostics.Clear();
            _beforeToolCall.Clear();
            _afterToolCall.Clear();
            _thinkingLevelSelect.Clear();
            _beforeCompact.Clear();
            _beforeNavigate.Clear();
            _cacheWarmingDecision.Clear();
        }

        Exception? first = null;
        for (var i = records.Length - 1; i >= 0; i--)
        {
            try
            {
                var vt = records[i].Instance.DisposeAsync();
                if (!vt.IsCompletedSuccessfully) vt.AsTask().GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                if (first is null) first = ex;
            }
        }

        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }

    /// <summary>从列表里按引用相等移除同一实例（接口实现可能是 record、默认相等不可信）。</summary>
    private static bool RemoveSameInstance<T>(List<T> list, T instance) where T : class
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (!ReferenceEquals(list[i], instance)) continue;
            list.RemoveAt(i);
            return true;
        }

        return false;
    }

    /// <summary>一条拦截链的退订句柄：<see cref="Dispose"/> 幂等（锁内 <c>Remove</c>，不在表里就是空操作）。</summary>
    private sealed class ChainHandle<T> : IDisposable where T : Delegate
    {
        private readonly object _gate;
        private readonly List<T> _chain;
        private readonly T _handler;

        internal ChainHandle(object gate, List<T> chain, T handler)
        {
            _gate = gate;
            _chain = chain;
            _handler = handler;
        }

        public void Dispose()
        {
            lock (_gate) _chain.Remove(_handler);
        }
    }
}

/// <summary>一条已注册扩展的记录（P5.7）：实例、名字 / 版本（目录用）、已注册工具数与撤销闭包列表。</summary>
/// <remarks><see cref="ToolCount"/> 与 <see cref="Undo"/> 由 <see cref="ExtensionRegistry"/> 的 <c>_lock</c> 护。</remarks>
internal sealed class ExtensionRecord
{
    internal ExtensionRecord(IExtension instance)
    {
        Instance = instance;
        Name = instance.GetType().Name;
        Version = instance.GetType().Assembly.GetName().Version?.ToString();
        Undo = new List<Action>();
    }

    /// <summary>扩展实例（销毁时逆序调它的 <see cref="IExtension.DisposeAsync"/>）。</summary>
    internal IExtension Instance { get; }

    /// <summary>扩展名（= 实例的类型名；工具 <c>SourceName</c> 与目录 <c>ExtensionInfo.Name</c> 用它）。</summary>
    internal string Name { get; }

    /// <summary>扩展程序集版本（目录用）；取不到为 <c>null</c>。</summary>
    internal string? Version { get; }

    /// <summary>已注册且当前生效的工具数（由注册表 <c>_lock</c> 护；目录 <c>ExtensionInfo.ToolCount</c> 用它）。</summary>
    internal int ToolCount { get; set; }

    /// <summary>注册开始时 <c>_conflictDiagnostics</c> 的条数快照；失败回滚时截断回这里（由注册表 <c>_lock</c> 护，D-355）。</summary>
    internal int DiagnosticBase { get; set; }

    /// <summary>撤销闭包（注册期/成功后的钩子注册都会追加；注册失败时逆序执行；由注册表 <c>_lock</c> 护）。</summary>
    internal List<Action> Undo { get; }
}
