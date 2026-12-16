using System.Reflection;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Host;

namespace PiUnityAgent.Runtime.Tests;

/// <summary>P5.9 的宿主可选接缝与 <see cref="IMainThreadTool"/> 的形状锁（spec §4.3 / §4.4 / §4.5）。</summary>
/// <remarks>
/// <para>三个宿主接口（<see cref="IFramePump"/> / <see cref="IFramePumpHost"/> / <see cref="IWorldGenerationSource"/>）
/// 是<b>新增</b>的可选接缝，不挂在 <see cref="IPiUnityHost"/> 上、不动四子接口成员数（8/1/3/1 由
/// <see cref="HostContractTests"/> 钉住）。</para>
/// <para><see cref="IMainThreadTool"/> 是 mod 实现面的第 8 个：空标记接口，<see cref="ITool"/> 仍 8 成员。</para>
/// </remarks>
public sealed class HostSeamShapeTests
{
    private const BindingFlags Declared = BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    // spec §4.3：nowTicks = Stopwatch.GetTimestamp() 口径；恰好 1 个成员 void OnFrame(long)。
    [Fact]
    public void IFramePump_has_exactly_one_member_OnFrame_long()
    {
        var methods = typeof(IFramePump).GetMethods(Declared);
        var m = Assert.Single(methods);
        Assert.Equal("OnFrame", m.Name);
        Assert.Equal(typeof(void), m.ReturnType);
        var ps = m.GetParameters();
        var p = Assert.Single(ps);
        Assert.Equal(typeof(long), p.ParameterType);
        Assert.Equal(1, ContractShapeTests.MemberCount(typeof(IFramePump)));
    }

    // spec §4.3：宿主可自愿实现；注册 / 注销一对，参数是 IFramePump，返回 void。
    [Fact]
    public void IFramePumpHost_has_register_and_unregister()
    {
        var methods = typeof(IFramePumpHost).GetMethods(Declared);
        Assert.Equal(2, methods.Length);
        Assert.Equal(new[] { "RegisterFramePump", "UnregisterFramePump" },
            methods.Select(m => m.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
        foreach (var m in methods)
        {
            Assert.Equal(typeof(void), m.ReturnType);
            var p = Assert.Single(m.GetParameters());
            Assert.Equal(typeof(IFramePump), p.ParameterType);
        }
        Assert.Equal(2, ContractShapeTests.MemberCount(typeof(IFramePumpHost)));
    }

    // spec §4.5：只读 long，宿主（游戏胶水 / mod）持有并更新；Runtime 只读一次。
    [Fact]
    public void IWorldGenerationSource_has_getter_only()
    {
        var prop = Assert.Single(typeof(IWorldGenerationSource).GetProperties(Declared));
        Assert.Equal("WorldGeneration", prop.Name);
        Assert.Equal(typeof(long), prop.PropertyType);
        Assert.True(prop.CanRead);
        Assert.Null(prop.SetMethod);
        Assert.Equal(1, ContractShapeTests.MemberCount(typeof(IWorldGenerationSource)));   // 没有别的成员混进来
    }

    // spec §4.4：空标记；mod 写 class X : ITool, IMainThreadTool。
    [Fact]
    public void IMainThreadTool_is_an_empty_marker_interface()
    {
        var t = typeof(IMainThreadTool);
        Assert.True(t.IsInterface);
        Assert.Empty(t.GetMembers());
        Assert.Empty(t.GetInterfaces());
    }

    // 与既有 F1 同值（8），独立钉一次：IMainThreadTool 是新增的标记接口，不改 ITool 成员账。
    [Fact]
    public void ITool_still_has_eight_members()
        => Assert.Equal(8, ContractShapeTests.MemberCount(typeof(ITool)));
}
