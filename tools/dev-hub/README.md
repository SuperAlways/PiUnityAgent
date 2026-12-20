# tools/dev-hub —— D1 ToolDebugBridge 参考 hub、probe CLI 与 smoke 自检

> 协议源头：`docs/superpowers/specs/2026-12-20-实机工具调试参考扩展-design.md` §4.5；游戏内参考传输见 `samples/D1_ToolDebugBridge/`。

## 定位与边界

- **游戏外参考工具**（Python 3 + FastAPI/uvicorn，单文件 `hub.py`）：让外部 coding agent / 脚本在游戏实机里**不经过模型**直接调会话工具（`call`）、看模型将看到的上下文（`context`）、看最近消息的工具往返（`trace`）、列工具目录（`tools`）。
- **不进 DLL**：不属于 PiUnityAgent 运行时，`src/` 不引用、6 个 DLL 不含它；不 import 任何游戏 / 药老代码，只认 §4 协议。参考件里不写任何药老工具名 / 现场段 / 开关路径（那些属于宿主策略）。
- **mod 只出站**：游戏内不监听端口；`ToolDebugClient` 起 `ClientWebSocket` 连 `ws://127.0.0.1:17873/ws`，游戏外只有 hub 在监听。
- **只绑回环**：默认 `127.0.0.1`。`--host` 给 `localhost` / `127.0.0.0/8` / `::1` 之外的值会直接 `SystemExit` 拒绝启动，除非显式加 `--allow-remote`（不推荐：本地调试工具不假装能上公网）。
- 只做本机开发调试：无多用户、无持久缓存、无 trace 轮转、无 TLS / 限流 / 公网加固。

## 文件说明

| 文件 | 作用 |
|---|---|
| `requirements.txt` | Python 依赖：`fastapi`、`uvicorn`、`websockets`（`websockets` 仅 `smoke.py` 的假 mod 用）。 |
| `hub.py` | 参考 hub（单文件 FastAPI + uvicorn）：`/ws`（mod 出站）+ `/api/*`（外部 agent）+ 内存缓存 + `trace.jsonl`。 |
| `probe.py` | 小 CLI（纯 stdlib `urllib`）：`status` / `tools` / `call` / `context` / `trace`，格式化打印 JSON。 |
| `smoke.py` | 自检脚本（非 pytest）：起 hub 子进程 + `websockets` 假 mod + `urllib` 走完整链路，成功打印 `smoke OK`。 |
| `README.md` | 本文件。 |

## 安装

```bash
python -m pip install -r tools/dev-hub/requirements.txt
```

## 启动 hub

```bash
python tools/dev-hub/hub.py --data-dir <dir> [--host 127.0.0.1] [--port 17873] [--allow-remote]
```

- `--data-dir` 必填（不存在会创建），里面放两个文件：
  - `hub-token`：不存在则生成 `secrets.token_hex(16)`（32 位小写十六进制）写入并尝试 `chmod 600`（失败忽略，Windows 上等同尽力而为）；已存在则沿用（为空则报错退出，删掉重启即可重新生成）。
  - `trace.jsonl`：append-only 请求日志（启动时 touch；无轮转，开发期手动清理 / 归档）。
- 启动日志只打印 token **文件路径**，不打印 token 本身。
- 药老接入时 `--data-dir` 指到 `<root>/yaolao-debug`（与 mod 读的 `hub-token` 同处；token 文件由任一侧生成、另一侧读取即可）。
- `--port` 默认 `17873`；`--host` 默认 `127.0.0.1`。

## probe.py

```bash
python tools/dev-hub/probe.py --token-file <dir>/hub-token status
python tools/dev-hub/probe.py --token-file <dir>/hub-token tools
python tools/dev-hub/probe.py --token-file <dir>/hub-token call get_scene '{}'
python tools/dev-hub/probe.py --token-file <dir>/hub-token context 8
python tools/dev-hub/probe.py --token-file <dir>/hub-token trace 30
```

- `--hub` 默认 `http://127.0.0.1:17873`。
- token 解析顺序：`--token`（token **值**本身）→ 环境变量 `HUB_TOKEN` → `--token-file`（默认 `hub-token`，相对当前目录；不存在或为空报错退出 2）。在 data-dir 里直接运行可省略 token 参数。
- 打印 `json.dumps(body, ensure_ascii=False, indent=2)`；退出码：
  - `0`：HTTP 2xx 且顶层不是 `ok: false`；
  - `1`：HTTP 非 2xx、顶层 `ok: false`、或连不上 hub；
  - `2`：用法错误、token 文件缺失/为空、`ARGS_JSON` 不是合法 JSON。
