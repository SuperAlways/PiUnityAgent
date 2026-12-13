# 15 · Runtime 架构与讨论方法（2026-11-27）

> **状态**：架构稿 **v1.2（2026-12-13 B11：两处「53 个成员」→ 54；§252 的 Admin 8 → 9）**。原 v1.1（2026-12-04 更正 §四 理由、重写 §八 讨论计划）。三层分工、Host 边界、讨论方法有效；**`Runtime 七模块` 已废（D-014 → D-160）**，改为 `R1 事实 / R2 契约 / R3 装配` 三层，见 `17` §2.0 与 `27`。总体架构与硬性差距见 `17`。
> **用途**：回答"Runtime 里有什么、Host 是什么、接下来按什么顺序讨论、每份产出什么"。
> **上游**：`12`（范围收缩）、`13`（四个锚点）、`14`（线程形态与六条硬设计）。
> **下游**：`17`（架构总图）、`19`–`23` 五份 AgentSession 拆解、`24` 接口定稿、Runtime 代码。

---

## 一、三层分工

| 层 | 谁写 | 决定什么 | 主要产出 |
|---|---|---|---|
| **Mod 宿主**（如 `YaoLao`） | mod 作者，每 mod 一份 | **会什么** | 人设配置、工具实现、触发条件、UGUI 面板 |
| **能力 Host**（`PiUnityAgent.Hosts.Unity`） | 框架，一份 | **怎么接** | 主线程编组、快照、Transport、UI 内核 |
| **Runtime**（`PiUnityAgent.Runtime`） | 框架，一份 | **怎么跑** | 会话、上下文、工具面、安全、维护 |

三条边界：

1. **Runtime 不 import `UnityEngine`。** 破了这条，1232 个单测全部失效。
2. **Mod 宿主不实现能力 Host 的接口。** 它只拿 `PiUnityHost.Instance` 去 `CreateSession`。
3. **能力 Host 不含业务。** 它不知道"药老"是什么，只知道"要写文件、要发请求、要回主线程、要拍快照"。

一次完整交互：

```
配置（构造时注入一次）
   ↓
AgentSession ── 拥有"能做什么"
   ↓
Trigger（每次不同）── 决定"这一次做什么"
   ↓
RunAsync ── 一次运行
   ↓
AgentEvent 回流 ── 经能力 Host ── 到 mod UI
```

---

## 二、Host 是什么

**Host 不是启动器，是运行时环境适配器。** 它只做一件事：把 Runtime 需要的四种环境能力，换成当前宿主能提供的样子。

`pi` 跑在 Node 里，这四样是免费的；Unity 里四样都要自己造。

| 能力 | pi（Node） | Unity |
|---|---|---|
| 写文件 | `fs.writeFile` 直接可用 | 只有 `persistentDataPath` 可写，且要防 domain reload |
| 发 HTTP | `fetch` + `ReadableStream` | `HttpClient` 会被 Mono 缓冲成整块；流式要走 raw socket |
| 等 | 单线程，`await` 让出即可 | 主线程阻塞即卡帧，必须编组 |
| 看世界 | 文件系统就是世界 | native 对象，必须开跑前拍快照 |

对应四个接口：

```csharp
public interface IPiUnityHost
{
    IFileStore       Files      { get; }   // 会话文件、配置、资源
    ILlmTransport    Transport  { get; }   // 发请求、读流
    IMainThread      MainThread { get; }   // 把活派回主线程并等结果
    ISnapshotSource  Snapshot   { get; }   // 开跑前拍一次世界快照
}
```

两个实现：

| 实现 | 场景 | 特点 |
|---|---|---|
| `UnityHost` | 真实游戏 | `persistentDataPath` / raw socket / `MonoBehaviour` 队列 / 游戏快照 |
| `TestHost` | 单元测试 | 内存文件系统 / 假 provider / 直接就绪 / 固定快照 |

**Runtime 只认接口，不认实现。** 换一个 Host，同一份 Runtime 就能在单测里跑。

**术语约定（文档与代码统一）**：

- "**能力 Host**" = `IPiUnityHost` 及其实现，框架提供
- "**Mod 宿主**" = mod 项目里的启动类（如 `YaoLaoBootstrap`），业务提供
- 不再使用单说"Host"指代两者，避免接口设计错位

---

