using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Facts;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Host.Assembly;

// 20 §6 四步链的落点：②取路径 → ③裁压缩 → ④逐条转（+ 状态旁路）。
// P5.6 起 ③ 裁压缩落地：按 path 里最后一条 CompactionEntry 把上下文裁成
//   [headCompaction] + 保留区间 [FirstKeptEntryId, compaction)（跳过 MessageEntry{Message: SystemMessage}）
//   + compaction 之后的全部；状态旁路仍扫完整 path（见规则 ②）。
//
// 六条不能改错的规则：
//  ① 产出照 20 §6.4 的十一种表：compaction 只在裁切后索引 0 出消息（SystemMessage 快照 + 包裹摘要），
//     branch_summary 出 1 条包裹摘要；context_edit 参与编辑表（§6.5）——自己返回 [] 且不再进 SkippedKinds；
//     另六种（thinking_level_change / model_change / usage / label / session_info / custom）静默返回 []。
//     SkippedKinds 只剩理论上的未知 kind；跳过的要交给调用方记一条诊断，不能在这里静默吞掉（23 附六：诊断给作者看）。
//  ② 状态旁路必须扫**完整 path**（20 §6.6 / §6.8 第 3 条）：压缩会吃掉早期的 model_change，而"现在用什么模型"
//     要回溯到压缩之前。ScanState 的形参刻意叫 path——传进去的必须是完整 path，而不是裁过的 contextEntries。
//     **这是本节最容易写错的一处。**
//  ③ 纯函数：不读 IO、不碰 SessionFacts、不写诊断、不抛（除 path 为 null）。同一个 path 恒等的结果，
//     所以它可以被每次 run 前重算，也可以在测试里直接调。
//  ④ SkippedKinds 按"一种 kind 一条"去重（首次出现顺序）：诊断是给作者看的，一次跳过记一条就够，
//     逐条记会把诊断刷屏。P5.8 起十一种 entry 都有产出规则，它正常恒为空（只剩理论上的未知 kind）。
//  ⑤ content 为 null（手改文件）时补空、message 为 null 时不出消息、FirstKeptEntryId 找不到时保留区间为空且不抛：
//     投影是每次 run 的必经之路，一条坏数据不该炸掉整次 run（20 §6.4 的"防手改文件"）。
//  ⑥ Display / Details / Summarizable 不进消息（20 §6.7 / §6.9）：它们留在 entry 上给 UI 投影读；
//     Summarizable = false 只影响压缩喂什么，不影响它进上下文；ExcludeFromContext = true 的 custom_message
//     整个不进上下文（§4.6：只落盘、不进模型上下文）；null / false 正常投影。

/// <summary>投影器：把当前分支翻成"模型看得到的消息 + 状态旁路"（<c>20</c> §6.3 / §6.4 / §6.6）。</summary>
/// <remarks>
/// <para><b>纯函数，不是组件</b>：没有状态、没有构造、没有 <see cref="IDisposable"/>。它的输入是一份快照
/// （<c>Index.Path</c> 返回的是新列表），输出是一份新列表——主线程读 <c>SessionState.Messages</c> 时不会看到半成品。</para>
/// <para><b>为什么 <see cref="ProjectionResult"/> 带 <c>SkippedKinds</c> 而不是自己写诊断</b>：诊断的载体是
/// <see cref="SessionFacts"/>（它才持有诊断列表），而本类型刻意不认识它——一个只吃列表的函数才好测、才能原样复用。</para>
/// </remarks>
internal static class Projector
{
    /// <summary>压缩摘要的包裹前缀（照抄 pi.net <c>Messages.cs:182-196</c>；测试可断）。</summary>
    internal const string CompactionSummaryPrefix = "The conversation history before this point was compacted into the following summary:\n\n<summary>\n";

    /// <summary>压缩摘要的包裹后缀。</summary>
    internal const string CompactionSummarySuffix = "\n</summary>";

    /// <summary>分支摘要的包裹前缀（照抄 pi.net <c>Messages.cs:182-196</c>；测试可断）。</summary>
    internal const string BranchSummaryPrefix = "The following is a summary of a branch that this conversation came back from:\n\n<summary>\n";

    /// <summary>分支摘要的包裹后缀。</summary>
    internal const string BranchSummarySuffix = "</summary>";

