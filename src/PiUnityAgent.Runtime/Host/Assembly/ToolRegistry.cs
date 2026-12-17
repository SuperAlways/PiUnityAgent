using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Agent;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Host.Assembly;

// 六步里的第 ④ 步（18 §二）：ToolRegistry(DefaultTools, options.Tools) 的落点。
// P6 起 builtin 传内置五件文件工具（28 v1.4——39 §三之三；宿主未实现 IWorkspaceRootSource 时传空表）；内部件，不进公共 API。

/// <summary>工具册（<c>18</c> §二 第 ④ 步：<c>new ToolRegistry(DefaultTools, options.Tools)</c>）。</summary>
/// <remarks>
/// <para><b>合并（<c>D-045</c>）</b>：候选 = <c>builtin</c> 在前、<c>user</c> 在后；同名<b>后者覆盖前者且原位替换</b>——
/// 注册序不变（builtin 的顺序；被 user 覆盖的那一格换成 user 的实例），只有 user 才有的名字按 <c>options.Tools</c>
/// 的顺序追加。每条记 <see cref="ToolSource"/>（<c>builtin → Builtin</c> / <c>user → Custom</c>）与
/// <see cref="Entry.SourceName"/>（构造期的 builtin / user 注册项为 <c>null</c>；动态注册可携带扩展名）。</para>
/// <para><b>动态注册（COW + undo）</b>：<see cref="AddTool"/> / <see cref="AddGuard"/> 供扩展注册面在运行期增量注册。
/// 每次成功调用都在既有 <see cref="_gate"/> 内建新数组 / 新字典并换引用（旧快照一个字节都不改），返回的 undo 闭包
/// 把调用前的快照原样换回（含 <c>Status.ActiveToolNames</c>）——重复调用幂等。读侧一律
/// <see cref="Volatile.Read{T}(ref T)"/> 取当前快照，不拿锁。锁内只做数组 / 字典构建与换引用，不 await、不发布事件。</para>
/// <para><b>初始 active = 全部注册项</b>（<c>18</c> §三之一「注册即激活」），构造结尾把全部名字写进
/// <see cref="SessionState.Status"/> 的 <c>ActiveToolNames</c>——装配链为此把 <see cref="SessionState"/>
/// 的构造点从 <see cref="AgentLoop"/> 挪到了工厂的 <c>session</c> 步。</para>
/// <para><b>active 快照可跨线程读</b>：<see cref="SetActiveTools"/> 主线程可调、loop 线程读 <see cref="Active"/>，
/// 所以换引用与写 <c>Status</c> 在同一把锁里（<see cref="_gate"/>），读侧只 <see cref="Volatile.Read{T}(ref T)"/>，
/// 拿到的是不可变数组。<b>锁内不 await</b>（本类没有异步临界区）。</para>
/// <para><b><see cref="Dispose"/> 不清依赖引用</b>：它没有非托管资源；清空只会把"关闭超时后仍在飞的 run"变成 NRE
/// （<c>spec</c> §4.9）。销毁后外部入口（<see cref="SetActiveTools"/> / <see cref="GetCatalogAsync"/>）抛
/// <see cref="ObjectDisposedException"/>。</para>
/// <para><b>下半（Task 9）</b>：适配器缓存（<see cref="AllAgentTools"/> / <see cref="ActiveAgentTools"/>）、
/// Guard 链（<see cref="CheckGuardAsync"/>）、程序化调用（<see cref="RunToolAsync"/>）、嵌套调用
/// （<see cref="ExecuteNestedAsync"/> / <see cref="TryTakeNestedCalls"/>）。嵌套调用走完整管线
/// （<c>Core.Agent.ToolExecution.RunToolCallAsync</c>），事件由本类自己发（嵌套不经过 <c>AgentLoop</c> 的 emit）。</para>
/// <para><b>写保护预写（P5.8）</b>：顶层 <c>Accumulative</c> 预写在适配器里（<see cref="ExecuteFromCoreAsync"/>）——
/// 调工具之前先写 <c>tool_pending</c> → <c>tool_dispatched</c>，预写前有未裁决隔离则直接回 <c>IsError</c> 结果；
/// 嵌套与程序化调用（<see cref="RunToolAsync"/> / <see cref="ExecuteNestedAsync"/>）由 <c>AsyncLocal</c> 标记抑制，不预写。</para>
/// <para><b>写保护恢复（P5.8 §B）</b>：<see cref="TryResolve"/> 按名查全注册表；<see cref="ExecuteRecoveredAsync"/> /
/// <see cref="ReconcileRecoveredAsync"/> + <see cref="CreateRecoveredContext"/> 供 <see cref="Quarantine.RecoverAsync"/> 用——
/// 一次性 <see cref="NestedCallRecorder"/>、不预写、不发事件；缺工具 / 抛异常都归一成结果（不抛）。</para>
/// <para><b>域 B 主线程编组（P5.9 §4.4）</b>：<see cref="IMainThreadTool"/> 的 <c>ExecuteAsync</c> / <c>ReconcileAsync</c> 经
/// 构造注入的 <see cref="IMainThread"/> 与 <see cref="DispatchAsync{T}"/> 编组（顶层运行期跨线程等待时 Phase 成对翻
/// <c>WaitingMainThread</c> → <c>ToolRunning</c>）；写保护预写仍在 loop 线程、派发之前。</para>
/// </remarks>
internal sealed class ToolRegistry : IDisposable
{
    /// <summary>合并后的注册项（注册序、名字唯一）。COW 快照：构造与 <see cref="AddTool"/> 换引用。</summary>
    private Entry[] _entries;

    private readonly SessionFacts _facts;
    private readonly SessionState _state;
    private readonly EventDispatcher _events;

    /// <summary>Guard 链（注册顺序 = 调用顺序）。COW 快照：构造与 <see cref="AddGuard"/> 换引用。</summary>
    private IToolGuard[] _guards;

    private readonly string _sessionKey;

    /// <summary>主线程编组通道（P5.9 域 B）：<c>null</c> = 不编组（直接执行）。</summary>
    private readonly IMainThread? _mainThread;

    /// <summary>保护 <see cref="_entries"/> / <see cref="_adapters"/> / <see cref="_allAgentTools"/> /
    /// <see cref="_active"/> / <see cref="_activeAgentTools"/> / <see cref="_guards"/> 的换引用与
    /// <c>Status.ActiveToolNames</c> 的同步写入（主线程写、loop 线程读）。</summary>
    private readonly object _gate = new object();

    /// <summary>当前 active 的 <see cref="ITool"/> 快照（注册序）。只换引用、不原地改。</summary>
    private ITool[] _active;

    /// <summary>适配器缓存：<b>按 <see cref="ITool"/> 引用相等</b>（同一次注册只 <c>ToAgentTool</c> 一次）。
    /// COW 快照：<see cref="AddTool"/> 以旧表全部条目为种子建新字典后换引用（旧字典留给 undo；
    /// 被替换工具的键仍保留在缓存里，供旧快照与重新注册复用）。</summary>
    private Dictionary<ITool, AgentTool> _adapters;

    /// <summary>全注册表的适配器快照（注册序）。COW 快照：构造与 <see cref="AddTool"/> 换引用。</summary>
    private AgentTool[] _allAgentTools;

