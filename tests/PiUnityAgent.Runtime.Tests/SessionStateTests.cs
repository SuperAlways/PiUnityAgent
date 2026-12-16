using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Agent;
using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Host.Assembly;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Tests;

/// <summary><c>SessionState</c> 的断言：COW 的 <c>Messages</c> / 缓存的 <c>Status</c> / 十来个 setter（spec §4.4、<c>19</c> §四）。</summary>
/// <remarks>
/// <para><b>只钉本阶段有生产者的字段</b>：spec §4.4 那张 32 行的表里，其余行的生产者是 P5.5–P5.9，
/// 本阶段它们恒为 0 / null / false——<see cref="Status_keeps_the_p5x_fields_at_their_zero_values"/>
/// 逐行断言"还没接线"，防止某个 setter 顺手把别人的字段写脏。</para>
/// <para><b>两条不变量</b>：① <c>Messages</c> 是 COW——换写不改旧引用（UI 线程可能还握着它）；
/// ② <c>Status</c> 只在离散变化点换引用，getter 里不 new（UI 每帧读，<c>19</c> §四「发布频率」）。</para>
/// <para><b>PhaseChanged 读法</b>：用 <c>Count</c> 钉"发了几条"（队列是唯一能数的地方），
/// 再 <c>Drain</c> 出来钉 <c>From</c> / <c>To</c>。</para>
/// </remarks>
public sealed class SessionStateTests
{
    private const string Key = "sess-test";

    [Fact]
    public void Messages_starts_empty()
    {
        var (state, _) = NewState();

        Assert.Empty(state.Messages);
        Assert.Null(state.Partial);
    }

    [Fact]
    public void AppendMessage_swaps_the_reference_and_old_one_is_unchanged()
    {
        var (state, _) = NewState();
        var first = Say("甲");
        var second = Say("乙");

        var before = state.Messages;
        state.AppendMessage(first);
        var afterOne = state.Messages;

        Assert.NotSame(before, afterOne);
        Assert.Empty(before);                 // 旧引用一动不动：UI 线程可能正遍历它
        Assert.Same(first, Assert.Single(afterOne));

        state.AppendMessage(second);

        Assert.NotSame(afterOne, state.Messages);
        Assert.Single(afterOne);              // 上一次交出去的那份仍是 1 条
        Assert.Equal(new Message[] { first, second }, state.Messages);
    }

    [Fact]
    public void PublishMessages_replaces_the_whole_list()
    {
        var (state, _) = NewState();
        var a = Say("甲");
        var b = Say("乙");

        state.AppendMessage(a);
        state.PublishMessages(new Message[] { a, b });
        var published = state.Messages;

        Assert.Equal(2, published.Count);

        state.PublishMessages(new Message[] { b });

        Assert.NotSame(published, state.Messages);
        Assert.Equal(2, published.Count);     // 整份替换：旧列表不缩短
        Assert.Same(b, Assert.Single(state.Messages));
    }

    [Fact]
    public void SetPhase_publishes_PhaseChanged_once_per_real_change()
    {
        var (state, events) = NewState();
        var got = new List<AgentSessionEvent>();
        using var _ = events.Subscribe(got.Add, kinds: null);

        state.SetPhase(AgentPhase.Thinking);
        state.SetPhase(AgentPhase.Thinking);       // 同值：不发事件、不换引用
        var afterNoop = state.Status;

        Assert.Equal(1, events.Count);             // 只入队了一条
        Assert.True(afterNoop.LastHeartbeatTicks > 0);   // §4.4 #25：心跳跟着迁移走（判定归 P5.8）
        state.SetPhase(AgentPhase.Thinking);
        Assert.Same(afterNoop, state.Status);      // 第三次同值仍是同一份快照

        state.SetPhase(AgentPhase.Streaming);
        state.SetPhase(AgentPhase.Thinking);

        Assert.Equal(3, events.Count);
        Assert.Equal(3, events.Drain());
        Assert.Equal(3, got.Count);
        Assert.All(got, e =>
        {
            Assert.Equal(AgentSessionEventKind.PhaseChanged, e.Kind);
            Assert.Equal(Key, e.SessionKey);
        });

        var payloads = got.Select(e => Assert.IsType<PhaseChangedPayload>(e.Payload)).ToArray();
        Assert.Equal(
            new[] { (AgentPhase.Idle, AgentPhase.Thinking), (AgentPhase.Thinking, AgentPhase.Streaming), (AgentPhase.Streaming, AgentPhase.Thinking) },
            payloads.Select(p => (p.From, p.To)));
    }

