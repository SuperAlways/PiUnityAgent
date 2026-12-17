using System.Text;
using PiUnityAgent.Runtime.Host.Assembly.BuiltinTools;

namespace PiUnityAgent.Runtime.Tests;

/// <summary>P6 内置工具共通件纯函数测试：<see cref="Truncate"/>、<see cref="GlobMatcher"/>、<see cref="ImageSniffer"/>（spec §4.3）。</summary>
public sealed class BuiltinToolHelpersTests
{
    // Head：行数上限 2000 先截；空输入安全。
    [Fact]
    public void Truncate_Head_caps_at_2000_lines()
    {
        Assert.Equal(2000, Truncate.MaxReadLines);
        Assert.Equal(50 * 1024, Truncate.MaxReadBytes);
        Assert.Equal(500, Truncate.MaxLineChars);

        var lines = Enumerable.Repeat("x", 3000).ToList();
        var head = Truncate.Head(lines);

        Assert.Equal(2000, head.ShownLines);
        Assert.True(head.Truncated);
        Assert.Equal(2000, head.Text.Split('\n').Length);
        Assert.Equal(2000, head.Text.Count(c => c == '\n') + 1);

        // 空输入：无行、未截断、空文本。
        var empty = Truncate.Head(Array.Empty<string>());
        Assert.Equal(string.Empty, empty.Text);
        Assert.Equal(0, empty.ShownLines);
        Assert.False(empty.Truncated);
    }

    // Head：50 KB 上限先于 2000 行到达；50×1024 = 51200 恰等于上限 → 收满 50 行；
    // 超限行整行不纳入，且其后即使有更小行也不再纳入。
    [Fact]
    public void Truncate_Head_caps_at_50KB_before_2000_lines()
    {
        var sixty = Enumerable.Repeat(new string('a', 1024), 60).ToList();
        var head = Truncate.Head(sixty);

        Assert.Equal(50, head.ShownLines);
        Assert.True(head.Truncated);
        Assert.Equal(50 * 1024 + 49, head.Text.Length);
        Assert.Equal(50, head.Text.Split('\n').Length);

        // 第 50 行换成 2 KB（49×1024 + 2048 > 51200）：该行不纳入，其后的短行也不纳入。
        var replaced = new List<string>();
        for (var i = 0; i < 49; i++)
        {
            replaced.Add(new string('a', 1024));
        }

        replaced.Add(new string('b', 2048));
        replaced.Add("tail");
        var cut = Truncate.Head(replaced);

        Assert.Equal(49, cut.ShownLines);
        Assert.True(cut.Truncated);
        Assert.DoesNotContain('b', cut.Text);
        Assert.DoesNotContain("tail", cut.Text);

        // 50 行已满 50 KB 后再遇 2 KB 行：停在该行，后面能放下的短行也不纳入。
        var overflow = new List<string>(sixty.Take(50));
        overflow.Add(new string('b', 2048));
        overflow.Add("tail");
        var stopped = Truncate.Head(overflow);

        Assert.Equal(50, stopped.ShownLines);
        Assert.True(stopped.Truncated);
        Assert.DoesNotContain('b', stopped.Text);
        Assert.DoesNotContain("tail", stopped.Text);

        // 未达任一上限：不截断。
        var small = Truncate.Head(new[] { "one", "two" });
        Assert.Equal("one\ntwo", small.Text);
        Assert.Equal(2, small.ShownLines);
        Assert.False(small.Truncated);
    }

    // FormatSize：B / KB / MB 边界与 InvariantCulture 一位小数。
    [Fact]
    public void Truncate_FormatSize_uses_B_KB_MB()
    {
        Assert.Equal("0 B", Truncate.FormatSize(0));
        Assert.Equal("1023 B", Truncate.FormatSize(1023));
        Assert.Equal("1.0 KB", Truncate.FormatSize(1024));
        Assert.Equal("1.5 KB", Truncate.FormatSize(1536));
        Assert.Equal("1.0 MB", Truncate.FormatSize(1048576));
        Assert.Equal("1.5 MB", Truncate.FormatSize(1572864));
        Assert.Equal("300.0 KB", Truncate.FormatSize(300 * 1024));
    }

