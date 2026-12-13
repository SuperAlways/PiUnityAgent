using System.Reflection;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Tests;

/// <summary>契约形状断言：枚举基数 + AgentStatus / ModelRef 的存值与派生计数。</summary>
public sealed class ContractShapeTests
{
    [Fact]
    public void EventKind_has_24_values()
        => Assert.Equal(24, Enum.GetValues(typeof(AgentSessionEventKind)).Length);

    [Fact]
    public void EntryKind_has_11_values()
        => Assert.Equal(11, Enum.GetValues(typeof(EntryKind)).Length);

    [Fact]
    public void ReloadScope_has_three_flags()
    {
        var values = Enum.GetValues(typeof(ReloadScope)).Cast<ReloadScope>()
            .Where(v => v != ReloadScope.All).ToArray();
        Assert.Equal(3, values.Length);
    }

    [Fact]
    public void AgentStatus_has_31_stored_properties()
    {
        var props = typeof(AgentStatus).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanWrite || p.SetMethod is not null)
            .Count();
        Assert.Equal(31, props);
    }

    [Fact]
    public void AgentStatus_has_3_derived_properties()
    {
        var derived = typeof(AgentStatus).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.SetMethod is null).ToArray();
        Assert.Equal(3, derived.Length);
        Assert.Contains(derived, p => p.Name == "IsIdle");
        Assert.Contains(derived, p => p.Name == "IsStreaming");
        Assert.Contains(derived, p => p.Name == "HasUnresolvedQuarantine");
    }

    [Fact]
    public void ModelRef_is_value_type_with_two_parts()
    {
        Assert.True(typeof(ModelRef).IsValueType);
        var r = new ModelRef("anthropic", "claude-3-5");
        Assert.Equal("anthropic/claude-3-5", r.ToDisplayString());
    }
}
