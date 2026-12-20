#!/usr/bin/env python3
"""PiUnityAgent D1 ToolDebugBridge dev-hub 自检脚本（非 pytest）。

起一个真实的 hub 子进程（临时 data-dir + 空闲端口），再用 urllib + websockets 假 mod 走完整链路：

1. /health 探活（免鉴权）；2. 无 token → 401 unauthorized；3. 无 mod 时 call → 503 mod_offline；
4. 坏 token 连 /ws 被拒且不占槽（/api/status.modConnected == false）；
5. 好 token 连 /ws 发 hello → modConnected 变 true，假 mod 收 req 回 res；
6. 在线 /api/tools → 200、无 type 键、result.echoOp == "tools"、cache.toolsAt 非空；
7. 关掉假 mod → modConnected 变 false；/api/tools 回 200 stale:true + cachedAt；/api/call 回 503 mod_offline；
8. trace.jsonl 存在且 ≥4 行，字段齐全，tools 成功行 source=="mod"、stale 行 source=="cache"。

成功打印 ``smoke OK`` 并退出 0；任何断言失败抛 AssertionError → 退出非 0（失败时保留临时目录与 hub 日志供排查）。

跑法：``python tools/dev-hub/smoke.py``（先 ``python -m pip install -r tools/dev-hub/requirements.txt``）。
"""

from __future__ import annotations

import asyncio
import json
import shutil
import socket
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Callable

import websockets
from websockets.exceptions import ConnectionClosed

HERE = Path(__file__).resolve().parent
HUB_PY = HERE / "hub.py"
HEALTH_TIMEOUT_S = 10.0
HTTP_TIMEOUT_S = 20.0
STATUS_POLL_INTERVAL_S = 0.05
STATUS_WAIT_TIMEOUT_S = 5.0


# ── 小工具 ────────────────────────────────────────────────────────────────


def _relax_console_errors() -> None:
    for stream in (sys.stdout, sys.stderr):
        try:
            stream.reconfigure(errors="replace")
        except (AttributeError, ValueError, OSError):
            pass


def check(condition: bool, message: str) -> None:
    if not condition:
        raise AssertionError(message)


def iso_now() -> str:
    return datetime.now(timezone.utc).isoformat(timespec="milliseconds").replace("+00:00", "Z")


def error_code(body: Any) -> Any:
    if isinstance(body, dict) and isinstance(body.get("error"), dict):
        return body["error"].get("code")
    return None


# ── HTTP（阻塞，放到线程里跑，别堵住同事件循环的假 mod 收包任务） ───────────

_OPENER = urllib.request.build_opener(urllib.request.ProxyHandler({}))  # 回环不走系统代理


def http_json(
    method: str,
    url: str,
    token: str | None = None,
    payload: Any = None,
    raw_body: bytes | None = None,
) -> tuple[int, Any]:
    headers = {"Accept": "application/json"}
    if token is not None:
        headers["Authorization"] = "Bearer " + token
    data = raw_body
    if payload is not None:
        data = json.dumps(payload, ensure_ascii=False).encode("utf-8")
    if data is not None:
        headers["Content-Type"] = "application/json; charset=utf-8"
    request = urllib.request.Request(url, data=data, headers=headers, method=method)
    try:
        with _OPENER.open(request, timeout=HTTP_TIMEOUT_S) as response:
            status, body = response.status, response.read()
    except urllib.error.HTTPError as exc:
        status, body = exc.code, exc.read()
    try:
        parsed = json.loads(body.decode("utf-8")) if body.strip() else None
    except (UnicodeDecodeError, json.JSONDecodeError):
        parsed = None
    return status, parsed


async def ahttp_json(
    method: str,
    url: str,
    token: str | None = None,
    payload: Any = None,
    raw_body: bytes | None = None,
) -> tuple[int, Any]:
    return await asyncio.to_thread(http_json, method, url, token, payload, raw_body)


# ── WebSocket 连接（兼容 websockets 新旧版本的 headers 关键字） ─────────────


