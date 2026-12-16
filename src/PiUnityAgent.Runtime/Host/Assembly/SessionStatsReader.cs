using System;
using System.Threading;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Host.Assembly;

/// <summary>会话统计聚合（spec §4.9.2；<c>AgentSession.GetSessionStatsAsync</c> 的转发目标）：只算当前分支。</summary>
/// <remarks>
/// <para><b>只算当前分支</b>（<c>facts.Index.Path</c>，root→leaf）：被放弃的分支不计——pi 遍历全部 entries 会把放弃的分支也算进去。</para>
/// <para><b>口径</b>：<c>UserMessage</c> / <c>AssistantMessage</c>（含其中 <c>ToolCall</c> 个数 + 其 <c>Usage</c>）/ <c>ToolResultMessage</c> 计数；
/// <c>UsageEntry</c>（如 <c>cache_warm</c>）同样累加四类 token 与成本；<c>TotalMessages = User + Assistant + ToolResults</c>
/// （system / custom_message 不算对话发言）；<c>TokenUsage.Total = Input + Output + CacheRead + CacheWrite</c>（不用 <c>Usage.TotalTokens</c>）。</para>
/// <para><b>只读、不持门</b>：<c>Index.Path</c> 返回新列表；disposed → ODE 由 <c>AgentSession</c> 在转发前守卫（本类只认
/// <see cref="SessionFacts"/> 与 <c>ct</c>）。</para>
/// </remarks>
internal static class SessionStatsReader
{
    /// <summary>读当前分支聚合出 <see cref="SessionStats"/>。</summary>
    /// <param name="facts">事实底座（只读 <c>Index.Path</c> 与 <c>SessionId</c>）。</param>
    /// <param name="ct">取消：入口检查一次。</param>
    /// <returns>当前分支的统计（空分支全 0、<c>LastActiveAt == null</c>）。</returns>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> 已取消。</exception>
    internal static SessionStats Read(SessionFacts facts, CancellationToken ct)
    {
        if (facts is null) throw new ArgumentNullException(nameof(facts));
        ct.ThrowIfCancellationRequested();

        var branch = facts.Index.Path;   // 快照（root→leaf；被放弃的分支不在里面）

        var userMessages = 0;
        var assistantMessages = 0;
        var toolCalls = 0;
        var toolResults = 0;
        var input = 0;
        var output = 0;
        var cacheRead = 0;
        var cacheWrite = 0;
        var cost = 0m;
        long? lastTimestamp = null;

        for (var i = 0; i < branch.Count; i++)
        {
            var entry = branch[i];
            if (lastTimestamp is null || entry.TimestampUtcTicks > lastTimestamp.Value)
                lastTimestamp = entry.TimestampUtcTicks;

            switch (entry)
            {
                case MessageEntry messageEntry:
                    switch (messageEntry.Message)
                    {
                        case UserMessage _:
                            userMessages++;
                            break;

                        case AssistantMessage assistant:
                            assistantMessages++;
                            if (assistant.Content is not null)
                            {
                                for (var c = 0; c < assistant.Content.Count; c++)
                                {
                                    if (assistant.Content[c] is ToolCall) toolCalls++;
                                }
                            }
                            Accumulate(assistant.Usage, ref input, ref output, ref cacheRead, ref cacheWrite, ref cost);
                            break;

                        case ToolResultMessage _:
                            toolResults++;
                            break;
                    }
                    break;

                case UsageEntry usageEntry:
                    Accumulate(usageEntry.Usage, ref input, ref output, ref cacheRead, ref cacheWrite, ref cost);
                    break;
            }
        }

        return new SessionStats(
            facts.SessionId,
            userMessages,
            assistantMessages,
            toolCalls,
            toolResults,
            userMessages + assistantMessages + toolResults,
            new TokenUsage(input, output, cacheRead, cacheWrite, input + output + cacheRead + cacheWrite),
            cost,
            lastTimestamp is long ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : (DateTimeOffset?)null);
    }

    /// <summary>把一条 <see cref="Usage"/> 的四类 token 与成本累加进总数（<c>null</c> 跳过）。</summary>
    private static void Accumulate(Usage? usage, ref int input, ref int output, ref int cacheRead, ref int cacheWrite, ref decimal cost)
    {
        if (usage is null) return;
        input += usage.Input;
        output += usage.Output;
        cacheRead += usage.CacheRead;
        cacheWrite += usage.CacheWrite;
        if (usage.Cost is not null) cost += (decimal)usage.Cost.Total;
    }
}
