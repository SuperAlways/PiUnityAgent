using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Providers;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Host;
using PiUnityAgent.Runtime.Host.Assembly;
using PiUnityAgent.Runtime.Types;
using Xunit;

namespace PiUnityAgent.Runtime.Tests;

/// <summary><see cref="ModelController"/>：模型控制五成员 + 三槽 + 边界应用（spec §4.6 / §4.7）。</summary>
/// <remarks>
/// <para><b>只测控制器本身</b>：不经过 <c>AgentLoop</c> 的 <c>_gate</c>（那是 Task 11 的接线），
/// 所以「空闲 / run 中」由测试直接选 <c>Set*Now</c> / <c>Set*Queued</c> 来表达。</para>
/// <para><b>端口用文件内私有的 <see cref="StubModelPort"/></b>：按 ModelId 查字典，<c>Fail</c> 翻转「解析不出」；
/// 凭据那条用生产 <see cref="ModelRuntime"/> + <see cref="NoEnvAuthContext"/>（不依赖本机环境变量）。</para>
/// </remarks>
public sealed class ModelControlTests
{
    private static readonly ModelRef M1 = new("p", "m1");
    private static readonly ModelRef M2 = new("p", "m2");
    private static readonly ModelRef M3 = new("p", "m3");

    /// <summary>最小的 <see cref="Model"/> 工厂：只填断言关心的字段。</summary>
    private static Model MakeModel(
        string id,
        string provider = "p",
        bool reasoning = true,
        IReadOnlyDictionary<ModelThinkingLevel, string?>? map = null,
        int contextWindow = 128_000)
        => new()
        {
            Id = id,
            Name = "Model " + id,
            Api = "openai-completions",
            Provider = provider,
            BaseUrl = "https://p.test/v1",
            ContextWindow = contextWindow,
            MaxTokens = 4096,
            Reasoning = reasoning,
            ThinkingLevelMap = map,
        };

    private static AgentSessionOptions Options(ModelOptions? model = null)
        => new("k", "sys", Array.Empty<ITool>()) { Model = model };

    private static (ModelController Ctl, SessionFacts Facts, SessionState State, EventDispatcher Events)
        NewController(IModelPort? models, AgentSessionOptions? options = null, ISessionStore? store = null)
    {
        var facts = SessionFacts.Create(store, "w1", "k", null);
        var events = new EventDispatcher("k");
        var state = new SessionState("k", events);
        var opts = options ?? new AgentSessionOptions("k", "sys", Array.Empty<ITool>());
        return (new ModelController(facts, state, events, opts, models), facts, state, events);
    }

    /// <summary>文件内私有的模型端口：按 ModelId 查字典；<c>Fail</c> 翻转后一律解析不出。</summary>
    private sealed class StubModelPort : IModelPort
    {
        private readonly Dictionary<string, Model> _models;
        private readonly FauxProvider _faux = new FauxProvider();

        internal StubModelPort(Dictionary<string, Model> models) => _models = models;

        internal StubModelPort(params Model[] models)
            : this(new Dictionary<string, Model>(StringComparer.Ordinal))
        {
            foreach (var model in models) _models[model.Id] = model;
        }

        /// <summary><c>true</c> = 解析恒返 <c>null</c>（模拟「目录里没有 / 没凭据」）。</summary>
        internal bool Fail { get; set; }

        public Model? Resolve(ModelRef? preferred)
        {
            if (Fail || preferred is null) return null;
            return _models.TryGetValue(preferred.Value.ModelId, out var model) ? model : null;
        }

        public StreamFn Stream => _faux.Provider.Stream;
    }

    // —— T14 ——

