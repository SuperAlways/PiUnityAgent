using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Host;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Tests;

// P6 Task 11：内置五工具接入工厂第 ④ 步（spec §4.9）。
// T19 目录：有工作区根 → 5 件 Builtin；无根 → 不注册（既有宿主零改动）。
// T20 合并：用户工具同名 → 原位覆盖内置（Custom、总数不变），且程序化调用走用户实现。
// T22 换档：/work 物理根随 SessionHost 的 worldId 切换，旧档文件不删。

/// <summary>与内置 <c>read</c> 同名的用户工具：返回固定文本，用来证明同名原位覆盖后调用的是它。</summary>
file sealed class FakeReadTool : ITool
{
    public string Name => "read";

    public string Description => "user read override";

    public JsonObject Parameters { get; } = new JsonObject
    {
        ["type"] = "object",
        ["properties"] = new JsonObject { ["path"] = new JsonObject { ["type"] = "string" } },
        ["required"] = new JsonArray("path"),
    };

    public SideEffectKind SideEffect => SideEffectKind.Idempotent;

    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;

    public JsonNode? PrepareArguments(JsonObject raw) => null;

    public Task<AgentToolResult> ExecuteAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
        => Task.FromResult(new AgentToolResult
        {
            Content = new ContentBlock[] { new TextContent { Text = "from-mod" } },
        });
}

public sealed class BuiltinToolWiringTests
{
    private static readonly string[] BuiltinNames = { "read", "ls", "grep", "find", "write" };

    [Fact]
    public async Task catalog_has_five_builtin_tools_with_root_and_none_without()
    {
        var ct = CancellationToken.None;

        using var ws = new TempWorkspace();
        var host = new TestHost(workspaceRoot: ws.Root);
        var session = await AgentSessionFactory.BuildAsync(
            "k", new AgentSessionOptions("k", "sys", Array.Empty<ITool>()), "w1", host, null, ct);
        try
        {
            var catalog = await session.GetToolCatalogAsync(ct);
            Assert.Equal(5, catalog.Count);
            Assert.Equal(BuiltinNames, catalog.Select(t => t.Name).ToArray());
            foreach (var info in catalog)
            {
                Assert.Equal(ToolSource.Builtin, info.Source);
                Assert.True(info.IsActive);
                Assert.False(info.RunsOnMainThread);
                Assert.Null(info.SourceName);
                Assert.Null(info.PromptSnippet);
                Assert.Null(info.PromptGuidelines);
            }
        }
        finally
        {
            await ((IAsyncDisposable)session).DisposeAsync();
        }

        // 不实现 IWorkspaceRootSource（或根为空）的宿主：同一份 options 也不注册内置五工具。
        var noRootHost = new TestHost();
        var noRootSession = await AgentSessionFactory.BuildAsync(
            "k", new AgentSessionOptions("k", "sys", Array.Empty<ITool>()), "w1", noRootHost, null, ct);
        try
        {
            var catalog = await noRootSession.GetToolCatalogAsync(ct);
            Assert.DoesNotContain(catalog, t => BuiltinNames.Contains(t.Name));
            Assert.Empty(catalog);
        }
        finally
        {
            await ((IAsyncDisposable)noRootSession).DisposeAsync();
        }
    }

    [Fact]
    public async Task user_tool_with_same_name_replaces_builtin_in_place()
    {
        var ct = CancellationToken.None;

        using var ws = new TempWorkspace();
        var host = new TestHost(workspaceRoot: ws.Root);
        var options = new AgentSessionOptions("k", "sys", new ITool[] { new FakeReadTool() });
        var session = await AgentSessionFactory.BuildAsync("k", options, "w1", host, null, ct);
        try
        {
            var catalog = await session.GetToolCatalogAsync(ct);
            Assert.Equal(5, catalog.Count);
            Assert.Equal(BuiltinNames, catalog.Select(t => t.Name).ToArray());

            var read = Assert.Single(catalog, t => t.Name == "read");
            Assert.Equal(ToolSource.Custom, read.Source);

            var result = await session.RunToolAsync("read", new JsonObject { ["path"] = "/work/x" }, ct);
            Assert.False(result.IsError);
            Assert.Equal("from-mod", Assert.IsType<TextContent>(Assert.Single(result.Content)).Text);
        }
        finally
        {
            await ((IAsyncDisposable)session).DisposeAsync();
        }
    }

    [Fact]
    public async Task work_root_follows_world_switch()
    {
        var ct = CancellationToken.None;

        using var ws = new TempWorkspace();
        var host = new TestHost(workspaceRoot: ws.Root);
        var sessionHost = new SessionHost(host, new PiSettings(), "w1");
        try
        {
            var s1 = await sessionHost.GetOrCreateSessionAsync(
                "c", new AgentSessionOptions("c", "sys", Array.Empty<ITool>()), ct);
            var wrote1 = await s1.RunToolAsync(
                "write", new JsonObject { ["path"] = "/work/a.md", ["content"] = "one" }, ct);
            Assert.False(wrote1.IsError);

            var aPath = Path.Combine(ws.Root, "World_w1", "work", "a.md");
            Assert.True(File.Exists(aPath));
            Assert.Equal("one", File.ReadAllText(aPath));

            await sessionHost.SetWorldAsync("w2", ct);
            var s2 = await sessionHost.GetOrCreateSessionAsync(
                "c2", new AgentSessionOptions("c2", "sys", Array.Empty<ITool>()), ct);
            var wrote2 = await s2.RunToolAsync(
                "write", new JsonObject { ["path"] = "/work/b.md", ["content"] = "two" }, ct);
            Assert.False(wrote2.IsError);

            var bPath = Path.Combine(ws.Root, "World_w2", "work", "b.md");
            Assert.True(File.Exists(bPath));
            Assert.Equal("two", File.ReadAllText(bPath));
            Assert.True(File.Exists(aPath));
            Assert.Equal("one", File.ReadAllText(aPath));

            var read = await s2.RunToolAsync("read", new JsonObject { ["path"] = "/work/b.md" }, ct);
            Assert.False(read.IsError);
            Assert.Equal("two", Assert.IsType<TextContent>(Assert.Single(read.Content)).Text);
        }
        finally
        {
            await sessionHost.DisposeAsync();
        }
    }
}
