#!/usr/bin/env python3
"""导出 Python 侧内置书源与默认设置，供 C# 后端作为内置资源加载。

每次 Python `DEFAULT_SOURCES` / `DEFAULT_SETTINGS` 变更后重跑本脚本。
"""
from __future__ import annotations

import json
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT))

from novel.config import DEFAULT_SETTINGS, DEFAULT_SOURCES  # noqa: E402

OUT = Path(__file__).resolve().parents[1] / "NovelCrawler.Backend" / "Resources" / "defaults.json"


def main() -> None:
    payload = {"sources": DEFAULT_SOURCES, "settings": DEFAULT_SETTINGS}
    OUT.parent.mkdir(parents=True, exist_ok=True)
    OUT.write_text(json.dumps(payload, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(f"defaults: {len(DEFAULT_SOURCES)} sources, {len(DEFAULT_SETTINGS)} settings -> {OUT}")


if __name__ == "__main__":
    main()