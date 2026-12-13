using System;
using System.Threading;
using System.Threading.Tasks;
using PiUnityAgent.Runtime.Contracts;

namespace PiUnityAgent.Runtime.Host;

// session 的容器与入口：建 / 取 / 删 / 全关（18 §ISessionHost，5 成员，D-265）。
// 成员数：5（反射断言钉住；IAsyncDisposable 的 DisposeAsync 声明在基接口上，不进入 DeclaredOnly 计数）。
// 实现者是 Runtime（R3），不是 Hosts.*——与 IPiUnityHost（四样环境能力，Hosts 实现）分工不同。

/// <summary>session 的容器与入口（18 §<c>ISessionHost</c>，<b>5 个成员</b>，D-265）。</summary>
/// <remarks>
/// <para><b><c>key</c> 是 <c>string</c>，不是 <c>StorageKey</c></b>（D-257）：业务键形态如 <c>"yaolao/chat"</c>（带 <c>/</c>）；
/// <c>08</c> §7.1 那个三段 struct 已更名 <c>StorageKey</c>，是<b>存储路径的生成手段</b>，与业务键是两个东西（<c>38</c> §2.3）。
/// 合成一个就等于让 mod 直接构造存储路径，"路径穿越在类型层面不可能"这道防线就废了。</para>
/// <para><b><c>WorldId</c> 在 Host 上，不在 options / <c>PiSettings</c> 里</b>（D-265）：它是<b>存档级</b>事实
/// （一个存档 6 个场景共用 1 个），放 per-session 要给 6 遍、漏一个就串档；放 <c>PiSettings</c> 会让"配置"与"运行时状态"混在一个容器里。</para>
/// <para><b><c>SetWorldAsync</c> 与 <c>CloseAllAsync</c> 分工</b>：前者是"读另一个存档"（换档，<c>WorldId</c> 变），
/// 后者是"退回主菜单"（不换档，只关）。换档的五步（标记 closing → Abort → flush → Dispose → 移出 <c>_live</c>）顺序不可拆，
/// 所以它必须是一个方法，不能让 mod 自己组合。</para>
/// <para><b><c>DeleteAsync</c> 为什么在 host 上而不在 session 上</b>：session 删自己等于"把自己从容器里摘掉再销毁自己"，
/// 状态机很难写对；而 host 天然知道 <c>_live</c> 里有什么（这正是 <c>19</c> Admin 缺的那一项，<c>TODO</c> #7）。</para>
/// </remarks>
public interface ISessionHost : IAsyncDisposable
{
    /// <summary>当前存档。<b>存档级、不是会话级</b>（落在目录名 <c>World_&lt;id&gt;/</c>，<c>20</c> §10.2）。</summary>
    string WorldId { get; }

    /// <summary>换档：标记 closing → Abort → flush → Dispose → 移出 <c>_live</c>，然后把 <see cref="WorldId"/> 改成新的。</summary>
    /// <remarks>五步顺序不可拆（17 §二之三 10），所以它是一个方法而不是"改一个属性"。</remarks>
    Task SetWorldAsync(string worldId, CancellationToken ct);

    /// <summary>唯一的建 / 取入口：<paramref name="key"/> 相同 → 返回<b>同一个对象</b>（Hot 零 IO / Cold 唤醒 / 无则恢复或新建，<c>20</c> §11）。</summary>
    /// <remarks>
    /// <para>同 key 必返同一个对象：若造出两个 Session，它们会同时写同一个 entries 文件——这是"写错人，而且不报错"的那类错误。</para>
    /// <para>并发安全的实现形状：<c>ConcurrentDictionary&lt;string, Lazy&lt;Task&lt;IAgentSession&gt;&gt;&gt;</c>——
    /// <c>GetOrAdd</c> 保证只造一个，<c>Lazy</c> 保证只初始化一次（本层只记形状，不写实现）。</para>
    /// <para><b>async 且禁主线程同步等</b>：建会话要读盘（几十毫秒到几百毫秒）。</para>
    /// </remarks>
    Task<IAgentSession> GetOrCreateSessionAsync(
        string key,
        AgentSessionOptions? options,
        CancellationToken ct);

    /// <summary>删除一个会话：先关闭（五步），再删文件，再从 <c>_live</c> 移除。<b>返回是否删掉了东西</b>。</summary>
    Task<bool> DeleteAsync(string key, CancellationToken ct);

    /// <summary>退回主菜单：关闭并清空 <c>_live</c> 里所有会话，<b><see cref="WorldId"/> 不变</b>（不换档，只是关）。</summary>
    Task CloseAllAsync(CancellationToken ct);
}
