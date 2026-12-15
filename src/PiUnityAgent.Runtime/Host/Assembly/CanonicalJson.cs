using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace PiUnityAgent.Runtime.Host.Assembly;

// 规范化 JSON（36 §七 规则 1–7，R16 的 key；P5.8 的三个哈希复用同一套规范化）：
//  ① 对象键按 StringComparer.Ordinal 排序（不按 culture）；
//  ② 紧凑：无空白、无缩进；
//  ③ UTF-8 无 BOM（本类只产 string，编码由调用方负责）；
//  ④ 数组保序，不排序；
//  ⑤ 数字：整数原样、decimal 不变式、double/float 用 R 最短往返；NaN / Infinity / -Infinity 写成 JSON 字符串；
//  ⑥ null 与键缺失不同：缺失键不输出，显式 null 输出 null（R16 判等依赖这条）；
//  ⑦ 字符串按 JSON 最小转义，非 ASCII 原样（不额外规范化 Unicode）。
// 规则 8（SHA-256 小写 hex）不在这里做——本类只负责 Serialize。

/// <summary>规范化 JSON 字符串（<c>36 §七</c> 规则 1–7）：R16 重复调用判等的 key；纯静态、无状态、无 IO。</summary>
/// <remarks>
/// <para><b>键序与形状</b>：<see cref="JsonObject"/> 的键按 <see cref="StringComparer.Ordinal"/> 排序后紧凑输出
/// <c>{"k":v,...}</c>；<see cref="JsonArray"/> 保持原顺序 <c>[a,b]</c>；缺失键不输出，显式 <c>null</c> 键输出 <c>null</c>。</para>
/// <para><b>值</b>：<c>bool</c> → <c>true</c>/<c>false</c>；<c>int</c>/<c>long</c>/<c>decimal</c> 用
/// <see cref="CultureInfo.InvariantCulture"/> 原样；<c>double</c>/<c>float</c> 用 <c>"R"</c> 最短往返，
/// <c>NaN</c> / <c>Infinity</c> / <c>-Infinity</c> 输出 JSON 字符串（JSON 不支持这三个值）；字符串只做最小 JSON 转义
/// （<c>"</c> <c>\</c> <c>\b</c> <c>\f</c> <c>\n</c> <c>\r</c> <c>\t</c> 与其余 <c>&lt; 0x20</c> 的 <c>\uXXXX</c>），
/// 非 ASCII 原样。其它 <see cref="JsonValue"/> 回退 <see cref="JsonNode.ToJsonString()"/>；未知 <see cref="JsonNode"/>
/// 子类抛 <see cref="NotSupportedException"/>。</para>
/// </remarks>
internal static class CanonicalJson
{
    /// <summary>把 <paramref name="node"/> 规范化成紧凑 JSON 字符串（<c>36 §七</c> 规则 1–7）。</summary>
    /// <param name="node">待规范化的节点；<c>null</c> 输出 <c>"null"</c>。</param>
    /// <returns>规范化后的紧凑 JSON 字符串。</returns>
    /// <exception cref="NotSupportedException"><paramref name="node"/> 是不认识的 <see cref="JsonNode"/> 子类。</exception>
    internal static string Serialize(JsonNode? node)
    {
        var sb = new StringBuilder();
        Write(sb, node);
        return sb.ToString();
    }

    // 递归写节点：按运行时类型分派（null / 对象 / 数组 / 值 / 未知子类）。
    private static void Write(StringBuilder sb, JsonNode? node)
    {
        switch (node)
        {
            case null:
                sb.Append("null");
                return;

            case JsonObject obj:
                WriteObject(sb, obj);
                return;

            case JsonArray arr:
                sb.Append('[');
                for (var i = 0; i < arr.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    Write(sb, arr[i]);
                }
                sb.Append(']');
                return;

            case JsonValue value:
                WriteValue(sb, value);
                return;

            default:
                throw new NotSupportedException();
        }
    }

