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
using PiUnityAgent.Runtime.Facts;
using PiUnityAgent.Runtime.Host;
using PiUnityAgent.Runtime.Host.Assembly;
using PiUnityAgent.Runtime.Types;
using Xunit;

namespace PiUnityAgent.Runtime.Tests;

public sealed class TokenEstimatorTests
{
    [Fact]
    public void EstimateText_rounds_up_and_handles_null_and_empty()
    {
        Assert.Equal(0, TokenEstimator.EstimateText(null));
        Assert.Equal(0, TokenEstimator.EstimateText(""));
        Assert.Equal(1, TokenEstimator.EstimateText("a"));
        Assert.Equal(1, TokenEstimator.EstimateText("abcd"));
        Assert.Equal(2, TokenEstimator.EstimateText("abcde"));
        Assert.Equal(2, TokenEstimator.EstimateChars(5));
        Assert.Equal(0, TokenEstimator.EstimateChars(-3));
    }

    [Fact]
    public void EstimateMessage_covers_all_four_message_kinds()
    {
        var system = new SystemMessage { Content = MessageContent.From("abcdefgh"), Timestamp = 1 };
        Assert.Equal(2, TokenEstimator.EstimateMessage(system));

        var user = new UserMessage { Content = MessageContent.From("abcde"), Timestamp = 1 };
        Assert.Equal(2, TokenEstimator.EstimateMessage(user));

        var assistant = new AssistantMessage
        {
            Content = new ContentBlock[]
            {
                new TextContent { Text = "abcd" },
                new ThinkingContent { Thinking = "efgh" },
                new ToolCall { Id = "c1", Name = "echo", Arguments = new System.Text.Json.Nodes.JsonObject() },
            },
            Api = "a", Provider = "p", Model = "m", Usage = new Usage(), StopReason = StopReason.Stop, Timestamp = 1,
        };
        Assert.Equal(4, TokenEstimator.EstimateMessage(assistant));   // 4 + 4 + (4 + "{}".Length=2) = 14 → 4

        var toolResult = new ToolResultMessage
        {
            ToolCallId = "c1", ToolName = "echo", IsError = false, Timestamp = 1,
            Content = new ContentBlock[] { new TextContent { Text = "12345678" }, new ImageContent { Data = "x", MimeType = "image/png" } },
        };
        Assert.Equal(1202, TokenEstimator.EstimateMessage(toolResult));   // (8 + 4800 + 3) / 4 = 1202
        Assert.Equal(0, TokenEstimator.EstimateMessage(null));
    }

    [Fact]
    public void CalculateContextTokens_prefers_TotalTokens_then_sums_the_four_parts()
    {
        Assert.Equal(0, TokenEstimator.CalculateContextTokens(null));
        Assert.Equal(20, TokenEstimator.CalculateContextTokens(new Usage { Input = 10, Output = 5, CacheRead = 2, CacheWrite = 3 }));
        Assert.Equal(99, TokenEstimator.CalculateContextTokens(new Usage { Input = 10, Output = 5, TotalTokens = 99 }));
    }

    [Fact]
    public void EstimateContextTokens_uses_the_last_valid_assistant_usage_plus_trailing_messages()
    {
        var conversation = new Message[]
        {
            new UserMessage { Content = MessageContent.From("hi"), Timestamp = 1 },
            new AssistantMessage
            {
                Content = new[] { new TextContent { Text = "ok" } }, Api = "a", Provider = "p", Model = "m",
                Usage = new Usage { TotalTokens = 100 }, StopReason = StopReason.Stop, Timestamp = 2,
            },
            new UserMessage { Content = MessageContent.From("12345678"), Timestamp = 3 },   // 2 tokens
            new AssistantMessage
            {
                Content = new[] { new TextContent { Text = "truncated" } }, Api = "a", Provider = "p", Model = "m",
                Usage = new Usage { TotalTokens = 50 }, StopReason = StopReason.Error, Timestamp = 4,   // 无效：Error
            },
        };

        var estimate = TokenEstimator.EstimateContextTokens(conversation);
        Assert.True(estimate.FromUsage);
        Assert.Equal(105, estimate.Tokens);   // 100 + 2（user "12345678"）+ 3（尾部 Error assistant 的 "truncated" 9 字符 → 3）

        var abortedOnly = new Message[]
        {
            new AssistantMessage
            {
                Content = new[] { new TextContent { Text = "abcd" } }, Api = "a", Provider = "p", Model = "m",
                Usage = new Usage { TotalTokens = 100 }, StopReason = StopReason.Aborted, Timestamp = 1,
            },
        };
        var fallback = TokenEstimator.EstimateContextTokens(abortedOnly);
        Assert.False(fallback.FromUsage);
        Assert.Equal(1, fallback.Tokens);
    }

