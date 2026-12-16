using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Providers;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Facts;
using PiUnityAgent.Runtime.Host;
using PiUnityAgent.Runtime.Host.Assembly;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Tests;

/// <summary><c>RetryPolicy.RetryOn</c> 的防御性复制（spec §4.11 / §9.1 T63）：init 收进新集合，源集合事后改动不影响本实例。</summary>
public sealed class RetryPolicyTests
{
    [Fact]
    public void RetryOn_is_copied_on_init_and_null_becomes_empty()
    {
        var source = new HashSet<RetryableError> { RetryableError.RateLimit };
        var policy = new RetryPolicy { RetryOn = source };
        source.Clear();
        Assert.Equal(new[] { RetryableError.RateLimit }, policy.RetryOn.ToArray());
        Assert.Empty((new RetryPolicy { RetryOn = null! }).RetryOn);
        Assert.Equal(4, new RetryPolicy().RetryOn.Count);
    }
}

/// <summary>P5.8 配置下传通道：<see cref="PiSettings"/> 的两项经 <c>AgentLoop ctor</c> 的可选参数落地（不传取默认）。</summary>
public sealed class PiSettingsChannelTests
{
    [Fact]
    public void AgentLoop_takes_health_and_retry_policy_from_settings_or_defaults()
    {
        var settings = new PiSettings
        {
            HealthPolicy = new HealthPolicy { MaxConsecutiveFailures = 7, HeartbeatTimeout = TimeSpan.FromSeconds(9) },
            RetryPolicy = new RetryPolicy { MaxAttempts = 2 },
        };

        using (var loop = NewLoop(settings))
        {
            Assert.Same(settings.HealthPolicy, loop.HealthPolicy);
            Assert.Same(settings.RetryPolicy, loop.RetryPolicy);
            Assert.Equal(7, loop.HealthPolicy.MaxConsecutiveFailures);
            Assert.Equal(2, loop.RetryPolicy.MaxAttempts);
        }

        using (var loop = NewLoop())
        {
            Assert.Equal(3, loop.HealthPolicy.MaxConsecutiveFailures);
            Assert.Equal(30, loop.HealthPolicy.HeartbeatTimeout.TotalSeconds);
            Assert.Equal(3, loop.RetryPolicy.MaxAttempts);
        }

        // Finding 9：init 属性被赋 null 时各项回落默认实例（不 NRE、不抛）。
        var nullSettings = new PiSettings { HealthPolicy = null!, RetryPolicy = null! };
        using (var loop = NewLoop(nullSettings))
        {
            Assert.NotNull(loop.HealthPolicy);
            Assert.NotNull(loop.RetryPolicy);
            Assert.Equal(new HealthPolicy().MaxConsecutiveFailures, loop.HealthPolicy.MaxConsecutiveFailures);
            Assert.Equal(new HealthPolicy().HeartbeatTimeout, loop.HealthPolicy.HeartbeatTimeout);
            Assert.Equal(new RetryPolicy().MaxAttempts, loop.RetryPolicy.MaxAttempts);
            Assert.Equal(new RetryPolicy().BaseDelayMs, loop.RetryPolicy.BaseDelayMs);
        }
    }

    private static AgentLoop NewLoop(PiSettings? settings = null)
    {
        var facts = SessionFacts.Create(null, "w1", "k", files: null);
        var context = new ContextAssembler(facts, null);
        var events = new EventDispatcher("k");
        var state = new SessionState("k", events);
        var tools = new ToolRegistry(Array.Empty<ITool>(), Array.Empty<ITool>(), facts, state, events, Array.Empty<IToolGuard>(), "k");
        return new AgentLoop(
            facts, context, tools, Array.Empty<IToolGuard>(), AgentSessionOptions.Minimal("k"),
            new TestHost(), events, models: null, state, settings);
    }
}

/// <summary>T26 / T30（退避段）：<see cref="RetryController"/> 的四类分类、退避计算、判定与心跳分段 sleep（spec §4.4.2–§4.4.4）。</summary>
public sealed class RetryControllerTests
{
    [Theory]
    [InlineData("429 rate limit exceeded", RetryableError.RateLimit)]
    [InlineData("Too Many Requests", RetryableError.RateLimit)]
    [InlineData("request timed out", RetryableError.Timeout)]
    [InlineData("connection reset", RetryableError.NetworkError)]
    [InlineData("500 internal server error", RetryableError.ServerError)]
    [InlineData("", RetryableError.ServerError)]
    [InlineData(null, RetryableError.ServerError)]
    [InlineData("something odd happened", RetryableError.ServerError)]
    public void T26_classify_maps_four_categories(string? message, RetryableError expected)
        => Assert.Equal(expected, RetryController.Classify(message));

    [Fact]
    public void DelayMs_grows_exponentially_and_caps_at_max()
    {
        var controller = new RetryController(new RetryPolicy { BaseDelayMs = 1000, Multiplier = 2f, MaxDelayMs = 3000 }, true);

        Assert.Equal(1000, controller.DelayMs(1));
        Assert.Equal(2000, controller.DelayMs(2));
        Assert.Equal(3000, controller.DelayMs(3));   // 4000 → 钳到 MaxDelayMs
        Assert.Equal(0, new RetryController(new RetryPolicy { BaseDelayMs = 0 }, true).DelayMs(1));
        Assert.Equal(0, new RetryController(new RetryPolicy { BaseDelayMs = 100, MaxDelayMs = -1 }, true).DelayMs(1));
    }

