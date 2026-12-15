using System;
using System.Collections.Generic;
using System.IO;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Host.Assembly;

/// <summary>一次资源扫描的结果：七列表目录 + lore 正文（与 <see cref="ResourceCatalog.WorldBooks"/> 同序、<c>spec §4.3</c>）。</summary>
/// <param name="Catalog">扫出来的资源目录（<c>Prompts</c> / <c>Commands</c> / <c>Extensions</c> 恒空）。</param>
/// <param name="LoreBlocks"><c>lore</c> 根下每个 <c>.md</c> 的正文，顺序与 <see cref="ResourceCatalog.WorldBooks"/> 一一对应。</param>
internal sealed record ResourceScanResult(ResourceCatalog Catalog, IReadOnlyList<string> LoreBlocks);

/// <summary>资源扫描器（<c>spec §4.3</c>）：把 <see cref="IResourceSource.Roots"/> 的物理目录扫成 <see cref="ResourceCatalog"/> + lore 正文。</summary>
/// <remarks>
/// <para><b>同步 IO、不缓存</b>：直接经 <see cref="System.IO"/> 读 <see cref="ResourceRoot.Directory"/>；缓存（同一份
/// <see cref="ResourceCatalog"/> 引用）归 <c>ContextAssembler</c>，本类每次调用都重新读盘。</para>
/// <para><b>按 <see cref="ResourceRoot.Prefix"/> 分派</b>：<c>skills</c> / <c>lore</c> / <c>personas</c> 三类；其它前缀产一条
/// <see cref="DiagnosticSeverity.Info"/> 诊断并忽略（不看目录是否存在）。已认前缀的目录不存在 → 一条 <see cref="DiagnosticSeverity.Warning"/>
/// 诊断并跳过该根。</para>
/// <para><b>确定性</b>：三类列表按 <see cref="ResourceItem.SourcePath"/> 用 <see cref="StringComparer.Ordinal"/> 排序，
/// 诊断按 <c>(SourcePath, Message)</c> Ordinal 排序——同一份输入恒得同一形状（前缀缓存不抖）。</para>
/// <para><b>诊断不含正文</b>：消息只描述"哪一步坏了"（缺 frontmatter、无收尾 <c>---</c>、行缺 <c>:</c>、读失败原因），
/// 绝不回显文件内容。lore 正文进 <see cref="ResourceScanResult.LoreBlocks"/>，personas 正文不读，二者都不进
/// <see cref="ResourceItem"/>；skills 文件读进来只为切 frontmatter，正文随后丢弃。</para>
/// </remarks>
internal static class ResourceScanner
{
    private const string SkillsPrefix = "skills";
    private const string LorePrefix = "lore";
    private const string PersonasPrefix = "personas";

    private const string SkillFileName = "SKILL.md";
    private const string MarkdownPattern = "*.md";

    private const string MissingDirectoryMessage = "资源目录不存在";
    private const string UnknownPrefixMessage = "未知资源前缀（P5.6 只认 skills / lore / personas）";

    /// <summary>扫描一个资源来源；<paramref name="resources"/> 为 <c>null</c> → 七列表全空、无诊断、<c>LoreBlocks</c> 空。</summary>
    internal static ResourceScanResult Scan(IResourceSource? resources)
    {
        if (resources is null) return EmptyResult();

        var roots = resources.Roots;
        if (roots is null) return EmptyResult();

        var skills = new List<ResourceItem>();
        var personas = new List<ResourceItem>();
        var loreFiles = new List<(ResourceItem Item, string Body)>();
        var diagnostics = new List<ResourceDiagnostic>();

        for (var i = 0; i < roots.Count; i++)
        {
            var root = roots[i];
            if (string.Equals(root.Prefix, SkillsPrefix, StringComparison.OrdinalIgnoreCase))
            {
                if (!DirectoryExists(root.Directory, diagnostics)) continue;
                ScanSkillsRoot(root.Directory, skills, diagnostics);
            }
            else if (string.Equals(root.Prefix, LorePrefix, StringComparison.OrdinalIgnoreCase))
            {
                if (!DirectoryExists(root.Directory, diagnostics)) continue;
                ScanLoreRoot(root.Directory, loreFiles, diagnostics);
            }
            else if (string.Equals(root.Prefix, PersonasPrefix, StringComparison.OrdinalIgnoreCase))
            {
                if (!DirectoryExists(root.Directory, diagnostics)) continue;
                ScanPersonasRoot(root.Directory, personas, diagnostics);
            }
            else
            {
                diagnostics.Add(new ResourceDiagnostic(root.Prefix, UnknownPrefixMessage, DiagnosticSeverity.Info));
            }
        }

        skills.Sort(CompareSourcePath);
        personas.Sort(CompareSourcePath);
        loreFiles.Sort((left, right) => string.CompareOrdinal(left.Item.SourcePath, right.Item.SourcePath));

        var worldBooks = new ResourceItem[loreFiles.Count];
        var loreBlocks = new string[loreFiles.Count];
        for (var i = 0; i < loreFiles.Count; i++)
        {
            worldBooks[i] = loreFiles[i].Item;
            loreBlocks[i] = loreFiles[i].Body;
        }

        diagnostics.Sort(CompareDiagnostics);

        var catalog = new ResourceCatalog(
            skills,
            personas,
            worldBooks,
            Array.Empty<ResourceItem>(),
            Array.Empty<CommandInfo>(),
            Array.Empty<ExtensionInfo>(),
            diagnostics);
        return new ResourceScanResult(catalog, loreBlocks);
    }