    [Fact]
    public void EstimateMessages_sums_each_message()
        => Assert.Equal(3, TokenEstimator.EstimateMessages(new Message[]
        {
            new UserMessage { Content = MessageContent.From("abcd"), Timestamp = 1 },
            new UserMessage { Content = MessageContent.From("efgh"), Timestamp = 2 },
            new UserMessage { Content = MessageContent.From("ijkl"), Timestamp = 3 },
        }));
}

public sealed class ResourceScannerTests
{
    [Fact]
    public void Scan_reads_skills_lore_personas_and_reports_diagnostics()
    {
        using var res = new TestResources();
        res.Write("skills/a/SKILL.md", "---\nname: alpha\ndescription: 甲技能\n---\n秘密正文不该进目录\n");
        res.Write("skills/b/SKILL.md", "---\nname: beta\ndescription: 乙技能\ndisable-model-invocation: true\n---\n");
        res.Write("skills/c/SKILL.md", "没有 frontmatter 的 SKILL.md\n");
        res.Write("lore/x.md", "世界书正文");
        res.Write("personas/p.md", "人设正文");

        var scan = ResourceScanner.Scan(res.Source("skills", "lore", "personas", "other"));

        Assert.Equal(3, scan.Catalog.Skills.Count);
        var a = scan.Catalog.Skills.Single(s => s.SourcePath == "skills/a/SKILL.md");
        Assert.Equal("alpha", a.Name);
        Assert.Equal("甲技能", a.Description);
        Assert.True(a.ModelVisible);
        var b = scan.Catalog.Skills.Single(s => s.SourcePath == "skills/b/SKILL.md");
        Assert.False(b.ModelVisible);
        var c = scan.Catalog.Skills.Single(s => s.SourcePath == "skills/c/SKILL.md");
        Assert.Equal("c", c.Name);                       // 缺 frontmatter → 目录名兜底
        Assert.Null(c.Description);
        Assert.True(c.ModelVisible);

        Assert.Equal(new[] { "x" }, scan.Catalog.WorldBooks.Select(w => w.Name));
        Assert.Equal("lore/x.md", Assert.Single(scan.Catalog.WorldBooks).SourcePath);
        Assert.Equal(new[] { "世界书正文" }, scan.LoreBlocks);
        Assert.Equal(new[] { "p" }, scan.Catalog.Personas.Select(p => p.Name));
        Assert.Equal("personas/p.md", Assert.Single(scan.Catalog.Personas).SourcePath);

        Assert.Contains(scan.Catalog.Diagnostics, d => d.Severity == DiagnosticSeverity.Warning && d.SourcePath == "skills/c/SKILL.md");
        Assert.Contains(scan.Catalog.Diagnostics, d => d.Severity == DiagnosticSeverity.Info && d.SourcePath == "other");
        Assert.Empty(scan.Catalog.Prompts);
        Assert.Empty(scan.Catalog.Commands);
        Assert.Empty(scan.Catalog.Extensions);
    }

    [Fact]
    public void Scan_of_null_source_is_an_empty_catalog()
    {
        var scan = ResourceScanner.Scan(null);
        Assert.Empty(scan.Catalog.Skills);
        Assert.Empty(scan.Catalog.Personas);
        Assert.Empty(scan.Catalog.WorldBooks);
        Assert.Empty(scan.Catalog.Prompts);
        Assert.Empty(scan.Catalog.Commands);
        Assert.Empty(scan.Catalog.Extensions);
        Assert.Empty(scan.Catalog.Diagnostics);
        Assert.Empty(scan.LoreBlocks);
    }
}

