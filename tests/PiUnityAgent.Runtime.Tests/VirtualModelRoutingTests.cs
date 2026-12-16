using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Providers;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Facts;
using PiUnityAgent.Runtime.Host;
using PiUnityAgent.Runtime.Host.Assembly;
using PiUnityAgent.Runtime.Types;
using Xunit;

namespace PiUnityAgent.Runtime.Tests;

/// <summary>P5.9 虚拟路由地基：<see cref="IVirtualModelPort"/> / <see cref="VirtualModelRouter"/> 纯函数 + <see cref="Projector"/> 虚拟折叠谓词。</summary>
/// <remarks>本类只钉 Task 6 的纯函数段（T19 / T29 / T30 的 clamp + T23 / T24 的基础）；会话级 / 路由接点在后续 task 追加。</remarks>
public sealed class VirtualModelRoutingTests
{
    // —— 小工厂：默认指向 faux 默认物理模型的虚拟定义；route 可换 ——

    private static VirtualModelDefinition Def(
        string provider = "v",
        string id = "auto",
        Func<ModelRouteRequest, CancellationToken, Task<ModelRoute>>? route = null)
        => new()
        {
            Provider = provider,
            Id = id,
            Name = "自动",
            ContextWindow = 1000,
            MaxOutputTokens = 200,
            ThinkingLevels = new[] { ThinkingLevel.Low, ThinkingLevel.High },
            Route = route ?? ((_, _) => Task.FromResult(
                new ModelRoute(new ModelRef(Faux.DefaultProvider, Faux.DefaultModelId), ThinkingLevel.Low))),
        };

    private static AssistantMessage Assistant(
        string provider, string model, StopReason stopReason = StopReason.Stop, string? error = null)
        => new()
        {
            Content = new ContentBlock[] { new TextContent { Text = "……" } },
            Api = "faux",
            Provider = provider,
            Model = model,
            Usage = new Usage(),
            StopReason = stopReason,
            ErrorMessage = error,
            Timestamp = 1,
        };

    private static UserMessage User(string text = "hi")
        => new() { Content = MessageContent.From(text), Timestamp = 1 };

    private static SystemMessage System(string text = "sys")
        => new() { Content = MessageContent.From(text), Timestamp = 1 };

    private static MessageEntry AssistantEntry(string id, string provider, string model)
        => new() { Id = id, TimestampUtcTicks = 1, Message = Assistant(provider, model) };

    private static ModelChangeEntry ModelChange(string provider, string modelId)
        => new() { Provider = provider, ModelId = modelId };

    private static CustomEntry StateEntry(ModelRef selected, JsonNode state)
        => new()
        {
            CustomType = VirtualModelRouter.StateCustomType,
            Data = new JsonObject
            {
                ["provider"] = selected.Provider,
                ["modelId"] = selected.ModelId,
                ["state"] = state,
            },
        };

    // —— T19：IVirtualModelPort / FindVirtualModel 与 IModelPort.Resolve 保持物理 only ——

    [Fact]
    public void T19_FindVirtualModel_returns_definition_and_Resolve_stays_physical_only()
    {
        var rt = TestModelRuntime.Create(registerBuiltIns: false);
        var def = Def();
        Assert.True(rt.AddVirtualModel(def));

        var port = (IVirtualModelPort)rt;
        Assert.Same(def, port.FindVirtualModel(new ModelRef("v", "auto")));
        Assert.Null(port.FindVirtualModel(new ModelRef("v", "nope")));
        Assert.Null(port.FindVirtualModel(new ModelRef("other", "auto")));

        // 物理端口不认虚拟（既有断言不动）：Resolve(ModelRef?) 恒 null。
        Assert.Null(((IModelPort)rt).Resolve(new ModelRef("v", "auto")));

        // 同名原位替换后返新定义。
        var replacement = Def();
        Assert.True(rt.AddVirtualModel(replacement));
        Assert.Same(replacement, port.FindVirtualModel(new ModelRef("v", "auto")));

        // 谓词：支持 IVirtualModelPort 的端口按注册表答；null / 不实现的端口一律 false。
        Assert.True(VirtualModelRouter.IsRegisteredVirtual(rt, new ModelRef("v", "auto")));
        Assert.False(VirtualModelRouter.IsRegisteredVirtual(rt, new ModelRef("v", "nope")));
        Assert.False(VirtualModelRouter.IsRegisteredVirtual(null, new ModelRef("v", "auto")));
        Assert.False(VirtualModelRouter.IsRegisteredVirtual(new FauxModelPort(new FauxProvider()), new ModelRef("v", "auto")));
    }

    // —— T29：Projector 只在谓词说"这是虚拟"时把虚拟 model_change 保留为分支模型 ——

    [Fact]
    public void T29_Projector_collapses_virtual_model_change_only_with_predicate()
    {
        var virtualRef = new ModelRef("v", "auto");
        Func<ModelRef, bool> isVirtual = r => r == virtualRef;

        var path = new SessionEntry[]
        {
            ModelChange("v", "auto"),
            new CustomEntry { CustomType = "mymod.x", Data = new JsonObject { ["n"] = 1 } },
            AssistantEntry("a1", "faux", "phys"),
        };

        // 默认 null 谓词：现行规则——后面的 assistant 物理模型覆盖虚拟 model_change。
        Assert.Equal(new ModelRef("faux", "phys"), Projector.Project(path, ThinkingLevel.Medium).Model);
        Projector.ScanState(path, ThinkingLevel.Medium, out var thinkingDefault, out var modelDefault);
        Assert.Equal(ThinkingLevel.Medium, thinkingDefault);
        Assert.Equal(new ModelRef("faux", "phys"), modelDefault);

        // 谓词为真：虚拟 model_change 保持为分支模型，后续 assistant 不覆盖。
        Assert.Equal(virtualRef, Projector.Project(path, ThinkingLevel.Medium, isVirtual).Model);
        Projector.ScanState(path, ThinkingLevel.Medium, out _, out var modelVirtual, isVirtual);
        Assert.Equal(virtualRef, modelVirtual);

        // 再一条物理 model_change 重新开启覆盖：物理 b → assistant c = c。
        var physicalLater = new SessionEntry[]
        {
            ModelChange("v", "auto"),
            AssistantEntry("a1", "faux", "a"),
            ModelChange("faux", "b"),
            AssistantEntry("a2", "faux", "c"),
        };
        Assert.Equal(new ModelRef("faux", "c"), Projector.Project(physicalLater, ThinkingLevel.Medium, isVirtual).Model);
        Projector.ScanState(physicalLater, ThinkingLevel.Medium, out _, out var modelPhysicalLater, isVirtual);
        Assert.Equal(new ModelRef("faux", "c"), modelPhysicalLater);

        // 物理回归：谓词存在也不改物理语义（model_change(physical a) + assistant b → b）。
        var physicalOnly = new SessionEntry[]
        {
            ModelChange("faux", "a"),
            AssistantEntry("a1", "faux", "b"),
        };
        Assert.Equal(new ModelRef("faux", "b"), Projector.Project(physicalOnly, ThinkingLevel.Medium).Model);
        Assert.Equal(new ModelRef("faux", "b"), Projector.Project(physicalOnly, ThinkingLevel.Medium, isVirtual).Model);
        Projector.ScanState(physicalOnly, ThinkingLevel.Medium, out _, out var modelPhysicalOnly, isVirtual);
        Assert.Equal(new ModelRef("faux", "b"), modelPhysicalOnly);

        // 再一条虚拟 model_change 覆盖旧虚拟（v/auto → v/auto2），其后 physical assistant 仍不覆盖。
        Func<ModelRef, bool> anyVirtual = r => r.Provider == "v";
        var replacedVirtual = new SessionEntry[]
        {
            ModelChange("v", "auto"),
            AssistantEntry("a1", "faux", "phys"),
            ModelChange("v", "auto2"),
            AssistantEntry("a2", "faux", "phys2"),
        };
        Projector.ScanState(replacedVirtual, ThinkingLevel.Medium, out _, out var modelReplaced, anyVirtual);
        Assert.Equal(new ModelRef("v", "auto2"), modelReplaced);
        Assert.Equal(new ModelRef("v", "auto2"), Projector.Project(replacedVirtual, ThinkingLevel.Medium, anyVirtual).Model);

        // 虚拟 model_change 后接物理 assistant：谓词为真时仍是虚拟 ref（同 path 的前半段复用）。
        Projector.ScanState(path, ThinkingLevel.Medium, out _, out var afterAssistantVirtual, anyVirtual);
        Assert.Equal(virtualRef, afterAssistantVirtual);
    }

    // —— T30：选择档位按虚拟模型的 ThinkingLevels clamp ——

    [Fact]
    public void ClampSelectionThinking_mirrors_clamp_rules()
    {
        static VirtualModelDefinition WithLevels(IReadOnlyList<ThinkingLevel>? levels)
            => new()
            {
                Provider = "v",
                Id = "auto",
                Name = "自动",
                ThinkingLevels = levels,
                Route = (_, _) => Task.FromResult(new ModelRoute(new ModelRef(Faux.DefaultProvider, Faux.DefaultModelId), ThinkingLevel.Low)),
            };

        // null / 空 → 不约束，原样返回。
        Assert.Equal(ThinkingLevel.Medium, VirtualModelRouter.ClampSelectionThinking(ThinkingLevel.Medium, WithLevels(null)));
        Assert.Equal(ThinkingLevel.Medium, VirtualModelRouter.ClampSelectionThinking(ThinkingLevel.Medium, WithLevels(Array.Empty<ThinkingLevel>())));

        // 包含 → 不变。
        var lowHigh = new[] { ThinkingLevel.Low, ThinkingLevel.High };
        Assert.Equal(ThinkingLevel.Low, VirtualModelRouter.ClampSelectionThinking(ThinkingLevel.Low, WithLevels(lowHigh)));
        Assert.Equal(ThinkingLevel.High, VirtualModelRouter.ClampSelectionThinking(ThinkingLevel.High, WithLevels(lowHigh)));

        // 不包含 → 先向上、再向下（与 ModelOperations.ClampThinkingLevel 同口径）。
        Assert.Equal(ThinkingLevel.High, VirtualModelRouter.ClampSelectionThinking(ThinkingLevel.Medium, WithLevels(lowHigh)));
        Assert.Equal(ThinkingLevel.High, VirtualModelRouter.ClampSelectionThinking(ThinkingLevel.Max, WithLevels(lowHigh)));
        Assert.Equal(ThinkingLevel.Low, VirtualModelRouter.ClampSelectionThinking(ThinkingLevel.Minimal, WithLevels(lowHigh)));
        Assert.Equal(ThinkingLevel.Max, VirtualModelRouter.ClampSelectionThinking(ThinkingLevel.High, WithLevels(new[] { ThinkingLevel.Minimal, ThinkingLevel.Max })));
        Assert.Equal(ThinkingLevel.Max, VirtualModelRouter.ClampSelectionThinking(ThinkingLevel.Medium, WithLevels(new[] { ThinkingLevel.Minimal, ThinkingLevel.Max })));
        Assert.Equal(ThinkingLevel.Minimal, VirtualModelRouter.ClampSelectionThinking(ThinkingLevel.High, WithLevels(new[] { ThinkingLevel.Minimal })));

        // 六档内一个都不支持 → 原样返回（不降级为空）。
        Assert.Equal(ThinkingLevel.Medium, VirtualModelRouter.ClampSelectionThinking(ThinkingLevel.Medium, WithLevels(new[] { (ThinkingLevel)99 })));
    }

    // —— T23 基础：状态 custom 的读取（倒序、跳过坏形状、深拷贝） ——

    [Fact]
    public async Task ReadState_finds_last_matching_custom_and_skips_bad_shapes()
    {
        using var facts = SessionFacts.Create(null, "w", "k", null);
        var selected = new ModelRef("v", "auto");

        await facts.AppendAsync(StateEntry(selected, new JsonObject { ["n"] = 1 }), CancellationToken.None);
        await facts.AppendAsync(new CustomEntry
        {
            CustomType = VirtualModelRouter.StateCustomType,
            Data = JsonValue.Create("不是对象"),     // 坏形状：跳过、不抛
        }, CancellationToken.None);
        await facts.AppendAsync(StateEntry(new ModelRef("other", "model"), new JsonObject { ["n"] = 100 }), CancellationToken.None);
        await facts.AppendAsync(StateEntry(selected, new JsonObject { ["n"] = 2 }), CancellationToken.None);

        var state = VirtualModelRouter.ReadState(facts, selected);
        Assert.NotNull(state);
        Assert.Equal(2, state!.AsObject()["n"]!.GetValue<int>());

        // 深拷贝：改返回值不影响再读。
        state.AsObject()["n"] = 99;
        var again = VirtualModelRouter.ReadState(facts, selected);
        Assert.NotNull(again);
        Assert.Equal(2, again!.AsObject()["n"]!.GetValue<int>());

        // 其他 (provider, modelId) / 大小写不同 → 无匹配。
        Assert.Null(VirtualModelRouter.ReadState(facts, new ModelRef("v", "other")));
        Assert.Null(VirtualModelRouter.ReadState(facts, new ModelRef("V", "auto")));

        // 找到匹配但缺 state 键 → 返回 null，不再往前翻到旧状态。
        await facts.AppendAsync(new CustomEntry
        {
            CustomType = VirtualModelRouter.StateCustomType,
            Data = new JsonObject { ["provider"] = "v", ["modelId"] = "auto" },
        }, CancellationToken.None);
        Assert.Null(VirtualModelRouter.ReadState(facts, selected));
    }

    // —— T24 基础：Previous / Reason 分类 ——

    [Fact]
    public void FindPrevious_skips_error_and_aborted_assistants()
    {
        Assert.Equal(
            new ModelRef("acme", "A"),
            VirtualModelRouter.FindPrevious(new Message[]
            {
                User(),
                Assistant("acme", "A", StopReason.Stop),
                Assistant("acme", "B", StopReason.Error, "boom"),
            }));

        Assert.Null(VirtualModelRouter.FindPrevious(new Message[] { Assistant("acme", "C", StopReason.Aborted) }));
        Assert.Null(VirtualModelRouter.FindPrevious(Array.Empty<Message>()));
        Assert.Null(VirtualModelRouter.FindPrevious(new Message[] { User(), System() }));

        // 跳过错 / 中止的 assistant 继续往前找。
        Assert.Equal(
            new ModelRef("acme", "A"),
            VirtualModelRouter.FindPrevious(new Message[]
            {
                Assistant("acme", "A", StopReason.ToolUse),
                Assistant("acme", "B", StopReason.Aborted),
                Assistant("acme", "C", StopReason.Error, "boom"),
            }));
    }

    [Fact]
    public void ClassifyReason_user_continuation_rules()
    {
        Assert.Equal(ModelRouteReason.User, VirtualModelRouter.ClassifyReason(new Message[] { User() }));
        Assert.Equal(ModelRouteReason.Continuation, VirtualModelRouter.ClassifyReason(new Message[]
        {
            User(), Assistant("acme", "A"), Assistant("acme", "B"),
        }));
        Assert.Equal(ModelRouteReason.User, VirtualModelRouter.ClassifyReason(new Message[]
        {
            User(), Assistant("acme", "A"), User("again"),
        }));
        Assert.Equal(ModelRouteReason.Continuation, VirtualModelRouter.ClassifyReason(Array.Empty<Message>()));
        Assert.Equal(ModelRouteReason.Continuation, VirtualModelRouter.ClassifyReason(new Message[] { System() }));

        // 最后一条 assistant 之后有 user → User（即使它前面也有 assistant / user）。
        Assert.Equal(ModelRouteReason.User, VirtualModelRouter.ClassifyReason(new Message[]
        {
            System(), User(), Assistant("acme", "A"), User("q"), Assistant("acme", "B"), User("last"),
        }));
    }