    /// <summary>目录不存在 → 记一条 <see cref="DiagnosticSeverity.Warning"/>；存在返回 <c>true</c>。</summary>
    private static bool DirectoryExists(string directory, List<ResourceDiagnostic> diagnostics)
    {
        if (Directory.Exists(directory)) return true;
        diagnostics.Add(new ResourceDiagnostic(directory, MissingDirectoryMessage, DiagnosticSeverity.Warning));
        return false;
    }

    /// <summary>扫一个 <c>skills</c> 根：递归找 <c>SKILL.md</c>，逐个解析 frontmatter 收进 <paramref name="items"/>。</summary>
    private static void ScanSkillsRoot(string directory, List<ResourceItem> items, List<ResourceDiagnostic> diagnostics)
    {
        var files = EnumerateSkillFiles(directory, diagnostics);
        if (files is null) return;

        foreach (var file in files)
        {
            var virtualPath = SkillsPrefix + "/" + file.RelativePath;

            if (!TryReadText(file.FullPath, virtualPath, "读取 SKILL.md 失败", diagnostics, out var text)) continue;

            var frontmatter = ParseFrontmatter(text, virtualPath, diagnostics);

            var parent = Path.GetDirectoryName(file.FullPath);
            var directoryName = parent is null ? string.Empty : Path.GetFileName(parent);
            var name = string.IsNullOrEmpty(frontmatter.Name) ? directoryName : frontmatter.Name;

            items.Add(new ResourceItem(name, frontmatter.Description, virtualPath, frontmatter.ModelVisible));
        }
    }

    /// <summary>递归枚举 <c>SKILL.md</c> 并按相对路径（<c>/</c> 归一）Ordinal 排序；枚举失败 → 一条 Warning 并返回 <c>null</c>。</summary>
    private static List<(string RelativePath, string FullPath)>? EnumerateSkillFiles(string directory, List<ResourceDiagnostic> diagnostics)
    {
        try
        {
            var files = new List<(string RelativePath, string FullPath)>();
            foreach (var fullPath in Directory.EnumerateFiles(directory, SkillFileName, SearchOption.AllDirectories))
            {
                files.Add((ToRelativePath(directory, fullPath), fullPath));
            }

            files.Sort((left, right) => string.CompareOrdinal(left.RelativePath, right.RelativePath));
            return files;
        }
        catch (Exception ex) when (IsIoFailure(ex))
        {
            diagnostics.Add(new ResourceDiagnostic(directory, "无法枚举技能目录：" + ex.Message, DiagnosticSeverity.Warning));
            return null;
        }
    }

    /// <summary>扫一个 <c>lore</c> 根：顶层 <c>*.md</c> → <see cref="ResourceItem"/> + 正文成对收进 <paramref name="loreFiles"/>。</summary>
    private static void ScanLoreRoot(string directory, List<(ResourceItem Item, string Body)> loreFiles, List<ResourceDiagnostic> diagnostics)
    {
        var fileNames = EnumerateMarkdownFileNames(directory, diagnostics);
        if (fileNames is null) return;

        foreach (var fileName in fileNames)
        {
            var virtualPath = LorePrefix + "/" + fileName;

            if (!TryReadText(Path.Combine(directory, fileName), virtualPath, "读取世界书文件失败", diagnostics, out var body)) continue;

            loreFiles.Add((new ResourceItem(Path.GetFileNameWithoutExtension(fileName), null, virtualPath, true), body));
        }
    }

