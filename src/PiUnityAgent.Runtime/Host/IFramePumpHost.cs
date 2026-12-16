namespace PiUnityAgent.Runtime.Host;

// P5.9 新增的宿主可选接缝（spec §4.3）：帧泵。
// 成员数：IFramePump 1 / IFramePumpHost 2（HostSeamShapeTests 钉住）。
// 不挂在 IPiUnityHost 上（4 属性不动）、不动四子接口成员数（8/1/3/1）——宿主"可以不实现"：
// 不支持 IFramePumpHost 的宿主（如 TestHost）行为与 P5.8 相同（测试手动 Drain 仍可）。

/// <summary>每帧被宿主推一下的泵（<see cref="SessionHost"/> 实现它，由宿主构造时注册）。</summary>
/// <remarks>
/// <para><see cref="OnFrame"/> 的 <c>nowTicks</c> 是 <c>Stopwatch.GetTimestamp()</c> 口径（与
/// <c>AgentStatus.LastHeartbeatTicks</c> / <c>HealthPolicy.HeartbeatTimeout</c> 的时钟同源），不是 <c>DateTime</c> 的 ticks。</para>
/// <para>不把泵做成定时器：宿主帧循环（Unity 的 <c>Update</c> / Net8 宿主的主循环）每帧对已注册的每个泵调一次
/// （<c>19</c> A.3b：回调在主线程、随帧分发、延迟 ≤1 帧）。</para>
/// </remarks>
public interface IFramePump
{
    /// <summary>宿主每帧调一次：<paramref name="nowTicks"/> = <c>Stopwatch.GetTimestamp()</c>。</summary>
    void OnFrame(long nowTicks);
}

/// <summary>宿主可自愿实现的注册面：帧泵的注册 / 注销（<b>不挂在 <see cref="IPiUnityHost"/> 上</b>）。</summary>
/// <remarks>
/// 可选接缝：宿主（Unity 胶水 / <c>HostCore</c>）实现本接口即可被 <see cref="SessionHost"/> 发现并在构造时注册；
/// 不实现也不影响既有行为。注册 / 注销必须是线程安全的；注销不存在的泵是 no-op、不抛。
/// </remarks>
public interface IFramePumpHost
{
    /// <summary>注册一个每帧被推的泵（重复注册去重）。</summary>
    void RegisterFramePump(IFramePump pump);

    /// <summary>注销一个泵（不存在时 no-op，不抛）。</summary>
    void UnregisterFramePump(IFramePump pump);
}
