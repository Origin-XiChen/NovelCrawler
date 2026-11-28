#!/usr/bin/env python3
"""从 gui_server.py 的 do_GET/do_POST if 链生成路由清单。

只做静态解析，不启动服务。输出 m2/routes.json 与 m2/routes.md。
路由可能带分支（例如按 startswith 分派到不同 handler），清单保留行号便于对照。
"""
from __future__ import annotations

import json
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
SOURCE = ROOT / "gui_server.py"
OUT_DIR = Path(__file__).resolve().parent

ROUTE_RE = re.compile(
    r'(?P<target>parsed\.path|path)\s*(?P<op>==|in|\.startswith)\s*'
    r'(?P<value>"[^"]*"|\([^)]*\))'
)
HANDLER_RE = re.compile(r"return\s+self\.(_[A-Za-z0-9_]+)\s*\(")


def _find_block(lines: list[str], name: str) -> tuple[int, int]:
    start = next(i for i, line in enumerate(lines) if re.match(rf"\s*def {name}\(", line))
    indent = len(lines[start]) - len(lines[start].lstrip())
    end = len(lines)
    for i in range(start + 1, len(lines)):
        line = lines[i]
        if not line.strip() or line.lstrip().startswith("#"):
            continue
        current = len(line) - len(line.lstrip())
        if current <= indent and not line.lstrip().startswith(")"):
            end = i
            break
    return start, end


def _values(raw: str) -> list[str]:
    if raw.startswith("("):
        return re.findall(r'"([^"]*)"', raw)
    return [raw.strip('"')]


def _route_entries(method: str, lines: list[str], start: int, end: int) -> list[dict]:
    entries: list[dict] = []
    seen: set[tuple[str, str, str]] = set()
    for i in range(start, end):
        line = lines[i]
        match = ROUTE_RE.search(line)
        if not match:
            continue
        handler = ""
        same = HANDLER_RE.search(line)
        if same:
            handler = same.group(1)
        else:
            for j in range(i + 1, min(end, i + 5)):
                found = HANDLER_RE.search(lines[j])
                if found:
                    handler = found.group(1)
                    break
        for value in _values(match.group("value")):
            key = (method, match.group("op"), value)
            if key in seen:
                continue
            seen.add(key)
            entries.append(
                {
                    "method": method,
                    "op": match.group("op"),
                    "route": value,
                    "handler": handler,
                    "line": i + 1,
                }
            )
    return entries


def main() -> None:
    lines = SOURCE.read_text(encoding="utf-8").splitlines()
    get_start, get_end = _find_block(lines, "_do_get")
    post_start, post_end = _find_block(lines, "_do_post")
    entries = _route_entries("GET", lines, get_start, get_end)
    entries += _route_entries("POST", lines, post_start, post_end)

    OUT_DIR.mkdir(parents=True, exist_ok=True)
    (OUT_DIR / "routes.json").write_text(
        json.dumps(entries, ensure_ascii=False, indent=2), encoding="utf-8"
    )

    rows = ["# Python 后端路由清单", "", f"来源：`gui_server.py`（{len(entries)} 条匹配）", ""]
    for method in ("GET", "POST"):
        rows.append(f"## {method}")
        rows.append("")
        rows.append("| 行号 | 匹配 | 路由 | 处理器 |")
        rows.append("| ---: | --- | --- | --- |")
        for entry in entries:
            if entry["method"] != method:
                continue
            route = entry["route"] or "(空)"
            op = {"==": "=", "in": "in", ".startswith": "prefix"}[entry["op"]]
            rows.append(
                f"| {entry['line']} | {op} | `{route}` | `{entry['handler'] or '-'}` |"
            )
        rows.append("")

    (OUT_DIR / "routes.md").write_text("\n".join(rows), encoding="utf-8")
    print(f"routes: {len(entries)} -> {OUT_DIR / 'routes.json'}")


if __name__ == "__main__":
    main()