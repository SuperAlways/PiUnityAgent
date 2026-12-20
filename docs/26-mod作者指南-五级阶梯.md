# 26 · mod 作者指南：五级阶梯

> **状态**：**v0.7（2026-12-16，P5.9 收口：`samples/` 实际落点记实——L1–L3 样例 = `L1_Encyclopedia` / `L2_ToolPolicy` / `L3_UiProjector`，L4 只写 README；`samples/` 在仓库根；补 `IMainThreadTool` 注记）**。面向 **mod 作者**，不是框架开发者。它回答一个问题：**拿到这份源码之后，我该从哪里下手，什么时候该往下走一层。**
> **v0.6 改动**：按 `38-三项收口` 同步 **L1 示例的两处类型**——`Parameters` `JsonNode` → **`JsonObject`**（D-260）、`PrepareArguments` 入参 `JsonNode?` → **`JsonObject`**（D-261）。**返回类型早就是 `Task<AgentToolResult>` 了**（`34` 账上写的"`26` 还在写 `ToolResult.Text(...)`"已过期）。
> **v0.5 改动**：按 `24-b-DTO汇总` 同步——**§3.2 的 `SummarizeAsync` 返回类型 `CompactionResult` → `CompactionOutput`**（D-234）。**字段一个不改，只改名**：原名与框架的"压缩结果报告"（9 字段）同名不同形，而 `Status` / `Elapsed` / `ModelUsed` 这三个值**你算不出来**（耗时框架量、模型框架选、状态框架判）。
> **v0.4 改动**：按 `36-OGA四条落地` 同步——**"扩展能做的四件事"表里注册面 7 → 8**（`RegisterExactToolRepeatPolicy`：调重复调用的阈值，默认 advisory 3 / termination 5、豁免内置只读工具）；并补**`customType` 的命名空间约定**（带 `.` 的是你的，不带 `.` 的是框架保留的——`20` §4.6.6）。
> **v0.3 改动**：L0 的构造示例从对象初始化器改成 **`new AgentSessionOptions(key, prompt, tools)` 位置参数**（`required` 是 C# 11，mod 在 Unity 的 C# 9 里编，见 `18` §三）。
> **v0.2 改动**：① 开头钉死一件事——**L0–L4 是"动作顺序"，不是"架构层"**（架构位置见 `27`）。之前这两个概念被混成一根阶梯，导致"第 4/5 层到底是不是层"答不上来。② L2 示例代码改名 `AgentEventKind → AgentSessionEventKind`（`21` v1.4 / `27` §8.2）。
> **上游**：`18`（装配与扩展）、`23` 附一（工具实现面）、`25`（示例扩展与脚手架）、`27`（分层与引入）、`PRINCIPLES` §2.3（给能力不给决定）。
> **下游**：S13（示例集）按本文的 L3 形态交付；`24` 回填文中标注"签名待定"的成员。

---

## 〇、先分清两件事：动作顺序 vs 架构层

**本文的 L0–L4 是"你该按什么顺序下手"，不是"框架分了几层"。**

| | 说的是什么 | 在哪 |
|---|---|---|
| **L0–L4（本文）** | 作者的**动作**：配置 → 工具 → 扩展 → 抄示例 → 改源码 | `26` |
| **Ai / Core / R1 / R2 / R3** | 框架的**能力层**：东西放在哪、能不能改 | `27` |

两者是**正交**的：L2"写扩展"这个动作，落点是框架的 **R3 装配层**（挂点）＋作者区（实现）。**L3、L4 尤其不是层**——L3 是复制一份作者代码，L4 是改框架源码。

**最容易混的一句**："第 4 层是脚手架"——脚手架不是层，它是**作者区 + 几个默认值**。框架在那一层的产出只有注册面和样例。

---

## 一、一句话

> **框架给原语，示例给形状，`new` 给事实，源码给兜底。**

**源码交付 ≠ 必须改源码。** 源码给你的两样东西是"**能看懂**"和"**能改**"，不是"必须动"。99% 的 mod 停在 L0–L2。

---

## 二、五级阶梯

| 级 | 写法 | 解决什么 | 典型场景 | 代价 |
|---|---|---|---|---|
| **L0 配置** | `new AgentSessionOptions(key, prompt, tools)` | 这个服务是谁、会什么、用哪个模型 | 任何 mod 都从这里开始 | 零 |
| **L1 工具** | 一个类实现 `ITool` | 模型要能**做一件新事** | 查百晓册、给 NPC 送礼 | 一个类 |
| **L2 扩展** | 一个类实现 `IExtension` + `InitializeAsync(host, ct)` | 模型做事时我要**拦 / 改 / 加料** | 送礼前检查关系、注入世界状态 | 一个类 + 拦截点 |
| **L3 示例** | **复制** `samples/<Name>/` 整个目录 | 我要的功能**有人写好了** | worldstate、subagent、事件日志 | 编译期依赖；删了要改一行注册 |
| **L4 源码** | 直接改 `src/` | **框架的机制本身**不对 | 换压缩算法、改投影规则 | 与上游断开 |

