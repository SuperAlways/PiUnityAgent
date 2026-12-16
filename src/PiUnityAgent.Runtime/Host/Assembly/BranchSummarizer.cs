using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Facts;

namespace PiUnityAgent.Runtime.Host.Assembly;

// P5.6 的分支摘要（spec §4.10 / §7.11；23 附四 §七）：被放弃条目的收集、漂移写入计数、摘要生成与中止。
//
// 五条不能改错的规则：
//  ① 本类不改 leaf、不写 entry、不发事件——落点（SetLeaf / AppendWithParentAsync / Navigated）全归 AgentLoop；
//     失败 / 取消也一样：返回 null，让 AgentLoop 照常返回、什么都不落。
//  ② Collect 取 oldLeafId 父链上「common 之后」的条目（root→leaf 正序）；commonId == null → 整条链；
//     common 不在链上 → 空；oldLeafId == null → 空。
//  ③ 摘要输入跳过 toolResult（ProjectEntriesForSummary(includeToolResults: false)）——摘要看到的是
//     assistant 的 toolCalls，不是工具的长输出；序列化与投影复用 DefaultCompactionStrategy 的两个静态口。
//  ④ 请求恰好 2 条消息（SystemMessage = BranchSummarySystemPrompt + UserMessage = 提示词），走当前模型；
//     取消是流内终态（StopReason.Aborted），先判取消再判三种失败；失败 / 取消 / 异常一律返回 null、不抛。
//  ⑤ AbortAsync 取消正在飞的 _runningCts 并等 _runningTcs：GenerateAsync 的 finally 无条件完成它，
//     任何路径（成功 / 失败 / 取消 / 异常）都不能让 AbortAsync 挂住。

/// <summary>分支摘要的输出：摘要正文 + 这次调用的 usage（失败 / 取消时整个输出为 <c>null</c>）。</summary>
internal sealed record BranchSummaryOutput(string Summary, Usage? Usage);

/// <summary>分支摘要器：收集被放弃条目、数漂移写入、调当前模型生成摘要并支持中止（spec §4.10 / §7.11）。</summary>
/// <remarks>
/// <para><b>为什么独立于 <see cref="AgentLoop"/></b>：收集与漂移是纯函数、生成是一次独立模型调用、中止只管一个 CTS；
/// 拆出来导航编排（<c>NavigateTreeAsync</c>）就只剩「守卫 → 摘要 → 落点 → 重投影 → 事件」。</para>
/// <para><b>同一时刻只有一个摘要在飞</b>：调用方（<c>AgentLoop.NavigateTreeAsync</c>）持门后才调本类；
/// 本类只护 <see cref="_runningCts"/> / <see cref="_runningTcs"/> 两个字段，不做并发排队。</para>
/// </remarks>
internal sealed class BranchSummarizer
{
    /// <summary>分支摘要调用的 system prompt（逐字照 pi；测试可断）。</summary>
    internal const string BranchSummarySystemPrompt =
        "You are a branch summarization assistant. The conversation below is a branch that the conversation is leaving. Summarize it so another assistant can continue without losing important context.\n\nDo NOT continue the conversation. Do NOT respond to any questions in the conversation. ONLY output the structured summary.";

    /// <summary>用户提示词的头（被放弃分支对话的前缀）。</summary>
    private const string PromptHeader = "以下是被放弃分支的对话：\n\n";

    /// <summary>用户提示词的尾（五个稳定段名；跨次分支摘要保持同一套标题）。</summary>
    private const string PromptFooter =
        "\n\n请按以下段落输出摘要（段名保持稳定）：## 当前情境\n## 关键承诺与约定\n## 进展\n## 未了结的事\n## 需要记住的细节";

    /// <summary>自定义要求的行前缀（非空才追加）。</summary>
    private const string CustomInstructionsPrefix = "\n\n额外要求：";

    /// <summary>漂移说明的前缀。</summary>
    private const string DriftNotePrefix = "自该位置之后，世界已发生变化（";

    /// <summary>漂移说明的后缀（数字与后缀之间有一个空格）。</summary>
    private const string DriftNoteSuffix = " 次写入）。";

    private readonly SessionFacts _facts;
    private readonly IModelPort? _models;
    private readonly ModelController _modelController;

    /// <summary>保护 <see cref="_runningCts"/> / <see cref="_runningTcs"/> 的锁（锁内不 await、不 Cancel）。</summary>
    private readonly object _lock = new object();