def ws_connect(uri: str, token: str) -> Any:
    """构造 WS 连接对象（未 await）：新版用 additional_headers=，旧版用 extra_headers=。

    websockets ≥14 的新 asyncio 实现：``additional_headers=`` 且 ``proxy=None`` 关闭系统代理；
    旧版不认 ``proxy``，逐级尝试直到某组参数不再抛 TypeError。
    """
    headers = {"Authorization": "Bearer " + token}
    base = {"open_timeout": 5, "close_timeout": 2}
    attempts = (
        {"additional_headers": headers, "proxy": None, **base},
        {"additional_headers": headers, **base},
        {"extra_headers": headers, **base},
    )
    last_error: TypeError | None = None
    for kwargs in attempts:
        try:
            return websockets.connect(uri, **kwargs)
        except TypeError as exc:
            last_error = exc
    raise last_error  # type: ignore[misc]


async def try_ws_with_token(ws_url: str, token: str) -> str:
    """用给定 token 试连 /ws：'rejected'（握手被拒，如 HTTP 403）、'closed'（连上立刻被关）、'open'（没被拒）。"""
    try:
        ws = await ws_connect(ws_url, token)
    except Exception:
        return "rejected"
    try:
        try:
            await asyncio.wait_for(ws.recv(), timeout=2.0)
            return "open"
        except asyncio.TimeoutError:
            return "open"  # 既没被拒也没被关、还能挂着收包 → 视为未拒绝
        except Exception:
            return "closed"
    finally:
        try:
            await ws.close()
        except Exception:
            pass


# ── 假 mod ────────────────────────────────────────────────────────────────


async def fake_mod_loop(ws: Any) -> None:
    """假 mod：收 req 帧，回一条最小合规 res（带 type:"res"；hub 的 HTTP 响应须剥掉它）。"""
    try:
        async for raw in ws:
            if isinstance(raw, bytes):
                continue
            try:
                frame = json.loads(raw)
            except (ValueError, TypeError):
                continue
            if not isinstance(frame, dict) or frame.get("type") != "req":
                continue
            op = frame.get("op")
            response = {
                "type": "res",
                "id": frame.get("id"),
                "op": op,
                "ok": True,
                "at": iso_now(),
                "elapsedMs": 0,
                "session": {"phase": "Idle"},
                "result": {"echoOp": op, "tool": frame.get("tool")},
            }
            await ws.send(json.dumps(response, ensure_ascii=False))
    except ConnectionClosed:
        pass


async def wait_status(
    hub_url: str,
    token: str,
    predicate: Callable[[dict[str, Any]], bool],
    description: str,
    timeout_s: float = STATUS_WAIT_TIMEOUT_S,
) -> dict[str, Any]:
    deadline = time.monotonic() + timeout_s
    last: Any = None
    while time.monotonic() < deadline:
        status, body = await ahttp_json("GET", hub_url + "/api/status", token)
        last = (status, body)
        if status == 200 and isinstance(body, dict) and predicate(body):
            return body
        await asyncio.sleep(STATUS_POLL_INTERVAL_S)
    raise AssertionError(f"等待 /api/status {description} 超时（{timeout_s:g}s），最后一次：{last!r}")


# ── 断言流程（对应 brief Step 3 的 2–7） ──────────────────────────────────