**判断顺序是自上而下**：先问"配置能不能表达"，不能才写工具，再不能才写扩展，再不能才找示例，最后才动源码。

### 2.5 五级不是均等的：频率与身份

**L0–L3 是同一身份下的四种写法；L4 是换了身份。**

| | 你的身份 | 谁调谁 | 频率 |
|---|---|---|---|
| **L0 配置** | 插件作者 | 框架调你（你在填 options） | **绝大多数** |
| **L1 工具** | 插件作者 | 框架调你的 `ExecuteAsync` | **大多数** |
| **L2 扩展** | 插件作者 | 框架调你的 `InitializeAsync(host, ct)` | 常见 |
| **L3 示例** | 插件作者 | 框架调你复制出来的那些类 | 常见 |
| **L4 源码** | **框架维护者** | 你改的代码会被框架自己调用 | **少数** |

**L4 不是"第五层"，是"越过注册面"。** L0–L3 都站在 IoC 的那一侧（框架调你）；到了 L4，你改的是框架本身，从此**你不再是插件作者，而是这份 fork 的维护者**——上游修 bug 你要手动合并。

所以"五级阶梯"这个比喻有一处不准确：**前四级是往上走，第五级是跳到对面去。** 详见 `27` §1.2。

---

## 三、逐级展开

### L0 配置：一个服务怎么起

```csharp
var options = new AgentSessionOptions(
        "yaolao/chat",                                     // SessionKey
        File.ReadAllText("persona/yaolao.md"),             // SystemPrompt
        new ITool[] { new QueryEncyclopedia() })           // Tools
{
    Model = new ModelOptions { Default = ModelRef.Parse("deepseek/chat") },
};

var session = await host.GetOrCreateSessionAsync("yaolao/chat", options, ct);
await session.RunAsync(new UserTrigger("我最近该做什么？"), ct);
```

> 前三个是**位置参数**（编译器检查必填），后七个是 `init` 属性（有默认）。这个写法不是随便定的：`required` 是 C# 11，而 mod 的代码在 Unity（C# 9）里编。见 `18` §三。

**这就是一个能跑的 AI 服务。** 十个字段全是**事实**（这个会话是什么），没有策略。

**为什么不是建造者模式**：事实用 `record` + `init` 最直白；`Builder().WithX().WithY()` 会把"哪些必填"藏进运行时，而 `required` 让编译器报错。

**这一步不需要理解 loop、投影、压缩。** 想进一步，才往下走。

### L1 工具：给模型加一只手

```csharp
public sealed class QueryEncyclopedia : ITool
{
    public string            Name        => "query_encyclopedia";
    public string            Description => "查百晓册：按人名或物品名检索";
    public JsonObject        Parameters  => /* JSON Schema：{ name: string } */;

    // 副作用声明：只读 = None（框架不预写、不隔离）。默认 Idempotent（D-183）
    public SideEffectKind    SideEffect  => SideEffectKind.None;

    // 默认 Sequential（D-118，与 pi 相反）。域 A 只读工具可声明 Parallel
    public ToolExecutionMode ExecutionMode => ToolExecutionMode.Sequential;

    // 可选：schema 校验前的一道加工（剥未声明字段等）。null = 不加工
    public JsonNode? PrepareArguments(JsonObject raw) => null;

    public async Task<AgentToolResult> ExecuteAsync(
        ToolInvocation invocation, IToolContext ctx, CancellationToken ct)
    {
        // invocation.Arguments 已净化、已校验（D-192）
        var name = invocation.Arguments["name"]!.GetValue<string>();
        var text = await File.ReadAllTextAsync(Path.Combine(_root, "baixiao", $"{name}.md"), ct);
        return new AgentToolResult
        {
            Content = new ContentBlock[] { new TextContent { Text = text } },
        };
    }
}
```

放进 `options.Tools` 就完事。**作者只需要知道四件事**：叫什么、参数是什么、副作用是哪一档、怎么执行。

> **返回类型以 `24` §8.2.1 为准**：`Task<AgentToolResult>`（`Core.Tools.AgentToolResult`，6 字段，已有代码）。`Core` 目前只有 `AgentToolResult.FromError(...)` 一个工厂，**成功结果要自己 `new`**——是否在 R2 补一个作者面工厂（如 `ToolResults.Text(...)`）见 `TODO` #26。

**一个必须知道的区分**（`PRINCIPLES` 六条必改第 4 条）：

| 域 | 例子 | 执行位置 |
|---|---|---|
| **域 A** 只读 | 读文件、查数据库 | 后台线程，随便跑 |
| **域 B** 改世界 | 给 NPC 送礼、加好感 | **必须回主线程**，且要过 Guard + 预写 + 恢复判据（`23` v2.15） |

