using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Host.Assembly;

// 六步里的第 ④ 步（18 §二）：ToolRegistry(DefaultTools, options.Tools) 的落点。
// 本阶段 builtin 传 Array.Empty<ITool>()（内置 6 个文件工具是 P5.5 的产物）；内部件，不进公共 API。

/// <summary>工具册（<c>18</c> §二 第 ④ 步：<c>new ToolRegistry(DefaultTools, options.Tools)</c>）。</summary>
/// <remarks>
/// <para><b>合并（<c>D-045</c>）</b>：候选 = <c>builtin</c> 在前、<c>user</c> 在后；同名<b>后者覆盖前者且原位替换</b>——
/// 注册序不变（builtin 的顺序；被 user 覆盖的那一格换成 user 的实例），只有 user 才有的名字按 <c>options.Tools</c>
/// 的顺序追加。每条记 <see cref="ToolSource"/>（<c>builtin → Builtin</c> / <c>user → Custom</c>），<c>SourceName</c> 恒 <c>null</c>。</para>
/// <para><b>初始 active = 全部注册项</b>（<c>18</c> §三之一「注册即激活」），构造结尾把全部名字写进
/// <see cref="SessionState.Status"/> 的 <c>ActiveToolNames</c>——装配链为此把 <see cref="SessionState"/>
/// 的构造点从 <see cref="AgentLoop"/> 挪到了工厂的 <c>session</c> 步。</para>
/// <para><b>active 快照可跨线程读</b>：<see cref="SetActiveTools"/> 主线程可调、loop 线程读 <see cref="Active"/>，
/// 所以换引用与写 <c>Status</c> 在同一把锁里（<see cref="_gate"/>），读侧只 <see cref="Volatile.Read{T}(ref T)"/>，
/// 拿到的是不可变数组。<b>锁内不 await</b>（本类没有异步临界区）。</para>
/// <para><b><see cref="Dispose"/> 不清依赖引用</b>：它没有非托管资源；清空只会把"关闭超时后仍在飞的 run"变成 NRE
/// （<c>spec</c> §4.9）。销毁后外部入口（<see cref="SetActiveTools"/> / <see cref="GetCatalogAsync"/>）抛
/// <see cref="ObjectDisposedException"/>。</para>
/// <para><b>本 task（Task 8）只交上半</b>：注册 / 合并 / active / <see cref="ToolInfo"/>。<c>ActiveAgentTools</c> /
/// <c>AllAgentTools</c> / <c>CheckGuardAsync</c> / <c>RunToolAsync</c> / <c>ExecuteNestedAsync</c> /
/// <c>TryTakeNestedCalls</c> 归 Task 9；构造函数的 <c>events</c> / <c>guards</c> / <c>sessionKey</c> 本 task 先不存字段
/// （避免 CS0414；Task 9 加 <c>_events</c> / <c>_guards</c> / <c>_sessionKey</c>）。</para>
/// </remarks>
internal sealed class ToolRegistry : IDisposable
{
    /// <summary>合并后的注册项（注册序、名字唯一）。构造后只读。</summary>
    private readonly Entry[] _entries;

    private readonly SessionFacts _facts;
    private readonly SessionState _state;

    /// <summary>保护 <see cref="_active"/> 的换引用与 <c>Status.ActiveToolNames</c> 的同步写入（主线程写、loop 线程读）。</summary>
    private readonly object _gate = new object();

    /// <summary>当前 active 的 <see cref="ITool"/> 快照（注册序）。只换引用、不原地改。</summary>
    private ITool[] _active;

    private bool _disposed;