    [Fact]
    public void Status_carries_configured_values()
    {
        var (state, _) = NewState();
        var policy = new QueuePolicy(QueueMode.All, QueueMode.OneAtATime);

        state.SetModel("claude-sonnet-4", "anthropic", 200_000);
        state.SetThinkingLevel(ThinkingLevel.High);
        state.SetQueueState(policy, 3);
        state.SetDroppedEventCount(7);
        state.SetLastUsedModel("claude-sonnet-4-20260101");

        var status = state.Status;

        Assert.Equal(Key, status.SessionKey);
        Assert.Equal("claude-sonnet-4", status.ModelName);
        Assert.Equal("anthropic", status.ProviderName);
        Assert.Equal(200_000, status.ContextWindow);
        Assert.Equal(ThinkingLevel.High, status.ThinkingLevel);
        Assert.Equal(policy, status.QueuePolicy);
        Assert.Equal(3, status.PendingMessageCount);
        Assert.Equal(7, status.DroppedEventCount);
        Assert.Equal("claude-sonnet-4-20260101", status.LastUsedModel);

        Assert.Same(status, state.Status);          // getter 不 new：每帧读的是同一份快照
    }

    [Fact]
    public void Status_keeps_the_p5x_fields_at_their_zero_values()
    {
        var (state, _) = NewState();
        state.SetPhase(AgentPhase.Thinking);        // 先造一次真实迁移，确保断言的是"重建后"的那份

        var status = state.Status;

        Assert.Equal(AgentPhase.Thinking, status.Phase);
        Assert.False(status.IsStreaming);

        Assert.Equal(0, status.WorldGeneration);              // 默认 0，宿主可写
        Assert.False(status.IsCompacting);                    // P5.6
        Assert.False(status.IsRetrying);                      // P5.8
        Assert.Equal(0, status.RetryAttempt);                 // P5.8
        Assert.Null(status.CurrentTool);                      // P5.5
        Assert.False(status.IsCommandRunning);                // P5.8
        Assert.False(status.HasPendingCommandOutput);         // P5.8
        Assert.Empty(status.ModelScope);                      // P5.5
        Assert.False(status.AutoCompactionEnabled);           // P5.6
        Assert.False(status.AutoRetryEnabled);                // P5.8
        Assert.Null(status.CacheWarming);                     // P5.8：null = Off / 未启用
        Assert.Null(status.ContextTokens);                    // P5.6
        Assert.Null(status.ContextPercent);                   // P5.6
        Assert.Empty(status.ActiveToolNames);                 // P5.5
        Assert.Equal(0, status.ResourceErrorCount);           // P5.6
        Assert.Equal(0, status.ConsecutiveFailures);          // P5.8
        Assert.Null(status.NextRetryAtTicks);                 // P5.8
        Assert.Equal(0, status.PendingInjectedCount);         // P5.8
        Assert.Equal(0, status.PendingWriteCount);            // P5.8
        Assert.Equal(0, status.UnresolvedQuarantineCount);    // P5.8
        Assert.False(status.HasUnresolvedQuarantine);
    }

    [Fact]
    public void IsIdle_is_true_only_when_idle_and_queue_empty()
    {
        var (state, _) = NewState();
        var policy = new QueuePolicy();

        Assert.True(state.Status.IsIdle);

        state.SetQueueState(policy, 1);             // 排了一句没消费 → 不算空闲
        Assert.False(state.Status.IsIdle);

        state.SetQueueState(policy, 0);
        Assert.True(state.Status.IsIdle);

        state.SetPhase(AgentPhase.Thinking);        // 阶段不是 Idle → 不算空闲
        Assert.False(state.Status.IsIdle);

        state.SetPhase(AgentPhase.Idle);
        Assert.True(state.Status.IsIdle);
    }

    [Fact]
    public void BeginTurn_increments_TurnIndex()
    {
        var (state, _) = NewState();

        Assert.Equal(0, state.Status.TurnIndex);

        state.BeginTurn();
        Assert.Equal(1, state.Status.TurnIndex);

        state.BeginTurn();
        Assert.Equal(2, state.Status.TurnIndex);
        Assert.Equal(0, state.Status.PendingMessageCount);      // 只动 TurnIndex
    }

