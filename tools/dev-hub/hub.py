#!/usr/bin/env python3
"""PiUnityAgent D1 ToolDebugBridge 参考 hub（游戏外，单文件 FastAPI + uvicorn）。

协议 spec：docs/superpowers/specs/2026-12-20-实机工具调试参考扩展-design.md §4.5。

形状：
- mod（游戏内）用**出站** WebSocket 连本进程 ``/ws``（Authorization: Bearer <hub-token>）：
  首帧 ``{"type":"hello","role":"mod","client":...,"version":...}``，之后收 ``type=="req"``、回 ``type=="res"``；
- 游戏外 coding agent / probe.py 走 HTTP ``/api/*``（同样 Bearer 鉴权），由 hub 转发给 mod；
- ``tools`` / ``context`` 的成功响应进内存缓存；mod 离线（或恰好在途断线）时回缓存 +
  ``stale:true`` / ``cachedAt``；``call`` / ``trace`` 永不回缓存（只回 503 ``mod_offline``）；
- 每个 ``/api/*`` 请求完成时追加一行到 ``<data-dir>/trace.jsonl``（不记 args 与结果全文）。

边界：默认只绑回环地址（非回环需显式 ``--allow-remote``）；token 只防本机误连，不防同用户恶意进程；
不是框架运行时，不进 6 个 DLL，不 import 任何游戏 / 药老代码，只认上面的协议。
"""

from __future__ import annotations

import argparse
import asyncio
import copy
import ipaddress
import json
import secrets
import sys
import time
import uuid
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

from fastapi import FastAPI, Request, WebSocket, WebSocketDisconnect
from fastapi.responses import JSONResponse

DEFAULT_HOST = "127.0.0.1"
DEFAULT_PORT = 17873
TOKEN_FILE_NAME = "hub-token"
TRACE_FILE_NAME = "trace.jsonl"
CALL_TIMEOUT_S = 30.0
DEFAULT_TIMEOUT_S = 15.0
HELLO_TIMEOUT_S = 10.0
CACHEABLE_OPS = ("tools", "context")
CLOSE_UNAUTHORIZED = 4401
CLOSE_BAD_HELLO = 4400
CLOSE_REPLACED = 4409

API_ROUTES: tuple[tuple[str, list[str], str], ...] = (
    ("/api/status", ["GET"], "status"),
    ("/api/tools", ["POST"], "tools"),
    ("/api/call", ["POST"], "call"),
    ("/api/context", ["POST"], "context"),
    ("/api/trace", ["POST"], "trace"),
)


# ── 小工具 ────────────────────────────────────────────────────────────────


def _relax_console_errors() -> None:
    """Windows 非 UTF-8 管道下打印中文路径时不因编码崩溃（不可编码字符降级为 ?）。"""
    for stream in (sys.stdout, sys.stderr):
        try:
            stream.reconfigure(errors="replace")
        except (AttributeError, ValueError, OSError):
            pass


def now_iso() -> str:
    """UTC ISO-8601（毫秒 + Z），与 mod / dispatcher 的 at 字段同风格。"""
    return datetime.now(timezone.utc).isoformat(timespec="milliseconds").replace("+00:00", "Z")


def error_body(code: str, message: str) -> dict[str, Any]:
    """hub 侧错误 envelope（与 dispatcher 失败响应同形：ok / error{code,message} / at）。"""
    return {"ok": False, "error": {"code": code, "message": message}, "at": now_iso()}


def bearer_matches(header: str | None, token: str) -> bool:
    """`Authorization == "Bearer " + token` 的常量时间比较（按字节，容忍任意头内容）。"""
    if not header:
        return False
    return secrets.compare_digest(header.encode("utf-8", "replace"), ("Bearer " + token).encode("utf-8"))


def is_loopback_host(host: str) -> bool:
    """127.0.0.0/8、::1 与字面量 localhost 视为回环；其余主机名/地址一律不算。"""
    candidate = host.strip()
    if candidate.lower() == "localhost":
        return True
    try:
        return ipaddress.ip_address(candidate).is_loopback
    except ValueError:
        return False


class ModOffline(Exception):
    """在途请求等待期间 mod 连接断开（或被新连接替换）。"""


class BadBodyError(ValueError):
    """请求体不是空、也不是合法 UTF-8 JSON 对象。"""


# ── 进程内状态 ────────────────────────────────────────────────────────────