    // 对象：键按 Ordinal 排序（规则 1），紧凑输出（规则 2）；显式 null 的键照样输出（规则 6）。
    private static void WriteObject(StringBuilder sb, JsonObject obj)
    {
        var props = new List<KeyValuePair<string, JsonNode?>>(obj.Count);
        foreach (var kv in obj) props.Add(kv);
        props.Sort((a, b) => StringComparer.Ordinal.Compare(a.Key, b.Key));

        sb.Append('{');
        for (var i = 0; i < props.Count; i++)
        {
            if (i > 0) sb.Append(',');
            WriteString(sb, props[i].Key);
            sb.Append(':');
            Write(sb, props[i].Value);
        }
        sb.Append('}');
    }

    // 值：按规则 5（数字）与规则 7（字符串）输出；其它 JsonValue 回退 ToJsonString()。
    private static void WriteValue(StringBuilder sb, JsonValue value)
    {
        if (value.TryGetValue<string>(out var s))
        {
            WriteString(sb, s);
            return;
        }

        if (value.TryGetValue<bool>(out var b))
        {
            sb.Append(b ? "true" : "false");
            return;
        }

        if (value.TryGetValue<int>(out var i))
        {
            sb.Append(i.ToString(CultureInfo.InvariantCulture));
            return;
        }

        if (value.TryGetValue<long>(out var l))
        {
            sb.Append(l.ToString(CultureInfo.InvariantCulture));
            return;
        }

        if (value.TryGetValue<decimal>(out var m))
        {
            sb.Append(m.ToString(CultureInfo.InvariantCulture));
            return;
        }

        if (value.TryGetValue<double>(out var d))
        {
            WriteDouble(sb, d);
            return;
        }

        if (value.TryGetValue<float>(out var f))
        {
            WriteFloat(sb, f);
            return;
        }

        sb.Append(value.ToJsonString());
    }

    // double：最短往返；NaN / Infinity / -Infinity 不是合法 JSON 数字 → 输出 JSON 字符串（规则 5）。
    private static void WriteDouble(StringBuilder sb, double value)
    {
        if (double.IsNaN(value))
        {
            WriteString(sb, "NaN");
            return;
        }

        if (double.IsPositiveInfinity(value))
        {
            WriteString(sb, "Infinity");
            return;
        }

        if (double.IsNegativeInfinity(value))
        {
            WriteString(sb, "-Infinity");
            return;
        }

        sb.Append(value.ToString("R", CultureInfo.InvariantCulture));
    }

    // float：与 double 同规则，格式用 float 自己的 "R"。
    private static void WriteFloat(StringBuilder sb, float value)
    {
        if (float.IsNaN(value))
        {
            WriteString(sb, "NaN");
            return;
        }

        if (float.IsPositiveInfinity(value))
        {
            WriteString(sb, "Infinity");
            return;
        }

        if (float.IsNegativeInfinity(value))
        {
            WriteString(sb, "-Infinity");
            return;
        }

        sb.Append(value.ToString("R", CultureInfo.InvariantCulture));
    }

    // 字符串（规则 7）：最小 JSON 转义——`"` `\` 与五个短转义；其余 < 0x20 控制字符用 \uXXXX；非 ASCII 原样（不转 \uXXXX）。
    private static void WriteString(StringBuilder sb, string value)
    {
        sb.Append('"');
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            switch (c)
            {
                case '"':
                    sb.Append("\\\"");
                    break;
                case '\\':
                    sb.Append("\\\\");
                    break;
                case '\b':
                    sb.Append("\\b");
                    break;
                case '\f':
                    sb.Append("\\f");
                    break;
                case '\n':
                    sb.Append("\\n");
                    break;
                case '\r':
                    sb.Append("\\r");
                    break;
                case '\t':
                    sb.Append("\\t");
                    break;
                default:
                    if (c < 0x20)
                    {
                        sb.Append("\\u");
                        sb.Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(c);
                    }
                    break;
            }
        }
        sb.Append('"');
    }
}
