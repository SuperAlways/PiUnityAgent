using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Host.Assembly;

// 六步里的第 ③ 步（18 §二）：ContextAssembler(session, options.Resources) 的落点。
// 内部件，不进公共 API；四段投影与压缩都归 P5.6。

/// <summary>上下文装配件（<c>18</c> §二 第 ③ 步：<c>new ContextAssembler(session, options.Resources)</c>）。</summary>
/// <remarks>
/// <para><b>P5.6</b>：资源目录懒扫描 + 缓存（同一份 <see cref="ResourceCatalog"/> 引用）、
/// 四段 system prompt 拼装（<c>[persona]</c> / <c>[lore]</c> / <c>[skills]</c> / <c>[scene]</c>）与按窗口配额截断。</para>
/// <para><b>依赖方向</b>：它依赖 <see cref="SessionFacts"/>（先有事实，才谈投影），
/// 与 <c>18</c> §二 的依赖链 <c>Session ──→ Context</c> 一致。</para>
/// <para><b>P5.7</b>：目录合成——<see cref="EnsureCatalog"/> 在扫盘结果之上叠加可选的
/// <see cref="ExtensionCatalogContribution"/>（提示词 / 命令 / 扩展三栏与扩展诊断，由扩展注册表回调给出），
/// 诊断合并后按 <c>(SourcePath, Message)</c> Ordinal 排序；无贡献回调时扫描结果原样返回。</para>
/// <para><b>resources 可为 null</b>：<c>null</c> = 只有人设、无世界书与技能（<see cref="AgentSessionOptions.Resources"/> 的口径）。</para>
/// </remarks>
internal sealed class ContextAssembler : IDisposable
{
    // 配额口径（spec：floor(window * pct * 4)）：lore 30% / skills 10% / scene 20%；persona 不截。
    private const double LoreQuotaRatio = 0.30;
    private const double SkillsQuotaRatio = 0.10;
    private const double SceneQuotaRatio = 0.20;

    private const string PersonaTag = "persona";
    private const string LoreTag = "lore";
    private const string SkillsTag = "skills";
    private const string SceneTag = "scene";

    private const string Ellipsis = "…";
    private const string EmDashSeparator = " — ";

    private readonly object _catalogGate = new object();
    private readonly object _sectionsGate = new object();
    private readonly List<IContextSection> _sections = new List<IContextSection>();

    private ResourceScanResult? _scan;
    private Func<ExtensionCatalogContribution>? _extensionCatalog;
    private SessionFacts? _facts;
    private IResourceSource? _resources;
    private bool _disposed;

    /// <summary>只存引用、不解引用（<paramref name="resources"/> 可为 <c>null</c>）。</summary>
    internal ContextAssembler(SessionFacts facts, IResourceSource? resources)
    {
        _facts = facts;
        _resources = resources;
    }

    /// <summary>登记的上下文分段快照（注册序）。</summary>
    /// <remarks>返回副本：调用方遍历时不会被并发的 <see cref="AddSection"/> 撞成半截列表。</remarks>
    internal IReadOnlyList<IContextSection> Sections
    {
        get
        {
            lock (_sectionsGate) return _sections.ToArray();
        }
    }

    /// <summary>登记一个上下文分段：<c>null</c> 抛 <see cref="ArgumentNullException"/>；同名（<see cref="StringComparison.Ordinal"/>）原位覆盖，否则追加。</summary>
    /// <remarks>同名覆盖保注册位：后注册的段占据前者的位置（不挪到末尾），同一 <see cref="IContextSection.Order"/> 下的相对顺序不跳。</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="section"/> 为 <c>null</c>。</exception>
    internal void AddSection(IContextSection section)
    {
        if (section is null) throw new ArgumentNullException(nameof(section));

        lock (_sectionsGate)
        {
            for (var i = 0; i < _sections.Count; i++)
            {
                if (!string.Equals(_sections[i].Name, section.Name, StringComparison.Ordinal)) continue;

                _sections[i] = section;
                return;
            }

            _sections.Add(section);
        }
    }

