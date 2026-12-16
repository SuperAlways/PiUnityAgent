using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Host.Assembly;

// P5.6 的默认压缩策略（spec §4.9；23 附四 3.2）：切点计算 + 摘要请求。
// 六条不能改错的规则：
//  ① Plan 只读入参、无副作用；切点只落在回合起点（MessageEntry{UserMessage} / CustomMessageEntry /
//     BranchSummaryEntry），assistant / toolResult / compaction / system 永不做切点。
//  ② 自由裁量收口 3：累计到 Budget 时取「索引 ≤ i 的最大切点候选」，不是 >= i。
//  ③ 切点往回吞并相邻的空投影条目（留在保留侧）；前导 CompactionEntry 不进摘要输入（它的正文由增量模板带）。
//  ④ 摘要请求恰好 2 条消息（SystemMessage = SummarizationSystemPrompt + UserMessage = 提示词），
//     session 人设不进；失败/取消编码在流终态里，先判取消再判三种失败。
//  ⑤ 序列化拍平：thinking 整块丢弃、tool call 压成 `name(k=v)` 一行、单条 tool result 截到 2000 字符。
//  ⑥ Configure 是 Compactor 在 SummarizeAsync 之前的注入口（CompactionPlan 形状冻结，拿不到自定义要求）。

/// <summary>默认压缩策略：回合起点切点 + 模板化摘要（spec §4.9 / <c>23</c> 附四 §3.2）。</summary>
/// <remarks>
/// <para><b>为什么切点不落在 toolResult / assistant</b>：<see cref="CompactionPlan"/> 没有 "turn 前半段前缀" 字段，
/// 切在回合中间会把一个 tool call 和它的结果分到两侧；只在回合起点切就没有 split-turn（spec §7.9）。</para>
/// <para><b>为什么摘要请求不带 session 人设与工具</b>：这是一次独立的"读对话写摘要"调用，不是继续对话；
/// 带人设会让模型接着演，带工具会多出工具调用分支（成功路径要求响应里没有 <see cref="ToolCall"/>）。</para>
/// <para><b>无格式化校验</b>（照 pi）：只判三种失败（error / length / 带 toolCall），不检查输出里有没有
/// <c>## 当前情境</c> 等标题——摘要的消费者是下一个 LLM，不是程序。</para>
/// </remarks>
internal sealed class DefaultCompactionStrategy : ICompactionStrategy
{
    /// <summary>摘要调用的 system prompt（逐字照 pi；测试可断）。</summary>
    internal const string SummarizationSystemPrompt =
        "You are a context summarization assistant. Your task is to summarize the conversation history provided below so that another assistant can continue the work without losing important context.\n\nDo NOT continue the conversation. Do NOT respond to any questions in the conversation. ONLY output the structured summary.";

    /// <summary>单条 tool result 进摘要文本的最大字符数（超出截断并附说明，<c>23</c> §3.2.2）。</summary>
    private const int MaxToolResultChars = 2000;

    /// <summary>首次压缩的提示词头（段名是契约：跨压缩周期保持稳定，见 <c>23</c> §3.2.5）。</summary>
    private const string InitialPromptHeader =
        "请把下面的对话历史压缩成一份结构化摘要，供另一位助手在后续继续工作时使用。\n" +
        "只输出摘要，不要继续对话，也不要回答对话中的任何问题。\n\n" +
        "请严格使用以下段落标题（段名保持稳定，不要改名、不要省略）：\n\n" +
        "## 当前情境\n" +
        "（当前目标、所处场景与最重要的事实）\n\n" +
        "## 关键承诺与约定\n" +
        "（已确定的约定、承诺与关键决定）\n\n" +
        "## 进展\n" +
        "### 已完成\n" +
        "### 进行中\n" +
        "### 受阻\n\n" +
        "## 未了结的事\n" +
        "（尚未解决、需要继续跟进的事项）\n\n" +
        "## 需要记住的细节\n" +
        "（人名、地名、数字、承诺原话等关键细节）\n\n" +
        "对话历史：\n";

