using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Host.Assembly;

// 写保护 §A（P5.8，spec §4.2.1 / 23 §四）：预写数据形状 + 三态扫描 + 两个计数。
// 静态助手，不持有状态；调用方：ToolRegistry（顶层 Accumulative 预写 / 隔离暂停判据）、
// AgentLoop（离散点刷新 Status 计数）、后续 Task（恢复扫描 / 裁决 / Abort 超时留隔离）。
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
        => facts.AppendAsync(new CustomEntry
        {
            CustomType = ToolPendingType,
            Data = PendingData(tool, invocation),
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
    internal static JsonObject PendingData(ITool tool, ToolInvocation invocation) => new JsonObject
    {
        ["toolCallId"] = invocation.ToolCallId,
        ["inputId"] = invocation.InputId,
        ["tool"] = tool.Name,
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