file sealed class FakeSection : IContextSection
{
    private readonly string _text;
    private readonly Action<IContextSectionContext>? _observe;

    internal FakeSection(string name, int order, string text, bool enabled = true, Action<IContextSectionContext>? observe = null)
    {
        Name = name; Order = order; _text = text; IsEnabled = enabled; _observe = observe;
    }

    public string Name { get; }
    public int Order { get; }
    public bool IsEnabled { get; }
    public string Build(IContextSectionContext ctx) { _observe?.Invoke(ctx); return _text; }
}

public sealed class ContextAssemblerTests
{
    private static SessionFacts NewFacts() => SessionFacts.Create(null, "w", "k", null);

    [Fact]
    public async Task Catalog_is_scanned_lazily_cached_and_invalidated()
    {
        using var res = new TestResources();
        res.Write("skills/a/SKILL.md", "---\nname: alpha\n---\n");
        var asm = new ContextAssembler(NewFacts(), res.Source("skills"));

        var first = await asm.GetCatalogAsync(CancellationToken.None);
        var second = await asm.GetCatalogAsync(CancellationToken.None);
        Assert.Same(first, second);
        Assert.Equal("alpha", Assert.Single(first.Skills).Name);

        res.Write("skills/b/SKILL.md", "---\nname: beta\n---\n");
        Assert.Single((await asm.GetCatalogAsync(CancellationToken.None)).Skills);   // 仍缓存
        asm.InvalidateCatalog();
        Assert.Equal(2, (await asm.GetCatalogAsync(CancellationToken.None)).Skills.Count);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => asm.GetCatalogAsync(cts.Token));
    }

    [Fact]
    public void BuildSystemPrompt_emits_the_four_sections_in_order_with_markers()
    {
        using var res = new TestResources();
        res.Write("skills/a/SKILL.md", "---\nname: alpha\ndescription: 甲技能\n---\n秘密正文不该进提示词\n");
        res.Write("lore/world.md", "世界书正文");
        var asm = new ContextAssembler(NewFacts(), res.Source("skills", "lore"));
        asm.AddSection(new FakeSection("现场", 10, "现在的时间是辰时"));

        var prompt = asm.BuildSystemPrompt("你是药老", new AgentStatus(), Array.Empty<Message>(), null, 0);

        var p = prompt.IndexOf("[persona]", StringComparison.Ordinal);
        var l = prompt.IndexOf("[lore]", StringComparison.Ordinal);
        var s = prompt.IndexOf("[skills]", StringComparison.Ordinal);
        var c = prompt.IndexOf("[scene]", StringComparison.Ordinal);
        Assert.True(p == 0 && p < l && l < s && s < c);
        Assert.Contains("[persona]\n你是药老", prompt);
        Assert.Contains("[lore]\n世界书正文", prompt);
        Assert.Contains("[skills]\n- alpha — 甲技能 — skills/a/SKILL.md", prompt);
        Assert.EndsWith("[scene]\n现在的时间是辰时", prompt);
        Assert.DoesNotContain("秘密正文不该进提示词", prompt);

        // 无资源 → 只剩 persona；全空 → ""；ModelVisible=false 的 skill 不出现
        var personaOnly = new ContextAssembler(NewFacts(), null)
            .BuildSystemPrompt("你是药老", new AgentStatus(), Array.Empty<Message>(), null, 0);
        Assert.Equal("[persona]\n你是药老", personaOnly);
        Assert.Equal("", new ContextAssembler(NewFacts(), null)
            .BuildSystemPrompt("", new AgentStatus(), Array.Empty<Message>(), null, 0));

        using var res2 = new TestResources();
        res2.Write("skills/hidden/SKILL.md", "---\nname: hidden\ndisable-model-invocation: true\n---\n");
        var hidden = new ContextAssembler(NewFacts(), res2.Source("skills"))
            .BuildSystemPrompt("", new AgentStatus(), Array.Empty<Message>(), null, 0);
        Assert.Equal("", hidden);
    }

    [Fact]
    public void Context_sections_are_sorted_by_Order_disable_skipped_and_receive_context_values()
    {
        var asm = new ContextAssembler(NewFacts(), null);
        var status = new AgentStatus { SessionKey = "k", ModelName = "m", ContextWindow = 100 };
        var recent = new List<Message> { new UserMessage { Content = MessageContent.From("hi"), Timestamp = 1 } };
        AgentStatus? seenStatus = null;
        IReadOnlyList<Message>? seenRecent = null;
        string? seenSummary = null;
        asm.AddSection(new FakeSection("s20", 20, "B段"));
        asm.AddSection(new FakeSection("s10", 10, "A段"));
        asm.AddSection(new FakeSection("off", 5, "禁用段", enabled: false));
        asm.AddSection(new FakeSection("probe", 30, "C段", observe: ctx =>
        {
            seenStatus = ctx.Status;
            seenRecent = ctx.RecentMessages;
            seenSummary = ctx.CurrentSummary;
        }));

        var prompt = asm.BuildSystemPrompt("p", status, recent, "上次摘要", 0);

        Assert.True(prompt.IndexOf("A段", StringComparison.Ordinal) < prompt.IndexOf("B段", StringComparison.Ordinal));
        Assert.True(prompt.IndexOf("B段", StringComparison.Ordinal) < prompt.IndexOf("C段", StringComparison.Ordinal));
        Assert.DoesNotContain("禁用段", prompt);
        Assert.Same(status, seenStatus);
        Assert.Same(recent, seenRecent);
        Assert.Equal("上次摘要", seenSummary);

        // 同名覆盖：注册两个同名段，只留后者（注册序原位替换）
        var asm2 = new ContextAssembler(NewFacts(), null);
        asm2.AddSection(new FakeSection("same", 10, "旧文本"));
        asm2.AddSection(new FakeSection("same", 10, "新文本"));
        Assert.Single(asm2.Sections);
        var replaced = asm2.BuildSystemPrompt("", new AgentStatus(), Array.Empty<Message>(), null, 0);
        Assert.Contains("新文本", replaced);
        Assert.DoesNotContain("旧文本", replaced);
        Assert.Throws<ArgumentNullException>(() => asm2.AddSection(null!));
    }

    [Fact]
    public void Quotas_truncate_lore_skills_scene_and_persona_never_truncates_below_window()
    {
        // ① window=1000：lore ≤ 1200、scene ≤ 800、skills ≤ 400（按整行）
        using var res = new TestResources();
        res.Write("lore/w.md", new string('L', 5000));
        for (var i = 1; i <= 4; i++)
            res.Write($"skills/s{i}/SKILL.md", $"---\nname: k{i}\ndescription: {new string('d', 100)}\n---\n");
        var asm = new ContextAssembler(NewFacts(), res.Source("skills", "lore"));
        asm.AddSection(new FakeSection("s", 10, new string('S', 2000)));

        var prompt = asm.BuildSystemPrompt("人设", new AgentStatus(), Array.Empty<Message>(), null, 1000);

        Assert.Contains("[lore]\n" + new string('L', 1200) + "…", prompt);
        Assert.DoesNotContain(new string('L', 1201), prompt);
        Assert.Contains("[scene]\n" + new string('S', 800) + "…", prompt);
        Assert.DoesNotContain(new string('S', 801), prompt);
        // skills 配额 400：每行 128 字符（"- " + "k1"(2) + " — "(3) + 100 个 d + " — "(3) + SourcePath(18)）
        // 3 行 + 2 个换行 = 386 ≤ 400；第 4 行放不下 → 整行丢弃 + 末行 "…"
        var line1 = "- k1 — " + new string('d', 100) + " — skills/s1/SKILL.md";
        var line2 = "- k2 — " + new string('d', 100) + " — skills/s2/SKILL.md";
        var line3 = "- k3 — " + new string('d', 100) + " — skills/s3/SKILL.md";
        Assert.Contains("[skills]\n" + line1 + "\n" + line2 + "\n" + line3 + "\n…", prompt);
        Assert.DoesNotContain("skills/s4/SKILL.md", prompt);

        // ② window=4000、persona 5000 字符（1250 token < 4000）→ 原样不截
        var wide = new ContextAssembler(NewFacts(), null)
            .BuildSystemPrompt(new string('P', 5000), new AgentStatus(), Array.Empty<Message>(), null, 4000);
        Assert.StartsWith("[persona]\n" + new string('P', 5000), wide);
    }

    [Fact]
    public void Persona_longer_than_the_context_window_throws()
    {
        var asm = new ContextAssembler(NewFacts(), null);
        var ex = Assert.Throws<InvalidOperationException>(
            () => asm.BuildSystemPrompt(new string('P', 5000), new AgentStatus(), Array.Empty<Message>(), null, 100));
        Assert.Contains("GetContextUsageAsync", ex.Message);
    }
}

