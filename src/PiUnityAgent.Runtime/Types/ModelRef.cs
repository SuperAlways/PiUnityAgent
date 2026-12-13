namespace PiUnityAgent.Runtime.Types;

/// <summary>一个可解析的模型引用（物理或虚拟）。12 处签名依赖它（24-b §3.1，D-238）。</summary>
/// <remarks>
/// 用 <c>readonly record struct</c>：它是值（不可变、无身份、比较靠内容），
/// <see cref="AgentStatus.ModelScope"/> 存的是"引用不复制"的列表——struct 让它内联在列表里。
/// 是 <b>键</b>（"哪个"），元数据走 <c>IModelCatalog.Resolve</c> 取 <c>ModelInfo</c>。
/// </remarks>
public readonly record struct ModelRef(string Provider, string ModelId)
{
    /// <summary>"provider/modelId"，日志与 UI 显示用。</summary>
    public string ToDisplayString() => $"{Provider}/{ModelId}";
}
