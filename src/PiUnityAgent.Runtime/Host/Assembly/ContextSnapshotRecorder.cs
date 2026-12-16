using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Runtime.Entries;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Host.Assembly;

/// <summary>R17 上下文溯源：三个哈希（<c>CanonicalJson</c> + SHA-256 手写 hex）/ 四字段比对 / 写 <c>custom</c> / 读最近 N 条（spec §4.7 / §7.2-12–13）。</summary>
/// <remarks>
/// <para><b>什么时候写</b>：只由 <c>AgentLoop.PrepareRequestAsync</c> 每请求调一次 <see cref="RecordIfChangedAsync"/>；
/// 与上一条已落盘的 snapshot（<see cref="_last"/>）比 <c>ContextHash</c> / <c>ToolsHash</c> / <c>ModelName</c> /
/// <c>ParamsHash</c> 四字段，任一不同才写；<c>MessageCount</c> 只记录不参与比较。</para>
/// <para><b>刷新基线</b>：构造时与 <c>NavigateTreeAsync</c> 落点后各调一次 <see cref="Reseed"/>——从当前分支最后一条
/// <c>model_context_snapshot</c> 重取；解析失败 / 没有 → 基线 <c>null</c>。</para>
/// <para><b>写失败不阻断请求</b>：R17 是排障副本，<c>AppendAsync</c> 抛了就只记一条不带正文的诊断（只写异常类型名）并保留旧基线。</para>
/// <para><b>不发 <c>EntryAppended</c></b>：写的是 <c>custom</c> entry（<c>21</c> §九），由本类直接调 <see cref="SessionFacts.AppendAsync"/>
/// 而非事件路径。</para>
/// <para><b>线程</b>：只被 loop 的持门路径（<c>PrepareRequestAsync</c> / <c>NavigateTreeAsync</c>）与装配期（ctor）碰；
/// <see cref="_last"/> 不加锁（调用点已被 <c>AgentLoop._gate</c> 串行化）。</para>
/// </remarks>
internal sealed class ContextSnapshotRecorder
{
    /// <summary>落盘用的 <c>CustomEntry.CustomType</c>（<c>36</c> §4.3，R17）。</summary>
    internal const string CustomType = "model_context_snapshot";

    private readonly SessionFacts _facts;
    private ModelContextSnapshot? _last;

    /// <summary>装配：只存底座；基线由 <see cref="Reseed"/> 取（ctor 不读，调用方决定何时取）。</summary>
    /// <param name="facts">会话事实底座（索引 + 追加 + 诊断）。</param>
    /// <exception cref="ArgumentNullException"><paramref name="facts"/> 为 <c>null</c>。</exception>
    internal ContextSnapshotRecorder(SessionFacts facts)
    {
        _facts = facts ?? throw new ArgumentNullException(nameof(facts));
    }

    /// <summary>从当前分支最后一条 <c>model_context_snapshot</c> 重取基线；没有 / 解析失败 → 基线 <c>null</c>。</summary>
    internal void Reseed()
    {
        var recent = _facts.GetCustomEntries(CustomType, 1);
        _last = recent.Count == 0 ? null : TryParse(recent[recent.Count - 1].Data);
    }

