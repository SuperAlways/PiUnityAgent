#if NETSTANDARD2_1
namespace System.Runtime.CompilerServices
{
    /// <summary>
    /// netstandard2.1 的编译期垫片：C# 9 的 <c>init</c> / 位置 record 需要 <c>IsExternalInit</c>，
    /// 该类型在 .NET 5+ 才进了 BCL。Unity 端（netstandard2.1）编译示例时由本文件补上。
    /// </summary>
    internal static class IsExternalInit
    {
    }
}
#endif
