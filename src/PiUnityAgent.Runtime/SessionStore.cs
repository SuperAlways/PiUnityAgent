using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PiUnityAgent.Runtime;

/// <summary>
/// JSONL 存储：追加写、整文件读。
/// <para>
/// **为什么追加是安全的**（`28` §四）：崩溃只会留下半行，而半行可以在读时跳过——
/// 原子性在文件格式层面解决，不需要 <c>File.Replace</c>。
/// </para>
/// </summary>
public sealed class SessionStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    private readonly string _path;
    private readonly object _gate = new();

    public SessionStore(string path) => _path = path;

    public string Path => _path;

    public bool Exists => File.Exists(_path);

    /// <summary>追加一条。目录不存在就建。</summary>
    public void Append(SessionEntry entry)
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
    public IReadOnlyList<SessionEntry> LoadAll()
    {
        if (!File.Exists(_path)) return Array.Empty<SessionEntry>();

        string[] lines;
        lock (_gate) lines = File.ReadAllLines(_path);

        var list = new List<SessionEntry>(lines.Length);
        var skipped = 0;
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                var entry = JsonSerializer.Deserialize<SessionEntry>(line, Json);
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
