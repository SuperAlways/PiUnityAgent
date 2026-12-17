#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""本地 mock SSE 服务器（PiUnityAgent Unity 真机验收用）。

端点：POST /sse/<scenario>/chat/completions
  text      : 4 段文本 delta（每段间隔 DELTA_DELAY 秒）+ finish(stop)+usage + [DONE]
  toolcall  : 第 1 次 -> tool_calls(main_probe, {})；第 2 次 -> 文本 "工具已执行。"
  slow      : 每 0.4s 一段，最多 60 段（供 Abort 场景中途中止）
GET /health -> ok
"""
import json
import sys
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

HOST = "127.0.0.1"
PORT = 18765
DELTA_DELAY = float(sys.argv[1]) if len(sys.argv) > 1 else 0.30

_counters = {}


def content_chunk(text):
    return {"choices": [{"index": 0, "delta": {"content": text}}]}


def finish_chunk(reason="stop", usage=True):
    choice = {"index": 0, "delta": {}, "finish_reason": reason}
    body = {"choices": [choice]}
    if usage:
        body["usage"] = {"prompt_tokens": 10, "completion_tokens": 5}
    return body


def tool_call_start(call_id, name):
    return {
        "choices": [
            {
                "index": 0,
                "delta": {
                    "tool_calls": [
                        {
                            "index": 0,
                            "id": call_id,
                            "type": "function",
                            "function": {"name": name, "arguments": ""},
                        }
                    ]
                },
            }
        ]
    }


def tool_call_args(arguments):
    return {
        "choices": [
            {
                "index": 0,
                "delta": {
                    "tool_calls": [
                        {"index": 0, "function": {"arguments": arguments}}
                    ]
                },
            }
        ]
    }


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, fmt, *args):
        sys.stderr.write("[sse] " + (fmt % args) + "\n")
        sys.stderr.flush()

    def do_GET(self):
        if self.path == "/health":
            body = b"ok"
            self.send_response(200)
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)
            return
        self.send_response(404)
        self.send_header("Content-Length", "0")
        self.end_headers()

    def do_POST(self):
        length = int(self.headers.get("Content-Length") or 0)
        body = self.rfile.read(length) if length else b""
        parts = [p for p in self.path.split("?")[0].split("/") if p]
        scenario = parts[1] if len(parts) >= 2 and parts[0] == "sse" else "text"
        n = _counters.get(scenario, 0) + 1
        _counters[scenario] = n
        sys.stderr.write(
            "[sse] POST path=%s scenario=%s req#=%d bytes=%d\n"
            % (self.path, scenario, n, len(body))
        )
        sys.stderr.flush()

        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.send_header("Cache-Control", "no-cache")
        self.send_header("Transfer-Encoding", "chunked")
        self.send_header("Connection", "close")
        self.end_headers()
        self.close_connection = True
        try:
            if scenario == "text":
                for text in ["你好，", "道友，", "这是", "流式。"]:
                    self._emit(content_chunk(text))
                    time.sleep(DELTA_DELAY)
                self._emit(finish_chunk("stop"))
                self._emit_raw("[DONE]")
            elif scenario == "toolcall":
                if n == 1:
                    self._emit(tool_call_start("call_verify_1", "main_probe"))
                    self._emit(tool_call_args("{}"))
                    self._emit(finish_chunk("tool_calls", usage=False))
                    self._emit_raw("[DONE]")
                else:
                    self._emit(content_chunk("工具已执行。"))
                    time.sleep(DELTA_DELAY)
                    self._emit(finish_chunk("stop"))
                    self._emit_raw("[DONE]")
            elif scenario == "slow":
                for i in range(60):
                    self._emit(content_chunk("慢" + str(i) + "…"))
                    time.sleep(0.4)
                self._emit(finish_chunk("stop"))
                self._emit_raw("[DONE]")
            else:
                self._emit(content_chunk("未知场景：" + scenario))
                self._emit(finish_chunk("stop"))
                self._emit_raw("[DONE]")
            self._end_chunks()
        except (BrokenPipeError, ConnectionResetError, ConnectionAbortedError):
            sys.stderr.write("[sse] client aborted (%s)\n" % scenario)
            sys.stderr.flush()

    def _emit(self, obj):
        self._emit_raw(json.dumps(obj, ensure_ascii=False))

    def _emit_raw(self, data):
        payload = ("data: " + data + "\n\n").encode("utf-8")
        self.wfile.write(("%x\r\n" % len(payload)).encode("ascii") + payload + b"\r\n")
        self.wfile.flush()

    def _end_chunks(self):
        self.wfile.write(b"0\r\n\r\n")
        self.wfile.flush()


if __name__ == "__main__":
    server = ThreadingHTTPServer((HOST, PORT), Handler)
    server.daemon_threads = True
    sys.stderr.write(
        "[sse] listening on %s:%d delta_delay=%.2fs\n" % (HOST, PORT, DELTA_DELAY)
    )
    sys.stderr.flush()
    server.serve_forever()