    /// <summary>增量压缩的规则与段落提示（PRESERVE / ADD / UPDATE 三行 + 同名段）。</summary>
    private const string IncrementalRules =
        "更新规则：\n" +
        "- PRESERVE：上一份摘要中仍然成立的信息与段落标题原样保留，不要改写、合并或删除。\n" +
        "- ADD：新对话中出现的新事实、新进展、新约定，补充进对应的段落。\n" +
        "- UPDATE：与上一份摘要冲突或已经过时的信息，改写为最新状态。\n\n" +
        "段落名必须保持稳定，输出继续使用以下标题（不要改名、不要省略）：\n\n" +
        "## 当前情境\n" +
        "## 关键承诺与约定\n" +
        "## 进展\n" +
        "### 已完成\n" +
        "### 进行中\n" +
        "### 受阻\n" +
        "## 未了结的事\n" +
        "## 需要记住的细节\n\n" +
        "新对话：\n";

    /// <summary>增量压缩提示词的前缀（把上一份摘要包进 <c>&lt;summary&gt;</c>）。</summary>
    private const string PreviousSummaryPrefix = "之前的对话已被压缩为下面的摘要：\n\n<summary>\n";

    /// <summary>增量压缩提示词里摘要包裹的后缀。</summary>
    private const string PreviousSummarySuffix = "\n</summary>\n\n";

    /// <summary>自定义要求的行前缀（非空才追加）。</summary>
    private const string CustomInstructionsPrefix = "\n\n额外要求：";

    /// <summary>没有内容时给 <see cref="CustomMessageEntry"/> 补的空 blocks（与 <see cref="Projector"/> 同口径）。</summary>
    private static readonly MessageContent EmptyContent = MessageContent.From(Array.Empty<ContentBlock>());

    private readonly SessionFacts _facts;
    private readonly IModelPort? _models;
    private readonly ModelController _modelController;

    /// <summary>自定义要求（<see cref="Configure"/> 设置；<c>null</c> = 无）。</summary>
    private string? _customInstructions;

    /// <summary>装配：只取摘要真正用到的三样（facts / 模型端口 / 模型控制）。</summary>
    /// <param name="facts">会话事实底座（<c>SessionId</c> 与当前分支 <c>Index.Path</c>）。</param>
    /// <param name="models">模型端口；<c>null</c> = <see cref="SummarizeAsync"/> 抛「no model available」。</param>
    /// <param name="modelController">模型控制（解析当前模型 + 有效思考档位）。</param>
    /// <param name="state">会话运行态；本阶段策略不读它（装配形参，保持与 <c>18</c> §二 的构造签名一致）。</param>
    /// <param name="options">会话装配选项；本阶段策略不读它（同上）。</param>
    /// <exception cref="ArgumentNullException"><paramref name="facts"/> / <paramref name="modelController"/> / <paramref name="state"/> / <paramref name="options"/> 为 <c>null</c>。</exception>
    internal DefaultCompactionStrategy(
        SessionFacts facts, IModelPort? models, ModelController modelController,
        SessionState state, AgentSessionOptions options)
    {
        _facts = facts ?? throw new ArgumentNullException(nameof(facts));
        _models = models;
        _modelController = modelController ?? throw new ArgumentNullException(nameof(modelController));
        if (state is null) throw new ArgumentNullException(nameof(state));
        if (options is null) throw new ArgumentNullException(nameof(options));
    }

    /// <summary>设置自定义要求（Compactor 在 <see cref="SummarizeAsync"/> 之前调）；<c>null</c> 清空。</summary>
    /// <param name="customInstructions">追加到摘要用户提示词末尾的要求；<c>null</c> = 不追加。</param>
    internal void Configure(string? customInstructions) => _customInstructions = customInstructions;

