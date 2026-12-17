using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Facts;
using PiUnityAgent.Runtime.Host.Assembly;
using PiUnityAgent.Runtime.Types;

namespace PiUnityAgent.Runtime.Host;

// ISessionHost 的唯一实现（18 §ISessionHost / spec §4.1）：_live 容器 + 换档五步 + 全关 + 单删。
// 本阶段（P5.1）唯一有真实行为的类；P5.2 起它还负责三件接线：给每个会话注入 store（路径 = World_<worldId> +
// sanitize(key)）、关闭时对每个会话真 flush、单删时真删文件。P5.8 收口：会话自身 55 个成员已全部接线（无阶段号 throw），
// 容器关闭路径按场景给 SessionClosing 原因（SetWorld → WorldChanged；CloseAll / DisposeAsync → Shutdown；Delete 走 DisposeAsync 默认 ModRequested）。
// 唯一有并发语义的地方：五步换档与 GetOrCreate 必须串行，否则换档窗口里来的 GetOrCreate 会拿到旧档的会话
// （新会话带着旧档的 store 进新档：串档且不报错，17 §二之三 10 / ledger Ruling 1）。
// P5.9：实现 IFramePump（不是 ISessionHost 成员，5 成员不动）——构造时若宿主实现 IFramePumpHost 就注册自己；
// DisposeAsync 注销一次（含异常路径；Interlocked 标记）；OnFrame 对每个已完成装配的 live 会话调 AgentSession.OnFrame（Drain(64)）。

/// <summary>会话容器与入口（<c>18</c> §<c>ISessionHost</c>，<b>5 个成员 + 销毁</b>，spec §4.1）。</summary>
/// <remarks>
/// <para><b>为什么它不是 <see cref="IPiUnityHost"/></b>（<c>18</c> §二）：那一个是四样<b>环境</b>能力（由 Hosts.* 实现、
/// 换宿主不改 Runtime），这一个是<b>容器</b>（由 Runtime 实现、mod 只经它拿会话）。两个接口一个都不认识对方。</para>
/// <para><b>五个成员共用一把门</b>（<c>SemaphoreSlim(1,1)</c>）：<see cref="GetOrCreateSessionAsync"/> 也<b>全程持门</b>，
/// 不做"快路径在门外 + 门内再查一次"的双重检查——换档的第一步到第五步之间 <c>_live</c> 里还留着旧档的 key，
/// 门外的快路径会直接返回旧对象（新会话带着旧档的 store 进新档：串档且不报错，P5.1 ledger Ruling 1）。
/// <b>注意顺序调用的 T12 测不出这件事</b>：换档里可能真的 <c>await</c> 的只有 ③ 的 flush（P5.2 接线），
/// 而它在内存 store 上同步完成，所以顺序调用的测试仍造不出 in-flight 窗口（门外快路径的变异体 9/9 全绿，实测）。
/// <b>代价</b>：<c>GetOrCreate</c> 被串行化；它一次调用背后是读盘或造七个对象，本阶段不是热路径。</para>
/// <para><b>这道门由 T12 的真并发版兜住</b>：测试用反射把 <c>_live</c> 里那个 Lazy 换成一个<b>不会自己完成</b>的
/// <c>TaskCompletionSource</c>，换档于是真的停在 ④，此时 <c>GetOrCreate</c> 必须排队。删门 / 加门外快路径都会让那条
/// 测试变红（两者都实测过）。反射只在测试侧——生产代码没有为测试开任何钩子。</para>
/// <para><b><c>_live</c> 的字典类型是 <c>18</c> §二 给的形状</b>（<c>ConcurrentDictionary&lt;string, Lazy&lt;Task&lt;IAgentSession&gt;&gt;&gt;</c>）。
/// 门已经把装配串行化了，字典的并发保证是<b>第二道</b>（防的是将来有人绕开门写它），不是主防线。</para>
/// <para><b>换档（<see cref="SetWorldAsync"/>）与全关（<see cref="CloseAllAsync"/>）只差最后一步</b>：前者在五步走完之后改
/// <see cref="WorldId"/>，后者不动它（"读另一个存档" vs "退回主菜单"）。五步顺序不可拆，所以必须是方法而不是"改一个属性"
/// （<c>17</c> §二之三 10 / <c>20</c> §10.3）。</para>
/// </remarks>
public sealed class SessionHost : ISessionHost, IFramePump
{
    private readonly IPiUnityHost _host;

    // 帧泵的宿主注册面（P5.9 spec §4.3）：宿主实现 IFramePumpHost 时在 ctor 末位注册、DisposeAsync 注销一次；
    // 不实现（如 TestHost）时为 null，行为与 P5.8 相同（测试手动 Drain 仍可）。
    private readonly IFramePumpHost? _pumpHost;