选错域的代价不是性能，是**存档被写坏**。

> **P5.9 注（2026-12-16）——域 B 工具要同时实现 `IMainThreadTool`**：除 `SideEffect` 声明外，碰 `UnityEngine` / 改世界的工具加一个空标记接口 `class X : ITool, IMainThreadTool`（`PiUnityAgent.Runtime.Contracts`；mod 实现面 7 → 8；`ITool` 8 成员不变）。`ToolRegistry` 对 `IMainThreadTool` 的 `ExecuteAsync` / `ReconcileAsync` 经注入的 `IMainThread` 编组到主线程（恢复对账同）；`ToolInfo.RunsOnMainThread = tool is IMainThreadTool`；预写仍在 loop 线程、派发之前。当前交付样例 `samples/L1_Encyclopedia/EncyclopediaTool.cs` 是域 A 只读工具（只实现 `ITool`、`SideEffectKind.None`、不覆写 `ReconcileAsync`），未包含 `IMainThreadTool` 示例。

### L2 扩展：拦、改、加料

```csharp
public sealed class RelationshipGuard : IExtension
{
    public Task InitializeAsync(IExtensionHost host, CancellationToken ct)
    {
        host.RegisterTool(new GiveGift(), defaultActive: true);              // ① 加能力
        host.RegisterContextSection(new RelationshipSection());              // ② 换组装
        host.On(AgentSessionEventKind.ToolStarted, OnToolStarted);           // ③ 订阅（只观察）
        host.OnBeforeToolCall(OnBeforeToolCall);                             // ④ 拦截（能改行为）
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => default;

    // 订阅：无返回值，只观察
    private void OnToolStarted(AgentSessionEvent e) { /* 记日志 */ }

    // 拦截：有返回值。跑在后台线程——不许碰 Unity API（35 §六）
    private ValueTask<BeforeToolCallResult?> OnBeforeToolCall(
        BeforeToolCallContext ctx, CancellationToken ct)
            => ctx.ToolCall.Name.StartsWith("give_")
                ? _ledger.CheckAsync(ctx, ct)                        // 拦或放；理由回给模型
                : new ValueTask<BeforeToolCallResult?>(null); // null = 放行
}
```

**装配侧只有两步**：`new` 出来放进 `options.Extensions`，框架在装配第 ⑤ 步替你调 `InitializeAsync(host, ct)`。

**作者永远不 `new AgentSession`，也不调 `host.Register*` / `On` / `OnXxx` 之外的框架内部方法。**

**`On` 与 `OnXxx` 不是一回事**（`35` §一）：`On(kind, handler)` 是**订阅**（无返回值，只观察）；`OnXxx(...)` 是**拦截**（有返回值，能改行为）。判据是**签名有没有返回值**，不是名字里有没有 `On`。

#### 扩展能做的四件事

`InitializeAsync` 之后，扩展手上就这四个动作。**没有第五个**——想不出该用哪个，说明这事不该由扩展做。

| 动作 | 原语 | 典型用法 |
|---|---|---|
| **做** | 8 个 `Register*` | 给模型加一个工具 / 加授权检查 / 换压缩策略 / **调重复调用阈值** |
| **拦** | 6 个 `OnXxx` | 送礼前检查、压缩前否决、改工具结果、换推理强度 |
| **存** | `AppendEntry(customType, data)` | 记住"上次观测到张三好感 40"（**不进上下文**） |
| **说** | `InjectMessageAsync(...)` | 往对话里插一句（**进上下文，转 user**） |

> **`customType` 的命名空间约定**（`20` §4.6.6）：**带 `.` 的是你的（`<modid>.<name>`），不带 `.` 的是框架保留的**（`tool_pending` / `tool_dispatched` / `tool_quarantine` / `model_context_snapshot` / `tool_repeat_advisory`）。你自己的 `customType` **必须带点**，否则会和框架撞名。

**"存"和"说"的区别是这块最容易混的一对**：

| | `AppendEntry` | `InjectMessageAsync` |
|---|---|---|
| 落成 | `custom` entry | `custom_message` entry |
| 模型看得见 | ❌ 永不 | ✅ 下一轮就看到 |
| 谁读 | 扩展自己在 `SessionStarted` 扫 | 模型 + UI |
| 用途 | 我自己的记忆 | 我要让模型知道的事 |

> **判据：你写的这句话，模型需要看见吗？** 需要 → `InjectMessageAsync`；不需要（只是自己下次要用）→ `AppendEntry`。

### L3 示例：复制一个 starter

