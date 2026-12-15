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
