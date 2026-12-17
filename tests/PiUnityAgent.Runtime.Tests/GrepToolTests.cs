using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Host.Assembly.BuiltinTools;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Tests;

/// <summary>P6 内置 <c>grep</c> 工具测试（spec §4.6 / §9.1 T11–T12 + 形状锁）。</summary>
/// <remarks>
/// 真磁盘用 <see cref="TempWorkspace"/>：<c>skills/</c> 下放文件，配一个 <c>skills</c> 资源根；
/// <c>path</c> 缺省时搜根（三段），<c>/lore</c> 未配置根、<c>/work</c> 物理目录不存在 → 只剩 <c>skills</c> 参与。
/// </remarks>
public sealed class GrepToolTests
{
    // T11：正则 / literal / ignoreCase / glob / context / limit / 行截 500 / 跳二进制 + 错误路径。
    [Fact]
    public async Task grep_supports_regex_literal_ignorecase_glob_context_limit_and_skips_binary()
    {
        using var ws = new TempWorkspace();
        var skills = Path.Combine(ws.Root, "skills");
        Directory.CreateDirectory(skills);
        WriteFile(skills, "a.md", "Alpha\nbeta alpha\nGamma\n");
        WriteFile(skills, "b.txt", "alpha in txt\n");
        File.WriteAllBytes(Path.Combine(skills, "x.bin"), new byte[] { 0x4D, 0x5A, 0x00, 0x61, 0x6C, 0x70, 0x68, 0x61 });
        var longLine = new string('a', 600) + "needle";
        WriteFile(skills, "long.txt", longLine);

        var tool = CreateTool(ws, ("skills", skills));

        // 默认区分大小写：只命中 a.md:2 与 b.txt:1；x.bin（MZ 魔数）被跳；long.txt 无 alpha。
        var basic = await GrepAsync(tool, Args("alpha", path: "/skills"));
        Assert.False(basic.IsError);
        Assert.Equal("/skills/a.md:2: beta alpha\n/skills/b.txt:1: alpha in txt", TextOf(basic));

        // ignoreCase:true（path 缺省 = 根）：a.md 两条 + b.txt 一条。
        var ignoreCase = await GrepAsync(tool, Args("alpha", ignoreCase: true));
        Assert.False(ignoreCase.IsError);
        Assert.Equal(
            "/skills/a.md:1: Alpha\n/skills/a.md:2: beta alpha\n/skills/b.txt:1: alpha in txt",
            TextOf(ignoreCase));

        // literal:true：反斜杠无关的字面量 "a.*a" 无命中 → 空文本。
        var literal = await GrepAsync(tool, Args("a.*a", literal: true));
        Assert.False(literal.IsError);
        Assert.Equal(string.Empty, TextOf(literal));

        // 正则：单文件搜索，"(a|b)eta" 命中第 2 行。
        var singleFile = await GrepAsync(tool, Args("(a|b)eta", path: "/skills/a.md"));
        Assert.False(singleFile.IsError);
        Assert.Equal("/skills/a.md:2: beta alpha", TextOf(singleFile));

        // glob:"*.md" 只搜 a.md（默认区分大小写 → 仅第 2 行）；加 ignoreCase 后 a.md 两条都出。
        var glob = await GrepAsync(tool, Args("alpha", glob: "*.md"));
        Assert.False(glob.IsError);
        Assert.Equal("/skills/a.md:2: beta alpha", TextOf(glob));

        var globBoth = await GrepAsync(tool, Args("alpha", glob: "*.md", ignoreCase: true));
        Assert.False(globBoth.IsError);
        Assert.Equal("/skills/a.md:1: Alpha\n/skills/a.md:2: beta alpha", TextOf(globBoth));

        // context:1：match 前后各 1 行，context 行用 "-<lineNo>- " 格式，match 行仍用 ":"。
        var context = await GrepAsync(tool, Args("alpha", path: "/skills/a.md", context: 1));
        Assert.False(context.IsError);
        Assert.Equal(
            "/skills/a.md-1- Alpha\n/skills/a.md:2: beta alpha\n/skills/a.md-3- Gamma",
            TextOf(context));

        // limit:1：只出 1 条 match，尾部追加提示（达到 limit 即追加，不区分是否还有更多）。
        var limited = await GrepAsync(tool, Args("alpha", path: "/skills", limit: 1));
        Assert.False(limited.IsError);
        Assert.Equal("/skills/a.md:2: beta alpha\n[1 matches limit reached]", TextOf(limited));

        // 行截断：600 个 'a' + "needle" 的一行截到恰 500 字符（前 500 字符）。
        var longHit = await GrepAsync(tool, Args("needle", path: "/skills/long.txt"));
        Assert.False(longHit.IsError);
        var expectedPrefix = "/skills/long.txt:1: ";
        var longText = TextOf(longHit);
        Assert.StartsWith(expectedPrefix, longText);
        var shownLine = longText.Substring(expectedPrefix.Length);
        Assert.Equal(500, shownLine.Length);
        Assert.Equal(longLine.Substring(0, 500), shownLine);

        // 错误路径：缺 pattern / 坏正则 / 越界。
        var noPattern = await GrepAsync(tool, new JsonObject());
        Assert.True(noPattern.IsError);
        Assert.Equal("pattern is required", TextOf(noPattern));

        var badPattern = await GrepAsync(tool, Args("("));
        Assert.True(badPattern.IsError);
        Assert.StartsWith("invalid pattern: ", TextOf(badPattern));

        var outOfRoot = await GrepAsync(tool, Args("alpha", path: "../../x"));
        Assert.True(outOfRoot.IsError);
        Assert.Equal(WorkspacePathResolver.OutOfRootMessage, TextOf(outOfRoot));
    }

