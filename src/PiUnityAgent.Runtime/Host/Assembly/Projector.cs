using System;
using System.Collections.Generic;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Host.Assembly;

// 20 §6 四步链的落点：②取路径 → ③裁压缩 → ④逐条转（+ 状态旁路）。
// 本阶段只做"逐条转"与"状态旁路"：裁压缩要 compaction 基线（P5.6），窗口切分也归 P5.6，
// 所以还没切过的 path 直接就是输入（"窗口 = 整条当前分支"）。
//
// 六条不能改错的规则：
//  ① 产出照 20 §6.4 的十一种表。九种返回 []：六种静默（thinking_level_change / model_change / usage /
//     label / session_info / custom）+ 三种跳过（compaction / branch_summary / context_edit，还进
//     SkippedKinds）——本阶段没有 API 能造出它们（压缩 = P5.6，导航 = P5.6，重试 = P5.8），
//     所以"克制没做"这件事要交给调用方记一条诊断，不能在这里静默吞掉（23 附六：诊断给作者看）。
//  ② 状态旁路必须扫**完整 path**（20 §6.6 / §6.8 第 3 条）：压缩会吃掉早期的 model_change，而"现在用什么模型"
//     要回溯到压缩之前。ScanState 的形参刻意叫 path——P5.6 引入 window / contextEntries 之后，
//     传进去的必须仍是完整 path，而不是裁过的那一份。**这是本节最容易写错的一处。**
//  ③ 纯函数：不读 IO、不碰 SessionFacts、不写诊断、不抛（除 path 为 null）。同一个 path 恒等的结果，
//     所以它可以被每次 run 前重算，也可以在测试里直接调。
//  ④ SkippedKinds 按"一种 kind 一条"去重（首次出现顺序）：诊断是给作者看的，一次压缩记一条就够，
//     逐条记会把诊断刷屏。
//  ⑤ content 为 null（手改文件）时补空、message 为 null 时不出消息：投影是每次 run 的必经之路，
//     一条坏数据不该炸掉整次 run（20 §6.4 的"防手改文件"）。
//  ⑥ Display / Details / Summarizable 不进消息（20 §6.7 / §6.9）：它们留在 entry 上给 UI 投影读；
//     Summarizable = false 只影响压缩喂什么，不影响它进上下文。

/// <summary>投影器：把当前分支翻成"模型看得到的消息 + 状态旁路"（<c>20</c> §6.4 / §6.6）。</summary>
/// <remarks>
/// <para><b>纯函数，不是组件</b>：没有状态、没有构造、没有 <see cref="IDisposable"/>。它的输入是一份快照
/// （<c>Index.Path</c> 返回的是新列表），输出是一份新列表——主线程读 <c>SessionState.Messages</c> 时不会看到半成品。</para>
/// <para><b>为什么 <see cref="ProjectionResult"/> 带 <c>SkippedKinds</c> 而不是自己写诊断</b>：诊断的载体是
/// <see cref="SessionFacts"/>（它才持有诊断列表），而本类型刻意不认识它——一个只吃列表的函数才好测、才能在
/// P5.6 被裁切逻辑原样复用。</para>
/// </remarks>
internal static class Projector
{
    /// <summary>"没有内容"的那一条（补空用）：与读侧把 JSON <c>null</c> 读成空 blocks 同口径。</summary>
    private static readonly ContentBlock[] EmptyBlocks = Array.Empty<ContentBlock>();

    /// <summary>补空时用的 <see cref="MessageContent"/>（不可变，可以共用同一份）。</summary>
    private static readonly MessageContent EmptyContent = MessageContent.From(EmptyBlocks);

