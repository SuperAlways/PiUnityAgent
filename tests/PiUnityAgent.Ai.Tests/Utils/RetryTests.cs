using System.Text.RegularExpressions;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Ai.Utils;

namespace PiUnityAgent.Ai.Tests.Utils;

public class RetryTests
{
    private static AssistantMessage Error(string message) => new()
    {
        Content = Array.Empty<ContentBlock>(),
        Api = "faux",
        Provider = "faux",
        Model = "faux-1",
        Usage = new Usage(),
        StopReason = StopReason.Error,
        ErrorMessage = message,
        Timestamp = 1,
    };

    private static AssistantMessage Stop(string text = "ok") => new()
    {
        Content = new ContentBlock[] { new TextContent { Text = text } },
        Api = "faux",
        Provider = "faux",
        Model = "faux-1",
        Usage = new Usage(),
        StopReason = StopReason.Stop,
        Timestamp = 1,
    };

    [Theory]
    [InlineData("GoUsageLimitError", false)]
    [InlineData("insufficient_quota", false)]
    [InlineData("quota exceeded", false)]
    [InlineData("subscription_sharing_usage_limit_exceeded", false)]
    [InlineData("overloaded", true)]
    [InlineData("HTTP 429 Too Many Requests", true)]
    [InlineData("server error", true)]
    [InlineData("connection refused", true)]
    [InlineData("stream ended before message_stop", true)]
    [InlineData("something else", false)]
    public void Classification_Match_Pi_Patterns(string message, bool expected)
        => Assert.Equal(expected, Retry.IsRetryableAssistantError(Error(message)));

    [Fact]
    public void Retry_Includes_Upstream_Sse_Stream_Failed()
    {
        // 上游 retry.ts:83-84 的原样正则；与既有的 upstream.?request.?failed 是两条不同报文。
        Assert.True(Retry.IsRetryableAssistantError(Error("upstream_error: upstream SSE stream failed")));
    }

    [Fact]
    public void Retry_Includes_Google_Malformed_Response()
    {
        // 上游 retry.ts:138：Gemini 原生适配器把瞬时 MALFORMED_RESPONSE stop 格式化为这条文案。
        Assert.True(Retry.IsRetryableAssistantError(Error("provider stopped with: malformed_response")));
    }

    [Fact]
    public void Retry_Includes_Cloudflare_525_And_Api_Error()
    {
        // 525 = Cloudflare 边缘到源站的 TLS 握手失败，通常是源站在重启，重试可成功（上游 retry.ts:53-56）。
        Assert.True(Retry.IsRetryableAssistantError(Error("Cloudflare API error 525: SSL handshake failed")));
        // Anthropic 内部错误（流前 500 / 流中无状态事件）；兼容网关也用它报上游失败（retry.ts:71-74）。
        Assert.True(Retry.IsRetryableAssistantError(Error(
            "{\"type\":\"error\",\"error\":{\"type\":\"api_error\",\"message\":\"Unable to complete this request right now. Please try again.\"}}")));
        // 允许 JSON 里冒号两侧有空白（\\s* 不能写成字面反斜杠）。
        Assert.True(Retry.IsRetryableAssistantError(Error(
            "{ \"type\": \"error\", \"error\": { \"type\": \"api_error\" } }")));

        // 不可重试表先行：永久错误即使带 api_error 形状也不得重试。
        Assert.False(Retry.IsRetryableAssistantError(Error(
            "{\"type\":\"error\",\"error\":{\"type\":\"api_error\"},\"message\":\"insufficient_quota\"}")));
        // 非 api_error 的 400 类错误保持永久失败。
        Assert.False(Retry.IsRetryableAssistantError(Error(
            "{\"type\":\"error\",\"error\":{\"type\":\"invalid_request_error\",\"message\":\"bad field\"}}")));
    }

