using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Providers;
using PiUnityAgent.Ai.Providers.Auth;
using PiUnityAgent.Runtime.Host;
using PiUnityAgent.Runtime.Host.Assembly;

namespace PiUnityAgent.Runtime.Tests;

/// <summary>不读环境变量的 <see cref="IAuthContext"/>：测试机上的 <c>OPENAI_API_KEY</c> 等不会翻转"无凭据"断言。</summary>
internal sealed class NoEnvAuthContext : IAuthContext
{
    public Task<string?> EnvAsync(string name, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
    public Task<bool> FileExistsAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult(false);
}

/// <summary><see cref="ModelRuntime"/> 的测试工厂：一律注入 <see cref="NoEnvAuthContext"/>。</summary>
internal static class TestModelRuntime
{
    internal static ModelRuntime Create(IPiUnityHost? host = null, bool registerBuiltIns = false)
        => new(host ?? new TestHost(), credentials: null, registerBuiltIns, new NoEnvAuthContext());

    internal static ModelRuntime ForFaux(FauxProvider faux, IPiUnityHost? host = null)
    {
        var rt = Create(host);
        rt.Models.SetProvider(faux.Provider);
        return rt;
    }
}