async def run_checks(hub_url: str, ws_url: str, token: str) -> None:
    # 2) 无 token → 401 unauthorized（/api/* 全部鉴权，含 /api/status）
    status, body = await ahttp_json("POST", hub_url + "/api/tools", None, {})
    check(status == 401, f"无 token 的 POST /api/tools 应为 401，实际 {status}: {body!r}")
    check(isinstance(body, dict) and body.get("ok") is False, f"401 响应应为 ok:false: {body!r}")
    check(error_code(body) == "unauthorized", f"401 的 error.code 应为 unauthorized: {body!r}")
    check(isinstance(body.get("at"), str) and body["at"], f"401 响应应带 at: {body!r}")

    status, body = await ahttp_json("GET", hub_url + "/api/status", None)
    check(status == 401 and error_code(body) == "unauthorized", f"无 token 的 GET /api/status 也应为 401: {status} {body!r}")

    # 额外：非 JSON body → 400 bad_request
    status, body = await ahttp_json("POST", hub_url + "/api/tools", token, None, b"{not-json")
    check(status == 400 and error_code(body) == "bad_request", f"非 JSON body 应为 400 bad_request: {status} {body!r}")

    # 3) 无 mod 时 call → 503 mod_offline
    status, body = await ahttp_json("POST", hub_url + "/api/call", token, {"tool": "x"})
    check(status == 503, f"无 mod 的 POST /api/call 应为 503，实际 {status}: {body!r}")
    check(isinstance(body, dict) and body.get("ok") is False, f"503 响应应为 ok:false: {body!r}")
    check(error_code(body) == "mod_offline", f"无 mod 的 POST /api/call 应为 mod_offline: {body!r}")

    # 4) 坏 token 连 /ws 应被拒（握手失败或立刻关闭），且不得占槽
    outcome = await try_ws_with_token(ws_url, "wrong-" + token)
    check(outcome in ("rejected", "closed"), f"坏 token 的 WS 应被拒绝（实际：{outcome}）")
    status, st = await ahttp_json("GET", hub_url + "/api/status", token)
    check(status == 200 and isinstance(st, dict), f"带 token 的 GET /api/status 应 200: {status} {st!r}")
    check(st.get("modConnected") is False, f"坏 token 连接后 /api/status.modConnected 应为 false: {st!r}")

    # 5) 好 token 连 /ws → hello → modConnected true；假 mod 后台收 req 回 res
    mod_ws = await ws_connect(ws_url, token)
    mod_task: asyncio.Task[None] | None = None
    try:
        await mod_ws.send(json.dumps({"type": "hello", "role": "mod", "client": "smoke", "version": 1}))
        mod_task = asyncio.create_task(fake_mod_loop(mod_ws))
        st = await wait_status(hub_url, token, lambda s: s.get("modConnected") is True, "modConnected 变为 true")
        check(isinstance(st.get("connectedSince"), str) and st["connectedSince"], f"连上后 connectedSince 应非空: {st!r}")
        check(st.get("lastHello") == {"client": "smoke", "version": 1}, f"lastHello 应为 client/version: {st!r}")
        check(st.get("cache", {}).get("toolsAt") is None, f"尚未 tools 成功时 cache.toolsAt 应为空: {st!r}")

        # 6) 在线 /api/tools → 200、ok true、无 type 键、result.echoOp == "tools"、cache.toolsAt 非空
        status, body = await ahttp_json("POST", hub_url + "/api/tools", token, {})
        check(status == 200, f"在线 POST /api/tools 应为 200，实际 {status}: {body!r}")
        check(isinstance(body, dict) and body.get("ok") is True, f"在线 tools 应 ok:true: {body!r}")
        check("type" not in body, f"HTTP 响应不得带 WS 帧的 type 键: {body!r}")
        check((body.get("result") or {}).get("echoOp") == "tools", f"tools 的 result.echoOp 应为 tools: {body!r}")
        tools_req_id = body.get("id")
        check(
            isinstance(tools_req_id, str) and tools_req_id.startswith("r-") and len(tools_req_id) == 14,
            f"tools 响应 id 应为 r- + 12 位 hex: {tools_req_id!r}",
        )
        status, st = await ahttp_json("GET", hub_url + "/api/status", token)
        check(status == 200 and isinstance(st, dict), f"GET /api/status 应 200: {status} {st!r}")
        tools_at = st.get("cache", {}).get("toolsAt")
        check(isinstance(tools_at, str) and bool(tools_at), f"tools 成功后 status.cache.toolsAt 应非空: {st!r}")
        check(st.get("pendingRequests") == 0, f"tools 完成后 pendingRequests 应回到 0: {st!r}")

        # 7) 关掉假 mod → modConnected false → tools stale（200）/ call mod_offline（503，永不 stale）
        await mod_ws.close()
        await asyncio.wait_for(mod_task, timeout=5.0)
        mod_task = None
        await wait_status(hub_url, token, lambda s: s.get("modConnected") is False, "modConnected 变为 false")

        status, body = await ahttp_json("POST", hub_url + "/api/tools", token, {})
        check(status == 200, f"离线 POST /api/tools（有缓存）应为 200，实际 {status}: {body!r}")
        check(isinstance(body, dict) and body.get("ok") is True, f"离线 tools 缓存应保留 ok:true: {body!r}")
        check(body.get("stale") is True, f"离线 tools 应带 stale:true: {body!r}")
        check(isinstance(body.get("cachedAt"), str) and bool(body["cachedAt"]), f"离线 tools 应带 cachedAt: {body!r}")
        check(body.get("cachedAt") == tools_at, f"cachedAt 应等于缓存写入时的 cache.toolsAt: {body.get('cachedAt')!r} vs {tools_at!r}")
        check(body.get("id") == tools_req_id, f"stale 响应应是原 envelope（id 不变）: {body!r}")
        check((body.get("result") or {}).get("echoOp") == "tools", f"stale 响应 result 应保留: {body!r}")
        check("type" not in body, f"stale 响应也不得带 type 键: {body!r}")

        status, body = await ahttp_json("POST", hub_url + "/api/call", token, {"tool": "x"})
        check(status == 503, f"离线 POST /api/call 应为 503，实际 {status}: {body!r}")
        check(isinstance(body, dict) and body.get("ok") is False, f"离线 call 应 ok:false: {body!r}")
        check(error_code(body) == "mod_offline", f"离线 call 应为 mod_offline（call 绝不 stale）: {body!r}")
        check("stale" not in body, f"离线 call 响应不应带 stale: {body!r}")

        status, st = await ahttp_json("GET", hub_url + "/api/status", token)
        check(status == 200 and isinstance(st, dict), f"离线 GET /api/status 应 200: {status} {st!r}")
        check(st.get("modConnected") is False, f"离线后 modConnected 应为 false: {st!r}")
        check(st.get("connectedSince") is None and st.get("lastHello") is None, f"离线后 connectedSince/lastHello 应清空: {st!r}")
        check(st.get("cache", {}).get("toolsAt") == tools_at, f"离线后 cache.toolsAt 应保留: {st!r}")
    finally:
        if mod_task is not None:
            if not mod_task.done():
                mod_task.cancel()
            try:
                await mod_task
            except BaseException:
                pass
        try:
            await mod_ws.close()
        except BaseException:
            pass


