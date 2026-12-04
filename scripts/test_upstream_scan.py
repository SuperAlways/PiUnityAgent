#!/usr/bin/env python3
"""`scripts/upstream_scan.py` 的单元测试。

只跑本地 git，不依赖网络。参考仓库位于仓库根目录的 `../pi-study/pi`
（即 `docs/upstream/baseline.json` 里 pi 的 `localPath`）。

用法：
    python scripts/test_upstream_scan.py -v
"""

from __future__ import annotations

import contextlib
import functools
import io
import re
import subprocess
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

import upstream_scan  # noqa: E402

SCRIPT = Path(__file__).resolve().parent / "upstream_scan.py"
PI_REPO = (upstream_scan.ROOT / "../pi-study/pi").resolve()
PI_NET_REPO = (upstream_scan.ROOT / "../pi-study/pi.net").resolve()
BOGUS_REF = "no-such-ref-deadbeef"

# pi 的扫描区间固定在本地已有的两个真实 commit（v1.5.0 → v1.8.0），
# 与 pi.net 一样用 --since/--head 显式钉死，避免测试随 baseline.json 或
# 兄弟仓库的 checkout 状态漂移。
PI_BASE = "f9a2636"  # v1.5.0
PI_HEAD = "867444a"  # v1.8.0

# pi.net 的扫描区间固定在本地已有的两个 commit，避免测试随基线漂移。
PINET_BASE = "2d6757b"
PINET_HEAD = "955aa84"

# 「旧行为」的 .ts / .json 公共面正则（Task 2 之前的样子），回归测试用它复算。
OLD_TS_PUBLIC_LINE = re.compile(
    r"^[+-]\s*(export\b|interface\b|type\s+\w+\s*=|enum\b|class\b|function\b|readonly\b|\w+\??\s*[:(])"
)


def git(repo: Path, *args: str) -> str:
    proc = subprocess.run(
        ["git", "-C", str(repo), *args],
        capture_output=True,
        text=True,
        encoding="utf-8",
        errors="replace",
        check=True,
    )
    return proc.stdout.strip()


def run_main(argv: list[str]) -> tuple[str, str]:
    """In-process 调用 main()，返回 (stdout, stderr)。"""
    out, err = io.StringIO(), io.StringIO()
    old_argv = sys.argv
    sys.argv = ["upstream_scan.py", *argv]
    try:
        with contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
            rc = upstream_scan.main()
    finally:
        sys.argv = old_argv
    if rc != 0:
        raise AssertionError(f"main() 返回 {rc}，stderr={err.getvalue()!r}")
    return out.getvalue(), err.getvalue()


def table_rows(report: str) -> dict[str, str]:
    """把报告里第一个 Markdown 表格的 「| 项 | 值 |」 行解析成 dict。"""
    rows: dict[str, str] = {}
    for line in report.splitlines():
        if not line.startswith("| "):
            continue
        cells = [c.strip() for c in line.strip().strip("|").split("|")]
        if len(cells) == 2 and cells[0] not in ("项", "---"):
            rows[cells[0]] = cells[1]
    return rows


def section(report: str, title: str) -> str:
    """取出 `### <title>` 这一节的正文（到下一个 `##`/`###` 为止）。"""
    lines = report.splitlines()
    start = next(
        (i for i, line in enumerate(lines) if line.startswith("### ") and title in line),
        None,
    )
    if start is None:
        raise AssertionError(f"报告缺少「{title}」小节：\n{report[:1200]}")
    body: list[str] = []
    for line in lines[start + 1 :]:
        if line.startswith(("## ", "### ")):
            break
        body.append(line)
    return "\n".join(body)


def module_rows(text: str) -> list[tuple[str, str]]:
    """解析「文件变更（按模块）」表：返回 (模块, 路径) 列表。"""
    rows: list[tuple[str, str]] = []
    for line in text.splitlines():
        if not line.startswith("| ") or line.startswith(("| 模块", "|---")):
            continue
        cells = [c.strip() for c in line.strip().strip("|").split("|")]
        if len(cells) == 2:
            rows.append((cells[0], cells[1].strip("`")))
    return rows