    /// <summary>"没有内容"的那一条（补空用）：与读侧把 JSON <c>null</c> 读成空 blocks 同口径。</summary>
    private static readonly ContentBlock[] EmptyBlocks = Array.Empty<ContentBlock>();

    /// <summary>补空时用的 <see cref="MessageContent"/>（不可变，可以共用同一份）。</summary>
    private static readonly MessageContent EmptyContent = MessageContent.From(EmptyBlocks);

    /// <summary>把一条分支（root→leaf）翻成模型消息 + 状态（<c>20</c> §6.3 / §6.4）。</summary>
    /// <param name="path">当前分支，root→leaf（<see cref="Facts.EntryIndex.Path"/> 给，已跳过 <c>session_info</c>）。</param>
    /// <param name="fallbackThinking">分支上没有任何 <c>thinking_level_change</c> 时用的档位（settings 的默认值）。</param>
    /// <param name="isVirtualModel">可选谓词：这个 <see cref="ModelRef"/> 是不是已注册的虚拟模型（P5.9 spec §4.7）。
    /// <c>null</c>（默认）= 现行规则（不认识虚拟，与 P5.4–P5.8 逐字等价）；调用方用
    /// <c>r =&gt; VirtualModelRouter.IsRegisteredVirtual(models, r)</c> 构造。原样传给 <see cref="ScanState"/>。</param>
    /// <returns>消息快照 + 状态 + 仍刻意跳过的 kind（已去重）+ 是否带 compaction system 快照。</returns>
    /// <remarks>
    /// <para><b>先裁再转</b>（<c>20</c> §6.3）：找 <paramref name="path"/> 里<b>最后一条</b> <c>compaction</c>，
    /// 上下文裁成「它自己 + 从 <c>FirstKeptEntryId</c> 到它之前的保留区间（跳过 <c>MessageEntry</c> 里的
    /// <see cref="SystemMessage"/>）+ 它之后的全部」；没有 compaction 就是整条 <paramref name="path"/>。
    /// <c>FirstKeptEntryId</c> 找不到（手改文件）→ 保留区间为空，不抛。</para>
    /// <para><b>产出</b>：裁切后索引 0 的 compaction 出 <see cref="CompactionEntry.SystemMessage"/>（非 null 时原样）
    /// + 1 条包裹摘要的 <see cref="UserMessage"/>；保留区里的其它 compaction 出 <c>[]</c> 且不进
    /// <see cref="ProjectionResult.SkippedKinds"/>；<c>branch_summary</c> 出 1 条包裹摘要的 <see cref="UserMessage"/>；
    /// <c>context_edit</c> 自己出 <c>[]</c> 且不再进 <see cref="ProjectionResult.SkippedKinds"/>。</para>
    /// <para><b>编辑表（<c>20</c> §6.5 / spec §4.3）</b>：在<b>裁切后的</b> <c>contextEntries</c> 上先扫一遍
    /// <c>context_edit</c>，<c>TargetId</c> → 最新一条（后者覆盖前者）；逐条投影时先照常产出该 entry 的消息（0/1/2 条），
    /// 再套替换：<c>Replacement == null</c> → 整条省略（原 entry 仍在文件里）；<c>Replacement.Content</c> 非 null →
    /// 每条产出只换 content（role / 其余字段不动）。指向被裁掉 / 不存在 id 的编辑无效果、不抛；
    /// 替换体坏形状（非字符串 / 数组）视为空内容、不抛。</para>
    /// <para><b>顺序即语义</b>：消息按裁切后的顺序产出；thinking / model 是"最后一条生效"——assistant 记的物理模型
    /// 也会参与赋值，所以后面一条 <c>model_change</c> 能覆盖它（<c>23</c> 附一之四的折叠规则）。
    /// P5.9 起虚拟 <c>model_change</c>（<paramref name="isVirtualModel"/> 为真）保持为分支模型、其后 assistant 不覆盖
    /// （见 <see cref="ScanState"/>）。</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> 为 <c>null</c>（"没有分支"是空列表，不是 null）。</exception>
    internal static ProjectionResult Project(
        IReadOnlyList<SessionEntry> path,
        ThinkingLevel fallbackThinking,
        Func<ModelRef, bool>? isVirtualModel = null)
    {
        if (path is null) throw new ArgumentNullException(nameof(path));

        var lastCompactionIndex = FindLastCompactionIndex(path);
        var contextEntries = CropContextEntries(path, lastCompactionIndex, out var headCompaction);

        // 编辑表先扫（§4.3 / 20 §6.5）：只扫裁切后的 contextEntries——指向被裁掉 entry 的编辑自然无效果。
        var edits = BuildEdits(contextEntries);

        var messages = new List<Message>(contextEntries.Count);

        for (var i = 0; i < contextEntries.Count; i++)
        {
            var entry = contextEntries[i];
            var start = messages.Count;

            switch (entry)
            {
                case MessageEntry message:
                    // 一条原样（含 system）。只有"坏数据"那一支会新建一条补空的。
                    var projected = ProjectMessage(message.Message);
                    if (projected is not null) messages.Add(projected);
                    break;

                case CustomMessageEntry custom:
                    // ExcludeFromContext = true：只落盘、不进模型上下文（§4.6）；null / false 照常投影。
                    if (custom.ExcludeFromContext == true) break;
                    messages.Add(ProjectCustomMessage(custom));
                    break;

                case CompactionEntry compaction when i == 0:
                    // 裁切后索引 0 的 compaction（headCompaction）：快照（非 null 时原样）+ 包裹摘要。
                    if (compaction.SystemMessage is not null) messages.Add(compaction.SystemMessage);
                    messages.Add(ProjectSummaryMessage(CompactionSummaryPrefix, compaction.Summary, CompactionSummarySuffix, compaction.TimestampUtcTicks));
                    break;

                case CompactionEntry _:
                    // 保留区里的旧 compaction：[]，**不进 SkippedKinds**（它不是"克制没做"）。
                    break;

                case BranchSummaryEntry branchSummary:
                    messages.Add(ProjectSummaryMessage(BranchSummaryPrefix, branchSummary.Summary, BranchSummarySuffix, branchSummary.TimestampUtcTicks));
                    break;

                case ContextEditEntry _:
                    // 编辑表已在上面扫过；自己出 []，**不进 SkippedKinds**（§4.3 / 20 §6.5）。
                    break;

                default:
                    // thinking_level_change / model_change / usage / label / session_info / custom → []
                    // 前两种的状态在 ScanState 里取；后四种本阶段没有任何消费方。
                    break;
            }

            // 套编辑（§4.3）：该 entry 照常产出的消息（0/1/2 条）在 [start, messages.Count) 里。
            //  null → 整条省略；有值 → 每条只换 content（role / 其余字段不动）。
            //  Id 为 null（手改文件）不查表——Dictionary 不收 null 键，投影不抛（规则 ③）。
            var entryId = entry.Id;
            if (entryId is null || !edits.TryGetValue(entryId, out var edit)) continue;

            if (edit.Replacement is null)
            {
                messages.RemoveRange(start, messages.Count - start);
            }
            else
            {
                var replacement = ReplacementContent(edit.Replacement.Content);
                for (var j = start; j < messages.Count; j++)
                    messages[j] = WithContent(messages[j], replacement);
            }
        }

        // 状态旁路单独一遍，输入永远是完整 path（规则 ②）：与上面的"逐条转"分开写，
        // 是为了让裁切 contextEntries 时不可能顺手把它一起裁掉。
        ScanState(path, fallbackThinking, out var thinkingLevel, out var model, isVirtualModel);

        return new ProjectionResult(
            messages.ToArray(),
            thinkingLevel,
            model,
            Array.Empty<EntryKind>(),
            headCompaction is not null && headCompaction.SystemMessage is not null);
    }

