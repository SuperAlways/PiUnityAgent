using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Providers;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Agent;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Facts;
using PiUnityAgent.Runtime.Host;
using PiUnityAgent.Runtime.Host.Assembly;
using PiUnityAgent.Runtime.Types;
using Xunit;
using AgentLoop = PiUnityAgent.Runtime.Host.Assembly.AgentLoop;

namespace PiUnityAgent.Runtime.Tests;

file sealed class LeaseProbeTool : ITool
{
    private readonly Func<CancellationToken, Task<AgentToolResult>> _execute;
    internal LeaseProbeTool(string name, Func<CancellationToken, Task<AgentToolResult>> execute) { Name = name; _execute = execute; }
    public string Name { get; }
    public string Description => string.Empty;
    public JsonObject Parameters { get; } = new JsonObject();
    public SideEffectKind SideEffect => SideEffectKind.Idempotent;
    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;
    public JsonNode? PrepareArguments(JsonObject raw) => null;
    public Task<AgentToolResult> ExecuteAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct) => _execute(ct);
}

file sealed class LeaseBlockingTool : ITool
{
    private readonly TaskCompletionSource<bool> _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task Entered => _entered.Task;
    internal void Release() => _release.TrySetResult(true);
    public string Name => "gate";
    public string Description => string.Empty;
    public JsonObject Parameters { get; } = new JsonObject();
    public SideEffectKind SideEffect => SideEffectKind.Idempotent;
    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;
    public JsonNode? PrepareArguments(JsonObject raw) => null;
    public async Task<AgentToolResult> ExecuteAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
    {
        _entered.TrySetResult(true);
        await _release.Task.WaitAsync(ct).ConfigureAwait(false);
        return new AgentToolResult { Content = new ContentBlock[] { new TextContent { Text = "gate-done" } } };
    }
}

public sealed class RegistrationLeaseTests
{
    [Fact]
    public async Task RequireIdleLease_is_exclusive_and_throws_while_a_run_holds_the_gate()
    {
        var tool = new LeaseBlockingTool();
        var (loop, port, _, _) = TestLoop.Create(tools: new ITool[] { tool });
        port.Faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage(Faux.ToolCall("gate", new JsonObject(), "c1"), StopReason.ToolUse)),
            new FauxResponseStep.Response(Faux.AssistantMessage("done")),
        });

        var run = loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        await tool.Entered;
        var busy = Assert.Throws<InvalidOperationException>(() => loop.RequireIdleLease());
        Assert.Equal("会话不空闲：有 run 正在运行", busy.Message);

        var waiting = loop.WaitRegistrationLeaseAsync(CancellationToken.None);
        Assert.False(waiting.IsCompleted);
        tool.Release();
        await run;
        using (await waiting) { }
        using (loop.RequireIdleLease()) { }
    }

    [Fact]
    public async Task WaitRegistrationLeaseAsync_throws_inside_a_run_and_when_closing()
    {
        AgentLoop? loopRef = null;
        Exception? captured = null;
        var tool = new LeaseProbeTool("probe", async ct =>
        {
            try
            {
                using var lease = await loopRef!.WaitRegistrationLeaseAsync(ct);
            }
            catch (Exception ex)
            {
                captured = ex;
            }
            return new AgentToolResult { Content = new ContentBlock[] { new TextContent { Text = "ok" } } };
        });
        var (loop, port, _, _) = TestLoop.Create(tools: new ITool[] { tool });
        loopRef = loop;
        port.Faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage(Faux.ToolCall("probe", new JsonObject(), "c1"), StopReason.ToolUse)),
            new FauxResponseStep.Response(Faux.AssistantMessage("done")),
        });

        await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        var inside = Assert.IsType<InvalidOperationException>(captured);
        Assert.Equal("不能在 run 内注册扩展（门在 run 手里，等门会自锁）", inside.Message);

        loop.BeginClosing();
        var closing = await Assert.ThrowsAsync<InvalidOperationException>(() => loop.WaitRegistrationLeaseAsync(CancellationToken.None));
        Assert.Equal("session is closing", closing.Message);
        Assert.Equal("session is closing", Assert.Throws<InvalidOperationException>(() => loop.RequireIdleLease()).Message);
    }

    [Fact]
    public void Repeat_property_returns_guard_and_Dispose_makes_it_throw_ObjectDisposedException()
    {
        var (loop, _, _, _) = TestLoop.Create();
        Assert.NotNull(loop.Repeat);
        loop.Dispose();
        Assert.Throws<ObjectDisposedException>(() => loop.Repeat);
    }
}

file sealed class StubGuard : IToolGuard
{
    internal StubGuard(string tag = "g", List<string>? calls = null, bool deny = false, string reason = "no")
    { Tag = tag; Calls = calls; Deny = deny; Reason = reason; }
    internal string Tag { get; }
    internal List<string>? Calls { get; }
    internal bool Deny { get; }
    internal string Reason { get; }
    public ValueTask<ToolGuardDecision?> CheckAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
    {
        Calls?.Add(Tag);
        return new ValueTask<ToolGuardDecision?>(Deny ? new ToolGuardDecision { Reason = Reason } : null);
    }
}

file sealed class StubTemplate : IPromptTemplate
{
    internal StubTemplate(string name, string description = "说明", string? hint = null, string sourceId = "prompts/a.md")
    { Name = name; Description = description; ArgumentHint = hint; SourceId = sourceId; }
    public string Name { get; }
    public string Description { get; }
    public string? ArgumentHint { get; }
    public string Content => "模板正文";
    public string SourceId { get; }
}

file sealed class StubSection : IContextSection
{
    internal StubSection(string name, int order, string text) { Name = name; Order = order; _text = text; }
    private readonly string _text;
    public string Name { get; }
    public int Order { get; }
    public bool IsEnabled => true;
    public string Build(IContextSectionContext ctx) => _text;
}

file sealed class StubStrategy : ICompactionStrategy
{
    internal int PlanCalls { get; private set; }
    internal StubStrategy(bool emptyPlan = true) { _emptyPlan = emptyPlan; }
    private readonly bool _emptyPlan;
    public CompactionPlan Plan(CompactionInput input)
    {
        PlanCalls++;
        return _emptyPlan
            ? new CompactionPlan { FirstKeptEntryId = string.Empty }
            : new CompactionPlan { FirstKeptEntryId = input.Window.Count > 0 ? input.Window[0].Id ?? string.Empty : string.Empty };
    }
    public Task<CompactionOutput> SummarizeAsync(CompactionPlan plan, CancellationToken ct) => Task.FromResult(new CompactionOutput());
}

file sealed class StubRepeatPolicy : IExactToolRepeatPolicy
{
    internal StubRepeatPolicy(int advisory = 3, int termination = 5, IReadOnlyCollection<string>? exempt = null)
    { AdvisoryThreshold = advisory; TerminationThreshold = termination; ExemptToolNames = exempt ?? Array.Empty<string>(); }
    public int AdvisoryThreshold { get; }
    public int TerminationThreshold { get; }
    public IReadOnlyCollection<string> ExemptToolNames { get; }
}

file sealed class StubTool : ITool
{
    internal StubTool(string name, string description = "", Func<AgentToolResult>? execute = null, SideEffectKind sideEffect = SideEffectKind.Idempotent)
    { Name = name; Description = description; _execute = execute; SideEffect = sideEffect; }
    private readonly Func<AgentToolResult>? _execute;
    public string Name { get; }
    public string Description { get; }
    public JsonObject Parameters { get; } = new JsonObject { ["type"] = "object" };
    public SideEffectKind SideEffect { get; }
    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;
    public JsonNode? PrepareArguments(JsonObject raw) => null;
    public Task<AgentToolResult> ExecuteAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
        => Task.FromResult(_execute?.Invoke() ?? new AgentToolResult { Content = new ContentBlock[] { new TextContent { Text = "ok" } } });
}

file sealed class StubVirtualModel
{
    internal static VirtualModelDefinition Make(string provider = "faux", string id = "auto", string name = "自动",
        int? contextWindow = 1000, int? maxOutput = 200, IReadOnlyList<ThinkingLevel>? levels = null)
        => new()
        {
            Provider = provider,
            Id = id,
            Name = name,
            ContextWindow = contextWindow,
            MaxOutputTokens = maxOutput,
            ThinkingLevels = levels ?? new[] { ThinkingLevel.Low, ThinkingLevel.High },
            Route = (_, _) => Task.FromResult(new ModelRoute(new ModelRef(provider, id + "-physical"), ThinkingLevel.Low)),
        };
}

public sealed class ExtensionRegistrySurfaceTests
{
    private static BeforeToolCallContext ToolCtx(string tool, JsonObject? args = null)
    {
        var a = args ?? new JsonObject();
        var call = new ToolCall { Id = "c1", Name = tool, Arguments = a };
        return new BeforeToolCallContext(
            new AssistantMessage { Content = new ContentBlock[] { call }, Api = "", Provider = "p", Model = "m", Usage = new Usage(), StopReason = StopReason.ToolUse, Timestamp = 1 },
            call, a, new AgentContext { Messages = new List<Message>() });
    }

