using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Providers;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Facts;
using PiUnityAgent.Runtime.Host;
using PiUnityAgent.Runtime.Host.Assembly;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Tests;

/// <summary>可记录初始化 / 释放的扩展夹具。</summary>
internal sealed class RecordingExtension : IExtension
{
    private readonly Func<IExtensionHost, CancellationToken, Task>? _onInitialize;
    private readonly Action? _onDispose;

    internal RecordingExtension(
        Func<IExtensionHost, CancellationToken, Task>? onInitialize = null,
        Action? onDispose = null)
    {
        _onInitialize = onInitialize;
        _onDispose = onDispose;
    }

    internal IExtensionHost? Host { get; private set; }
    internal int DisposeCalls { get; private set; }

    public Task InitializeAsync(IExtensionHost host, CancellationToken ct)
    {
        Host = host;
        return _onInitialize is null ? Task.CompletedTask : _onInitialize(host, ct);
    }

    public ValueTask DisposeAsync()
    {
        DisposeCalls++;
        _onDispose?.Invoke();
        return default;
    }
}

/// <summary>P5.7 测试的总装夹具：真实内部件 + 可直接调 <see cref="ExtensionRegistry"/>（不经过 AgentSession）。</summary>
internal sealed class ExtensionTestRig : IDisposable
{
    internal SessionFacts Facts { get; }
    internal EventDispatcher Events { get; }
    internal SessionState State { get; }
    internal ContextAssembler Context { get; }
    internal ToolRegistry Tools { get; }
    internal AgentLoop Loop { get; }
    internal ModelRuntime? Runtime { get; }
    internal ExtensionRegistry Registry { get; }
    internal FauxProvider Faux { get; }
    internal RecordingModelPort? Recording { get; }

    internal ExtensionTestRig(
        string systemPrompt = "你是药老",
        IResourceSource? resources = null,
        IReadOnlyList<ITool>? tools = null,
        IReadOnlyList<IToolGuard>? guards = null,
        bool withRuntime = true,
        bool record = false,
        ISessionStore? store = null,
        Func<FauxProvider, IModelPort>? portFactory = null,
        Func<TimeSpan, CancellationToken, Task>? cacheWarmDelay = null,
        Func<long>? cacheWarmNowTicks = null,
        bool loopUsesRuntime = false)
    {
        Faux = new FauxProvider();
        Facts = SessionFacts.Create(store, "w", "k", null);
        Events = new EventDispatcher("k");
        State = new SessionState("k", Events);
        Context = new ContextAssembler(Facts, resources);
        var guardList = guards ?? Array.Empty<IToolGuard>();
        Tools = new ToolRegistry(
            Array.Empty<ITool>(), tools ?? Array.Empty<ITool>(), Facts, State, Events, guardList, "k");
        Runtime = withRuntime ? TestModelRuntime.ForFaux(Faux) : null;
        IModelPort inner = portFactory?.Invoke(Faux)
            ?? (loopUsesRuntime && Runtime is not null ? (IModelPort)Runtime : new FauxModelPort(Faux));
        IModelPort port = inner;
        if (record)
        {
            Recording = new RecordingModelPort(inner);
            port = Recording;
        }
        Loop = new AgentLoop(
            Facts, Context, Tools, guardList,
            new AgentSessionOptions("k", systemPrompt, Array.Empty<ITool>()),
            new TestHost(), Events, port, State,
            settings: null, retryDelay: null, cacheWarmDelay: cacheWarmDelay, cacheWarmNowTicks: cacheWarmNowTicks);
        Registry = new ExtensionRegistry(Facts, State, Context, Tools, Events, Loop, Runtime);
        Context.AttachExtensionCatalog(Registry.BuildCatalogContribution);
        Loop.AttachExtensions(Registry);
    }

    /// <summary>同步注册（测试便利；生产走 <see cref="AgentLoop"/> 门）。</summary>
    internal T Register<T>(T extension) where T : IExtension
    {
        Registry.RegisterAsync(extension, CancellationToken.None).GetAwaiter().GetResult();
        return extension;
    }

    public void Dispose()
    {
        try { Registry.Dispose(); }
        finally
        {
            Loop.Dispose();
            Tools.Dispose();
            Context.Dispose();
            Facts.Dispose();
            Events.Dispose();
        }
    }
}
