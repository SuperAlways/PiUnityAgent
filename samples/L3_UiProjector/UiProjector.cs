using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Samples.L3_UiProjector
{
    /// <summary>UI 要渲染的一条对话项（示例自己的形状，框架不认识它）。</summary>
    /// <param name="Id">稳定标识（已定稿消息按消息序号；流式半成品恒为 <c>"streaming"</c>）。</param>
    /// <param name="Role">展示角色：<c>user</c> / <c>assistant</c> / <c>tool</c> / <c>streaming</c>。</param>
    /// <param name="Text">该消息的文本（只拼 <see cref="TextContent"/>）。</param>
    /// <param name="IsStreaming">是否为尚未定稿的流式半成品（UI 可据此加光标/禁用操作）。</param>
    public sealed record ChatItem(string Id, string Role, string Text, bool IsStreaming);

    /// <summary>
    /// L3 示例（starter，不是框架出口）：把会话读面的 <c>Messages</c> 投影成 <see cref="ChatItem"/> 列表；
    /// 会话处于 <see cref="AgentPhase.Streaming"/> 时再用 <c>GetCurrentPartialAsync</c> 合并一条 <c>Id = "streaming"</c> 的项。
    /// </summary>
    /// <remarks>
    /// <para>复制 <c>samples/L3_UiProjector/</c> 整个目录进你的工程；UI 每帧调 <see cref="ProjectAsync"/>，
    /// 用返回列表重绘即可。<b>框架不提供 <c>UiDelta</c> 出口</b>（D-289）——流式 UI 就是本示例的合并方式。</para>
    /// <para>每次调用最多取一次 partial（<see cref="IAgentSessionRead.GetCurrentPartialAsync"/>）；无静态状态。</para>
    /// </remarks>
    public sealed class UiProjector
    {
        private readonly IAgentSessionRead _session;

        /// <summary>以只读会话面构造。</summary>
        /// <exception cref="ArgumentNullException"><paramref name="session"/> 为 <c>null</c>。</exception>
        public UiProjector(IAgentSessionRead session)
        {
            _session = session ?? throw new ArgumentNullException(nameof(session));
        }

        /// <summary>把当前 <c>Messages</c>（以及 Streaming 时的 partial）投影成 UI 项列表。</summary>
        public async Task<IReadOnlyList<ChatItem>> ProjectAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            var messages = _session.Messages;
            var items = new List<ChatItem>(messages.Count + 1);
            for (var i = 0; i < messages.Count; i++)
            {
                var message = messages[i];
                switch (message)
                {
                    case UserMessage user:
                        items.Add(new ChatItem("msg-" + i, "user", TextOfBlocks(user.Content.ToBlocks()), false));
                        break;
                    case AssistantMessage assistant:
                        items.Add(new ChatItem("msg-" + i, "assistant", TextOfBlocks(assistant.Content), false));
                        break;
                    case ToolResultMessage toolResult:
                        items.Add(new ChatItem("msg-" + i, "tool", TextOfBlocks(toolResult.Content), false));
                        break;
                    case SystemMessage _:
                        // 系统提示不进对话气泡（它不在 Messages 里时自然也不会走到这里）。
                        break;
                }
            }

            if (_session.Status.Phase == AgentPhase.Streaming)
            {
                var partial = await _session.GetCurrentPartialAsync(ct);
                if (partial is not null)
                {
                    items.Add(new ChatItem("streaming", "streaming", TextOfMessage(partial), true));
                }
            }

            return items;
        }

        private static string TextOfMessage(Message? message)
        {
            switch (message)
            {
                case UserMessage user:
                    return TextOfBlocks(user.Content.ToBlocks());
                case AssistantMessage assistant:
                    return TextOfBlocks(assistant.Content);
                case ToolResultMessage toolResult:
                    return TextOfBlocks(toolResult.Content);
                case SystemMessage system:
                    return TextOfBlocks(system.Content.ToBlocks());
                default:
                    return string.Empty;
            }
        }

        private static string TextOfBlocks(IReadOnlyList<ContentBlock> blocks)
        {
            var builder = new StringBuilder();
            for (var i = 0; i < blocks.Count; i++)
            {
                if (blocks[i] is TextContent text) builder.Append(text.Text);
            }
            return builder.ToString();
        }
    }
}
