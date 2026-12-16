using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;

namespace PiUnityAgent.Runtime.Host;

// Host 层 = 运行时环境适配器，不是启动器（15 §二）：把 Runtime 需要的四种环境能力换成当前宿主能给的样子。
// pi 跑在 Node 里，这四样是免费的；Unity 里四样都要自己造（persistentDataPath / raw socket / 主线程编组 / 世界快照）。
// 成员数：IPiUnityHost 4 个属性；四个子接口 P5.0 时是 **0**（有意为空，spec §4.7 Q2）→ P5.1 按 TestHost 的判据补成
// **7 / 1 / 3 / 1** → P5.2 给 IFileStore 加第 8 个（FlushAsync，关键条目 fsync 要一条能穿透到磁盘的通道）
// = **8 / 1 / 3 / 1**（HostContractTests 钉住；P5.9 的 UnityHost 若还缺再回本层加，两个实现一起改）。
// P5.9：成员数仍 **8 / 1 / 3 / 1**（本文件与四子接口零成员改动）；宿主可选接口不挂在本接口上，
// 单独放在 Host/ 下：IFramePump / IFramePumpHost（帧泵，IFramePumpHost.cs）与 IWorldGenerationSource（存档世代，IWorldGenerationSource.cs）——
// 宿主自愿实现，不实现时行为与 P5.8 相同（TestHost 无需改）。

/// <summary>运行时环境适配器：四样环境能力（15 §二，<b>4 个属性</b>）。</summary>
/// <remarks>
/// <para><b>Runtime 只认接口，不认实现</b>：换一个 Host，同一份 Runtime 就能在单测里跑。
/// 两个实现：<c>UnityHost</c>（P5.9，真实游戏）与 <c>TestHost</c>（P5.1，单元测试）。</para>
/// <para><b>它与 <see cref="ISessionHost"/> 是两个接口，别混</b>（18 §二）：本接口只管四样<b>环境</b>能力；
/// 会话的建 / 取 / 删 / 全关是 Runtime 的事，在 <see cref="ISessionHost"/> 上。
/// （<c>19</c> L1068 曾把 <c>GetOrCreateSessionAsync</c> 记在本接口上，那处写错了。）</para>
/// </remarks>
public interface IPiUnityHost
{
    /// <summary>会话文件、配置、资源（Unity 只有 <c>persistentDataPath</c> 可写，且要防 domain reload）。</summary>
    IFileStore Files { get; }

    /// <summary>发请求、读流（Unity 的 <c>HttpClient</c> 会被 Mono 缓冲成整块，流式要走 raw socket）。</summary>
    ILlmTransport Transport { get; }

    /// <summary>把活派回主线程并等结果（主线程阻塞即卡帧，必须编组）。</summary>
    IMainThread MainThread { get; }

    /// <summary>开跑前拍一次世界快照（Unity 的 native 对象必须开跑前拍）。</summary>
    ISnapshotSource Snapshot { get; }
}

/// <summary>写文件：会话文件、配置、资源（<see cref="IPiUnityHost.Files"/> 的类型）。</summary>
/// <remarks>
/// <para><b>P5.0 时有意为空</b>（spec §4.7 Q2 / <c>24-b</c> §五）：<c>15</c> §二 只给了这四个能力<b>各是什么</b>，没给成员；
/// 而它们在 pi 里是免费的环境能力（<c>fs</c> / <c>fetch</c> / 单线程 / 文件系统就是世界），<b>没有 pi 依据</b>，
/// <c>24-b</c> 不覆盖是对的。<b>成员由实现者定</b>：<c>TestHost</c> 在 P5.1 按单测需要补，<c>UnityHost</c> 在 P5.9 按 Unity 的约束补。</para>
/// <para><b>本阶段（P5.1）的判据</b>：只收 <c>TestHost</c> 跑 <c>SessionHost</c> 单测时<b>实际要调用</b>的成员；
/// 不从 pi 的 <c>fs</c> 抄全集——多一个成员，<c>TestHost</c> 与 <c>UnityHost</c> 就白写一遍。</para>
/// <para><b>P5.2 加的第 8 个是这条判据的唯一例外</b>（<see cref="FlushAsync"/>）：它不是 <c>TestHost</c> 要的，是
/// "关键条目 fsync"要的（<c>23</c> §四 的恢复判据）——<see cref="AppendLineAsync"/> 只能表达"写进了进程缓冲"，
/// 表达不了"已到物理介质"，而 <c>tool_pending</c> / <c>tool_dispatched</c> 丢了就是把"不确定"误判成"确定"。</para>
/// <para><b>路径一律相对存档根</b>：绝对路径与 <c>..</c> 的拒绝由实现负责（<c>StorageKey</c> 那层只管存储路径的生成，见 <see cref="ISessionHost"/>）。</para>
/// </remarks>
public interface IFileStore
{
    /// <summary>文件存在吗。</summary>
    /// <remarks><b>必须对本地文件立即完成</b>（<c>Task.FromResult(File.Exists(...))</c> 这类，不是建议）：<see cref="ISessionStore.Exists"/>
    /// 是<b>同步属性</b>，会在这一个 Task 上等（一遍会话一次）。带真 <c>await</c> 的实现会让那次等待落到调用线程，
    /// 在 Unity 主线程上就是掉帧甚至死锁。</remarks>
    Task<bool> ExistsAsync(string relativePath, CancellationToken ct);