    [Fact]
    public async Task Window_closes_after_Initialize_and_dispose_invalidates_everything()
    {
        using var rig = new ExtensionTestRig();
        var ext = new RecordingExtension((host, _) =>
        {
            host.RegisterTool(new StubTool("give"));
            return Task.CompletedTask;
        });
        await rig.Registry.RegisterAsync(ext, CancellationToken.None);
        var host = ext.Host!;

        var closed = Assert.Throws<ObjectDisposedException>(() => host.RegisterTool(new StubTool("x")));
        Assert.Equal(nameof(IExtensionHost), closed.ObjectName);
        Assert.Throws<ObjectDisposedException>(() => host.RegisterToolGuard(new StubGuard()));
        Assert.Throws<ObjectDisposedException>(() => host.RegisterPromptTemplate(new StubTemplate("t")));
        Assert.Throws<ObjectDisposedException>(() => host.RegisterCommand(new CommandDefinition { Name = "c", Handler = (_, _, _) => Task.CompletedTask }));
        Assert.Throws<ObjectDisposedException>(() => host.RegisterContextSection(new StubSection("s", 1, "x")));
        Assert.Throws<ObjectDisposedException>(() => host.RegisterCompactionStrategy(new StubStrategy()));
        Assert.Throws<ObjectDisposedException>(() => host.RegisterModelRouter(StubVirtualModel.Make()));
        Assert.Throws<ObjectDisposedException>(() => host.RegisterExactToolRepeatPolicy(new StubRepeatPolicy()));

        // 其余不抛
        var sub = host.On(AgentSessionEventKind.ToolEnded, _ => { });
        sub.Dispose();
        using (host.OnBeforeToolCall((_, _) => new ValueTask<BeforeToolCallResult?>((BeforeToolCallResult?)null))) { }
        host.AppendEntry("mymod.x", new JsonObject());
        Assert.NotNull(host.GetCustomEntries("mymod.x"));
        await host.InjectMessageAsync(new InjectedMessage("hi", "mymod.i"));
        Assert.Equal("k", host.Status.SessionKey);

        rig.Registry.Dispose();
        Assert.Throws<ObjectDisposedException>(() => host.AppendEntry("mymod.x", new JsonObject()));
        Assert.Throws<ObjectDisposedException>(() => host.On(AgentSessionEventKind.ToolEnded, _ => { }));
        Assert.Throws<ObjectDisposedException>(() => { _ = host.Status; });
        Assert.Throws<ObjectDisposedException>(() => host.GetCustomEntries("mymod.x"));
        Assert.Throws<ObjectDisposedException>(() => host.RegisterTool(new StubTool("y")));
    }

    [Fact]
    public async Task RegisterTool_updates_catalog_source_name_active_and_overrides_in_place()
    {
        using var rig = new ExtensionTestRig();
        var ext = rig.Register(new RecordingExtension((host, _) =>
        {
            host.RegisterTool(new StubTool("give", "给东西"));
            return Task.CompletedTask;
        }));
        var catalog = await rig.Tools.GetCatalogAsync(CancellationToken.None);
        var info = Assert.Single(catalog, t => t.Name == "give");
        Assert.Equal(ToolSource.Extension, info.Source);
        Assert.Equal(nameof(RecordingExtension), info.SourceName);
        Assert.True(info.IsActive);
        Assert.Contains("give", rig.State.Status.ActiveToolNames);

        var inactive = rig.Register(new RecordingExtension((host, _) =>
        {
            host.RegisterTool(new StubTool("hidden"), defaultActive: false);
            return Task.CompletedTask;
        }));
        catalog = await rig.Tools.GetCatalogAsync(CancellationToken.None);
        Assert.False(catalog.Single(t => t.Name == "hidden").IsActive);
        Assert.DoesNotContain("hidden", rig.State.Status.ActiveToolNames);
        Assert.Equal(new[] { "hidden" }, rig.Tools.SetActiveTools(new[] { "hidden" }));

        // 同名原位覆盖
        var before = catalog.Select(t => t.Name).ToArray();
        rig.Register(new RecordingExtension((host, _) =>
        {
            host.RegisterTool(new StubTool("give", "覆盖"));
            return Task.CompletedTask;
        }));
        catalog = await rig.Tools.GetCatalogAsync(CancellationToken.None);
        Assert.Equal(before, catalog.Select(t => t.Name).ToArray());
        var replaced = catalog.Single(t => t.Name == "give");
        Assert.Equal("覆盖", replaced.Description);
        Assert.Equal(nameof(RecordingExtension), replaced.SourceName);
        _ = ext; _ = inactive;

        var bad = new RecordingExtension((host, _) =>
        {
            Assert.Throws<ArgumentNullException>(() => host.RegisterTool(null!));
            Assert.Throws<ArgumentException>(() => host.RegisterTool(new StubTool("")));
            return Task.CompletedTask;
        });
        await rig.Registry.RegisterAsync(bad, CancellationToken.None);
    }

    [Fact]
    public async Task RegisterToolGuard_appends_after_options_guards()
    {
        var order = new List<string>();
        using var rig = new ExtensionTestRig(guards: new IToolGuard[] { new StubGuard("options", order) });
        rig.Register(new RecordingExtension((host, _) =>
        {
            host.RegisterToolGuard(new StubGuard("ext", order));
            Assert.Throws<ArgumentNullException>(() => host.RegisterToolGuard(null!));
            return Task.CompletedTask;
        }));

        Assert.Null(await rig.Tools.CheckGuardAsync(ToolCtx("give"), CancellationToken.None));
        Assert.Equal(new[] { "options", "ext" }, order);
    }

    [Fact]
    public void RegisterContextSection_adds_scene_and_same_name_overrides()
    {
        using var rig = new ExtensionTestRig();
        rig.Register(new RecordingExtension((host, _) =>
        {
            host.RegisterContextSection(new StubSection("x", 50, "X-SCENE"));
            return Task.CompletedTask;
        }));
        var prompt = rig.Context.BuildSystemPrompt("", rig.State.Status, Array.Empty<Message>(), null, 0);
        Assert.Contains("[scene]\nX-SCENE", prompt);

        rig.Register(new RecordingExtension((host, _) =>
        {
            host.RegisterContextSection(new StubSection("x", 50, "X-SCENE-2"));
            return Task.CompletedTask;
        }));
        prompt = rig.Context.BuildSystemPrompt("", rig.State.Status, Array.Empty<Message>(), null, 0);
        Assert.Contains("X-SCENE-2", prompt);
        Assert.DoesNotContain("X-SCENE\n", prompt);
    }

    [Fact]
    public async Task RegisterCompactionStrategy_last_wins_and_null_throws()
    {
        using var rig = new ExtensionTestRig();
        await rig.Facts.AppendAsync(new MessageEntry { Message = new UserMessage { Content = MessageContent.From("hi"), Timestamp = 1 } }, CancellationToken.None);
        var first = new StubStrategy();
        var second = new StubStrategy();
        rig.Register(new RecordingExtension((host, _) =>
        {
            host.RegisterCompactionStrategy(first);
            Assert.Throws<ArgumentNullException>(() => host.RegisterCompactionStrategy(null!));
            return Task.CompletedTask;
        }));
        var r1 = await rig.Loop.CompactAsync(CompactionMode.AfterRun, null, CancellationToken.None);
        Assert.Equal(CompactionStatus.NothingToCompact, r1.Status);
        Assert.Equal(1, first.PlanCalls);

        rig.Register(new RecordingExtension((host, _) =>
        {
            host.RegisterCompactionStrategy(second);
            return Task.CompletedTask;
        }));
        await rig.Loop.CompactAsync(CompactionMode.AfterRun, null, CancellationToken.None);
        Assert.Equal(1, first.PlanCalls);
        Assert.Equal(1, second.PlanCalls);
    }

    [Fact]
    public async Task RegisterCommand_and_PromptTemplate_fill_catalog_and_first_registration_wins()
    {
        using var rig = new ExtensionTestRig();
        rig.Register(new RecordingExtension((host, _) =>
        {
            host.RegisterCommand(new CommandDefinition { Name = "存档", Description = "立刻存档", Handler = (_, _, _) => Task.CompletedTask });
            host.RegisterPromptTemplate(new StubTemplate("本命", "甲", "<x>", "prompts/a.md"));
            Assert.Throws<ArgumentException>(() => host.RegisterCommand(new CommandDefinition { Name = "", Handler = (_, _, _) => Task.CompletedTask }));
            Assert.Throws<ArgumentException>(() => host.RegisterCommand(new CommandDefinition { Name = "坏", Handler = null! }));
            Assert.Throws<ArgumentException>(() => host.RegisterPromptTemplate(new StubTemplate("")));
            Assert.Throws<ArgumentNullException>(() => host.RegisterCommand(null!));
            Assert.Throws<ArgumentNullException>(() => host.RegisterPromptTemplate(null!));
            return Task.CompletedTask;
        }));

        var catalog = await rig.Context.GetCatalogAsync(CancellationToken.None);
        Assert.Equal(new[] { ("存档", false), ("本命", true) }, catalog.Commands.Select(c => (c.Name, c.IsExpand)));
        var prompt = Assert.Single(catalog.Prompts);
        Assert.Equal(("本命", "甲", "prompts/a.md", true), (prompt.Name, prompt.Description, prompt.SourcePath, prompt.ModelVisible));
        Assert.Empty(catalog.Diagnostics);

        rig.Register(new RecordingExtension((host, _) =>
        {
            host.RegisterCommand(new CommandDefinition { Name = "存档", Description = "第二个", Handler = (_, _, _) => Task.CompletedTask });
            host.RegisterPromptTemplate(new StubTemplate("本命", "第二个", null, "prompts/b.md"));
            return Task.CompletedTask;
        }));
        catalog = await rig.Context.GetCatalogAsync(CancellationToken.None);
        Assert.Equal("立刻存档", catalog.Commands.Single(c => c.Name == "存档" && !c.IsExpand).Description);
        Assert.Single(catalog.Prompts);
        Assert.Equal("甲", catalog.Prompts[0].Description);
        Assert.Equal(2, catalog.Diagnostics.Count);
        Assert.All(catalog.Diagnostics, d => Assert.Equal(string.Empty, d.SourcePath));
        Assert.Contains(catalog.Diagnostics, d => d.Message == "命令重名已忽略：存档（先注册者胜）" && d.Severity == DiagnosticSeverity.Warning);
        Assert.Contains(catalog.Diagnostics, d => d.Message == "提示词模板重名已忽略：本命（先注册者胜）" && d.Severity == DiagnosticSeverity.Warning);
    }