    /// <summary>正在跑的摘要调用的取消源（<see cref="AbortAsync"/> 的 <c>Cancel()</c> 打在这上面）；<c>null</c> = 没有在跑。</summary>
    private CancellationTokenSource? _runningCts;

    /// <summary>正在跑的摘要调用的收口信号（<see cref="AbortAsync"/> 等它）；<c>null</c> = 没有在跑。</summary>
    private TaskCompletionSource<bool>? _runningTcs;

    /// <summary>装配：只取分支摘要真正用到的几样（facts / 模型端口 / 模型控制）。</summary>
    /// <param name="facts">会话事实底座（<c>SessionId</c> 与 <see cref="EntryIndex.PathTo"/>）。</param>
    /// <param name="state">会话运行态；本类不读它（装配形参，与 <c>AgentLoop</c> 的装配签名一致）。</param>
    /// <param name="events">事件分发器；本类不读它（同上：落点与事件归 <c>AgentLoop</c>）。</param>
    /// <param name="models">模型端口；<c>null</c> = <see cref="GenerateAsync"/> 返回 <c>null</c>。</param>
    /// <param name="modelController">模型控制（解析当前模型 + 有效思考档位）。</param>
    /// <param name="options">会话装配选项；本类不读它（同上）。</param>
    /// <param name="tools">工具册；本类只验非空（<c>IsAccumulative</c> 由调用方在 <see cref="CountDriftWrites"/> 里传入）。</param>
    /// <exception cref="ArgumentNullException"><paramref name="facts"/> / <paramref name="state"/> / <paramref name="events"/> /
    /// <paramref name="modelController"/> / <paramref name="options"/> / <paramref name="tools"/> 为 <c>null</c>。</exception>
    internal BranchSummarizer(
        SessionFacts facts, SessionState state, EventDispatcher events,
        IModelPort? models, ModelController modelController, AgentSessionOptions options, ToolRegistry tools)
    {
        _facts = facts ?? throw new ArgumentNullException(nameof(facts));
        _models = models;
        _modelController = modelController ?? throw new ArgumentNullException(nameof(modelController));
        if (state is null) throw new ArgumentNullException(nameof(state));
        if (events is null) throw new ArgumentNullException(nameof(events));
        if (options is null) throw new ArgumentNullException(nameof(options));
        if (tools is null) throw new ArgumentNullException(nameof(tools));
    }

    /// <summary>收集被放弃分支的条目：<paramref name="oldLeafId"/> 的父链上、<paramref name="commonId"/> 之后的条目（root→leaf 正序）。</summary>
    /// <param name="facts">会话事实底座（用 <see cref="EntryIndex.PathTo"/> 取 oldLeaf 的父链）。</param>
    /// <param name="oldLeafId">被离开的叶子 id；<c>null</c> → 空。</param>
    /// <param name="commonId">公共祖先 id；<c>null</c> → 整条链；不在链上 → 空。</param>
    /// <returns>按时间顺序（root→leaf 正序）排列的被放弃条目；没有 → 空表。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="facts"/> 为 <c>null</c>。</exception>
    /// <remarks>
    /// <para><b>为什么取 common 之后</b>：common 本身仍在目标分支上（是两条分支的交点），不属于被放弃的部分；
    /// 被放弃的是 common 的子节点一路到 oldLeaf。</para>
    /// <para><b>未知的 oldLeafId 给空而不是抛</b>：<see cref="EntryIndex.PathTo"/> 对未知 id 返回空链（只读查询口径）。</para>
    /// </remarks>
    internal static IReadOnlyList<SessionEntry> Collect(SessionFacts facts, string? oldLeafId, string? commonId)
    {
        if (facts is null) throw new ArgumentNullException(nameof(facts));
        if (oldLeafId is null) return Array.Empty<SessionEntry>();

        var chain = facts.Index.PathTo(oldLeafId);
        if (commonId is null) return chain;

        for (var i = 0; i < chain.Count; i++)
        {
            if (!string.Equals(chain[i].Id, commonId, StringComparison.Ordinal)) continue;
            if (i == chain.Count - 1) return Array.Empty<SessionEntry>();

            var abandoned = new SessionEntry[chain.Count - i - 1];
            for (var j = 0; j < abandoned.Length; j++) abandoned[j] = chain[i + 1 + j];
            return abandoned;
        }

        return Array.Empty<SessionEntry>();
    }

