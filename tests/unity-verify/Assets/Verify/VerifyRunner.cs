using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Ai.Types;
using PiUnityAgent.Core.Tools;
using PiUnityAgent.Hosts;
using PiUnityAgent.Hosts.Unity;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Events;
using PiUnityAgent.Runtime.Host;
using PiUnityAgent.Runtime.Types;
using UnityLlmTransport;
using UnityEngine;

namespace PiUnityAgent.Verify
{
    /// <summary>
    /// Unity 真机验收运行器（P5.9 spec §9.3 八条人工清单的可自动化部分）：
    /// 场景挂一个本组件；Start 协程逐项跑，结果写
    /// <c>Application.persistentDataPath/verify-results-&lt;backend&gt;.txt</c> 并退出。
    /// </summary>
    /// <remarks>注意 C# 的 CS1626：带 catch 的 try 块里不能 yield——所以每个步骤拆成
    /// 「纯迭代器 body（只记 _stepErrors / _stepDetail，不 catch）」+ 外层 <see cref="Step"/> 驱动器统一捕获异常与落结果。</remarks>
    public sealed class VerifyRunner : MonoBehaviour
    {
        private const string ServerPrefix = "http://127.0.0.1:18765";
        private const string ProviderId = "deepseek";
        private const string ModelId = "deepseek-flash";

        // 真实 API 模式（环境变量；不设 PIUA_REAL=1 时保持原 mock SSE 路径）
        private static readonly bool RealMode = string.Equals(Environment.GetEnvironmentVariable("PIUA_REAL"), "1", StringComparison.Ordinal);
        private static readonly string RealGateway = Environment.GetEnvironmentVariable("PIUA_GATEWAY") ?? "http://127.0.0.1:8080/v1";
        private static readonly string RealModel = Environment.GetEnvironmentVariable("PIUA_MODEL") ?? "deepseek-v4.1-flash";
        private static readonly string RealApiKey = Environment.GetEnvironmentVariable("PIUA_API_KEY") ?? string.Empty;
        private static readonly string ApiKey = RealMode && RealApiKey.Length > 0 ? RealApiKey : "test-key";

#if ENABLE_IL2CPP
        private const string BackendName = "il2cpp";
#elif ENABLE_MONO
        private const string BackendName = "mono";
#else
        private const string BackendName = "unknown";
#endif

        private readonly StringBuilder _results = new StringBuilder();
        private List<string> _stepErrors = new List<string>();
        private string _stepDetail = string.Empty;
        private Exception _stepException;
        private volatile string _t4Stage = "none";
        private int _failed;
        private int _mainThreadId;

        // 胶水路径（behaviour.Host + behaviour.Update → Host.Pump()）
        private GameObject _behaviourGo;
        private PiUnityHostBehaviour _behaviour;
        private SessionHost _behaviourSessionHost;
        private IAgentSession _behaviourSession;
        private MainThreadProbeTool _behaviourProbe;

        // 自建 UnityHost（RewriteTransport → 真实 UnityWebRequestTransport → mock SSE 服务器）
        private UnityHost _ownHost;
        private SessionHost _ownSessionHost;
        private RewriteTransport _rewrite;
        private UnityCoroutineHost _coroutineHost;
        private IAgentSession _lastSession;
        private readonly Dictionary<string, IAgentSession> _ownSessions = new Dictionary<string, IAgentSession>();

        // 本帧驱动自建宿主的帧泵（与 PiUnityHostBehaviour.Update 里 Host.Pump() 等价）
        private void Update()
        {
            if (_ownHost != null) _ownHost.Pump();
        }

        private IEnumerator Start()
        {
            _mainThreadId = Environment.CurrentManagedThreadId;
            _results.AppendLine(
                "env|unity=" + Application.unityVersion +
                "|backend=" + BackendName +
                "|platform=" + Application.platform +
                "|mainThreadId=" + _mainThreadId +
                "|persistentDataPath=" + Application.persistentDataPath +
                "|sseServer=" + ServerPrefix +
                "|realApi=" + (RealMode ? "1" : "0") +
                "|gateway=" + (RealMode ? RealGateway : ServerPrefix) +
                "|model=" + (RealMode ? RealModel : ModelId));

            yield return Step("T1_dim_interface_default_method", StepT1DimBody);
            yield return Step("T2_behaviour_mount_persist_and_frame_delivery", StepT2BehaviourMountPersistAndEventsBody);
            yield return Step("T3_main_thread_tool_via_behaviour_pump", StepT3MainThreadToolViaBehaviourPumpBody);
            yield return Step("T4_uwr_stream_text_not_buffered", StepT4OwnHostStreamingBody);
            yield return Step("T5_main_thread_tool_in_run_waiting_phase", StepT5MainThreadToolDuringRunBody);
            yield return Step("T6_abort_slow_stream", StepT6AbortSlowStreamBody);
            yield return Step("T7_set_world_switches_directory", StepT7SetWorldBody);
            if (RealMode) yield return Step("T10_real_tools_write_read", StepT10RealToolsBody);
            yield return Step("T8_lifecycle_destroy_stops_pump_and_dispose", StepT8LifecycleBody);
            yield return Step("T9_no_unityengine_reference_in_runtime_assemblies", StepT9NoUnityEngineReferenceBody);

            // 收尾：自建宿主收口
            if (_ownSessionHost != null)
            {
                var disposeTask = _ownSessionHost.DisposeAsync().AsTask();
                yield return WaitFor(disposeTask, 20f, "own SessionHost.DisposeAsync");
            }

            var path = Path.Combine(
                Application.persistentDataPath,
                "verify-results-" + BackendName + ".txt");
            try
            {
                File.WriteAllText(path, _results.ToString());
            }
            catch (Exception ex)
            {
                UnityEngine.Debug.Log("VERIFY write failed: " + ex);
            }
            UnityEngine.Debug.Log("VERIFY_RESULTS|" + path + "|failed=" + _failed);
            yield return new WaitForSeconds(0.3f);
            Application.Quit(_failed > 0 ? 1 : 0);
        }

