using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace PiUnityAgent.Runtime.Host.Assembly.BuiltinTools;

/// <summary>内置文件工具的 glob 匹配（Pi 语义，P6 spec §4.3）：用于 <c>glob</c> 的 pattern 与 <c>grep</c> 的 glob。</summary>
/// <remarks>
/// <para><paramref name="path"/> 为 <c>'/'</c> 分隔的相对路径；glob 不含 <c>'/'</c> 时只取 path 最后一段匹配（如 <c>*.md</c> 匹配 <c>a/b.md</c>）。</para>
/// <para>通配：<c>**/</c> → <c>(?:.*/)?</c>（零层或多层目录）；<c>**</c> → <c>.*</c>；<c>*</c> → <c>[^/]*</c>；<c>?</c> → <c>[^/]</c>；
/// <c>{a,b}</c> → <c>(?:a|b)</c>（逗号选项，可嵌套）；其余字符按字面转义。整串锚定，<see cref="RegexOptions.CultureInvariant"/>。</para>
/// </remarks>
internal static class GlobMatcher
{
    /// <summary>判断 <paramref name="path"/>（<c>'/'</c> 分隔相对路径）是否匹配 <paramref name="glob"/>。</summary>
    internal static bool IsMatch(string glob, string path)
    {
        if (glob is null || path is null)
        {
            return false;
        }

        var target = glob.IndexOf('/') >= 0 ? path : LastSegment(path);
        var pattern = "^" + Translate(glob) + "$";
        return Regex.IsMatch(target, pattern, RegexOptions.CultureInvariant);
    }

    private static string LastSegment(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? path : path.Substring(slash + 1);
    }

    /// <summary>把 glob 翻成等价正则片段（不含首尾锚点）。</summary>
    private static string Translate(string glob)
    {
        var builder = new StringBuilder(glob.Length * 2);
        var i = 0;
        while (i < glob.Length)
        {
            var c = glob[i];
            switch (c)
            {
                case '*':
                    if (i + 1 < glob.Length && glob[i + 1] == '*')
                    {
                        var end = i;
                        while (end < glob.Length && glob[end] == '*')
                        {
                            end++;
                        }

                        if (end < glob.Length && glob[end] == '/')
                        {
                            // **/ 含零层：x 与 a/b/x 都匹配 **/x。
                            builder.Append("(?:.*/)?");
                            i = end + 1;
                        }
                        else
                        {
                            builder.Append(".*");
                            i = end;
                        }
                    }
                    else
                    {
                        builder.Append("[^/]*");
                        i++;
                    }

                    break;

                case '?':
                    builder.Append("[^/]");
                    i++;
                    break;

                case '{':
                    var close = FindClosingBrace(glob, i);
                    if (close < 0)
                    {
                        builder.Append(Regex.Escape("{"));
                        i++;
                    }
                    else
                    {
                        var alternatives = SplitAlternatives(glob.Substring(i + 1, close - i - 1));
                        builder.Append("(?:");
                        for (var a = 0; a < alternatives.Count; a++)
                        {
                            if (a > 0)
                            {
                                builder.Append('|');
                            }

                            builder.Append(Translate(alternatives[a]));
                        }

                        builder.Append(')');
                        i = close + 1;
                    }

                    break;

                default:
                    builder.Append(Regex.Escape(c.ToString()));
                    i++;
                    break;
            }
        }

        return builder.ToString();
    }

    /// <summary>找与 <paramref name="open"/> 处 <c>'{'</c> 配对的 <c>'}'</c>（计嵌套深度）；无配对 → -1。</summary>
    private static int FindClosingBrace(string glob, int open)
    {
        var depth = 0;
        for (var i = open; i < glob.Length; i++)
        {
            if (glob[i] == '{')
            {
                depth++;
            }
            else if (glob[i] == '}')
            {
                depth--;
                if (depth == 0)
                {
                    return i;
                }
            }
        }

        return -1;
    }

    /// <summary>按顶层逗号切分花括号内容（嵌套花括号内的逗号不切）。</summary>
    private static List<string> SplitAlternatives(string body)
    {
        var parts = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i < body.Length; i++)
        {
            var c = body[i];
            if (c == '{')
            {
                depth++;
            }
            else if (c == '}' && depth > 0)
            {
                depth--;
            }
            else if (c == ',' && depth == 0)
            {
                parts.Add(body.Substring(start, i - start));
                start = i + 1;
            }
        }

        parts.Add(body.Substring(start));
        return parts;
    }
}
