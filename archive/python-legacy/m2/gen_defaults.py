#!/usr/bin/env python3
"""导出 Python 侧内置书源、默认设置与 Cimoc 漫画规则，供 C# 后端作为内置资源加载。

每次 Python `DEFAULT_SOURCES` / `DEFAULT_SETTINGS` / `comic_cimoc.RULES` 变更后重跑本脚本。
"""
from __future__ import annotations

import json
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT))

from novel.comic_cimoc import RULES  # noqa: E402
from novel.config import DEFAULT_SETTINGS, DEFAULT_SOURCES  # noqa: E402

RESOURCES = Path(__file__).resolve().parents[1] / "NovelCrawler.Backend" / "Resources"
OUT = RESOURCES / "defaults.json"
COMIC_OUT = RESOURCES / "comic_rules.json"


def main() -> None:
    payload = {"sources": DEFAULT_SOURCES, "settings": DEFAULT_SETTINGS}
    OUT.parent.mkdir(parents=True, exist_ok=True)
    OUT.write_text(json.dumps(payload, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(f"defaults: {len(DEFAULT_SOURCES)} sources, {len(DEFAULT_SETTINGS)} settings -> {OUT}")
    COMIC_OUT.write_text(json.dumps(RULES, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(f"comic rules: {len(RULES)} rules -> {COMIC_OUT}")


if __name__ == "__main__":
    main()