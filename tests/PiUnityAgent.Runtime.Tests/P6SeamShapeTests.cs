using System.Reflection;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Host;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Tests;

/// <summary>P6 的宿主可选接缝与 P6.3 命令接缝的形状锁（spec §4.2 / §4.10 / §4.11）。</summary>
/// <remarks>
/// <para>两个接口都是<b>新增</b>的可选接缝，不挂在 <see cref="IPiUnityHost"/> 上、不动四子接口成员数（8/1/3/1 由
/// <see cref="HostContractTests"/> 钉住）。</para>
/// <para>宿主「可以不实现」：不实现 <see cref="IWorkspaceRootSource"/>（或返回 null / 空）→ 会话不注册内置文件工具；
/// 不实现 <see cref="ISecretProtector"/>（或 Protect 返回 null）→ 凭据只留内存、不落明文盘。</para>
/// <para><see cref="ICommandRunner"/> 是 P6.3 的第 9 个 mod 实现面（<c>F2</c> 扫描钉住 Runtime 不实现它）：
/// 配了 <see cref="AgentSessionOptions.CommandRunner"/> 才注册内置 <c>run_command</c>。</para>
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

    // —— P6.3：ICommandRunner 契约 + CommandContext / CommandRunResult DTO（spec §4.10）——

    [Fact]
    public void ICommandRunner_has_one_RunAsync_method()
    {
        var type = typeof(ICommandRunner);
        Assert.True(type.IsInterface);

        var method = Assert.Single(type.GetMethods());
        Assert.Equal("RunAsync", method.Name);
        Assert.Equal(
            new[] { typeof(string), typeof(CommandContext), typeof(CancellationToken) },
            method.GetParameters().Select(p => p.ParameterType).ToArray());
        Assert.Equal(typeof(Task<CommandRunResult>), method.ReturnType);
    }

    [Fact]
    public void CommandContext_is_a_record_with_SessionKey()
    {
        var type = typeof(CommandContext);
        Assert.True(type.IsClass);
        // record 的编译器产物（克隆方法）——不是普通 class。
        Assert.Contains(
            type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance),
            m => m.Name == "<Clone>$");

        var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        Assert.Equal(new[] { "SessionKey" }, properties.Select(p => p.Name).ToArray());
        Assert.Equal(typeof(string), properties.Single().PropertyType);

        var ctx = new CommandContext("yaolao/chat");
        Assert.Equal("yaolao/chat", ctx.SessionKey);
        Assert.Equal(new CommandContext("yaolao/chat"), ctx);   // 值相等（record）
    }

    [Fact]
    public void CommandRunResult_has_Output_and_IsError_default_false()
    {
        var properties = typeof(CommandRunResult)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        Assert.Equal(
            new[] { "IsError", "Output" },
            properties.Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
        Assert.Equal(typeof(string), properties.Single(p => p.Name == "Output").PropertyType);
        Assert.Equal(typeof(bool), properties.Single(p => p.Name == "IsError").PropertyType);

        var ok = new CommandRunResult("ok");
        Assert.Equal("ok", ok.Output);
        Assert.False(ok.IsError);

        var bad = new CommandRunResult("bad", true);
        Assert.Equal("bad", bad.Output);
        Assert.True(bad.IsError);
    }
}