    [Fact]
    public async Task RegisterModelRouter_exposes_virtual_model_and_SetModel_accepts_selection()
    {
        using var rig = new ExtensionTestRig(withRuntime: true, loopUsesRuntime: true);
        rig.Register(new RecordingExtension((host, _) =>
        {
            host.RegisterModelRouter(StubVirtualModel.Make());
            Assert.Throws<ArgumentNullException>(() => host.RegisterModelRouter(null!));
            Assert.Throws<ArgumentException>(() => host.RegisterModelRouter(StubVirtualModel.Make(provider: "")));
            Assert.Throws<ArgumentException>(() => host.RegisterModelRouter(new VirtualModelDefinition { Provider = "faux", Id = "x", Name = "x", Route = null! }));
            return Task.CompletedTask;
        }));

        var models = await rig.Runtime!.GetModelsAsync("faux", CancellationToken.None);
        var info = Assert.Single(models, m => m.Ref == new ModelRef("faux", "auto"));
        Assert.Equal("自动", info.DisplayName);
        Assert.Equal(1000, info.ContextWindow);
        Assert.Equal(200, info.MaxOutputTokens);
        Assert.Equal(new[] { ThinkingLevel.Low, ThinkingLevel.High }, info.ThinkingLevels);
        Assert.True(info.SupportsThinking);
        Assert.True(info.SupportsTools);
        Assert.True(info.IsVirtual);
        Assert.Null(info.Pricing);
        Assert.Contains(await rig.Runtime.GetAvailableAsync(CancellationToken.None), m => m.Ref == new ModelRef("faux", "auto"));
        Assert.NotNull(rig.Runtime.Resolve(new ModelRef("faux", "auto")));

        var virtualRef = new ModelRef("faux", "auto");
        var seen = new List<AgentSessionEvent>();
        using var sub = rig.Events.Subscribe(seen.Add, null);
        var outcome = rig.Loop.SetModel(virtualRef);
        Assert.Equal(ModelChangeStatus.AppliedNow, outcome.Status);
        Assert.Null(outcome.From);
        Assert.Equal(virtualRef, outcome.To);
        Assert.Null(outcome.RejectReason);
        Assert.Equal(ThinkingLevel.High, outcome.EffectiveThinkingLevel);   // 默认 Medium 按 [Low, High] 向上 clamp
        Assert.Equal("auto", rig.Loop.State.Status.ModelName);
        Assert.Equal("faux", rig.Loop.State.Status.ProviderName);
        Assert.Equal(1000, rig.Loop.State.Status.ContextWindow);
        var modelChange = Assert.Single(rig.Facts.Index.Path.OfType<ModelChangeEntry>());
        Assert.Equal("faux", modelChange.Provider);
        Assert.Equal("auto", modelChange.ModelId);
        while (rig.Events.Drain(64) > 0) { }
        var changed = Assert.Single(seen, e => e.Kind == AgentSessionEventKind.ModelChanged);
        var payload = Assert.IsType<ModelChangedPayload>(changed.Payload);
        Assert.Equal(virtualRef, payload.To);
        Assert.Equal(ThinkingLevel.High, payload.EffectiveThinking);

        // 同名虚拟后注册原位覆盖
        rig.Register(new RecordingExtension((host, _) =>
        {
            host.RegisterModelRouter(StubVirtualModel.Make(name: "自动2"));
            return Task.CompletedTask;
        }));
        var again = await rig.Runtime.GetModelsAsync("faux", CancellationToken.None);
        Assert.Single(again, m => m.IsVirtual);
        Assert.Equal("自动2", again.Single(m => m.Ref == new ModelRef("faux", "auto")).DisplayName);

        // 与物理模型撞名 → 忽略 + 诊断
        rig.Register(new RecordingExtension((host, _) =>
        {
            host.RegisterModelRouter(StubVirtualModel.Make(provider: Faux.DefaultProvider, id: Faux.DefaultModelId, name: "撞名"));
            return Task.CompletedTask;
        }));
        var physical = (await rig.Runtime.GetModelsAsync("faux", CancellationToken.None))
            .Single(m => m.Ref == new ModelRef(Faux.DefaultProvider, Faux.DefaultModelId));
        Assert.False(physical.IsVirtual);
        var catalog = await rig.Context.GetCatalogAsync(CancellationToken.None);
        Assert.Contains(catalog.Diagnostics, d =>
            d.Message == "虚拟模型与物理模型重名已忽略：" + Faux.DefaultProvider + "/" + Faux.DefaultModelId);
    }

    [Fact]
    public async Task RegisterExactToolRepeatPolicy_allows_only_one()
    {
        using var rig = new ExtensionTestRig();
        rig.Register(new RecordingExtension((host, _) =>
        {
            host.RegisterExactToolRepeatPolicy(new StubRepeatPolicy(advisory: 1, termination: 2));
            var ex = Assert.Throws<InvalidOperationException>(() => host.RegisterExactToolRepeatPolicy(new StubRepeatPolicy()));
            Assert.Equal("RegisterExactToolRepeatPolicy 至多一个", ex.Message);
            Assert.Throws<ArgumentNullException>(() => host.RegisterExactToolRepeatPolicy(null!));
            return Task.CompletedTask;
        }));

        // 策略生效：1 次即劝
        Assert.Null(rig.Loop.Repeat.CheckBeforeCall(ToolCtx("gift")));
        Assert.NotNull(rig.Loop.Repeat.TryTakeAdvisory());
    }

    [Fact]
    public async Task RegisterAsync_failure_rolls_back_every_surface_and_disposes_failed_extension_once()
    {
        var order = new List<string>();
        using var rig = new ExtensionTestRig(guards: Array.Empty<IToolGuard>());
        var custom = new StubStrategy();
        var policy = new StubRepeatPolicy(advisory: 1, termination: 2);
        var hookCalls = 0;
        var subCalls = 0;
        RecordingExtension? failing = null;
        failing = new RecordingExtension(
            (host, _) =>
            {
                host.RegisterTool(new StubTool("rolled"));
                host.RegisterCommand(new CommandDefinition { Name = "rolled-cmd", Handler = (_, _, _) => Task.CompletedTask });
                host.RegisterContextSection(new StubSection("rolled-sec", 10, "ROLLED-SCENE"));
                host.RegisterCompactionStrategy(custom);
                host.RegisterToolGuard(new StubGuard("rolled-guard", order, deny: true, reason: "rolled"));
                host.OnBeforeToolCall((_, _) => { hookCalls++; return new ValueTask<BeforeToolCallResult?>((BeforeToolCallResult?)null); });
                host.On(AgentSessionEventKind.ToolEnded, _ => subCalls++);
                host.RegisterExactToolRepeatPolicy(policy);
                throw new InvalidOperationException("boom");
            },
            onDispose: () => order.Add("dispose"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Registry.RegisterAsync(failing, CancellationToken.None));
        Assert.Equal("boom", ex.Message);
        Assert.Equal(1, failing.DisposeCalls);
        Assert.Contains("dispose", order);

        Assert.DoesNotContain(await rig.Tools.GetCatalogAsync(CancellationToken.None), t => t.Name == "rolled");
        Assert.DoesNotContain("rolled", rig.State.Status.ActiveToolNames);
        var catalog = await rig.Context.GetCatalogAsync(CancellationToken.None);
        Assert.DoesNotContain(catalog.Commands, c => c.Name == "rolled-cmd");
        Assert.DoesNotContain("ROLLED-SCENE", rig.Context.BuildSystemPrompt("", rig.State.Status, Array.Empty<Message>(), null, 0));
        Assert.DoesNotContain(catalog.Extensions, e => e.Name == nameof(RecordingExtension));

        // 默认策略未被换掉、Guard 未生效、链为空、订阅已撤、R16 回到默认
        await rig.Facts.AppendAsync(new MessageEntry { Message = new UserMessage { Content = MessageContent.From("hi"), Timestamp = 1 } }, CancellationToken.None);
        await rig.Loop.CompactAsync(CompactionMode.AfterRun, null, CancellationToken.None);
        Assert.Equal(0, custom.PlanCalls);
        var echo = new StubTool("echo");
        rig.Tools.AddTool(echo, ToolSource.Builtin, null, true);
        Assert.False((await rig.Tools.RunToolAsync("echo", new JsonObject(), CancellationToken.None)).IsError);
        Assert.Null(await rig.Registry.RunBeforeToolCallAsync(ToolCtx("echo"), CancellationToken.None));
        Assert.False(rig.Registry.HasHandlers(AgentSessionEventKind.ToolEnded));
        Assert.Null(rig.Loop.Repeat.CheckBeforeCall(ToolCtx("gift")));
        Assert.Null(rig.Loop.Repeat.TryTakeAdvisory());     // 默认 3 才劝；策略的 1 已撤

        // 之后正常注册成功
        var ok = new RecordingExtension((host, _) => { host.RegisterTool(new StubTool("ok-tool")); return Task.CompletedTask; });
        await rig.Registry.RegisterAsync(ok, CancellationToken.None);
        Assert.Contains(await rig.Tools.GetCatalogAsync(CancellationToken.None), t => t.Name == "ok-tool");
        Assert.Equal(0, subCalls);
        Assert.Equal(0, hookCalls);
    }

    [Fact]
    public async Task Dispose_calls_extensions_in_reverse_order_once_and_propagates_first_failure()
    {
        using var rig = new ExtensionTestRig();
        var order = new List<string>();
        var a = new RecordingExtension(onDispose: () => order.Add("A"));
        var b = new RecordingExtension(onDispose: () => order.Add("B"));
        await rig.Registry.RegisterAsync(a, CancellationToken.None);
        await rig.Registry.RegisterAsync(b, CancellationToken.None);

        rig.Registry.Dispose();
        Assert.Equal(new[] { "B", "A" }, order);
        Assert.Equal(1, a.DisposeCalls);
        Assert.Equal(1, b.DisposeCalls);
        rig.Registry.Dispose();
        Assert.Equal(1, a.DisposeCalls);
        Assert.Equal(1, b.DisposeCalls);

        using var rig2 = new ExtensionTestRig();
        var c = new RecordingExtension(onDispose: () => order.Add("C"));
        var boom = new RecordingExtension(onDispose: () => throw new InvalidOperationException("dispose boom"));
        await rig2.Registry.RegisterAsync(c, CancellationToken.None);
        await rig2.Registry.RegisterAsync(boom, CancellationToken.None);
        var thrown = Assert.Throws<InvalidOperationException>(() => rig2.Registry.Dispose());
        Assert.Equal("dispose boom", thrown.Message);
        Assert.Equal(1, c.DisposeCalls);     // 前面的扩展照常被调
    }

    [Fact]
    public async Task Failed_registration_rolls_back_conflict_diagnostics()
    {
        using var rig = new ExtensionTestRig();
        rig.Register(new RecordingExtension((host, _) =>
        {
            host.RegisterCommand(new CommandDefinition { Name = "dup", Handler = (_, _, _) => Task.CompletedTask });
            host.RegisterPromptTemplate(new StubTemplate("dup-tpl"));
            return Task.CompletedTask;
        }));
        var cat0 = await rig.Context.GetCatalogAsync(CancellationToken.None);
        Assert.Empty(cat0.Diagnostics);

        // 失败扩展：重名命令 / 模板与虚拟模型撞物理名各记一条冲突诊断，然后初始化失败。
        var failing = new RecordingExtension((host, _) =>
        {
            host.RegisterCommand(new CommandDefinition { Name = "dup", Handler = (_, _, _) => Task.CompletedTask });
            host.RegisterPromptTemplate(new StubTemplate("dup-tpl"));
            host.RegisterModelRouter(StubVirtualModel.Make(provider: Faux.DefaultProvider, id: Faux.DefaultModelId, name: "撞名"));
            throw new InvalidOperationException("boom");
        });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Registry.RegisterAsync(failing, CancellationToken.None));
        Assert.Equal("boom", ex.Message);

        var cat1 = await rig.Context.GetCatalogAsync(CancellationToken.None);
        Assert.DoesNotContain(cat1.Diagnostics, d => d.Message == "命令重名已忽略：dup（先注册者胜）");
        Assert.DoesNotContain(cat1.Diagnostics, d => d.Message == "提示词模板重名已忽略：dup-tpl（先注册者胜）");
        Assert.DoesNotContain(cat1.Diagnostics, d => d.Message == "虚拟模型与物理模型重名已忽略：" + Faux.DefaultProvider + "/" + Faux.DefaultModelId);
        Assert.Empty(cat1.Diagnostics);
        Assert.Equal(1, cat1.Commands.Count(c => c.Name == "dup"));
        Assert.Single(cat1.Prompts, p => p.Name == "dup-tpl");
        Assert.Single(cat1.Extensions, e => e.Name == nameof(RecordingExtension));
    }
}

