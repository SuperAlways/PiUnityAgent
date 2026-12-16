using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Providers;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Entries;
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
}
