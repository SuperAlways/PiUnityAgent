using System.Text.Json.Nodes;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Agent;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Host.Assembly;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Tests;

// 工具册（P5.5 Task 8 起）：合并（D-045）、active set、ToolInfo 11 字段。
file sealed class NamedTool : ITool
{
    internal NamedTool(string name, string description = "", ToolExecutionMode executionMode = ToolExecutionMode.Sequential)
    {
        Name = name;
        Description = description;
        ExecutionMode = executionMode;
    }

    public string Name { get; }
    public string Description { get; }
    public JsonObject Parameters { get; } = new JsonObject { ["type"] = "object" };
    public SideEffectKind SideEffect { get; init; } = SideEffectKind.Idempotent;
    public ToolExecutionMode ExecutionMode { get; }

    public JsonNode? PrepareArguments(JsonObject raw) => null;

    public Task<AgentToolResult> ExecuteAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
        => Task.FromResult(new AgentToolResult());
}

public sealed class ToolRegistryTests
{
    private static (ToolRegistry Registry, SessionFacts Facts, SessionState State) NewRegistry(
        IReadOnlyList<ITool>? builtin = null, IReadOnlyList<ITool>? user = null, string key = "k")
    {
        var facts = SessionFacts.Create(null, "w1", key, null);
        var events = new EventDispatcher(key);
        var state = new SessionState(key, events);
        var registry = new ToolRegistry(
            builtin ?? Array.Empty<ITool>(),
            user ?? Array.Empty<ITool>(),
            facts, state, events, Array.Empty<IToolGuard>(), key);
        return (registry, facts, state);
    }

    [Fact]
    public async Task GetCatalog_maps_eleven_fields_and_source()
    {
        var (registry, _, _) = NewRegistry(
            builtin: new ITool[] { new NamedTool("b", "builtin tool") },
            user: new ITool[] { new NamedTool("u", "user tool", ToolExecutionMode.Parallel) });

        var catalog = await registry.GetCatalogAsync(CancellationToken.None);
        Assert.Equal(new[] { "b", "u" }, catalog.Select(t => t.Name));
        var b = catalog[0];
        Assert.Equal("b", b.Label);
        Assert.Equal("builtin tool", b.Description);
        Assert.Equal(ToolSource.Builtin, b.Source);
        Assert.Null(b.SourceName);
        Assert.False(b.RunsOnMainThread);
        Assert.Equal(ToolExecutionMode.Sequential, b.ExecutionMode);
        Assert.True(b.IsActive);
        Assert.Null(b.PromptSnippet);
        Assert.Null(b.PromptGuidelines);
        Assert.Equal(ToolSource.Custom, catalog[1].Source);
        Assert.Equal(ToolExecutionMode.Parallel, catalog[1].ExecutionMode);

        registry.SetActiveTools(Array.Empty<string>());
        Assert.All(await registry.GetCatalogAsync(CancellationToken.None), t => Assert.False(t.IsActive));
    }

    [Fact]
    public void SetActiveTools_returns_effective_names_in_registration_order_and_reports_unknown()
    {
        var (registry, facts, state) = NewRegistry(
            user: new ITool[] { new NamedTool("a"), new NamedTool("b"), new NamedTool("c") });

        var effective = registry.SetActiveTools(new[] { "c", "x", "a", "a" });
        Assert.Equal(new[] { "a", "c" }, effective);
        Assert.Equal(new[] { "a", "c" }, registry.Active.Select(t => t.Name));
        Assert.Equal(new[] { "a", "c" }, state.Status.ActiveToolNames);
        var diagnostic = Assert.Single(facts.Diagnostics);
        Assert.Contains("x", diagnostic.Message);

        Assert.Empty(registry.SetActiveTools(Array.Empty<string>()));
        Assert.Empty(registry.Active);
        Assert.Throws<ArgumentNullException>(() => registry.SetActiveTools(null!));
    }