- `call TOOL [ARGS_JSON]`：`ARGS_JSON` 省略时发 `{"tool": TOOL}`（dispatcher 按空对象处理）；只校验 JSON 语法，是否对象由 mod 侧 dispatcher 判（非对象回 `bad_request`，probe 退出 1）。
- `context [LIMIT]` / `trace [LIMIT]`：省略则不传 `limit`，由 dispatcher 用默认值（8 / 30）并做范围截断。
- 回环请求不走系统代理（`ProxyHandler({})`）；客户端超时 60s，保证 hub 侧 `call` 的 30s 超时（504）先回来。

## HTTP API

请求 / 响应皆 JSON UTF-8。所有 `/api/*` 都要 `Authorization: Bearer <hub-token>`（包括 `GET /api/status`）；`GET /health` 免鉴权、不记 trace。

| 方法/路径 | 请求体 | 行为 / 返回 | 等 mod 超时 |
|---|---|---|---|
| `GET /health` | — | `{"ok":true}`（免鉴权，探活用） | — |
| `GET /api/status` | — | 不经过 mod：`{hub:"ok", modConnected, connectedSince, lastHello, dataDir, traceFile, cache:{toolsAt,contextAt}, pendingRequests}`；离线时 `connectedSince`/`lastHello` 为 `null` | — |
| `POST /api/tools` | 空 或 `{}` | 转发 `op=tools`；`ok:true` 时进缓存；离线且有缓存回 200 + `stale:true` | 15s |
| `POST /api/call` | `{"tool":"get_scene","args":{}}` | 透传 `tool`/`args`（hub 不先判空，缺 `tool` / `args` 非对象由 dispatcher 回 `bad_request`）；**永不回缓存** | 30s |
| `POST /api/context` | `{"limit":8}` 可省 | 透传 `limit`；`ok:true` 时进缓存；离线且有缓存回 200 + `stale:true` | 15s |
| `POST /api/trace` | `{"limit":30}` 可省 | 透传 `limit`；**永不回缓存** | 15s |

- 请求体规则：空 / 纯空白 → `{}`；非 UTF-8、非 JSON、顶层非对象 → HTTP 400 `bad_request`。
- 只透传上表列出的字段（`call`：`tool`/`args`；`context`/`trace`：`limit`；`tools`：无），其它键忽略；`type`/`id`/`op` 永远由 hub / 协议决定。
- 响应：剥掉 WS 帧的 `type` 键；`id` 为 hub 分配的 `"r-" + uuid4().hex[:12]`（mod 没回填时 hub 补上）；其余原样透传 dispatcher envelope——dispatcher 的业务错误（如 `tool_not_allowed`）仍是 **HTTP 200 + `ok:false`**，不是 HTTP 错误。

```bash
TOKEN=$(cat <dir>/hub-token)
curl -s http://127.0.0.1:17873/api/status -H "Authorization: Bearer $TOKEN"
curl -s -X POST http://127.0.0.1:17873/api/call -H "Authorization: Bearer $TOKEN" \
     -H "Content-Type: application/json" -d '{"tool":"get_scene","args":{}}'
```

### 错误码

hub 侧生成（不来自 mod），响应形状统一为 `{"ok":false,"error":{"code":"...","message":"..."},"at":"<iso>"}`：

| HTTP | `error.code` | 何时 |
|---|---|---|
| 401 | `unauthorized` | `/api/*` 缺少或无效的 `Authorization: Bearer <hub-token>`（`/ws` 对应为 `close(4401)` / 握手 403） |
| 400 | `bad_request` | `/api/*` 请求体不是空、也不是合法 UTF-8 JSON 对象 |
| 503 | `mod_offline` | mod 未连接且无可用缓存（`call`/`trace` 永远如此；`tools`/`context` 尚未缓存时如此） |
| 504 | `request_timeout` | 等 mod 回执超时（`call` 30s，其余 15s） |
| 500 | `hub_error` | hub 内部意外错误（兜底） |