file sealed class TestTool : ITool
{
    internal TestTool(string name, string description)
    {
        Name = name;
        Description = description;
    }

    public string Name { get; }
    public string Description { get; }
    public JsonObject Parameters { get; } = new JsonObject { ["type"] = "object" };
    public SideEffectKind SideEffect => SideEffectKind.Idempotent;
    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;
    public JsonNode? PrepareArguments(JsonObject raw) => null;
    public Task<AgentToolResult> ExecuteAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
        => Task.FromResult(new AgentToolResult());
}

public sealed class PreviewAndUsageTests
{
    [Fact]
    public void Preview_shape_has_the_four_fields()
        => Assert.Equal(4, typeof(ContextPreview).GetProperties().Length);

    [Fact]
    public async Task Usage_without_assistant_usage_is_system_plus_tools_plus_messages()
    {
        var tool = new TestTool("echo", "回显");   // Parameters = new JsonObject { ["type"] = "object" } → ToJsonString = {"type":"object"}（17 字符）
        var (loop, _, _, facts, registry) = TestLoop.CreateWithRegistry(systemPrompt: "你是药老", tools: new ITool[] { tool });
        await facts.AppendAsync(new MessageEntry { Message = new UserMessage { Content = MessageContent.From("hi"), Timestamp = 1 } }, CancellationToken.None);
        loop.State.SetModel("m", "p", 100);

        var usage = await loop.GetContextUsageAsync(CancellationToken.None);

        // system: "[persona]\n你是药老" = 14 chars → 4；tools: "echo"(4) + "回显"(2) + 17 = 23 → 6；messages: "hi" → 1
        Assert.Equal(11, usage.Tokens);
        Assert.Equal(100, usage.ContextWindow);
        Assert.Equal(11, usage.Percent);
        Assert.Equal(new[] { "system", "tools", "messages" }, usage.Sections.Select(s => s.Name));
        Assert.Equal(4, usage.Sections[0].Tokens);
        Assert.True(usage.Sections[0].IsEstimated);
        Assert.Equal(6, usage.Sections[1].Tokens);
        Assert.True(usage.Sections[1].IsEstimated);
        Assert.Equal(1, usage.Sections[2].Tokens);
        Assert.True(usage.Sections[2].IsEstimated);

        // 末尾追加一份带 usage 的 assistant：以最后 assistant usage 为准（FromUsage → 不加 system/tools）
        await facts.AppendAsync(new MessageEntry
        {
            Message = Faux.AssistantMessage("ok") with { Usage = new Usage { TotalTokens = 50 } },
        }, CancellationToken.None);
        var withUsage = await loop.GetContextUsageAsync(CancellationToken.None);
        Assert.Equal(50, withUsage.Tokens);
        Assert.Equal(50, withUsage.Sections[2].Tokens);
        Assert.False(withUsage.Sections[2].IsEstimated);

        // 把工具全部停用 → tools 段归零、Tokens 回落
        registry.SetActiveTools(Array.Empty<string>());
        var noTools = await loop.GetContextUsageAsync(CancellationToken.None);
        Assert.Equal(0, noTools.Sections[1].Tokens);
        Assert.Equal(50, noTools.Tokens);                   // FromUsage 时总数与工具无关（usage 已含）
    }