    [Fact]
    public void Merge_overrides_builtin_in_place_and_keeps_registration_order()
    {
        var builtin = new ITool[] { new NamedTool("a", "builtin-a"), new NamedTool("b", "builtin-b") };
        var userA = new NamedTool("a", "user-a");
        var (registry, _, _) = NewRegistry(builtin: builtin, user: new ITool[] { userA, new NamedTool("c", "user-c") });

        Assert.Equal(new[] { "a", "b", "c" }, registry.Active.Select(t => t.Name));
        Assert.Same(userA, registry.Active[0]);
        Assert.Equal("builtin-b", registry.Active[1].Description);

        var (dupRegistry, _, _) = NewRegistry(user: new ITool[] { new NamedTool("d", "first"), new NamedTool("d", "second") });
        Assert.Single(dupRegistry.Active);
        Assert.Equal("second", dupRegistry.Active[0].Description);
    }

    [Fact]
    public void IsAccumulative_checks_the_whole_registry_not_only_active()
    {
        var acc = new NamedTool("give") { SideEffect = SideEffectKind.Accumulative };
        var idem = new NamedTool("read");
        var (registry, _, _) = NewRegistry(user: new ITool[] { acc, idem });
        registry.SetActiveTools(new[] { "read" });    // acc 不在 active 集里

        Assert.True(registry.IsAccumulative("give"));
        Assert.False(registry.IsAccumulative("read"));
        Assert.False(registry.IsAccumulative("unknown"));
        Assert.False(registry.IsAccumulative(null!));
    }
}

public sealed class DynamicRegistrationTests
{
    private static (ToolRegistry Registry, SessionFacts Facts, SessionState State) New()
    {
        var facts = SessionFacts.Create(null, "w1", "k", null);
        var events = new EventDispatcher("k");
        var state = new SessionState("k", events);
        var registry = new ToolRegistry(Array.Empty<ITool>(), Array.Empty<ITool>(), facts, state, events, Array.Empty<IToolGuard>(), "k");
        return (registry, facts, state);
    }

    [Fact]
    public async Task AddTool_appends_or_replaces_in_place_and_updates_active_and_source_name()
    {
        var (registry, _, state) = New();
        var first = new NamedTool("t1", "一");
        var undoFirst = registry.AddTool(first, ToolSource.Extension, "modA", defaultActive: true);

        var catalog = await registry.GetCatalogAsync(CancellationToken.None);
        Assert.Single(catalog);
        Assert.Equal(ToolSource.Extension, catalog[0].Source);
        Assert.Equal("modA", catalog[0].SourceName);
        Assert.True(catalog[0].IsActive);
        Assert.Equal(new[] { "t1" }, state.Status.ActiveToolNames);

        // 同名原位替换（保持位置）+ SourceName 换新
        var replacement = new NamedTool("t1", "二");
        var undoSecond = registry.AddTool(replacement, ToolSource.Extension, "modB", defaultActive: false);
        catalog = await registry.GetCatalogAsync(CancellationToken.None);
        Assert.Single(catalog);
        Assert.Equal("二", catalog[0].Description);
        Assert.Equal("modB", catalog[0].SourceName);
        Assert.True(catalog[0].IsActive);            // 原 active 集合保留（defaultActive=false 只“不加”）
        Assert.Single(registry.Active);
        Assert.Same(replacement, registry.Active[0]);

        // 另一个扩展的新工具（不激活）→ 追加、不在 active
        var inactive = new NamedTool("t2", "三");
        registry.AddTool(inactive, ToolSource.Extension, "modA", defaultActive: false);
        catalog = await registry.GetCatalogAsync(CancellationToken.None);
        Assert.Equal(new[] { "t1", "t2" }, catalog.Select(t => t.Name));
        Assert.False(catalog[1].IsActive);
        Assert.Equal(new[] { "t1" }, state.Status.ActiveToolNames);

        // undo 恢复快照
        undoSecond();
        Assert.Same(first, registry.Active[0]);
        Assert.Equal("modA", (await registry.GetCatalogAsync(CancellationToken.None))[0].SourceName);

        Assert.Throws<ArgumentNullException>(() => registry.AddTool(null!, ToolSource.Extension, "x", true));
        Assert.Throws<ArgumentException>(() => registry.AddTool(new NamedTool(""), ToolSource.Extension, "x", true));
    }

