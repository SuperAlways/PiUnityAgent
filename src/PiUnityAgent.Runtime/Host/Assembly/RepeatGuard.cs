using System;
using System.Text.Json.Nodes;
using System.Threading;
using PiUnityAgent.Core.Agent;
using PiUnityAgent.Runtime.Contracts;

namespace PiUnityAgent.Runtime.Host.Assembly;

// R16 重复调用检测（36 §3.3–§3.5 / spec §4.7，T26–T29）：
//  key = (ToolName, CanonicalJson(已校验 args))；相邻同 key 累加、key 变清零、跨批不清零、每 run 起点由 AgentLoop 调 Reset。
//  默认 3 劝 / 5 终止 / 豁免 {read,ls,grep}；策略至多一个（IExactToolRepeatPolicy），null = 回默认。
//  依赖方向（spec §3.3）：只认 IExactToolRepeatPolicy + JsonNode（经 CanonicalJson，回调注入）；不认 SessionFacts / 事件 / 模型。
//  不在本类里做的事：不写 entry、不发事件（劝告由 AgentLoop.PrepareRequest 取走 TryTakeAdvisory 后写）。

/// <summary>R16 精确重复工具调用守卫（<c>36 §3.3–§3.5</c>）：连续计数、劝告文本、终止裁决（<c>Block + Terminate</c>）。</summary>
/// <remarks>
/// <para><b>key 与"连续"</b>：key = <c>(ctx.ToolCall.Name, CanonicalJson.Serialize(ctx.Args))</c>（参数是已校验的
/// <see cref="JsonNode"/>）；相邻两次调用的 key 相同才累加，否则重置为 1；跨批不重置，跨 run 由调用方每 run 起点
/// 调 <see cref="Reset"/>。规范化失败时 fail-open：清空计数状态、不计数、回 <c>null</c>（并记一条诊断）。</para>
/// <para><b>阈值</b>：策略（<see cref="IExactToolRepeatPolicy"/>）优先，未设策略回默认
/// <see cref="DefaultAdvisoryThreshold"/> / <see cref="DefaultTerminationThreshold"/> /
/// <see cref="DefaultExemptToolNames"/>；豁免名单按 <see cref="StringComparer.Ordinal"/> 匹配，豁免工具只更新计数、
/// 不劝不拦（但会打断相邻，因为 key 变了）。</para>
/// <para><b>裁决顺序</b>：豁免 → <c>_count &gt;= termination</c> → 返回
/// <c>BeforeToolCallResult(Block: true, Reason: TerminationReason, Terminate: true)</c>（不动待注入劝告）→
/// <c>_count &gt;= advisory</c> → 暂存 <see cref="TryTakeAdvisory"/> 的劝告文本并放行 → 否则放行。</para>
/// <para><b>线程安全</b>：全部状态字段由 <c>_lock</c> 护（<c>CheckBeforeCall</c> / <c>TryTakeAdvisory</c> / <c>Reset</c>
/// 在 loop 线程，<c>SetPolicy</c> 可能来自注册线程）。所有状态（含策略）都只在内存里，不落盘。</para>
/// </remarks>
internal sealed class RepeatGuard
{
    /// <summary>默认劝告阈值：连续 3 次开始劝（<c>36 §3.3</c>）。</summary>
    internal const int DefaultAdvisoryThreshold = 3;

    /// <summary>默认终止阈值：连续 5 次终止（<c>36 §3.3</c>，偏保守——宁可晚停，不要早停）。</summary>
    internal const int DefaultTerminationThreshold = 5;

    /// <summary>默认豁免名单（<c>36 §3.3</c>）：内置只读工具天然幂等，"再确认一下"是正常行为。</summary>
    internal static readonly IReadOnlyCollection<string> DefaultExemptToolNames = new[] { "read", "ls", "grep" };

    private readonly object _lock = new object();
    private readonly Action<string>? _reportDiagnostic;
    private readonly Func<JsonNode?, string> _canonicalize;

    private string? _lastTool;
    private string? _lastArgsKey;
    private int _count;
    private string? _advisoryPending;
    private IExactToolRepeatPolicy? _policy;

    /// <summary>建一个守卫：默认阈值 + 默认规范化为 <see cref="CanonicalJson.Serialize"/>。</summary>
    /// <param name="reportDiagnostic">诊断回调（可选；规范化失败时收一条）；不传 = 不报。</param>
    /// <param name="canonicalize">参数规范化回调（可选）；不传 = <see cref="CanonicalJson.Serialize"/>。</param>
    internal RepeatGuard(Action<string>? reportDiagnostic = null, Func<JsonNode?, string>? canonicalize = null)
    {
        _reportDiagnostic = reportDiagnostic;
        _canonicalize = canonicalize ?? CanonicalJson.Serialize;
    }