`samples/` 下的每个目录都是**一件成品**，不是一个库。**P5.9 交付（2026-12-16）**：`samples/` 在**仓库根**（不是 `src/PiUnityAgent.Samples/`——`39`/`26` 判，`25` 已回改）；实际样例三个：`L1_Encyclopedia/`（`EncyclopediaTool : ITool`）、`L2_ToolPolicy/`（`ToolPolicyExtension : IExtension`：`OnBeforeToolCall` 拦截 + `On(ToolEnded)` 订阅 + `AppendEntry("sample.tool_policy_audit", …)`）、`L3_UiProjector/`（`ChatItem` + `UiProjector`：读 `Messages` + `GetCurrentPartialAsync` 合并 streaming；目录含自包含 `IsExternalInit.cs` 垫片——整目录复制即自包含，工程已有同名垫片就删掉那份）；索引与规则见 `samples/README.md`；`L4` 不提供示例代码（只写 README）。

> **D1 不属于 L0–L4 阶梯**（D = 开发期工具）——`samples/D1_ToolDebugBridge/` + `tools/dev-hub/` 让外部脚本实机直调工具/看上下文与 trace，白名单默认空，只放只读工具，详见 `samples/README.md`。

```bash
cp -r samples/L1_Encyclopedia MyMod/Extensions/L1_Encyclopedia
```

然后在 `Bootstrap` 里加一行：

```csharp
Tools = new ITool[] { new EncyclopediaTool(entries), ... }
```

**三条规矩**（`25` §三，不守就删不干净）：

1. **接口跟着示例走**：`IWorldObserver` 定义在 `samples/WorldObserver/` 里，不在 Core。删示例时一起删，mod 业务里 `using Samples.WorldObserver` 的地方立刻编译不过——**让编译器当清理检查器**。
2. **示例之间只认数据**：两个示例只能通过 `customType` 字符串交流，不 `using` 对方类型。
3. **零静态状态**：不许 `static` 字段、单例、`[RuntimeInitializeOnLoad]`。否则"删干净"无法验证。

**L3 不是"依赖"，是"复制粘贴"。** 像 Arduino 的示例库：打开 → 复制 → 改。复制走之后就是你的代码，框架不管你的版本。

### L4 源码：最后手段

只有一种情况该动 `src/`：**框架的机制判断错了**。

| 该动 | 不该动 |
|---|---|
| 投影规则漏了一种 entry | 想加一个字段"方便一点" |
| 压缩切点算法有 bug | 想换一个默认值（那是 L0 的配置） |
| 队列策略不符合你的场景（**且现有策略都表达不了**） | 想让日志更好看（改你的 UI） |

动了之后，你就和上游断开了。**这不是灾难**（源码交付本来允许），但要知道代价：下次框架修 bug，你得手动合并。

**而且你换了一个身份**：从“插件作者”变成“这份 fork 的维护者”。L0–L3 时框架对你负责；L4 之后，你对自己负责。这不是劝退，是让你在动手前知道自己在换什么。

**P5.9 落点（2026-12-16）**：`samples/` 只交付 L1–L3（+ `samples/README.md`），**L4 不提供示例代码**——L4 是“改 `src/` 换身份”，不是样例工程；`samples/README.md` 的 L4 一节只写规则与代价。

---

## 三之二、四条被真实产品验证过的设计原则

> **来源**：`docs/jianghu/`（拆解江湖有灵，一个 280 文件、跑了两年多的真实 AI mod）。
> **这三条不是「框架要求」，是「别人踩过坑后的做法」**——你可以不听，但代价是明确的。

### 3.1 懒生成：不要在「非玩家主动」的时刻生成长文本

**反面做法**（会卡死）：

```
过月了 → 给 50 个 NPC 各生成一段「这个月我做了什么」 → 50 次 LLM 调用
        → 玩家等 3-5 分钟 → 骂娘
```

**正面做法**（江湖有灵）：

```
过月了 → 只执行工具（改状态）+ 只记「事实」（谁对谁做了什么）→ 毫秒级，玩家无感
玩家点「查看详情」 → 才生成正文 → 玩家愿意等 3 秒
```

**收益**：
- **不卡**：过月不用等 LLM
- **省钱**：大部分玩家不会点开每个事件 → 省掉大部分生成成本

**判据**：**「这一刻，玩家是不是在盯着屏幕等？」** 如果不是，就不要生成文本，只记事实。

### 3.2 「立即安排 + 事后结算」优于「排队等过月」

**江湖有灵的历史**（它的注释里写着）：

> 普通前往/寻人由 `goto_place` **立即安排有期限行程**；……**不再由此队列兑现**；此处现仅落地【立场漂移】。

**它的演进**：

| 以前 | 现在 |
|---|---|
| 很多动作排队，等过月兑现 | **能立即安排的立即安排**（带期限） |
| 过月时统一执行 | 过月只做少量事后处理 |

**为什么改**：**「排队等过月」会让玩家觉得「我说了要做，但没动静」。**

**判据**：**「玩家说完这句话，期待多久内看到反应？」** 超过 10 秒的，就想办法提前给反馈（哪怕只是"他点了点头，说下月给你办"）。

### 3.3 技能（规则）与工具（能力）是两回事