    /// <summary>把一条分支（root→leaf）翻成模型消息 + 状态（<c>20</c> §6.4）。</summary>
    /// <param name="path">当前分支，root→leaf（<see cref="Facts.EntryIndex.Path"/> 给，已跳过 <c>session_info</c>）。</param>
    /// <param name="fallbackThinking">分支上没有任何 <c>thinking_level_change</c> 时用的档位（settings 的默认值）。</param>
    /// <returns>消息快照 + 状态 + 本阶段刻意跳过的 kind（已去重）。</returns>
    /// <remarks>
    /// <para><b>顺序即语义</b>：消息按 path 顺序产出；thinking / model 是"最后一条生效"——assistant 记的物理模型
    /// 也会参与赋值，所以后面一条 <c>model_change</c> 能覆盖它（<c>23</c> 附一之四的折叠规则）。</para>
    /// <para><b>本阶段不产出</b>：<c>compaction</c> / <c>branch_summary</c> / <c>context_edit</c> 三种的正文
    /// （P5.6 / P5.8），它们只进 <see cref="ProjectionResult.SkippedKinds"/>。</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> 为 <c>null</c>（"没有分支"是空列表，不是 null）。</exception>
    internal static ProjectionResult Project(IReadOnlyList<SessionEntry> path, ThinkingLevel fallbackThinking)
    {
        if (path is null) throw new ArgumentNullException(nameof(path));

        var messages = new List<Message>(path.Count);
        var skipped = new List<EntryKind>(0);

        foreach (var entry in path)
        {
            switch (entry)
            {
                case MessageEntry message:
                    // 一条原样（含 system）。只有"坏数据"那一支会新建一条补空的。
                    var projected = ProjectMessage(message.Message);
                    if (projected is not null) messages.Add(projected);
                    break;

                case CustomMessageEntry custom:
                    messages.Add(ProjectCustomMessage(custom));
                    break;

                case CompactionEntry _:
                    AddSkipped(skipped, EntryKind.Compaction);
                    break;

                case BranchSummaryEntry _:
                    AddSkipped(skipped, EntryKind.BranchSummary);
                    break;

                case ContextEditEntry _:
                    AddSkipped(skipped, EntryKind.ContextEdit);
                    break;

                default:
                    // thinking_level_change / model_change / usage / label / session_info / custom → []
                    // 前两种的状态在 ScanState 里取；后四种本阶段没有任何消费方。
                    break;
            }
        }

        // 状态旁路单独一遍，输入永远是完整 path（规则 ②）：与上面的"逐条转"分开写，
        // 是为了让 P5.6 裁切 contextEntries 时不可能顺手把它一起裁掉。
        ScanState(path, fallbackThinking, out var thinkingLevel, out var model);

        return new ProjectionResult(messages.ToArray(), thinkingLevel, model, skipped.ToArray());
    }

    /// <summary>状态旁路（<c>20</c> §6.6）：<paramref name="path"/> 必须是<b>完整</b>分支，不是裁过的 <c>contextEntries</c>。</summary>
    /// <param name="path">完整分支（root→leaf）。</param>
    /// <param name="fallback">没有任何 <c>thinking_level_change</c> 时的档位。</param>
    /// <param name="thinking">最后一条可解析的 <c>thinking_level_change</c>，否则 <paramref name="fallback"/>。</param>
    /// <param name="model">最后一条 <c>model_change</c>，或最后一条 assistant 的物理模型；都没有 → <c>null</c>。</param>
    /// <remarks>
    /// <para><b>为什么必须用完整 path</b>：压缩会吃掉早期的 <c>model_change</c>，而"现在用什么模型"要回溯到压缩之前
    /// （<c>20</c> §6.6 的原话，也是 §6.8 的第 3 条"不能写错的点"）。从裁过的数组上扫，压缩后的会话就会"忘了"自己的模型。</para>
    /// <para><b>档位解析失败保留上一档</b>：线上是字符串（落盘格式冻结），手改出来的 <c>"off"</c> 不是
    /// <see cref="ThinkingLevel"/> 的成员（<c>Off</c> 只在 <see cref="ModelThinkingLevel"/> 里），
    /// 这时既不能抛、也不能把档位打回默认——保留上一档最接近"玩家看到过的状态"。</para>
    /// <para><b>assistant 也参与赋值</b>：它记的是这次响应的物理模型（虚拟模型路由之后真正用上的那个）；
    /// 后面再出现 <c>model_change</c> 会覆盖它，所以"最后一条 <c>model_change</c> 优先"是并集的结果，不是特判。</para>
    /// </remarks>
    internal static void ScanState(
        IReadOnlyList<SessionEntry> path,
        ThinkingLevel fallback,
        out ThinkingLevel thinking,
        out ModelRef? model)
    {
        thinking = fallback;
        model = null;

        foreach (var entry in path)
        {
            switch (entry)
            {
                case ThinkingLevelChangeEntry change:
                    if (TryParseThinking(change.ThinkingLevel, out var parsed)) thinking = parsed;
                    break;

                case ModelChangeEntry change:
                    model = new ModelRef(change.Provider, change.ModelId);
                    break;

                // 属性模式顺带挡住 Message 为 null 的坏数据（模式不匹配，不抛）。
                case MessageEntry { Message: AssistantMessage assistant }:
                    model = new ModelRef(assistant.Provider, assistant.Model);
                    break;
            }
        }
    }