    [Fact]
    public void TryDecide_requires_retryable_message_switch_enabled_retryOn_and_remaining_attempts()
    {
        var rateLimited = Faux.AssistantMessage("", StopReason.Error, "429 rate limit exceeded");
        var controller = new RetryController(new RetryPolicy { MaxAttempts = 2 }, enabled: true);   // 允许 1 次重试

        Assert.True(controller.TryDecide(rateLimited, 0, out var category));
        Assert.Equal(RetryableError.RateLimit, category);
        Assert.False(controller.TryDecide(rateLimited, 1, out _));             // 次数用尽

        controller.Enabled = false;
        Assert.False(controller.TryDecide(rateLimited, 0, out _));
        controller.Enabled = true;

        var filtered = new RetryController(new RetryPolicy { RetryOn = new[] { RetryableError.ServerError } }, true);
        Assert.False(filtered.TryDecide(rateLimited, 0, out _));
        Assert.True(filtered.TryDecide(Faux.AssistantMessage("", StopReason.Error, "503 service unavailable"), 0, out var server));
        Assert.Equal(RetryableError.ServerError, server);

        var all = new RetryController(new RetryPolicy(), true);
        Assert.False(all.TryDecide(Faux.AssistantMessage("", StopReason.Error, "401 unauthorized"), 0, out _));
        Assert.False(all.TryDecide(Faux.AssistantMessage("ok"), 0, out _));
        Assert.False(new RetryController(new RetryPolicy { MaxAttempts = 0 }, true).TryDecide(rateLimited, 0, out _));

        // Finding 8（spec §4.4.2 #6）：closing 时明确不排新重试。
        var closingController = new RetryController(new RetryPolicy(), true);
        Assert.False(closingController.TryDecide(rateLimited, 0, out _, closing: true));
        Assert.True(closingController.TryDecide(rateLimited, 0, out _, closing: false));
    }

    [Fact]
    public async Task T30_delay_with_heartbeat_beats_once_per_segment()
    {
        var recorded = new List<TimeSpan>();
        var controller = new RetryController(
            new RetryPolicy { BaseDelayMs = 2500, MaxDelayMs = 2500 },
            true,
            (delay, _) =>
            {
                recorded.Add(delay);
                return Task.CompletedTask;
            });

        var beats = 0;
        await controller.DelayWithHeartbeatAsync(controller.DelayMs(1), () => beats++, CancellationToken.None, CancellationToken.None);

        Assert.Equal(3, beats);   // 2500ms = 1000 + 1000 + 500，每段一次 beat
        Assert.Equal(new[] { 1000, 1000, 500 }, recorded.Select(t => (int)t.TotalMilliseconds).ToArray());
    }

    [Fact]
    public async Task DelayWithHeartbeatAsync_is_cancelled_by_the_abort_token()
    {
        var controller = new RetryController(new RetryPolicy(), true, (_, ct) => Task.Delay(Timeout.Infinite, ct));
        using var abort = new CancellationTokenSource();

        var pending = controller.DelayWithHeartbeatAsync(5000, () => { }, CancellationToken.None, abort.Token);
        abort.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }
}

/// <summary>T22–T32：请求级自动重试外环（spec §4.4 / §9.1）。</summary>
public sealed class RetryLoopTests
{
    private const string RateLimited = "429 rate limit exceeded";
    private const string Unavailable = "503 service unavailable";

    private static Func<TimeSpan, CancellationToken, Task> NoDelay => (_, _) => Task.CompletedTask;

    private static FauxResponseStep Error(string message)
        => new FauxResponseStep.Response(Faux.AssistantMessage("", StopReason.Error, message));

    private static FauxResponseStep Ok(string text)
        => new FauxResponseStep.Response(Faux.AssistantMessage(text));

    private static (AgentLoop Loop, FauxProvider Faux, EventDispatcher Events, SessionFacts Facts, RecordingModelPort Rec)
        NewLoop(PiSettings? settings = null, Func<TimeSpan, CancellationToken, Task>? retryDelay = null)
    {
        var faux = new FauxProvider();
        var recording = new RecordingModelPort(new FauxModelPort(faux));
        var (loop, _, events, facts) = TestLoop.Create(models: recording, settings: settings, retryDelay: retryDelay);
        return (loop, faux, events, facts, recording);
    }

    private static T[] Payloads<T>(List<AgentSessionEvent> seen, AgentSessionEventKind kind)
        => seen.Where(e => e.Kind == kind).Select(e => Assert.IsType<T>(e.Payload)).ToArray();

    [Fact]
    public async Task T22_retry_scheduled_started_ended_and_run_completed()
    {
        var (loop, faux, events, _, _) = NewLoop(retryDelay: NoDelay);
        faux.SetResponses(new[] { Error(RateLimited), Ok("ok") });
        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, kinds: null);

        var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        events.Drain();

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal("ok", result.FinalText);
        Assert.Equal(2, faux.State.CallCount);
        Assert.Single(seen, e => e.Kind == AgentSessionEventKind.RunEnded);

        var retryKinds = seen
            .Where(e => e.Kind == AgentSessionEventKind.RetryScheduled
                || e.Kind == AgentSessionEventKind.RetryStarted
                || e.Kind == AgentSessionEventKind.RetryEnded)
            .Select(e => e.Kind)
            .ToArray();
        Assert.Equal(
            new[] { AgentSessionEventKind.RetryScheduled, AgentSessionEventKind.RetryStarted, AgentSessionEventKind.RetryEnded },
            retryKinds);

        var scheduled = Assert.Single(Payloads<RetryScheduledPayload>(seen, AgentSessionEventKind.RetryScheduled));
        Assert.Equal(RetryKind.ModelRequest, scheduled.Kind);
        Assert.Equal(1, scheduled.Attempt);
        Assert.Equal(2, scheduled.MaxAttempts);
        Assert.Equal(1000, scheduled.DelayMs);
        Assert.Equal(RateLimited, scheduled.Cause);

        var started = Assert.Single(Payloads<RetryStartedPayload>(seen, AgentSessionEventKind.RetryStarted));
        Assert.Equal(RetryKind.ModelRequest, started.Kind);
        Assert.Null(started.Reason);

