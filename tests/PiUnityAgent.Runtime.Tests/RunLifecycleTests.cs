using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Providers;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Host;
using PiUnityAgent.Runtime.Host.Assembly;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Tests;

/// <summary><c>AgentLoop.RunAsync</c> 的主通路：投影 → <c>Core.AgentLoop.RunAsync</c> → <c>RunResult</c>（spec §4.2 / §4.6.1）。</summary>
/// <remarks>
/// <para><b>只钉本 task 交的那一段</b>：事件映射（7 种 + Phase 迁移）、abort / waitidle、队列消费与
/// <c>PendingAtEnd</c> 分别是后续 task 的事——所以这里一条事件断言都没有，<c>PendingAtEnd</c> 只断言"恒空"。</para>
/// <para><b>模型的来路是 <see cref="FauxModelPort"/></b>（包 <c>Ai.Providers.FauxProvider</c>）：P5.4 没有生产
/// <c>IModelPort</c> 实现，测试里它是唯一的模型来源。</para>
/// <para><b>断言看两个面</b>：<see cref="AgentLoop.State"/>（<c>Messages</c> / <c>Status</c>）与
/// <see cref="SessionFacts"/>（entry 落没落、<c>parentId</c> 链对不对）。store 传 <c>null</c> 时 entry 只进索引——
/// 那正是"写 entry"这一动作的可观测面，与有没有文件无关。</para>
/// </remarks>
public sealed class RunLifecycleTests
{
    [Fact]
    public async Task Run_completes_and_returns_final_text()
    {
        var (loop, port, _, _) = TestLoop.Create();
        port.Faux.SetResponses(Reply("faux reply"));

        var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal("faux reply", result.FinalText);
        Assert.Empty(result.PendingAtEnd);                       // 队列消费归 P5.4 的后续部分，本 task 恒空
        Assert.True(result.Usage.TotalTokens > 0);               // faux 会估一份用量：全 0 说明没接上
    }