public sealed class ExtensionChainRunnerTests
{
    private static BeforeToolCallContext ToolCtx(string tool = "give")
    {
        var call = new ToolCall { Id = "c1", Name = tool, Arguments = new JsonObject() };
        return new BeforeToolCallContext(
            new AssistantMessage { Content = new ContentBlock[] { call }, Api = "", Provider = "p", Model = "m", Usage = new Usage(), StopReason = StopReason.ToolUse, Timestamp = 1 },
            call, new JsonObject(), new AgentContext { Messages = new List<Message>() });
    }

    private static AfterToolCallContext ResultCtx()
    {
        var call = new ToolCall { Id = "c1", Name = "give", Arguments = new JsonObject() };
        return new AfterToolCallContext(
            new AssistantMessage { Content = new ContentBlock[] { call }, Api = "", Provider = "p", Model = "m", Usage = new Usage(), StopReason = StopReason.ToolUse, Timestamp = 1 },
            call, new JsonObject(),
            new AgentToolResult { Content = new ContentBlock[] { new TextContent { Text = "原始" } } },
            false,
            new AgentContext { Messages = new List<Message>() });
    }

    [Fact]
    public async Task BeforeToolCall_blocks_short_circuits_ignores_non_block_and_skips_throwers()
    {
        using var rig = new ExtensionTestRig();
        var second = 0;
        rig.Register(new RecordingExtension((host, _) =>
        {
            host.OnBeforeToolCall((_, _) => new ValueTask<BeforeToolCallResult?>(new BeforeToolCallResult(Block: true, Reason: "不行")));
            return Task.CompletedTask;
        }));
        rig.Register(new RecordingExtension((host, _) =>
        {
            host.OnBeforeToolCall((_, _) => { second++; return new ValueTask<BeforeToolCallResult?>((BeforeToolCallResult?)null); });
            return Task.CompletedTask;
        }));

        var blocked = await rig.Registry.RunBeforeToolCallAsync(ToolCtx(), CancellationToken.None);
        Assert.NotNull(blocked);
        Assert.True(blocked!.Block);
        Assert.Equal("不行", blocked.Reason);
        Assert.Equal(0, second);

        // 非 Block 返回不算拦、不短路；抛异常跳过并记诊断
        using var rig2 = new ExtensionTestRig();
        var calls = new List<string>();
        rig2.Register(new RecordingExtension((host, _) =>
        {
            host.OnBeforeToolCall((_, _) => throw new InvalidOperationException("boom"));
            return Task.CompletedTask;
        }));
        rig2.Register(new RecordingExtension((host, _) =>
        {
            host.OnBeforeToolCall((_, _) => new ValueTask<BeforeToolCallResult?>(new BeforeToolCallResult(Reason: "不拦")));
            return Task.CompletedTask;
        }));
        rig2.Register(new RecordingExtension((host, _) =>
        {
            host.OnBeforeToolCall((_, _) => { calls.Add("third"); return new ValueTask<BeforeToolCallResult?>((BeforeToolCallResult?)null); });
            return Task.CompletedTask;
        }));

        Assert.Null(await rig2.Registry.RunBeforeToolCallAsync(ToolCtx(), CancellationToken.None));
        Assert.Equal(new[] { "third" }, calls);
        Assert.Contains(rig2.Facts.Diagnostics, d => d.Message == "扩展 OnBeforeToolCall 抛出异常已忽略：InvalidOperationException");
    }

    [Fact]
    public void AfterToolCall_snapshot_is_in_registration_order()
    {
        using var rig = new ExtensionTestRig();
        Func<AfterToolCallContext, CancellationToken, ValueTask<AfterToolCallResult?>> h1 = (_, _) => new ValueTask<AfterToolCallResult?>((AfterToolCallResult?)null);
        Func<AfterToolCallContext, CancellationToken, ValueTask<AfterToolCallResult?>> h2 = (_, _) => new ValueTask<AfterToolCallResult?>((AfterToolCallResult?)null);
        using var h = rig.Registry.RegisterAfterToolCall(new ExtensionRecord(new RecordingExtension()), h1);
        using var h2Handle = rig.Registry.RegisterAfterToolCall(new ExtensionRecord(new RecordingExtension()), h2);
        Assert.Equal(new[] { h1, h2 }, rig.Registry.SnapshotAfterToolCallHandlers());
        h.Dispose();
        Assert.Equal(new[] { h2 }, rig.Registry.SnapshotAfterToolCallHandlers());
    }

    [Fact]
    public async Task ThinkingLevelSelect_relays_and_returns_null_when_unchanged()
    {
        using var rig = new ExtensionTestRig();
        var seen = new List<ModelThinkingLevel>();
        rig.Register(new RecordingExtension((host, _) =>
        {
            host.OnThinkingLevelSelect((req, _) => { seen.Add(req.ThinkingLevel); return new ValueTask<ModelThinkingLevel?>(ModelThinkingLevel.Low); });
            return Task.CompletedTask;
        }));
        rig.Register(new RecordingExtension((host, _) =>
        {
            host.OnThinkingLevelSelect((req, _) => { seen.Add(req.ThinkingLevel); return new ValueTask<ModelThinkingLevel?>(ModelThinkingLevel.High); });
            return Task.CompletedTask;
        }));
        var req = new PrepareRequestContext(new AgentContext { Messages = new List<Message>() }, new Model { Id = "m", Name = "m", Api = "", Provider = "p", BaseUrl = "" }, ModelThinkingLevel.Medium);

        Assert.Equal(ModelThinkingLevel.High, await rig.Registry.SelectThinkingLevelAsync(req, CancellationToken.None));
        Assert.Equal(new[] { ModelThinkingLevel.Medium, ModelThinkingLevel.Low }, seen);

        using var rig2 = new ExtensionTestRig();
        rig2.Register(new RecordingExtension((host, _) =>
        {
            host.OnThinkingLevelSelect((_, _) => new ValueTask<ModelThinkingLevel?>(ModelThinkingLevel.Medium));
            return Task.CompletedTask;
        }));
        Assert.Null(await rig2.Registry.SelectThinkingLevelAsync(req, CancellationToken.None));   // 与入参同值 → null

        using var rig3 = new ExtensionTestRig();
        rig3.Register(new RecordingExtension((host, _) =>
        {
            host.OnThinkingLevelSelect((_, _) => throw new InvalidOperationException("boom"));
            return Task.CompletedTask;
        }));
        rig3.Register(new RecordingExtension((host, _) =>
        {
            host.OnThinkingLevelSelect((_, _) => new ValueTask<ModelThinkingLevel?>(ModelThinkingLevel.Low));
            return Task.CompletedTask;
        }));
        Assert.Equal(ModelThinkingLevel.Low, await rig3.Registry.SelectThinkingLevelAsync(req, CancellationToken.None));
        Assert.Contains(rig3.Facts.Diagnostics, d => d.Message == "扩展 OnThinkingLevelSelect 抛出异常已忽略：InvalidOperationException");
    }

