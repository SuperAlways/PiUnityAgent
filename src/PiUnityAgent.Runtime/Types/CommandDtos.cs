namespace PiUnityAgent.Runtime.Types;

// 命令面的两个值类型（P6 spec §4.10）：CommandContext（交给 runner 的最小上下文）+ CommandRunResult（runner 的返回）。
// 出处：P6 spec §4.10（ICommandRunner 的形状）；默认值口径（spec §4.2 / D-274）：禁 required；非空 string = string.Empty。

/// <summary>命令交给 <c>ICommandRunner</c> 时附带的会话上下文（P6 spec §4.10）：<b>只有业务键</b>。</summary>
/// <remarks>
/// <para><b>只给 <c>SessionKey</c>，不给 <c>IToolContext</c></b>：runner 是 mod 的命令系统，不是工具的窄视图——
/// 拿了 <c>IToolContext</c> 等于把 <c>ExecuteToolAsync</c> / <c>AppendEntry</c> 递出去（命令可能在任何时刻被触发，
/// 那是重入面）。命令系统要做事由 mod 自己在本进程内做。</para>
/// <para><see cref="SessionKey"/> 是业务键（D-256），形态如 <c>"yaolao/chat"</c>。</para>
/// </remarks>
public sealed record CommandContext(string SessionKey);

/// <summary>一条命令的执行结果（P6 spec §4.10）：文本输出 + 是否算错。</summary>
/// <remarks>
/// <para><b><c>IsError</c> 默认 <c>false</c></b>（spec §4.2 禁 <c>required</c>）：正常执行的结果不必显式写 <c>false</c>；
/// <c>true</c> 时框架把它映射成 <c>IsError = true</c> 的 toolResult，模型看得到 <see cref="Output"/> 里的原因。</para>
/// <para><b>没有退出码 / 结构化字段</b>：命令系统的语义各异，框架只认「一段给模型的文本 + 错没错」。</para>
/// </remarks>
public sealed record CommandRunResult(string Output, bool IsError = false);