**江湖有灵的做法**：**千里传音时，工具集变、技能目录不变**。

| | 技能 | 工具 |
|---|---|---|
| 是什么 | **怎么做**（规则） | **能不能做**（权限） |
| 远程对话时 | ✅ 还在（"赠药"的规矩不变） | ❌ `gift` 不可用（递不过去） |

**如果你把两者绑在一起**：远程时模型连"怎么赠药"的规则都读不到——**但它其实只是不能赠，不是不会赠**。

**判据**：**「这件事是"不会"还是"不能"？」** 不会 → 改技能；不能 → 改工具集。

### 3.4 草稿抑制：不要显示「可能会消失」的文字

**场景**：模型在调工具之前，常常先吐一句临时正文。

```
模型：先吐「我这就给你拿药」（临时正文）
      ↓ 然后给 tool_calls（give_item）
      ↓ 工具返回
      ↓ 模型重新组织语言：「给你，这是三份药材」（终稿）
```

**如果你实时流式显示**：玩家看到「我这就给你拿药」→ **这句话消失** → 变成「给你，这是三份药材」
→ **像「写到一半删了重写」**。

**江湖有灵的做法**：

```csharp
// 工具轮可能先吐一段临时正文，随后才给 tool_calls；这段不是终稿，
// 显示出来再清掉会像"写到一半删除重来"。
// 因此对带工具的会话只实时展示思考/工具进度，
// 可见正文等本轮确认可收尾后再统一打字显示。
bool suppressVisibleDraft = tools != null && tools.Count > 0;
```

**注意判断粒度**：**它是「这一轮有没有工具可用」，不是「这条消息会不会带工具」**——
后者要等模型吐完才知道，做不到。

**所以它大部分情况都不流式显示正文**——「打字机」效果是**终稿出来之后**做的。

| | 真流式 | 它的做法 |
|---|---|---|
| 首字延迟 | **低** | 高（等完整一段） |
| 内容确定性 | **可能被丢弃** | ✅ **一定是终稿** |
| 玩家感受 | 「打字快，但会闪回」 | 「稍等一下，然后稳稳打出来」 |

**判据**：**「这句话会不会被丢弃？」** 会 → 别显示；不会 → 可以流式。

**如果一定要流式，就必须配一个「重置」回调**——流式失败重试时清掉半截，否则会看到重复文字。

**这条和 3.1（懒生成）是同一原则的两面**：

> **懒生成**：不在用户没看的时候生成。
> **草稿抑制**：不在用户面前显示会消失的内容。
>
> **都是「别浪费用户的注意力」。**

---

## 三之三、想做「记忆」？四个扩展点，不用改框架

> **场景**：NPC 会忘记很久以前发生的事（因为对话被压缩了）。
> **目标**：让 NPC 记住「谁给过我什么、我答应过什么、我恨谁」。
> **结论**：**四个扩展点就够，框架零改动。**

### 3.1 四个落点

| # | 做什么 | 用哪个扩展点 | 要点 |
|---|---|---|---|
| **1** | **存** | mod 自己的文件 | 放你 root 下，框架不管 |
| **2** | **提炼** | **`ICompactionStrategy.SummarizeAsync`** | 异步方法里可以调 LLM —— **先提炼、再摘要** |
| **3** | **召回** | `IContextSection.Build()` | 同步够用（本地打分不调模型） |
| **4** | **巩固** | `RunAsync` 返回后判断 | 成功才 +1，失败/取消不记 |

### 3.2 第 2 个是关键的：为什么是 `SummarizeAsync` 而不是别的

```csharp
// 框架提供的两步
CompactionPlan          Plan(CompactionInput input);                              // 纯函数：告诉你"压哪些"
Task<CompactionOutput>  SummarizeAsync(CompactionPlan plan, CancellationToken ct); // 异步：你在这里干活
```

> **v0.5 改名（D-234）**：返回类型原写 `CompactionResult`，与框架的**压缩结果报告**（9 字段，`CompactAsync` 的返回）**同名不同形**。策略返回的 4 字段类型已改名 **`CompactionOutput`**——**字段一个不改，只改名**。理由：合并后 `SummarizeAsync` 要返回 `Status` / `Elapsed` / `ModelUsed`，而**这三个值你算不出来**（耗时框架量、模型框架选、状态框架判）。见 [`24-b`](24-b-DTO汇总.md) §二 地雷 1。

**`Plan` 是纯函数** → 它告诉你「哪些 entry 要被压掉」（这是你要抢救的内容）。

**`SummarizeAsync` 是异步** → 你可以在里面：

```csharp
public async Task<CompactionOutput> SummarizeAsync(CompactionPlan plan, CancellationToken ct)
{
    // ① 先抢救记忆（一次额外的 LLM 调用）
    var memories = await ExtractMemoriesAsync(plan.EntriesToCompact, ct);
    await _memoryStore.SaveAsync(memories);

    // ② 再生成摘要（框架原本要的）
    return await SummarizeAsUsualAsync(plan, ct);
}
```