    /// <summary>数被放弃分支里「已成功落地的累加型写入」次数（spec §4.10-7）。</summary>
    /// <param name="abandoned">被放弃的条目（按顺序）。</param>
    /// <param name="tools">工具册（<c>ToolRegistry.IsAccumulative</c> 查全注册表）。</param>
    /// <returns>累加型 <see cref="ToolCall"/> 且存在配对成功结果（<c>ToolCallId</c> 相同且 <c>!IsError</c>）的次数。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="abandoned"/> 或 <paramref name="tools"/> 为 <c>null</c>。</exception>
    /// <remarks>
    /// <para><b>只数「成功落地」的写</b>：工具没跑（无结果）或跑失败（<c>IsError</c>）都没有改变世界，
    /// 不该向模型报「世界已发生变化」。</para>
    /// <para><b>只数 Accumulative</b>：读 / 覆盖写（<c>Idempotent</c>）不产生累加漂移。</para>
    /// </remarks>
    internal static int CountDriftWrites(IReadOnlyList<SessionEntry> abandoned, ToolRegistry tools)
    {
        if (abandoned is null) throw new ArgumentNullException(nameof(abandoned));
        if (tools is null) throw new ArgumentNullException(nameof(tools));

        var count = 0;
        for (var i = 0; i < abandoned.Count; i++)
        {
            if (abandoned[i] is not MessageEntry { Message: AssistantMessage assistant }) continue;
            if (assistant.Content is null) continue;

            for (var j = 0; j < assistant.Content.Count; j++)
            {
                if (assistant.Content[j] is not ToolCall call) continue;
                if (!tools.IsAccumulative(call.Name)) continue;
                if (!HasCompletedResult(abandoned, call.Id)) continue;
                count++;
            }
        }

        return count;
    }

    /// <summary>漂移说明：有已完成的累加写入才给文案（spec §4.10-7）。</summary>
    /// <param name="completedWrites">已成功落地的累加写入次数。</param>
    /// <returns><c>&lt;= 0</c> → <c>null</c>；否则 <c>"自该位置之后，世界已发生变化（N 次写入）。"</c>。</returns>
    internal static string? DriftNote(int completedWrites)
        => completedWrites <= 0 ? null : DriftNotePrefix + completedWrites + DriftNoteSuffix;

