using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace PiUnityAgent.Runtime.Host.Assembly.BuiltinTools;

/// <summary>内置文件工具共用的文本截断助手（P6 spec §4.3）：<c>read</c> 的 2000 行 / 50 KB 双限、目录项大小格式化、<c>grep</c> 单行截断。</summary>
internal static class Truncate
{
    /// <summary><c>read</c> 单次最多返回的行数。</summary>
    internal const int MaxReadLines = 2000;

    /// <summary><c>read</c> 单次最多返回的 UTF-8 字节数（50 KB；按行累计，不计换行符）。</summary>
    internal const int MaxReadBytes = 50 * 1024;

    /// <summary><c>grep</c> 输出单行最多的字符数。</summary>
    internal const int MaxLineChars = 500;

    /// <summary><see cref="Head"/> 的结果：拼接文本、纳入行数、是否有行被丢。</summary>
    internal readonly record struct HeadResult(string Text, int ShownLines, bool Truncated);

    /// <summary>按 <see cref="MaxReadLines"/> 与 <see cref="MaxReadBytes"/> 双限取行前缀。</summary>
    /// <remarks>
    /// 先按 2000 行取上限，再逐行按 <see cref="Encoding.UTF8.GetByteCount(string)"/> 累计 50 KB：
    /// 含该行后仍 <c>&lt;= MaxReadBytes</c> 才纳入；超限那一行整行不纳入并停止（其后行不再看）。
    /// <see cref="HeadResult.Text"/> 是纳入行以 <c>'\n'</c> 拼接（不计换行符字节）；空列表 → 空文本 / 0 行 / 未截断。
    /// </remarks>
    internal static HeadResult Head(IReadOnlyList<string> lines)
    {
        if (lines is null || lines.Count == 0)
        {
            return new HeadResult(string.Empty, 0, false);
        }

        var lineLimit = Math.Min(lines.Count, MaxReadLines);
        var builder = new StringBuilder();
        var bytes = 0;
        var shown = 0;

        for (var i = 0; i < lineLimit; i++)
        {
            var line = lines[i] ?? string.Empty;
            var lineBytes = Encoding.UTF8.GetByteCount(line);
            if (bytes + lineBytes > MaxReadBytes)
            {
                break;
            }

            if (shown > 0)
            {
                builder.Append('\n');
            }

            builder.Append(line);
            bytes += lineBytes;
            shown++;
        }

        return new HeadResult(builder.ToString(), shown, shown < lines.Count);
    }

    /// <summary>字节数格式化为目录项展示文本：<c>&lt; 1024</c> → <c>"N B"</c>；<c>&lt; 1 MB</c> → <c>"x.x KB"</c>；否则 <c>"x.x MB"</c>（InvariantCulture，一位小数）。</summary>
    internal static string FormatSize(long bytes)
    {
        if (bytes < 1024)
        {
            return bytes.ToString(CultureInfo.InvariantCulture) + " B";
        }

        if (bytes < 1024 * 1024)
        {
            return (bytes / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " KB";
        }

        return (bytes / (1024.0 * 1024.0)).ToString("0.0", CultureInfo.InvariantCulture) + " MB";
    }

    /// <summary>超 <paramref name="maxChars"/> 字符的行截前 <paramref name="maxChars"/> 字符（不附省略号），否则原样返回。</summary>
    internal static string CutLine(string line, int maxChars = MaxLineChars)
        => line.Length > maxChars ? line.Substring(0, maxChars) : line;
}