**「压缩前抢救」这个时机，天然就在 `SummarizeAsync` 的开头。**

### 3.3 一句提醒：记忆不是对话的副本

**它是「对话被压缩时抢救出来的条目」**——所以它的字段和对话不一样：

| 对话（`Turn`） | 记忆（`MemoryEntry`） |
|---|---|
| 原话 | **第一人称改写**（「他送了我三份药材」） |
| 时间戳 | 世界日期 |
| — | **关键词**（供召回） |
| — | **重要度 1-10** |
| — | **召回次数 / 跨月数**（供巩固） |

**别把对话整段塞进记忆文件**——那是「没压缩」，不是「记忆」。

### 3.4 一个最省事的打分

如果你不想自己设计，照抄这个（江湖有灵用了两年多）：

```
Score = 话题相关 × 3.0 + (重要度×0.8 + 新近×2.0 + 频次×1.0 + 巩固×0.8) × 衰减
```

- **话题相关**：关键词命中 +1.0/个，正文命中 +0.4/个，**不衰减**
- **频次**：`log(1+召回次数)/log(7)`，**6 次封顶**
- **巩固**：`跨月数/3`，**跨 3 个月满**
- **衰减**：`exp(-ln2 × 月龄 / 半年)`，但 **core 记忆免衰减**

**三个反直觉的点**（照抄时别改）：
1. 频次封顶 6 次——否则一条老八卦能压过所有新事
2. 巩固看「跨月数」不看「次数」——一天想起 100 次不算巩固
3. core 免衰减——人设级记忆（誓约/血仇）永不忘

### 3.5 完整参考

`docs/jianghu/17-记忆系统.md`（含真实数据示例、七步提炼流程、四处防翻车提示词）。

---

## 三之四、UI 显示：另外三个容易漏的细节

> **承接 §3.4（草稿抑制）**。这三条同样是「江湖有灵跑了两年才补上的」，**你的 mod 大概率也会踩**。

### 清空：重试时别留下半截

**场景**：流式打到一半，provider 断了，框架自动重试。

**如果你不管**：玩家看到「我这就给你拿…」+「我这就给你拿三份药材」→ **重复的文字**。

**做法**：订阅 `RetryStarted`，收到就**清空当前正在显示的那一条**。

```csharp
session.Subscribe(e => {
    if (e.Kind == AgentSessionEventKind.RetryStarted)
        ClearStreamingBubble();      // 清掉半截
}, kinds: [AgentSessionEventKind.RetryStarted]);
```

**注意**：**清空 ≠ 回滚到上一条**。这一轮是新消息，清空就是「这一条重新开始」，不是「显示上一条」。

### 遮蔽：思考可能泄露「模型知道但不能说」的事

**场景**：NPC 持有一个秘密（「我其实是魔教卧底」）。**模型在思考中会引用它**——而思考是显示给玩家看的。

**如果你直接显示**：**秘密从思考里漏出去了**。

**做法**：在渲染前过滤。但**不能逐段 `Replace`**——因为流式分片是任意的：

```
chunk1 = "……其实我是魔教"
chunk2 = "卧底，这事没人知道……"
```

**两段各自都不含完整的「魔教卧底」，拼起来才泄露。**

**所以过滤必须「有状态」**——保留一个尾部缓冲，等确认不是私密词的前缀再吐。

**江湖有灵的三个实现要点**（照抄时别改）：

| 要点 | 为什么 |
|---|---|
| **按长度降序遮** | 「魔教」先遮掉的话，「魔教卧底」就匹配不上了 |
| **串联流水线** | 一个 chunk 要依次过所有规则（否则遮了 A 漏了 B） |
| **必须有 `Flush`** | chunk 结尾可能悬着「半个私密词」，流结束要吐出来（否则玩家看不到最后几个字） |

**还有一个坑**：**提示里为了省 token 可能只给模型秘密的前 N 字**（江湖有灵是 40 字），**模型只会引用它见过的** → **遮蔽集合要包含「全文 / 前 N 字 / 前 N 字+省略号」三种形态**。

### 进度：别把「上下文用量」当「生成进度」

**江湖有灵的 UI 显示「正在生成… 123/2048」**，用的是**本次生成的 token 数**。

**我们只有 `Status.ContextTokens` / `ContextBudget`**——那是**上下文占用**，不是本次生成进度。

**所以**：

| 你想显示 | 用什么 |
|---|---|
| 上下文用了多少（「12K / 14K」） | ✅ `Status.ContextTokens` |
| 这次回复生成了多少字 | 🟡 **自己数**（从 partial 的文本长度估算） |
| 本次回复的 token 数 | 🟡 **要等 `MessageEnded`**（`Usage` 在终态里） |

**建议**：**别做「token 进度条」**——玩家不关心。**做「正在输入…」的动效就够了**。