    [Fact]
    public async Task SetActiveTools_sees_dynamically_added_tools_and_defaultActive_flag_works()
    {
        var (registry, _, state) = New();
        registry.AddTool(new NamedTool("a"), ToolSource.Extension, "m", defaultActive: true);
        registry.AddTool(new NamedTool("b"), ToolSource.Extension, "m", defaultActive: false);

        Assert.Equal(new[] { "a" }, state.Status.ActiveToolNames);
        var effective = registry.SetActiveTools(new[] { "b" });
        Assert.Equal(new[] { "b" }, effective);
        Assert.Equal("b", registry.Active[0].Name);
    }

    [Fact]
    public void Re_registering_a_replaced_tool_reuses_its_cached_adapter()
    {
        var (registry, _, _) = New();
        var first = new NamedTool("t1");
        var replacement = new NamedTool("t1");
        registry.AddTool(first, ToolSource.Extension, "modA", defaultActive: true);
        var firstAdapter = registry.AllAgentTools[0];

        registry.AddTool(replacement, ToolSource.Extension, "modB", defaultActive: false);
        Assert.NotSame(firstAdapter, registry.AllAgentTools[0]);

        // 被替换工具的适配器键仍在新字典里 → 重新注册复用同一适配器（不重建）
        registry.AddTool(first, ToolSource.Extension, "modA", defaultActive: false);
        Assert.Same(firstAdapter, registry.AllAgentTools[0]);
    }

    [Fact]
    public async Task AddGuard_appends_after_constructor_guards_in_registration_order_and_undo_restores()
    {
        var facts = SessionFacts.Create(null, "w1", "k", null);
        var events = new EventDispatcher("k");
        var state = new SessionState("k", events);
        var order = new List<string>();
        IToolGuard Guard(string name) => new OrderGuard(name, order, deny: name == "deny");
        var registry = new ToolRegistry(
            Array.Empty<ITool>(),
            new ITool[] { new NamedTool("t") },
            facts, state, events,
            new IToolGuard[] { Guard("options") }, "k");

        var undo = registry.AddGuard(Guard("ext"));

        var call = new ToolCall { Id = "c1", Name = "t", Arguments = new JsonObject() };
        var before = new BeforeToolCallContext(
            new AssistantMessage { Content = new ContentBlock[] { call }, Api = "", Provider = "p", Model = "m", Usage = new Usage(), StopReason = StopReason.ToolUse, Timestamp = 1 },
            call, new JsonObject(), new AgentContext { Messages = new List<Message>() });
        Assert.Null(await registry.CheckGuardAsync(before, CancellationToken.None));
        Assert.Equal(new[] { "options", "ext" }, order);

        undo();
        order.Clear();
        Assert.Null(await registry.CheckGuardAsync(before, CancellationToken.None));
        Assert.Equal(new[] { "options" }, order);

        Assert.Throws<ArgumentNullException>(() => registry.AddGuard(null!));
    }

    private sealed class OrderGuard : IToolGuard
    {
        private readonly string _name;
        private readonly List<string> _order;
        private readonly bool _deny;

        internal OrderGuard(string name, List<string> order, bool deny) { _name = name; _order = order; _deny = deny; }

        public ValueTask<ToolGuardDecision?> CheckAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
        {
            _order.Add(_name);
            return new ValueTask<ToolGuardDecision?>(_deny ? new ToolGuardDecision { Reason = "deny" } : null);
        }
    }
}
