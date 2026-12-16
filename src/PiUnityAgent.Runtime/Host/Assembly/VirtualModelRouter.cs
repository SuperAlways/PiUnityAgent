using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Host.Assembly;

// P5.9 §4.7 虚拟模型路由的地基：端口查询、选择档位 clamp、状态 custom 的读取、Previous / Reason 分类与 RouteAsync 的校验。
// 这里全是纯逻辑 + 一次 AppendAsync，不认识 AgentLoop / ModelController；"什么时候路由"是调用方的事。
//
// 四条不能改错的规则：
//  ① 路由结果必须是**已注册且有凭据的物理**模型：route.Model 是已注册虚拟 → 失败（防路由器把虚拟当物理）；
//     models.Resolve(route.Model) 为 null → 失败（未注册 / 无凭据）。**不 fallback**（19 A.4e3 语义 3）。
//  ② 路线失败一律是 VirtualModelRouteException（不是 OperationCanceledException 子类）：AgentLoop 认出它走
//     RunResult.Failed，不写 CrashLog、不自动重试、不伪造 AssistantMessage。
//  ③ 只有「reason != Direct 且 router 给了新 state（非 null 且不是 request.State 同引用）」才写一条
//     custom："virtual_model_state"（不带 `.`，框架保留）+ data { provider, modelId, state } camelCase；
//     写的是 DeepClone（router 之后改它不影响落盘）；**不发 EntryAppended**（custom 规则）。Direct 不读不写。
//  ④ 路由后的档位按**物理模型**再 clamp（ModelMapping.Clamp）；选择档位只进 request.ThinkingLevel。

/// <summary>一次虚拟路由的结果（spec §4.7）：路由后的物理模型 + 按物理 clamp 后的档位 + 物理 ref。</summary>
/// <param name="Physical">实际发请求的物理模型（<see cref="IModelPort.Resolve(ModelRef?)"/> 的返回）。</param>
/// <param name="Thinking">按物理模型 clamp 后的档位（请求层用它映射 <c>StreamOptions.Reasoning</c>）。</param>
/// <param name="PhysicalRef">路由到的物理模型 ref（<c>route.Model</c> 原值）。</param>
internal sealed record RoutedModel(Model Physical, ThinkingLevel Thinking, ModelRef PhysicalRef);

/// <summary>虚拟模型路由失败（spec §4.7 / §7.2-11）：<see cref="Message"/> 即给玩家 / <c>RunResult.LastError</c> 的原因。</summary>
/// <remarks>
/// <para><b>不是 <see cref="OperationCanceledException"/> 子类</b>：取消由原样透传的 OCE 表达（<c>ct</c> 已取消时）；
/// 路由失败是"这次请求失败"，<c>AgentLoop</c> 据此走 <c>RunResult.Failed</c>、<b>不写 CrashLog</b>、<b>不自动重试</b>。</para>
/// </remarks>
internal sealed class VirtualModelRouteException : Exception
{
    /// <summary>只有原因文本（如"虚拟模型路由失败：路由器返回 null"）。</summary>
    internal VirtualModelRouteException(string message) : base(message) { }

    /// <summary>原因文本 + 内层异常（路由器 / 状态写入抛出的原始异常）。</summary>
    internal VirtualModelRouteException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>虚拟模型路由器的纯函数与 <see cref="RouteAsync"/>（spec §4.7）。</summary>
internal static class VirtualModelRouter
{
    /// <summary>虚拟模型路由状态所在的 <c>custom</c> 条目类型（框架保留；不带 <c>.</c>，<c>20</c> 的 customType 登记表收口时加一行）。</summary>
    internal const string StateCustomType = "virtual_model_state";

    /// <summary>这个 ref 是不是已注册的虚拟模型（<paramref name="models"/> 不实现 <see cref="IVirtualModelPort"/> 或为 null → false）。</summary>
    internal static bool IsRegisteredVirtual(IModelPort? models, ModelRef model)
        => (models as IVirtualModelPort)?.FindVirtualModel(model) is not null;

