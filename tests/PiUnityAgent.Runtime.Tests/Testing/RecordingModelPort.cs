using System;
using System.Collections.Generic;
using System.Linq;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Runtime.Host.Assembly;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Tests;

/// <summary>记录型模型端口：每次 <c>Stream</c> 被 Core 调用时记下模型 / 选项 / transcript（Task 11 的集成测试 T16 / T24–T27）。</summary>
/// <remarks>
/// <para><b>为什么同时记 <see cref="Transcripts"/></b>：T24 要证明「命令槽（模型切换）先于 steer 在轮次边界生效」——
/// 只看 <see cref="Calls"/> 能断言第二个请求用了新模型，要证明 steer 消息确实进了第二个请求的上下文，得看 Core 交来的那份
/// transcript。两样都在同一次 <c>StreamFn</c> 调用里拍，断言才对得上同一个请求。</para>
/// <para><b>记录发生在 <c>StreamFn</c> 被调用时</b>（<see cref="IModelPort.Stream"/> 是属性，每次读都返回一颗新的闭包）；
/// 转发给 <c>_inner.Stream</c> 后行为与原端口一致。</para>
/// </remarks>
internal sealed class RecordingModelPort : IModelPort
{
    private readonly IModelPort _inner;
    private readonly object _gate = new object();

    internal RecordingModelPort(IModelPort inner) => _inner = inner ?? throw new ArgumentNullException(nameof(inner));

    /// <summary>每次请求的（模型，选项）；选项就是 <see cref="StreamFn"/> 收到的那一份。</summary>
    internal List<(Model Model, StreamOptions? Options)> Calls { get; } = new List<(Model Model, StreamOptions? Options)>();

    /// <summary>每次请求的 transcript 消息快照（<c>transcript.Messages.ToArray()</c>），与 <see cref="Calls"/> 一一对应。</summary>
    internal List<IReadOnlyList<Message>> Transcripts { get; } = new List<IReadOnlyList<Message>>();

    /// <inheritdoc />
    public Model? Resolve(ModelRef? preferred) => _inner.Resolve(preferred);

    /// <inheritdoc />
    public StreamFn Stream => (model, transcript, options) =>
    {
        lock (_gate)
        {
            Calls.Add((model, options));
            Transcripts.Add(transcript.Messages.ToArray());
        }

        return _inner.Stream(model, transcript, options);
    };
}
