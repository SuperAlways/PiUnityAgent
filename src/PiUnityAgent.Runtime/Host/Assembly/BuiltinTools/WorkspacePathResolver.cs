using System;
using System.Collections.Generic;
using System.IO;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Host.Assembly.BuiltinTools;

/// <summary>虚拟根解析结果：段名（<c>skills</c> / <c>lore</c> / <c>work</c>，或空 = 根）+ 段内相对路径（<c>/</c> 分隔）。</summary>
/// <remarks>
/// <para><see cref="Segment"/> ∈ { <c>""</c>, <c>"skills"</c>, <c>"lore"</c>, <c>"work"</c> }；空串只表示根（空串 / <c>"/"</c> / <c>null</c>）。
/// 段根（如 <c>/skills</c>）是 <see cref="Relative"/> 为空串且 <see cref="Segment"/> 非空。</para>
/// <para>由 <see cref="WorkspacePathResolver.TryResolve"/> 产出的都是规整形态（<c>/</c> 分隔、无空段、无 <c>.</c> / <c>..</c>）；
/// 手工构造的越界值（如 <c>new VirtualWorkspacePath("work", "../x")</c>）由
/// <see cref="WorkspacePathResolver.TryGetPhysical"/> 再挡一层。</para>
/// <para>属性对 <c>default(VirtualWorkspacePath)</c>（字段为 <c>null</c>）宽容：<c>TryResolve(null)</c> 用 <c>out default</c> 返回根时
/// <see cref="IsRoot"/> 仍为 <c>true</c>、<see cref="Display"/> 仍为 <c>"/"</c>。</para>
/// </remarks>
internal readonly record struct VirtualWorkspacePath(string Segment, string Relative)
{
    /// <summary>是否三段之根（<c>""</c> / <c>"/"</c> / <c>null</c>）。</summary>
    internal bool IsRoot => string.IsNullOrEmpty(Segment);

    /// <summary>是否段根（<c>/skills</c> / <c>/lore</c> / <c>/work</c>，段内相对路径为空）。</summary>
    internal bool IsSegmentRoot => !string.IsNullOrEmpty(Segment) && string.IsNullOrEmpty(Relative);

    /// <summary>展示用虚拟路径：根 <c>"/"</c>，段根 <c>"/skills"</c>，其余 <c>"/work/a.md"</c>。</summary>
    internal string Display
        => string.IsNullOrEmpty(Segment)
            ? "/"
            : string.IsNullOrEmpty(Relative) ? "/" + Segment : "/" + Segment + "/" + Relative;
}

/// <summary>三段虚拟根解析器（P6 spec §4.1）：把 <c>/skills</c> / <c>/lore</c> / <c>/work</c> 虚拟路径规整并映射到物理根，拒绝越界写法。</summary>
/// <remarks>
/// <para><b>三段</b>：<c>/skills</c> / <c>/lore</c> ← <c>options.Resources.Roots</c> 中同名 <c>Prefix</c> 的根（按声明序，多根合并）；
/// <c>/work</c> ← <c>&lt;workspaceRoot&gt;/World_&lt;worldId&gt;/work</c>（唯一可写段）。其它前缀（如 <c>personas</c>）只属资源目录
/// （<c>ResourceScanner</c>），<b>不进虚拟根</b>。</para>
/// <para><b>拒绝</b>：任一 <c>..</c> 段、盘符 / 含 <c>:</c>、UNC（<c>\\</c> 或 <c>//</c> 开头）、规整后首段不是三段之一——
/// 统一可读错误 <see cref="OutOfRootMessage"/>。判定是纯字符串规则 + <see cref="Path.GetFullPath(string)"/> 前缀校验；
/// <b>不解析符号链接</b>（文档未要求，已知限制记在此）。</para>
/// <para><b>无缓存</b>：构造后只读，线程安全；不建目录、不碰磁盘（<c>World_&lt;id&gt;/work</c> 在首次 <c>write</c> 时按需创建）。</para>
/// </remarks>
internal sealed class WorkspacePathResolver
{
    internal const string OutOfRootMessage = "path must be under /skills, /lore or /work";
    internal const string Skills = "skills";
    internal const string Lore = "lore";
    internal const string Work = "work";

    private readonly string[] _skills;
    private readonly string[] _lore;
    private readonly string[] _work;

