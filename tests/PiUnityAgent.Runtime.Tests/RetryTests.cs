using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Host;
using PiUnityAgent.Runtime.Host.Assembly;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Tests;

/// <summary><c>RetryPolicy.RetryOn</c> 的防御性复制（spec §4.11 / §9.1 T63）：init 收进新集合，源集合事后改动不影响本实例。</summary>
public sealed class RetryPolicyTests
{
    [Fact]
    public void RetryOn_is_copied_on_init_and_null_becomes_empty()
    {
        var source = new HashSet<RetryableError> { RetryableError.RateLimit };
        var policy = new RetryPolicy { RetryOn = source };
        source.Clear();
        Assert.Equal(new[] { RetryableError.RateLimit }, policy.RetryOn.ToArray());
        Assert.Empty((new RetryPolicy { RetryOn = null! }).RetryOn);
        Assert.Equal(4, new RetryPolicy().RetryOn.Count);
    }
}

/// <summary>P5.8 配置下传通道：<see cref="PiSettings"/> 的两项经 <c>AgentLoop ctor</c> 的可选参数落地（不传取默认）。</summary>
public sealed class PiSettingsChannelTests
{
    [Fact]
    public void AgentLoop_takes_health_and_retry_policy_from_settings_or_defaults()
    {
        var settings = new PiSettings
        {
            HealthPolicy = new HealthPolicy { MaxConsecutiveFailures = 7, HeartbeatTimeout = TimeSpan.FromSeconds(9) },
            RetryPolicy = new RetryPolicy { MaxAttempts = 2 },
        };

        using (var loop = NewLoop(settings))
        {
            Assert.Same(settings.HealthPolicy, loop.HealthPolicy);
            Assert.Same(settings.RetryPolicy, loop.RetryPolicy);
            Assert.Equal(7, loop.HealthPolicy.MaxConsecutiveFailures);
            Assert.Equal(2, loop.RetryPolicy.MaxAttempts);
        }

        using (var loop = NewLoop())
        {
            Assert.Equal(3, loop.HealthPolicy.MaxConsecutiveFailures);
            Assert.Equal(30, loop.HealthPolicy.HeartbeatTimeout.TotalSeconds);
            Assert.Equal(3, loop.RetryPolicy.MaxAttempts);
        }
    }

    private static AgentLoop NewLoop(PiSettings? settings = null)
    {
        var facts = SessionFacts.Create(null, "w1", "k", files: null);
        var context = new ContextAssembler(facts, null);
        var events = new EventDispatcher("k");
        var state = new SessionState("k", events);
        var tools = new ToolRegistry(Array.Empty<ITool>(), Array.Empty<ITool>(), facts, state, events, Array.Empty<IToolGuard>(), "k");
        return new AgentLoop(
            facts, context, tools, Array.Empty<IToolGuard>(), AgentSessionOptions.Minimal("k"),
            new TestHost(), events, models: null, state, settings);
    }
}
