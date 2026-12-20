using System.Collections.Generic;

namespace PiUnityAgent.Samples.D1_ToolDebugBridge
{
    /// <summary>
    /// D1 示例（参考扩展）的配置：<see cref="ToolDebugDispatcher"/> 的白名单与文本上限。
    /// </summary>
    /// <remarks>
    /// <para>只挂实例、无静态状态；默认值即最保守（<see cref="AllowedTools"/> 为 <c>null</c> = 拒绝一切 <c>call</c>）。</para>
    /// <para>白名单只约束 <c>call</c>：<c>tools</c> 等读操作不受它限制。</para>
    /// </remarks>
    public sealed class ToolDebugOptions
    {
        /// <summary>允许被 <c>call</c> 直调的工具名集合（Ordinal 匹配）；<c>null</c> 或空 = 拒绝一切 <c>call</c>。</summary>
        public IReadOnlyCollection<string>? AllowedTools { get; set; }

        /// <summary><c>call</c> 返回文本的字符上限（超出则截断并附「已截断」尾巴）；<c>&lt;= 0</c> 表示不截断。默认 <c>16000</c>。</summary>
        public int MaxTextChars { get; set; } = 16000;
    }
}
