# docs · 索引

> **状态约定**：✅ 已完成/已合 main · 🟡 待 review/待执行 · ⬜ 未开始 · 🗄 历史归档
> **最后同步**：**2026-12-13**（A1~A10 全部收口 + B 类扫除）：新增 `35`（扩展形状）/ `36`（OGA 四条落地）/ `37`（四个窄接口）/ `38`（三项收口）/ `24-b`（DTO 汇总）；`DECISIONS` 增至 **273 条**；**对外成员 55**（Read 23 + Control 23 + Admin 9）、**24 种事件**、**11 种 entry**、**8 个实现面接口**、**8 个注册面**。
> **底座进度**：`Ai` 与 `Core` **都已对齐上游 v1.8.0**（#9986 已修 `5ce0ceb`）；**`Runtime` 契约层已落**（25 文件 / 87 测试，**P5.0 完成**）；探针 `Runtime.Probe` 665 行 + 5 测试（形状参考，**不作实现基线**——`PROGRESS` §4.5 / `31` §六）；**A1~A10 全部收口、B 类扫完**，下一步 **P5.1**。

| 文档 | 内容 | 状态 |
|---|---|---|
| **[PROGRESS](PROGRESS.md)** | **进展与路线（先看这份）**：**我们现在在哪一段**、**已经定死什么（防重复讨论的结论索引，按主题列 30+ 条带编号）**、下一步顺序与理由、**6 条已知风险**、上游对齐状态（pi v1.8.0 / Pi.NET 已对齐）。与 `TODO` 的分工：**本文管阶段与顺序，`TODO` 管具体条目** |
| **[PRINCIPLES](PRINCIPLES.md)** | **指导思想与第一性需求（总纲）**：问题与期许、三次收窄、"通用/可扩展/可再封装"三分；**§二 身份坐标「框架 = 产物 vs 框架 = 内核」**（同：简易 + 高扩展；异：pi 使用者改造流程、产物是自己用的工具，我们的使用者封装产品、产物是给玩家玩的东西）+ **七条推论** + 反向约束（中间式 ≠ 可以糙）+ **§2.5 责任边界**（框架不假设 mod 恶意）；**§2.6 交付形态与可改性**（两种交付 DLL/源码自选、三层可改性地图 契约/插槽/实现、每个大件一个 seam、封装贬值清晰升值）；**五条指导思想**；一条硬边界；六条必改清单；**六问判据决策树**；命名约定 + **§7.2b 使用面(5) / 实现面(6) 二分**；**文档层级：本文 > DECISIONS > 正文**。**v1.8 按 `38` 的 B 类扫除清掉 `IToolFace` 三处残留**（`IToolFace` 与 `Face` 字段早已删除，工具集改走 `SetActiveTools`）；v1.7 按 `37` 更正两处（推论 4 的 `IModelCatalog.ListModelsAsync()` → `GetAvailableAsync()`；§2.1 替换点表的"模型调用 | `ILlmGateway`"一行） | v1.8 |
| **[ANTI-PATTERNS](ANTI-PATTERNS.md)** | **加戏清单（过程记录）**：记**我们真的犯过、后来又撤回的错**，不是“可能错的做法”。四条：A-1 工具集独立成 entry（pi 有 `SystemMessage.ToolsAdded`）/ A-2 State·Event 做成底层 entry（pi 有 `CustomEntry` + `CustomMessageEntry`）/ A-3 压缩带 `WorldState`（框架没有世界，只有观测）/ A-4 全文档漏了 `CustomEntry`（减法减掉了能力）。**每条给：当时的理由 / 实际证据 / 正确做法 / 教训**。想加东西之前先翻一遍 | v1 |
| **[DECISIONS](DECISIONS.md)** | **决策登记簿（结论层）**：**273 条有效决策**（P5.0 新增 D-265~D-279；12-13 新增 D-252~D-264：A8/A9/A10 收口；D-234~D-241：`24-b` DTO 汇总；D-242~D-251：4 个窄接口；D-216~D-233：R16–R18 定档；D-204~D-215：写保护 / 扩展形状）（A 范围形态 / B 交付分层 / C 线程 / D 装配聚合 / E 配置字段 / F 事件点位 / G 治理 / H 文件工具与域边界 / I 原则与接口面）+ 已废 + 待回填 + 判定词判据。**与正文冲突时以本表为准；与 `PRINCIPLES` 冲突时以 `PRINCIPLES` 为准** | v1.33 |
| [00-项目定位与边界](00-项目定位与边界.md) | 是什么/不是什么、参照 pi、TFM 与 Unity 兼容、分层、硬约束、能力清单、路线 | v1 |
| [01-调研简报-CSharp生态](01-调研简报-CSharp生态.md) | 交给外部联网 agent 的调研简报（含可粘贴 Prompt） | v1 |
| [02-Pi.NET复用评估](02-Pi.NET复用评估.md) | Pi.NET 实测：net8 可用（6 处小改）、netstandard2.1 全量移植不划算；三条复用路线 | v1 |
| [03-开发方法-拆解学习与移植约定](03-开发方法-拆解学习与移植约定.md) | 参考源顺序、版本打钉、三方对照、开发循环、教学体系、里程碑、**§1.4 跨组件通讯契约**、**§1.5 后置能力交接治理**、**§1.6 阶段偏离审查**；S4/S5 范围收敛与锁更新 | v1.6 |
| [04-开发流程分轨与模型路由](04-开发流程分轨与模型路由.md) | 设计/移植/探索三类工作、轻量移植流程、模型档位、成本纪律、失败升级 | v1 |
| [05-教学阶段路线](05-教学阶段路线.md) | S0–S13 教学阶段、参考索引、与 M1/2A/2B 的映射；S3 v3 完成；S4/S5 实现完成并通过独立审计（PASS_WITH_REGISTERED_DEVIATIONS）；**S4/S5 4 协议族 + 首批 profile 收敛与任务组划分**；后置能力阶段门禁 | v1.10 |
| [06-工程架构与包依赖](06-工程架构与包依赖.md) | 当前 solution/工程/依赖方向/TFM/职责/边界/构建命令；B 通讯端口；S3 v3/S4 状态 | v4 |
| [07-通讯层集成契约](07-通讯层集成契约.md) | **PiUnityAgent ↔ UnityLlmTransport 的唯一接缝**：Fetch 端口、适配器、映射、版本锁、Phase 0–6 证据 | v2 |
| [08-必要功能清单与冗余判定](08-必要功能清单与冗余判定.md) | **范围判据**：三问筛出 15 项必要功能（分三档）+ 最少实现 + 现状；明确不做清单与判断记录；存储路径与三种"写"的落地纪律 | v1 |
| [09-开发者工作台与Trace契约](09-开发者工作台与Trace契约.md) | **开发期接缝**：`.piunity/` 目录、session 模型（抄模型不抄格式）、trace 事件语义四条完备性、`contextDigest` 可重建、`tokensByKind` 八分类、六条验收标准、三阶段交付、四层能力、切点两种粒度、mock 两层、与 dsh-context 的借鉴关系；**§11.1 药老阶段的五条桥接标准** | 需求稿 v1.2 |
| [10-阶段S9-上下文组装](10-阶段S9-上下文组装.md) | **S9 spec 骨架**：`run / turn / stage / attempt` 术语钉死（不引入 dsh 的 turn）、分段与预算草案、`contextDigest` 规范化规则（唯一阻塞项）、五条验收标准；**§三上下文装配待补** | 骨架 v0.1 |
| [12-目标收缩-太吾AI运行时](12-目标收缩-太吾AI运行时.md) | **目的与范围（当前唯一权威）**：从"平台无关底座"收缩到"太吾 AI 运行时"；两个交付物（药老重构 → 说书人）；减法方向与向上看的判据；剪刀线（纵向机制保留 / 横向适配砍掉）；Unity 五约束取舍；**覆盖 00 中"跨游戏通用"相关表述** | v1 |
| [13-四个锚点与框架定位](13-四个锚点与框架定位.md) | **框架定位（讨论中）**：四个锚点（先行框架带能力 / netstandard2.1 DLL 交付 / 两个暂停态 / 江湖有灵为标尺）；判据两档改三档；已定三条（核心库零 Unity 依赖、会话按 key 多实例、extensions 带机制不带分发）；**六项未决问题与读代码计划**；修正 12 §六 | v0.2 |
| [14-线程方案与失效对策](14-线程方案与失效对策.md) | **Runtime 线程形态（方案稿）**：方案 A（后台 loop）/ B（主线程 loop）的形状与失效模式对照；A 的五条隐患（野线程/静默异常/读写竞争/取消延迟/调试）与解法；**六条写代码前必须定死的设计**；监督者模式四个细节（心跳、trace≠state、重启对账、重启风暴）；未解决五项 | v1 |
| [15-Runtime架构与讨论方法](15-Runtime架构与讨论方法.md) | **Runtime 架构（当前讨论纲）**：三层分工（Mod 宿主 / 能力 Host / Runtime）；Host 的本质是四样环境能力；Runtime 七模块与三个设计决策；以 AgentSession 为向导的理由与五条职责线；**权威是 entries 不是 messages**；两处必须拧正的说法（loop 模式 / 会话容器）；UI 三层复用；**§八 文档计划 `15`–`24`（架构总图在 `17`）** | v1.1 |
| [16-主题清单与聚合归类](16-主题清单与聚合归类.md) | **搬迁判定（当前清单）**：`core` 34,893 行的七个聚合归类（Event / Entry / Session / Context / Tools / Loop / Security + 装配层）；十五个主题的判定；**三档判词**（搬 / 改 / 不做 + 框架能承载，判据见附录，与 `DECISIONS` D-060~062 一致）；`tools/` 拆为"留 6 个基础文件工具 2,650 + 砍 2,277"；不做约 10,900；**折算 6.8–8.2k 行 C#**；含 `branch-summarization` 本期做（D-070）；五项重判记录；`agent-session.ts` 按"驱动 vs 暴露"拆分的判据 | v2 |
| [17-总体架构-五层三通道与硬性差距](17-总体架构-五层三通道与硬性差距.md) | **架构总图（底图，后续所有契约的基准）**：五层分包与 **UnityEngine 硬边界**；三个引入场景（药老 / 江湖有灵 / 说书人）的代码骨架；**一次交互只有三次跨线程**；**六条硬性差距**（线程、fs/fetch、副作用、沙箱、扩展加载、活引用）与各自代价；照搬清单（机制全搬）；偏离按三类归档；**§二之二 mod 加载与四条“不能假设”**（不能靠进程重启做清理）；**§二之三 11 一生九个时刻与三种所有权**（创建权 mod / 持有权与终结权框架）；**§二之四 工具并发模型**（两个“串行”的区分、默认 Sequential、三档分类、共享文档四保证 + 三路径）；**§二之三 对象/线程/GC**（一个堆无隔离、私有靠未发布、**对象三态 Hot/Cold/Disposed + Task 短命**、**并发只争线程/GC/帧预算**、僵尸 Agent、换档五步、Boehm 差异、冷存前提是“没人看”）；`19`–`24` 导航；五条「架子立住」验收标准 | v2.10 |
| [18-装配-四个时刻与四层契约](18-装配-四个时刻与四层契约.md) | **装配骨架（v3.21）**：四个时刻（t0-a 框架 / t0-b 业务 / t0-c 恢复 / t1 轮次）；三词边界；① 完整定死（七聚合 + 六步装配 + 三条约束）；② `AgentSessionOptions` **11 字段**（`Face` / `CheckpointPolicy` 已删，D-145/D-146）；**§三之二 七个注册面 + 六个决策点 + 一条写入通道**（`RegisterModelRouter` 为第 8 入口，`AppendEntry` 为写入通道）；**§三之二·补二 扩展能做的四件事**（做 / 拦 / 存 / 说，含 `IExtensionApi` 完整定义）；§三之三 mod 作者开发侧；③ 恢复四情况（fail-closed）；④ `Assemble` 泛型形状；§六 待办 + 回填纪律 | v3.21 |
| [19-AgentSession-01-读面](19-AgentSession-01-读面.md) | **对外接口定义（v5.39）**：四条通道 + 三道闸 + “先找安全形态再判砍”；38 读逐条重审；`AgentStatus` 31 存值 + 3 派生；**`Messages` COW + 五类跨线程数据 + 单写者**；**附录 A 角色接口**（5 使用面 + 6 实现面、pi 派生 50 + 自造 6 = **56**、`Read 26`、七阶段蓝图、模型配置分工）；**附录 B 能力面划分**（38 → 7 面 → 我们 9 面 → 4 模块 → 3 接口）+ **逐面定稿**（A 3→6 / D 4→5 / E 3→4 / B 10→7+2+1 / C 10→8+1 / F 4→1+1+1 / G 88→16 / **H 0→2+1** / **I 0→2+2**，9 面收口）。**A6 起三处收口**：`AgentStatus` 四处定义合一（存值 27→29）、`CompactionResult` 拆名、**A7 四个窄接口的三处重复定义合一**（A.9 那份删除，B.6.5 改指针） | v5.39 |
| [23-运行期与安全](23-运行期与安全.md) | **运行期与安全（v2.13）**：原「安全前瞻」升为正文——七块一次运行里的规则：**写保护三层**（意图 / 界标 / 收口 + 四象限恢复 + `ITool` 三处签名）· **附一 工具实现面** · **附二 会话关闭五步** · **附三 控制队列** · **附四 压缩与分支**（State 快照 / Event 索引 / 检索代替驻留 / 防风暴三条）· **附五 重试与命名**（边界=模型请求 / 退避跳心跳 / 名字进 names.json）· **附六 导出与诊断**（能组合就砍 / 脱敏）· **附七 命令与消息注入**（执行归 mod / 记录归框架） | v2.18 |
| [20-会话与状态](20-会话与状态.md) | **会话与状态（v0.14，13 节全部定稿）**：按「存 / 算 / 认」三段——**存**（文件布局 / entry 公共字段 / append-only 三条推论 / **11 种 entry 全搬、0 新增**）+ **算**（§6 模型投影：窗口+基线、四步链、七种返回 `[]`；§7 **给 UI 的原料**：三样拉取式 + 全部可配 + 框架不定义 UI 类型；§8 三种可见性 / §9 三消费者加载与释放）+ **认**（`SessionKey` 三层 / 加载路径与重入 / Cold / **零元数据文件**） | v0.19 |
| [21-事件与分发](21-事件与分发.md) | **事件与分发（v1.7）**：三条通道（`UiDelta` 字 / `Messages` 态 / `Subscribe` 事）· **两层事件**（Core 10 → Session **24**，账 7+3+17）· 收敛原则（**离散发事件、连续读快照**；**有返回值的是决策钩子不是事件**）· **24 种事件表 + 关键字段**（⚠️ v1.7 更正：原写"全量 payload 已定义"**是错的**——20/24 零 `record` 定义，`record` 在 [`24-b`](24-b-DTO汇总.md) §4.2）· `MessageEnded` 与 `EntryAppended` 的分界 · 四类落盘 · **投递语义**（主线程 / 保序 / 有界丢最旧 / 异常不传染 / 每帧上限 64 / `kinds` 过滤在分发前）· 订阅生命周期 · **§九之二 四处与 pi 对账** | v1.8 |
| [24-接口定稿](24-接口定稿.md) | **接口定稿（v1.0，24-a）**：把 `17`–`23` 合成一张**可编译的表**——55 个成员 × 六列（名字 / 签名 / **面** / **层** / **形态** / **委托目标**）；**"层"的判据是"判断逻辑归谁"不是"数据落到哪"**（否则全表塌进 R1）；**三个协作者 = 三层**（`_facts` / `_session` / `_assembly`）；总数校验 **Read 23 = 7+10+6 · Control 22 = 2+19+1 · Admin 9**；**`R2 × Control = 19` 是唯一扎堆处**；两处"面与层不同构"；**Admin 加子类列不拆接口**（D-174）；**填不出委托目标 = 在 `AgentSession` 里写逻辑 = 违规**；**§八 清单 v0.7 改为实测**（"约 85 个" → 150 个名字）；**v0.8 按 `37` 收口**：`ListAvailableModelsAsync` 的委托目标 `ListAsync` → `GetAvailableAsync`（原写法指向接口上不存在的方法）、窄接口 0/4 → **4/4** | v1.0 |
| **[24-b-DTO汇总](24-b-DTO汇总.md)** | **DTO 汇总（`24` 的第二次交付，A6）**：被 55 行签名引用的全部类型的**冻结形状**。**三条纪律**：只抄不改 / 冲突留裁决 / 零形状先判该不该定。**四处同名不同形已裁决**：`CompactionResult` 拆名 `CompactionOutput`（D-234）/ `AgentStatus` 四处合一（存值 27→31，D-236 + D-267①）/ `CompactionEntry` 文档与源码（D-237）/ `IResourceSource` 两处（转 `TODO` #41）。**新定 5 个零形状**：`ModelRef`（12 处签名依赖，D-238）+ 四个拦截点类型（D-239）。**实测与账上差得多**：类型 150 个名字、事件 payload 20/24 零定义、零形状 8 个。**不改 55 成员 / 24 事件 / 11 entry / `Core` / `Ai`** | v1.6 |
| [25-示例扩展与脚手架](25-示例扩展与脚手架.md) | **尝试稿（前瞻，服务 S13）**：pi 的示例是运行时外部文件、我们是编译期源码，同一个词两种东西；**三层与删除边界**（mod 业务 / 示例 / 框架，示例层整层可删）；**三条规则**（接口跟示例走、示例之间只认 `customType` 数据、零静态状态）；**两种状态存法**（`toolResult.Details` 自动分支正确 vs `AppendEntry` 需重建，默认前者）；**选择表**（有插槽的不用示例）；**删除四步**（删目录 → 删一行注册 → 编译报错 → 冒烟） | v0.3 |
| [26-mod作者指南-五级阶梯](26-mod作者指南-五级阶梯.md) | **面向 mod 作者的使用手册**：**五级阶梯**（L0 配置 / L1 工具 / L2 扩展 / L3 示例 starter / L4 改源码）与逐级判据；**扩展能做的四件事**（做 / 拦 / 存 / 说）；worldstate（L1+L2+L3）与 subagent（L1+L3）的逐层拆解；**不变量三段**（信号 / 恢复 / 失败可见）与验收标准；Spring starter 对照；**三处已知缺口**（`InjectMessage` 不在 ctx 上 / `InjectedMessage` 缺三字段 / `IExtensionApi` 无定义） | v0.6 |
| [27-分层与引入](27-分层与引入.md) | **分层与迁移总纲（v0.5）**：**§1.1 一个不变三个变**（机制照搬；使用者/运行时/交付三变，只有"运行时"要逐条举证偏离）；**§1.2 两个身份**（封装 vs 扩展，分界是 IoC——"扩展"只属于 R3）；**§1.3 三个差异**（产品：一个完全体而非一个包；结构：五级是 pi 一个包的拆解；使用：L0–L2 是主路径，pi 没有中间地带）；**§3.1 R2/R3 界线收窄为"有什么 / 按什么顺序接"**；**§3/§4.4 判据是改错的代价 + R3 的失效条件**；Host 是横向出口不是第 0 层；作者区与 `samples/` 不是层；截断引入五档的自我检验；**重名清单**；江湖有灵 140 文件归属实证；8 条待定 | v0.5 |
| [28-工作区与文件工具](28-工作区与文件工具.md) | **工作区与文件工具（v1.5）**：`res://` vs `user://` 两个空间的所有权、虚拟根与前缀路由、**五个**基础工具（`read` / `write` / `ls` / `grep` / `find`；`edit` 并入 `write`）、**原子写分级（可校验 × 丢多痛 + `commit point`）与单文件写队列**、`read` 的 `artifact://` 分支（R18b） | v1.5 |
| [29-上下文装配与按需加载](29-上下文装配与按需加载.md) | **上下文装配（v1.3）**：四段结构、判断权分裂（读不读=模型/砍哪段=框架）、三层可改性、`IResourceSource` 与默认实现、明确不给的、**单条 `toolResult` 的上界由框架闸门补**（R18a） | v1.3 |
| [30-AgentSession-迁移分类](30-AgentSession-迁移分类.md) | **55 个成员逐个判"能不能迁移"**：对照 `upstream/v1.8.0` 的 75 个公开成员，四分（30 直通 / 14 改名合并 / 7 自造 / 3 转发）——**判据是"改不改状态"，不是"在不在 pi 里"** | v1 |
| [31-薄切片发现](31-薄切片发现.md) | **薄切片跑了什么、暴露了什么**：不是"开始实现"，是**验证签名主干成立**（665 行 + 5 测试）。**6 个发现**（`AssistantMessage` 的 required 字段 / `SystemPrompt` 不在 entry / 两套内容类型 / `Timestamp` 无损 / `StreamFn` 零适配 / polyfill）。**§六 探针与契约的四处差异**（A8）——**P5 从空目录写起，不要照抄** | v1.1 |
| [交接-2026-12-06](交接-2026-12-06-设计期状态.md) | **设计期交接**：现状 / 唯一卡点 / 下一步 / 判据速查 / 必读顺序 / 七个已知的坑 | 🗄 历史 |
| **[32-判据链总纲](32-构建期判据链.md)** | **四代判据 + 回流线 + 形状挤压（写任何 spec 前必读）**：**① 迁移期**（pi 是真相源）/ **② 构建期**（需求是真相源，pi 只决定长相）/ **③ 契约编译期**（`24-b` 是唯一来源，Q0→Q1→Q2）/ **④ 实现期**（行为文档是规则来源）。**§三 回流线**：判不了 ≠ 自己判——"① 层没定"要问人；**§四 形状挤压**：写法约束会倒逼形状（`required`→`init` 的实例），挤压可以，静默不行。**§六.2 四问清单**是每份 spec 的首屏必答。v2.0 由 v1.0 的「构建期判据链」升级 | v2.0 |
| [33-entry落地](33-entry落地.md) | **entry 的序列化落地**：11 种 entry 的 JSON 形态、多态判别子、`[JsonDerivedType]` 声明、append-only 的物理形式 | v1 |
| **[34-文档通读复述与Runtime前置缺口](34-文档通读复述与Runtime前置缺口.md)** | **全量通读产出（先看这份）**：`docs/` 22,547 行的**六段脉络复述** + **需求与目的分析**（第一性需求 / 身份坐标 / 四个锚点 / 契约各自的目的 / 两份需求倒推）+ **两张预计架构图**（[`assets/架构总图-五层三通道.svg`](assets/架构总图-五层三通道.svg)、[`assets/53成员-三面三层与迁移四分.svg`](assets/53成员-三面三层与迁移四分.svg)）+ **Runtime 前置缺口台账**（A 阻塞 9 项 / B 过期 10 项 / C 挂账 8 项）+ 建议顺序与唯一待拍板项。**A1~A10 全部收口** | v3 |
| **[35-扩展形状](35-扩展形状.md)** | **扩展的三张表（取代 `18` §三之二 / §三之二·补二 / §三之三示例 / 附录 B）**：注册 8 + 订阅 1 + 拦截 6 + 原语 3 + 只读 1 = `IExtensionHost` 19 成员；**拦截点只能落在 `Core` 已有的钩子上**（实测 `AgentOptions` / `ToolCallHooks` / `ToolExecution`）；事件 **24 种**、38 废止；`R16 → IToolGuard → 扩展拦截` 的顺序；合并语义与线程语义；与 pi 的三条要举证的能力缺失。**v1.2 按 `37` 修正 §七 第 4 行**：`Core.GetApiKey` 不接 `ICredentialStore`（那个接口不给读明文），改接 `Ai` 的 `Models.GetAuthAsync` | v1.2 |
| **[36-OGA四条落地](36-OGA四条落地.md)** | **R16–R18 的落点定档**（判定早已做完，本文只答"落在哪、什么形状、怎么删"）：R16 重复调用三档（`BeforeToolCall` 计数 + `PrepareRequest` 注入）、R17 上下文溯源（`custom` entry `model_context_snapshot`）、R18a 结果有界 16 KB + **失败码 7 → 3**、R18b artifacts（独立配额 + `read` 的 `artifact://`）。**四条都不改 `Core` / 不新增 entry 类型 / 不改 55 个成员**；含 canonical JSON 八条规则（同时解除 `09` §十二-2 的阻塞项）与 `customType` 登记表 | v1.0 |
| **[37-四个窄接口](37-四个窄接口.md)** | **A7：`IModelCatalog` / `ILlmGateway` / `ICredentialStore` / `IModelCatalogAdmin` 定档**。**不是"设计四个接口"，是把 `Ai` 层已有的全量门面削成不给 mod 递刀的窄接口** —— 删掉 `CredentialStore.ReadAsync`（明文凭据）、`GetProviders`（`IProvider` 对象）、`GetModels`（含 `BaseUrl` 的 `Model`）、`Stream` 全家。`ILlmGateway` 是唯一从零设计的（mod 侧旁路入口，不是模型调用的替换点）。**四个接口 13 个成员、依赖 10 个类型，零待定形状**；三条硬矛盾已裁决（`24` 委托目标 / `35` 的 `GetApiKey` 接线 / 密钥加密）。**55 成员不变** | v1.0 |
| **[38-三项收口](38-三项收口.md)** | **A8 / A9 / A10：探针对齐 / `SessionKey` 拆名 / `ITool` 三处**。**三项都不是"待定"，是"已经矛盾了但没人回来清理"**（同 A6 的 `AgentStatus` 四处、A7 的窄接口七处）。**A8** 探针与契约四处差异（最危险：`SystemTrigger` 同名不同形）→ `31` §六 写明，不删不改，**P5 从空目录写起**。**A9** `08` 的存储 key 与业务键**撞名**（一个抛、一个 sanitize）→ 更名 `StorageKey`；**并挖出 `WorldId` 没有生产端这个真缺口**（`TODO` #49）。**A10** 账上写两处实际**三处**（`PrepareArguments` 入参）。**13 条决策 D-252~D-264；55 成员不变** | v1.0 |
| **[39-P5实施拆分](39-P5实施拆分.md)** | **P5 的执行拆分（写代码前先看这份）**：**十阶段三里程碑**——M1 能构造（P5.0 契约编译 / P5.1 装配骨架 + TestHost）→ **M2 能跑一条 run**（P5.2 R1 事实层 / P5.3 事件分发 / P5.4 会话外壳）→ M3 全契约可用（P5.5 模型与工具 / P5.6 上下文与压缩 / P5.7 扩展 / P5.8 运维 / P5.9 Hosts）。**依据三条**：依赖方向单一、55 成员已分 25 个部件、R2 的 32 成员是四簇 + 七挂件。每阶段给**成员清单 / 输入文档 / 验收判据 / 风险 / superpowers 用法**。P5.9 兼作 `27` §4.4 的 R2/R3 边界检验 | v1.0 |
| **[40-P5开发指导](40-P5开发指导.md)** | **P5 的执行期手册（每份 spec / plan / review 前扫一眼）**：**五步判据**（需求 → Unity 挤压 → 三小问（机制问 pi / C# 落法问 pi.net / 写法问 Ai·Core）→ 追问「它为什么这样」→ 自己设计的两道关）· **三份源码的分工与能照 / 不能照清单** · **三条纪律**（写节标题 / 转述不超决策 / 判不了问出去）· **四代 × 十阶段**（每阶段起点不同）· **八种失效模式**（每种都带 P5.0–P5.2 的真实案例）· spec / plan / review 的必答清单。它是 `32` 的用法，不是新的判据来源 | **新增** |
| [jianghu/](jianghu/README.md) | **拆解江湖有灵工作区**：按四条业务链路倒推框架需求（方法论 + 逐链路分析 + 结论） |
| [oga/](oga/README.md) | **拆解 OpenGameAgent 工作区**：同作者、同底座（pi）、不同生态——验证分层 + 补细节 + 分清"约束逼出来的"与"普适的" |
| [TODO-设计待办](TODO-设计待办.md) | **设计期挂账**：做面 37 项与听 1 项（→`23`/`22`）、会话与状态 7 项（→`20`）、安全 7 项（→`23`）、检查点 10 项（→`18`/`20`/`23`/`24`）、健康 6 项（→`18`/`20`/`22`/`23`/`24`）、事件 2 项（→`21`/`22`）、其它 3 项（→`23`/`24`）、明确不做 6 条 | v2.1 |
| [SOP/后置能力交接治理](SOP/后置能力交接治理-SOP-2026-11-07.md) | 后置能力台账字段、代码锚点、阶段开工/收尾门禁、`check-deferred.py` 规则 | v1 |
| [SOP/阶段偏离审查](SOP/阶段偏离审查-SOP-2026-11-08.md) | 每阶段完成后独立 subagent 审计公共形状/行为/wire/生态；A/B/C/D/Shape gap 判定与合并门禁 | v1 |
| [待办-后置能力](待办-后置能力.md) | D1–D15 唯一权威台账（形状锚点/验收测试/状态/完成提交；S4 收尾 D2/D6/D9/D10/D12/D13/D14 已完成；S5 收尾 D1/D6/D7/D10 已完成；D14=S4 helpers/identity 头生成；D15=Anthropic federation，后续扩展） | v6 |
| [audits/](audits/README.md) | 阶段偏离审计报告索引；S3 v2/v3 + 复核、S4/S5 审计已登记；**2026-11-13 增 S1–S8 与 pi 结构级对齐审计**；**2026-12-03 增文档治理体检**（断链 0 / 索引竖线 3 处 / 版本差 2 处，均修；预警 6 份旧文档已被覆盖） | 持续追加 |
| [upstream/](upstream/README.md) | **上游巡检机制**：基线（`baseline.json`）、路径映射（`map.md`）、扫描脚本（`scripts/upstream_scan.py`）、A/B/C/D 判定流程与报告索引 | 建立于 2026-11-13 |
| [decisions/2026-11-07-通讯端口归属](decisions/2026-11-07-通讯端口归属.md) | A/B 决策记录：选 B（PiUnityAgent 自有 Fetch 端口） | 已接受 |
| [superpowers/specs/2026-11-05-S1-消息与内容模型-design.md](superpowers/specs/2026-11-05-S1-消息与内容模型-design.md) | S1 实现设计 spec | ✅ 已实现并合 main |
| [superpowers/plans/2026-11-05-S1-消息与内容模型.md](superpowers/plans/2026-11-05-S1-消息与内容模型.md) | S1 实现计划 | ✅ 已执行 |
| [superpowers/specs/2026-11-05-S2-流式事件协议-design.md](superpowers/specs/2026-11-05-S2-流式事件协议-design.md) | S2 流式事件协议 spec | ✅ 已实现并合 main |
| [superpowers/plans/2026-11-05-S2-流式事件协议.md](superpowers/plans/2026-11-05-S2-流式事件协议.md) | S2 实现计划 | ✅ 已执行 |
| [superpowers/specs/2026-11-05-S3-Provider抽象与Faux-design.md](superpowers/specs/2026-11-05-S3-Provider抽象与Faux-design.md) | S3 Provider + Faux 原 spec | ✅ 初版已合 main |
| [superpowers/plans/2026-11-05-S3-Provider抽象与Faux.md](superpowers/plans/2026-11-05-S3-Provider抽象与Faux.md) | S3 实现计划 | ✅ 已执行 |
| [superpowers/specs/2026-11-07-S3-对齐返工-design-v2.md](superpowers/specs/2026-11-07-S3-对齐返工-design-v2.md) | S3 形状对齐返工 spec v2（B 通讯端口：Fetch 端口 + Host 适配器；LazyStream 已对齐 pi/pi.net） | ✅ 已实现并合 main |
| [superpowers/plans/2026-11-07-S3-对齐返工-v2.md](superpowers/plans/2026-11-07-S3-对齐返工-v2.md) | S3 返工 v2 实现计划（Fetch/Model/Options/Auth/LazyStream/Models/Faux + 文档门禁） | ✅ 已执行 |
| [superpowers/specs/2026-11-08-S3-v3-偏离补齐-design.md](superpowers/specs/2026-11-08-S3-v3-偏离补齐-design.md) | S3 v3.1 偏离补齐 spec：Auth 全套形状、Auth 解析顺序/锁语义、ModelsError/ProviderFactory/FilterAll、ClientIdentity、LazyStreamObserver、ModelsStore、Options 严格化（§6 表已逐行对齐代码） | ✅ 已实现 + 独立审计 PASS_WITH_REGISTERED_DEVIATIONS（待用户验收合 main） |
| [superpowers/plans/2026-11-08-S3-v3-偏离补齐.md](superpowers/plans/2026-11-08-S3-v3-偏离补齐.md) | S3 v3.1 实现计划（Auth/ProviderFactory/Models/Options/Faux/ClientIdentity + 最终独立审计） | ✅ 已执行（Task 9 审计/复核完成；D14 转 S4） |
| [superpowers/specs/2026-11-08-S4-OpenAI家族协议适配-design.md](superpowers/specs/2026-11-08-S4-OpenAI家族协议适配-design.md) | S4 OpenAI 家族（completions + responses）协议适配 spec：首批 8 家 profile、MockFetch、Dn 承接、三方偏离表 | ✅ 已实现 + 独立审计 PASS_WITH_REGISTERED_DEVIATIONS（已合 main） |
| [superpowers/plans/2026-11-08-S4-OpenAI家族协议适配.md](superpowers/plans/2026-11-08-S4-OpenAI家族协议适配.md) | S4 实施计划：UnityLlmTransport 源码 vendoring + Hosts.Net8 Fetch 适配器 + 两协议/8 家 profile/Dn/审计 | ✅ 已执行（已合 main） |
| [superpowers/specs/2026-11-08-S5-Anthropic与Google协议适配-design.md](superpowers/specs/2026-11-08-S5-Anthropic与Google协议适配-design.md) | S5 Anthropic/Google（anthropic-messages + google-generative-ai）协议适配 spec：7 家 profile、MockFetch、D1/D6/D7/D10 承接、三方偏离表 | ✅ 已实现 + 独立审计 PASS_WITH_REGISTERED_DEVIATIONS（已合 main） |
| [superpowers/plans/2026-11-08-S5-Anthropic与Google协议适配.md](superpowers/plans/2026-11-08-S5-Anthropic与Google协议适配.md) | S5 实施计划：两协议适配器 + 7 家 profile/D1 OAuth/D7 store/D6/D10/文档/审计（10 任务） | ✅ 已执行（已合 main） |
| [superpowers/specs/2026-11-09-S6-工具契约与注册-design.md](superpowers/specs/2026-11-09-S6-工具契约与注册-design.md) | S6 工具契约与注册 spec：AgentTool/AgentToolResult、pi-schema 校验移植、D21 登记、三方偏离表 | ✅ 已实现 + 独立审计及复核 PASS_WITH_REGISTERED_DEVIATIONS |
| [superpowers/plans/2026-11-09-S6-工具契约与注册.md](superpowers/plans/2026-11-09-S6-工具契约与注册.md) | S6 实施计划：Schema 引擎移植 + ToolValidation + Core 契约 + D21 + 审计 | ✅ 已执行 |
| [superpowers/specs/2026-11-09-S7-AgentLoop-design.md](superpowers/specs/2026-11-09-S7-AgentLoop-design.md) | S7 Agent Loop spec：双层循环/工具批次/事件/hooks/D16 承接、三方偏离表 | ✅ 已实现 + 审计复核 PASS_WITH_REGISTERED_DEVIATIONS（待用户验收） |
| [superpowers/plans/2026-11-09-S7-AgentLoop.md](superpowers/plans/2026-11-09-S7-AgentLoop.md) | S7 实施计划：D16 引擎/接线 + Core 形状/工具执行/AgentLoop + 审计 | ✅ 已执行 |
| [learning/](learning/README.md) | 教学与心智模型：导读、Q&A、逐阶段教学篇 | 骨架 |
| [learning/REFERENCES.md](learning/REFERENCES.md) | pi 教学项目逐章参考索引（按 S0–S13） | v1 |
| [archive/2026-11-06-Unity流式HTTP与SSE-调研问题](archive/2026-11-06-Unity流式HTTP与SSE-调研问题.md) | 通讯组件立项前的调研问题（历史） | 🗄 已被 UnityLlmTransport docs 取代 |
| [archive/2026-11-06-Unity流式HTTP与SSE-调研结论](archive/2026-11-06-Unity流式HTTP与SSE-调研结论.md) | 通讯组件立项前的调研结论（历史） | 🗄 同上 |
| [../PORTING.md](../PORTING.md) | 上游文件 → PiUnityAgent 的逐文件映射与版本卡 | 持续更新 |
| [../sop/02-参考源同步](../sop/02-参考源同步-2026-11-05.md) | 参考源同步与版本打钉的操作手册 | v1 |

## 待补

- `08-Core-MVP设计.md`：消息/事件/工具/会话的类型契约与状态机
- `09-宿主适配设计.md`：Unity 主线程、Fetch 适配器、双进程 RPC
- `10-扩展SDK设计.md`：IExtension 生命周期、执行位、权限
- `11-选型结论.md`：外部调研 + pi.net 实验回收后的最终决定
- `model/`：心智模型系列（总览/循环/事件/工具/上下文/会话压缩/技能扩展/provider）
- `decisions/`：后续决策日志（首条已落 `2026-11-07-通讯端口归属`）
