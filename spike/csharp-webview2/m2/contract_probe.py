#!/usr/bin/env python3
"""第一切片 API 契约采集：同一份 fixture 分别跑 Python / C# 后端并录制可对比快照。

用法：
  python contract_probe.py --target python --out m2/out/python.json
  python contract_probe.py --target csharp --csharp-exe <ApiDev.exe> --out m2/out/csharp.json

每个场景独立复制一份 fixture、独立启动后端，避免写操作互相污染。
输出会归一化时间戳、临时路径、随机 id；用于 compare_contracts.py 做结构对比。
"""
from __future__ import annotations

import argparse
import base64
import hashlib
import json
import os
import re
import shutil
import socket
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request
import zipfile
from pathlib import Path
from typing import Any

ROOT = Path(__file__).resolve().parents[3]
M2 = Path(__file__).resolve().parent
OUT_DIR = M2 / "out"

sys.path.insert(0, str(M2))
from fixture_server import FixtureServer, search_sources, _JPEG as FIXTURE_JPEG  # noqa: E402

FIXTURE_BASE: str | None = None
SEARCH_KEYWORD = "星海"

DATA_FILES = ("config.json", "bookshelf.json", "reading_progress.json", "notes.json", "task_history.json")
TIME_KEYS = {"t", "added", "updated", "ts", "started", "_last_read"}
HEX_ID = re.compile(r"^[0-9a-f]{12}$")


def fixture(extra_sources: list[dict] | None = None, settings_patch: dict | None = None) -> dict[str, Any]:
    settings = {
        "proxy": "http://127.0.0.1:9",
        "delay": 0.5,
        "search_timeout": 12,
        "out_dir": "downloads",
        "verify_ssl": False,
        "lan_access": False,
        "https_enabled": False,
        "https_only": False,
        "clean_rules": [{"pattern": "广告", "replace": ""}],
        "manga_cdn_custom": ["cdn.example.test"],
        "pdf_quality": "eco",
        "tunnel_cmd": "",
        "tunnel_args": "",
        "tunnel_url_regex": "",
        "tunnel_autostart": False,
        "task_fab_pos": "bl",
        "task_fab_mode": "task",
        "task_panel_max": 77,
    }
    source = {
        "name": "测试源",
        "base": "https://example.test",
        "charset": "utf-8",
        "search": {"method": "GET", "path": "/search", "param": "q"},
        "search_interval": 3,
        "book_href_pattern": r"/book/\d+/",
        "chapter_href_pattern": r"/chapter/\d+/",
        "content_selector": "#content",
        "custom": True,
        "enabled": True,
    }
    shelf = [
        {
            "title": "演示书",
            "url": "https://example.test/book/1/",
            "source": "测试源",
            "cover": "",
            "added": 1700000000,
            "checked_chapters": 10,
            "have": 2,
        },
        {
            "title": "另一本",
            "url": "https://example.test/book/2/",
            "source": "经典书库",
            "cover": "https://img.test/2.jpg",
            "added": 1700000100,
        },
    ]
    progress = {
        "novel:演示书.txt": {
            "book": "novel:演示书.txt",
            "kind": "novel",
            "title": "演示书",
            "total": 4,
            "ch": 2,
            "chapterTitle": "第二章",
            "scroll": 0.5,
            "chapters": {"1": 1.0, "2": 0.5},
            "updated": 1700000000000,
        },
        "url:https://example.test/book/3/": {
            "book": "url:https://example.test/book/3/",
            "kind": "url",
            "title": "在线书",
            "total": 2,
            "ch": 2,
            "scroll": 1,
            "chapters": {"1": 1.0, "2": 1.0},
            "updated": 1700000001000,
        },
    }
    notes = {
        "演示书": {
            "bookmarks": [1, 3],
            "notes": [
                {
                    "id": "abc123def456",
                    "ch": 2,
                    "text": "批注内容",
                    "quote": "原文摘录",
                    "ts": 1700000000,
                }
            ],
        }
    }
    if settings_patch:
        settings.update(settings_patch)
    sources = [source, *(extra_sources or [])]
    return {
        "config.json": {
            "sources": sources,
            "source_states": {"经典书库": False},
            "settings": settings,
        },
        "bookshelf.json": shelf,
        "reading_progress.json": progress,
        "notes.json": notes,
        "downloads/novel/.keep": "",
        "downloads/comic/.keep": "",
    }


def seed(target: Path, extra_sources: list[dict] | None = None, settings_patch: dict | None = None) -> None:
    target.mkdir(parents=True, exist_ok=True)
    for name, payload in fixture(extra_sources, settings_patch).items():
        path = target / name
        path.parent.mkdir(parents=True, exist_ok=True)
        if isinstance(payload, str):
            path.write_text(payload, encoding="utf-8")
        else:
            path.write_text(
                json.dumps(payload, ensure_ascii=False, indent=2), encoding="utf-8"
            )


PNG_1PX = base64.b64decode(
    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="
)

_CONTAINER_XML = """<?xml version="1.0" encoding="UTF-8"?>
<container version="1.0" xmlns="urn:oasis:names:tc:opendocument:xmlns:container">
  <rootfiles>
    <rootfile full-path="OEBPS/content.opf" media-type="application/oebps-package+xml"/>
  </rootfiles>
</container>
"""

_OPF_XML = """<?xml version="1.0" encoding="UTF-8"?>
<package xmlns="http://www.idpf.org/2007/opf" version="3.0" unique-identifier="uid">
  <metadata xmlns:dc="http://purl.org/dc/elements/1.1/">
    <dc:title>封面测试</dc:title>
    <meta name="cover" content="cover-img"/>
  </metadata>
  <manifest>
    <item id="css" href="style.css" media-type="text/css"/>
    <item id="c1" href="chap1.xhtml" media-type="application/xhtml+xml"/>
    <item id="c2" href="chap2.xhtml" media-type="application/xhtml+xml"/>
    <item id="c3" href="chap3.xhtml" media-type="application/xhtml+xml"/>
    <item id="c4" href="chap4-gbk.xhtml" media-type="application/xhtml+xml"/>
    <item id="pic" href="images/pic.jpg" media-type="image/jpeg"/>
    <item id="cover-img" href="images/cover.png" media-type="image/png" properties="cover-image"/>
    <item id="au" href="media/a.mp3" media-type="audio/mpeg"/>
  </manifest>
  <spine>
    <itemref idref="c1"/>
    <itemref idref="c2"/>
    <itemref idref="c3"/>
    <itemref idref="c4"/>
  </spine>
</package>
"""