    [Fact]
    public void AddUsage_accumulates_every_field()
    {
        var (state, _) = NewState();

        Assert.Equal(0, state.Usage.Input);         // 还没跑过 = 全 0

        state.AddUsage(new Usage
        {
            Input = 10,
            Output = 20,
            CacheRead = 30,
            CacheWrite = 40,
            CacheWrite1h = 5,
            Reasoning = 6,
            TotalTokens = 100,
            Cost = new UsageCost { Input = 0.5, Output = 1.5, CacheRead = 0.25, CacheWrite = 0.75, Total = 3.0, TotalFromProvider = true },
        });
        state.AddUsage(new Usage
        {
            Input = 1,
            Output = 2,
            CacheRead = 3,
            CacheWrite = 4,
            CacheWrite1h = 7,
            Reasoning = 8,
            TotalTokens = 10,
            Cost = new UsageCost { Input = 0.5, Output = 0.5, CacheRead = 0.25, CacheWrite = 0.25, Total = 1.5, TotalFromProvider = true },
        });

        var sum = state.Usage;

        Assert.Equal(11, sum.Input);
        Assert.Equal(22, sum.Output);
        Assert.Equal(33, sum.CacheRead);
        Assert.Equal(44, sum.CacheWrite);
        Assert.Equal(12, sum.CacheWrite1h);
        Assert.Equal(14, sum.Reasoning);
        Assert.Equal(110, sum.TotalTokens);
        Assert.Equal(1.0, sum.Cost.Input);
        Assert.Equal(2.0, sum.Cost.Output);
        Assert.Equal(0.5, sum.Cost.CacheRead);
        Assert.Equal(1.0, sum.Cost.CacheWrite);
        Assert.Equal(4.5, sum.Cost.Total);
        Assert.True(sum.Cost.TotalFromProvider);

        // int? 的两个字段：null = 这一侧没报，按 0 参与累加（否则种子是 null，"两侧都非空才加"会让它们永远是 null）。
        state.AddUsage(new Usage { Input = 100, CacheWrite1h = null, Reasoning = null });

        var partial = state.Usage;

        Assert.Equal(111, partial.Input);
        Assert.Equal(12, partial.CacheWrite1h);
        Assert.Equal(14, partial.Reasoning);
    }

    [Fact]
    public void SetError_does_not_clear_an_existing_error_with_empty_string()
    {
        var (state, _) = NewState();

        state.SetError("boom");
        Assert.Equal("boom", state.Status.LastError);

        state.SetError("");
        Assert.Equal("boom", state.Status.LastError);

        state.SetError(null);
        Assert.Equal("boom", state.Status.LastError);

        state.SetError("next");
        Assert.Equal("next", state.Status.LastError);
    }

    // Fix round 1/5：TurnIndex 是「本轮 run 内」的计数（AgentStatus 的文档），所以 run 开始必须归零——
    // 只有 BeginTurn 的 +1 会让第二次 RunAsync 接着上一轮数下去。
    [Fact]
    public void ResetTurns_zeroes_the_counter_and_early_exits_when_already_zero()
    {
        var (state, _) = NewState();

        state.BeginTurn();
        state.BeginTurn();
        Assert.Equal(2, state.Status.TurnIndex);

        state.ResetTurns();
        Assert.Equal(0, state.Status.TurnIndex);

        var afterReset = state.Status;
        state.ResetTurns();                        // 已经是 0：不换引用
        Assert.Same(afterReset, state.Status);
    }

    // 计划没列这条：SetPartial 是 GetCurrentPartialAsync（Task 9）唯一的来源，不钉它等于没测流式那一路。
    [Fact]
    public void SetPartial_swaps_the_reference_and_null_clears_it()
    {
        var (state, _) = NewState();
        var delta = Say("半句");

        state.SetPartial(delta);
        Assert.Same(delta, state.Partial);

        state.SetPartial(null);
        Assert.Null(state.Partial);
        Assert.Empty(state.Messages);              // partial 不进定稿列表
    }

