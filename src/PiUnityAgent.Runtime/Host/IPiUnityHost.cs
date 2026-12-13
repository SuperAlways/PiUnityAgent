namespace PiUnityAgent.Runtime.Host;

// Host 层 = 运行时环境适配器，不是启动器（15 §二）：把 Runtime 需要的四种环境能力换成当前宿主能给的样子。
// pi 跑在 Node 里，这四样是免费的；Unity 里四样都要自己造（persistentDataPath / raw socket / 主线程编组 / 世界快照）。
// 成员数：IPiUnityHost 4 个属性（反射断言钉住）；四个子接口 **0** 个成员（有意为空，spec §4.7 Q2）。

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
/// <b>有意为空</b>（spec §4.7 Q2 / <c>24-b</c> §五）：<c>15</c> §二 只给了这四个能力<b>各是什么</b>，没给成员；
/// 而它们在 pi 里是免费的环境能力（<c>fs</c> / <c>fetch</c> / 单线程 / 文件系统就是世界），<b>没有 pi 依据</b>，
/// <c>24-b</c> 不覆盖是对的。<b>成员由实现者定</b>：<c>TestHost</c> 在 P5.1 按单测需要补，<c>UnityHost</c> 在 P5.9 按 Unity 的约束补。
/// 本层编一个成员就是替实现者拍板，违反 Q2。
/// </remarks>
public interface IFileStore
{
}

/// <summary>发请求、读流（<see cref="IPiUnityHost.Transport"/> 的类型）。</summary>
/// <remarks><b>有意为空</b>——理由见 <see cref="IFileStore"/>（spec §4.7 Q2）：成员由 P5.1 的 <c>TestHost</c> 与 P5.9 的 <c>UnityHost</c> 定。</remarks>
public interface ILlmTransport
{
}

/// <summary>把活派回主线程并等结果（<see cref="IPiUnityHost.MainThread"/> 的类型）。</summary>
/// <remarks><b>有意为空</b>——理由见 <see cref="IFileStore"/>（spec §4.7 Q2）：成员由 P5.1 的 <c>TestHost</c> 与 P5.9 的 <c>UnityHost</c> 定。</remarks>
public interface IMainThread
{
}

/// <summary>开跑前拍一次世界快照（<see cref="IPiUnityHost.Snapshot"/> 的类型）。</summary>
/// <remarks><b>有意为空</b>——理由见 <see cref="IFileStore"/>（spec §4.7 Q2）：成员由 P5.1 的 <c>TestHost</c> 与 P5.9 的 <c>UnityHost</c> 定。</remarks>
public interface ISnapshotSource
{
}