    /// <summary>切点计算（纯函数）：从窗口末尾按预算累加，取「索引 ≤ i 的最大切点候选」。</summary>
    /// <param name="input">当前窗口 + 预算（token）。</param>
    /// <returns>要压掉的完整条目、保留点与压缩前 token 数；窗口为空 / 累计不到预算 / 切点在起点 → 空 plan。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="input"/> 为 <c>null</c>。</exception>
    /// <remarks>
    /// <para><b>累计口径</b>：逐条 <see cref="ProjectEntriesForSummary"/>（含 tool result，过滤 system 与
    /// <c>Summarizable=false</c>）后交给 <see cref="TokenEstimator.EstimateMessages"/>；空投影记 0。</para>
    /// <para><b>回吞并</b>：<c>cutIndex</c> 前面紧挨着的空投影元数据条目（model_change / thinking_level_change 等）
    /// 移到保留侧（<c>cutIndex--</c>）——它们不值一个切点，但也不该被压进摘要输入；<c>CompactionEntry</c> 不吞。</para>
    /// <para><b>前导 compaction 不进摘要输入</b>：<c>lo</c> 从它之后起算，它的正文由增量模板的
    /// <c>previousSummary</c> 带给模型。</para>
    /// </remarks>
    public CompactionPlan Plan(CompactionInput input)
    {
        if (input is null) throw new ArgumentNullException(nameof(input));

        var entries = input.Window;
        if (entries is null || entries.Count == 0) return EmptyPlan();

        var accumulated = 0;
        var cutIndex = -1;
        for (var i = entries.Count - 1; i >= 0; i--)
        {
            accumulated += TokenEstimator.EstimateMessages(
                ProjectEntriesForSummary(new[] { entries[i] }, includeToolResults: true));
            if (accumulated < input.Budget) continue;

            // 收口 3：切点是「索引 ≤ i 的最大候选」，不是 >= i（i 本身可能就是 assistant / toolResult）。
            cutIndex = FindCutIndexAtOrBefore(entries, i);
            break;
        }

        if (cutIndex < 0) return EmptyPlan();

        while (cutIndex > 0
            && entries[cutIndex - 1] is not CompactionEntry
            && ProjectEntriesForSummary(new[] { entries[cutIndex - 1] }, includeToolResults: true).Count == 0)
        {
            cutIndex--;
        }

        var lo = entries[0] is CompactionEntry ? 1 : 0;
        if (cutIndex <= lo) return EmptyPlan();

        var toCompact = new SessionEntry[cutIndex - lo];
        for (var i = 0; i < toCompact.Length; i++) toCompact[i] = entries[lo + i];

        var windowMessages = ProjectEntriesForSummary(entries, includeToolResults: true);
        return new CompactionPlan
        {
            EntriesToCompact = toCompact,
            FirstKeptEntryId = entries[cutIndex].Id,
            TokensBefore = TokenEstimator.EstimateContextTokens(windowMessages).Tokens,
        };
    }