    /// <summary>把选择档位按虚拟模型的 <see cref="VirtualModelDefinition.ThinkingLevels"/> clamp 到最近支持档。</summary>
    /// <param name="level">选择档位。</param>
    /// <param name="def">虚拟模型定义。</param>
    /// <remarks>
    /// <para><c>ThinkingLevels</c> 为 <c>null</c> 或空 → 不约束，<paramref name="level"/> 原样返回。</para>
    /// <para>包含 → 原样返回；否则按 <see cref="ModelMapping.AllThinkingLevels"/> 六档序<b>先向上</b>找最近的受支持档
    /// （从 <paramref name="level"/> 所在索引到 <c>Max</c>），<b>再向下</b>找（从上一档到 <c>Minimal</c>）——
    /// 与 <c>ModelOperations.ClampThinkingLevel</c> 同口径。</para>
    /// <para>六档里一个都不支持（如手填了越界枚举值）→ 原样返回（不降级为空，与 <see cref="ModelMapping.Clamp"/> 的防御一致）。</para>
    /// </remarks>
    internal static ThinkingLevel ClampSelectionThinking(ThinkingLevel level, VirtualModelDefinition def)
    {
        var supported = def?.ThinkingLevels;
        if (supported is null || supported.Count == 0) return level;
        if (Contains(supported, level)) return level;

        var levels = ModelMapping.AllThinkingLevels;
        var requested = -1;
        for (var i = 0; i < levels.Count; i++)
        {
            if (levels[i] != level) continue;
            requested = i;
            break;
        }

        if (requested < 0) return level;

        for (var i = requested; i < levels.Count; i++)
        {
            if (Contains(supported, levels[i])) return levels[i];
        }

        for (var i = requested - 1; i >= 0; i--)
        {
            if (Contains(supported, levels[i])) return levels[i];
        }

        return level;
    }

    /// <summary>读当前分支上最后一条匹配 <paramref name="selected"/> 的虚拟路由状态（深拷贝）；没有 → <c>null</c>，不抛。</summary>
    /// <param name="facts">会话事实底座（扫<b>当前分支</b> <see cref="SessionFacts.Index"/>.Path，倒序）。</param>
    /// <param name="selected">选中的虚拟模型 ref（按 <c>(Provider, ModelId)</c> Ordinal 匹配）。</param>
    /// <remarks>
    /// <para>只认 <see cref="CustomEntry"/> 且 <c>CustomType == <see cref="StateCustomType"/></c> 且 <c>Data</c> 是
    /// <see cref="JsonObject"/> 且 <c>provider</c> / <c>modelId</c> 是字符串并与 <paramref name="selected"/> 序数相等者。</para>
    /// <para><b>找到匹配即停</b>：它的 <c>state</c> 缺失 → 返回 <c>null</c>（不再往前翻旧状态）；形状不对 / 缺键的条目跳过继续往前。</para>
    /// <para>返回 <see cref="JsonNode.DeepClone()"/>：router 改它不影响已落盘 / 缓存引用
    /// （router 原样返回 <c>request.State</c> 引用时"不写新条目"的 <c>ReferenceEquals</c> 判定仍成立）。</para>
    /// </remarks>
    internal static JsonNode? ReadState(SessionFacts facts, ModelRef selected)
    {
        var path = facts.Index.Path;
        for (var i = path.Count - 1; i >= 0; i--)
        {
            if (path[i] is not CustomEntry custom) continue;
            if (!string.Equals(custom.CustomType, StateCustomType, StringComparison.Ordinal)) continue;
            if (custom.Data is not JsonObject data) continue;
            if (!TryGetString(data, "provider", out var provider)
                || !string.Equals(provider, selected.Provider, StringComparison.Ordinal)) continue;
            if (!TryGetString(data, "modelId", out var modelId)
                || !string.Equals(modelId, selected.ModelId, StringComparison.Ordinal)) continue;

            return data["state"]?.DeepClone();
        }

        return null;
    }