class HubState:
    """单 mod 槽 + 在途请求表 + tools/context 内存缓存 + token/trace 路径。"""

    def __init__(self, data_dir: Path, token: str) -> None:
        self.data_dir = data_dir
        self.token = token
        self.trace_path = data_dir / TRACE_FILE_NAME
        self.mod_ws: WebSocket | None = None
        self.last_hello: dict[str, Any] | None = None
        self.connected_since: str | None = None
        self.pending: dict[str, asyncio.Future[dict[str, Any]]] = {}
        self.send_lock = asyncio.Lock()
        self.cache_tools: tuple[dict[str, Any], str] | None = None
        self.cache_context: tuple[dict[str, Any], str] | None = None

    @property
    def mod_connected(self) -> bool:
        return self.mod_ws is not None

    def clear_mod_if(self, ws: WebSocket) -> bool:
        """槽里仍是 ws 才清槽（连同 connectedSince/lastHello）；返回是否真清了。"""
        if self.mod_ws is not ws:
            return False
        self.mod_ws = None
        self.last_hello = None
        self.connected_since = None
        return True

    def fail_pending(self) -> None:
        """把全部在途请求立刻以 ModOffline 失败——不干等到超时。"""
        pending, self.pending = self.pending, {}
        for fut in pending.values():
            if not fut.done():
                fut.set_exception(ModOffline())

    def cache_entry(self, op: str) -> tuple[dict[str, Any], str] | None:
        if op == "tools":
            return self.cache_tools
        if op == "context":
            return self.cache_context
        return None

    def store_cache(self, op: str, body: dict[str, Any]) -> None:
        """只在 op 为 tools/context 且响应 ok is True 时调用；存深拷贝，防后续修改串写。"""
        entry = (copy.deepcopy(body), now_iso())
        if op == "tools":
            self.cache_tools = entry
        elif op == "context":
            self.cache_context = entry

    def snapshot(self) -> dict[str, Any]:
        """GET /api/status 的响应体（不经过 mod）。"""
        connected = self.mod_connected
        return {
            "hub": "ok",
            "modConnected": connected,
            "connectedSince": self.connected_since if connected else None,
            "lastHello": copy.deepcopy(self.last_hello) if connected else None,
            "dataDir": str(self.data_dir),
            "traceFile": str(self.trace_path),
            "cache": {
                "toolsAt": self.cache_tools[1] if self.cache_tools else None,
                "contextAt": self.cache_context[1] if self.cache_context else None,
            },
            "pendingRequests": len(self.pending),
        }


# ── 转发 / 离线 / 缓存 ────────────────────────────────────────────────────


def offline_result(
    state: HubState, op: str, request_id: str | None = None
) -> tuple[int, dict[str, Any], str, str | None]:
    """mod 离线时的统一出口：tools/context 有缓存 → 200 stale；否则 503 mod_offline。

    返回 (http_status, body, source, trace_id)。
    """
    if op in CACHEABLE_OPS:
        entry = state.cache_entry(op)
        if entry is not None:
            cached, cached_at = entry
            body = copy.deepcopy(cached)
            body["stale"] = True
            body["cachedAt"] = cached_at
            cached_id = cached.get("id")
            return 200, body, "cache", cached_id if isinstance(cached_id, str) else None
        message = f"mod 未连接，且尚无 {op} 缓存（仅 tools/context 可离线回 stale 缓存）。"
    else:
        message = f"mod 未连接；op「{op}」永不回缓存（仅 tools/context 可离线回 stale 缓存）。"
    return 503, error_body("mod_offline", message), "hub", request_id


