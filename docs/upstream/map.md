# 上游映射表（pi → PiUnityAgent）

> **用途**：巡检时把"pi 哪个文件变了"翻译成"我们哪个模块要动"。
> **维护**：新增模块时补一行；映射不到的文件按前缀归入"其他"。
> **基线**：见 [`baseline.json`](baseline.json)（pi `v1.8.0` / `867444a`）。
> **读法（v1.8 起，多对一）**：上游把大文件拆成了模块（`openai-completions` + `-reasoning`、`openai-responses` + `-shared`、`google-generative-ai` + `google-shared`、`anthropic-messages` 抽出 Thread 续接），又新增了 `json-request` / `openai-completions-reasoning` / `sse` / `cache-warming` 等独立文件；我们这边常常是**一个 C# 文件吃下上游 N 个模块**。所以"pi 路径"一列给的是**全集**——其中任何一个变了，都要看这一行，不要按文件名一对一找。
> **不只在 `Api/` 里**：`utils/text.ts`、`utils/estimate.ts` 这类上游工具函数在本仓是**内联**进各适配器的私有静态方法（没有 `Ai/Utils/Text*.cs`）。改上游这两个文件要改 4 个适配器，不是改一个工具类。

## 一、主映射

| pi 路径 | 我们的落点 | 阶段 | 状态 |
|---|---|---|---|
| `packages/ai/src/types.ts`（`Model` / `BaseModel` / `Usage` / 内容块） | `src/PiUnityAgent.Ai/Types/Model.cs`、`Usage.cs`、`ContentBlock.cs`、`TextContent.cs`、`ThinkingContent.cs`、`ImageContent.cs` | S1–S5 | 已移植 |
| `packages/ai/src/types.ts`（消息与 Context） | `Types/Message*.cs`、`Context.cs`、`UserMessage.cs`、`SystemMessage.cs`、`ToolResultMessage.cs`、`TranscriptNormalization.cs` | S2 | 已移植 |
| `packages/ai/src/types.ts`（`StopReason`） | `Types/StopReason.cs` | S3 | 已移植（7 值：pending/stop/length/toolUse/error/aborted/deferred，与 v1.8 一致） |
| `packages/ai/src/types.ts`（`Tool` / `ToolCall`） | `Types/Tool.cs`、`ToolCall.cs`、`MessageValidation.cs` | S2–S6 | 已移植 |
| `packages/ai/src/utils/transcript.ts` | `Core/Agent/AgentTranscript.cs`（internal） | S9 / D11 | **部分**：三个重放函数已有，公开面待 S9 |
| `packages/ai/src/utils/text.ts` | **无独立文件 → 内联**：`ContentText` / `GetSystemMessageText` / `RenderSystemMessageUpdate` 在四个适配器各一份（`AnthropicMessages.cs:2795`/`:2809`/`:2827`、`OpenAiCompletions.cs:1961`/`:1975`、`OpenAiResponses.cs:2307`/`:2321`、`GoogleGenerativeAi.cs:1772`） | S2–S5 | **内联**（原表写的 `Ai/Utils/Text*.cs` 不存在）；`ownedSlice` 无对应 |
| `packages/ai/src/utils/estimate.ts` | **无独立文件 → 内联**：`CalculateContextTokens` / `EstimateTextTokens` / `EstimateMessageTokens`（`OpenAiCompletions.cs:3100`、`OpenAiResponses.cs:1972`、`AnthropicMessages.cs:2997` 等） | S3–S5 | **内联** |
| `packages/ai/src/utils/retry.ts` + `packages/ai/src/utils/provider-retry.ts` | `Ai/Utils/Retry.cs`（助手轮次重试）+ `Ai/Api/ProviderRetry.cs`（请求级重试） | S8 / D17 | 已移植（上游两个文件 → 我们两个文件；只看 `Retry.cs` 会漏） |
| `packages/ai/src/utils/validation.ts` | `Ai/Utils/ToolValidation.cs` + `Ai/Utils/Schema/`（8 个文件） | S6 | 已移植 |
| `packages/ai/src/utils/json-parse.ts` | `Ai/Utils/JsonParse.cs` | 巡检 v1.8 | 已移植 |
| `packages/ai/src/utils/streaming-json.ts` | `Ai/Utils/StreamingJson.cs`（`StreamingJsonParser`）+ `Ai/Api/ToolCallArguments.cs`（`ToolCallArgumentsStream` 的 C# 形状） | 巡检 v1.8 | 已移植（一个上游文件 → 我们两个文件） |
| `packages/ai/src/utils/sse.ts`（v1.8 抽出） | `Ai/Api/Sse/SseEventReader.cs` | 巡检 v1.8 | **行为等价、结构不同（B）**：上游是 push 型 `SseDecoder`，我们逐行 `ReadLineAsync`、无重扫路径；见 [报告 §六 R1](./2026-12-04-report.md) |
| `packages/ai/src/utils/overflow.ts` | `Ai/Utils/Overflow.cs` | 巡检 v1.8 | 已移植（判为溢出即不可重试） |
| `packages/ai/src/cache-warming.ts`（v1.8 新） | `Ai/Utils/CacheWarming.cs` | 巡检 v1.8 | 判定已移植；**宿主挂载未接**（报告 §九） |
| `packages/ai/src/utils/event-stream.ts` | `Ai/Events/EventStream.cs`、`AssistantMessageEventStream.cs`、`IAssistantMessageEventStream.cs` | S2 | 已移植 |
| `packages/ai/src/api/lazy.ts` | `Ai/Events/LazyStream.cs` + `LazyStreamObserver.cs` | S3 | 已移植 |
| `packages/ai/src/utils/identity.ts` | `Ai/Types/ClientIdentity.cs` + `ClientIdentityHelpers.cs` | S4 | 已移植（UA 版本用 Ai 程序集版本、runtime 段恒 `(browser)`，偏离见 spec §10） |
| `packages/ai/src/api/anthropic-messages.ts` | `Ai/Api/AnthropicMessages.cs` + `AnthropicMessageThreads.cs`（`prepareThreadRequest` / `sendThreadRequest` / `RecordThreadReply`）+ `AnthropicOptions.cs` | S3–S5 + v1.8 | 已移植（一个上游文件 → 我们三个文件） |
| `packages/ai/src/api/openai-completions.ts` + `packages/ai/src/api/openai-completions-reasoning.ts`（v1.8 新）+ `packages/ai/src/api/json-request.ts`（v1.8 新） | `Ai/Api/OpenAiCompletions.cs` + `OpenAiCompletionsOptions.cs` | S3–S5 + v1.8 | 已移植（前两个合成一份）：`reasoning_details` 解析/合并（`ParseOpenAIReasoningDetail` :2462、`AppendOpenAIReasoningDetail` :2527）。**`json-request.ts` 是纯抽取，不跟（报告 R5）**：它唯一的新行为是 `onResponse` 对错误响应也回调、每次重试各一次，已由 #12502 落在 `OpenAiCompletions.cs:239-257`；本仓**没有**对应的 `JsonRequest` 文件，下次看到这个文件变化只需比对 `:239-257` |
| `packages/ai/src/api/openai-responses.ts` + `packages/ai/src/api/openai-responses-shared.ts` | `Ai/Api/OpenAiResponses.cs` + `OpenAiResponsesOptions.cs` | S3–S5 | 已移植（二合一）：shared 的 `ConvertResponsesMessages` :720、`ConvertResponsesTools` :1220、`ProcessResponsesStream` :1311 都在同一文件 |
| `packages/ai/src/api/google-generative-ai.ts` + `packages/ai/src/api/google-shared.ts` | `Ai/Api/GoogleGenerativeAi.cs` | S3–S5 | 已移植（二合一） |
| `packages/ai/src/providers/compat-schema.ts` | `Ai/Api/OpenAiCompletions.cs`（`OpenAiCompletionsCompat`）+ `Ai/Api/OpenAiResponses.cs`（`OpenAiResponsesCompat`） | S4 + v1.8 | **部分**：completions 25/30 字段（缺 `openRouterRouting`/`vercelGatewayRouting` 的 typed 字段＝D24，改由 `Model.Compat` 直读 :1065-1082；缺 v1.8 新增的 `requiresNonNullAssistantContent`/`requiresToolsWithToolHistory`/`promptCacheKeyMode`＝C 类 #32/#33/#34）；responses 11/11 |
| `packages/ai/src/api/simple-options.ts` + `packages/ai/src/api/constrained-sampling.ts` | `Ai/Types/SimpleStreamOptions.cs`、`ConstrainedSampling.cs` | S3–S5 | **部分**：类型面已移植，字段未逐条核对（下次巡检要对着看） |
| `packages/ai/src/api/bedrock-converse-stream.ts` | **无对应实现** | 2B | 未移植（原表指向的 `Ai/Api/BedrockConverse.cs` **并不存在**，已改正） |
| `packages/ai/src/api/google-vertex.ts` | **无对应实现** | — | 未移植（D 类；`GoogleGenerativeAi.cs:1066` 只有一句"Vertex Cloud Code Assist 不在范围"） |
| `packages/ai/src/api/openai-codex-responses.ts` + `packages/ai/src/api/azure-openai-responses.ts` | **无对应实现** | — | 未移植（ChatGPT 登录分支＝D18；Azure 只在 `OpenAiResponses.cs:1455` 的注释里出现） |
| `packages/ai/src/api/openai-prompt-cache.ts` | **内联**：`ClampOpenAIPromptCacheKey`（`OpenAiCompletions.cs:3259`）+ 长度常量（:118） | 巡检 v1.8 | 已移植（内联，无独立文件） |
| `packages/ai/src/api/transform-messages.ts` | **无独立文件 → 内联（四份拷贝）**：`TransformMessages` + `SplitErrorToolResultImages` + 3 条 image 占位文案，见 `AnthropicMessages.cs:2496`/`:2070`、`GoogleGenerativeAi.cs:822`、`OpenAiCompletions.cs:1742`、`OpenAiResponses.cs:2088` | 巡检 v1.8 | **内联**（上游抽成一个文件、被 6 个 API 引用；我们每家各一份，**改文案/判据要四处同改**） |
| `packages/ai/src/api/`（其余：`openrouter-images`、`openrouter-chat-images`、`openrouter-images-shared`、`pi-image`、`pi-decision`、`classifier-shared`、`mistral-conversations`、`llama-cpp-classify`、`cloudflare*`、`typesafe-system-one`、`system-one-shared`、`azure-openai-config`、`github-copilot-headers`、`openai-decisions`、`strict-tool-limits`） | **无对应实现** | — | 未移植 / D 类（图像、分类器、Cloudflare、Mistral、llama.cpp 等 API 不在范围；`strict-tool-limits` 只做了单请求降级，见 C #29） |
| `packages/ai/src/providers/<id>.ts`（14 家：anthropic / xai / deepseek / moonshotai(+cn) / zai(+coding-cn) / qwen-token-plan(×3) / xiaomi / groq / openai / fireworks / vercel-ai-gateway / openrouter / minimax(+cn) / google） | `Ai/Providers/{Anthropic,Xai,Deepseek,Moonshot,Zai,QwenTokenPlan,Xiaomi,Groq,OpenAi,Fireworks,VercelAiGateway,OpenRouter,Minimax,Google}Provider.cs` | S4–S5 | 已移植（逐家 id/baseUrl/env 见 `src/PiUnityAgent.Ai/Providers/_mapping.md`） |
| `packages/ai/src/providers/faux.ts` | `Ai/Providers/Faux/` | S3 | 已移植 |
| `packages/ai/src/models.ts` + `packages/ai/src/model-catalog.ts` + `packages/ai/src/models.generated.ts` + `packages/ai/src/providers/model-schema.ts` | `Ai/Providers/Models.cs` + `Models.*.cs`、`Ai/Providers/ModelCatalog.cs`、`Ai/Providers/Auth/ModelsStore.cs`、`Ai/Types/Model.cs` | S3–S5 | **部分**：门面/目录/存储已移植；目录数据取 `Providers/ModelData/*.json`（与 pi.net 逐字节一致），不跟 `models.generated.ts` |
| `packages/ai/src/utils/model-operations.ts` + `packages/ai/src/utils/models-error.ts` | `Ai/Providers/ModelOperations.cs`、`ModelsError.cs` | S4 | 已移植（两个上游文件各对一个 C# 文件） |
| `packages/ai/src/auth/`（含 `auth/oauth/*`） | `Ai/Providers/Auth/`（含 `OAuth/`） | S4–S5 | 已移植（OAuth 细节见 D1；原表写的 `Ai/Auth/` 路径**不存在**，已改正） |
| `packages/agent/src/agent-loop.ts` | `Core/Agent/AgentLoop.cs` + `AgentLoop.Run.cs` + `AgentLoop.Stream.cs` + `AgentLoop.Identity.cs` + `ToolExecution.cs`（`executeToolCalls*`）+ `ToolLoadout.cs`（`declareToolChanges`） | S7 | 已移植（一个上游文件 → 我们六个文件） |
| `packages/agent/src/agent.ts` | `Core/Agent/Agent.cs` + `Agent.Run.cs` + `Agent.Queues.cs` + `AgentState.cs` | S8 | 已移植 |
| `packages/agent/src/types.ts` | `Core/Agent/AgentLoopConfig.cs`、`Core/Agent/AgentOptions.cs`、`Core/Agent/AgentEvent.cs`、`Core/Agent/QueueMode.cs`、`Core/Tools/ToolExecutionTypes.cs`（`ToolExecutionMode` / `AgentToolReplay`）、`Core/Agent/AgentToolCallOutcome.cs` | S8 | 已移植（10 函数位；注意 `ToolExecutionTypes.cs` 在 **`Tools/`** 不在 `Agent/`） |
| `packages/agent/src/stream-fn.ts` | `Core/Agent/DefaultStreamFn.cs` | S8 | 已移植 |
| `packages/agent/src/proxy.ts` | **无对应实现** | — | 未移植（服务端代理场景，无 proxy 层，同报告 #2/#3） |
| `packages/coding-agent/src/core/system-prompt.ts` | **无对应实现** | S9 参考 | 未移植（分段构建与 `diffSystemPromptSections`） |
| `packages/coding-agent/src/core/session-manager.ts` | **无对应实现** | S10 参考 | 未移植（会话树） |
| `packages/coding-agent/src/core/compaction/` | **无对应实现** | S11 参考 | 未移植（压缩） |
| `packages/coding-agent/src/core/cache-warmer.ts` | **无对应实现** | 待 Runtime | 未移植（宿主侧预热循环；Ai 侧判定已在 `Ai/Utils/CacheWarming.cs`，见报告 §九） |