def public_blocks(text: str) -> dict[str, list[str]]:
    """解析「公共面变化」里的 ```diff 块：文件名 → 块内行。"""
    blocks: dict[str, list[str]] = {}
    name: str | None = None
    buf: list[str] = []
    inside = False
    for line in text.splitlines():
        if line.startswith("#### `"):
            if name is not None:
                blocks[name] = buf
            name = line[len("#### `") :].rstrip("`").strip()
            buf, inside = [], False
            continue
        if name is None:
            continue
        if line.startswith("```diff"):
            inside = True
        elif line.startswith("```"):
            inside = False
        elif inside:
            buf.append(line)
    if name is not None:
        blocks[name] = buf
    return blocks


@functools.lru_cache(maxsize=1)
def pinet_report() -> str:
    """跑一次 pi.net 扫描（固定区间，纯本地 git）；多个用例共用一次产物。"""
    report, _ = run_main(
        ["--source", "pi.net", "--since", PINET_BASE, "--head", PINET_HEAD]
    )
    return report


@unittest.skipUnless(PI_REPO.exists(), f"参考仓库不存在：{PI_REPO}")
class HeadOptionTests(unittest.TestCase):
    def test_head_absent_uses_repo_head(self) -> None:
        """不带 --head：区间终点是参考仓库 HEAD（--since 钉到 HEAD → 无漂移）。"""
        head = git(PI_REPO, "rev-parse", "HEAD")
        report, _ = run_main(["--source", "pi", "--since", head])

        rows = table_rows(report)
        self.assertIn("本地 HEAD", rows, f"报告缺少「本地 HEAD」行：\n{report}")
        self.assertTrue(
            rows["本地 HEAD"].startswith(f"`{head[:7]}`"),
            f"预期终点为 HEAD {head[:7]}，实际行：{rows['本地 HEAD']}",
        )
        self.assertIn("**无漂移**", report)

    def test_head_given_uses_that_ref(self) -> None:
        """带 --head v1.8.0：区间终点是该 tag 指向的 commit，且不再是「无漂移」。"""
        report, _ = run_main(["--source", "pi", "--since", PI_BASE, "--head", "v1.8.0"])
        tag_sha = git(PI_REPO, "rev-parse", "v1.8.0^{commit}")

        rows = table_rows(report)
        self.assertTrue(rows, f"报告里没有解析出表格：\n{report}")
        end_row = next((v for k, v in rows.items() if k.startswith("本地 HEAD")), None)
        self.assertIsNotNone(end_row, f"报告缺少「本地 HEAD」行：\n{report}")
        self.assertTrue(
            end_row.startswith(f"`{tag_sha[:7]}`"),
            f"预期终点为 v1.8.0 {tag_sha[:7]}，实际行：{end_row}",
        )
        self.assertIn("v1.8.0", report)
        self.assertNotIn("**无漂移**", report)
        self.assertNotRegex(report, r"\|\s*提交差\s*\|\s*0 个提交")

    def test_reversed_range_is_reported_honestly(self) -> None:
        """head 是基线的祖先（--since 指向比 head 更新的 commit）：如实报「区间反向」。

        不得打印「0 个提交，N 个文件」的假漂移，也不得以非零退出（run_main 会断言 rc==0）。
        """
        report, _ = run_main(
            ["--source", "pi", "--since", PI_HEAD, "--head", PI_BASE]
        )
        self.assertIn("**区间反向**", report)
        self.assertNotIn("**无漂移**", report)
        # 不应再出现「0 个提交，N 个文件」这种像真漂移的统计行，也不该列出提交清单
        self.assertNotIn("0 个提交，", report)
        self.assertNotIn("### 提交清单", report)

    def test_head_nonexistent_ref_exits_with_error(self) -> None:
        """--head 指向不存在的 ref：退出码 2 + 明确报错，不能静默产出「无漂移」。"""
        proc = subprocess.run(
            [sys.executable, str(SCRIPT), "--source", "pi", "--head", BOGUS_REF],
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
        )
        self.assertEqual(proc.returncode, 2, f"stderr={proc.stderr!r}")
        self.assertIn(f"error: --head ref not found: {BOGUS_REF}", proc.stderr)
        self.assertNotIn("**无漂移**", proc.stdout)