async def forward(
    state: HubState, op: str, fields: dict[str, Any]
) -> tuple[int, dict[str, Any], str, str | None]:
    """向 mod 转发一次 op，或按离线规则回 stale 缓存 / mod_offline。

    返回 (http_status, body, source, request_id)：source 为 "mod"（200，mod 的 envelope，
    已剥 type、补 id）、"cache"（200 stale）、或 "hub"（503 mod_offline / 504 request_timeout）。
    """
    if state.mod_ws is None:
        return offline_result(state, op)

    ws = state.mod_ws
    request_id = "r-" + uuid.uuid4().hex[:12]
    # type/id/op 最后写入：即使 fields 混入同名键也不会覆盖 hub 的协议字段。
    frame = {**fields, "type": "req", "id": request_id, "op": op}
    fut: asyncio.Future[dict[str, Any]] = asyncio.get_running_loop().create_future()
    state.pending[request_id] = fut

    try:
        async with state.send_lock:
            await ws.send_text(json.dumps(frame, ensure_ascii=False))
    except asyncio.CancelledError:
        # 发送途中被取消：清掉 pending 条目再上抛，避免泄漏。
        state.pending.pop(request_id, None)
        fut.cancel()
        raise
    except Exception:
        # 发送即失败：按断线处理（摘槽 + 全部在途 ModOffline），再走离线规则。
        state.pending.pop(request_id, None)
        fut.cancel()
        if state.clear_mod_if(ws):
            state.fail_pending()
        await _safe_ws_close(ws, 1011)
        return offline_result(state, op)

    timeout = CALL_TIMEOUT_S if op == "call" else DEFAULT_TIMEOUT_S
    try:
        resp = await asyncio.wait_for(fut, timeout=timeout)
    except asyncio.TimeoutError:
        state.pending.pop(request_id, None)
        return (
            504,
            error_body("request_timeout", f"等待 mod 响应超时（op={op}，{timeout:g}s）。"),
            "hub",
            request_id,
        )
    except ModOffline:
        # 恰好在途时 mod 断线 / 被替换：按离线规则处理（tools/context 可 stale，其余 503）。
        return offline_result(state, op, request_id)
    except asyncio.CancelledError:
        state.pending.pop(request_id, None)
        raise

    body = resp
    body.pop("type", None)  # HTTP 响应不暴露 WS 帧的 type
    if not body.get("id"):
        body["id"] = request_id
    if op in CACHEABLE_OPS and body.get("ok") is True:
        state.store_cache(op, body)
    return 200, body, "mod", request_id


# ── trace.jsonl ───────────────────────────────────────────────────────────


def record_trace(
    state: HubState,
    *,
    started: float,
    op: str,
    body: dict[str, Any],
    source: str,
    request_id: str | None = None,
    tool: str | None = None,
    status_code: int = 200,
) -> None:
    """每个 /api/* 请求完成时追加一行 trace.jsonl（不记 args 与结果全文）。"""
    ok_value = body.get("ok")
    ok = ok_value if isinstance(ok_value, bool) else 200 <= status_code < 300
    entry: dict[str, Any] = {
        "at": now_iso(),
        "id": request_id,
        "op": op,
        "ok": ok,
        "elapsedMs": int(round((time.perf_counter() - started) * 1000)),
    }
    if tool:
        entry["tool"] = tool
    result = body.get("result")
    if op == "call" and isinstance(result, dict) and isinstance(result.get("isError"), bool):
        entry["isError"] = result["isError"]
    err = body.get("error")
    if isinstance(err, dict) and isinstance(err.get("code"), str):
        entry["code"] = err["code"]
    if body.get("stale") is True:
        entry["stale"] = True
    entry["source"] = source
    try:
        with open(state.trace_path, "a", encoding="utf-8") as fh:
            fh.write(json.dumps(entry, ensure_ascii=False) + "\n")
    except OSError as exc:  # trace 写失败不拖垮请求本身
        print(f"[dev-hub] 写 trace 失败 {state.trace_path}: {exc}", file=sys.stderr)


# ── HTTP API 公共流程 ─────────────────────────────────────────────────────


async def parse_json_object(request: Request) -> dict[str, Any]:
    """空 body → {}；非 UTF-8 / 非 JSON / 非对象 → BadBodyError（HTTP 400 bad_request）。"""
    raw = await request.body()
    if not raw.strip():
        return {}
    try:
        text = raw.decode("utf-8")
    except UnicodeDecodeError as exc:
        raise BadBodyError("请求体不是合法的 UTF-8 文本。") from exc
    try:
        data = json.loads(text)
    except json.JSONDecodeError as exc:
        raise BadBodyError(f"请求体不是合法 JSON：{exc.msg}（位置 {exc.pos}）。") from exc
    if not isinstance(data, dict):
        raise BadBodyError("请求体必须是 JSON 对象。")
    return data


