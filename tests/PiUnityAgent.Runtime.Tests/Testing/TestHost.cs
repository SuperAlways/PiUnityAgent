using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Host;

namespace PiUnityAgent.Runtime.Tests;

/// <summary>内存版 <see cref="IFetchResponse"/>：假 transport 排队的响应，背后没有连接。</summary>
/// <remarks>
/// <para><b>为什么实现这四个成员</b>：<see cref="IFetchResponse"/> 是 <c>interface : IAsyncDisposable</c>，
/// 成员就 <c>StatusCode</c> / <c>Headers</c> / <c>Body</c> / <c>Abort()</c> 四个——多一个都不用，少一个编译不过。</para>
/// <para><b>为什么 DisposeAsync 返回 <c>default</c></b>：<see cref="Body"/> 是 <see cref="MemoryStream"/>，没有系统句柄要放；
/// 由 <c>default</c>（已完成的 <see cref="ValueTask"/>）交还给 GC，调用方的 <c>await using</c> 照样成立。</para>
/// </remarks>
public sealed class FakeResponse : IFetchResponse
{
    public FakeResponse(int statusCode, string text)
    {
        StatusCode = statusCode;
        Headers = new FetchHeaders();
        Body = new MemoryStream(Encoding.UTF8.GetBytes(text ?? string.Empty));
    }

    /// <inheritdoc />
    public int StatusCode { get; }

    /// <inheritdoc />
    public FetchHeaders Headers { get; }

    /// <inheritdoc />
    public Stream Body { get; }

    /// <summary>内存流没有底层连接可断——空实现（幂等）。</summary>
    public void Abort() { }

    /// <summary>没有真实资源要释放，<c>default</c> 即已完成的 <see cref="ValueTask"/>。</summary>
    public ValueTask DisposeAsync() => default;
}

/// <summary>假 <see cref="ILlmTransport"/>：测试自己 <see cref="Enqueue"/> 一串预置响应，按队列顺序返回。</summary>
public sealed class FakeLlmTransport : ILlmTransport
{
    private readonly object _gate = new object();
    private readonly Queue<IFetchResponse> _responses = new Queue<IFetchResponse>();

    /// <summary>排一个响应；一次 <see cref="SendAsync"/> 取走一个。</summary>
    public void Enqueue(IFetchResponse response)
    {
        lock (_gate) _responses.Enqueue(response);
    }

    /// <summary>最后一次 <see cref="SendAsync"/> 收到的请求（URL / 方法 / 头 / 体）。</summary>
    public FetchRequest? LastRequest { get; private set; }

    /// <summary>最后一次 <see cref="SendAsync"/> 收到的选项（超时 / 响应体上限）。</summary>
    public FetchOptions? LastOptions { get; private set; }

    /// <inheritdoc />
    /// <remarks>队列空时抛 <see cref="InvalidOperationException"/>：测试排了几个响应就该只发几次请求，多出来的是测试写错了。</remarks>
    public Task<IFetchResponse> SendAsync(FetchRequest request, FetchOptions? options, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            LastRequest = request;
            LastOptions = options;
            if (_responses.Count == 0)
                throw new InvalidOperationException("FakeLlmTransport: 队列空");
            return Task.FromResult(_responses.Dequeue());
        }
    }
}

/// <summary>假 <see cref="IMainThread"/>：单测是单线程，编组就是恒等映射。</summary>
public sealed class ImmediateMainThread : IMainThread
{
    /// <summary>测试里调用的那个线程就是"主线程"。</summary>
    public bool IsMainThread => true;

    /// <inheritdoc />
    public async Task InvokeAsync(Func<Task> action, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await action();
    }

    /// <inheritdoc />
    public async Task<T> InvokeAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return await action();
    }
}

/// <summary>固定 <see cref="ISnapshotSource"/>：构造时给什么，<see cref="CaptureAsync"/> 就回什么。</summary>
public sealed class FixedSnapshotSource : ISnapshotSource
{
    private readonly object? _value;

    /// <summary>默认 <c>null</c>（= 没有世界）。</summary>
    public FixedSnapshotSource(object? value = null) => _value = value;

    /// <inheritdoc />
    public Task<object?> CaptureAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(_value);
    }
}

/// <summary><see cref="IPiUnityHost"/> 的测试实现：五样环境能力各给一个内存版（多一个可选 <see cref="WorkspaceRoot"/>）。</summary>
/// <remarks>
/// <para><b>五个属性，没有别的</b>：前四个是 <see cref="IPiUnityHost"/> 的四样环境能力，第五个 <see cref="WorkspaceRoot"/>
/// 是 P6 的可选宿主接缝 <see cref="IWorkspaceRootSource"/>（默认 <c>null</c> → 会话不注册内置五工具）。调用序列的记录归
/// <c>AssemblyTrace</c>（后续 task），不在这里开 <c>Log</c>——一个口子不是四个（<c>24-b</c> §五 / spec §4.5）。</para>
/// <para><b>命名空间</b>：本类型与 <see cref="MemoryFileStore"/> / <see cref="FakeLlmTransport"/> /
/// <see cref="ImmediateMainThread"/> / <see cref="FixedSnapshotSource"/> 同住 <c>PiUnityAgent.Runtime.Tests</c>
/// （文件在 <c>Testing/</c> 子目录，命名空间不跟着进子层），后续 task 的测试直接 <c>new TestHost()</c>，不靠 using。</para>
/// </remarks>
public sealed class TestHost : IPiUnityHost, IWorkspaceRootSource
{
    /// <summary>四样件都可注入；不传就是默认的内存实现。<paramref name="workspaceRoot"/> 是 P6 的可选工作区根（默认 <c>null</c> = 不注册内置五工具）。</summary>
    public TestHost(
        IFileStore? files = null,
        ILlmTransport? transport = null,
        IMainThread? main = null,
        ISnapshotSource? snapshot = null,
        string? workspaceRoot = null)
    {
        Files = files ?? new MemoryFileStore();
        Transport = transport ?? new FakeLlmTransport();
        MainThread = main ?? new ImmediateMainThread();
        Snapshot = snapshot ?? new FixedSnapshotSource();
        WorkspaceRoot = workspaceRoot;
    }

    /// <inheritdoc />
    public IFileStore Files { get; }

    /// <inheritdoc />
    public ILlmTransport Transport { get; }

    /// <inheritdoc />
    public IMainThread MainThread { get; }

    /// <inheritdoc />
    public ISnapshotSource Snapshot { get; }

    /// <summary>P6 可选工作区根（<see cref="IWorkspaceRootSource"/>）：默认 <c>null</c> → 会话不注册内置五工具。</summary>
    public string? WorkspaceRoot { get; }
}