    // —— T26 纯函数段：RouteAsync 校验 / 状态写入 / Direct / 取消 ——

    [Fact]
    public async Task RouteAsync_rejects_bad_results_and_writes_state_only_when_changed()
    {
        var faux = new FauxProvider();
        var rt = TestModelRuntime.ForFaux(faux);
        var selected = new ModelRef("v", "auto");
        var physicalRef = new ModelRef(Faux.DefaultProvider, Faux.DefaultModelId);
        var messages = new Message[] { User("hi") };

        // def 为 null / Route 为 null → 失败（消息以「虚拟模型路由失败：」开头）。
        using var facts = SessionFacts.Create(null, "w", "k", null);
        var nullDef = await Assert.ThrowsAsync<VirtualModelRouteException>(() =>
            VirtualModelRouter.RouteAsync(null!, selected, ThinkingLevel.Medium, ModelRouteReason.User, messages, null, null, null, rt, facts, CancellationToken.None));
        Assert.StartsWith("虚拟模型路由失败：", nullDef.Message);
        var noRoute = Def() with { Route = null! };
        var noRouteEx = await Assert.ThrowsAsync<VirtualModelRouteException>(() =>
            VirtualModelRouter.RouteAsync(noRoute, selected, ThinkingLevel.Medium, ModelRouteReason.User, messages, null, null, null, rt, facts, CancellationToken.None));
        Assert.StartsWith("虚拟模型路由失败：", noRouteEx.Message);

        // router 抛异常 → 包装 + InnerException 保留。
        var throwing = Def(route: (_, _) => throw new InvalidOperationException("boom"));
        var thrownEx = await Assert.ThrowsAsync<VirtualModelRouteException>(() =>
            VirtualModelRouter.RouteAsync(throwing, selected, ThinkingLevel.Medium, ModelRouteReason.User, messages, null, null, null, rt, facts, CancellationToken.None));
        Assert.Equal("虚拟模型路由失败：boom", thrownEx.Message);
        Assert.IsType<InvalidOperationException>(thrownEx.InnerException);
        Assert.False(typeof(OperationCanceledException).IsAssignableFrom(thrownEx.GetType()));   // 不是 OCE 子类（实现是 sealed 的，走运行时判定）

        // 返回 null → 明确消息。
        var nullResult = Def(route: (_, _) => Task.FromResult<ModelRoute>(null!));
        var nullEx = await Assert.ThrowsAsync<VirtualModelRouteException>(() =>
            VirtualModelRouter.RouteAsync(nullResult, selected, ThinkingLevel.Medium, ModelRouteReason.User, messages, null, null, null, rt, facts, CancellationToken.None));
        Assert.Equal("虚拟模型路由失败：路由器返回 null", nullEx.Message);

        // 返回已注册虚拟 → 拒绝。
        var selfRouted = Def(route: (_, _) => Task.FromResult(new ModelRoute(selected, ThinkingLevel.Low)));
        Assert.True(rt.AddVirtualModel(selfRouted));
        var virtualEx = await Assert.ThrowsAsync<VirtualModelRouteException>(() =>
            VirtualModelRouter.RouteAsync(selfRouted, selected, ThinkingLevel.Medium, ModelRouteReason.User, messages, null, null, null, rt, facts, CancellationToken.None));
        Assert.Equal("虚拟模型路由失败：路由到了虚拟模型：v/auto", virtualEx.Message);

        // 返回未注册物理（无凭据 / 不存在）→ 拒绝。
        var missingTarget = Def(route: (_, _) => Task.FromResult(new ModelRoute(new ModelRef("faux", "nope"), ThinkingLevel.Low)));
        var missingEx = await Assert.ThrowsAsync<VirtualModelRouteException>(() =>
            VirtualModelRouter.RouteAsync(missingTarget, selected, ThinkingLevel.Medium, ModelRouteReason.User, messages, null, null, null, rt, facts, CancellationToken.None));
        Assert.Equal("虚拟模型路由失败：路由目标模型不可用：faux/nope", missingEx.Message);

        // ct 已取消且 router 抛 OCE → 原样抛（不包装）。
        using var cts = new CancellationTokenSource();
        var oce = new OperationCanceledException(cts.Token);
        cts.Cancel();
        var cancelling = Def(route: (_, _) => throw oce);
        var sameOce = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            VirtualModelRouter.RouteAsync(cancelling, selected, ThinkingLevel.Medium, ModelRouteReason.User, messages, null, null, null, rt, facts, cts.Token));
        Assert.Same(oce, sameOce);