    /// <summary>在裁切后的 <c>contextEntries</c> 上先扫一遍建编辑表（§4.3 / <c>20</c> §6.5）：<c>edits[TargetId] = ContextEditEntry</c>，后者覆盖前者。</summary>
    /// <param name="contextEntries">裁切后的上下文条目（不是完整 path）。</param>
    /// <remarks>
    /// <para><b>只在裁切后的条目上扫</b>：<c>TargetId</c> 指向被压缩裁掉的 entry 时无效果、不报错（它已不在上下文里）。</para>
    /// <para><b>指向不存在 id 的编辑无害</b>：表里有、循环里没有 entry 会查它，自然无效果。</para>
    /// <para><b>TargetId 为 null（手改文件）跳过</b>：<see cref="Dictionary{TKey, TValue}"/> 不收 null 键，投影不抛（规则 ③）。</para>
    /// </remarks>
    private static Dictionary<string, ContextEditEntry> BuildEdits(IReadOnlyList<SessionEntry> contextEntries)
    {
        var edits = new Dictionary<string, ContextEditEntry>(StringComparer.Ordinal);
        for (var i = 0; i < contextEntries.Count; i++)
        {
            if (contextEntries[i] is not ContextEditEntry edit) continue;
            if (edit.TargetId is null) continue;

            edits[edit.TargetId] = edit;
        }

        return edits;
    }