    [Fact]
    public void New_setters_replace_the_status_snapshot_copy_on_write()
    {
        var events = new EventDispatcher("k");
        var state = new SessionState("k", events);
        var before = state.Status;

        state.SetModelScope(new[] { new ModelRef("p", "m") });
        state.SetActiveToolNames(new[] { "a", "b" });
        state.SetCurrentTool("a");

        Assert.Empty(before.ModelScope);
        Assert.Empty(before.ActiveToolNames);
        Assert.Null(before.CurrentTool);

        Assert.Equal(new[] { new ModelRef("p", "m") }, state.Status.ModelScope);
        Assert.Equal(new[] { "a", "b" }, state.Status.ActiveToolNames);
        Assert.Equal("a", state.Status.CurrentTool);

        state.SetCurrentTool(null);
        Assert.Null(state.Status.CurrentTool);
        Assert.Throws<ArgumentNullException>(() => state.SetModelScope(null!));
        Assert.Throws<ArgumentNullException>(() => state.SetActiveToolNames(null!));
    }

    // Fix round 1/5：SessionState 有两个写者——loop 线程（SetPhase / BeginTurn / AddUsage …）与主线程（入队后刷
    // SetQueueState，AgentLoop.Enqueue）。每个 setter 都是「读旧快照 → with → 写回」；不加锁时两线程各持一份旧快照各自
    // 写回，后写者的旧字段会盖掉先写者的新值（丢更新，例如 UI 看见 Phase 从 Thinking 退回 Idle）。
    // 注意：单核调度下两个线程可能没有真正重叠，这条并发用例可能存活（与 Task 1 的并发测试同一条已知局限）；
    // 多核上未加锁版本几乎必红。断言不许削弱。
    [Fact]
    public async Task Concurrent_setters_do_not_lose_each_others_fields()
    {
        var (state, _) = NewState();
        var policy = new QueuePolicy();
        const int rounds = 2000;

        // 线程 A 只写「模型 + 错误」两个字段（跨 2000 轮反复重写，保证不是一次性写入）。
        var threadA = Task.Run(() =>
        {
            for (var i = 0; i < rounds; i++)
            {
                state.SetLastUsedModel("model-a");
                state.SetError("e");
            }
        });

        // 线程 B 只写「队列 + 阶段」两组字段（每轮都 Thinking → Idle 两次真实迁移）。
        var threadB = Task.Run(() =>
        {
            for (var i = 0; i < rounds; i++)
            {
                state.SetQueueState(policy, 1);
                state.SetPhase(AgentPhase.Thinking);
                state.SetPhase(AgentPhase.Idle);
            }
        });

        await Task.WhenAll(threadA, threadB);

        var status = state.Status;
        Assert.Equal("model-a", status.LastUsedModel);      // A 写的字段没被 B 的旧快照盖掉
        Assert.Equal("e", status.LastError);
        Assert.Equal(1, status.PendingMessageCount);        // B 写的字段没被 A 的旧快照盖掉
        Assert.Equal(policy, status.QueuePolicy);
    }

    [Fact]
    public void Context_tokens_setter_derives_percent_and_model_change_recomputes_it()
    {
        var state = new SessionState("k", new EventDispatcher("k"));
        state.SetModel("m1", "p", 1000);
        state.SetContextTokens(250);
        Assert.Equal(250, state.Status.ContextTokens);
        Assert.Equal(25, state.Status.ContextPercent);

        state.SetModel("m2", "p", 2000);
        // brief 此处写 500，与同行的"不变"注释、以及下一行 250*100/2000=12 的分子（250）矛盾：
        // SetModel 只重算 ContextPercent、不碰 ContextTokens，按契约取 250（task-5-report §五 记录）。
        Assert.Equal(250, state.Status.ContextTokens);   // 不变
        Assert.Equal(12, state.Status.ContextPercent);   // 250*100/2000 = 12

        state.SetContextTokens(null);
        Assert.Null(state.Status.ContextTokens);
        Assert.Null(state.Status.ContextPercent);

        var noWindow = new SessionState("k", new EventDispatcher("k"));
        noWindow.SetContextTokens(10);
        Assert.Equal(10, noWindow.Status.ContextTokens);
        Assert.Null(noWindow.Status.ContextPercent);      // window == 0 → null

        var same = state.Status;
        state.SetContextTokens(null);                     // 同值早退
        Assert.Same(same, state.Status);
    }

    [Fact]
    public void Auto_compaction_is_compacting_and_resource_error_count_setters_replace_the_snapshot()
    {
        var state = new SessionState("k", new EventDispatcher("k"));
        Assert.False(state.Status.AutoCompactionEnabled);
        Assert.True(state.Status.IsIdle);

        state.SetAutoCompactionEnabled(true);
        Assert.True(state.Status.AutoCompactionEnabled);

        state.SetIsCompacting(true);
        Assert.True(state.Status.IsCompacting);
        Assert.False(state.Status.IsIdle);                // IsIdle 派生读 IsCompacting
        state.SetIsCompacting(false);
        Assert.True(state.Status.IsIdle);

        state.SetResourceErrorCount(3);
        Assert.Equal(3, state.Status.ResourceErrorCount);
    }

