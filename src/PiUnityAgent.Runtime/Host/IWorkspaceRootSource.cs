namespace PiUnityAgent.Runtime.Host;

// P6 新增的宿主可选接缝（spec §4.2）：内置文件工具的 /work/ 物理根（存档根）。
// 成员数：1（P6SeamShapeTests 钉住）。
// 不挂在 IPiUnityHost 上（4 属性不动）、不动四子接口成员数（8/1/3/1）——宿主"可以不实现"：
// 不实现，或 WorkspaceRoot 返回 null / 空 → 该会话不注册内置文件工具（read / ls / grep / find / write），
// 既有宿主与测试不需要改。

/// <summary>宿主可自愿实现的存档根来源：给内置文件工具的 <c>/work/</c> 段提供物理落点。</summary>
/// <remarks>
/// <para><c>WorkspaceRoot</c> 是存档根的绝对路径（<see cref="IFileStore"/> 相对路径的 0），与
/// <see cref="RootedFileStore.RootDirectory"/> 同值；<c>SessionHost</c> 建会话时读一次，按
/// <c>&lt;WorkspaceRoot&gt;/World_&lt;worldId&gt;/work</c> 定位 <c>/work</c>。</para>
/// <para><b>不实现时的语义</b>：宿主不实现本接口，或 <see cref="WorkspaceRoot"/> 返回 <c>null</c> / 空串
/// → 该会话<b>不注册内置文件工具</b>（没有物理工作区就不给模型文件读写面）。
/// 不扩 <see cref="IPiUnityHost"/>、不扩 <c>ISessionHost</c>：两个接口都是冻结形状。</para>
/// </remarks>
public interface IWorkspaceRootSource
{
    /// <summary>存档根的绝对路径；<c>null</c> / 空 = 没有物理工作区 → 不注册内置文件工具。</summary>
    string? WorkspaceRoot { get; }
}
