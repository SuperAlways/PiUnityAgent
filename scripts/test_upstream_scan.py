#!/usr/bin/env python3
"""`scripts/upstream_scan.py` 的单元测试。

只跑本地 git，不依赖网络。参考仓库位于仓库根目录的 `../pi-study/pi`
（即 `docs/upstream/baseline.json` 里 pi 的 `localPath`）。

用法：
    python scripts/test_upstream_scan.py -v
"""

from __future__ import annotations

import contextlib
import io
import subprocess
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

import upstream_scan  # noqa: E402

SCRIPT = Path(__file__).resolve().parent / "upstream_scan.py"
PI_REPO = (upstream_scan.ROOT / "../pi-study/pi").resolve()
BOGUS_REF = "no-such-ref-deadbeef"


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


@unittest.skipUnless(PI_REPO.exists(), f"参考仓库不存在：{PI_REPO}")
class HeadOptionTests(unittest.TestCase):
    def test_head_absent_uses_repo_head(self) -> None:
        """不带 --head：区间终点是参考仓库 HEAD（= 基线 → 无漂移）。"""
        report, _ = run_main(["--source", "pi"])
        head = git(PI_REPO, "rev-parse", "HEAD")

        rows = table_rows(report)
        self.assertIn("本地 HEAD", rows, f"报告缺少「本地 HEAD」行：\n{report}")
        self.assertTrue(
            rows["本地 HEAD"].startswith(f"`{head[:7]}`"),
            f"预期终点为 HEAD {head[:7]}，实际行：{rows['本地 HEAD']}",
        )
        self.assertIn("**无漂移**", report)

    def test_head_given_uses_that_ref(self) -> None:
        """带 --head v1.8.0：区间终点是该 tag 指向的 commit，且不再是「无漂移」。"""
        report, _ = run_main(["--source", "pi", "--head", "v1.8.0"])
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


if __name__ == "__main__":
    unittest.main()
