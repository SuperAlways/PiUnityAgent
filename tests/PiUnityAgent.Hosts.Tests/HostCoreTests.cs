using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Hosts.Net8;
using PiUnityAgent.Hosts.Tests.Testing;
using PiUnityAgent.Hosts.Unity;
using PiUnityAgent.Runtime.Host;
using UnityLlmTransport;
using Xunit;

namespace PiUnityAgent.Hosts.Tests;

/// <summary>T8 / T9 / T9b / T18 / T58：<see cref="HostCore"/> 组合四样、帧泵 Pump 顺序、Net8Host / UnityHost 纯核、WorldGeneration、无 UnityEngine 引用。</summary>
public class HostCoreTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static readonly Regex FileScopedNamespacePattern =
        new Regex(@"^\s*namespace\s+[^;{]+;\s*$", RegexOptions.CultureInvariant);

    [Fact]
    public async Task T8_HostCore_composes_four_capabilities_and_reads_world_generation()
    {
        using var temp = new TempRoot();
        var transport = new MockTransport(_ => new MockResponse());
        var host = new HostCore(temp.Root, transport, capture: ct => Task.FromResult<object?>("snap"));

        // 四样能力：类型正确且非空
        Assert.IsType<RootedFileStore>(host.Files);
        Assert.IsType<FetchLlmTransport>(host.Transport);
        Assert.NotNull(host.MainThread);
        Assert.NotNull(host.Snapshot);

        // Snapshot 透传委托结果
        Assert.Equal("snap", await host.Snapshot.CaptureAsync(Ct));

        // 不传 capture → 快照为 null
        var defaults = new HostCore(temp.Root, transport);
        Assert.NotNull(defaults.MainThread);
        Assert.NotNull(defaults.Snapshot);
        Assert.Null(await defaults.Snapshot.CaptureAsync(Ct));

        // 委托在取消时抛 OCE → 原样传播
        using var cts = new CancellationTokenSource();
        var cancelHost = new HostCore(temp.Root, transport, capture: ct =>
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult<object?>("value");
        });
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelHost.Snapshot.CaptureAsync(cts.Token));

        // WorldGeneration：默认 0；赋值后经 IWorldGenerationSource 读到新值；不强制单调
        var source = (IWorldGenerationSource)host;
        Assert.Equal(0, source.WorldGeneration);
        host.WorldGeneration = 7;
        Assert.Equal(7, source.WorldGeneration);
        Assert.Equal(7, host.WorldGeneration);
        host.WorldGeneration = -2;
        Assert.Equal(-2, source.WorldGeneration);

        // 构造校验：root 空 → ArgumentException，transport null → ArgumentNullException
        var rootEx = Assert.Throws<ArgumentException>(() => new HostCore("", transport));
        Assert.Equal("rootDirectory", rootEx.ParamName);
        var nullRootEx = Assert.Throws<ArgumentException>(() => new HostCore(null!, transport));
        Assert.Equal("rootDirectory", nullRootEx.ParamName);
        var transportEx = Assert.Throws<ArgumentNullException>(() => new HostCore(temp.Root, null!));
        Assert.Equal("transport", transportEx.ParamName);
    }

    [Fact]
    public async Task T9_Pump_drains_main_thread_queue_first_then_calls_pumps_in_registration_order()
    {
        using var temp = new TempRoot();
        // 主线程 id = -1：测试线程不是主线程 → InvokeAsync 只入队，等 Pump 里的 Drain()
        var mt = new QueueMainThread(-1);
        var host = new HostCore(temp.Root, new MockTransport(_ => new MockResponse()), mainThread: mt);
        Assert.Same(mt, host.MainThread);

        var order = new List<string>();
        var actionTask = mt.InvokeAsync(() =>
        {
            order.Add("action");
            return Task.CompletedTask;
        }, Ct);
        Assert.Equal(1, mt.PendingCount);
        Assert.Empty(order);

        var p1 = new RecordingPump("p1", order);
        var throwing = new ThrowingPump();
        var p2 = new RecordingPump("p2", order);

        host.RegisterFramePump(p1);
        host.RegisterFramePump(p1); // 同引重复注册去重
        host.RegisterFramePump(throwing);
        host.RegisterFramePump(p2);

        host.Pump();

        // ① 主线程队列动作先执行，② 泵按注册序调用，单个泵抛异常被吞掉、继续其余
        Assert.Equal(new[] { "action", "p1", "p2" }, order);
        Assert.Equal(0, mt.PendingCount);
        Assert.True(actionTask.IsCompletedSuccessfully);
        await actionTask;
        Assert.Single(p1.Ticks);
        Assert.True(p1.Ticks[0] > 0);
        Assert.Single(p2.Ticks);
        Assert.True(p2.Ticks[0] > 0);
        Assert.Equal(1, throwing.CallCount);

        // 重复注册没有导致重复调用：每次 Pump 每个泵恰好调用一次
        host.Pump();
        Assert.Equal(2, p1.Calls);
        Assert.Equal(2, p2.Calls);
        Assert.Equal(2, throwing.CallCount);
        Assert.All(p1.Ticks, t => Assert.True(t > 0));
        Assert.All(p2.Ticks, t => Assert.True(t > 0));

        // null → ArgumentNullException
        Assert.Throws<ArgumentNullException>(() => host.RegisterFramePump(null!));
        Assert.Throws<ArgumentNullException>(() => host.UnregisterFramePump(null!));

        // 注销不存在的泵 → no-op（不抛）
        host.UnregisterFramePump(new RecordingPump("unknown", order));

        // 注销 p1 后下一次 Pump 不再调 p1；重复注销同样 no-op
        order.Clear();
        p1.Ticks.Clear();
        p2.Ticks.Clear();
        var throwsBefore = throwing.CallCount;
        host.UnregisterFramePump(p1);
        host.UnregisterFramePump(p1);
        host.Pump();
        Assert.Equal(new[] { "p2" }, order);
        Assert.Empty(p1.Ticks);
        Assert.Single(p2.Ticks);
        Assert.Equal(throwsBefore + 1, throwing.CallCount);
    }

    [Fact]
    public async Task T9b_Net8Host_defaults_and_UnityHost_core()
    {
        using var temp = new TempRoot();

        // Net8Host：默认 HttpClientTransport，不触网即可构造
        var defaultHost = new Net8Host(temp.Root);
        Assert.IsType<RootedFileStore>(defaultHost.Files);
        Assert.IsType<FetchLlmTransport>(defaultHost.Transport);
        Assert.NotNull(defaultHost.MainThread);
        Assert.NotNull(defaultHost.Snapshot);
        Assert.Null(await defaultHost.Snapshot.CaptureAsync(Ct));
        defaultHost.Pump(); // 无泵、未发请求 → no-op 且不抛
        Assert.Equal(0, ((IWorldGenerationSource)defaultHost).WorldGeneration);
        defaultHost.WorldGeneration = 11;
        Assert.Equal(11, ((IWorldGenerationSource)defaultHost).WorldGeneration);

        // Net8Host 注入的 IStreamingHttpTransport 被组合进 Transport（请求真的经它发出）
        var mock = new MockTransport(_ => new MockResponse
        {
            StatusCode = 200,
            Headers = new TransportHeaders { ["content-type"] = "text/event-stream" },
            Chunks = new[] { new ReadOnlyMemory<byte>(Encoding.UTF8.GetBytes("data: {}\n\n")) },
        });
        var injectedHost = new Net8Host(temp.Root, transport: mock);
        Assert.IsType<FetchLlmTransport>(injectedHost.Transport);
        Assert.Empty(mock.Requests);
        var request = new FetchRequest(
            "POST",
            "https://example.test/v1/chat/completions",
            new FetchHeaders(),
            ReadOnlyMemory<byte>.Empty);
        await using (var response = await injectedHost.Transport.SendAsync(request, null, Ct))
        {
            Assert.Equal(200, response.StatusCode);
            Assert.Equal("text/event-stream", response.Headers["content-type"]);
        }
        Assert.Single(mock.Requests);
        Assert.Equal("https://example.test/v1/chat/completions", mock.Requests[0].Url);

        // UnityHost 纯核：persistentDataRoot + IStreamingHttpTransport 可构造
        var unityMock = new MockTransport(_ => new MockResponse());
        var unity = new UnityHost(temp.Root, unityMock);
        Assert.IsType<RootedFileStore>(unity.Files);
        Assert.IsType<FetchLlmTransport>(unity.Transport);
        Assert.NotNull(unity.MainThread);
        Assert.NotNull(unity.Snapshot);
        Assert.Null(await unity.Snapshot.CaptureAsync(Ct));
        unity.Pump();
        Assert.Throws<ArgumentException>(() => new UnityHost("", unityMock));
        Assert.Throws<ArgumentNullException>(() => new UnityHost(temp.Root, null!));

        // UnityHost.Pump() 行为同 HostCore：先主线程队列、后按序调泵
        var mt = new QueueMainThread(-1);
        var unityWithMt = new UnityHost(temp.Root, unityMock, mt);
        Assert.Same(mt, unityWithMt.MainThread);
        var order = new List<string>();
        var pump = new RecordingPump("u1", order);
        var actionTask = mt.InvokeAsync(() =>
        {
            order.Add("action");
            return Task.CompletedTask;
        }, Ct);
        unityWithMt.RegisterFramePump(pump);
        unityWithMt.Pump();
        Assert.Equal(new[] { "action", "u1" }, order);
        Assert.True(actionTask.IsCompletedSuccessfully);
        await actionTask;
        Assert.Single(pump.Ticks);
        Assert.True(pump.Ticks[0] > 0);

        unityWithMt.UnregisterFramePump(pump);
        order.Clear();
        unityWithMt.Pump();
        Assert.Empty(order);
    }

    [Fact]
    public void T21_HostCore_workspace_root_equals_rooted_file_store_root()
    {
        using var temp = new TempRoot();
        var transport = new MockTransport(_ => new MockResponse());
        var host = new HostCore(temp.Root, transport);

        Assert.Equal(((RootedFileStore)host.Files).RootDirectory, ((IWorkspaceRootSource)host).WorkspaceRoot);
        Assert.Equal(Path.GetFullPath(temp.Root), ((IWorkspaceRootSource)host).WorkspaceRoot);
    }

    [Fact]
    public void T58_runtime_hosts_and_net8_have_no_unityengine_reference()
    {
        var repoRoot = RepoRoot.Find();
        var scannedDirs = new[]
        {
            Path.Combine(repoRoot, "src", "PiUnityAgent.Runtime"),
            Path.Combine(repoRoot, "src", "PiUnityAgent.Hosts"),
            Path.Combine(repoRoot, "src", "PiUnityAgent.Hosts.Net8"),
        };

        var csFiles = 0;
        var csprojFiles = 0;
        foreach (var dir in scannedDirs)
        {
            Assert.True(Directory.Exists(dir), "缺少待扫描目录：" + dir);
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                if (IsBuildOutput(file, dir)) continue;
                var ext = Path.GetExtension(file);
                var isCs = string.Equals(ext, ".cs", StringComparison.OrdinalIgnoreCase);
                var isCsproj = string.Equals(ext, ".csproj", StringComparison.OrdinalIgnoreCase);
                if (!isCs && !isCsproj) continue;

                if (isCs) csFiles++; else csprojFiles++;
                var text = File.ReadAllText(file);
                // 注释里可以提到 UnityEngine（spec §7.2-9 的 IMainThreadTool 注释就写“碰 UnityEngine 的工具”）；
                // 这里查的是真正的引用：代码（去掉 // 与 /* */ 注释后）+ csproj 全文。
                var offending = isCs
                    ? HasTextOutsideComments(text, "UnityEngine")
                    : text.Contains("UnityEngine", StringComparison.Ordinal);
                Assert.False(offending, "发现 UnityEngine 引用：" + file);
            }
        }
        Assert.True(csFiles > 0, "未扫描到任何 .cs 文件");
        Assert.Equal(3, csprojFiles);

        // Hosts.Unity（胶水源码）不进入 dotnet 构建的解决方案
        var slnxPath = Path.Combine(repoRoot, "PiUnityAgent.slnx");
        Assert.True(File.Exists(slnxPath), "缺少 " + slnxPath);
        var slnx = File.ReadAllText(slnxPath);
        Assert.False(slnx.Contains("Hosts.Unity", StringComparison.Ordinal), "PiUnityAgent.slnx 不得包含 Hosts.Unity");

        // 编译产物不得引用任何 UnityEngine* 程序集
        AssertNoUnityEngineReference(typeof(HostCore).Assembly);
        AssertNoUnityEngineReference(typeof(Net8Host).Assembly);
    }

    [Fact]
    public void T58_unity_glue_is_source_only_and_not_in_solution()
    {
        var repoRoot = RepoRoot.Find();
        var glueDir = Path.Combine(repoRoot, "src", "PiUnityAgent.Hosts.Unity");
        var gluePath = Path.Combine(glueDir, "PiUnityHostBehaviour.cs");
        var readmePath = Path.Combine(glueDir, "README.md");
        Assert.True(File.Exists(gluePath), "缺少 Unity 胶水源文件：" + gluePath);
        Assert.True(File.Exists(readmePath), "缺少 Unity 胶水说明：" + readmePath);

        // 胶水不进 dotnet 构建：slnx 不含 Hosts.Unity，仓库内任何 .csproj 也不得 ProjectReference / Compile Include 它
        var slnxPath = Path.Combine(repoRoot, "PiUnityAgent.slnx");
        Assert.True(File.Exists(slnxPath), "缺少 " + slnxPath);
        var slnx = File.ReadAllText(slnxPath);
        Assert.DoesNotContain("Hosts.Unity", slnx, StringComparison.Ordinal);

        var csprojFiles = EnumerateRepoCsprojFiles(repoRoot).ToArray();
        Assert.NotEmpty(csprojFiles);
        foreach (var csproj in csprojFiles)
        {
            var project = File.ReadAllText(csproj);
            Assert.DoesNotContain("Hosts.Unity", project, StringComparison.Ordinal);
        }

        // 胶水源码形态：MonoBehaviour 生命周期、Host.Pump() 帧泵、persistentDataPath 根、默认根目录、OnDestroy 停泵
        var glue = File.ReadAllText(gluePath);
        Assert.Contains(": MonoBehaviour", glue, StringComparison.Ordinal);
        Assert.Contains("DontDestroyOnLoad", glue, StringComparison.Ordinal);
        Assert.True(
            glue.Contains("Host.Pump()", StringComparison.Ordinal) || glue.Contains("Host?.Pump()", StringComparison.Ordinal),
            "胶水 Update 必须驱动 Host.Pump()");
        Assert.Contains("Application.persistentDataPath", glue, StringComparison.Ordinal);
        Assert.Contains("_rootFolder = \"PiUnityAgent\"", glue, StringComparison.Ordinal);
        Assert.Contains("OnDestroy", glue, StringComparison.Ordinal);
        Assert.Contains("OnApplicationQuit", glue, StringComparison.Ordinal);
        Assert.Contains("_alive = false", glue, StringComparison.Ordinal);
        Assert.DoesNotContain("#if", glue, StringComparison.Ordinal);
        Assert.DoesNotContain(".Join(", glue, StringComparison.Ordinal);

        // C# 9（Unity 2022.3）语法扫描：块作用域命名空间、无 required 关键字
        Assert.Contains("namespace PiUnityAgent.Hosts.Unity", glue, StringComparison.Ordinal);
        Assert.DoesNotContain("required ", glue, StringComparison.Ordinal);
        foreach (var line in glue.Split('\n'))
        {
            var code = StripLineComment(line);
            Assert.False(
                FileScopedNamespacePattern.IsMatch(code),
                "胶水不得使用文件作用域命名空间：" + line.Trim());
        }

        // README：接入步骤所需的关键类型与程序集名
        var readme = File.ReadAllText(readmePath);
        Assert.Contains("UnityCoroutineHost", readme, StringComparison.Ordinal);
        Assert.Contains("UnityWebRequestTransport", readme, StringComparison.Ordinal);
        Assert.Contains("PiUnityAgent.Hosts.dll", readme, StringComparison.Ordinal);
        Assert.Contains("SessionHost", readme, StringComparison.Ordinal);
        Assert.Contains("MonoBehaviour", readme, StringComparison.Ordinal);
        Assert.Contains("UnityLlmTransport.UnityWebRequest.Core", readme, StringComparison.Ordinal);
        Assert.Contains("IsExternalInit", readme, StringComparison.Ordinal);

        // 目录只放源文件与说明：不得出现 .csproj 等构建文件
        var entries = Directory.EnumerateFileSystemEntries(glueDir, "*", SearchOption.AllDirectories).ToArray();
        Assert.NotEmpty(entries);
        foreach (var entry in entries)
        {
            var extension = Path.GetExtension(entry);
            Assert.True(
                string.Equals(extension, ".cs", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(extension, ".md", StringComparison.OrdinalIgnoreCase),
                "Hosts.Unity 目录只允许 .cs / .md 文件，发现：" + entry);
        }
    }

    private static string StripLineComment(string line)
    {
        var index = line.IndexOf("//", StringComparison.Ordinal);
        return index >= 0 ? line.Substring(0, index) : line;
    }

    private static IEnumerable<string> EnumerateRepoCsprojFiles(string repoRoot)
    {
        // 跳过 third_party（独立参考源码）、本地 git worktree（.worktrees，不跟踪的其它分支检出）与构建输出
        var pending = new Stack<string>();
        pending.Push(repoRoot);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            foreach (var child in Directory.EnumerateDirectories(directory))
            {
                var name = Path.GetFileName(child);
                if (name == ".git" || name == ".worktrees" || name == ".superpowers" || name == "third_party"
                    || name == "bin" || name == "obj")
                {
                    continue;
                }
                pending.Push(child);
            }
            foreach (var file in Directory.EnumerateFiles(directory, "*.csproj"))
            {
                yield return file;
            }
        }
    }

    private static void AssertNoUnityEngineReference(Assembly assembly)
    {
        var assemblyName = assembly.GetName().Name;
        foreach (var reference in assembly.GetReferencedAssemblies())
        {
            Assert.False(
                reference.Name is not null && reference.Name.StartsWith("UnityEngine", StringComparison.Ordinal),
                assemblyName + " 引用了 UnityEngine 程序集：" + reference.Name);
        }
    }

    private static bool IsBuildOutput(string file, string root)
    {
        var segments = Path.GetRelativePath(root, file)
            .Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var segment in segments)
        {
            if (segment == "bin" || segment == "obj") return true;
        }
        return false;
    }

    private static bool HasTextOutsideComments(string source, string needle)
    {
        var inBlockComment = false;
        using var reader = new StringReader(source);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var code = new StringBuilder(line.Length);
            var i = 0;
            while (i < line.Length)
            {
                if (inBlockComment)
                {
                    var end = line.IndexOf("*/", i, StringComparison.Ordinal);
                    if (end < 0)
                    {
                        i = line.Length;
                        continue;
                    }
                    inBlockComment = false;
                    i = end + 2;
                    continue;
                }

                if (i + 1 < line.Length && line[i] == '/' && line[i + 1] == '/')
                {
                    break;
                }
                if (i + 1 < line.Length && line[i] == '/' && line[i + 1] == '*')
                {
                    inBlockComment = true;
                    i += 2;
                    continue;
                }

                code.Append(line[i]);
                i++;
            }

            if (code.ToString().Contains(needle, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private sealed class RecordingPump : IFramePump
    {
        private readonly List<string> _order;

        public RecordingPump(string name, List<string> order)
        {
            Name = name;
            _order = order;
        }

        public string Name { get; }

        public List<long> Ticks { get; } = new List<long>();

        public int Calls => Ticks.Count;

        public void OnFrame(long nowTicks)
        {
            _order.Add(Name);
            Ticks.Add(nowTicks);
        }
    }

    private sealed class ThrowingPump : IFramePump
    {
        public int CallCount { get; private set; }

        public void OnFrame(long nowTicks)
        {
            CallCount++;
            throw new InvalidOperationException("pump boom");
        }
    }

    private sealed class TempRoot : IDisposable
    {
        public TempRoot()
        {
            Root = Path.Combine(Path.GetTempPath(), "pua-hostcore-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root)) Directory.Delete(Root, true);
            }
            catch
            {
                // 尽力清理：临时目录残留不影响断言
            }
        }
    }
}