# ── trace.jsonl 校验（对应 brief Step 3 的 8） ────────────────────────────


def check_trace(trace_path: Path) -> None:
    check(trace_path.exists(), f"trace.jsonl 不存在：{trace_path}")
    lines = [line for line in trace_path.read_text(encoding="utf-8").splitlines() if line.strip()]
    check(len(lines) >= 4, f"trace.jsonl 应至少 4 行，实际 {len(lines)} 行")
    records: list[dict[str, Any]] = []
    for index, line in enumerate(lines, 1):
        try:
            record = json.loads(line)
        except json.JSONDecodeError as exc:
            raise AssertionError(f"trace.jsonl 第 {index} 行不是合法 JSON：{exc}") from exc
        check(isinstance(record, dict), f"trace.jsonl 第 {index} 行应为 JSON 对象：{record!r}")
        for key in ("at", "id", "op", "ok", "elapsedMs", "source"):
            check(key in record, f"trace.jsonl 第 {index} 行缺键 {key!r}：{record!r}")
        check(isinstance(record["at"], str) and record["at"].endswith("Z"), f"trace.jsonl 第 {index} 行 at 非 ISO: {record!r}")
        check(isinstance(record["ok"], bool), f"trace.jsonl 第 {index} 行 ok 应为 bool: {record!r}")
        check(isinstance(record["elapsedMs"], int) and record["elapsedMs"] >= 0, f"trace.jsonl 第 {index} 行 elapsedMs 非非负整数: {record!r}")
        check(record["source"] in ("mod", "cache", "hub"), f"trace.jsonl 第 {index} 行 source 非法: {record!r}")
        check("args" not in record and "result" not in record, f"trace.jsonl 第 {index} 行不应记 args/结果全文: {record!r}")
        records.append(record)

    mod_tools = [r for r in records if r["op"] == "tools" and r["ok"] is True and r["source"] == "mod"]
    check(len(mod_tools) >= 1, "trace.jsonl 应有 tools 成功行（source==mod）")
    check(
        any(isinstance(r.get("id"), str) and r["id"].startswith("r-") for r in mod_tools),
        "tools 成功行应带 hub 分配的 r- 开头 id",
    )
    stale_tools = [r for r in records if r["op"] == "tools" and r["source"] == "cache"]
    check(len(stale_tools) >= 1, "trace.jsonl 应有 tools 的 stale 行（source==cache）")
    check(all(r["stale"] is True for r in stale_tools), f"tools 的 cache 行应标 stale:true: {stale_tools!r}")
    check(
        any(r["op"] == "call" and r["ok"] is False and r.get("code") == "mod_offline" for r in records),
        "trace.jsonl 应有 call 的 mod_offline 失败行",
    )
    check(
        any(r["op"] == "tools" and r["ok"] is False and r.get("code") == "bad_request" for r in records),
        "trace.jsonl 应有 400 bad_request 的 hub 错误行",
    )


