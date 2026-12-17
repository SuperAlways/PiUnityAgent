using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Host.Assembly.BuiltinTools;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Tests;

/// <summary>P6 内置 <c>find</c> 工具测试（spec §4.7 / §9.1 T13 + 形状锁）。</summary>
/// <remarks>
/// 真磁盘用 <see cref="TempWorkspace"/>：<c>skills/</c> 下放文件，配一个 <c>skills</c> 资源根；
/// <c>path</c> 缺省时搜根（三段），<c>/lore</c> 未配置根、<c>/work</c> 物理目录不存在 → 只有 <c>skills</c> 参与且不报错。
/// </remarks>
public sealed class FindToolTests
{
    // T13：** glob（含隐藏目录、不读 .gitignore）、无 '/' 按段名、缺省 pattern 全量、limit 截断、缺省 path = 根、错误路径。
    [Fact]
    public async Task find_glob_limits_and_ignores_gitignore()
    {
        using var ws = new TempWorkspace();
        var skills = Path.Combine(ws.Root, "skills");
        Directory.CreateDirectory(skills);
        WriteFile(skills, "a.md", "a");
        WriteFile(skills, "sub/b.md", "b");
        WriteFile(skills, "sub/.gitignore", "*.md\n");
        WriteFile(skills, "sub/.hidden/c.md", "c");
        WriteFile(skills, "sub/skip.txt", "skip");

        var tool = CreateTool(ws, ("skills", skills));

        // **/*.md：含 .hidden/c.md；.gitignore 里的 "*.md" 不被读取（被忽略的 .md 仍在）；不含 skip.txt；
        // display 带前导 '/'、按 Ordinal 排序（'.' < 'b'，a.md 在 sub/ 之前）。
        var deep = await FindAsync(tool, Args(pattern: "**/*.md", path: "/skills"));
        Assert.False(deep.IsError);
        Assert.Equal(
            "/skills/a.md\n/skills/sub/.hidden/c.md\n/skills/sub/b.md",
            TextOf(deep));

        // 无 '/' 的 pattern 只匹配末段文件名 → 同 3 条。
        var segment = await FindAsync(tool, Args(pattern: "*.md", path: "/skills"));
        Assert.False(segment.IsError);
        Assert.Equal(
            "/skills/a.md\n/skills/sub/.hidden/c.md\n/skills/sub/b.md",
            TextOf(segment));

        // 缺省 pattern（"*"）→ 全部 5 个文件（含 .gitignore 与 skip.txt；目录本身不列出）。
        var all = await FindAsync(tool, Args(path: "/skills"));
        Assert.False(all.IsError);
        Assert.Equal(
            "/skills/a.md\n/skills/sub/.gitignore\n/skills/sub/.hidden/c.md\n/skills/sub/b.md\n/skills/sub/skip.txt",
            TextOf(all));

        // 空串 pattern 同缺省。
        var emptyPattern = await FindAsync(tool, Args(pattern: string.Empty, path: "/skills"));
        Assert.False(emptyPattern.IsError);
        Assert.Equal(TextOf(all), TextOf(emptyPattern));

        // limit: 2 → 前 2 条 + 截断提示（\n[truncated: <shown> of <N> entries]）。
        var limited = await FindAsync(tool, Args(path: "/skills", limit: 2));
        Assert.False(limited.IsError);
        Assert.Equal(
            "/skills/a.md\n/skills/sub/.gitignore\n[truncated: 2 of 5 entries]",
            TextOf(limited));

        // limit <= 0 当 1000（不截断）。
        var zero = await FindAsync(tool, Args(path: "/skills", limit: 0));
        Assert.False(zero.IsError);
        Assert.Equal(TextOf(all), TextOf(zero));

        // 缺省 path = 根：三段全搜；未配置的 /lore 与尚未创建的 /work 不报错，结果与 path:"/skills" 等价。
        var root = await FindAsync(tool, Args(pattern: "**/*.md"));
        Assert.False(root.IsError);
        Assert.Equal(
            "/skills/a.md\n/skills/sub/.hidden/c.md\n/skills/sub/b.md",
            TextOf(root));

        // /work 段根物理目录不存在 → 空文本不报错（同 ls）；/work 子路径不存在 → not found。
        var work = await FindAsync(tool, Args(path: "/work"));
        Assert.False(work.IsError);
        Assert.Equal(string.Empty, TextOf(work));

        var missingWork = await FindAsync(tool, Args(path: "/work/sub"));
        Assert.True(missingWork.IsError);
        Assert.Equal("not found: /work/sub", TextOf(missingWork));

        // /skills/nope 不存在 → not found。
        var missing = await FindAsync(tool, Args(path: "/skills/nope"));
        Assert.True(missing.IsError);
        Assert.Equal("not found: /skills/nope", TextOf(missing));

        // 越界 → 统一可读错误。
        var outOfRoot = await FindAsync(tool, Args(path: "../../x"));
        Assert.True(outOfRoot.IsError);
        Assert.Equal(WorkspacePathResolver.OutOfRootMessage, TextOf(outOfRoot));
    }