dispatcher 侧错误码（`bad_request` / `tool_not_allowed` / `unknown_tool` / `tool_failed` / `bridge_failed`）由 mod 回在 envelope 里、HTTP 200 原样透传，详见 spec §4.2。

## 鉴权、token 与威胁模型

- **token 生成**：`hub.py` 启动时若 `<data-dir>/hub-token` 不存在，生成 `secrets.token_hex(16)`（32 位十六进制）写入并尝试 `chmod 600`；已存在则读入沿用。日志只打印文件路径。
- **鉴权**：请求头 `Authorization: Bearer <hub-token>`，`secrets.compare_digest` 常量时间比较（按字节）。HTTP 失败 401 `unauthorized`；`/ws` 失败在 `accept` 前 `close(4401)`（不占槽；uvicorn 以 HTTP 403 结束握手）。`/health` 免鉴权。
- **威胁模型**：token 只防**误连**——别的本地脚本连错端口、浏览器 / 跨站页面随手打到回环端口、日志里误粘地址等。**不防同用户恶意进程**：同一用户能读 data-dir 下的 `hub-token`、能连回环端口、能读 `trace.jsonl`。不要把它当作面向不可信本机用户的安全边界；更不要 `--allow-remote` 暴露到不可信网络（没有 TLS、没有限流、没有多租户）。

## 缓存与 stale 语义

- **只缓存 `tools` / `context`**，且仅当 mod 响应顶层 `ok is True` 时写入（存深拷贝 + 写入时刻）；`call` / `trace` 永不缓存。
- mod **在线**时永远现读，不返回 stale。
- mod **离线**（或请求在途时 mod 断线 / 被新连接替换）时：
  - `tools` / `context` 且有缓存 → HTTP 200，返回缓存的原 envelope（`id` 仍是当时那次响应的 id），外加 `"stale":true` 与 `"cachedAt":"<缓存写入时刻 iso>"`；
  - 无缓存，或 `call` / `trace` → HTTP 503 `mod_offline`。
- 缓存只在进程内存里，hub 重启清空；`/api/status.cache.toolsAt/contextAt` 反映是否已有缓存（`null` 表示没有）。`stale` 响应每次都是新的深拷贝，不会污染缓存本身。

## 超时

- hub 等 mod 回执：`call` 30s，其余（`tools` / `context` / `trace`）15s；超时 HTTP 504 `request_timeout`。hub 不取消 mod 侧可能仍在跑的工作，只是不再等；迟到的 `res` 因 pending 已清而被忽略。
- hub 收到 `SIGINT/SIGTERM`（或 Windows terminate）即退出；缓存丢失、trace 保留。

## WebSocket `/ws`（mod 侧协议）

连接：`ws://<host>:<port>/ws`，握手头 `Authorization: Bearer <hub-token>`。鉴权失败 → 不 `accept`，以 `close(4401)` 拒绝（uvicorn 表现为 HTTP 403）。帧为文本帧，UTF-8 JSON，一条消息一帧。

1. **mod → hub 首帧 hello**（accept 后 10s 内，否则 `close(4400)`）：

   ```json
   {"type":"hello","role":"mod","client":"piunityagent-tool-probe","version":1}
   ```

   必须 `type=="hello"` 且 `role=="mod"`，否则 `close(4400)`；`client` / `version` 记入 `/api/status.lastHello`，`connectedSince` 同时记为当前时刻 iso。

2. **hub → mod 请求**：

   ```json
   {"type":"req","id":"r-ab12cd34ef56","op":"call","tool":"get_scene","args":{}}
   ```

   `op` ∈ `tools` / `call` / `context` / `trace`；`call` 带 `tool` / `args`，`context` / `trace` 可带 `limit`。`type` / `id` / `op` 由 hub 最后写入，其它字段无法覆盖它们。

3. **mod → hub 响应**：dispatcher envelope + `"type":"res"`：

   ```json
   {"type":"res","id":"r-ab12cd34ef56","op":"call","ok":true,"at":"...","elapsedMs":12,"session":{"phase":"Idle"},"result":{"isError":false,"text":"..."}}
   ```

   hub 按 `id` 唤醒等待中的 HTTP 请求，剥掉 `type` 后作为 HTTP 响应体（`id` 原样保留）。

单槽与断线：

