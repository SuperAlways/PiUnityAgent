using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Agent;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Facts;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Host.Assembly;

// 工具执行面的下半（spec §4.12）：ToolContext（IToolContext 的 8 成员）+ 嵌套调用递归器。
// 内部件，不进公共 API；mod 只看得见 IToolContext 窄视图（能力不是靠自觉，是靠不给句柄，23 §5.0）。

/// <summary>工具执行时拿到的窄视图（<see cref="IToolContext"/> 的 8 个成员；spec §4.12）。</summary>
/// <remarks>
/// <para><b>每次工具调用一个</b>：<c>ToolRegistry</c> 按 invocation 创建，闭包里带着本次调用的递归器
/// （<see cref="NestedCallRecorder"/>）与所属注册表（<see cref="IToolContext.ExecuteToolAsync"/> 的落点）。</para>
/// <para><b><see cref="AppendEntry"/> 不发 <c>EntryAppended</c></b>（<c>21</c> §九 的生产端判据）：
/// 工具私有状态不是会话事件，P5.6 才有扩展条目的广播。</para>
/// <para><b><see cref="InjectMessageAsync"/> 是 P5.8 的票</b>：没有注入通道前明确抛
/// <see cref="NotImplementedException"/>，不做"悄悄成功"的空实现。</para>
/// </remarks>
internal sealed class ToolContext : IToolContext
{
    private readonly SessionFacts _facts;
    private readonly SessionState _state;
    private readonly string _sessionKey;
    private readonly ToolInvocation _invocation;
    private readonly NestedCallRecorder _recorder;
    private readonly ToolRegistry _registry;

    internal ToolContext(
        SessionFacts facts,
        SessionState state,
        string sessionKey,
        ToolInvocation invocation,
        NestedCallRecorder recorder,
        ToolRegistry registry)
    {
        _facts = facts;
        _state = state;
        _sessionKey = sessionKey;
        _invocation = invocation;
        _recorder = recorder;
        _registry = registry;
    }

    /// <inheritdoc />
    public string SessionKey => _sessionKey;

    /// <inheritdoc />
    public AgentStatus Status => _state.Status;

    /// <inheritdoc />
    public IReadOnlyList<Message> RecentMessages => _state.Messages;

    /// <inheritdoc />
    public ISharedDocumentStore Documents => EmptySharedDocumentStore.Instance;

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException"><paramref name="customType"/> 为 <c>null</c>。</exception>
    public string AppendEntry(string customType, object? data = null)
    {
        if (customType is null) throw new ArgumentNullException(nameof(customType));

        JsonNode? node = data is null
            ? null
            : data is JsonNode existing
                ? existing
                : JsonSerializer.SerializeToNode(data, EntrySerializer.Json);

        var entry = _facts.AppendSync(new CustomEntry { CustomType = customType, Data = node });
        return entry.Id;
    }

    /// <inheritdoc />
    public IReadOnlyList<CustomEntrySnapshot> GetCustomEntries(string customType, int max = 50)
    {
        if (max <= 0) return Array.Empty<CustomEntrySnapshot>();

        var branch = _facts.Index.Path;
        var matches = new List<CustomEntry>();
        foreach (var entry in branch)
        {
            if (entry is CustomEntry custom && string.Equals(custom.CustomType, customType, StringComparison.Ordinal))
                matches.Add(custom);
        }

        if (matches.Count == 0) return Array.Empty<CustomEntrySnapshot>();

        var start = matches.Count > max ? matches.Count - max : 0;   // 最后 max 条（分支顺序，旧→新）
        var snapshots = new CustomEntrySnapshot[matches.Count - start];
        for (var i = 0; i < snapshots.Length; i++)
        {
            var custom = matches[start + i];
            snapshots[i] = new CustomEntrySnapshot(custom.Id, custom.TimestampUtcTicks, custom.Data);
        }

        return snapshots;
    }

    /// <inheritdoc />
    public Task InjectMessageAsync(InjectedMessage msg, CancellationToken ct = default)
        => throw new NotImplementedException("P5.8: InjectMessageAsync");

