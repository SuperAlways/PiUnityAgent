using System;
using System.Collections.Generic;
using PiUnityAgent.Ai.Providers;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Host.Assembly;

/// <summary>模型面的纯函数：<see cref="Model"/> ↔ <see cref="ModelInfo"/>、档位映射与 clamp（spec §4.4–§4.6⑥ / §7.4）。</summary>
/// <remarks>
/// <para><b>无状态、无锁、无 IO</b>：<c>ModelRuntime</c> / <c>ModelController</c> / <c>AgentLoop</c> 都只是调它，
/// 不各自再写一套映射——尤其「支持哪些档位」的口径只能有一份（<see cref="ModelOperations.GetSupportedThinkingLevels"/>）。</para>
/// <para><b>档位有两个枚举</b>：<see cref="PiUnityAgent.Ai.Types.ThinkingLevel"/>（运行时 / UI，6 值，<b>没有 Off</b>）与
/// <see cref="ModelThinkingLevel"/>（<c>Ai</c> 请求层 / 目录，7 值，含 <c>Off</c>）。两者的数值不同，必须走 switch，
/// 不能强转。</para>
/// <para><b>没有 <c>Off</c> 的裁决（spec §7.4）</b>：不支持思考的模型上 <see cref="Clamp"/> 原样返回，不降级——
/// 「模型不支持思考」由 <see cref="ModelInfo.SupportsThinking"/> / <see cref="ModelInfo.ThinkingLevels"/> 空表达。</para>
/// </remarks>
internal static class ModelMapping
{
    /// <summary>全部六档（<c>Minimal → Max</c>，内部静态数组：只供本类与只读包装读）。</summary>
    private static readonly ThinkingLevel[] Levels =
    {
        ThinkingLevel.Minimal,
        ThinkingLevel.Low,
        ThinkingLevel.Medium,
        ThinkingLevel.High,
        ThinkingLevel.XHigh,
        ThinkingLevel.Max,
    };

    /// <summary><see cref="Levels"/> 的只读包装：对外只给这一份，调用方拿不到可变数组（强转 <c>ThinkingLevel[]</c> 会失败）。</summary>
    private static readonly IReadOnlyList<ThinkingLevel> LevelsView = Array.AsReadOnly(Levels);

    /// <summary>全部六档（<c>Minimal..Max</c>）；只读包装，不随调用重新分配，也无法被调用方改写。</summary>
    internal static IReadOnlyList<ThinkingLevel> AllThinkingLevels => LevelsView;

    /// <summary><see cref="Model"/> → <see cref="ModelInfo"/> 的九字段逐行映射（spec §4.4）。</summary>
    /// <remarks>
    /// <para><c>SupportsTools</c> 恒 <c>true</c>、<c>IsVirtual</c> 恒 <c>false</c>：<c>Ai.Model</c> 没有这两个标记（spec §7.15-1），
    /// 自定义模型的 <c>ModelInfo</c> 由 <c>UpsertCustomModel</c> 原样保存，不经过这里重推。</para>
    /// <para><c>Pricing</c> 取四价、<b>不取 <c>Cost.Tiers</c></b>：阶梯价是 <c>Ai</c> 的细节（spec §4.4）。</para>
    /// </remarks>
    internal static ModelInfo ToModelInfo(Model model)
    {
        var cost = model.Cost;
        return new ModelInfo(
            new ModelRef(model.Provider, model.Id),
            model.Name,
            model.ContextWindow,
            model.MaxTokens,
            model.Reasoning,
            LevelsOf(model),
            SupportsTools: true,
            IsVirtual: false,
            Pricing: new ModelPricing(cost.Input, cost.Output, cost.CacheRead, cost.CacheWrite));
    }

    /// <summary>模型支持的运行时档位（<c>Minimal..Max</c> 的子集，保持档位顺序）；不支持思考 → 空列表。</summary>
    /// <remarks>
    /// <para>直接过滤 <see cref="ModelOperations.GetSupportedThinkingLevels"/>：缺键的 <c>Minimal..High</c> 默认支持、
    /// 显式 <c>null</c> 不支持、<c>XHigh</c> / <c>Max</c> 必须显式非 <c>null</c>——规则只在那一边有一份。</para>
    /// <para><c>!model.Reasoning</c> 时那一边只给 <c>[Off]</c>，滤掉 <c>Off</c> 后就是空列表。</para>
    /// </remarks>
    internal static IReadOnlyList<ThinkingLevel> LevelsOf(Model model)
    {
        var supported = ModelOperations.GetSupportedThinkingLevels(model);
        var levels = new List<ThinkingLevel>(supported.Count);
        foreach (var level in supported)
        {
            if (level == ModelThinkingLevel.Off) continue;
            levels.Add(ToRuntimeLevel(level));
        }
        return levels;
    }

    /// <summary>运行时档位 → <c>Ai</c> 请求层档位（两枚举数值不同，逐值 switch）。</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="level"/> 不是六个合法值之一。</exception>
    internal static ModelThinkingLevel ToModelThinkingLevel(ThinkingLevel level)
        => level switch
        {
            ThinkingLevel.Minimal => ModelThinkingLevel.Minimal,
            ThinkingLevel.Low => ModelThinkingLevel.Low,
            ThinkingLevel.Medium => ModelThinkingLevel.Medium,
            ThinkingLevel.High => ModelThinkingLevel.High,
            ThinkingLevel.XHigh => ModelThinkingLevel.XHigh,
            ThinkingLevel.Max => ModelThinkingLevel.Max,
            _ => throw new ArgumentOutOfRangeException(nameof(level), level, "未知的思考档位。"),
        };

