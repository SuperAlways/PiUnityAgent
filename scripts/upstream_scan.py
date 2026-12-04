#!/usr/bin/env python3
"""上游巡检扫描器。

对比 docs/upstream/baseline.json 记录的 commit 与参考仓库当前 HEAD，
产出「提交清单 / 文件变更 / 公共面变化」三段结构化报告。

用法：
    python scripts/upstream_scan.py                 # 用本地已有历史扫描
    python scripts/upstream_scan.py --fetch         # 先 fetch --tags 再扫描
    python scripts/upstream_scan.py --out docs/upstream/2026-12-01-report.md
    python scripts/upstream_scan.py --head v1.8.0   # 区间终点改为指定 ref

只做「发现」，不做「判定」：判定（A/B/C/D）由人或 Agent 填在报告末尾的表格里。
"""

from __future__ import annotations

import argparse
import json
import re
import subprocess
import sys
from datetime import date
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
BASELINE_PATH = ROOT / "docs" / "upstream" / "baseline.json"

PREFIX_MAP = [
    ("packages/ai/src/api/", "Ai/Api"),
    ("packages/ai/src/providers/", "Ai/Providers"),
    ("packages/ai/src/auth/", "Ai/Auth"),
    ("packages/ai/src/utils/", "Ai/Utils"),
    ("packages/ai/src/", "Ai 其他"),
    ("packages/agent/src/", "Core/Agent"),
    ("packages/coding-agent/src/core/", "S9–S12 参考"),
    # pi.net（C# 移植源）：src/ 与 packages/ 不重叠，按最具体前缀在前排列
    ("src/Pi.CodingAgent/Core/", "Pi.CodingAgent/Core"),
    ("src/Pi.Agent/", "Pi.Agent"),
    ("src/Pi.Ai/", "Pi.Ai"),
]

# 只保留「公共面」变化：导出、类型声明、接口字段
PUBLIC_LINE = re.compile(
    r"^[+-]\s*(export\b|interface\b|type\s+\w+\s*=|enum\b|class\b|function\b|readonly\b|\w+\??\s*[:(])"
)

# C# 公共面：public/internal 类型声明 + public/protected 成员签名（不解析方法体）
PUBLIC_CS_LINE = re.compile(
    r"^[+-][ \t]*(?:"
    r"(?:public|protected)\b.*"
    r"|internal\b[^;{}]*\b(?:class|record|struct|interface|enum)\s+[A-Za-z_]"
    r")"
)


def public_line_matcher(path: str) -> re.Pattern[str] | None:
    """按扩展名选「公共面」判定正则；不支持的类型返回 None。"""
    if path.endswith((".ts", ".json")):
        return PUBLIC_LINE
    if path.endswith(".cs"):
        return PUBLIC_CS_LINE
    return None


def git(repo: Path, *args: str) -> tuple[str | None, str | None]:
    proc = subprocess.run(
        ["git", "-C", str(repo), *args],
        capture_output=True,
        text=True,
        encoding="utf-8",
        errors="replace",
    )
    if proc.returncode != 0:
        return None, (proc.stderr or proc.stdout).strip()
    return proc.stdout.strip(), None


def module_of(path: str) -> str:
    for prefix, name in PREFIX_MAP:
        if path.startswith(prefix):
            return name
    return "其他"