    /// <summary>当前 active 的适配器快照（注册序）；<see cref="SetActiveTools"/> 换引用。</summary>
    private AgentTool[] _activeAgentTools;

    /// <summary>暂存表的锁：只护 <see cref="_pendingNested"/> 的增删（不跨 <c>await</c>、锁内不发布事件）。</summary>
    private readonly object _pendingGate = new object();

    /// <summary>顶层调用的递归器暂存表（<c>ToolCallId</c> → 递归器）；loop / <see cref="RunToolAsync"/> 执行完取走。</summary>
    private readonly Dictionary<string, NestedCallRecorder> _pendingNested =
        new Dictionary<string, NestedCallRecorder>(StringComparer.Ordinal);

    /// <summary>当前正在执行的父递归器（<c>AsyncLocal</c>：流向异步子调用，嵌套调用靠它决定记到哪个递归器）。</summary>
    private readonly AsyncLocal<NestedCallRecorder?> _currentNested = new AsyncLocal<NestedCallRecorder?>();

    /// <summary>抑制写保护预写（程序化 / 嵌套调用）：<c>true</c> = 不写 <c>tool_pending</c> / <c>tool_dispatched</c>（P5.8，spec §4.2.1）。</summary>
    private readonly AsyncLocal<bool> _suppressJournal = new AsyncLocal<bool>();

    /// <summary>正在执行的顶层 <c>Accumulative</c> 写（<see cref="InFlightWrite"/> 的后备字段；<see cref="Volatile"/> 读写）。</summary>
    private ToolInvocation? _inFlightWrite;

    /// <summary>注入通道（P5.8 spec §4.6 / §7.2-22）：装配期由工厂 <see cref="AttachInjector"/> 指向 <c>AgentLoop.InjectMessageAsync</c>；<c>null</c> = 未接线。</summary>
    private Func<InjectedMessage, CancellationToken, Task>? _injector;

    private bool _disposed;

    /// <summary>合并 <paramref name="builtin"/> 与 <paramref name="user"/> 并登记全部注册项为初始 active。</summary>
    /// <param name="builtin">内置工具（在前；工厂第 ④ 步传内置五工具，宿主未实现 <c>IWorkspaceRootSource</c> 时传空表）。</param>
    /// <param name="user">用户工具（<c>options.Tools</c>；同名原位覆盖内置，仅 user 有的追加）。</param>
    /// <param name="facts">事实底座（未注册名诊断的落点）。</param>
    /// <param name="state">会话状态（<c>ActiveToolNames</c> / <c>CurrentTool</c> / 用量的落点；装配链提前造好，与 <see cref="AgentLoop"/> 共用一份）。</param>
    /// <param name="events">事件分发器（工具事件 <c>ToolStarted</c> / <c>ToolEnded</c> 的落点）。</param>
    /// <param name="guards">写保护链（注册顺序 = 调用顺序）。</param>
    /// <param name="sessionKey">业务键（<c>ToolContext.SessionKey</c>）。</param>
    /// <param name="mainThread">主线程编组通道（P5.9 域 B，可选）：<c>null</c> = 不编组（直接执行）；工厂传 <c>host.MainThread</c>。</param>
    /// <exception cref="ArgumentNullException">任一列表、<paramref name="facts"/>、<paramref name="state"/>、<paramref name="events"/> 或 <paramref name="sessionKey"/> 为 <c>null</c>。</exception>
    /// <exception cref="ArgumentException">列表里含 <c>null</c> 元素（早失败；null 工具没有可调用的成员）。</exception>
    internal ToolRegistry(IReadOnlyList<ITool> builtin, IReadOnlyList<ITool> user,
        SessionFacts facts, SessionState state, EventDispatcher events,
        IReadOnlyList<IToolGuard> guards, string sessionKey, IMainThread? mainThread = null)
    {
        if (builtin is null) throw new ArgumentNullException(nameof(builtin));
        if (user is null) throw new ArgumentNullException(nameof(user));
        if (facts is null) throw new ArgumentNullException(nameof(facts));
        if (state is null) throw new ArgumentNullException(nameof(state));
        if (events is null) throw new ArgumentNullException(nameof(events));
        if (guards is null) throw new ArgumentNullException(nameof(guards));
        if (sessionKey is null) throw new ArgumentNullException(nameof(sessionKey));

        _facts = facts;
        _state = state;
        _events = events;
        _guards = guards.ToArray();
        _sessionKey = sessionKey;
        _mainThread = mainThread;

        // 同一张表按顺序吃两个列表：同名查回原槽位换成后一条（保持注册序），新名字追加。
        var merged = new List<Entry>(builtin.Count + user.Count);
        Merge(merged, builtin, ToolSource.Builtin, nameof(builtin));
        Merge(merged, user, ToolSource.Custom, nameof(user));
        _entries = merged.ToArray();

        // 适配器按 ITool 缓存（引用相等）：每个注册项只 ToAgentTool 一次。
        _adapters = new Dictionary<ITool, AgentTool>(_entries.Length, ReferenceComparer.Instance);
        var allAdapters = new AgentTool[_entries.Length];
        for (var i = 0; i < _entries.Length; i++)
        {
            var tool = _entries[i].Tool;
            var adapter = ToolAdapter.ToAgentTool(tool, ExecuteFromCoreAsync);
            _adapters[tool] = adapter;
            allAdapters[i] = adapter;
        }

        _allAgentTools = allAdapters;

        // 初始 active = 全部注册项（18 §三之一：注册即激活）；构造结尾先把快照与 Status 一起立起来。
        var active = new ITool[_entries.Length];
        var names = new string[_entries.Length];
        for (var i = 0; i < _entries.Length; i++)
        {
            active[i] = _entries[i].Tool;
            names[i] = _entries[i].Tool.Name;
        }

        _active = active;
        _activeAgentTools = allAdapters;
        _state.SetActiveToolNames(names);
    }

    /// <summary>当前 active 的 <see cref="ITool"/> 快照（注册序）。</summary>
    /// <remarks>返回的是换引用后的不可变数组：旧快照不会在下一次 <see cref="SetActiveTools"/> 时被改。</remarks>
    internal IReadOnlyList<ITool> Active => Volatile.Read(ref _active);

    /// <summary>当前 active 的适配器快照（注册序）：loop 的 <c>context.Tools</c> 与嵌套调用的上下文用。</summary>
    /// <remarks>只在 <see cref="SetActiveTools"/> 时换引用（旧快照不变）；读侧用 <see cref="Volatile.Read{T}(ref T)"/>，不抛（已销毁也照常读）。</remarks>
    internal IReadOnlyList<AgentTool> ActiveAgentTools => Volatile.Read(ref _activeAgentTools);

    /// <summary>全注册表的适配器快照（注册序）：<see cref="RunToolAsync"/> 与嵌套调用的解析范围 = 全注册表。</summary>
    /// <remarks>只在构造 / <see cref="AddTool"/> / undo 时换引用（旧快照不变）；读侧用 <see cref="Volatile.Read{T}(ref T)"/>，不抛（已销毁也照常读）。</remarks>
    internal IReadOnlyList<AgentTool> AllAgentTools => Volatile.Read(ref _allAgentTools);

