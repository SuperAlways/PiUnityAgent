using System;
using System.Collections.Generic;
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

            Assert.Equal("auto", loop.State.Status.ModelName);
            Assert.Equal("faux", loop.State.Status.ProviderName);
            Assert.Equal(1000, loop.State.Status.ContextWindow);
            Assert.Equal(ThinkingLevel.High, loop.State.Status.ThinkingLevel);
            var modelEntry = Assert.Single(facts.Index.Path.OfType<ModelChangeEntry>());
            Assert.Equal("faux", modelEntry.Provider);
            Assert.Equal("auto", modelEntry.ModelId);
            var changed = Assert.Single(seen, e => e.Kind == AgentSessionEventKind.ModelChanged);
            var payload = Assert.IsType<ModelChangedPayload>(changed.Payload);
            Assert.Equal(virtualRef, payload.To);
            Assert.Equal(ThinkingLevel.High, payload.EffectiveThinking);
            Assert.Equal(0, routeCalls);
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
