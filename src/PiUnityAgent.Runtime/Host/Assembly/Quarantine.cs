using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Host.Assembly;

// 写保护 §A（P5.8，spec §4.2.1 / 23 §四）：预写数据形状 + 三态扫描 + 两个计数。
// 写保护 §B（P5.8，spec §4.2.2–4.2.3 / 23 §四）：三态恢复（RecoverAsync）——装配末扫一次当前分支，
// 确定没派发的补 journal 后执行、dispatched 无 result 的走 ReconcileAsync 三支（Applied / NotApplied 补 result，
// Unknown 进隔离），已有未裁决隔离的跳过；数据损坏只记诊断不猜不重放。
// 写保护 §C（P5.8，spec §4.2.4 / 23 §七）：人工裁决三支（ResolveAsync）——Applied / NotApplied 补 tool_result 解除暂停，
// Retry 写新 tool_dispatched 后按 tool_pending.args 原文重放；写完只发 EntryAppended(Kind=Message) 并刷新计数。
// 静态助手，不持有状态；调用方：ToolRegistry（顶层 Accumulative 预写 / 隔离暂停判据）、
// AgentSessionFactory（打开时恢复）、AgentLoop（离散点刷新 Status 计数 / 持门后调 ResolveAsync）、后续 Task（Abort 超时留隔离）。
//
// 三条口径不能换：
//  ① 扫描只看当前分支（facts.Index.Path，root→leaf）——被放弃分支上的 pending / quarantine 不算。
//  ② PendingWriteCount = 「有 tool_pending 无对应 tool_result」的 inputId 去重数；
//     UnresolvedQuarantineCount = 「有 tool_quarantine 无对应 tool_result」的 inputId 去重数。
//  ③ 数据键 camelCase（与 entry 线一致）；Data 可能是坏形状（null / 非对象 / 缺键）→ 取不到就跳过，不抛。

/// <summary>写保护（<c>23</c> §四）：<c>tool_pending</c> / <c>tool_dispatched</c> / <c>tool_quarantine</c> 的数据形状、分支扫描与两个计数（P5.8）。</summary>
/// <remarks>
/// <para><b>预写（<c>tool_pending</c> → <c>tool_dispatched</c>）只对顶层 <c>Accumulative</c> 调用</b>（spec §4.2.1）：
/// <see cref="ToolRegistry"/> 的适配器在调 <see cref="ITool.ExecuteAsync"/> 之前依次写两条；两条都经
/// <see cref="JsonlSessionStore"/> 的 durably flush（P5.2 已有）。<c>None</c> / <c>Idempotent</c>、嵌套调用、
/// 程序化 <c>RunToolAsync</c> 一律不预写。</para>
/// <para><b>计数是扫描出来的结论，不是累加出来的</b>：只读 <c>facts.Index.Path</c> 现算，天然幂等；离散点刷新归
/// <see cref="RefreshCounts"/> 的调用方（<c>AgentLoop</c> 的 <c>MessageEnd(ToolResult)</c> / 导航后 / run 收尾）。</para>
/// <para><b>本类不碰 <c>AgentLoop</c></b>（spec §3.3 的依赖方向）：预写由 <see cref="ToolRegistry"/> 调这里的静态助手；
/// 恢复与裁决由工厂 / loop 调这里，避免环。</para>
/// </remarks>
internal static class Quarantine
{
    /// <summary>预写第 1 条：工具执行前的意图记录（<c>custom</c> entry 的 <c>customType</c>）。</summary>
    internal const string ToolPendingType = "tool_pending";

    /// <summary>预写第 2 条：即将派发的临界记录（<c>custom</c> entry 的 <c>customType</c>）。</summary>
    internal const string ToolDispatchedType = "tool_dispatched";

    /// <summary>不确定的写的隔离记录（<c>custom</c> entry 的 <c>customType</c>，等人工裁决）。</summary>
    internal const string ToolQuarantineType = "tool_quarantine";

    /// <summary>当前分支上是否存在未裁决的隔离（有 <c>tool_quarantine</c> 无对应 <c>tool_result</c>）。</summary>
    /// <param name="facts">事实底座（读 <see cref="SessionFacts.Index"/> 的 <c>Path</c>）。</param>
    /// <returns><c>true</c> = 后续 <c>Accumulative</c> 写必须暂停（返回 <c>IsError</c> 结果，不写 pending、不调工具）。</returns>
    internal static bool HasUnresolvedQuarantine(SessionFacts facts) => Count(facts).UnresolvedQuarantine > 0;

