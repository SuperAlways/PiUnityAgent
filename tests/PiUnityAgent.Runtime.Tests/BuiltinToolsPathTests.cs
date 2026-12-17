using System.Text.Json.Nodes;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Host.Assembly.BuiltinTools;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Tests;

/// <summary>P6 虚拟根解析器（spec §4.1 / §9.1 T1–T4）与 BuiltinResults / BuiltinArgs 助手（spec §4.3）。</summary>
/// <remarks>
/// <para>只做纯字符串运算：<see cref="Ws"/> 不必真实存在，resolver 仅拼路径 + <see cref="Path.GetFullPath(string)"/>，
/// 不建目录、不碰磁盘。</para>
/// <para>三段之外的前缀（<c>personas</c> 等）只属资源目录（<c>ResourceScanner</c>），不进虚拟根。</para>
/// </remarks>
public sealed class BuiltinToolsPathTests
{
    private static readonly string Ws = Path.Combine(Path.GetTempPath(), "pua-p6-resolver");

    private static ResourceRoot[] StandardRoots() => new[]
    {
        new ResourceRoot("skills", Path.Combine(Ws, "mod/skills")),
        new ResourceRoot("lore", Path.Combine(Ws, "mod/lore")),
        new ResourceRoot("personas", Path.Combine(Ws, "mod/personas")),
    };

    // T1：Mounts 只含 skills → lore → work 三段（去重后三种前缀，work 在末位）；personas 被忽略。
    [Fact]
    public void resolver_exposes_only_three_segments_and_ignores_other_prefixes()
    {
        var skillA = Path.Combine(Ws, "mods", "a", "skills");
        var skillB = Path.Combine(Ws, "mods", "b", "skills");
        var lore = Path.Combine(Ws, "mod", "lore");
        var personas = Path.Combine(Ws, "mod", "personas");
        var resolver = new WorkspacePathResolver(Ws, "w1", new ResourceRoot[]
        {
            new("skills", skillA),
            new("skills", skillB),
            new("lore", lore),
            new("personas", personas),
        });

        // 去重后的前缀顺序就是三段顺序：skills 组 → lore 组 → work（末位）。
        Assert.Equal(
            new[] { "skills", "lore", "work" },
            resolver.Mounts.Select(m => m.Prefix).Distinct().ToArray());
        Assert.DoesNotContain(resolver.Mounts, m => m.Prefix == "personas");
        Assert.Empty(resolver.RootsFor("personas"));
        Assert.Empty(resolver.RootsFor("sessions"));
        Assert.Empty(resolver.RootsFor(""));

        // 两 skills 根：按 roots 声明序收录。
        Assert.Equal(
            new[] { Path.GetFullPath(skillA), Path.GetFullPath(skillB) },
            resolver.RootsFor("skills").ToArray());
        Assert.Equal(new[] { Path.GetFullPath(lore) }, resolver.RootsFor("lore").ToArray());

        // work 单根：<ws>/World_<worldId>/work，全路径。
        var workRoot = Assert.Single(resolver.RootsFor("work"));
        Assert.Equal(Path.GetFullPath(Path.Combine(Ws, "World_w1", "work")), workRoot);

        // Mounts 的 Directory 全是全路径；末位是 work。
        Assert.All(resolver.Mounts, m => Assert.Equal(Path.GetFullPath(m.Directory), m.Directory));
        var last = resolver.Mounts[resolver.Mounts.Count - 1];
        Assert.Equal(("work", workRoot), last);
    }

    // T2：.. / 盘符 / UNC / 未挂载前缀一律拒绝；OutOfRootMessage 是给工具层的统一文案。
    [Fact]
    public void traversal_absolute_drive_and_unc_paths_are_rejected()
    {
        var resolver = new WorkspacePathResolver(Ws, "w1", StandardRoots());

        var rejected = new[]
        {
            "../../auth.json",
            "/work/../sessions/x.jsonl",
            "C:\\x",
            "C:/x",
            "\\\\server\\share\\x",
            "//server/share/x",
            "/sessions/a.jsonl",
            "/auth.json",
            "/models.json",
            "/personas/a.md",
        };

        foreach (var bad in rejected)
        {
            Assert.False(resolver.TryResolve(bad, out var resolved), $"should reject: {bad}");
            // 拒绝时 out 必为根形态（default），不会是某个合法段。
            Assert.True(resolved.IsRoot, $"rejected path must leave root-ish out: {bad}");
        }

        Assert.Equal("path must be under /skills, /lore or /work", WorkspacePathResolver.OutOfRootMessage);
    }

