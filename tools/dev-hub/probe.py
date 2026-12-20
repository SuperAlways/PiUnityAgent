#!/usr/bin/env python3
"""PiUnityAgent D1 ToolDebugBridge 探针 CLI（stdlib urllib，无第三方依赖）。

对 dev-hub 的 HTTP API 发请求（Bearer hub-token），把响应格式化打印为 JSON。
token 解析顺序：``--token`` → 环境变量 ``HUB_TOKEN`` → ``--token-file``（默认当前目录 ``hub-token``）。

用法示例（先从 hub 的 data-dir 读到 token，或用 --token-file 指过去）：
    python probe.py --token-file <data-dir>/hub-token status
    python probe.py --token-file <data-dir>/hub-token tools
    python probe.py --token-file <data-dir>/hub-token call get_scene '{}'
    python probe.py --token-file <data-dir>/hub-token context 8
    python probe.py --token-file <data-dir>/hub-token trace 30

退出码：0 成功（HTTP 2xx 且顶层无 ``ok: false``）；1 业务失败（``ok: false`` / HTTP 非 2xx / 连不上 hub）；
2 用法或 token 文件错误。
"""

from __future__ import annotations

import argparse
import json
import os
import sys
import urllib.error
import urllib.request
from pathlib import Path
from typing import Any

DEFAULT_HUB = "http://127.0.0.1:17873"
DEFAULT_TOKEN_FILE = "hub-token"
HTTP_TIMEOUT_S = 60.0  # 大于 hub 侧 call 的 30s 超时，让 hub 的 504 先回来


def _relax_console_errors() -> None:
    """Windows 非 UTF-8 管道下打印中文时不因编码崩溃（不可编码字符降级为 ?）。"""
    for stream in (sys.stdout, sys.stderr):
        try:
            stream.reconfigure(errors="replace")
        except (AttributeError, ValueError, OSError):
            pass


def resolve_token(args: argparse.Namespace) -> str:
    if args.token is not None:
        token = args.token.strip()
        if not token:
            print("probe: --token 为空", file=sys.stderr)
            raise SystemExit(2)
        return token
    env_token = os.environ.get("HUB_TOKEN", "").strip()
    if env_token:
        return env_token
    token_path = Path(args.token_file).expanduser()
    try:
        token = token_path.read_text(encoding="utf-8").strip()
    except OSError as exc:
        print(
            f"probe: 无法读取 token 文件 {token_path}：{exc}（可用 --token、--token-file 或环境变量 HUB_TOKEN）",
            file=sys.stderr,
        )
        raise SystemExit(2)
    if not token:
        print(f"probe: token 文件为空：{token_path}", file=sys.stderr)
        raise SystemExit(2)
    return token


def build_request(args: argparse.Namespace) -> tuple[str, str, dict[str, Any] | None]:
    """子命令 → (HTTP 方法, URL, JSON body)。"""
    base = args.hub.rstrip("/")
    command = args.command
    if command == "status":
        return "GET", base + "/api/status", None
    if command == "tools":
        return "POST", base + "/api/tools", {}
    if command == "call":
        payload: dict[str, Any] = {"tool": args.tool}
        if args.args is not None:
            try:
                # 只校验 JSON 语法；对象性由 mod 侧 dispatcher 判定（非对象 → bad_request）。
                payload["args"] = json.loads(args.args)
            except json.JSONDecodeError as exc:
                print(f"probe: ARGS_JSON 不是合法 JSON：{exc}", file=sys.stderr)
                raise SystemExit(2)
        return "POST", base + "/api/call", payload
    if command == "context":
        return "POST", base + "/api/context", {} if args.limit is None else {"limit": args.limit}
    if command == "trace":
        return "POST", base + "/api/trace", {} if args.limit is None else {"limit": args.limit}
    raise SystemExit(f"probe: 未知子命令：{command}")