    /// <summary>最近一次成功的物理模型：倒序找第一条 <see cref="StopReason"/> 既不是 Error 也不是 Aborted 的 assistant。</summary>
    /// <param name="messages">本轮上下文消息（含 system）。</param>
    /// <returns>它的 <c>(Provider, Model)</c>；没有符合条件的 assistant → <c>null</c>。</returns>
    internal static ModelRef? FindPrevious(IReadOnlyList<Message> messages)
    {
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            if (messages[i] is not AssistantMessage assistant) continue;
            if (assistant.StopReason == StopReason.Error || assistant.StopReason == StopReason.Aborted) continue;

            return new ModelRef(assistant.Provider, assistant.Model);
        }

        return null;
    }

    /// <summary>按消息序列判定这次路由的理由（<see cref="ModelRouteReason.User"/> / <see cref="ModelRouteReason.Continuation"/>）。</summary>
    /// <param name="messages">本轮上下文消息（含 system）。</param>
    /// <remarks>
    /// 从末往前找最后一条 <see cref="AssistantMessage"/> 的位置 <c>i</c>：存在 → 它之后只要有一条 <see cref="UserMessage"/> 就是
    /// <see cref="ModelRouteReason.User"/>，否则 <see cref="ModelRouteReason.Continuation"/>；没有 assistant →
    /// 整份 messages 里只要有 <see cref="UserMessage"/> 就是 User，否则 Continuation。
    /// </remarks>
    internal static ModelRouteReason ClassifyReason(IReadOnlyList<Message> messages)
    {
        var lastAssistant = -1;
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            if (messages[i] is not AssistantMessage) continue;
            lastAssistant = i;
            break;
        }

        if (lastAssistant >= 0)
        {
            for (var i = lastAssistant + 1; i < messages.Count; i++)
            {
                if (messages[i] is UserMessage) return ModelRouteReason.User;
            }

            return ModelRouteReason.Continuation;
        }

        for (var i = 0; i < messages.Count; i++)
        {
            if (messages[i] is UserMessage) return ModelRouteReason.User;
        }