@unittest.skipUnless(PI_NET_REPO.exists(), f"参考仓库不存在：{PI_NET_REPO}")
class PublicSurfaceTests(unittest.TestCase):
    def test_pinet_prefix_map_recognizes_src_paths(self) -> None:
        """pi.net 的三条 watchedPaths 归到自己的模块，不回落到「其他」，也不遮蔽 packages/。"""
        self.assertEqual(
            upstream_scan.module_of("src/Pi.Ai/Api/OpenAiCompletions.cs"), "Pi.Ai"
        )
        self.assertEqual(upstream_scan.module_of("src/Pi.Agent/Proxy.cs"), "Pi.Agent")
        self.assertEqual(
            upstream_scan.module_of("src/Pi.CodingAgent/Core/AgentSession.cs"),
            "Pi.CodingAgent/Core",
        )
        # 未纳入巡检的 pi.net 目录仍然归「其他」
        self.assertEqual(upstream_scan.module_of("src/Pi.Cli/Program.cs"), "其他")
        # 既有 pi 前缀不被 pi.net 前缀遮蔽
        self.assertEqual(
            upstream_scan.module_of("packages/ai/src/api/openai-completions.ts"), "Ai/Api"
        )

        # 端到端：报告里的模块表不再出现「其他」，该文件落到 Pi.Ai
        report = pinet_report()
        rows = module_rows(section(report, "文件变更（按模块）"))
        self.assertTrue(rows, f"模块表为空：\n{report[:1200]}")
        self.assertNotIn("其他", {module for module, _ in rows}, "pi.net 文件仍全归「其他」")
        self.assertIn(("Pi.Ai", "src/Pi.Ai/Api/OpenAiCompletions.cs"), rows)

    def test_csharp_public_surface_is_extracted(self) -> None:
        """.cs 的 public 类型/public 成员签名进「公共面变化」，实现行不进。"""
        report = pinet_report()
        blocks = public_blocks(section(report, "公共面变化"))
        self.assertTrue(blocks, f"pi.net 报告没有公共面小节内容：\n{report[:1200]}")

        lines = "\n".join(line for block in blocks.values() for line in block)
        # 成员签名（属性 / 字段 / 方法）
        self.assertIn("public bool RequiresNonNullAssistantContent { get; init; }", lines)
        self.assertIn("public static readonly JsonSerializerOptions Options", lines)
        self.assertIn(
            "public static string? GetThreadErrorCode(ProviderHttpException error)", lines
        )
        # 类型声明
        self.assertRegex(lines, r"\+public sealed record \w+")
        # 实现行必须被过滤掉
        self.assertNotIn("var isOpenAi = provider ==", lines)
        self.assertNotIn("isOpenRouterDeveloperRoleModel", lines)
        self.assertNotIn("RequiresNonNullAssistantContent = false", lines)

    def test_ts_public_surface_still_extracted(self) -> None:
        """回归：.ts 仍走原正则，逐行结果与 Task 2 之前的算法完全一致。"""
        report, _ = run_main(["--source", "pi", "--since", PI_BASE, "--head", "v1.8.0"])
        blocks = public_blocks(section(report, "公共面变化"))
        ts_files = [name for name in blocks if name.endswith(".ts")]
        self.assertTrue(ts_files, f"pi 报告里没有 .ts 公共面：{sorted(blocks)[:10]}")

        # 区间已用 --since/--head 钉死，基线不再参与计算
        base = PI_BASE
        head = git(PI_REPO, "rev-parse", "v1.8.0^{commit}")
        for name in ts_files:
            diff = git(PI_REPO, "diff", "-U0", f"{base}..{head}", "--", name)
            expected = [
                line
                for line in diff.splitlines()
                if not line.startswith(("+++", "---", "@@"))
                and OLD_TS_PUBLIC_LINE.match(line)
            ]
            self.assertTrue(expected, f"{name} 的 diff 里应有公共面行")
            actual = blocks[name]
            if len(expected) > 40:
                self.assertEqual(actual[:40], expected[:40], f"{name} 前 40 行不一致")
                self.assertTrue(actual[40].startswith("…"), f"{name} 缺少截断提示")
            else:
                self.assertEqual(actual, expected, f"{name} 公共面提取结果变了")


if __name__ == "__main__":
    unittest.main()
