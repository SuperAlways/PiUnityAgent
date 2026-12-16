#if NETSTANDARD2_1
namespace System.Runtime.CompilerServices
{
    /// <summary>
    /// netstandard2.1 的编译期垫片：C# 9 的 <c>init</c> / 位置 record 需要 <c>IsExternalInit</c>，
    /// 该类型在 .NET 5+ 才进了 BCL。L3 的 <see cref="PiUnityAgent.Samples.L3_UiProjector.ChatItem"/> 用了位置 record，
    /// 所以本文件随 <c>L3_UiProjector/</c> 目录一起复制（L1 / L2 不需要垫片）。
    /// </summary>
    internal static class IsExternalInit
    {
    }
}
#endif
