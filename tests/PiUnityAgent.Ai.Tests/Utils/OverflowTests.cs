using PiUnityAgent.Ai.Types;
using PiUnityAgent.Ai.Utils;

namespace PiUnityAgent.Ai.Tests.Utils;

public class OverflowTests
{
    private static AssistantMessage Error(string message, string provider = "anthropic") => new()
    {
        Content = Array.Empty<ContentBlock>(),
        Api = "messages",
        Provider = provider,
        Model = "test-model",
        Usage = new Usage(),
        StopReason = StopReason.Error,
        ErrorMessage = message,
        Timestamp = 1,
    };

    private static AssistantMessage Stopped(
        StopReason stopReason,
        int input = 0,
        int cacheRead = 0,
        int output = 0) => new()
    {
        Content = Array.Empty<ContentBlock>(),
        Api = "messages",
        Provider = "zai",
        Model = "test-model",
        Usage = new Usage { Input = input, CacheRead = cacheRead, Output = output },
        StopReason = stopReason,
        Timestamp = 1,
    };

    [Fact]
    public void Detects_Anthropic_Request_Too_Large()
    {
        const string text =
            "413 {\"error\":{\"type\":\"request_too_large\",\"message\":\"Request exceeds the maximum size\"}}";

        Assert.True(Overflow.IsContextOverflow(Error(text)));
        Assert.True(Overflow.IsContextOverflow(text));
    }

    [Fact]
    public void Request_Too_Large_Does_Not_Match_Longer_Identifier()
    {
        // 上游用 (?<![a-z0-9_]) / (?![a-z0-9_])；朴素的 /request_too_large/i 会误判这些。
        Assert.False(Overflow.IsContextOverflow("my_request_too_large_helper"));
        Assert.False(Overflow.IsContextOverflow("request_too_large_retry"));
        Assert.False(Overflow.IsContextOverflow("request_too_large2"));
    }

    [Fact]
    public void Request_Too_Large_Still_Matches_With_Punctuation_Boundaries()
    {
        // 词边界的另一个方向：JSON 引号/冒号/句点紧邻时不能漏判。
        Assert.True(Overflow.IsContextOverflow("{\"type\":\"request_too_large\"}"));
        Assert.True(Overflow.IsContextOverflow("type: request_too_large."));
    }

    [Fact]
    public void Detects_OpenCodeGo_Decoded_Body_Exceeds()
    {
        const string text =
            "400: {\"type\":\"error\",\"error\":{\"type\":\"invalid_request_error\","
            + "\"message\":\"Upstream request failed: [invalid_request_error] decoded body exceeds 50331648 bytes\"}}";

        Assert.True(Overflow.IsContextOverflow(Error(text, "opencode-go")));

        // 同一文案在 Retry 侧必须快速失败：否则 "Upstream request failed" 会被当成瞬态错误重试。
        Assert.False(Retry.IsRetryableAssistantError(Error(text, "opencode-go")));
    }

    [Fact]
    public void Overflow_Is_Not_Retryable()
    {
        var message = Error("prompt is too long: 213462 tokens > 200000 maximum");

        Assert.True(Overflow.IsContextOverflow(message));
        Assert.False(Retry.IsRetryableAssistantError(message));
    }

    [Fact]
    public void Throttling_With_Too_Many_Tokens_Is_Not_Overflow()
    {
        // Bedrock 的 ThrottlingException 文案会命中 /too many tokens/i，必须被排除。
        const string text = "Throttling error: Too many tokens, please wait before trying again.";

        Assert.False(Overflow.IsContextOverflow(Error(text, "bedrock")));
        Assert.False(Overflow.IsContextOverflow(text));
    }

    [Fact]
    public void Rate_Limit_With_Too_Many_Tokens_Is_Not_Overflow()
    {
        const string text = "429 rate limit reached: too many tokens in this window";

        Assert.False(Overflow.IsContextOverflow(Error(text, "zai")));
        Assert.True(Retry.IsRetryableAssistantError(Error(text, "zai")));
    }

    [Fact]
    public void Service_Unavailable_With_Exceeds_Context_Window_Is_Not_Overflow()
    {
        const string text = "Service unavailable: exceeds the context window";

        Assert.False(Overflow.IsContextOverflow(Error(text, "bedrock")));
    }

    [Fact]
    public void Cerebras_Bodyless_Overflow_Requires_Cerebras_Provider()
    {
        const string text = "400 status code (no body)";

        Assert.True(Overflow.IsContextOverflow(Error(text, "cerebras")));
        // provider 不是 cerebras 时不能命中该特殊形态。
        Assert.False(Overflow.IsContextOverflow(Error(text, "anthropic")));
        // 无 provider 的文本入口无法区分，按上游规则一并识别。
        Assert.True(Overflow.IsContextOverflow(text));
    }

