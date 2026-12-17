using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Host.Assembly;

/// <summary>诊断包拼装 + 脱敏三条（spec §4.9.1 / <c>23</c> 附六；照 pi <c>bug-report.ts</c>）：<c>AgentSession.BuildDiagnosticsAsync</c> 的转发目标。</summary>
/// <remarks>
/// <para><b>8 字段</b>：<c>Environment</c> / <c>ConfigSummary</c>（脱敏）/ <c>Crashes</c> / <c>ResourceDiagnostics</c>（catalog + facts）/
/// <c>PendingWriteCount</c> / <c>UnresolvedQuarantineCount</c>（<see cref="Quarantine.Count"/> 现算，不读旧 <c>Status</c>）/
/// <c>RecentContextSnapshots</c>（最近 5 条，旧→新）/ <c>LogTail</c>（本期恒空数组）。</para>
/// <para><b>任何 key / 凭据不进来</b>：本类不读取凭据；<c>ConfigSummary</c> 的值过 <see cref="RedactUrl"/>，且三条脱敏助手
/// 都是 <c>internal static</c> 可单测（T57）。</para>
/// <para><b>不持门、不要求空闲</b>：只读快照（<c>Status</c> / <c>facts</c> / catalog / crash log）；disposed → ODE 与
/// <c>ct</c> 检查在调用方 <see cref="Host.AgentSession.BuildDiagnosticsAsync"/> 与本方法入口。</para>
/// </remarks>
internal static class DiagnosticsBuilder
{
    /// <summary>敏感值替换文案（照 pi）。</summary>
    internal const string Redacted = "<redacted>";

    /// <summary>诊断包里带的最近上下文快照条数（spec §4.9.1）。</summary>
    internal const int RecentSnapshotLimit = 5;