    // 注销只做一次（Interlocked.Exchange 置位）：首次 DisposeAsync 即便 CloseLiveAsync 抛也已注销；
    // 重复 DisposeAsync / 并发 DisposeAsync 不再重复调 UnregisterFramePump。
    private int _framePumpUnregistered;

    // 每 mod root 一份的 Host 级配置（18 §PiSettings）。P5.8 起经 GetOrCreateSessionAsync → AgentSessionFactory.BuildAsync
    // → AgentLoop 下传（HealthPolicy / RetryPolicy 已在 loop 上生效）；MaxConcurrentRuns / ColdAfter / IdleThreadTimeout 仍归后续阶段。
    private readonly PiSettings _settings;

    // 崩溃日志（P5.8 spec §4.8.2）：每容器一份（共享 host 根的 crashes.json，跨会话）；工厂与打开的会话都用它。
    private readonly CrashLog _crashLog;

    // 生产路径为 null（零开销）：关闭五步的 ①②③ 只往这里记名字，没有别的观测口（spec §4.1）。
    private readonly AssemblyTrace? _trace;

    // 模型运行时（spec §4.2）：P5.5 起每容器一份、恒非 null——生产 ctor 经 CreateDefaultModelRuntime 自建
    // （宿主同时实现 IWorkspaceRootSource + ISecretProtector → ModelRuntime 走 EncryptedCredentialStore；
    // 否则 new ModelRuntime(host) 用 InMemoryCredentialStore），测试经 internal 5 参 ctor 注入 TestModelRuntime。
    // 它同时是 IModelPort（loop 的 ④ 解析）与四个窄口（ModelCatalog / Credentials / ModelCatalogAdmin / LlmGateway）
    // 的宿主；GetOrCreateSessionAsync 把它原样转给工厂。与 _trace 同一口径：它是装配参数、按容器一份。
    private readonly ModelRuntime _models;

    // 容器。key 是业务键（"yaolao/chat"，D-257），不是存储路径；同 key 必须同对象——两体会同时写同一个 entries 文件。
    private readonly ConcurrentDictionary<string, Lazy<Task<IAgentSession>>> _live =
        new ConcurrentDictionary<string, Lazy<Task<IAgentSession>>>();

