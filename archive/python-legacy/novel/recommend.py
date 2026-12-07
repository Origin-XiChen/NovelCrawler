# -*- coding: utf-8 -*-
"""书籍推荐:网文按书源首页栏目分类,轻小说来自 OPDS 文库。

网文:复用书源首页(book_href_pattern),按页面栏目标题(h2/h3 等)里的
      题材关键词归类;没有栏目标题的书归入「网文」。
轻小说:OPDS(https://opds.wol.moe/zh_CN)的最近更新 / 排行榜 / 完本等列表。

两种数据都在后台线程抓取并缓存,接口立即返回 running 快照,前端轮询。
"""
from __future__ import annotations

import re
import threading
import time
from concurrent.futures import ThreadPoolExecutor, as_completed
from urllib.parse import urljoin

from bs4 import BeautifulSoup, Tag

WEB_TTL = 30 * 60
LIGHT_TTL = 20 * 60
PER_GENRE = 24
MAX_WEB_ITEMS = 180

# 栏目标题关键词 → 展示分类(按顺序匹配,先长后短)
GENRES: list[tuple[str, tuple[str, ...]]] = [
    ("玄幻", ("玄幻",)),
    ("奇幻", ("奇幻", "魔幻")),
    ("仙侠", ("仙侠", "修真")),
    ("武侠", ("武侠",)),
    ("都市", ("都市", "现代")),
    ("历史", ("历史", "穿越")),
    ("军事", ("军事", "战争")),
    ("科幻", ("科幻", "末世")),
    ("游戏", ("游戏", "网游", "竞技")),
    ("悬疑", ("悬疑", "推理", "侦探", "灵异")),
    ("言情", ("言情", "爱情", "青春")),
    ("文学", ("文学", "名著")),
]
GENRE_KEYS = tuple(label for label, _ in GENRES)

LIGHT_LISTS: list[dict] = [
    {"key": "recent", "name": "最近更新", "url": "https://opds.wol.moe/zh_CN/lastUpdate.xml"},
    {"key": "all_visit", "name": "总排行", "url": "https://opds.wol.moe/zh_CN/allVisit.xml"},
    {"key": "month_visit", "name": "月排行", "url": "https://opds.wol.moe/zh_CN/monthVisit.xml"},
    {"key": "week_visit", "name": "周排行", "url": "https://opds.wol.moe/zh_CN/weekVisit.xml"},
    {"key": "day_visit", "name": "日排行", "url": "https://opds.wol.moe/zh_CN/dayVisit.xml"},
    {"key": "anime", "name": "已动画化", "url": "https://opds.wol.moe/zh_CN/anime.xml"},
    {"key": "new", "name": "最新入库", "url": "https://opds.wol.moe/zh_CN/postDate.xml"},
    {"key": "full", "name": "完本小说", "url": "https://opds.wol.moe/zh_CN/fullFlag.xml"},
    {"key": "good", "name": "收藏榜", "url": "https://opds.wol.moe/zh_CN/goodNum.xml"},
    {"key": "size", "name": "字数榜", "url": "https://opds.wol.moe/zh_CN/size.xml"},
]
LIGHT_MAP = {item["key"]: item for item in LIGHT_LISTS}

_web_lock = threading.RLock()
_web_state: dict = {
    "running": False,
    "items": [],
    "updated": 0.0,
    "attempt": 0.0,
    "error": "",
    "sources": [],
}

_light_lock = threading.RLock()
_light_states: dict[str, dict] = {}


def _genre_of(text: str) -> str:
    for label, words in GENRES:
        if any(word in text for word in words):
            return label
    return ""


def _tag_genre(element: Tag) -> str:
    """识别书链接旁形如 [玄幻魔法] 的题材标记。"""
    classes = " ".join(element.get("class") or []).lower()
    text = element.get_text(" ", strip=True)
    if text.startswith("[") or any(key in classes for key in ("lei", "cat", "tag", "sort")):
        return _genre_of(text)
    return ""


def _genre_near(anchor: Tag) -> str:
    """从书链接附近提取题材标签,兼容 [玄幻魔法] 这类站点标记。"""
    sibling = anchor.find_next_sibling()
    for _ in range(3):
        if sibling is None:
            break
        found = _tag_genre(sibling)
        if found:
            return found
        sibling = sibling.find_next_sibling()

    sibling = anchor.find_previous_sibling()
    for _ in range(3):
        if sibling is None:
            break
        found = _tag_genre(sibling)
        if found:
            return found
        sibling = sibling.find_previous_sibling()

    node = anchor.parent
    for _ in range(2):
        if node is None:
            break
        text = node.get_text(" ", strip=True)
        match = re.search(r"\[([^\]]{2,12})\]", text)
        if match:
            found = _genre_of(match.group(1))
            if found:
                return found
        node = node.parent
    return ""


