using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Agent;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Host.Assembly;

// 六步里的第 ⑥ 步（18 §二）：扩展注册期的窗口——每次 RegisterAsync 造一个，InitializeAsync 返回即关（35 §7.2 短命契约）。
// IExtensionHost 是框架「给扩展」的窄视图（D-199：IExtension 是 mod 实现的，IExtensionHost 是框架提供的），
// 19 个成员一个不多一个不少；真正的状态与全部行为在 ExtensionRegistry。

/// <summary>扩展的注册期窗口（<c>35</c> §7.2 短命契约）：实现 <see cref="IExtensionHost"/> 的 19 个成员并转调 <see cref="ExtensionRegistry"/>。</summary>
/// <remarks>
/// <para><b>短命契约的两半</b>（<c>35</c> §7.2）：<c>InitializeAsync</c> 返回（或失败）后 <see cref="Close"/> 关窗；
/// 关窗后 8 个 <c>Register*</c> 先查注册表是否已销毁、再查窗口是否已关 → 抛
/// <see cref="ObjectDisposedException"/>（点名 <see cref="IExtensionHost"/>）。<c>On</c> / 6 个 <c>OnXxx</c> /
/// 3 个原语 / <see cref="Status"/> <b>不判窗口关闭</b>——它们不注册工具表 / 上下文表，只由注册表各自的
/// <see cref="ExtensionRegistry.ThrowIfDisposed"/> 约束。</para>
/// <para><b>不是 <see cref="IDisposable"/></b>：窗口的关闭由注册表在 <c>RegisterAsync</c> 里调 <see cref="Close"/>
/// （幂等），扩展作者拿不到也不该自己关；<see cref="ExtensionRecord"/> 归属同一个注册表。</para>
/// </remarks>
internal sealed class ExtensionHost : IExtensionHost
{
    private readonly ExtensionRegistry _registry;
    private readonly ExtensionRecord _record;

    /// <summary>窗口自己的小锁：只护 <c>_closed</c>（独立于注册表的 <c>_lock</c>，不嵌套）。</summary>
    private readonly object _gate = new object();

    private bool _closed;

    /// <summary>为一个已建的记录造窗口（由 <see cref="ExtensionRegistry.RegisterAsync"/> 调）。</summary>
    internal ExtensionHost(ExtensionRegistry registry, ExtensionRecord record)
    {
        _registry = registry;
        _record = record;
    }

    /// <summary>关窗（幂等）：此后 8 个 <c>Register*</c> 抛 <see cref="ObjectDisposedException"/>。</summary>
    internal void Close()
    {
        lock (_gate) _closed = true;
    }

    /// <summary>开窗检查：先查注册表是否已销毁（<see cref="ExtensionRegistry.ThrowIfDisposed"/>），再查窗口是否已关。</summary>
    private void EnsureOpen()
    {
        _registry.ThrowIfDisposed();
        bool closed;
        lock (_gate) closed = _closed;
        if (closed) throw new ObjectDisposedException(nameof(IExtensionHost));
    }

    // —— 注册面 · 8 个（关窗 / 销毁都抛）——

    /// <inheritdoc />
    public void RegisterTool(ITool tool, bool defaultActive = true)
    {
        EnsureOpen();
        _registry.RegisterTool(_record, tool, defaultActive);
    }

    /// <inheritdoc />
    public void RegisterToolGuard(IToolGuard guard)
    {
        EnsureOpen();
        _registry.RegisterToolGuard(_record, guard);
    }

    /// <inheritdoc />
    public void RegisterPromptTemplate(IPromptTemplate template)
    {
        EnsureOpen();
        _registry.RegisterPromptTemplate(_record, template);
    }

    /// <inheritdoc />
    public void RegisterCommand(CommandDefinition command)
    {
        EnsureOpen();
        _registry.RegisterCommand(_record, command);
    }

    /// <inheritdoc />
    public void RegisterContextSection(IContextSection section)
    {
        EnsureOpen();
        _registry.RegisterContextSection(_record, section);
    }

    /// <inheritdoc />
    public void RegisterCompactionStrategy(ICompactionStrategy strategy)
    {
        EnsureOpen();
        _registry.RegisterCompactionStrategy(_record, strategy);
    }

    /// <inheritdoc />
    public void RegisterModelRouter(VirtualModelDefinition definition)
    {
        EnsureOpen();
        _registry.RegisterModelRouter(_record, definition);
    }

    /// <inheritdoc />
    public void RegisterExactToolRepeatPolicy(IExactToolRepeatPolicy policy)
    {
        EnsureOpen();
        _registry.RegisterExactToolRepeatPolicy(_record, policy);
    }

    // —— 订阅 · 1 个（不判窗口关闭，只由注册表判销毁）——

    /// <inheritdoc />
    public IDisposable On(AgentSessionEventKind kind, Action<AgentSessionEvent> handler)
        => _registry.Subscribe(_record, kind, handler);

    // —— 拦截 · 6 个（不判窗口关闭）——

    /// <inheritdoc />
    public IDisposable OnBeforeToolCall(Func<BeforeToolCallContext, CancellationToken, ValueTask<BeforeToolCallResult?>> handler)
        => _registry.RegisterBeforeToolCall(_record, handler);

    /// <inheritdoc />
    public IDisposable OnAfterToolCall(Func<AfterToolCallContext, CancellationToken, ValueTask<AfterToolCallResult?>> handler)
        => _registry.RegisterAfterToolCall(_record, handler);

    /// <inheritdoc />
    public IDisposable OnThinkingLevelSelect(Func<PrepareRequestContext, CancellationToken, ValueTask<ModelThinkingLevel?>> handler)
        => _registry.RegisterThinkingLevelSelect(_record, handler);

    /// <inheritdoc />
    public IDisposable OnBeforeCompact(Func<CompactProposal, CancellationToken, ValueTask<CompactDecision>> handler)
        => _registry.RegisterBeforeCompact(_record, handler);

    /// <inheritdoc />
    public IDisposable OnBeforeNavigate(Func<NavigateProposal, CancellationToken, ValueTask<NavigateDecision>> handler)
        => _registry.RegisterBeforeNavigate(_record, handler);

    /// <inheritdoc />
    public IDisposable OnCacheWarmingDecision(Func<CacheWarmingDecisionEvent, CacheWarmingDecisionEventResult> handler)
        => _registry.RegisterCacheWarmingDecision(_record, handler);

    // —— 原语 · 3 个（不判窗口关闭）——

    /// <inheritdoc />
    public void AppendEntry(string customType, JsonNode data)
        => _registry.AppendEntry(customType, data);

    /// <inheritdoc />
    public IReadOnlyList<CustomEntrySnapshot> GetCustomEntries(string customType, int max = 50)
        => _registry.GetCustomEntries(customType, max);

    /// <inheritdoc />
    public Task InjectMessageAsync(InjectedMessage msg, CancellationToken ct = default)
        => _registry.InjectMessageAsync(msg, ct);

    // —— 只读 · 1 个（不判窗口关闭）——

    /// <inheritdoc />
    public AgentStatus Status => _registry.Status;
}