    // 一把门管全部五个成员：GetOrCreate / SetWorld / CloseAll / Delete / Dispose（spec §4.1 "切换期间的并发" 只点了前三个，
    // 后两个也持门是更严的那一侧——删除与换档并发会让同一个会话被关两次，现在幂等、P5.4 起未必）。
    private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);

    private string _worldId;
    private bool _disposed;

    /// <summary>生产入口：不接装配 trace（零开销）、经 <see cref="CreateDefaultModelRuntime"/> 自建模型运行时（spec §4.2 / §4.10 / §4.11）。</summary>
    public SessionHost(IPiUnityHost host, PiSettings settings, string worldId)
        : this(host, settings, worldId, null)
    {
    }

    /// <summary>测试入口：接一个 <see cref="AssemblyTrace"/>，用它数"装配了几次"与"关闭五步走到了哪一步"；模型运行时自建。</summary>
    /// <remarks>
    /// <para><paramref name="trace"/> 可空：它只是观测口，不是运行必需。生产路径走上面那个 <c>public</c> 构造（传 <c>null</c>）。</para>
    /// <para><b>三个引用参数在门口校验</b>：它们没有合法默认值——<c>host</c> 为 <c>null</c> 会在 P5.2 读盘时炸成
    /// <see cref="NullReferenceException"/>（离出错点几十层），<c>worldId</c> 为 <c>null</c> 直接违反
    /// <see cref="WorldId"/> 的非空注解。早失败，错误信息指向调用方。</para>
    /// </remarks>
    internal SessionHost(IPiUnityHost host, PiSettings settings, string worldId, AssemblyTrace? trace)
        : this(host, settings, worldId, trace, null)
    {
    }

    /// <summary>测试入口：接 <see cref="AssemblyTrace"/> + 模型运行时（spec §4.2 / §4.10；走 <c>TestModelRuntime.ForFaux</c> 端到端跑 run）。</summary>
    /// <remarks>重载而不是改 4 参签名：既有测试的 4 参调用点一个字不动。参数顺序沿用 4 参 ctor，新参数追加在末位。
    /// <paramref name="models"/> 传 <c>null</c> = 经 <see cref="CreateDefaultModelRuntime"/> 自建（与生产入口同口径）。</remarks>
    internal SessionHost(IPiUnityHost host, PiSettings settings, string worldId, AssemblyTrace? trace, ModelRuntime? models)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _worldId = worldId ?? throw new ArgumentNullException(nameof(worldId));
        _trace = trace;
        _crashLog = new CrashLog(_host.Files);
        // 顺序：先判空赋值 _host，再拿它建运行时（new ModelRuntime(null) 的 ArgumentNullException 会指向 models 而不是 host）。
        _models = models ?? CreateDefaultModelRuntime(_host);

        // 帧泵注册（P5.9 spec §4.3）：所有 ctor 都汇聚到这里；宿主可选实现 IFramePumpHost，
        // 不支持就只是不注册（不抛、不改任何既有行为）。
        if (_host is IFramePumpHost p)
        {
            _pumpHost = p;
            p.RegisterFramePump(this);
        }
    }

    /// <inheritdoc />
    /// <remarks>读不加门：引用赋值是原子的；写点在 <see cref="SetWorldAsync"/> 的门内最后一句，之后才 <c>Release</c>——
    /// 所以任何"看到换档那个 Task 已完成"的一方，读到的都是新档。</remarks>
    public string WorldId => _worldId;

    /// <summary>测试用：<c>_live</c> 里现有几个条目（不是"几个能跑的会话"——空壳阶段两者等同）。</summary>
    /// <remarks><b>不算 5 个对外成员</b>：<c>internal</c> 不进 public 面，只给同程序集的测试看（同 <see cref="AgentSession.Key"/> 的口径）。</remarks>
    internal int LiveCount => _live.Count;

    /// <inheritdoc />
    /// <remarks>
    /// <para><b>五步（spec §4.1 / §4.9）</b>：① 标记 closing → ② Abort → ③ flush → ④ 逐个 <c>DisposeAsync</c> → ⑤ 移出 <c>_live</c>；
    /// <b>然后</b>才改 <see cref="WorldId"/>。旧档的文件<b>不删</b>（读另一个存档不改写上一个）。</para>
    /// <para><b>②②′③④ 全在 <c>DisposeAsync</c> 里（spec §4.9）</b>：<see cref="CloseLiveAsync"/> 对每个 live session
    /// 只调 <c>BeginClosing()</c>（第 ① 步前置）+ <c>DisposeAsync</c>（abort → 等门 → flush → 拆件）。
    /// <b>容器不再单独调 <c>FlushAsync</c></b>——那会在 abort 之前刷盘（spec §4.9 的 ②′ 顺序），而把五步拆到两个类里
    /// 谁都能调反；<b>①②③ 仍只记 trace</b>，真正的动作在调用点 / <c>DisposeAsync</c> 内部。</para>
    /// <para><b><paramref name="ct"/> 只用在门外的等待</b>：五步本身不可拆（拆到一半就串档），所以 <c>DisposeAsync</c>
    /// 不接受取消；flush 用 <c>CancellationToken.None</c>（销毁不设取消窗口，半截的 flush 与没 flush 一样糟）。</para>
    /// </remarks>
    public async Task SetWorldAsync(string worldId, CancellationToken ct)
    {
        if (worldId is null) throw new ArgumentNullException(nameof(worldId));

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            await CloseLiveAsync(ct, SessionCloseReason.WorldChanged).ConfigureAwait(false);

            // 第 ⑤ 步之后才改档：反了就是"新档的会话还没关、旧档的文件已经换了根"。
            // ⚠️ 这一行必须在五步之后：提到前面会让旧档的会话在关闭时读到新档（P5.1 无自动断言，spec §9.3 的人工项）
            _worldId = worldId;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para><b>同 key 必返同一对象</b>（<c>18</c> §二）：两体会同时写同一个 entries 文件——"写错人，而且不报错"。</para>
    /// <para><b>全程持门</b>（Ruling 1）：不做"门外快路径 + 门内复查"。换档本身在 P5.1 没有真 <c>await</c> 点
    /// （空壳 <c>DisposeAsync</c> 同步完成），所以<b>顺序调用</b>造不出 in-flight 窗口、区分不了"排队"与"后到"；
    /// T12 的真并发版改成测试侧注入一个不会完成的 Lazy（见类型 remarks），没有门或加了门外快路径都会让它红（实测）。<b>代价</b>：串行化。</para>
    /// <para><b><paramref name="options"/> 为 <c>null</c> = 最小配置</b>（spec §4.6）：归一化落在
    /// <see cref="AgentSessionOptions.Minimal"/>，本类不知道"最小"长什么样。归一化在<b>建条目时</b>做，所以同一个 key 的
    /// 后来者不管传什么 options 都拿到第一次那份（同 key 同对象的必然结果）。</para>
    /// <para><b>装配失败不留条目</b>：<see cref="Lazy{T}"/> 会把工厂抛的异常<b>永久缓存</b>，而
    /// <see cref="AgentSessionFactory.BuildAsync"/> 的失败（<c>ct.ThrowIfCancellationRequested</c> / 装配期的真实失败点
    /// （store 读盘失败 / 扩展初始化抛 / header 坏））现在<b>经由返回的 Task 上抛</b>
    /// （P5.2 起它是 async 的：读盘那一步不可能同步抛）。Lazy 缓存的是一颗 faulted task，效果与同步抛一样。
    /// 条目留在 <c>_live</c> 里就等于这个 key 永久死了：
    /// 后来者不管传什么 options 都拿到第一次那个异常，<see cref="DeleteAsync"/>（先 <c>await entry.Value</c>）、
    /// <see cref="CloseAllAsync"/>、<see cref="DisposeAsync"/> 全跟着抛，容器永远到不了 disposed。所以失败即摘条，
    /// 下一次调用重新装配。异常<b>原样上抛</b>——换一个类型会盖掉"哪一步坏的"。</para>
    /// <para><b>store 在归一化之后注入</b>（spec §4.9）：<c>normalized with { Store = ... }</c> 只补空的，
    /// 调用方自己给的 store 原样尊重。<c>JsonlSessionStore.Sanitize(key)</c> 是路径里唯一需要转义的一段。</para>
    /// </remarks>
    /// <exception cref="ObjectDisposedException">容器已销毁（T7）。</exception>
    public async Task<IAgentSession> GetOrCreateSessionAsync(
        string key,
        AgentSessionOptions? options,
        CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();

            var normalized = options ?? AgentSessionOptions.Minimal(key);

            // store 由容器注入（spec §4.9 / D-043 seam）：路径要 worldId + host.Files，两样都在容器手里，
            // 工厂没有。归一化之后再铺一层——调用方自己带了 store（测试的注入、别的实现）就原样尊重，不覆盖。
            var opts = normalized with
            {
                Store = normalized.Store ?? new JsonlSessionStore(
                    _host.Files, $"World_{_worldId}/sessions/{JsonlSessionStore.Sanitize(key)}.jsonl"),
            };

            // 门在手，本方法全程持门：_live 的唯一写者就是这里，所以"建之前不在表里"的判定没有竞态。
            // 轮转只对**新建条目**触发：已 live 的会话直接返回，不读档 / 不删主档 / 不 ResetAfterRotation——
            // 否则同 key 每次 GetOrCreateSessionAsync 在 >32 MB 时都会（mod 每轮都调）把正在跑的会话清空或撞上在飞 Append。
            var createdNew = !_live.ContainsKey(key);

            // ExecutionAndPublication 是 Lazy 的默认模式，写出来是为了钉住"只初始化一次"：
            // 换成 PublicationOnly 就等于允许造两个（第二次覆盖第一次），正是本成员要防的。
            // 捕获的是 opts 不是 normalized：Lazy 的 lambda 可能在"建条目"很久之后才执行（并发下排队），
            // 拿 normalized 会让 store 注入整个丢掉——会话不落盘，而且没有任何报错。
            var entry = _live.GetOrAdd(
                key,
                k => new Lazy<Task<IAgentSession>>(
                    () => AgentSessionFactory.BuildAsync(k, opts, _worldId, _host, _trace, ct, _models, _settings, _crashLog),
                    LazyThreadSafetyMode.ExecutionAndPublication));

            IAgentSession session;
            try
            {
                session = await entry.Value.ConfigureAwait(false);
            }
            catch
            {
                // 失败要把 _live 里的条目摘掉——Lazy 会把异常永久缓存，
                // 不摘的话这个 key 就永久死了（删不掉、关不掉、dispose 不掉）。
                // 门在手：本方法全程持门，_live 的唯一写者就是这里，所以摘的一定是刚失败那一条。
                _live.TryRemove(key, out _);
                throw;   // 异常原样上抛：换类型会盖掉"哪一步装配坏了"。
            }

            // P6 轮转（spec §4.12）：**仅新建条目**在装配完成后若宿主给了工作区根且主档超阈值 → 先归档校验再删主档、换新段。
            // 进程级 Gate 串行（同一主档的归档命名不能两个会话同时抢）；轮转失败不阻断打开（非取消异常吞掉并记诊断），
            // 取消（ct 已取消 / 轮转中被取消）按取消语义透传。会话已在 _live、文件未动（SessionRotation 保证）。
            var root = (_host as IWorkspaceRootSource)?.WorkspaceRoot;
            if (createdNew && !string.IsNullOrEmpty(root) && session is AgentSession concrete)
            {
                await SessionRotation.Gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    try
                    {
                        await SessionRotation.RotateIfNeededAsync(root!, _host.Files, concrete.Facts, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;   // 取消照常上抛（归档已清理 / 主档未动）
                    }
                    catch (Exception ex)
                    {
                        // 轮转异常不阻断打开（spec §4.12-4），但失败要对作者可见：只记异常类型名，不记正文。
                        concrete.Facts.ReportDiagnostic("会话轮转失败：异常：" + ex.GetType().Name);
                    }
                }
                finally
                {
                    SessionRotation.Gate.Release();
                }
            }

            return session;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para><b>顺序照 <c>18</c> L305 / spec §4.1：先关闭（五步）→ 再删文件 → <b>最后</b>从 <c>_live</c> 移出</b>。
    /// 反过来的话，"关闭失败"时条目已经被摘掉——容器外还活着一份、容器里也没了，既不可重试也无人持有。先关后删让失败停在
    /// "条目还在"（可重试）。P5.2 接上删文件之后这是**唯一**能分辨的失败语义
    /// （<c>FactWiringTests.Delete_removes_the_session_file</c> 钉的是成功侧：文件真的没了）。</para>
    /// <para><b>store 在 <c>DisposeAsync</c> <u>之前</u>取</b>：<see cref="SessionFacts.Dispose"/> 会把它的 <c>_store</c>
    /// 置 <c>null</c>（"已释放"的口径），所以"Dispose 之后再读 <c>session.Facts.Store</c>"恒为 <c>null</c>——
    /// 那样文件永远不会被删，而 <see cref="DeleteAsync"/> 照样返回 <c>true</c>。这是最贵的一种假成功。</para>
    /// <para><b>删文件失败 → 不 <c>TryRemove</c></b>：异常上抛、条目留在 <c>_live</c>，第二次调用才可能把文件真删掉。
    /// 两个细节缺一不可：① <c>DeleteAsync</c> 在 <c>DisposeAsync</c> 之后，所以第二次进来时
    /// <c>Facts.Store</c> 已经是 <c>null</c>——store 得从 <see cref="AgentSession.Options"/> 回退取（注入的那一份，
    /// <c>Dispose</c> 不清它）；② <c>DisposeAsync</c> 幂等，第二次调用直接返回，不会重复 flush。
    /// 只做 ① 不做"失败不摘条"、或只做后者不做 ①，第二次调用都是"返回 true 而文件还在"。</para>
    /// <para><b>只查不删</b>：<c>TryGetValue</c> 只是为了拿条目，<c>TryRemove</c> 在 <c>DisposeAsync</c> 之后；
    /// 它的返回值不看——门在手，<c>_live</c> 的唯一写者就是本方法。</para>
    /// <para><b>①②③ 与换档同一套名字</b>（<see cref="TraceCloseSteps"/>）：单删也是"先标记 → 再 abort → 再 flush → 才释放"，
    /// 只是作用在一个会话上而不是 <c>_live</c> 全体。③ 的 flush 在这里由 <c>DisposeAsync</c> 内部做（它同样先 flush 再拆）。</para>
    /// </remarks>
    /// <exception cref="ObjectDisposedException">容器已销毁。</exception>
    public async Task<bool> DeleteAsync(string key, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();

            // 只查，不删：此时还不知道关得掉关不掉。
            if (!_live.TryGetValue(key, out var entry)) return false;

            var session = await entry.Value.ConfigureAwait(false);

            // 先关闭（五步的 ①②③；③ 是 P5.2 接上的真 flush，①② 仍只记 trace）。
            TraceCloseSteps();

            // store 必须在 DisposeAsync 之前取：SessionFacts.Dispose 会把 _store 置 null
            // （"已释放"的口径），之后再读 Facts.Store 恒为 null，文件就永远删不掉。
            // Facts 是 internal（不进 55 个成员）：容器与装配同程序集，转回具体类型才看得见。
            // _live 里的条目只由 AgentSessionFactory 造（唯一实现），这次转型在生产路径上不会失败。
            var concrete = (AgentSession)session;

            // 两个来源指同一个对象，差别只在"何时还能读到"：Facts.Store 在 Dispose 之后恒为 null，
            // 而"删文件失败 → 不 TryRemove → 重试"要求第二次调用仍拿得到 store（会话已经关过了）。
            // Options.Store 是装配时注入的那一份，record 的 init 属性，Dispose 不清它。
            var store = concrete.Facts.Store ?? concrete.Options.Store;

            // 经 IAsyncDisposable 调：IAgentSession 同时继承了 IAgentSessionAdmin 与 IAsyncDisposable 的
            // 同名无参 DisposeAsync（两者在源接口上各声明一次），直接写 session.DisposeAsync() 是 CS0121 二义。
            // 实现侧只有一个方法（AgentSession 的注释已说明），所以转成哪个都能调到同一份实现。
            await ((IAsyncDisposable)session).DisposeAsync().ConfigureAwait(false);

            // 关掉了才删文件（顺序见 remarks）：Dispose 之后、TryRemove 之前。
            // 删文件抛 → 异常上抛、TryRemove 不执行：条目留在 _live（可重试），文件还在盘上，
            // 第二次调用会重新走这一遍（DisposeAsync 幂等，直接返回；store 从 Options.Store 拿）。
            if (store is not null) await store.DeleteAsync(ct).ConfigureAwait(false);

            // 关掉了才移出。关闭抛了就走不到这里——条目留在 _live 里（可重试），这正是"先关后删"要的失败语义。
            _live.TryRemove(key, out _);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para><b>五步同 <see cref="SetWorldAsync"/>，但不改 <see cref="WorldId"/></b>：退回主菜单不换档——
    /// 换档是"读另一个存档"，两者在调用方是两件事（<c>18</c> §<c>ISessionHost</c>）。</para>
    /// <para><b>销毁之后再调不抛</b>：它本身就是销毁路径（<see cref="DisposeAsync"/> 走同一个私有实现），
    /// 抛了会让 <c>DisposeAsync</c> 不再幂等。空容器上关闭 = 只记 ①②③ 三条 trace。</para>
    /// </remarks>
    public async Task CloseAllAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await CloseLiveAsync(ct, SessionCloseReason.Shutdown).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>销毁容器：先关光所有会话（五步），再标记"不再接收 <see cref="GetOrCreateSessionAsync"/>"。幂等。</summary>
    /// <remarks>
    /// <para><b>顺序是"先关再标记"</b>（spec §4.1 的"<c>CloseAllAsync</c> + 标记不可用"）：反过来的话，
    /// 关闭途中若某个会话 <c>DisposeAsync</c> 抛，容器已被标死、剩下的会话再也关不掉。</para>
    /// <para><b>门自己不 Dispose</b>：<c>SemaphoreSlim</c> 不访问 <c>AvailableWaitHandle</c> 时不持 OS 句柄；
    /// 而"第二次 <c>DisposeAsync</c> 直接返回"必须能先等到门——门一销毁，第二次调用会抛
    /// <see cref="ObjectDisposedException"/>，幂等就没了。代价：一个 <c>SemaphoreSlim</c> 对象陪到 GC。</para>
    /// <para><b>五步里 ④ 若抛</b>：异常原样上抛（不吞），但 <c>_live</c> 已经在 <c>finally</c> 里清空——
    /// 容器不变量（"关闭之后 <c>_live</c> 空"）优先于"某个会话关失败"。</para>
    /// </remarks>
    public async ValueTask DisposeAsync()
    {
        // 只有首次进入关闭路径的调用才注销帧泵（含 CloseLiveAsync 抛的异常路径）；重复调用的 unregister 保持 false。
        var unregister = false;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_disposed)
            {
                try
                {
                    // 销毁 = 关闭 + 标记，与 SetWorldAsync 同一套五步。这里没有 ct 可用（IAsyncDisposable 的无参形状），
                    // 所以给 None：销毁不设取消窗口，半截的关闭与没关闭一样糟。原因 = Shutdown（spec §4.8.3）。
                    await CloseLiveAsync(CancellationToken.None, SessionCloseReason.Shutdown).ConfigureAwait(false);
                    _disposed = true;
                }
                finally
                {
                    unregister = true;   // 首次尝试无论成败都要摘掉帧泵：已销毁的容器不该再被宿主每帧推
                }
            }
        }
        finally
        {
            _gate.Release();
            if (unregister) UnregisterOnce();
        }
    }

    /// <summary>帧泵入口（<see cref="IFramePump"/>，P5.9 spec §4.3）：宿主每帧对每个装配完成的 live 会话调一次 <see cref="AgentSession.OnFrame"/>。</summary>
    /// <param name="nowTicks"><c>Stopwatch.GetTimestamp()</c> 口径（本阶段只透传，Task 5 的看门狗消费）。</param>
    /// <remarks>
    /// <para><b>只碰已完成装配的条目</b>：<see cref="Lazy{T}.IsValueCreated"/> 为 false（装配中）或 Task 未成功完成（失败 / 取消）的条目
    /// 一律跳过——<c>OnFrame</c> 不阻塞、不触发 Lazy 工厂、不抛（帧泵在宿主帧循环里，不能被一个坏会话拖死）。</para>
    /// <para><b><c>_live</c> 不持门</b>：先 <see cref="ConcurrentDictionary{TKey, TValue}.ToArray"/> 拍快照再遍历，
    /// 与换档 / 全关并发时也不会枚举到一半被改；单个会话的异常吞掉，不影响同帧其余会话。</para>
    /// </remarks>
    public void OnFrame(long nowTicks)
    {
        var entries = _live.ToArray();
        foreach (var entry in entries)
        {
            var lazy = entry.Value;
            if (!lazy.IsValueCreated) continue;          // 装配中的条目：不触发 Lazy 工厂、不阻塞
            var task = lazy.Value;
            if (!task.IsCompletedSuccessfully) continue; // 装配失败 / 取消的条目：不读 Result（会抛）

            if (task.Result is AgentSession s)
            {
                try
                {
                    s.OnFrame(nowTicks);
                }
                catch
                {
                    // 帧泵不因一个会话坏掉（spec §4.3）：其余会话与宿主帧循环继续。
                }
            }
        }
    }

    /// <summary>默认模型运行时（spec §4.11）：宿主同时给存档根与保护器 → 凭据走 <see cref="EncryptedCredentialStore"/>（<c>&lt;root&gt;/auth.json</c> 密文）；否则 <see cref="InMemoryCredentialStore"/>（只内存）。</summary>
    /// <remarks>两个可选接缝（<see cref="IWorkspaceRootSource"/> / <see cref="ISecretProtector"/>）都由宿主自愿实现：
    /// 缺任一个都退回内存凭据存储——<b>绝不</b>把明文 key 落盘。构造 <see cref="EncryptedCredentialStore"/> 只读文件，不建目录、不写盘。</remarks>
    private static ModelRuntime CreateDefaultModelRuntime(IPiUnityHost host)
    {
        var root = (host as IWorkspaceRootSource)?.WorkspaceRoot;
        var protector = host as ISecretProtector;
        if (!string.IsNullOrEmpty(root) && protector is not null)
            return new ModelRuntime(host, new EncryptedCredentialStore(Path.Combine(root!, "auth.json"), protector));
        return new ModelRuntime(host);
    }

    /// <summary>注销帧泵：只调一次（<see cref="Interlocked.Exchange(ref int, int)"/> 置位），宿主不支持 <see cref="IFramePumpHost"/> 时是 no-op。</summary>
    /// <remarks>注销不存在的泵是 no-op、不抛由宿主保证（<see cref="IFramePumpHost.UnregisterFramePump"/> 的契约）。</remarks>
    private void UnregisterOnce()
    {
        if (_pumpHost is not null && Interlocked.Exchange(ref _framePumpUnregistered, 1) == 0)
            _pumpHost.UnregisterFramePump(this);
    }

    /// <summary>换档五步的 ①–⑤（spec §4.1 / §4.9）：<b>调用方必须已持门</b>，本方法不改 <see cref="WorldId"/>。</summary>
    /// <remarks>
    /// <para><b>每个会话只调 <c>BeginClosing()</c> + <c>DisposeAsync</c></b>（spec §4.9）：① 的前置在容器侧（本方法），
    /// ② abort → ②′ 等门 → ③ flush → ④ 拆件全在 <c>AgentSession.DisposeAsync</c> 里——<b>五步只在一个方法里</b>，
    /// 容器只负责第 ① 步的前置与第 ⑤ 步。<b>容器不再单独 flush</b>：那会发生在 abort 之前（旧写法的顺序 bug）。</para>
    /// <para><b>一个会话抛了不跳过其余（<c>23</c> 附二）</b>：每个会话的 <c>BeginClosing</c> 与 <c>DisposeAsync</c> 各自包一层，
    /// 第一个异常记下来、<b>继续关下一个会话</b>，全部走完再上抛。<b>⑤ 仍在 <c>finally</c></b>：容器不变量
    /// （"关闭之后 <c>_live</c> 空"）优先于"某个会话关失败"。反过来写（第 n 个抛 → n+1 之后整个跳过）的后果是
    /// "容器空了、部件全泄漏"。</para>
    /// <para><b><paramref name="ct"/> 在本方法里不再使用</b>：flush 已收进 <c>DisposeAsync</c>，那里是 <c>CancellationToken.None</c>。
    /// 保留参数是为了让调用方（换档 / 全关 / 销毁）的取消语境在签名上仍然可见——真正的取消点只剩门外那次 <c>WaitAsync</c>。</para>
    /// <para><b>关闭原因</b>（spec §4.8.3）：<paramref name="reason"/> 原样交给每个会话的 <c>BeginClosing(reason)</c>
    /// 并随首次 <c>SessionClosing</c> 发出——<see cref="SetWorldAsync"/> → <c>WorldChanged</c>，
    /// <see cref="CloseAllAsync"/> / <see cref="DisposeAsync"/> → <c>Shutdown</c>；<see cref="DeleteAsync"/> 不走本方法
    /// （裸 <c>DisposeAsync</c> 默认 <c>ModRequested</c>）。</para>
    /// <para><b>测试覆盖</b>：<see cref="DeleteAsync"/> 那一条读 ①②③ 三个名字（单删与换档共用同一套）；
    /// ③ 真的刷了盘由 <c>FactWiringTests.Set_world_flushes_before_switching</c> 钉（它卡住 store 的 flush，
    /// 换档必须停在那里、且停下时 <see cref="WorldId"/> 还是旧档）。</para>
    /// </remarks>
    private async Task CloseLiveAsync(CancellationToken ct, SessionCloseReason reason)
    {
        TraceCloseSteps();
        _ = ct;   // 取消窗口只剩门外那次 WaitAsync；DisposeAsync 里的 flush 用 None（spec §4.9）

        Exception? failure = null;

        try
        {
            // 对每个 live session 关闭。_live.Values 是快照，且门在手，循环期间没有别的写者。
            foreach (var entry in _live.Values)
            {
                var session = await entry.Value.ConfigureAwait(false);

                // ① 标 closing、拒收新触发、发 SessionClosing{reason}（幂等；DisposeAsync 内部还会用 ModRequested 再调一次，
                // 但首次原因优先、不重复发）。容器只负责这第 ① 步的前置与第 ⑤ 步（spec §4.9）——必须在 DisposeAsync 之前，新触发立刻被拒。
                try
                {
                    ((AgentSession)session).BeginClosing(reason);
                }
                catch (Exception ex)
                {
                    failure ??= ex;   // 先到先得：第一个异常最接近根因
                }

                // ②②′③④ 拆（abort → 等门 → flush → 拆件；内部"每步独立、走完再抛"，所以它抛了也不代表一件没拆）。
                try
                {
                    await ((IAsyncDisposable)session).DisposeAsync().ConfigureAwait(false);  // 二义见 DeleteAsync 的同款注释
                }
                catch (Exception ex)
                {
                    failure ??= ex;
                }
            }
        }
        finally
        {
            // ⑤ 移出 _live（在 ④ 之后，且 ④ 抛了也要走到）。
            _live.Clear();
        }

        // 容器已经清空、每个会话都尽力关过了，这时才把第一个异常原样上抛（换档据此停在旧档）。
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    /// <summary>关闭五步的 ①②③ 三个名字：<b>只记 trace，一个成员都不调</b>。<b>调用方必须已持门。</b></summary>
    /// <remarks>
    /// <para><b>换档与单删共用这三个名字</b>：<see cref="SetWorldAsync"/> / <see cref="CloseAllAsync"/> /
    /// <see cref="DisposeAsync"/> 走 <see cref="CloseLiveAsync"/>，<see cref="DeleteAsync"/> 走自己那一份——三处都是
    /// "先标记 closing → 再 abort → 再 flush → 才真正释放"的同一套顺序，名字分成两套只会让排障时以为有两条关闭路径。</para>
    /// <para><b>差别落在调用点，不在名字上</b>：换档作用在 <c>_live</c> 全体，单删只作用在一个会话——所以这里只收名字、
    /// 不收对象。P5.4 起 <b>② abort 与 ③ flush 都在 <see cref="AgentSession.DisposeAsync"/> 内部</b>（经
    /// <see cref="AgentLoop.QuiesceAsync"/> 与 <c>SessionFacts.FlushAsync</c>，spec §4.9：五步只在一个方法里），
    /// 容器侧的调用点只有 <c>BeginClosing()</c> 前置与 <c>DisposeAsync</c>。名字照旧三次——三条 trace 与单删 / 换档同口径。</para>
    /// </remarks>
    private void TraceCloseSteps()
    {
        _trace?.Step("close:mark");   // ① 标记 closing（P5.4：closing 只拒收新触发）——本阶段只记名
        _trace?.Step("close:abort");  // ② Abort（P5.4 已接线：AgentSession.AbortAsync 转发 AgentLoop.AbortAsync；真正的 abort 在 DisposeAsync 内部）
        _trace?.Step("close:flush");  // ③ flush（P5.2 已接线）——名字先记，真正的 flush 在调用点（CloseLiveAsync / DisposeAsync）
    }

    /// <summary>销毁后拒收（T7）。<b>调用方必须已持门</b>：否则与 <see cref="DisposeAsync"/> 的标记有窗口。</summary>
    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(SessionHost));
    }
}
