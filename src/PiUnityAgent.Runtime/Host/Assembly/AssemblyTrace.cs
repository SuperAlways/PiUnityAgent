using System.Collections.Generic;

namespace PiUnityAgent.Runtime.Host.Assembly;

// 装配序列的唯一记录口（spec §4.2）：AgentSessionFactory 每步头写一条，测试按它断言六步顺序。
// 生产路径不传实例（BuildAsync 的 trace 参数为 null）——不 new 就不分配，调用处 trace?.Step(...) 零开销。

/// <summary>装配序列的记录器：每步一条名字，测试按它断言六步的顺序（spec §4.2 / <c>39</c> 验收④）。</summary>
/// <remarks>
/// <para><b>为什么需要它</b>：六个部件在 P5.1 都是空壳，任何"行为对不对"的断言都是假的；
/// 六步的正确性<b>只能</b>靠顺序观测。</para>
/// <para><b>生产路径不传实例，零开销</b>：<c>AgentSessionFactory.BuildAsync</c> 的 trace 参数可为 <c>null</c>，
/// 调用处写 <c>trace?.Step("store")</c>——不 new 就不分配，也不占内存。</para>
/// <para><b>无锁</b>：它只在装配瞬间用，而装配已在 <c>SessionHost</c> 的门内串行（P5.1 Ruling 1），没有并发写者。</para>
/// </remarks>
internal sealed class AssemblyTrace
{
    private readonly List<string> _steps = new List<string>();

    /// <summary>已记下的步骤名，按发生顺序（<c>store</c> / <c>session</c> / … / <c>agent</c>）。</summary>
    internal IReadOnlyList<string> Steps => _steps;

    /// <summary>记一步。<b>名字就是契约</b>：测试按字符串断言六步顺序，改名等于改契约。</summary>
    internal void Step(string name) => _steps.Add(name);
}