    /// <summary>把 <see cref="ContextEditReplacement.Content"/> 解析成 <see cref="MessageContent"/>（§4.3 / <c>20</c> §6.5）。</summary>
    /// <param name="node">替换体的 <c>content</c>：JSON 字符串（→ 单文本块）或 <see cref="ContentBlock"/> 数组。</param>
    /// <returns>解析出的内容；<c>null</c> / 坏形状 / 反序列化失败 → 空 blocks（与"content 为 null 补空"同口径，不抛）。</returns>
    /// <remarks>
    /// <para><b>复用 <see cref="MessageContentJsonConverter"/> 那一套线格式</b>：不写第二套解析规则。</para>
    /// <para><b>坏形状不抛</b>：数字 / 对象等既不是字符串也不是数组的节点由转换器抛 <see cref="JsonException"/>；
    /// 投影是每次 run 的必经之路，一条手改坏数据不该炸掉整次 run（规则 ③ / ⑤）。</para>
    /// </remarks>
    private static MessageContent ReplacementContent(JsonNode? node)
    {
        if (node is null) return EmptyContent;

        try
        {
            return node.Deserialize<MessageContent>(EntrySerializer.Json) ?? EmptyContent;
        }
        catch (JsonException)
        {
            return EmptyContent;
        }
        catch (NotSupportedException)
        {
            return EmptyContent;
        }
    }

    /// <summary>只换消息的 content（§4.3 / <c>20</c> §6.5）：role 与其余字段（Timestamp / Usage / StopReason……）原样保留。</summary>
    /// <param name="message">该 entry 正常产出的消息。</param>
    /// <param name="content">替换后的内容。</param>
    /// <remarks>
    /// <para><b><see cref="AssistantMessage"/> / <see cref="ToolResultMessage"/> 的 <c>Content</c> 是
    /// <see cref="IReadOnlyList{T}"/>（<see cref="ContentBlock"/>）</b>，不是 <see cref="MessageContent"/>：
    /// 用 <see cref="MessageContent.ToBlocks"/> 转；<see cref="UserMessage"/> / <see cref="SystemMessage"/> 直接换上。</para>
    /// <para><b>用 <c>with</c> 而不是重建</b>：与 <see cref="ProjectMessage"/> 同一个理由——其余字段一个都不该动。</para>
    /// </remarks>
    private static Message WithContent(Message message, MessageContent content) => message switch
    {
        UserMessage user => user with { Content = content },
        SystemMessage system => system with { Content = content },
        AssistantMessage assistant => assistant with { Content = content.ToBlocks() },
        ToolResultMessage tool => tool with { Content = content.ToBlocks() },
        _ => message,
    };

    /// <summary>找 <paramref name="path"/> 里最后一条 <see cref="CompactionEntry"/> 的索引；没有 → -1。</summary>
    private static int FindLastCompactionIndex(IReadOnlyList<SessionEntry> path)
    {
        for (var i = path.Count - 1; i >= 0; i--)
        {
            if (path[i] is CompactionEntry) return i;
        }

        return -1;
    }