    [Fact]
    public void SetModel_AppliedNow_writes_model_change_and_publishes_events()
    {
        var port = new StubModelPort(
            MakeModel("m1", reasoning: false),
            MakeModel("m2", reasoning: false, contextWindow: 64_000));
        var options = Options(new ModelOptions { Default = M1 });
        var (ctl, facts, state, events) = NewController(port, options);
        ctl.SyncResolved(port.Resolve(M1)!);   // 模拟上一轮 ④ 解析成功

        var seen = new List<AgentSessionEvent>();
        using var _ = events.Subscribe(seen.Add, null);

        var outcome = ctl.SetModelNow(M2);

        Assert.Equal(ModelChangeStatus.AppliedNow, outcome.Status);
        Assert.Equal(M1, outcome.From);
        Assert.Equal(M2, outcome.To);
        Assert.Equal(ThinkingLevel.Medium, outcome.EffectiveThinkingLevel);
        Assert.Null(outcome.RejectReason);

        var entry = Assert.IsType<ModelChangeEntry>(facts.Index.Path.Last());
        Assert.Equal("p", entry.Provider);
        Assert.Equal("m2", entry.ModelId);

        Assert.Equal(2, events.Drain(64));
        Assert.Collection(
            seen,
            e =>
            {
                Assert.Equal(AgentSessionEventKind.ModelChanged, e.Kind);
                var payload = Assert.IsType<ModelChangedPayload>(e.Payload);
                Assert.Equal(M1, payload.From);
                Assert.Equal(M2, payload.To);
                Assert.Equal(ThinkingLevel.Medium, payload.EffectiveThinking);
            },
            e =>
            {
                Assert.Equal(AgentSessionEventKind.EntryAppended, e.Kind);
                var payload = Assert.IsType<EntrySummary>(e.Payload);
                Assert.Equal(entry.Id, payload.EntryId);
                Assert.Equal(EntryKind.ModelChange, payload.Kind);
                Assert.Equal(entry.TimestampUtcTicks, payload.TimestampUtcTicks);
            });

        Assert.Equal("m2", state.Status.ModelName);
        Assert.Equal("p", state.Status.ProviderName);
        Assert.Equal(64_000, state.Status.ContextWindow);
    }

    // —— T15 ——

    [Fact]
    public async Task SetModel_Rejected_for_unknown_no_credentials_scope_and_policy()
    {
        // ① 未知模型
        {
            var port = new StubModelPort(MakeModel("m1"));
            var (ctl, facts, state, events) = NewController(port, Options(new ModelOptions { Default = M1 }));
            ctl.SyncResolved(port.Resolve(M1)!);
            var before = state.Status.ModelName;

            var outcome = ctl.SetModelNow(new ModelRef("p", "nope"));

            AssertRejected(outcome, "model not found or no credentials");
            Assert.Empty(facts.Index.Path);
            Assert.Equal(0, events.Count);
            Assert.Equal(before, state.Status.ModelName);
        }

        // ② 目录里有、但没凭据（NoEnvAuthContext：不依赖本机环境变量）
        {
            var runtime = TestModelRuntime.Create(registerBuiltIns: true);
            var catalog = await runtime.GetModelsAsync("openai", CancellationToken.None);
            var modelRef = catalog.First().Ref;
            var (ctl, facts, state, events) = NewController(runtime);
            var before = state.Status.ModelName;

            var outcome = ctl.SetModelNow(modelRef);

            AssertRejected(outcome, "model not found or no credentials");
            Assert.Empty(facts.Index.Path);
            Assert.Equal(0, events.Count);
            Assert.Equal(before, state.Status.ModelName);
        }

        // ③ scope 外
        {
            var port = new StubModelPort(MakeModel("m1"), MakeModel("m2"));
            var (ctl, facts, state, events) = NewController(port, Options(new ModelOptions { Default = M1 }));
            ctl.SyncResolved(port.Resolve(M1)!);
            ctl.SetModelScope(new[] { M1 });
            var before = state.Status.ModelName;

            var outcome = ctl.SetModelNow(M2);

            AssertRejected(outcome, "model outside ModelScope");
            Assert.Empty(facts.Index.Path);
            Assert.Equal(0, events.Count);
            Assert.Equal(before, state.Status.ModelName);
        }

        // ④ ModelPolicy.Required 锁定 provider
        {
            var port = new StubModelPort(MakeModel("m1"), MakeModel("m3", provider: "q"));
            var (ctl, facts, state, events) = NewController(
                port,
                Options(new ModelOptions { Default = M1, Policy = ModelPolicy.Required }));
            ctl.SyncResolved(port.Resolve(M1)!);
            var before = state.Status.ModelName;

            var outcome = ctl.SetModelNow(new ModelRef("q", "m3"));

            AssertRejected(outcome, "ModelPolicy.Required locks the provider");
            Assert.Empty(facts.Index.Path);
            Assert.Equal(0, events.Count);
            Assert.Equal(before, state.Status.ModelName);
        }

        static void AssertRejected(ModelChangeOutcome outcome, string expectedReason)
        {
            Assert.Equal(ModelChangeStatus.Rejected, outcome.Status);
            Assert.False(string.IsNullOrEmpty(outcome.RejectReason));
            Assert.Equal(expectedReason, outcome.RejectReason);
        }
    }