        var ended = Assert.Single(Payloads<RetryEndedPayload>(seen, AgentSessionEventKind.RetryEnded));
        Assert.Equal(RetryKind.ModelRequest, ended.Kind);
        Assert.True(ended.Success);
        Assert.Null(ended.FinalError);
    }

    [Fact]
    public async Task T23_retry_omits_failed_attempt_with_context_edit()
    {
        var (loop, faux, events, facts, recording) = NewLoop(retryDelay: NoDelay);
        faux.SetResponses(new[] { Error(RateLimited), Ok("ok") });

        var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        events.Drain();

        Assert.Equal(RunStatus.Completed, result.Status);

        // 失败尝试的 MessageEntry 仍在分支 / 可读历史里
        var failedEntry = Assert.Single(facts.Index.Path.OfType<MessageEntry>(),
            e => e.Message is AssistantMessage { StopReason: StopReason.Error });
        var failedAssistant = Assert.IsType<AssistantMessage>(failedEntry.Message);

        // 摘除走 append-only 的 context_edit{Replacement=null}，TargetId 指失败 assistant
        var edit = Assert.Single(facts.Index.Path.OfType<ContextEditEntry>());
        Assert.Equal(failedEntry.Id, edit.TargetId);
        Assert.Null(edit.Replacement);

        Assert.Contains(facts.Tail(50, new[] { EntryKind.Message }).OfType<MessageEntry>(), e => e.Id == failedEntry.Id);
        Assert.Contains(loop.State.Messages.OfType<AssistantMessage>(), m => ReferenceEquals(m, failedAssistant));

        // 第二次请求（重试）的 transcript 不含失败 assistant，但仍含 user prompt
        Assert.Equal(2, recording.Transcripts.Count);
        Assert.DoesNotContain(recording.Transcripts[1], m => ReferenceEquals(m, failedAssistant));
        Assert.DoesNotContain(recording.Transcripts[1].OfType<AssistantMessage>(), m => m.StopReason == StopReason.Error);
        Assert.Contains(recording.Transcripts[1], m => m is UserMessage);
        Assert.Equal(2, faux.State.CallCount);
    }

    [Fact]
    public async Task T24_retry_exhausted_fails_with_retry_ended()
    {
        var delays = new List<int>();
        var (loop, faux, events, _, _) = NewLoop(retryDelay: (ts, _) =>
        {
            lock (delays) delays.Add((int)ts.TotalMilliseconds);
            return Task.CompletedTask;
        });
        faux.SetResponses(new[] { Error(Unavailable), Error(Unavailable), Error(Unavailable), Ok("never") });
        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, kinds: null);

        var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        events.Drain();

        Assert.Equal(RunStatus.Failed, result.Status);
        Assert.Equal(3, faux.State.CallCount);                              // 首 + 2 重试 = MaxAttempts
        Assert.Equal(new[] { 1000, 1000, 1000 }, delays.ToArray());          // 1000 一段 + 2000 分两段（每段 ≤1000ms）

        var scheduled = Payloads<RetryScheduledPayload>(seen, AgentSessionEventKind.RetryScheduled);
        Assert.Equal(new[] { 1, 2 }, scheduled.Select(p => p.Attempt).ToArray());
        Assert.Equal(new[] { 1000, 2000 }, scheduled.Select(p => p.DelayMs).ToArray());
        Assert.All(scheduled, p =>
        {
            Assert.Equal(RetryKind.ModelRequest, p.Kind);
            Assert.Equal(2, p.MaxAttempts);
            Assert.Equal(Unavailable, p.Cause);
        });
        Assert.Equal(2, Payloads<RetryStartedPayload>(seen, AgentSessionEventKind.RetryStarted).Length);

        var ended = Assert.Single(Payloads<RetryEndedPayload>(seen, AgentSessionEventKind.RetryEnded));
        Assert.Equal(RetryKind.ModelRequest, ended.Kind);
        Assert.False(ended.Success);
        Assert.Equal(Unavailable, ended.FinalError);

        Assert.False(loop.State.Status.IsRetrying);
        Assert.Equal(0, loop.State.Status.RetryAttempt);
        Assert.Null(loop.State.Status.NextRetryAtTicks);
        Assert.Equal(Unavailable, loop.State.Status.LastError);
    }

    [Fact]
    public async Task T25_non_retryable_errors_do_not_retry()
    {
        var (loop, faux, events, _, _) = NewLoop(retryDelay: NoDelay);
        faux.SetResponses(new[] { Error("401 unauthorized"), Ok("never") });
        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, kinds: null);

        var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        events.Drain();

        Assert.Equal(RunStatus.Failed, result.Status);
        Assert.Equal(1, faux.State.CallCount);
        Assert.DoesNotContain(seen, e => e.Kind == AgentSessionEventKind.RetryScheduled
            || e.Kind == AgentSessionEventKind.RetryStarted
            || e.Kind == AgentSessionEventKind.RetryEnded);
    }

    [Fact]
    public async Task T26b_retry_on_filter_blocks_disabled_category()
    {
        var onlyServer = new PiSettings
        {
            RetryPolicy = new RetryPolicy { RetryOn = new[] { RetryableError.ServerError } },
        };

        var (rateLoop, rateFaux, _, _, _) = NewLoop(settings: onlyServer, retryDelay: NoDelay);
        rateFaux.SetResponses(new[] { Error(RateLimited), Ok("never") });
        var rateResult = await rateLoop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        Assert.Equal(RunStatus.Failed, rateResult.Status);
        Assert.Equal(1, rateFaux.State.CallCount);

        var (serverLoop, serverFaux, _, _, _) = NewLoop(settings: onlyServer, retryDelay: NoDelay);
        serverFaux.SetResponses(new[] { Error(Unavailable), Ok("ok") });
        var serverResult = await serverLoop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        Assert.Equal(RunStatus.Completed, serverResult.Status);
        Assert.Equal(2, serverFaux.State.CallCount);
    }

    [Fact]
    public async Task T27_auto_retry_switch_defaults_from_policy_and_setter_wins()
    {
        // 默认策略：AutoRetryEnabled 初值 true；关掉之后可重试错误也不重试
        var faux1 = new FauxProvider();
        var session1 = await NewSessionAsync(faux1, settings: null);
        try
        {
            Assert.True(session1.Status.AutoRetryEnabled);

            Assert.False(session1.SetAutoRetryEnabled(false));
            Assert.False(session1.Status.AutoRetryEnabled);

            faux1.SetResponses(new[] { Error(RateLimited), Ok("never") });
            var failed = await session1.RunAsync(new UserTrigger("hi"), CancellationToken.None);
            Assert.Equal(RunStatus.Failed, failed.Status);
            Assert.Equal(1, faux1.State.CallCount);
        }
        finally
        {
            await ((IAsyncDisposable)session1).DisposeAsync();
        }

        // RetryPolicy.Enabled = false：初值 false；SetAutoRetryEnabled(true) 是唯一判据，真正启用
        var faux2 = new FauxProvider();
        var offSettings = new PiSettings
        {
            RetryPolicy = new RetryPolicy { Enabled = false, BaseDelayMs = 1, MaxDelayMs = 1 },
        };
        var session2 = await NewSessionAsync(faux2, offSettings);
        try
        {
            Assert.False(session2.Status.AutoRetryEnabled);

            faux2.SetResponses(new[] { Error(RateLimited), Ok("never") });
            var failed = await session2.RunAsync(new UserTrigger("hi"), CancellationToken.None);
            Assert.Equal(RunStatus.Failed, failed.Status);
            Assert.Equal(1, faux2.State.CallCount);

            Assert.True(session2.SetAutoRetryEnabled(true));
            Assert.True(session2.Status.AutoRetryEnabled);

            faux2.SetResponses(new[] { Error(RateLimited), Ok("ok") });
            var completed = await session2.RunAsync(new UserTrigger("hi"), CancellationToken.None);
            Assert.Equal(RunStatus.Completed, completed.Status);
            Assert.Equal(3, faux2.State.CallCount);
        }
        finally
        {
            await ((IAsyncDisposable)session2).DisposeAsync();
        }
    }

    [Fact]
    public async Task T28_abort_retry_during_backoff_fails_the_run()
    {
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (loop, faux, events, _, _) = NewLoop(retryDelay: async (_, ct) =>
        {
            entered.TrySetResult(true);
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
        });
        faux.SetResponses(new[] { Error(RateLimited), Ok("never") });
        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, kinds: null);

        var runTask = loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        var reached = await Task.WhenAny(entered.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(entered.Task, reached);
        Assert.True(loop.State.Status.IsRetrying);

        await loop.AbortRetryAsync();
        var result = await runTask;
        events.Drain();

        Assert.Equal(RunStatus.Failed, result.Status);   // 不是 Aborted
        Assert.Equal(1, faux.State.CallCount);
        Assert.DoesNotContain(seen, e => e.Kind == AgentSessionEventKind.RetryStarted);
        var ended = Assert.Single(Payloads<RetryEndedPayload>(seen, AgentSessionEventKind.RetryEnded));
        Assert.False(ended.Success);
        Assert.Equal(RateLimited, ended.FinalError);

        Assert.False(loop.State.Status.IsRetrying);
        Assert.Equal(0, loop.State.Status.RetryAttempt);
        Assert.Null(loop.State.Status.NextRetryAtTicks);

        // 无重试时 AbortRetryAsync 立即完成不抛
        await loop.AbortRetryAsync();
    }

    [Fact]
    public async Task T28b_abort_retry_while_retry_request_in_flight_fails_the_run()
    {
        var inFlight = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (loop, faux, events, _, _) = NewLoop(retryDelay: NoDelay);
        faux.SetResponses(new[]
        {
            Error(Unavailable),
            new FauxResponseStep.Factory(async (_, _, _, _) =>
            {
                inFlight.TrySetResult(true);
                await release.Task.ConfigureAwait(false);
                return Faux.AssistantMessage("late ok");
            }),
        });
        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, kinds: null);

        var runTask = loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        var reached = await Task.WhenAny(inFlight.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(inFlight.Task, reached);
        Assert.True(loop.State.Status.IsRetrying);
        Assert.Equal(1, loop.State.Status.RetryAttempt);

        await loop.AbortRetryAsync();
        release.TrySetResult(true);
        var result = await runTask;
        events.Drain();

        Assert.Equal(RunStatus.Failed, result.Status);   // 在飞重试被取消也是 Failed，不是 Aborted
        Assert.Equal(2, faux.State.CallCount);
        var ended = Assert.Single(Payloads<RetryEndedPayload>(seen, AgentSessionEventKind.RetryEnded));
        Assert.False(ended.Success);
        Assert.Equal(Unavailable, ended.FinalError);

        Assert.False(loop.State.Status.IsRetrying);
        Assert.Equal(0, loop.State.Status.RetryAttempt);
        Assert.Null(loop.State.Status.NextRetryAtTicks);
    }

    [Fact]
    public async Task Retry_after_tool_result_continues_from_tool_result_and_omits_failed_assistant()
    {
        var echo = new EchoTool();
        var faux = new FauxProvider();
        var recording = new RecordingModelPort(new FauxModelPort(faux));
        var (loop, _, events, facts) = TestLoop.Create(
            tools: new ITool[] { echo }, models: recording, retryDelay: NoDelay);
        faux.SetResponses(new[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage(
                new ContentBlock[] { Faux.ToolCall("echo", new System.Text.Json.Nodes.JsonObject { ["text"] = "hi" }, "c1") },
                StopReason.ToolUse)),
            Error(Unavailable),
            Ok("done"),
        });

        var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        events.Drain();

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal("done", result.FinalText);
        Assert.Equal(1, echo.Calls);
        Assert.Equal(3, faux.State.CallCount);
        Assert.Equal(3, recording.Transcripts.Count);

        // 第三次请求（重试）的 transcript 以 toolResult 收尾（失败 assistant 已从上下文摘掉）
        var retryTranscript = recording.Transcripts[2];
        Assert.IsType<ToolResultMessage>(retryTranscript[retryTranscript.Count - 1]);
        Assert.DoesNotContain(retryTranscript.OfType<AssistantMessage>(), m => m.StopReason == StopReason.Error);
        Assert.Contains(retryTranscript.OfType<AssistantMessage>(), m => m.StopReason == StopReason.ToolUse);

        // context_edit 指向失败的那条 assistant（不是 toolResult / 成功的 assistant）
        var failedEntry = Assert.Single(facts.Index.Path.OfType<MessageEntry>(),
            e => e.Message is AssistantMessage { StopReason: StopReason.Error });
        var edit = Assert.Single(facts.Index.Path.OfType<ContextEditEntry>());
        Assert.Equal(failedEntry.Id, edit.TargetId);
        Assert.Null(edit.Replacement);
    }

    [Fact]
    public async Task T29_abort_during_backoff_aborts_run()
    {
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (loop, faux, events, _, _) = NewLoop(retryDelay: async (_, ct) =>
        {
            entered.TrySetResult(true);
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
        });
        faux.SetResponses(new[] { Error(Unavailable), Ok("never") });
        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, kinds: null);

        var runTask = loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        var reached = await Task.WhenAny(entered.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(entered.Task, reached);

        var report = await loop.AbortAsync();
        var result = await runTask;
        events.Drain();

        Assert.True(report.StoppedRun);
        Assert.True(report.StoppedRetry);
        Assert.Equal(RunStatus.Aborted, result.Status);

        var ended = Assert.Single(Payloads<RetryEndedPayload>(seen, AgentSessionEventKind.RetryEnded));
        Assert.False(ended.Success);
        Assert.Null(ended.FinalError);

        Assert.False(loop.State.Status.IsRetrying);
        Assert.Equal(0, loop.State.Status.RetryAttempt);
        Assert.Null(loop.State.Status.NextRetryAtTicks);
    }

    [Fact]
    public async Task T30_backoff_heartbeats_and_next_retry_ticks_window()
    {
        var delays = new List<int>();
        AgentStatus? statusAtScheduled = null;
        AgentStatus? statusInBackoff = null;
        AgentStatus? statusInRetryRequest = null;
        long hb1 = 0, hb2 = 0;
        AgentLoop? loopRef = null;
        EventDispatcher? eventsRef = null;
        var (loop, faux, events, _, _) = NewLoop(
            settings: new PiSettings { RetryPolicy = new RetryPolicy { BaseDelayMs = 2500, MaxDelayMs = 2500 } },
            retryDelay: async (ts, ct) =>
            {
                delays.Add((int)ts.TotalMilliseconds);
                if (delays.Count == 1)
                {
                    eventsRef!.Drain();                   // 在退避内把已入队的 RetryScheduled 送进订阅回调
                    statusInBackoff = loopRef!.State.Status;
                    hb1 = loopRef.State.Status.LastHeartbeatTicks;
                    await Task.Delay(15, ct).ConfigureAwait(false);
                    loopRef.State.Beat();
                    hb2 = loopRef.State.Status.LastHeartbeatTicks;
                }
            });
        loopRef = loop;
        eventsRef = events;
        faux.SetResponses(new[]
        {
            Error(RateLimited),
            new FauxResponseStep.Factory((_, _, _, _) =>
            {
                statusInRetryRequest = loopRef.State.Status;
                return Task.FromResult(Faux.AssistantMessage("ok"));
            }),
        });
        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, kinds: null);
        // RetryScheduled 的订阅回调里直接采样 Status（先换状态再发事件，spec §4.4 / SessionState.SetPhase 同口径）。
        using var scheduledSub = events.Subscribe(
            e => statusAtScheduled = loopRef!.State.Status,
            kinds: new[] { AgentSessionEventKind.RetryScheduled });

        var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        events.Drain();

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal(new[] { 1000, 1000, 500 }, delays.ToArray());   // 2500ms 分三段

        Assert.NotNull(statusAtScheduled);
        Assert.True(statusAtScheduled!.IsRetrying);                 // 回调读到的是已换过的「重试中」状态
        Assert.Equal(1, statusAtScheduled.RetryAttempt);
        Assert.NotNull(statusAtScheduled.NextRetryAtTicks);

        Assert.NotNull(statusInBackoff);
        Assert.True(statusInBackoff!.IsRetrying);
        Assert.Equal(1, statusInBackoff.RetryAttempt);
        Assert.NotNull(statusInBackoff.NextRetryAtTicks);
        Assert.True(hb2 > hb1);                                       // 退避期间 Beat 可见推进

        Assert.NotNull(statusInRetryRequest);
        Assert.True(statusInRetryRequest!.IsRetrying);
        Assert.Equal(1, statusInRetryRequest.RetryAttempt);
        Assert.Null(statusInRetryRequest.NextRetryAtTicks);          // RetryStarted 后清空

        Assert.Equal(2500, Assert.Single(Payloads<RetryScheduledPayload>(seen, AgentSessionEventKind.RetryScheduled)).DelayMs);
        Assert.False(loop.State.Status.IsRetrying);
        Assert.Equal(0, loop.State.Status.RetryAttempt);
        Assert.Null(loop.State.Status.NextRetryAtTicks);
    }

    [Fact]
    public async Task T31_retry_state_and_payload_fields()
    {
        AgentStatus? inFlight = null;
        var (loop, faux, events, _, _) = NewLoop(retryDelay: NoDelay);
        faux.SetResponses(new[]
        {
            Error(RateLimited),
            new FauxResponseStep.Factory((_, _, _, _) =>
            {
                inFlight = loop.State.Status;
                return Task.FromResult(Faux.AssistantMessage("ok"));
            }),
        });
        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, kinds: null);

        var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        events.Drain();

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.NotNull(inFlight);
        Assert.True(inFlight!.IsRetrying);        // 重试请求在飞时仍是重试态
        Assert.Equal(1, inFlight.RetryAttempt);
        Assert.Null(inFlight.NextRetryAtTicks);

        var scheduled = Assert.Single(Payloads<RetryScheduledPayload>(seen, AgentSessionEventKind.RetryScheduled));
        Assert.Equal(RetryKind.ModelRequest, scheduled.Kind);
        Assert.Equal(1, scheduled.Attempt);
        Assert.Equal(2, scheduled.MaxAttempts);   // MaxAttempts(3) - 1
        Assert.Equal(1000, scheduled.DelayMs);
        Assert.Equal(RateLimited, scheduled.Cause);

        var started = Assert.Single(Payloads<RetryStartedPayload>(seen, AgentSessionEventKind.RetryStarted));
        Assert.Equal(RetryKind.ModelRequest, started.Kind);
        Assert.Null(started.Reason);

        Assert.False(loop.State.Status.IsRetrying);
        Assert.Equal(0, loop.State.Status.RetryAttempt);
        Assert.Null(loop.State.Status.NextRetryAtTicks);
    }

    [Fact]
    public async Task T32_consecutive_failures_increment_on_failed_and_reset_on_completed()
    {
        Func<TimeSpan, CancellationToken, Task> delay = (_, _) => Task.CompletedTask;
        var (loop, faux, _, _, _) = NewLoop(retryDelay: (ts, ct) => delay(ts, ct));

        faux.SetResponses(new[] { Error("401 unauthorized") });
        Assert.Equal(RunStatus.Failed, (await loop.RunAsync(new UserTrigger("a"), CancellationToken.None)).Status);
        Assert.Equal(1, loop.State.Status.ConsecutiveFailures);

        faux.SetResponses(new[] { Error("401 unauthorized") });
        Assert.Equal(RunStatus.Failed, (await loop.RunAsync(new UserTrigger("b"), CancellationToken.None)).Status);
        Assert.Equal(2, loop.State.Status.ConsecutiveFailures);

        // Aborted 不变：退避中 AbortAsync
        faux.SetResponses(new[] { Error(Unavailable), Ok("never") });
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        delay = async (_, ct) =>
        {
            entered.TrySetResult(true);
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
        };
        var runTask = loop.RunAsync(new UserTrigger("c"), CancellationToken.None);
        var reached = await Task.WhenAny(entered.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(entered.Task, reached);
        await loop.AbortAsync();
        Assert.Equal(RunStatus.Aborted, (await runTask).Status);
        Assert.Equal(2, loop.State.Status.ConsecutiveFailures);

        // Completed 归 0
        delay = (_, _) => Task.CompletedTask;
        faux.SetResponses(new[] { Ok("ok") });
        Assert.Equal(RunStatus.Completed, (await loop.RunAsync(new UserTrigger("d"), CancellationToken.None)).Status);
        Assert.Equal(0, loop.State.Status.ConsecutiveFailures);
    }

    [Fact]
    public async Task Retry_terminal_cleanup_runs_before_flush_so_flush_failure_still_clears_state_and_ends_retry_once()
    {
        var store = new FailsOnCustomMessageStore();
        var faux = new FauxProvider();
        var recording = new RecordingModelPort(new FauxModelPort(faux));
        AgentLoop? loopRef = null;
        var (loop, _, events, facts) = TestLoop.Create(
            store: store,
            models: recording,
            retryDelay: async (_, _) =>
            {
                // 退避中忙时注入：进内存队列，到 run 收尾的 FlushPendingInjectedAsync 才落盘——该次落盘由 store 注入 IOException。
                await loopRef!.InjectMessageAsync(new InjectedMessage("退避期注入", "yaolao.retry-injected"), CancellationToken.None)
                    .ConfigureAwait(false);
            });
        loopRef = loop;
        faux.SetResponses(new[] { Error(RateLimited), Ok("ok") });
        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, kinds: null);

        // Finding 3：flush 的 IOException 不再逃出 RunAsync——记成本次 run 的失败（RunResult.Failed、RunEnded{Failed}、Phase→Idle）。
        var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        events.Drain();

        Assert.Equal(RunStatus.Failed, result.Status);
        Assert.Equal(2, faux.State.CallCount);
        Assert.True(store.Threw);
        Assert.Single(facts.Index.Path.OfType<ContextEditEntry>());   // 重试本体已走完（摘除已落盘）
        Assert.Equal(AgentPhase.Idle, loop.State.Status.Phase);

        // RunEnded 恰一次，携带 Failed。
        var runEnded = Assert.Single(seen, e => e.Kind == AgentSessionEventKind.RunEnded);
        Assert.Equal(RunStatus.Failed, Assert.IsType<RunResult>(runEnded.Payload).Status);

        // 未写出的注入消息留在队列里并如实计数（不丢）。
        Assert.Equal(1, loop.State.Status.PendingInjectedCount);
        Assert.Equal(1, loop.State.Status.PendingMessageCount);
        Assert.False(loop.State.Status.IsIdle);

        // flush 抛异常也不能把重试状态留在终态之后：IsRetrying / RetryAttempt / NextRetryAtTicks 已清
        Assert.False(loop.State.Status.IsRetrying);
        Assert.Equal(0, loop.State.Status.RetryAttempt);
        Assert.Null(loop.State.Status.NextRetryAtTicks);

        // RetryEnded 恰一次（重试响应已成功 → Success=true）
        var ended = Assert.Single(Payloads<RetryEndedPayload>(seen, AgentSessionEventKind.RetryEnded));
        Assert.Equal(RetryKind.ModelRequest, ended.Kind);
        Assert.True(ended.Success);
        Assert.Null(ended.FinalError);
    }

    /// <summary>Finding 3 回归：run 收尾 flush 抛 IOException 时——无异常逃出 RunAsync、RunResult.Failed、Phase=Idle、
    /// RunEnded 恰一次为 Failed、批中未写出的注入消息仍在 pending（计数如实）。</summary>
    [Fact]
    public async Task FlushPendingInjected_failure_marks_run_failed_phase_idle_and_preserves_pending_injection()
    {
        var store = new FailsOnCustomMessageStore();
        var faux = new FauxProvider();
        var recording = new RecordingModelPort(new FauxModelPort(faux));
        AgentLoop? loopRef = null;
        var tool = new InjectingTool("inject", async (_, _, _) =>
        {
            await loopRef!.InjectMessageAsync(new InjectedMessage("运行中注入", "yaolao.flush-fail"), CancellationToken.None)
                .ConfigureAwait(false);
            return new AgentToolResult { Content = new ContentBlock[] { new TextContent { Text = "tool-done" } } };
        });
        var (loop, _, events, facts) = TestLoop.Create(
            store: store, models: recording, tools: new ITool[] { tool });
        loopRef = loop;
        faux.SetResponses(new[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage(
                new ContentBlock[] { Faux.ToolCall("inject", new System.Text.Json.Nodes.JsonObject(), "c1") }, StopReason.ToolUse)),
            Ok("done"),
        });
        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, kinds: null);

        var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);   // 不抛
        events.Drain();

        Assert.Equal(RunStatus.Failed, result.Status);
        Assert.True(store.Threw);
        Assert.Equal(AgentPhase.Idle, loop.State.Status.Phase);
        Assert.Equal(RunStatus.Failed, Assert.IsType<RunResult>(
            Assert.Single(seen, e => e.Kind == AgentSessionEventKind.RunEnded).Payload).Status);

        // 剩余消息没有被丢掉：仍在 _pendingInjected 里、计数如实、IsIdle 为假（等下一次边界 flush）。
        Assert.Equal(1, loop.State.Status.PendingInjectedCount);
        Assert.Equal(1, loop.State.Status.PendingMessageCount);
        Assert.False(loop.State.Status.IsIdle);
        Assert.DoesNotContain(facts.Index.Path.OfType<CustomMessageEntry>(), e => e.CustomType == "yaolao.flush-fail");
        Assert.Contains(facts.Diagnostics, d => d.Message == "注入队列落盘失败：IOException");
    }

    /// <summary>Finding 3 回归：批中失败（第一条写成功、第二条抛）——成功的留下、未写的剩余放回队头且计数不变；
    /// store 恢复后再 flush 能按原顺序补写，不丢消息。</summary>
    [Fact]
    public async Task FlushPendingInjected_mid_batch_failure_requeues_the_remaining_messages_in_order()
    {
        var store = new SelectiveCustomMessageStore("fail-msg");
        var faux = new FauxProvider();
        var recording = new RecordingModelPort(new FauxModelPort(faux));
        AgentLoop? loopRef = null;
        var tool = new InjectingTool("inject-two", async (_, _, _) =>
        {
            await loopRef!.InjectMessageAsync(new InjectedMessage("ok-msg", "yaolao.ok"), CancellationToken.None).ConfigureAwait(false);
            await loopRef.InjectMessageAsync(new InjectedMessage("fail-msg", "yaolao.fail"), CancellationToken.None).ConfigureAwait(false);
            return new AgentToolResult { Content = new ContentBlock[] { new TextContent { Text = "tool-done" } } };
        });
        var (loop, _, events, facts) = TestLoop.Create(
            store: store, models: recording, tools: new ITool[] { tool });
        loopRef = loop;
        faux.SetResponses(new[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage(
                new ContentBlock[] { Faux.ToolCall("inject-two", new System.Text.Json.Nodes.JsonObject(), "c1") }, StopReason.ToolUse)),
            Ok("done"),
        });

        var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        Assert.Equal(RunStatus.Failed, result.Status);
        Assert.Equal(AgentPhase.Idle, loop.State.Status.Phase);
        Assert.Equal(1, loop.State.Status.PendingInjectedCount);   // 只剩没写出的第二条
        Assert.Equal(1, loop.State.Status.PendingMessageCount);

        // 第一条已落盘（不是整批丢），第二条不在分支上、也没被丢弃。
        Assert.Contains(facts.Index.Path.OfType<CustomMessageEntry>(), e => e.CustomType == "yaolao.ok");
        Assert.DoesNotContain(facts.Index.Path.OfType<CustomMessageEntry>(), e => e.CustomType == "yaolao.fail");

        // store 恢复后再 flush：第二条按原顺序补写成功，计数归 0。
        store.FailText = null;
        await loop.FlushPendingInjectedAsync();
        Assert.Equal(0, loop.State.Status.PendingInjectedCount);
        Assert.Equal(0, loop.State.Status.PendingMessageCount);
        var custom = facts.Index.Path.OfType<CustomMessageEntry>()
            .Where(e => e.CustomType.StartsWith("yaolao.", StringComparison.Ordinal)).ToArray();
        Assert.Equal(new[] { "yaolao.ok", "yaolao.fail" }, custom.Select(e => e.CustomType).ToArray());
    }

    /// <summary>Finding 5 回归（spec §4.4.2 #7）：摘除失败 assistant 后最后一条不是 User/ToolResult 时，
    /// 在发 RetryScheduled / RetryStarted / 写 context_edit 之前就放弃重试，按 Failed 收尾（无孤立事件）。</summary>
    [Fact]
    public async Task Retry_precondition_is_checked_before_scheduling_events_or_writing_context_edit()
    {
        var (loop, faux, events, facts, _) = NewLoop(retryDelay: NoDelay);
        faux.SetResponses(new[] { Error(RateLimited), Ok("never") });
        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, kinds: null);

        // InjectedTrigger 产 0 条消息：context 只剩 system + 失败 assistant；摘除后最后一条是 SystemMessage。
        var result = await loop.RunAsync(new InjectedTrigger("empty"), CancellationToken.None);
        events.Drain();

        Assert.Equal(RunStatus.Failed, result.Status);
        Assert.Equal(1, faux.State.CallCount);
        Assert.DoesNotContain(seen, e => e.Kind == AgentSessionEventKind.RetryScheduled
            || e.Kind == AgentSessionEventKind.RetryStarted
            || e.Kind == AgentSessionEventKind.RetryEnded);
        Assert.Empty(facts.Index.Path.OfType<ContextEditEntry>());
        Assert.False(loop.State.Status.IsRetrying);
        Assert.Equal(0, loop.State.Status.RetryAttempt);
        Assert.Null(loop.State.Status.NextRetryAtTicks);
    }

    /// <summary>Finding 8 回归（spec §4.4.2 #6）：请求返回可重试错误时若会话已开始关闭（<c>_closing</c>），不排新重试。</summary>
    [Fact]
    public async Task Retry_is_not_scheduled_when_the_session_is_closing()
    {
        AgentLoop? loopRef = null;
        var (loop, faux, events, facts, _) = NewLoop(retryDelay: NoDelay);
        loopRef = loop;
        faux.SetResponses(new[]
        {
            new FauxResponseStep.Factory((_, _, _, _) =>
            {
                loopRef!.BeginClosing();   // 请求返回前开始关闭：判定点必须看到 _closing
                return Task.FromResult(Faux.AssistantMessage("", StopReason.Error, RateLimited));
            }),
            Ok("never"),
        });
        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, kinds: null);

        var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        events.Drain();

        Assert.Equal(RunStatus.Failed, result.Status);
        Assert.Equal(1, faux.State.CallCount);
        Assert.DoesNotContain(seen, e => e.Kind == AgentSessionEventKind.RetryScheduled
            || e.Kind == AgentSessionEventKind.RetryStarted);
        Assert.Empty(facts.Index.Path.OfType<ContextEditEntry>());
        Assert.False(loop.State.Status.IsRetrying);
        Assert.Equal(0, loop.State.Status.RetryAttempt);
    }

    private static async Task<AgentSession> NewSessionAsync(FauxProvider faux, PiSettings? settings)
    {
        var runtime = TestModelRuntime.ForFaux(faux);
        var options = new AgentSessionOptions("k", "你是药老", Array.Empty<ITool>())
        {
            Model = new ModelOptions { Default = new ModelRef(Faux.DefaultProvider, Faux.DefaultModelId) },
        };
        return (AgentSession)await AgentSessionFactory.BuildAsync(
            "k", options, "w1", new TestHost(), trace: null, CancellationToken.None, runtime, settings).ConfigureAwait(false);
    }
}

