using System;
using System.IO;

namespace PiUnityAgent.Runtime.Tests;

/// <summary>P6 测试用真磁盘临时工作区根：<c>%TEMP%/pua-p6-&lt;guid:N&gt;</c>，<see cref="Dispose"/> 递归清理。</summary>
/// <remarks>每个用例一份独立目录，天然隔离并发；清理失败（文件占用等）忽略，不掩盖测试结果。</remarks>
public sealed class TempWorkspace : IDisposable
{
    /// <summary>临时目录的绝对路径（构造时已创建）。</summary>
    public string Root { get; }

    public TempWorkspace()
    {
        Root = Path.Combine(Path.GetTempPath(), "pua-p6-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
        catch
        {
            // 临时目录清理失败不影响测试结果。
        }
    }
}