    /// <summary>合并 <paramref name="builtin"/> 与 <paramref name="user"/> 并登记全部注册项为初始 active。</summary>
    /// <param name="builtin">内置工具（在前；本阶段传空表）。</param>
    /// <param name="user">用户工具（<c>options.Tools</c>；同名原位覆盖内置，仅 user 有的追加）。</param>
    /// <param name="facts">事实底座（未注册名诊断的落点）。</param>
    /// <param name="state">会话状态（<c>ActiveToolNames</c> 的落点；装配链提前造好，与 <see cref="AgentLoop"/> 共用一份）。</param>
    /// <param name="events">事件分发器（Task 9 的工具事件用；本 task 不存）。</param>
    /// <param name="guards">写保护链（Task 9 的 Guard 链用；本 task 不存）。</param>
    /// <param name="sessionKey">业务键（Task 9 的适配器 / 事件用；本 task 不存）。</param>
    /// <exception cref="ArgumentNullException">任一列表、<paramref name="facts"/> 或 <paramref name="state"/> 为 <c>null</c>。</exception>
    /// <exception cref="ArgumentException">列表里含 <c>null</c> 元素（早失败；null 工具没有可调用的成员）。</exception>
    internal ToolRegistry(IReadOnlyList<ITool> builtin, IReadOnlyList<ITool> user,
        SessionFacts facts, SessionState state, EventDispatcher events,
        IReadOnlyList<IToolGuard> guards, string sessionKey)
    {
        if (builtin is null) throw new ArgumentNullException(nameof(builtin));
        if (user is null) throw new ArgumentNullException(nameof(user));
        if (facts is null) throw new ArgumentNullException(nameof(facts));
        if (state is null) throw new ArgumentNullException(nameof(state));

        _facts = facts;
        _state = state;

        // 同一张表按顺序吃两个列表：同名查回原槽位换成后一条（保持注册序），新名字追加。
        var merged = new List<Entry>(builtin.Count + user.Count);
        Merge(merged, builtin, ToolSource.Builtin, nameof(builtin));
        Merge(merged, user, ToolSource.Custom, nameof(user));
        _entries = merged.ToArray();

        // 初始 active = 全部注册项（18 §三之一：注册即激活）；构造结尾先把快照与 Status 一起立起来。
        var active = new ITool[_entries.Length];
        var names = new string[_entries.Length];
        for (var i = 0; i < _entries.Length; i++)
        {
            active[i] = _entries[i].Tool;
            names[i] = _entries[i].Tool.Name;
        }

        _active = active;
        _state.SetActiveToolNames(names);
    }

    /// <summary>当前 active 的 <see cref="ITool"/> 快照（注册序）。</summary>
    /// <remarks>返回的是换引用后的不可变数组：旧快照不会在下一次 <see cref="SetActiveTools"/> 时被改。</remarks>
    internal IReadOnlyList<ITool> Active => Volatile.Read(ref _active);

    /// <summary>改这一轮的工具集（传工具名）；返回实际生效的集合（未注册的名字被忽略并产一条 diagnostic）。</summary>
    /// <param name="names">期望激活的工具名；顺序与重复都不影响结果（生效集按注册序输出）。</param>
    /// <returns>实际生效的工具名（去重、按注册序）。</returns>
    /// <remarks>
    /// <para><b>生效集 = <paramref name="names"/> 里注册表存在的名字</b>，去重后按<b>注册序</b>输出——
    /// 输出的顺序不是入参顺序（<c>spec</c> §4.9：顺序稳定归注册表）。</para>
    /// <para><b>未注册名合并成一条 diagnostic</b>（含 <c>null</c> / 空串）：逐条报会把一次调用的笔误刷成一串；
    /// 一条里按入参顺序列出全部忽略项。</para>
    /// <para><b>校验顺序</b>：先判 <paramref name="names"/> 为 <c>null</c>（<see cref="ArgumentNullException"/>），
    /// 再判已销毁（<see cref="ObjectDisposedException"/>）——参数错误与对象状态错误里，先报调用方能立刻改的那个。</para>
    /// <para><b>换快照与写 <c>Status</c> 在同一把锁里</b>：两个线程并发改集合时，<see cref="Active"/> 与
    /// <c>Status.ActiveToolNames</c> 不会一个停在这次、一个停在另一次。锁内只做换引用，不 await。</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="names"/> 为 <c>null</c>。</exception>
    /// <exception cref="ObjectDisposedException">已 <see cref="Dispose"/>。</exception>
    internal IReadOnlyList<string> SetActiveTools(IReadOnlyList<string> names)
    {
        if (names is null) throw new ArgumentNullException(nameof(names));
        ThrowIfDisposed();

        // 入参里出现过的名字先去重；注册表里没有的（含 null / 空串）进 ignored，按入参顺序留痕。
        var requested = new HashSet<string>(StringComparer.Ordinal);
        var ignored = new List<string>();
        foreach (var name in names)
        {
            if (name is null)
            {
                ignored.Add(string.Empty);
            }
            else if (Contains(name))
            {
                requested.Add(name);
            }
            else
            {
                ignored.Add(name);
            }
        }

        if (ignored.Count > 0)
            _facts.ReportDiagnostic("未注册的工具名已忽略：" + string.Join(", ", ignored));

        // 生效集按注册序输出（不是入参顺序）：requested 只当 membership 用。
        var effective = new List<string>(requested.Count);
        var active = new List<ITool>(requested.Count);
        foreach (var entry in _entries)
        {
            var name = entry.Tool.Name;
            if (!requested.Contains(name)) continue;

            effective.Add(name);
            active.Add(entry.Tool);
        }

        var effectiveNames = effective.ToArray();
        var activeTools = active.ToArray();

        lock (_gate)
        {
            _active = activeTools;
            _state.SetActiveToolNames(effectiveNames);
        }

        return effectiveNames;
    }

