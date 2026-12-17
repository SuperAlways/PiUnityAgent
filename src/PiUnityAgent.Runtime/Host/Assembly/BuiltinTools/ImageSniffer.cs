using System;
using System.IO;

namespace PiUnityAgent.Runtime.Host.Assembly.BuiltinTools;

/// <summary>内置文件工具的图片 / 二进制嗅探（P6 spec §4.3）：<c>read</c> 的图片 MIME 判定与二进制跳过判定。</summary>
internal static class ImageSniffer
{
    /// <summary>图片可被 <c>read</c> 作为图片块返回的最大字节数（5 MB provider 上限）。</summary>
    internal const long MaxImageBytes = 5 * 1024 * 1024;

    private static readonly byte[] PngMagic = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
    private static readonly byte[] JpegMagic = { 0xFF, 0xD8, 0xFF };
    private static readonly byte[] Gif87Magic = { 0x47, 0x49, 0x46, 0x38, 0x37, 0x61 };
    private static readonly byte[] Gif89Magic = { 0x47, 0x49, 0x46, 0x38, 0x39, 0x61 };
    private static readonly byte[] RiffMagic = { 0x52, 0x49, 0x46, 0x46 };
    private static readonly byte[] WebpMagic = { 0x57, 0x45, 0x42, 0x50 };
    private static readonly byte[] BmpMagic = { 0x42, 0x4D };
    private static readonly byte[] MzMagic = { 0x4D, 0x5A };
    private static readonly byte[] ZipMagic = { 0x50, 0x4B, 0x03, 0x04 };
    private static readonly byte[] PdfMagic = { 0x25, 0x50, 0x44, 0x46 };

    /// <summary>扩展名与 magic 双匹配才返回图片 MIME；任一不符 / 空值 → <c>null</c>。</summary>
    /// <remarks>支持 <c>.png</c> / <c>.jpg</c> / <c>.jpeg</c> / <c>.gif</c> / <c>.webp</c> / <c>.bmp</c>（忽略大小写）。</remarks>
    internal static string? SniffImageMime(string path, byte[] bytes)
    {
        if (path is null || bytes is null)
        {
            return null;
        }

        var extension = Path.GetExtension(path);
        if (string.Equals(extension, ".png", StringComparison.OrdinalIgnoreCase))
        {
            return HasPrefix(bytes, PngMagic) ? "image/png" : null;
        }

        if (string.Equals(extension, ".jpg", StringComparison.OrdinalIgnoreCase)
            || string.Equals(extension, ".jpeg", StringComparison.OrdinalIgnoreCase))
        {
            return HasPrefix(bytes, JpegMagic) ? "image/jpeg" : null;
        }

        if (string.Equals(extension, ".gif", StringComparison.OrdinalIgnoreCase))
        {
            return HasPrefix(bytes, Gif87Magic) || HasPrefix(bytes, Gif89Magic) ? "image/gif" : null;
        }

        if (string.Equals(extension, ".webp", StringComparison.OrdinalIgnoreCase))
        {
            return bytes.Length >= 12 && HasPrefix(bytes, RiffMagic) && HasAt(bytes, 8, WebpMagic) ? "image/webp" : null;
        }

        if (string.Equals(extension, ".bmp", StringComparison.OrdinalIgnoreCase))
        {
            return HasPrefix(bytes, BmpMagic) ? "image/bmp" : null;
        }

        return null;
    }

    /// <summary>像二进制则 <c>true</c>：魔数命中 <c>MZ</c>（exe/dll）/ <c>PK\x03\x04</c>（zip）/ <c>%PDF</c>，或内容含 <c>\0</c> 字节；否则 <c>false</c>。</summary>
    internal static bool LooksBinary(byte[] bytes)
    {
        if (bytes is null || bytes.Length == 0)
        {
            return false;
        }

        if (HasPrefix(bytes, MzMagic) || HasPrefix(bytes, ZipMagic) || HasPrefix(bytes, PdfMagic))
        {
            return true;
        }

        return Array.IndexOf(bytes, (byte)0) >= 0;
    }

    private static bool HasPrefix(byte[] bytes, byte[] prefix) => HasAt(bytes, 0, prefix);

    private static bool HasAt(byte[] bytes, int offset, byte[] expected)
    {
        if (bytes.Length < offset + expected.Length)
        {
            return false;
        }

        for (var i = 0; i < expected.Length; i++)
        {
            if (bytes[offset + i] != expected[i])
            {
                return false;
            }
        }

        return true;
    }
}
