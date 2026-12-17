using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Host.Assembly.BuiltinTools;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Tests;

/// <summary>P6 内置 <c>read</c> 工具测试（spec §4.4 / §9.1 T5–T9 + 形状锁）。</summary>
/// <remarks>
/// 真磁盘用 <see cref="TempWorkspace"/> + <c>skills/</c> 目录（配一个 <c>skills</c> 资源根）；
/// artifact 分支用进程内 <see cref="FakeArtifactStore"/>，不经虚拟根、不读盘。
/// </remarks>
public sealed class ReadToolTests : IDisposable
{
    private readonly TempWorkspace _ws = new();
    private readonly string _skills;
    private readonly FakeArtifactStore _artifacts = new();
    private readonly ReadTool _tool;

    public ReadToolTests()
    {
        _skills = Path.Combine(_ws.Root, "skills");
        Directory.CreateDirectory(_skills);
        var resolver = new WorkspacePathResolver(_ws.Root, "w1", new ResourceRoot[] { new("skills", _skills) });
        _tool = new ReadTool(resolver, _artifacts);
    }

    public void Dispose() => _ws.Dispose();

    // T5：文本读取、offset/limit 切片与续读提示、越界、not found、越界路径、缺 path。
    [Fact]
    public async Task read_text_offset_and_limit_and_beyond_end()
    {
        WriteSkill("a.md", "l1\nl2\nl3\nl4\nl5\n");

        // 尾随换行不算一行：5 行，行间用 '\n' 拼接、无尾随换行。
        var full = await ReadAsync(Args("/skills/a.md"));
        Assert.False(full.IsError);
        Assert.Equal("l1\nl2\nl3\nl4\nl5", TextOf(full));

        // 省略前导 '/' 等价。
        var relative = await ReadAsync(Args("skills/a.md"));
        Assert.False(relative.IsError);
        Assert.Equal("l1\nl2\nl3\nl4\nl5", TextOf(relative));

        // offset=2、limit=2：只给 l2/l3；还有 2 行（l4/l5），续读 offset=4。
        var sliced = await ReadAsync(Args("/skills/a.md", offset: 2, limit: 2));
        Assert.False(sliced.IsError);
        Assert.Equal("l2\nl3\n\n[2 more lines in file. Use offset=4 to continue.]", TextOf(sliced));

        // offset < 1 当 1；limit <= 0 不限。
        var normalized = await ReadAsync(Args("/skills/a.md", offset: 0, limit: 0));
        Assert.False(normalized.IsError);
        Assert.Equal("l1\nl2\nl3\nl4\nl5", TextOf(normalized));

        // 越界：1-indexed offset 超过总行数。
        var beyond = await ReadAsync(Args("/skills/a.md", offset: 99));
        Assert.True(beyond.IsError);
        Assert.Equal("Offset 99 is beyond end of file (5 lines total)", TextOf(beyond));

        // 空文件 total == 0 且 offset == 1 也走越界分支。
        WriteSkill("empty.md", "");
        var empty = await ReadAsync(Args("/skills/empty.md"));
        Assert.True(empty.IsError);
        Assert.Equal("Offset 1 is beyond end of file (0 lines total)", TextOf(empty));

        // 不存在 / 段根 / 三段之根 / 越界路径 / 缺 path。
        var missing = await ReadAsync(Args("/lore/none.md"));
        Assert.True(missing.IsError);
        Assert.Equal("not found: /lore/none.md", TextOf(missing));

        var segmentRoot = await ReadAsync(Args("/skills"));
        Assert.True(segmentRoot.IsError);
        Assert.Equal("not found: /skills", TextOf(segmentRoot));

        var root = await ReadAsync(Args("/"));
        Assert.True(root.IsError);
        Assert.Equal("not found: /", TextOf(root));

        var outOfRoot = await ReadAsync(Args("../../x"));
        Assert.True(outOfRoot.IsError);
        Assert.Equal(WorkspacePathResolver.OutOfRootMessage, TextOf(outOfRoot));

        var noPath = await ReadAsync(new JsonObject());
        Assert.True(noPath.IsError);
        Assert.Equal("path is required", TextOf(noPath));
    }

    // T6：图片按扩展名 + magic 判型，返回 [TextContent, ImageContent(base64)]，先于二进制判定（BMP 含 NUL）。
    [Fact]
    public async Task read_png_returns_image_content()
    {
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x01, 0x02, 0x03, 0x04 };
        WriteSkillBytes("x.png", png);

        var pngResult = await ReadAsync(Args("/skills/x.png"));
        Assert.False(pngResult.IsError);
        Assert.Equal(2, pngResult.Content.Count);
        Assert.Equal("Read image file [image/png]", Assert.IsType<TextContent>(pngResult.Content[0]).Text);
        var pngImage = Assert.IsType<ImageContent>(pngResult.Content[1]);
        Assert.Equal(Convert.ToBase64String(png), pngImage.Data);
        Assert.Equal("image/png", pngImage.MimeType);