_NCX_XML = """<?xml version="1.0" encoding="UTF-8"?>
<ncx xmlns="http://www.daisy.org/z3986/2005/ncx/" version="2005-1">
  <navMap>
    <navPoint id="v1">
      <navLabel><text>第一卷 启航</text></navLabel>
      <content src="chap1.xhtml#top"/>
      <navPoint id="n1"><navLabel><text>第一章 初入星海</text></navLabel><content src="chap1.xhtml"/></navPoint>
      <navPoint id="n2"><navLabel><text>第二章 星潮</text></navLabel><content src="chap2.xhtml"/></navPoint>
    </navPoint>
    <navPoint id="v2">
      <navLabel><text>第二卷 尾声</text></navLabel>
      <content src="chap3.xhtml"/>
      <navPoint id="n3"><navLabel><text>第三章 归航</text></navLabel><content src="chap3.xhtml#end"/></navPoint>
      <navPoint id="n4"><navLabel><text>第四章 客从远方来</text></navLabel><content src="chap4-gbk.xhtml"/></navPoint>
    </navPoint>
  </navMap>
</ncx>
"""

_STYLE_CSS = """@import url("extra.css");
body { font: 16px/1.6 "MyFont", serif; color: #222; }
h1 { font-family: "Other", serif; }
.cover-bg { background-image: url("images/pic.jpg"); }
.remote { background: url(https://img.test/bg.png); }
.inline { background: url(data:image/png;base64,AAAA); }
"""

_CHAP1 = """<html>
<head>
<title>第一章 初入星海</title>
<link rel="stylesheet" href="style.css"/>
<style>
@import url("extra.css");
p { font-family: "宋体", serif; color: #333; }
h2 { background-image: url('images/pic.jpg'); }
</style>
</head>
<body onload="alert(1)">
<h2 id="top">第一章 初入星海</h2>
<p>星海很大，人很小。</p>
<img src="images/pic.jpg" class="inline"/>
<img src="https://img.test/remote.jpg"/>
<img alt="无源图"/>
<font face="宋体">旧式字体</font>
<audio src="media/a.mp3" controls=""></audio>
<video src="media/v.mp4"></video>
<source src="media/b.ogg"/>
<svg xmlns="http://www.w3.org/2000/svg"><image xlink:href="images/pic.jpg"/></svg>
</body>
</html>
"""

_CHAP2 = """<html><head><title>第二章 星潮</title></head>
<body>
<p><a href="chap1.xhtml#fn1">回看第一章</a></p>
<p><a href="#fn2">本页脚注</a></p>
<p><a href="chap3.xhtml">下一章</a></p>
<p><a href="javascript:alert(1)">坏链接</a></p>
<p><a href="notes.pdf">附件</a></p>
<p><a href="https://example.test/x.html">外链</a></p>
<div onclick="steal()">点击</div>
</body></html>
"""

_CHAP3 = """<html><body><h2>第三章 归航</h2><p>风平浪静。</p></body></html>
"""

_CHAP4 = """<html><head><title>第四章 客从远方来</title></head><body><p>江湖夜雨十年灯</p></body></html>
"""

_LEGACY_OPF_XML = """<?xml version="1.0" encoding="UTF-8"?>
<package xmlns="http://www.idpf.org/2007/opf" version="2.0" unique-identifier="uid">
  <metadata xmlns:dc="http://purl.org/dc/elements/1.1/"><dc:title>单文件旧版</dc:title></metadata>
  <manifest>
    <item id="chap" href="all.xhtml" media-type="application/xhtml+xml"/>
  </manifest>
  <spine><itemref idref="chap"/></spine>
</package>
"""

_LEGACY_XHTML = """<html><head><title>整本旧版</title></head><body>
<h2 id="c1">第一章 甲</h2><p>甲章正文。</p>
<h2 id="c2">第二章 乙</h2><p>乙章正文。</p>
</body></html>
"""


