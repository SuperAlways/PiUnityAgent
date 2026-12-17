using PiUnityAgent.Hosts.Net8;

namespace PiUnityAgent.Hosts.Net8.Tests;

/// <summary>P6 T1：<see cref="Net8Host"/> 实现 <c>ISecretProtector</c>（Windows DPAPI，CurrentUser 作用域）。</summary>
public class Net8HostSecretProtectorTests
{
    [Fact]
    public void Protect_Unprotect_roundtrip_has_no_plaintext_on_windows()
    {
        if (!OperatingSystem.IsWindows()) return;

        var host = new Net8Host(Path.Combine(Path.GetTempPath(), "pua-p6-n8-" + Guid.NewGuid().ToString("N")));
        var cipher = host.Protect("sk-secret-abc");
        Assert.NotNull(cipher);
        Assert.NotEqual("sk-secret-abc", cipher);
        Assert.DoesNotContain("sk-secret-abc", cipher);
        Assert.Equal("sk-secret-abc", host.Unprotect(cipher));
        Assert.Null(host.Protect(null!));
        Assert.Null(host.Unprotect("不是 base64"));
    }
}