    // camelCase → snake：apiKey → api_Key（再按边界正则大小写不敏感地匹配）。
    private static readonly Regex CamelBoundary = new Regex("([a-z0-9])([A-Z])", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // 敏感键：api_key / secret / token / password / passwd / credential / authorization / cookie（含 - 与 _ 边界）。
    private static readonly Regex SensitiveKeyPattern = new Regex(
        @"(?:^|[-_])(api[-_]?key|secret|token|password|passwd|credential|authorization|cookie)(?:$|[-_])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>拼装 8 字段诊断包（spec §4.9.1）：只读快照，不要求空闲。</summary>
    /// <param name="facts">事实底座（<c>SessionFile</c> / <c>Diagnostics</c> / 分支索引）。</param>
    /// <param name="state">运行态（<c>Status</c> 的模型 / 会话键 / 档位 / 开关）。</param>
    /// <param name="context">上下文装配件（资源目录诊断）。</param>
    /// <param name="crashLog">崩溃日志（<c>crashes.json</c>）。</param>
    /// <param name="ct">取消：只检查入口（读操作本身短）。</param>
    /// <param name="workspaceRoot">宿主给的存档根（P6 可选 <see cref="IWorkspaceRootSource"/>）；<c>null</c> / 空 = 不做主档体积提示。</param>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> 已取消。</exception>
    internal static async Task<Diagnostics> BuildAsync(
        SessionFacts facts,
        SessionState state,
        ContextAssembler context,
        CrashLog crashLog,
        CancellationToken ct,
        string? workspaceRoot = null)
    {
        if (facts is null) throw new ArgumentNullException(nameof(facts));
        if (state is null) throw new ArgumentNullException(nameof(state));
        if (context is null) throw new ArgumentNullException(nameof(context));
        if (crashLog is null) throw new ArgumentNullException(nameof(crashLog));

        ct.ThrowIfCancellationRequested();

        var status = state.Status;

        // Environment：framework / os / runtime 三段（netstandard2.1 / Unity 用 Environment.* 保底，不依赖 RuntimeInformation）。
        var environment =
            "framework=PiUnityAgent.Runtime " + (typeof(DiagnosticsBuilder).Assembly.GetName().Version?.ToString() ?? "unknown")
            + "; os=" + Environment.OSVersion.VersionString
            + "; runtime=" + Environment.Version;

        // ConfigSummary：一行 key=value; ...（只读 Status + SessionFile；任何 key / 凭据不进来，值过 RedactUrl）。
        var configSummary =
            "model=" + RedactUrl(status.ProviderName) + "/" + RedactUrl(status.ModelName)
            + "; sessionKey=" + RedactUrl(status.SessionKey)
            + "; sessionFile=" + RedactUrl(facts.SessionFile ?? "(none)")
            + "; thinking=" + status.ThinkingLevel
            + "; autoCompaction=" + status.AutoCompactionEnabled
            + "; autoRetry=" + status.AutoRetryEnabled;

        var crashes = await crashLog.ReadAsync(ct).ConfigureAwait(false);
        var catalog = await context.GetCatalogAsync(ct).ConfigureAwait(false);
        var diagnostics = new List<ResourceDiagnostic>();
        diagnostics.AddRange(catalog.Diagnostics);
        diagnostics.AddRange(facts.Diagnostics);

        // P6 spec §4.12：主档超过警示阈值 → 末尾追加一条 ResourceDiagnostic(Warning)（不阻断、不改其它诊断）。
        var warn = SessionRotation.SessionFileSizeWarning(workspaceRoot, facts);
        if (warn is not null)
            diagnostics.Add(new ResourceDiagnostic(facts.SessionFile ?? string.Empty, warn, DiagnosticSeverity.Warning));
        var resourceDiagnostics = diagnostics.ToArray();
        var counts = Quarantine.Count(facts);
        var snapshots = ContextSnapshotRecorder.ReadRecent(facts, RecentSnapshotLimit);

        return new Diagnostics(
            environment,
            configSummary,
            crashes,
            resourceDiagnostics,
            counts.PendingWrites,
            counts.UnresolvedQuarantine,
            snapshots,
            Array.Empty<string>());
    }

    /// <summary>键名是否敏感（照 pi <c>isSensitiveKey</c>）：先 camelCase 拆 snake，再按 <c>-</c> / <c>_</c> 边界匹配。</summary>
    /// <param name="key">键名（如 <c>apiKey</c> / <c>x-api-key</c> / <c>maxTokens</c>）。</param>
    /// <returns><c>true</c> = 敏感键（值应替换为 <see cref="Redacted"/>）。</returns>
    internal static bool IsSensitiveKey(string key)
    {
        if (string.IsNullOrEmpty(key)) return false;
        var normalized = CamelBoundary.Replace(key, "$1_$2");
        return SensitiveKeyPattern.IsMatch(normalized);
    }

    /// <summary>URL 脱敏（照 pi <c>redactUrl</c>）：去 <c>user:pass</c> 与敏感 query 参数值、嵌套 scheme 递归；非 URL / 无改动原样返回。</summary>
    /// <param name="value">待检查文本（URL 或普通字符串）。</param>
    /// <returns>脱敏后的文本；解析失败或没有敏感成分时返回原值。</returns>
    internal static string RedactUrl(string value)
    {
        if (string.IsNullOrEmpty(value)) return value;

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            // 整个值可能是 percent-encoded 的 URL（嵌套 scheme 的常见形态）：解一层再递归。
            var decoded = SafeUnescape(value);
            if (string.Equals(decoded, value, StringComparison.Ordinal)
                || !Uri.TryCreate(decoded, UriKind.Absolute, out _))
            {
                return value;
            }

            var inner = RedactUrl(decoded);
            return string.Equals(inner, decoded, StringComparison.Ordinal)
                ? value
                : Uri.EscapeDataString(inner);
        }

        if (uri.IsFile) return value;

        var changed = false;
        string? query = null;
        if (!string.IsNullOrEmpty(uri.Query)) query = RedactQuery(uri.Query, ref changed);
        if (!string.IsNullOrEmpty(uri.UserInfo)) changed = true;

        // 只有真的改了才重建（无敏感成分的 URL 一个字符都不动）。
        if (!changed) return value;

        var sb = new StringBuilder();
        sb.Append(uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped));   // SchemeAndServer 不含 UserInfo
        sb.Append(uri.AbsolutePath);
        if (query is not null) sb.Append(query);
        if (!string.IsNullOrEmpty(uri.Fragment)) sb.Append(uri.Fragment);
        return sb.ToString();
    }