    /// <summary>真压：把要压的条目投影、序列化、套模板后发一次摘要请求。</summary>
    /// <param name="plan">要压的条目（完整内容）+ 保留点 + 压缩前 token 数。</param>
    /// <param name="ct">取消：入口检查一次；调用中途取消由流终态 <see cref="StopReason.Aborted"/> 表达。</param>
    /// <returns>摘要正文 + 保留点 + 这次调用的 usage + 可观测 Details（tokensBefore / entriesSummarized / modelUsed）。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="plan"/> 为 <c>null</c>。</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> 已取消，或流以 <see cref="StopReason.Aborted"/> 收场。</exception>
    /// <exception cref="InvalidOperationException">没有可用模型；或响应失败（<see cref="StopReason.Error"/> /
    /// <see cref="StopReason.Length"/> / 带 <see cref="ToolCall"/>）。</exception>
    /// <remarks>
    /// <para><b>取消先判</b>：<c>Ai</c> 的契约把中止编码成流内终态而不抛；先于错误三分支判
    /// <c>ct.IsCancellationRequested || final.StopReason == StopReason.Aborted</c>，取消才不会被误报成失败。</para>
    /// <para><b>恰好 2 条消息</b>：<see cref="TranscriptContext"/> 没有单独的 system prompt 槽位，
    /// 摘要 system prompt 放 <c>Messages[0]</c>，用户提示词放 <c>Messages[1]</c>。</para>
    /// </remarks>
    public async Task<CompactionOutput> SummarizeAsync(CompactionPlan plan, CancellationToken ct)
    {
        if (plan is null) throw new ArgumentNullException(nameof(plan));

        ct.ThrowIfCancellationRequested();
        var messages = ProjectEntriesForSummary(plan.EntriesToCompact, includeToolResults: true);

        // P5.9 Direct 路由（spec §4.7 / §7.2-11）：虚拟选择 → Route(Reason=Direct, 不读不写 state)；
        // 物理选择 → 与旧 ResolveCurrentModel 等价的路径。VirtualModelRouteException 由 Compactor 的 catch-all 收成 Failed。
        var resolved = await _modelController.ResolveDirectModelAsync(messages, ct).ConfigureAwait(false);
        var model = resolved.Model;
        var models = _models;
        if (model is null || models is null) throw new InvalidOperationException("no model available");

        var serialized = SerializeConversation(messages);
        var promptText = BuildPrompt(serialized, FindPreviousSummary());

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var transcript = new TranscriptContext
        {
            Messages = new Message[]
            {
                new SystemMessage { Content = MessageContent.From(SummarizationSystemPrompt), Timestamp = now },
                new UserMessage { Content = MessageContent.From(promptText), Timestamp = now },
            },
        };

        SimpleStreamOptions simple = new SimpleStreamOptions
        {
            SessionId = _facts.SessionId,
            CancellationToken = ct,
        };
        if (model.Reasoning) simple = simple with { Reasoning = resolved.Thinking };

        var final = await models.Stream(model, transcript, simple).WaitForDoneAsync().ConfigureAwait(false);

        // 取消是流内终态（23 附四 §7.17-8）：先判它，再判三种失败。
        if (ct.IsCancellationRequested || final.StopReason == StopReason.Aborted)
            throw new OperationCanceledException(ct);
        if (final.StopReason == StopReason.Error)
            throw new InvalidOperationException(final.ErrorMessage ?? "Unknown error");
        if (final.StopReason == StopReason.Length)
            throw new InvalidOperationException("摘要被截断（stopReason=length）");
        if (final.Content.OfType<ToolCall>().Any())
            throw new InvalidOperationException("摘要响应带工具调用");

        return new CompactionOutput
        {
            Summary = string.Concat(final.Content.OfType<TextContent>().Select(t => t.Text)),
            FirstKeptEntryId = plan.FirstKeptEntryId,
            Usage = final.Usage,
            Details = new JsonObject
            {
                ["tokensBefore"] = plan.TokensBefore,
                ["entriesSummarized"] = plan.EntriesToCompact.Count,
                ["modelUsed"] = model.Id,
            },
        };
    }