# ── hub 子进程生命周期 ────────────────────────────────────────────────────


def find_free_port() -> int:
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as sock:
        sock.bind(("127.0.0.1", 0))
        return int(sock.getsockname()[1])


def read_tail(path: Path, max_chars: int = 4000) -> str:
    try:
        text = path.read_text(encoding="utf-8", errors="replace")
    except OSError:
        return "（无日志）"
    if not text:
        return "（空日志）"
    return text[-max_chars:]


def wait_health(proc: subprocess.Popen, hub_url: str, timeout_s: float, log_path: Path) -> None:
    deadline = time.monotonic() + timeout_s
    last: Any = None
    while time.monotonic() < deadline:
        if proc.poll() is not None:
            raise AssertionError(f"hub 进程提前退出（退出码 {proc.returncode}）。日志：\n{read_tail(log_path)}")
        try:
            status, body = http_json("GET", hub_url + "/health")
            last = (status, body)
            if status == 200 and isinstance(body, dict) and body.get("ok") is True:
                return
        except Exception as exc:  # 还没起来：连接被拒等
            last = exc
        time.sleep(0.1)
    raise AssertionError(f"等待 GET /health 超时（{timeout_s:g}s），最后一次：{last!r}。日志：\n{read_tail(log_path)}")


def main() -> int:
    _relax_console_errors()
    tmp_dir = tempfile.mkdtemp(prefix="piua-dev-hub-smoke-")
    port = find_free_port()
    hub_url = f"http://127.0.0.1:{port}"
    ws_url = f"ws://127.0.0.1:{port}/ws"
    log_path = Path(tmp_dir) / "hub.log"
    proc: subprocess.Popen | None = None
    log_file = open(log_path, "wb")
    ok = False
    try:
        proc = subprocess.Popen(
            [sys.executable, str(HUB_PY), "--data-dir", tmp_dir, "--port", str(port)],
            stdin=subprocess.DEVNULL,
            stdout=log_file,
            stderr=subprocess.STDOUT,
        )

        # 1) 轮询 /health 直到 200（≤10s）
        wait_health(proc, hub_url, HEALTH_TIMEOUT_S, log_path)

        # 2) 读 tmp/hub-token（新生成应为 token_hex(16)：32 位小写十六进制）
        token_path = Path(tmp_dir) / "hub-token"
        check(token_path.exists(), f"hub 应在 data-dir 生成 hub-token：{token_path}")
        token = token_path.read_text(encoding="utf-8").strip()
        check(len(token) == 32 and all(c in "0123456789abcdef" for c in token), f"hub-token 应为 32 位十六进制: {token!r}")

        # 3)–7) 主流程断言
        asyncio.run(run_checks(hub_url, ws_url, token))

        # 8) trace.jsonl
        check_trace(Path(tmp_dir) / "trace.jsonl")
        ok = True
    finally:
        if proc is not None:
            if proc.poll() is None:
                proc.terminate()
            try:
                proc.wait(timeout=10)
            except subprocess.TimeoutExpired:
                proc.kill()
                proc.wait(timeout=10)
        log_file.close()
        if ok:
            shutil.rmtree(tmp_dir, ignore_errors=True)  # 临时目录清理（失败忽略）
        else:
            print(f"smoke: 失败；临时目录与 hub 日志保留供排查：{tmp_dir}", file=sys.stderr)

    print("smoke OK")
    return 0


if __name__ == "__main__":
    sys.exit(main())
