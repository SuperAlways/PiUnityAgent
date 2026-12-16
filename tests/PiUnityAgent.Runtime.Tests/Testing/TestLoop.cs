using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Host;
using PiUnityAgent.Runtime.Host.Assembly;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Tests;

/// <summary>测试侧的装配助手：一个能真跑的 <see cref="AgentLoop"/> + 它的 faux 端口 / 分发器 / 事实底座。</summary>
/// <remarks>
/// <para><b>为什么不用 <c>AgentSessionFactory</c></b>：工厂的第 ⑦ 步要从 <c>SessionHost</c> 拿 <c>worldId</c> 与
/// 存储根，而本 task 只想测"循环 + 投影 + 落 entry"这一条线。手装七个件（两个列表都空）比绕过工厂的五个判据便宜。</para>
/// <para><b><paramref name="models"/> 为 <c>null</c> 时给一个默认 faux 端口</b>：<c>Create()</c> 是绝大多数用例的写法，
/// 而它们都要排 faux 响应。要测"根本没有端口"那条路（<c>RunAsync</c> 在 ④ 抛），得自己装——见
/// <c>RunLifecycleTests.Run_without_a_model_port_throws_InvalidOperationException</c>：那里的 <c>null</c> 必须真的传到
/// <see cref="AgentLoop"/>，被这里悄悄补一个端口就测不到了。</para>
/// <para><b>返回值里的 <see cref="FauxModelPort"/> 恒非 null</b>：即使调用方传了别的端口，也另造一个（不接线）返回，
/// 好让调用点的解构形状固定。传自定义端口的用例不该用那个 <c>faux</c>——它背后没有循环。</para>
/// </remarks>
internal static class TestLoop
{
    /// <summary>装一个 loop；<paramref name="store"/> 为 <c>null</c> = 只进索引、不落盘；<paramref name="tools"/> 为 <c>null</c> = 没有工具；
    /// <paramref name="resources"/> 为 <c>null</c> = 只有人设、无世界书与技能；<paramref name="model"/> 为 <c>null</c> = 不限模型策略。</summary>
    internal static (AgentLoop Loop, FauxModelPort Faux, EventDispatcher Events, SessionFacts Facts)
        Create(
            string systemPrompt = "sys",
            ISessionStore? store = null,
            IModelPort? models = null,
            IReadOnlyList<ITool>? tools = null,
            IResourceSource? resources = null,
            ModelOptions? model = null,
            PiSettings? settings = null,
            Func<TimeSpan, CancellationToken, Task>? retryDelay = null,
            Func<TimeSpan, CancellationToken, Task>? cacheWarmDelay = null,
            Func<long>? cacheWarmNowTicks = null)
    {
        var (loop, faux, events, facts, _) = CreateWithRegistry(
            systemPrompt, store, models, tools, resources, model, settings, retryDelay, cacheWarmDelay, cacheWarmNowTicks);
        return (loop, faux, events, facts);
    }

    /// <summary>同 <see cref="Create"/>，并把工具册也交出来（测 <c>SetActiveTools</c> 等注册表行为用）。</summary>
    internal static (AgentLoop Loop, FauxModelPort Faux, EventDispatcher Events, SessionFacts Facts, ToolRegistry Registry)
        CreateWithRegistry(
            string systemPrompt = "sys",
            ISessionStore? store = null,
            IModelPort? models = null,
            IReadOnlyList<ITool>? tools = null,
            IResourceSource? resources = null,
            ModelOptions? model = null,
            PiSettings? settings = null,
            Func<TimeSpan, CancellationToken, Task>? retryDelay = null,
            Func<TimeSpan, CancellationToken, Task>? cacheWarmDelay = null,
            Func<long>? cacheWarmNowTicks = null)
    {
        var faux = models as FauxModelPort ?? new FauxModelPort();
        var registryTools = tools ?? Array.Empty<ITool>();

        var facts = SessionFacts.Create(store, "w", "k", null);
        var events = new EventDispatcher("k");
        var state = new SessionState("k", events);
        var options = new AgentSessionOptions("k", systemPrompt, registryTools) { Model = model };

        var registry = new ToolRegistry(Array.Empty<ITool>(), registryTools, facts, state, events, Array.Empty<IToolGuard>(), "k");
        var loop = new AgentLoop(
            facts,
            new ContextAssembler(facts, resources),
            registry,
            Array.Empty<IToolGuard>(),
            options,
            new TestHost(),
            events,
            models ?? faux,
            state,
            settings,
            retryDelay,
            cacheWarmDelay,
            cacheWarmNowTicks);

        return (loop, faux, events, facts, registry);
    }
}