    /// <inheritdoc />
    public ValueTask<AgentToolCallOutcome> ExecuteToolAsync(string name, JsonNode? args, CancellationToken ct = default)
        => _registry.ExecuteNestedAsync(_invocation, _recorder, name, args, ct);

    /// <summary>共享文档存储的零成员占位单例（形状待定 <c>TODO</c>，spec §4.12 / §7.8）。</summary>
    private sealed class EmptySharedDocumentStore : ISharedDocumentStore
    {
        internal static readonly EmptySharedDocumentStore Instance = new EmptySharedDocumentStore();
    }
}

/// <summary>一个父工具调用的嵌套调用递归器：配额 + 记录（spec §4.12 的 2 / 5 / 6）。</summary>
/// <remarks>
/// <para><b>四条配额</b>（<c>23</c> §5.0）：调用数 ≤ 256、单次参数 UTF-8 ≤ 8KB、累计参数 ≤ 32KB、错误文本 ≤ 500 字符。
/// 超限不抛——置 <see cref="Complete"/> = <c>false</c> 并让调用方返回 <c>IsError</c> 的 outcome。</para>
/// <para><b><see cref="CallCount"/> / <see cref="TotalArgsBytes"/> 在 <see cref="TryReserve"/> 里累计</b>：
/// 先占额再执行，配额判断与记账是同一刻；被拒绝的调用不占额（只多一条 <c>Unfinished</c> 记录）。</para>
/// <para><b>线程</b>：工具可能并发发起多个嵌套调用（<c>Task.WhenAll</c>），所以计数与记录表由一把小锁保护；
/// 锁内只有内存读写、没有 <c>await</c> / 回调。</para>
/// </remarks>
internal sealed class NestedCallRecorder
{
    internal const int MaxCalls = 256;
    internal const int MaxArgsBytes = 8 * 1024;
    internal const int MaxTotalArgsBytes = 32 * 1024;
    internal const int MaxErrorChars = 500;

    private readonly object _gate = new object();
    private readonly List<NestedToolCallRecord> _records = new List<NestedToolCallRecord>();
    private int _callCount;
    private int _totalArgsBytes;

    internal NestedCallRecorder(string parentCallId)
    {
        ParentCallId = parentCallId;
    }

    internal string ParentCallId { get; }

    /// <summary>还没被配额打断（初始 <c>true</c>）；任何一次 <see cref="TryReserve"/> 失败后变 <c>false</c>。</summary>
    internal bool Complete { get; private set; } = true;

    /// <summary>已占额（预留成功）的调用数。</summary>
    internal int CallCount
    {
        get { lock (_gate) return _callCount; }
    }

    /// <summary>已占额的参数 UTF-8 字节总数。</summary>
    internal int TotalArgsBytes
    {
        get { lock (_gate) return _totalArgsBytes; }
    }

    /// <summary>占一次调用 + 参数的额度：超任何一条就置 <see cref="Complete"/> = <c>false</c> 并返回 <c>false</c>。</summary>
    internal bool TryReserve(int argsBytes)
    {
        lock (_gate)
        {
            if (_callCount >= MaxCalls || argsBytes > MaxArgsBytes || _totalArgsBytes + argsBytes > MaxTotalArgsBytes)
            {
                Complete = false;
                return false;
            }

            _callCount++;
            _totalArgsBytes += argsBytes;
            return true;
        }
    }

    /// <summary>记一条调用记录（成功 / 失败 / 被配额拒绝的 <c>Unfinished</c> 都走这里）。</summary>
    internal void Add(NestedToolCallRecord record)
    {
        lock (_gate) _records.Add(record);
    }

    /// <summary>当前记录的不可变快照；<b>无记录 → <c>null</c></b>（父结果的 <c>NestedCalls</c> 保持 <c>null</c>）。</summary>
    internal NestedToolCalls? Snapshot()
    {
        lock (_gate)
        {
            if (_records.Count == 0) return null;
            return new NestedToolCalls { Calls = _records.ToArray(), Complete = Complete };
        }
    }
}