    [Fact]
    public async Task Preview_uses_the_snapshot_system_and_strips_it_from_messages()
    {
        var (loop, _, _, facts) = TestLoop.Create(systemPrompt: "你是药老");
        var u1 = await facts.AppendAsync(new MessageEntry { Message = new UserMessage { Content = MessageContent.From("喂"), Timestamp = 1 } }, CancellationToken.None);
        await facts.AppendAsync(new MessageEntry { Message = Faux.AssistantMessage("嗯", timestamp: 2) }, CancellationToken.None);
        await facts.AppendAsync(new CompactionEntry
        {
            Summary = "旧事", FirstKeptEntryId = u1.Id, TokensBefore = 10,
            SystemMessage = new SystemMessage { Content = MessageContent.From("快照文本"), Timestamp = 5 },
        }, CancellationToken.None);

        var preview = await loop.BuildContextPreviewAsync(CancellationToken.None);

        Assert.Equal("快照文本", preview.SystemPrompt);
        Assert.Equal(3, preview.Messages.Count);             // summary + u1 + a1（快照被剥掉）
        Assert.IsType<UserMessage>(preview.Messages[0]);
        Assert.IsNotType<SystemMessage>(preview.Messages[0]);
        Assert.Equal(3, preview.Sections.Count);
        Assert.Empty(preview.Tools);
    }