    /// <summary>按最后一条 compaction 裁出 <c>contextEntries</c>（<c>20</c> §6.3 / spec §4.7）。</summary>
    /// <param name="path">完整分支（root→leaf）。</param>
    /// <param name="lastCompactionIndex">最后一条 compaction 的索引；-1 = 没有。</param>
    /// <param name="headCompaction">裁切后的头部 compaction（索引 0）；没有 compaction → <c>null</c>。</param>
    /// <remarks>
    /// <para><b>没有 compaction</b> → 原样返回 <paramref name="path"/>（不复制）。</para>
    /// <para><b>有 compaction</b> → <c>[headCompaction]</c> + 保留区间 + 之后区间。保留区间从
    /// <c>FirstKeptEntryId</c> 在 <c>path[0..lastCompactionIndex)</c> 里按 <c>Id</c> 找到的那一条起，到 compaction 之前；
    /// 里面的 <c>MessageEntry{ Message: SystemMessage }</c> 跳过（system 归 compaction 的快照管）。
    /// 找不到 id / 空串（手改文件）→ 保留区间为空，不抛。</para>
    /// <para><b>之后区间</b> <c>(lastCompactionIndex, path.Count)</c> 全部保留。</para>
    /// </remarks>
    private static IReadOnlyList<SessionEntry> CropContextEntries(
        IReadOnlyList<SessionEntry> path,
        int lastCompactionIndex,
        out CompactionEntry? headCompaction)
    {
        if (lastCompactionIndex < 0)
        {
            headCompaction = null;
            return path;
        }

        headCompaction = (CompactionEntry)path[lastCompactionIndex];
        var contextEntries = new List<SessionEntry>(path.Count - lastCompactionIndex + 1) { headCompaction };

        var firstKeptId = headCompaction.FirstKeptEntryId;
        var firstKeptIndex = -1;
        if (!string.IsNullOrEmpty(firstKeptId))
        {
            for (var i = 0; i < lastCompactionIndex; i++)
            {
                if (path[i].Id != firstKeptId) continue;

                firstKeptIndex = i;
                break;
            }
        }

        if (firstKeptIndex >= 0)
        {
            for (var i = firstKeptIndex; i < lastCompactionIndex; i++)
            {
                if (path[i] is MessageEntry { Message: SystemMessage }) continue;

                contextEntries.Add(path[i]);
            }
        }

        for (var i = lastCompactionIndex + 1; i < path.Count; i++)
            contextEntries.Add(path[i]);

        return contextEntries;
    }

    /// <summary>把摘要正文包成一条 <see cref="UserMessage"/>（时间取 entry 的）。</summary>
    /// <param name="prefix">包裹前缀（压缩 / 分支各一套）。</param>
    /// <param name="summary">摘要正文。</param>
    /// <param name="suffix">包裹后缀。</param>
    /// <param name="timestamp">entry 的时间戳（Unix 毫秒）。</param>
    private static UserMessage ProjectSummaryMessage(string prefix, string summary, string suffix, long timestamp)
        => new UserMessage
        {
            Content = MessageContent.From(prefix + summary + suffix),
            Timestamp = timestamp,
        };