    /// <summary>比对四字段：任一不同（或基线为空）才写一条 <c>custom</c> snapshot；全同跳过。</summary>
    /// <param name="messages">当次请求实际发出的消息（<c>finalContext.Messages</c>，含 R16 劝告注入）。</param>
    /// <param name="tools">当次请求的工具快照（<c>finalContext.Tools</c>，可为 <c>null</c>）。</param>
    /// <param name="modelName">物理模型 id（<c>req.Model.Id</c>）。</param>
    /// <param name="parameters">当前生效生成参数（<c>ModelController.CurrentParams</c>）。</param>
    /// <remarks>
    /// <para><b>写失败不抛</b>：<c>AppendAsync</c> 抛任何异常都只记诊断「R17 上下文快照写入失败：异常类型名」，
    /// 不更新基线（下一次同四字段还会再试）。</para>
    /// <para><b>写走 <see cref="CancellationToken.None"/></b>：开始写就不该被调用方 token 取消（写 entry 的既有口径）。</para>
    /// </remarks>
    internal async Task RecordIfChangedAsync(
        IReadOnlyList<Message> messages,
        IReadOnlyList<AgentTool>? tools,
        string modelName,
        GenerationParams parameters)
    {
        var snapshot = SnapshotOf(messages, tools, modelName, parameters);
        var last = _last;
        if (last is not null
            && string.Equals(last.ContextHash, snapshot.ContextHash, StringComparison.Ordinal)
            && string.Equals(last.ToolsHash, snapshot.ToolsHash, StringComparison.Ordinal)
            && string.Equals(last.ModelName, snapshot.ModelName, StringComparison.Ordinal)
            && string.Equals(last.ParamsHash, snapshot.ParamsHash, StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            await _facts.AppendAsync(
                new CustomEntry { CustomType = CustomType, Data = DataOf(snapshot) },
                CancellationToken.None).ConfigureAwait(false);
            _last = snapshot;
        }
        catch (Exception ex)
        {
            _facts.ReportDiagnostic("R17 上下文快照写入失败：" + ex.GetType().Name);
        }
    }

    /// <summary>纯函数：按 <c>finalContext</c> 算三个哈希与五字段快照（不碰索引 / 不写盘）。</summary>
    /// <param name="messages">当次请求的消息（只取其中的 <see cref="SystemMessage"/> 文本算 <c>ContextHash</c>）。</param>
    /// <param name="tools">当次请求的工具快照；<c>null</c> 与空集合同口径（空数组哈希）。</param>
    /// <param name="modelName">物理模型 id。</param>
    /// <param name="parameters">当前生效生成参数。</param>
    /// <returns>五字段快照；<c>MessageCount</c> = <paramref name="messages"/>.Count。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="messages"/> / <paramref name="modelName"/> / <paramref name="parameters"/> 为 <c>null</c>。</exception>
    internal static ModelContextSnapshot SnapshotOf(
        IReadOnlyList<Message> messages,
        IReadOnlyList<AgentTool>? tools,
        string modelName,
        GenerationParams parameters)
    {
        if (messages is null) throw new ArgumentNullException(nameof(messages));
        if (modelName is null) throw new ArgumentNullException(nameof(modelName));
        if (parameters is null) throw new ArgumentNullException(nameof(parameters));

        // ContextHash：每条 SystemMessage 的文本（TextContent 拼接；非文本块忽略），按消息顺序成 JSON 数组。
        var systemTexts = new JsonArray();
        for (var i = 0; i < messages.Count; i++)
        {
            if (messages[i] is SystemMessage system)
                systemTexts.Add((JsonNode?)JsonValue.Create(TextOf(system.Content)));
        }

        // ToolsHash：每条 { name, description, parameters }；parameters 是 schema 节点（null 也显式写 null）。
        var toolItems = new JsonArray();
        if (tools is not null)
        {
            for (var i = 0; i < tools.Count; i++)
            {
                var tool = tools[i];
                toolItems.Add(new JsonObject
                {
                    ["name"] = tool.Name,
                    ["description"] = tool.Description,
                    ["parameters"] = tool.Parameters is null ? null : tool.Parameters.DeepClone(),
                });
            }
        }

        // ParamsHash：四个键恒显式出现（未设 = 显式 null）；stop 是字符串数组。
        var parametersNode = new JsonObject
        {
            ["maxOutputTokens"] = parameters.MaxOutputTokens is int max ? JsonValue.Create(max) : null,
            ["temperature"] = parameters.Temperature is float temperature ? JsonValue.Create(temperature) : null,
            ["topP"] = parameters.TopP is float topP ? JsonValue.Create(topP) : null,
            ["stop"] = parameters.Stop is null
                ? null
                : new JsonArray(parameters.Stop.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()),
        };

        return new ModelContextSnapshot
        {
            ContextHash = Hash(systemTexts),
            MessageCount = messages.Count,
            ToolsHash = Hash(toolItems),
            ModelName = modelName,
            ParamsHash = Hash(parametersNode),
        };
    }

    /// <summary>规范化 JSON（<see cref="CanonicalJson.Serialize"/>）的 UTF-8 字节做 SHA-256，输出 64 位小写 hex。</summary>
    /// <param name="node">待哈希节点；<c>null</c> 按 <c>"null"</c> 哈希。</param>
    /// <returns>64 位小写十六进制串（netstandard2.1 无 <c>Convert.ToHexString</c>，手工 <c>"x2"</c> 拼接）。</returns>
    internal static string Hash(JsonNode? node)
    {
        var bytes = Encoding.UTF8.GetBytes(CanonicalJson.Serialize(node));
        byte[] digest;
        using (var sha = SHA256.Create())
        {
            digest = sha.ComputeHash(bytes);
        }

        var sb = new StringBuilder(digest.Length * 2);
        for (var i = 0; i < digest.Length; i++)
            sb.Append(digest[i].ToString("x2", CultureInfo.InvariantCulture));
        return sb.ToString();
    }

    /// <summary>当前分支最近 <paramref name="max"/> 条 snapshot（旧→新；坏数据跳过不抛）。</summary>
    /// <param name="facts">事实底座（读的是当前分支）。</param>
    /// <param name="max">最多几条；<c>&lt;= 0</c> → 空。</param>
    /// <returns>解析出的五字段快照；顺序与 <see cref="SessionFacts.GetCustomEntries"/> 相同（旧→新）。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="facts"/> 为 <c>null</c>。</exception>
    /// <remarks>
    /// <para><b>取的是最近 <paramref name="max"/> 条原始 custom entry</b>（<c>GetCustomEntries(CustomType, max)</c>）：
    /// 若窗口里混着坏数据，解析后条数会少于 <paramref name="max"/>——窗口不向后补（与 spec §4.7 的读口径一致）。</para>
    /// <para><b>只映射五字段</b>：没有上下文原文，也不回读文件。</para>
    /// </remarks>
    internal static IReadOnlyList<ModelContextSnapshot> ReadRecent(SessionFacts facts, int max)
    {
        if (facts is null) throw new ArgumentNullException(nameof(facts));
        if (max <= 0) return Array.Empty<ModelContextSnapshot>();

        var entries = facts.GetCustomEntries(CustomType, max);
        if (entries.Count == 0) return Array.Empty<ModelContextSnapshot>();

        var result = new List<ModelContextSnapshot>(entries.Count);
        for (var i = 0; i < entries.Count; i++)
        {
            if (TryParse(entries[i].Data) is { } snapshot) result.Add(snapshot);
        }

        return result;
    }

    // 文本块拼接（与 ToolAdapter.TextOf 同口径）：只取 TextContent，非文本块忽略。
    private static string TextOf(MessageContent? content)
        => content is null ? string.Empty : ToolAdapter.TextOf(content.ToBlocks());

    // 写盘的 Data 形状：五键 camelCase（读回时由 TryParse 一一对照）。
    private static JsonObject DataOf(ModelContextSnapshot snapshot) => new JsonObject
    {
        ["contextHash"] = snapshot.ContextHash,
        ["messageCount"] = snapshot.MessageCount,
        ["toolsHash"] = snapshot.ToolsHash,
        ["modelName"] = snapshot.ModelName,
        ["paramsHash"] = snapshot.ParamsHash,
    };

    // 解析一条 custom entry 的 Data：缺键 / 类型不对 / 非对象 → null（调用方跳过）。
    private static ModelContextSnapshot? TryParse(JsonNode? data)
    {
        if (data is not JsonObject obj) return null;

        if (!TryString(obj, "contextHash", out var contextHash)) return null;
        if (!TryString(obj, "toolsHash", out var toolsHash)) return null;
        if (!TryString(obj, "modelName", out var modelName)) return null;
        if (!TryString(obj, "paramsHash", out var paramsHash)) return null;
        if (obj["messageCount"] is not JsonValue countValue || !countValue.TryGetValue<int>(out var messageCount))
            return null;

        return new ModelContextSnapshot
        {
            ContextHash = contextHash,
            MessageCount = messageCount,
            ToolsHash = toolsHash,
            ModelName = modelName,
            ParamsHash = paramsHash,
        };
    }

    private static bool TryString(JsonObject obj, string key, out string value)
    {
        if (obj[key] is JsonValue node && node.TryGetValue<string>(out var s))
        {
            value = s;
            return true;
        }

        value = string.Empty;
        return false;
    }
}