- 同时只保留**一个** mod 连接。新的 hello 到达时：先摘旧槽，把旧在途请求立刻结束（不等超时，走离线规则：`tools`/`context` 可回 stale，其余 `mod_offline`），再 `close(4409)` 旧连接，最后登记新连接。
- 当前连接断开（收包循环 finally）：清槽、`connectedSince` / `lastHello` 清空，**全部在途请求立刻按离线规则收尾**，不干等到超时。
- 非法帧一律忽略、不中断连接：非 JSON、非对象、二进制帧、`type != "res"`、`id` 非字符串、无匹配 `id`（超时后迟到 / 重复 id）。
- hub 不向 mod 发除 `req` 之外的帧（没有 hello 应答帧、没有 ping 业务帧）。

## trace.jsonl

- 位置：`<data-dir>/trace.jsonl`，append-only，一行一个 JSON 对象（UTF-8）；**无轮转**，开发期手动清理 / 归档；重启后继续追加。
- 每个 `/api/*` 请求完成时追加一行（含 `status`、stale、503 / 504、400 / 401 等 hub 错误）；`/health` 不记。
- 字段（顺序即写入顺序）：

| 字段 | 说明 |
|---|---|
| `at` | 完成时刻 UTC ISO-8601（毫秒 + `Z`） |
| `id` | hub 分配的 `r-...` 请求 id；`status` / 尚未发出请求的离线 503 / 401 / 400 为 `null`；stale 行是缓存那次响应的 `id`；在途断线 / 超时行是那次在途请求的 `id` |
| `op` | `status` / `tools` / `call` / `context` / `trace`（hub 错误按所请求的路由记） |
| `ok` | 响应顶层 `ok`（`status` 没有 `ok` 字段，按 HTTP 2xx 记 `true`） |
| `elapsedMs` | 从请求进入到完成（整数毫秒） |
| `tool` | 仅 `call` 且请求带了非空字符串 `tool` 时出现 |
| `isError` | 仅 `call` 且响应 `result.isError` 为布尔时出现 |
| `code` | 响应带 `error.code` 时出现（hub 错误或 dispatcher 错误） |
| `stale` | 仅 stale 缓存响应记 `true` |
| `source` | `mod`（mod 现读响应）/ `cache`（stale 缓存）/ `hub`（hub 自己生成：`status`、401、400、503、504、500） |

- **不记** `args` 与结果全文（敏感与体量）：要结果看响应本身；`type` 不会出现。

## smoke.py

```bash
python tools/dev-hub/smoke.py
```

- 步骤：建临时 data-dir、找空闲端口、起 `hub.py` 子进程并轮询 `GET /health`（≤10s）；读 `hub-token`；无 token 的 `POST /api/tools` → 401 `unauthorized`；无 mod 时 `POST /api/call {"tool":"x"}` → 503 `mod_offline`；错 token 连 `/ws` 被拒且 `/api/status.modConnected == false`（不占槽）；正确 token 连 `/ws` + 发 hello → `modConnected == true`，后台假 mod 收 `req` 回 `res`；在线 `POST /api/tools` → 200、无 `type` 键、`result.echoOp == "tools"`、`cache.toolsAt` 非空；关掉假 mod → `modConnected == false` → `POST /api/tools` 200 + `stale:true` + `cachedAt`、`POST /api/call` 503 `mod_offline`；`trace.jsonl` 存在且 ≥4 行、字段齐全、tools 成功行 `source=="mod"`、stale 行 `source=="cache"`；`finally` terminate hub 并 wait。
- 成功打印 `smoke OK` 退出 0；断言失败抛 `AssertionError` 退出非 0（此时保留临时目录并打印路径，内有 `hub.log` 供排查）；成功则清理临时目录。
- 假 mod 的 headers 关键字兼容新旧 `websockets`：优先 `additional_headers=`（新版同时传 `proxy=None`，回环不走系统代理），`TypeError` 时依次回退。
- 未覆盖 `request_timeout` 实测（15s/30s 太慢；手工验法：让假 mod 收到 `req` 不回，`POST /api/trace` 约 15s 后应见 504 `request_timeout`）。

## 备注

- 参考传输（游戏内）：`samples/D1_ToolDebugBridge/ToolDebugClient.cs`（出站 `ClientWebSocket` + hello + 有界队列 + 宿主线程 `PumpAsync`）。
- 已在 Python 3.13 + fastapi 0.168 + uvicorn 0.58 + websockets 17.4 下跑通 `smoke.py` 与 `probe.py` 手测。
