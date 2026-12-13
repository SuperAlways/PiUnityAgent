using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using PiUnityAgent.Runtime.Probe.Entries;

namespace PiUnityAgent.Runtime.Probe;

/// <summary>
/// JSONL 存储：追加写、整文件读。
/// <para>
/// **为什么追加是安全的**（`28` §四）：崩溃只会留下半行，而半行可以在读时跳过——
/// 原子性在文件格式层面解决，不需要 <c>File.Replace</c>。
/// </para>
/// </summary>
public sealed class SessionStore
{
    // **⚠️ 不能设 `DefaultIgnoreCondition = WhenWritingNull`**（薄切片踩过）：
    // `SessionEntry.ParentId` 是 `required string?`——被省略后反序列化直接失败
    // （`JsonException: required property missing`）。
    // 与 pi 一致：**TS 恒写 `parentId`**（Pi.NET 的注释也是这么说的）。
    // 真正可选的字段各自带 `[JsonIgnore(Condition = WhenWritingNull)]`，不受影响。
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = false,
    };

    private readonly string _path;
    private readonly object _gate = new();

    public SessionStore(string path) => _path = path;

    /// <summary>
    /// 8 位 hex id（`20` §2.1）：随机 + 碰撞重试，session 内唯一。
    /// **不加 <c>seq</c>**——文件物理顺序就是顺序（`20` §5.2）。
    /// </summary>
    public static string NewId(HashSet<string> existing)
    {
        for (var i = 0; i < 100; i++)
        {
            // netstandard2.1 的三处限制：
            // ① GetBytes 是【实例】方法（静态版是 .NET 6+）
            // ② 返回 void，不是 byte[]（.NET Core 2.0+ 才返回数组）
            // ③ 没有 Convert.ToHexString（.NET 5+）
            var bytes = new byte[4];
            using (var rng = System.Security.Cryptography.RandomNumberGenerator.Create())
                rng.GetBytes(bytes);
            var id = string.Concat(bytes.Select(b => b.ToString("x2")));
            if (existing.Add(id)) return id;
        }
        return Guid.NewGuid().ToString("N");   // 兜底
    }

    public string Path => _path;

    public bool Exists => File.Exists(_path);

    /// <summary>追加一条。目录不存在就建。</summary>
    public void Append(FileEntry entry)
    {
        var json = JsonSerializer.Serialize(entry, Json);
        var dir = System.IO.Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        lock (_gate) File.AppendAllText(_path, json + "\n");
    }

    /// <summary>
    /// 读全部。**跳过坏行**（崩溃留下的半行）。
    /// 薄切片用整文件读——正式版要分页 + 冷归档（`TODO` #22）。
    /// </summary>
    public IReadOnlyList<FileEntry> LoadAll()
    {
        if (!File.Exists(_path)) return Array.Empty<SessionEntry>();

        string[] lines;
        lock (_gate) lines = File.ReadAllLines(_path);

        var list = new List<FileEntry>(lines.Length);
        var skipped = 0;
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                var entry = JsonSerializer.Deserialize<FileEntry>(line, Json);
                if (entry is not null) list.Add(entry);
            }
            catch (JsonException)
            {
                // 崩溃留下的半行——这正是 JSONL 相对 JSON 的优势
                skipped++;
            }
        }

        if (skipped > 0)
            Console.WriteLine($"[store] skipped {skipped} malformed line(s) in {_path}");

        return list;
    }
}