        var cases = new (string Name, string Mime, byte[] Bytes)[]
        {
            ("a.jpg", "image/jpeg", new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46 }),
            ("a.jpeg", "image/jpeg", new byte[] { 0xFF, 0xD8, 0xFF, 0xE1, 0x00, 0x10 }),
            ("a.gif", "image/gif", Encoding.ASCII.GetBytes("GIF89a").Concat(new byte[] { 0x01, 0x00 }).ToArray()),
            ("a.webp", "image/webp", new byte[] { 0x52, 0x49, 0x46, 0x46, 0x10, 0x00, 0x00, 0x00, 0x57, 0x45, 0x42, 0x50, 0x56, 0x50 }),
            ("a.bmp", "image/bmp", new byte[] { 0x42, 0x4D, 0x00, 0x00, 0x00, 0x00 }),
        };

        foreach (var (name, mime, bytes) in cases)
        {
            WriteSkillBytes(name, bytes);
            var result = await ReadAsync(Args("/skills/" + name));
            Assert.False(result.IsError, name);
            Assert.Equal(2, result.Content.Count);
            Assert.Equal("Read image file [" + mime + "]", Assert.IsType<TextContent>(result.Content[0]).Text);
            var image = Assert.IsType<ImageContent>(result.Content[1]);
            Assert.Equal(Convert.ToBase64String(bytes), image.Data);
            Assert.Equal(mime, image.MimeType);
        }
    }

    // T7：二进制魔数（MZ / ZIP）/ 含 NUL 字节 → 可读错误，不当文本返回。
    [Fact]
    public async Task read_binary_magic_is_rejected()
    {
        WriteSkillBytes("x.exe", new byte[] { 0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00 });
        WriteSkillBytes("a.zip", new byte[] { 0x50, 0x4B, 0x03, 0x04, 0x14, 0x00 });
        WriteSkillBytes("nul.txt", new byte[] { (byte)'a', 0x00, (byte)'b' });

        foreach (var name in new[] { "x.exe", "a.zip", "nul.txt" })
        {
            var result = await ReadAsync(Args("/skills/" + name));
            Assert.True(result.IsError, name);
            Assert.Equal("binary file, not readable as text", TextOf(result));
        }
    }

    // T8：2000 行 / 50 KB 双限截断 + 续读提示；> 5 MB 图片 → 可读错误。
    [Fact]
    public async Task read_truncates_2001_lines_and_50kb_with_continuation_hint()
    {
        WriteSkill("big.txt", string.Join("\n", Enumerable.Repeat("x", 2001)) + "\n");
        var big = await ReadAsync(Args("/skills/big.txt"));
        Assert.False(big.IsError);
        var bigText = TextOf(big);
        Assert.Equal(
            string.Join("\n", Enumerable.Repeat("x", 2000))
                + "\n\n[truncated: 2000 of 2001 lines]\nUse offset=2001 to continue.",
            bigText);
        Assert.EndsWith("\n\n[truncated: 2000 of 2001 lines]\nUse offset=2001 to continue.", bigText);

        WriteSkill("fifty.txt", string.Join("\n", Enumerable.Repeat(new string('a', 1024), 60)) + "\n");
        var fifty = await ReadAsync(Args("/skills/fifty.txt"));
        Assert.False(fifty.IsError);
        var fiftyText = TextOf(fifty);
        Assert.Contains("[truncated: 50 of 60 lines]", fiftyText);
        Assert.Contains("Use offset=51 to continue.", fiftyText);
        Assert.EndsWith("\n\n[truncated: 50 of 60 lines]\nUse offset=51 to continue.", fiftyText);

        var huge = new byte[5 * 1024 * 1024 + 1];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(huge, 0);
        WriteSkillBytes("huge.png", huge);

        var image = await ReadAsync(Args("/skills/huge.png"));
        Assert.True(image.IsError);
        Assert.Equal("image exceeds 5 MB provider limit", TextOf(image));
    }

    // T9：artifact:// 绕过虚拟根，走同一套切片 / 双限截断；未知 id → artifact not found or evicted: <id>。
    [Fact]
    public async Task read_artifact_protocol_bypasses_virtual_root_and_truncates()
    {
        _artifacts.Put("abc123", new[] { "a1", "a2", "a3" });
        _artifacts.Put("../outside", new[] { "escaped" });
        _artifacts.Put("big", Enumerable.Repeat("y", 2001));

        var full = await ReadAsync(Args("artifact://abc123"));
        Assert.False(full.IsError);
        Assert.Equal("a1\na2\na3", TextOf(full));

        var sliced = await ReadAsync(Args("artifact://abc123", offset: 2, limit: 1));
        Assert.False(sliced.IsError);
        Assert.Equal("a2\n\n[1 more lines in file. Use offset=3 to continue.]", TextOf(sliced));

        var missing = await ReadAsync(Args("artifact://missing"));
        Assert.True(missing.IsError);
        Assert.Equal("artifact not found or evicted: missing", TextOf(missing));

        // 含 '..' 的 id 不进虚拟根校验（协议分支先判，直接查仓库）。
        var escaped = await ReadAsync(Args("artifact://../outside"));
        Assert.False(escaped.IsError);
        Assert.Equal("escaped", TextOf(escaped));

        // 与文本同口径的越界校验。
        var beyond = await ReadAsync(Args("artifact://abc123", offset: 9));
        Assert.True(beyond.IsError);
        Assert.Equal("Offset 9 is beyond end of file (3 lines total)", TextOf(beyond));

        // 2000 行上限同样生效。
        var big = await ReadAsync(Args("artifact://big"));
        Assert.False(big.IsError);
        Assert.EndsWith(
            "\n\n[truncated: 2000 of 2001 lines]\nUse offset=2001 to continue.",
            TextOf(big));
    }

    // 形状锁：Name / Description / Parameters / SideEffect / ExecutionMode / PrepareArguments / ReconcileAsync 不覆写。
    [Fact]
    public async Task ReadTool_shape_is_frozen()
    {
        Assert.Equal("read", _tool.Name);
        Assert.False(string.IsNullOrWhiteSpace(_tool.Description));
        Assert.All(_tool.Description, c => Assert.True(c >= 0x20 && c <= 0x7E, "Description must be English ASCII"));

        Assert.Equal(SideEffectKind.Idempotent, _tool.SideEffect);
        Assert.Equal(ToolExecutionMode.Sequential, _tool.ExecutionMode);
        Assert.Null(_tool.PrepareArguments(null!));
        Assert.Null(_tool.PrepareArguments(new JsonObject()));

        const string expectedSchema = @"{
          ""type"": ""object"",
          ""properties"": {
            ""path"": { ""type"": ""string"", ""description"": ""Path to read: /skills/..., /lore/..., /work/... or artifact://<id>"" },
            ""offset"": { ""type"": ""integer"", ""description"": ""Line number to start reading from (1-indexed)"" },
            ""limit"": { ""type"": ""integer"", ""description"": ""Maximum number of lines to read"" }
          },
          ""required"": [""path""]
        }";
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expectedSchema), _tool.Parameters));

        var required = Assert.IsType<JsonArray>(_tool.Parameters["required"]);
        Assert.Contains("path", required.Select(n => n!.GetValue<string>()));

        // 不覆写 ReconcileAsync：类上没有声明（走 ITool 的 DIM → Unknown）。
        Assert.Null(typeof(ReadTool).GetMethod(
            "ReconcileAsync",
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly));
        var reconcile = typeof(ReadTool).GetMethod("ReconcileAsync");
        if (reconcile is not null)
        {
            Assert.Equal(typeof(ITool), reconcile.DeclaringType);
        }

        ITool asInterface = _tool;
        var verdict = await asInterface.ReconcileAsync(
            new ToolInvocation("call-1", "input-1", "read", null),
            null!,
            CancellationToken.None);
        Assert.Equal(ReconcileVerdict.Unknown, verdict.Verdict);
        Assert.Null(verdict.Evidence);
    }

    private static JsonObject Args(string? path, int? offset = null, int? limit = null)
    {
        var args = new JsonObject();
        if (path is not null)
        {
            args["path"] = path;
        }

        if (offset is not null)
        {
            args["offset"] = offset.Value;
        }

        if (limit is not null)
        {
            args["limit"] = limit.Value;
        }

        return args;
    }

    private Task<AgentToolResult> ReadAsync(JsonObject args)
        => _tool.ExecuteAsync(new ToolInvocation("call-1", "input-1", "read", args), null!, CancellationToken.None);

    private static string TextOf(AgentToolResult result)
        => Assert.IsType<TextContent>(Assert.Single(result.Content)).Text;

    private string WriteSkill(string relativePath, string content)
    {
        var full = Path.Combine(_skills, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return full;
    }

    private void WriteSkillBytes(string relativePath, byte[] bytes)
    {
        var full = Path.Combine(_skills, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, bytes);
    }

    /// <summary>进程内假 artifact 仓库：字典 id → 行列表。</summary>
    /// <remarks><see cref="ReadAsync"/> 的 offset / limit 口径与 <c>ArtifactStore.ReadCore</c> 一致：offset = 跳过行数（0 起），limit ≤ 0 = 不限。</remarks>
    private sealed class FakeArtifactStore : IArtifactStore
    {
        private readonly Dictionary<string, List<string>> _lines = new(StringComparer.Ordinal);

        internal void Put(string id, IEnumerable<string> lines) => _lines[id] = lines.ToList();

        public string Store(IReadOnlyList<ContentBlock> content, string toolName)
            => throw new NotSupportedException("read tests never store artifacts");

        public ArtifactMeta? TryGetMeta(string artifactId)
            => _lines.ContainsKey(artifactId) ? new ArtifactMeta(artifactId, 0, 0, 0, "read") : null;

        public async IAsyncEnumerable<string> ReadAsync(
            string artifactId,
            int offset,
            int limit,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            if (!_lines.TryGetValue(artifactId, out var lines))
            {
                yield break;
            }

            var skip = offset < 0 ? 0 : offset;
            var taken = 0;
            for (var i = skip; i < lines.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (limit > 0 && taken >= limit)
                {
                    yield break;
                }

                taken++;
                yield return lines[i];
            }
        }
    }
}