        /// <summary>统一驱动器：手动展开嵌套迭代器（栈），捕获步骤里的任何异常，结束时按 <see cref="_stepErrors"/> 记 PASS/FAIL。</summary>
        private IEnumerator Step(string id, Func<IEnumerator> body)
        {
            _stepErrors = new List<string>();
            _stepDetail = string.Empty;
            _stepException = null;

            IEnumerator inner = null;
            try
            {
                inner = body();
            }
            catch (Exception ex)
            {
                _stepException = ex;
            }

            if (_stepException == null) yield return Drive(inner);

            if (_stepException != null)
            {
                Record(id, false, Describe(_stepException));
                yield break;
            }

            var ok = _stepErrors.Count == 0;
            Record(id, ok, ok ? _stepDetail : Join(_stepDetail, _stepErrors));
        }

        /// <summary>展开嵌套迭代器：遇到 IEnumerator 就压栈手动 MoveNext（异常落在 <see cref="_stepException"/>）；其余值交给 Unity 协程调度。</summary>
        private IEnumerator Drive(IEnumerator root)
        {
            var stack = new Stack<IEnumerator>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var top = stack.Peek();
                bool moved;
                try
                {
                    moved = top.MoveNext();
                }
                catch (Exception ex)
                {
                    _stepException = ex;
                    yield break;
                }

                if (!moved)
                {
                    stack.Pop();
                    continue;
                }

                var current = top.Current;
                if (current is IEnumerator nested)
                {
                    stack.Push(nested);
                }
                else
                {
                    yield return current;
                }
            }
        }

        // ═════════════════════════════ T1：ITool.ReconcileAsync 的 DIM（§9.3-2）═════════════════════════════

