using System;
using System.IO;

namespace PiUnityAgent.Hosts.Tests.Testing;

/// <summary>定位仓库根目录（含 <c>src/PiUnityAgent.Runtime</c> 的目录）：从测试程序集输出目录向上走。</summary>
internal static class RepoRoot
{
    public static string Find()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, "src", "PiUnityAgent.Runtime")))
            {
                return directory.FullName;
            }
            directory = directory.Parent;
        }
        throw new InvalidOperationException(
            "找不到仓库根目录（含 src/PiUnityAgent.Runtime）：从 " + AppContext.BaseDirectory + " 向上未找到");
    }
}