    /// <summary>把条目投影成摘要输入的消息（过滤 system / <c>Summarizable=false</c> / 可选 tool result）。</summary>
    /// <param name="entries">要投影的条目（按顺序）。</param>
    /// <param name="includeToolResults"><c>true</c> = 保留 <see cref="ToolResultMessage"/>；分支摘要传 <c>false</c>。</param>
    /// <returns>按顺序投影出的消息列表（新列表）。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="entries"/> 为 <c>null</c>。</exception>
    /// <remarks>
    /// <para><b>覆盖口径与 <see cref="Projector"/> 一致</b>：<c>MessageEntry</c> 原样（坏数据 <c>Message == null</c>
    /// 与 <see cref="SystemMessage"/> 跳过）；<c>CustomMessageEntry</c> → <see cref="UserMessage"/>（<c>Content == null</c>
    /// 补空 blocks）；<c>BranchSummaryEntry</c> / <c>CompactionEntry</c> → 包裹摘要的 <see cref="UserMessage"/>。
    /// 其余条目（元数据 / usage / context_edit 等）不产出消息。</para>
    /// <para><b>时间戳取 entry 的</b>：与投影同口径，新造的 UserMessage 用 <see cref="SessionEntry.TimestampUtcTicks"/>。</para>
    /// </remarks>
    internal static IReadOnlyList<Message> ProjectEntriesForSummary(IReadOnlyList<SessionEntry> entries, bool includeToolResults)
    {
        if (entries is null) throw new ArgumentNullException(nameof(entries));

        var messages = new List<Message>(entries.Count);
        for (var i = 0; i < entries.Count; i++)
        {
            switch (entries[i])
            {
                case MessageEntry entry:
                    if (entry.Message is null || entry.Message is SystemMessage) break;
                    if (!includeToolResults && entry.Message is ToolResultMessage) break;
                    messages.Add(entry.Message);
                    break;

                case CustomMessageEntry entry:
                    if (entry.Summarizable == false) break;
                    messages.Add(new UserMessage
                    {
                        Content = entry.Content is null ? EmptyContent : MessageContent.From(entry.Content.ToBlocks()),
                        Timestamp = entry.TimestampUtcTicks,
                    });
                    break;

                case BranchSummaryEntry entry:
                    messages.Add(new UserMessage
                    {
                        Content = MessageContent.From(Projector.BranchSummaryPrefix + entry.Summary + Projector.BranchSummarySuffix),
                        Timestamp = entry.TimestampUtcTicks,
                    });
                    break;

                case CompactionEntry entry:
                    messages.Add(new UserMessage
                    {
                        Content = MessageContent.From(Projector.CompactionSummaryPrefix + entry.Summary + Projector.CompactionSummarySuffix),
                        Timestamp = entry.TimestampUtcTicks,
                    });
                    break;
            }
        }

        return messages;
    }

    /// <summary>把摘要输入的消息拍平成带标签的纯文本（<c>23</c> §3.2.2）。</summary>
    /// <param name="messages">按顺序排列的消息。</param>
    /// <returns>片段以 <c>"\n\n"</c> 连接的纯文本。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="messages"/> 为 <c>null</c>。</exception>
    /// <remarks>
    /// <para><b>三种标签</b>：<c>[User]:</c> / <c>[Assistant]:</c> / <c>[Assistant tool calls]:</c> / <c>[Tool result]:</c>。
    /// <see cref="SystemMessage"/> 与未知消息跳过。</para>
    /// <para><b>thinking 整个丢掉</b>（<see cref="ThinkingContent"/> 不进片段）：reasoning 摘要 replay 时常不成对，
    /// 塞进去会让摘要请求比被摘要的上下文还大；工具声明只需要参数键值，压成 <c>name(k=v, ...)</c> 一行。</para>
    /// <para><b>单条 tool result 截到 2000 字符</b>：全文对"总结发生了什么"没有增量，超出附
    /// <c>\n[... N more characters truncated]</c>。</para>
    /// </remarks>
    internal static string SerializeConversation(IReadOnlyList<Message> messages)
    {
        if (messages is null) throw new ArgumentNullException(nameof(messages));

        var fragments = new List<string>();
        for (var i = 0; i < messages.Count; i++)
        {
            switch (messages[i])
            {
                case UserMessage user:
                    fragments.Add("[User]: " + ExtractText(user.Content));
                    break;

                case AssistantMessage assistant:
                    var text = ExtractText(assistant.Content);
                    if (text.Length > 0) fragments.Add("[Assistant]: " + text);
                    if (assistant.Content is not null)
                    {
                        for (var j = 0; j < assistant.Content.Count; j++)
                        {
                            if (assistant.Content[j] is ToolCall call)
                                fragments.Add("[Assistant tool calls]: " + FormatToolCall(call));
                        }
                    }
                    break;

                case ToolResultMessage tool:
                    fragments.Add("[Tool result]: " + TruncateToolResult(ExtractText(tool.Content)));
                    break;
            }
        }

        return string.Join("\n\n", fragments);
    }

