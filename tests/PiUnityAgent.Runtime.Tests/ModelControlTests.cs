using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Providers;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Tools;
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
/// <para><b>T14–T23 只测控制器本身</b>：不经过 <c>AgentLoop</c> 的 <c>_gate</c>（那是 Task 11 的接线），
/// 所以「空闲 / run 中」由测试直接选 <c>Set*Now</c> / <c>Set*Queued</c> 来表达。</para>
/// <para><b>T16 / T24–T27 是 Task 11 的接线集成测试</b>：真装 <see cref="AgentLoop"/>，用 gated 工具把 run 卡在中段
/// （此时 <c>_gate</c> 在 run 手里 → <c>SetModel</c> 走 Queued），再在 <c>PrepareNextTurn</c> 的轮次边界观察应用结果。
/// 端口用 <see cref="RecordingModelPort"/> 包文件内私有的 <see cref="MultiModelPort"/>（可解析 a / b / c 三个模型）。</para>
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

    // ———— Task 11：AgentLoop 模型接线（④ 解析链 / 控制槽 / StreamFn 参数 / PrepareNextTurn）————

    /// <summary>文件内私有的模型端口：可解析 <c>a</c> / <c>b</c> / <c>c</c>，流走 <see cref="FauxProvider"/>。</summary>
    private sealed class MultiModelPort : IModelPort
    {
        private readonly FauxProvider _faux;
        private readonly Dictionary<string, Model> _models = new Dictionary<string, Model>(StringComparer.Ordinal);

        internal MultiModelPort(FauxProvider faux, params string[] ids)
        {
            _faux = faux;
            foreach (var id in ids)
            {
                _models[id] = new Model
                {
                    Id = id,
                    Name = "Model " + id,
                    Api = "faux",
                    Provider = "p",
                    BaseUrl = "http://localhost:0",
                    ContextWindow = 128_000,
                    MaxTokens = 4096,
                    Reasoning = false,
                };
            }
        }

        public Model? Resolve(ModelRef? preferred)
        {
            if (preferred is not ModelRef wanted) return null;
            if (wanted.Provider != "p") return null;
            return _models.TryGetValue(wanted.ModelId, out var model) ? model : null;
        }

        public StreamFn Stream => _faux.Provider.Stream;
    }

    /// <summary>会卡住的工具：<see cref="ExecuteAsync"/> 完成 <c>started</c> 后等 <c>release</c>（把 run 固定在「持门」状态）。</summary>
    private sealed class GateTool : ITool
    {
        private readonly TaskCompletionSource<bool> _started;
        private readonly Task _release;

        internal GateTool(string name, TaskCompletionSource<bool> started, Task release)
        {
            Name = name;
            _started = started;
            _release = release;
        }

        public string Name { get; }
        public string Description => string.Empty;
        public JsonObject Parameters { get; } = new JsonObject { ["type"] = "object" };
        public SideEffectKind SideEffect => SideEffectKind.Idempotent;
        public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;

        public JsonNode? PrepareArguments(JsonObject raw) => null;

        public async Task<AgentToolResult> ExecuteAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
        {
            _started.TrySetResult(true);
            await _release.ConfigureAwait(false);
            return new AgentToolResult
            {
                Content = new ContentBlock[] { new TextContent { Text = "gate-done" } },
            };
        }
    }

    /// <summary>装一个带 <see cref="GateTool"/> 的 loop：第一轮模型调 <c>gate</c> → 卡住 → 测试在持门期间投递控制。</summary>
    /// <remarks><c>OpenToPlayer = ParamMask.All</c>：T25 / T26 的生成参数才不会被 mask 过滤掉。</remarks>
    private static (AgentLoop Loop, SessionFacts Facts, EventDispatcher Events, SessionState State,
                    RecordingModelPort Port, FauxProvider Faux, TaskCompletionSource<bool> Started, TaskCompletionSource<bool> Release)
        CreateGatedLoop(RestorePolicy restore = RestorePolicy.Fallback)
    {
        var faux = new FauxProvider();
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new GateTool("gate", started, release.Task);
        var inner = new MultiModelPort(faux, "a", "b", "c");
        var port = new RecordingModelPort(inner);
        var facts = SessionFacts.Create(null, "w1", "k", null);
        var events = new EventDispatcher("k");
        var state = new SessionState("k", events);
        var tools = new ToolRegistry(Array.Empty<ITool>(), new ITool[] { gate }, facts, state, events, Array.Empty<IToolGuard>(), "k");
        var options = new AgentSessionOptions("k", "sys", Array.Empty<ITool>())
        {
            Model = new ModelOptions
            {
                Default = new ModelRef("p", "a"),
                OpenToPlayer = ParamMask.All,
                Restore = restore,
            },
        };
        var loop = new AgentLoop(facts, new ContextAssembler(facts, null), tools, Array.Empty<IToolGuard>(),
            options, new TestHost(), events, port, state);
        return (loop, facts, events, state, port, faux, started, release);
    }

    /// <summary>「调 gate 工具 → 最终文本」的两轮响应。</summary>
    private static FauxResponseStep[] GateThen(string finalText)
        => new[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage(Faux.ToolCall("gate", new JsonObject(), "call-gate"), StopReason.ToolUse)),
            new FauxResponseStep.Response(Faux.AssistantMessage(finalText)),
        };

    /// <summary>把事件队列排空（<c>Drain</c> 单次上限 64；订阅者已挂在 <c>events</c> 上）。</summary>
    private static void DrainAll(EventDispatcher events)
    {
        while (events.Drain(64) > 0)
        {
        }
    }

    // —— T16 ——

    [Fact]
    public async Task SetModel_queued_mid_run_applies_at_the_next_request()
    {
        var (loop, facts, events, state, port, faux, started, release) = CreateGatedLoop();
        faux.SetResponses(GateThen("done"));
        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, null);

        var run = loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // run 持门 → 不能立刻生效 → 进槽
        var outcome = loop.SetModel(new ModelRef("p", "b"));
        Assert.Equal(ModelChangeStatus.Queued, outcome.Status);
        Assert.Equal(new ModelRef("p", "a"), outcome.From);
        Assert.Equal(new ModelRef("p", "b"), outcome.To);
        Assert.Null(outcome.RejectReason);

        release.TrySetResult(true);
        var result = await run.WaitAsync(TimeSpan.FromSeconds(10));
        DrainAll(events);

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal("done", result.FinalText);

        // 第一个请求用 a，边界（PrepareNextTurn）应用后第二个请求用 b
        Assert.Equal(2, port.Calls.Count);
        Assert.Equal("a", port.Calls[0].Model.Id);
        Assert.Equal("b", port.Calls[1].Model.Id);

        // 恰一条 model_change，且是 b
        var modelEntry = Assert.Single(facts.Index.Path.OfType<ModelChangeEntry>());
        Assert.Equal("p", modelEntry.Provider);
        Assert.Equal("b", modelEntry.ModelId);

        // 恰一条 ModelChanged（From = a / To = b），且应用先于第二轮 TurnStart
        var changedEvent = Assert.Single(seen, e => e.Kind == AgentSessionEventKind.ModelChanged);
        var payload = Assert.IsType<ModelChangedPayload>(changedEvent.Payload);
        Assert.Equal(new ModelRef("p", "a"), payload.From);
        Assert.Equal(new ModelRef("p", "b"), payload.To);

        var turnStarts = seen.Where(e => e.Kind == AgentSessionEventKind.TurnStarted).ToArray();
        Assert.Equal(2, turnStarts.Length);
        Assert.Equal(new ModelRef("p", "a"), Assert.IsType<TurnStartedPayload>(turnStarts[0].Payload).Model);
        Assert.Equal(new ModelRef("p", "b"), Assert.IsType<TurnStartedPayload>(turnStarts[1].Payload).Model);
        Assert.True(changedEvent.Seq < turnStarts[1].Seq);

        Assert.Equal("b", state.Status.ModelName);
        Assert.Equal("p", state.Status.ProviderName);
    }

    // —— T24 ——

    [Fact]
    public async Task Command_slot_applies_before_steer_on_the_turn_boundary()
    {
        var (loop, facts, events, state, port, faux, started, release) = CreateGatedLoop();
        faux.SetResponses(GateThen("done"));
        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, null);

        var run = loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // 卡住期间：命令槽（换模型）+ 队列槽（steer）同时投递
        Assert.Equal(ModelChangeStatus.Queued, loop.SetModel(new ModelRef("p", "b")).Status);
        Assert.Equal(EnqueueDisposition.Queued, loop.Enqueue(new UserTrigger("steer-msg"), QueueSlot.Steer));

        release.TrySetResult(true);
        var result = await run.WaitAsync(TimeSpan.FromSeconds(10));
        DrainAll(events);

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal(2, port.Calls.Count);
        Assert.Equal("b", port.Calls[1].Model.Id);

        // 第二个请求的 transcript 里有 steer 消息（它在边界之后、下一次请求之前并入上下文）
        Assert.Contains(
            port.Transcripts[1].OfType<UserMessage>(),
            m => m.Content is MessageContent.Text text && text.Value == "steer-msg");

        // 命令槽在第二轮 TurnStart 之前应用（PrepareNextTurn 先于 TurnStart）
        var changedEvent = Assert.Single(seen, e => e.Kind == AgentSessionEventKind.ModelChanged);
        Assert.Equal(new ModelRef("p", "b"), Assert.IsType<ModelChangedPayload>(changedEvent.Payload).To);
        var turnStarts = seen.Where(e => e.Kind == AgentSessionEventKind.TurnStarted).ToArray();
        Assert.Equal(2, turnStarts.Length);
        Assert.Equal(new ModelRef("p", "b"), Assert.IsType<TurnStartedPayload>(turnStarts[1].Payload).Model);
        Assert.True(changedEvent.Seq < turnStarts[1].Seq);

        // 会话索引：model_change（边界应用写的）与 steer 消息都落了 entry
        var path = facts.Index.Path;
        Assert.Contains(path, e => e is ModelChangeEntry m && m.ModelId == "b");
        Assert.Contains(path.OfType<MessageEntry>(), e => e.Message is UserMessage u
            && u.Content is MessageContent.Text t && t.Value == "steer-msg");
        Assert.Equal("b", state.Status.ModelName);
    }

    // —— T25 ——

    [Fact]
    public async Task GenerationParams_land_in_StreamOptions()
    {
        var (loop, _, _, _, port, faux, _, _) = CreateGatedLoop();
        faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("ok")) });

        var effective = loop.SetGenerationParams(
            new GenerationParams(MaxOutputTokens: 100, Temperature: 0.9f, TopP: 0.8f, Stop: new[] { "END" }));
        Assert.Equal(100, effective.MaxOutputTokens);
        Assert.Equal(0.9f, effective.Temperature);
        Assert.Equal(0.8f, effective.TopP);
        Assert.Equal(new[] { "END" }, effective.Stop);

        var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);

        Assert.Equal(RunStatus.Completed, result.Status);
        var options = Assert.IsType<SimpleStreamOptions>(Assert.Single(port.Calls).Options);
        Assert.Equal(100, options.MaxTokens);
        Assert.Equal((double)0.9f, options.Temperature);
        var sampling = Assert.IsType<JsonObject>(options.SamplingParams);
        Assert.Equal((double)0.8f, sampling["top_p"]!.GetValue<double>());
        var stop = Assert.IsType<JsonArray>(sampling["stop"]);
        Assert.Equal("END", Assert.Single(stop)!.GetValue<string>());
    }

    // —— T26 ——

    [Fact]
    public async Task GenerationParams_queued_mid_run_apply_at_the_next_request()
    {
        var (loop, _, _, _, port, faux, started, release) = CreateGatedLoop();
        faux.SetResponses(GateThen("done"));

        var run = loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var queued = loop.SetGenerationParams(new GenerationParams(MaxOutputTokens: 321));
        Assert.Equal(321, queued.MaxOutputTokens);

        release.TrySetResult(true);
        var result = await run.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal(2, port.Calls.Count);
        Assert.Null(Assert.IsType<SimpleStreamOptions>(port.Calls[0].Options).MaxTokens);
        Assert.Equal(321, Assert.IsType<SimpleStreamOptions>(port.Calls[1].Options).MaxTokens);
    }

    // —— T27 ——

    [Fact]
    public async Task RestorePolicy_strict_throws_and_fallback_uses_default()
    {
        // Strict：分支里的 gone/x 解析不出 → 抛（不是 RunResult.Failed）
        {
            var (loop, facts, _, _, port, faux, _, _) = CreateGatedLoop(RestorePolicy.Strict);
            await facts.AppendAsync(new ModelChangeEntry { Provider = "gone", ModelId = "x" }, CancellationToken.None);
            faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("never")) });

            var error = await Assert.ThrowsAsync<InvalidOperationException>(
                () => loop.RunAsync(new UserTrigger("hi"), CancellationToken.None));

            Assert.Equal("原模型不可用（RestorePolicy.Strict）", error.Message);
            Assert.Empty(port.Calls);
        }

        // Fallback：分支里的 gone/x 解析不出 → 退回 options.Model.Default（p/a）并跑完
        {
            var (loop, facts, _, _, port, faux, _, _) = CreateGatedLoop(RestorePolicy.Fallback);
            await facts.AppendAsync(new ModelChangeEntry { Provider = "gone", ModelId = "x" }, CancellationToken.None);
            faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("ok")) });

            var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);

            Assert.Equal(RunStatus.Completed, result.Status);
            Assert.Equal("ok", result.FinalText);
            Assert.Equal("a", Assert.Single(port.Calls).Model.Id);
        }
    }

    // —— 终审 Important 2：run 启动处 ApplyPendingAsync 必须先于 Projector.Project（AgentLoop.cs:398 vs :401）——

    [Fact]
    public async Task Pending_model_change_left_by_a_single_turn_run_applies_before_projection_on_the_next_run()
    {
        var faux = new FauxProvider();
        var port = new RecordingModelPort(new MultiModelPort(faux, "a", "b", "c"));
        var facts = SessionFacts.Create(null, "w1", "k", null);
        var events = new EventDispatcher("k");
        var state = new SessionState("k", events);
        var tools = new ToolRegistry(Array.Empty<ITool>(), Array.Empty<ITool>(), facts, state, events,
            Array.Empty<IToolGuard>(), "k");
        var options = new AgentSessionOptions("k", "sys", Array.Empty<ITool>())
        {
            Model = new ModelOptions { Default = new ModelRef("p", "a") },
        };
        var loop = new AgentLoop(facts, new ContextAssembler(facts, null), tools, Array.Empty<IToolGuard>(),
            options, new TestHost(), events, port, state);

        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        faux.SetResponses(new FauxResponseStep[]
        {
            // Factory 卡住响应：此时 run 在跑（持门）→ SetModel 只能进槽。
            new FauxResponseStep.Factory(async (_, _, _, _) =>
            {
                entered.TrySetResult(true);
                await release.Task.ConfigureAwait(false);
                return Faux.AssistantMessage("first-done");
            }),
            new FauxResponseStep.Response(Faux.AssistantMessage("second-done")),
        });

        // 第一轮：单轮文本回复。应答在流中被挂起时 SetModel 返回 Queued；放行后 run 收尾，
        // 不再经过 PrepareNextTurn → 控制留在槽里（不落 model_change entry）。
        var run1 = loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var queued = loop.SetModel(new ModelRef("p", "b"));
        Assert.Equal(ModelChangeStatus.Queued, queued.Status);
        Assert.Equal(new ModelRef("p", "a"), queued.From);
        Assert.Equal(new ModelRef("p", "b"), queued.To);

        release.TrySetResult(true);
        var result1 = await run1.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(RunStatus.Completed, result1.Status);
        Assert.Equal("first-done", result1.FinalText);
        Assert.Empty(facts.Index.Path.OfType<ModelChangeEntry>());
        Assert.Equal("a", Assert.Single(port.Calls).Model.Id);

        DrainAll(events);   // 清掉第一轮的事件，第二轮的 TurnStarted 才数得清

        // 第二轮：启动时 ApplyPendingAsync 先于投影把 model_change 写进索引 → 投影出 p/b →
        // ④ 解析到 b，首个请求与首个 TurnStarted 都是 b。把 :398 挪到 :401 之后 → 这里拿到 a（红）。
        var seen = new List<AgentSessionEvent>();
        using var sub = events.Subscribe(seen.Add, null);
        var result2 = await loop.RunAsync(new UserTrigger("again"), CancellationToken.None);
        DrainAll(events);

        Assert.Equal(RunStatus.Completed, result2.Status);
        Assert.Equal("second-done", result2.FinalText);
        Assert.Equal(2, port.Calls.Count);
        Assert.Equal("a", port.Calls[0].Model.Id);
        Assert.Equal("b", port.Calls[1].Model.Id);

        var firstTurnStarted = seen.First(e => e.Kind == AgentSessionEventKind.TurnStarted);
        Assert.Equal(new ModelRef("p", "b"), Assert.IsType<TurnStartedPayload>(firstTurnStarted.Payload).Model);

        var modelEntry = Assert.Single(facts.Index.Path.OfType<ModelChangeEntry>());
        Assert.Equal("p", modelEntry.Provider);
        Assert.Equal("b", modelEntry.ModelId);
    }

    [Fact]
    public void ResolveCurrentModel_and_SyncBranch_keep_or_replace_the_branch_model()
    {
        var faux = new FauxProvider();
        var port = new FauxModelPort(faux);
        var facts = SessionFacts.Create(null, "w", "k", null);
        var events = new EventDispatcher("k");
        var state = new SessionState("k", events);
        var options = new AgentSessionOptions("k", "sys", Array.Empty<ITool>());
        var controller = new ModelController(facts, state, events, options, port);

        Assert.Equal(Faux.DefaultModelId, controller.ResolveCurrentModel()!.Id);   // _current null → Resolve(null)

        controller.SyncBranch(ThinkingLevel.High, new ModelRef("faux", "faux-1"));
        Assert.Equal(ThinkingLevel.High, controller.EffectiveThinking);
        Assert.Equal("faux-1", controller.ResolveCurrentModel()!.Id);

        controller.SyncBranch(ThinkingLevel.Low, null);        // null 保留原值
        Assert.Equal(ThinkingLevel.Low, controller.EffectiveThinking);
        Assert.Equal("faux-1", controller.ResolveCurrentModel()!.Id);
    }
}