## 三、Runtime 的七个模块

| 模块 | 职责 | pi 对应 | 处置 | 估计行数 |
|---|---|---|---|---|
| **Session** | JSONL 读写、两个投影、checkpoint | `session-manager.ts` 2,029 | 照搬结构 | ~800 |
| **Context** | 分段组装、预算、压缩切点 | `compaction` 1,104 + `system-prompt` 228 | 切点照搬，分段重写 | ~900 |
| **Loop** | `RunAsync`、Trigger、checkpoint 时机 | `agent-session` 的 prompt/abort | 改写 | ~500 |
| **Tools** | 注册表、工具面、执行位 | `tools/` 4,664 | 改写（加 Face + Guard） | ~700 |
| **Security** | `operation_id`、回执、对账 | 无 | 新增 | ~400 |
| **Maintenance** | 压缩、摘要、记忆（单次补全） | 散落多处调用点 | 新增（收敛） | ~400 |
| **Extensions** | 注册工具/命令/钩子/变换 | `extensions/` 5,104 | 留机制，去 loader | ~300 |

合计约 **6.8–8.2k 行 C#**（v2 重算：`tools/` 拆成"留 2,650 + 砍 2,277"后，"改"为 20,298，含分支摘要 398；膨胀系数按 `pi.net` 的 1.6× 实证）。

主链：`Trigger → Loop →（Context / Tools / Security）→ Session`。`Maintenance` 走旁路，不进主链。`Extensions` 是横切，不是模块。

### 三个已定的设计决策

**决策 1 · Loop 对外只给 `RunAsync`，不暴露步骤机**

```csharp
Task<RunResult> RunAsync(IAgentTrigger trigger, CancellationToken ct);
```

`Core` 的 `AgentLoop` 本身就是 async 的：能力 Host 用 `Task.Run` 跑它就是后台线程，用协程包装它就是主线程切片。**同一份 `RunAsync`，两种驱动，Runtime 不需要知道差别。** 若 Runtime 再包一层 `Step()`，等于在 `Core` 之上重复造调度器。

**决策 2 · Context 与 Compaction 合成一个模块**

压缩就是"改历史"，和"组装历史"是同一件事的两面。分开会变成"组装 → 发现超预算 → 回去找压缩器 → 压完再组装"的往返。合成后是组装的一个分支：

```
Assemble(scene, entries):
    if (Estimate(entries) > budget)
        entries = Compact(entries)
    return Build(scene, entries)
```

**决策 3 · Security 独立，不做成 Tools 的一部分**

两者失败语义不同：工具执行失败是业务错误（回灌给模型重试），写保护失败是数据可能已损坏（必须停下对账）。所以 `Guard` 是装饰器，`Security` 是它的一个实现；只读 mod 可以不注册 Guard。

---

## 四、为什么以 AgentSession 为向导

> **2026-12-04 更正理由**。原文写的是“因为它是 `modes` 唯一认识的类”“六个部分天然是拆分单位”。**这两条在新架构下都不成立了**——我们不再顺着超级类梳理，而是把它拆成 `R1 事实 / R2 契约 / R3 装配` 三层（`27` §4），也没有 `modes`。

**结论不变，理由换掉**：入口仍然是它，因为**它是唯一能保证五个不变量的对象**。

| # | 不变量 | 绕过的后果 |
|---|---|---|
| 1 | `entries` 只有一个写者 | 两个写者 = JSONL 交错损坏 |
| 2 | `leafId` 只有一处真相 | 分支位置漂移，而且不报错 |
| 3 | 事件保序（`Seq` 单调） | mod 的状态机坏掉 |
| 4 | 一次只能一个 run | 两个 run 抢同一个文件 |
| 5 | 关闭五步的顺序 | flush 没做完就发布终结 |

**这五条没有一条是“用起来方便”，全是“错了会坏存档或坏状态”。** 框架的价值就是把这五件事关在一个门后面——和 Spring 的 `ApplicationContext` 同理：你可以不用它自己 `new` bean，但单例、生命周期、依赖注入都得自己管。

**它现在是外观，不是上帝类。** 55 个成员全部转发给 `Store`（R1）/ `EventHub` / `Assembler`（R3），自身不实现。一条硬规矩防它长回 4479 行：

> **`AgentSession` 里的方法不超过 5 行，只做三件事：转发、组合、保证顺序。任何“计算”必须下沉。**