        return ModelRouteReason.Continuation;
    }

    /// <summary>调路由器并校验结果（spec §4.7 / §7.2-14）：已注册物理目标、按物理 clamp 档位、需要时写状态 custom。</summary>
    /// <param name="def">选中的虚拟模型定义；<c>null</c> 或 <see cref="VirtualModelDefinition.Route"/> 为 <c>null</c> → <see cref="VirtualModelRouteException"/>。</param>
    /// <param name="selected">选中的虚拟模型 ref（写进状态 custom 的 <c>provider</c> / <c>modelId</c>）。</param>
    /// <param name="selectionThinking">选择档位（原样进 <see cref="ModelRouteRequest.ThinkingLevel"/>）。</param>
    /// <param name="reason">这次请求的理由（<see cref="ModelRouteReason.Direct"/> 不读不写 state）。</param>
    /// <param name="messages">本轮完整上下文（含 system），原样进 <see cref="ModelRouteRequest.Messages"/>。</param>
    /// <param name="previous">上次成功的物理模型（<see cref="FindPrevious"/> 的结果）。</param>
    /// <param name="state">上次路由状态（<see cref="ReadState"/> 的结果；Direct 传 <c>null</c>）。</param>
    /// <param name="failed">失败的那次请求（仅 <see cref="ModelRouteReason.Retry"/> 时有值）。</param>
    /// <param name="models">模型端口：先判 <c>route.Model</c> 不是已注册虚拟，再 <see cref="IModelPort.Resolve(ModelRef?)"/> 取物理模型。</param>
    /// <param name="facts">会话事实底座（写状态 custom 用；先于请求发送落盘，随后请求失败 state 也保留）。</param>
    /// <param name="ct">取消；router 抛 <see cref="OperationCanceledException"/> 且 <paramref name="ct"/> 已取消 → 原样抛。</param>
    /// <returns>物理模型 + 按物理 clamp 后的档位 + 物理 ref。</returns>
    /// <exception cref="VirtualModelRouteException">路由器未配置 / 抛非取消异常 / 返回 null / 返回虚拟 / 目标不可用 / 状态写入失败。</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> 已取消且 router 抛出（原样透传）。</exception>
    /// <remarks>
    /// <para><b>校验顺序</b>：<c>def</c> / <c>def.Route</c> null → 调 router（OCE 且 ct 已取消 → 原样抛；其它异常 → 包装）→
    /// 结果 null → 结果是已注册虚拟 → <c>models.Resolve(route.Model)</c> null → <c>ModelMapping.Clamp</c> →
    /// 写 state（<c>reason != Direct &amp;&amp; route.State != null &amp;&amp; !ReferenceEquals(route.State, state)</c>，
    /// <see cref="SessionFacts.AppendAsync"/> + <see cref="CancellationToken.None"/>；**不发 EntryAppended**）→ 返回。</para>
    /// <para><b>状态写入失败</b>包装成 <see cref="VirtualModelRouteException"/>（消息 <c>"虚拟模型路由状态写入失败：" + 异常类型名</c>），
    /// 同样走失败路径（不写 CrashLog）。</para>
    /// </remarks>
    internal static async Task<RoutedModel> RouteAsync(
        VirtualModelDefinition def,
        ModelRef selected,
        ThinkingLevel selectionThinking,
        ModelRouteReason reason,
        IReadOnlyList<Message> messages,
        ModelRef? previous,
        JsonNode? state,
        FailedRequestInfo? failed,
        IModelPort models,
        SessionFacts facts,
        CancellationToken ct)
    {
        if (def is null) throw new VirtualModelRouteException("虚拟模型路由失败：虚拟模型定义为 null");
        if (def.Route is null) throw new VirtualModelRouteException("虚拟模型路由失败：虚拟模型未提供路由器");

        var request = new ModelRouteRequest
        {
            Selected = selected,
            ThinkingLevel = selectionThinking,
            Reason = reason,
            Previous = previous,
            State = state,
            Messages = messages,
            Failed = failed,
        };

        ModelRoute? route;
        try
        {
            route = await def.Route(request, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 调用方取消：原样透传（AgentLoop 按 Aborted 收口，不是路由失败）。
            throw;
        }
        catch (Exception ex)
        {
            throw new VirtualModelRouteException("虚拟模型路由失败：" + ex.Message, ex);
        }

        if (route is null)
            throw new VirtualModelRouteException("虚拟模型路由失败：路由器返回 null");

        if (IsRegisteredVirtual(models, route.Model))
        {
            throw new VirtualModelRouteException(
                "虚拟模型路由失败：路由到了虚拟模型：" + route.Model.Provider + "/" + route.Model.ModelId);
        }

        var resolved = models?.Resolve(route.Model);
        if (resolved is null)
        {
            throw new VirtualModelRouteException(
                "虚拟模型路由失败：路由目标模型不可用：" + route.Model.Provider + "/" + route.Model.ModelId);
        }

        var clamped = ModelMapping.Clamp(route.ThinkingLevel, resolved);

        if (reason != ModelRouteReason.Direct && route.State is not null && !ReferenceEquals(route.State, state))
        {
            try
            {
                await facts.AppendAsync(new CustomEntry
                {
                    CustomType = StateCustomType,
                    Data = new JsonObject
                    {
                        ["provider"] = selected.Provider,
                        ["modelId"] = selected.ModelId,
                        ["state"] = route.State.DeepClone(),
                    },
                }, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                throw new VirtualModelRouteException("虚拟模型路由状态写入失败：" + ex.GetType().Name, ex);
            }
        }

        return new RoutedModel(resolved, clamped, new ModelRef(route.Model.Provider, route.Model.ModelId));
    }

    /// <summary>列表里有没有这个档位（不依赖 LINQ，六档的小表线性扫）。</summary>
    private static bool Contains(IReadOnlyList<ThinkingLevel> levels, ThinkingLevel level)
    {
        for (var i = 0; i < levels.Count; i++)
        {
            if (levels[i] == level) return true;
        }

        return false;
    }

    /// <summary>读 <see cref="JsonObject"/> 里的字符串字段（缺失 / 非字符串 → false，不抛）。</summary>
    private static bool TryGetString(JsonObject obj, string name, out string value)
    {
        value = string.Empty;
        if (obj[name] is not JsonValue node) return false;
        if (!node.TryGetValue<string>(out var text) || text is null) return false;

        value = text;
        return true;
    }
}