    /// <summary>工具目录：按注册序返回所有注册项的 <see cref="ToolInfo"/>（11 个字段）。</summary>
    /// <param name="ct">只取消这次读取（开工前检查一次）。</param>
    /// <returns>注册序的目录快照；<c>IsActive</c> 取当前 active 快照。</returns>
    /// <remarks>
    /// <para><b>11 个字段一个不少</b>：<see cref="ITool"/> 上没有的 <c>Label</c> / <c>SourceName</c> /
    /// <c>RunsOnMainThread</c> / <c>PromptSnippet</c> / <c>PromptGuidelines</c> 在这里定格
    /// （<c>Label = Name</c>、<c>SourceName = null</c>、<c>RunsOnMainThread = false</c>、两个提示位 <c>null</c>）；
    /// <c>ParameterSchema</c> 直接给 <see cref="ITool.Parameters"/>（同一引用，schema 不复制）。</para>
    /// <para><b>已销毁 / 已取消都抛</b>：先 <c>ct.ThrowIfCancellationRequested()</c> 再 <c>ThrowIfDisposed()</c>
    /// （与 <see cref="SetActiveTools"/> 的"参数类错误在前"同一口径：取消是调用方的即时意图）。</para>
    /// <para><b>非 <c>async</c> 实现</b>：本方法没有真正的 await 点，写成 <c>async</c> 会触发 CS1998；
    /// 直接返回已完成的 <see cref="Task{TResult}"/>。</para>
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> 已取消。</exception>
    /// <exception cref="ObjectDisposedException">已 <see cref="Dispose"/>。</exception>
    internal Task<IReadOnlyList<ToolInfo>> GetCatalogAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        var active = Volatile.Read(ref _active);
        var activeNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in active) activeNames.Add(tool.Name);

        var catalog = new ToolInfo[_entries.Length];
        for (var i = 0; i < _entries.Length; i++)
        {
            var entry = _entries[i];
            var tool = entry.Tool;
            catalog[i] = new ToolInfo(
                Name: tool.Name,
                Label: tool.Name,
                Description: tool.Description,
                ParameterSchema: tool.Parameters,
                Source: entry.Source,
                SourceName: null,
                RunsOnMainThread: false,
                ExecutionMode: tool.ExecutionMode,
                IsActive: activeNames.Contains(tool.Name),
                PromptSnippet: null,
                PromptGuidelines: null);
        }

        return Task.FromResult<IReadOnlyList<ToolInfo>>(catalog);
    }

    /// <summary>幂等（重复调用不抛）：置 <c>_disposed</c>，<b>不清任何依赖引用</b>。</summary>
    /// <remarks>
    /// <para><b>为什么不清引用</b>（<c>spec</c> §4.9）：它没有非托管资源；而"关闭超时后仍在飞的 run"手里还握着
    /// 这个实例（以及它捕获的 <see cref="SessionFacts"/> / <see cref="SessionState"/>），置空只会让那次 run 在收尾时
    /// NRE。<c>_entries</c> 与 <c>_active</c> 也一并留着。</para>
    /// </remarks>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
    }

    /// <summary>已销毁则抛（外部入口用）。</summary>
    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(ToolRegistry));
    }

    /// <summary>注册表里是否有这个工具名（注册序线性扫；工具数是个位数～几十，不开字典）。</summary>
    private bool Contains(string name)
    {
        foreach (var entry in _entries)
        {
            if (string.Equals(entry.Tool.Name, name, StringComparison.Ordinal)) return true;
        }

        return false;
    }

    /// <summary>把一个候选列表并进 <paramref name="merged"/>：同名原位替换（后一条赢），新名字追加。</summary>
    private static void Merge(List<Entry> merged, IReadOnlyList<ITool> tools, ToolSource source, string paramName)
    {
        for (var i = 0; i < tools.Count; i++)
        {
            var tool = tools[i];
            if (tool is null)
                throw new ArgumentException("工具列表不能包含 null 元素", paramName);

            var slot = -1;
            for (var j = 0; j < merged.Count; j++)
            {
                if (string.Equals(merged[j].Tool.Name, tool.Name, StringComparison.Ordinal))
                {
                    slot = j;
                    break;
                }
            }

            if (slot >= 0)
                merged[slot] = new Entry(tool, source);    // 同名：原位替换（保持注册序；来源跟着后一条）
            else
                merged.Add(new Entry(tool, source));       // 新名：按候选顺序追加
        }
    }

    /// <summary>一个注册项：工具实例 + 它从哪来（<see cref="ToolSource"/>）。</summary>
    private readonly struct Entry
    {
        internal Entry(ITool tool, ToolSource source)
        {
            Tool = tool;
            Source = source;
        }

        internal ITool Tool { get; }

        internal ToolSource Source { get; }
    }
}