    /// <summary>空 plan：没有要压的条目、保留点空串、TokensBefore = 0。</summary>
    private static CompactionPlan EmptyPlan() => new CompactionPlan
    {
        EntriesToCompact = Array.Empty<SessionEntry>(),
        FirstKeptEntryId = string.Empty,
    };

    /// <summary>索引 <c>≤ fromIndex</c> 的最大切点候选；没有 → -1。</summary>
    private static int FindCutIndexAtOrBefore(IReadOnlyList<SessionEntry> entries, int fromIndex)
    {
        for (var i = fromIndex; i >= 0; i--)
        {
            if (IsCutPoint(entries[i])) return i;
        }

        return -1;
    }

    /// <summary>切点候选：回合起点（user 消息 / custom_message / branch_summary）。</summary>
    private static bool IsCutPoint(SessionEntry entry) => entry switch
    {
        MessageEntry { Message: UserMessage } => true,
        CustomMessageEntry => true,
        BranchSummaryEntry => true,
        _ => false,
    };

    /// <summary>从当前分支往前找第一条 <see cref="CompactionEntry"/> 的摘要；没有 → <c>null</c>（首次压缩）。</summary>
    private string? FindPreviousSummary()
    {
        var path = _facts.Index.Path;
        for (var i = path.Count - 1; i >= 0; i--)
        {
            if (path[i] is CompactionEntry compaction) return compaction.Summary;
        }

        return null;
    }

    /// <summary>拼用户提示词：首次 / 增量模板 + 可选的自定义要求。</summary>
    private string BuildPrompt(string serialized, string? previousSummary)
    {
        var prompt = previousSummary is null
            ? InitialPromptHeader + serialized
            : PreviousSummaryPrefix + previousSummary + PreviousSummarySuffix + IncrementalRules + serialized;

        if (!string.IsNullOrEmpty(_customInstructions))
            prompt += CustomInstructionsPrefix + _customInstructions;

        return prompt;
    }

    /// <summary>一条 <see cref="ToolCall"/> → <c>name(k=v, ...)</c>；空参数 → <c>name()</c>。</summary>
    private static string FormatToolCall(ToolCall call)
    {
        var arguments = call.Arguments;
        if (arguments is null || arguments.Count == 0) return call.Name + "()";

        var sb = new StringBuilder();
        sb.Append(call.Name).Append('(');
        var first = true;
        foreach (var pair in arguments)
        {
            if (!first) sb.Append(", ");
            first = false;
            sb.Append(pair.Key).Append('=').Append(pair.Value?.ToJsonString() ?? "null");
        }

        sb.Append(')');
        return sb.ToString();
    }

    /// <summary>单条 tool result 文本截到 2000 字符（超出附截断说明）。</summary>
    private static string TruncateToolResult(string text)
    {
        if (text.Length <= MaxToolResultChars) return text;

        return text.Substring(0, MaxToolResultChars)
            + "\n[... " + (text.Length - MaxToolResultChars) + " more characters truncated]";
    }

    /// <summary>内容块里的纯文本（只取 <see cref="TextContent"/>；thinking / toolCall / 图片跳过）。</summary>
    private static string ExtractText(IReadOnlyList<ContentBlock>? blocks)
    {
        if (blocks is null || blocks.Count == 0) return string.Empty;

        var sb = new StringBuilder();
        for (var i = 0; i < blocks.Count; i++)
        {
            if (blocks[i] is TextContent text) sb.Append(text.Text);
        }

        return sb.ToString();
    }

    /// <summary><see cref="MessageContent"/> 的纯文本形态（与 <c>EntrySerializer.ExtractText</c> 同口径）。</summary>
    private static string ExtractText(MessageContent? content) => content switch
    {
        MessageContent.Text text => text.Value,
        MessageContent.Blocks blocks => ExtractText(blocks.Value),
        _ => string.Empty,
    };
}