    /// <summary>数当前分支上的两个计数：未决写（pending 无 result）与未裁决隔离（quarantine 无 result），均按 <c>inputId</c> 去重。</summary>
    /// <param name="facts">事实底座。</param>
    /// <returns><c>PendingWrites</c> = 待闭环的写数；<c>UnresolvedQuarantine</c> = 未裁决的隔离数。</returns>
    internal static (int PendingWrites, int UnresolvedQuarantine) Count(SessionFacts facts)
    {
        var calls = Scan(facts);
        var pending = new HashSet<string>(StringComparer.Ordinal);
        var quarantined = new HashSet<string>(StringComparer.Ordinal);

        foreach (var call in calls)
        {
            if (call.HasPending && !call.HasResult)
            {
                var id = call.PendingInputId ?? call.ToolCallId;
                if (!string.IsNullOrEmpty(id)) pending.Add(id);
            }

            if (call.HasQuarantine && !call.HasResult)
            {
                var id = call.QuarantineInputId ?? call.ToolCallId;
                if (!string.IsNullOrEmpty(id)) quarantined.Add(id);
            }
        }

        return (pending.Count, quarantined.Count);
    }

    /// <summary>把现算的两个计数写进 <see cref="SessionState.Status"/>（同值早退由 <see cref="SessionState"/> 的 setter 负责）。</summary>
    /// <param name="facts">事实底座。</param>
    /// <param name="state">会话运行态。</param>
    internal static void RefreshCounts(SessionFacts facts, SessionState state)
    {
        var (pendingWrites, unresolvedQuarantine) = Count(facts);
        state.SetPendingWriteCount(pendingWrites);
        state.SetUnresolvedQuarantineCount(unresolvedQuarantine);
    }

    /// <summary>写一条 <c>tool_pending</c>（<c>data = { toolCallId, inputId, tool, args }</c>；<c>args</c> 是调用参数原文）。</summary>
    /// <param name="facts">事实底座（写盘失败原样抛给调用方）。</param>
    /// <param name="tool">要执行的工具（取 <see cref="ITool.Name"/>）。</param>
    /// <param name="invocation">这次调用。</param>
    /// <returns>落盘完成的 Task。</returns>
    internal static Task AppendPendingAsync(SessionFacts facts, ITool tool, ToolInvocation invocation)
        => AppendPendingAsync(facts, tool.Name, invocation);

    /// <summary>写一条 <c>tool_pending</c>（工具名直接给定；恢复时工具可能已不在注册表，拿不到 <see cref="ITool"/>）。</summary>
    /// <param name="facts">事实底座（写盘失败原样抛给调用方）。</param>
    /// <param name="toolName">工具名（写进 <c>data.tool</c>）。</param>
    /// <param name="invocation">这次调用。</param>
    /// <returns>落盘完成的 Task。</returns>
    internal static Task AppendPendingAsync(SessionFacts facts, string toolName, ToolInvocation invocation)
        => facts.AppendAsync(new CustomEntry
        {
            CustomType = ToolPendingType,
            Data = PendingData(toolName, invocation),
        }, CancellationToken.None);

    /// <summary>写一条 <c>tool_dispatched</c>（<c>data = { toolCallId, inputId }</c>）。</summary>
    /// <param name="facts">事实底座（写盘失败原样抛给调用方）。</param>
    /// <param name="invocation">这次调用。</param>
    /// <returns>落盘完成的 Task。</returns>
    internal static Task AppendDispatchedAsync(SessionFacts facts, ToolInvocation invocation)
        => facts.AppendAsync(new CustomEntry
        {
            CustomType = ToolDispatchedType,
            Data = new JsonObject
            {
                ["toolCallId"] = invocation.ToolCallId,
                ["inputId"] = invocation.InputId,
            },
        }, CancellationToken.None);

    /// <summary><c>tool_pending</c> 的 <c>data</c>：四个 camelCase 键（<c>toolCallId</c> / <c>inputId</c> / <c>tool</c> / <c>args</c>）。</summary>
    /// <param name="tool">要执行的工具（取 <see cref="ITool.Name"/>）。</param>
    /// <param name="invocation">这次调用；<c>args</c> 取 <see cref="ToolInvocation.Arguments"/> 的深拷贝（原文，不是哈希）。</param>
    /// <returns>可挂到 <see cref="CustomEntry.Data"/> 上的新对象。</returns>
    internal static JsonObject PendingData(ITool tool, ToolInvocation invocation)
        => PendingData(tool.Name, invocation);

    /// <summary><c>tool_pending</c> 的 <c>data</c>（工具名已解出）：四个 camelCase 键。</summary>
    private static JsonObject PendingData(string toolName, ToolInvocation invocation) => new JsonObject
    {
        ["toolCallId"] = invocation.ToolCallId,
        ["inputId"] = invocation.InputId,
        ["tool"] = toolName,
        ["args"] = invocation.Arguments?.DeepClone(),
    };