async def execute_api(
    state: HubState, request: Request, op: str
) -> tuple[int, dict[str, Any], str, str | None, str | None]:
    """鉴权 → 解析 body → 执行 op。返回 (status, body, source, request_id, tool)。"""
    if not bearer_matches(request.headers.get("authorization"), state.token):
        return 401, error_body("unauthorized", "缺少或无效的 Authorization: Bearer <hub-token>。"), "hub", None, None
    if op == "status":
        return 200, state.snapshot(), "hub", None, None

    try:
        payload = await parse_json_object(request)
    except BadBodyError as exc:
        return 400, error_body("bad_request", str(exc)), "hub", None, None

    tool: str | None = None
    fields: dict[str, Any]
    if op == "call":
        raw_tool = payload.get("tool")
        if isinstance(raw_tool, str) and raw_tool:
            tool = raw_tool
        # 透传 tool/args 原样；缺 tool 或 args 非对象由 mod 侧 dispatcher 回 bad_request（hub 不先判空）。
        fields = {key: payload[key] for key in ("tool", "args") if key in payload}
    elif op in ("context", "trace"):
        fields = {"limit": payload["limit"]} if "limit" in payload else {}
    else:  # tools：无请求字段；多余键忽略
        fields = {}

    try:
        status_code, body, source, request_id = await forward(state, op, fields)
    except Exception as exc:  # noqa: BLE001 — 兜底成 500 hub_error，不把栈直接冒给 uvicorn
        return 500, error_body("hub_error", f"hub 内部错误：{type(exc).__name__}: {exc}"), "hub", None, tool
    return status_code, body, source, request_id, tool


# ── WebSocket (/ws) ───────────────────────────────────────────────────────


async def _safe_ws_close(websocket: WebSocket, code: int) -> None:
    try:
        await websocket.close(code=code)
    except Exception:
        pass


def _decode_ws_json(message: dict[str, Any]) -> dict[str, Any] | None:
    """WS 消息 → JSON 对象；二进制帧 / 非 UTF-8 / 非 JSON / 非对象一律 None（忽略）。"""
    if message.get("type") != "websocket.receive":
        return None
    text = message.get("text")
    if not isinstance(text, str):
        return None
    try:
        data = json.loads(text)
    except (ValueError, TypeError):
        return None
    return data if isinstance(data, dict) else None


# ── FastAPI 应用 ──────────────────────────────────────────────────────────


def create_app(state: HubState) -> FastAPI:
    app = FastAPI(title="PiUnityAgent dev-hub", docs_url=None, redoc_url=None, openapi_url=None)
    app.state.hub = state

    def make_api_endpoint(op: str):
        async def endpoint(request: Request) -> JSONResponse:
            started = time.perf_counter()
            status_code, body, source, request_id, tool = await execute_api(state, request, op)
            record_trace(
                state,
                started=started,
                op=op,
                body=body,
                source=source,
                request_id=request_id,
                tool=tool,
                status_code=status_code,
            )
            return JSONResponse(body, status_code=status_code)

        endpoint.__name__ = f"api_{op}"
        return endpoint

    for path, methods, op in API_ROUTES:
        app.add_api_route(path, make_api_endpoint(op), methods=methods, name=f"api_{op}")

    @app.get("/health")
    async def health() -> dict[str, bool]:
        # 免鉴权、不记 trace：只用于探活。
        return {"ok": True}

    @app.websocket("/ws")
    async def mod_socket(websocket: WebSocket) -> None:
        # 鉴权失败：不 accept，直接 close(4401)；uvicorn 以 HTTP 403 拒绝握手。
        if not bearer_matches(websocket.headers.get("authorization"), state.token):
            await _safe_ws_close(websocket, CLOSE_UNAUTHORIZED)
            return

        await websocket.accept()

        # 第一帧必须是 hello（role == "mod"），超时或不合规 → close(4400)。
        try:
            first_message = await asyncio.wait_for(websocket.receive(), timeout=HELLO_TIMEOUT_S)
        except asyncio.TimeoutError:
            await _safe_ws_close(websocket, CLOSE_BAD_HELLO)
            return
        except Exception:
            return
        hello = _decode_ws_json(first_message)
        if hello is None or hello.get("type") != "hello" or hello.get("role") != "mod":
            await _safe_ws_close(websocket, CLOSE_BAD_HELLO)
            return

        # 单槽：已有旧 mod → 先摘槽并把旧 pending 立刻 ModOffline，再关旧连接，最后登记新连接。
        old_ws = state.mod_ws
        if old_ws is not None and old_ws is not websocket:
            state.clear_mod_if(old_ws)
            state.fail_pending()
            await _safe_ws_close(old_ws, CLOSE_REPLACED)
        state.mod_ws = websocket
        state.last_hello = {"client": hello.get("client"), "version": hello.get("version")}
        state.connected_since = now_iso()

        try:
            while True:
                message = await websocket.receive()
                if message.get("type") == "websocket.disconnect":
                    break
                frame = _decode_ws_json(message)
                if frame is None or frame.get("type") != "res":
                    continue  # 非法帧 / 非 res：忽略
                request_id = frame.get("id")
                if not isinstance(request_id, str):
                    continue
                fut = state.pending.pop(request_id, None)
                if fut is None:
                    continue  # 无匹配（超时后迟到 / 重复 id）：忽略
                if not fut.done():
                    fut.set_result(frame)
        except WebSocketDisconnect:
            pass
        except Exception:
            pass  # 异常断开同样按离线收尾
        finally:
            if state.clear_mod_if(websocket):
                state.fail_pending()

    return app