        // ct 未取消而 router 抛 OCE → 视为普通异常包装（不是取消）。
        var softCancel = Def(route: (_, _) => throw new OperationCanceledException("router timeout"));
        var wrapped = await Assert.ThrowsAsync<VirtualModelRouteException>(() =>
            VirtualModelRouter.RouteAsync(softCancel, selected, ThinkingLevel.Medium, ModelRouteReason.User, messages, null, null, null, rt, facts, CancellationToken.None));
        Assert.Equal("虚拟模型路由失败：router timeout", wrapped.Message);
        Assert.IsType<OperationCanceledException>(wrapped.InnerException);
    }

    [Fact]
    public async Task RouteAsync_passes_request_through_writes_new_state_as_cloned_custom_and_clamps_thinking()
    {
        var faux = new FauxProvider();
        var rt = TestModelRuntime.ForFaux(faux);
        var selected = new ModelRef("v", "auto");
        var physicalRef = new ModelRef(Faux.DefaultProvider, Faux.DefaultModelId);
        var messages = new Message[] { User("hi") };
        var previous = new ModelRef("faux", "previous");
        var inputState = new JsonObject { ["step"] = 1 };
        var failedMessage = Assistant("faux", "prev", StopReason.Error, "timeout");
        var failed = new FailedRequestInfo(new ModelRef("faux", "prev"), ThinkingLevel.High, failedMessage);

        ModelRouteRequest? captured = null;
        var returnedState = new JsonObject { ["step"] = 2 };
        var def = Def(route: (request, _) =>
        {
            captured = request;
            return Task.FromResult(new ModelRoute(physicalRef, ThinkingLevel.Low, returnedState));
        });
        Assert.True(rt.AddVirtualModel(def));

        using var facts = SessionFacts.Create(null, "w", "k", null);

        var routed = await VirtualModelRouter.RouteAsync(
            def, selected, ThinkingLevel.High, ModelRouteReason.Retry,
            messages, previous, inputState, failed, rt, facts, CancellationToken.None);

        // 请求字段原样（全量消息、State 同引用、Failed 原样）。
        Assert.NotNull(captured);
        Assert.Equal(selected, captured!.Selected);
        Assert.Equal(ThinkingLevel.High, captured.ThinkingLevel);
        Assert.Equal(ModelRouteReason.Retry, captured.Reason);
        Assert.Equal(previous, captured.Previous);
        Assert.Same(inputState, captured.State);
        Assert.Same(messages, captured.Messages);
        Assert.Same(failed, captured.Failed);

        // 返回：物理模型（faux 不支持思考 → clamp 原样 Low）+ 物理 ref。
        Assert.Equal(Faux.DefaultModelId, routed.Physical.Id);
        Assert.Equal(Faux.DefaultProvider, routed.Physical.Provider);
        Assert.Equal(ThinkingLevel.Low, routed.Thinking);
        Assert.Equal(physicalRef, routed.PhysicalRef);

        // 新 state（非 request.State 引用）→ 写一条 custom，data = {provider, modelId, state} camelCase，且是深拷贝。
        var written = Assert.Single(facts.Index.Path.OfType<CustomEntry>());
        Assert.Equal(VirtualModelRouter.StateCustomType, written.CustomType);
        Assert.Equal("{\"provider\":\"v\",\"modelId\":\"auto\",\"state\":{\"step\":2}}", written.Data!.ToJsonString());

        ((JsonObject)returnedState)["step"] = 99;
        Assert.Equal("{\"provider\":\"v\",\"modelId\":\"auto\",\"state\":{\"step\":2}}", written.Data!.ToJsonString());

        // 返回 request.State 同引用 → 不写新条。
        using (var sameFacts = SessionFacts.Create(null, "w", "k", null))
        {
            var returningSame = Def(route: (request, _) => Task.FromResult(new ModelRoute(physicalRef, ThinkingLevel.Low, request.State)));
            var routedSame = await VirtualModelRouter.RouteAsync(
                returningSame, selected, ThinkingLevel.Medium, ModelRouteReason.User,
                messages, null, inputState, null, rt, sameFacts, CancellationToken.None);
            Assert.Equal(physicalRef, routedSame.PhysicalRef);
            Assert.Empty(sameFacts.Index.Path.OfType<CustomEntry>());
        }

        // state 为 null → 不写新条。
        using (var nullStateFacts = SessionFacts.Create(null, "w", "k", null))
        {
            var routedNull = await VirtualModelRouter.RouteAsync(
                Def(), selected, ThinkingLevel.Medium, ModelRouteReason.User,
                messages, null, null, null, rt, nullStateFacts, CancellationToken.None);
            Assert.Equal(physicalRef, routedNull.PhysicalRef);
            Assert.Empty(nullStateFacts.Index.Path.OfType<CustomEntry>());
        }

        // reason = Direct 带新 state → 不写（不读不写）。
        using (var directFacts = SessionFacts.Create(null, "w", "k", null))
        {
            var direct = Def(route: (_, _) => Task.FromResult(new ModelRoute(physicalRef, ThinkingLevel.Low, new JsonObject { ["step"] = 3 })));
            var routedDirect = await VirtualModelRouter.RouteAsync(
                direct, selected, ThinkingLevel.Medium, ModelRouteReason.Direct,
                messages, null, null, null, rt, directFacts, CancellationToken.None);
            Assert.Equal(physicalRef, routedDirect.PhysicalRef);
            Assert.Empty(directFacts.Index.Path.OfType<CustomEntry>());
        }

        // 路由后的 thinking 按物理模型 clamp：reasoning faux 支持 Minimal..High → Max 夹成 High。
        var thinkingFaux = new FauxProvider(new FauxProviderOptions
        {
            Models = new[] { new FauxModelDefinition { Id = "think", Reasoning = true } },
        });
        var thinkingRuntime = TestModelRuntime.ForFaux(thinkingFaux);
        using var clampFacts = SessionFacts.Create(null, "w", "k", null);
        var clampDef = Def(route: (_, _) => Task.FromResult(new ModelRoute(new ModelRef(Faux.DefaultProvider, "think"), ThinkingLevel.Max)));
        var clamped = await VirtualModelRouter.RouteAsync(
            clampDef, selected, ThinkingLevel.Max, ModelRouteReason.Continuation,
            messages, null, null, null, thinkingRuntime, clampFacts, CancellationToken.None);
        Assert.Equal(ThinkingLevel.High, clamped.Thinking);
        Assert.Equal(new ModelRef(Faux.DefaultProvider, "think"), clamped.PhysicalRef);
        Assert.Empty(clampFacts.Index.Path.OfType<CustomEntry>());
    }

    [Fact]
    public async Task RouteAsync_wraps_state_write_failure_into_route_exception()
    {
        var faux = new FauxProvider();
        var rt = TestModelRuntime.ForFaux(faux);
        var selected = new ModelRef("v", "auto");
        var physicalRef = new ModelRef(Faux.DefaultProvider, Faux.DefaultModelId);
        var messages = new Message[] { User("hi") };

        // 第 1 次写 header、第 2 次写 user message、第 3 次（RouteAsync 的 custom）抛 IOException。
        using var facts = SessionFacts.Create(new FailOnAppendStore(3), "w", "k", null);
        await facts.AppendAsync(new MessageEntry { Message = User("hi") }, CancellationToken.None);

        var def = Def(route: (_, _) => Task.FromResult(new ModelRoute(physicalRef, ThinkingLevel.Low, new JsonObject { ["step"] = 1 })));
        var ex = await Assert.ThrowsAsync<VirtualModelRouteException>(() =>
            VirtualModelRouter.RouteAsync(def, selected, ThinkingLevel.Medium, ModelRouteReason.User, messages, null, null, null, rt, facts, CancellationToken.None));

        Assert.Equal("虚拟模型路由状态写入失败：IOException", ex.Message);
        Assert.IsType<IOException>(ex.InnerException);
        Assert.Empty(facts.Index.Path.OfType<CustomEntry>());
    }

    // —— Task 7：ModelController 虚拟选择口径 + Direct 路由 ——

    private static AssistantMessage AssistantWithText(string text)
        => new()
        {
            Content = new ContentBlock[] { new TextContent { Text = text } },
            Api = "faux",
            Provider = Faux.DefaultProvider,
            Model = Faux.DefaultModelId,
            Usage = new Usage(),
            StopReason = StopReason.Stop,
            Timestamp = 1,
        };

    /// <summary>四段可压缩历史（40 字符 × 4，与 <c>CompactionTests.SeedAsync</c> 同口径）。</summary>
    private static async Task SeedConversationAsync(SessionFacts facts)
    {
        await facts.AppendAsync(new MessageEntry { Message = User(new string('a', 40)) }, CancellationToken.None);
        await facts.AppendAsync(new MessageEntry { Message = AssistantWithText(new string('b', 40)) }, CancellationToken.None);
        await facts.AppendAsync(new MessageEntry { Message = User(new string('c', 40)) }, CancellationToken.None);
        await facts.AppendAsync(new MessageEntry { Message = AssistantWithText(new string('d', 40)) }, CancellationToken.None);
    }

    /// <summary>叉树：u1→a1→u2→a2，再从 u1 分出 u3→a3（当前 leaf = a3）。</summary>
    private static async Task<(MessageEntry U1, MessageEntry A2)> SeedForkAsync(SessionFacts facts)
    {
        var u1 = (MessageEntry)await facts.AppendAsync(new MessageEntry { Message = User("u1") }, CancellationToken.None);
        await facts.AppendAsync(new MessageEntry { Message = Assistant(Faux.DefaultProvider, Faux.DefaultModelId) }, CancellationToken.None);
        await facts.AppendAsync(new MessageEntry { Message = User("u2") }, CancellationToken.None);
        var a2 = (MessageEntry)await facts.AppendAsync(new MessageEntry { Message = Assistant(Faux.DefaultProvider, Faux.DefaultModelId) }, CancellationToken.None);
        facts.Index.SetLeaf(u1.Id);
        await facts.AppendAsync(new MessageEntry { Message = User("u3") }, CancellationToken.None);
        await facts.AppendAsync(new MessageEntry { Message = Assistant(Faux.DefaultProvider, Faux.DefaultModelId) }, CancellationToken.None);
        return (u1, a2);
    }

    /// <summary>卡住 run 的工具（同 <c>ModelControlTests.GateTool</c>）：<see cref="ExecuteAsync"/> 完成 started 后等 release。</summary>
    private sealed class GateTool : ITool
    {
        private readonly TaskCompletionSource<bool> _started;
        private readonly Task _release;

        internal GateTool(TaskCompletionSource<bool> started, Task release)
        {
            _started = started;
            _release = release;
        }

        public string Name => "gate";
        public string Description => string.Empty;
        public JsonObject Parameters { get; } = new JsonObject { ["type"] = "object" };
        public SideEffectKind SideEffect => SideEffectKind.Idempotent;
        public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;
        public JsonNode? PrepareArguments(JsonObject raw) => null;

        public async Task<AgentToolResult> ExecuteAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
        {
            _started.TrySetResult(true);
            await _release.ConfigureAwait(false);
            return new AgentToolResult { Content = new ContentBlock[] { new TextContent { Text = "gate-done" } } };
        }
    }

    private static void DrainAll(EventDispatcher events)
    {
        while (events.Drain(64) > 0) { }
    }

    private static (AgentLoop Loop, EventDispatcher Events, SessionFacts Facts, ModelRuntime Runtime) NewVirtualLoop(
        FauxProvider faux,
        VirtualModelDefinition def,
        ModelOptions? model = null,
        IReadOnlyList<ITool>? tools = null,
        PiSettings? settings = null,
        ISessionStore? store = null,
        Func<TimeSpan, CancellationToken, Task>? retryDelay = null,
        string systemPrompt = "sys",
        Func<TimeSpan, CancellationToken, Task>? cacheWarmDelay = null)
    {
        var runtime = TestModelRuntime.ForFaux(faux);
        Assert.True(runtime.AddVirtualModel(def));
        var (loop, _, events, facts) = TestLoop.Create(
            systemPrompt: systemPrompt,
            store: store,
            models: runtime,
            tools: tools,
            model: model,
            settings: settings,
            retryDelay: retryDelay,
            cacheWarmDelay: cacheWarmDelay);
        return (loop, events, facts, runtime);
    }

    private static async Task<AgentSession> NewVirtualSessionAsync(
        FauxProvider faux,
        VirtualModelDefinition def,
        ModelOptions model,
        ISessionStore? store = null,
        IPiUnityHost? host = null,
        PiSettings? settings = null)
    {
        var runtime = TestModelRuntime.ForFaux(faux);
        Assert.True(runtime.AddVirtualModel(def));
        var options = new AgentSessionOptions("k", "sys", Array.Empty<ITool>())
        {
            Model = model,
            Store = store,
        };
        return (AgentSession)await AgentSessionFactory.BuildAsync(
            "k", options, "w1", host ?? new TestHost(), trace: null, CancellationToken.None, runtime, settings)
            .ConfigureAwait(false);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what, int timeoutMs = 5000)
    {
        var started = Stopwatch.GetTimestamp();
        while (!condition())
        {
            if ((Stopwatch.GetTimestamp() - started) * 1000 / Stopwatch.Frequency > timeoutMs)
                throw new TimeoutException("等待超时：" + what);
            await Task.Delay(5).ConfigureAwait(false);
        }
    }

    [Fact]
    public async Task T20_SetModel_virtual_selection_accepts_queues_and_rejects_by_scope_and_policy()
    {
        var virtualRef = new ModelRef("faux", "auto");

        // (1) 空闲：AppliedNow、按虚拟 ThinkingLevels clamp、Status 写选择与 def 窗口、写虚拟 model_change、不调 Route。
        {
            var faux = new FauxProvider();
            var runtime = TestModelRuntime.ForFaux(faux);
            var routeCalls = 0;
            var def = Def(provider: "faux", id: "auto", route: (_, _) =>
            {
                routeCalls++;
                return Task.FromResult(new ModelRoute(new ModelRef(Faux.DefaultProvider, Faux.DefaultModelId), ThinkingLevel.Low));
            });
            Assert.True(runtime.AddVirtualModel(def));
            var (loop, _, events, facts) = TestLoop.Create(models: runtime);

            var seen = new List<AgentSessionEvent>();
            using var sub = events.Subscribe(seen.Add, null);
            var outcome = loop.SetModel(virtualRef);
            Assert.Equal(ModelChangeStatus.AppliedNow, outcome.Status);
            Assert.Null(outcome.From);
            Assert.Equal(virtualRef, outcome.To);
            Assert.Null(outcome.RejectReason);
            Assert.Equal(ThinkingLevel.High, outcome.EffectiveThinkingLevel);   // 默认 Medium 向上 clamp 到 High
            Assert.Equal("auto", loop.State.Status.ModelName);
            Assert.Equal("faux", loop.State.Status.ProviderName);
            Assert.Equal(1000, loop.State.Status.ContextWindow);
            Assert.Equal(ThinkingLevel.High, loop.State.Status.ThinkingLevel);
            var modelEntry = Assert.Single(facts.Index.Path.OfType<ModelChangeEntry>());
            Assert.Equal("faux", modelEntry.Provider);
            Assert.Equal("auto", modelEntry.ModelId);
            Assert.Contains(facts.Index.Path.OfType<ThinkingLevelChangeEntry>(), e => e.ThinkingLevel == "high");
            DrainAll(events);
            var changed = Assert.Single(seen, e => e.Kind == AgentSessionEventKind.ModelChanged);
            var payload = Assert.IsType<ModelChangedPayload>(changed.Payload);
            Assert.Equal(virtualRef, payload.To);
            Assert.Equal(ThinkingLevel.High, payload.EffectiveThinking);
            Assert.Equal(0, routeCalls);   // SetModel 只落选择，不触发 Route
        }

        // (2) 运行中：Queued，下一轮边界应用后 Status 是虚拟选择。
        {
            var faux = new FauxProvider();
            var runtime = TestModelRuntime.ForFaux(faux);
            var routeCalls = 0;
            var def = Def(provider: "faux", id: "auto", route: (_, _) =>
            {
                routeCalls++;
                return Task.FromResult(new ModelRoute(new ModelRef(Faux.DefaultProvider, Faux.DefaultModelId), ThinkingLevel.Low));
            });
            Assert.True(runtime.AddVirtualModel(def));
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var (loop, _, events, facts) = TestLoop.Create(
                models: runtime,
                tools: new ITool[] { new GateTool(started, release.Task) },
                model: new ModelOptions { Default = new ModelRef(Faux.DefaultProvider, Faux.DefaultModelId) });
            faux.SetResponses(new FauxResponseStep[]
            {
                new FauxResponseStep.Response(Faux.AssistantMessage(Faux.ToolCall("gate", new JsonObject(), "call-gate"), StopReason.ToolUse)),
                new FauxResponseStep.Response(Faux.AssistantMessage("done")),
            });

            var seen = new List<AgentSessionEvent>();
            using var sub = events.Subscribe(seen.Add, null);
            var run = loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var queued = loop.SetModel(virtualRef);
            Assert.Equal(ModelChangeStatus.Queued, queued.Status);
            Assert.Equal(virtualRef, queued.To);
            Assert.Equal(ThinkingLevel.High, queued.EffectiveThinkingLevel);
            Assert.Equal(0, routeCalls);

            release.TrySetResult(true);
            var result = await run.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(RunStatus.Completed, result.Status);
            DrainAll(events);

            // 排队的虚拟选择在下一轮边界应用；后续轮（PrepareNextTurn）每次虚拟选择都路由：
            // 上下文窗口由路由物理窗口覆盖，路由不改变 Status 的选择字段 / 不发 ModelChanged。
            Assert.Equal("auto", loop.State.Status.ModelName);
            Assert.Equal("faux", loop.State.Status.ProviderName);
            Assert.Equal(faux.GetModel(Faux.DefaultModelId).ContextWindow, loop.State.Status.ContextWindow);
            Assert.Equal(ThinkingLevel.High, loop.State.Status.ThinkingLevel);
            Assert.Equal(Faux.DefaultModelId, loop.State.Status.LastUsedModel);
            var modelEntry = Assert.Single(facts.Index.Path.OfType<ModelChangeEntry>());
            Assert.Equal("faux", modelEntry.Provider);
            Assert.Equal("auto", modelEntry.ModelId);
            var changed = Assert.Single(seen, e => e.Kind == AgentSessionEventKind.ModelChanged);
            var payload = Assert.IsType<ModelChangedPayload>(changed.Payload);
            Assert.Equal(virtualRef, payload.To);
            Assert.Equal(ThinkingLevel.High, payload.EffectiveThinking);
            Assert.Equal(1, routeCalls);   // 后续轮路由发生（虚拟选择每轮都路由），不是被 SetModel 触发的
        }

        // (3) scope / ModelPolicy.Required 仍拒；未注册且非物理 → 原 RejectNotResolved 文案。
        {
            var faux = new FauxProvider();
            var runtime = TestModelRuntime.ForFaux(faux);
            Assert.True(runtime.AddVirtualModel(Def(provider: "faux", id: "auto")));
            var (loop, _, _, _) = TestLoop.Create(models: runtime);

            loop.SetModelScope(new[] { new ModelRef("other", "x") });
            var outOfScope = loop.SetModel(virtualRef);
            Assert.Equal(ModelChangeStatus.Rejected, outOfScope.Status);
            Assert.Equal("model outside ModelScope", outOfScope.RejectReason);

            var unknown = loop.SetModel(new ModelRef("faux", "nope"));
            Assert.Equal(ModelChangeStatus.Rejected, unknown.Status);
            Assert.Equal("model not found or no credentials", unknown.RejectReason);

            var (policyLoop, _, _, _) = TestLoop.Create(
                models: runtime,
                model: new ModelOptions
                {
                    Policy = ModelPolicy.Required,
                    Default = new ModelRef("other", "default"),
                });
            var locked = policyLoop.SetModel(virtualRef);
            Assert.Equal(ModelChangeStatus.Rejected, locked.Status);
            Assert.Equal("ModelPolicy.Required locks the provider", locked.RejectReason);
        }
    }

    [Fact]
    public void T30_Thinking_clamps_by_virtual_ThinkingLevels()
    {
        // ThinkingLevels = [Low, High]：SetModel 时默认 Medium 向上 clamp High；随后请求 Max 仍 clamp 回 High。
        {
            var faux = new FauxProvider();
            var runtime = TestModelRuntime.ForFaux(faux);
            Assert.True(runtime.AddVirtualModel(Def(provider: "faux", id: "auto")));
            var (loop, _, _, facts) = TestLoop.Create(models: runtime);

            var outcome = loop.SetModel(new ModelRef("faux", "auto"));
            Assert.Equal(ModelChangeStatus.AppliedNow, outcome.Status);
            Assert.Equal(ThinkingLevel.High, outcome.EffectiveThinkingLevel);
            Assert.Equal(ThinkingLevel.High, loop.State.Status.ThinkingLevel);

            var level = loop.SetThinkingLevel(ThinkingLevel.Max);
            Assert.Equal(ThinkingLevel.High, level);
            Assert.Equal(ThinkingLevel.High, loop.State.Status.ThinkingLevel);
            var written = facts.Index.Path.OfType<ThinkingLevelChangeEntry>().ToArray();
            Assert.Single(written);
            Assert.Equal("high", written[0].ThinkingLevel);
            Assert.DoesNotContain(written, e => e.ThinkingLevel == "max");
        }

        // ThinkingLevels == null：不约束，Max 保持 Max 并写 thinking_level_change("max")。
        {
            var faux = new FauxProvider();
            var runtime = TestModelRuntime.ForFaux(faux);
            Assert.True(runtime.AddVirtualModel(Def(provider: "faux", id: "auto") with { ThinkingLevels = null }));
            var (loop, _, _, facts) = TestLoop.Create(models: runtime);

            var outcome = loop.SetModel(new ModelRef("faux", "auto"));
            Assert.Equal(ModelChangeStatus.AppliedNow, outcome.Status);
            Assert.Equal(ThinkingLevel.Medium, outcome.EffectiveThinkingLevel);
            Assert.Equal(ThinkingLevel.Medium, loop.State.Status.ThinkingLevel);

            var level = loop.SetThinkingLevel(ThinkingLevel.Max);
            Assert.Equal(ThinkingLevel.Max, level);
            Assert.Equal(ThinkingLevel.Max, loop.State.Status.ThinkingLevel);
            var written = facts.Index.Path.OfType<ThinkingLevelChangeEntry>().ToArray();
            Assert.Single(written);
            Assert.Equal("max", written[0].ThinkingLevel);
        }
    }

    [Fact]
    public async Task T25_Direct_routing_from_compaction()
    {
        var virtualRef = new ModelRef("faux", "auto");

        // 虚拟选择：摘要请求走 Route(Direct)，不读不写 state，打到路由物理，ModelUsed 取路由物理 id。
        {
            var faux = new FauxProvider();
            var runtime = TestModelRuntime.ForFaux(faux);
            var requests = new List<ModelRouteRequest>();
            var def = Def(provider: "faux", id: "auto", route: (req, _) =>
            {
                requests.Add(req);
                var state = req.Reason == ModelRouteReason.User
                    ? new JsonObject { ["turn"] = 1 }
                    : new JsonObject { ["turn"] = 99 };
                return Task.FromResult(new ModelRoute(new ModelRef(Faux.DefaultProvider, Faux.DefaultModelId), ThinkingLevel.Low, state));
            });
            Assert.True(runtime.AddVirtualModel(def));
            var (loop, _, _, facts) = TestLoop.Create(models: runtime);
            await SeedConversationAsync(facts);
            Assert.Equal(ModelChangeStatus.AppliedNow, loop.SetModel(virtualRef).Status);

            // 先模拟一次 User 路由（写出 virtual_model_state 条目），再压缩：Direct 不得再写 state。
            var priorMessages = new Message[] { User("hi") };
            await VirtualModelRouter.RouteAsync(
                def, virtualRef, ThinkingLevel.High, ModelRouteReason.User,
                priorMessages, null, null, null, runtime, facts, CancellationToken.None);
            var stateBefore = facts.Index.Path.OfType<CustomEntry>().Count(e => e.CustomType == VirtualModelRouter.StateCustomType);
            Assert.Equal(1, stateBefore);

            Model? summaryModel = null;
            faux.SetResponses(new FauxResponseStep[]
            {
                new FauxResponseStep.Factory((_, _, _, model) =>
                {
                    summaryModel = model;
                    return Task.FromResult(Faux.AssistantMessage("前情提要摘要"));
                }),
            });

            var result = await loop.CompactAsync(
                CompactionMode.AfterRun, new CompactionParameters(TargetRatio: 0.0001f), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(CompactionStatus.Completed, result.Status);
            Assert.Equal(2, requests.Count);
            Assert.Equal(ModelRouteReason.User, requests[0].Reason);
            var direct = requests[1];
            Assert.Equal(ModelRouteReason.Direct, direct.Reason);
            Assert.Equal(virtualRef, direct.Selected);
            Assert.Equal(ThinkingLevel.High, direct.ThinkingLevel);
            Assert.Null(direct.State);
            Assert.Null(direct.Previous);
            Assert.Null(direct.Failed);
            Assert.Equal(2, direct.Messages.Count);   // 被压的 u1 + a1

            var stateAfter = facts.Index.Path.OfType<CustomEntry>().Count(e => e.CustomType == VirtualModelRouter.StateCustomType);
            Assert.Equal(stateBefore, stateAfter);   // Direct 不写新 state

            Assert.NotNull(summaryModel);
            Assert.Equal(Faux.DefaultModelId, summaryModel!.Id);
            Assert.Equal(Faux.DefaultProvider, summaryModel.Provider);
            Assert.Equal(Faux.DefaultModelId, result.ModelUsed);
            Assert.Equal(Faux.DefaultModelId, loop.Model.LastPhysicalModelId);
        }

        // 物理选择（注册了虚拟但未选中）：Route 计数 0，ModelUsed 仍是物理模型。
        {
            var faux = new FauxProvider();
            var runtime = TestModelRuntime.ForFaux(faux);
            var routeCalls = 0;
            Assert.True(runtime.AddVirtualModel(Def(provider: "faux", id: "auto", route: (_, _) =>
            {
                routeCalls++;
                return Task.FromResult(new ModelRoute(new ModelRef(Faux.DefaultProvider, Faux.DefaultModelId), ThinkingLevel.Low));
            })));
            var (loop, _, _, facts) = TestLoop.Create(models: runtime);
            await SeedConversationAsync(facts);
            Assert.Equal(ModelChangeStatus.AppliedNow, loop.SetModel(new ModelRef(Faux.DefaultProvider, Faux.DefaultModelId)).Status);

            Model? summaryModel = null;
            faux.SetResponses(new FauxResponseStep[]
            {
                new FauxResponseStep.Factory((_, _, _, model) =>
                {
                    summaryModel = model;
                    return Task.FromResult(Faux.AssistantMessage("物理摘要"));
                }),
            });

            var result = await loop.CompactAsync(
                CompactionMode.AfterRun, new CompactionParameters(TargetRatio: 0.0001f), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(CompactionStatus.Completed, result.Status);
            Assert.Equal(0, routeCalls);
            Assert.NotNull(summaryModel);
            Assert.Equal(Faux.DefaultModelId, summaryModel!.Id);
            Assert.Equal(Faux.DefaultModelId, result.ModelUsed);
        }
    }

    [Fact]
    public async Task T25b_Direct_routing_for_branch_summary()
    {
        var faux = new FauxProvider();
        var runtime = TestModelRuntime.ForFaux(faux);
        var virtualRef = new ModelRef("faux", "auto");
        var requests = new List<ModelRouteRequest>();
        var def = Def(provider: "faux", id: "auto", route: (req, _) =>
        {
            requests.Add(req);
            return Task.FromResult(new ModelRoute(
                new ModelRef(Faux.DefaultProvider, Faux.DefaultModelId), ThinkingLevel.Low,
                new JsonObject { ["direct"] = true }));   // Direct 带新 state 也不写
        });
        Assert.True(runtime.AddVirtualModel(def));
        var (loop, _, _, facts) = TestLoop.Create(models: runtime);
        var (_, a2) = await SeedForkAsync(facts);
        Assert.Equal(ModelChangeStatus.AppliedNow, loop.SetModel(virtualRef).Status);

        Model? summaryModel = null;
        faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Factory((_, _, _, model) =>
            {
                summaryModel = model;
                return Task.FromResult(Faux.AssistantMessage("分支摘要"));
            }),
        });

        await loop.NavigateTreeAsync(a2.Id, new NavigateOptions(Summarize: true), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));

        var direct = Assert.Single(requests);
        Assert.Equal(ModelRouteReason.Direct, direct.Reason);
        Assert.Equal(virtualRef, direct.Selected);
        Assert.Null(direct.State);
        Assert.Null(direct.Previous);
        Assert.Null(direct.Failed);
        Assert.Equal(2, direct.Messages.Count);   // 被放弃分支的 u3 + a3（不含工具结果）

        Assert.DoesNotContain(facts.Index.Path.OfType<CustomEntry>(), e => e.CustomType == VirtualModelRouter.StateCustomType);
        Assert.NotNull(summaryModel);
        Assert.Equal(Faux.DefaultModelId, summaryModel!.Id);
        Assert.Equal(Faux.DefaultProvider, summaryModel.Provider);
        var summary = Assert.IsType<BranchSummaryEntry>(facts.Index.Path[^1]);
        Assert.Equal("分支摘要", summary.Summary);
        Assert.Equal(summary.Id, facts.Index.LeafId);
    }

    [Fact]
    public async Task T27_Direct_routing_failure_does_not_escape()
    {
        var virtualRef = new ModelRef("faux", "auto");

        // 压缩：Direct 路由失败 → CompactionStatus.Failed（不抛）。
        {
            var faux = new FauxProvider();
            var runtime = TestModelRuntime.ForFaux(faux);
            var def = Def(provider: "faux", id: "auto", route: (req, _) =>
            {
                if (req.Reason == ModelRouteReason.Direct)
                    throw new VirtualModelRouteException("虚拟模型路由失败：router down");
                return Task.FromResult(new ModelRoute(new ModelRef(Faux.DefaultProvider, Faux.DefaultModelId), ThinkingLevel.Low));
            });
            Assert.True(runtime.AddVirtualModel(def));
            var (loop, _, _, facts) = TestLoop.Create(models: runtime);
            await SeedConversationAsync(facts);
            Assert.Equal(ModelChangeStatus.AppliedNow, loop.SetModel(virtualRef).Status);

            var result = await loop.CompactAsync(
                CompactionMode.AfterRun, new CompactionParameters(TargetRatio: 0.0001f), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(CompactionStatus.Failed, result.Status);
            Assert.Null(result.SummaryEntryId);
            Assert.Contains("虚拟模型路由失败", result.ErrorMessage);
            Assert.DoesNotContain(facts.Index.Path, e => e is CompactionEntry);
        }

        // 分支摘要：Direct 路由失败 → GenerateAsync 返回 null 语义（不抛、不改 leaf、不写 branch_summary）。
        {
            var faux = new FauxProvider();
            var runtime = TestModelRuntime.ForFaux(faux);
            var def = Def(provider: "faux", id: "auto", route: (req, _) =>
            {
                if (req.Reason == ModelRouteReason.Direct)
                    throw new VirtualModelRouteException("虚拟模型路由失败：router down");
                return Task.FromResult(new ModelRoute(new ModelRef(Faux.DefaultProvider, Faux.DefaultModelId), ThinkingLevel.Low));
            });
            Assert.True(runtime.AddVirtualModel(def));
            var (loop, _, _, facts) = TestLoop.Create(models: runtime);
            var (_, a2) = await SeedForkAsync(facts);
            Assert.Equal(ModelChangeStatus.AppliedNow, loop.SetModel(virtualRef).Status);
            var leafBefore = facts.Index.LeafId;

            await loop.NavigateTreeAsync(a2.Id, new NavigateOptions(Summarize: true), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(leafBefore, facts.Index.LeafId);
            Assert.DoesNotContain(facts.Index.Path, e => e is BranchSummaryEntry);
        }
    }

    [Fact]
    public async Task T28a_SetModel_virtual_persists_model_change_and_scan_restores_selection()
    {
        var faux = new FauxProvider();
        var runtime = TestModelRuntime.ForFaux(faux);
        var virtualRef = new ModelRef("faux", "auto");
        var def = Def(provider: "faux", id: "auto");
        Assert.True(runtime.AddVirtualModel(def));

        var files = new MemoryFileStore();
        var store = new JsonlSessionStore(files, "World_w1/sessions/k.jsonl");
        var (loop, _, _, facts) = TestLoop.Create(store: store, models: runtime);
        await facts.AppendAsync(new MessageEntry { Message = User("hi") }, CancellationToken.None);   // header 先落盘
        Assert.Equal(ModelChangeStatus.AppliedNow, loop.SetModel(virtualRef).Status);
        await facts.FlushAsync(CancellationToken.None);

        // 同 store 读回：ScanState 带谓词识别虚拟 model_change。
        var reopened = SessionFacts.Create(store, "w", "k", null);
        reopened.LoadFrom(await store.ReadAllAsync(CancellationToken.None));
        Projector.ScanState(reopened.Index.Path, ThinkingLevel.Medium, out var thinking, out var model,
            r => VirtualModelRouter.IsRegisteredVirtual(runtime, r));
        Assert.Equal(virtualRef, model);
        Assert.Equal(ThinkingLevel.High, thinking);

        // ModelController 构造走 ScanState 谓词 → TryGetVirtualSelection 命中；SyncResolved 不回写虚拟选择。
        var events = new EventDispatcher("k");
        var state = new SessionState("k", events);
        var options = new AgentSessionOptions("k", "sys", Array.Empty<ITool>());
        var controller = new ModelController(reopened, state, events, options, runtime);
        Assert.True(controller.TryGetVirtualSelection(out var selected, out var defOut));
        Assert.Equal(virtualRef, selected);
        Assert.Same(def, defOut);
        Assert.Null(controller.LastPhysicalModelId);

        var physical = ((IModelPort)runtime).Resolve(new ModelRef(Faux.DefaultProvider, Faux.DefaultModelId))!;
        controller.SyncResolved(physical);
        Assert.Equal(Faux.DefaultModelId, controller.LastPhysicalModelId);
        Assert.True(controller.TryGetVirtualSelection(out var stillSelected, out _));
        Assert.Equal(virtualRef, stillSelected);
        Assert.Null(controller.ResolveCurrentModel());

        // 物理选择：SyncResolved 照旧回写 _current（TryGetVirtualSelection 为 false）。
        var (physicalLoop, _, _, _) = TestLoop.Create(models: runtime);
        Assert.Equal(ModelChangeStatus.AppliedNow, physicalLoop.SetModel(new ModelRef(Faux.DefaultProvider, Faux.DefaultModelId)).Status);
        physicalLoop.Model.SyncResolved(physical);
        Assert.False(physicalLoop.Model.TryGetVirtualSelection(out _, out _));
        Assert.Equal(Faux.DefaultModelId, physicalLoop.Model.LastPhysicalModelId);
    }

    // ═══════════════════════════════════════════════════════════════════
    // Task 8：AgentLoop 四类路由接点 + 失败映射 + 启动虚拟选择
    // （T21 / T22 / T23 / T24 / T26 / T28 / T30b / T31 / T32）
    // ═══════════════════════════════════════════════════════════════════

    [Fact]
    public async Task T21_First_turn_routes_with_reason_user_and_physical_request_model()
    {
        var faux = new FauxProvider();
        var virtualRef = new ModelRef("faux", "auto");
        var physicalRef = new ModelRef(Faux.DefaultProvider, Faux.DefaultModelId);
        var routes = new List<ModelRouteRequest>();
        var def = Def(provider: "faux", id: "auto", route: (req, _) =>
        {
            routes.Add(req);
            return Task.FromResult(new ModelRoute(physicalRef, ThinkingLevel.High));
        }) with { ThinkingLevels = null };
        var sent = new List<(Model Model, SimpleStreamOptions? Options, TranscriptContext Context)>();
        faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Factory((context, options, _, model) =>
            {
                sent.Add((model, options, context));
                return Task.FromResult(Faux.AssistantMessage("hello"));
            }),
        });

        var (loop, events, _, _) = NewVirtualLoop(faux, def);
        try
        {
            Assert.Equal(ModelChangeStatus.AppliedNow, loop.SetModel(virtualRef).Status);
            DrainAll(events);   // 丢弃 SetModel 自己发的 ModelChanged / EntryAppended，下面只看 run 期间的事件
            var seen = new List<AgentSessionEvent>();
            using var sub = events.Subscribe(seen.Add, kinds: null);

            var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
            DrainAll(events);

            Assert.Equal(RunStatus.Completed, result.Status);
            Assert.Equal("hello", result.FinalText);

            var route = Assert.Single(routes);
            Assert.Equal(virtualRef, route.Selected);
            Assert.Equal(ThinkingLevel.Medium, route.ThinkingLevel);   // 选择档位（def.ThinkingLevels = null 不约束）
            Assert.Equal(ModelRouteReason.User, route.Reason);
            Assert.Null(route.Previous);
            Assert.Null(route.State);
            Assert.Null(route.Failed);
            Assert.Equal(2, route.Messages.Count);
            var systemMessage = Assert.IsType<SystemMessage>(route.Messages[0]);
            Assert.Contains("sys", EntrySerializer.ExtractText(systemMessage.Content));
            var userMessage = Assert.IsType<UserMessage>(route.Messages[1]);
            Assert.Equal("hi", EntrySerializer.ExtractText(userMessage.Content));

            var sentRequest = Assert.Single(sent);
            Assert.Equal(Faux.DefaultModelId, sentRequest.Model.Id);
            Assert.Equal(Faux.DefaultProvider, sentRequest.Model.Provider);
            Assert.NotNull(sentRequest.Options);
            Assert.Equal(ThinkingLevel.High, sentRequest.Options!.Reasoning);   // 路由物理档位

            Assert.Equal("auto", loop.State.Status.ModelName);
            Assert.Equal("faux", loop.State.Status.ProviderName);
            Assert.Equal(Faux.DefaultModelId, loop.State.Status.LastUsedModel);
            Assert.Equal(faux.GetModel(Faux.DefaultModelId).ContextWindow, loop.State.Status.ContextWindow);
            Assert.Equal(ThinkingLevel.Medium, loop.State.Status.ThinkingLevel);

            var turn = Assert.Single(seen, e => e.Kind == AgentSessionEventKind.TurnStarted);
            Assert.Equal(physicalRef, Assert.IsType<TurnStartedPayload>(turn.Payload).Model);
            Assert.DoesNotContain(seen, e => e.Kind == AgentSessionEventKind.ModelChanged);
            Assert.Single(seen, e => e.Kind == AgentSessionEventKind.RunStarted);
            Assert.Single(seen, e => e.Kind == AgentSessionEventKind.RunEnded);
        }
        finally
        {
            loop.Dispose();
        }
    }

    [Fact]
    public async Task T22_Next_turn_routes_every_turn_with_reason_continuation()
    {
        var faux = new FauxProvider(new FauxProviderOptions
        {
            Models = new[]
            {
                new FauxModelDefinition { Id = "faux-1", ContextWindow = 128000 },
                new FauxModelDefinition { Id = "faux-2", ContextWindow = 64000 },
            },
        });
        var physicalA = new ModelRef(Faux.DefaultProvider, "faux-1");
        var physicalB = new ModelRef(Faux.DefaultProvider, "faux-2");
        var routes = new List<ModelRouteRequest>();
        var def = Def(provider: "faux", id: "auto", route: (req, _) =>
        {
            routes.Add(req);
            return req.Reason == ModelRouteReason.User
                ? Task.FromResult(new ModelRoute(physicalA, ThinkingLevel.Low))
                : Task.FromResult(new ModelRoute(physicalB, ThinkingLevel.Medium));
        });
        var sent = new List<(Model Model, SimpleStreamOptions? Options, TranscriptContext Context)>();
        faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Factory((context, options, _, model) =>
            {
                sent.Add((model, options, context));
                return Task.FromResult(Faux.AssistantMessage(
                    Faux.ToolCall("echo", new JsonObject { ["text"] = "ping" }, "call-1"), StopReason.ToolUse));
            }),
            new FauxResponseStep.Factory((context, options, _, model) =>
            {
                sent.Add((model, options, context));
                return Task.FromResult(Faux.AssistantMessage("done"));
            }),
        });
        var tool = new SimpleTool("echo");

        var (loop, events, _, _) = NewVirtualLoop(faux, def, tools: new ITool[] { tool });
        try
        {
            Assert.Equal(ModelChangeStatus.AppliedNow, loop.SetModel(new ModelRef("faux", "auto")).Status);
            var seen = new List<AgentSessionEvent>();
            using var sub = events.Subscribe(seen.Add, kinds: null);

            var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
            DrainAll(events);

            Assert.Equal(RunStatus.Completed, result.Status);
            Assert.Equal("done", result.FinalText);
            Assert.Equal(1, tool.Calls);   // 第一轮 assistant 的 toolResult 不重跑

            var virtualRef = new ModelRef("faux", "auto");
            Assert.Equal(2, routes.Count);
            Assert.Equal(ModelRouteReason.User, routes[0].Reason);
            Assert.Equal(virtualRef, routes[0].Selected);
            Assert.Null(routes[0].Previous);
            Assert.Equal(ModelRouteReason.Continuation, routes[1].Reason);
            Assert.Equal(virtualRef, routes[1].Selected);
            Assert.Equal(physicalA, routes[1].Previous);   // 第一轮物理模型
            Assert.Contains(routes[1].Messages, m => m is ToolResultMessage);
            Assert.Contains(routes[1].Messages, m => m is AssistantMessage a && a.Content.OfType<ToolCall>().Any());

            Assert.Equal(2, sent.Count);
            Assert.Equal("faux-1", sent[0].Model.Id);
            Assert.Equal("faux-2", sent[1].Model.Id);
            Assert.Equal(ThinkingLevel.Low, sent[0].Options!.Reasoning);
            Assert.Equal(ThinkingLevel.Medium, sent[1].Options!.Reasoning);

            var turnModels = seen
                .Where(e => e.Kind == AgentSessionEventKind.TurnStarted)
                .Select(e => Assert.IsType<TurnStartedPayload>(e.Payload).Model)
                .ToArray();
            Assert.Equal(new[] { physicalA, physicalB }, turnModels);

            Assert.Equal("auto", loop.State.Status.ModelName);
            Assert.Equal("faux-2", loop.State.Status.LastUsedModel);
            Assert.Equal(64000, loop.State.Status.ContextWindow);
        }
        finally
        {
            loop.Dispose();
        }

        // InjectedTrigger 空 prompt 首轮 Reason = Continuation
        {
            var injectedFaux = new FauxProvider();
            var injectedRoutes = new List<ModelRouteRequest>();
            var injectedDef = Def(provider: "faux", id: "auto", route: (req, _) =>
            {
                injectedRoutes.Add(req);
                return Task.FromResult(new ModelRoute(physicalA, ThinkingLevel.Low));
            });
            injectedFaux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("empty-ok")) });
            var (injectedLoop, _, _, _) = NewVirtualLoop(injectedFaux, injectedDef);
            try
            {
                Assert.Equal(ModelChangeStatus.AppliedNow, injectedLoop.SetModel(new ModelRef("faux", "auto")).Status);
                var result = await injectedLoop.RunAsync(new InjectedTrigger("empty"), CancellationToken.None);
                Assert.Equal(RunStatus.Completed, result.Status);
                var route = Assert.Single(injectedRoutes);
                Assert.Equal(ModelRouteReason.Continuation, route.Reason);
                Assert.Null(route.Previous);
                var only = Assert.Single(route.Messages);
                Assert.IsType<SystemMessage>(only);
            }
            finally
            {
                injectedLoop.Dispose();
            }
        }
    }

    [Fact]
    public async Task T23_State_custom_is_written_without_EntryAppended_and_read_back()
    {
        var faux = new FauxProvider();
        var physicalRef = new ModelRef(Faux.DefaultProvider, Faux.DefaultModelId);
        var virtualRef = new ModelRef("faux", "auto");
        var routes = new List<ModelRouteRequest>();
        var def = Def(provider: "faux", id: "auto", route: (req, _) =>
        {
            routes.Add(req);
            switch (routes.Count)
            {
                case 1:
                    return Task.FromResult(new ModelRoute(physicalRef, ThinkingLevel.Low, new JsonObject { ["turn"] = 1 }));
                case 2:
                    return Task.FromResult(new ModelRoute(physicalRef, ThinkingLevel.Low, req.State));   // 同引用 → 不写新条
                case 3:
                    return Task.FromResult(new ModelRoute(physicalRef, ThinkingLevel.Low, null));       // null → 不写新条
                case 4:
                    return Task.FromResult(new ModelRoute(physicalRef, ThinkingLevel.Low, new JsonObject { ["turn"] = 4 }));
                default:
                    return Task.FromResult(new ModelRoute(physicalRef, ThinkingLevel.Low, req.State));
            }
        });

        var session = await NewVirtualSessionAsync(faux, def, new ModelOptions { Default = virtualRef });
        try
        {
            var seen = new List<AgentSessionEvent>();
            using var sub = session.Subscribe(seen.Add, kinds: null);

            // run 1：新 state → 写一条 custom；不发 EntryAppended；GetRecentEntries 默认不含 Custom
            faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("hello")) });
            var result1 = await session.RunAsync(new UserTrigger("hi"), CancellationToken.None);
            Assert.Equal(RunStatus.Completed, result1.Status);
            DrainAll(session.Dispatcher);

            var stateEntries = session.Facts.Index.Path.OfType<CustomEntry>()
                .Where(e => e.CustomType == VirtualModelRouter.StateCustomType).ToArray();
            var written = Assert.Single(stateEntries);
            Assert.Equal("{\"provider\":\"faux\",\"modelId\":\"auto\",\"state\":{\"turn\":1}}", written.Data!.ToJsonString());
            Assert.Null(routes[0].State);
            Assert.DoesNotContain(seen, e => e.Kind == AgentSessionEventKind.EntryAppended
                && e.Payload is EntrySummary summary && summary.EntryId == written.Id);
            Assert.DoesNotContain(seen, e => e.Kind == AgentSessionEventKind.EntryAppended
                && e.Payload is EntrySummary summary && summary.Kind == EntryKind.Custom);
            Assert.DoesNotContain(session.GetRecentEntries(50), e => e.Id == written.Id);
            Assert.Contains(session.GetRecentEntries(50, new[] { EntryKind.Custom }), e => e.Id == written.Id);

            // run 2：router 收到上次写入的 state；原样返回 request.State 同引用 → 不新增
            faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("second")) });
            var result2 = await session.RunAsync(new UserTrigger("again"), CancellationToken.None);
            Assert.Equal(RunStatus.Completed, result2.Status);
            Assert.Equal(2, routes.Count);
            Assert.NotNull(routes[1].State);
            Assert.Equal("{\"turn\":1}", routes[1].State!.ToJsonString());
            Assert.Single(session.Facts.Index.Path.OfType<CustomEntry>(), e => e.CustomType == VirtualModelRouter.StateCustomType);

            // run 3：router 返回 null → 不新增
            faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("third")) });
            var result3 = await session.RunAsync(new UserTrigger("third"), CancellationToken.None);
            Assert.Equal(RunStatus.Completed, result3.Status);
            Assert.Equal(3, routes.Count);
            Assert.Equal("{\"turn\":1}", routes[2].State!.ToJsonString());
            Assert.Single(session.Facts.Index.Path.OfType<CustomEntry>(), e => e.CustomType == VirtualModelRouter.StateCustomType);

            // run 4：router 返回新 state 后请求失败（Error，不可重试）→ state 条目仍保留
            faux.SetResponses(new[]
            {
                new FauxResponseStep.Response(Faux.AssistantMessage("", StopReason.Error, "401 unauthorized")),
            });
            var result4 = await session.RunAsync(new UserTrigger("fourth"), CancellationToken.None);
            Assert.Equal(RunStatus.Failed, result4.Status);
            Assert.Equal(2, session.Facts.Index.Path.OfType<CustomEntry>().Count(e => e.CustomType == VirtualModelRouter.StateCustomType));

            // run 5：错误 assistant 之后的 run 仍读到最近的 state（{turn:4}）
            faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("fifth")) });
            var result5 = await session.RunAsync(new UserTrigger("fifth"), CancellationToken.None);
            Assert.Equal(RunStatus.Completed, result5.Status);
            Assert.Equal(5, routes.Count);
            Assert.Equal("{\"turn\":4}", routes[4].State!.ToJsonString());
            Assert.Equal(2, session.Facts.Index.Path.OfType<CustomEntry>().Count(e => e.CustomType == VirtualModelRouter.StateCustomType));
        }
        finally
        {
            await ((IAsyncDisposable)session).DisposeAsync();
        }

        // 不同 (provider, modelId) 的旧 state 不串用
        {
            var otherFaux = new FauxProvider();
            var otherRoutes = new List<ModelRouteRequest>();
            var otherDef = Def(provider: "faux", id: "auto", route: (req, _) =>
            {
                otherRoutes.Add(req);
                return Task.FromResult(new ModelRoute(physicalRef, ThinkingLevel.Low));
            });
            var (loop, _, facts, _) = NewVirtualLoop(otherFaux, otherDef);
            try
            {
                Assert.Equal(ModelChangeStatus.AppliedNow, loop.SetModel(virtualRef).Status);
                await facts.AppendAsync(StateEntry(new ModelRef("other", "auto"), new JsonObject { ["turn"] = 9 }), CancellationToken.None);
                await facts.AppendAsync(StateEntry(new ModelRef("faux", "other"), new JsonObject { ["turn"] = 8 }), CancellationToken.None);
                otherFaux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("ok")) });
                var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
                Assert.Equal(RunStatus.Completed, result.Status);
                var route = Assert.Single(otherRoutes);
                Assert.Null(route.State);
                Assert.Null(VirtualModelRouter.ReadState(facts, virtualRef));
                Assert.Equal("{\"turn\":9}", VirtualModelRouter.ReadState(facts, new ModelRef("other", "auto"))!.ToJsonString());
                Assert.Equal("{\"turn\":8}", VirtualModelRouter.ReadState(facts, new ModelRef("faux", "other"))!.ToJsonString());
            }
            finally
            {
                loop.Dispose();
            }
        }
    }

    [Fact]
    public async Task T24_Previous_and_retry_route_fields()
    {
        var physicalA = new ModelRef(Faux.DefaultProvider, "faux-1");
        var physicalB = new ModelRef(Faux.DefaultProvider, "faux-2");
        var virtualRef = new ModelRef("faux", "auto");

        // Previous：连续成功（A）→ Error assistant（B）不成为 Previous → 第三次 run 的 Previous 仍是 A
        {
            var faux = new FauxProvider(new FauxProviderOptions
            {
                Models = new[]
                {
                    new FauxModelDefinition { Id = "faux-1", ContextWindow = 128000 },
                    new FauxModelDefinition { Id = "faux-2", ContextWindow = 64000 },
                },
            });
            var routes = new List<ModelRouteRequest>();
            var def = Def(provider: "faux", id: "auto", route: (req, _) =>
            {
                routes.Add(req);
                return Task.FromResult(routes.Count == 2
                    ? new ModelRoute(physicalB, ThinkingLevel.Low)
                    : new ModelRoute(physicalA, ThinkingLevel.Low));
            });
            faux.SetResponses(new FauxResponseStep[]
            {
                new FauxResponseStep.Response(Faux.AssistantMessage("answer1")),
                new FauxResponseStep.Response(Faux.AssistantMessage("", StopReason.Error, "401 unauthorized")),
                new FauxResponseStep.Response(Faux.AssistantMessage("answer3")),
            });
            var (loop, _, _, _) = NewVirtualLoop(faux, def);
            try
            {
                Assert.Equal(ModelChangeStatus.AppliedNow, loop.SetModel(virtualRef).Status);
                var run1 = await loop.RunAsync(new UserTrigger("one"), CancellationToken.None);
                Assert.Equal(RunStatus.Completed, run1.Status);
                Assert.Null(routes[0].Previous);

                var run2 = await loop.RunAsync(new UserTrigger("two"), CancellationToken.None);
                Assert.Equal(RunStatus.Failed, run2.Status);
                Assert.Equal(2, routes.Count);
                Assert.Equal(ModelRouteReason.User, routes[1].Reason);
                Assert.Equal(physicalA, routes[1].Previous);

                var run3 = await loop.RunAsync(new UserTrigger("three"), CancellationToken.None);
                Assert.Equal(RunStatus.Completed, run3.Status);
                Assert.Equal(3, routes.Count);
                Assert.Equal(physicalA, routes[2].Previous);      // 跳过 Error assistant（faux-2）
                Assert.NotEqual(physicalB, routes[2].Previous);
                Assert.Equal(3, faux.State.CallCount);
            }
            finally
            {
                loop.Dispose();
            }
        }

        // 重试路由：Reason=Retry、Failed.Model/Message/ThinkingLevel、Messages 不含失败 assistant、RetryStarted 先于路由、成功后新物理
        {
            var faux = new FauxProvider(new FauxProviderOptions
            {
                Models = new[]
                {
                    new FauxModelDefinition { Id = "faux-1", ContextWindow = 128000 },
                    new FauxModelDefinition { Id = "faux-2", ContextWindow = 64000 },
                },
            });
            var routes = new List<ModelRouteRequest>();
            AgentLoop? loopRef = null;
            var retryingAtRetryRoute = false;
            var retryAttemptAtRetryRoute = 0;
            var def = Def(provider: "faux", id: "auto", route: (req, _) =>
            {
                routes.Add(req);
                if (req.Reason == ModelRouteReason.Retry)
                {
                    retryingAtRetryRoute = loopRef!.State.Status.IsRetrying;
                    retryAttemptAtRetryRoute = loopRef.State.Status.RetryAttempt;
                }
                return Task.FromResult(routes.Count == 1
                    ? new ModelRoute(physicalA, ThinkingLevel.Low)
                    : new ModelRoute(physicalB, ThinkingLevel.Medium));
            });
            const string rateLimited = "429 rate limit exceeded";
            var errorStep = Faux.AssistantMessage("", StopReason.Error, rateLimited) with
            {
                ThinkingLevel = ModelThinkingLevel.High,
            };
            var sent = new List<(Model Model, SimpleStreamOptions? Options)>();
            faux.SetResponses(new FauxResponseStep[]
            {
                new FauxResponseStep.Response(errorStep),
                new FauxResponseStep.Factory((_, options, _, model) =>
                {
                    sent.Add((model, options));
                    return Task.FromResult(Faux.AssistantMessage("recovered"));
                }),
            });
            var settings = new PiSettings
            {
                RetryPolicy = new RetryPolicy { MaxAttempts = 2, BaseDelayMs = 1, MaxDelayMs = 1 },
            };
            var (loop, events, facts, _) = NewVirtualLoop(faux, def, settings: settings, retryDelay: (_, _) => Task.CompletedTask);
            loopRef = loop;
            try
            {
                Assert.Equal(ModelChangeStatus.AppliedNow, loop.SetModel(virtualRef).Status);
                var seen = new List<AgentSessionEvent>();
                using var sub = events.Subscribe(seen.Add, kinds: null);

                var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
                DrainAll(events);

                Assert.Equal(RunStatus.Completed, result.Status);
                Assert.Equal("recovered", result.FinalText);
                Assert.Equal(2, faux.State.CallCount);
                Assert.Equal(2, routes.Count);

                Assert.Equal(ModelRouteReason.User, routes[0].Reason);
                Assert.Equal(ModelRouteReason.Retry, routes[1].Reason);
                Assert.Equal(virtualRef, routes[1].Selected);
                Assert.Null(routes[1].Previous);

                var failed = routes[1].Failed;
                Assert.NotNull(failed);
                Assert.Equal(physicalA, failed!.Model);
                // 失败 assistant 的 ThinkingLevel = 首轮请求实际档位（route 1 返回 Low；不是选择 clamp 档位 High）
                Assert.Equal(ThinkingLevel.Low, failed.ThinkingLevel);
                var failedAssistant = Assert.IsType<AssistantMessage>(failed.Message);
                Assert.Equal(StopReason.Error, failedAssistant.StopReason);
                Assert.Equal(rateLimited, failedAssistant.ErrorMessage);
                var failedEntry = Assert.Single(facts.Index.Path.OfType<MessageEntry>(),
                    e => e.Message is AssistantMessage { StopReason: StopReason.Error });
                Assert.Same(failedEntry.Message, failed.Message);
                Assert.DoesNotContain(routes[1].Messages, m => ReferenceEquals(m, failed.Message));
                Assert.DoesNotContain(routes[1].Messages.OfType<AssistantMessage>(), a => a.StopReason == StopReason.Error);

                Assert.True(retryingAtRetryRoute);
                Assert.Equal(1, retryAttemptAtRetryRoute);

                var scheduled = Assert.Single(seen, e => e.Kind == AgentSessionEventKind.RetryScheduled);
                Assert.Equal(1, Assert.IsType<RetryScheduledPayload>(scheduled.Payload).Attempt);
                Assert.Single(seen, e => e.Kind == AgentSessionEventKind.RetryStarted);
                var ended = Assert.Single(seen, e => e.Kind == AgentSessionEventKind.RetryEnded);
                var endedPayload = Assert.IsType<RetryEndedPayload>(ended.Payload);
                Assert.True(endedPayload.Success);
                Assert.Null(endedPayload.FinalError);

                var sentRequest = Assert.Single(sent);
                Assert.Equal("faux-2", sentRequest.Model.Id);
                Assert.Equal(ThinkingLevel.Medium, sentRequest.Options!.Reasoning);
                var turnModels = seen
                    .Where(e => e.Kind == AgentSessionEventKind.TurnStarted)
                    .Select(e => Assert.IsType<TurnStartedPayload>(e.Payload).Model)
                    .ToArray();
                Assert.Equal(new[] { physicalA, physicalB }, turnModels);
                Assert.Equal("auto", loop.State.Status.ModelName);
                Assert.Equal("faux-2", loop.State.Status.LastUsedModel);
                Assert.Equal(64000, loop.State.Status.ContextWindow);
            }
            finally
            {
                loop.Dispose();
            }
        }

        // 失败 assistant 的档位映射不取选择档位：选择 clamp 成 High（def [Low, High]），失败 assistant 是请求档位 Low
        {
            var faux = new FauxProvider();
            var routes = new List<ModelRouteRequest>();
            var def = Def(provider: "faux", id: "auto", route: (req, _) =>
            {
                routes.Add(req);
                return Task.FromResult(new ModelRoute(physicalA, ThinkingLevel.Low));
            });
            faux.SetResponses(new FauxResponseStep[]
            {
                new FauxResponseStep.Response(Faux.AssistantMessage("", StopReason.Error, "429 rate limit exceeded")),
                new FauxResponseStep.Response(Faux.AssistantMessage("recovered")),
            });
            var settings = new PiSettings
            {
                RetryPolicy = new RetryPolicy { MaxAttempts = 2, BaseDelayMs = 1, MaxDelayMs = 1 },
            };
            var (loop, _, _, _) = NewVirtualLoop(faux, def, settings: settings, retryDelay: (_, _) => Task.CompletedTask);
            try
            {
                Assert.Equal(ModelChangeStatus.AppliedNow, loop.SetModel(virtualRef).Status);
                Assert.Equal(ThinkingLevel.High, loop.State.Status.ThinkingLevel);   // 选择 clamp 档位
                var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
                Assert.Equal(RunStatus.Completed, result.Status);
                Assert.Equal(2, routes.Count);
                Assert.NotNull(routes[1].Failed);
                var failedAssistant = Assert.IsType<AssistantMessage>(routes[1].Failed!.Message);
                Assert.Equal(ModelThinkingLevel.Low, failedAssistant.ThinkingLevel);
                Assert.Equal(ThinkingLevel.Low, routes[1].Failed!.ThinkingLevel);
            }
            finally
            {
                loop.Dispose();
            }
        }
    }

    [Fact]
    public async Task T26_Route_failure_fails_run_without_crash_entry_or_retry()
    {
        var virtualRef = new ModelRef("faux", "auto");
        var physicalA = new ModelRef(Faux.DefaultProvider, Faux.DefaultModelId);

        async Task AssertFirstTurnFailure(Func<ModelRouteRequest, CancellationToken, Task<ModelRoute>> route)
        {
            var faux = new FauxProvider();
            faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("never")) });
            var def = Def(provider: "faux", id: "auto", route: route);
            var (loop, events, facts, _) = NewVirtualLoop(faux, def);
            try
            {
                Assert.Equal(ModelChangeStatus.AppliedNow, loop.SetModel(virtualRef).Status);
                var seen = new List<AgentSessionEvent>();
                using var sub = events.Subscribe(seen.Add, kinds: null);
                var entriesBefore = facts.Index.Path.Count;

                var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
                DrainAll(events);

                Assert.Equal(RunStatus.Failed, result.Status);
                Assert.Null(result.FinalText);
                Assert.Contains("虚拟模型路由失败", loop.State.Status.LastError);
                Assert.Equal(1, loop.State.Status.ConsecutiveFailures);
                Assert.Equal(AgentPhase.Idle, loop.State.Status.Phase);
                Assert.Equal(entriesBefore, facts.Index.Path.Count);
                Assert.Empty(facts.Index.Path.OfType<MessageEntry>());
                Assert.Equal(0, faux.State.CallCount);
                Assert.Empty(await loop.GetCrashesAsync(CancellationToken.None));
                Assert.Single(seen, e => e.Kind == AgentSessionEventKind.RunStarted);
                Assert.Single(seen, e => e.Kind == AgentSessionEventKind.RunEnded);
                Assert.DoesNotContain(seen, e => e.Kind == AgentSessionEventKind.MessageEnded);
                Assert.DoesNotContain(seen, e => e.Kind == AgentSessionEventKind.RetryScheduled);
            }
            finally
            {
                loop.Dispose();
            }
        }

        // 变体 1–4：router 抛异常 / 返回 null / 返回已注册虚拟 / 返回未注册物理
        await AssertFirstTurnFailure((_, _) => throw new InvalidOperationException("router down"));
        await AssertFirstTurnFailure((_, _) => Task.FromResult<ModelRoute>(null!));
        await AssertFirstTurnFailure((_, _) => Task.FromResult(new ModelRoute(virtualRef, ThinkingLevel.Low)));
        await AssertFirstTurnFailure((_, _) => Task.FromResult(new ModelRoute(new ModelRef("faux", "missing"), ThinkingLevel.Low)));

        // 后续轮（tool_call 后 PrepareNextTurn 抛）
        {
            var faux = new FauxProvider();
            var routes = new List<ModelRouteRequest>();
            var def = Def(provider: "faux", id: "auto", route: (req, _) =>
            {
                routes.Add(req);
                if (routes.Count == 1) return Task.FromResult(new ModelRoute(physicalA, ThinkingLevel.Low));
                throw new InvalidOperationException("router down on continuation");
            });
            faux.SetResponses(new FauxResponseStep[]
            {
                new FauxResponseStep.Factory((_, _, _, _) => Task.FromResult(Faux.AssistantMessage(
                    Faux.ToolCall("echo", new JsonObject { ["text"] = "x" }, "call-1"), StopReason.ToolUse))),
                new FauxResponseStep.Response(Faux.AssistantMessage("never")),
            });
            var tool = new SimpleTool("echo");
            var (loop, events, facts, _) = NewVirtualLoop(faux, def, tools: new ITool[] { tool });
            try
            {
                Assert.Equal(ModelChangeStatus.AppliedNow, loop.SetModel(virtualRef).Status);
                var seen = new List<AgentSessionEvent>();
                using var sub = events.Subscribe(seen.Add, kinds: null);

                var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
                DrainAll(events);

                Assert.Equal(RunStatus.Failed, result.Status);
                Assert.Contains("虚拟模型路由失败", loop.State.Status.LastError);
                Assert.Equal(2, routes.Count);
                Assert.Equal(ModelRouteReason.Continuation, routes[1].Reason);
                Assert.Equal(1, tool.Calls);
                Assert.Equal(1, faux.State.CallCount);
                Assert.Equal(1, loop.State.Status.ConsecutiveFailures);
                Assert.Equal(AgentPhase.Idle, loop.State.Status.Phase);
                Assert.Empty(await loop.GetCrashesAsync(CancellationToken.None));
                Assert.Single(seen, e => e.Kind == AgentSessionEventKind.RunStarted);
                Assert.Single(seen, e => e.Kind == AgentSessionEventKind.RunEnded);
                Assert.DoesNotContain(seen, e => e.Kind == AgentSessionEventKind.RetryScheduled);
                Assert.Single(facts.Index.Path.OfType<MessageEntry>(), e => e.Message is AssistantMessage);
                Assert.DoesNotContain(facts.Index.Path.OfType<MessageEntry>(),
                    e => e.Message is AssistantMessage { StopReason: StopReason.Error });
                Assert.Equal(3, seen.Count(e => e.Kind == AgentSessionEventKind.MessageEnded));   // prompt + tool_call + tool_result
            }
            finally
            {
                loop.Dispose();
            }
        }

        // 重试路径（首轮成功 → Error 触发重试 → 重试时 router 抛）
        {
            var faux = new FauxProvider();
            var routes = new List<ModelRouteRequest>();
            var def = Def(provider: "faux", id: "auto", route: (req, _) =>
            {
                routes.Add(req);
                if (routes.Count == 1) return Task.FromResult(new ModelRoute(physicalA, ThinkingLevel.Low));
                throw new InvalidOperationException("router down on retry");
            });
            faux.SetResponses(new FauxResponseStep[]
            {
                new FauxResponseStep.Response(Faux.AssistantMessage("", StopReason.Error, "429 rate limit exceeded")),
                new FauxResponseStep.Response(Faux.AssistantMessage("never")),
            });
            var settings = new PiSettings
            {
                RetryPolicy = new RetryPolicy { MaxAttempts = 2, BaseDelayMs = 1, MaxDelayMs = 1 },
            };
            var (loop, events, facts, _) = NewVirtualLoop(faux, def, settings: settings, retryDelay: (_, _) => Task.CompletedTask);
            try
            {
                Assert.Equal(ModelChangeStatus.AppliedNow, loop.SetModel(virtualRef).Status);
                var seen = new List<AgentSessionEvent>();
                using var sub = events.Subscribe(seen.Add, kinds: null);

                var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
                DrainAll(events);

                Assert.Equal(RunStatus.Failed, result.Status);
                Assert.Null(result.FinalText);
                Assert.Contains("虚拟模型路由失败", loop.State.Status.LastError);
                Assert.Equal(2, routes.Count);
                Assert.Equal(ModelRouteReason.Retry, routes[1].Reason);
                Assert.Equal(1, faux.State.CallCount);   // 重试请求未发出
                Assert.Equal(1, loop.State.Status.ConsecutiveFailures);
                Assert.Equal(AgentPhase.Idle, loop.State.Status.Phase);
                Assert.False(loop.State.Status.IsRetrying);
                Assert.Empty(await loop.GetCrashesAsync(CancellationToken.None));
                Assert.Single(seen, e => e.Kind == AgentSessionEventKind.RunStarted);
                Assert.Single(seen, e => e.Kind == AgentSessionEventKind.RunEnded);
                Assert.Single(seen, e => e.Kind == AgentSessionEventKind.RetryScheduled);
                Assert.Single(seen, e => e.Kind == AgentSessionEventKind.RetryStarted);
                var ended = Assert.Single(seen, e => e.Kind == AgentSessionEventKind.RetryEnded);
                var payload = Assert.IsType<RetryEndedPayload>(ended.Payload);
                Assert.False(payload.Success);
                Assert.Contains("虚拟模型路由失败", payload.FinalError!);
                Assert.Single(facts.Index.Path.OfType<MessageEntry>(), e => e.Message is AssistantMessage);
                Assert.Equal(2, facts.Index.Path.OfType<MessageEntry>().Count());   // prompt + 失败 assistant
            }
            finally
            {
                loop.Dispose();
            }
        }

        // OCE 变体：runToken 已取消时 router 抛 OperationCanceledException → Aborted（不是 Failed）
        {
            AgentLoop? loopRef = null;
            Task<AbortResult>? abortTask = null;
            var faux = new FauxProvider();
            var def = Def(provider: "faux", id: "auto", route: (_, ct) =>
            {
                abortTask = loopRef!.AbortAsync();
                throw new OperationCanceledException(ct);
            });
            var (loop, events, facts, _) = NewVirtualLoop(faux, def);
            loopRef = loop;
            try
            {
                Assert.Equal(ModelChangeStatus.AppliedNow, loop.SetModel(virtualRef).Status);
                var seen = new List<AgentSessionEvent>();
                using var sub = events.Subscribe(seen.Add, kinds: null);

                var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
                DrainAll(events);

                Assert.Equal(RunStatus.Aborted, result.Status);
                Assert.Null(loop.State.Status.LastError);
                Assert.Equal(0, loop.State.Status.ConsecutiveFailures);
                Assert.Equal(0, faux.State.CallCount);
                Assert.Empty(await loop.GetCrashesAsync(CancellationToken.None));
                Assert.Single(seen, e => e.Kind == AgentSessionEventKind.RunStarted);
                Assert.Single(seen, e => e.Kind == AgentSessionEventKind.RunEnded);
                Assert.DoesNotContain(seen, e => e.Kind == AgentSessionEventKind.MessageEnded);
                Assert.DoesNotContain(seen, e => e.Kind == AgentSessionEventKind.RetryScheduled);
                if (abortTask is not null) await abortTask.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                loop.Dispose();
            }
        }
    }

    [Fact]
    public async Task T28_Route_failure_no_state_and_reopen_routes_from_restored_selection()
    {
        var virtualRef = new ModelRef("faux", "auto");
        var physicalRef = new ModelRef(Faux.DefaultProvider, Faux.DefaultModelId);
        var faux = new FauxProvider();
        var routes = new List<ModelRouteRequest>();
        var def = Def(provider: "faux", id: "auto", route: (req, _) =>
        {
            routes.Add(req);
            return routes.Count == 1
                ? Task.FromResult(new ModelRoute(physicalRef, ThinkingLevel.High, new JsonObject { ["turn"] = 7 }))
                : Task.FromResult(new ModelRoute(physicalRef, ThinkingLevel.High, req.State));
        });
        var runtime = TestModelRuntime.ForFaux(faux);
        Assert.True(runtime.AddVirtualModel(def));
        var files = new MemoryFileStore();
        const string storePath = "World_w1/sessions/k.jsonl";
        var host = new TestHost(files: files);

        // 首次运行：SetModel(虚拟) 不运行也落 model_change；run 写 state；第二次 run 读回 state
        var options1 = new AgentSessionOptions("k", "sys", Array.Empty<ITool>())
        {
            Model = new ModelOptions { Default = physicalRef },
            Store = new JsonlSessionStore(files, storePath),
        };
        var session1 = (AgentSession)await AgentSessionFactory.BuildAsync(
            "k", options1, "w1", host, trace: null, CancellationToken.None, runtime);
        try
        {
            Assert.Equal(ModelChangeStatus.AppliedNow, session1.SetModel(virtualRef).Status);
            Assert.Contains(session1.Facts.Index.Path.OfType<ModelChangeEntry>(),
                e => e.Provider == "faux" && e.ModelId == "auto");

            faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("first")) });
            var result1 = await session1.RunAsync(new UserTrigger("hi"), CancellationToken.None);
            Assert.Equal(RunStatus.Completed, result1.Status);
            Assert.Single(routes);
            Assert.Null(routes[0].State);
            var written = Assert.Single(session1.Facts.Index.Path.OfType<CustomEntry>(),
                e => e.CustomType == VirtualModelRouter.StateCustomType);
            Assert.Equal("{\"provider\":\"faux\",\"modelId\":\"auto\",\"state\":{\"turn\":7}}", written.Data!.ToJsonString());
            Assert.Equal("auto", session1.Status.ModelName);
            Assert.Equal(faux.GetModel(Faux.DefaultModelId).ContextWindow, session1.Status.ContextWindow);

            faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("second")) });
            var result2 = await session1.RunAsync(new UserTrigger("again"), CancellationToken.None);
            Assert.Equal(RunStatus.Completed, result2.Status);
            Assert.Equal(2, routes.Count);
            Assert.NotNull(routes[1].State);
            Assert.Equal("{\"turn\":7}", routes[1].State!.ToJsonString());
            Assert.Single(session1.Facts.Index.Path.OfType<CustomEntry>(),
                e => e.CustomType == VirtualModelRouter.StateCustomType);
        }
        finally
        {
            await ((IAsyncDisposable)session1).DisposeAsync();
        }

        // 重开同一 store 的新会话：默认故意指向物理 → 从 entries 恢复虚拟选择并路由，读到旧 state
        var options2 = new AgentSessionOptions("k", "sys", Array.Empty<ITool>())
        {
            Model = new ModelOptions { Default = physicalRef },
            Store = new JsonlSessionStore(files, storePath),
        };
        var session2 = (AgentSession)await AgentSessionFactory.BuildAsync(
            "k", options2, "w1", host, trace: null, CancellationToken.None, runtime);
        try
        {
            Assert.Contains(session2.Facts.Index.Path.OfType<ModelChangeEntry>(),
                e => e.Provider == "faux" && e.ModelId == "auto");
            faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("third")) });
            var result3 = await session2.RunAsync(new UserTrigger("third"), CancellationToken.None);
            Assert.Equal(RunStatus.Completed, result3.Status);
            Assert.Equal(3, routes.Count);
            Assert.Equal(virtualRef, routes[2].Selected);
            Assert.Equal(ModelRouteReason.User, routes[2].Reason);
            Assert.NotNull(routes[2].State);
            Assert.Equal("{\"turn\":7}", routes[2].State!.ToJsonString());
            Assert.Equal("auto", session2.Status.ModelName);
            Assert.Equal("faux", session2.Status.ProviderName);
            Assert.Equal(Faux.DefaultModelId, session2.Status.LastUsedModel);
            Assert.Equal(faux.GetModel(Faux.DefaultModelId).ContextWindow, session2.Status.ContextWindow);
            Assert.True(session2.Status.ContextWindow > 1000);   // 虚拟 def 窗口 1000 已被路由物理窗口覆盖
        }
        finally
        {
            await ((IAsyncDisposable)session2).DisposeAsync();
        }

        // state 写入 IO 失败 → 路由失败（Failed、不写 CrashLog、不重试、无新 assistant entry）
        {
            var failFaux = new FauxProvider();
            var failRoutes = new List<ModelRouteRequest>();
            var failDef = Def(provider: "faux", id: "auto", route: (req, _) =>
            {
                failRoutes.Add(req);
                return Task.FromResult(new ModelRoute(physicalRef, ThinkingLevel.Low, new JsonObject { ["turn"] = 1 }));
            });
            var failFiles = new MemoryFileStore();
            var failStore = new FailOnStateStore(new JsonlSessionStore(failFiles, storePath));
            var (loop, events, facts, _) = NewVirtualLoop(failFaux, failDef, store: failStore);
            try
            {
                Assert.Equal(ModelChangeStatus.AppliedNow, loop.SetModel(virtualRef).Status);
                await facts.AppendAsync(new MessageEntry { Message = User("seed") }, CancellationToken.None);   // header 已写，state 写会走 store
                failFaux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("never")) });
                var seen = new List<AgentSessionEvent>();
                using var sub = events.Subscribe(seen.Add, kinds: null);

                var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
                DrainAll(events);

                Assert.Equal(RunStatus.Failed, result.Status);
                Assert.Null(result.FinalText);
                Assert.Contains("虚拟模型路由状态写入失败", loop.State.Status.LastError);
                Assert.Equal(1, loop.State.Status.ConsecutiveFailures);
                Assert.Equal(0, failFaux.State.CallCount);
                Assert.Empty(await loop.GetCrashesAsync(CancellationToken.None));
                Assert.Single(seen, e => e.Kind == AgentSessionEventKind.RunStarted);
                Assert.Single(seen, e => e.Kind == AgentSessionEventKind.RunEnded);
                Assert.DoesNotContain(seen, e => e.Kind == AgentSessionEventKind.RetryScheduled);
                Assert.DoesNotContain(seen, e => e.Kind == AgentSessionEventKind.MessageEnded);
                Assert.DoesNotContain(facts.Index.Path.OfType<CustomEntry>(),
                    e => e.CustomType == VirtualModelRouter.StateCustomType);
                Assert.Single(facts.Index.Path.OfType<MessageEntry>(), e => e.Message is UserMessage);
            }
            finally
            {
                loop.Dispose();
            }
        }
    }

    [Fact]
    public async Task T30b_ThinkingLevel_select_hook_overrides_request_reasoning_without_rerouting()
    {
        using var rig = new ExtensionTestRig(withRuntime: true, loopUsesRuntime: true);
        var routes = new List<ModelRouteRequest>();
        var def = Def(provider: "faux", id: "auto", route: (req, _) =>
        {
            routes.Add(req);
            return Task.FromResult(new ModelRoute(new ModelRef(Faux.DefaultProvider, Faux.DefaultModelId), ThinkingLevel.Low));
        });
        var selectCalls = 0;
        ModelThinkingLevel? hookInput = null;
        rig.Register(new RecordingExtension((host, _) =>
        {
            host.RegisterModelRouter(def);
            host.OnThinkingLevelSelect((req, _) =>
            {
                selectCalls++;
                hookInput = req.ThinkingLevel;
                return new ValueTask<ModelThinkingLevel?>(ModelThinkingLevel.High);
            });
            return Task.CompletedTask;
        }));

        SimpleStreamOptions? capturedOptions = null;
        rig.Faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Factory((_, options, _, _) =>
            {
                capturedOptions = options;
                return Task.FromResult(Faux.AssistantMessage("ok"));
            }),
        });
        var virtualRef = new ModelRef("faux", "auto");
        Assert.Equal(ModelChangeStatus.AppliedNow, rig.Loop.SetModel(virtualRef).Status);

        var result = await rig.Loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Single(routes);   // OnThinkingLevelSelect 不触发第二次路由
        Assert.Equal(ModelRouteReason.User, routes[0].Reason);
        Assert.Equal(1, selectCalls);
        Assert.Equal(ModelThinkingLevel.Low, hookInput);                  // 钩子看到的是路由物理档位
        Assert.NotNull(capturedOptions);
        Assert.Equal(ThinkingLevel.High, capturedOptions!.Reasoning);     // 扩展返回的档位覆盖本次请求 reasoning
        Assert.Equal(ThinkingLevel.High, rig.Loop.State.Status.ThinkingLevel);   // 选择档位（clamp 后）未变
    }

    [Fact]
    public async Task T31_Startup_resolution_virtual_branch_and_restore_policy()
    {
        var virtualRef = new ModelRef("faux", "auto");
        var physicalRef = new ModelRef(Faux.DefaultProvider, Faux.DefaultModelId);

        // options.Model.Default 为已注册虚拟 → 首轮路由，不抛
        {
            var faux = new FauxProvider();
            var routes = new List<ModelRouteRequest>();
            var def = Def(provider: "faux", id: "auto", route: (req, _) =>
            {
                routes.Add(req);
                return Task.FromResult(new ModelRoute(physicalRef, ThinkingLevel.Low));
            });
            faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("ok-default")) });
            var (loop, _, _, _) = NewVirtualLoop(faux, def, model: new ModelOptions { Default = virtualRef });
            try
            {
                var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
                Assert.Equal(RunStatus.Completed, result.Status);
                Assert.Equal("ok-default", result.FinalText);
                var route = Assert.Single(routes);
                Assert.Equal(virtualRef, route.Selected);
                Assert.Equal(ModelRouteReason.User, route.Reason);
                Assert.Equal("auto", loop.State.Status.ModelName);
                Assert.Equal(Faux.DefaultModelId, loop.State.Status.LastUsedModel);
            }
            finally
            {
                loop.Dispose();
            }
        }

        // 分支最新 model_change 为已注册虚拟 → 以虚拟为选择（覆盖物理默认）
        {
            var faux = new FauxProvider();
            var routes = new List<ModelRouteRequest>();
            var def = Def(provider: "faux", id: "auto", route: (req, _) =>
            {
                routes.Add(req);
                return Task.FromResult(new ModelRoute(physicalRef, ThinkingLevel.Low));
            });
            faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("ok-branch")) });
            var (loop, _, _, _) = NewVirtualLoop(faux, def, model: new ModelOptions { Default = physicalRef });
            try
            {
                Assert.Equal(ModelChangeStatus.AppliedNow, loop.SetModel(virtualRef).Status);
                var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
                Assert.Equal(RunStatus.Completed, result.Status);
                Assert.Equal(virtualRef, Assert.Single(routes).Selected);
                Assert.Equal("auto", loop.State.Status.ModelName);
                Assert.Equal(Faux.DefaultModelId, loop.State.Status.LastUsedModel);
            }
            finally
            {
                loop.Dispose();
            }
        }

        // 分支 model_change 为未注册虚拟 + Strict → 原模型不可用（RestorePolicy.Strict）
        {
            var faux = new FauxProvider();
            var routes = new List<ModelRouteRequest>();
            var def = Def(provider: "faux", id: "auto", route: (req, _) =>
            {
                routes.Add(req);
                return Task.FromResult(new ModelRoute(physicalRef, ThinkingLevel.Low));
            });
            var (loop, _, facts, _) = NewVirtualLoop(faux, def,
                model: new ModelOptions { Restore = RestorePolicy.Strict, Default = physicalRef });
            try
            {
                await facts.AppendAsync(new ModelChangeEntry { Provider = "v", ModelId = "gone" }, CancellationToken.None);
                var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                    () => loop.RunAsync(new UserTrigger("hi"), CancellationToken.None));
                Assert.Equal("原模型不可用（RestorePolicy.Strict）", ex.Message);
                Assert.Empty(routes);
                Assert.Equal(0, faux.State.CallCount);
            }
            finally
            {
                loop.Dispose();
            }
        }

        // 分支 model_change 为未注册虚拟 + Fallback + 注册物理默认 → 用默认物理跑，Route 不被调
        {
            var faux = new FauxProvider();
            var routes = new List<ModelRouteRequest>();
            var def = Def(provider: "faux", id: "auto", route: (req, _) =>
            {
                routes.Add(req);
                return Task.FromResult(new ModelRoute(physicalRef, ThinkingLevel.Low));
            });
            var sent = new List<Model>();
            faux.SetResponses(new FauxResponseStep[]
            {
                new FauxResponseStep.Factory((_, _, _, model) =>
                {
                    sent.Add(model);
                    return Task.FromResult(Faux.AssistantMessage("fallback-ok"));
                }),
            });
            var (loop, _, facts, _) = NewVirtualLoop(faux, def,
                model: new ModelOptions { Restore = RestorePolicy.Fallback, Default = physicalRef });
            try
            {
                await facts.AppendAsync(new ModelChangeEntry { Provider = "v", ModelId = "gone" }, CancellationToken.None);
                var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
                Assert.Equal(RunStatus.Completed, result.Status);
                Assert.Empty(routes);
                var requested = Assert.Single(sent);
                Assert.Equal(Faux.DefaultModelId, requested.Id);
                Assert.Equal(Faux.DefaultProvider, requested.Provider);
                Assert.Equal(Faux.DefaultModelId, loop.State.Status.ModelName);
                Assert.Equal(Faux.DefaultModelId, loop.State.Status.LastUsedModel);
            }
            finally
            {
                loop.Dispose();
            }
        }

        // 物理默认 + 无分支模型 → 现行解析链不变（Route 不调）
        {
            var faux = new FauxProvider();
            var routes = new List<ModelRouteRequest>();
            var def = Def(provider: "faux", id: "auto", route: (req, _) =>
            {
                routes.Add(req);
                return Task.FromResult(new ModelRoute(physicalRef, ThinkingLevel.Low));
            });
            faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("physical-ok")) });
            var (loop, _, _, _) = NewVirtualLoop(faux, def, model: new ModelOptions { Default = physicalRef });
            try
            {
                var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
                Assert.Equal(RunStatus.Completed, result.Status);
                Assert.Empty(routes);
                Assert.Equal(Faux.DefaultModelId, loop.State.Status.ModelName);
                Assert.Equal(Faux.DefaultModelId, loop.State.Status.LastUsedModel);
            }
            finally
            {
                loop.Dispose();
            }
        }

        // models == null → 仍抛
        {
            var facts = SessionFacts.Create(null, "w", "k", null);
            var events = new EventDispatcher("k");
            var state = new SessionState("k", events);
            var loop = new AgentLoop(
                facts,
                new ContextAssembler(facts, null),
                new ToolRegistry(Array.Empty<ITool>(), Array.Empty<ITool>(), facts, state, events, Array.Empty<IToolGuard>(), "k"),
                Array.Empty<IToolGuard>(),
                new AgentSessionOptions("k", "sys", Array.Empty<ITool>()),
                new TestHost(),
                events,
                models: null,
                state);
            try
            {
                var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                    () => loop.RunAsync(new UserTrigger("hi"), CancellationToken.None));
                Assert.Contains("没有可用的模型", ex.Message);
            }
            finally
            {
                loop.Dispose();
            }
        }
    }

    [Fact]
    public async Task T32_R17_and_cache_warmer_use_routed_physical()
    {
        var virtualRef = new ModelRef("faux", "auto");
        var physicalRef = new ModelRef(Faux.DefaultProvider, Faux.DefaultModelId);

        // R17 model_context_snapshot.modelName == 路由物理 id；Status / LastUsedModel / TurnStarted 不混
        {
            var faux = new FauxProvider();
            var routes = new List<ModelRouteRequest>();
            var def = Def(provider: "faux", id: "auto", route: (req, _) =>
            {
                routes.Add(req);
                return Task.FromResult(new ModelRoute(physicalRef, ThinkingLevel.High));
            });
            faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("hi there")) });
            var session = await NewVirtualSessionAsync(faux, def, new ModelOptions { Default = virtualRef });
            try
            {
                var seen = new List<AgentSessionEvent>();
                using var sub = session.Subscribe(seen.Add, kinds: null);
                var result = await session.RunAsync(new UserTrigger("hi"), CancellationToken.None);
                DrainAll(session.Dispatcher);

                Assert.Equal(RunStatus.Completed, result.Status);
                Assert.Single(routes);

                var snapshots = session.GetRecentEntries(50, new[] { EntryKind.Custom })
                    .OfType<CustomEntry>()
                    .Where(e => e.CustomType == ContextSnapshotRecorder.CustomType)
                    .ToArray();
                var snapshot = Assert.Single(snapshots);
                Assert.Equal(Faux.DefaultModelId, snapshot.Data!["modelName"]!.GetValue<string>());

                Assert.Equal("auto", session.Status.ModelName);
                Assert.Equal("faux", session.Status.ProviderName);
                Assert.Equal(Faux.DefaultModelId, session.Status.LastUsedModel);
                var turn = Assert.Single(seen, e => e.Kind == AgentSessionEventKind.TurnStarted);
                Assert.Equal(physicalRef, Assert.IsType<TurnStartedPayload>(turn.Payload).Model);
            }
            finally
            {
                await ((IAsyncDisposable)session).DisposeAsync();
            }
        }

        // CacheWarmer：捕获的真实请求模型 + 续命请求都是路由物理模型
        {
            var faux = new FauxProvider(new FauxProviderOptions
            {
                Models = new[] { new FauxModelDefinition { Id = "faux-1", ContextWindow = 128000 } },
            });
            var routes = new List<ModelRouteRequest>();
            var def = Def(provider: "faux", id: "auto", route: (req, _) =>
            {
                routes.Add(req);
                return Task.FromResult(new ModelRoute(physicalRef, ThinkingLevel.High));
            }) with { ContextWindow = 128000 };   // 预热用长 system prompt：④ 路由前的窗口配额按 def.ContextWindow
            var runtime = TestModelRuntime.ForFaux(faux);
            Assert.True(runtime.AddVirtualModel(def));
            var port = new WarmVirtualPort(faux, runtime);
            var delay = new ManualDelay();
            var sent = new List<(Model Model, SimpleStreamOptions? Options)>();
            faux.SetResponses(new FauxResponseStep[]
            {
                new FauxResponseStep.Factory((_, options, _, model) =>
                {
                    sent.Add((model, options));
                    return Task.FromResult(Faux.AssistantMessage("real"));
                }),
                new FauxResponseStep.Factory((_, options, _, model) =>
                {
                    sent.Add((model, options));
                    return Task.FromResult(Faux.AssistantMessage("warm"));
                }),
            });
            var (loop, _, _, facts) = TestLoop.Create(
                systemPrompt: new string('x', 100_000),
                models: port,
                model: new ModelOptions { Default = virtualRef, CacheWarming = CacheWarmingMode.Idle },
                cacheWarmDelay: delay.Delay);
            try
            {
                var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
                Assert.Equal(RunStatus.Completed, result.Status);
                Assert.Equal(1, faux.State.CallCount);
                Assert.Equal(CacheWarmingState.Scheduled, loop.State.Status.CacheWarming!.State);

                await WaitUntilAsync(() => delay.Calls == 1, "预热定时器已排定");
                delay.CompleteNext();
                await WaitUntilAsync(
                    () => sent.Count == 2 && facts.Index.Path.OfType<UsageEntry>().Any(),
                    "续命请求完成");

                Assert.Equal(Faux.DefaultModelId, sent[0].Model.Id);
                Assert.Equal(Faux.DefaultModelId, sent[1].Model.Id);
                Assert.Equal(1, sent[1].Options!.MaxTokens);
                Assert.Equal(new[] { "faux-1", "faux-1" }, port.StreamModelIds.ToArray());
                Assert.Equal("auto", loop.State.Status.ModelName);
                Assert.Equal("faux-1", loop.State.Status.LastUsedModel);
            }
            finally
            {
                loop.Dispose();
            }
        }
    }

    [Fact]
    public async Task NavigateTree_back_to_virtual_selection_syncs_status_and_next_run_routes()
    {
        var faux = new FauxProvider();
        var virtualRef = new ModelRef("faux", "auto");
        var physicalRef = new ModelRef(Faux.DefaultProvider, Faux.DefaultModelId);
        var routes = new List<ModelRouteRequest>();
        var def = Def(provider: "faux", id: "auto", route: (req, _) =>
        {
            routes.Add(req);
            return Task.FromResult(new ModelRoute(physicalRef, ThinkingLevel.Low));
        });
        var (loop, events, facts, _) = NewVirtualLoop(faux, def, model: new ModelOptions { Default = physicalRef });
        try
        {
            // 物理分支：u1 → a1 →（SetModel(物理) 写下的 model_change）；虚拟分支：u1 → model_change(virtual)。
            var u1 = (MessageEntry)await facts.AppendAsync(new MessageEntry { Message = User("u1") }, CancellationToken.None);
            var a1 = (MessageEntry)await facts.AppendAsync(new MessageEntry { Message = Faux.AssistantMessage("物理分支答") }, CancellationToken.None);
            facts.Index.SetLeaf(u1.Id);
            var virtualChange = await facts.AppendAsync(
                new ModelChangeEntry { Provider = virtualRef.Provider, ModelId = virtualRef.ModelId }, CancellationToken.None);
            facts.Index.SetLeaf(a1.Id);

            // 当前在物理分支：控制面选择 = 物理模型。
            Assert.Equal(ModelChangeStatus.AppliedNow, loop.SetModel(physicalRef).Status);
            Assert.Equal(physicalRef.ModelId, loop.State.Status.ModelName);
            Assert.False(loop.Model.TryGetVirtualSelection(out _, out _));

            // 导航到以虚拟 model_change 结尾的分支：不等下一轮 run，Status / ModelController 就同步为虚拟选择。
            await loop.NavigateTreeAsync(virtualChange.Id, new NavigateOptions(Summarize: false), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(virtualChange.Id, facts.Index.LeafId);
            Assert.Equal(def.Id, loop.State.Status.ModelName);
            Assert.Equal(def.Provider, loop.State.Status.ProviderName);
            Assert.Equal(def.ContextWindow ?? 0, loop.State.Status.ContextWindow);
            Assert.Equal(ThinkingLevel.High, loop.State.Status.ThinkingLevel);   // 分支档位 Medium 按 def [Low, High] 向上 clamp
            Assert.True(loop.Model.TryGetVirtualSelection(out var selected, out var selectedDef));
            Assert.Equal(virtualRef, selected);
            Assert.Same(def, selectedDef);

            // 下一轮 run：首轮路由以该虚拟选择为 Selected，Status.ModelName 保持虚拟。
            faux.SetResponses(new[] { new FauxResponseStep.Response(Faux.AssistantMessage("路由后答")) });
            var result = await loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);

            Assert.Equal(RunStatus.Completed, result.Status);
            var route = Assert.Single(routes);
            Assert.Equal(virtualRef, route.Selected);
            Assert.Equal(ModelRouteReason.User, route.Reason);
            Assert.Equal(ThinkingLevel.High, route.ThinkingLevel);
            Assert.Equal(def.Id, loop.State.Status.ModelName);
            Assert.Equal(physicalRef.ModelId, loop.State.Status.LastUsedModel);
            DrainAll(events);
        }
        finally
        {
            loop.Dispose();
        }
    }

    [Fact]
    public async Task AbortRetry_during_retry_virtual_route_keeps_model_error_for_LastError_and_RetryEnded()
    {
        var faux = new FauxProvider();
        var virtualRef = new ModelRef("faux", "auto");
        var physicalRef = new ModelRef(Faux.DefaultProvider, Faux.DefaultModelId);
        var routes = new List<ModelRouteRequest>();
        var retryRouteEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var def = Def(provider: "faux", id: "auto", route: async (req, ct) =>
        {
            routes.Add(req);
            if (req.Reason == ModelRouteReason.Retry)
            {
                retryRouteEntered.TrySetResult(true);
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            }

            return new ModelRoute(physicalRef, ThinkingLevel.Low);
        });
        const string rateLimited = "429 rate limit exceeded";
        faux.SetResponses(new FauxResponseStep[]
        {
            new FauxResponseStep.Response(Faux.AssistantMessage("", StopReason.Error, rateLimited)),
            new FauxResponseStep.Response(Faux.AssistantMessage("never")),
        });
        var settings = new PiSettings
        {
            RetryPolicy = new RetryPolicy { MaxAttempts = 2, BaseDelayMs = 1, MaxDelayMs = 1 },
        };
        var (loop, events, facts, _) = NewVirtualLoop(faux, def, settings: settings, retryDelay: (_, _) => Task.CompletedTask);
        try
        {
            Assert.Equal(ModelChangeStatus.AppliedNow, loop.SetModel(virtualRef).Status);
            var seen = new List<AgentSessionEvent>();
            using var sub = events.Subscribe(seen.Add, kinds: null);

            var runTask = loop.RunAsync(new UserTrigger("hi"), CancellationToken.None);
            await retryRouteEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(loop.State.Status.IsRetrying);
            await loop.AbortRetryAsync();
            var result = await runTask.WaitAsync(TimeSpan.FromSeconds(10));
            DrainAll(events);

            Assert.Equal(RunStatus.Failed, result.Status);   // 重试路由被 AbortRetryAsync 中止 → Failed（不是 Aborted）
            Assert.Equal(2, routes.Count);
            Assert.Equal(ModelRouteReason.Retry, routes[1].Reason);
            var ended = Assert.Single(seen, e => e.Kind == AgentSessionEventKind.RetryEnded);
            var payload = Assert.IsType<RetryEndedPayload>(ended.Payload);
            Assert.False(payload.Success);
            Assert.Equal(rateLimited, payload.FinalError);
            Assert.Equal(rateLimited, loop.State.Status.LastError);   // 与退避中止同口径：模型错误原文，不是取消文案
            Assert.Equal(1, loop.State.Status.ConsecutiveFailures);
            Assert.False(loop.State.Status.IsRetrying);
            Assert.Equal(0, loop.State.Status.RetryAttempt);
            Assert.Null(loop.State.Status.NextRetryAtTicks);
            Assert.Equal(1, faux.State.CallCount);
            Assert.Empty(await loop.GetCrashesAsync(CancellationToken.None));
            _ = facts;
        }
        finally
        {
            loop.Dispose();
        }
    }

    /// <summary>第 <paramref name="failOnCall"/> 次 <c>AppendAsync</c> 抛 <see cref="IOException"/> 的 store。</summary>
    private sealed class FailOnAppendStore : ISessionStore
    {
        private readonly int _failOnCall;
        private int _calls;

        internal FailOnAppendStore(int failOnCall) => _failOnCall = failOnCall;

        public string? Location => "fail-on-nth.jsonl";

        public bool Exists => false;

        public Task AppendAsync(FileEntry entry, CancellationToken ct)
        {
            _calls++;
            return _calls == _failOnCall
                ? throw new IOException("disk full on call " + _calls)
                : Task.CompletedTask;
        }

        public Task<IReadOnlyList<FileEntry>> ReadAllAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyList<FileEntry>>(Array.Empty<FileEntry>());

        public Task FlushAsync(CancellationToken ct) => Task.CompletedTask;

        public Task DeleteAsync(CancellationToken ct) => Task.CompletedTask;
    }

    /// <summary>虚拟模型路由状态条目（<c>virtual_model_state</c>）落盘时抛 <see cref="IOException"/> 的包装 store。</summary>
    private sealed class FailOnStateStore : ISessionStore
    {
        private readonly ISessionStore _inner;

        internal FailOnStateStore(ISessionStore inner) => _inner = inner;

        public string? Location => _inner.Location;

        public bool Exists => _inner.Exists;

        public Task AppendAsync(FileEntry entry, CancellationToken ct)
        {
            if (entry is CustomEntry { CustomType: VirtualModelRouter.StateCustomType })
                throw new IOException("state write failed");
            return _inner.AppendAsync(entry, ct);
        }

        public Task<IReadOnlyList<FileEntry>> ReadAllAsync(CancellationToken ct) => _inner.ReadAllAsync(ct);

        public Task FlushAsync(CancellationToken ct) => _inner.FlushAsync(ct);

        public Task DeleteAsync(CancellationToken ct) => _inner.DeleteAsync(ct);
    }

    /// <summary>普通测试工具：记录调用次数并返回固定文本。</summary>
    private sealed class SimpleTool : ITool
    {
        internal SimpleTool(string name) => Name = name;

        internal int Calls { get; private set; }

        public string Name { get; }

        public string Description => "测试工具";

        public JsonObject Parameters { get; } = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["text"] = new JsonObject { ["type"] = "string" },
            },
        };

        public SideEffectKind SideEffect => SideEffectKind.Idempotent;

        public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;

        public JsonNode? PrepareArguments(JsonObject raw) => null;

        public Task<AgentToolResult> ExecuteAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new AgentToolResult
            {
                Content = new ContentBlock[] { new TextContent { Text = "tool-ok" } },
            });
        }
    }

    /// <summary>可手动触发的延迟（缓存预热定时器测试用）。</summary>
    private sealed class ManualDelay
    {
        private readonly object _gate = new object();
        private readonly List<TaskCompletionSource<bool>> _pending = new List<TaskCompletionSource<bool>>();

        internal int Calls
        {
            get { lock (_gate) return _pending.Count; }
        }

        internal Task Delay(TimeSpan delay, CancellationToken ct)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate) _pending.Add(tcs);
            if (ct.CanBeCanceled)
            {
                var token = ct;
                token.Register(() => tcs.TrySetCanceled(token));
            }

            return tcs.Task;
        }

        internal void CompleteNext()
        {
            TaskCompletionSource<bool>? next;
            lock (_gate) next = _pending.FirstOrDefault(t => !t.Task.IsCompleted);
            next?.TrySetResult(true);
        }
    }

    /// <summary>把 faux 物理模型包成「带 PromptCache / Cost 的可预热模型」，虚拟路由经 ModelRuntime 查表。</summary>
    private sealed class WarmVirtualPort : IModelPort, IVirtualModelPort
    {
        private readonly FauxProvider _faux;
        private readonly ModelRuntime _virtuals;

        internal WarmVirtualPort(FauxProvider faux, ModelRuntime virtuals)
        {
            _faux = faux;
            _virtuals = virtuals;
        }

        internal List<string> StreamModelIds { get; } = new List<string>();

        public Model? Resolve(ModelRef? preferred)
        {
            if (preferred is null) return null;
            var target = preferred.Value;
            if (!string.Equals(target.Provider, _faux.Provider.Id, StringComparison.Ordinal)) return null;
            var model = _faux.Models.FirstOrDefault(m => string.Equals(m.Id, target.ModelId, StringComparison.Ordinal));
            if (model is null) return null;

            return model with
            {
                Cost = new ModelCost(30, 150, 3, 37.5),
                PromptCache = new ModelPromptCache { Short = 300, Long = 300 },
            };
        }

        public StreamFn Stream => (model, context, options) =>
        {
            StreamModelIds.Add(model.Id);
            return _faux.Provider.Stream(model, context, options);
        };

        public VirtualModelDefinition? FindVirtualModel(ModelRef model) => _virtuals.FindVirtualModel(model);
    }
}