    [Fact]
    public async Task Preview_uses_the_assembled_system_prompt_and_filters_tools_to_active()
    {
        using var res = new TestResources();
        res.Write("skills/a/SKILL.md", "---\nname: alpha\ndescription: 甲技能\n---\n秘密正文不该进提示词\n");
        var a = new TestTool("a", "甲");
        var b = new TestTool("b", "乙");
        var (loop, _, _, _, registry) = TestLoop.CreateWithRegistry(
            systemPrompt: "你是药老", tools: new ITool[] { a, b }, resources: res.Source("skills"));
        registry.SetActiveTools(new[] { "b" });

        var preview = await loop.BuildContextPreviewAsync(CancellationToken.None);

        Assert.Contains("[persona]\n你是药老", preview.SystemPrompt);
        Assert.Contains("- alpha — 甲技能 — skills/a/SKILL.md", preview.SystemPrompt);
        Assert.DoesNotContain("秘密正文不该进提示词", preview.SystemPrompt);
        Assert.Equal(new[] { "b" }, preview.Tools.Select(t => t.Name));
        Assert.True(preview.Tools[0].IsActive);
        Assert.Empty(preview.Messages);
    }
}

public sealed class LoopSystemWiringTests
{
    [Fact]
    public async Task Run_counts_resource_warnings_into_status()
    {
        using var res = new TestResources();
        res.Write("skills/c/SKILL.md", "没有 frontmatter\n");
        res.Write("skills/a/SKILL.md", "---\nname: alpha\n---\n");
        var (loop, port, _, _) = TestLoop.Create(resources: res.Source("skills"));
        port.Faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("ok")) });

        await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);

        Assert.Equal(1, loop.State.Status.ResourceErrorCount);
    }

    [Fact]
    public async Task Preview_matches_the_real_request_messages_when_there_are_no_tools()
    {
        var faux = new FauxProvider();
        faux.SetResponses(new[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage("ok")),
            new FauxResponseStep.Response(Faux.AssistantMessage("ok2")),
        });
        var port = new RecordingModelPort(new FauxModelPort(faux));
        var (loop, _, _, _) = TestLoop.Create(models: port, systemPrompt: "你是药老");

        await loop.RunAsync(new UserTrigger("你好"), CancellationToken.None);
        var preview = await loop.BuildContextPreviewAsync(CancellationToken.None);
        await loop.RunAsync(new InjectedTrigger("test"), CancellationToken.None);   // 空批次：请求里没有新 prompt

        var request = port.Transcripts[1];
        var system = Assert.IsType<SystemMessage>(request[0]);
        Assert.Equal(preview.SystemPrompt, EntrySerializer.ExtractText(system.Content));
        Assert.Equal(1 + preview.Messages.Count, request.Count);
        for (var i = 0; i < preview.Messages.Count; i++) Assert.Same(preview.Messages[i], request[i + 1]);
    }

    [Fact]
    public async Task Status_context_tokens_follow_turn_usage_and_recompute_on_model_change()
    {
        var faux = new FauxProvider(new FauxProviderOptions
        {
            Models = new[]
            {
                new FauxModelDefinition { Id = "small", ContextWindow = 1000 },
                new FauxModelDefinition { Id = "big", ContextWindow = 2000 },
            },
        });
        faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage(new string('b', 1000))) });
        var (loop, _, _, _) = TestLoop.Create(models: new FauxModelPort(faux), systemPrompt: "");

        await loop.RunAsync(new UserTrigger(new string('a', 1000)), CancellationToken.None);

        // Faux 估算：input = 1000 字符 → 250；output = 1000 字符 → 250；TotalTokens = 500
        Assert.Equal(500, loop.State.Status.ContextTokens);
        Assert.Equal(1000, loop.State.Status.ContextWindow);
        Assert.Equal(50, loop.State.Status.ContextPercent);

        loop.SetModel(new ModelRef(Faux.DefaultProvider, "big"));
        Assert.Equal(2000, loop.State.Status.ContextWindow);
        Assert.Equal(500, loop.State.Status.ContextTokens);
        Assert.Equal(25, loop.State.Status.ContextPercent);
    }

    [Fact]
    public async Task Usage_after_a_run_uses_the_last_assistant_usage()
    {
        var (loop, port, _, _) = TestLoop.Create(systemPrompt: "s");
        port.Faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("ok")) });

        await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
        var usage = await loop.GetContextUsageAsync(CancellationToken.None);

        // "[persona]\ns" = 11 chars + "hi" = 2 → input ceil(13/4)=4；output "ok" → 1；TotalTokens = 5
        Assert.Equal(5, usage.Tokens);
        Assert.Equal(5, loop.State.Status.ContextTokens);
        var messages = usage.Sections.Single(s => s.Name == "messages");
        Assert.Equal(5, messages.Tokens);
        Assert.False(messages.IsEstimated);
        Assert.Equal(3, usage.Sections.Single(s => s.Name == "system").Tokens);
    }
}

