using System.Collections.Generic;
using System.Linq;
using PiUnityAgent.Ai.Types;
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