    [Fact]
    public async Task BeforeCompact_and_BeforeNavigate_short_circuit_and_override_note()
    {
        using var rig = new ExtensionTestRig();
        var second = 0;
        var proposal = new CompactProposal { EntriesToCompact = Array.Empty<SessionEntry>(), FirstKeptEntryId = "x", TokensBefore = 10, Mode = CompactionMode.AfterRun };
        rig.Register(new RecordingExtension((host, _) =>
        {
            host.OnBeforeCompact((_, _) => new ValueTask<CompactDecision>(CompactDecision.Veto("别压")));
            return Task.CompletedTask;
        }));
        rig.Register(new RecordingExtension((host, _) =>
        {
            host.OnBeforeCompact((_, _) => { second++; return new ValueTask<CompactDecision>(CompactDecision.Approve()); });
            return Task.CompletedTask;
        }));
        var decision = await rig.Registry.RunBeforeCompactAsync(proposal, CancellationToken.None);
        Assert.NotNull(decision);
        Assert.False(decision!.Allow);
        Assert.Equal("别压", decision.Reason);
        Assert.Equal(0, second);

        var navProposal = new NavigateProposal { FromLeafId = "a", TargetId = "b" };
        rig.Register(new RecordingExtension((host, _) =>
        {
            host.OnBeforeNavigate((_, _) => new ValueTask<NavigateDecision>(NavigateDecision.Approve("A")));
            return Task.CompletedTask;
        }));
        rig.Register(new RecordingExtension((host, _) =>
        {
            host.OnBeforeNavigate((_, _) => new ValueTask<NavigateDecision>(NavigateDecision.Approve("B")));
            return Task.CompletedTask;
        }));
        var nav = await rig.Registry.RunBeforeNavigateAsync(navProposal, CancellationToken.None);
        Assert.NotNull(nav);
        Assert.True(nav!.Allow);
        Assert.Equal("B", nav.DriftNote);

        // 空串不覆盖前一个；全 Allow 无 note → null
        using var rig2 = new ExtensionTestRig();
        rig2.Register(new RecordingExtension((host, _) =>
        {
            host.OnBeforeNavigate((_, _) => new ValueTask<NavigateDecision>(NavigateDecision.Approve("A")));
            return Task.CompletedTask;
        }));
        rig2.Register(new RecordingExtension((host, _) =>
        {
            host.OnBeforeNavigate((_, _) => new ValueTask<NavigateDecision>(NavigateDecision.Approve(string.Empty)));
            return Task.CompletedTask;
        }));
        var nav2 = await rig2.Registry.RunBeforeNavigateAsync(navProposal, CancellationToken.None);
        Assert.Equal("A", nav2!.DriftNote);

        using var rig3 = new ExtensionTestRig();
        rig3.Register(new RecordingExtension((host, _) =>
        {
            host.OnBeforeNavigate((_, _) => new ValueTask<NavigateDecision>(NavigateDecision.Approve(null)));
            return Task.CompletedTask;
        }));
        Assert.Null(await rig3.Registry.RunBeforeNavigateAsync(navProposal, CancellationToken.None));
    }

    [Fact]
    public void CacheWarmingDecision_last_non_null_wins_and_throwers_are_skipped()
    {
        using var rig = new ExtensionTestRig();
        var evt = new CacheWarmingDecisionEvent(1m, 2m, 0.5f, CacheWarmingAction.Stop);
        Assert.Null(rig.Registry.EvaluateCacheWarmingDecision(evt));

        rig.Register(new RecordingExtension((host, _) =>
        {
            host.OnCacheWarmingDecision(_ => new CacheWarmingDecisionEventResult(CacheWarmingAction.Warm, "h1"));
            return Task.CompletedTask;
        }));
        rig.Register(new RecordingExtension((host, _) =>
        {
            host.OnCacheWarmingDecision(_ => new CacheWarmingDecisionEventResult(CacheWarmingAction.Stop, "h2"));
            return Task.CompletedTask;
        }));
        var both = rig.Registry.EvaluateCacheWarmingDecision(evt);
        Assert.Equal("h2", both!.Reason);
        Assert.Equal(CacheWarmingAction.Stop, both.Action);

        using var rig2 = new ExtensionTestRig();
        rig2.Register(new RecordingExtension((host, _) =>
        {
            host.OnCacheWarmingDecision(_ => new CacheWarmingDecisionEventResult(CacheWarmingAction.Warm, "h1"));
            return Task.CompletedTask;
        }));
        rig2.Register(new RecordingExtension((host, _) =>
        {
            host.OnCacheWarmingDecision(_ => throw new InvalidOperationException("boom"));
            return Task.CompletedTask;
        }));
        rig2.Register(new RecordingExtension((host, _) =>
        {
            host.OnCacheWarmingDecision(_ => null!);
            return Task.CompletedTask;
        }));
        var fallback = rig2.Registry.EvaluateCacheWarmingDecision(evt);
        Assert.Equal("h1", fallback!.Reason);
        Assert.Contains(rig2.Facts.Diagnostics, d => d.Message == "扩展 OnCacheWarmingDecision 抛出异常已忽略：InvalidOperationException");
    }
}

public sealed class ExtensionPrimitiveTests
{
    private static string TextOf(Message m) => m switch
    {
        UserMessage u => EntrySerializer.ExtractText(u.Content),
        SystemMessage s => EntrySerializer.ExtractText(s.Content),
        AssistantMessage a => string.Concat(a.Content.OfType<TextContent>().Select(t => t.Text)),
        ToolResultMessage t => string.Concat(t.Content.OfType<TextContent>().Select(x => x.Text)),
        _ => string.Empty,
    };

    [Fact]
    public async Task AppendEntry_and_GetCustomEntries_are_pair_compatible_and_AppendEntry_publishes_nothing()
    {
        using var rig = new ExtensionTestRig();
        var ext = rig.Register(new RecordingExtension());
        var host = ext.Host!;
        var seen = new List<AgentSessionEvent>();
        using var sub = rig.Events.Subscribe(seen.Add, null);

        host.AppendEntry("mymod.state", new JsonObject { ["a"] = 1 });
        while (rig.Events.Drain(64) > 0) { }
        Assert.Empty(seen);
        var first = Assert.IsType<CustomEntry>(rig.Facts.Index.Path[^1]);
        Assert.Equal("mymod.state", first.CustomType);
        Assert.Equal(1, first.Data!["a"]!.GetValue<int>());
        Assert.DoesNotContain(rig.Facts.Tail(10, null), e => e is CustomEntry);   // kinds=null 不含 Custom

        host.AppendEntry("mymod.state", new JsonObject { ["a"] = 2 });
        host.AppendEntry("mymod.state", new JsonObject { ["a"] = 3 });
        var all = host.GetCustomEntries("mymod.state");
        Assert.Equal(new[] { 1, 2, 3 }, all.Select(s => s.Data!["a"]!.GetValue<int>()));
        var customs = rig.Facts.Index.Path.OfType<CustomEntry>().Where(c => c.CustomType == "mymod.state").ToArray();
        Assert.Equal(customs[0].Id, all[0].EntryId);
        Assert.Equal(customs[0].TimestampUtcTicks, all[0].TimestampUtcTicks);
        Assert.Equal(new[] { 2, 3 }, host.GetCustomEntries("mymod.state", 2).Select(s => s.Data!["a"]!.GetValue<int>()));
        Assert.Empty(host.GetCustomEntries("other"));
        Assert.Empty(host.GetCustomEntries("mymod.state", 0));
        Assert.Throws<ArgumentNullException>(() => host.AppendEntry(null!, null!));

        // 当前分支过滤：导航回更早的叶子 → 读不到被放弃分支里写的
        using var rig2 = new ExtensionTestRig();
        var e2 = rig2.Register(new RecordingExtension());
        var u1 = await rig2.Facts.AppendAsync(new MessageEntry
        {
            Message = new UserMessage { Content = MessageContent.From("根"), Timestamp = 1 },
        }, CancellationToken.None);
        e2.Host!.AppendEntry("mymod.state", new JsonObject { ["a"] = 2 });
        Assert.Single(e2.Host.GetCustomEntries("mymod.state"));
        await rig2.Loop.NavigateTreeAsync(u1.Id, new NavigateOptions(Summarize: false), CancellationToken.None);
        Assert.Empty(e2.Host.GetCustomEntries("mymod.state"));
    }

