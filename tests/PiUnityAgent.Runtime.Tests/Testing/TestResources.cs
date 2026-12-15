using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Tests;

/// <summary>临时资源根：一个进程唯一临时目录 + 写文件 + 构造 IResourceSource。Dispose 删目录。</summary>
internal sealed class TestResources : IDisposable
{
    internal TestResources()
    {
        Root = Path.Combine(Path.GetTempPath(), "piunity-p56-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    internal string Root { get; }

    internal string Dir(string prefix) => Path.Combine(Root, prefix);

    internal string Write(string relativePath, string content)
    {
        var full = Path.Combine(Root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, new UTF8Encoding(false));
        return full;
    }

    internal IResourceSource Source(params string[] prefixes)
    {
        var roots = new ResourceRoot[prefixes.Length];
        for (var i = 0; i < prefixes.Length; i++) roots[i] = new ResourceRoot(prefixes[i], Dir(prefixes[i]));
        return new SimpleSource(roots);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed class SimpleSource : IResourceSource
    {
        internal SimpleSource(IReadOnlyList<ResourceRoot> roots) => Roots = roots;
        public IReadOnlyList<ResourceRoot> Roots { get; }
    }
}
