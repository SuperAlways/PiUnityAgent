# docs · 索引

> **状态约定**：✅ 已完成/已合 main · 🟡 待 review/待执行 · ⬜ 未开始 · 🗄 历史归档
> **最后同步**：2026-12-04（**建 PROGRESS + 上游对齐审计**）：新建 **`PROGRESS` v1.0**（阶段、30+ 条已定死的结论索引、下一步顺序、6 条风险、上游对齐状态）；`Ai`/`Core` 的 v1.5.0→v1.8.0 审计出清单——**`Core` 只有 3 条**（1 个真 bug + 2 个 `streamProxy`），**`Ai` 12 条**（P0 三条：Groq strict schema / `openai-completions` 的 `reasoning.text` 签名 / 上下文溢出检测）；`DECISIONS` 补登记 **D-180~D-182**（一个不变三个变 / 两个身份 / 三个差异，此前只在 `27` 里没进决策簿），共 **182 条**
> **底座进度**：`Ai` 与 `Core` **都已对齐上游 v1.8.0**（#9986 已修 `5ce0ceb`）；`Runtime` 仍为 0 个 `.cs`，`24-a` 骨架表已出；**需求界定已完成**（江湖有灵全量拆解），下一步 **`24-b`**（详见 `PROGRESS` §四）