    // —— T17 ——

    [Fact]
    public async Task SetModel_same_value_is_applied_now_without_an_entry()
    {
        var port = new StubModelPort(MakeModel("m1"));
        var (ctl, facts, state, events) = NewController(port, Options(new ModelOptions { Default = M1 }));
        ctl.SyncResolved(port.Resolve(M1)!);
        var seen = new List<AgentSessionEvent>();
        using var _ = events.Subscribe(seen.Add, null);

        var now = ctl.SetModelNow(M1);

        Assert.Equal(ModelChangeStatus.AppliedNow, now.Status);
        Assert.Equal(M1, now.From);
        Assert.Equal(M1, now.To);
        Assert.Equal(ThinkingLevel.Medium, now.EffectiveThinkingLevel);
        Assert.Null(now.RejectReason);

        // Queued 调用方走同值也是 AppliedNow，不碰槽
        var queued = ctl.SetModelQueued(M1);
        Assert.Equal(ModelChangeStatus.AppliedNow, queued.Status);
        Assert.Equal(M1, queued.From);
        Assert.Equal(M1, queued.To);

        Assert.Empty(facts.Index.Path);
        Assert.Equal(0, events.Count);
        Assert.Equal(0, events.Drain(64));
        Assert.Empty(seen);

        // 槽是空的：再 apply 什么都没发生
        var pending = await ctl.ApplyPendingAsync();
        Assert.False(pending.Changed);
        Assert.Null(pending.Model);
        Assert.Empty(facts.Index.Path);
    }

    // —— T18 ——

    [Fact]
    public void SetThinkingLevel_clamps_and_records_lowercase_wire()
    {
        var limited = MakeModel("m1", map: new Dictionary<ModelThinkingLevel, string?>
        {
            [ModelThinkingLevel.Minimal] = null,
            [ModelThinkingLevel.Low] = "low",
            [ModelThinkingLevel.Medium] = null,
            [ModelThinkingLevel.High] = "high",
        });
        var port = new StubModelPort(limited);
        var (ctl, facts, state, events) = NewController(port);
        ctl.SyncResolved(limited);
        var seen = new List<AgentSessionEvent>();
        using var _ = events.Subscribe(seen.Add, null);

        var got = ctl.SetThinkingLevelNow(ThinkingLevel.Max);

        Assert.Equal(ThinkingLevel.High, got);
        Assert.Equal(ThinkingLevel.High, state.Status.ThinkingLevel);
        var entry = Assert.IsType<ThinkingLevelChangeEntry>(facts.Index.Path.Last());
        Assert.Equal("high", entry.ThinkingLevel);

        Assert.Equal(2, events.Drain(64));
        Assert.Collection(
            seen,
            e =>
            {
                Assert.Equal(AgentSessionEventKind.ThinkingChanged, e.Kind);
                Assert.Equal(ThinkingLevel.High, Assert.IsType<ThinkingChangedPayload>(e.Payload).Level);
            },
            e =>
            {
                Assert.Equal(AgentSessionEventKind.EntryAppended, e.Kind);
                var payload = Assert.IsType<EntrySummary>(e.Payload);
                Assert.Equal(entry.Id, payload.EntryId);
                Assert.Equal(EntryKind.ThinkingLevelChange, payload.Kind);
            });

        seen.Clear();
        var entriesAfter = facts.Index.Path.Count;

        var again = ctl.SetThinkingLevelNow(ThinkingLevel.High);

        Assert.Equal(ThinkingLevel.High, again);
        Assert.Equal(entriesAfter, facts.Index.Path.Count);
        Assert.Equal(0, events.Count);
        Assert.Equal(0, events.Drain(64));
        Assert.Empty(seen);
    }

