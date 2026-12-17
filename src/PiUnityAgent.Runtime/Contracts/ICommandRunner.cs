using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Contracts;

// 命令面的实现 seam（mod 实现，框架只用不实现；P6 spec §4.10 / 23 附七）。
// mod 实现面：P5.9 的 8 个 + 本接口 = 9（P6.3；ContractShapeDebtTests 的 F2 两个扫描数组 + 注释）。
// 成员数：1（RunAsync）——反射断言钉住（P6SeamShapeTests）。
// 与 8 个实现面的区别：那 8 个是框架要回调的 mod 能力，本接口是 mod 把「命令系统」接进内置 run_command 的唯一入口。

/// <summary>实现面 seam（mod 实现，框架只用不实现）：把模型的一条命令交给 mod 的命令系统。</summary>
/// <remarks>
/// <para><b>为什么由 mod 实现、框架不给 shell</b>：本库不起子进程、没有 <c>bash</c> / <c>powershell</c>（<c>08</c> C2/C3）——
/// 「命令」的语义由各 mod 自己定（如游戏内指令），框架只负责把模型写的一条命令文本转交并拿回结果。</para>
/// <para><b>不配就没有命令系统</b>：<see cref="PiUnityAgent.Runtime.Host.AgentSessionOptions.CommandRunner"/> 为 <c>null</c>
/// 时内置 <c>run_command</c> 工具<b>不注册</b>（不是「注册了但报错」）——模型在工具目录里看不到它。</para>
/// <para><b>runner 抛异常照常抛</b>：不吞，由 <c>R2</c> 归一成 <c>tool_execution_failed</c>。</para>
/// </remarks>
public interface ICommandRunner
{
    /// <summary>执行模型给的一条命令文本，返回输出与是否出错。</summary>
    /// <remarks>
    /// <para><paramref name="command"/> 是模型给的原样文本（<c>run_command</c> 的 schema 只有一个必填 <c>command</c>），
    /// 框架不解析、不加壳——解析是命令系统自己的事。</para>
    /// <para><paramref name="ctx"/> 只带 <see cref="CommandContext.SessionKey"/>（业务键，D-256）：给命令系统认会话，
    /// 不给工具窄视图（那会带进 <c>ExecuteToolAsync</c> 等重入入口）。</para>
    /// </remarks>
    Task<CommandRunResult> RunAsync(string command, CommandContext ctx, CancellationToken ct);
}