    internal WorkspacePathResolver(string workspaceRoot, string worldId, IReadOnlyList<ResourceRoot>? roots)
    {
        var workspace = Path.GetFullPath(workspaceRoot);

        var skills = new List<string>();
        var lore = new List<string>();
        if (roots is not null)
        {
            foreach (var root in roots)
            {
                if (string.IsNullOrEmpty(root.Directory))
                {
                    continue;
                }

                if (string.Equals(root.Prefix, Skills, StringComparison.Ordinal))
                {
                    skills.Add(Path.GetFullPath(root.Directory));
                }
                else if (string.Equals(root.Prefix, Lore, StringComparison.Ordinal))
                {
                    lore.Add(Path.GetFullPath(root.Directory));
                }
                // 其它前缀（personas 等）只属资源目录，不进虚拟根。
            }
        }

        _skills = skills.ToArray();
        _lore = lore.ToArray();
        _work = new[] { Path.GetFullPath(Path.Combine(workspace, "World_" + worldId, "work")) };

        // 顺序即契约：skills 各根 → lore 各根 → work（1 个，末位）。
        var mounts = new List<(string Prefix, string Directory)>(_skills.Length + _lore.Length + 1);
        foreach (var directory in _skills)
        {
            mounts.Add((Skills, directory));
        }

        foreach (var directory in _lore)
        {
            mounts.Add((Lore, directory));
        }

        mounts.Add((Work, _work[0]));
        Mounts = mounts;
    }

    /// <summary>所有挂载：skills 各根 → lore 各根 → work（末位）；<c>Directory</c> 为全路径。</summary>
    internal IReadOnlyList<(string Prefix, string Directory)> Mounts { get; }

    /// <summary>某段前缀对应的物理根（按序）；<c>skills</c> / <c>lore</c> 可多条，<c>work</c> 单元素，其它前缀空数组。</summary>
    internal IReadOnlyList<string> RootsFor(string prefix)
    {
        if (string.Equals(prefix, Skills, StringComparison.Ordinal))
        {
            return _skills;
        }

        if (string.Equals(prefix, Lore, StringComparison.Ordinal))
        {
            return _lore;
        }

        if (string.Equals(prefix, Work, StringComparison.Ordinal))
        {
            return _work;
        }

        return Array.Empty<string>();
    }

    /// <summary>规整并校验虚拟路径（<c>\</c> → <c>/</c>、省略前导 <c>/</c> 允许、连续 <c>/</c> 折叠、空串 / <c>/</c> / <c>null</c> = 根）。</summary>
    /// <remarks>拒绝 <c>..</c> 段、盘符 / <c>:</c>、UNC 前缀、首段不在三段内；失败时 <paramref name="resolved"/> 为 <c>default</c>（根形态）。</remarks>
    internal bool TryResolve(string? path, out VirtualWorkspacePath resolved)
    {
        if (path is null)
        {
            resolved = default;
            return true;
        }

        var normalized = path.Replace('\\', '/');

        // UNC（\\server\share、//server/share）一律拒绝（Replace 后两者同形）。
        if (normalized.StartsWith("//", StringComparison.Ordinal))
        {
            resolved = default;
            return false;
        }

        // 盘符（C:\x、C:/x）与任何带 : 的写法（含 artifact:// 等协议——协议分支由工具层先判，不归虚拟根）。
        if (normalized.IndexOf(':') >= 0)
        {
            resolved = default;
            return false;
        }

        var segments = new List<string>();
        foreach (var part in normalized.Split('/'))
        {
            if (part.Length == 0 || part == ".")
            {
                continue;
            }

            if (part == "..")
            {
                resolved = default;
                return false;
            }

            segments.Add(part);
        }

        if (segments.Count == 0)
        {
            // 空串 / 单个 "/" / 纯 "." —— 三段之根。
            resolved = new VirtualWorkspacePath(string.Empty, string.Empty);
            return true;
        }

        var first = segments[0];
        if (first != Skills && first != Lore && first != Work)
        {
            resolved = default;
            return false;
        }

        var relative = segments.Count == 1 ? string.Empty : string.Join("/", segments.GetRange(1, segments.Count - 1));
        resolved = new VirtualWorkspacePath(first, relative);
        return true;
    }

    /// <summary>把规整后的虚拟路径拼到某个物理根下，并复核仍在根之内（越界 / 根 → <c>null</c>）。</summary>
    /// <remarks>
    /// <c>root</c> 传全路径（通常来自 <see cref="RootsFor"/> 或 <see cref="Mounts"/>）。校验用
    /// <c>root + separator</c> 前缀（Windows <see cref="StringComparison.OrdinalIgnoreCase"/>，其它平台 <see cref="StringComparison.Ordinal"/>）；
    /// 不解析符号链接。
    /// </remarks>
    internal string? TryGetPhysical(VirtualWorkspacePath resolved, string root)
    {
        if (resolved.IsRoot)
        {
            return null;
        }

        var separator = Path.DirectorySeparatorChar;
        var relative = string.IsNullOrEmpty(resolved.Relative)
            ? string.Empty
            : resolved.Relative.Replace('/', separator);

        string full;
        try
        {
            full = Path.GetFullPath(Path.Combine(root, relative));
        }
        catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
        {
            // 非法字符 / 过长等拼不出合法绝对路径 → 等同越界。
            return null;
        }

        var rootWithSeparator = root.EndsWith(separator.ToString(), StringComparison.Ordinal)
            ? root
            : root + separator;
        var comparison = separator == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        return (full.StartsWith(rootWithSeparator, comparison) || string.Equals(full, root, comparison))
            ? full
            : null;
    }
}