    [Fact]
    public void SetThinkingLevel_rejects_undefined_enum_values()
    {
        var (ctl, _, _, _) = NewController(null);

        Assert.Throws<ArgumentOutOfRangeException>(() => ctl.SetThinkingLevelNow((ThinkingLevel)99));
        Assert.Throws<ArgumentOutOfRangeException>(() => ctl.SetThinkingLevelQueued((ThinkingLevel)99));
    }

    // —— T19 ——

    [Fact]
    public void SetThinkingLevel_does_not_clamp_when_model_does_not_support_thinking()
    {
        var plain = MakeModel("m1", reasoning: false);
        var port = new StubModelPort(plain);
        var (ctl, _, state, _) = NewController(port);
        ctl.SyncResolved(plain);

        Assert.Equal(ThinkingLevel.Max, ctl.SetThinkingLevelNow(ThinkingLevel.Max));
        Assert.Equal(ThinkingLevel.Max, state.Status.ThinkingLevel);
        Assert.Empty(ModelMapping.LevelsOf(plain));

        Assert.Equal(
            new[]
            {
                ThinkingLevel.Minimal,
                ThinkingLevel.Low,
                ThinkingLevel.Medium,
                ThinkingLevel.High,
                ThinkingLevel.XHigh,
                ThinkingLevel.Max,
            },
            ctl.GetAvailableThinkingLevels());
    }

    // —— T20 ——

    [Fact]
    public void SetGenerationParams_filters_by_mask_and_null_means_unset()
    {
        var options = Options(new ModelOptions
        {
            Params = new GenerationParams(MaxOutputTokens: 100, Temperature: 0.5f),
            OpenToPlayer = ParamMask.Temperature | ParamMask.TopP,
        });
        var (ctl, _, _, _) = NewController(null, options);

        var got = ctl.SetGenerationParamsNow(new GenerationParams(999, 0.9f, 0.8f, new[] { "END" }));

        Assert.Equal(new GenerationParams(MaxOutputTokens: 100, Temperature: 0.9f, TopP: 0.8f, Stop: null), got);

        Assert.Throws<ArgumentNullException>(() => ctl.SetGenerationParamsNow(null!));
        Assert.Throws<ArgumentNullException>(() => ctl.SetGenerationParamsQueued(null!));

        // mask = None：一个字段都不开放，原样返回基线
        var lockedOptions = Options(new ModelOptions
        {
            Params = new GenerationParams(MaxOutputTokens: 100, Temperature: 0.5f),
            OpenToPlayer = ParamMask.None,
        });
        var (locked, _, _, _) = NewController(null, lockedOptions);

        Assert.Equal(
            new GenerationParams(MaxOutputTokens: 100, Temperature: 0.5f),
            locked.SetGenerationParamsNow(new GenerationParams(999, 0.9f, 0.8f, new[] { "END" })));
    }

    // —— T21 ——

    [Fact]
    public void SetModelScope_is_copied_and_restricts_set_model()
    {
        var port = new StubModelPort(MakeModel("m1"), MakeModel("m2"));
        var (ctl, _, state, _) = NewController(port);
        ctl.SyncResolved(port.Resolve(M1)!);

        var arr = new[] { M1 };
        var got = ctl.SetModelScope(arr);
        arr[0] = M2;

        Assert.Equal(M1, got[0]);
        Assert.Equal(M1, state.Status.ModelScope[0]);

        var outside = ctl.SetModelNow(M2);
        Assert.Equal(ModelChangeStatus.Rejected, outside.Status);
        Assert.Equal("model outside ModelScope", outside.RejectReason);

        Assert.Empty(ctl.SetModelScope(Array.Empty<ModelRef>()));
        Assert.Empty(state.Status.ModelScope);

        var applied = ctl.SetModelNow(M2);
        Assert.Equal(ModelChangeStatus.AppliedNow, applied.Status);
        Assert.Null(applied.RejectReason);

        Assert.Throws<ArgumentNullException>(() => ctl.SetModelScope(null!));
    }

    // —— T22 ——

