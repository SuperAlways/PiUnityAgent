using System;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Verify
{
    /// <summary>验收用主线程工具（域 B）：记录执行线程 / 执行时 Phase / 起始帧；DelayMs 拉长 WaitingMainThread 窗口。</summary>
    public sealed class MainThreadProbeTool : ITool, IMainThreadTool
    {
        private int _callCount;
        private int _executedThreadId = -1;
        private int _phase = -1;
        private int _startFrame = -1;

        public string Name => "main_probe";

        public string Description => "主线程探针工具（验收用）";

        public JsonObject Parameters => new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject(),
        };

        public SideEffectKind SideEffect => SideEffectKind.None;

        public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;

        /// <summary>工具完成后等多少毫秒再返回结果（0 = 同步完成）；用来把 WaitingMainThread 窗口拉长到可观察。</summary>
        public int DelayMs { get; set; }

        public int CallCount => Volatile.Read(ref _callCount);

        public int ExecutedThreadId => Volatile.Read(ref _executedThreadId);

        public AgentPhase PhaseAtExecution => (AgentPhase)Volatile.Read(ref _phase);

        public int StartFrame => Volatile.Read(ref _startFrame);

        public JsonNode? PrepareArguments(JsonObject raw) => null;

        public Task<AgentToolResult> ExecuteAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
        {
            Volatile.Write(ref _executedThreadId, Environment.CurrentManagedThreadId);
            Volatile.Write(ref _phase, (int)ctx.Status.Phase);
            Volatile.Write(ref _startFrame, UnityEngine.Time.frameCount);
            Interlocked.Increment(ref _callCount);

            var result = new AgentToolResult
            {
                Content = new ContentBlock[] { new TextContent { Text = "main-probe-ok" } },
            };

            if (DelayMs <= 0) return Task.FromResult(result);

            // 不 await：在线程池计时完成——主线程在这段时间继续跑帧（帧推进 = 不卡帧的可观察证据）。
            return Task.Delay(DelayMs).ContinueWith(_ => result, TaskScheduler.Default);
        }
    }

    /// <summary>不覆写 <see cref="ITool.ReconcileAsync"/> 的工具：验收 IL2CPP 下接口默认实现（DIM）是否可用。</summary>
    public sealed class DimProbeTool : ITool
    {
        public string Name => "dim_probe";

        public string Description => "DIM 探针工具（验收用）";

        public JsonObject Parameters => new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject(),
        };

        public SideEffectKind SideEffect => SideEffectKind.None;

        public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;

        public JsonNode? PrepareArguments(JsonObject raw) => null;

        public Task<AgentToolResult> ExecuteAsync(ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
            => Task.FromResult(new AgentToolResult
            {
                Content = new ContentBlock[] { new TextContent { Text = "dim-probe-ok" } },
            });
    }
}