    [Fact]
    public async Task InjectMessageAsync_writes_custom_message_publishes_events_and_reaches_next_request()
    {
        using var rig = new ExtensionTestRig(record: true);
        var ext = rig.Register(new RecordingExtension());
        var host = ext.Host!;
        var seen = new List<AgentSessionEvent>();
        using var sub = rig.Events.Subscribe(seen.Add, null);

        await host.InjectMessageAsync(new InjectedMessage("张三好感 40 → 25", "yaolao.state-delta", Display: false, Summarizable: false), CancellationToken.None);
        while (rig.Events.Drain(64) > 0) { }

        var entry = Assert.IsType<CustomMessageEntry>(rig.Facts.Index.Path[^1]);
        Assert.Equal("yaolao.state-delta", entry.CustomType);
        Assert.Equal("张三好感 40 → 25", EntrySerializer.ExtractText(entry.Content));
        Assert.Equal(false, entry.Display);
        Assert.Equal(false, entry.Summarizable);
        var appended = Assert.IsType<EntrySummary>(seen.Single(e => e.Kind == AgentSessionEventKind.EntryAppended).Payload);
        Assert.Equal(EntryKind.CustomMessage, appended.Kind);
        Assert.Equal(entry.Id, appended.EntryId);
        var injected = Assert.IsType<MessageInjectedPayload>(seen.Single(e => e.Kind == AgentSessionEventKind.MessageInjected).Payload);
        Assert.Equal("yaolao.state-delta", injected.CustomType);
        Assert.False(injected.Display);
        Assert.False(injected.Summarizable);
        Assert.False(injected.TriggerTurn);

        rig.Faux.SetResponses(new FauxResponseStep[] { new FauxResponseStep.Response(Faux.AssistantMessage("收到")) });
        await rig.Loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        var transcript = rig.Recording!.Transcripts[^1];
        Assert.Contains(transcript, m => m is UserMessage && TextOf(m) == "张三好感 40 → 25");

        // P5.8：两个开关不再抛——TriggerTurn 写出 entry 且事件如实（未 MarkOpened → 不开轮）；
        // ExcludeFromContext 写出 entry（ExcludeFromContext = true）。
        var count = rig.Facts.Index.Path.Count;
        await host.InjectMessageAsync(new InjectedMessage("x", "m.x", TriggerTurn: true), CancellationToken.None);
        while (rig.Events.Drain(64) > 0) { }
        var triggeredEntry = Assert.IsType<CustomMessageEntry>(rig.Facts.Index.Path[^1]);
        Assert.Equal("m.x", triggeredEntry.CustomType);
        Assert.Equal(count + 1, rig.Facts.Index.Path.Count);
        var triggered = Assert.IsType<MessageInjectedPayload>(
            seen.Last(e => e.Kind == AgentSessionEventKind.MessageInjected).Payload);
        Assert.True(triggered.TriggerTurn);

        await host.InjectMessageAsync(new InjectedMessage("x", "m.x", ExcludeFromContext: true), CancellationToken.None);
        while (rig.Events.Drain(64) > 0) { }
        var excludedEntry = Assert.IsType<CustomMessageEntry>(rig.Facts.Index.Path[^1]);
        Assert.Equal(count + 2, rig.Facts.Index.Path.Count);
        Assert.Equal(true, excludedEntry.ExcludeFromContext);
        Assert.Equal(false, excludedEntry.Summarizable);
        var excluded = Assert.IsType<MessageInjectedPayload>(
            seen.Last(e => e.Kind == AgentSessionEventKind.MessageInjected).Payload);
        Assert.False(excluded.TriggerTurn);
        await Assert.ThrowsAsync<ArgumentNullException>(() => host.InjectMessageAsync(null!, CancellationToken.None));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.InjectMessageAsync(
            new InjectedMessage("x", "m.x"), new CancellationToken(true)));

        rig.Registry.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => host.InjectMessageAsync(
            new InjectedMessage("x", "m.x"), CancellationToken.None));
    }
}

public sealed class ExtensionReloadAndCatalogTests
{
    [Fact]
    public async Task ReloadAsync_scopes_busy_unknown_bits_no_events_and_disposal()
    {
        using var res = new TestResources();
        using var rig = new ExtensionTestRig(resources: res.Source("skills"));
        var cat1 = await rig.Context.GetCatalogAsync(CancellationToken.None);
        Assert.Empty(cat1.Skills);
        rig.State.SetResourceErrorCount(99);

        res.Write("skills/b/SKILL.md", "---\nname: beta\ndescription: 乙\n---\n");
        await rig.Registry.ReloadAsync(ReloadScope.Resources, CancellationToken.None);
        var cat2 = await rig.Context.GetCatalogAsync(CancellationToken.None);
        Assert.NotSame(cat1, cat2);
        Assert.Contains(cat2.Skills, s => s.Name == "beta");
        Assert.Empty(cat1.Skills);
        Assert.Equal(cat2.Diagnostics.Count(d => d.Severity != DiagnosticSeverity.Info), rig.State.Status.ResourceErrorCount);

        // 坏 frontmatter → ResourceErrorCount 反映
        res.Write("skills/c/SKILL.md", "没有 frontmatter");
        await rig.Registry.ReloadAsync(ReloadScope.Resources, CancellationToken.None);
        var cat3 = await rig.Context.GetCatalogAsync(CancellationToken.None);
        Assert.Equal(cat3.Diagnostics.Count(d => d.Severity != DiagnosticSeverity.Info), rig.State.Status.ResourceErrorCount);
        Assert.True(rig.State.Status.ResourceErrorCount >= 1);

        // Settings / Templates：不抛、目录引用不变、各一条诊断
        var diagBefore = rig.Facts.Diagnostics.Count;
        var sameRef = await rig.Context.GetCatalogAsync(CancellationToken.None);
        var seen = new List<AgentSessionEvent>();
        using var sub = rig.Events.Subscribe(seen.Add, null);
        await rig.Registry.ReloadAsync(ReloadScope.Settings, CancellationToken.None);
        Assert.Same(sameRef, await rig.Context.GetCatalogAsync(CancellationToken.None));
        Assert.Equal(diagBefore + 1, rig.Facts.Diagnostics.Count);
        Assert.Contains(rig.Facts.Diagnostics, d => d.Message == "ReloadAsync(Settings)：设置由宿主构造注入，本阶段不重读磁盘");
        await rig.Registry.ReloadAsync(ReloadScope.Templates, CancellationToken.None);
        Assert.Contains(rig.Facts.Diagnostics, d => d.Message == "ReloadAsync(Templates)：本阶段没有系统提示词模板的磁盘来源");

        // All：重扫 + 两条诊断
        var count = rig.Facts.Diagnostics.Count;
        await rig.Registry.ReloadAsync(ReloadScope.All, CancellationToken.None);
        Assert.Equal(count + 2, rig.Facts.Diagnostics.Count);

        while (rig.Events.Drain(64) > 0) { }
        Assert.Empty(seen);                                    // 重载全程无事件

        await rig.Registry.ReloadAsync((ReloadScope)0, CancellationToken.None);   // 纯 no-op，不抛
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => rig.Registry.ReloadAsync((ReloadScope)8, CancellationToken.None));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Registry.ReloadAsync(
            ReloadScope.Resources, new CancellationToken(true)));

        rig.Registry.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => rig.Registry.ReloadAsync(ReloadScope.Resources, CancellationToken.None));
    }

    [Fact]
    public async Task ReloadAsync_throws_while_a_run_holds_the_gate()
    {
        var gate = new LeaseBlockingTool();
        using var rig = new ExtensionTestRig(tools: new ITool[] { gate });
        rig.Faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage(Faux.ToolCall("gate", new JsonObject(), "c1"), StopReason.ToolUse)),
            new FauxResponseStep.Response(Faux.AssistantMessage("done")),
        });
        var run = rig.Loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        await gate.Entered;
        var busy = await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Registry.ReloadAsync(ReloadScope.Resources, CancellationToken.None));
        Assert.Equal("会话不空闲：有 run 正在运行", busy.Message);
        gate.Release();
        await run;
    }

    [Fact]
    public async Task Catalog_columns_merge_conflict_diagnostics_and_change_reference_on_registration()
    {
        using var rig = new ExtensionTestRig();
        var before = await rig.Context.GetCatalogAsync(CancellationToken.None);
        Assert.Same(before, await rig.Context.GetCatalogAsync(CancellationToken.None));

        rig.Register(new RecordingExtension((host, _) =>
        {
            host.RegisterTool(new StubTool("give"));
            host.RegisterCommand(new CommandDefinition { Name = "存档", Handler = (_, _, _) => Task.CompletedTask });
            host.RegisterPromptTemplate(new StubTemplate("本命", "甲", "<x>", "prompts/a.md"));
            return Task.CompletedTask;
        }));
        var after = await rig.Context.GetCatalogAsync(CancellationToken.None);
        Assert.NotSame(before, after);
        Assert.Same(after, await rig.Context.GetCatalogAsync(CancellationToken.None));
        var info = Assert.Single(after.Extensions);
        Assert.Equal(nameof(RecordingExtension), info.Name);
        Assert.Equal(1, info.ToolCount);
        Assert.Equal("本命", Assert.Single(after.Prompts).Name);
        Assert.Equal(2, after.Commands.Count);

        rig.Register(new RecordingExtension((host, _) =>
        {
            host.RegisterCommand(new CommandDefinition { Name = "存档", Handler = (_, _, _) => Task.CompletedTask });
            return Task.CompletedTask;
        }));
        var third = await rig.Context.GetCatalogAsync(CancellationToken.None);
        Assert.NotSame(after, third);
        Assert.Contains(third.Diagnostics, d => d.Severity == DiagnosticSeverity.Warning && d.SourcePath.Length == 0
            && d.Message == "命令重名已忽略：存档（先注册者胜）");
        Assert.Equal(2, third.Extensions.Count);
    }
}