    [Theory]
    // v1.5.0 → v1.8.0 新增的每一条（Task 9 两条除外），文案取自上游 retry.ts 注释里的真实报文。
    [InlineData("waited 73.4s in queue, reaching this model's admission ceiling of 60s; retry after the hinted delay")]
    [InlineData("Throttling error: Rate exceeded for project 123")]
    [InlineData("Rate increased too quickly; slow down and retry")]
    [InlineData("The provider is temporarily unavailable. Retry shortly.")]
    [InlineData("Connection closed.")]
    [InlineData("read ECONNRESET")]
    [InlineData("connect ETIMEDOUT 1.2.3.4:443")]
    [InlineData("connection reset by peer")]
    [InlineData("Responses websocket connection limit reached")]
    [InlineData("provider finish_reason: error")]
    [InlineData("provider stopped with: error")]
    [InlineData("Provider returned an empty response")]
    [InlineData("Upstream error from Relace: The model stopped before completing the response.")]
    [InlineData("Claude Code's stream from Anthropic was cut short after the reply had begun")]
    [InlineData("The provider ended the response before it was complete.")]
    [InlineData("connection to the provider was reset")]
    [InlineData("provider reported a failure while generating the response")]
    [InlineData("Unable to process request. Repeat the request later.")]
    public void Retry_Includes_V18_Transient_Texts(string message)
        => Assert.True(Retry.IsRetryableAssistantError(Error(message)), message);

    [Fact]
    public void Retry_Bare_Socket_Code_Does_Not_Match_Longer_Identifiers()
    {
        // 上游用 (?<![a-z0-9_])…(?![a-z0-9_]) 限定裸 socket 错误码，避免把 XECONNRESET9 之类当成命中。
        Assert.False(Retry.IsRetryableAssistantError(Error("XECONNRESET9")));
        Assert.False(Retry.IsRetryableAssistantError(Error("ETIMEDOUT_EXTENDED")));
    }

    [Fact]
    public void Retry_Throttling_Prefix_Is_Anchored_To_Start()
    {
        // ^throttling error: 是 formatBedrockError 的前缀约定，出现在报文中间不算。
        Assert.False(Retry.IsRetryableAssistantError(Error("wrapped: throttling error: nope")));
    }

    [Fact]
    public void Non_Error_And_Empty_Message_Are_Not_Retryable()
    {
        Assert.False(Retry.IsRetryableAssistantError(Stop()));
        Assert.False(Retry.IsRetryableAssistantError(Error(string.Empty)));
    }

    [Fact]
    public void MatchTimeout_Is_One_Second_Not_Infinite()
    {
        Assert.Equal(TimeSpan.FromSeconds(1), Retry.MatchTimeout);
        Assert.NotEqual(Regex.InfiniteMatchTimeout, Retry.MatchTimeout);
    }

    [Fact]
    public void Retryable_Patterns_Use_That_Timeout()
    {
        Assert.Equal(Retry.MatchTimeout, Retry.Build(Retry.RetryablePatterns).MatchTimeout);
        Assert.Equal(Retry.MatchTimeout, Retry.Build(Retry.NonRetryablePatterns).MatchTimeout);
    }

    [Fact]
    public void Timeout_Returns_False_Not_Throw()
    {
        // 注入一个必然超时的正则（灾难性回溯），验证 catch 分支
        var pristine = Retry.Build(Retry.RetryablePatterns, TimeSpan.FromMilliseconds(1));
        var pathological = new Regex("(a+)+b", RegexOptions.None, TimeSpan.FromMilliseconds(1));
        var message = Error(new string('a', 100_000));   // 无 'b' → 指数回溯

        Assert.False(Retry.IsRetryableAssistantError(message, pathological, pristine));
        Assert.False(Retry.IsRetryableAssistantError(message, pristine, pathological));
    }

    [Fact]
    public void Long_Normal_Message_Is_Still_Classified()
    {
        // Review Focus 1：4KB 的正常可重试消息在 1 秒内必须判得出来
        var message = Error("connection reset by peer " + new string('x', 4096));
        Assert.True(Retry.IsRetryableAssistantError(message));
    }

    [Fact]
    public void Delay_Is_Exponential_And_Capped_At_Sixty_Seconds()
    {
        Assert.Equal(1_000, Retry.RetryDelayMs(1_000, null, 0));
        Assert.Equal(1_000, Retry.RetryDelayMs(1_000, null, 1));
        Assert.Equal(2_000, Retry.RetryDelayMs(1_000, null, 2));
        Assert.Equal(4_000, Retry.RetryDelayMs(1_000, null, 3));
        Assert.Equal(60_000, Retry.RetryDelayMs(1_000, null, 10));
        Assert.Equal(5_000, Retry.RetryDelayMs(1_000, 5_000, 10));
    }