    /// <summary><c>Ai</c> 请求层档位 → 运行时档位。</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="level"/> 是 <c>Off</c>（运行时枚举没有它）或未定义值。</exception>
    internal static ThinkingLevel ToRuntimeLevel(ModelThinkingLevel level)
        => level switch
        {
            ModelThinkingLevel.Minimal => ThinkingLevel.Minimal,
            ModelThinkingLevel.Low => ThinkingLevel.Low,
            ModelThinkingLevel.Medium => ThinkingLevel.Medium,
            ModelThinkingLevel.High => ThinkingLevel.High,
            ModelThinkingLevel.XHigh => ThinkingLevel.XHigh,
            ModelThinkingLevel.Max => ThinkingLevel.Max,
            _ => throw new ArgumentOutOfRangeException(nameof(level), level, "Off 或未知档位没有对应的运行时思考档位。"),
        };

    /// <summary>档位的小写线上名（<c>minimal/low/medium/high/xhigh/max</c>，落盘与 <c>ThinkingLevelJsonConverter</c> 同源）。</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="level"/> 不是六个合法值之一。</exception>
    internal static string WireOf(ThinkingLevel level)
        => level switch
        {
            ThinkingLevel.Minimal => "minimal",
            ThinkingLevel.Low => "low",
            ThinkingLevel.Medium => "medium",
            ThinkingLevel.High => "high",
            ThinkingLevel.XHigh => "xhigh",
            ThinkingLevel.Max => "max",
            _ => throw new ArgumentOutOfRangeException(nameof(level), level, "未知的思考档位。"),
        };

    /// <summary>按协议取档位的线上名：Google 没有独立的 <c>max</c>，<see cref="ThinkingLevel.Max"/> 落到 <c>xhigh</c>（多对一）。</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="level"/> 不是六个合法值之一。</exception>
    private static string WireForApi(string api, ThinkingLevel level)
        => api == CustomProviderApis.GoogleGenerativeAi && level == ThinkingLevel.Max
            ? "xhigh"
            : WireOf(level);

    /// <summary>把请求档位降到模型支持的最近档位（spec §4.6⑥ / §7.4）。</summary>
    /// <param name="level">请求的档位。</param>
    /// <param name="model">目标模型；<c>null</c> = 还没有模型。</param>
    /// <remarks>
    /// <para><paramref name="model"/> 为 <c>null</c>、或模型不支持任何档位（<see cref="LevelsOf"/> 为空，含 <c>!Reasoning</c>）→
    /// <b>原样返回</b>（spec §7.4：运行时枚举没有 <c>Off</c>，「不降级」）。</para>
    /// <para>其余交给 <see cref="ModelOperations.ClampThinkingLevel"/>；结果若为 <c>Off</c> 仍原样返回，
    /// 保证返回值始终是运行时枚举里的合法值。</para>
    /// </remarks>
    internal static ThinkingLevel Clamp(ThinkingLevel level, Model? model)
    {
        if (model is null) return level;
        if (LevelsOf(model).Count == 0) return level;

        var clamped = ModelOperations.ClampThinkingLevel(model, ToModelThinkingLevel(level));
        return clamped == ModelThinkingLevel.Off ? level : ToRuntimeLevel(clamped);
    }

    /// <summary>把自定义模型的 <see cref="ModelInfo"/> 转成可发请求的 <see cref="Model"/>（spec §4.5）。</summary>
    /// <param name="info">自定义模型的元数据（<c>UpsertCustomModel</c> 保存下来的那份）。</param>
    /// <param name="providerId">挂靠的 provider id。</param>
    /// <param name="baseUrl">该 provider 的 BaseUrl；<c>null</c> → 空串。</param>
    /// <param name="api">该 provider 的协议（<see cref="CustomProviderApis"/> 之一），原样写入 <see cref="ProviderModel.Api"/>。</param>
    /// <remarks>
    /// <para><c>Api</c> 取 <paramref name="api"/>（唯一调用点 <c>RebuildProvider</c> 传 <c>custom.Api</c>，
    /// 与它选的 <c>Streams()</c> 一致）。</para>
    /// <para><b><see cref="Model.ThinkingLevelMap"/> 六个键全写</b>：<paramref name="info"/> 的 <c>ThinkingLevels</c> 里有 → 该档的
    /// 线上名（Google 协议下 <see cref="ThinkingLevel.Max"/> 落 <c>xhigh</c>）；没有 → <c>null</c>。<c>ModelOperations</c> 把
    /// 「有键但值为 <c>null</c>」判为不支持，而 <c>XHigh</c> / <c>Max</c> 缺键也判不支持——六键全写让两种情形同一个口径。</para>
    /// </remarks>
    internal static Model ToAiModel(ModelInfo info, string providerId, string? baseUrl, string api)
    {
        var supported = new HashSet<ThinkingLevel>(info.ThinkingLevels);
        var map = new Dictionary<ModelThinkingLevel, string?>(Levels.Length);
        foreach (var level in Levels)
        {
            map[ToModelThinkingLevel(level)] = supported.Contains(level) ? WireForApi(api, level) : null;
        }

        return new Model
        {
            Id = info.Ref.ModelId,
            Name = info.DisplayName,
            Api = api,
            Provider = providerId,
            BaseUrl = baseUrl ?? string.Empty,
            ContextWindow = info.ContextWindow,
            MaxTokens = info.MaxOutputTokens,
            Reasoning = info.SupportsThinking,
            ThinkingLevelMap = map,
        };
    }
}