**判据**：**「这个数字对玩家有决策价值吗？」** 没有 → 不做。

---

## 四、三个真实功能拆给你看

### 4.1 纯对话（只到 L0）

药老的日常对话：人设 + 10 个工具 + 一个模型。**L0 就够了，一个扩展都不用写。**

### 4.2 worldstate（L1 + L2 + L3）

| 零件 | 层 | 内容 |
|---|---|---|
| `world_read` 工具 | **L1** | 返回**全量**状态（`{张三: {好感:40, 状态:受伤}}`） |
| diff + 注入 | **L2** | 监听 `ToolEnded`，与上次快照比，**只注入变化的字段** |
| 基线持久化 | **L2** | `AppendEntry("yaolao.state-baseline", now)` |
| 压缩后恢复 | **L2** | 监听 `CompactionEnded`，见 §六 |
| 打包 | **L3** | `samples/WorldObserver/`，暴露 `IWorldObserver` |

**为什么工具返回全量、注入只给 delta**：全量进上下文 = token 爆炸 + 一堆"没变的东西"。真正有价值的是"这次查询里，好感从 40 变成 25"。

```csharp
// 启动 / 切分支时读回基线——不是内存变量，否则重启就丢
private void LoadBaseline()
{
    var last = ctx.GetCustomEntries("yaolao.state-baseline", 1).LastOrDefault();
    _baseline = last?.Data?.Deserialize<WorldState>() ?? new WorldState();
}

private async ValueTask OnToolEnded(ToolEnded e, CancellationToken ct)
{
    if (e.ToolName != "world_read") return;

    var now   = Parse(e.Result);
    var delta = Diff(_baseline, now);
    if (delta.Count == 0) return;                    // 没变就什么都不做

    await ctx.InjectMessageAsync(new InjectedMessage(
        Text:         Format(delta),                 // "张三好感 40 → 25（触怒）"
        CustomType:   "yaolao.state-delta",
        Summarizable: false,                         // 进上下文，但不进摘要
        Display:      false),                        // 模型看，玩家不看
        ct);

    ctx.AppendEntry("yaolao.state-baseline", now);   // 真源：写进抽屉
    _baseline = now;                                 // 缓存：省一次反序列化
}
```

**注意两处的分工**：`_baseline` 只是**内存缓存**，真源是那条 `custom` entry。`LoadBaseline()` 在 `SessionStarted` 和 `Navigated` 之后都要跑一次——切分支后当前分支的基线可能不同。

**`Summarizable: false` 是这块的关键开关**（pi 没有，因为 pi 没有"状态快照"这种东西）：

- `true`（默认）= 这句话会被压缩摘要转述 → "好感 40" 变成 "关系不错" → **失真**
- `false` = 进上下文（模型看得见），但摘要模型看不见它 → 压缩后由扩展重新注入**精确值**

### 4.3 有 UI 的场景（L0 + L3）

**框架不给 UI 类型**——`ChatItem` 只是 `samples/UiProjector` 里的一个类型。想用就复制，想改就改。

| 场景 | 引哪个示例 | 它替你做 |
|---|---|---|
| 纯聊天（药老日常） | `UiProjector` | entry → 气泡的投影 + 稳定的列表键 |
| 把 loop 暴露给玩家（思考 / 工具 / 花费 / 上下文） | `AgentMonitor` | 三样原料怎么拼成监视器 |

**一样都不引也是完整路径**：`await session.RunAsync(...)` → `RunResult.FinalText`。过月批处理就这么跑。

### 4.4 subagent（L1 + L3，没有 L2）

| 零件 | 层 | 内容 |
|---|---|---|
| `spawn_subagent` 工具 | **L1** | 在工具里 `GetOrCreateSessionAsync` + `RunAsync` + 汇总 |
| 打包 | **L3** | `samples/Subagent/` |

**为什么不需要 L2**：subagent 的全部逻辑就是"起一个会话、跑完、拿结果"，没有要拦的东西。

**扩展能不能起子 session**：能，但**框架不为此加原语**——mod 的 `Bootstrap` 本来就持有 `host`，`new` 工具时把 `host` 传进去就行。

### 四者对比

| | L0 | L1 | L2 | L3 |
|---|---|---|---|---|
| 纯对话 | ✅ | — | — | — |
| worldstate | ✅ | ✅ | ✅ | ✅ |
| 有 UI | ✅ | — | — | ✅ |
| subagent | ✅ | ✅ | — | ✅ |

**层级不是"成熟度"，是"需求形状"。** 一个功能用得对，可能只到 L1；用了 L2 却没解决任何"拦/改/加料"，就是过度设计。

---

## 五、两条判据

### 5.1 什么时候往下一层走