    /// <summary>写一条 <c>tool_quarantine</c>（<c>data</c> 六键；<c>quarantinedAtUtcTicks</c> = 当前 Unix 毫秒）。</summary>
    /// <param name="facts">事实底座。</param>
    /// <param name="invocation">不确定的那次调用（<c>args</c> 原文深拷贝进 <c>data</c>）。</param>
    /// <param name="reason">为什么进隔离。</param>
    /// <returns>落盘完成的 Task。</returns>
    /// <remarks>Task 9（<c>AbortAsync</c> 超时）用；Task 4 的恢复扫描（Unknown）也写同形状。</remarks>
    internal static Task WriteQuarantineAsync(SessionFacts facts, ToolInvocation invocation, string reason)
        => facts.AppendAsync(new CustomEntry
        {
            CustomType = ToolQuarantineType,
            Data = new JsonObject
            {
                ["inputId"] = invocation.InputId,
                ["toolCallId"] = invocation.ToolCallId,
                ["tool"] = invocation.Name,
                ["args"] = invocation.Arguments?.DeepClone(),
                ["reason"] = reason,
                ["quarantinedAtUtcTicks"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            },
        }, CancellationToken.None);

    /// <summary>补一条 <c>tool_result</c>（<see cref="MessageEntry"/> + <see cref="ToolResultMessage"/>，单文本块；恢复 / 裁决共用）。</summary>
    /// <param name="facts">事实底座（写盘失败原样抛给调用方）。</param>
    /// <param name="toolCallId">provider 侧调用 id（<see cref="ToolResultMessage.ToolCallId"/>）。</param>
    /// <param name="toolName">工具名（<see cref="ToolResultMessage.ToolName"/>）。</param>
    /// <param name="text">结果文本（单 <see cref="TextContent"/> 块）。</param>
    /// <param name="isError">是否标记为错误结果。</param>
    /// <returns>落盘完成的 <see cref="SessionEntry"/>（盖过章的 entry，供事件用）。</returns>
    /// <remarks>走 <see cref="SessionFacts.AppendAsync"/>（<see cref="CancellationToken.None"/>）：不做预写；<c>Timestamp</c> = 写入时刻 Unix 毫秒。</remarks>
    internal static Task<SessionEntry> AppendToolResultAsync(
        SessionFacts facts, string toolCallId, string toolName, string text, bool isError)
        => facts.AppendAsync(new MessageEntry
        {
            Message = new ToolResultMessage
            {
                ToolCallId = toolCallId,
                ToolName = toolName,
                Content = new ContentBlock[] { new TextContent { Text = text } },
                IsError = isError,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            },
        }, CancellationToken.None);

    /// <summary>写一条 <c>tool_quarantine</c>（与 <see cref="WriteQuarantineAsync"/> 同形状；恢复 / 裁决路径的别名入口）。</summary>
    /// <param name="facts">事实底座。</param>
    /// <param name="invocation">不确定的那次调用。</param>
    /// <param name="reason">为什么进隔离。</param>
    /// <returns>落盘完成的 Task。</returns>
    internal static Task AppendQuarantineAsync(SessionFacts facts, ToolInvocation invocation, string reason)
        => WriteQuarantineAsync(facts, invocation, reason);

    /// <summary>三态恢复（spec §4.2.2–4.2.3）：打开会话时扫一次当前分支，把没闭环的工具调用收口。</summary>
    /// <param name="facts">事实底座（只扫当前分支；写盘经 <see cref="SessionFacts.AppendAsync"/>，用 <see cref="CancellationToken.None"/>）。</param>
    /// <param name="tools">工具注册表（恢复执行 / 对账 / 数据损坏判据都看全注册表）。</param>
    /// <param name="state">会话运行态（结尾刷新两个写保护计数）。</param>
    /// <param name="ct">只在入口检查一次（取消按 <see cref="OperationCanceledException"/> 出）。</param>
    /// <returns>本次处置计数：<c>Executed</c>（确定没派发 → 补 journal 后执行）、<c>Reconciled</c>（对账 Applied / NotApplied 补 result）、<c>Quarantined</c>（Unknown / 工具缺失 / 对账抛 → 隔离）。</returns>
    /// <remarks>
    /// <para><b>判定表</b>（<c>23</c> §四）：没有 <c>tool_result</c> 的调用——已有 <c>tool_quarantine</c> → 跳过（等人裁决）；
    /// <c>pending + dispatched</c> → <see cref="ToolRegistry.ReconcileRecoveredAsync"/> 三支；
    /// 仅 <c>pending</c> → 补 <c>tool_dispatched</c> → 执行（args 取 <c>tool_pending.args</c> 原文）→ 补 result；
    /// 无 <c>pending</c> → 补 <c>tool_pending</c>（args 取 <c>ToolCall.Arguments</c>）→ <c>tool_dispatched</c> → 执行 → 补 result。</para>
    /// <para><b>数据损坏</b>（表末行）：有 result 但无 pending、且工具当前仍注册为 <see cref="SideEffectKind.Accumulative"/> → 记一条诊断；
    /// <c>Idempotent</c> / <c>None</c> 的 result 没有 pending 是正常（层 0 不预写），不报。</para>
    /// <para><b>容错</b>：每个调用单独 try/catch——意外异常记一条不含正文的诊断（<c>恢复调用 &lt;toolCallId&gt; 失败：&lt;异常类型&gt;</c>）后继续，不阻断打开。
    /// 执行 / 对账抛由 <see cref="ToolRegistry.ExecuteRecoveredAsync"/> / 本方法的对账分支归一，不走到这里。</para>
    /// <para><b>不发事件</b>：恢复期还没有 <c>AgentSession</c>，补的 <c>tool_result</c> 不补 <c>EntryAppended</c> / <c>MessageEnded</c>；
    /// 本方法签名里就没有 events。</para>
    /// <para><b><see cref="ReconcileVerdict.Unknown"/> 绝不自动重放</b>：进隔离等人裁决（反目标，<c>23</c> §七）。</para>
    /// </remarks>
    internal static async Task<QuarantineRecoveryResult> RecoverAsync(
        SessionFacts facts, ToolRegistry tools, SessionState state, CancellationToken ct)
    {
        if (facts is null) throw new ArgumentNullException(nameof(facts));
        if (tools is null) throw new ArgumentNullException(nameof(tools));
        if (state is null) throw new ArgumentNullException(nameof(state));

        ct.ThrowIfCancellationRequested();

        var calls = Scan(facts);
        var executed = 0;
        var reconciled = 0;
        var quarantined = 0;

        foreach (var call in calls)
        {
            var toolCallId = FirstNonEmpty(call.ToolCallId, call.PendingInputId) ?? string.Empty;
            try
            {
                if (call.HasResult)
                {
                    // 数据损坏（23 §四 表末行）：只在「当前仍注册且 Accumulative」且「有 result 无 pending」时报；不猜、不重放。
                    if (!call.HasPending
                        && tools.TryResolve(call.ToolName, out var registered)
                        && registered.SideEffect == SideEffectKind.Accumulative)
                    {
                        facts.ReportDiagnostic("数据损坏：" + call.ToolName + " 的 tool_result 早于 tool_pending");
                    }

                    continue;
                }

                // 已隔离未裁决：跳过，等人裁决（不自动解除、不自动重放）。
                if (call.HasQuarantine) continue;

                var toolName = FirstNonEmpty(call.ToolName, call.PendingToolName) ?? string.Empty;

                if (call.HasPending && call.HasDispatched)
                {
                    // 不确定：查回执（工具缺失 / 抛 / Unknown → 隔离；Applied / NotApplied → 补 result）。
                    var inputId = FirstNonEmpty(call.PendingInputId, toolCallId) ?? toolCallId;
                    var invocation = new ToolInvocation(toolCallId, inputId, toolName, (call.PendingArgs ?? call.Args)?.DeepClone());

                    if (!tools.TryResolve(toolName, out _))
                    {
                        await AppendQuarantineAsync(facts, invocation, "工具 " + toolName + " 不存在，无法查回执").ConfigureAwait(false);
                        quarantined++;
                        continue;
                    }

                    ToolReconcile reconcile;
                    try
                    {
                        reconcile = await tools.ReconcileRecoveredAsync(toolName, invocation, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        await AppendQuarantineAsync(facts, invocation, "恢复时查回执抛出 " + ex.GetType().Name).ConfigureAwait(false);
                        quarantined++;
                        continue;
                    }

                    if (reconcile.Verdict == ReconcileVerdict.Applied)
                    {
                        var text = string.IsNullOrEmpty(reconcile.Evidence) ? "已生效（恢复对账：Applied）" : reconcile.Evidence!;
                        await AppendToolResultAsync(facts, toolCallId, toolName, text, false).ConfigureAwait(false);
                        reconciled++;
                    }
                    else if (reconcile.Verdict == ReconcileVerdict.NotApplied)
                    {
                        await AppendToolResultAsync(facts, toolCallId, toolName, "未生效（恢复对账：NotApplied，未重放）", true).ConfigureAwait(false);
                        reconciled++;
                    }
                    else
                    {
                        await AppendQuarantineAsync(facts, invocation, "恢复时查回执返回 Unknown").ConfigureAwait(false);
                        quarantined++;
                    }

                    continue;
                }

                // 确定没派发 / 没开始：补 journal（pending 已有则只补 dispatched）→ 执行 → 补 tool_result。
                ToolInvocation executeInvocation;
                if (call.HasPending)
                {
                    var inputId = FirstNonEmpty(call.PendingInputId, toolCallId) ?? toolCallId;
                    executeInvocation = new ToolInvocation(toolCallId, inputId, toolName, (call.PendingArgs ?? call.Args)?.DeepClone());
                    await AppendDispatchedAsync(facts, executeInvocation).ConfigureAwait(false);
                }
                else
                {
                    var inputId = ToolAdapter.InputIdOf(toolCallId);
                    executeInvocation = new ToolInvocation(toolCallId, inputId, toolName, call.Args?.DeepClone());
                    await AppendPendingAsync(facts, toolName, executeInvocation).ConfigureAwait(false);
                    await AppendDispatchedAsync(facts, executeInvocation).ConfigureAwait(false);
                }

                var result = await tools.ExecuteRecoveredAsync(toolName, executeInvocation, CancellationToken.None).ConfigureAwait(false);
                var resultText = ToolAdapter.TextOf(result.Content);
                await AppendToolResultAsync(facts, toolCallId, toolName, resultText, result.IsError).ConfigureAwait(false);
                executed++;
            }
            catch (Exception ex)
            {
                // 不带 message / 正文，只留类型（23 附六 的脱敏）；继续下一条，不阻断打开。
                facts.ReportDiagnostic("恢复调用 " + toolCallId + " 失败：" + ex.GetType().Name);
            }
        }

        RefreshCounts(facts, state);
        return new QuarantineRecoveryResult(executed, reconciled, quarantined);
    }

    /// <summary><see cref="QuarantineVerdict.Applied"/> 无 note 时的结果文本。</summary>
    internal const string AppliedVerdictText = "已生效（人工裁决）";

    /// <summary><see cref="QuarantineVerdict.NotApplied"/> 无 note 时的结果文本。</summary>
    internal const string NotAppliedVerdictText = "未生效（人工裁决，未重放）";

    /// <summary>人工裁决一条未裁决隔离（spec §4.2.4 / <c>23</c> §七）：三支落 <c>tool_result</c>，发 <c>EntryAppended(Kind=Message)</c>，刷新计数。</summary>
    /// <param name="facts">事实底座（只扫当前分支；写盘一律 <see cref="CancellationToken.None"/>）。</param>
    /// <param name="events">事件分发器（只发一条 <see cref="AgentSessionEventKind.EntryAppended"/>；不补 <c>MessageEnded</c> / <c>ToolStarted</c> / <c>ToolEnded</c>）。</param>
    /// <param name="state">会话运行态（结尾 <see cref="RefreshCounts"/>）。</param>
    /// <param name="tools">工具注册表（<c>Retry</c> 的解析与恢复执行）。</param>
    /// <param name="inputId">隔离的 <c>inputId</c>（当前分支上未裁决 <c>tool_quarantine</c> 的那一条）。</param>
    /// <param name="verdict">裁决：<see cref="QuarantineVerdict.Applied"/> / <see cref="QuarantineVerdict.NotApplied"/> / <see cref="QuarantineVerdict.Retry"/>。</param>
    /// <param name="note">人工备注；<c>null</c> / 空串取默认文案（<c>Retry</c> 不用）。</param>
    /// <param name="ct">取消：入口检查一次；<c>Retry</c> 执行时透传给工具。</param>
    /// <returns>落盘完成的 Task。</returns>
    /// <remarks>
    /// <para><b>调用方必须已持 <c>AgentLoop._gate</c> 并确认会话空闲</b>（本类不碰 loop；持门与 <c>SignalIdle</c> 归 <see cref="AgentLoop.ResolveQuarantineAsync"/>）。</para>
    /// <para><b>找隔离</b>：<see cref="Scan"/> 里 <c>HasQuarantine &amp;&amp; !HasResult</c> 且 <c>inputId</c> 匹配的那一条；找不到 → <see cref="InvalidOperationException"/>。
    /// 判定顺序：先找隔离、再切 <paramref name="verdict"/>（未知枚举值 → <see cref="ArgumentOutOfRangeException"/>，不落任何 entry）。</para>
    /// <para><b><c>Retry</c> 不自动发生</b>：只有人工调用才走到这一支；工具已删 → 不新增 <c>tool_dispatched</c>，直接落 <c>IsError</c> 的 <c>tool_result</c>「工具 &lt;name&gt; 不存在，未重放」闭环。</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">任一引用参数为 <c>null</c>。</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> 已取消。</exception>
    /// <exception cref="InvalidOperationException">当前分支上没有该 <paramref name="inputId"/> 的未裁决隔离。</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="verdict"/> 不是三个已定义值之一。</exception>
    internal static async Task ResolveAsync(
        SessionFacts facts, EventDispatcher events, SessionState state, ToolRegistry tools,
        string inputId, QuarantineVerdict verdict, string? note, CancellationToken ct)
    {
        if (facts is null) throw new ArgumentNullException(nameof(facts));
        if (events is null) throw new ArgumentNullException(nameof(events));
        if (state is null) throw new ArgumentNullException(nameof(state));
        if (tools is null) throw new ArgumentNullException(nameof(tools));
        if (inputId is null) throw new ArgumentNullException(nameof(inputId));

        ct.ThrowIfCancellationRequested();

        var call = FindUnresolvedQuarantine(facts, inputId)
            ?? throw new InvalidOperationException("没有该 inputId 的未裁决隔离");

        var toolCallId = FirstNonEmpty(call.ToolCallId, inputId) ?? inputId;
        var toolName = FirstNonEmpty(call.ToolName, call.PendingToolName) ?? string.Empty;

        SessionEntry entry;
        switch (verdict)
        {
            case QuarantineVerdict.Applied:
            {
                var text = string.IsNullOrEmpty(note) ? AppliedVerdictText : note!;
                entry = await AppendToolResultAsync(facts, toolCallId, toolName, text, false).ConfigureAwait(false);
                break;
            }

            case QuarantineVerdict.NotApplied:
            {
                var text = string.IsNullOrEmpty(note) ? NotAppliedVerdictText : note!;
                entry = await AppendToolResultAsync(facts, toolCallId, toolName, text, true).ConfigureAwait(false);
                break;
            }

            case QuarantineVerdict.Retry:
            {
                // 重放用 tool_pending.args 原文；没有 pending 时退回扫描到的 args（ToolCall / quarantine 里那份）。
                var args = (call.PendingArgs ?? call.Args)?.DeepClone();
                var invocation = new ToolInvocation(toolCallId, inputId, toolName, args);

                string text;
                bool isError;
                if (!tools.TryResolve(toolName, out _))
                {
                    // 工具已删：不重放、不写新的 dispatched，直接落错误结果闭环。
                    text = "工具 " + toolName + " 不存在，未重放";
                    isError = true;
                }
                else
                {
                    await AppendDispatchedAsync(facts, invocation).ConfigureAwait(false);
                    var result = await tools.ExecuteRecoveredAsync(toolName, invocation, ct).ConfigureAwait(false);
                    text = ToolAdapter.TextOf(result.Content);
                    isError = result.IsError;
                }

                entry = await AppendToolResultAsync(facts, toolCallId, toolName, text, isError).ConfigureAwait(false);
                break;
            }

            default:
                throw new ArgumentOutOfRangeException(nameof(verdict), verdict, "未知的隔离裁决");
        }

        events.Publish(
            AgentSessionEventKind.EntryAppended,
            new EntrySummary
            {
                EntryId = entry.Id,
                Kind = EntryKind.Message,
                TimestampUtcTicks = entry.TimestampUtcTicks,
            });
        RefreshCounts(facts, state);
    }

    /// <summary>在当前分支上按 <c>inputId</c> 找未裁决（无对应 <c>tool_result</c>）的隔离调用；找不到 → <c>null</c>。</summary>
    private static PendingCall? FindUnresolvedQuarantine(SessionFacts facts, string inputId)
    {
        foreach (var call in Scan(facts))
        {
            if (!call.HasQuarantine || call.HasResult) continue;
            var quarantineInputId = FirstNonEmpty(call.QuarantineInputId, call.ToolCallId);
            if (string.Equals(quarantineInputId, inputId, StringComparison.Ordinal)) return call;
        }

        return null;
    }

    /// <summary>扫当前分支（root→leaf）：把 assistant 的 <c>ToolCall</c>、<c>tool_result</c> 与三种写保护 custom entry 对上号。</summary>
    /// <param name="facts">事实底座（只读 <see cref="SessionFacts.Index"/> 的 <c>Path</c>）。</param>
    /// <returns>按出现顺序的调用列表；每个调用带四个「有没有」与 pending / quarantine 的 <c>inputId</c> / 原文参数。</returns>
    /// <remarks>
    /// <para><b>扫描从 assistant <c>ToolCall</c> 建表</b>（<c>ToolCallId</c> / <c>Name</c> / <c>Arguments</c>，按出现顺序）；
    /// 再补上 <c>tool_result</c>（按 <c>ToolCallId</c>）。<c>tool_pending</c> / <c>tool_dispatched</c> /
    /// <c>tool_quarantine</c> 若指向表里没有的 id（坏数据 / 测试只写了 custom entry），就地补一条合成调用——
    /// 计数照样能看见它。</para>
    /// <para><b>读 <c>Data</c> 一律容错</b>：非 <see cref="JsonObject"/> / 缺键 / 类型不对 → 当作没有，不抛。</para>
    /// <para>供 Task 4 的 <c>RecoverAsync</c> 复用（<c>PendingArgs</c> 是 pending 里记的原文参数）。</para>
    /// </remarks>
    internal static List<PendingCall> Scan(SessionFacts facts)
    {
        if (facts is null) throw new ArgumentNullException(nameof(facts));

        var path = facts.Index.Path;
        var calls = new List<PendingCall>();
        var byId = new Dictionary<string, PendingCall>(StringComparer.Ordinal);
        var resultIds = new HashSet<string>(StringComparer.Ordinal);

        // 第一遍：assistant 的 ToolCall 建表、tool_result 收集。
        foreach (var entry in path)
        {
            if (entry is not MessageEntry messageEntry) continue;

            switch (messageEntry.Message)
            {
                case AssistantMessage assistant:
                    foreach (var block in assistant.Content)
                    {
                        if (block is not ToolCall toolCall) continue;
                        var callId = toolCall.Id ?? string.Empty;
                        if (callId.Length > 0 && byId.ContainsKey(callId)) continue;   // 重复 id（坏数据）：保留最先出现的那条
                        var call = new PendingCall
                        {
                            ToolCallId = callId,
                            ToolName = toolCall.Name ?? string.Empty,
                            Args = toolCall.Arguments?.DeepClone(),
                        };
                        calls.Add(call);
                        if (callId.Length > 0) byId[callId] = call;
                    }

                    break;

                case ToolResultMessage result:
                    if (!string.IsNullOrEmpty(result.ToolCallId)) resultIds.Add(result.ToolCallId);
                    break;
            }
        }

        // 第二遍：三种写保护 custom entry（按分支顺序套到调用上；找不到就合成一条）。
        foreach (var entry in path)
        {
            if (entry is not CustomEntry custom) continue;

            switch (custom.CustomType)
            {
                case ToolPendingType:
                {
                    var toolCallId = ReadString(custom.Data, "toolCallId");
                    var inputId = ReadString(custom.Data, "inputId");
                    var toolName = ReadString(custom.Data, "tool");
                    var args = ReadNode(custom.Data, "args");
                    var call = GetOrAdd(calls, byId, toolCallId, inputId, toolName, args);
                    call.HasPending = true;
                    call.PendingInputId = FirstNonEmpty(inputId, toolCallId);
                    call.PendingArgs = args?.DeepClone();
                    call.PendingToolName = toolName;
                    break;
                }

                case ToolDispatchedType:
                {
                    var toolCallId = ReadString(custom.Data, "toolCallId");
                    var inputId = ReadString(custom.Data, "inputId");
                    var call = GetOrAdd(calls, byId, toolCallId, inputId, null, null);
                    call.HasDispatched = true;
                    break;
                }

                case ToolQuarantineType:
                {
                    var inputId = ReadString(custom.Data, "inputId");
                    var toolCallId = ReadString(custom.Data, "toolCallId");
                    var toolName = ReadString(custom.Data, "tool");
                    var args = ReadNode(custom.Data, "args");
                    var call = GetOrAdd(calls, byId, toolCallId, inputId, toolName, args);
                    call.HasQuarantine = true;
                    call.QuarantineInputId = FirstNonEmpty(inputId, toolCallId);
                    break;
                }
            }
        }

        foreach (var call in calls)
        {
            call.HasResult = call.ToolCallId.Length > 0 && resultIds.Contains(call.ToolCallId);
        }

        return calls;
    }

    /// <summary>按 <c>toolCallId</c> 或 <c>inputId</c> 找调用；找不到就补一条合成调用（并登记进字典）。</summary>
    private static PendingCall GetOrAdd(
        List<PendingCall> calls,
        Dictionary<string, PendingCall> byId,
        string? toolCallId,
        string? inputId,
        string? toolName,
        JsonNode? args)
    {
        if (!string.IsNullOrEmpty(toolCallId) && byId.TryGetValue(toolCallId!, out var byCallId))
        {
            Fill(byCallId, toolName, args);
            return byCallId;
        }

        if (!string.IsNullOrEmpty(inputId) && byId.TryGetValue(inputId!, out var byInputId))
        {
            Fill(byInputId, toolName, args);
            return byInputId;
        }

        var key = FirstNonEmpty(toolCallId, inputId) ?? string.Empty;
        var created = new PendingCall
        {
            ToolCallId = key,
            ToolName = toolName ?? string.Empty,
            Args = args?.DeepClone(),
        };
        calls.Add(created);
        if (key.Length > 0) byId[key] = created;
        if (!string.IsNullOrEmpty(inputId) && !string.Equals(inputId, key, StringComparison.Ordinal)
            && !byId.ContainsKey(inputId!))
        {
            byId[inputId!] = created;
        }

        return created;
    }

    /// <summary>合成调用缺工具名 / 参数时用 custom entry 里的值补上（已有值不覆盖）。</summary>
    private static void Fill(PendingCall call, string? toolName, JsonNode? args)
    {
        if (call.ToolName.Length == 0 && !string.IsNullOrEmpty(toolName)) call.ToolName = toolName!;
        if (call.Args is null && args is not null) call.Args = args.DeepClone();
    }

    private static string? FirstNonEmpty(string? first, string? second)
        => !string.IsNullOrEmpty(first) ? first : (!string.IsNullOrEmpty(second) ? second : null);

    private static JsonNode? ReadNode(JsonNode? data, string key)
    {
        if (data is not JsonObject obj) return null;
        return obj.TryGetPropertyValue(key, out var node) ? node : null;
    }

    private static string? ReadString(JsonNode? data, string key)
    {
        var node = ReadNode(data, key);
        if (node is JsonValue value && value.TryGetValue<string>(out var text)) return text;
        return null;
    }
}

/// <summary>一次三态恢复的处置计数（<see cref="Quarantine.RecoverAsync"/> 的返回值；供测试与诊断读）。</summary>
/// <param name="Executed">确定没派发 / 没开始 → 补 journal 后执行并落 <c>tool_result</c> 的调用数。</param>
/// <param name="Reconciled">dispatched 无 result → 对账 Applied / NotApplied 并补 <c>tool_result</c> 的调用数。</param>
/// <param name="Quarantined">Unknown / 工具缺失 / 对账抛 → 写 <c>tool_quarantine</c> 的调用数。</param>
internal sealed record QuarantineRecoveryResult(int Executed, int Reconciled, int Quarantined);

/// <summary>一次工具调用在写保护扫描里的对账结果（<see cref="Quarantine.Scan"/> 的元素；internal，供恢复 / 裁决复用）。</summary>
internal sealed class PendingCall
{
    /// <summary>provider 侧的调用 id（assistant <c>ToolCall.Id</c>；合成调用取 custom entry 里的 <c>toolCallId</c> / <c>inputId</c>）。</summary>
    internal string ToolCallId { get; set; } = string.Empty;

    /// <summary>工具名（assistant <c>ToolCall.Name</c>；缺失时取 custom entry 的 <c>tool</c>）。</summary>
    internal string ToolName { get; set; } = string.Empty;

    /// <summary>调用参数原文（assistant <c>ToolCall.Arguments</c> 的深拷贝）。</summary>
    internal JsonNode? Args { get; set; }

    /// <summary>当前分支上有没有 <c>tool_pending</c>。</summary>
    internal bool HasPending { get; set; }

    /// <summary>最近一条 <c>tool_pending</c> 的 <c>inputId</c>。</summary>
    internal string? PendingInputId { get; set; }

    /// <summary>最近一条 <c>tool_pending</c> 记的 <c>args</c> 原文（恢复时直接执行用）。</summary>
    internal JsonNode? PendingArgs { get; set; }

    /// <summary>最近一条 <c>tool_pending</c> 记的 <c>tool</c> 名。</summary>
    internal string? PendingToolName { get; set; }

    /// <summary>当前分支上有没有 <c>tool_dispatched</c>。</summary>
    internal bool HasDispatched { get; set; }

    /// <summary>当前分支上有没有配对的 <c>tool_result</c>（<c>ToolResultMessage.ToolCallId == ToolCallId</c>）。</summary>
    internal bool HasResult { get; set; }

    /// <summary>当前分支上有没有 <c>tool_quarantine</c>。</summary>
    internal bool HasQuarantine { get; set; }

    /// <summary>最近一条 <c>tool_quarantine</c> 的 <c>inputId</c>。</summary>
    internal string? QuarantineInputId { get; set; }
}