    /// <summary>递归克隆 JSON 并脱敏（照 pi <c>redactJsonValue</c>）：敏感键的值 → <see cref="Redacted"/>，字符串值过 <see cref="RedactUrl"/>。</summary>
    /// <param name="value">待脱敏节点（不改原节点；调用方自持父节点）。</param>
    /// <returns>脱敏后的新节点；<paramref name="value"/> 为 <c>null</c> → <c>null</c>。</returns>
    internal static JsonNode? RedactJsonValue(JsonNode? value)
    {
        if (value is null) return null;

        if (value is JsonObject obj)
        {
            var clone = new JsonObject();
            foreach (var pair in obj)
            {
                clone[pair.Key] = IsSensitiveKey(pair.Key)
                    ? JsonValue.Create(Redacted)
                    : RedactJsonValue(pair.Value);
            }
            return clone;
        }

        if (value is JsonArray array)
        {
            var clone = new JsonArray();
            foreach (var item in array) clone.Add(RedactJsonValue(item));
            return clone;
        }

        if (value is JsonValue scalar && scalar.TryGetValue<string>(out var text))
        {
            var redacted = RedactUrl(text);
            return JsonValue.Create(redacted);
        }

        return value.DeepClone();
    }

    /// <summary>脱敏一段 query 字符串（保留 <c>?</c> 前缀与参数顺序）：敏感键值换 <see cref="Redacted"/>，非敏感值里的嵌套 URL 递归。</summary>
    private static string RedactQuery(string query, ref bool changed)
    {
        var prefix = query.StartsWith("?", StringComparison.Ordinal) ? "?" : string.Empty;
        var body = prefix.Length == 1 ? query.Substring(1) : query;
        if (body.Length == 0) return query;

        var parts = body.Split('&');
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (part.Length == 0) continue;

            var eq = part.IndexOf('=');
            var rawName = eq >= 0 ? part.Substring(0, eq) : part;
            var rawValue = eq >= 0 ? part.Substring(eq + 1) : string.Empty;

            if (IsSensitiveKey(rawName) || IsSensitiveKey(SafeUnescape(rawName)))
            {
                parts[i] = rawName + "=" + Redacted;
                changed = true;
                continue;
            }

            if (eq < 0 || rawValue.Length == 0) continue;

            // 嵌套 scheme：非敏感参数的原始值 / 解码值本身可能是 URL（如 redirect / proxy?url=...），递归去一层。
            var decodedValue = SafeUnescape(rawValue);
            var encoded = !string.Equals(decodedValue, rawValue, StringComparison.Ordinal);
            var candidate = encoded ? decodedValue : rawValue;
            var nested = RedactUrl(candidate);
            if (!string.Equals(nested, candidate, StringComparison.Ordinal))
            {
                parts[i] = rawName + "=" + (encoded ? Uri.EscapeDataString(nested) : nested);
                changed = true;
            }
        }

        return prefix + string.Join("&", parts);
    }

    /// <summary>解 percent-encoding；不含 <c>%</c> 或解码失败时原样返回（不抛）。</summary>
    private static string SafeUnescape(string value)
    {
        if (string.IsNullOrEmpty(value) || value.IndexOf('%') < 0) return value;
        try
        {
            return Uri.UnescapeDataString(value);
        }
        catch
        {
            return value;
        }
    }
}
