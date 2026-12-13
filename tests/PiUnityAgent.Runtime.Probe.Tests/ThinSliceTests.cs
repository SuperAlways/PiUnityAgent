using PiUnityAgent.Ai.Providers;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Probe;
using PiUnityAgent.Runtime.Probe.Entries;

namespace PiUnityAgent.Runtime.Probe.Tests;

/// <summary>
/// 薄切片的验收：`RunAsync → 模型 → 写 entry → 重开 → 读回来` 是否闭合。
/// </summary>
public sealed class ThinSliceTests : IDisposable
{
    private readonly string _dir;

    public ThinSliceTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "pua-thin-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* 测试清理 */ }
    }

    private string Path1 => Path.Combine(_dir, "chat.jsonl");

    private static FauxProvider MakeProvider(params string[] replies)
    {
        var faux = new FauxProvider();
        faux.SetResponses(replies.Select(r =>
            (FauxResponseStep)new FauxResponseStep.Response(Faux.AssistantMessage(Faux.Text(r)))
        ).ToArray());
        return faux;
    }

    /// <summary>从一条 entry 里取纯文本（message 才有）。</summary>
    private static string? TextOf(FileEntry entry)
    {
        if (entry is not MessageEntry m) return null;
        var blocks = m.Message switch
        {
            UserMessage u => u.Content.ToBlocks(),
            AssistantMessage a => a.Content,
            _ => Array.Empty<ContentBlock>(),
        };
        return string.Concat(blocks.OfType<TextContent>().Select(t => t.Text));
    }

    [Fact]
    public async Task First_run_writes_two_entries()
    {
        var faux = MakeProvider("你好，我是药老。");
        using var session = AgentSession.Open(Path1, faux.Provider, faux.GetModel(), "你是药老。");

        var result = await session.RunAsync(new UserInputTrigger("药老，在吗？"));

        Assert.True(result.Succeeded);
        Assert.Equal("你好，我是药老。", result.FinalText);

        var history = session.GetHistory();
        Assert.Equal(2, history.Count);

        var user = Assert.IsType<MessageEntry>(history[0]);
        Assert.Equal("user", user.Message.Role);
        Assert.Equal("药老，在吗？", TextOf(user));

        var assistant = Assert.IsType<MessageEntry>(history[1]);
        Assert.Equal("assistant", assistant.Message.Role);
        Assert.Equal("你好，我是药老。", TextOf(assistant));
    }

    [Fact]
    public async Task Reopening_restores_history_and_continues()
    {
        var faux = MakeProvider("第一句回复。", "第二句回复。");

        using (var s1 = AgentSession.Open(Path1, faux.Provider, faux.GetModel(), "你是药老。"))
        {
            await s1.RunAsync(new UserInputTrigger("第一句"));
        }

        using (var s2 = AgentSession.Open(Path1, faux.Provider, faux.GetModel(), "你是药老。"))
        {
            Assert.Equal(2, s2.GetHistory().Count);

            // Core 的 messages = 1 条 system + 2 条历史
            Assert.Equal(3, s2.Messages.Count);

            await s2.RunAsync(new UserInputTrigger("第二句"));

            var after = s2.GetHistory();
            Assert.Equal(4, after.Count);
            Assert.Equal("第二句", TextOf(after[2]));
            Assert.Equal("第二句回复。", TextOf(after[3]));
        }
    }

    [Fact]
    public void Entries_form_a_parent_chain()
    {
        var store = new SessionStore(Path1);
        var ids = new HashSet<string>(StringComparer.Ordinal);

        var first = new MessageEntry
        {
            Id = SessionStore.NewId(ids),
            ParentId = null,                       // 根
            TimestampUtcTicks = 1,
            Message = new UserMessage { Content = MessageContent.From("a"), Timestamp = 1 },
        };
        var second = new MessageEntry
        {
            Id = SessionStore.NewId(ids),
            ParentId = first.Id,                   // 指向第一条
            TimestampUtcTicks = 2,
            Message = new UserMessage { Content = MessageContent.From("b"), Timestamp = 2 },
        };

        store.Append(first);
        store.Append(second);

        var loaded = store.LoadAll();
        Assert.Equal(2, loaded.Count);
        Assert.Null(((SessionEntry)loaded[0]).ParentId);
        Assert.Equal(first.Id, ((SessionEntry)loaded[1]).ParentId);
    }

    [Fact]
    public void Polymorphic_round_trip_keeps_the_discriminator()
    {
        var store = new SessionStore(Path1);
        var ids = new HashSet<string>(StringComparer.Ordinal);

        store.Append(new SessionHeader { Id = "hdr" });
        store.Append(new LabelEntry
        {
            Id = SessionStore.NewId(ids),
            ParentId = null,
            TimestampUtcTicks = 1,
            TargetId = "x",
            Label = "第三章",
        });

        // 落盘必须有 type 判别符
        var lines = File.ReadAllLines(Path1);
        Assert.Contains("\"type\":\"session\"", lines[0]);
        Assert.Contains("\"type\":\"label\"", lines[1]);

        var loaded = store.LoadAll();
        Assert.IsType<SessionHeader>(loaded[0]);
        Assert.IsType<LabelEntry>(loaded[1]);
        Assert.Equal("第三章", ((LabelEntry)loaded[1]).Label);
    }

    [Fact]
    public void Malformed_last_line_is_skipped()
    {
        var store = new SessionStore(Path1);
        store.Append(new SessionHeader { Id = "hdr" });
        store.Append(new LabelEntry
        {
            Id = "e1",
            ParentId = null,
            TimestampUtcTicks = 1,
            TargetId = "x",
            Label = "ok",
        });
        File.AppendAllText(Path1, "{\"type\":\"label\",\"id\":\"e_half\"");   // 崩溃留下的半行

        var loaded = store.LoadAll();
        Assert.Equal(2, loaded.Count);      // 半行被跳过
    }
}