def _write_epub(path: Path, entries: list[tuple[str, bytes]]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    with zipfile.ZipFile(path, "w") as archive:
        for name, data in entries:
            info = zipfile.ZipInfo(name, date_time=(2026, 1, 1, 0, 0, 0))
            info.compress_type = zipfile.ZIP_STORED if name == "mimetype" else zipfile.ZIP_DEFLATED
            archive.writestr(info, data)


def seed_books(data_dir: Path) -> None:
    """S4 文件与阅读的确定性书库：TXT（含标记/无标记/空文件）、两种 EPUB、封面缓存、旧版根目录残留。"""
    fb = FIXTURE_BASE or "http://fixture.invalid"
    novel = data_dir / "downloads" / "novel"
    novel.mkdir(parents=True, exist_ok=True)
    star = (
        "《星海》\r\n"
        f"来源: 夹具源 | {fb}/book/1/\r\n"
        "\r\n"
        "== 头部标记 ==\r\n"
        "【章节】第1章\r\n"
        "== 初入星海 ==\r\n"
        "    第一段正文。\r\n"
        "广告：本章免费。\r\n"
        "    第二段正文。\r\n"
        "\r\n"
        "【章节】第2章\r\n"
        "== 星潮 ==\r\n"
        "第二章正文。\r\n"
        "【章节】第3章\r\n"
        "== 尾声 ==\r\n"
        "广告\r\n"
        "第三章正文。\r\n"
    )
    (novel / "星海[夹具源].txt").write_bytes(star.encode("utf-8"))
    (novel / "无标记.txt").write_bytes("第一段。\n\n第二段。\n".encode("utf-8"))
    (novel / "空文件.txt").write_bytes(b"")
    (novel / "另一本[测试源].txt").write_bytes("无章节内容。\n".encode("utf-8"))
    (data_dir / "downloads" / "旧版下载.txt").write_bytes(
        "【章节】第1章\n== 旧版章 ==\n旧版正文。\n".encode("utf-8")
    )
    covers = novel / ".covers"
    covers.mkdir(parents=True, exist_ok=True)
    key = hashlib.md5("星海[夹具源].txt".encode("utf-8")).hexdigest()
    (covers / f"{key}.jpg").write_bytes(FIXTURE_JPEG)

    _write_epub(
        novel / "封面测试.epub",
        [
            ("mimetype", b"application/epub+zip"),
            ("META-INF/container.xml", _CONTAINER_XML.encode("utf-8")),
            ("OEBPS/content.opf", _OPF_XML.encode("utf-8")),
            ("OEBPS/toc.ncx", _NCX_XML.encode("utf-8")),
            ("OEBPS/style.css", _STYLE_CSS.encode("utf-8")),
            ("OEBPS/chap1.xhtml", _CHAP1.encode("utf-8")),
            ("OEBPS/chap2.xhtml", _CHAP2.encode("utf-8")),
            ("OEBPS/chap3.xhtml", _CHAP3.encode("utf-8")),
            ("OEBPS/chap4-gbk.xhtml", _CHAP4.encode("gbk")),
            ("OEBPS/images/pic.jpg", FIXTURE_JPEG),
            ("OEBPS/images/cover.png", PNG_1PX),
            ("OEBPS/media/a.mp3", b"ID3\x04\x00\x00\x00\x00\x00\x00fixture-a"),
            ("OEBPS/media/b.ogg", b"OggS\x00\x02fixture-b"),
            ("OEBPS/media/v.mp4", b"\x00\x00\x00\x18ftypmp42fixture-v"),
        ],
    )
    _write_epub(
        novel / "单文件旧版.epub",
        [
            ("mimetype", b"application/epub+zip"),
            ("META-INF/container.xml", _CONTAINER_XML.replace(
                "OEBPS/content.opf", "OEBPS/book.opf").encode("utf-8")),
            ("OEBPS/book.opf", _LEGACY_OPF_XML.encode("utf-8")),
            ("OEBPS/all.xhtml", _LEGACY_XHTML.encode("utf-8")),
        ],
    )


def normalize(value: Any, data_dir: Path) -> Any:
    text = str(data_dir).replace("\\", "/")
    if isinstance(value, dict):
        out = {}
        is_error_source = value.get("status") == "error"
        epub_file = isinstance(value.get("file"), str) and value["file"].endswith(".epub")
        for key, item in value.items():
            if key in TIME_KEYS and isinstance(item, (int, float)) and item >= 1_000_000_000:
                out[key] = "<TIME>"
            elif key == "id" and isinstance(item, str) and HEX_ID.match(item):
                out[key] = "<ID>"
            elif key == "task_id" and isinstance(item, str) and item:
                out[key] = "<TID>"
            elif key == "size" and epub_file:
                # ZIP 容器头字节数取决于实现；正文按条目哈希在 artifacts 中比对
                out[key] = "<SIZE>"
            elif key == "error" and is_error_source and isinstance(item, str) and item:
                # Python requests 与 C# HttpClient 的异常文案不同，只比较"有错误"
                out[key] = "<ERR>"
            else:
                out[key] = normalize(item, data_dir)
        return out
    if isinstance(value, list):
        return [normalize(item, data_dir) for item in value]
    if isinstance(value, str):
        fixed = value.replace("\\", "/")
        if fixed == text or fixed.startswith(text + "/"):
            return "<DATA_DIR>" + fixed[len(text):]
        fixed = fixed.replace(text, "<DATA_DIR>")
        if FIXTURE_BASE:
            fixed = fixed.replace(FIXTURE_BASE, "<FIXTURE>")
        return fixed
    return value


def normalize_response(path: str, body: Any, data_dir: Path) -> Any:
    body = normalize(body, data_dir)
    if isinstance(body, dict) and path.startswith("/api/source_rule") and isinstance(body.get("text"), str):
        try:
            body["text"] = json.loads(body["text"])
            body["text_format"] = "json"
        except ValueError:
            pass
    return body


def request(base: str, method: str, path: str, payload: Any = None) -> dict[str, Any]:
    url = base.rstrip("/") + path
    data = None
    headers = {"Accept": "application/json"}
    if payload is not None:
        data = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        headers["Content-Type"] = "application/json; charset=utf-8"
    req = urllib.request.Request(url, data=data, method=method, headers=headers)
    try:
        with urllib.request.urlopen(req, timeout=60) as response:
            raw = response.read()
            status = response.status
            ctype = response.headers.get("Content-Type", "")
    except urllib.error.HTTPError as exc:
        raw = exc.read()
        status = exc.code
        ctype = exc.headers.get("Content-Type", "")
    if "json" in ctype:
        try:
            body: Any = json.loads(raw.decode("utf-8"))
        except ValueError:
            body = raw.decode("utf-8", "replace")
    else:
        body = raw.decode("utf-8", "replace")
    return {"status": status, "body": body}


def request_binary(base: str, method: str, path: str) -> dict[str, Any]:
    """二进制端点：记录状态/类型/缓存策略/字节哈希；JSON 错误体额外录制结构。"""
    url = base.rstrip("/") + path
    req = urllib.request.Request(url, method=method, headers={"Accept": "*/*"})
    try:
        with urllib.request.urlopen(req, timeout=60) as response:
            raw = response.read()
            status = response.status
            ctype = response.headers.get("Content-Type", "")
            cache = response.headers.get("Cache-Control", "")
    except urllib.error.HTTPError as exc:
        raw = exc.read()
        status = exc.code
        ctype = exc.headers.get("Content-Type", "")
        cache = exc.headers.get("Cache-Control", "")
    out: dict[str, Any] = {
        "status": status,
        "content_type": ctype,
        "cache_control": cache,
        "size": len(raw),
    }
    if "json" in ctype:
        try:
            out["body"] = json.loads(raw.decode("utf-8"))
        except ValueError:
            out["body"] = raw.decode("utf-8", "replace")
    else:
        out["sha256"] = _sha(raw)
    return out


SCENARIOS: list[dict[str, Any]] = [
    {
        "name": "reads",
        "requests": [
            ("GET", "/api/ping", None),
            ("GET", "/api/settings", None),
            ("GET", "/api/sources", None),
            ("GET", "/api/shelf", None),
            ("GET", "/api/reading_progress", None),
            (
                "GET",
                "/api/reading_progress?book="
                + urllib.parse.quote("novel:演示书.txt"),
                None,
            ),
            ("GET", "/api/notes?key=" + urllib.parse.quote("演示书"), None),
            ("GET", "/api/source_rule?name=" + urllib.parse.quote("经典书库"), None),
            ("GET", "/api/source_rule?name=missing", None),
            ("POST", "/api/sources", {}),
        ],
    },
    {
        "name": "settings",
        "requests": [
            (
                "POST",
                "/api/settings",
                {
                    "delay": "auto",
                    "search_timeout": 0,
                    "clean_rules": [],
                    "task_fab_pos": "tr",
                    "task_panel_max": 999,
                    "task_dl_concurrency": 9,
                    "pdf_quality": "bad",
                    "manga_cdn_custom": ["https://new.cdn.test/path?q=1", "bad/domain", "new.cdn.test"],
                },
            ),
            ("GET", "/api/settings", None),
        ],
    },
    {
        "name": "sources",
        "requests": [
            ("POST", "/api/sources", {"name": "新源", "base": "https://new.test", "search": None}),
            ("POST", "/api/sources", {"name": "新源", "base": "https://dup.test"}),
            ("POST", "/api/sources", {"name": "缺地址"}),
            ("PUT", "/api/sources", {"name": "新源", "charset": "gbk", "enabled": False}),
            ("PUT", "/api/sources", {"name": "不存在", "charset": "gbk"}),
            ("DELETE", "/api/sources?name=" + urllib.parse.quote("新源"), None),
            ("DELETE", "/api/sources?name=missing", None),
            ("POST", "/api/source_toggle", {"name": "经典书库", "enabled": True}),
            ("POST", "/api/source_toggle", {"name": "测试源", "enabled": False}),
            ("POST", "/api/source_toggle", {"name": "missing", "enabled": True}),
            ("GET", "/api/settings", None),
        ],
    },
    {
        "name": "shelf",
        "requests": [
            ("GET", "/api/shelf_backup", None),
            (
                "POST",
                "/api/shelf",
                {
                    "title": "新书",
                    "url": "https://example.test/book/9/",
                    "source": "测试源",
                    "cover": "//img.test/9.jpg",
                },
            ),
            (
                "POST",
                "/api/shelf",
                {"title": "重复", "url": "https://example.test/book/9/", "source": "x"},
            ),
            ("POST", "/api/shelf", {"title": "", "url": ""}),
            (
                "POST",
                "/api/shelf/update",
                {"url": "https://example.test/book/9/", "tags": ["a"], "rating": 5, "category": "c"},
            ),
            ("POST", "/api/shelf/update", {"url": "missing"}),
            (
                "POST",
                "/api/shelf_import",
                {
                    "shelf": [
                        {"title": "导入书", "url": "https://example.test/book/10/", "added": 1700000200},
                        {"title": "演示书", "url": "https://example.test/book/1/"},
                    ]
                },
            ),
            ("POST", "/api/shelf_import", {"shelf": "bad"}),
            ("DELETE", "/api/shelf?url=" + urllib.parse.quote("https://example.test/book/10/"), None),
            ("GET", "/api/shelf", None),
        ],
    },
    {
        "name": "progress",
        "requests": [
            (
                "POST",
                "/api/reading_progress",
                {
                    "book": "novel:演示书.txt",
                    "kind": "novel",
                    "title": "演示书",
                    "total": 4,
                    "ch": 3,
                    "scroll": 0.25,
                    "chapters": {"2": 1.0, "3": 0.25},
                    "updated": 1700000300000,
                },
            ),
            (
                "POST",
                "/api/reading_progress",
                {"book": "novel:演示书.txt", "ch": 1, "scroll": 0, "updated": 1700000400000},
            ),
            ("POST", "/api/reading_progress", {"book": ""}),
            ("GET", "/api/reading_progress", None),
        ],
    },
    {
        "name": "search",
        "fixture": True,
        "requests": [
            ("GET", "/api/search?q=" + urllib.parse.quote(SEARCH_KEYWORD) + "&src=" + urllib.parse.quote("夹具源"), None),
            ("GET", "/api/search?q=" + urllib.parse.quote(SEARCH_KEYWORD) + "&src=" + urllib.parse.quote("夹具回退源"), None),
            ("GET", "/api/search?q=" + urllib.parse.quote(SEARCH_KEYWORD) + "&src=" + urllib.parse.quote("夹具GBK源"), None),
            ("GET", "/api/search?q=" + urllib.parse.quote(SEARCH_KEYWORD) + "&src=" + urllib.parse.quote("夹具POST源"), None),
            ("GET", "/api/search?q=" + urllib.parse.quote(SEARCH_KEYWORD) + "&src=" + urllib.parse.quote("夹具空源"), None),
            ("GET", "/api/search?q=" + urllib.parse.quote(SEARCH_KEYWORD) + "&src=" + urllib.parse.quote("夹具错误源"), None),
            ("GET", "/api/search?q=" + urllib.parse.quote(SEARCH_KEYWORD) + "&src=" + urllib.parse.quote("经典书库"), None),
            ("GET", "/api/search?q=" + urllib.parse.quote(SEARCH_KEYWORD) + "&src=nosuch", None),
            ("GET", "/api/search", None),
        ],
    },
    {
        "name": "search_async",
        "fixture": True,
        "async_search": True,
    },
    {
        "name": "notes",
        "requests": [
            ("GET", "/api/notes?key=" + urllib.parse.quote("演示书"), None),
            ("GET", "/api/notes", None),
            ("POST", "/api/notes", {"key": "演示书", "action": "bookmark_toggle", "ch": 2}),
            (
                "POST",
                "/api/notes",
                {"key": "演示书", "action": "note_add", "ch": 4, "text": "新批注", "quote": "引用"},
            ),
            ("POST", "/api/notes", {"key": "演示书", "action": "note_del", "id": "abc123def456"}),
            ("POST", "/api/notes", {"key": "演示书", "action": "unknown"}),
            ("GET", "/api/notes?key=" + urllib.parse.quote("演示书"), None),
        ],
    },
    {
        "name": "book",
        "fixture": True,
        "requests": [
            ("GET", "/api/book?url={FXQ}%2Fbook%2F1%2F", None),
            ("GET", "/api/book?url={FXQ}%2Fbook%2F1%2F", None),
            ("GET", "/api/book", None),
            (
                "GET",
                "/api/book?url=" + urllib.parse.quote("http://no-such-host.invalid/book/1/", safe=""),
                None,
            ),
        ],
    },
    {
        "name": "online_read",
        "fixture": True,
        "requests": [
            ("GET", "/api/online_read", None),
            ("GET", "/api/online_read?url={FXQ}%2Fbook%2F1%2F&ch=2", None),
            ("GET", "/api/online_read?url={FXQ}%2Fbook%2F1%2F&ch=99", None),
            ("GET", "/api/online_read?url={FXQ}%2Fbook%2F1%2F&ch=abc", None),
            (
                "GET",
                "/api/online_read?url="
                + urllib.parse.quote("http://no-such-host.invalid/book/1/", safe="")
                + "&ch=1",
                None,
            ),
        ],
    },
    {"name": "download_txt", "fixture": True, "runner": "download_txt"},
    {"name": "download_epub", "fixture": True, "runner": "download_epub"},
    {"name": "task_control", "fixture": True, "runner": "task_control"},
    {"name": "files", "fixture": True, "seed_books": True, "runner": "files"},
    {"name": "read", "fixture": True, "seed_books": True, "runner": "read"},
    {"name": "epub", "fixture": True, "seed_books": True, "runner": "epub"},
    {"name": "cover", "fixture": True, "seed_books": True, "runner": "cover"},
]


def free_port() -> int:
    listener = socket.socket()
    listener.bind(("127.0.0.1", 0))
    port = listener.getsockname()[1]
    listener.close()
    return port


def wait_ready(base: str, process: subprocess.Popen, timeout: float = 30) -> None:
    deadline = time.time() + timeout
    last = ""
    while time.time() < deadline:
        if process.poll() is not None:
            raise RuntimeError(f"后端提前退出，code={process.returncode}")
        try:
            response = request(base, "GET", "/api/ping")
            if response["status"] == 200:
                return
            last = str(response)
        except Exception as exc:  # noqa: BLE001
            last = str(exc)
        time.sleep(0.25)
    raise RuntimeError(f"后端启动超时：{last}")


def kill(process: subprocess.Popen) -> None:
    if process.poll() is not None:
        return
    if os.name == "nt":
        subprocess.run(
            ["taskkill", "/PID", str(process.pid), "/T", "/F"],
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
        )
    else:
        process.terminate()
    try:
        process.wait(timeout=5)
    except subprocess.TimeoutExpired:
        process.kill()


def snapshot(data_dir: Path) -> dict[str, Any]:
    out = {}
    for name in DATA_FILES:
        path = data_dir / name
        if not path.exists():
            out[name] = None
            continue
        try:
            out[name] = normalize(json.loads(path.read_text(encoding="utf-8")), data_dir)
        except ValueError:
            out[name] = "<invalid json>"
    return out


def resolve_python(configured: str | None) -> str:
    if configured:
        return configured
    bundled = ROOT / "bundle314" / "Scripts" / "python.exe"
    if bundled.exists():
        return str(bundled)
    return sys.executable


def record(base: str, method: str, path: str, label: str, data_dir: Path, payload=None) -> dict:
    response = request(base, method, path, payload)
    return {
        "method": method,
        "path": label,
        "status": response["status"],
        "body": normalize_response(label, response["body"], data_dir),
    }


def run_async_search(base: str, data_dir: Path) -> list[dict]:
    """异步搜索：启动 → 轮询到结束 → 暂停 → 取结果 → 缺任务 404。"""
    q = urllib.parse.quote(SEARCH_KEYWORD)
    src = urllib.parse.quote("夹具源")
    records = []
    start_raw = request(base, "GET", f"/api/search_async?q={q}&src={src}")
    body = start_raw["body"]
    tid = body.get("task_id") if isinstance(body, dict) else None
    records.append({
        "method": "GET",
        "path": "/api/search_async",
        "status": start_raw["status"],
        "body": normalize_response("/api/search_async", body, data_dir),
    })
    if not isinstance(tid, str) or not tid:
        return records

    deadline = time.time() + 120
    final = None
    while time.time() < deadline:
        response = request(base, "GET", f"/api/search_progress?id={tid}")
        body = response["body"]
        if response["status"] == 200 and isinstance(body, dict) and body.get("state") != "running":
            final = body
            break
        time.sleep(0.1)
    if final is not None:
        # books 分片依赖轮询时点（会话内测试语言差异不构成契约），只比对状态与计数
        kept = {
            key: final.get(key)
            for key in (
                "state", "done", "total", "sources", "error", "paused",
                "skipped", "searchable", "enabled", "timed_out",
            )
        }
        records.append({
            "method": "GET",
            "path": "/api/search_progress?id=<TID>",
            "status": 200,
            "body": normalize_response("/api/search_progress", kept, data_dir),
        })

    records.append(record(base, "GET", f"/api/search_pause?id={tid}&pause=true", "/api/search_pause?id=<TID>", data_dir))
    records.append(record(base, "GET", f"/api/search_result?id={tid}", "/api/search_result?id=<TID>", data_dir))
    records.append(record(base, "GET", "/api/search_progress?id=missing", "/api/search_progress?id=missing", data_dir))
    records.append(record(base, "GET", "/api/search_result?id=missing", "/api/search_result?id=missing", data_dir))
    return records


def materialize(path: str) -> str:
    """把场景路径里的 {FX}/{FXQ} 占位符替换为夹具地址（原始/URL 编码）。"""
    if FIXTURE_BASE is None:
        return path
    return (
        path.replace("{FXQ}", urllib.parse.quote(FIXTURE_BASE, safe=""))
        .replace("{FX}", FIXTURE_BASE)
    )


def _sha(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def _sha_normalized_text(text: str, data_dir: Path) -> str:
    return _sha(str(normalize(text, data_dir)).encode("utf-8"))


# EPUB 元数据里的每次构建都会变的值：书 uuid 与 dcterms:modified 时间戳
_EPUB_UUID_RE = re.compile(r"urn:uuid:[0-9a-fA-F]{8,32}")
_EPUB_TIME_RE = re.compile(r"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d+)?Z")


def _mask_epub_runtime(text: str) -> str:
    text = _EPUB_UUID_RE.sub("urn:uuid:<UUID>", text)
    return _EPUB_TIME_RE.sub("<TIME>", text)


def _epub_entries(path: Path, data_dir: Path) -> list[dict[str, Any]]:
    entries = []
    with zipfile.ZipFile(path) as archive:
        for name in sorted(archive.namelist()):
            raw = archive.read(name)
            if name == "mimetype" or name.endswith((".xhtml", ".opf", ".ncx", ".xml")):
                text = raw.decode("utf-8", "replace").replace("\r\n", "\n")
                text = _mask_epub_runtime(text)
                entries.append({"name": name, "sha256": _sha_normalized_text(text, data_dir), "size": len(raw)})
            else:
                entries.append({"name": name, "sha256": _sha(raw), "size": len(raw)})
    return entries


def artifact_snapshot(data_dir: Path) -> list[dict[str, Any]]:
    """下载产物：TXT 按归一化文本哈希，EPUB 按条目哈希（容器时间戳无关），封面按原始字节哈希。"""
    root = data_dir / "downloads"
    items: list[dict[str, Any]] = []
    if not root.exists():
        return items
    for path in sorted(root.rglob("*"), key=lambda p: p.as_posix().lower()):
        if not path.is_file():
            continue
        rel = path.relative_to(data_dir).as_posix()
        if rel.endswith(".keep"):
            items.append({"path": rel, "kind": "keep"})
            continue
        raw = path.read_bytes()
        if rel.endswith(".epub"):
            items.append({"path": rel, "kind": "epub", "entries": _epub_entries(path, data_dir)})
        elif rel.endswith((".txt", ".json", ".js")):
            text = raw.decode("utf-8", "replace").replace("\r\n", "\n")
            items.append(
                {
                    "path": rel,
                    "kind": "text",
                    "sha256": _sha_normalized_text(text, data_dir),
                    "size": len(raw),
                }
            )
        else:
            items.append({"path": rel, "kind": "binary", "sha256": _sha(raw), "size": len(raw)})
    return items


def entry(method: str, label: str, response: dict[str, Any], data_dir: Path) -> dict[str, Any]:
    return {
        "method": method,
        "path": label,
        "status": response["status"],
        "body": normalize_response(label, response["body"], data_dir),
    }


def poll_download(base: str, tid: str, timeout: float = 240) -> dict[str, Any]:
    deadline = time.time() + timeout
    last: dict[str, Any] | None = None
    while time.time() < deadline:
        response = request(base, "GET", f"/api/status?id={tid}")
        last = response
        body = response["body"]
        if response["status"] == 200 and isinstance(body, dict) and body.get("state") in (
            "done",
            "error",
            "cancelled",
        ):
            return response
        time.sleep(0.2)
    raise RuntimeError(f"下载任务轮询超时：{last}")


def start_download(base: str, payload: dict[str, Any]) -> tuple[dict[str, Any], str | None]:
    response = request(base, "POST", "/api/download", payload)
    body = response["body"]
    tid = body.get("task_id") if isinstance(body, dict) else None
    return response, tid if isinstance(tid, str) and tid else None


def run_download_txt(base: str, data_dir: Path) -> list[dict[str, Any]]:
    """TXT 下载（含断点续传第二次补齐）→ 任务面板 → 历史 → 书架 → 转换 EPUB。"""
    url = f"{FIXTURE_BASE}/book/1/"
    records: list[dict[str, Any]] = []
    response, tid = start_download(
        base, {"url": url, "start": 1, "end": 2, "delay": 0, "workers": 1, "out_dir": "downloads"}
    )
    records.append(entry("POST", "/api/download", response, data_dir))
    if tid:
        records.append(entry("GET", "/api/status?id=<TID>", poll_download(base, tid), data_dir))
    records.append(entry("GET", "/api/tasks_active", request(base, "GET", "/api/tasks_active"), data_dir))
    records.append(entry("GET", "/api/tasks_all", request(base, "GET", "/api/tasks_all"), data_dir))
    records.append(entry("GET", "/api/task_history", request(base, "GET", "/api/task_history"), data_dir))
    records.append(entry("GET", "/api/shelf", request(base, "GET", "/api/shelf"), data_dir))

    response2, tid2 = start_download(
        base, {"url": url, "start": 3, "end": 3, "delay": 0, "workers": 1, "out_dir": "downloads"}
    )
    records.append(entry("POST", "/api/download", response2, data_dir))
    if tid2:
        records.append(entry("GET", "/api/status?id=<TID>", poll_download(base, tid2), data_dir))
    records.append(entry("GET", "/api/task_history", request(base, "GET", "/api/task_history"), data_dir))

    fname = "星海[夹具源].txt"
    for payload in (
        {"file": fname},
        {"file": "missing.txt"},
        {"file": "bad.pdf"},
        {},
    ):
        records.append(entry("POST", "/api/convert", request(base, "POST", "/api/convert", payload), data_dir))
    return records


def run_download_epub(base: str, data_dir: Path) -> list[dict[str, Any]]:
    """EPUB 下载（并发 2）：最终状态 → 历史 → 任务面板 → 产物条目。"""
    url = f"{FIXTURE_BASE}/book/1/"
    records: list[dict[str, Any]] = []
    response, tid = start_download(
        base,
        {
            "url": url,
            "start": 1,
            "end": 3,
            "delay": 0,
            "workers": 2,
            "format": "epub",
            "out_dir": "downloads",
        },
    )
    records.append(entry("POST", "/api/download", response, data_dir))
    if tid:
        records.append(entry("GET", "/api/status?id=<TID>", poll_download(base, tid), data_dir))
    records.append(entry("GET", "/api/task_history", request(base, "GET", "/api/task_history"), data_dir))
    records.append(entry("GET", "/api/tasks_all", request(base, "GET", "/api/tasks_all"), data_dir))
    return records


def run_task_control(base: str, data_dir: Path) -> list[dict[str, Any]]:
    """任务控制：done 任务上的 pause/resume/stop/switch_local、坏参数与最终状态。"""
    url = f"{FIXTURE_BASE}/book/1/"
    records: list[dict[str, Any]] = []
    response, tid = start_download(
        base, {"url": url, "start": 1, "end": 1, "delay": 0, "workers": 1, "out_dir": "downloads"}
    )
    records.append(entry("POST", "/api/download", response, data_dir))
    if not tid:
        return records
    records.append(entry("GET", "/api/status?id=<TID>", poll_download(base, tid), data_dir))
    controls = (
        ("pause", {"id": tid, "action": "pause"}),
        ("resume", {"id": tid, "action": "resume"}),
        ("stop", {"id": tid, "action": "stop"}),
        ("switch_local", {"id": tid, "action": "switch_local"}),
        ("missing", {"id": "t999", "action": "pause"}),
        ("bad_action", {"id": tid, "action": "nope"}),
        ("no_id", {"id": "", "action": "stop"}),
    )
    for label, payload in controls:
        records.append(
            entry(
                "POST",
                f"/api/task_control[{label}]",
                request(base, "POST", "/api/task_control", payload),
                data_dir,
            )
        )
    records.append(entry("GET", "/api/status?id=<TID>", request(base, "GET", f"/api/status?id={tid}"), data_dir))
    records.append(entry("GET", "/api/status?id=missing", request(base, "GET", "/api/status?id=missing"), data_dir))
    return records


def binary_record(base: str, label: str, path: str, data_dir: Path) -> dict:
    response = request_binary(base, "GET", path)
    body = response.get("body")
    out = {
        "method": "GET",
        "path": label,
        "status": response["status"],
        "content_type": response["content_type"],
        "cache_control": response["cache_control"],
        "body": normalize_response(label, body, data_dir) if "body" in response else None,
    }
    # JSON 体的字节长度受序列化空格影响（json.dumps 默认带空格），不属契约
    if "sha256" in response:
        out["size"] = response["size"]
        out["sha256"] = response["sha256"]
    return out


def _fq(name: str) -> str:
    return urllib.parse.quote(name, safe="")


STAR_TXT = "星海[夹具源].txt"
RICH_EPUB = "封面测试.epub"
LEGACY_EPUB = "单文件旧版.epub"


def run_files(base: str, data_dir: Path) -> list[dict[str, Any]]:
    """下载列表：合并旧版根目录、封面探测（缓存/EPUB 内嵌/书架补齐）。"""
    records = [record(base, "GET", "/api/files", "/api/files", data_dir)]
    records.append(record(base, "GET", "/api/files", "/api/files[again]", data_dir))
    return records


def run_read(base: str, data_dir: Path) -> list[dict[str, Any]]:
    """TXT 阅读：章节解析、越界、非法参数、无标记回退、旧版根目录与路径穿越。"""
    records = []
    records.append(record(base, "GET", "/api/read_meta?file=" + _fq(STAR_TXT), "/api/read_meta[star]", data_dir))
    for ch in ("1", "2", "3", "4", "0", "-1", "abc", None):
        suffix = f"&ch={ch}" if ch is not None else ""
        records.append(record(
            base, "GET",
            "/api/read?file=" + _fq(STAR_TXT) + suffix,
            f"/api/read[star][ch={ch}]",
            data_dir,
        ))
    for name in ("无标记.txt", "空文件.txt"):
        records.append(record(
            base, "GET", "/api/read_meta?file=" + _fq(name), f"/api/read_meta[{name}]", data_dir))
    records.append(record(base, "GET", "/api/read?file=" + _fq("无标记.txt") + "&ch=1",
                          "/api/read[无标记][ch=1]", data_dir))
    records.append(record(base, "GET", "/api/read?file=" + _fq("无标记.txt") + "&ch=2",
                          "/api/read[无标记][ch=2]", data_dir))
    records.append(record(base, "GET", "/api/read_meta?file=" + _fq("旧版下载.txt"),
                          "/api/read_meta[legacy]", data_dir))
    records.append(record(base, "GET", "/api/read?file=" + _fq("旧版下载.txt") + "&ch=1",
                          "/api/read[legacy][ch=1]", data_dir))
    records.append(record(base, "GET", "/api/read_meta?file=missing.txt", "/api/read_meta[missing]", data_dir))
    records.append(record(base, "GET", "/api/read?file=missing.txt", "/api/read[missing]", data_dir))
    records.append(record(base, "GET", "/api/read_meta?file=" + _fq("../config.json"),
                          "/api/read_meta[traversal]", data_dir))
    records.append(record(base, "GET", "/api/read_meta", "/api/read_meta[no-file]", data_dir))
    return records


def run_epub(base: str, data_dir: Path) -> list[dict[str, Any]]:
    """EPUB 阅读：分卷/旧版拆章/越界/内嵌资源（图片、样式、字体、缺失与穿越）。"""
    records = []
    for name in (RICH_EPUB, LEGACY_EPUB):
        records.append(record(base, "GET", "/api/epub_meta?file=" + _fq(name),
                              f"/api/epub_meta[{name}]", data_dir))
    for ch in ("1", "2", "3", "4", "99", "0", "abc", None):
        suffix = f"&ch={ch}" if ch is not None else ""
        records.append(record(
            base, "GET",
            "/api/epub_read?file=" + _fq(RICH_EPUB) + suffix,
            f"/api/epub_read[rich][ch={ch}]",
            data_dir,
        ))
    for ch in ("1", "2", "3"):
        records.append(record(
            base, "GET",
            "/api/epub_read?file=" + _fq(LEGACY_EPUB) + f"&ch={ch}",
            f"/api/epub_read[legacy][ch={ch}]",
            data_dir,
        ))
    records.append(record(base, "GET", "/api/epub_read?file=missing.epub&ch=1",
                          "/api/epub_read[missing]", data_dir))
    records.append(record(base, "GET", "/api/epub_meta?file=" + _fq("../x.epub"),
                          "/api/epub_meta[traversal]", data_dir))
    records.append(record(base, "GET", "/api/epub_meta", "/api/epub_meta[no-file]", data_dir))
    records.append(record(base, "GET", "/api/epub_read?ch=1", "/api/epub_read[no-file]", data_dir))
    assets = (
        ("jpg", RICH_EPUB, "OEBPS/images/pic.jpg"),
        ("cover-png", RICH_EPUB, "OEBPS/images/cover.png"),
        ("css", RICH_EPUB, "OEBPS/style.css"),
        ("xhtml-default", LEGACY_EPUB, "OEBPS/all.xhtml"),
        ("missing-asset", RICH_EPUB, "OEBPS/nope.bin"),
        ("traversal", RICH_EPUB, "../secret"),
        ("no-path", RICH_EPUB, None),
        ("missing-file", "missing.epub", "x.jpg"),
    )
    for label, name, asset in assets:
        query = "file=" + _fq(name) + ("&path=" + _fq(asset) if asset else "")
        records.append(binary_record(base, f"/api/epub_asset[{label}]", "/api/epub_asset?" + query, data_dir))
    return records


def run_cover(base: str, data_dir: Path) -> list[dict[str, Any]]:
    """封面：代理接口的地址校验（SSRF 防内网）+ 已下载书封面（缓存/EPUB 内嵌/缺失）。"""
    records = []
    cases = (
        ("plain", "nope"),
        ("ftp", "ftp://example.test/a.jpg"),
        ("httpfoo", "httpfoo://example.test/a.jpg"),
        ("empty-host", "http://"),
        ("slash-host", "http:///x.jpg"),
        ("loopback-ip", "http://127.0.0.1:9/x.jpg"),
        ("localhost", "http://localhost/x.jpg"),
        ("unresolvable", "http://no-such-host.invalid/x.jpg"),
        ("fixture-loopback", f"{FIXTURE_BASE}/covers/1.jpg"),
        ("empty", ""),
    )
    for label, url in cases:
        query = "url=" + _fq(url) if url else ""
        records.append(record(base, "GET", "/api/cover?" + query, f"/api/cover[{label}]", data_dir))
    records.append(binary_record(base, "/api/book_cover[cached]", "/api/book_cover?file=" + _fq(STAR_TXT), data_dir))
    records.append(binary_record(base, "/api/book_cover[embedded]", "/api/book_cover?file=" + _fq(RICH_EPUB), data_dir))
    records.append(record(base, "GET", "/api/book_cover?file=missing.txt", "/api/book_cover[missing]", data_dir))
    records.append(record(base, "GET", "/api/book_cover?file=" + _fq("../x.txt"), "/api/book_cover[traversal]", data_dir))
    return records


DOWN_RUNNERS = {
    "download_txt": run_download_txt,
    "download_epub": run_download_epub,
    "task_control": run_task_control,
    "files": run_files,
    "read": run_read,
    "epub": run_epub,
    "cover": run_cover,
}


def run(
    target: str, csharp_exe: Path | None, python: str, keep: bool, only: list[str] | None = None
) -> dict[str, Any]:
    global FIXTURE_BASE
    results = []
    # 不能放系统 %TEMP%：Qoder 沙箱下子进程写临时目录会 Access denied（esbuild 同源问题）
    root = ROOT / ".tmp-m2-contract"
    shutil.rmtree(root, ignore_errors=True)
    root.mkdir(parents=True, exist_ok=True)
    scenarios = [s for s in SCENARIOS if not only or s["name"] in only]
    fixture = None
    if any(s.get("fixture") for s in scenarios):
        fixture = FixtureServer().start()
        FIXTURE_BASE = fixture.base
    try:
        for scenario in scenarios:
            data_dir = root / scenario["name"]
            if scenario.get("fixture") and fixture is not None:
                seed(
                    data_dir,
                    search_sources(fixture.base),
                    {"proxy": "", "search_timeout": 30},
                )
            else:
                seed(data_dir)
            if scenario.get("seed_books"):
                seed_books(data_dir)
            port = free_port()
            base = f"http://127.0.0.1:{port}"
            log_path = root / f"{scenario['name']}.log"
            if target == "python":
                command = [
                    python,
                    str(ROOT / "gui_server.py"),
                    "--host",
                    "127.0.0.1",
                    "--port",
                    str(port),
                ]
                cwd = ROOT
            else:
                if csharp_exe is None:
                    raise SystemExit("--target csharp 需要 --csharp-exe")
                command = [str(csharp_exe), "--data-dir", str(data_dir), "--port", str(port)]
                cwd = csharp_exe.parent
            env = os.environ.copy()
            env["NOVEL_DATA_DIR"] = str(data_dir)
            env["PYTHONUTF8"] = "1"
            with log_path.open("wb") as log:
                process = subprocess.Popen(
                    command,
                    cwd=str(cwd),
                    env=env,
                    stdout=log,
                    stderr=subprocess.STDOUT,
                )
                try:
                    wait_ready(base, process)
                    runner = DOWN_RUNNERS.get(scenario.get("runner", ""))
                    if runner is not None:
                        records = runner(base, data_dir)
                    elif scenario.get("async_search"):
                        records = run_async_search(base, data_dir)
                    else:
                        records = []
                        for method, path, payload in scenario["requests"]:
                            response = request(base, method, materialize(path), payload)
                            records.append(
                                {
                                    "method": method,
                                    "path": path,
                                    "status": response["status"],
                                    "body": normalize_response(path, response["body"], data_dir),
                                }
                            )
                    item = {
                        "scenario": scenario["name"],
                        "requests": records,
                        "files": snapshot(data_dir),
                    }
                    if runner is not None:
                        item["artifacts"] = artifact_snapshot(data_dir)
                    results.append(item)
                except Exception as exc:  # noqa: BLE001
                    results.append(
                        {
                            "scenario": scenario["name"],
                            "error": str(exc),
                            "log": log_path.read_text(encoding="utf-8", errors="replace")[-4000:],
                        }
                    )
                finally:
                    kill(process)
    finally:
        if fixture is not None:
            fixture.stop()
        if not keep:
            shutil.rmtree(root, ignore_errors=True)
    return {"target": target, "scenarios": results}


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--target", choices=("python", "csharp"), required=True)
    parser.add_argument("--csharp-exe", type=Path)
    parser.add_argument("--python", help="Python 解释器；默认优先仓库 bundle314")
    parser.add_argument("--out", type=Path)
    parser.add_argument("--keep", action="store_true", help="保留临时 fixture 便于排查")
    parser.add_argument("--only", help="只跑指定场景（逗号分隔）")
    args = parser.parse_args()

    only = [name.strip() for name in args.only.split(",") if name.strip()] if args.only else None
    result = run(args.target, args.csharp_exe, resolve_python(args.python), args.keep, only)
    OUT_DIR.mkdir(parents=True, exist_ok=True)
    out = args.out or OUT_DIR / f"{args.target}.json"
    out.parent.mkdir(parents=True, exist_ok=True)
    out.write_text(json.dumps(result, ensure_ascii=False, indent=2), encoding="utf-8")
    failed = [s["scenario"] for s in result["scenarios"] if "error" in s]
    print(f"written: {out}")
    if failed:
        print("failed scenarios:", ", ".join(failed))
        raise SystemExit(1)


if __name__ == "__main__":
    main()