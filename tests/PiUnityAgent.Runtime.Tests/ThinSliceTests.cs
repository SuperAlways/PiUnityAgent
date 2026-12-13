using PiUnityAgent.Ai.Providers;
using PiUnityAgent.Runtime;

namespace PiUnityAgent.Runtime.Tests;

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
        Assert.Equal("user", history[0].Role);
        Assert.Equal("药老，在吗？", history[0].Text);
        Assert.Equal("assistant", history[1].Role);
        Assert.Equal("你好，我是药老。", history[1].Text);
    }

    [Fact]
    public async Task Reopening_restores_history_and_continues()
    {
        var faux = MakeProvider("第一句回复。", "第二句回复。");

        // 第一轮
        using (var s1 = AgentSession.Open(Path1, faux.Provider, faux.GetModel(), "你是药老。"))
        {
            await s1.RunAsync(new UserInputTrigger("第一句"));
        }

        // 重开：从 JSONL 恢复
        using (var s2 = AgentSession.Open(Path1, faux.Provider, faux.GetModel(), "你是药老。"))
        {
            var restored = s2.GetHistory();
            Assert.Equal(2, restored.Count);

            // Core 的 messages = 1 条 system + 2 条历史
            Assert.Equal(3, s2.Messages.Count);

            await s2.RunAsync(new UserInputTrigger("第二句"));

            var after = s2.GetHistory();
            Assert.Equal(4, after.Count);
            Assert.Equal("第二句", after[2].Text);
            Assert.Equal("第二句回复。", after[3].Text);
        }
    }

    [Fact]
    public void Malformed_last_line_is_skipped()
    {
        // 先写一条合法的，再手工追加半行（模拟崩溃）
        var store = new SessionStore(Path1);
        store.Append(SessionEntry.Header());
        store.Append(SessionEntry.Message("user", "第一句"));
        File.AppendAllText(Path1, "{\"id\":\"e_half\",\"kind\":\"mess");   // 半行

        var loaded = store.LoadAll();
        Assert.Equal(2, loaded.Count);      // 半行被跳过
    }

    [Fact]
    public async Task Projection_keeps_timestamp()
    {
        var faux = MakeProvider("回复。");
        var before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        using var session = AgentSession.Open(Path1, faux.Provider, faux.GetModel());
        await session.RunAsync(new UserInputTrigger("问"));

        var userMsg = session.Messages.First(m => m.Role == "user");
        Assert.True(userMsg.Timestamp >= before);
    }
}