    // CutLine：超 500 字符截前 500（不附省略号）；未超原样。
    [Fact]
    public void Truncate_CutLine_cuts_at_500_chars()
    {
        var longLine = new string('z', 600);
        var cut = Truncate.CutLine(longLine);

        Assert.Equal(500, cut.Length);
        Assert.Equal(new string('z', 500), cut);
        Assert.Equal(new string('z', 500), Truncate.CutLine(longLine, 500));

        var shortLine = new string('y', 499);
        Assert.Equal(shortLine, Truncate.CutLine(shortLine));
        Assert.Equal(shortLine, Truncate.CutLine(shortLine, 500));

        Assert.Equal(string.Empty, Truncate.CutLine(string.Empty));
        Assert.Equal("abc", Truncate.CutLine("abcdef", 3));
    }

    // GlobMatcher：Pi 语义的 ** / * / ? / {a,b}；无 / 的 glob 按段名匹配；整串锚定、特殊字符转义。
    [Fact]
    public void GlobMatcher_matches_pi_semantics()
    {
        Assert.True(GlobMatcher.IsMatch("**/*.md", "SKILL.md"));
        Assert.True(GlobMatcher.IsMatch("**/*.md", "a/b/c.md"));
        Assert.False(GlobMatcher.IsMatch("**/*.md", "a/b/c.txt"));

        // 无 / 的 glob 只取 path 最后一段。
        Assert.True(GlobMatcher.IsMatch("*.md", "a/b.md"));
        Assert.False(GlobMatcher.IsMatch("*.md", "a/b.txt"));
        Assert.True(GlobMatcher.IsMatch("README.md", "README.md"));
        Assert.True(GlobMatcher.IsMatch("README.md", "sub/README.md"));
        Assert.False(GlobMatcher.IsMatch("README.md", "sub/OTHER.md"));

        Assert.False(GlobMatcher.IsMatch("a/*.md", "a/b/c.md"));
        Assert.True(GlobMatcher.IsMatch("a/*.md", "a/b.md"));
        Assert.True(GlobMatcher.IsMatch("a/?/c.md", "a/b/c.md"));
        Assert.False(GlobMatcher.IsMatch("a/?/c.md", "a/bb/c.md"));

        // {a,b} 逗号选项（含嵌套一层）。
        Assert.True(GlobMatcher.IsMatch("*.{ts,md}", "x.md"));
        Assert.True(GlobMatcher.IsMatch("*.{ts,md}", "x.ts"));
        Assert.False(GlobMatcher.IsMatch("*.{ts,md}", "x.js"));
        Assert.True(GlobMatcher.IsMatch("a/{b,*.{md,ts}}", "a/x.ts"));
        Assert.False(GlobMatcher.IsMatch("a/{b,*.{md,ts}}", "a/x.js"));

        // ** 可匹配零层。
        Assert.True(GlobMatcher.IsMatch("a/**/b.md", "a/b.md"));
        Assert.True(GlobMatcher.IsMatch("a/**/b.md", "a/x/y/b.md"));
        Assert.False(GlobMatcher.IsMatch("a/**/b.md", "a/x/y/c.md"));
        Assert.True(GlobMatcher.IsMatch("**/x", "x"));
        Assert.True(GlobMatcher.IsMatch("**/x", "a/b/x"));

        // 其余字符按字面转义；整串锚定。
        Assert.True(GlobMatcher.IsMatch("a.b.md", "a.b.md"));
        Assert.False(GlobMatcher.IsMatch("a.b.md", "axb.md"));
        Assert.True(GlobMatcher.IsMatch("file(1).md", "file(1).md"));
        Assert.True(GlobMatcher.IsMatch("a+b.md", "a+b.md"));
        Assert.False(GlobMatcher.IsMatch("a.md", "aXmd"));
        Assert.False(GlobMatcher.IsMatch("a/*.md", "x/a/b.md"));
    }