// T10：资源目录按会话隔离——两个 SessionHost / 两份资源各自扫描、互不串（P5.6 AgentSession.GetResourceCatalogAsync）。
public sealed class SessionResourceCatalogTests
{
    [Fact]
    public async Task Resource_catalog_is_per_session()
    {
        using var resA = new TestResources();
        resA.Write("skills/a/SKILL.md", "---\nname: alpha\ndescription: 甲\n---\n");
        using var resB = new TestResources();
        resB.Write("skills/b/SKILL.md", "---\nname: beta\ndescription: 乙\n---\n");

        var hostA = new TestHost();
        var hostB = new TestHost();
        var fauxA = new FauxModelPort();
        var fauxB = new FauxModelPort();
        await using var hA = new SessionHost(hostA, new PiSettings(), "w1", null, TestModelRuntime.ForFaux(fauxA.Faux, hostA));
        await using var hB = new SessionHost(hostB, new PiSettings(), "w1", null, TestModelRuntime.ForFaux(fauxB.Faux, hostB));
        var sA = await hA.GetOrCreateSessionAsync("k", new AgentSessionOptions("k", "", Array.Empty<ITool>()) { Resources = resA.Source("skills") }, default);
        var sB = await hB.GetOrCreateSessionAsync("k", new AgentSessionOptions("k", "", Array.Empty<ITool>()) { Resources = resB.Source("skills") }, default);

        Assert.Equal(new[] { "alpha" }, (await sA.GetResourceCatalogAsync(default)).Skills.Select(s => s.Name));
        Assert.Equal(new[] { "beta" }, (await sB.GetResourceCatalogAsync(default)).Skills.Select(s => s.Name));
    }
}