    [Fact]
    public void Pending_write_and_unresolved_quarantine_setters_replace_snapshot_and_skip_same_value()
    {
        var (state, _) = NewState();
        Assert.True(state.Status.IsIdle);

        state.SetPendingWriteCount(2);
        Assert.Equal(2, state.Status.PendingWriteCount);
        Assert.True(state.Status.IsIdle);                    // PendingWriteCount 不参与 IsIdle（只有未裁决隔离才影响）
        var afterPending = state.Status;
        state.SetPendingWriteCount(2);                       // 同值早退：不换引用
        Assert.Same(afterPending, state.Status);

        state.SetUnresolvedQuarantineCount(1);
        Assert.Equal(1, state.Status.UnresolvedQuarantineCount);
        Assert.True(state.Status.HasUnresolvedQuarantine);
        Assert.False(state.Status.IsIdle);                   // 有未裁决隔离 → 不算空闲（23 §七）
        var afterQuarantine = state.Status;
        state.SetUnresolvedQuarantineCount(1);               // 同值早退：不换引用
        Assert.Same(afterQuarantine, state.Status);

        state.SetUnresolvedQuarantineCount(0);
        Assert.False(state.Status.HasUnresolvedQuarantine);
        Assert.True(state.Status.IsIdle);
        Assert.Equal(2, state.Status.PendingWriteCount);     // 只动自己的字段
    }

    /// <summary>P5.8 Task 7：<c>PendingMessageCount = 队列积压 + PendingInjectedCount</c>；两个 setter 都重算并支持同值早退。</summary>
    [Fact]
    public void PendingMessageCount_composes_queue_and_pending_injected_counts()
    {
        var (state, _) = NewState();
        var policy = new QueuePolicy(QueueMode.All, QueueMode.All);

        Assert.Equal(0, state.Status.PendingMessageCount);
        Assert.Equal(0, state.Status.PendingInjectedCount);

        state.SetQueueState(policy, 2);
        Assert.Equal(2, state.Status.PendingMessageCount);
        Assert.Equal(0, state.Status.PendingInjectedCount);

        state.SetPendingInjectedCount(3);
        Assert.Equal(3, state.Status.PendingInjectedCount);
        Assert.Equal(5, state.Status.PendingMessageCount);
        Assert.False(state.Status.IsIdle);

        var afterInjected = state.Status;
        state.SetPendingInjectedCount(3);                    // 同值早退：不换引用
        Assert.Same(afterInjected, state.Status);

        state.SetQueueState(policy, 1);                     // 队列变 → 重算 1 + 3
        Assert.Equal(4, state.Status.PendingMessageCount);
        Assert.Equal(3, state.Status.PendingInjectedCount);

        state.SetPendingInjectedCount(0);
        Assert.Equal(1, state.Status.PendingMessageCount);
        Assert.Equal(0, state.Status.PendingInjectedCount);

        var afterZero = state.Status;
        state.SetPendingInjectedCount(0);
        Assert.Same(afterZero, state.Status);

        state.SetQueueState(policy, 0);
        Assert.Equal(0, state.Status.PendingMessageCount);
        Assert.True(state.Status.IsIdle);
    }

    [Fact]
    public void SetRetryState_sets_and_clears_with_same_value_early_return()
    {
        var (state, _) = NewState();

        state.SetRetryState(true, 2, 12345L);
        var set = state.Status;
        Assert.True(set.IsRetrying);
        Assert.Equal(2, set.RetryAttempt);
        Assert.Equal(12345L, set.NextRetryAtTicks);
        Assert.False(set.IsIdle);                            // 重试中不算空闲

        state.SetRetryState(true, 2, 12345L);                // 同值早退：不换引用
        Assert.Same(set, state.Status);

        state.SetRetryState(true, 2, null);                  // 退避结束：NextRetryAtTicks 清空，仍 IsRetrying
        Assert.True(state.Status.IsRetrying);
        Assert.Equal(2, state.Status.RetryAttempt);
        Assert.Null(state.Status.NextRetryAtTicks);

        state.SetRetryState(false, 0, null);                 // 终态清零
        Assert.False(state.Status.IsRetrying);
        Assert.Equal(0, state.Status.RetryAttempt);
        Assert.Null(state.Status.NextRetryAtTicks);
        Assert.True(state.Status.IsIdle);
    }