    /// <summary>当前正在执行的顶层 <c>Accumulative</c> 调用（没有 → <c>null</c>）；<c>AbortAsync</c> 的「在飞写」判据（P5.8 Task 9）。</summary>
    /// <remarks>写者只有 <see cref="ExecuteFromCoreAsync"/>（预写成功后置入、工具返回 / 异常后清空）；读侧任意线程，走 <see cref="Volatile.Read{T}(ref T)"/>。</remarks>
    internal ToolInvocation? InFlightWrite => Volatile.Read(ref _inFlightWrite);

    /// <summary>按名字在<b>全注册表</b>里找工具（恢复扫描 / 对账 / 数据损坏判据用；线性扫，工具数是个位数～几十）。</summary>
    /// <param name="name">工具名（序数比较）；<c>null</c> / 空串 / 未注册 → <c>false</c>。</param>
    /// <param name="tool">找到的工具；没找到时是 <c>null</c>（调用方必须先看返回值）。</param>
    /// <returns><c>true</c> = 找到。</returns>
    internal bool TryResolve(string name, out ITool tool)
    {
        var entries = Volatile.Read(ref _entries);
        if (name is not null)
        {
            foreach (var entry in entries)
            {
                if (string.Equals(entry.Tool.Name, name, StringComparison.Ordinal))
                {
                    tool = entry.Tool;
                    return true;
                }
            }
        }

        tool = null!;
        return false;
    }

    /// <summary>恢复执行用的 <see cref="IToolContext"/>：与 <see cref="ExecuteFromCoreAsync"/> 同形，递归器是一次性的新 <see cref="NestedCallRecorder"/>。</summary>
    /// <param name="invocation">这次调用（<c>ToolCallId</c> 成为递归器的父 id）。</param>
    /// <returns>工具上下文（<c>_sessionKey</c> + 新递归器 + 本注册表）。</returns>
    internal ToolContext CreateRecoveredContext(ToolInvocation invocation)
        => new ToolContext(_facts, _state, _sessionKey, invocation, new NestedCallRecorder(invocation.ToolCallId), this);

