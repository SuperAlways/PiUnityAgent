using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Tests;

/// <summary>P5.3 事件分发的断言：有界队列 / 丢最旧 / 按帧分发（<c>21</c> §7）。</summary>
/// <remarks>
/// <para>本文件是 P5.3 唯一的新测试文件——Tasks 2/3 往这里追加队列与分发的断言。</para>
/// <para><b>为什么契约断言在这里</b>：下面这条钉的是 <see cref="HealthIssue"/> 的形状，
/// 本质属于契约（<see cref="ContractShapeTests"/> / <see cref="ContractShapeDebtTests"/>），
/// 但它是 <c>21</c> §7.3「丢事件必须可观测」的载体，为它单开一个文件不值（plan Ruling 1）。
/// 将来 P5.8 写 <c>GetHealthAsync</c> 时若该搬家，搬一行。</para>
/// </remarks>
public sealed class EventDispatchTests
{
    // 21 §7.3：队列满时丢最旧的，丢了多少必须能看见——所以 HealthIssue 要有 EventBacklog。
    // 追加在末尾：枚举值与 24-b 的书写顺序绑定，插中间会改掉已有值。
    [Fact]
    public void HealthIssue_has_EventBacklog_as_its_last_value()
    {
        var values = Enum.GetValues(typeof(HealthIssue)).Cast<HealthIssue>().ToArray();
        Assert.Equal(7, values.Length);
        Assert.Equal(HealthIssue.EventBacklog, values[6]);      // 追加在末尾，不动已有顺序
    }
}