    [Fact]
    public void Negative_Cap_Clamps_To_Zero()
    {
        // JS setTimeout 对负延迟自动钳 0；.NET Task.Delay(< -1) 抛 ArgumentOutOfRange，
        // 恰好 -1 表示无限等待。负 cap 必须钳成 0，绝不能透传给 Task.Delay。
        Assert.Equal(0, Retry.RetryDelayMs(1_000, -5_000, 1));
        Assert.Equal(0, Retry.RetryDelayMs(1_000, -1, 1));
    }

    [Fact]
    public async Task RetryAssistantCall_Returns_Success_And_Emits_Callbacks_In_Order()
    {
        var calls = new List<string>();
        var attempts = 0;
        var callbacks = new RetryCallbacks
        {
            OnRetryScheduled = (attempt, max, delay, error) =>
            {
                calls.Add($"scheduled:{attempt}:{max}:{delay}:{error}");
                return Task.CompletedTask;
            },
            OnRetryAttemptStart = () =>
            {
                calls.Add("start");
                return Task.CompletedTask;
            },
            OnRetryFinished = (success, attempt, error) =>
            {
                calls.Add($"finished:{success}:{attempt}:{error}");
                return Task.CompletedTask;
            },
        };

        var result = await Retry.RetryAssistantCall(
            () => Task.FromResult(++attempts <= 2 ? Error("overloaded") : Stop()),
            new RetryPolicy
            {
                Enabled = true,
                MaxRetries = 2,
                BaseDelayMs = 0,
            },
            CancellationToken.None,
            callbacks);

        Assert.Equal(StopReason.Stop, result.StopReason);
        Assert.Equal(3, attempts);
        Assert.Equal(
            new[]
            {
                "scheduled:1:2:0:overloaded",
                "start",
                "scheduled:2:2:0:overloaded",
                "start",
                "finished:True:2:",
            },
            calls);
    }

    [Fact]
    public async Task RetryAssistantCall_Exhausted_Returns_Final_Error()
    {
        var result = await Retry.RetryAssistantCall(
            () => Task.FromResult(Error("overloaded")),
            new RetryPolicy { Enabled = true, MaxRetries = 1, BaseDelayMs = 0 },
            CancellationToken.None);

        Assert.Equal(StopReason.Error, result.StopReason);
        Assert.Equal("overloaded", result.ErrorMessage);
    }

    [Fact]
    public async Task RetryAssistantCall_Non_Retryable_Fails_Fast()
    {
        var attempts = 0;
        var result = await Retry.RetryAssistantCall(
            () =>
            {
                attempts++;
                return Task.FromResult(Error("insufficient_quota"));
            },
            new RetryPolicy { Enabled = true, MaxRetries = 5, BaseDelayMs = 0 },
            CancellationToken.None);

        Assert.Equal(1, attempts);
        Assert.Equal(StopReason.Error, result.StopReason);
    }

    [Fact]
    public async Task RetryAssistantCall_Cancelled_Backoff_Returns_Aborted_Without_Error()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var result = await Retry.RetryAssistantCall(
            () => Task.FromResult(Error("overloaded")),
            new RetryPolicy { Enabled = true, MaxRetries = 3, BaseDelayMs = 10 },
            cts.Token);

        Assert.Equal(StopReason.Aborted, result.StopReason);
        Assert.Null(result.ErrorMessage);
    }

    [Fact]
    public async Task Disabled_Policy_Returns_First_Response_Unchanged()
    {
        var attempts = 0;
        var result = await Retry.RetryAssistantCall(
            () =>
            {
                attempts++;
                return Task.FromResult(Error("overloaded"));
            },
            new RetryPolicy { Enabled = false, MaxRetries = 5, BaseDelayMs = 0 },
            CancellationToken.None);

        Assert.Equal(1, attempts);
        Assert.Equal("overloaded", result.ErrorMessage);
    }
}