# ── CLI / 启动 ────────────────────────────────────────────────────────────


def parse_args(argv: list[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        prog="hub.py",
        description=(
            "PiUnityAgent D1 ToolDebugBridge 参考 hub（游戏外）：mod 出站 WebSocket 连 /ws，"
            "本机 HTTP /api/* 经 Bearer hub-token 转发；默认只绑 127.0.0.1。"
        ),
    )
    parser.add_argument("--data-dir", required=True, help="数据目录（存放 hub-token 与 trace.jsonl；不存在则创建）")
    parser.add_argument(
        "--host", default=DEFAULT_HOST, help=f"监听地址（默认 {DEFAULT_HOST}；非回环地址需显式 --allow-remote）"
    )
    parser.add_argument("--port", type=int, default=DEFAULT_PORT, help=f"监听端口（默认 {DEFAULT_PORT}）")
    parser.add_argument(
        "--allow-remote", action="store_true", help="显式允许绑定非回环地址（默认拒绝；本工具只防误连）"
    )
    args = parser.parse_args(argv)
    if not is_loopback_host(args.host) and not args.allow_remote:
        raise SystemExit(
            f"拒绝绑定非回环地址 {args.host!r}：参考 hub 只用于本机调试；确需非回环请显式加 --allow-remote。"
        )
    if not 0 <= args.port <= 65535:
        raise SystemExit(f"端口越界：{args.port}（应在 0..65535）")
    return args


def load_or_create_token(data_dir: Path) -> tuple[str, Path, bool]:
    """读 `<data-dir>/hub-token`；不存在则生成 secrets.token_hex(16) 写入并尝试 chmod 600。

    返回 (token, token 路径, 是否新生成)。不存在 / 为空时的报错消息不带 token 值本身。
    """
    token_path = data_dir / TOKEN_FILE_NAME
    if token_path.exists():
        token = token_path.read_text(encoding="utf-8").strip()
        if not token:
            raise SystemExit(f"token 文件为空：{token_path}（删除该文件后重启可重新生成）")
        return token, token_path, False
    token = secrets.token_hex(16)
    token_path.write_text(token, encoding="utf-8")
    try:
        token_path.chmod(0o600)
    except OSError:
        pass  # Windows / 受限文件系统忽略
    return token, token_path, True


def main(argv: list[str] | None = None) -> int:
    _relax_console_errors()
    args = parse_args(argv)
    data_dir = Path(args.data_dir).expanduser().resolve()
    data_dir.mkdir(parents=True, exist_ok=True)
    token, token_path, created = load_or_create_token(data_dir)
    state = HubState(data_dir, token)
    try:
        state.trace_path.touch(exist_ok=True)
    except OSError:
        pass  # 首次写 trace 时再报
    app = create_app(state)

    print(f"[dev-hub] token 文件: {token_path}（{'新生成' if created else '沿用已有'}；日志不打印 token 本身）")
    print(f"[dev-hub] trace 文件: {state.trace_path}")
    print(f"[dev-hub] HTTP http://{args.host}:{args.port}，mod 连接 ws://{args.host}:{args.port}/ws")
    sys.stdout.flush()

    import uvicorn  # 延迟导入：--help / 参数校验不需要 uvicorn

    uvicorn.run(app, host=args.host, port=args.port)
    return 0


if __name__ == "__main__":
    sys.exit(main())