    /// <summary>一条 <c>message</c> 的产出：原样，除非它的 content 是坏的（null）。</summary>
    /// <param name="message">entry 里的整条消息。</param>
    /// <returns>要放进上下文的那一条；<c>null</c> = 这条 entry 不产出消息（<c>"message": null</c> 的手改文件）。</returns>
    /// <remarks>
    /// <para><b>"content 为 null 时补空"补的是空 blocks 而不是空串</b>：读侧 <c>MessageContentJsonConverter</c>
    /// 把 JSON <c>null</c> 读成空 <see cref="MessageContent.Blocks"/>，投影与读侧同口径——两边对"空"的理解
    /// 不一致，是那种要查一整晚的 bug。</para>
    /// <para><b>补空用 <c>with</c> 而不是重建</b>：其余字段（<c>Api</c> / <c>Usage</c> / <c>StopReason</c>……）
    /// 一个都不该动，逐字段重建迟早漏一个。</para>
    /// </remarks>
    private static Message? ProjectMessage(Message? message) => message switch
    {
        null => null,
        UserMessage user => user.Content is null ? user with { Content = EmptyContent } : user,
        SystemMessage system => system.Content is null ? system with { Content = EmptyContent } : system,
        AssistantMessage assistant => assistant.Content is null ? assistant with { Content = EmptyBlocks } : assistant,
        ToolResultMessage tool => tool.Content is null ? tool with { Content = EmptyBlocks } : tool,
        _ => message,
    };

    /// <summary>一条 <c>custom_message</c> 的产出（<c>20</c> §6.7：我们没有 custom role，直接给 <see cref="UserMessage"/>）。</summary>
    /// <param name="entry">custom_message 条目。</param>
    /// <remarks>
    /// <para><b>时间取 entry 的</b>：<c>custom_message</c> 自身没有消息时间，但它有自己的 <c>timestamp</c>
    /// （落盘时盖的章），拿它填 <see cref="Message.Timestamp"/> 最不影响排序。</para>
    /// <para><b><see cref="CustomMessageEntry.Content"/> 为 null 时给空 blocks</b>：<c>Content?.ToBlocks()</c> 会是
    /// <c>null</c>，而 <c>MessageContent.From((IReadOnlyList&lt;ContentBlock&gt;)null)</c> 会造出一条"内容为 null 的
    /// Blocks"——看着构造成功、到 provider 那一层才炸。</para>
    /// <para><b><see cref="CustomMessageEntry.Details"/> / <see cref="CustomMessageEntry.Display"/> 不进消息</b>：
    /// 它们留在 entry 上给 UI 投影读，模型看不到（§6.7 的关键后果）。</para>
    /// </remarks>
    private static UserMessage ProjectCustomMessage(CustomMessageEntry entry)
        => new UserMessage
        {
            Content = entry.Content is null ? EmptyContent : MessageContent.From(entry.Content.ToBlocks()),
            Timestamp = entry.TimestampUtcTicks,
        };

    /// <summary>记一条"本阶段不产出"的 kind（一种只记一条，见规则 ④）。</summary>
    private static void AddSkipped(List<EntryKind> skipped, EntryKind kind)
    {
        if (skipped.Contains(kind)) return;

        skipped.Add(kind);
    }

    /// <summary>档位解析：线上是字符串，大小写都能认（<c>xhigh</c> / <c>XHigh</c>）。</summary>
    /// <remarks><c>Enum.TryParse</c> 也接受数字串（<c>"3"</c> → <c>High</c>），而数字串只可能来自手改文件；
    /// 这种输入本来就无意义，接受它比在这里另写一套白名单便宜。</remarks>
    private static bool TryParseThinking(string? value, out ThinkingLevel level)
        => Enum.TryParse(value, ignoreCase: true, out level);
}

/// <summary>一次投影的结果：模型看得到的消息 + 状态旁路 + 本阶段刻意跳过的 kind（<c>20</c> §6.1 的形状）。</summary>
/// <param name="Messages">要发出去的整份消息（新数组，COW 快照，不是活列表）。</param>
/// <param name="ThinkingLevel">这次 run 该用的思考档位。</param>
/// <param name="Model">这次 run 该用的模型；<c>null</c> = 分支上没有模型线索（用 settings 的默认）。</param>
/// <param name="SkippedKinds">本阶段不产出消息的 kind（已去重、首次出现顺序），由调用方记诊断。</param>
/// <remarks>
/// <para><b>为什么 <see cref="Model"/> 可空</b>：新建会话、或分支上还没有 assistant / <c>model_change</c> 时，
/// "该用哪个模型"不是投影能回答的——那是 settings 的事（<c>19</c> A.4b）。给一个假默认会掩盖"用错了默认模型"。</para>
/// <para><b><see cref="SkippedKinds"/> 是本阶段的门面</b>：P5.6 / P5.8 把三种实现出来之后它会恒空，
/// 而"恒空"正是可以删掉它的时候——在那之前，它是"克制没做"的唯一证据。</para>
/// </remarks>
internal sealed record ProjectionResult(
    IReadOnlyList<Message> Messages,
    ThinkingLevel ThinkingLevel,
    ModelRef? Model,
    IReadOnlyList<EntryKind> SkippedKinds);
