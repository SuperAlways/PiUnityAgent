using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Providers;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Agent;
using PiUnityAgent.Runtime.Probe.Entries;

namespace PiUnityAgent.Runtime.Probe;

/// <summary>
/// 薄切片的最小会话：<c>RunAsync → 模型 → 写 entry → 读回来</c>。
/// <para>
/// **它只验证一件事**：`entry 是权威、messages 是投影` 这个循环在代码上是否闭合。
/// </para>
/// <para>
/// **不做**：工具 / 压缩 / 分支 / 重试 / 扩展注册 / UI / 流式（见 `PROGRESS` §4.8）。
/// </para>
/// </summary>
public sealed class AgentSession : IDisposable
{
    private readonly SessionStore _store;
    private readonly Core.Agent.Agent _agent;
    private readonly List<FileEntry> _entries;
    private readonly HashSet<string> _ids = new(StringComparer.Ordinal);

    private AgentSession(SessionStore store, List<FileEntry> entries, Core.Agent.Agent agent, HashSet<string> ids)
    {
        _store = store;
        _entries = entries;
        _agent = agent;
        _ids = ids;
    }

    /// <summary>打开（或新建）一个会话：从 entries 投影出 messages，喂给 Core。</summary>
    public static AgentSession Open(
        string path,
        IProvider provider,
        Model model,
        string? systemPrompt = null)
    {
        var store = new SessionStore(path);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var entries = store.LoadAll().ToList();
        foreach (var e in entries) if (e is SessionEntry se) ids.Add(se.Id);
        var messages = Projection.ToMessages(entries);

        var agent = new Core.Agent.Agent(new AgentOptions
        {
            StreamFn = provider.Stream,
            InitialState = new AgentInitialState
            {
                Model = model,
                SystemPrompt = systemPrompt,
                Messages = messages,
            },
        });

        return new AgentSession(store, entries, agent, ids);
    }

    /// <summary>Core 持有的 messages（含 system）——注意它比 entries 多一条 system。</summary>
    public IReadOnlyList<Message> Messages => _agent.State.Messages;

    public IReadOnlyList<FileEntry> GetHistory(int max = 50)
        => _entries.Count <= max
            ? _entries.ToList()
            : _entries.Skip(_entries.Count - max).ToList();

    public async Task<RunResult> RunAsync(IAgentTrigger trigger, CancellationToken ct = default)
    {
        // ① 先写 user entry（事实先行）
        var userEntry = NewMessageEntry(new UserMessage
        {
            Content = MessageContent.From(trigger.Text),
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        });
        _store.Append(userEntry);
        _entries.Add(userEntry);

        // ② 交给 Core
        try
        {
            await _agent.Prompt(trigger.Text).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return RunResult.Failure(ex.Message);
        }

        // ③ 从 state 拿最后一条 assistant，写 entry
        Message? lastAssistant = null;
        foreach (var m in _agent.State.Messages)
            if (m is AssistantMessage) lastAssistant = m;

        if (lastAssistant is not null)
        {
            var entry = NewMessageEntry(lastAssistant);
            _store.Append(entry);
            _entries.Add(entry);
        }

        var text = Projection.ExtractAssistantText(lastAssistant);

        return new RunResult
        {
            FinalText = text ?? string.Empty,
            Error = _agent.State.ErrorMessage,
        };
    }

    private MessageEntry NewMessageEntry(Message message) => new()
    {
        Id = SessionStore.NewId(_ids),
        ParentId = _entries.Count == 0 ? null : (_entries[^1] as SessionEntry)?.Id,
        TimestampUtcTicks = message.Timestamp,
        Message = message,
    };

    public void Dispose()
    {
        // 薄切片：Core.Agent 没有 Dispose；正式版要按 `23` 附二 的五步关
    }
}