    /// <summary>读全文；<b>文件不存在返回 <c>null</c></b>（空文件与没有文件是两件事）。</summary>
    Task<string?> ReadAllTextAsync(string relativePath, CancellationToken ct);

    /// <summary>追加一行（JSONL 的写作形状：一次 append 一行，崩了最多坏最后一行）。</summary>
    Task AppendLineAsync(string relativePath, string line, CancellationToken ct);

    /// <summary>把该文件已写的内容刷到物理介质（<c>28</c> §4.0.1 的「档 3」）。</summary>
    /// <remarks>内存实现可以是 no-op；<b>真的 <c>Flush(true)</c> 归实现方</b>（Unity 侧在 P5.9）。</remarks>
    Task FlushAsync(string relativePath, CancellationToken ct);

    /// <summary>覆盖写：整份替换（配置、快照这类"要么旧要么新"的文件）。</summary>
    Task WriteAllTextAsync(string relativePath, string content, CancellationToken ct);

    /// <summary>列一层目录下匹配的文件（返回相对路径；不递归）。</summary>
    Task<IReadOnlyList<string>> ListFilesAsync(string relativeDir, string searchPattern, CancellationToken ct);

    /// <summary>删文件；<b>文件不存在不报错</b>（幂等）。</summary>
    Task DeleteAsync(string relativePath, CancellationToken ct);

    /// <summary>逐行读（流式，不把整份塞进内存）：恢复长会话时一行一行回放。</summary>
    IAsyncEnumerable<string> ReadLinesAsync(string relativePath, CancellationToken ct);
}

/// <summary>发请求、读流（<see cref="IPiUnityHost.Transport"/> 的类型）。</summary>
/// <remarks>
/// <para><b>P5.0 时有意为空</b>——理由见 <see cref="IFileStore"/>（spec §4.7 Q2）：成员由 P5.1 的 <c>TestHost</c> 与 P5.9 的 <c>UnityHost</c> 定。</para>
/// <para><b>本阶段（P5.1）的判据</b>：<c>IFetchResponse</c> 自带 <c>Body</c> 流，"发一次、拿一个响应"就是全部；
/// 重试 / 超时 / 取消的语义在 <c>Ai</c> 层，传输层只负责送出去——所以只有 1 个成员。</para>
/// </remarks>
public interface ILlmTransport
{
    /// <summary>发一次请求。响应体是流，读与 <c>DisposeAsync</c> 归调用方。</summary>
    Task<IFetchResponse> SendAsync(FetchRequest request, FetchOptions? options, CancellationToken ct);
}

/// <summary>把活派回主线程并等结果（<see cref="IPiUnityHost.MainThread"/> 的类型）。</summary>
/// <remarks>
/// <para><b>P5.0 时有意为空</b>——理由见 <see cref="IFileStore"/>（spec §4.7 Q2）：成员由 P5.1 的 <c>TestHost</c> 与 P5.9 的 <c>UnityHost</c> 定。</para>
/// <para><b>本阶段（P5.1）的判据</b>：Unity API 只能在主线程调，所以"当前是不是主线程"要能问（已在主线程就省掉一次编组）；
/// 余下就是"无返回值 / 有返回值"两种编组。委托是异步的：<b>不许在主线程上阻塞等</b>，否则照样卡帧。</para>
/// </remarks>
public interface IMainThread
{
    /// <summary>当前线程是主线程吗（已在主线程，直接调比编组一圈快）。</summary>
    bool IsMainThread { get; }

    /// <summary>在主线程上跑 <paramref name="action"/> 并等它结束。</summary>
    Task InvokeAsync(Func<Task> action, CancellationToken ct);

    /// <summary>在主线程上跑 <paramref name="action"/> 并拿它的结果。</summary>
    Task<T> InvokeAsync<T>(Func<Task<T>> action, CancellationToken ct);
}

/// <summary>开跑前拍一次世界快照（<see cref="IPiUnityHost.Snapshot"/> 的类型）。</summary>
/// <remarks>
/// <para><b>P5.0 时有意为空</b>——理由见 <see cref="IFileStore"/>（spec §4.7 Q2）：成员由 P5.1 的 <c>TestHost</c> 与 P5.9 的 <c>UnityHost</c> 定。</para>
/// <para><b>本阶段（P5.1）的判据</b>：只拍一次、只要一个结果——形状是 <c>object?</c>（Unity 侧是 native 对象的只读投影，
/// 框架不认识它的类型，怎么读由 <c>UnityHost</c> 与 mod 约定），所以只有 1 个成员。</para>
/// </remarks>
public interface ISnapshotSource
{
    /// <summary>拍一次快照：开跑前调一次，之后世界怎么变都不影响这一份。</summary>
    Task<object?> CaptureAsync(CancellationToken ct);
}
