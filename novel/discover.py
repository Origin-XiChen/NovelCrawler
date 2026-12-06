# -*- coding: utf-8 -*-
"""新书发现:从已启用书源的首页抓取书籍链接,聚合为首页推荐。

纯规则复用(book_href_pattern),不做登录/搜索,速度较快;
结果在内存里缓存 30 分钟,刷新不阻塞请求(后台线程 + 前端轮询)。

返回结构:
{
  "running": false,
  "items": [{"title": "", "url": "", "source": "", "base": "", "cover": ""}],
  "sources": [{"name": "", "ok": true, "count": 3, "error": ""}],
  "updated": 1700000000,
  "error": ""
}
"""
from __future__ import annotations

import re
import threading
import time
from concurrent.futures import ThreadPoolExecutor, as_completed
from urllib.parse import urljoin

from bs4 import BeautifulSoup

STATE_TTL = 30 * 60  # 30 分钟
PER_SOURCE = 8
MAX_ITEMS = 48

_lock = threading.RLock()
_state: dict = {
    "running": False,
    "items": [],
    "sources": [],
    "updated": 0.0,
    "error": "",
}


def snapshot() -> dict:
    """返回当前推荐快照;过期或为空时自动触发后台刷新。"""
    with _lock:
        data = dict(_state)
        stale = (time.time() - float(_state.get("updated") or 0)) > STATE_TTL
        empty = not _state.get("items")
    if (stale or empty) and not data.get("running"):
        refresh_async()
        with _lock:
            data = dict(_state)
    return data


def refresh_async() -> None:
    """启动后台刷新;已有任务在跑时直接忽略。"""
    with _lock:
        if _state.get("running"):
            return
        _state["running"] = True
        _state["error"] = ""
    threading.Thread(target=_run, daemon=True).start()


def _cover_of(anchor) -> str:
    img = anchor.find("img")
    if img is None:
        return ""
    src = (img.get("src") or img.get("data-src") or img.get("data-original") or "").strip()
    return src


def _parse_source(src: dict, fetcher) -> tuple[list[dict], dict]:
    name = src.get("name") or ""
    base = (src.get("base") or "").rstrip("/")
    if not base:
        return [], {"name": name, "ok": False, "count": 0, "error": "缺少站点地址"}
    try:
        html = fetcher.fetch(
            base + "/",
            encoding=src.get("charset") or None,
            verify=bool(src.get("verify_ssl", True)),
        )
    except Exception as exc:  # noqa: BLE001
        return [], {"name": name, "ok": False, "count": 0, "error": str(exc)[:120]}

    pattern = src.get("book_href_pattern") or r"/book/\d+"
    try:
        regex = re.compile(pattern)
    except re.error:
        regex = re.compile(r"/book/\d+")

    soup = BeautifulSoup(html, "lxml")
    items: list[dict] = []
    seen: set[str] = set()
    for anchor in soup.find_all("a", href=True):
        href = anchor.get("href") or ""
        if not regex.search(href):
            continue
        title = (anchor.get_text(" ", strip=True) or anchor.get("title") or "").strip()
        if not (2 <= len(title) <= 60):
            continue
        url = urljoin(base + "/", href)
        if url in seen:
            continue
        seen.add(url)
        cover = _cover_of(anchor)
        items.append({
            "title": title,
            "url": url,
            "source": name,
            "base": base,
            "cover": urljoin(base + "/", cover) if cover else "",
        })
        if len(items) >= PER_SOURCE:
            break
    return items, {"name": name, "ok": True, "count": len(items), "error": ""}


def _run() -> None:
    try:
        from .config import load_all_sources
        from .fetcher import Fetcher

        sources = [
            s for s in load_all_sources()
            if s.get("enabled", True) and (s.get("base") or "").strip()
        ]
        fetcher = Fetcher(min_delay=0.2, max_delay=0.8, max_retries=1)
        items: list[dict] = []
        reports: list[dict] = []
        titles: set[str] = set()

        with ThreadPoolExecutor(max_workers=4) as pool:
            futures = {pool.submit(_parse_source, s, fetcher): s for s in sources}
            for future in as_completed(futures):
                try:
                    got, report = future.result()
                except Exception as exc:  # noqa: BLE001
                    got, report = [], {"name": "", "ok": False, "count": 0, "error": str(exc)[:120]}
                reports.append(report)
                for item in got:
                    key = item["title"]
                    if key in titles:
                        continue
                    titles.add(key)
                    items.append(item)
                    if len(items) >= MAX_ITEMS:
                        break

        reports.sort(key=lambda r: (not r.get("ok"), -(r.get("count") or 0)))
        with _lock:
            _state.update({
                "running": False,
                "items": items,
                "sources": reports,
                "updated": time.time(),
                "error": "",
            })
    except Exception as exc:  # noqa: BLE001
        with _lock:
            _state.update({"running": False, "error": str(exc), "updated": time.time()})