    // T12：灾难性回溯 pattern 在 1s 超时后返回可读错误（不卡住）。
    [Fact]
    public async Task grep_pattern_that_times_out_returns_readable_error_within_1s()
    {
        using var ws = new TempWorkspace();
        var skills = Path.Combine(ws.Root, "skills");
        Directory.CreateDirectory(skills);

        // 单行 4000 个 'a' + '!'：实测 .NET 10 下 (a+)+$ 在 1s 超时前回溯不完，稳定触发超时。
        WriteFile(skills, "cat.txt", new string('a', 4000) + "!");
        var tool = CreateTool(ws, ("skills", skills));

        var stopwatch = Stopwatch.StartNew();
        var result = await GrepAsync(tool, Args("(a+)+$", path: "/skills/cat.txt"));
        stopwatch.Stop();

        Assert.True(result.IsError);
        Assert.Equal("pattern timed out after 1s; try a simpler pattern", TextOf(result));
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), "elapsed: " + stopwatch.Elapsed);
    }

    // 形状锁：Name / Parameters（required: pattern）/ SideEffect / ExecutionMode / PrepareArguments / ReconcileAsync 不覆写。
    [Fact]
    public async Task GrepTool_shape_is_frozen()
    {
        using var ws = new TempWorkspace();
        var tool = CreateTool(ws);

        Assert.Equal("grep", tool.Name);
        Assert.False(string.IsNullOrWhiteSpace(tool.Description));
        Assert.All(tool.Description, c => Assert.True(c >= 0x20 && c <= 0x7E, "Description must be English ASCII"));

        Assert.Equal(SideEffectKind.Idempotent, tool.SideEffect);
        Assert.Equal(ToolExecutionMode.Sequential, tool.ExecutionMode);
        Assert.Null(tool.PrepareArguments(null!));
        Assert.Null(tool.PrepareArguments(new JsonObject()));

        const string expectedSchema = @"{
          ""type"": ""object"",
          ""properties"": {
            ""pattern"": { ""type"": ""string"", ""description"": ""Regular expression (or literal string when literal is true) to search for"" },
            ""path"": { ""type"": ""string"", ""description"": ""File or directory to search: /skills, /lore, /work or a subpath (default: /)"" },
            ""glob"": { ""type"": ""string"", ""description"": ""Glob pattern to filter files (e.g. *.md, **/*.cs)"" },
            ""ignoreCase"": { ""type"": ""boolean"", ""description"": ""Case-insensitive search (default: false)"" },
            ""literal"": { ""type"": ""boolean"", ""description"": ""Treat pattern as a literal string instead of a regular expression (default: false)"" },
            ""context"": { ""type"": ""integer"", ""description"": ""Number of lines of context before and after each match (default: 0)"" },
            ""limit"": { ""type"": ""integer"", ""description"": ""Maximum number of matches to return (default: 100)"" }
          },
          ""required"": [""pattern""]
        }";
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expectedSchema), tool.Parameters));

        var required = Assert.IsType<JsonArray>(tool.Parameters["required"]);
        Assert.Contains("pattern", required.Select(n => n!.GetValue<string>()));

        // 不覆写 ReconcileAsync：类上没有声明（走 ITool 的 DIM → Unknown）。
        Assert.Null(typeof(GrepTool).GetMethod(
            "ReconcileAsync",
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly));
        var reconcile = typeof(GrepTool).GetMethod("ReconcileAsync");
        if (reconcile is not null)
        {
            Assert.Equal(typeof(ITool), reconcile.DeclaringType);
        }

        ITool asInterface = tool;
        var verdict = await asInterface.ReconcileAsync(
            new ToolInvocation("call-1", "input-1", "grep", null),
            null!,
            CancellationToken.None);
        Assert.Equal(ReconcileVerdict.Unknown, verdict.Verdict);
        Assert.Null(verdict.Evidence);
    }

    private static GrepTool CreateTool(TempWorkspace ws, params (string Prefix, string Directory)[] roots)
    {
        var resourceRoots = new ResourceRoot[roots.Length];
        for (var i = 0; i < roots.Length; i++)
        {
            resourceRoots[i] = new ResourceRoot(roots[i].Prefix, roots[i].Directory);
        }

        return new GrepTool(new WorkspacePathResolver(ws.Root, "w1", resourceRoots));
    }

    private static JsonObject Args(
        string? pattern = null,
        string? path = null,
        string? glob = null,
        bool? ignoreCase = null,
        bool? literal = null,
        int? context = null,
        int? limit = null)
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

        if (glob is not null)
        {
            args["glob"] = glob;
        }

        if (ignoreCase is not null)
        {
            args["ignoreCase"] = ignoreCase.Value;
        }

        if (literal is not null)
        {
            args["literal"] = literal.Value;
        }

        if (context is not null)
        {
            args["context"] = context.Value;
        }

        if (limit is not null)
        {
            args["limit"] = limit.Value;
        }

        return args;
    }

    private static Task<AgentToolResult> GrepAsync(GrepTool tool, JsonObject args)
        => tool.ExecuteAsync(new ToolInvocation("call-1", "input-1", "grep", args), null!, CancellationToken.None);

    private static string TextOf(AgentToolResult result)
        => Assert.IsType<TextContent>(Assert.Single(result.Content)).Text;

    private static void WriteFile(string directory, string relativePath, string content)
    {
        var full = Path.Combine(directory, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }
}
