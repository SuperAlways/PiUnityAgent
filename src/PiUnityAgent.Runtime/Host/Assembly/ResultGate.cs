using System;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Core.Agent;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Runtime.Facts;

namespace PiUnityAgent.Runtime.Host.Assembly;

// R18b 结果接力门（36 §5.2 / T18 · T19）：
// OnAfterToolCall 扩展链按注册序接力（后一个看到前一个改后的 Result / IsError），ToolResultGate 在链之后；
// 返回完整终态 patch，未改任何东西 → null。
//
// 三条不能改错的规则：
//  ① 链按注册序接力：每个 handler 拿到的是「当前 result / isError」包装的 ctx；返回非 null patch 就合并，
//     并标记 modified；抛异常的 handler 记一条诊断（只记异常类型名，不带正文）后跳过，后面的继续。
//  ② ToolResultGate 在链之后：它看到的是链改后的 Result / IsError；非法块检查与 16 KB 截断都在这最后一步。
//  ③ 返回完整终态 patch（Content / Details / StructuredContent / IsError / Usage / Terminate 一项不落），
//     否则 Core 的逐字段覆盖（patch.Content ?? result.Content 等）会把前面链上的改动丢掉一半。

/// <summary>结果接力门（<c>36 §5.2</c> / <c>spec §4.11</c>）：OnAfterToolCall 扩展链接力在前，<see cref="ToolResultGate"/> 兜底在后。</summary>
/// <remarks>
/// <para><b>链按注册序接力</b>（后一个看到前一个改后的 <c>Result</c> / <c>IsError</c>）；<see cref="ToolResultGate"/>
/// 在链之后（<c>36 §5.2</c>）；返回完整终态 patch，未改任何东西 → <c>null</c>。</para>
/// <para><b>异常隔离</b>：单个 handler 抛出（同步或异步）只记一条诊断并跳过，不中断链、不让循环崩在钩子上。</para>
/// <para><b>合并语义与 <c>Core.ToolExecution.Finalize</c> 逐字段同语义</b>：提供即替换、省略即保留原值；
/// <c>Content</c> 被替换而未提供 <c>StructuredContent</c> 时清掉旧的结构化内容（可能不再匹配）；无深合并。</para>
/// <para><b>线程安全</b>：无状态，全部中间量是局部变量；<see cref="_gate"/> / <see cref="_facts"/> 只读。</para>
/// </remarks>
internal sealed class ResultGate
{
    private readonly ToolResultGate _gate;
    private readonly SessionFacts _facts;

    /// <summary>建一个结果接力门。</summary>
    /// <param name="gate">兜底的 <see cref="ToolResultGate"/>（链之后跑，含非法块检查与 16 KB 截断）。</param>
    /// <param name="facts">事实底座（handler 抛异常时记诊断）。</param>
    /// <exception cref="ArgumentNullException"><paramref name="gate"/> 或 <paramref name="facts"/> 为 <c>null</c>。</exception>
    internal ResultGate(ToolResultGate gate, SessionFacts facts)
    {
        _gate = gate ?? throw new ArgumentNullException(nameof(gate));
        _facts = facts ?? throw new ArgumentNullException(nameof(facts));
    }

    /// <summary>跑一遍 OnAfterToolCall 扩展链，再把链改后的结果交给 <see cref="ToolResultGate"/>。</summary>
    /// <param name="ctx">AfterToolCall 的上下文（初始 <c>Result</c> / <c>IsError</c> 取它）。</param>
    /// <param name="extensions">扩展注册表；<c>null</c> 或没有 handler → 链为空，直接问闸门。</param>
    /// <param name="ct">透传给每个 handler 的取消信号。</param>
    /// <returns>完整终态 patch；链与闸门都没有改动 → <c>null</c>（Core 保留原值）。</returns>
    internal async Task<AfterToolCallResult?> RunAsync(AfterToolCallContext ctx, ExtensionRegistry? extensions, CancellationToken ct)
    {
        var result = ctx.Result;
        var isError = ctx.IsError;
        var modified = false;
        if (extensions is not null)
        {
            foreach (var handler in extensions.SnapshotAfterToolCallHandlers())
            {
                AfterToolCallResult? patch;
                try
                {
                    patch = await handler(ctx with { Result = result, IsError = isError }, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _facts.ReportDiagnostic("扩展 OnAfterToolCall 抛出异常已忽略：" + ex.GetType().Name);
                    continue;
                }
                if (patch is null) continue;
                ApplyPatch(ref result, ref isError, patch);
                modified = true;
            }
        }

        var gatePatch = _gate.Apply(ctx with { Result = result, IsError = isError });
        if (gatePatch is not null)
        {
            ApplyPatch(ref result, ref isError, gatePatch);
            modified = true;
        }

        if (!modified) return null;
        return new AfterToolCallResult(
            Content: result.Content,
            Details: result.Details,
            StructuredContent: result.StructuredContent,
            IsError: isError,
            Usage: result.Usage,
            Terminate: result.Terminate);
    }

    // 把 patch 逐字段合并进 result / isError（与 Core.ToolExecution.Finalize 逐字段同语义）：
    // Content 非 null → 替换 Content，并同步 StructuredContent（patch 未给 → 清掉旧的结构化内容）；
    // 否则 StructuredContent 非 null → 只替换它；Details / Usage / Terminate / IsError 非 null 才覆盖。
    private static void ApplyPatch(ref AgentToolResult result, ref bool isError, AfterToolCallResult patch)
    {
        if (patch.Content is not null)
        {
            result = result with { Content = patch.Content };
            result = result with { StructuredContent = patch.StructuredContent };   // 未给 → 清掉旧的结构化内容
        }
        else if (patch.StructuredContent is not null)
        {
            result = result with { StructuredContent = patch.StructuredContent };
        }
        if (patch.Details is not null) result = result with { Details = patch.Details };
        if (patch.Usage is not null) result = result with { Usage = patch.Usage };
        if (patch.Terminate is not null) result = result with { Terminate = patch.Terminate.Value };
        if (patch.IsError is not null) isError = patch.IsError.Value;
    }
}
