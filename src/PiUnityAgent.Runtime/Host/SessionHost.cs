using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Runtime.Contracts;
using PiUnityAgent.Runtime.Host.Assembly;

namespace PiUnityAgent.Runtime.Host;

// ISessionHost 的唯一实现（18 §ISessionHost / spec §4.1）：_live 容器 + 换档五步 + 全关 + 单删。
// 本阶段（P5.1）唯一有真实行为的类——容器逻辑不依赖任何部件的行为（会话本身 55 成员全 throw）。
// 唯一有并发语义的地方：五步换档与 GetOrCreate 必须串行，否则换档窗口里来的 GetOrCreate 会拿到旧档的会话
// （新会话带着旧档的 store 进新档：串档且不报错，17 §二之三 10 / ledger Ruling 1）。

/// <summary>会话容器与入口（<c>18</c> §<c>ISessionHost</c>，<b>5 个成员 + 销毁</b>，spec §4.1）。</summary>
/// <remarks>
/// <para><b>为什么它不是 <see cref="IPiUnityHost"/></b>（<c>18</c> §二）：那一个是四样<b>环境</b>能力（由 Hosts.* 实现、
/// 换宿主不改 Runtime），这一个是<b>容器</b>（由 Runtime 实现、mod 只经它拿会话）。两个接口一个都不认识对方。</para>
/// <para><b>五个成员共用一把门</b>（<c>SemaphoreSlim(1,1)</c>）：<see cref="GetOrCreateSessionAsync"/> 也<b>全程持门</b>，
/// 不做"快路径在门外 + 门内再查一次"的双重检查——换档的第一步到第五步之间 <c>_live</c> 里还留着旧档的 key，
/// 门外的快路径会直接返回旧对象（新会话带着旧档的 store 进新档：串档且不报错，P5.1 ledger Ruling 1）。
/// <b>注意本阶段的 T12 测不出这件事</b>：空壳 <c>DisposeAsync</c> 同步完成，换档没有真 <c>await</c> 点，
/// 顺序调用的测试造不出 in-flight 窗口（门外快路径的变异体 9/9 全绿，实测）。<b>代价</b>：<c>GetOrCreate</c> 被串行化；
/// 它一次调用背后是读盘或造七个对象，本阶段不是热路径。</para>
/// <para><b>这道门由 T12 的真并发版兜住</b>：测试用反射把 <c>_live</c> 里那个 Lazy 换成一个<b>不会自己完成</b>的
/// <c>TaskCompletionSource</c>，换档于是真的停在 ④，此时 <c>GetOrCreate</c> 必须排队。删门 / 加门外快路径都会让那条
/// 测试变红（两者都实测过）。反射只在测试侧——生产代码没有为测试开任何钩子。</para>
/// <para><b><c>_live</c> 的字典类型是 <c>18</c> §二 给的形状</b>（<c>ConcurrentDictionary&lt;string, Lazy&lt;Task&lt;IAgentSession&gt;&gt;&gt;</c>）。
/// 门已经把装配串行化了，字典的并发保证是<b>第二道</b>（防的是将来有人绕开门写它），不是主防线。</para>
/// <para><b>换档（<see cref="SetWorldAsync"/>）与全关（<see cref="CloseAllAsync"/>）只差最后一步</b>：前者在五步走完之后改
/// <see cref="WorldId"/>，后者不动它（"读另一个存档" vs "退回主菜单"）。五步顺序不可拆，所以必须是方法而不是"改一个属性"
/// （<c>17</c> §二之三 10 / <c>20</c> §10.3）。</para>
/// </remarks>
public sealed class SessionHost : ISessionHost
{
    private readonly IPiUnityHost _host;

    // P5.1 不用它（健康阈值 / 冷存 / 并发上限都是 P5.4+ 的产物），但它是构造输入、每 mod root 一份，
    // 现在收下并留住引用，P5.4 起从它读 MaxConcurrentRuns / ColdAfter / IdleThreadTimeout（18 §PiSettings）。
    private readonly PiSettings _settings;

    // 生产路径为 null（零开销）：关闭五步的 ①②③ 只往这里记名字，没有别的观测口（spec §4.1）。
    private readonly AssemblyTrace? _trace;

    // 容器。key 是业务键（"yaolao/chat"，D-257），不是存储路径；同 key 必须同对象——两体会同时写同一个 entries 文件。
    private readonly ConcurrentDictionary<string, Lazy<Task<IAgentSession>>> _live =
        new ConcurrentDictionary<string, Lazy<Task<IAgentSession>>>();