    // T3：规范化（\ → /、省略前导 /、连续 / 折叠、空串 / / 为根）；含 .. 混入仍拒；TryGetPhysical 越界防护。
    [Fact]
    public void normalization_accepts_relative_backslash_duplicate_slashes_and_root()
    {
        var resolver = new WorkspacePathResolver(Ws, "w1", StandardRoots());

        // 省略前导 / 与带前导 / 等价。
        Assert.True(resolver.TryResolve("work/a.md", out var relative));
        Assert.Equal(new VirtualWorkspacePath("work", "a.md"), relative);
        Assert.Equal("/work/a.md", relative.Display);
        Assert.False(relative.IsRoot);
        Assert.False(relative.IsSegmentRoot);

        Assert.True(resolver.TryResolve("/work/a.md", out var absolute));
        Assert.Equal(relative, absolute);
        Assert.Equal("/work/a.md", absolute.Display);

        // 连续 / 折叠 + \ 归一：/work//a\\b.md → work/a/b.md。
        Assert.True(resolver.TryResolve("/work//a\\\\b.md", out var mixed));
        Assert.Equal(new VirtualWorkspacePath("work", "a/b.md"), mixed);
        Assert.Equal("/work/a/b.md", mixed.Display);

        // 段根：/skills → ("skills", "")。
        Assert.True(resolver.TryResolve("/skills", out var segmentRoot));
        Assert.Equal(new VirtualWorkspacePath("skills", ""), segmentRoot);
        Assert.False(segmentRoot.IsRoot);
        Assert.True(segmentRoot.IsSegmentRoot);
        Assert.Equal("/skills", segmentRoot.Display);

        // 空串 / 单个 / / null 都是根。
        foreach (var rootForm in new[] { "", "/", (string?)null })
        {
            Assert.True(resolver.TryResolve(rootForm, out var root));
            Assert.True(root.IsRoot, $"should be root: '{rootForm ?? "<null>"}'");
            Assert.False(root.IsSegmentRoot);
            Assert.Equal("/", root.Display);
        }

        // 物理路径：<workRoot>/a.md。
        var workRoot = resolver.RootsFor("work").Single();
        Assert.Equal(
            Path.GetFullPath(Path.Combine(workRoot, "a.md")),
            resolver.TryGetPhysical(relative, workRoot));

        // 含 .. 混入（即使最终看起来落在段内）仍拒。
        Assert.False(resolver.TryResolve("/work/a/../b.md", out _));
        Assert.False(resolver.TryResolve("/work/./a.md/..", out _));

        // TryGetPhysical：根无物理路径；手工喂越界 Relative 也被挡。
        Assert.True(resolver.TryResolve("/", out var rootPath));
        Assert.Null(resolver.TryGetPhysical(rootPath, workRoot));
        Assert.Null(resolver.TryGetPhysical(default, workRoot));

        var forged = new VirtualWorkspacePath("work", "../x");
        Assert.Null(resolver.TryGetPhysical(forged, workRoot));

        var forgedDeep = new VirtualWorkspacePath("work", "a/../../x");
        Assert.Null(resolver.TryGetPhysical(forgedDeep, workRoot));
    }