public sealed class SessionExtensionWiringTests
{
    private static AgentSessionOptions Options(
        IReadOnlyList<IExtension>? extensions = null,
        IReadOnlyList<ITool>? tools = null,
        IResourceSource? resources = null)
        => new("k", "你是药老", tools ?? Array.Empty<ITool>())
        {
            Model = new ModelOptions { Default = new ModelRef(Faux.DefaultProvider, Faux.DefaultModelId) },
            Extensions = extensions,
            Resources = resources,
        };

    private static async Task<AgentSession> BuildAsync(
        FauxProvider faux, AgentSessionOptions options, IPiUnityHost? host = null)
        => (AgentSession)await AgentSessionFactory.BuildAsync(
            "k", options, "w1", host ?? new TestHost(), trace: null, CancellationToken.None, TestModelRuntime.ForFaux(faux));

    [Fact]
    public async Task Options_Extensions_assembly_is_end_to_end_and_null_element_fails_without_poisoning_key()
    {
        var faux = new FauxProvider();
        faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage(Faux.ToolCall("give", new JsonObject(), "c1"), StopReason.ToolUse)),
            new FauxResponseStep.Response(Faux.AssistantMessage("done")),
        });
        var executed = 0;
        var eventsSeen = new List<ToolEndedPayload>();
        var ext = new RecordingExtension((host, _) =>
        {
            host.RegisterTool(new StubTool("give", execute: () => { executed++; return new AgentToolResult { Content = new ContentBlock[] { new TextContent { Text = "给了" } } }; }));
            host.On(AgentSessionEventKind.ToolEnded, e => eventsSeen.Add((ToolEndedPayload)e.Payload!));
            return Task.CompletedTask;
        });

        var session = await BuildAsync(faux, Options(new IExtension[] { ext }));
        try
        {
            Assert.Contains(await session.GetToolCatalogAsync(CancellationToken.None), t => t.Name == "give" && t.IsActive);
            var run = await session.RunAsync(new UserTrigger("hi"), CancellationToken.None);
            Assert.Equal(RunStatus.Completed, run.Status);
            while (session.Dispatcher.Drain(64) > 0) { }
            Assert.Equal(1, executed);
            Assert.Contains(eventsSeen, p => p.ToolName == "give");
        }
        finally
        {
            await session.DisposeAsync();
        }

        // null 元素 → ANE；key 不毒化；同 key 合法 options 成功
        await using var host2 = new SessionHost(new TestHost(), new PiSettings(), "w1", null, TestModelRuntime.ForFaux(faux));
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            host2.GetOrCreateSessionAsync("k", Options(new IExtension[] { null! }), default));
        Assert.Equal(0, host2.LiveCount);
        Assert.NotNull(await host2.GetOrCreateSessionAsync("k", Options(), default));
        Assert.Equal(1, host2.LiveCount);

        // Review Focus #2：装配期某扩展 InitializeAsync 抛 → 原样上抛、DisposeAsync 被调一次、同 key 可再建
        await using var host3 = new SessionHost(new TestHost(), new PiSettings(), "w1", null, TestModelRuntime.ForFaux(faux));
        var failing = new RecordingExtension((_, _) => throw new InvalidOperationException("init boom"));
        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            host3.GetOrCreateSessionAsync("k", Options(new IExtension[] { failing }), default));
        Assert.Equal("init boom", thrown.Message);
        Assert.Equal(1, failing.DisposeCalls);
        Assert.Equal(0, host3.LiveCount);
        Assert.NotNull(await host3.GetOrCreateSessionAsync("k", Options(), default));
        Assert.Equal(1, host3.LiveCount);
    }

    [Fact]
    public async Task RegisterExtensionAsync_runtime_waits_for_run_serializes_blocks_in_run_and_checks_cancel_and_closing()
    {
        // 空闲追加
        var session = await BuildAsync(new FauxProvider(), Options());
        try
        {
            var late = new RecordingExtension((host, _) => { host.RegisterTool(new StubTool("late")); return Task.CompletedTask; });
            await session.RegisterExtensionAsync(late, CancellationToken.None);
            Assert.Contains(await session.GetToolCatalogAsync(CancellationToken.None), t => t.Name == "late" && t.IsActive);

            // 并发两个（不同扩展）→ 串行不丢
            var a = new RecordingExtension((host, _) => { host.RegisterTool(new StubTool("conc-a")); return Task.CompletedTask; });
            var b = new RecordingExtension((host, _) => { host.RegisterTool(new StubTool("conc-b")); return Task.CompletedTask; });
            await Task.WhenAll(session.RegisterExtensionAsync(a, CancellationToken.None), session.RegisterExtensionAsync(b, CancellationToken.None));
            var catalog = await session.GetToolCatalogAsync(CancellationToken.None);
            Assert.Contains(catalog, t => t.Name == "conc-a");
            Assert.Contains(catalog, t => t.Name == "conc-b");

            // 预取消 ct → OCE
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                session.RegisterExtensionAsync(new RecordingExtension(), new CancellationToken(true)));
        }
        finally
        {
            await session.DisposeAsync();
        }

        // Disposed → ODE
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            session.RegisterExtensionAsync(new RecordingExtension(), CancellationToken.None));

        // 忙（run 进行中）→ 等；run 内调 → IOE
        var gate = new LeaseBlockingTool();
        var faux2 = new FauxProvider();
        AgentSession? sessionRef = null;
        var innerCaptured = new List<Exception>();
        var probe = new LeaseProbeTool("probe", async ct =>
        {
            try { await sessionRef!.RegisterExtensionAsync(new RecordingExtension(), ct); }
            catch (Exception ex) { innerCaptured.Add(ex); }
            return new AgentToolResult { Content = new ContentBlock[] { new TextContent { Text = "ok" } } };
        });
        faux2.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage(Faux.ToolCall("gate", new JsonObject(), "c1"), StopReason.ToolUse)),
            new FauxResponseStep.Response(Faux.AssistantMessage("done")),
        });
        var busySession = await BuildAsync(faux2, Options(tools: new ITool[] { gate, probe }));
        sessionRef = busySession;
        try
        {
            var run = busySession.RunAsync(new UserTrigger("hi"), CancellationToken.None);
            await gate.Entered;
            var extra = new RecordingExtension((host, _) => { host.RegisterTool(new StubTool("late2")); return Task.CompletedTask; });
            var pending = busySession.RegisterExtensionAsync(extra, CancellationToken.None);
            Assert.False(pending.IsCompleted);
            gate.Release();
            await run;
            await pending;
            Assert.Contains(await busySession.GetToolCatalogAsync(CancellationToken.None), t => t.Name == "late2");

            // 第二轮：工具内（run 内）调 RegisterExtensionAsync → IOE
            faux2.SetResponses(new FauxResponseStep[]
            {
                new FauxResponseStep.Response(Faux.AssistantMessage(Faux.ToolCall("probe", new JsonObject(), "c2"), StopReason.ToolUse)),
                new FauxResponseStep.Response(Faux.AssistantMessage("done")),
            });
            await busySession.RunAsync(new UserTrigger("go"), CancellationToken.None);
            var inside = Assert.IsType<InvalidOperationException>(Assert.Single(innerCaptured));
            Assert.Contains("不能在 run 内注册扩展", inside.Message);
        }
        finally
        {
            await busySession.DisposeAsync();
        }

        // closing → IOE
        var closingSession = await BuildAsync(new FauxProvider(), Options());
        closingSession.BeginClosing();
        try
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                closingSession.RegisterExtensionAsync(new RecordingExtension(), CancellationToken.None));
            Assert.Contains("session is closing", ex.Message);
        }
        finally
        {
            await closingSession.DisposeAsync();
        }
    }

    [Fact]
    public async Task ReloadAsync_and_catalog_through_the_session_swap_references_and_keep_contributions()
    {
        using var res = new TestResources();
        var faux = new FauxProvider();
        var session = await BuildAsync(faux, Options(resources: res.Source("skills")));
        try
        {
            var cat1 = await session.GetResourceCatalogAsync(CancellationToken.None);
            Assert.Empty(cat1.Skills);
            res.Write("skills/b/SKILL.md", "---\nname: beta\ndescription: 乙\n---\n");
            await session.ReloadAsync(ReloadScope.Resources, CancellationToken.None);
            var cat2 = await session.GetResourceCatalogAsync(CancellationToken.None);
            Assert.NotSame(cat1, cat2);
            Assert.Contains(cat2.Skills, s => s.Name == "beta");
            Assert.Empty(cat1.Skills);

            // 目录三栏 + 同引用 + 注册后换引用 + 诊断合并
            Assert.Same(cat2, await session.GetResourceCatalogAsync(CancellationToken.None));
            var ext = new RecordingExtension((host, _) =>
            {
                host.RegisterCommand(new CommandDefinition { Name = "存档", Handler = (_, _, _) => Task.CompletedTask });
                return Task.CompletedTask;
            });
            await session.RegisterExtensionAsync(ext, CancellationToken.None);
            var cat3 = await session.GetResourceCatalogAsync(CancellationToken.None);
            Assert.NotSame(cat2, cat3);
            Assert.Same(cat3, await session.GetResourceCatalogAsync(CancellationToken.None));
            Assert.Contains(cat3.Commands, c => c.Name == "存档" && !c.IsExpand);
            Assert.Contains(cat3.Extensions, e => e.Name == nameof(RecordingExtension));

            await session.RegisterExtensionAsync(new RecordingExtension((host, _) =>
            {
                host.RegisterCommand(new CommandDefinition { Name = "存档", Handler = (_, _, _) => Task.CompletedTask });
                return Task.CompletedTask;
            }), CancellationToken.None);
            var cat4 = await session.GetResourceCatalogAsync(CancellationToken.None);
            Assert.NotSame(cat3, cat4);
            Assert.Contains(cat4.Diagnostics, d => d.Message == "命令重名已忽略：存档（先注册者胜）");
        }
        finally
        {
            await session.DisposeAsync();
        }
    }

    [Fact]
    public async Task Three_members_are_wired_and_virtual_model_from_extension_is_visible_through_session_catalog()
    {
        var faux = new FauxProvider();
        var ext = new RecordingExtension((host, _) =>
        {
            host.RegisterModelRouter(StubVirtualModel.Make());
            return Task.CompletedTask;
        });
        var session = await BuildAsync(faux, Options(new IExtension[] { ext }));
        try
        {
            Assert.NotNull(session);
            Assert.True(typeof(IExtensionHost).IsAssignableFrom(typeof(ExtensionHost)));

            var available = await session.ListAvailableModelsAsync(CancellationToken.None);
            var info = Assert.Single(available, m => m.Ref == new ModelRef("faux", "auto"));
            Assert.True(info.IsVirtual);
            Assert.Equal("自动", info.DisplayName);
            Assert.Equal(1000, info.ContextWindow);
            Assert.Equal(200, info.MaxOutputTokens);
            Assert.True(info.SupportsThinking);
            Assert.True(info.SupportsTools);
            Assert.Null(info.Pricing);
            Assert.NotNull(session.ModelCatalog.Resolve(new ModelRef("faux", "auto")));
            Assert.Contains(await session.ModelCatalog.GetModelsAsync("faux", CancellationToken.None), m => m.Ref == new ModelRef("faux", "auto"));

            var virtualRef = new ModelRef("faux", "auto");
            var seen = new List<AgentSessionEvent>();
            using var sub = session.Subscribe(seen.Add);
            var outcome = session.SetModel(virtualRef);
            Assert.Equal(ModelChangeStatus.AppliedNow, outcome.Status);
            Assert.Equal(virtualRef, outcome.To);
            Assert.Equal(ThinkingLevel.High, outcome.EffectiveThinkingLevel);
            Assert.Equal("auto", session.Status.ModelName);
            Assert.Equal("faux", session.Status.ProviderName);
            Assert.Equal(1000, session.Status.ContextWindow);
            var modelChange = Assert.Single(session.Facts.Index.Path.OfType<ModelChangeEntry>());
            Assert.Equal("faux", modelChange.Provider);
            Assert.Equal("auto", modelChange.ModelId);
            while (session.Dispatcher.Drain(64) > 0) { }
            var changed = Assert.Single(seen, e => e.Kind == AgentSessionEventKind.ModelChanged);
            Assert.Equal(virtualRef, Assert.IsType<ModelChangedPayload>(changed.Payload).To);

            Assert.False(session.HasExtensionHandlers(AgentSessionEventKind.ToolEnded));
            Assert.False(session.HasExtensionHandlers(AgentSessionEventKind.RunStarted));
            var probe = session.RegisterExtensionAsync(new RecordingExtension((host, _) =>
            {
                host.On(AgentSessionEventKind.ToolEnded, _ => { });
                return Task.CompletedTask;
            }), CancellationToken.None);
            await probe;
            Assert.True(session.HasExtensionHandlers(AgentSessionEventKind.ToolEnded));
            await session.ReloadAsync(ReloadScope.Resources, CancellationToken.None);
        }
        finally
        {
            await session.DisposeAsync();
        }
        await Assert.ThrowsAsync<ObjectDisposedException>(() => session.RegisterExtensionAsync(new RecordingExtension(), CancellationToken.None));
        Assert.Throws<ObjectDisposedException>(() => session.HasExtensionHandlers(AgentSessionEventKind.ToolEnded));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => session.ReloadAsync(ReloadScope.Resources, CancellationToken.None));
    }

    [Fact]
    public async Task Factory_failure_cleanup_survives_extension_dispose_exception_and_keeps_original_error()
    {
        var faux = new FauxProvider();
        await using var host = new SessionHost(new TestHost(), new PiSettings(), "w1", null, TestModelRuntime.ForFaux(faux));
        var a = new RecordingExtension(onDispose: () => throw new InvalidOperationException("dispose boom"));
        var b = new RecordingExtension((_, _) => throw new InvalidOperationException("init boom"));

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            host.GetOrCreateSessionAsync("k", Options(new IExtension[] { a, b }), default));

        Assert.Equal("init boom", thrown.Message);    // 原始装配异常优先，不被 A 的 dispose 异常顶替
        Assert.Equal(1, a.DisposeCalls);
        Assert.Equal(0, host.LiveCount);              // 工厂照常把其余部件拆完
        Assert.NotNull(await host.GetOrCreateSessionAsync("k", Options(), default));
        Assert.Equal(1, host.LiveCount);
    }
}

