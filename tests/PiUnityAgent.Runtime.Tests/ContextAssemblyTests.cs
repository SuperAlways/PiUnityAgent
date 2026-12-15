using System.Collections.Generic;
using System.Linq;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Host.Assembly;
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