    /// <summary>状态旁路（<c>20</c> §6.6）：<paramref name="path"/> 必须是<b>完整</b>分支，不是裁过的 <c>contextEntries</c>。</summary>
    /// <param name="path">完整分支（root→leaf）。</param>
    /// <param name="fallback">没有任何 <c>thinking_level_change</c> 时的档位。</param>
    /// <param name="thinking">最后一条可解析的 <c>thinking_level_change</c>，否则 <paramref name="fallback"/>。</param>
    /// <param name="model">最后一条 <c>model_change</c>，或最后一条 assistant 的物理模型；都没有 → <c>null</c>。</param>
    /// <param name="isVirtualModel">可选谓词：这个 <see cref="ModelRef"/> 是不是已注册的虚拟模型（P5.9 spec §4.7）。
    /// <c>null</c>（默认）= 现行规则（不认识虚拟，与旧行为逐字等价）。</param>
    /// <remarks>
    /// <para><b>为什么必须用完整 path</b>：压缩会吃掉早期的 <c>model_change</c>，而"现在用什么模型"要回溯到压缩之前
    /// （<c>20</c> §6.6 的原话，也是 §6.8 的第 3 条"不能写错的点"）。从裁过的数组上扫，压缩后的会话就会"忘了"自己的模型。</para>
    /// <para><b>档位解析失败保留上一档</b>：线上是字符串（落盘格式冻结），手改出来的 <c>"off"</c> 不是
    /// <see cref="ThinkingLevel"/> 的成员（<c>Off</c> 只在 <see cref="ModelThinkingLevel"/> 里），
    /// 这时既不能抛、也不能把档位打回默认——保留上一档最接近"玩家看到过的状态"。</para>
    /// <para><b>assistant 也参与赋值</b>：它记的是这次响应的物理模型（虚拟模型路由之后真正用上的那个）；
    /// 后面再出现 <c>model_change</c> 会覆盖它，所以"最后一条 <c>model_change</c> 优先"是并集的结果，不是特判。</para>
    /// <para><b>P5.9 虚拟折叠谓词</b>：<c>model_change</c> 处记下 <c>modelIsVirtual = isVirtualModel?.Invoke(...) == true</c>；
    /// assistant 处只在 <c>!modelIsVirtual</c> 时赋值（虚拟选择不被其后 assistant 的物理模型覆盖）；
    /// 新的 <c>model_change</c>（物理或虚拟）一律覆盖并重算 <c>modelIsVirtual</c>（物理 <c>model_change</c> 重新开启覆盖）。
    /// 默认 <c>null</c> → <c>modelIsVirtual</c> 恒 <c>false</c>，与现行行为逐字等价。</para>
    /// </remarks>
    internal static void ScanState(
        IReadOnlyList<SessionEntry> path,
        ThinkingLevel fallback,
        out ThinkingLevel thinking,
        out ModelRef? model,
        Func<ModelRef, bool>? isVirtualModel = null)
    {
        thinking = fallback;
        model = null;
        var modelIsVirtual = false;

        foreach (var entry in path)
        {
            switch (entry)
            {
                case ThinkingLevelChangeEntry change:
                    if (TryParseThinking(change.ThinkingLevel, out var parsed)) thinking = parsed;
                    break;

                case ModelChangeEntry change:
                    model = new ModelRef(change.Provider, change.ModelId);
                    modelIsVirtual = isVirtualModel?.Invoke(model.Value) == true;
                    break;

                // 属性模式顺带挡住 Message 为 null 的坏数据（模式不匹配，不抛）。
                case MessageEntry { Message: AssistantMessage assistant }:
                    if (!modelIsVirtual) model = new ModelRef(assistant.Provider, assistant.Model);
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

    /// <summary>档位解析：线上是字符串，大小写都能认（<c>xhigh</c> / <c>XHigh</c>）。</summary>
    /// <remarks><c>Enum.TryParse</c> 也接受数字串（<c>"3"</c> → <c>High</c>），而数字串只可能来自手改文件；
    /// 这种输入本来就无意义，接受它比在这里另写一套白名单便宜。</remarks>
    private static bool TryParseThinking(string? value, out ThinkingLevel level)
        => Enum.TryParse(value, ignoreCase: true, out level);
}

/// <summary>一次投影的结果：模型看得到的消息 + 状态旁路 + 仍刻意跳过的 kind + compaction system 快照标志（<c>20</c> §6.1 的形状）。</summary>
/// <param name="Messages">要发出去的整份消息（新数组，COW 快照，不是活列表）。</param>
/// <param name="ThinkingLevel">这次 run 该用的思考档位。</param>
/// <param name="Model">这次 run 该用的模型；<c>null</c> = 分支上没有模型线索（用 settings 的默认）。</param>
/// <param name="SkippedKinds">仍刻意不产出消息的 kind（已去重、首次出现顺序），由调用方记诊断；P5.8 起正常路径下恒为空（只剩理论上的未知 kind）。</param>
/// <param name="HasCompactionSystemSnapshot">裁切后索引 0 的 compaction 带非 null <see cref="CompactionEntry.SystemMessage"/> → <c>true</c>：
/// <see cref="Messages"/> 里已有那份快照，调用方据此决定不再 prepend 新 system。</param>
/// <remarks>
/// <para><b>为什么 <see cref="Model"/> 可空</b>：新建会话、或分支上还没有 assistant / <c>model_change</c> 时，
/// "该用哪个模型"不是投影能回答的——那是 settings 的事（<c>19</c> A.4b）。给一个假默认会掩盖"用错了默认模型"。</para>
/// <para><b><see cref="SkippedKinds"/> 只剩理论上的未知 kind</b>：P5.6 已实现 compaction / branch_summary 的产出，
/// P5.8 起 <c>context_edit</c> 参与编辑表（§6.5），正常路径下恒为空。它判的是 kind 本身，不是"首条消息是不是
/// <see cref="SystemMessage"/>"——Core 的工具声明 <c>SystemMessage</c> 也在投影里且可能是首条。</para>
/// </remarks>
internal sealed record ProjectionResult(
    IReadOnlyList<Message> Messages,
    ThinkingLevel ThinkingLevel,
    ModelRef? Model,
    IReadOnlyList<EntryKind> SkippedKinds,
    bool HasCompactionSystemSnapshot);