/// <summary>对 <see cref="CustomMessageEntry"/> 的落盘抛 <see cref="IOException"/> 的 store：让 <c>FlushPendingInjectedAsync</c> 抛一次。</summary>
file sealed class FailsOnCustomMessageStore : ISessionStore
{
    internal bool Threw { get; private set; }

    public string? Location => "fails-on-custom-message.jsonl";

    public bool Exists => false;

    public Task AppendAsync(FileEntry entry, CancellationToken ct)
    {
        if (entry is CustomMessageEntry)
        {
            Threw = true;
            throw new IOException("flush 落盘失败（测试注入）");
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<FileEntry>> ReadAllAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<FileEntry>>(Array.Empty<FileEntry>());

    public Task FlushAsync(CancellationToken ct) => Task.CompletedTask;

    public Task DeleteAsync(CancellationToken ct) => Task.CompletedTask;
}

/// <summary>只对指定正文的 <see cref="CustomMessageEntry"/> 抛 <see cref="IOException"/> 的 store（批中失败回归用；可置 <see cref="FailText"/> 恢复）。</summary>
file sealed class SelectiveCustomMessageStore : ISessionStore
{
    internal SelectiveCustomMessageStore(string failText) => FailText = failText;

    /// <summary>要抛异常的正文；<c>null</c> = 恢复正常。</summary>
    internal string? FailText { get; set; }

    public string? Location => "selective-custom-message.jsonl";

    public bool Exists => false;

    public Task AppendAsync(FileEntry entry, CancellationToken ct)
    {
        if (entry is CustomMessageEntry custom
            && FailText is not null
            && EntrySerializer.ExtractText(custom.Content) == FailText)
        {
            throw new IOException("批中落盘失败（测试注入）");
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<FileEntry>> ReadAllAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<FileEntry>>(Array.Empty<FileEntry>());

    public Task FlushAsync(CancellationToken ct) => Task.CompletedTask;

    public Task DeleteAsync(CancellationToken ct) => Task.CompletedTask;
}

/// <summary>最小注入夹具工具：在工具执行期（run 持门）调用回调里的注入。</summary>
file sealed class InjectingTool : ITool
{
    private readonly Func<ToolInvocation, IToolContext, CancellationToken, Task<AgentToolResult>> _execute;

    internal InjectingTool(string name, Func<ToolInvocation, IToolContext, CancellationToken, Task<AgentToolResult>> execute)
    {
        Name = name;
        _execute = execute;
    }

    public string Name { get; }
    public string Description => string.Empty;
    public System.Text.Json.Nodes.JsonObject Parameters { get; } = new System.Text.Json.Nodes.JsonObject { ["type"] = "object" };
    public SideEffectKind SideEffect => SideEffectKind.Idempotent;
    public PiUnityAgent.Core.Tools.ToolExecutionMode ExecutionMode => PiUnityAgent.Core.Tools.ToolExecutionMode.Sequential;

    public System.Text.Json.Nodes.JsonNode? PrepareArguments(System.Text.Json.Nodes.JsonObject raw) => raw;

    public Task<AgentToolResult> ExecuteAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
        => _execute(invocation, ctx, ct);
}

/// <summary>最小工具：记录被调了几次（重试发生在 tool_result 之后的场景用）。</summary>
file sealed class EchoTool : ITool
{
    internal int Calls { get; private set; }

    public string Name => "echo";
    public string Description => "echo";
    public System.Text.Json.Nodes.JsonObject Parameters { get; } = new System.Text.Json.Nodes.JsonObject { ["type"] = "object" };
    public SideEffectKind SideEffect => SideEffectKind.None;
    public PiUnityAgent.Core.Tools.ToolExecutionMode ExecutionMode => PiUnityAgent.Core.Tools.ToolExecutionMode.Sequential;

    public System.Text.Json.Nodes.JsonNode? PrepareArguments(System.Text.Json.Nodes.JsonObject raw) => raw;

    public Task<AgentToolResult> ExecuteAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
    {
        Calls++;
        return Task.FromResult(new AgentToolResult
        {
            Content = new ContentBlock[] { new TextContent { Text = "echoed" } },
        });
    }
}
