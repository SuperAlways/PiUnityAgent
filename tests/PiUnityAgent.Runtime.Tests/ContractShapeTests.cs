using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Tests;

/// <summary>契约形状断言：只钉最容易抄错的三个枚举。</summary>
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
}