def scan_source(
    source: dict, do_fetch: bool, max_lines: int, head_ref: str | None = None
) -> str:
    sid = source["id"]
    # localPath 相对仓库根，例如 ../pi-study/pi
    repo = (ROOT / source["localPath"]).resolve()
    out: list[str] = []

    if not repo.exists():
        return f"## {sid}\n\n> 本地路径不存在：`{source['localPath']}`\n"

    if do_fetch:
        _, err = git(repo, "fetch", "--tags", "--prune")
        if err:
            out.append(f"> fetch 失败（按离线继续）：`{err.splitlines()[0][:160]}`\n")

    if head_ref:
        head, err = git(repo, "rev-parse", "--verify", f"{head_ref}^{{commit}}")
        if err:
            print(f"error: --head ref not found: {head_ref}", file=sys.stderr)
            raise SystemExit(2)
    else:
        head, err = git(repo, "rev-parse", "HEAD")
        if err:
            return f"## {sid}\n\n> 读取 HEAD 失败：{err}\n"

    head_date, _ = git(repo, "log", "-1", head, "--date=short", "--format=%ad")
    head_subject, _ = git(repo, "log", "-1", head, "--format=%s")
    tags, _ = git(repo, "tag", "--sort=-v:refname")
    latest_tag = tags.splitlines()[0] if tags else "(none)"

    base = source["commit"]
    paths = source.get("watchedPaths") or []
    path_args = ["--", *paths] if paths else []

    exists, _ = git(repo, "cat-file", "-e", f"{base}^{{commit}}")
    if exists is None:
        out.append(
            f"## {sid}\n\n> 基线 commit `{base[:7]}` 不在本地历史里，可能未 fetch 或历史被改写。\n"
        )
        return "\n".join(out)

    base_full, _ = git(repo, "rev-parse", "--verify", f"{base}^{{commit}}")
    head_label = f"本地 HEAD（`--head {head_ref}`）" if head_ref else "本地 HEAD"
    out.append(f"## {sid}\n")
    out.append("| 项 | 值 |")
    out.append("|---|---|")
    out.append(f"| 基线 | `{source['tag']}` / `{base[:7]}` / {source['committedAt']} |")
    out.append(
        f"| {head_label} | `{head[:7]}` / {head_date or '?'} / {head_subject or '?'} |"
    )
    out.append(f"| 最新 tag（本地） | `{latest_tag}` |")

    # 当 head 是基线（或其更新提交）的祖先时，`base..head` 是反向区间：
    # 直接 diff 会给出「0 个提交，N 个文件」的假漂移（diff 是反着算的）。
    # 这不是漂移，只是本地参考仓库比基线旧；如实说明并给出处理建议，不退出非零。
    reversed_range = False
    if base_full and head != base_full:
        # merge-base --is-ancestor 返回码 0 表示 head 是 base_full 的祖先。
        is_ancestor, _ = git(repo, "merge-base", "--is-ancestor", head, base_full)
        reversed_range = is_ancestor is not None

    if reversed_range:
        out.append("")
        out.append(
            f"> **区间反向**：参考仓库 HEAD `{head[:7]}` 比基线 `{base_full[:7]}` 更旧"
            f"（HEAD 是基线的祖先），`{base[:7]}..{head[:7]}` 的 diff 是反着算的，"
            "无法据此判断漂移——这不是「0 个提交」的漂移，请勿据此判定。\n"
        )
        out.append(
            "> 请确认参考仓库已 checkout 到基线或更新版本后重跑，例如："
            f"`git -C {source['localPath']} fetch --tags && git checkout {source['tag']}`。\n"
        )
        return "\n".join(out)

    commits, _ = git(repo, "log", "--oneline", f"{base}..{head}", *path_args)
    stat, _ = git(repo, "diff", "--stat=120", f"{base}..{head}", *path_args)
    names, _ = git(repo, "diff", "--name-only", f"{base}..{head}", *path_args)

    commit_list = commits.splitlines() if commits else []
    file_list = [line for line in (names or "").splitlines() if line.strip()]

    out.append(f"| 提交差 | {len(commit_list)} 个提交，{len(file_list)} 个文件 |")
    out.append("")

    if not commit_list and not file_list:
        if head_ref:
            out.append(f"> **无漂移**：基线即 `--head {head_ref}` 指向的提交，本次无需判定。\n")
        else:
            out.append("> **无漂移**：基线即当前 HEAD，本次无需判定。\n")
        return "\n".join(out)

    out.append("### 提交清单\n")
    for line in commit_list[:60]:
        out.append(f"- {line}")
    if len(commit_list) > 60:
        out.append(f"- …（共 {len(commit_list)} 条，此处截断）")
    out.append("")

    if stat:
        out.append("### 变更规模\n")
        out.append("```text")
        out.append(stat)
        out.append("```\n")

    out.append("### 文件变更（按模块）\n")
    out.append("| 模块 | 文件 |")
    out.append("|---|---|")
    for name in file_list:
        out.append(f"| {module_of(name)} | `{name}` |")
    out.append("")

    out.append("### 公共面变化（自动提取，需人工判定）\n")
    budget = max_lines
    for name in file_list:
        if budget <= 0:
            out.append("> 已达输出上限，其余文件请手动 `git diff` 查看。\n")
            break
        if not name.endswith((".ts", ".json", ".cs")):
            continue
        matcher = public_line_matcher(name)
        if matcher is None:
            continue
        diff, err = git(repo, "diff", "-U0", f"{base}..{head}", "--", name)
        if err or not diff:
            continue
        picked = []
        for line in diff.splitlines():
            if line.startswith(("+++", "---", "@@")):
                continue
            if matcher.match(line):
                picked.append(line)
        if not picked:
            continue
        out.append(f"#### `{name}`\n")
        out.append("```diff")
        take = picked[:40]
        out.extend(take)
        if len(picked) > len(take):
            out.append(f"…（另 {len(picked) - len(take)} 行同类变化）")
        out.append("```\n")
        budget -= 2

    out.append("### 判定表（人工填写）\n")
    out.append("| # | 变化 | 影响模块 | 判定（A/B/C/D） | 处置 |")
    out.append("|---|---|---|---|---|")
    out.append("| 1 |  |  |  |  |")
    out.append("")
    return "\n".join(out)


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--fetch", action="store_true", help="先 git fetch --tags --prune")
    ap.add_argument("--out", help="输出文件路径；缺省打印到 stdout")
    ap.add_argument("--source", help="只扫描指定 id")
    ap.add_argument("--max-lines", type=int, default=400, help="公共面 diff 的输出预算")
    ap.add_argument("--since", help="覆盖基线 commit（用于测试或补扫任意区间）")
    ap.add_argument("--head", help="覆盖区间终点 ref（缺省为参考仓库 HEAD）")
    args = ap.parse_args()

    if not BASELINE_PATH.exists():
        print(f"找不到基线文件：{BASELINE_PATH}", file=sys.stderr)
        return 1

    baseline = json.loads(BASELINE_PATH.read_text(encoding="utf-8"))
    sources = [
        s for s in baseline["sources"] if not args.source or s["id"] == args.source
    ]
    if args.since:
        sources = [{**s, "commit": args.since, "tag": f"(since {args.since[:7]})"} for s in sources]

    parts = [
        f"# 上游巡检 · {date.today().isoformat()}",
        "",
        "> 由 `scripts/upstream_scan.py` 生成。本文件只负责「发现」，判定（A/B/C/D）需人工填写。",
        "> 判定标准见 [`README.md`](README.md)。",
        "",
    ]
    for source in sources:
        parts.append(scan_source(source, args.fetch, args.max_lines, args.head))
        parts.append("\n---\n")

    text = "\n".join(parts).rstrip() + "\n"
    if args.out:
        out_path = ROOT / args.out
        out_path.parent.mkdir(parents=True, exist_ok=True)
        out_path.write_text(text, encoding="utf-8")
        print(f"已写入 {out_path}")
    else:
        print(text)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