    // 非根命中文件：只判该文件一个（不递归）；不匹配 pattern → 空文本（存在但不是 not found）。
    [Fact]
    public async Task find_single_file_target_matches_only_that_file()
    {
        using var ws = new TempWorkspace();
        var skills = Path.Combine(ws.Root, "skills");
        Directory.CreateDirectory(skills);
        WriteFile(skills, "a.md", "a");
        WriteFile(skills, "b.txt", "b");

        var tool = CreateTool(ws, ("skills", skills));

        var hit = await FindAsync(tool, Args(path: "/skills/a.md"));
        Assert.False(hit.IsError);
        Assert.Equal("/skills/a.md", TextOf(hit));

        // 命中文件但 pattern 不匹配 → 空文本（不是 not found）。
        var miss = await FindAsync(tool, Args(pattern: "*.txt", path: "/skills/a.md"));
        Assert.False(miss.IsError);
        Assert.Equal(string.Empty, TextOf(miss));
    }

    // 多根合并去重：按 Roots 声明序枚举，同一虚拟路径先到先得只出一条；结果按 display Ordinal 排序。
    [Fact]
    public async Task find_merges_multiple_roots_dedup_first_wins()
    {
        using var ws = new TempWorkspace();
        var rootA = Path.Combine(ws.Root, "mods", "a", "skills");
        var rootB = Path.Combine(ws.Root, "mods", "b", "skills");
        Directory.CreateDirectory(rootA);
        Directory.CreateDirectory(rootB);
        WriteFile(rootA, "a.md", "a");
        WriteFile(rootA, "b.md", "bA");
        WriteFile(rootB, "b.md", "bB");
        WriteFile(rootB, "c.md", "c");

        var tool = CreateTool(ws, ("skills", rootA), ("skills", rootB));

        var result = await FindAsync(tool, Args(pattern: "**/*.md", path: "/skills"));
        Assert.False(result.IsError);
        Assert.Equal("/skills/a.md\n/skills/b.md\n/skills/c.md", TextOf(result));
    }

    // 形状锁：Name / Parameters（无 required）/ SideEffect / ExecutionMode / PrepareArguments / ReconcileAsync 不覆写。
    [Fact]
    public async Task FindTool_shape_is_frozen()
    {
        using var ws = new TempWorkspace();
        var tool = CreateTool(ws);

        Assert.Equal("find", tool.Name);
        Assert.False(string.IsNullOrWhiteSpace(tool.Description));
        Assert.All(tool.Description, c => Assert.True(c >= 0x20 && c <= 0x7E, "Description must be English ASCII"));

        Assert.Equal(SideEffectKind.Idempotent, tool.SideEffect);
        Assert.Equal(ToolExecutionMode.Sequential, tool.ExecutionMode);
        Assert.Null(tool.PrepareArguments(null!));
        Assert.Null(tool.PrepareArguments(new JsonObject()));
        Assert.Equal(1000, FindTool.DefaultLimit);

        const string expectedSchema = @"{
          ""type"": ""object"",
          ""properties"": {
            ""pattern"": { ""type"": ""string"", ""description"": ""Glob pattern to match files against, e.g. *.md or **/*.cs (default: *)"" },
            ""path"": { ""type"": ""string"", ""description"": ""Directory or file to search under: /skills, /lore, /work or a subpath (default: /)"" },
            ""limit"": { ""type"": ""integer"", ""description"": ""Maximum number of entries to return (default: 1000)"" }
          },
          ""required"": []
        }";
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expectedSchema), tool.Parameters));

        var required = Assert.IsType<JsonArray>(tool.Parameters["required"]);
        Assert.Empty(required);

        // 不覆写 ReconcileAsync：类上没有声明（走 ITool 的 DIM → Unknown）。
        Assert.Null(typeof(FindTool).GetMethod(
            "ReconcileAsync",
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly));
        var reconcile = typeof(FindTool).GetMethod("ReconcileAsync");
        if (reconcile is not null)
        {
            Assert.Equal(typeof(ITool), reconcile.DeclaringType);
        }

        ITool asInterface = tool;
        var verdict = await asInterface.ReconcileAsync(
            new ToolInvocation("call-1", "input-1", "find", null),
            null!,
            CancellationToken.None);
        Assert.Equal(ReconcileVerdict.Unknown, verdict.Verdict);
        Assert.Null(verdict.Evidence);
    }

    private static FindTool CreateTool(TempWorkspace ws, params (string Prefix, string Directory)[] roots)
    {
        var resourceRoots = new ResourceRoot[roots.Length];
        for (var i = 0; i < roots.Length; i++)
        {
            resourceRoots[i] = new ResourceRoot(roots[i].Prefix, roots[i].Directory);
        }

        return new FindTool(new WorkspacePathResolver(ws.Root, "w1", resourceRoots));
    }

    private static JsonObject Args(string? pattern = null, string? path = null, int? limit = null)
    {
        var args = new JsonObject();
        if (pattern is not null)
        {
            args["pattern"] = pattern;
        }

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

    private static Task<AgentToolResult> FindAsync(FindTool tool, JsonObject args)
        => tool.ExecuteAsync(new ToolInvocation("call-1", "input-1", "find", args), null!, CancellationToken.None);

    private static string TextOf(AgentToolResult result)
        => Assert.IsType<TextContent>(Assert.Single(result.Content)).Text;

    private static void WriteFile(string directory, string relativePath, string content)
    {
        var full = Path.Combine(directory, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }
}
