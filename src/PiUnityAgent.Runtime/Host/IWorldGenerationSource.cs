namespace PiUnityAgent.Runtime.Host;

// P5.9 新增的宿主可选接缝（spec §4.5）：存档世代。
// 成员数：1（HostSeamShapeTests 钉住）。
// 不挂在 IPiUnityHost 上（4 属性不动）、不动四子接口成员数（8/1/3/1）——宿主"可以不实现"：
// 不实现的宿主（如 TestHost）读到 0（D-288 的默认值不变）。

/// <summary>宿主可自愿实现的世代来源：当前存档世代（换档 / 过月由宿主更新，Runtime 只读）。</summary>
/// <remarks>
/// <para>「存档世代」不是 <c>worldId</c> 的派生值（D-265 只给 <c>worldId</c>）：由宿主自己持有并更新；
/// <c>AgentSessionFactory</c> 建 <c>SessionState</c> 时读一次，<c>AgentLoop</c> 每次 run 起点再读一次。</para>
/// <para>不扩 <see cref="IPiUnityHost"/>、不扩 <c>ISessionHost</c>：两个接口都是冻结形状。</para>
/// </remarks>
public interface IWorldGenerationSource
{
    /// <summary>当前存档世代（长整型世代号；宿主负责更新，不要求 Runtime 理解其含义）。</summary>
    long WorldGeneration { get; }
}