| 你现在的困境 | 往哪走 |
|---|---|
| 配置表达不了"这个角色会什么" | → L1：写工具 |
| 模型做事时我要**看一眼、改一下、拦一下** | → L2：写扩展 |
| 我要的功能 **`samples/` 里有** | → L3：复制它 |
| `samples/` 里没有，但**原语够** | → 自己写 L2，然后考虑**回馈成示例** |
| 原语不够（要在框架的流程中间改状态） | → 先记 `ANTI-PATTERNS`，再谈 L4 |

### 5.2 什么东西必须由框架给

> **判据：这件事会不会改变框架维护的不变量？**

| 想做的事 | 会改不变量吗 | 归谁 |
|---|---|---|
| 往对话里插一句 | ✅ 改 entries / messages | **框架必须给** `InjectMessage` |
| 注册一个工具 | ✅ 改可执行集 | **框架必须给** `RegisterTool` |
| 存自己的状态 | ✅ 写 JSONL | **框架必须给** `AppendEntry` |
| 起一个子 session | ❌ 不影响当前 session | **mod 自己解决**（它有 `host`） |
| 调游戏 API 查数据 | ❌ 在框架之外 | **mod 自己写**（工具实现） |
| 画 UI | ❌ | **mod 自己写**（prefab） |

**这条判据的价值是挡住"每想到一个功能就想加一个原语"的冲动。** 框架只为自己维护的不变量负责。

---

## 六、常驻规则怎么写（不变量）

worldstate 有一条规则："**压缩完必须恢复一次最新状态**"。它不是某一层的东西，是**三段拼出来的**：

| 段 | 谁提供 | 具体 |
|---|---|---|
| **什么时候该检查** | 框架 | `CompactionEnded` 事件（`21` 已有） |
| **怎么恢复** | 示例 | ① 从最近一条 `custom` entry 读回（快、可能旧）② 调 `world_read` 重查（准、要等） |
| **失败怎么办** | 示例 | 注入一条"状态未知，请重新确认"，**不静默** |

**框架为什么不能替你保证**：它不知道你的"状态"是什么形状、从哪来、过期没。它只能给**信号**和**失败可见性**。

**但框架有一条义务**（`PRINCIPLES` §2.4）：对"玩家看到的东西是否正确"负全责。所以这条规则**不能只写在示例注释里**，得写成验收标准：

> **`WorldObserver` 验收第 3 条**：压缩后立刻发一句话，模型必须能说出当前世界状态的关键字段。

`25` 那条纪律——**外置必须配示例 + 验收标准**——就是为这种事准备的。

---

## 七、和 Spring 对照

| Spring | 我们 | 说明 |
|---|---|---|
| `application.yml` | **L0** `AgentSessionOptions` | 事实配置 |
| `@Component` / `BeanPostProcessor` | **L2** `IExtension` | 改行为 |
| **`spring-boot-starter-*`** | **L3** `samples/*` | 一站式 |
| 改 Spring 源码 | **L4** | 最后手段 |

**我们缺的正是"starter"这一层的心智模型。** Spring 里没人会为了用 Redis 去写 `BeanPostProcessor`——他引 starter。同理，mod 作者不该为了用状态观测去实现 `IExtension`，他该复制 `WorldObserver` 目录。

**差别在交付形态**：Spring 的 starter 是 jar（你改不了），我们的 starter 是源码目录（**你必须能改**）——因为"多久重取一次""哪些字段算关键"是 mod 的业务。

---

## 八、本文暴露的缺口（已全部补上）

写作本文时发现三处“文档说有、接口没有”，当天补完：

| # | 缺口 | 补在哪 | 状态 |
|---|---|---|---|
| 1 | `InjectMessage` 不在任何 ctx 上 → **L2 无法"说"** | `18` §三之二·补二（四个 ctx 的成员对照）+ `23` 附一（`IToolContext`） | ✅ 已补 |
| 2 | `InjectedMessage` 缺 `Summarizable` / `Display` / `TriggerTurn` | `19` A.4e（3 字段 → 7 字段） | ✅ 已补 |
| 3 | ~~`IExtensionApi` 无完整定义~~ | `18` §三之二·补二 → **2026-12-13 移交 `35` §七**（`IExtension` 2 成员 + `IExtensionHost` **19** 成员） | ✅ 已补 |
| 4 | **6 个 `OnXxx` 拦截点在 `IExtensionHost` 里消失**（D-199 拆接口时按"注册面"标签滤掉） | `35` §三 逐个重判 + `24` §8.3.4 补齐 | ✅ 已补（2026-12-13） |

**共同形状**：和当初 `AppendEntry` 那次一样（`ANTI-PATTERNS` A-4）——**能力在文档里被反复引用，却没有任何一个 ctx 提供它**。判据：写完一个示例，把它的每一行代码对着接口表核一遍，缺的立刻补。

> §4.2 的 worldstate 那段代码，现在可以逐行编译通过了。

---

## 九、一句话

> **先问配置够不够，再问工具缺不缺，再问要不要拦；这三样都不行，去找示例；示例也没有，才动源码。**