    [Fact]
    public void SetAutoRetryEnabled_toggles_with_same_value_early_return()
    {
        var (state, _) = NewState();
        Assert.False(state.Status.AutoRetryEnabled);

        state.SetAutoRetryEnabled(true);
        Assert.True(state.Status.AutoRetryEnabled);
        var snap = state.Status;
        state.SetAutoRetryEnabled(true);                     // 同值早退
        Assert.Same(snap, state.Status);

        state.SetAutoRetryEnabled(false);
        Assert.False(state.Status.AutoRetryEnabled);
    }

    [Fact]
    public void SetConsecutiveFailures_sets_with_same_value_early_return()
    {
        var (state, _) = NewState();

        state.SetConsecutiveFailures(2);
        Assert.Equal(2, state.Status.ConsecutiveFailures);
        var snap = state.Status;
        state.SetConsecutiveFailures(2);                     // 同值早退
        Assert.Same(snap, state.Status);

        state.SetConsecutiveFailures(0);
        Assert.Equal(0, state.Status.ConsecutiveFailures);
    }

    [Fact]
    public void SetCacheWarmingStatus_sets_with_same_value_early_return_and_does_not_affect_is_idle()
    {
        var (state, _) = NewState();
        Assert.Null(state.Status.CacheWarming);

        var inactive = new CacheWarmingStatus(CacheWarmingState.Inactive, "waiting for first request", null, null, false);
        state.SetCacheWarmingStatus(inactive);
        Assert.Same(inactive, state.Status.CacheWarming);
        Assert.True(state.Status.IsIdle);                    // 预热状态不参与 IsIdle（spec §7.2-14）
        var snap = state.Status;

        state.SetCacheWarmingStatus(new CacheWarmingStatus(CacheWarmingState.Inactive, "waiting for first request", null, null, false));
        Assert.Same(snap, state.Status);                     // 结构相等 → 同值早退（不换引用）

        var scheduled = new CacheWarmingStatus(
            CacheWarmingState.Scheduled, null, 123456L,
            new CacheWarmingDecision(CacheWarmingPhase.Streaming, 0.01m, 0.5m, 1f, 0.49m, true, CacheWarmingAction.Warm),
            true);
        state.SetCacheWarmingStatus(scheduled);
        Assert.Same(scheduled, state.Status.CacheWarming);
        Assert.NotSame(snap, state.Status);

        state.SetCacheWarmingStatus(null);
        Assert.Null(state.Status.CacheWarming);
    }

    [Fact]
    public void SetWorldGeneration_same_value_keeps_status_reference_and_heartbeat()
    {
        var (s, events) = NewState();
        var got = new List<AgentSessionEvent>();
        using var _ = events.Subscribe(got.Add, kinds: null);

        s.SetWorldGeneration(7);
        Assert.Equal(7, s.Status.WorldGeneration);
        var status = s.Status;
        var hb = status.LastHeartbeatTicks;
        s.SetWorldGeneration(7);
        Assert.Same(status, s.Status);
        Assert.Equal(hb, s.Status.LastHeartbeatTicks);
        s.SetWorldGeneration(8);
        Assert.NotSame(status, s.Status);
        Assert.Equal(8, s.Status.WorldGeneration);
        Assert.Equal(hb, s.Status.LastHeartbeatTicks);      // 换值也不碰心跳（与 SetPhase 分开）
        Assert.Equal(0, events.Count);                     // 不发事件
        Assert.Empty(got);
    }

    [Fact]
    public void Beat_advances_last_heartbeat_ticks()
    {
        var (state, _) = NewState();
        Assert.Equal(0, state.Status.LastHeartbeatTicks);

        state.Beat();
        var first = state.Status.LastHeartbeatTicks;
        Assert.True(first > 0);

        state.Beat();
        Assert.True(state.Status.LastHeartbeatTicks > first);
    }

    private static (SessionState State, EventDispatcher Events) NewState()
    {
        var events = new EventDispatcher(Key);
        return (new SessionState(Key, events), events);
    }

    private static UserMessage Say(string text)
        => new UserMessage { Timestamp = 1, Content = MessageContent.From(text) };
}