| 文档 | 内容 | 状态 |
|---|---|---|
| **[PROGRESS](PROGRESS.md)** | **进展与路线（先看这份）**：**我们现在在哪一段**、**已经定死什么（防重复讨论的结论索引，按主题列 30+ 条带编号）**、下一步顺序与理由、**6 条已知风险**、上游对齐状态（pi v1.8.0 / Pi.NET 已对齐）。与 `TODO` 的分工：**本文管阶段与顺序，`TODO` 管具体条目** |
| **[PRINCIPLES](PRINCIPLES.md)** | **指导思想与第一性需求（总纲）**：问题与期许、三次收窄、"通用/可扩展/可再封装"三分；**§二 身份坐标「框架 = 产物 vs 框架 = 内核」**（同：简易 + 高扩展；异：pi 使用者改造流程、产物是自己用的工具，我们的使用者封装产品、产物是给玩家玩的东西）+ **七条推论** + 反向约束（中间式 ≠ 可以糙）+ **§2.5 责任边界**（框架不假设 mod 恶意）；**§2.6 交付形态与可改性**（两种交付 DLL/源码自选、三层可改性地图 契约/插槽/实现、每个大件一个 seam、封装贬值清晰升值）；**五条指导思想**；一条硬边界；六条必改清单；**六问判据决策树**；命名约定 + **§7.2b 使用面(5) / 实现面(6) 二分**；**文档层级：本文 > DECISIONS > 正文** | v1.6 |
| **[ANTI-PATTERNS](ANTI-PATTERNS.md)** | **加戏清单（过程记录）**：记**我们真的犯过、后来又撤回的错**，不是“可能错的做法”。四条：A-1 工具集独立成 entry（pi 有 `SystemMessage.ToolsAdded`）/ A-2 State·Event 做成底层 entry（pi 有 `CustomEntry` + `CustomMessageEntry`）/ A-3 压缩带 `WorldState`（框架没有世界，只有观测）/ A-4 全文档漏了 `CustomEntry`（减法减掉了能力）。**每条给：当时的理由 / 实际证据 / 正确做法 / 教训**。想加东西之前先翻一遍 | v1 |
| **[DECISIONS](DECISIONS.md)** | **决策登记簿（结论层）**：**182 条有效决策**（12-04 新增 D-160~D-182；D-014 已废、D-015 部分修正；D-098/D-099 已废）（A 范围形态 / B 交付分层 / C 线程 / D 装配聚合 / E 配置字段 / F 事件点位 / G 治理 / H 文件工具与域边界 / I 原则与接口面）+ 已废 + 待回填 + 判定词判据。**与正文冲突时以本表为准；与 `PRINCIPLES` 冲突时以 `PRINCIPLES` 为准** | v1.8 |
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
| [18-装配-四个时刻与四层契约](18-装配-四个时刻与四层契约.md) | **装配骨架（v3.15）**：四个时刻（t0-a 框架 / t0-b 业务 / t0-c 恢复 / t1 轮次）；三词边界；① 完整定死（七聚合 + 六步装配 + 三条约束）；② `AgentSessionOptions` **十字段**（`Face` / `CheckpointPolicy` 已删，D-145/D-146）；**§三之二 七个注册面 + 六个决策点 + 一条写入通道**（`RegisterModelRouter` 为第 8 入口，`AppendEntry` 为写入通道）；**§三之二·补二 扩展能做的四件事**（做 / 拦 / 存 / 说，含 `IExtensionApi` 完整定义）；§三之三 mod 作者开发侧；③ 恢复四情况（fail-closed）；④ `Assemble` 泛型形状；§六 待办 + 回填纪律 | v3.15 |
| [19-AgentSession-01-读面](19-AgentSession-01-读面.md) | **对外接口定义（v5.29）**：四条通道 + 三道闸 + “先找安全形态再判砍”；38 读逐条重审；`AgentStatus` 27 存值 + 3 派生；**`Messages` COW + 五类跨线程数据 + 单写者**；**附录 A 角色接口**（5 使用面 + 6 实现面、pi 派生 50 + 自造 6 = **56**、`Read 26`、七阶段蓝图、模型配置分工）；**附录 B 能力面划分**（38 → 7 面 → 我们 9 面 → 4 模块 → 3 接口）+ **逐面定稿**（A 3→6 / D 4→5 / E 3→4 / B 10→7+2+1 / C 10→8+1 / F 4→1+1+1 / G 88→16 / **H 0→2+1** / **I 0→2+2**，9 面收口） | v5.29 |
| [23-运行期与安全](23-运行期与安全.md) | **运行期与安全（v2.13）**：原「安全前瞻」升为正文——七块一次运行里的规则：**写保护三层**（意图 / 界标 / 收口 + 四象限恢复 + `ITool` 三处签名）· **附一 工具实现面** · **附二 会话关闭五步** · **附三 控制队列** · **附四 压缩与分支**（State 快照 / Event 索引 / 检索代替驻留 / 防风暴三条）· **附五 重试与命名**（边界=模型请求 / 退避跳心跳 / 名字进 names.json）· **附六 导出与诊断**（能组合就砍 / 脱敏）· **附七 命令与消息注入**（执行归 mod / 记录归框架） | v2.14 |
| [20-会话与状态](20-会话与状态.md) | **会话与状态（v0.14，13 节全部定稿）**：按「存 / 算 / 认」三段——**存**（文件布局 / entry 公共字段 / append-only 三条推论 / **11 种 entry 全搬、0 新增**）+ **算**（§6 模型投影：窗口+基线、四步链、七种返回 `[]`；§7 **给 UI 的原料**：三样拉取式 + 全部可配 + 框架不定义 UI 类型；§8 三种可见性 / §9 三消费者加载与释放）+ **认**（`SessionKey` 三层 / 加载路径与重入 / Cold / **零元数据文件**） | v0.15 |
| [21-事件与分发](21-事件与分发.md) | **事件与分发（v1.5）**：三条通道（`UiDelta` 字 / `Messages` 态 / `Subscribe` 事）· **两层事件**（Core 10 → Session **24**，账 7+3+17）· 收敛原则（**离散发事件、连续读快照**；**有返回值的是决策钩子不是事件**）· **24 种事件表 + 全量 payload** · `MessageEnded` 与 `EntryAppended` 的分界 · 四类落盘 · **投递语义**（主线程 / 保序 / 有界丢最旧 / 异常不传染 / 每帧上限 64 / `kinds` 过滤在分发前）· 订阅生命周期 · **§九之二 四处与 pi 对账**（`EntryAppended` 只带摘要 / **嵌套工具照搬**（`NestedToolCalls` 已在 `Ai.Types`）/ 重试三时刻 / `queue_update` 不发是因为没有消费者） | v1.5 |
| [24-接口定稿](24-接口定稿.md) | **接口定稿（v0.2，24-a）**：把 `17`–`23` 合成一张**可编译的表**——53 个成员 × 六列（名字 / 签名 / **面** / **层** / **形态** / **委托目标**）；**"层"的判据是"判断逻辑归谁"不是"数据落到哪"**（否则全表塌进 R1）；**三个协作者 = 三层**（`_facts` / `_session` / `_assembly`）；总数校验 **Read 23 = 7+10+6 · Control 22 = 2+19+1 · Admin 8 = 1+3+4**；**`R2 × Control = 19` 是唯一扎堆处**（>1/3 即该拆协作者不拆接口）；两处"面与层不同构"（Read×R3 读装配产物 / Admin×R2 是运维不是装配）；**Admin 加子类列不拆接口**（D-174）；**填不出委托目标 = 在 `AgentSession` 里写逻辑 = 违规**；24-b 待补约 80 个类型 | v0.3 |
| [25-示例扩展与脚手架](25-示例扩展与脚手架.md) | **尝试稿（前瞻，服务 S13）**：pi 的示例是运行时外部文件、我们是编译期源码，同一个词两种东西；**三层与删除边界**（mod 业务 / 示例 / 框架，示例层整层可删）；**三条规则**（接口跟示例走、示例之间只认 `customType` 数据、零静态状态）；**两种状态存法**（`toolResult.Details` 自动分支正确 vs `AppendEntry` 需重建，默认前者）；**选择表**（有插槽的不用示例）；**删除四步**（删目录 → 删一行注册 → 编译报错 → 冒烟） | v0.3 |
| [26-mod作者指南-五级阶梯](26-mod作者指南-五级阶梯.md) | **面向 mod 作者的使用手册**：**五级阶梯**（L0 配置 / L1 工具 / L2 扩展 / L3 示例 starter / L4 改源码）与逐级判据；**扩展能做的四件事**（做 / 拦 / 存 / 说）；worldstate（L1+L2+L3）与 subagent（L1+L3）的逐层拆解；**不变量三段**（信号 / 恢复 / 失败可见）与验收标准；Spring starter 对照；**三处已知缺口**（`InjectMessage` 不在 ctx 上 / `InjectedMessage` 缺三字段 / `IExtensionApi` 无定义） | v0.3 |
| [27-分层与引入](27-分层与引入.md) | **分层与迁移总纲（v0.5）**：**§1.1 一个不变三个变**（机制照搬；使用者/运行时/交付三变，只有"运行时"要逐条举证偏离）；**§1.2 两个身份**（封装 vs 扩展，分界是 IoC——"扩展"只属于 R3）；**§1.3 三个差异**（产品：一个完全体而非一个包；结构：五级是 pi 一个包的拆解；使用：L0–L2 是主路径，pi 没有中间地带）；**§3.1 R2/R3 界线收窄为"有什么 / 按什么顺序接"**；**§3/§4.4 判据是改错的代价 + R3 的失效条件**；Host 是横向出口不是第 0 层；作者区与 `samples/` 不是层；截断引入五档的自我检验；**重名清单**；江湖有灵 140 文件归属实证；8 条待定 | v0.5 |
| [28-工作区与文件工具](28-工作区与文件工具.md) | **工作区与文件工具（v1）**：`res://` vs `user://` 两个空间的所有权、虚拟根与前缀路由、六个基础工具、**原子写与单文件写队列** |
| [29-上下文装配与按需加载](29-上下文装配与按需加载.md) | **上下文装配（v1）**：四段结构、判断权分裂（读不读=模型/砍哪段=框架）、三层可改性、`IResourceSource` 与默认实现、明确不给的 |
| [交接-2026-12-06](交接-2026-12-06-设计期状态.md) | **设计期交接**：现状 / 唯一卡点 / 下一步 / 判据速查 / 必读顺序 / 七个已知的坑 |
| [32-构建期判据链.md](32-构建期判据链.md) | **需求 → pi → Pi.NET 的三层收敛**：`Runtime` 不是迁移，pi 不决定「要不要」 |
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