    /// <summary>调当前模型为被放弃分支生成结构化摘要（spec §4.10-6 / §7.11）。</summary>
    /// <param name="entries">被放弃的条目（<see cref="Collect"/> 的结果，按顺序）。</param>
    /// <param name="customInstructions">额外要求；<c>null</c> / 空 → 不追加。</param>
    /// <param name="ct">调用方取消（入口已取消 → 抛 <see cref="OperationCanceledException"/>；中途取消 → 返回 <c>null</c>）。</param>
    /// <returns>成功 → 摘要正文 + usage；无模型 / 无端口 / 空条目 / 失败 / 取消 → <c>null</c>（不抛）。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="entries"/> 为 <c>null</c>。</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> 在入口已取消。</exception>
    /// <remarks>
    /// <para><b>永不因模型失败 / 取消而抛</b>（spec §7.11）：失败与取消都编码成 <c>null</c>，
    /// <c>NavigateTreeAsync</c> 照常返回，不改 leaf、不写 entry、不发 <c>Navigated</c>。</para>
    /// <para><b>取消先判</b>：<c>Ai</c> 把中止编码成流内终态（<see cref="StopReason.Aborted"/>）而不抛；
    /// 先判 <c>ct</c> / 本次调用 CTS 是否已取消与 <see cref="StopReason.Aborted"/>，再判三种失败
    /// （<see cref="StopReason.Error"/> / <see cref="StopReason.Length"/> / 带 <see cref="ToolCall"/>）。</para>
    /// <para><b>恰好 2 条消息</b>：<see cref="TranscriptContext"/> 没有单独的 system prompt 槽位，
    /// 分支摘要 system prompt 放 <c>Messages[0]</c>，用户提示词放 <c>Messages[1]</c>；session 人设与工具都不带
    /// （与 <see cref="DefaultCompactionStrategy"/> 同口径：带人设会让模型接着演，带工具会多出工具调用分支）。</para>
    /// <para><b>_runningCts / _runningTcs 在 finally 里无条件收口</b>：成功、失败、取消、异常、甚至提示词组装抛错，
    /// 都会清字段并放行 <see cref="AbortAsync"/>——否则中止方会挂死。</para>
    /// </remarks>
    internal async Task<BranchSummaryOutput?> GenerateAsync(
        IReadOnlyList<SessionEntry> entries, string? customInstructions, CancellationToken ct)
    {
        if (entries is null) throw new ArgumentNullException(nameof(entries));

        ct.ThrowIfCancellationRequested();
        if (entries.Count == 0) return null;

        var messages = DefaultCompactionStrategy.ProjectEntriesForSummary(entries, includeToolResults: false);
        var prompt = PromptHeader + DefaultCompactionStrategy.SerializeConversation(messages) + PromptFooter;
        if (!string.IsNullOrEmpty(customInstructions)) prompt += CustomInstructionsPrefix + customInstructions;

        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
        {
            _runningCts = cts;
            _runningTcs = tcs;
        }

        try
        {
            // P5.9 Direct 路由（spec §4.7）：解析移进 try（VirtualModelRouteException 被既有 catch (Exception) 吞成 null）。
            var resolved = await _modelController.ResolveDirectModelAsync(messages, ct).ConfigureAwait(false);
            var model = resolved.Model;
            var models = _models;
            if (model is null || models is null) return null;

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var transcript = new TranscriptContext
            {
                Messages = new Message[]
                {
                    new SystemMessage { Content = MessageContent.From(BranchSummarySystemPrompt), Timestamp = now },
                    new UserMessage { Content = MessageContent.From(prompt), Timestamp = now },
                },
            };

            SimpleStreamOptions simple = new SimpleStreamOptions
            {
                SessionId = _facts.SessionId,
                CancellationToken = cts.Token,
            };
            if (model.Reasoning) simple = simple with { Reasoning = resolved.Thinking };

            var final = await models.Stream(model, transcript, simple).WaitForDoneAsync().ConfigureAwait(false);

            // 取消是流内终态（spec §7.11 / 23 §7.17-8）：先判取消与中止，再判三种失败；失败 / 取消一律 null。
            if (ct.IsCancellationRequested || cts.IsCancellationRequested || final.StopReason == StopReason.Aborted)
                return null;
            if (final.StopReason == StopReason.Error || final.StopReason == StopReason.Length) return null;
            if (final.Content.OfType<ToolCall>().Any()) return null;

            return new BranchSummaryOutput(
                string.Concat(final.Content.OfType<TextContent>().Select(t => t.Text)),
                final.Usage);
        }
        catch (Exception)
        {
            // 失败 / 取消不抛：模型端异常、流读取异常、坏消息都按「没生成出摘要」处理（spec §7.11）。
            return null;
        }
        finally
        {
            // 先摘字段（新的 AbortAsync 立即返回），再释放 CTS，最后放行等着的 AbortAsync。
            lock (_lock)
            {
                if (ReferenceEquals(_runningCts, cts)) _runningCts = null;
                if (ReferenceEquals(_runningTcs, tcs)) _runningTcs = null;
            }

            cts.Dispose();
            tcs.TrySetResult(true);
        }
    }

    /// <summary>中止正在飞的摘要调用，并等它真正停下（spec §4.10 / §7.11）。<b>不抛</b>。</summary>
    /// <remarks>
    /// <para><b>无在飞摘要 → 立即返回</b>（<c>null</c> 字段）。</para>
    /// <para><b>不持锁取消 / 等待</b>：<c>Cancel()</c> 会同步跑注册回调（流工厂里的等待续体），锁内只做字段快照。</para>
    /// <para><b>吞 <see cref="ObjectDisposedException"/></b>：快照与 <c>Cancel()</c> 之间摘要可能刚好收尾并释放了
    /// CTS——那表示已经没什么可中止的；收口信号仍会完成，下面照常 await 它（要么立即返回，要么等 finally 放行）。</para>
    /// </remarks>
    internal async Task AbortAsync()
    {
        CancellationTokenSource? cts;
        TaskCompletionSource<bool>? tcs;
        lock (_lock)
        {
            cts = _runningCts;
            tcs = _runningTcs;
        }

        if (cts is null || tcs is null) return;

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        await tcs.Task.ConfigureAwait(false);
    }

    /// <summary>被放弃条目里是否有配对的成功 tool result（<c>ToolCallId</c> 相同且 <c>!IsError</c>）。</summary>
    private static bool HasCompletedResult(IReadOnlyList<SessionEntry> abandoned, string? toolCallId)
    {
        for (var i = 0; i < abandoned.Count; i++)
        {
            if (abandoned[i] is MessageEntry entry
                && entry.Message is ToolResultMessage result
                && !result.IsError
                && string.Equals(result.ToolCallId, toolCallId, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