    /// <summary>恢复执行（spec §4.2.2）：工具缺失 / <c>ExecuteAsync</c> 抛一律归一成 <c>IsError</c> 结果，不抛、不预写、不发事件。</summary>
    /// <param name="toolName">工具名（全注册表解析）。</param>
    /// <param name="invocation">这次调用（调用方已从 <c>tool_pending.args</c> / <c>ToolCall.Arguments</c> 还原）。</param>
    /// <param name="ct">取消（恢复路径传 <see cref="CancellationToken.None"/>）。</param>
    /// <returns>工具结果；工具缺失 → <c>"工具 &lt;name&gt; 不存在，未执行"</c>；抛 → <c>ex.Message</c>。</returns>
    internal async Task<AgentToolResult> ExecuteRecoveredAsync(string toolName, ToolInvocation invocation, CancellationToken ct)
    {
        if (!TryResolve(toolName, out var tool))
            return AgentToolResult.FromError("工具 " + toolName + " 不存在，未执行");

        try
        {
            return await DispatchAsync(
                tool, () => tool.ExecuteAsync(invocation, CreateRecoveredContext(invocation), ct), ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return AgentToolResult.FromError(ex.Message);
        }
    }

    /// <summary>恢复对账（spec §4.2.2）：调工具的 <see cref="ITool.ReconcileAsync"/>；工具缺失 → <c>Unknown</c>，异常由调用方 catch。</summary>
    /// <param name="toolName">工具名（全注册表解析）。</param>
    /// <param name="invocation">这次调用。</param>
    /// <param name="ct">取消（恢复路径传 <see cref="CancellationToken.None"/>）。</param>
    /// <returns>对账结论；工具缺失 → <c>new ToolReconcile(Unknown, null)</c>。</returns>
    /// <remarks>域 B（<see cref="IMainThreadTool"/>）经 <see cref="DispatchAsync{T}"/> 编组到主线程；返回值仍是 <see cref="ValueTask{TResult}"/>。</remarks>
    internal async ValueTask<ToolReconcile> ReconcileRecoveredAsync(string toolName, ToolInvocation invocation, CancellationToken ct)
    {
        if (!TryResolve(toolName, out var tool))
            return new ToolReconcile(ReconcileVerdict.Unknown, null);

        return await DispatchAsync(
            tool, () => tool.ReconcileAsync(invocation, CreateRecoveredContext(invocation), ct).AsTask(), ct).ConfigureAwait(false);
    }

    /// <summary>这个工具是不是累加型副作用（<see cref="SideEffectKind.Accumulative"/>）：扫<b>全注册表</b>，不只看 active。</summary>
    /// <param name="toolName">工具名；<c>null</c> / 空串 / 未注册 → <c>false</c>。</param>
    /// <remarks>
    /// <para><b>全注册表而非 active</b>：调用方问的是"这个名字的工具本身会不会往世界里累加东西"（给 Guard / 确认策略用），
    /// 与这一轮激活了哪些工具无关；激活集一变就查不到会漏掉刚被停用的那一个。</para>
    /// <para><b>线性扫</b>：与 <see cref="Contains"/> 同口径（工具数是个位数～几十，不开字典）。同名项在构造合并后唯一。</para>
    /// </remarks>
    internal bool IsAccumulative(string toolName)
    {
        if (toolName is null) return false;

        var entries = Volatile.Read(ref _entries);
        foreach (var entry in entries)
        {
            if (string.Equals(entry.Tool.Name, toolName, StringComparison.Ordinal))
                return entry.Tool.SideEffect == SideEffectKind.Accumulative;
        }

        return false;
    }

    /// <summary>动态注册（或同名原位替换）一个工具，返回恢复调用前快照的 undo 闭包。</summary>
    /// <param name="tool">工具实例；按引用复用适配器缓存。</param>
    /// <param name="source">工具来源（扩展 = <see cref="ToolSource.Extension"/>）。</param>
    /// <param name="sourceName">来源名（扩展名；builtin / user 可传 <c>null</c>）。</param>
    /// <param name="defaultActive">是否把 <paramref name="tool"/> 的名字并入 active 名字集合（<c>false</c> = 保持原集合）。</param>
    /// <returns>undo：把调用前的 <c>_entries</c> / <c>_adapters</c> / <c>_allAgentTools</c> / <c>_active</c> /
    /// <c>_activeAgentTools</c> 与 <c>Status.ActiveToolNames</c> 原样换回（幂等）。</returns>
    /// <remarks>
    /// <para><b>COW + undo</b>：锁内建新数组 / 新字典再 <see cref="Volatile.Write{T}(ref T, T)"/> 换引用（旧快照一个字节都不改），
    /// 读侧只 <see cref="Volatile.Read{T}(ref T)"/>；返回的 undo 闭包同样在 <see cref="_gate"/> 内把旧引用换回，
    /// 不校验已销毁（扩展注销可在会话销毁后收尾）。</para>
    /// <para><b>同名原位替换</b>（保持注册序；<see cref="Entry.Source"/> / <see cref="Entry.SourceName"/> 换成新的），
    /// 新名追加到末尾；适配器按 <see cref="ITool"/> 引用复用——新字典先以旧 <c>_adapters</c> <b>全部条目为种子</b>，
    /// 只为缺键的工具调 <c>ToAgentTool</c>（<c>keys(旧表) ⊆ keys(新表)</c>：被原位替换掉的旧工具键也不丢，
    /// <see cref="SetActiveTools"/> 锁外先后读 <c>_entries</c> / <c>_adapters</c> 两份快照时不会缺键，
    /// 旧工具日后重新注册也复用同一适配器）。</para>
    /// <para><b>active 重投影</b>：active 名字集合 = 原 active 名字集合（<c>defaultActive</c> 时再并上 <c>tool.Name</c>），
    /// 按新 <c>_entries</c> 的注册序重排生成 <c>_active</c> / <c>_activeAgentTools</c> 与 <c>Status.ActiveToolNames</c>——
    /// 同名替换后 active 指向新实例（原 active 名字仍保留）。</para>
    /// </remarks>
    /// <exception cref="ObjectDisposedException">已 <see cref="Dispose"/>。</exception>
    /// <exception cref="ArgumentNullException"><paramref name="tool"/> 为 <c>null</c>。</exception>
    /// <exception cref="ArgumentException"><paramref name="tool"/> 的 <see cref="ITool.Name"/> 为 <c>null</c> 或空串。</exception>
    internal Action AddTool(ITool tool, ToolSource source, string? sourceName, bool defaultActive)
    {
        ThrowIfDisposed();
        if (tool is null) throw new ArgumentNullException(nameof(tool));
        if (string.IsNullOrEmpty(tool.Name)) throw new ArgumentException("工具名不能为空", nameof(tool));

        lock (_gate)
        {
            var oldEntries = Volatile.Read(ref _entries);
            var oldAdapters = Volatile.Read(ref _adapters);
            var oldAllAgentTools = Volatile.Read(ref _allAgentTools);
            var oldActive = Volatile.Read(ref _active);
            var oldActiveAgentTools = Volatile.Read(ref _activeAgentTools);
            var oldActiveNames = _state.Status.ActiveToolNames;

            var name = tool.Name;
            var entry = new Entry(tool, source, sourceName);

            // 同名原位替换（保持注册序），新名追加。
            var slot = -1;
            for (var i = 0; i < oldEntries.Length; i++)
            {
                if (string.Equals(oldEntries[i].Tool.Name, name, StringComparison.Ordinal))
                {
                    slot = i;
                    break;
                }
            }

            var newEntries = new Entry[slot >= 0 ? oldEntries.Length : oldEntries.Length + 1];
            Array.Copy(oldEntries, newEntries, oldEntries.Length);
            if (slot >= 0) newEntries[slot] = entry;
            else newEntries[oldEntries.Length] = entry;

            // 适配器按 ITool 引用复用：新字典以旧表全部条目为种子（被原位替换掉的旧工具键也保留——旧快照里的工具
            // 在 SetActiveTools 锁外两份快照交错时不会缺键；旧工具重新注册也复用同一适配器），再为当前 entries 补缺。
            // 旧字典引用留给 undo / 旧快照（COW：不改旧字典）。
            var newAdapters = new Dictionary<ITool, AgentTool>(oldAdapters.Count + newEntries.Length, ReferenceComparer.Instance);
            foreach (var pair in oldAdapters) newAdapters.Add(pair.Key, pair.Value);
            var newAllAgentTools = new AgentTool[newEntries.Length];
            for (var i = 0; i < newEntries.Length; i++)
            {
                var entryTool = newEntries[i].Tool;
                if (!newAdapters.TryGetValue(entryTool, out var adapter))
                {
                    adapter = ToolAdapter.ToAgentTool(entryTool, ExecuteFromCoreAsync);
                    newAdapters[entryTool] = adapter;
                }

                newAllAgentTools[i] = adapter;
            }

            // active 名字集合 = 原集合（defaultActive 时并上 {name}），按新注册序重投影。
            var activeNames = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < oldActive.Length; i++) activeNames.Add(oldActive[i].Name);
            if (defaultActive) activeNames.Add(name);

            var activeTools = new List<ITool>(newEntries.Length);
            var activeAdapters = new List<AgentTool>(newEntries.Length);
            var activeToolNames = new List<string>(newEntries.Length);
            for (var i = 0; i < newEntries.Length; i++)
            {
                var entryTool = newEntries[i].Tool;
                if (!activeNames.Contains(entryTool.Name)) continue;

                activeTools.Add(entryTool);
                activeAdapters.Add(newAllAgentTools[i]);
                activeToolNames.Add(entryTool.Name);
            }

            var newActive = activeTools.ToArray();
            var newActiveAgentTools = activeAdapters.ToArray();
            var newActiveNames = activeToolNames.ToArray();

            Volatile.Write(ref _entries, newEntries);
            Volatile.Write(ref _adapters, newAdapters);
            Volatile.Write(ref _allAgentTools, newAllAgentTools);
            Volatile.Write(ref _active, newActive);
            Volatile.Write(ref _activeAgentTools, newActiveAgentTools);
            _state.SetActiveToolNames(newActiveNames);

            return () =>
            {
                lock (_gate)
                {
                    Volatile.Write(ref _entries, oldEntries);
                    Volatile.Write(ref _adapters, oldAdapters);
                    Volatile.Write(ref _allAgentTools, oldAllAgentTools);
                    Volatile.Write(ref _active, oldActive);
                    Volatile.Write(ref _activeAgentTools, oldActiveAgentTools);
                    _state.SetActiveToolNames(oldActiveNames);
                }
            };
        }
    }

    /// <summary>动态追加一个 Guard 到链尾（= 构造期 <c>guards</c> 之后），返回恢复旧数组的 undo 闭包。</summary>
    /// <param name="guard">护栏；调用序 = 注册序。</param>
    /// <returns>undo：把 <c>_guards</c> 换回调用前的数组（幂等）。</returns>
    /// <remarks>COW 数组换引用（<see cref="_gate"/> 内）；<see cref="CheckGuardAsync"/> 读局部快照，旧数组一个字节都不改。</remarks>
    /// <exception cref="ObjectDisposedException">已 <see cref="Dispose"/>。</exception>
    /// <exception cref="ArgumentNullException"><paramref name="guard"/> 为 <c>null</c>。</exception>
    internal Action AddGuard(IToolGuard guard)
    {
        ThrowIfDisposed();
        if (guard is null) throw new ArgumentNullException(nameof(guard));

        lock (_gate)
        {
            var oldGuards = Volatile.Read(ref _guards);
            var newGuards = new IToolGuard[oldGuards.Length + 1];
            Array.Copy(oldGuards, newGuards, oldGuards.Length);
            newGuards[oldGuards.Length] = guard;
            Volatile.Write(ref _guards, newGuards);

            return () =>
            {
                lock (_gate)
                {
                    Volatile.Write(ref _guards, oldGuards);
                }
            };
        }
    }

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
        var entries = Volatile.Read(ref _entries);
        var adapters = Volatile.Read(ref _adapters);
        var effective = new List<string>(requested.Count);
        var active = new List<ITool>(requested.Count);
        foreach (var entry in entries)
        {
            var name = entry.Tool.Name;
            if (!requested.Contains(name)) continue;

            effective.Add(name);
            active.Add(entry.Tool);
        }