    /// <summary>扫一个 <c>personas</c> 根：只列目录项，不读正文。</summary>
    private static void ScanPersonasRoot(string directory, List<ResourceItem> personas, List<ResourceDiagnostic> diagnostics)
    {
        var fileNames = EnumerateMarkdownFileNames(directory, diagnostics);
        if (fileNames is null) return;

        foreach (var fileName in fileNames)
        {
            var virtualPath = PersonasPrefix + "/" + fileName;
            personas.Add(new ResourceItem(Path.GetFileNameWithoutExtension(fileName), null, virtualPath, true));
        }
    }

    /// <summary>顶层枚举 <c>*.md</c> 的文件名（不含目录）并按 Ordinal 排序；枚举失败 → 一条 Warning 并返回 <c>null</c>。</summary>
    private static List<string>? EnumerateMarkdownFileNames(string directory, List<ResourceDiagnostic> diagnostics)
    {
        try
        {
            var fileNames = new List<string>();
            foreach (var fullPath in Directory.EnumerateFiles(directory, MarkdownPattern, SearchOption.TopDirectoryOnly))
            {
                fileNames.Add(Path.GetFileName(fullPath));
            }

            fileNames.Sort(StringComparer.Ordinal);
            return fileNames;
        }
        catch (Exception ex) when (IsIoFailure(ex))
        {
            diagnostics.Add(new ResourceDiagnostic(directory, "无法枚举资源目录：" + ex.Message, DiagnosticSeverity.Warning));
            return null;
        }
    }

    /// <summary>读一个资源文件为整段文本；IO / 权限失败 → 记一条 <paramref name="failureLabel"/> 的 Warning 并返回 <c>false</c>。</summary>
    /// <remarks>诊断里只放失败原因（异常消息），不放文件内容——排障看路径与异常类型就够了。</remarks>
    private static bool TryReadText(
        string fullPath,
        string sourcePath,
        string failureLabel,
        List<ResourceDiagnostic> diagnostics,
        out string text)
    {
        try
        {
            text = File.ReadAllText(fullPath);
            return true;
        }
        catch (Exception ex) when (IsIoFailure(ex))
        {
            diagnostics.Add(new ResourceDiagnostic(sourcePath, failureLabel + "：" + ex.Message, DiagnosticSeverity.Warning));
            text = string.Empty;
            return false;
        }
    }

    /// <summary>读盘失败的两种预期异常：<see cref="IOException"/>（文件消失 / 被占用等）与 <see cref="UnauthorizedAccessException"/>。</summary>
    private static bool IsIoFailure(Exception ex) => ex is IOException || ex is UnauthorizedAccessException;

