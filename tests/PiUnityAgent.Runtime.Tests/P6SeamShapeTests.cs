using System.Reflection;
using PiUnityAgent.Runtime.Host;

namespace PiUnityAgent.Runtime.Tests;

/// <summary>P6 的宿主可选接缝形状锁（spec §4.2 / §4.11）。</summary>
/// <remarks>
/// <para>两个接口都是<b>新增</b>的可选接缝，不挂在 <see cref="IPiUnityHost"/> 上、不动四子接口成员数（8/1/3/1 由
/// <see cref="HostContractTests"/> 钉住）。</para>
/// <para>宿主「可以不实现」：不实现 <see cref="IWorkspaceRootSource"/>（或返回 null / 空）→ 会话不注册内置文件工具；
/// 不实现 <see cref="ISecretProtector"/>（或 Protect 返回 null）→ 凭据只留内存、不落明文盘。</para>
/// </remarks>
public sealed class P6SeamShapeTests
{
    [Fact]
    public void IWorkspaceRootSource_has_only_WorkspaceRoot_string_nullable()
    {
        var type = typeof(IWorkspaceRootSource);
        Assert.True(type.IsInterface);

        var property = type.GetProperties().Single();
        Assert.Equal("WorkspaceRoot", property.Name);
        Assert.Equal(typeof(string), property.PropertyType);
        Assert.Null(property.SetMethod);
        Assert.Equal(NullabilityState.Nullable, new NullabilityInfoContext().Create(property).ReadState);
    }

    [Fact]
    public void ISecretProtector_has_Protect_and_Unprotect_returning_nullable_string()
    {
        var type = typeof(ISecretProtector);
        Assert.True(type.IsInterface);

        var methods = type.GetMethods();
        Assert.Equal(2, methods.Length);
        Assert.Equal(
            new[] { "Protect", "Unprotect" },
            methods.Select(m => m.Name).OrderBy(name => name, StringComparer.Ordinal).ToArray());

        var nullability = new NullabilityInfoContext();
        foreach (var method in methods)
        {
            var parameter = Assert.Single(method.GetParameters());
            Assert.Equal(typeof(string), parameter.ParameterType);
            Assert.Equal(typeof(string), method.ReturnType);
            Assert.Equal(NullabilityState.Nullable, nullability.Create(method.ReturnParameter).ReadState);
        }
    }
}