判据：**如果一段代码需要读 entries 或算投影，它就不该在 `AgentSession` 里。**

pi 的数字（用于对照，不是目标，也不再是拆分依据）：

| 项 | 数量 |
|---|---|
| 总行数 | 4,479（我们目标：外观层 < 500 行） |
| getter | 27 |
| 一级 public 方法 | 50 |
| private 方法 | 150 |
| 装配项 | 17 |
| 装进去的 hook | 13（6 次 install，`transformContext` 链式装两次） |
| 收的 `AgentEvent` | 10 种 |
| 发的 `AgentSessionEvent` | 23 种 |

---

## 五、五条职责线

| 线 | pi 的做法 | PiUnityAgent 的处置 |
|---|---|---|
| **配置** | 17 项构造注入 | 减到 8–10 项（去 MCP / skills / auth / cacheWarmer） |
| **恢复** | 每次请求前从 `entries` 投影（`buildSessionProjection`，纯内存） | 照搬 |
| **存储** | `message_end` 追加一行 JSONL | 照搬，加 checkpoint 与 `operation_id` |
| **loop 接入** | 6 次 install 装 13 个 hook | 保留 5 个，加 Guard |
| **对外接口** | 77 个成员 | 减到约 20，只暴露能力不暴露零件 |

### 一条重要推论：权威是 entries，不是 messages

`agent.state.messages` 只是缓存——`prepareRequest` 每轮都会用投影结果覆盖它（`_installAgentRequestProjection` 里 `buildSessionProjection()` 是纯内存计算，不读盘）。

因此 PiUnityAgent **不维护"权威 messages 数组"**：

| 传统做法 | 本设计的做法 | 好处 |
|---|---|---|
| 维护 `messages`，改动时同步 | 只维护 `entries`，`messages` 每次请求算 | 没有"两份数据要一致"的问题 |
| 压缩后手动替换数组 | 压缩写一条 entry，下次投影自动生效 | 不需要 `refreshContext` 这类"刷新"动作 |
| 后台改数组、主线程读数组 | 后台 append entry，主线程读已落盘 entry | 消掉了一半读写竞争 |

代价是每轮 O(n) 投影（几千条 entry 约几毫秒），在后台线程跑，无感。

---

## 六、两处必须拧正的说法

**① "loop 的模式"不是配置项**

```csharp
// ❌ 做成配置项，内部就要开始 if 分支
new AgentSessionOptions { Mode = LoopMode.Single | LoopMode.Multi }

// ✅ 模式 = 调哪个方法
await session.CompleteAsync(messages, ct);              // 单次：记忆召回、代笔、摘要
await foreach (var e in session.RunAsync(trigger, ct))   // 多轮：对话、过月
```

江湖有灵的 `ProcessTurn` 有 12 个参数、`npcInitiated` 遍布各处判断，正是"模式进了参数"的后果。

**② 创建的不是 "agent 对象"，是会话容器**

```csharp
var session = host.CreateSession(options);   // 到这里什么都没发生
await session.RunAsync(trigger, ct);         // 到这里才开始跑
```

`AgentSession` = 一份"能做什么"的能力 + 一份会话历史。同一个容器可被不同 Trigger 驱动多次。

---

## 七、UI 的三层复用

| 层 | 内容 | 跨游戏复用 |
|---|---|---|
| **UI 内核** | `ChatItem` / `ChatStatus` / `AgentEvent → UI 动作` 映射 | 能（纯 C#） |
| **UI 组件** | 一个 `ChatView` MonoBehaviour，暴露 `Apply(ChatItem)` | 能，但要配自己的 prefab |
| **UI 样式** | 字体、配色、布局、太吾风格 | 不能 |

两个具体例子：

| 例子 | 逻辑 | 样式 |
|---|---|---|
| md 渲染 | 解析 + 分段可复用 | 依赖 TextMeshPro 富文本标签，不可复用 |
| 模型选择器 | 列表 + 选中 + 持久化可复用 | 布局与弹窗风格不可复用 |

**交付形态：内核 + 参考实现，不给成品预制体。**

```
Hosts.Unity/UI/
  ChatItem.cs        纯 C#
  ChatStatus.cs      纯 C#
  EventMapper.cs     纯 C#
  ChatView.cs        MonoBehaviour，prefab 由 mod 提供
  Samples/           太吾风格 demo，仅作参考
```