def _anchor_items(node: Tag, regex: re.Pattern, base: str) -> list[dict]:
    """从节点里提取书链接,返回 [{title, url, cover, genre}]。"""
    out: list[dict] = []
    seen: set[str] = set()
    for anchor in node.find_all("a", href=True):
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
        img = anchor.find("img")
        cover = ""
        if img is not None:
            src = (img.get("src") or img.get("data-src") or img.get("data-original") or "").strip()
            cover = urljoin(base + "/", src) if src else ""
        out.append({
            "title": title,
            "url": url,
            "cover": cover,
            "genre": _genre_near(anchor),
        })
    return out


def _parse_homepage(src: dict, fetcher) -> tuple[list[dict], dict]:
    name = src.get("name") or ""
    base = (src.get("base") or "").rstrip("/")
    report = {"name": name, "ok": False, "count": 0, "error": ""}
    if not base:
        report["error"] = "缺少站点地址"
        return [], report

    try:
        html = fetcher.fetch(
            base + "/",
            encoding=src.get("charset") or None,
            verify=bool(src.get("verify_ssl", True)),
        )
    except Exception as exc:  # noqa: BLE001
        report["error"] = str(exc)[:120]
        return [], report

    pattern = src.get("book_href_pattern") or r"/book/\d+"
    try:
        regex = re.compile(pattern)
    except re.error:
        regex = re.compile(r"/book/\d+")

    soup = BeautifulSoup(html, "lxml")
    items: list[dict] = []
    seen: set[str] = set()
    per_genre: dict[str, int] = {}

    def push(book: dict, genre: str) -> None:
        if len(items) >= MAX_WEB_ITEMS:
            return
        if book["url"] in seen:
            return
        if per_genre.get(genre, 0) >= PER_GENRE:
            return
        seen.add(book["url"])
        per_genre[genre] = per_genre.get(genre, 0) + 1
        items.append({
            "title": book["title"],
            "url": book["url"],
            "source": name,
            "base": base,
            "cover": book["cover"],
            "genre": genre,
        })

    # 1) 按首页栏目标题归类(h2/h3 下面的书)
    for heading in soup.find_all(re.compile(r"^h[1-5]$")):
        label = _genre_of(heading.get_text(" ", strip=True))
        if not label:
            continue
        # 最近的、书链数量合理的父容器
        node = heading.parent
        container: Tag | None = None
        for _ in range(4):
            if node is None:
                break
            count = len(_anchor_items(node, regex, base))
            if 1 <= count <= 80:
                container = node
                break
            node = node.parent
        if container is not None:
            for book in _anchor_items(container, regex, base):
                push(book, label)
        # 标题后面的兄弟节点(到下一个标题为止)
        for sibling in heading.next_siblings:
            if not isinstance(sibling, Tag):
                continue
            if sibling.name in ("h1", "h2", "h3", "h4", "h5"):
                break
            for book in _anchor_items(sibling, regex, base):
                push(book, label)

    # 2) 没有栏目信息的书按链接旁的题材标签归类,再退回「网文」
    for book in _anchor_items(soup, regex, base):
        push(book, book.get("genre") or "网文")

    report["ok"] = True
    report["count"] = len(items)
    return items, report


def _discover_fallback() -> list[dict]:
    """书源首页全部失败时,退回首页「新书发现」的缓存。"""
    try:
        from . import discover
        snap = discover.snapshot()
    except Exception:  # noqa: BLE001
        return []
    return [
        {
            "title": item.get("title", ""),
            "url": item.get("url", ""),
            "source": item.get("source", ""),
            "base": item.get("base", ""),
            "cover": item.get("cover", ""),
            "genre": "网文",
        }
        for item in snap.get("items") or []
        if item.get("title") and item.get("url")
    ]


def _run_web() -> None:
    try:
        from .config import load_all_sources
        from .fetcher import Fetcher

        sources = [
            s for s in load_all_sources()
            if s.get("enabled", True) and (s.get("base") or "").strip()
        ]
        fetcher = Fetcher(min_delay=0.1, max_delay=0.4, max_retries=1)
        items: list[dict] = []
        reports: list[dict] = []
        seen: set[str] = set()

        with ThreadPoolExecutor(max_workers=4) as pool:
            futures = {pool.submit(_parse_homepage, s, fetcher): s for s in sources}
            for future in as_completed(futures):
                try:
                    got, report = future.result()
                except Exception as exc:  # noqa: BLE001
                    got, report = [], {"name": "", "ok": False, "count": 0, "error": str(exc)[:120]}
                reports.append(report)
                for item in got:
                    if item["url"] in seen:
                        continue
                    seen.add(item["url"])
                    items.append(item)
                    if len(items) >= MAX_WEB_ITEMS:
                        break

        if not items:
            items = _discover_fallback()
        reports.sort(key=lambda r: (not r.get("ok"), -(r.get("count") or 0)))
        with _web_lock:
            _web_state.update({
                "running": False,
                "items": items,
                "sources": reports,
                "updated": time.time(),
                "error": "" if items else "暂时没有抓到推荐,请稍后重试",
            })
    except Exception as exc:  # noqa: BLE001
        with _web_lock:
            _web_state.update({
                "running": False,
                "error": str(exc)[:160],
            })