    [Fact]
    public void GetAvailableThinkingLevels_is_always_six_ordered()
    {
        var (ctl, _, _, _) = NewController(null);

        Assert.Equal(
            new[]
            {
                ThinkingLevel.Minimal,
                ThinkingLevel.Low,
                ThinkingLevel.Medium,
                ThinkingLevel.High,
                ThinkingLevel.XHigh,
                ThinkingLevel.Max,
            },
            ctl.GetAvailableThinkingLevels());
    }

    // —— T23 ——

    [Fact]
    public async Task Queued_controls_keep_only_the_last_and_apply_in_order()
    {
        var port = new StubModelPort(MakeModel("m1"), MakeModel("m2"), MakeModel("m3"));
        var (ctl, facts, state, events) = NewController(
            port,
            Options(new ModelOptions { OpenToPlayer = ParamMask.All }));
        ctl.SyncResolved(port.Resolve(M1)!);
        var seen = new List<AgentSessionEvent>();
        using var _ = events.Subscribe(seen.Add, null);

        var first = ctl.SetModelQueued(M2);
        Assert.Equal(ModelChangeStatus.Queued, first.Status);
        Assert.Equal(M1, first.From);
        Assert.Equal(M2, first.To);
        Assert.Equal(ThinkingLevel.Medium, first.EffectiveThinkingLevel);
        Assert.Null(first.RejectReason);

        Assert.Equal(ModelChangeStatus.Queued, ctl.SetModelQueued(M3).Status);
        ctl.SetGenerationParamsQueued(new GenerationParams(256, 0.7f, 0.6f, new[] { "STOP" }));
        Assert.Equal(ThinkingLevel.Low, ctl.SetThinkingLevelQueued(ThinkingLevel.Low));

        // 排队期间：不写 entry、不发事件、不改状态
        Assert.Empty(facts.Index.Path);
        Assert.Equal(0, events.Count);

        var outcome = await ctl.ApplyPendingAsync();

        Assert.True(outcome.Changed);
        Assert.Equal("m3", outcome.Model!.Id);
        Assert.Equal(ThinkingLevel.Low, outcome.Thinking);

        // Path：model → thinking（固定顺序），只留最后那次模型
        var path = facts.Index.Path;
        Assert.Equal(2, path.Count);
        var modelEntry = Assert.IsType<ModelChangeEntry>(path[0]);
        Assert.Equal("m3", modelEntry.ModelId);
        Assert.Equal("p", modelEntry.Provider);
        Assert.Equal("low", Assert.IsType<ThinkingLevelChangeEntry>(path[1]).ThinkingLevel);

        Assert.Equal(4, events.Drain(64));
        var modelChanged = Assert.Single(seen, e => e.Kind == AgentSessionEventKind.ModelChanged);
        Assert.Equal(M3, Assert.IsType<ModelChangedPayload>(modelChanged.Payload).To);

        Assert.Equal("m3", state.Status.ModelName);
        Assert.Equal(ThinkingLevel.Low, state.Status.ThinkingLevel);
        Assert.Equal(ThinkingLevel.Low, ctl.EffectiveThinking);
    }

    // —— Ruling 3 ① ——

    [Fact]
    public async Task Queued_control_that_cannot_resolve_reports_a_diagnostic_and_consumes_the_slot()
    {
        var port = new StubModelPort(MakeModel("m1"), MakeModel("m2"));
        var (ctl, facts, state, events) = NewController(port);

        Assert.Equal(ModelChangeStatus.AppliedNow, ctl.SetModelNow(M1).Status);
        Assert.Equal(2, events.Count);
        events.Drain(64);                              // 清掉 SetModelNow(M1) 的两条（无订阅者，Drain 返回 0）
        Assert.Equal(0, events.Count);
        Assert.Empty(facts.Diagnostics);

        var queued = ctl.SetModelQueued(M2);
        Assert.Equal(ModelChangeStatus.Queued, queued.Status);
        port.Fail = true;

        var first = await ctl.ApplyPendingAsync();

        Assert.False(first.Changed);
        Assert.Null(first.Model);
        var diagnostic = Assert.Single(facts.Diagnostics);
        Assert.Equal("模型切换未能应用：p/m2", diagnostic.Message);
        Assert.Equal("m1", state.Status.ModelName);
        Assert.Equal(ThinkingLevel.Medium, ctl.EffectiveThinking);
        Assert.Equal("m1", Assert.Single(facts.Index.Path.OfType<ModelChangeEntry>()).ModelId);
        Assert.Equal(0, events.Count);

        // 槽已在第一次被摘掉：恢复 stub 也不会重放
        port.Fail = false;
        var second = await ctl.ApplyPendingAsync();

        Assert.False(second.Changed);
        Assert.Null(second.Model);
        Assert.Single(facts.Diagnostics);
        Assert.Equal("m1", state.Status.ModelName);
        Assert.Equal("m1", Assert.Single(facts.Index.Path.OfType<ModelChangeEntry>()).ModelId);
        Assert.Equal(0, events.Count);
    }