---

## 八、讨论计划

> **2026-12-04 修正**：原表有 5 处与现实不符（`20` 已定稿、`21`+`22` 已合并、`23` 已改名、`24` 前置基本齐、`25`/`26` 未列）。下表已按现状重写。

| 序 | 文件 | 要回答的问题 | 状态 |
|---|---|---|---|
| 1 | `15`（本文） | 三层分工、Host 边界、讨论方法、**为什么入口是 AgentSession** | ✅ v1.1 |
| 2 | `16-主题清单与聚合归类` | `coding-agent` 排除 `modes` 后有哪些主题，各判搬/改/不做/能承载 | ✅ |
| 3 | `17-总体架构-五层三通道与硬性差距` | 五层分包与 Unity 边界、三个引入场景、三次跨线程、**六条硬性差距**；**§2.0 七模块 → R1/R2/R3** | ✅ v2.8 |
| 4 | `18-装配-四个时刻与四层契约` | 装配发生在哪四个时刻；① 框架侧完整定；② 字段名；③④ 用例 | ✅ v3.12 |
| 5 | `19-AgentSession-01-读面` | 逐条读面；`AgentStatus` + `Messages` 快照；**对外接口全集（55 成员 = Read 23 + Control 22 + Admin 9）** | ✅ v5.27 |
| 6 | `20-会话与状态` | 存（文件 / entry / append-only）/ 算（模型投影 / 给 UI 的原料与通知）/ 认（`SessionKey` / 加载分支 / Cold / 零元数据文件） | ✅ v0.13（13 节定稿） |
| 7 | `21-事件与分发` | 两层事件（Core 10 → Session 23）、收敛原则、payload、投递语义 | ✅ v1.4（**原 `22` 已并入**，编号作废） |
| 8 | `23-运行期与安全` | 一次运行的全部规则：写保护 / 关闭五步 / 控制队列 / 压缩与分支 / 重试与命名 / 导出 / 命令与注入 | ✅ v2.11（**原「生命周期与安全」已改名扩容**） |
| 9 | `24-接口定稿` | 把 `19`–`23` 合成一张成员表 + 全部 DTO + 23 事件 + 11 种 entry 字段 | ⬜ **未建**（前置基本齐） |
| — | `25-示例扩展与脚手架` | 示例怎么组织才能被删干净 | v0.3（前瞻，服务 S13） |
| — | `26-mod作者指南` | 作者按什么顺序下手 | v0.2 |
| — | `27-分层与引入` | 东西放哪一层、作者站哪一侧 | v0.2 |

**执行纪律：一份讨论完就落盘，落盘后再进下一份。** 装配的结论会改代理，事件中枢的结论会改分发，连着写会返工。

---

## 九、贯穿全部讨论的判据

> **怎么跑 vs 会什么。**

| 归属 | 例子 | 处置 |
|---|---|---|
| 怎么跑 | `prompt` / `abort` / `compact` / `getContextUsage` | 底座，照搬 |
| 会什么 | 系统提示词内容、工具语义、触发条件 | 机制留、内容清空 |
| 怎么显示 | 渲染、动画、布局 | 交给 UI 层 |

对 pi 的成员逐个应用这条判据时，最常见的错误是：**把"位置"和"内容"一起搬过来**。`systemPrompt` 和工具表就是典型——位置要在（`AgentSession` 得能拿到），内容不能要（由 mod 决定）。

---

## 附录：术语表

| 术语 | 含义 |
|---|---|
| **能力 Host** | `IPiUnityHost` 及实现，提供文件/传输/主线程/快照四样能力 |
| **Mod 宿主** | mod 项目的启动类，负责配置、触发、UI |
| **AgentSession** | 会话容器：能力 + 历史，被 Trigger 驱动 |
| **Trigger** | 一次运行的输入来源（玩家输入 / 过月 / NPC 主动） |
| **RunAsync** | 多轮运行入口，需要 session |
| **CompleteAsync** | 单次补全入口，不需要 session |
| **entries** | append-only 的会话记录，是权威 |
| **messages** | 由 entries 投影得来，每次请求重算，是缓存 |
| **Scene** | 一次运行时的现场（8 个布尔那种），用来裁剪工具面与上下文 |