        var effectiveNames = effective.ToArray();
        var activeTools = active.ToArray();
        var activeAdapters = new AgentTool[activeTools.Length];
        for (var i = 0; i < activeTools.Length; i++) activeAdapters[i] = adapters[activeTools[i]];

        lock (_gate)
        {
            Volatile.Write(ref _active, activeTools);                // 读侧（Active / GetCatalogAsync）用 Volatile.Read（ARM64 / Unity 移动端）
            Volatile.Write(ref _activeAgentTools, activeAdapters);   // 每次调用换新引用（旧快照不变）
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
    /// （<c>Label = Name</c>、<c>SourceName = entry.SourceName</c>、<c>RunsOnMainThread = tool is IMainThreadTool</c>（P5.9 域 B 如实）、
    /// 两个提示位 <c>null</c>）；
    /// <c>SourceName</c> 取注册项的来源名（构造期 builtin / user 为 <c>null</c>，动态注册的扩展工具为扩展名）；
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

        var entries = Volatile.Read(ref _entries);
        var active = Volatile.Read(ref _active);
        var activeNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in active) activeNames.Add(tool.Name);

        var catalog = new ToolInfo[entries.Length];
        for (var i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            var tool = entry.Tool;
            catalog[i] = new ToolInfo(
                Name: tool.Name,
                Label: tool.Name,
                Description: tool.Description,
                ParameterSchema: tool.Parameters,
                Source: entry.Source,
                SourceName: entry.SourceName,
                RunsOnMainThread: tool is IMainThreadTool,
                ExecutionMode: tool.ExecutionMode,
                IsActive: activeNames.Contains(tool.Name),
                PromptSnippet: null,
                PromptGuidelines: null);
        }