public sealed class ReentrantRegistrationTests
{
    private const string Expected = "不能在 run 内注册扩展（门在 run 手里，等门会自锁）";

    private static async Task SeedAsync(ExtensionTestRig rig)
    {
        await rig.Facts.AppendAsync(new MessageEntry { Message = new UserMessage { Content = MessageContent.From(new string('a', 40)), Timestamp = 1 } }, CancellationToken.None);
        await rig.Facts.AppendAsync(new MessageEntry { Message = Faux.AssistantMessage(new string('b', 40)) }, CancellationToken.None);
        await rig.Facts.AppendAsync(new MessageEntry { Message = new UserMessage { Content = MessageContent.From(new string('c', 40)), Timestamp = 3 } }, CancellationToken.None);
        await rig.Facts.AppendAsync(new MessageEntry { Message = Faux.AssistantMessage(new string('d', 40)) }, CancellationToken.None);
    }

    private static async ValueTask<CompactDecision> RegisterInsideCompactThenApproveAsync(ExtensionTestRig rig, Action<Exception> capture)
    {
        try
        {
            await rig.Registry.RegisterAsync(new RecordingExtension(), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            capture(ex);
        }

        return CompactDecision.Approve();
    }

    private static async ValueTask<NavigateDecision> RegisterInsideNavigateThenApproveAsync(ExtensionTestRig rig, Action<Exception> capture)
    {
        try
        {
            await rig.Registry.RegisterAsync(new RecordingExtension(), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            capture(ex);
        }

        return NavigateDecision.Approve();
    }

    [Fact]
    public async Task OnBeforeCompact_callback_registering_extension_throws_InvalidOperationException_instead_of_deadlocking()
    {
        using var rig = new ExtensionTestRig();
        await SeedAsync(rig);
        rig.State.SetModel("faux-1", "faux", 128_000);
        rig.Faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("摘要")) });
        Exception? captured = null;
        rig.Register(new RecordingExtension((host, _) =>
        {
            host.OnBeforeCompact((_, _) => RegisterInsideCompactThenApproveAsync(rig, ex => captured = ex));
            return Task.CompletedTask;
        }));

        var result = await rig.Loop.CompactAsync(CompactionMode.AfterRun, new CompactionParameters(TargetRatio: 0.0001f), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));

        var ex = Assert.IsType<InvalidOperationException>(captured);
        Assert.Equal(Expected, ex.Message);
        Assert.Equal(CompactionStatus.Completed, result.Status);
        using (rig.Loop.RequireIdleLease()) { }     // 门已释放，后续操作仍可用
    }

    [Fact]
    public async Task OnBeforeNavigate_callback_registering_extension_throws_instead_of_deadlocking()
    {
        using var rig = new ExtensionTestRig();
        var u1 = await rig.Facts.AppendAsync(new MessageEntry { Message = new UserMessage { Content = MessageContent.From("喂"), Timestamp = 1 } }, CancellationToken.None);
        await rig.Facts.AppendAsync(new MessageEntry { Message = Faux.AssistantMessage("嗯") }, CancellationToken.None);
        Exception? captured = null;
        rig.Register(new RecordingExtension((host, _) =>
        {
            host.OnBeforeNavigate((_, _) => RegisterInsideNavigateThenApproveAsync(rig, ex => captured = ex));
            return Task.CompletedTask;
        }));

        await rig.Loop.NavigateTreeAsync(u1.Id, new NavigateOptions(Summarize: false), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));

        var ex = Assert.IsType<InvalidOperationException>(captured);
        Assert.Equal(Expected, ex.Message);
        Assert.Equal(u1.Id, rig.Facts.Index.LeafId);
        using (rig.Loop.RequireIdleLease()) { }     // 门已释放，后续操作仍可用
    }

    [Fact]
    public async Task InitializeAsync_reentrant_register_throws_InvalidOperationException_instead_of_deadlocking()
    {
        using var rig = new ExtensionTestRig();
        Exception? captured = null;
        var a = new RecordingExtension(async (_, ct) =>
        {
            try
            {
                await rig.Registry.RegisterAsync(new RecordingExtension(), ct)
                    .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        });

        await rig.Registry.RegisterAsync(a, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        var ex = Assert.IsType<InvalidOperationException>(captured);
        Assert.Equal(Expected, ex.Message);
        var catalog = await rig.Context.GetCatalogAsync(CancellationToken.None);
        var info = Assert.Single(catalog.Extensions);
        Assert.Equal(nameof(RecordingExtension), info.Name);
        Assert.Equal(0, a.DisposeCalls);

        // 深度已还原：之后正常注册仍可用（否则入口守卫会误拦）
        await rig.Registry.RegisterAsync(new RecordingExtension(), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, (await rig.Context.GetCatalogAsync(CancellationToken.None)).Extensions.Count);
        using (rig.Loop.RequireIdleLease()) { }
    }
}