    // T4：同前缀多根按 roots 声明序；Mounts 里 skills 相邻、lore 在 skills 后 work 前。
    [Fact]
    public void multiple_roots_keep_declaration_order()
    {
        var rootA = Path.Combine(Ws, "mods", "red", "skills");
        var rootB = Path.Combine(Ws, "mods", "blue", "skills");
        var loreRoot = Path.Combine(Ws, "mod", "lore");
        var resolver = new WorkspacePathResolver(Ws, "w2", new ResourceRoot[]
        {
            new("skills", rootA),
            new("lore", loreRoot),
            new("skills", rootB),
        });

        Assert.Equal(
            new[] { Path.GetFullPath(rootA), Path.GetFullPath(rootB) },
            resolver.RootsFor("skills").ToArray());

        var mounts = resolver.Mounts;
        Assert.Equal(new[] { "skills", "skills", "lore", "work" }, mounts.Select(m => m.Prefix).ToArray());
        Assert.Equal(Path.GetFullPath(rootA), mounts[0].Directory);
        Assert.Equal(Path.GetFullPath(rootB), mounts[1].Directory);
        Assert.Equal(Path.GetFullPath(loreRoot), mounts[2].Directory);
        Assert.Equal(Path.GetFullPath(Path.Combine(Ws, "World_w2", "work")), mounts[3].Directory);
    }

    // BuiltinArgs：只认对象参数里类型匹配的键；BuiltinResults：Text / Error / Blocks 三形态。
    [Fact]
    public void BuiltinArgs_reads_string_int_bool_and_ignores_wrong_shapes()
    {
        var args = new JsonObject
        {
            ["path"] = "/work/a.md",
            ["n"] = 3,
            ["b"] = true,
            ["s"] = "yes",
            ["nil"] = null,
        };

        // String：字符串才返回；缺键 / 类型不符 / 非对象 / null 参数 → null。
        Assert.Equal("/work/a.md", BuiltinArgs.String(args, "path"));
        Assert.Null(BuiltinArgs.String(args, "missing"));
        Assert.Null(BuiltinArgs.String(args, "n"));
        Assert.Null(BuiltinArgs.String(args, "nil"));
        Assert.Null(BuiltinArgs.String(null, "path"));
        Assert.Null(BuiltinArgs.String(JsonValue.Create("not-an-object"), "path"));

        // Int：int 才返回；缺键 / 类型不符 / 非对象 → null。
        Assert.Equal(3, BuiltinArgs.Int(args, "n"));
        Assert.Null(BuiltinArgs.Int(args, "missing"));
        Assert.Null(BuiltinArgs.Int(args, "path"));
        Assert.Null(BuiltinArgs.Int(args, "nil"));
        Assert.Null(BuiltinArgs.Int(null, "n"));
        Assert.Null(BuiltinArgs.Int(JsonValue.Create(3), "n"));

        // Bool：true → true；缺键 / 类型不符 → fallback（字符串当 bool 不误判）。
        Assert.True(BuiltinArgs.Bool(args, "b", false));
        Assert.True(BuiltinArgs.Bool(args, "missing", true));
        Assert.False(BuiltinArgs.Bool(args, "missing", false));
        Assert.False(BuiltinArgs.Bool(args, "s", false));
        Assert.True(BuiltinArgs.Bool(args, "s", true));
        Assert.True(BuiltinArgs.Bool(args, "nil", true));

        // 解析得到的 JsonNode（JsonElement 底色）也走同一条 TryGetValue 路径。
        var parsed = JsonNode.Parse("{\"path\":\"/lore/x.md\",\"n\":7,\"b\":true}")!;
        Assert.Equal("/lore/x.md", BuiltinArgs.String(parsed, "path"));
        Assert.Equal(7, BuiltinArgs.Int(parsed, "n"));
        Assert.True(BuiltinArgs.Bool(parsed, "b", false));

        // BuiltinResults.Text：单 TextContent，IsError=false。
        var text = BuiltinResults.Text("hello");
        Assert.False(text.IsError);
        Assert.Equal("hello", Assert.IsType<TextContent>(Assert.Single(text.Content)).Text);

        // BuiltinResults.Error：同形但 IsError=true。
        var error = BuiltinResults.Error(WorkspacePathResolver.OutOfRootMessage);
        Assert.True(error.IsError);
        Assert.Equal(
            "path must be under /skills, /lore or /work",
            Assert.IsType<TextContent>(Assert.Single(error.Content)).Text);

        // BuiltinResults.Blocks：原样透传多个块，IsError=false。
        var blocks = BuiltinResults.Blocks(new TextContent { Text = "a" }, new TextContent { Text = "b" });
        Assert.False(blocks.IsError);
        Assert.Equal(
            new[] { "a", "b" },
            blocks.Content.Select(b => Assert.IsType<TextContent>(b).Text).ToArray());
    }
}