    /// <summary>换策略（<c>36 §3.3</c>，mod 声明、框架执行）；<c>null</c> = 回默认。只换引用、不清计数。</summary>
    /// <param name="policy">新策略；<c>null</c> 回框架默认（3 劝 / 5 终止 / 豁免 <c>{read,ls,grep}</c>）。</param>
    internal void SetPolicy(IExactToolRepeatPolicy? policy)
    {
        lock (_lock)
        {
            _policy = policy;
        }
    }

    /// <summary>每 run 起点清零计数状态（<c>_lastTool</c> / <c>_lastArgsKey</c> / <c>_count</c> / <c>_advisoryPending</c>）；<b>不清</b>策略。</summary>
    internal void Reset()
    {
        lock (_lock)
        {
            _lastTool = null;
            _lastArgsKey = null;
            _count = 0;
            _advisoryPending = null;
        }
    }

    /// <summary>工具执行前检查一次调用（R16 在 Guard 链与扩展链之前跑）：计数并按阈值劝 / 终止。</summary>
    /// <param name="ctx">Core 的 <c>BeforeToolCallContext</c>（读 <c>ToolCall.Name</c> 与已校验的 <c>Args</c>）。</param>
    /// <returns>达到终止阈值 → <c>Block = true</c> 且 <c>Terminate = true</c> 的裁决（理由见 <c>TerminationReason</c>）；
    /// 其余（含达到劝告阈值、豁免、规范化失败）→ <c>null</c>（放行）。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="ctx"/> 为 <c>null</c>。</exception>
    internal BeforeToolCallResult? CheckBeforeCall(BeforeToolCallContext ctx)
    {
        if (ctx is null) throw new ArgumentNullException(nameof(ctx));

        var toolName = ctx.ToolCall.Name;

        // ① 规范化参数（key 的后半段）；抛异常 → fail-open：清空计数状态、不计数、记一条诊断、放行。
        string argsKey;
        try
        {
            argsKey = _canonicalize(ctx.Args);
        }
        catch (Exception ex)
        {
            lock (_lock)
            {
                _lastTool = null;
                _lastArgsKey = null;
                _count = 0;
            }

            _reportDiagnostic?.Invoke("R16 参数规范化失败已跳过：" + ex.GetType().Name);
            return null;
        }

        lock (_lock)
        {
            // ② 相邻同 key 累加，否则重置为 1。
            if (toolName == _lastTool && argsKey == _lastArgsKey)
            {
                _count++;
            }
            else
            {
                _lastTool = toolName;
                _lastArgsKey = argsKey;
                _count = 1;
            }

            // ③ 阈值：策略优先，未设策略回默认；策略的豁免名单为 null 时按空集处理（不回落默认）。
            var policy = _policy;
            var advisory = policy is null ? DefaultAdvisoryThreshold : policy.AdvisoryThreshold;
            var termination = policy is null ? DefaultTerminationThreshold : policy.TerminationThreshold;
            var exempt = policy is null ? DefaultExemptToolNames : (policy.ExemptToolNames ?? Array.Empty<string>());

            // ④ 豁免工具：只更新计数，不劝不拦。
            if (IsExempt(exempt, toolName)) return null;

            // ⑤ 达到终止阈值：Block + Terminate，理由固定文本；不动 _advisoryPending。
            if (_count >= termination)
                return new BeforeToolCallResult(Block: true, Reason: TerminationReason(toolName, _count), Terminate: true);

            // ⑥ 达到劝告阈值：暂存劝告文本，等 PrepareRequest 取走；本次放行。
            if (_count >= advisory)
                _advisoryPending = AdvisoryText(toolName, _count);

            // ⑦ 其余：放行。
            return null;
        }
    }

    /// <summary>取走并清空待注入的劝告文本（无 → <c>null</c>）。</summary>
    /// <returns>上次达到劝告阈值时暂存的文本；取走后即清空。</returns>
    internal string? TryTakeAdvisory()
    {
        lock (_lock)
        {
            var pending = _advisoryPending;
            _advisoryPending = null;
            return pending;
        }
    }

    // 豁免名单按 Ordinal 匹配（36 §3.3）。
    private static bool IsExempt(IReadOnlyCollection<string> exempt, string toolName)
    {
        foreach (var name in exempt)
        {
            if (string.Equals(name, toolName, StringComparison.Ordinal)) return true;
        }

        return false;
    }

    // 劝告文本（36 §3.5 逐字）。
    private static string AdvisoryText(string tool, int n)
        => "你在重复调用同一个工具（" + tool + "，参数完全相同，已连续 " + n + " 次）。请重新评估计划。";

    // 终止理由（36 §2.2 逐字）。
    private static string TerminationReason(string tool, int n)
        => "Repeated identical call to " + tool + " " + n + " times.";
}