    /// <summary>取资源目录：首次调用时懒扫描并缓存，此后恒返回同一份 <see cref="ResourceCatalog"/> 引用。</summary>
    /// <param name="ct">取消：只在门口检查一次（扫盘在锁内同步完成，没有可取消的等待点）。</param>
    /// <remarks>同步完成（<see cref="Task.FromResult{TResult}"/>）：共享的目标框架是 netstandard2.1，没有别的写法。</remarks>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> 已取消。</exception>
    internal Task<ResourceCatalog> GetCatalogAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(EnsureCatalog().Catalog);
    }

    /// <summary>清掉资源目录缓存：下一次 <see cref="GetCatalogAsync"/> 重新扫盘（P5.7 ReloadAsync 用）。</summary>
    internal void InvalidateCatalog()
    {
        lock (_catalogGate) _scan = null;
    }

    /// <summary>换掉目录贡献回调并清缓存；<c>null</c> = 摘掉贡献（回到只扫盘的裸目录）。</summary>
    /// <param name="contribution">目录贡献回调（由扩展注册表按需构造 <see cref="ExtensionCatalogContribution"/>）；<c>null</c> 表示无贡献。</param>
    /// <remarks>在 <c>_catalogGate</c> 内换引用并置 <c>_scan = null</c>：下一次 <see cref="GetCatalogAsync"/> 重新扫盘并重新拉贡献。</remarks>
    internal void AttachExtensionCatalog(Func<ExtensionCatalogContribution>? contribution)
    {
        lock (_catalogGate)
        {
            _extensionCatalog = contribution;
            _scan = null;
        }
    }

    /// <summary>整体换回分段列表（快照恢复用）：先清空再按给定顺序填入。</summary>
    /// <param name="sections">要恢复的分段列表（通常是先前 <see cref="Sections"/> 取到的快照）；<c>null</c> 抛 <see cref="ArgumentNullException"/>。</param>
    /// <remarks>在 <c>_sectionsGate</c> 内 <c>Clear</c> 后 <c>AddRange</c> 拷贝元素：调用方手里的列表之后怎么改都不影响本对象。</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="sections"/> 为 <c>null</c>。</exception>
    internal void RestoreSections(IReadOnlyList<IContextSection> sections)
    {
        if (sections is null) throw new ArgumentNullException(nameof(sections));

        lock (_sectionsGate)
        {
            _sections.Clear();
            _sections.AddRange(sections);
        }
    }

    /// <summary>拼装四段 system prompt：<c>[persona]</c> / <c>[lore]</c> / <c>[skills]</c> / <c>[scene]</c>，空段整段不出现。</summary>
    /// <param name="persona">人设正文（<b>不截断</b>）；<c>null</c> 视作空。</param>
    /// <param name="status">会话状态快照：原样交给 <see cref="IContextSectionContext.Status"/>。</param>
    /// <param name="recentMessages">最近消息：原样交给 <see cref="IContextSectionContext.RecentMessages"/>。</param>
    /// <param name="currentSummary">上次压缩的摘要：原样交给 <see cref="IContextSectionContext.CurrentSummary"/>。</param>
    /// <param name="contextWindow">上下文窗口（token）；<c>&lt;= 0</c> = 不截断。</param>
    /// <remarks>
    /// <para><b>配额</b>（<paramref name="contextWindow"/> &gt; 0 时）：lore <c>floor(window * 0.30 * 4)</c> 字符、
    /// skills <c>floor(window * 0.10 * 4)</c> 字符（按整行）、scene <c>floor(window * 0.20 * 4)</c> 字符；
    /// 截断一律以 <c>"…"</c> 收尾（文本截断避开高代理，技能截断整行丢弃）。</para>
    /// <para><b>persona 不截</b>：它超窗口的判据是 token 估算（<see cref="TokenEstimator.EstimateText"/>），
    /// 超了直接抛而不是截——人设被截一半比明确报错更难查。</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">人设估算超过 <paramref name="contextWindow"/>。</exception>
    internal string BuildSystemPrompt(
        string persona,
        AgentStatus status,
        IReadOnlyList<Message> recentMessages,
        string? currentSummary,
        int contextWindow)
    {
        var personaText = persona ?? string.Empty;
        if (contextWindow > 0 && TokenEstimator.EstimateText(personaText) > contextWindow)
            throw new InvalidOperationException("人设超过上下文窗口；看 GetContextUsageAsync 的分段明细");

        var scan = EnsureCatalog();

        // lore：非空正文用 "\n\n" 拼；窗口 > 0 → 按 30% 配额截断。
        var loreText = JoinBlocks(scan.LoreBlocks);
        if (contextWindow > 0) loreText = TruncateText(loreText, Quota(contextWindow, LoreQuotaRatio));

        // skills：只收 ModelVisible 的；窗口 > 0 → 按 10% 配额整行收，放不下的整行丢弃并置截断标记。
        var keptSkills = PickSkills(scan.Catalog.Skills, contextWindow, out var skillsTruncated);

        // scene：分段快照 → 只取启用段 → 按 Order 稳定排序 → Build → 非空块 "\n\n" 拼。
        var ctx = new SectionContext(status, recentMessages, currentSummary);
        var sceneBlocks = new List<string>();
        foreach (var section in Sections.Where(s => s.IsEnabled).OrderBy(s => s.Order))
        {
            var block = section.Build(ctx);
            if (!string.IsNullOrEmpty(block)) sceneBlocks.Add(block);
        }

        var sceneText = string.Join("\n\n", sceneBlocks.ToArray());
        if (contextWindow > 0) sceneText = TruncateText(sceneText, Quota(contextWindow, SceneQuotaRatio));

        var loreSection = loreText.Length == 0 ? Array.Empty<string>() : new[] { loreText };
        var sceneSection = sceneText.Length == 0 ? Array.Empty<string>() : new[] { sceneText };
        return RenderFourSections(personaText, loreSection, keptSkills, sceneSection, skillsTruncated);
    }

    /// <summary>渲染四段 system prompt（<b>契约</b>）：每段 <c>"[tag]\n" + body</c>，非空段用 <c>"\n\n"</c> 连接，空段整段不出现，全空 → <c>""</c>。</summary>
    /// <param name="persona">人设正文；空 → 不出 <c>[persona]</c>。</param>
    /// <param name="loreBlocks">世界书正文块（非空块用 <c>"\n\n"</c> 拼）。</param>
    /// <param name="skills">技能目录项：<c>"- " + Name + (" — " + Description)? + " — " + SourcePath</c>。</param>
    /// <param name="sceneBlocks">现场文本块（非空块用 <c>"\n\n"</c> 拼）。</param>
    /// <param name="skillsTruncated"><c>true</c> → 在 skills 段末追加一行 <c>"…"</c>。</param>
    internal static string RenderFourSections(
        string persona,
        IReadOnlyList<string> loreBlocks,
        IReadOnlyList<ResourceItem> skills,
        IReadOnlyList<string> sceneBlocks,
        bool skillsTruncated = false)
    {
        var parts = new List<string>(4);

        AppendRenderedSection(parts, PersonaTag, persona ?? string.Empty);
        AppendRenderedSection(parts, LoreTag, JoinBlocks(loreBlocks));
        AppendRenderedSection(parts, SkillsTag, RenderSkillLines(skills, skillsTruncated));
        AppendRenderedSection(parts, SceneTag, JoinBlocks(sceneBlocks));

        return string.Join("\n\n", parts.ToArray());
    }

    /// <summary>幂等（重复调用不抛）：把字段置 <c>null</c> 并置 <c>_disposed</c>。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _facts = null;
        _resources = null;
    }

    /// <summary>懒扫描 + 缓存（锁内）：扫盘结果叠加可选目录贡献后缓存；命中缓存直接返回同一引用。</summary>
    /// <remarks>有贡献回调时在 <c>_catalogGate</c> 内调用它构造 <see cref="ExtensionCatalogContribution"/>：
    /// 回调（扩展注册表）不反向调 <see cref="InvalidateCatalog"/>，锁序按设计固定为装配件 → 注册表。</remarks>
    private ResourceScanResult EnsureCatalog()
    {
        lock (_catalogGate)
        {
            if (_scan is not null) return _scan;

            var scan = ResourceScanner.Scan(_resources);
            if (_extensionCatalog is { } contribution)
            {
                var c = contribution();
                var catalog = new ResourceCatalog(
                    scan.Catalog.Skills,
                    scan.Catalog.Personas,
                    scan.Catalog.WorldBooks,
                    c.Prompts,
                    c.Commands,
                    c.Extensions,
                    MergeSortedDiagnostics(scan.Catalog.Diagnostics, c.Diagnostics));
                scan = new ResourceScanResult(catalog, scan.LoreBlocks);
            }

            _scan = scan;
            return _scan;
        }
    }

    /// <summary>合并扫描诊断与贡献诊断：拼接后按 <c>(SourcePath, Message)</c> Ordinal 排序，返回数组。</summary>
    private static IReadOnlyList<ResourceDiagnostic> MergeSortedDiagnostics(
        IReadOnlyList<ResourceDiagnostic> scanned,
        IReadOnlyList<ResourceDiagnostic> contributed)
    {
        var merged = new List<ResourceDiagnostic>(scanned.Count + contributed.Count);
        merged.AddRange(scanned);
        merged.AddRange(contributed);
        merged.Sort(CompareDiagnostics);
        return merged.ToArray();
    }

    /// <summary>诊断排序键：先 <see cref="ResourceDiagnostic.SourcePath"/> 后 <see cref="ResourceDiagnostic.Message"/>，逐键 <see cref="StringComparer.Ordinal"/>。</summary>
    private static int CompareDiagnostics(ResourceDiagnostic left, ResourceDiagnostic right)
    {
        var byPath = StringComparer.Ordinal.Compare(left.SourcePath, right.SourcePath);
        return byPath != 0 ? byPath : StringComparer.Ordinal.Compare(left.Message, right.Message);
    }

    /// <summary>窗口配额 → 字符数：<c>floor(contextWindow * ratio * 4)</c>（只在 <paramref name="contextWindow"/> &gt; 0 时调）。</summary>
    private static int Quota(int contextWindow, double ratio)
        => (int)Math.Floor(contextWindow * ratio * 4);

    /// <summary>按行收技能：累计（含行间 1 个 <c>\n</c>）≤ 配额才收；放不下的整行丢弃并置 <paramref name="truncated"/>。</summary>
    /// <remarks>
    /// <para><paramref name="contextWindow"/> &lt;= 0 → 全部可见技能不收限制、<paramref name="truncated"/> 恒 <c>false</c>。</para>
    /// <para>配额 ≤ 0 → 一条都不收；只要还有可见技能就置 <paramref name="truncated"/> = <c>true</c>。</para>
    /// </remarks>
    private static List<ResourceItem> PickSkills(IReadOnlyList<ResourceItem> skills, int contextWindow, out bool truncated)
    {
        var kept = new List<ResourceItem>();
        truncated = false;

        var limit = contextWindow > 0 ? Quota(contextWindow, SkillsQuotaRatio) : int.MaxValue;
        var used = 0;

        for (var i = 0; i < skills.Count; i++)
        {
            var skill = skills[i];
            if (skill is null || !skill.ModelVisible) continue;

            var lineLength = SkillLine(skill).Length;
            var needed = kept.Count == 0 ? lineLength : lineLength + 1;   // 行间 1 个 '\n'
            if (used + needed > limit)
            {
                truncated = true;
                break;
            }

            kept.Add(skill);
            used += needed;
        }

        return kept;
    }

    /// <summary>一条技能目录行：<c>"- " + Name + (Description 非空 ? " — " + Description : "") + " — " + SourcePath</c>。</summary>
    private static string SkillLine(ResourceItem skill)
        => "- " + skill.Name
            + (string.IsNullOrEmpty(skill.Description) ? string.Empty : EmDashSeparator + skill.Description)
            + EmDashSeparator + skill.SourcePath;

    /// <summary>把技能列表渲染成 skills 段正文：每项一行，<paramref name="truncated"/> → 末行追加 <c>"…"</c>。</summary>
    private static string RenderSkillLines(IReadOnlyList<ResourceItem>? skills, bool truncated)
    {
        var lines = new List<string>();
        if (skills is not null)
        {
            for (var i = 0; i < skills.Count; i++)
            {
                var skill = skills[i];
                if (skill is null) continue;

                lines.Add(SkillLine(skill));
            }
        }

        var body = string.Join("\n", lines.ToArray());
        if (!truncated) return body;

        return body.Length == 0 ? Ellipsis : body + "\n" + Ellipsis;
    }

    /// <summary>非空块用 <c>"\n\n"</c> 拼接（空串 / <c>null</c> 跳过）；全空 → <c>""</c>。</summary>
    private static string JoinBlocks(IReadOnlyList<string>? blocks)
    {
        if (blocks is null || blocks.Count == 0) return string.Empty;

        var kept = new List<string>(blocks.Count);
        for (var i = 0; i < blocks.Count; i++)
        {
            var block = blocks[i];
            if (string.IsNullOrEmpty(block)) continue;

            kept.Add(block);
        }

        return string.Join("\n\n", kept.ToArray());
    }

    /// <summary>追加一段：正文非空才产出 <c>"[tag]\n" + body</c>（空段连同标记整段不出现）。</summary>
    private static void AppendRenderedSection(List<string> parts, string tag, string body)
    {
        if (string.IsNullOrEmpty(body)) return;

        parts.Add("[" + tag + "]\n" + body);
    }

    /// <summary>按字符配额截断：放得下原样返回；超了取前 <paramref name="limit"/> 字符 + <c>"…"</c>（切点避开高代理）。</summary>
    /// <remarks><paramref name="limit"/> &lt;= 0 → <c>""</c>（配额为 0 的段整段丢弃）。</remarks>
    private static string TruncateText(string text, int limit)
    {
        if (limit <= 0) return string.Empty;
        if (string.IsNullOrEmpty(text) || text.Length <= limit) return text;

        var cut = limit;
        if (char.IsHighSurrogate(text[cut - 1])) cut--;   // 别把代理对劈成两半
        return text.Substring(0, cut) + Ellipsis;
    }

    /// <summary>分段组装时交给 <see cref="IContextSection.Build"/> 的快照：值 = 入参原样（不拷贝、不解引用）。</summary>
    private sealed class SectionContext : IContextSectionContext
    {
        internal SectionContext(AgentStatus status, IReadOnlyList<Message> recentMessages, string? currentSummary)
        {
            Status = status;
            RecentMessages = recentMessages;
            CurrentSummary = currentSummary;
        }

        public AgentStatus Status { get; }

        public IReadOnlyList<Message> RecentMessages { get; }

        public string? CurrentSummary { get; }
    }
}

/// <summary>扩展注册表给 <see cref="ContextAssembler"/> 的目录贡献：提示词 / 命令 / 扩展三栏与扩展侧诊断。</summary>
/// <remarks>由 <c>ExtensionRegistry.BuildCatalogContribution</c> 构造，经 <see cref="ContextAssembler.AttachExtensionCatalog"/> 注入；
/// 扫盘提供的 <c>Skills</c> / <c>Personas</c> / <c>WorldBooks</c> 与 <c>LoreBlocks</c> 不在此列。</remarks>
internal sealed record ExtensionCatalogContribution(
    IReadOnlyList<ResourceItem> Prompts,
    IReadOnlyList<CommandInfo> Commands,
    IReadOnlyList<ExtensionInfo> Extensions,
    IReadOnlyList<ResourceDiagnostic> Diagnostics);