    /// <summary>解析 <c>SKILL.md</c> 的 YAML frontmatter（首行 <c>---</c> 到下一行 <c>---</c> 之间的简单 <c>key: value</c> 行）。</summary>
    /// <remarks>
    /// <para><b>宽容 + 诊断</b>：缺 frontmatter、无收尾 <c>---</c>、中间行缺 <c>:</c> 都只记一条
    /// <see cref="DiagnosticSeverity.Warning"/>（<paramref name="sourcePath"/> = 虚拟路径），已解析出的字段照常生效、
    /// 缺的字段由调用方按缺省值兜底——文件不静默丢。</para>
    /// <para><b>无收尾 <c>---</c> 时一行都不解析</b>：未闭合就按 frontmatter 读会把正文里的 <c>:</c> 吸进字段；宁可整段按缺省值。</para>
    /// <para><b>切法与取值</b>：每行按<b>第一个</b> <c>:</c> 切；key 做 <c>Trim</c> + 小写，value 做 <c>Trim</c> + 去掉成对引号；
    /// 空行跳过；未知 key 忽略；同名 key 后者覆盖前者；空值视作未给。</para>
    /// </remarks>
    private static ParsedFrontmatter ParseFrontmatter(string text, string sourcePath, List<ResourceDiagnostic> diagnostics)
    {
        var result = new ParsedFrontmatter { ModelVisible = true };

        if (text.Length > 0 && text[0] == '\uFEFF') text = text.Substring(1);
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

        if (lines.Length == 0 || lines[0].Trim() != "---")
        {
            diagnostics.Add(new ResourceDiagnostic(sourcePath, "SKILL.md 缺少 frontmatter（首行应为 ---）", DiagnosticSeverity.Warning));
            return result;
        }

        var closingIndex = -1;
        for (var i = 1; i < lines.Length; i++)
        {
            if (lines[i].Trim() == "---")
            {
                closingIndex = i;
                break;
            }
        }

        if (closingIndex < 0)
        {
            diagnostics.Add(new ResourceDiagnostic(sourcePath, "SKILL.md 的 frontmatter 缺少收尾的 ---", DiagnosticSeverity.Warning));
            return result;
        }

        for (var i = 1; i < closingIndex; i++)
        {
            var line = lines[i];
            if (line.Trim().Length == 0) continue;

            var colon = line.IndexOf(':');
            if (colon < 0)
            {
                diagnostics.Add(new ResourceDiagnostic(
                    sourcePath,
                    "SKILL.md 的 frontmatter 第 " + (i + 1) + " 行缺少 ':'",
                    DiagnosticSeverity.Warning));
                continue;
            }

            var key = line.Substring(0, colon).Trim().ToLowerInvariant();
            var value = TrimPairedQuotes(line.Substring(colon + 1).Trim());

            if (key == "name")
            {
                if (value.Length > 0) result.Name = value;
            }
            else if (key == "description")
            {
                if (value.Length > 0) result.Description = value;
            }
            else if (key == "disable-model-invocation")
            {
                result.ModelVisible = !(string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase));
            }
        }

        return result;
    }

    /// <summary>去掉成对的首尾引号（<c>"..."</c> 或 <c>'...'</c>）；不成对则原样返回。</summary>
    private static string TrimPairedQuotes(string value)
    {
        if (value.Length >= 2
            && (value[0] == '"' || value[0] == '\'')
            && value[value.Length - 1] == value[0])
        {
            return value.Substring(1, value.Length - 2);
        }

        return value;
    }

    /// <summary>物理文件路径 → 相对根目录的路径（分隔符统一成 <c>/</c>）。</summary>
    private static string ToRelativePath(string root, string fullPath)
    {
        var rootFull = Path.GetFullPath(root);
        var fileFull = Path.GetFullPath(fullPath);
        if (!rootFull.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
        {
            rootFull += Path.DirectorySeparatorChar;
        }

        var relative = fileFull.StartsWith(rootFull, StringComparison.Ordinal)
            ? fileFull.Substring(rootFull.Length)
            : Path.GetFileName(fileFull);

        return relative.Replace('\\', '/');
    }

    private static int CompareSourcePath(ResourceItem left, ResourceItem right)
        => string.CompareOrdinal(left.SourcePath, right.SourcePath);

    private static int CompareDiagnostics(ResourceDiagnostic left, ResourceDiagnostic right)
    {
        var byPath = string.CompareOrdinal(left.SourcePath, right.SourcePath);
        return byPath != 0 ? byPath : string.CompareOrdinal(left.Message, right.Message);
    }

    /// <summary>无资源可扫（<c>resources</c> 或其 <c>Roots</c> 为 <c>null</c>）时的空结果：七列表空数组、无诊断、<c>LoreBlocks</c> 空。</summary>
    private static ResourceScanResult EmptyResult() => new ResourceScanResult(
        new ResourceCatalog(
            Array.Empty<ResourceItem>(),
            Array.Empty<ResourceItem>(),
            Array.Empty<ResourceItem>(),
            Array.Empty<ResourceItem>(),
            Array.Empty<CommandInfo>(),
            Array.Empty<ExtensionInfo>(),
            Array.Empty<ResourceDiagnostic>()),
        Array.Empty<string>());

    /// <summary>frontmatter 解析出的三个字段（未给 / 空的字段保持缺省，由调用方兜底）。</summary>
    private sealed class ParsedFrontmatter
    {
        /// <summary>frontmatter <c>name</c>；缺 → <c>null</c>。</summary>
        internal string? Name { get; set; }

        /// <summary>frontmatter <c>description</c>；缺 → <c>null</c>。</summary>
        internal string? Description { get; set; }

        /// <summary>取反后的 <c>disable-model-invocation</c>；缺省 <c>true</c>。</summary>
        internal bool ModelVisible { get; set; }
    }
}