## 二、前缀兜底规则

巡检脚本按以下前缀归类；不在表内的文件归"其他"，需要人工看。

| 前缀 | 归类 |
|---|---|
| `packages/ai/src/api/` | Ai/Api（**只覆盖 §一 列出的 4 个协议适配器 + 若干内联 helper**；上游这里有 53 个 `*.ts`） |
| `packages/ai/src/providers/` | Ai/Providers（**只覆盖 §一 列出的 14 家 + faux**；上游这里有 98 个 `*.ts`，其中 43 个是 `.models.ts` 数据） |
| `packages/ai/src/auth/` | `Ai/Providers/Auth/`（含 `OAuth/`；本仓没有 `Ai/Auth`） |
| `packages/ai/src/utils/` | Ai/Utils |
| `packages/ai/src/`（其余，含 `cache-warming.ts`） | Ai 其他 |
| `packages/agent/src/` | Core/Agent |
| `packages/coding-agent/src/core/` | S9–S12 参考（未移植） |

> **兜底只说明"同类"，不说明"已覆盖"**：前缀命中的文件只要不在 §一，就是**没有对应实现**——按 D 类人工判，不要因为"归类到了 Ai/Providers"就当成跟过了。
> `*.lazy.ts` 是薄壳（懒加载适配器），随同名的非 lazy 文件归类，单独变了不必跟。

## 三、已知不需要跟的部分

| pi 路径 | 原因 |
|---|---|
| `packages/coding-agent/src/core/tools/`（bash/edit/read 等） | 我们是游戏 mod，工具表由宿主提供 |
| `packages/coding-agent/src/tui/`、`packages/tui/` | 没有 TUI |
| `packages/chord/`、`packages/codemode/`、`packages/evals/` | 与我们的范围无关 |
| `packages/durable/src/harness/` | 我们走自己的 `IAgentStorage` 六纪律 |