    // 一把门管全部五个成员：GetOrCreate / SetWorld / CloseAll / Delete / Dispose（spec §4.1 "切换期间的并发" 只点了前三个，
    // 后两个也持门是更严的那一侧——删除与换档并发会让同一个会话被关两次，现在幂等、P5.4 起未必）。
    private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);

    private string _worldId;
    private bool _disposed;

    /// <summary>生产入口：不接装配 trace（零开销）。</summary>
    public SessionHost(IPiUnityHost host, PiSettings settings, string worldId)
        : this(host, settings, worldId, null)
    {
    }

    /// <summary>测试入口：接一个 <see cref="AssemblyTrace"/>，用它数"装配了几次"与"关闭五步走到了哪一步"。</summary>
    /// <remarks>
    /// <para><paramref name="trace"/> 可空：它只是观测口，不是运行必需。生产路径走上面那个 <c>public</c> 构造（传 <c>null</c>）。</para>
    /// <para><b>三个引用参数在门口校验</b>：它们没有合法默认值——<c>host</c> 为 <c>null</c> 会在 P5.2 读盘时炸成
    /// <see cref="NullReferenceException"/>（离出错点几十层），<c>worldId</c> 为 <c>null</c> 直接违反
    /// <see cref="WorldId"/> 的非空注解。早失败，错误信息指向调用方。</para>
    /// </remarks>
    internal SessionHost(IPiUnityHost host, PiSettings settings, string worldId, AssemblyTrace? trace)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _worldId = worldId ?? throw new ArgumentNullException(nameof(worldId));
        _trace = trace;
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
    /// <para><b>五步（spec §4.1）</b>：① 标记 closing → ② Abort → ③ flush → ④ 逐个 <c>DisposeAsync</c> → ⑤ 移出 <c>_live</c>；
    /// <b>然后</b>才改 <see cref="WorldId"/>。旧档的文件<b>不删</b>（读另一个存档不改写上一个）。</para>
    /// <para><b>①②③ 只记 trace、不调任何成员</b>（spec §4.1 / §7.6）：<see cref="IAgentSession.AbortAsync"/> 这一阶段
    /// <c>throw</c>（P5.4），<c>ISessionStore</c> 的 flush 成员 P5.2 才刚有、接线还没到（P5.2 后半）。调了它们，T4/T5 必红。
    /// 五步里<b>只有 ④ 真的做事</b>；"旧会话真的被 abort 过"要到 P5.4 才有意义，本阶段断的是顺序与最终状态。</para>
    /// <para><b><paramref name="ct"/> 只用在门外的等待上</b>：五步不可拆（拆到一半就串档），所以一旦开始就不再取消；
    /// 取消意图必须在动 <c>_live</c> 之前生效。</para>
    /// </remarks>
    public async Task SetWorldAsync(string worldId, CancellationToken ct)
    {
        if (worldId is null) throw new ArgumentNullException(nameof(worldId));

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            await CloseLiveAsync().ConfigureAwait(false);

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
    /// <see cref="AgentSessionFactory.BuildAsync"/> 又是同步抛（<c>ct.ThrowIfCancellationRequested</c> / P5.1 对非空
    /// <see cref="AgentSessionOptions.Extensions"/> 的显式拒绝）。条目留在 <c>_live</c> 里就等于这个 key 永久死了：
    /// 后来者不管传什么 options 都拿到第一次那个异常，<see cref="DeleteAsync"/>（先 <c>await entry.Value</c>）、
    /// <see cref="CloseAllAsync"/>、<see cref="DisposeAsync"/> 全跟着抛，容器永远到不了 disposed。所以失败即摘条，
    /// 下一次调用重新装配。异常<b>原样上抛</b>——换一个类型会盖掉"哪一步坏的"。</para>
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
            // ExecutionAndPublication 是 Lazy 的默认模式，写出来是为了钉住"只初始化一次"：
            // 换成 PublicationOnly 就等于允许造两个（第二次覆盖第一次），正是本成员要防的。
            var entry = _live.GetOrAdd(
                key,
                k => new Lazy<Task<IAgentSession>>(
                    () => AgentSessionFactory.BuildAsync(k, normalized, _host, _trace, ct),
                    LazyThreadSafetyMode.ExecutionAndPublication));

            try
            {
                return await entry.Value.ConfigureAwait(false);
            }
            catch
            {
                // 失败要把 _live 里的条目摘掉——Lazy 会把异常永久缓存，
                // 不摘的话这个 key 就永久死了（删不掉、关不掉、dispose 不掉）。
                // 门在手：本方法全程持门，_live 的唯一写者就是这里，所以摘的一定是刚失败那一条。
                _live.TryRemove(key, out _);
                throw;   // 异常原样上抛：换类型会盖掉"哪一步装配坏了"。
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para><b>顺序照 <c>18</c> L305 / spec §4.1：先关闭（五步）→ 再删文件（P5.2）→ <b>最后</b>从 <c>_live</c> 移出</b>。
    /// 反过来的话，"关闭失败"时条目已经被摘掉——容器外还活着一份、容器里也没了，既不可重试也无人持有。先关后删让失败停在
    /// "条目还在"（可重试）。P5.1 没有文件删除，两种顺序看不出差别；P5.2 接上删文件之后这是**唯一**能分辨的失败语义。</para>
    /// <para><b>只查不删</b>：<c>TryGetValue</c> 只是为了拿条目，<c>TryRemove</c> 在 <c>DisposeAsync</c> 之后；
    /// 它的返回值不看——门在手，<c>_live</c> 的唯一写者就是本方法。</para>
    /// <para><b>①②③ 与换档同一套名字</b>（<see cref="TraceCloseSteps"/>）：单删也是"先标记 → 再 abort → 再 flush → 才释放"，
    /// 只是作用在一个会话上而不是 <c>_live</c> 全体。</para>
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

            // 先关闭（五步的 ①②③；P5.1 只记 trace，不调 AbortAsync / flush）。
            TraceCloseSteps();

            // 经 IAsyncDisposable 调：IAgentSession 同时继承了 IAgentSessionAdmin 与 IAsyncDisposable 的
            // 同名无参 DisposeAsync（两者在源接口上各声明一次），直接写 session.DisposeAsync() 是 CS0121 二义。
            // 实现侧只有一个方法（AgentSession 的注释已说明），所以转成哪个都能调到同一份实现。
            await ((IAsyncDisposable)session).DisposeAsync().ConfigureAwait(false);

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
            await CloseLiveAsync().ConfigureAwait(false);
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
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;

            await CloseLiveAsync().ConfigureAwait(false);
            _disposed = true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>换档五步的 ①–⑤（spec §4.1）：<b>调用方必须已持门</b>，本方法不改 <see cref="WorldId"/>。</summary>
    /// <remarks>
    /// <para><b>①②③ 只记 trace</b>（<see cref="TraceCloseSteps"/>），不调用 <see cref="IAgentSession.AbortAsync"/>、
    /// 也不 flush：前者这一阶段 <c>throw</c>（P5.4），后者 P5.2 才刚有成员、接线还没到。</para>
    /// <para><b>测试覆盖</b>：眼下只有 <see cref="DeleteAsync"/> 那一条读这三个名字（单删与换档共用同一套）；
    /// 换档侧（本方法）的 trace 仍无断言——P5.4 接上真的 Abort 时补，那时它才第一次携带"abort 跑过"的信息。</para>
    /// <para><b>⑤ 放在 <c>finally</c></b>：④ 里任何一个会话 <c>DisposeAsync</c> 抛，<c>_live</c> 也必须清空——
    /// 否则容器里留下一批"已经关过或关了一半"的对象，下一次换档会再关一遍。</para>
    /// </remarks>
    private async Task CloseLiveAsync()
    {
        TraceCloseSteps();

        try
        {
            // ④ 对每个 live session 关闭。_live.Values 是快照，且门在手，循环期间没有别的写者。
            foreach (var entry in _live.Values)
            {
                var session = await entry.Value.ConfigureAwait(false);
                await ((IAsyncDisposable)session).DisposeAsync().ConfigureAwait(false);  // 二义见 DeleteAsync 的同款注释
            }
        }
        finally
        {
            // ⑤ 移出 _live（在 ④ 之后，且 ④ 抛了也要走到）。
            _live.Clear();
        }
    }

    /// <summary>关闭五步的 ①②③（spec §4.1）：<b>只记 trace，一个成员都不调</b>。<b>调用方必须已持门。</b></summary>
    /// <remarks>
    /// <para><b>换档与单删共用这三个名字</b>：<see cref="SetWorldAsync"/> / <see cref="CloseAllAsync"/> /
    /// <see cref="DisposeAsync"/> 走 <see cref="CloseLiveAsync"/>，<see cref="DeleteAsync"/> 走自己那一份——三处都是
    /// "先标记 closing → 再 abort → 再 flush → 才真正释放"的同一套顺序，名字分成两套只会让排障时以为有两条关闭路径。</para>
    /// <para><b>差别落在调用点，不在名字上</b>：换档作用在 <c>_live</c> 全体，单删只作用在一个会话——所以这里只收名字、
    /// 不收对象。P5.4 的 <c>AbortAsync</c> 与 P5.2 的 flush 各自在调用点上长出来。</para>
    /// </remarks>
    private void TraceCloseSteps()
    {
        _trace?.Step("close:mark");   // ① 标记 closing（P5.4：closing 只拒收新触发）——本阶段只记名
        _trace?.Step("close:abort");  // ② Abort（P5.4）——占位：AgentSession.AbortAsync 现在 throw，调了必红
        _trace?.Step("close:flush");  // ③ flush（P5.2 已有成员）——占位：接线还没到（P5.2 后半，SessionFacts.FlushAsync）
    }

    /// <summary>销毁后拒收（T7）。<b>调用方必须已持门</b>：否则与 <see cref="DisposeAsync"/> 的标记有窗口。</summary>
    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(SessionHost));
    }
}