        return Task.FromResult<IReadOnlyList<ToolInfo>>(catalog);
    }

    /// <summary>Guard 链 → Core 的 <c>BeforeToolCall</c>（spec §4.11）：按注册顺序问每个 Guard，首个非 <c>null</c> 裁决即短路。</summary>
    /// <param name="c">Core 交来的调用上下文（<c>ToolCall</c> / 已校验参数）。</param>
    /// <param name="ct">取消。</param>
    /// <returns><c>null</c> = 放行；否则 <see cref="BeforeToolCallResult"/>（<c>Block = true</c>、<c>Terminate = null</c>）。</returns>
    /// <remarks>
    /// <para><b>Guard 为空 → 直接放行</b>（不建上下文、不分配）。</para>
    /// <para><b>递归器与 <see cref="ExecuteFromCoreAsync"/> 共用同一个</b>（spec §4.11 / §7.14）：顶层调用按
    /// <c>ToolCallId</c> 在暂存表里取或建——Guard 里 <c>ctx.ExecuteToolAsync</c> 的嵌套记录记在父调用上并消耗父调用配额；
    /// 嵌套调用沿用 <see cref="_currentNested"/> 的局部递归器。</para>
    /// <para><b><c>RequireUserConfirmation = true</c></b>：P5.5 没有确认通道（24 种事件里没有"请求确认"）→ 与普通拒绝
    /// 同路径 + 一条诊断（<c>spec</c> §7.7）。</para>
    /// <para><b>Guard 自己抛</b>：不在这里 catch——让 Core 的 <c>PrepareToolCall catch-all</c> 归一
    /// （该工具的 toolResult 是异常文本；不是 Guard 的职责去 catch）。</para>
    /// </remarks>
    internal async Task<BeforeToolCallResult?> CheckGuardAsync(BeforeToolCallContext c, CancellationToken ct)
    {
        var guards = Volatile.Read(ref _guards);
        if (guards.Length == 0) return null;

        var invocation = new ToolInvocation(
            c.ToolCall.Id, ToolAdapter.InputIdOf(c.ToolCall.Id), c.ToolCall.Name, c.Args);
        var recorder = _currentNested.Value ?? GetOrAddPending(invocation.ToolCallId);
        var ctx = new ToolContext(_facts, _state, _sessionKey, invocation, recorder, this);

        for (var i = 0; i < guards.Length; i++)
        {
            var decision = await guards[i].CheckAsync(invocation, ctx, ct).ConfigureAwait(false);
            if (decision is null) continue;     // null = 放行

            if (decision.RequireUserConfirmation)
            {
                _facts.ReportDiagnostic(
                    "工具 " + c.ToolCall.Name + " 要求用户确认，本阶段无确认通道 → 按拒绝处理");
            }

            return new BeforeToolCallResult(Block: true, Reason: decision.Reason, Terminate: null);
        }

        return null;
    }

    /// <summary>程序化调用一个工具（spec §4.13）：不跑模型、不进对话历史；走完整管线（准备 / 校验 / Guard / 执行 / 归一）。</summary>
    /// <param name="name">工具名（解析范围 = 全注册表，不受 <see cref="SetActiveTools"/> 约束）。</param>
    /// <param name="args">工具参数（必须是 <see cref="JsonObject"/>）。</param>
    /// <param name="ct">取消（直接作 Core 的 <c>signal</c>：取消变成 <c>IsError</c> 的结果，不抛）。</param>
    /// <returns>工具结果（<see cref="AgentToolResult.IsError"/> 等原样）；未知工具 / 非对象参数也是 <c>IsError</c> 结果，不抛。</returns>
    /// <remarks>
    /// <para><b>自己发事件</b>（不经过 Core 的循环 <c>emit</c>）：<c>ToolStarted</c> 在调 <c>RunToolCallAsync</c> 之前
    /// （与 Core 的 <c>ExecuteOne</c> 同序）→ 执行 → <c>ToolEnded</c>（<c>finally</c>，含异常路径，保证与
    /// <c>ToolStarted</c> 的 <c>CallId</c> 配对）。两者 <c>ParentCallId</c> 恒 <c>null</c>（顶层）。</para>
    /// <para><b>不改对话历史 / Phase</b>：不 <c>AppendMessage</c>、不写 entry、不 <c>SetPhase</c>；
    /// 只在执行期间 <c>SetCurrentTool(name)</c>，<c>finally</c> 清回 <c>null</c>；<c>Usage</c> 非空时计入 <c>state</c> 总账。</para>
    /// <para><b>不做 <c>ThrowIfDisposed</c> 之外的锁</b>：与 run 内的工具执行不共享锁（与 <c>spec</c> §4.13 一致）。</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> 为 <c>null</c>。</exception>
    /// <exception cref="ObjectDisposedException">已 <see cref="Dispose"/>。</exception>
    internal async Task<AgentToolResult> RunToolAsync(string name, JsonNode args, CancellationToken ct)
    {
        ThrowIfDisposed();
        if (name is null) throw new ArgumentNullException(nameof(name));
        if (!Contains(name)) return AgentToolResult.FromError("Tool " + name + " not found");
        if (args is not JsonObject argsObject) return AgentToolResult.FromError("tool arguments must be a JSON object");

        var toolCall = new ToolCall
        {
            Id = "run-" + Guid.NewGuid().ToString("N").Substring(0, 8),
            Name = name,
            Arguments = argsObject,
        };
        var status = _state.Status;
        var syntheticAssistant = new AssistantMessage
        {
            Content = new ContentBlock[] { toolCall },
            Api = string.Empty,
            Provider = status.ProviderName,
            Model = status.ModelName,
            Usage = new Usage(),
            StopReason = StopReason.ToolUse,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        var context = new AgentContext
        {
            Messages = new List<Message>(_state.Messages),
            Tools = ActiveAgentTools,
        };
        var config = CreateConfig();
        var argsSummary = ToolAdapter.Summarize(argsObject.ToJsonString());

        _state.SetCurrentTool(name);
        _events.Publish(AgentSessionEventKind.ToolStarted, new ToolStartedPayload
        {
            CallId = toolCall.Id,
            ToolName = name,
            ArgsSummary = argsSummary,
            ParentCallId = null,
        });

        // 兜底占位：RunToolCallAsync 对工具失败/取消不抛（归一成 IsError outcome）；若基础设施真抛了，
        // finally 仍能发一条配对的 ToolEnded（异常照常向外传播）。
        var outcome = new AgentToolCallOutcome(toolCall, AgentToolResult.FromError("tool execution failed"), true);
        try
        {
            // 程序化调用不预写（spec §4.2.1）：不进对话历史，没有 tool_result 能闭环 pending。
            var previousSuppress = _suppressJournal.Value;
            _suppressJournal.Value = true;
            try
            {
                outcome = await ToolExecution.RunToolCallAsync(
                    toolCall, AllAgentTools, syntheticAssistant, context, config, ct).ConfigureAwait(false);
            }
            finally
            {
                _suppressJournal.Value = previousSuppress;
            }
        }
        finally
        {
            _state.SetCurrentTool(null);
            _events.Publish(AgentSessionEventKind.ToolEnded, new ToolEndedPayload
            {
                CallId = toolCall.Id,
                ToolName = name,
                IsError = outcome.IsError,
                DurationMs = outcome.DurationMs ?? 0,
                ResultSummary = ToolAdapter.Summarize(ToolAdapter.TextOf(outcome.Result.Content)),
                ParentCallId = null,
            });
            _ = TryTakeNestedCalls(toolCall.Id);
        }

        if (outcome.Result.Usage is { } usage) _state.AddUsage(usage);
        return outcome.Result;
    }

    /// <summary>工具内部调另一个工具（spec §4.12 的 2–6；走完整管线）。失败不抛——一律返回 <c>IsError</c> 的 outcome。</summary>
    /// <param name="parent">发起嵌套调用的父工具调用（<c>ToolCallId</c> 成为子事件的 <c>ParentCallId</c>）。</param>
    /// <param name="parentRecorder">父调用的递归器（配额与记录都记在它上面）。</param>
    /// <param name="name">要调的工具名（解析范围 = 全注册表）。</param>
    /// <param name="args">参数；<c>null</c> = 空对象；非 <c>JsonObject</c> 且非 <c>null</c> → 错误 outcome。</param>
    /// <param name="ct">取消。</param>
    /// <returns>子调用的 outcome（<c>toolCall</c> 是合成的子调用）。</returns>
    /// <remarks>
    /// <para><b>配额先于一切</b>：<c>TryReserve</c> 失败 → 记一条 <c>Unfinished</c>（<c>ArgumentsBytes</c> 记大小）、
    /// 不执行、不发事件，返回文本以 <c>"nested call limit exceeded"</c> 开头的 <c>IsError</c> outcome。</para>
    /// <para><b>局部递归器</b>：执行期间 <c>AsyncLocal</c> 指向本次调用的局部递归器（子工具拿它当上下文里的递归器，
    /// 它自己的子调用记进它）；<c>finally</c> 还原。局部递归器<b>不登记进 <c>_pendingNested</c></b>、结束即弃——
    /// 所以只保留直接子调用（A→B→C 时 A 只看到 B）。</para>
    /// <para><b>事件</b>：<c>RunToolCallAsync</c> 不发事件，所以这里自己发 <c>ToolStarted</c> / <c>ToolEnded</c>
    /// （<c>ParentCallId = parent.ToolCallId</c>，直接父）。</para>
    /// </remarks>
    internal async ValueTask<AgentToolCallOutcome> ExecuteNestedAsync(
        ToolInvocation parent, NestedCallRecorder parentRecorder, string name, JsonNode? args, CancellationToken ct)
    {
        var childId = "nst-" + Guid.NewGuid().ToString("N").Substring(0, 8);

        int argsBytes;
        try
        {
            argsBytes = args is null ? 0 : Encoding.UTF8.GetByteCount(args.ToJsonString());
        }
        catch (Exception ex)
        {
            // 参数序列化失败（极端节点）：不抛、不执行，按错误结果返回并记一条 Error。
            var text = Truncate(ex.Message, NestedCallRecorder.MaxErrorChars);
            parentRecorder.Add(new NestedToolCallRecord
            {
                Id = childId,
                Name = name,
                Status = NestedToolCallStatus.Error,
                DurationMs = 0,
                Error = text,
            });
            return ErrorOutcome(new ToolCall { Id = childId, Name = name, Arguments = new JsonObject() }, text);
        }

        if (!parentRecorder.TryReserve(argsBytes))
        {
            var message = Truncate("nested call limit exceeded: " + name, NestedCallRecorder.MaxErrorChars);
            parentRecorder.Add(new NestedToolCallRecord
            {
                Id = childId,
                Name = name,
                Status = NestedToolCallStatus.Unfinished,
                ArgumentsBytes = argsBytes,
                Error = message,
            });
            return ErrorOutcome(new ToolCall { Id = childId, Name = name, Arguments = new JsonObject() }, message);
        }

        if (!Contains(name))
        {
            return RecordNestedError("Tool " + name + " not found");
        }

        if (args is not null && args is not JsonObject)
        {
            return RecordNestedError("tool arguments must be a JSON object");
        }

        var toolCall = new ToolCall
        {
            Id = childId,
            Name = name,
            Arguments = args as JsonObject ?? new JsonObject(),
        };
        var status = _state.Status;
        var syntheticAssistant = new AssistantMessage
        {
            Content = new ContentBlock[] { toolCall },
            Api = string.Empty,
            Provider = status.ProviderName,
            Model = status.ModelName,
            Usage = new Usage(),
            StopReason = StopReason.ToolUse,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        var context = new AgentContext
        {
            Messages = new List<Message>(_state.Messages),
            Tools = ActiveAgentTools,
        };
        var config = CreateConfig();
        var argsSummary = ToolAdapter.Summarize(toolCall.Arguments.ToJsonString());

        var localRecorder = new NestedCallRecorder(childId);
        var previous = _currentNested.Value;
        _currentNested.Value = localRecorder;

        AgentToolCallOutcome outcome;
        try
        {
            _events.Publish(AgentSessionEventKind.ToolStarted, new ToolStartedPayload
            {
                CallId = childId,
                ToolName = name,
                ArgsSummary = argsSummary,
                ParentCallId = parent.ToolCallId,
            });

            // 嵌套调用不预写（spec §4.2.1）：子调用的结果不是 toolResult message，写 pending 会永远闭不了环。
            var previousSuppress = _suppressJournal.Value;
            _suppressJournal.Value = true;
            try
            {
                outcome = await ToolExecution.RunToolCallAsync(
                    toolCall, AllAgentTools, syntheticAssistant, context, config, ct).ConfigureAwait(false);
            }
            finally
            {
                _suppressJournal.Value = previousSuppress;
            }

            _events.Publish(AgentSessionEventKind.ToolEnded, new ToolEndedPayload
            {
                CallId = childId,
                ToolName = name,
                IsError = outcome.IsError,
                DurationMs = outcome.DurationMs ?? 0,
                ResultSummary = ToolAdapter.Summarize(ToolAdapter.TextOf(outcome.Result.Content)),
                ParentCallId = parent.ToolCallId,
            });
        }
        finally
        {
            _currentNested.Value = previous;
        }

        parentRecorder.Add(new NestedToolCallRecord
        {
            Id = childId,
            Name = name,
            Arguments = args as JsonObject,
            Status = outcome.IsError ? NestedToolCallStatus.Error : NestedToolCallStatus.Ok,
            DurationMs = (int)(outcome.DurationMs ?? 0),
            Error = outcome.IsError
                ? Truncate(ToolAdapter.TextOf(outcome.Result.Content), NestedCallRecorder.MaxErrorChars)
                : null,
        });

        return outcome;

        AgentToolCallOutcome RecordNestedError(string message)
        {
            var text = Truncate(message, NestedCallRecorder.MaxErrorChars);
            parentRecorder.Add(new NestedToolCallRecord
            {
                Id = childId,
                Name = name,
                Arguments = args as JsonObject,
                ArgumentsBytes = args is null || args is JsonObject ? (int?)null : argsBytes,
                Status = NestedToolCallStatus.Error,
                DurationMs = 0,
                Error = text,
            });
            return ErrorOutcome(
                new ToolCall { Id = childId, Name = name, Arguments = args as JsonObject ?? new JsonObject() },
                text);
        }
    }

    /// <summary>取出并删掉某个顶层调用的嵌套记录快照（loop 在 <c>MessageEnd</c> 遇 <c>ToolResultMessage</c> 时调）。</summary>
    /// <param name="toolCallId">顶层工具调用的 <c>CallId</c>。</param>
    /// <returns>有记录 → 快照；没有 / 已被取走 / <paramref name="toolCallId"/> 为 <c>null</c> → <c>null</c>。不抛。</returns>
    internal NestedToolCalls? TryTakeNestedCalls(string toolCallId)
    {
        if (toolCallId is null) return null;

        NestedCallRecorder? recorder;
        lock (_pendingGate)
        {
            if (!_pendingNested.TryGetValue(toolCallId, out recorder)) return null;
            _pendingNested.Remove(toolCallId);
        }

        // 锁外取快照（锁只护字典）。
        return recorder.Snapshot();
    }

    /// <summary>适配器 Execute 的落点（spec §4.10 / §4.12）：拿到 <see cref="ToolInvocation"/> 后按是否嵌套建上下文并调工具。</summary>
    /// <remarks>
    /// <para><b>写保护预写（P5.8，spec §4.2.1）</b>：只有顶层 <c>Accumulative</c> 才预写——先查未裁决隔离（有则直接回
    /// <c>IsError</c> 的结果，不写 pending、不调工具），再依次写 <c>tool_pending</c> → <c>tool_dispatched</c>，两条都落盘后
    /// 才调 <see cref="ITool.ExecuteAsync"/>。预写抛异常照常上抛，由 <see cref="ToolAdapter"/> 的 catch 归一成
    /// <c>tool_execution_failed</c>（工具不执行）。嵌套 / 程序化调用由 <c>_suppressJournal</c> 抑制，不走预写。</para>
    /// <para><b>域 B 主线程编组（P5.9，spec §4.4）</b>：预写仍在 loop 线程、派发之前；只有真正调
    /// <see cref="ITool.ExecuteAsync"/> 的那一步经 <see cref="DispatchAsync{T}"/> 走 <c>IMainThread</c>
    /// （<c>_inFlightWrite</c> 在整个等待期间保持）。</para>
    /// </remarks>
    private async Task<AgentToolResult> ExecuteFromCoreAsync(ITool tool, ToolInvocation invocation, CancellationToken ct)
    {
        var inherited = _currentNested.Value;
        if (inherited is not null)
        {
            // 嵌套子工具：ExecuteNestedAsync 已把局部递归器设进 AsyncLocal → 直接用它建上下文。
            var nestedCtx = new ToolContext(_facts, _state, _sessionKey, invocation, inherited, this);
            return await DispatchAsync(tool, () => tool.ExecuteAsync(invocation, nestedCtx, ct), ct).ConfigureAwait(false);
        }

        // 顶层调用：复用 Guard 那一步登记的递归器（没有才新建并登记进暂存表）；调用期间设进 AsyncLocal，
        // 结束（含异常）还原。同一个 ToolCallId 只有一份递归器 → Guard 与工具本体共用配额与记录（spec §7.14）。
        var recorder = GetOrAddPending(invocation.ToolCallId);
        _currentNested.Value = recorder;
        try
        {
            var ctx = new ToolContext(_facts, _state, _sessionKey, invocation, recorder, this);
            var journaled = false;

            if (!_suppressJournal.Value && tool.SideEffect == SideEffectKind.Accumulative)
            {
                // 有未裁决隔离 → 暂停后续累加写（23 §七）：回 IsError 结果让模型知道，不写 pending、不调工具。
                if (Quarantine.HasUnresolvedQuarantine(_facts))
                    return AgentToolResult.FromError("存在未裁决的隔离写，后续 Accumulative 写已暂停；先调用 ResolveQuarantineAsync 裁决");

                await Quarantine.AppendPendingAsync(_facts, tool, invocation).ConfigureAwait(false);
                await Quarantine.AppendDispatchedAsync(_facts, invocation).ConfigureAwait(false);

                // 预写成功即刷新写保护计数（spec §4.2.1 的「预写后」刷新点）：工具执行期间 Status.PendingWriteCount 已是 1。
                Quarantine.RefreshCounts(_facts, _state);
                Volatile.Write(ref _inFlightWrite, invocation);
                journaled = true;
            }

            try
            {
                return await DispatchAsync(tool, () => tool.ExecuteAsync(invocation, ctx, ct), ct).ConfigureAwait(false);
            }
            finally
            {
                // 只清本次预写置入的那一格（评审 fix 1）：被抑制的程序化调用与 None/Idempotent 调用不预写，
                // 它们并发收尾时不能把另一条仍在飞的 Accumulative 写提前清掉（Task 9 的 Abort 超时判据依赖它）。
                if (journaled && ReferenceEquals(Volatile.Read(ref _inFlightWrite), invocation))
                    Volatile.Write(ref _inFlightWrite, null);
            }
        }
        finally
        {
            _currentNested.Value = null;
        }
    }

    /// <summary>域 B 编组（P5.9 spec §4.4 / §7.2-9）：<see cref="IMainThreadTool"/> 且注入的 <see cref="IMainThread"/> 不在当前线程时，
    /// 把 <paramref name="action"/> 编组过去；顶层运行期真正跨线程等待时把 Phase 翻成 <see cref="AgentPhase.WaitingMainThread"/>，
    /// <c>finally</c> 还原 <see cref="AgentPhase.ToolRunning"/>。</summary>
    /// <remarks>
    /// <para><b>不编组的三种情况</b>：不是 <see cref="IMainThreadTool"/>（普通工具）；<c>_mainThread == null</c>（直接构造注册表 / 老单测）；
    /// <c>_mainThread.IsMainThread</c>（已在主线程，省掉一次编组）。三者都直接 <c>await action()</c>。</para>
    /// <para><b>只有顶层运行期翻 Phase</b>：<c>_suppressJournal</c> 为 <c>true</c>（<c>RunToolAsync</c> / 嵌套）或当前 Phase 不是
    /// <see cref="AgentPhase.ToolRunning"/>（程序化调用的 <c>Idle</c>）时不翻——不发明 <c>WaitingMainThread</c>。
    /// 翻的话成对：进入等待前 <c>ToolRunning → WaitingMainThread</c>，<c>finally</c>（含异常 / 取消）还原 <c>WaitingMainThread → ToolRunning</c>。</para>
    /// <para><b>异常 / 取消</b>：<c>IMainThread.InvokeAsync</c> 的 fault / canceled 原样向上——由 <see cref="ToolAdapter"/> 的 catch
    /// 归一为 <c>tool_execution_failed</c>，或由 <see cref="ExecuteRecoveredAsync"/> 的 catch 归一为 <c>IsError</c> 文本；
    /// <c>ct</c> 原样透传给 <c>InvokeAsync</c>。</para>
    /// </remarks>
    private async Task<T> DispatchAsync<T>(ITool tool, Func<Task<T>> action, CancellationToken ct)
    {
        if (tool is not IMainThreadTool || _mainThread is null)
            return await action().ConfigureAwait(false);
        if (_mainThread.IsMainThread)
            return await action().ConfigureAwait(false);

        var wasWaiting = false;
        if (!_suppressJournal.Value && _state.Status.Phase == AgentPhase.ToolRunning)
        {
            wasWaiting = true;
            _state.SetPhase(AgentPhase.WaitingMainThread);
        }

        try
        {
            return await _mainThread.InvokeAsync(action, ct).ConfigureAwait(false);
        }
        finally
        {
            if (wasWaiting) _state.SetPhase(AgentPhase.ToolRunning);
        }
    }

    /// <summary>按 <c>ToolCallId</c> 从暂存表取递归器，没有就新建并登记（<see cref="_pendingGate"/> 护表；锁内只读写字典）。</summary>
    private NestedCallRecorder GetOrAddPending(string toolCallId)
    {
        lock (_pendingGate)
        {
            if (!_pendingNested.TryGetValue(toolCallId, out var recorder))
            {
                recorder = new NestedCallRecorder(toolCallId);
                _pendingNested[toolCallId] = recorder;
            }

            return recorder;
        }
    }

    /// <summary>嵌套 / 程序化调用共用的 Core 循环配置：占位模型（<c>RunToolCallAsync</c> 不读它）、恒等 <c>ConvertToLlm</c>、顺序、Guard。</summary>
    private AgentLoopConfig CreateConfig() => new AgentLoopConfig
    {
        Model = PlaceholderModel(),
        ConvertToLlm = messages => Task.FromResult(messages),
        ToolExecution = ToolExecutionMode.Sequential,
        BeforeToolCall = CheckGuardAsync,
    };

    /// <summary>占位 <see cref="Model"/>：与当前 <c>Status</c> 同 provider / model 字符串（<c>RunToolCallAsync</c> 不读它，spec §7.10）。</summary>
    private Model PlaceholderModel()
    {
        var status = _state.Status;
        return new Model
        {
            Id = status.ModelName,
            Name = status.ModelName,
            Api = string.Empty,
            Provider = status.ProviderName,
            BaseUrl = string.Empty,
        };
    }

    private static AgentToolCallOutcome ErrorOutcome(ToolCall toolCall, string message)
        => new AgentToolCallOutcome(toolCall, AgentToolResult.FromError(message), true);

    private static string Truncate(string text, int max)
        => text.Length <= max ? text : text.Substring(0, max);

    // ═══════════════════════════════════════════════════════════════════
    // 消息注入接线（P5.8 spec §4.6 / §7.2-22）
    // ═══════════════════════════════════════════════════════════════════

    /// <summary>挂上注入通道：工厂装配期把它指向 <c>AgentLoop.InjectMessageAsync</c>（三个入口共用同一条路径）。</summary>
    /// <param name="injector">注入委托。</param>
    /// <exception cref="ArgumentNullException"><paramref name="injector"/> 为 <c>null</c>。</exception>
    internal void AttachInjector(Func<InjectedMessage, CancellationToken, Task> injector)
    {
        _injector = injector ?? throw new ArgumentNullException(nameof(injector));
    }

    /// <summary><see cref="ToolContext.InjectMessageAsync"/> 的落点：转发给已挂的注入器；未挂 → 明确抛。</summary>
    /// <param name="msg">注入消息。</param>
    /// <param name="ct">取消（透传给注入器）。</param>
    /// <returns>注入器返回的 Task。</returns>
    /// <exception cref="InvalidOperationException">尚未 <see cref="AttachInjector"/>（<c>注入通道未接线</c>）。</exception>
    internal Task InjectAsync(InjectedMessage msg, CancellationToken ct)
    {
        var injector = Volatile.Read(ref _injector);
        if (injector is null) throw new InvalidOperationException("注入通道未接线");
        return injector(msg, ct);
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
        var entries = Volatile.Read(ref _entries);
        foreach (var entry in entries)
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
                merged[slot] = new Entry(tool, source, null);    // 同名：原位替换（保持注册序；来源跟着后一条；构造期无来源名）
            else
                merged.Add(new Entry(tool, source, null));       // 新名：按候选顺序追加
        }
    }

    /// <summary>适配器缓存的键比较器：<b>引用相等</b>（工具是普通类也可能是 record，值相等不能当同一个工具）。</summary>
    private sealed class ReferenceComparer : IEqualityComparer<ITool>
    {
        internal static readonly ReferenceComparer Instance = new ReferenceComparer();

        public bool Equals(ITool? x, ITool? y) => ReferenceEquals(x, y);

        public int GetHashCode(ITool obj) => RuntimeHelpers.GetHashCode(obj);
    }

    /// <summary>一个注册项：工具实例 + 它从哪来（<see cref="ToolSource"/>）+ 来源名。</summary>
    private readonly struct Entry
    {
        internal Entry(ITool tool, ToolSource source, string? sourceName)
        {
            Tool = tool;
            Source = source;
            SourceName = sourceName;
        }

        internal ITool Tool { get; }

        internal ToolSource Source { get; }

        /// <summary>来源名（扩展名，如 <c>modA</c>）；构造期的 builtin / user 注册项为 <c>null</c>。</summary>
        internal string? SourceName { get; }
    }
}