def send_request(method: str, url: str, token: str, payload: dict[str, Any] | None) -> tuple[int, bytes]:
    """发一次请求；HTTP 非 2xx 也照常返回 (状态码, 响应体字节)，网络错误向上抛。"""
    headers = {"Authorization": "Bearer " + token, "Accept": "application/json"}
    data: bytes | None = None
    if payload is not None:
        data = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        headers["Content-Type"] = "application/json; charset=utf-8"
    request = urllib.request.Request(url, data=data, headers=headers, method=method)
    # 空 ProxyHandler：回环调试请求不走系统 HTTP(S)_PROXY。
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    try:
        with opener.open(request, timeout=HTTP_TIMEOUT_S) as response:
            return response.status, response.read()
    except urllib.error.HTTPError as exc:
        return exc.code, exc.read()


def parse_args(argv: list[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        prog="probe.py",
        description="PiUnityAgent D1 ToolDebugBridge 探针 CLI：对 dev-hub 发 /api/status 或 /api/{tools,call,context,trace}。",
        epilog="token 解析顺序：--token → 环境变量 HUB_TOKEN → --token-file（默认当前目录 hub-token）。",
    )
    parser.add_argument("--hub", default=DEFAULT_HUB, help=f"hub 基地址（默认 {DEFAULT_HUB}）")
    parser.add_argument("--token", default=None, help="hub-token 值（优先于 HUB_TOKEN 与 --token-file）")
    parser.add_argument(
        "--token-file",
        default=DEFAULT_TOKEN_FILE,
        help=f"token 文件路径（默认 {DEFAULT_TOKEN_FILE}，相对当前目录；不存在则报错退出 2）",
    )
    subparsers = parser.add_subparsers(dest="command", required=True, metavar="{status,tools,call,context,trace}")
    subparsers.add_parser("status", help="GET /api/status：hub / mod 连接 / 缓存状态")
    subparsers.add_parser("tools", help="POST /api/tools：会话工具目录（mod 离线时可回 stale 缓存）")
    call_parser = subparsers.add_parser("call", help="POST /api/call：直接调一个会话工具（不经过模型）")
    call_parser.add_argument("tool", help="工具名，如 get_scene")
    call_parser.add_argument(
        "args", nargs="?", default=None, metavar="ARGS_JSON", help="工具参数 JSON 对象（可选，默认 {}）"
    )
    context_parser = subparsers.add_parser(
        "context", help="POST /api/context：模型将看到的上下文摘要（mod 离线时可回 stale 缓存）"
    )
    context_parser.add_argument(
        "limit", nargs="?", type=int, default=None, metavar="LIMIT", help="末尾消息条数（可选，默认由 dispatcher 定）"
    )
    trace_parser = subparsers.add_parser("trace", help="POST /api/trace：最近消息的工具往返摘要")
    trace_parser.add_argument("limit", nargs="?", type=int, default=None, metavar="LIMIT", help="末尾消息条数（可选）")
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> int:
    _relax_console_errors()
    args = parse_args(argv)
    token = resolve_token(args)
    method, url, payload = build_request(args)
    try:
        status, raw = send_request(method, url, token, payload)
    except (urllib.error.URLError, OSError) as exc:
        reason = getattr(exc, "reason", exc)
        print(f"probe: 无法连接 hub {args.hub}：{reason}", file=sys.stderr)
        return 1

    text = raw.decode("utf-8", errors="replace")
    body: Any = None
    if text.strip():
        try:
            body = json.loads(text)
        except json.JSONDecodeError:
            body = None
    if body is not None:
        print(json.dumps(body, ensure_ascii=False, indent=2))
    elif text.strip():
        print(text)
    else:
        print(f"probe: 空响应（HTTP {status}）", file=sys.stderr)

    failed = not (200 <= status < 300)
    if failed:
        print(f"probe: HTTP {status}", file=sys.stderr)
    if isinstance(body, dict) and body.get("ok") is False:
        failed = True
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