    // —— Ruling 3 ② ——

    [Fact]
    public async Task Pending_control_left_by_an_aborted_run_applies_on_the_next_apply()
    {
        var port = new StubModelPort(MakeModel("m1"), MakeModel("m2"));
        var (ctl, facts, state, events) = NewController(port);
        ctl.SyncResolved(port.Resolve(M1)!);
        var seen = new List<AgentSessionEvent>();
        using var _ = events.Subscribe(seen.Add, null);

        // 模拟 run 中途排队后中止（没走到边界）：只入槽、不 apply
        Assert.Equal(ModelChangeStatus.Queued, ctl.SetModelQueued(M2).Status);
        Assert.Empty(facts.Index.Path);

        var outcome = await ctl.ApplyPendingAsync();

        Assert.True(outcome.Changed);
        Assert.Equal("m2", outcome.Model!.Id);
        var entry = Assert.Single(facts.Index.Path.OfType<ModelChangeEntry>());
        Assert.Equal("m2", entry.ModelId);
        Assert.Equal(2, events.Drain(64));
        var changed = Assert.Single(seen, e => e.Kind == AgentSessionEventKind.ModelChanged);
        var payload = Assert.IsType<ModelChangedPayload>(changed.Payload);
        Assert.Equal(M1, payload.From);
        Assert.Equal(M2, payload.To);
        Assert.Equal("m2", state.Status.ModelName);
        Assert.Equal(ThinkingLevel.Medium, ctl.EffectiveThinking);
    }

    // —— T25 的控制器部分 ——

    [Fact]
    public void ApplyParamsTo_overrides_only_non_null_fields()
    {
        var (ctl, _, _, _) = NewController(null, Options(new ModelOptions { OpenToPlayer = ParamMask.All }));
        ctl.SetGenerationParamsNow(new GenerationParams(100, 0.9f, 0.8f, new[] { "END" }));

        var before = new SimpleStreamOptions { MaxTokens = 5, Temperature = 0.1 };
        var applied = ctl.ApplyParamsTo(before);

        Assert.Equal(100, applied.MaxTokens);
        Assert.Equal((double)0.9f, applied.Temperature);
        var sampling = Assert.IsType<JsonObject>(applied.SamplingParams);
        Assert.Equal((double)0.8f, sampling["top_p"]!.GetValue<double>());
        var stop = Assert.IsType<JsonArray>(sampling["stop"]);
        Assert.Equal("END", Assert.Single(stop)!.GetValue<string>());
        Assert.Equal(5, before.MaxTokens);            // 原 options 不被改

        // 既有 SamplingParams 是深拷再写：调用方手里那份不动
        var callerSampling = new JsonObject { ["keep"] = 1 };
        var withSampling = ctl.ApplyParamsTo(new SimpleStreamOptions { SamplingParams = callerSampling });
        Assert.Null(callerSampling["top_p"]);
        Assert.Null(callerSampling["stop"]);
        Assert.Equal(1, callerSampling["keep"]!.GetValue<int>());
        Assert.NotNull(withSampling.SamplingParams!["top_p"]);

        // 没设置生成参数：原 options 的字段原样保留
        var (plain, _, _, _) = NewController(null);
        var kept = plain.ApplyParamsTo(new SimpleStreamOptions { MaxTokens = 555, Temperature = 0.25 });
        Assert.Equal(555, kept.MaxTokens);
        Assert.Equal(0.25, kept.Temperature);
        Assert.Null(kept.SamplingParams);
    }
}
