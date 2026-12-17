using System.Text.Json.Nodes;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Runtime.Host.Assembly.BuiltinTools;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Tests;

/// <summary>P6 内置 <c>ls</c> 工具测试（spec §4.5 / §9.1 T10 + 根三段 / 多根合并 / 越界）。</summary>
/// <remarks>
/// 真磁盘用 <see cref="TempWorkspace"/>：每个用例各自建根，不共享状态；
/// resolver 的 <c>workspaceRoot</c> 即 <see cref="TempWorkspace.Root"/>，<c>/work</c> 落在其下 <c>World_w1/work</c>。
/// </remarks>
public sealed class LsToolTests
{
    // T10：字母序（Ordinal）、目录 '/' 后缀、dotfiles、文件带大小、limit 截断提示（默认 500）。
    [Fact]
    public async Task ls_lists_sorted_with_dir_slash_dotfiles_sizes_and_limit()
    {
        using var ws = new TempWorkspace();
        var skills = Path.Combine(ws.Root, "skills");
        Directory.CreateDirectory(Path.Combine(skills, "sub"));
        File.WriteAllBytes(Path.Combine(skills, "b.md"), new byte[10]);
        File.WriteAllBytes(Path.Combine(skills, ".hidden"), new byte[5]);
        File.WriteAllBytes(Path.Combine(skills, "a.txt"), new byte[1536]);

        var tool = CreateTool(ws, ("skills", skills));

        // Ordinal：'.' (46) < 'a' < 'b' < 's'。
        var full = await LsAsync(tool, Args("/skills"));
        Assert.False(full.IsError);
        Assert.Equal(".hidden (5 B)\na.txt (1.5 KB)\nb.md (10 B)\nsub/", TextOf(full));

        // limit=2：前两行 + 尾部截断提示（单个 '\n' 开头，非空行）。
        var limited = await LsAsync(tool, Args("/skills", limit: 2));
        Assert.False(limited.IsError);
        Assert.Equal(".hidden (5 B)\na.txt (1.5 KB)\n[truncated: 2 of 4 entries]", TextOf(limited));

        // limit 缺省 / <= 0 当 500：4 条不触发截断。
        var zero = await LsAsync(tool, Args("/skills", limit: 0));
        Assert.False(zero.IsError);
        Assert.Equal(".hidden (5 B)\na.txt (1.5 KB)\nb.md (10 B)\nsub/", TextOf(zero));

        var negative = await LsAsync(tool, Args("/skills", limit: -3));
        Assert.False(negative.IsError);
        Assert.Equal(".hidden (5 B)\na.txt (1.5 KB)\nb.md (10 B)\nsub/", TextOf(negative));
    }

    // 根：ls {} / ls {path:"/"} / ls {path:""} 恒列三段（Ordinal 排序），物理目录存在与否无关。
    [Fact]
    public async Task ls_root_lists_exactly_three_segments()
    {
        using var ws = new TempWorkspace();
        var tool = CreateTool(ws);

        foreach (var args in new[] { new JsonObject(), Args("/"), Args(string.Empty) })
        {
            var result = await LsAsync(tool, args);
            Assert.False(result.IsError);
            Assert.Equal("lore/\nskills/\nwork/", TextOf(result));
        }

        // 即使某段物理目录存在（且里面有东西），根仍只列三段。
        var lore = Path.Combine(ws.Root, "lore");
        Directory.CreateDirectory(lore);
        File.WriteAllBytes(Path.Combine(lore, "x.md"), new byte[1]);
        var withLore = CreateTool(ws, ("lore", lore));
        var root = await LsAsync(withLore, Args("/"));
        Assert.False(root.IsError);
        Assert.Equal("lore/\nskills/\nwork/", TextOf(root));
    }

    // /work 物理目录不存在 → 空文本（不报错）；/skills/nope 不存在 → not found。
    [Fact]
    public async Task ls_missing_work_dir_is_empty_and_missing_resource_is_not_found()
    {
        using var ws = new TempWorkspace();
        var skills = Path.Combine(ws.Root, "skills");
        Directory.CreateDirectory(skills);
        var tool = CreateTool(ws, ("skills", skills));

        // World_w1/work 尚未创建（首次 write 才按需创建）：空目录语义。
        var work = await LsAsync(tool, Args("/work"));
        Assert.False(work.IsError);
        Assert.Equal(string.Empty, TextOf(work));

        var missing = await LsAsync(tool, Args("/skills/nope"));
        Assert.True(missing.IsError);
        Assert.Equal("not found: /skills/nope", TextOf(missing));
    }

    // 多根合并：按 Roots 声明序枚举，同名（虚拟相对名）首见先得；结果按名字 Ordinal 排序。
    [Fact]
    public async Task ls_merges_multiple_roots_dedup_first_wins()
    {
        using var ws = new TempWorkspace();
        var rootA = Path.Combine(ws.Root, "mods", "a", "skills");
        var rootB = Path.Combine(ws.Root, "mods", "b", "skills");
        Directory.CreateDirectory(rootA);
        Directory.CreateDirectory(rootB);
        File.WriteAllBytes(Path.Combine(rootA, "a.md"), new byte[1]);
        File.WriteAllBytes(Path.Combine(rootA, "b.md"), new byte[2]);
        File.WriteAllBytes(Path.Combine(rootB, "b.md"), new byte[3]);
        File.WriteAllBytes(Path.Combine(rootB, "c.md"), new byte[4]);

        var tool = CreateTool(ws, ("skills", rootA), ("skills", rootB));

        // 4 个条目跨两去重后 3 行：b.md 取 rootA 的 2 B（首见先得），c.md 来自 rootB。
        var result = await LsAsync(tool, Args("/skills"));
        Assert.False(result.IsError);
        Assert.Equal("a.md (1 B)\nb.md (2 B)\nc.md (4 B)", TextOf(result));
    }

    // 越界：.. 段 → 统一可读错误。
    [Fact]
    public async Task ls_rejects_out_of_root()
    {
        using var ws = new TempWorkspace();
        var tool = CreateTool(ws);

        var result = await LsAsync(tool, Args("../../x"));
        Assert.True(result.IsError);
        Assert.Equal("path must be under /skills, /lore or /work", TextOf(result));
    }

    private static LsTool CreateTool(TempWorkspace ws, params (string Prefix, string Directory)[] roots)
    {
        var resourceRoots = new ResourceRoot[roots.Length];
        for (var i = 0; i < roots.Length; i++)
        {
            resourceRoots[i] = new ResourceRoot(roots[i].Prefix, roots[i].Directory);
        }

        return new LsTool(new WorkspacePathResolver(ws.Root, "w1", resourceRoots));
    }

    private static JsonObject Args(string? path, int? limit = null)
    {
        var args = new JsonObject();
        if (path is not null)
        {
            args["path"] = path;
        }

        if (limit is not null)
        {
            args["limit"] = limit.Value;
        }

        return args;
    }

    private static Task<AgentToolResult> LsAsync(LsTool tool, JsonObject args)
        => tool.ExecuteAsync(new ToolInvocation("call-1", "input-1", "ls", args), null!, CancellationToken.None);

    private static string TextOf(AgentToolResult result)
        => Assert.IsType<TextContent>(Assert.Single(result.Content)).Text;
}