def web_refresh_async() -> None:
    with _web_lock:
        if _web_state.get("running"):
            return
        _web_state["running"] = True
        _web_state["attempt"] = time.time()
        _web_state["error"] = ""
    threading.Thread(target=_run_web, daemon=True).start()


def web_snapshot(refresh: bool = False) -> dict:
    """返回网文推荐快照;过期或为空时自动后台刷新。"""
    with _web_lock:
        data = {
            "running": _web_state["running"],
            "items": list(_web_state["items"]),
            "sources": list(_web_state["sources"]),
            "updated": _web_state["updated"],
            "error": _web_state["error"],
        }
        now = time.time()
        stale = bool(_web_state["updated"]) and (now - float(_web_state["updated"])) > WEB_TTL
        empty = not data["items"]
        # 失败后至少间隔 60 秒再自动重试,避免前端轮询反复打站点
        retry_ok = (now - float(_web_state.get("attempt") or 0)) >= 60
        running = data["running"]

    if refresh or ((stale or (empty and retry_ok)) and not running):
        web_refresh_async()
        with _web_lock:
            data["running"] = _web_state["running"]

    counts: dict[str, int] = {}
    for item in data["items"]:
        counts[item.get("genre") or "网文"] = counts.get(item.get("genre") or "网文", 0) + 1
    genres = [
        {"key": label, "name": label, "count": counts[label]}
        for label in GENRE_KEYS
        if counts.get(label)
    ]
    if counts.get("网文"):
        genres.append({"key": "网文", "name": "未分类", "count": counts["网文"]})
    data["genres"] = [{"key": "全部", "name": "全部", "count": len(data["items"])}] + genres
    return data


# ---------------- 轻小说:OPDS ----------------

def _light_state(key: str) -> dict:
    with _light_lock:
        state = _light_states.get(key)
        if state is None:
            state = {
                "running": False,
                "items": [],
                "updated": 0.0,
                "attempt": 0.0,
                "error": "",
            }
            _light_states[key] = state
        return state


def _run_light(key: str) -> None:
    meta = LIGHT_MAP[key]
    try:
        from .opds import fetch, parse_catalog, resolve_absolute
        from .paths import OPDS_COOKIES_PATH

        text = fetch(meta["url"], timeout=45, cookie_path=OPDS_COOKIES_PATH)
        entries = parse_catalog(text)
        items: list[dict] = []
        seen: set[str] = set()
        for entry in entries:
            if entry.get("is_nav"):
                continue
            title = (entry.get("title") or "").strip()
            epub = resolve_absolute(entry.get("epub") or "", meta["url"])
            href = resolve_absolute(entry.get("href") or "", meta["url"])
            url = epub or href
            if not title or not url or url in seen:
                continue
            seen.add(url)
            items.append({
                "title": title,
                "url": url,
                "epub": epub,
                "href": href,
                "cover": resolve_absolute(entry.get("cover") or "", meta["url"]),
                "desc": entry.get("desc") or "",
                "source": "轻小说文库",
                "category": "轻小说",
                "list": key,
            })
        with _light_lock:
            _light_state(key).update({
                "running": False,
                "items": items,
                "updated": time.time(),
                "error": "" if items else "该列表暂时没有内容",
            })
    except Exception as exc:  # noqa: BLE001
        with _light_lock:
            _light_state(key).update({
                "running": False,
                "error": str(exc)[:160],
            })


def light_refresh_async(key: str) -> None:
    if key not in LIGHT_MAP:
        key = "recent"
    with _light_lock:
        state = _light_state(key)
        if state.get("running"):
            return
        state["running"] = True
        state["attempt"] = time.time()
        state["error"] = ""
    threading.Thread(target=_run_light, args=(key,), daemon=True).start()


def light_snapshot(key: str = "recent", refresh: bool = False) -> dict:
    if key not in LIGHT_MAP:
        key = "recent"
    with _light_lock:
        state = _light_state(key)
        data = {
            "key": key,
            "running": state["running"],
            "items": list(state["items"]),
            "updated": state["updated"],
            "error": state["error"],
            "lists": [{"key": item["key"], "name": item["name"]} for item in LIGHT_LISTS],
        }
        now = time.time()
        stale = bool(state["updated"]) and (now - float(state["updated"])) > LIGHT_TTL
        empty = not data["items"]
        retry_ok = (now - float(state.get("attempt") or 0)) >= 60
        running = data["running"]

    if refresh or ((stale or (empty and retry_ok)) and not running):
        light_refresh_async(key)
        with _light_lock:
            data["running"] = _light_states[key]["running"]
    return data