public sealed class ExtensionCatalogCompositionTests
{
    private static ContextAssembler New(IResourceSource? resources = null)
        => new(SessionFacts.Create(null, "w", "k", null), resources);

    [Fact]
    public async Task Without_contribution_the_three_columns_stay_empty()
    {
        using var asm = New();
        var catalog = await asm.GetCatalogAsync(CancellationToken.None);
        Assert.Empty(catalog.Prompts);
        Assert.Empty(catalog.Commands);
        Assert.Empty(catalog.Extensions);
        Assert.Empty(catalog.Diagnostics);
    }

    [Fact]
    public async Task Contribution_fills_three_columns_merges_and_sorts_diagnostics_and_invalidates_on_change()
    {
        using var asm = New();
        var prompts = new[] { new ResourceItem("本命", "甲", "prompts/a.md", true) };
        var commands = new[]
        {
            new CommandInfo("存档", "立刻存档", null, false),
            new CommandInfo("本命", "甲", "<x>", true),
        };
        var extensions = new[] { new ExtensionInfo("MyMod", "1.2.3", 1) };
        var diagnostics = new[]
        {
            new ResourceDiagnostic("b", "m2", DiagnosticSeverity.Warning),
            new ResourceDiagnostic("a", "m1", DiagnosticSeverity.Warning),
            new ResourceDiagnostic("a", "m0", DiagnosticSeverity.Warning),
        };
        asm.AttachExtensionCatalog(() => new ExtensionCatalogContribution(prompts, commands, extensions, diagnostics));

        var cat1 = await asm.GetCatalogAsync(CancellationToken.None);
        Assert.Same(cat1, await asm.GetCatalogAsync(CancellationToken.None));     // 缓存同一引用
        Assert.Same(prompts[0], Assert.Single(cat1.Prompts));
        Assert.Equal(new[] { "存档", "本命" }, cat1.Commands.Select(c => c.Name));
        Assert.False(cat1.Commands[0].IsExpand);
        Assert.True(cat1.Commands[1].IsExpand);
        Assert.Same(extensions[0], Assert.Single(cat1.Extensions));
        Assert.Equal(new[] { ("a", "m0"), ("a", "m1"), ("b", "m2") },
            cat1.Diagnostics.Select(d => (d.SourcePath, d.Message)));

        // 换贡献 → InvalidateCatalog → 新引用
        var prompts2 = new[] { new ResourceItem("新", "乙", "prompts/b.md", true) };
        asm.AttachExtensionCatalog(() => new ExtensionCatalogContribution(prompts2, commands, extensions, diagnostics));
        var cat2 = await asm.GetCatalogAsync(CancellationToken.None);
        Assert.NotSame(cat1, cat2);
        Assert.Equal("新", Assert.Single(cat2.Prompts).Name);
    }

    [Fact]
    public void RestoreSections_swaps_the_whole_list_back()
    {
        using var asm = New();
        var s1 = new NamedSection("a", 10, "A");
        var s2 = new NamedSection("b", 20, "B");
        var s3 = new NamedSection("c", 30, "C");
        asm.AddSection(s1);
        asm.AddSection(s2);
        var snapshot = asm.Sections;
        asm.AddSection(s3);
        Assert.Equal(new[] { "a", "b", "c" }, asm.Sections.Select(s => s.Name));

        asm.RestoreSections(snapshot);
        Assert.Equal(new[] { "a", "b" }, asm.Sections.Select(s => s.Name));
        Assert.Throws<ArgumentNullException>(() => asm.RestoreSections(null!));
    }

    private sealed class NamedSection : IContextSection
    {
        internal NamedSection(string name, int order, string text) { Name = name; Order = order; _text = text; }
        private readonly string _text;
        public string Name { get; }
        public int Order { get; }
        public bool IsEnabled => true;
        public string Build(IContextSectionContext ctx) => _text;
    }
}