        private IEnumerator StepT1DimBody()
        {
            ITool tool = new DimProbeTool();
            var invocation = new ToolInvocation("call_dim_1", "input_dim_1", tool.Name, new JsonObject());
            var reconcileTask = tool.ReconcileAsync(invocation, null, CancellationToken.None).AsTask();
            yield return WaitFor(reconcileTask, 5f, "DimProbeTool.ReconcileAsync");
            var rec = reconcileTask.GetAwaiter().GetResult();

            if (rec.Verdict != ReconcileVerdict.Unknown) _stepErrors.Add("Verdict=" + rec.Verdict + "（应 Unknown）");
            if (rec.Evidence != null) _stepErrors.Add("Evidence 应为 null");

            var declared = typeof(DimProbeTool).GetMethod(
                "ReconcileAsync",
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            var impl = declared == null ? "default-interface-method" : "declared-on-class";
            _stepDetail = "verdict=" + rec.Verdict + "; impl=" + impl;
        }

        // ═════════════════════════════ T2：胶水挂载 + 落盘 + 事件每帧送达（§9.3-3 / §9.3-6）═════════

        private IEnumerator StepT2BehaviourMountPersistAndEventsBody()
        {
            _behaviourGo = new GameObject("PiUnityHostBehaviourVerify");
            _behaviour = _behaviourGo.AddComponent<PiUnityHostBehaviour>();
            if (_behaviour.Host == null)
                throw new InvalidOperationException("PiUnityHostBehaviour.Awake 未构造 Host（Host == null）");
            if (_behaviour.Host.MainThread is QueueMainThread qmt && !qmt.IsMainThread)
                _stepErrors.Add("behaviour.Host.MainThread 不是主线程（Awake 线程 ≠ Start 线程）");

            _behaviourProbe = new MainThreadProbeTool();
            _behaviourSessionHost = new SessionHost(_behaviour.Host, new PiSettings(), "w1");

            var options = new AgentSessionOptions("verify/chat", "sys", new ITool[] { _behaviourProbe })
            {
                Model = new ModelOptions { Default = new ModelRef(ProviderId, ModelId) },
            };
            var createTask = _behaviourSessionHost.GetOrCreateSessionAsync("verify/chat", options, CancellationToken.None);
            yield return WaitFor(createTask, 20f, "behaviour GetOrCreateSessionAsync");
            _behaviourSession = createTask.GetAwaiter().GetResult();

            var gate = new object();
            var evs = new List<Evt>();
            using (var sub = _behaviourSession.Subscribe(evt =>
            {
                lock (gate)
                {
                    evs.Add(new Evt(evt.Kind, Environment.CurrentManagedThreadId, Time.frameCount));
                }
            }))
            {
                // 订阅前可能有残留队列（SessionStarted 等）已被/将被 Drain：过一帧把旧事件清干净
                yield return null;
                lock (gate) evs.Clear();

                var level = _behaviourSession.SetThinkingLevel(ThinkingLevel.High);
                if (level != ThinkingLevel.High) _stepErrors.Add("SetThinkingLevel(High) 返回 " + level);

                // 同步入队、尚未 pump：同一调用栈里订阅者还不该收到（随帧分发，不是即时推送）
                int immediate;
                lock (gate) immediate = evs.Count(e => e.Kind == AgentSessionEventKind.ThinkingChanged);
                if (immediate != 0) _stepErrors.Add("SetThinkingLevel 后同帧立即收到 ThinkingChanged（应等帧泵）");

                var frameBefore = Time.frameCount;
                yield return null;

                List<Evt> matched;
                lock (gate) matched = evs.Where(e => e.Kind == AgentSessionEventKind.ThinkingChanged).ToList();
                if (matched.Count == 0)
                {
                    _stepErrors.Add("下一帧未收到 ThinkingChanged（behaviour.Update → Host.Pump() → Drain(64)）");
                }
                else
                {
                    var first = matched[0];
                    var frameDelta = first.Frame - frameBefore;
                    if (first.ThreadId != _mainThreadId)
                        _stepErrors.Add("回调线程=" + first.ThreadId + " ≠ 主线程 " + _mainThreadId);
                    if (frameDelta > 1)
                        _stepErrors.Add("回调帧差=" + frameDelta + "（应 ≤1 帧）");
                }
            }

            // 落盘：会话文件懒创建（非对话 entry 只进 _pendingSetup，等首条 user/assistant message 才建文件）。
            // 触发一条真实 run（user message 先落盘 → 建文件）；不等请求结束，文件出现即 Abort 止损。
            var behaviourRoot = Path.Combine(Application.persistentDataPath, "PiUnityAgent");
            var expectedRel = "World_w1/sessions/verify_chat.jsonl";
            var abs = Path.Combine(behaviourRoot, "World_w1", "sessions", "verify_chat.jsonl");

            var keyTask = _behaviourSession.Credentials.SetApiKeyAsync(ProviderId, ApiKey, CancellationToken.None);
            yield return WaitFor(keyTask, 5f, "behaviour SetApiKeyAsync");

            var runTask = _behaviourSession.RunAsync(new UserTrigger("hello"), CancellationToken.None);
            var swWait = Stopwatch.StartNew();
            while (!File.Exists(abs) && !runTask.IsCompleted && swWait.Elapsed.TotalSeconds < 8)
            {
                yield return null;
            }

            if (!runTask.IsCompleted)
            {
                var abortTask = _behaviourSession.AbortAsync();
                yield return WaitFor(abortTask, 20f, "behaviour AbortAsync");
                yield return WaitFor(runTask, 15f, "behaviour run end");
            }
            try { runTask.GetAwaiter().GetResult(); }
            catch (Exception)
            {
                // 期望：无有效 key / 真实网络失败 / 被 abort——落盘断言与 run 结局无关
            }

            yield return WaitUntil(() => File.Exists(abs), 8f, "会话文件落盘 " + abs);

            if (_behaviourSession.SessionFile != expectedRel)
                _stepErrors.Add("SessionFile=" + (_behaviourSession.SessionFile ?? "<null>") + "（应 " + expectedRel + "）");

            var lines = File.ReadAllLines(abs);
            if (lines.Length < 2) _stepErrors.Add("会话文件行数=" + lines.Length + "（应含 header + entry）");
            var header = JsonNode.Parse(lines[0]) as JsonObject;
            if (header == null) _stepErrors.Add("header 不是 JSON 对象");
            else
            {
                if (header["type"]?.GetValue<string>() != "session") _stepErrors.Add("header.type 非 session");
                if (header["worldId"]?.GetValue<string>() != "w1") _stepErrors.Add("header.worldId 非 w1");
                if (header["key"]?.GetValue<string>() != "verify/chat") _stepErrors.Add("header.key 非 verify/chat");
            }
            if (!lines.Any(l => l.Contains("\"thinking_level_change\"")))
                _stepErrors.Add("文件中没有 thinking_level_change entry");
            if (!lines.Any(l => l.Contains("\"hello\"")))
                _stepErrors.Add("文件中没有 user message（hello）entry");

            _stepDetail = "path=" + expectedRel + "; lines=" + lines.Length + "; root=" + behaviourRoot;
        }

        // ═════════════════════════════ T3：域 B 主线程工具经 behaviour.Update 的泵执行（§9.3-5）═════════

        private IEnumerator StepT3MainThreadToolViaBehaviourPumpBody()
        {
            var catTask = _behaviourSession.GetToolCatalogAsync(CancellationToken.None);
            yield return WaitFor(catTask, 5f, "GetToolCatalogAsync");
            var catalog = catTask.GetAwaiter().GetResult();
            var info = catalog.FirstOrDefault(t => t.Name == "main_probe");
            if (info == null) throw new InvalidOperationException("工具目录里找不到 main_probe");
            if (!info.RunsOnMainThread) _stepErrors.Add("ToolInfo.RunsOnMainThread=false");

            var beforeCalls = _behaviourProbe.CallCount;
            var runToolTask = _behaviourSession.RunToolAsync("main_probe", new JsonObject(), CancellationToken.None);
            yield return WaitFor(runToolTask, 10f, "RunToolAsync(main_probe)");
            var toolResult = runToolTask.GetAwaiter().GetResult();

            if (toolResult.IsError) _stepErrors.Add("RunToolAsync IsError=true");
            if (_behaviourProbe.CallCount != beforeCalls + 1)
                _stepErrors.Add("CallCount=" + _behaviourProbe.CallCount + "（应 " + (beforeCalls + 1) + "）");
            if (_behaviourProbe.ExecutedThreadId != _mainThreadId)
                _stepErrors.Add("ExecutedThreadId=" + _behaviourProbe.ExecutedThreadId + " ≠ 主线程 " + _mainThreadId);
            if (_behaviourProbe.PhaseAtExecution != AgentPhase.Idle)
                _stepErrors.Add("PhaseAtExecution=" + _behaviourProbe.PhaseAtExecution + "（程序化调用应为 Idle）");

            _stepDetail = "runsOnMainThread=true; executedThread=" + _behaviourProbe.ExecutedThreadId + "; phaseAtExecution=Idle";
        }

        // ═════════════════════════════ T4：UWR 真流式（§9.3-4）════════════════════════════════════

        private IEnumerator StepT4OwnHostStreamingBody()
        {
            BuildOwnHost();
            SetScenario("text");

            yield return CreateOwnSession("stream/chat", Array.Empty<ITool>());
            var session = _lastSession;

            var t4Prompt = RealMode ? "请用中文写五句话，每句一行，描写秋天的山林；直接输出正文，不要解释。" : "hi";
            var runTask = session.RunAsync(new UserTrigger(t4Prompt), CancellationToken.None);
            var sw = Stopwatch.StartNew();
            long firstPartialMs = -1;
            string firstPartialText = null;
            var sawStreaming = false;
            long lastLogMs = 0;
            _t4Stage = "loop:enter";

            // 后台探针：若主线程被卡住，仍能从后台线程看到阶段（每 1.5s 一条）
            var dbgCts = new CancellationTokenSource();
            var dbgTask = Task.Run(async () =>
            {
                while (!dbgCts.IsCancellationRequested)
                {
                    await Task.Delay(1500).ConfigureAwait(false);
                    UnityEngine.Debug.Log("VERIFY_DBG|T4BG|stage=" + _t4Stage + " runCompleted=" + runTask.IsCompleted);
                }
            });

            while (!runTask.IsCompleted)
            {
                _t4Stage = "loop:top";
                if (sw.ElapsedMilliseconds > (RealMode ? 60000 : 30000))
                {
                    throw new TimeoutException("T4 run 60s 未完成：phase=" + session.Status.Phase +
                                               " lastError=" + session.Status.LastError +
                                               " firstPartialMs=" + firstPartialMs);
                }
                if (sw.ElapsedMilliseconds - lastLogMs > 2000)
                {
                    lastLogMs = sw.ElapsedMilliseconds;
                    UnityEngine.Debug.Log("VERIFY_DBG|T4|t=" + sw.ElapsedMilliseconds +
                                          "ms phase=" + session.Status.Phase +
                                          " lastError=" + session.Status.LastError +
                                          " firstPartialMs=" + firstPartialMs);
                }
                _t4Stage = "loop:before-status";
                if (session.Status.Phase == AgentPhase.Streaming) sawStreaming = true;
                _t4Stage = "loop:before-partial";
                if (firstPartialMs < 0)
                {
                    var pTask = session.GetCurrentPartialAsync(CancellationToken.None);
                    _t4Stage = "loop:after-partial";
                    if (pTask.IsCompleted)
                    {
                        var pm = pTask.GetAwaiter().GetResult();
                        if (pm != null)
                        {
                            var text = PartialTextOf(pm);
                            if (!string.IsNullOrEmpty(text))
                            {
                                firstPartialMs = sw.ElapsedMilliseconds;
                                firstPartialText = text;
                                UnityEngine.Debug.Log("VERIFY_DBG|T4|first partial at " + firstPartialMs + "ms: " + text);
                            }
                        }
                    }
                }
                _t4Stage = "loop:before-yield";
                yield return null;
                _t4Stage = "loop:after-yield";
            }
            dbgCts.Cancel();
            var totalMs = sw.ElapsedMilliseconds;
            var result = runTask.GetAwaiter().GetResult();

            if (result.Status != RunStatus.Completed)
                _stepErrors.Add("Status=" + result.Status + " lastError=" + session.Status.LastError);
            if (RealMode)
            {
                if (string.IsNullOrEmpty(result.FinalText))
                    _stepErrors.Add("FinalText 为空");
            }
            else if (result.FinalText != "你好，道友，这是流式。")
            {
                _stepErrors.Add("FinalText=" + (result.FinalText ?? "<null>"));
            }
            if (!sawStreaming) _stepErrors.Add("未见 Phase=Streaming");
            if (firstPartialMs < 0) _stepErrors.Add("流式期间从未见到非空 partial（UWR 整块缓冲？）");
            else if (firstPartialMs + 80 > totalMs)
                _stepErrors.Add("firstPartialMs=" + firstPartialMs + " totalMs=" + totalMs + "（partial 未早于结束出现）");

            // 终态 partial 为 null；Phase 回 Idle
            var endPartialTask = session.GetCurrentPartialAsync(CancellationToken.None);
            yield return WaitFor(endPartialTask, 5f, "GetCurrentPartialAsync(end)");
            if (endPartialTask.GetAwaiter().GetResult() != null) _stepErrors.Add("终态 partial 非 null");
            if (session.Status.Phase != AgentPhase.Idle)
                _stepErrors.Add("终态 Phase=" + session.Status.Phase + "（应 Idle）");

            _stepDetail = "firstPartialMs=" + firstPartialMs + "; totalMs=" + totalMs +
                          "; firstPartial=" + (firstPartialText ?? "<null>") + "; final=" + result.FinalText;
        }

        // ═════════════════════════════ T5：运行期主线程工具 + WaitingMainThread（§9.3-5）═════════

        private IEnumerator StepT5MainThreadToolDuringRunBody()
        {
            SetScenario("toolcall");
            var attempts = RealMode ? 3 : 1;
            var prompt = RealMode
                ? "请马上调用 main_probe 工具（参数传空对象 {}），不要先输出文字；拿到工具结果后再用一句话回复。"
                : "go";
            var attemptErrors = new List<string>();
            var probe = new MainThreadProbeTool { DelayMs = 300 };
            IAgentSession session = null;
            RunResult result = default;
            var sawWaiting = false;
            var frames = 0;

            for (var attempt = 1; attempt <= attempts; attempt++)
            {
                attemptErrors = new List<string>();
                probe = new MainThreadProbeTool { DelayMs = 300 };
                yield return CreateOwnSession(attempt == 1 ? "tool/chat" : "tool/chat_a" + attempt, new ITool[] { probe });
                session = _lastSession;

                var catTask = session.GetToolCatalogAsync(CancellationToken.None);
                yield return WaitFor(catTask, 5f, "GetToolCatalogAsync");
                var info = catTask.GetAwaiter().GetResult().FirstOrDefault(t => t.Name == "main_probe");
                if (info == null || !info.RunsOnMainThread) attemptErrors.Add("目录 RunsOnMainThread 非 true");

                var runTask = session.RunAsync(new UserTrigger(prompt), CancellationToken.None);
                sawWaiting = false;
                frames = 0;
                var runSw = Stopwatch.StartNew();
                while (!runTask.IsCompleted)
                {
                    if (runSw.ElapsedMilliseconds > (RealMode ? 60000 : 30000))
                    {
                        throw new TimeoutException("T5 run 未完成：phase=" + session.Status.Phase +
                                                   " lastError=" + session.Status.LastError);
                    }
                    if (session.Status.Phase == AgentPhase.WaitingMainThread) sawWaiting = true;
                    frames++;
                    yield return null;
                }
                result = runTask.GetAwaiter().GetResult();

                if (result.Status != RunStatus.Completed)
                    attemptErrors.Add("Status=" + result.Status + " lastError=" + session.Status.LastError);
                if (!RealMode && result.FinalText != "工具已执行。")
                    attemptErrors.Add("FinalText=" + (result.FinalText ?? "<null>"));
                if (RealMode ? probe.CallCount < 1 : probe.CallCount != 1)
                    attemptErrors.Add("CallCount=" + probe.CallCount);
                if (probe.CallCount >= 1)
                {
                    if (probe.ExecutedThreadId != _mainThreadId)
                        attemptErrors.Add("ExecutedThreadId=" + probe.ExecutedThreadId + " ≠ 主线程 " + _mainThreadId);
                    if (probe.PhaseAtExecution != AgentPhase.WaitingMainThread)
                        attemptErrors.Add("工具执行时 Phase=" + probe.PhaseAtExecution + "（应 WaitingMainThread）");
                    if (!sawWaiting) attemptErrors.Add("run 期间未观察到 session.Status.Phase == WaitingMainThread");
                    if (frames < 2) attemptErrors.Add("run 期间帧数=" + frames + "（主线程被卡住？）");

                    var toolResult = session.Messages.OfType<ToolResultMessage>().FirstOrDefault();
                    if (toolResult == null) attemptErrors.Add("无 ToolResultMessage");
                    else
                    {
                        if (toolResult.ToolName != "main_probe") attemptErrors.Add("ToolName=" + toolResult.ToolName);
                        if (toolResult.IsError) attemptErrors.Add("ToolResult IsError=true");
                    }
                }

                if (attemptErrors.Count == 0) break;
                if (!RealMode || probe.CallCount > 0) break; // 模型已调工具但其它断言失败：不重试，如实记
                // real 模式且模型没调工具：换新会话再试
            }

            _stepErrors.AddRange(attemptErrors);
            _stepDetail = "executedThread=" + probe.ExecutedThreadId + "; phaseAtExecution=" + probe.PhaseAtExecution +
                          "; sawWaiting=" + sawWaiting + "; frames=" + frames + "; callCount=" + probe.CallCount +
                          "; final=" + (result.FinalText ?? "<null>");
        }

        // ═════════════════════════════ T6：慢流中途中止（§9.3-4 取消 / Abort）════════════════════════

        private IEnumerator StepT6AbortSlowStreamBody()
        {
            SetScenario("slow");
            yield return CreateOwnSession("slow/chat", Array.Empty<ITool>());
            var session = _lastSession;

            var t6Prompt = RealMode
                ? "请写一篇不少于 600 字的中文散文，主题是秋天的山林，分五段，用词优美。"
                : "slow";
            var runTask = session.RunAsync(new UserTrigger(t6Prompt), CancellationToken.None);
            yield return WaitUntil(
                () => session.Status.Phase == AgentPhase.Streaming || runTask.IsCompleted,
                10f, "slow run 进入 Streaming");
            yield return new WaitForSeconds(0.3f);

            var sw = Stopwatch.StartNew();
            var abortTask = session.AbortAsync();
            yield return WaitFor(abortTask, 20f, "AbortAsync");
            var abortResult = abortTask.GetAwaiter().GetResult();

            yield return WaitFor(runTask, 15f, "slow run end");
            var result = runTask.GetAwaiter().GetResult();
            var elapsed = sw.ElapsedMilliseconds;

            if (result.Status != RunStatus.Aborted) _stepErrors.Add("Status=" + result.Status + "（应 Aborted）");
            if (!abortResult.StoppedRun) _stepErrors.Add("AbortResult.StoppedRun=false");
            if (elapsed > 12000) _stepErrors.Add("abort 耗时 " + elapsed + "ms（>12s）");
            if (session.Status.Phase != AgentPhase.Idle)
                _stepErrors.Add("中止后 Phase=" + session.Status.Phase + "（应 Idle）");

            _stepDetail = "status=" + result.Status + "; stoppedRun=" + abortResult.StoppedRun + "; elapsedMs=" + elapsed;
        }

        // ═════════════════════════════ T7：SetWorldAsync 换档（§9.3-7）═════════════════════════════

        private IEnumerator StepT7SetWorldBody()
        {
            var oldSession = _ownSessions["stream/chat"];
            var gate = new object();
            var closings = new List<SessionClosingPayload>();
            using (var sub = oldSession.Subscribe(evt =>
            {
                if (evt.Kind == AgentSessionEventKind.SessionClosing)
                {
                    lock (gate) closings.Add((SessionClosingPayload)evt.Payload);
                }
            }))
            {
                var setWorldTask = _ownSessionHost.SetWorldAsync("w2", CancellationToken.None);
                yield return WaitFor(setWorldTask, 20f, "SetWorldAsync(w2)");
                yield return null; // 若 SessionClosing 未在关闭时同步投递，靠帧泵送
            }

            if (_ownSessionHost.WorldId != "w2")
                _stepErrors.Add("WorldId=" + _ownSessionHost.WorldId + "（应 w2）");

            List<SessionClosingPayload> got;
            lock (gate) got = closings.ToList();
            if (!got.Any(c => c.Reason == SessionCloseReason.WorldChanged))
                _stepErrors.Add("未收到 SessionClosing{WorldChanged}（收到 " + got.Count + " 条）");

            // 旧会话再 RunAsync 应抛异常
            var oldRunTask = oldSession.RunAsync(new UserTrigger("again"), CancellationToken.None);
            yield return WaitFor(oldRunTask, 5f, "old session RunAsync 应快速失败");
            var oldThrew = false;
            try { oldRunTask.GetAwaiter().GetResult(); }
            catch (Exception) { oldThrew = true; }
            if (!oldThrew) _stepErrors.Add("旧会话 RunAsync 未抛异常");

            // 新目录生效：World_w2 下新会话落盘（懒创建 → 跑一轮触发 user message 落盘）
            SetScenario("text");
            yield return CreateOwnSession("world/chat", Array.Empty<ITool>());
            var newSession = _lastSession;
            var newRunTask = newSession.RunAsync(new UserTrigger(RealMode ? "只回复 ok" : "hi"), CancellationToken.None);
            yield return WaitFor(newRunTask, RealMode ? 60f : 20f, "world/chat run");
            var newRunResult = newRunTask.GetAwaiter().GetResult();
            if (newRunResult.Status != RunStatus.Completed)
                _stepErrors.Add("world/chat run Status=" + newRunResult.Status + " lastError=" + newSession.Status.LastError);

            var root = Path.Combine(Application.persistentDataPath, "PiUnityAgent", "verify-host");
            var newAbs = Path.Combine(root, "World_w2", "sessions", "world_chat.jsonl");
            yield return WaitUntil(() => File.Exists(newAbs), 8f, "新档会话落盘 " + newAbs);

            if (newSession.SessionFile != "World_w2/sessions/world_chat.jsonl")
                _stepErrors.Add("新会话 SessionFile=" + (newSession.SessionFile ?? "<null>"));

            var oldAbs = Path.Combine(root, "World_w1", "sessions", "stream_chat.jsonl");
            if (!File.Exists(oldAbs)) _stepErrors.Add("旧档文件不见了：" + oldAbs);

            _stepDetail = "worldId=" + _ownSessionHost.WorldId + "; closingReason=WorldChanged" +
                          "; newFile=World_w2/sessions/world_chat.jsonl; oldFileKept=" + File.Exists(oldAbs);
        }

        // ═════════════════════════════ T10：真实 API 下 P6 内置工具闭环（write → read，真磁盘）═════════

        private IEnumerator StepT10RealToolsBody()
        {
            yield return CreateOwnSession("tools/chat", Array.Empty<ITool>());
            var session = _lastSession;

            var catTask = session.GetToolCatalogAsync(CancellationToken.None);
            yield return WaitFor(catTask, 5f, "GetToolCatalogAsync(tools/chat)");
            var catalog = catTask.GetAwaiter().GetResult();
            foreach (var name in new[] { "read", "ls", "grep", "find", "write" })
            {
                var info = catalog.FirstOrDefault(t => t.Name == name);
                if (info == null) _stepErrors.Add("工具目录缺少内置工具 " + name);
                else if (info.Source != ToolSource.Builtin) _stepErrors.Add(name + " Source=" + info.Source);
            }

            var root = Path.Combine(Application.persistentDataPath, "PiUnityAgent", "verify-host");
            var workFile = Path.Combine(root, "World_w2", "work", "real_note.md");
            if (File.Exists(workFile)) File.Delete(workFile);

            var writePrompt = "请调用 write 工具，把文件 /work/real_note.md 的内容写成 hello from real api（原文照写，不要加别的）。不要调用其他工具。";
            var writeTask = session.RunAsync(new UserTrigger(writePrompt), CancellationToken.None);
            yield return WaitFor(writeTask, 90f, "T10 write run");
            var writeResult = writeTask.GetAwaiter().GetResult();
            if (writeResult.Status != RunStatus.Completed)
                _stepErrors.Add("write run Status=" + writeResult.Status + " lastError=" + session.Status.LastError);

            var sawWrite = session.Messages.OfType<ToolResultMessage>().Any(m => m.ToolName == "write");
            if (!sawWrite) _stepErrors.Add("历史里没有 write 的 ToolResultMessage");
            if (!File.Exists(workFile))
            {
                _stepErrors.Add("磁盘上未出现 /work/real_note.md（" + workFile + "）");
            }
            else
            {
                var onDisk = File.ReadAllText(workFile);
                if (onDisk != "hello from real api")
                    _stepErrors.Add("磁盘文件内容=" + onDisk.Replace("\n", "\\n") + "（应 hello from real api）");
            }

            var readPrompt = "请调用 read 工具读取文件 /work/real_note.md，并原样告诉我里面的内容。不要调用其他工具。";
            var readTask = session.RunAsync(new UserTrigger(readPrompt), CancellationToken.None);
            yield return WaitFor(readTask, 90f, "T10 read run");
            var readResult = readTask.GetAwaiter().GetResult();
            if (readResult.Status != RunStatus.Completed)
                _stepErrors.Add("read run Status=" + readResult.Status + " lastError=" + session.Status.LastError);

            var readToolResult = session.Messages.OfType<ToolResultMessage>().LastOrDefault(m => m.ToolName == "read");
            if (readToolResult == null) _stepErrors.Add("历史里没有 read 的 ToolResultMessage");
            else
            {
                var readText = TextOf(readToolResult.Content);
                if (readText != "hello from real api")
                    _stepErrors.Add("read toolResult 文本=" + readText.Replace("\n", "\\n") + "（应 hello from real api）");
                if (readToolResult.IsError) _stepErrors.Add("read IsError=true");
            }

            _stepDetail = "writeCalled=" + sawWrite + "; disk=" + (File.Exists(workFile) ? "exists" : "missing") +
                          "; readToolResult=" + (readToolResult == null ? "<null>" : "ok") +
                          "; final=" + (readResult.FinalText ?? "<null>");
        }

        // ═════════════════════════════ T8：生命周期 / OnDestroy 停泵（§9.3-8）════════════════════════

        private IEnumerator StepT8LifecycleBody()
        {
            var pump = new CountingFramePump();
            _behaviour.Host.RegisterFramePump(pump);
            yield return null;
            yield return null;
            var before = pump.Count;
            if (before <= 0) _stepErrors.Add("Destroy 前帧泵未被 behaviour.Update 驱动（Count=0）");

            var sw = Stopwatch.StartNew();
            Destroy(_behaviourGo);
            var destroyMs = sw.ElapsedMilliseconds;

            yield return null;
            yield return null;
            var after1 = pump.Count;
            yield return null;
            yield return null;
            var after2 = pump.Count;

            if (after1 != after2) _stepErrors.Add("Destroy 后 behaviour.Update 仍在 Pump（Count " + after1 + " → " + after2 + "）");
            if (_behaviour != null) _stepErrors.Add("Destroy 后对象引用仍非 null");
            if (destroyMs > 500) _stepErrors.Add("Destroy 同步耗时 " + destroyMs + "ms（阻塞主线程？）");

            var disposeSw = Stopwatch.StartNew();
            var disposeTask = _behaviourSessionHost.DisposeAsync().AsTask();
            yield return WaitFor(disposeTask, 20f, "behaviour SessionHost.DisposeAsync");
            var disposeMs = disposeSw.ElapsedMilliseconds;
            if (disposeMs > 8000) _stepErrors.Add("DisposeAsync 耗时 " + disposeMs + "ms（>8s）");

            _stepDetail = "pumpBeforeDestroy=" + before + "; pumpAfterDestroy=" + after1 + "→" + after2 +
                          "; destroyMs=" + destroyMs + "; disposeMs=" + disposeMs;
        }

        // ═════════════════════════════ T9：D-012 无 UnityEngine 引用 ════════════════════════════════

        private IEnumerator StepT9NoUnityEngineReferenceBody()
        {
            var notes = new List<string>();
            var asms = new (string Name, Assembly Asm)[]
            {
                ("Ai", typeof(Model).Assembly),
                ("Core", typeof(AgentToolResult).Assembly),
                ("Runtime", typeof(SessionHost).Assembly),
                ("Hosts", typeof(UnityHost).Assembly),
            };

            foreach (var item in asms)
            {
                try
                {
                    var refs = item.Asm.GetReferencedAssemblies();
                    foreach (var r in refs)
                    {
                        if (r.Name != null &&
                            (r.Name.StartsWith("UnityEngine", StringComparison.Ordinal) ||
                             r.Name.StartsWith("Unity.", StringComparison.Ordinal)))
                        {
                            _stepErrors.Add(item.Name + " 引用 " + r.Name);
                        }
                    }
                    notes.Add(item.Name + ":refs=" + refs.Length);
                }
                catch (Exception ex)
                {
                    notes.Add(item.Name + ":skip(" + ex.GetType().Name + ")");
                }
            }

            // 注意：IL2CPP 下 GetReferencedAssemblies 可能不支持（记录 skip）；外部脚本用 DLL 字节串复核。
            _stepDetail = string.Join("; ", notes);
            yield break;
        }

        // ═════════════════════════════ 工具 ═══════════════════════════════════════════════════════════

        private void BuildOwnHost()
        {
            _coroutineHost = _behaviourGo.GetComponent<UnityCoroutineHost>();
            if (_coroutineHost == null) _coroutineHost = _behaviourGo.AddComponent<UnityCoroutineHost>();

            var uwr = new UnityWebRequestTransport(_coroutineHost);
            IStreamingHttpTransport transport;
            if (RealMode)
            {
                _rewrite = null;
                transport = new RealGatewayTransport(uwr, "https://api.deepseek.com", RealGateway, ModelId, RealModel);
            }
            else
            {
                _rewrite = new RewriteTransport(uwr, "https://api.deepseek.com", ServerPrefix);
                transport = _rewrite;
            }
            var root = Path.Combine(Application.persistentDataPath, "PiUnityAgent", "verify-host");
            _ownHost = new UnityHost(root, transport, new QueueMainThread(), null);
            _ownSessionHost = new SessionHost(_ownHost, new PiSettings(), "w1");
        }

        private void SetScenario(string name)
        {
            if (!RealMode && _rewrite != null) _rewrite.Scenario = name;
        }

        private IEnumerator CreateOwnSession(string key, ITool[] tools)
        {
            var options = new AgentSessionOptions(key, "sys", tools)
            {
                Model = new ModelOptions { Default = new ModelRef(ProviderId, ModelId) },
            };
            var createTask = _ownSessionHost.GetOrCreateSessionAsync(key, options, CancellationToken.None);
            yield return WaitFor(createTask, 20f, "own GetOrCreateSessionAsync(" + key + ")");
            _lastSession = createTask.GetAwaiter().GetResult();

            var keyTask = _lastSession.Credentials.SetApiKeyAsync(ProviderId, ApiKey, CancellationToken.None);
            yield return WaitFor(keyTask, 5f, "SetApiKeyAsync");
            _ownSessions[key] = _lastSession;
        }

        private void Record(string id, bool ok, string detail)
        {
            if (!ok) _failed++;
            var line = id + "|" + (ok ? "PASS" : "FAIL") + "|" + detail;
            _results.AppendLine(line);
            UnityEngine.Debug.Log("VERIFY|" + line);
        }

        private static string Join(string detail, List<string> errors)
            => detail + " || " + string.Join(" ; ", errors);

        private static string Describe(Exception ex)
        {
            if (ex == null) return "null";
            var inner = ex is AggregateException agg && agg.InnerException != null ? agg.InnerException : ex;
            return inner.GetType().Name + ": " + (inner.Message ?? string.Empty).Replace("\n", " ").Replace("|", "/");
        }

        private static IEnumerator WaitFor(Task task, float timeoutSeconds, string what)
        {
            var sw = Stopwatch.StartNew();
            while (!task.IsCompleted)
            {
                if (sw.Elapsed.TotalSeconds > timeoutSeconds)
                    throw new TimeoutException("等待超时：" + what + "（" + timeoutSeconds + "s）");
                yield return null;
            }
        }

        private static IEnumerator WaitUntil(Func<bool> condition, float timeoutSeconds, string what)
        {
            var sw = Stopwatch.StartNew();
            while (!condition())
            {
                if (sw.Elapsed.TotalSeconds > timeoutSeconds)
                    throw new TimeoutException("条件超时：" + what + "（" + timeoutSeconds + "s）");
                yield return null;
            }
        }

        private static string TextOf(Message message)
        {
            switch (message)
            {
                case UserMessage user: return TextOf(user.Content);
                case AssistantMessage assistant: return TextOf(assistant.Content);
                case ToolResultMessage toolResult: return TextOf(toolResult.Content);
                default: return string.Empty;
            }
        }

        private static string PartialTextOf(Message message)
        {
            switch (message)
            {
                case UserMessage user: return TextOf(user.Content);
                case AssistantMessage assistant: return TextOfAny(assistant.Content);
                case ToolResultMessage toolResult: return TextOf(toolResult.Content);
                default: return string.Empty;
            }
        }

        private static string TextOfAny(IReadOnlyList<ContentBlock> blocks)
        {
            var sb = new StringBuilder();
            foreach (var block in blocks)
            {
                if (block is TextContent text) sb.Append(text.Text);
                else if (block is ThinkingContent thinking) sb.Append(thinking.Thinking);
            }
            return sb.ToString();
        }

        private static string TextOf(MessageContent content)
            => string.Concat(content.ToBlocks().OfType<TextContent>().Select(block => block.Text));

        private static string TextOf(IReadOnlyList<ContentBlock> blocks)
            => string.Concat(blocks.OfType<TextContent>().Select(block => block.Text));

        private sealed class Evt
        {
            public Evt(AgentSessionEventKind kind, int threadId, int frame)
            {
                Kind = kind;
                ThreadId = threadId;
                Frame = frame;
            }

            public AgentSessionEventKind Kind { get; }
            public int ThreadId { get; }
            public int Frame { get; }
        }

        private sealed class CountingFramePump : IFramePump
        {
            private int _count;

            public int Count => Volatile.Read(ref _count);

            public void OnFrame(long nowTicks)
            {
                Interlocked.Increment(ref _count);
            }
        }
    }
}