    /// <summary>没有 <c>IModelPort</c> 时 <c>RunAsync</c> 在 ④ 抛：<b>不许编一个默认模型让它看起来能跑</b>（spec §7.5）。</summary>
    [Fact]
    public async Task Run_without_a_model_port_throws_InvalidOperationException()
    {
        var facts = SessionFacts.Create(null, "w", "k", null);
        var loop = new AgentLoop(
            facts,
            new ContextAssembler(facts, null),
            new ToolRegistry(Array.Empty<ITool>(), Array.Empty<ITool>()),
            Array.Empty<IToolGuard>(),
            new AgentSessionOptions("k", "sys", Array.Empty<ITool>()),
            new TestHost(),
            new EventDispatcher("k"),
            models: null);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => loop.RunAsync(new UserTrigger("hi"), CancellationToken.None));
    }

    /// <summary>④ 抛了也必须把门放掉，否则<b>下一次 run 永远等不到</b>（单 runner 锁泄漏）。</summary>
    /// <remarks>门漏了这条用例会挂住，所以第二次 run 套了 5 秒上限：让"挂住"变成一条失败，而不是把 CI 拖死。</remarks>
    [Fact]
    public async Task Run_releases_the_gate_when_the_model_cannot_be_resolved()
    {
        var (loop, port, _, _) = TestLoop.Create();
        port.ResolveReturnsNull = true;

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => loop.RunAsync(new UserTrigger("hi"), CancellationToken.None));

        port.ResolveReturnsNull = false;
        port.Faux.SetResponses(Reply("after the throw"));

        var second = loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        var finished = await Task.WhenAny(second, Task.Delay(TimeSpan.FromSeconds(5)));

        Assert.Same(second, finished);
        Assert.Equal(RunStatus.Completed, (await second).Status);
    }

    [Fact]
    public async Task Run_appends_one_message_entry_per_message()
    {
        var (loop, port, _, facts) = TestLoop.Create();
        port.Faux.SetResponses(Reply("faux reply"));

        await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);

        var entries = MessageEntries(facts);

        Assert.Equal(2, entries.Length);
        Assert.Equal("user", entries[0].Message.Role);
        Assert.Equal("assistant", entries[1].Message.Role);
        Assert.False(string.IsNullOrEmpty(entries[0].Id));          // 落盘前盖过章（事件要引用它，P5.4 后继）
        Assert.Null(entries[0].ParentId);                           // 第一条是根（D-282）
        Assert.Equal(entries[0].Id, entries[1].ParentId);           // 第二条挂在第一条下面
    }

    /// <summary>第二次 run 的请求里必须带着第一次的历史（投影真的接上了，不是每轮都从空白开始）。</summary>
    [Fact]
    public async Task Run_projects_history_before_the_second_request()
    {
        var (loop, port, _, _) = TestLoop.Create();
        var seen = new List<int>();
        port.Faux.SetResponses(new[]
        {
            Step(context => { seen.Add(context.Messages.Count); return "first"; }),
            Step(context => { seen.Add(context.Messages.Count); return "second"; }),
        });

        await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        await loop.RunAsync(new UserTrigger("again"), CancellationToken.None);

        // 第一次 system+user=2；第二次 system+user+assistant+user=4
        Assert.Equal(new[] { 2, 4 }, seen);
    }

    /// <summary><c>ToMessages()</c> 每次 trigger 只调一次（D-275）：调两次会让一条 prompt 变成两条。</summary>
    [Fact]
    public async Task Run_calls_ToMessages_exactly_once()
    {
        var (loop, port, _, _) = TestLoop.Create();
        port.Faux.SetResponses(Reply("ok"));
        var trigger = new CountingTrigger();

        await loop.RunAsync(trigger, CancellationToken.None);

        Assert.Equal(1, trigger.Calls);
    }

    /// <summary>一条 trigger 可以产多条消息（<c>SystemTrigger</c>）：一条都不许吞。</summary>
    [Fact]
    public async Task SystemTrigger_with_several_messages_runs_them_all()
    {
        var (loop, port, _, facts) = TestLoop.Create();
        port.Faux.SetResponses(Reply("both"));
        var trigger = new SystemTrigger(new Message[] { Say("过月了"), Say("春天到了") }, "过月");

        var result = await loop.RunAsync(trigger, CancellationToken.None);

        var entries = MessageEntries(facts);

        Assert.Equal(3, entries.Length);                            // 两条 prompt + 一条助手
        Assert.Equal("过月了", TextOf(entries[0].Message));
        Assert.Equal("春天到了", TextOf(entries[1].Message));
        Assert.Equal("assistant", entries[2].Message.Role);
        Assert.Equal(RunStatus.Completed, result.Status);
    }

    [Fact]
    public async Task Status_reports_the_resolved_model()
    {
        var (loop, port, _, _) = TestLoop.Create();
        port.Faux.SetResponses(Reply("ok"));

        await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);

        var status = loop.State.Status;

        Assert.Equal(Faux.DefaultModelId, status.ModelName);         // "faux-1"
        Assert.Equal(Faux.DefaultProvider, status.ProviderName);     // "faux"
        Assert.Equal(128_000, status.ContextWindow);                 // FauxModelDefinition 的默认窗
        Assert.Equal(Faux.DefaultModelId, status.LastUsedModel);      // "配置 A 实际跑 B" 的那一格（§4.4 #17）
    }

    /// <summary>系统提示<b>在 run 之前就发布</b>：prompt 是第一条消息时 <c>Messages</c> 也得有它（§4.2 ⑤）。</summary>
    [Fact]
    public async Task Messages_holds_the_system_prompt_then_the_history()
    {
        var (loop, port, _, _) = TestLoop.Create(systemPrompt: "you are yaolao");
        port.Faux.SetResponses(Reply("ok"));

        await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);

        var messages = loop.State.Messages;

        Assert.Equal(new[] { "system", "user", "assistant" }, messages.Select(m => m.Role));
        Assert.Equal(
            "you are yaolao",
            Assert.IsType<MessageContent.Text>(Assert.IsType<SystemMessage>(messages[0]).Content).Value);
    }

    /// <summary>每次 run 开头清掉上一次的尾巴：<c>TurnIndex</c> 归零、半成品清空（Task 3 的两条裁决）。</summary>
    [Fact]
    public async Task Run_clears_turn_index_and_partial_before_it_starts()
    {
        var (loop, port, _, _) = TestLoop.Create();
        port.Faux.SetResponses(Reply("ok"));
        loop.State.SetPartial(Say("上一个 run 的半截"));
        loop.State.BeginTurn();

        await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);

        Assert.Null(loop.State.Partial);
        Assert.Equal(0, loop.State.Status.TurnIndex);
    }

    /// <summary>投影刻意跳过的 kind 要落一条诊断（<c>Projector</c> 是纯函数，落账归 loop，spec §4.5）。</summary>
    [Fact]
    public async Task Skipped_kinds_from_the_projection_become_diagnostics()
    {
        var (loop, port, _, facts) = TestLoop.Create();
        port.Faux.SetResponses(Reply("ok"));
        await facts.AppendAsync(
            new CompactionEntry { FirstKeptEntryId = "x", Summary = "压缩过的历史", TokensBefore = 10 },
            CancellationToken.None);

        await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);

        var diagnostic = Assert.Single(facts.Diagnostics, d => d.Message.Contains(nameof(EntryKind.Compaction)));

        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
    }

    // —— 帮手 ——

    /// <summary>一条 faux 的定稿响应。</summary>
    private static FauxResponseStep[] Reply(string text)
        => new[] { new FauxResponseStep.Response(Faux.AssistantMessage(text)) };

    /// <summary>一条会看见请求上下文的响应（断言在外面做：工厂里的断言会被 faux 吞成 Error 终态）。</summary>
    private static FauxResponseStep Step(Func<TranscriptContext, string> reply)
        => new FauxResponseStep.Factory((context, _, _, _) => Task.FromResult(Faux.AssistantMessage(reply(context))));

    private static MessageEntry[] MessageEntries(SessionFacts facts)
        => facts.Tail(50, new[] { EntryKind.Message }).OfType<MessageEntry>().ToArray();

    private static UserMessage Say(string text)
        => new() { Content = MessageContent.From(text), Timestamp = 1 };

    private static string TextOf(Message message)
        => Assert.IsType<MessageContent.Text>(Assert.IsType<UserMessage>(message).Content).Value;

    /// <summary>数 <c>ToMessages()</c> 被调了几次（D-275：每次 trigger 只许一次）。</summary>
    private sealed class CountingTrigger : IAgentTrigger
    {
        private int _calls;

        internal int Calls => _calls;

        public TriggerKind Kind => TriggerKind.User;

        public IReadOnlyList<Message> ToMessages()
        {
            _calls++;
            return new Message[] { Say("hi") };
        }
    }
}
