#!/usr/bin/env python3
"""对比 Python 基线（python.json）与 C# 快照（csharp.json）的契约差异。

用法：
  python compare_contracts.py --python m2/out/python.json --csharp m2/out/csharp.json
退出码 0 表示完全一致；1 表示存在差异（打印差异路径）。
"""
from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path


def walk(left, right, path: str, diffs: list[str], limit: int) -> None:
    if len(diffs) >= limit:
        return
    if type(left) is not type(right) and not (
        isinstance(left, (int, float)) and isinstance(right, (int, float))
    ):
        diffs.append(f"{path}: type {type(left).__name__} != {type(right).__name__}")
        return
    if isinstance(left, dict):
        missing = left.keys() - right.keys()
        extra = right.keys() - left.keys()
        for key in sorted(missing):
            diffs.append(f"{path}.{key}: missing in csharp (python={short(left[key])})")
        for key in sorted(extra):
            diffs.append(f"{path}.{key}: extra in csharp (csharp={short(right[key])})")
        for key in left.keys() & right.keys():
            walk(left[key], right[key], f"{path}.{key}", diffs, limit)
        return
    if isinstance(left, list):
        if len(left) != len(right):
            diffs.append(f"{path}: length {len(left)} != {len(right)}")
        for index, (a, b) in enumerate(zip(left, right)):
            walk(a, b, f"{path}[{index}]", diffs, limit)
        return
    if left != right:
        diffs.append(f"{path}: {short(left)} != {short(right)}")


def short(value) -> str:
    text = json.dumps(value, ensure_ascii=False)
    return text if len(text) <= 120 else text[:117] + "..."


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--python", type=Path, required=True)
    parser.add_argument("--csharp", type=Path, required=True)
    parser.add_argument("--limit", type=int, default=80)
    args = parser.parse_args()

    py = json.loads(args.python.read_text(encoding="utf-8"))
    cs = json.loads(args.csharp.read_text(encoding="utf-8"))

    py_scenarios = {item["scenario"]: item for item in py.get("scenarios", [])}
    cs_scenarios = {item["scenario"]: item for item in cs.get("scenarios", [])}

    total = 0
    for name in py_scenarios:
        if name not in cs_scenarios:
            print(f"[{name}] missing in csharp")
            total += 1
            continue
        diffs: list[str] = []
        walk(py_scenarios[name], cs_scenarios[name], name, diffs, args.limit)
        if diffs:
            total += len(diffs)
            print(f"[{name}] {len(diffs)} diff(s):")
            for line in diffs[: args.limit]:
                print("  " + line)
        else:
            print(f"[{name}] OK")

    for name in cs_scenarios.keys() - py_scenarios.keys():
        print(f"[{name}] only in csharp")
        total += 1

    print(f"\n{'MATCH' if total == 0 else f'{total} diff(s)'}")
    return 0 if total == 0 else 1


if __name__ == "__main__":
    sys.exit(main())