    [Fact]
    public void Silent_Overflow_When_Input_Exceeds_Context_Window()
    {
        // 形态 2：stop 正常结束，但 input + cacheRead 超过窗口（z.ai 静默接受超窗）。
        var message = Stopped(StopReason.Stop, input: 190_000, cacheRead: 20_000);

        Assert.True(Overflow.IsContextOverflow(message, 200_000));
        Assert.False(Overflow.IsContextOverflow(message, 300_000));
        Assert.False(Overflow.IsContextOverflow(message));
    }

    [Fact]
    public void Silent_Overflow_Ignores_Non_Stop_Reasons()
    {
        var message = Stopped(StopReason.ToolUse, input: 190_000, cacheRead: 20_000);

        Assert.False(Overflow.IsContextOverflow(message, 200_000));
    }

    [Fact]
    public void Length_Stop_With_Zero_Output_Filling_Context_Is_Overflow()
    {
        // 形态 3：Xiaomi MiMo 把输入截到刚好填满窗口，length + output=0。
        var message = Stopped(StopReason.Length, input: 198_000, cacheRead: 0, output: 0);

        Assert.True(Overflow.IsContextOverflow(message, 200_000));
        // 未填满 99% 时不是溢出。
        Assert.False(Overflow.IsContextOverflow(
            Stopped(StopReason.Length, input: 150_000, cacheRead: 0, output: 0), 200_000));
        // 有输出余量时不是溢出。
        Assert.False(Overflow.IsContextOverflow(
            Stopped(StopReason.Length, input: 198_000, cacheRead: 0, output: 10), 200_000));
    }

    [Fact]
    public void IsRecoverableLength_Tracks_Desired_Max_Output()
    {
        Assert.True(Overflow.IsRecoverableLength(
            Stopped(StopReason.Length, input: 100, output: 10), desiredMaxOutput: 100));
        Assert.False(Overflow.IsRecoverableLength(
            Stopped(StopReason.Length, input: 100, output: 100), desiredMaxOutput: 100));
        Assert.False(Overflow.IsRecoverableLength(
            Stopped(StopReason.Length, input: 100, output: 10), desiredMaxOutput: 0));
        Assert.False(Overflow.IsRecoverableLength(
            Stopped(StopReason.Stop, input: 100, output: 0), desiredMaxOutput: 100));
    }

    [Fact]
    public void GetOverflowPatterns_Exposes_The_Full_Upstream_Table()
    {
        var patterns = Overflow.GetOverflowPatterns();

        Assert.Equal(28, patterns.Count);
        // request_too_large 的词边界版本在表里，且不匹配更长的标识符。
        Assert.Contains(patterns, p =>
            p.IsMatch("{\"type\":\"request_too_large\"}") && !p.IsMatch("custom_request_too_large"));
    }

    [Theory]
    [InlineData("prompt is too long: 213462 tokens > 200000 maximum")]
    [InlineData("prompt exceeds max length")]
    [InlineData("request_too_large")]
    [InlineData("decoded body exceeds 50331648 bytes")]
    [InlineData("input is too long for requested model")]
    [InlineData("Your input exceeds the context window of this model")]
    [InlineData("Requested token count exceeds the model's maximum context length of 131072 tokens")]
    [InlineData("Context Window exceeded for given call")]
    [InlineData("The input token count (1196265) exceeds the maximum number of tokens allowed (1048575)")]
    [InlineData("This model's maximum prompt length is 131072 but the request contains 537812 tokens")]
    [InlineData("Please reduce the length of the messages or completion")]
    [InlineData("This endpoint's maximum context length is 131072 tokens")]
    [InlineData("Input length 200000 exceeds the maximum allowed input length of 131072 tokens.")]
    [InlineData("The input (200000 tokens) is longer than the model's context length (131072 tokens).")]
    [InlineData("prompt token count of 200000 exceeds the limit of 131072")]
    [InlineData("the request exceeds the available context size, try increasing it")]
    [InlineData("tokens to keep from the initial prompt is greater than the context length")]
    [InlineData("invalid params, context window exceeds limit")]
    [InlineData("Your request exceeded model token limit: 200000")]
    [InlineData("Prompt contains 200000 tokens, too large for model with 131072 maximum context length")]
    [InlineData("Prompt has 200000 tokens, but the configured context size is 131072 tokens")]
    [InlineData("model_context_window_exceeded")]
    [InlineData("prompt too long; exceeded max context length by 100 tokens")]
    [InlineData("Range of input length should be [1, 131072]")]
    [InlineData("context_length_exceeded")]
    [InlineData("too many tokens")]
    [InlineData("token limit exceeded")]
    [InlineData("413 Payload Too Large")]
    public void Provider_Overflow_Texts_Are_Not_Retryable(string text)
    {
        var message = Error(text, "provider");

        Assert.True(Overflow.IsContextOverflow(message));
        Assert.False(Retry.IsRetryableAssistantError(message));
    }
}
