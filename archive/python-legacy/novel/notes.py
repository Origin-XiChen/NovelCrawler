# -*- coding: utf-8 -*-
"""阅读书签与划词笔记(持久化到数据目录 notes.json)。

结构:
{
  "<book_key>": {
    "book": "书名",                 # 展示用书名(可选)
    "mode": "file|online|epub",     # 打开方式(可选,用于书签跳回阅读器)
    "bookmarks": [
      {"ch": 3, "scroll": 0.42, "name": "自定义名称", "chapter": "第三章",
       "ts": 1700000000}
    ],
    "notes": [
      {"id": "<uuid>", "ch": 3, "text": "我的批注", "quote": "原文摘录", "ts": 1700000000}
    ]
  }
}
兼容旧数据:bookmarks 里如果是纯章节号(int),读取时自动升级为对象。
book_key 用书名/文件路径/URL(阅读器按文件/书名存取)。
"""
from __future__ import annotations

import json
import os
import threading
import time
import uuid

from .paths import NOTES_PATH

_lock = threading.Lock()


def _load() -> dict:
    try:
        with open(NOTES_PATH, encoding="utf-8") as f:
            data = json.load(f)
        return data if isinstance(data, dict) else {}
    except (OSError, ValueError):
        return {}


def _save(data: dict) -> None:
    os.makedirs(os.path.dirname(NOTES_PATH) or ".", exist_ok=True)
    tmp = NOTES_PATH + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(data, f, ensure_ascii=False, indent=1)
    os.replace(tmp, NOTES_PATH)


def _norm_mark(item) -> dict | None:
    """把旧版纯章节号 / 新对象统一成书签对象。"""
    if isinstance(item, bool):
        return None
    if isinstance(item, int):
        return {"ch": item, "scroll": 0.0, "name": "", "chapter": "", "ts": 0}
    if isinstance(item, dict):
        try:
            ch = int(item.get("ch", 0))
        except (TypeError, ValueError):
            return None
        if ch <= 0:
            return None
        try:
            scroll = max(0.0, min(1.0, float(item.get("scroll", 0) or 0)))
        except (TypeError, ValueError):
            scroll = 0.0
        return {
            "ch": ch,
            "scroll": scroll,
            "name": str(item.get("name") or "")[:80],
            "chapter": str(item.get("chapter") or "")[:200],
            "ts": int(item.get("ts") or 0),
        }
    return None


def _norm_record(rec: dict) -> dict:
    marks: list[dict] = []
    seen: set[int] = set()
    for item in rec.get("bookmarks") or []:
        mark = _norm_mark(item)
        if mark and mark["ch"] not in seen:
            seen.add(mark["ch"])
            marks.append(mark)
    marks.sort(key=lambda m: m["ch"])
    notes = [n for n in (rec.get("notes") or []) if isinstance(n, dict)]
    return {
        "book": str(rec.get("book") or ""),
        "mode": str(rec.get("mode") or ""),
        "bookmarks": [m["ch"] for m in marks],
        "marks": marks,
        "notes": notes,
    }


def get_book(key: str) -> dict:
    """返回某本书的 {bookmarks(章节号), marks(完整书签), notes}。"""
    data = _load()
    rec = data.get(key) or {}
    return _norm_record(rec if isinstance(rec, dict) else {})


def _update(key: str, mutator) -> dict:
    with _lock:
        data = _load()
        rec = data.get(key)
        if not isinstance(rec, dict):
            rec = {"bookmarks": [], "notes": []}
            data[key] = rec
        result = mutator(rec)
        _save(data)
        return result


def bookmark_toggle(
    key: str,
    ch: int,
    *,
    scroll: float = 0.0,
    name: str = "",
    chapter: str = "",
    book: str = "",
    mode: str = "",
) -> dict:
    """切换章节书签,返回最新 {bookmarks, marks, bookmarked}。"""
    ch = int(ch)

    def _mutate(rec: dict) -> dict:
        current = _norm_record(rec)
        marks = current["marks"]
        exists = any(m["ch"] == ch for m in marks)
        if exists:
            marks = [m for m in marks if m["ch"] != ch]
            bookmarked = False
        else:
            marks.append({
                "ch": ch,
                "scroll": max(0.0, min(1.0, float(scroll or 0))),
                "name": (name or "").strip()[:80],
                "chapter": (chapter or "").strip()[:200],
                "ts": int(time.time()),
            })
            marks.sort(key=lambda m: m["ch"])
            bookmarked = True
        rec["bookmarks"] = marks
        rec.setdefault("notes", current["notes"])
        if book:
            rec["book"] = str(book)[:200]
        if mode:
            rec["mode"] = str(mode)[:20]
        return {
            "bookmarks": [m["ch"] for m in marks],
            "marks": marks,
            "bookmarked": bookmarked,
        }

    return _update(key, _mutate)


def bookmark_rename(key: str, ch: int, name: str) -> dict:
    """修改书签名称,返回最新书签数据。"""
    ch = int(ch)

    def _mutate(rec: dict) -> dict:
        current = _norm_record(rec)
        marks = current["marks"]
        for mark in marks:
            if mark["ch"] == ch:
                mark["name"] = (name or "").strip()[:80]
        rec["bookmarks"] = marks
        rec.setdefault("notes", current["notes"])
        return {"bookmarks": [m["ch"] for m in marks], "marks": marks}

    return _update(key, _mutate)


def bookmark_del(key: str, ch: int) -> dict:
    """删除指定章节书签。"""
    ch = int(ch)

    def _mutate(rec: dict) -> dict:
        current = _norm_record(rec)
        marks = [m for m in current["marks"] if m["ch"] != ch]
        rec["bookmarks"] = marks
        rec.setdefault("notes", current["notes"])
        return {"bookmarks": [m["ch"] for m in marks], "marks": marks}

    return _update(key, _mutate)


def bookmarks_all(limit: int = 60) -> list[dict]:
    """汇总所有书的书签,按加入时间倒序,供首页展示。"""
    data = _load()
    rows: list[dict] = []
    for key, rec in data.items():
        if not isinstance(rec, dict):
            continue
        current = _norm_record(rec)
        for mark in current["marks"]:
            rows.append({
                "key": key,
                "book": current["book"],
                "mode": current["mode"],
                "ch": mark["ch"],
                "scroll": mark["scroll"],
                "name": mark["name"],
                "chapter": mark["chapter"],
                "ts": mark["ts"],
            })
    rows.sort(key=lambda r: (r["ts"] or 0, r["ch"]), reverse=True)
    return rows[: max(1, int(limit))]


def note_add(key: str, ch: int, text: str, quote: str = "") -> dict:
    """新增笔记,返回最新笔记列表。"""
    note = {
        "id": uuid.uuid4().hex[:12],
        "ch": int(ch),
        "text": (text or "").strip()[:2000],
        "quote": (quote or "").strip()[:500],
        "ts": int(time.time()),
    }

    def _mutate(rec: dict) -> dict:
        rec.setdefault("notes", []).append(note)
        return rec["notes"]

    return _update(key, _mutate)


def note_del(key: str, note_id: str) -> dict:
    """删除笔记,返回最新笔记列表。"""

    def _mutate(rec: dict) -> dict:
        rec["notes"] = [n for n in rec.get("notes", []) if n.get("id") != note_id]
        return rec["notes"]

    return _update(key, _mutate)