    // ImageSniffer：扩展名 + magic 双匹配才返回 mime；二进制魔数与 NUL 字节判定。
    [Fact]
    public void ImageSniffer_recognizes_images_and_binaries()
    {
        Assert.Equal(5 * 1024 * 1024, ImageSniffer.MaxImageBytes);

        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        Assert.Equal("image/png", ImageSniffer.SniffImageMime("x.png", png));
        Assert.Equal("image/png", ImageSniffer.SniffImageMime("dir/x.PNG", png));
        Assert.Null(ImageSniffer.SniffImageMime("x.txt", png));
        Assert.Null(ImageSniffer.SniffImageMime("x.jpg", png)); // 扩展名对但 magic 错（png 字节配 jpg 扩展名）。
        Assert.Null(ImageSniffer.SniffImageMime("x.png", new byte[] { 0x00, 0x01, 0x02 })); // 扩展名对但 magic 错。

        var jpg = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 };
        Assert.Equal("image/jpeg", ImageSniffer.SniffImageMime("x.JPG", jpg));
        Assert.Equal("image/jpeg", ImageSniffer.SniffImageMime("x.jpeg", jpg));

        Assert.Equal("image/gif", ImageSniffer.SniffImageMime("x.gif", Encoding.ASCII.GetBytes("GIF89a")));
        Assert.Equal("image/gif", ImageSniffer.SniffImageMime("x.gif", Encoding.ASCII.GetBytes("GIF87a")));

        var webp = new byte[] { 0x52, 0x49, 0x46, 0x46, 0x00, 0x00, 0x00, 0x00, 0x57, 0x45, 0x42, 0x50 };
        Assert.Equal("image/webp", ImageSniffer.SniffImageMime("x.webp", webp));
        Assert.Null(ImageSniffer.SniffImageMime("x.webp", new byte[] { 0x52, 0x49, 0x46, 0x46, 0x00, 0x00, 0x00, 0x00, 0x57, 0x41, 0x56, 0x45 }));

        Assert.Equal("image/bmp", ImageSniffer.SniffImageMime("x.bmp", new byte[] { 0x42, 0x4D, 0x00, 0x00 }));
        Assert.Null(ImageSniffer.SniffImageMime("x.png", Array.Empty<byte>()));

        // 空 / null 安全。
        Assert.Null(ImageSniffer.SniffImageMime(null!, png));
        Assert.Null(ImageSniffer.SniffImageMime("x.png", null!));
        Assert.False(ImageSniffer.LooksBinary(null!));
        Assert.False(ImageSniffer.LooksBinary(Array.Empty<byte>()));

        // LooksBinary：MZ / ZIP / PDF 魔数，或含 NUL 字节。
        Assert.True(ImageSniffer.LooksBinary(new byte[] { 0x4D, 0x5A, 0x90, 0x00 }));
        Assert.True(ImageSniffer.LooksBinary(new byte[] { 0x50, 0x4B, 0x03, 0x04, 0x14, 0x00 }));
        Assert.True(ImageSniffer.LooksBinary(Encoding.ASCII.GetBytes("%PDF-1.7\n")));
        Assert.False(ImageSniffer.LooksBinary(Encoding.ASCII.GetBytes("hello\n%PDF")));
        Assert.False(ImageSniffer.LooksBinary(Encoding.ASCII.GetBytes("hello\n")));
        Assert.True(ImageSniffer.LooksBinary(new byte[] { (byte)'a', 0x00, (byte)'b' }));

        // BMP 头自带 NUL 字节：非魔数命中也因 NUL 判二进制（图片分支由 SniffImageMime 先判，不走文本读）。
        Assert.True(ImageSniffer.LooksBinary(new byte[] { 0x42, 0x4D, 0x00, 0x00 }));
    }
}
