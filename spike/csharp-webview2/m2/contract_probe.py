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
import io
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
import zlib
from pathlib import Path
from typing import Any

ROOT = Path(__file__).resolve().parents[3]
M2 = Path(__file__).resolve().parent
OUT_DIR = M2 / "out"

sys.path.insert(0, str(M2))
from fixture_server import (  # noqa: E402
    FixtureServer,
    comic_rule,
    search_sources,
    _JPEG as FIXTURE_JPEG,
)

FIXTURE_BASE: str | None = None
# 内建 sshd 的监听端口每次运行不同；runner 设置后由 normalize 在快照里占位
SSHD_PORT: int | None = None
SEARCH_KEYWORD = "星海"
SEARCH_ASCII = "slime"  # 错误文案含 URL 查询串时用 ASCII，避开 %XX 大小写差异
COMIC_BUILTIN_KEYS = (
    "mangadex", "copymanga", "dmzj", "manhuadb", "ccmh",
    "dm5", "baozimh", "mangagg", "mangapill", "weebcentral",
)

DATA_FILES = (
    "config.json",
    "bookshelf.json",
    "reading_progress.json",
    "notes.json",
    "task_history.json",
    "mobile_devices.json",
    "mobile_progress.json",
    "mobile_imports/_state.json",
    # S6 漫画状态文件
    "comic_shelf.json",
    "comic_subs.json",
    "comic_sources_custom.json",
    "comic_base_overrides.json",
    # S7 验证中心 / OPDS cookies
    "verify_cookies.json",
    "verify_pending.json",
    "opds_cookies.json",
)
TIME_KEYS = {
    "t", "added", "updated", "ts", "started", "_last_read",
    # S5 手机侧时间戳
    "expires_at", "requested_at", "done_at", "created", "last_seen", "first_seen",
    "t0", "t1", "generated", "mtime", "cover_mtime", "src_mtime", "last_sync",
}
SECRET_KEYS = {"token", "token_hash", "code", "sshd_password"}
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


def mini_pdf(pages: int) -> bytes:
    """最小确定性 PDF（无压缩、经典 xref）：漫画书目的页数统计用。

    pypdf 与 C# 的 /Type /Page 计数对同一文件给出同样的页数；
    页面只是一块纯色矩形，内容不参与契约比对。
    """
    objects: list[bytes] = []
    kids = " ".join(f"{4 + i * 2} 0 R" for i in range(pages))
    objects.append(b"<< /Type /Catalog /Pages 2 0 R >>")
    objects.append(f"<< /Type /Pages /Kids [{kids}] /Count {pages} >>".encode("ascii"))
    content = b"0.5 g 0 0 200 200 re f"
    for i in range(pages):
        objects.append(
            f"<< /Length {len(content)} >>\nstream\n".encode("ascii")
            + content + b"\nendstream"
        )
        objects.append(
            f"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] "
            f"/Contents {3 + i * 2} 0 R >>".encode("ascii")
        )

    out = bytearray(b"%PDF-1.4\n")
    offsets: list[int] = []
    for index, body in enumerate(objects, start=1):
        offsets.append(len(out))
        out += f"{index} 0 obj\n".encode("ascii") + body + b"\nendobj\n"
    xref_at = len(out)
    out += f"xref\n0 {len(objects) + 1}\n".encode("ascii")
    out += b"0000000000 65535 f \n"
    for offset in offsets:
        out += f"{offset:010d} 00000 n \n".encode("ascii")
    out += (
        f"trailer\n<< /Size {len(objects) + 1} /Root 1 0 R >>\n"
        f"startxref\n{xref_at}\n%%EOF\n"
    ).encode("ascii")
    return bytes(out)


# S6 漫画夹具：三张确定性 JPEG（16×16，单像素白点区分），
# page_image / comic_cover 走 DCTDecode 直抽，两端字节必须完全一致。
COMIC_JPEG_1 = base64.b64decode(
    "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAoHBwgHBgoICAgLCgoLDhgQDg0NDh0VFhEYIx8lJCIfIiEmKzcvJik0KSEiMEExNDk7Pj4+"
    "JS5ESUM8SDc9Pjv/2wBDAQoLCw4NDhwQEBw7KCIoOzs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7"
    "Ozv/wAARCAAQABADASIAAhEBAxEB/8QAHwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAAAgEDAwIEAwUFBAQAAAF9AQID"
    "AAQRBRIhMUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6Q0RFRkdISUpTVFVWV1hZWmNkZWZnaGlq"
    "c3R1dnd4eXqDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uHi4+Tl5ufo6erx8vP09fb3"
    "+Pn6/8QAHwEAAwEBAQEBAQEBAQAAAAAAAAECAwQFBgcICQoL/8QAtREAAgECBAQDBAcFBAQAAQJ3AAECAxEEBSExBhJBUQdhcRMiMoEI"
    "FEKRobHBCSMzUvAVYnLRChYkNOEl8RcYGRomJygpKjU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVmZ2hpanN0dXZ3eHl6goOEhYaHiImK"
    "kpOUlZaXmJmaoqOkpaanqKmqsrO0tba3uLm6wsPExcbHyMnK0tPU1dbX2Nna4uPk5ebn6Onq8vP09fb3+Pn6/9oADAMBAAIRAxEAPwDk"
    "ZJGlYMwUEKF+VQowAAOB345PfqeaZRRXin6Yf//Z"
)
COMIC_JPEG_2 = base64.b64decode(
    "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAoHBwgHBgoICAgLCgoLDhgQDg0NDh0VFhEYIx8lJCIfIiEmKzcvJik0KSEiMEExNDk7Pj4+"
    "JS5ESUM8SDc9Pjv/2wBDAQoLCw4NDhwQEBw7KCIoOzs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7"
    "Ozv/wAARCAAQABADASIAAhEBAxEB/8QAHwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAAAgEDAwIEAwUFBAQAAAF9AQID"
    "AAQRBRIhMUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6Q0RFRkdISUpTVFVWV1hZWmNkZWZnaGlq"
    "c3R1dnd4eXqDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uHi4+Tl5ufo6erx8vP09fb3"
    "+Pn6/8QAHwEAAwEBAQEBAQEBAQAAAAAAAAECAwQFBgcICQoL/8QAtREAAgECBAQDBAcFBAQAAQJ3AAECAxEEBSExBhJBUQdhcRMiMoEI"
    "FEKRobHBCSMzUvAVYnLRChYkNOEl8RcYGRomJygpKjU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVmZ2hpanN0dXZ3eHl6goOEhYaHiImK"
    "kpOUlZaXmJmaoqOkpaanqKmqsrO0tba3uLm6wsPExcbHyMnK0tPU1dbX2Nna4uPk5ebn6Onq8vP09fb3+Pn6/9oADAMBAAIRAxEAPwCK"
    "inO7yNudmYgAZY54AwB+AAFNr40/Pz//2Q=="
)
COMIC_JPEG_3 = base64.b64decode(
    "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAoHBwgHBgoICAgLCgoLDhgQDg0NDh0VFhEYIx8lJCIfIiEmKzcvJik0KSEiMEExNDk7Pj4+"
    "JS5ESUM8SDc9Pjv/2wBDAQoLCw4NDhwQEBw7KCIoOzs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7"
    "Ozv/wAARCAAQABADASIAAhEBAxEB/8QAHwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAAAgEDAwIEAwUFBAQAAAF9AQID"
    "AAQRBRIhMUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6Q0RFRkdISUpTVFVWV1hZWmNkZWZnaGlq"
    "c3R1dnd4eXqDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uHi4+Tl5ufo6erx8vP09fb3"
    "+Pn6/8QAHwEAAwEBAQEBAQEBAQAAAAAAAAECAwQFBgcICQoL/8QAtREAAgECBAQDBAcFBAQAAQJ3AAECAxEEBSExBhJBUQdhcRMiMoEI"
    "FEKRobHBCSMzUvAVYnLRChYkNOEl8RcYGRomJygpKjU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVmZ2hpanN0dXZ3eHl6goOEhYaHiImK"
    "kpOUlZaXmJmaoqOkpaanqKmqsrO0tba3uLm6wsPExcbHyMnK0tPU1dbX2Nna4uPk5ebn6Onq8vP09fb3+Pn6/9oADAMBAAIRAxEAPwDz"
    "KnzStPM8rhA0jFiEQIoJ9FAAA9gMUyiv0w4z/9k="
)


def comic_pdf(images: list[bytes]) -> bytes:
    """确定性「一页一图」PDF：JPEG 以 DCTDecode 原样嵌入，页面资源引用图像对象。

    结构与 img2pdf 产物同构（页面树 + /Contents + /XObject），pypdf 的
    page.images 与 C# 的流直抽都能拿到完全相同的 JPEG 字节。
    """
    count = len(images)
    objects: list[bytes] = []
    kids = " ".join(f"{4 + i * 3} 0 R" for i in range(count))
    objects.append(b"<< /Type /Catalog /Pages 2 0 R >>")
    objects.append(f"<< /Type /Pages /Kids [{kids}] /Count {count} >>".encode("ascii"))
    for i, data in enumerate(images):
        content = b"q 16 0 0 16 0 0 cm /Im0 Do Q"
        objects.append(
            f"<< /Length {len(content)} >>\nstream\n".encode("ascii")
            + content + b"\nendstream"
        )
        objects.append(
            f"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 16 16] "
            f"/Resources << /XObject << /Im0 {5 + i * 3} 0 R >> >> "
            f"/Contents {3 + i * 3} 0 R >>".encode("ascii")
        )
        objects.append(
            f"<< /Type /XObject /Subtype /Image /Width 16 /Height 16 "
            f"/ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode "
            f"/Length {len(data)} >>\nstream\n".encode("ascii")
            + data + b"\nendstream"
        )
    out = bytearray(b"%PDF-1.4\n")
    offsets: list[int] = []
    for index, body in enumerate(objects, start=1):
        offsets.append(len(out))
        out += f"{index} 0 obj\n".encode("ascii") + body + b"\nendobj\n"
    xref_at = len(out)
    out += f"xref\n0 {len(objects) + 1}\n".encode("ascii")
    out += b"0000000000 65535 f \n"
    for offset in offsets:
        out += f"{offset:010d} 00000 n \n".encode("ascii")
    out += (
        f"trailer\n<< /Size {len(objects) + 1} /Root 1 0 R >>\n"
        f"startxref\n{xref_at}\n%%EOF\n"
    ).encode("ascii")
    return bytes(out)


def seed_comic_state(data_dir: Path) -> None:
    """S6 漫画：自定义源 / 订阅 pending / 漫画书架夹具（确定性时间戳由 normalize 抹平）。"""
    custom = [
        {
            "key": "custom_种子源",
            "name": "种子源",
            "base": "https://example.test/comic",
            "search": {"url": "/search?q={kw}", "list": "div.item", "title": "h2", "href": "a@href"},
            "toc": {"url": "/toc/{cid}", "list": "a.ch", "title": "text", "href": "a@href"},
            "pages": {"url": "/ep/{eid}", "list": "img", "src": "img@data-src"},
            "sub": "https://example.test/rules.json",
            "enabled": True,
        }
    ]
    (data_dir / "comic_sources_custom.json").write_text(
        json.dumps(custom, ensure_ascii=False, indent=2), encoding="utf-8"
    )
    subs = [
        {
            "name": "种子订阅",
            "url": "https://example.test/rules.json",
            "file": "",
            "remark": "夹具",
            "resolved": "https://example.test/rules.json",
            "added": 1700000300.0,
            "last_sync": None,
            "status": "未同步",
            "count": 0,
            "pending": {
                "ts": 1700000400.0,
                "data": {
                    "dmzj": "https://a.example.test",
                    "custom_种子源": "https://b.example.test",
                },
                "matches": [
                    {"key": "dmzj", "name": "动漫之家", "base": "https://a.example.test",
                     "old_base": "https://m.dmzj.com", "applied": False},
                    {"key": "custom_种子源", "name": "种子源", "base": "https://b.example.test",
                     "old_base": "https://example.test/comic", "applied": False},
                ],
            },
            "unmatched": 2,
        }
    ]
    (data_dir / "comic_subs.json").write_text(
        json.dumps(subs, ensure_ascii=False, indent=2), encoding="utf-8"
    )
    shelf = [
        {"title": "入门漫画", "source": "mangadex", "comic_id": "abc-1",
         "cover": "https://img.test/1.jpg", "added": 1700000200.0,
         "checked_chapters": 12, "have": 3},
        {"title": "另一部", "source": "baozimh", "comic_id": "b-2",
         "cover": "", "added": 1700000250.0, "checked_chapters": 0, "have": 0},
    ]
    (data_dir / "comic_shelf.json").write_text(
        json.dumps(shelf, ensure_ascii=False, indent=2), encoding="utf-8"
    )


def seed_comic_net_state(data_dir: Path) -> None:
    """S6b 漫画网络：夹具规则源 / 四种订阅 / 漫画书架（内置源由场景 settings 全量停用）。"""
    base = FIXTURE_BASE or "http://fixture.invalid"

    def rule(key: str, name: str, rule_base: str, reverse: bool = True,
             dead_status: int | None = None) -> dict[str, Any]:
        item = comic_rule(rule_base, name, reverse)
        if dead_status is not None:
            dead = f"{base}/comic/manga-status/{dead_status}"
            item["search"] = {
                "url": dead,
                "params": {"q": "{kw}"},
                "parse": {
                    "type": "selector",
                    "selector": "li.item",
                    "fields": {"id": "a split_href:1", "title": "a attr:title"},
                },
            }
            item["toc"] = {
                "url": dead,
                "parse": {
                    "type": "selector",
                    "selector": "li",
                    "fields": {"id": "a split_href:2", "title": "a attr:title"},
                },
            }
            item["pages"] = {
                "url": dead,
                "parse": {"type": "regex", "url_regex": r"https?:[^\"'\s]+?\.jpg[^\"'\s]*"},
            }
        item["key"] = key
        item["enabled"] = True
        return item

    custom = [
        rule("custom_夹具漫画源", "夹具漫画源", base),
        rule("custom_夹具副源", "夹具副源", base, reverse=False),
        rule("custom_同址源", "同址源", base),
        rule("custom_错误404源", "错误404源", base, dead_status=404),
        rule("custom_错误500源", "错误500源", base, dead_status=500),
    ]
    (data_dir / "comic_sources_custom.json").write_text(
        json.dumps(custom, ensure_ascii=False, indent=2), encoding="utf-8"
    )

    def sub(name: str, path: str) -> dict[str, Any]:
        url = f"{base}{path}"
        return {
            "name": name,
            "url": url,
            "file": "",
            "remark": "夹具",
            "resolved": url,
            "added": 1700000500.0,
            "last_sync": None,
            "status": "未同步",
            "count": 0,
            "pending": None,
        }

    subs = [
        sub("规则订阅", "/comic/sub-rules.json"),
        sub("修正订阅", "/comic/sub-base.json"),
        sub("坏JSON订阅", "/comic/sub-bad.json"),
        sub("404订阅", "/comic/sub-404.json"),
    ]
    (data_dir / "comic_subs.json").write_text(
        json.dumps(subs, ensure_ascii=False, indent=2), encoding="utf-8"
    )

    shelf = [
        {"title": "星海漫画", "source": "custom_夹具漫画源", "comic_id": "star-1",
         "cover": "", "added": 1700000600.0, "checked_chapters": 0, "have": 0},
        {"title": "星海之梦", "source": "custom_夹具漫画源", "comic_id": "moon-2",
         "cover": "", "added": 1700000650.0, "checked_chapters": 0, "have": 0},
    ]
    (data_dir / "comic_shelf.json").write_text(
        json.dumps(shelf, ensure_ascii=False, indent=2), encoding="utf-8"
    )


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
    # 其余无封面来源的书也预置缓存：否则 ensure_cover 会走 PIL 现场画图，
    # 字节内容不属于契约（手机书目的 cover_mtime/has_cover 已能覆盖该分支）
    for name in ("无标记.txt", "空文件.txt", "另一本[测试源].txt", "单文件旧版.epub", "旧版下载.txt"):
        key = hashlib.md5(name.encode("utf-8")).hexdigest()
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

    comic = data_dir / "downloads" / "comic" / "夹具漫画"
    comic.mkdir(parents=True, exist_ok=True)
    (comic / "第1话.pdf").write_bytes(mini_pdf(2))

    # 一页一图的漫画书：page_image / cover / 离线包都按 DCT 原始字节比对
    image_book = data_dir / "downloads" / "comic" / "图像漫画"
    image_book.mkdir(parents=True, exist_ok=True)
    (image_book / "第1话.pdf").write_bytes(
        comic_pdf([COMIC_JPEG_1, COMIC_JPEG_2, COMIC_JPEG_3])
    )
    (image_book / "第2话.pdf").write_bytes(comic_pdf([COMIC_JPEG_3, COMIC_JPEG_1]))
    (image_book / "meta.json").write_text(
        json.dumps(
            {
                "mode": "per_chapter",
                "volumes": [
                    {
                        "volume": "上",
                        "chapters": [
                            {"chapter": 1, "title": "初话", "label": "第1话",
                             "pdf": "第1话.pdf", "pages": 3},
                            {"chapter": 2, "title": "二话", "label": "第2话",
                             "pdf": "第2话.pdf", "pages": 2},
                        ],
                    }
                ],
            },
            ensure_ascii=False,
            indent=2,
        ),
        encoding="utf-8",
    )
    (image_book / "meta_split.json").write_text(
        json.dumps(
            {
                "mode": "per_chapter",
                "chapters": [
                    {"label": "第1话", "pdf": "拆分_第1话.pdf", "pages": 3}
                ],
                "volumes": [
                    {
                        "volume": "上",
                        "chapters": [
                            {"label": "第1话", "pdf": "拆分_第1话.pdf", "pages": 3}
                        ],
                    }
                ],
            },
            ensure_ascii=False,
            indent=2,
        ),
        encoding="utf-8",
    )

    merged_book = data_dir / "downloads" / "comic" / "合集漫画"
    merged_book.mkdir(parents=True, exist_ok=True)
    (merged_book / "合集.pdf").write_bytes(
        comic_pdf([COMIC_JPEG_1, COMIC_JPEG_2, COMIC_JPEG_3, COMIC_JPEG_1])
    )
    (merged_book / "meta.json").write_text(
        json.dumps(
            {
                "mode": "merged",
                "pdf": "合集.pdf",
                "volumes": [
                    {
                        "volume": "上",
                        "chapters": [
                            {"chapter": 1, "title": "A", "label": "第1话",
                             "first_page": 1, "last_page": 2},
                            {"chapter": 2, "title": "B", "label": "第2话",
                             "first_page": 3, "last_page": 4},
                        ],
                    }
                ],
            },
            ensure_ascii=False,
            indent=2,
        ),
        encoding="utf-8",
    )

    # 7 页单 PDF：按页拆分（per=5 → 2 份）的确定性夹具
    long_book = data_dir / "downloads" / "comic" / "长卷漫画"
    long_book.mkdir(parents=True, exist_ok=True)
    (long_book / "长卷.pdf").write_bytes(
        comic_pdf(
            [COMIC_JPEG_1, COMIC_JPEG_2, COMIC_JPEG_3,
             COMIC_JPEG_1, COMIC_JPEG_2, COMIC_JPEG_3, COMIC_JPEG_1]
        )
    )


def seed_opds_state(data_dir: Path) -> None:
    """OPDS cookie 兜底：need-cookie.xml 只有带 cf_clearance=ok-cookie 才放行。"""
    (data_dir / "opds_cookies.json").write_text(
        json.dumps(
            [
                {"name": "cf_clearance", "value": "ok-cookie", "domain": "", "path": "/"},
                {"name": "sid", "value": "opds"},
            ],
            ensure_ascii=False,
        ),
        encoding="utf-8",
    )


def seed_verify_state(data_dir: Path, base: str) -> None:
    """验证中心种子：有效记录(夹具 host) + 过期记录 + 待验证(含脏数据条目)。"""
    now = time.time()
    week = 7 * 24 * 3600
    verified = {
        "127.0.0.1": {
            "name": "夹具验证站",
            "cookies": [
                {"name": "cf_clearance", "value": "good"},
                {"name": "sid", "value": "1"},
            ],
            "ts": now,
            "ua": "UA-fixture",
        },
        "expired.test": {
            "name": "过期站",
            "cookies": [{"name": "a", "value": "b"}],
            "ts": now - week - 3600,
            "ua": "UA-exp",
        },
    }
    pending = {
        "127.0.0.1": {"url": base + "/verify/ok", "name": "隐藏的待验证", "ts": now - 20},
        "expired.test": {"url": "https://expired.test/x", "name": "过期待验证",
                         "ts": now - 40},
        "dirty.test": ["bad"],
    }
    (data_dir / "verify_cookies.json").write_text(
        json.dumps(verified, ensure_ascii=False, indent=2), encoding="utf-8")
    (data_dir / "verify_pending.json").write_text(
        json.dumps(pending, ensure_ascii=False, indent=2), encoding="utf-8")


def health_sources(base: str) -> list[dict]:
    """书源体检夹具：健康/404 判活、连接拒绝判死、慢源(3s)保证第二次 POST 撞 409。"""

    def src(name: str, url: str) -> dict:
        return {
            "name": name,
            "base": url,
            "charset": "utf-8",
            "search": {"method": "GET", "path": "/search", "param": "q"},
            "custom": True,
            "enabled": True,
        }

    return [
        src("健康活源", base + "/health/ok"),
        src("健康404源", base + "/health/404"),
        src("健康死源", "http://127.0.0.1:1"),
        src("健康慢源", base + "/health/slow"),
    ]


def seed_health_state(data_dir: Path, base: str, settings_patch: dict | None = None) -> None:
    """体检场景配置：内置源全部显式停用（否则会真的探测外网站点），只留夹具源。"""
    sys.path.insert(0, str(ROOT))
    from novel.config import DEFAULT_SOURCES  # noqa: PLC0415

    payload = fixture(settings_patch=settings_patch)
    config = payload["config.json"]
    config["sources"] = health_sources(base)
    config["source_states"] = {s["name"]: False for s in DEFAULT_SOURCES}
    for name, body in payload.items():
        path = data_dir / name
        path.parent.mkdir(parents=True, exist_ok=True)
        if isinstance(body, str):
            path.write_text(body, encoding="utf-8")
        else:
            path.write_text(json.dumps(body, ensure_ascii=False, indent=2), encoding="utf-8")


def normalize(value: Any, data_dir: Path) -> Any:
    text = str(data_dir).replace("\\", "/")
    if isinstance(value, dict):
        out = {}
        is_error_source = value.get("status") == "error"
        epub_file = isinstance(value.get("file"), str) and value["file"].endswith(".epub")
        # 同步任务（_sync_touch）的字节数由各自 ZIP 压缩实现决定，不属契约
        is_sync_task = "t0" in value and "status" in value and "name" in value
        # 历史记录里的漫画目录字节数取决于 PDF 写出实现，同样不属契约
        is_comic_history = value.get("kind") == "漫画下载"
        for key, item in value.items():
            if is_sync_task and key in ("size", "sent"):
                out[key] = "<BYTES>"
            elif key in SECRET_KEYS and isinstance(item, str) and item:
                out[key] = "<SECRET>"
            elif key == "sshd_port" and SSHD_PORT is not None and item == SSHD_PORT:
                out[key] = "<SSH_PORT>"
            elif key in TIME_KEYS and isinstance(item, (int, float)) and item >= 1_000_000_000:
                out[key] = "<TIME>"
            elif key == "id" and isinstance(item, str) and HEX_ID.match(item):
                out[key] = "<ID>"
            elif key == "task_id" and isinstance(item, str) and item:
                out[key] = "<TID>"
            elif key == "size" and epub_file:
                # ZIP 容器头字节数取决于实现；正文按条目哈希在 artifacts 中比对
                out[key] = "<SIZE>"
            elif key == "size" and is_comic_history and isinstance(item, int):
                out[key] = "<BYTES>"
            elif key == "ms" and isinstance(item, int):
                # 测速耗时随环境波动，只比较结构
                out[key] = "<MS>"
            elif key == "elapsed" and isinstance(item, (int, float)):
                # OPDS 轮询已等秒数随调度抖动
                out[key] = "<S>"
            elif key == "after" and isinstance(item, int):
                # PDF 压缩后的字节数取决于压缩库实现
                out[key] = "<BYTES>"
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
        if SSHD_PORT is not None:
            fixed = re.sub(rf"(?<!\d){SSHD_PORT}(?!\d)", "<SSH_PORT>", fixed)
        # OPDS 轮询里的「已等 12s」随调度抖动
        fixed = re.sub(r"已等 \d+s", "已等 <S>s", fixed)
        for prefix in ("内容不是合法 JSON: ", "图片加载失败: ", "拉取失败: ",
                       "OPDS 解析失败: "):
            index = fixed.find(prefix)
            if index >= 0:
                # 底层异常/JSON 解析诊断文案由实现决定，只保留包装前缀
                return fixed[: index + len(prefix)] + "<ERR>"
        return fixed
    return value


def normalize_response(path: str, body: Any, data_dir: Path) -> Any:
    body = normalize(body, data_dir)
    if (
        isinstance(body, dict)
        and path.startswith("/api/comic_source_import[bad-json]")
        and isinstance(body.get("error"), str)
    ):
        # json 解析器的诊断文案由实现决定，只比较包装前缀
        body["error"] = "JSON 解析失败: <MSG>"
    if isinstance(body, dict) and path.startswith("/api/source_rule") and isinstance(body.get("text"), str):
        try:
            body["text"] = json.loads(body["text"])
            body["text_format"] = "json"
        except ValueError:
            pass
    if isinstance(body, dict) and path.startswith("/api/verify_capability"):
        # Playwright 包版本与驱动来源路径由各自安装环境决定，只比较能力布尔与通道
        if isinstance(body.get("version"), str):
            body["version"] = "<VER>"
        if isinstance(body.get("driver_src"), str) and body["driver_src"]:
            body["driver_src"] = "<SRC>"
    return body


def request(
    base: str,
    method: str,
    path: str,
    payload: Any = None,
    headers: dict[str, str] | None = None,
    raw: bytes | None = None,
) -> dict[str, Any]:
    url = base.rstrip("/") + path
    data = None
    hdrs = {"Accept": "application/json"}
    if raw is not None:
        data = raw
        hdrs["Content-Type"] = "application/json; charset=utf-8"
    elif payload is not None:
        data = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        hdrs["Content-Type"] = "application/json; charset=utf-8"
    if headers:
        hdrs.update(headers)
    req = urllib.request.Request(url, data=data, method=method, headers=hdrs)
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
    # 手机链路不需要外网：配对/进度/离线包/书回传全部走本地夹具
    {"name": "mobile", "seed_books": True, "runner": "mobile"},
    {"name": "comic", "seed_books": True, "seed_comic": True, "runner": "comic"},
    # S6b：内置源全量停用，只用夹具规则源；下载/工具的产物按 PDF 页图哈希比对
    {
        "name": "comic_net",
        "fixture": True,
        "seed_comic_net": True,
        "settings": {"comic_sources": {key: False for key in COMIC_BUILTIN_KEYS}},
        "runner": "comic_net",
    },
    {
        "name": "comic_download",
        "fixture": True,
        "seed_comic_net": True,
        "settings": {"comic_sources": {key: False for key in COMIC_BUILTIN_KEYS}},
        "runner": "comic_download",
    },
    {
        "name": "comic_tools",
        "seed_books": True,
        "settings": {"pdf_quality": "original"},
        "runner": "comic_tools",
    },
    # S7：OPDS 目录/下载、验证中心(仅免浏览器路径)、书源体检
    # 有头浏览器路由(POST /api/verify 等)会弹窗阻塞，一律不进契约，只测参数错误路径
    {"name": "opds", "fixture": True, "seed_opds": True, "runner": "opds"},
    {"name": "verify", "fixture": True, "seed_verify": True, "runner": "verify"},
    {"name": "source_health", "fixture": True, "seed_health": True, "runner": "source_health"},
    # S8a：地址表/体检/TLS 热启停/CA 下载（动态端口、指纹、二维码规范化后比对）
    {"name": "network", "runner": "network"},
    # S8c：隧道守护（假客户端输出地址、启停/日志/配置持久化、配对候选置顶）
    # start_auto 会真的去连公网 ssh 服务，不稳定的外部依赖不进契约
    {"name": "tunnel", "runner": "tunnel"},
    # S8b：内建 sshd（动态端口/密码、真实 SSH 登录与 direct-tcpip 转发）
    {"name": "sshd", "runner": "sshd"},
    # S8d：WebRTC 连接码/hints/主题派生/会话清理/摄像头参数错误（真实 ICE/MQTT 不进契约）
    {
        "name": "webrtc",
        "settings": {
            "webrtc_turn_url": "turn:a.example.test:3478,turns:b.example.test:5349",
            "webrtc_turn_user": "alice",
            "webrtc_turn_pass": "secret",
        },
        "runner": "webrtc",
    },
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


def app_version() -> str:
    text = (ROOT / "novel" / "__init__.py").read_text(encoding="utf-8")
    match = re.search(r'__version__\s*=\s*"([^"]+)"', text)
    if not match:
        raise SystemExit("无法从 novel/__init__.py 读取 __version__")
    return match.group(1)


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


def _pdf_artifacts(path: Path, mask_images: bool = False) -> dict[str, Any]:
    """PDF 产物：页数 + 每页内嵌图片哈希（PDF 容器字节由写出实现决定，不参与对比）。"""
    try:
        from pypdf import PdfReader
        reader = PdfReader(str(path))
        pages = []
        for page in reader.pages:
            shas = []
            try:
                images = list(page.images)
            except Exception:  # noqa: BLE001
                images = []
            for image in images:
                shas.append(_sha(getattr(image, "data", b"") or b""))
            pages.append(shas)
        return {"pages": len(reader.pages), "images": "<MASKED>" if mask_images else pages}
    except Exception:  # noqa: BLE001
        return {"error": "<PDF_PARSE>"}


def _zip_artifacts(path: Path) -> list[dict[str, Any]]:
    entries = []
    with zipfile.ZipFile(path) as archive:
        for name in archive.namelist():
            entries.append({"name": name, "sha256": _sha(archive.read(name))})
    return entries


def _canonical_sha(value: Any) -> str:
    text = json.dumps(value, ensure_ascii=False, sort_keys=True, separators=(",", ":"))
    return hashlib.sha256(text.encode("utf-8")).hexdigest()


def artifact_snapshot(data_dir: Path) -> list[dict[str, Any]]:
    """下载产物：TXT 按归一化文本哈希，EPUB 按条目哈希（容器时间戳无关），
    PDF 按页数+内嵌图哈希，ZIP 按条目哈希，JSON 按规范化内容哈希，封面按原始字节哈希。"""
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
        elif rel.endswith(".pdf"):
            # 压缩产物由各自图像编码器重编码，字节不属契约，只比页数
            items.append({"path": rel, "kind": "pdf",
                          **_pdf_artifacts(path, mask_images="_压缩" in rel)})
        elif rel.endswith(".zip"):
            items.append({"path": rel, "kind": "zip", "entries": _zip_artifacts(path)})
        elif rel.endswith(".json"):
            try:
                parsed = json.loads(raw.decode("utf-8"))
            except ValueError:
                items.append({"path": rel, "kind": "json", "sha256": "<INVALID>", "size": len(raw)})
            else:
                items.append({
                    "path": rel,
                    "kind": "json",
                    "sha256": _canonical_sha(normalize(parsed, data_dir)),
                })
        elif rel.endswith((".txt", ".js")):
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
            # 两端都是「先置终态、再写历史/书架」，留窗口避免把副效应拍成竞态差异
            time.sleep(0.5)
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


def binary_record(
    base: str, label: str, path: str, data_dir: Path, mask_sha: str = ""
) -> dict:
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
        # PIL 现场生成的占位图 / Pillow 重编码的 JPEG 字节不属于契约（只保证是合法图片）
        out["size"] = "<BYTES>" if mask_sha else response["size"]
        out["sha256"] = mask_sha or response["sha256"]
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


MOBILE_UA = "m2-probe/1.0"
MOBILE_DEVICE_ID = "fixture-device-01"
MOBILE_DEVICE_ID2 = "fixture-device-02"


class MobileScrub:
    """抹掉每次运行都不同的值：监听端口、一次性配对码、明文令牌。"""

    def __init__(self, port: int) -> None:
        self.port = port
        self.codes: set[str] = set()
        self.tokens: set[str] = set()

    def __call__(self, value: Any) -> Any:
        if isinstance(value, dict):
            return {key: self(item) for key, item in value.items()}
        if isinstance(value, list):
            return [self(item) for item in value]
        if isinstance(value, str):
            text = value
            for token in self.tokens:
                text = text.replace(token, "<TOKEN>")
            for code in self.codes:
                text = text.replace(f"pair={code}", "pair=<CODE>")
            return text.replace(f":{self.port}", ":<PORT>")
        return value


def fetch_bundle(
    base: str,
    path: str,
    label: str,
    data_dir: Path,
    scrub: MobileScrub,
    mask_page_entries: bool = False,
) -> dict[str, Any]:
    """离线包：ZIP 条目按「JSON 归一化后哈希 / 资源原始字节哈希」比对，不比较压缩容器。"""
    url = base.rstrip("/") + path
    req = urllib.request.Request(
        url, method="GET", headers={"Accept": "*/*", "User-Agent": MOBILE_UA}
    )
    try:
        with urllib.request.urlopen(req, timeout=300) as response:
            raw = response.read()
            status = response.status
            ctype = response.headers.get("Content-Type", "")
            disposition = response.headers.get("Content-Disposition", "")
    except urllib.error.HTTPError as exc:
        raw = exc.read()
        status = exc.code
        ctype = exc.headers.get("Content-Type", "")
        disposition = exc.headers.get("Content-Disposition", "")
    out: dict[str, Any] = {
        "method": "GET",
        "path": label,
        "status": status,
        "content_type": ctype,
        "content_disposition": disposition,
    }
    if "zip" not in ctype.lower():
        if "json" in ctype:
            out["body"] = scrub(normalize_response(label, json.loads(raw.decode("utf-8")), data_dir))
        return out
    manifest = None
    entries: dict[str, str] = {}
    with zipfile.ZipFile(io.BytesIO(raw)) as archive:
        for name in sorted(archive.namelist()):
            data = archive.read(name)
            if name.endswith(".json"):
                obj = normalize(json.loads(data.decode("utf-8")), data_dir)
                if name == "manifest.json":
                    manifest = obj
                canonical = json.dumps(obj, ensure_ascii=False, sort_keys=True).encode("utf-8")
                entries[name] = _sha(canonical)
            elif mask_page_entries and name.startswith("pages/") and name.endswith(".jpg"):
                # 漫画页图由 Pillow 重编码（pypdf 6.x quality="keep"），字节不属契约
                entries[name] = "<PAGE>"
            else:
                entries[name] = _sha(data)
    out["entries"] = entries
    out["manifest"] = manifest
    return out


def run_mobile(base: str, data_dir: Path) -> list[dict[str, Any]]:
    """手机侧全链路：心跳/配对 → 设备 → 进度回传 → 书目/离线包 → 书回传 → 会话 → 撤销/限流。"""
    port = int(base.rsplit(":", 1)[1])
    scrub = MobileScrub(port)
    records: list[dict[str, Any]] = []

    def merge_headers(headers: dict[str, str] | None) -> dict[str, str]:
        merged = {"User-Agent": MOBILE_UA}
        if headers:
            merged.update(headers)
        return merged

    def rec(method: str, label: str, response: dict[str, Any]) -> dict[str, Any]:
        body = response["body"]
        # 先登记本响应里的裸码/令牌，再归一化，否则 uri 里残留的代码串无法擦除
        if isinstance(body, dict):
            if isinstance(body.get("code"), str) and body["code"]:
                scrub.codes.add(body["code"])
            if isinstance(body.get("token"), str) and body["token"]:
                scrub.tokens.add(body["token"])
        records.append({
            "method": method,
            "path": label,
            "status": response["status"],
            "body": scrub(normalize_response(label, body, data_dir)),
        })
        return response

    def get(path: str, label: str, headers: dict[str, str] | None = None) -> dict[str, Any]:
        return rec("GET", label, request(base, "GET", path, headers=merge_headers(headers)))

    def post(
        path: str,
        label: str,
        payload: Any = None,
        headers: dict[str, str] | None = None,
        raw: bytes | None = None,
    ) -> dict[str, Any]:
        return rec(
            "POST", label,
            request(base, "POST", path, payload, headers=merge_headers(headers), raw=raw),
        )

    def upload(name: str, data: bytes, label: str) -> dict[str, Any]:
        return post(
            "/api/mobile/sync/upload?name=" + _fq(name),
            label,
            headers={"Content-Type": "application/octet-stream"},
            raw=data,
        )

    def capture_code(response: dict[str, Any]) -> str:
        body = response["body"]
        if isinstance(body, dict) and isinstance(body.get("code"), str) and body["code"]:
            scrub.codes.add(body["code"])
            return body["code"]
        return ""

    # ---- 心跳 / 配对 ----
    get("/api/mobile/ping", "/api/mobile/ping[anon]")
    post("/api/mobile/pair/start", "/api/mobile/pair/start[bad-base]", {"base_url": "not a url"})
    capture_code(post(
        "/api/mobile/pair/start",
        "/api/mobile/pair/start[host-override]",
        {"base_url": "http://192.168.50.9:9999/"},
    ))
    code = capture_code(post("/api/mobile/pair/start", "/api/mobile/pair/start[default]", {}))
    post("/api/mobile/pair/confirm", "/api/mobile/pair/confirm[bad-code]",
         {"code": "abc", "device_id": MOBILE_DEVICE_ID})
    post("/api/mobile/pair/confirm", "/api/mobile/pair/confirm[bad-device]",
         {"code": code, "device_id": "bad id!"})
    post("/api/mobile/pair/confirm", "/api/mobile/pair/confirm[unknown]",
         {"code": "000000", "device_id": MOBILE_DEVICE_ID})
    granted = post(
        "/api/mobile/pair/confirm",
        "/api/mobile/pair/confirm[success]",
        {"code": code, "device_id": MOBILE_DEVICE_ID, "device_name": "测试手机"},
    )
    token = ""
    if isinstance(granted["body"], dict) and isinstance(granted["body"].get("token"), str):
        token = granted["body"]["token"]
        scrub.tokens.add(token)
    bearer = {"Authorization": "Bearer " + token}
    post("/api/mobile/pair/confirm", "/api/mobile/pair/confirm[reuse]",
         {"code": code, "device_id": MOBILE_DEVICE_ID})
    post("/api/mobile/pair/confirm", "/api/mobile/pair/confirm[bad-json]", raw=b"{not json")

    # ---- 令牌心跳 / 设备 ----
    get("/api/mobile/ping", "/api/mobile/ping[paired]", headers=bearer)
    get("/api/mobile/ping", "/api/mobile/ping[bad-token]",
        headers={"Authorization": "Bearer invalid-token-000000000000"})
    get("/api/mobile/devices", "/api/mobile/devices[after-pair]")

    # ---- 阅读进度回传（设备取 local：本机直连不认令牌） ----
    get("/api/mobile/progress", "/api/mobile/progress[all]")
    post("/api/mobile/progress", "/api/mobile/progress[save]", {
        "book": "novel:星海[夹具源].txt", "kind": "novel", "title": "星海",
        "chapter": "第2章 星潮", "ch": 2, "total": 3, "scroll": 0.4,
    })
    get("/api/mobile/progress?book=" + _fq("novel:星海[夹具源].txt"),
        "/api/mobile/progress[star]")
    get("/api/mobile/progress?book=missing-book&book=" + _fq("url:https://example.test/book/3/"),
        "/api/mobile/progress[filter]")
    post("/api/mobile/progress", "/api/mobile/progress[bad-json]", raw=b"[]")
    post("/api/mobile/progress", "/api/mobile/progress[no-book]", {})
    get("/api/reading_progress", "/api/reading_progress[after-mobile]")
    get("/api/reading_progress?book=" + _fq("novel:演示书.txt"), "/api/reading_progress[one]")

    # ---- 书目 / 离线包 ----
    get("/api/mobile/catalog", "/api/mobile/catalog")
    bundle_cases = (
        ("txt", "/api/mobile/bundle?kind=novel&file=" + _fq("星海[夹具源].txt") + "&sid=probe-sid"),
        ("txt-cached", "/api/mobile/bundle?kind=novel&file=" + _fq("星海[夹具源].txt") + "&sid=probe-sid"),
        ("epub", "/api/mobile/bundle?kind=novel&file=" + _fq("封面测试.epub") + "&sid=probe-sid"),
        ("legacy", "/api/mobile/bundle?kind=novel&file=" + _fq("旧版下载.txt") + "&sid=probe-sid"),
        ("empty", "/api/mobile/bundle?kind=novel&file=" + _fq("空文件.txt")),
        ("weird-kind", "/api/mobile/bundle?kind=weird&file=" + _fq("星海[夹具源].txt")),
        ("missing", "/api/mobile/bundle?kind=novel&file=nope.txt"),
        ("traversal", "/api/mobile/bundle?kind=novel&file=..%2Fconfig.json"),
        ("no-file", "/api/mobile/bundle"),
    )
    for label, path in bundle_cases:
        records.append(fetch_bundle(base, path, f"/api/mobile/bundle[{label}]", data_dir, scrub))

    # ---- 同步会话 ----
    get("/api/sync_status?sid=probe-sid", "/api/sync_status[sid]")
    get("/api/sync_status?sid=probe-sid&hello=1", "/api/sync_status[hello]")
    get("/api/sync_status?sid=unknown-sid", "/api/sync_status[unknown-sid]")
    get("/api/sync_status", "/api/sync_status[all]")

    # ---- 手机书回传 ----
    get("/api/mobile/sync/pending", "/api/mobile/sync/pending[initial]")
    post("/api/mobile/sync/request", "/api/mobile/sync/request", {"sid": "probe-sid"})
    get("/api/mobile/sync/pending", "/api/mobile/sync/pending[requested]")
    get("/api/mobile/sync/local", "/api/mobile/sync/local[empty]")
    book_a = "手机书正文甲。\n".encode("utf-8") * 64
    book_b = "手机书正文乙。\n".encode("utf-8") * 40
    upload("手机书.txt", book_a, "/api/mobile/sync/upload[first]")
    upload("手机书.txt", book_a, "/api/mobile/sync/upload[again]")
    upload("待丢弃.txt", "待丢弃。\n".encode("utf-8") * 8, "/api/mobile/sync/upload[discard-source]")
    upload("bad.pdf", b"%PDF-1.4", "/api/mobile/sync/upload[bad-name]")
    upload("空上传.txt", b"", "/api/mobile/sync/upload[empty]")
    upload("", b"x", "/api/mobile/sync/upload[no-name]")
    get("/api/mobile/sync/local", "/api/mobile/sync/local[staged]")
    post("/api/mobile/sync/import", "/api/mobile/sync/import[first]", {"name": "手机书.txt"})
    post("/api/mobile/sync/import", "/api/mobile/sync/import[gone]", {"name": "手机书.txt"})
    upload("手机书.txt", book_a, "/api/mobile/sync/upload[re-upload]")
    post("/api/mobile/sync/import", "/api/mobile/sync/import[existed]", {"name": "手机书.txt"})
    upload("手机书.txt", book_b, "/api/mobile/sync/upload[different]")
    post("/api/mobile/sync/import", "/api/mobile/sync/import[renamed]", {"name": "手机书.txt"})
    post("/api/mobile/sync/discard", "/api/mobile/sync/discard[ok]", {"name": "待丢弃.txt"})
    post("/api/mobile/sync/discard", "/api/mobile/sync/discard[gone]", {"name": "待丢弃.txt"})
    post("/api/mobile/sync/discard", "/api/mobile/sync/discard[state]", {"name": "_state.json"})
    post("/api/mobile/sync/import", "/api/mobile/sync/import[bad-body]", raw=b"nope")
    post("/api/mobile/sync/import", "/api/mobile/sync/import[missing]", {"name": "missing.txt"})
    get("/api/mobile/sync/local", "/api/mobile/sync/local[clean]")
    post("/api/mobile/sync/ack", "/api/mobile/sync/ack")
    get("/api/mobile/sync/pending", "/api/mobile/sync/pending[acked]")
    post("/api/mobile/sync/request", "/api/mobile/sync/request[bad-body]", raw=b"oops")
    post("/api/mobile/sync/ack", "/api/mobile/sync/ack[again]")

    # ---- 撤销设备 / 配对限流 ----
    post("/api/mobile/devices/revoke", "/api/mobile/devices/revoke[one]",
         {"device_id": MOBILE_DEVICE_ID})
    get("/api/mobile/devices", "/api/mobile/devices[after-revoke]")
    get("/api/mobile/ping", "/api/mobile/ping[revoked]", headers=bearer)
    post("/api/mobile/devices/revoke", "/api/mobile/devices/revoke[missing]",
         {"device_id": "missing-device"})
    code2 = capture_code(post("/api/mobile/pair/start", "/api/mobile/pair/start[second]", {}))
    granted2 = post(
        "/api/mobile/pair/confirm",
        "/api/mobile/pair/confirm[second]",
        {"code": code2, "device_id": MOBILE_DEVICE_ID2, "device_name": "备用机"},
    )
    token2 = ""
    if isinstance(granted2["body"], dict) and isinstance(granted2["body"].get("token"), str):
        token2 = granted2["body"]["token"]
        scrub.tokens.add(token2)
    post("/api/mobile/devices/revoke", "/api/mobile/devices/revoke[all]", {"all": True})
    get("/api/mobile/ping", "/api/mobile/ping[revoked-all]",
        headers={"Authorization": "Bearer " + token2})
    for index in range(13):
        post("/api/mobile/pair/confirm", f"/api/mobile/pair/confirm[rate-{index + 1}]",
             {"code": "000000", "device_id": MOBILE_DEVICE_ID})
    return records


def _comic_rule(key: str, name: str, base: str = "https://example.test/comic2") -> dict[str, Any]:
    return {
        "key": key,
        "name": name,
        "base": base,
        "search": {"url": "/s?q={kw}", "list": ".i", "title": "h2", "href": "a@href"},
        "toc": {"url": "/t/{cid}", "list": "a", "title": "text", "href": "a@href"},
        "pages": {"url": "/p/{eid}", "list": "img", "src": "img@src"},
    }


def run_comic(base: str, data_dir: Path) -> list[dict[str, Any]]:
    """S6 漫画离线核心：源/订阅/书架存储 + PDF 元数据/页图/封面/打包 + 手机漫画离线包。"""
    records: list[dict[str, Any]] = []

    def rec(method: str, path: str, label: str, payload: Any = None,
            raw: bytes | None = None) -> dict[str, Any]:
        response = request(base, method, path, payload, raw=raw)
        item = {
            "method": method,
            "path": label,
            "status": response["status"],
            "body": normalize_response(label, response["body"], data_dir),
        }
        records.append(item)
        return item

    def bin_rec(label: str, path: str, mask: str = "") -> None:
        records.append(binary_record(base, label, path, data_dir, mask_sha=mask))

    def zip_rec(label: str, path: str, mask_pages: bool = False) -> None:
        records.append(fetch_bundle(
            base, path, label, data_dir, lambda value: value, mask_page_entries=mask_pages))

    seed_url = urllib.parse.quote("https://example.test/rules.json", safe="")

    # ---- 漫画源：列表 / 启停 / 导入 ----
    rec("GET", "/api/comic_sources", "/api/comic_sources")
    rec("POST", "/api/comic_source_toggle", "/api/comic_source_toggle[off]",
        {"name": "manhuadb", "enabled": False})
    rec("POST", "/api/comic_source_toggle", "/api/comic_source_toggle[unknown]",
        {"name": "missing", "enabled": True})
    rec("POST", "/api/comic_source_toggle", "/api/comic_source_toggle[bad-body]",
        raw=b"not json")
    rec("POST", "/api/comic_source_toggle", "/api/comic_source_toggle[custom]",
        {"name": "custom_种子源", "enabled": False})
    rec("GET", "/api/comic_sources", "/api/comic_sources[toggled]")
    rec("POST", "/api/comic_source_import", "/api/comic_source_import[missing]",
        {})
    rec("POST", "/api/comic_source_import", "/api/comic_source_import[bad-json]",
        {"json": "{bad"})
    rec("POST", "/api/comic_source_import", "/api/comic_source_import[one]",
        {"json": json.dumps(_comic_rule("custom_导入源", "导入源"), ensure_ascii=False)})
    rec("POST", "/api/comic_source_import", "/api/comic_source_import[array]",
        {"json": json.dumps(
            [
                _comic_rule("custom_导入源", "导入源改名"),
                {"name": "坏源"},
                42,
            ],
            ensure_ascii=False,
        )})
    rec("GET", "/api/comic_sources", "/api/comic_sources[imported]")

    # ---- 订阅：增删查 + pending + 地址修正应用 ----
    rec("GET", "/api/comic_subscriptions", "/api/comic_subscriptions")
    rec("POST", "/api/comic_subscriptions", "/api/comic_subscriptions[missing]", {})
    rec("POST", "/api/comic_subscriptions", "/api/comic_subscriptions[ftp]",
        {"url": "ftp://example.test/x.json"})
    rec("POST", "/api/comic_subscriptions", "/api/comic_subscriptions[add]",
        {"name": "新增订阅", "url": "https://example.test/extra.json",
         "remark": "备注", "file": "sub/rules.json"})
    rec("POST", "/api/comic_subscriptions", "/api/comic_subscriptions[dup]",
        {"url": "https://example.test/extra.json"})
    rec("POST", "/api/comic_subscriptions", "/api/comic_subscriptions[blob]",
        {"url": "https://github.com/u/r/blob/main/c.json"})
    rec("POST", "/api/comic_subscriptions", "/api/comic_subscriptions[bad-body]",
        raw=b"[]")
    rec("GET", "/api/comic_subscriptions", "/api/comic_subscriptions[added]")
    rec("GET", "/api/comic_subscriptions/pending?url=missing",
        "/api/comic_subscriptions/pending[missing]")
    rec("GET", "/api/comic_subscriptions/pending?url=" + seed_url,
        "/api/comic_subscriptions/pending[seed]")
    rec("POST", "/api/comic_base_apply", "/api/comic_base_apply[missing-url]", {})
    rec("POST", "/api/comic_base_apply", "/api/comic_base_apply[unknown-sub]",
        {"url": "https://missing.test/x.json", "keys": []})
    rec("POST", "/api/comic_base_apply", "/api/comic_base_apply[apply]",
        {"url": "https://example.test/rules.json",
         "keys": ["dmzj", "custom_种子源", "unknown"]})
    rec("POST", "/api/comic_base_apply", "/api/comic_base_apply[again]",
        {"url": "https://example.test/rules.json", "keys": ["dmzj"]})
    rec("GET", "/api/comic_subscriptions/pending?url=" + seed_url,
        "/api/comic_subscriptions/pending[applied]")
    rec("GET", "/api/comic_sources", "/api/comic_sources[applied]")
    rec("GET", "/api/comic_subscriptions", "/api/comic_subscriptions[applied]")

    # ---- 漫画书架 ----
    rec("GET", "/api/comic_shelf", "/api/comic_shelf")
    rec("GET", "/api/comic_shelf_backup", "/api/comic_shelf_backup")
    rec("POST", "/api/comic_shelf", "/api/comic_shelf[missing]", {})
    rec("POST", "/api/comic_shelf", "/api/comic_shelf[add]",
        {"title": "新收藏", "source": "mangadex", "comic_id": "new-1",
         "cover": "//img.test/new.jpg"})
    rec("POST", "/api/comic_shelf", "/api/comic_shelf[dup]",
        {"title": "重复标题", "source": "mangadex", "comic_id": "new-1",
         "cover": "https://img.test/other.jpg"})
    rec("POST", "/api/comic_shelf", "/api/comic_shelf[default-source]",
        {"title": "无源收藏", "comic_id": "x-9"})
    rec("POST", "/api/comic_shelf/del", "/api/comic_shelf/del[default-source]",
        {"comic_id": "x-9"})
    rec("POST", "/api/comic_shelf/del", "/api/comic_shelf/del[gone]",
        {"comic_id": "x-9"})
    rec("POST", "/api/comic_shelf_import", "/api/comic_shelf_import[ok]",
        {"shelf": [
            {"title": "导入漫画", "source": "baozimh", "comic_id": "imp-1"},
            {"title": "重复", "source": "mangadex", "comic_id": "abc-1"},
            {"title": "缺ID"},
        ]})
    rec("POST", "/api/comic_shelf_import", "/api/comic_shelf_import[bad-shape]",
        {"shelf": "x"})
    rec("POST", "/api/comic_shelf_import", "/api/comic_shelf_import[bad-body]",
        raw=b"[]")
    rec("GET", "/api/comic_shelf", "/api/comic_shelf[after]")

    # ---- 漫画文件与 PDF 元数据 ----
    rec("GET", "/api/comic_files", "/api/comic_files")
    rec("GET", "/api/comic_pdf_meta?title=" + _fq("图像漫画") + "&file=" + _fq("第1话.pdf"),
        "/api/comic_pdf_meta[chapter]")
    rec("GET", "/api/comic_pdf_meta?title=" + _fq("图像漫画") + "&file=" + _fq("拆分_第1话.pdf"),
        "/api/comic_pdf_meta[split]")
    rec("GET", "/api/comic_pdf_meta?title=" + _fq("图像漫画") + "&file=missing.pdf",
        "/api/comic_pdf_meta[no-current]")
    rec("GET", "/api/comic_pdf_meta?title=" + _fq("合集漫画") + "&file=" + _fq("合集.pdf"),
        "/api/comic_pdf_meta[merged]")
    rec("GET", "/api/comic_pdf_meta?title=" + _fq("无此漫画"),
        "/api/comic_pdf_meta[unknown-book]")
    rec("GET", "/api/comic_pdf_meta", "/api/comic_pdf_meta[missing-title]")
    rec("GET", "/api/comic_page_meta?title=" + _fq("图像漫画") + "&file=" + _fq("第1话.pdf"),
        "/api/comic_page_meta[ok]")
    rec("GET", "/api/comic_page_meta?title=" + _fq("夹具漫画") + "&file=" + _fq("第1话.pdf"),
        "/api/comic_page_meta[plain]")
    rec("GET", "/api/comic_page_meta?title=" + _fq("图像漫画") + "&file=..%2Fconfig.json",
        "/api/comic_page_meta[traversal]")
    rec("GET", "/api/comic_page_meta", "/api/comic_page_meta[missing]")

    # ---- 页图 / 封面（二进制按哈希比对；占位图与 PNG 兜底只比类型） ----
    page_q = "?title=" + _fq("图像漫画") + "&file=" + _fq("第1话.pdf")
    bin_rec("/api/comic_page_image[1]", "/api/comic_page_image" + page_q + "&page=1",
            mask="<PAGE>")
    bin_rec("/api/comic_page_image[3]", "/api/comic_page_image" + page_q + "&page=3",
            mask="<PAGE>")
    bin_rec("/api/comic_page_image[out]", "/api/comic_page_image" + page_q + "&page=99",
            mask="<WHITE>")
    bin_rec("/api/comic_page_image[zero]", "/api/comic_page_image" + page_q + "&page=0",
            mask="<WHITE>")
    bin_rec("/api/comic_page_image[abc]", "/api/comic_page_image" + page_q + "&page=abc",
            mask="<PAGE>")
    bin_rec("/api/comic_page_image[plain]",
            "/api/comic_page_image?title=" + _fq("夹具漫画") + "&file=" + _fq("第1话.pdf"),
            mask="<WHITE>")
    rec("GET", "/api/comic_page_image?title=" + _fq("图像漫画") + "&file=missing.pdf",
        "/api/comic_page_image[missing]")
    bin_rec("/api/comic_cover[jpeg]",
            "/api/comic_cover?title=" + _fq("图像漫画") + "&file=" + _fq("第1话.pdf"))
    bin_rec("/api/comic_cover[second]",
            "/api/comic_cover?title=" + _fq("图像漫画") + "&file=" + _fq("第2话.pdf"))
    rec("GET", "/api/comic_cover?title=" + _fq("图像漫画") + "&file=" + _fq("meta.json"),
        "/api/comic_cover[non-pdf]")
    rec("GET", "/api/comic_cover?title=" + _fq("图像漫画"),
        "/api/comic_cover[missing-file]")
    rec("GET", "/api/comic_cover", "/api/comic_cover[missing-params]")
    rec("GET", "/api/comic_cover?title=" + _fq("图像漫画") + "&file=" + _fq("missing.pdf"),
        "/api/comic_cover[not-found]")

    # ---- 整本打包 ZIP（条目按源 PDF 字节哈希） ----
    zip_rec("/api/comic_pack[ok]", "/api/comic_pack?title=" + _fq("图像漫画"))
    zip_rec("/api/comic_pack[sid]", "/api/comic_pack?title=" + _fq("图像漫画") + "&sid=probe-comic-sid")
    records.append(record(base, "GET", "/api/sync_status?sid=probe-comic-sid",
                          "/api/sync_status[comic-pack]", data_dir))
    rec("GET", "/api/comic_pack?title=" + _fq("无此漫画"), "/api/comic_pack[missing]")
    rec("GET", "/api/comic_pack?title=..%2Fconfig.json", "/api/comic_pack[traversal]")
    rec("GET", "/api/comic_pack", "/api/comic_pack[no-title]")

    # ---- 手机漫画离线包（单话 / 整本） ----
    zip_rec("/api/mobile/bundle[comic]",
            "/api/mobile/bundle?kind=comic&title=" + _fq("图像漫画") + "&file=" + _fq("第1话.pdf"),
            mask_pages=True)
    zip_rec("/api/mobile/bundle[comic-all]",
            "/api/mobile/bundle?kind=comic&title=" + _fq("图像漫画") + "&all=1",
            mask_pages=True)
    rec("GET", "/api/mobile/bundle?kind=comic&title=..%2Fconfig.json&all=1",
        "/api/mobile/bundle[comic-bad-title]")
    rec("GET", "/api/mobile/bundle?kind=comic&title=" + _fq("无此漫画") + "&all=1",
        "/api/mobile/bundle[comic-no-files]")
    rec("GET", "/api/mobile/bundle?kind=comic&title=" + _fq("图像漫画"),
        "/api/mobile/bundle[comic-missing-file]")
    return records


def run_comic_net(base: str, data_dir: Path) -> list[dict[str, Any]]:
    """S6b 漫画网络：源启停 → 搜索/目录/页图/图片代理 → 测速 → 订阅同步/修正 → 书架刷新。"""
    records: list[dict[str, Any]] = []

    def rec(method: str, path: str, label: str, payload: Any = None) -> dict[str, Any]:
        response = request(base, method, path, payload)
        records.append(entry(method, label, response, data_dir))
        return response

    def poll(tid: str, tag: str) -> None:
        records.append(
            entry("GET", f"/api/status?id=<TID>[{tag}]", poll_download(base, tid), data_dir)
        )

    fx = FIXTURE_BASE or "http://fixture.invalid"
    src = "custom_夹具漫画源"
    src_q = urllib.parse.quote(src, safe="")
    off_q = urllib.parse.quote("custom_夹具副源", safe="")
    multi_q = urllib.parse.quote(f"{src},custom_同址源", safe=",")
    err_q = urllib.parse.quote(f"{src},custom_错误404源,custom_错误500源", safe=",")
    dead404_q = urllib.parse.quote("custom_错误404源", safe="")
    dead500_q = urllib.parse.quote("custom_错误500源", safe="")
    kw = urllib.parse.quote(SEARCH_KEYWORD, safe="")
    na = SEARCH_ASCII

    # ---- 源列表与启停 ----
    rec("GET", "/api/comic_sources", "/api/comic_sources[seeded]")
    rec("POST", "/api/comic_source_toggle", "/api/comic_source_toggle[off]",
        {"name": "custom_夹具副源", "enabled": False})
    rec("GET", "/api/comic_search", "/api/comic_search[missing-q]")
    rec("GET", "/api/comic_search?q=" + kw, "/api/comic_search[all-disabled]")
    rec("GET", f"/api/comic_search?q={kw}&source={off_q}", "/api/comic_search[disabled]")
    rec("GET", f"/api/comic_search?q={kw}&source={src_q}", "/api/comic_search[one]")
    rec("GET", f"/api/comic_search?q={na}&source={multi_q}", "/api/comic_search[multi]")
    rec("GET", f"/api/comic_search?q={na}&source={err_q}",
        "/api/comic_search[partial-errors]")
    rec("GET", f"/api/comic_search?q={na}&source={dead404_q}", "/api/comic_search[http-404]")
    rec("GET", f"/api/comic_search?q={na}&source={dead500_q}", "/api/comic_search[http-500]")
    rec("GET", f"/api/comic_search?q={na}&source=missing", "/api/comic_search[unknown]")

    # ---- 异步搜索（批次按轮询时点分批取走，累计后按源排序再比对） ----
    rec("GET", "/api/comic_search_async", "/api/comic_search_async[missing-q]")
    rec("GET", "/api/comic_search_async?q=" + kw, "/api/comic_search_async[all-disabled]")
    async_q = urllib.parse.quote(f"{src},custom_错误500源", safe=",")
    start = rec("GET", f"/api/comic_search_async?q={na}&source={async_q}",
                "/api/comic_search_async[start]")
    start_body = start["body"]
    async_tid = start_body.get("task_id") if isinstance(start_body, dict) else None
    if isinstance(async_tid, str) and async_tid:
        collected: list[Any] = []
        final: dict[str, Any] = {}
        deadline = time.time() + 120
        while time.time() < deadline:
            tick = request(base, "GET", f"/api/comic_search_progress?id={async_tid}")
            poll_body = tick["body"]
            if not isinstance(poll_body, dict):
                break
            collected.extend(poll_body.get("batches") or [])
            if poll_body.get("state") != "running":
                final = poll_body
                break
            time.sleep(0.2)
        if final:
            summary = {
                "state": final.get("state"),
                "done": final.get("done"),
                "total": final.get("total"),
                "sources": final.get("sources"),
                "errors": final.get("errors"),
                "batches": sorted(
                    [{"source_key": b.get("source_key"), "count": len(b.get("items") or [])}
                     for b in collected],
                    key=lambda x: str(x.get("source_key")),
                ),
            }
            records.append(entry("GET", "/api/comic_search_progress?id=<TID>[summary]",
                                 {"status": 200, "body": summary}, data_dir))
        rec("GET", f"/api/comic_search_result?id={async_tid}",
            "/api/comic_search_result[done]")
        rec("GET", f"/api/comic_search_result?id={async_tid}",
            "/api/comic_search_result[gone]")
    rec("GET", "/api/comic_search_progress?id=zzz", "/api/comic_search_progress[missing]")
    rec("GET", "/api/comic_search_result?id=zzz", "/api/comic_search_result[missing]")

    # ---- 目录 / 页图 ----
    rec("GET", "/api/comic_toc", "/api/comic_toc[missing-id]")
    rec("GET", f"/api/comic_toc?id=star-1&source={src_q}", "/api/comic_toc[star]")
    rec("GET", f"/api/comic_toc?id=moon-2&source={src_q}", "/api/comic_toc[moon]")
    rec("GET", f"/api/comic_toc?id=star-1&source={dead404_q}", "/api/comic_toc[http-404]")
    rec("GET", f"/api/comic_toc?id=star-1&source={dead500_q}", "/api/comic_toc[http-500]")
    rec("GET", f"/api/comic_toc?id=star-1&source=missing", "/api/comic_toc[unknown]")
    rec("GET", "/api/comic_pages", "/api/comic_pages[missing-ep]")
    rec("GET", f"/api/comic_pages?comic_id=star-1&ep_id=star-1-1&source={src_q}",
        "/api/comic_pages[star]")
    rec("GET", f"/api/comic_pages?comic_id=moon-2&ep_id=moon-2-1&source={src_q}",
        "/api/comic_pages[moon]")
    rec("GET", f"/api/comic_pages?comic_id=star-1&ep_id=star-1-1&source={dead500_q}",
        "/api/comic_pages[http-500]")
    rec("GET", f"/api/comic_pages?comic_id=star-1&ep_id=star-1-1&source=missing",
        "/api/comic_pages[unknown]")

    # ---- 图片代理（回环/内网被 SSRF 拦截，成功路径无法在本地夹具覆盖） ----
    rec("GET", "/api/comic_img?url=ftp%3A%2F%2Fx", "/api/comic_img[ftp]")
    rec("GET", "/api/comic_img?url=" + urllib.parse.quote(f"{fx}/comic/img/cover1.jpg", safe=""),
        "/api/comic_img[loopback]")
    rec("GET", "/api/comic_img?url=" + urllib.parse.quote("http://192.0.2.1/x.jpg", safe=""),
        "/api/comic_img[private]")

    # ---- 源测速 ----
    rec("POST", "/api/comic_source_test", "/api/comic_source_test[missing]", {})
    rec("POST", "/api/comic_source_test", "/api/comic_source_test[ok]", {"name": src})
    rec("POST", "/api/comic_source_test", "/api/comic_source_test[http-404]",
        {"name": "custom_错误404源"})
    rec("POST", "/api/comic_source_test", "/api/comic_source_test[http-500]",
        {"name": "custom_错误500源"})
    rec("POST", "/api/comic_source_test", "/api/comic_source_test[unknown]", {"name": "missing"})

    # ---- 订阅同步（规则数组 / 地址修正表 / 坏 JSON / 404） ----
    def refresh(label: str, url: str) -> str:
        response = rec("POST", "/api/comic_subscriptions/refresh", label, {"url": url})
        body = response["body"]
        tid = body.get("task_id") if isinstance(body, dict) else None
        return tid if isinstance(tid, str) and tid else ""

    rec("POST", "/api/comic_subscriptions/refresh",
        "/api/comic_subscriptions/refresh[missing-url]", {})
    rec("POST", "/api/comic_subscriptions/refresh",
        "/api/comic_subscriptions/refresh[unknown]",
        {"url": "https://missing.test/x.json"})

    rules_url = f"{fx}/comic/sub-rules.json"
    base_url = f"{fx}/comic/sub-base.json"
    rules_tid = refresh("/api/comic_subscriptions/refresh[rules]", rules_url)
    if rules_tid:
        poll(rules_tid, "rules")
        rec("POST", "/api/task_control", "/api/task_control[refresh-pause]",
            {"id": rules_tid, "action": "pause"})
    rec("GET", "/api/comic_subscriptions/pending?url=" + urllib.parse.quote(rules_url, safe=""),
        "/api/comic_subscriptions/pending[rules]")

    base_tid = refresh("/api/comic_subscriptions/refresh[base]", base_url)
    if base_tid:
        poll(base_tid, "base")
    pending_q = "?url=" + urllib.parse.quote(base_url, safe="")
    rec("GET", "/api/comic_subscriptions/pending" + pending_q,
        "/api/comic_subscriptions/pending[base]")
    rec("POST", "/api/comic_base_apply", "/api/comic_base_apply[apply]",
        {"url": base_url, "keys": ["custom_订阅夹具源", "DMZJ", "unknown"]})
    rec("GET", "/api/comic_subscriptions/pending" + pending_q,
        "/api/comic_subscriptions/pending[applied]")
    rec("POST", "/api/comic_base_apply", "/api/comic_base_apply[again]",
        {"url": base_url, "keys": ["dmzj"]})

    bad_tid = refresh("/api/comic_subscriptions/refresh[bad]", f"{fx}/comic/sub-bad.json")
    if bad_tid:
        poll(bad_tid, "bad")
    gone_tid = refresh("/api/comic_subscriptions/refresh[404]", f"{fx}/comic/sub-404.json")
    if gone_tid:
        poll(gone_tid, "404")

    rec("GET", "/api/comic_subscriptions", "/api/comic_subscriptions[after]")
    rec("GET", "/api/comic_sources", "/api/comic_sources[after]")

    # ---- 漫画书架刷新（check_updates 走夹具目录） ----
    rec("GET", "/api/comic_shelf", "/api/comic_shelf[seeded]")
    rec("POST", "/api/comic_shelf/refresh", "/api/comic_shelf/refresh")
    rec("GET", "/api/comic_shelf", "/api/comic_shelf[refreshed]")
    return records


def run_comic_download(base: str, data_dir: Path) -> list[dict[str, Any]]:
    """S6b 整本下载：三种模式 → 产物 → 任务面板/历史 → 任务控制与最终状态。"""
    records: list[dict[str, Any]] = []

    def rec(method: str, path: str, label: str, payload: Any = None) -> dict[str, Any]:
        response = request(base, method, path, payload)
        records.append(entry(method, label, response, data_dir))
        return response

    src = "custom_夹具漫画源"
    toc = rec("GET", f"/api/comic_toc?id=star-1&source={urllib.parse.quote(src, safe='')}",
              "/api/comic_toc[star]")
    body = toc["body"]
    chapters = body.get("chapters") if isinstance(body, dict) else None
    if not isinstance(chapters, list):
        chapters = []

    last_tid = ""
    for mode in ("per_chapter", "merged", "zip"):
        start = rec("POST", "/api/comic_download", f"/api/comic_download[{mode}]",
                    {"title": "星海漫画", "source": src, "comic_id": "star-1",
                     "chapters": chapters, "mode": mode})
        payload = start["body"]
        tid = payload.get("task_id") if isinstance(payload, dict) else None
        if not isinstance(tid, str) or not tid:
            continue
        last_tid = tid
        records.append(entry("GET", f"/api/status?id=<TID>[{mode}]",
                             poll_download(base, tid), data_dir))

    rec("GET", "/api/tasks_all", "/api/tasks_all")
    rec("GET", "/api/task_history", "/api/task_history")
    rec("GET", f"/api/status?id={last_tid}", "/api/status[last-done]")
    for label, action in (("pause", "pause"), ("resume", "resume"),
                          ("switch", "switch_local"), ("stop", "stop")):
        rec("POST", "/api/task_control", f"/api/task_control[{label}]",
            {"id": last_tid, "action": action})
    rec("GET", f"/api/status?id={last_tid}", "/api/status[stopped]")
    rec("GET", "/api/comic_shelf", "/api/comic_shelf[downloaded]")
    return records


def run_comic_tools(base: str, data_dir: Path) -> list[dict[str, Any]]:
    """S6b 压缩/拆分：设置门禁 → 请求体校验 → 章节/按页拆分与重复调用语义。"""
    records: list[dict[str, Any]] = []

    def rec(method: str, path: str, label: str, payload: Any = None,
            raw: bytes | None = None) -> dict[str, Any]:
        response = request(base, method, path, payload, raw=raw)
        records.append(entry(method, label, response, data_dir))
        return response

    # 场景 settings 为 original：压缩应拒绝并提示先选档位
    rec("POST", "/api/comic_compress", "/api/comic_compress[original]",
        {"title": "图像漫画"})
    rec("POST", "/api/comic_compress", "/api/comic_compress[missing-title]", {})
    rec("POST", "/api/comic_compress", "/api/comic_compress[bad-body]", raw=b"[]")
    rec("POST", "/api/settings", "/api/settings[eco]", {"pdf_quality": "eco"})
    rec("POST", "/api/comic_compress", "/api/comic_compress[unknown]",
        {"title": "无此漫画"})
    rec("POST", "/api/comic_compress", "/api/comic_compress[ok]", {"title": "图像漫画"})
    rec("POST", "/api/comic_compress", "/api/comic_compress[again]", {"title": "图像漫画"})

    rec("POST", "/api/comic_split", "/api/comic_split[missing-title]", {})
    rec("POST", "/api/comic_split", "/api/comic_split[bad-body]", raw=b"[]")
    rec("POST", "/api/comic_split", "/api/comic_split[chapter]", {"title": "合集漫画"})
    rec("POST", "/api/comic_split", "/api/comic_split[chapter-again]",
        {"title": "合集漫画"})
    rec("POST", "/api/comic_split", "/api/comic_split[no-merged-meta]",
        {"title": "图像漫画"})
    rec("POST", "/api/comic_split", "/api/comic_split[paged]",
        {"title": "长卷漫画", "pages_per_part": 5})
    rec("POST", "/api/comic_split", "/api/comic_split[paged-again]",
        {"title": "长卷漫画", "pages_per_part": 5})
    rec("POST", "/api/comic_split", "/api/comic_split[per-low]",
        {"title": "长卷漫画", "pages_per_part": 3})
    rec("POST", "/api/comic_split", "/api/comic_split[per-default]",
        {"title": "长卷漫画"})
    return records


def _s7_rec_factory(base: str, data_dir: Path) -> tuple[list[dict[str, Any]], Any]:
    records: list[dict[str, Any]] = []

    def rec(method: str, path: str, label: str, payload: Any = None,
            raw: bytes | None = None) -> dict[str, Any]:
        response = request(base, method, path, payload, raw=raw)
        records.append(entry(method, label, response, data_dir))
        return response

    return records, rec


def _wait_status(
    base: str, tid: str, predicate, desc: str, timeout: float = 40
) -> dict[str, Any]:
    deadline = time.time() + timeout
    last: dict[str, Any] | None = None
    while time.time() < deadline:
        response = request(base, "GET", f"/api/status?id={tid}")
        last = response
        body = response["body"]
        if response["status"] == 200 and isinstance(body, dict) and predicate(body):
            return body
        time.sleep(0.2)
    raise RuntimeError(f"{desc} 超时：{last}")


def run_opds(base: str, data_dir: Path) -> list[dict[str, Any]]:
    """S7 OPDS：目录解析(1.x/2.x/GBK/坏源/403 cookie 重试) → 下载任务各终态。"""
    records, rec = _s7_rec_factory(base, data_dir)
    fx = FIXTURE_BASE or ""

    def q(url: str) -> str:
        return "/api/opds?url=" + urllib.parse.quote(url, safe="")

    rec("GET", q(fx + "/opds/root.xml"), "/api/opds[root.xml]")
    rec("GET", q(fx + "/opds/list.json"), "/api/opds[list.json]")
    rec("GET", q(fx + "/opds/list-array.json"), "/api/opds[list-array.json]")
    rec("GET", q(fx + "/opds/gbk.xml"), "/api/opds[gbk.xml]")
    rec("GET", q(fx + "/opds/bad.xml"), "/api/opds[bad.xml]")
    rec("GET", q(fx + "/opds/missing.xml"), "/api/opds[missing.xml]")
    rec("GET", q(fx + "/opds/need-cookie.xml"), "/api/opds[need-cookie.xml]")
    rec("GET", q(fx + "/opds/locked.xml"), "/api/opds[locked.xml]")

    rec("POST", "/api/opds_download", "/api/opds_download[bad-body]", raw=b"[]")
    rec("POST", "/api/opds_download", "/api/opds_download[missing-url]", {})

    ready = rec("POST", "/api/opds_download", "/api/opds_download[ready]", {
        "url": fx + "/opds/ready.epub",
        "title": "星海 OPDS",
        "mode": "bogus",
        "cover": fx + "/covers/1.jpg",
    })
    tid = ready["body"].get("task_id") if isinstance(ready["body"], dict) else None
    if isinstance(tid, str) and tid:
        poll_download(base, tid)
        rec("GET", f"/api/status?id={tid}", "/api/status[opds-done]")

    forbidden = rec("POST", "/api/opds_download", "/api/opds_download[forbidden]", {
        "url": fx + "/opds/forbidden", "title": "星海拦截",
    })
    tid = forbidden["body"].get("task_id") if isinstance(forbidden["body"], dict) else None
    if isinstance(tid, str) and tid:
        poll_download(base, tid)
        rec("GET", f"/api/status?id={tid}", "/api/status[opds-403]")

    bad = rec("POST", "/api/opds_download", "/api/opds_download[http400]", {
        "url": fx + "/opds/http400", "title": "星海异常",
    })
    tid = bad["body"].get("task_id") if isinstance(bad["body"], dict) else None
    if isinstance(tid, str) and tid:
        poll_download(base, tid)
        rec("GET", f"/api/status?id={tid}", "/api/status[opds-400]")

    # 202 服务端生成中：轮询键演化 → 切换本地直抓（等 202 日志确认已进入轮询睡眠）
    pending = rec("POST", "/api/opds_download", "/api/opds_download[pending-switch]", {
        "url": fx + "/opds/pending", "title": "星海等待",
    })
    tid = pending["body"].get("task_id") if isinstance(pending["body"], dict) else None
    if isinstance(tid, str) and tid:
        _wait_status(base, tid,
                     lambda b: any("202" in str(x) for x in (b.get("logs") or [])),
                     "等待 202 日志")
        rec("GET", f"/api/status?id={tid}", "/api/status[opds-pending]")
        rec("POST", "/api/task_control", "/api/task_control[opds-switch_local]",
            {"id": tid, "action": "switch_local"})
        _wait_status(base, tid,
                     lambda b: b.get("state") in ("error", "done", "cancelled"),
                     "等待切换结果")
        time.sleep(0.3)
        rec("GET", f"/api/status?id={tid}", "/api/status[opds-switched]")

    # 停止：暂停不受支持 → 恢复无副作用 → 停止后日志出现「已取消」
    pending2 = rec("POST", "/api/opds_download", "/api/opds_download[pending-stop]", {
        "url": fx + "/opds/pending", "title": "星海停止",
    })
    tid = pending2["body"].get("task_id") if isinstance(pending2["body"], dict) else None
    if isinstance(tid, str) and tid:
        _wait_status(base, tid,
                     lambda b: any("202" in str(x) for x in (b.get("logs") or [])),
                     "等待 202 日志(停止)")
        rec("POST", "/api/task_control", "/api/task_control[opds-pause]",
            {"id": tid, "action": "pause"})
        rec("POST", "/api/task_control", "/api/task_control[opds-resume]",
            {"id": tid, "action": "resume"})
        rec("POST", "/api/task_control", "/api/task_control[opds-stop]",
            {"id": tid, "action": "stop"})
        _wait_status(base, tid,
                     lambda b: any("已取消" in str(x) for x in (b.get("logs") or [])),
                     "等待取消日志")
        rec("GET", f"/api/status?id={tid}", "/api/status[opds-stopped]")

    local = rec("POST", "/api/opds_download", "/api/opds_download[local-invalid]", {
        "url": "https://example.test/book/1/", "title": "星海本地", "mode": "local",
    })
    tid = local["body"].get("task_id") if isinstance(local["body"], dict) else None
    if isinstance(tid, str) and tid:
        poll_download(base, tid)
        rec("GET", f"/api/status?id={tid}", "/api/status[opds-local-error]")

    rec("GET", "/api/tasks_active", "/api/tasks_active")
    rec("GET", "/api/tasks_all", "/api/tasks_all")
    rec("GET", "/api/task_history", "/api/task_history")
    rec("GET", "/api/shelf", "/api/shelf")
    rec("GET", "/api/verify_pending", "/api/verify_pending[opds-403]")
    return records


def run_verify(base: str, data_dir: Path) -> list[dict[str, Any]]:
    """S7 验证中心：免浏览器路径(手动 Cookie/列表/删除)；有头浏览器路由不进契约。"""
    records, rec = _s7_rec_factory(base, data_dir)
    fx = FIXTURE_BASE or ""

    rec("GET", "/api/verify_status", "/api/verify_status[seed]")
    rec("GET", "/api/verify_pending", "/api/verify_pending[seed]")
    rec("GET", "/api/verify_capability", "/api/verify_capability")
    rec("POST", "/api/verify_cookie", "/api/verify_cookie[bad-body]", raw=b"[]")
    rec("POST", "/api/verify_cookie", "/api/verify_cookie[missing-url]", {})
    rec("POST", "/api/verify_cookie", "/api/verify_cookie[missing-cookie]",
        {"url": fx + "/verify/ok"})
    rec("POST", "/api/verify_cookie", "/api/verify_cookie[bad-cookie-text]",
        {"url": fx + "/verify/ok", "cookie": "hello"})
    rec("POST", "/api/verify_cookie", "/api/verify_cookie[forbidden]",
        {"url": fx + "/verify/forbidden", "cookie": "cf_clearance=good"})
    rec("POST", "/api/verify_cookie", "/api/verify_cookie[challenge]",
        {"url": fx + "/verify/challenge", "cookie": "cf_clearance=good"})
    rec("POST", "/api/verify_cookie", "/api/verify_cookie[ok]",
        {"url": fx + "/verify/need-cookie", "cookie": "cf_clearance=good",
         "name": "手动验证夹具"})
    rec("GET", "/api/verify_status", "/api/verify_status[after-ok]")
    rec("POST", "/api/verify_cookie", "/api/verify_cookie[header-lines]",
        {"url": fx + "/verify/ok",
         "cookie": "User-Agent: Mozilla/5.0\nAccept: */*\nCookie: cf_clearance=good; sid=9",
         "name": "整行头"})
    rec("GET", "/api/verify_status", "/api/verify_status[after-lines]")
    rec("DELETE", "/api/verify?host=expired.test", "/api/verify[delete-expired]")
    rec("DELETE", "/api/verify?host=expired.test", "/api/verify[delete-expired-again]")
    rec("POST", "/api/verify", "/api/verify[bad-body]", raw=b"[]")
    rec("POST", "/api/verify", "/api/verify[missing-url]", {})
    rec("POST", "/api/opds_challenge", "/api/opds_challenge[bad-body]", raw=b"[]")
    rec("POST", "/api/opds_challenge", "/api/opds_challenge[missing-url]", {})
    rec("POST", "/api/verify_open", "/api/verify_open[bad-body]", raw=b"[]")
    rec("POST", "/api/verify_open", "/api/verify_open[non-http]", {"url": "ftp://x"})
    rec("DELETE", "/api/verify?host=127.0.0.1", "/api/verify[delete-host]")
    rec("GET", "/api/verify_status", "/api/verify_status[empty]")
    rec("GET", "/api/verify_pending", "/api/verify_pending[after]")
    rec("DELETE", "/api/verify_pending?host=expired.test",
        "/api/verify_pending[delete-expired]")
    rec("DELETE", "/api/verify_pending?host=expired.test",
        "/api/verify_pending[delete-again]")
    rec("GET", "/api/verify_pending", "/api/verify_pending[empty]")
    return records


def run_source_health(base: str, data_dir: Path) -> list[dict[str, Any]]:
    """S7 书源体检：初始状态 → 启动 → 409 → 完成/自动停用 → 二次体检只剩活源。"""
    records, rec = _s7_rec_factory(base, data_dir)

    def wait_done(desc: str, timeout: float = 60) -> dict[str, Any]:
        deadline = time.time() + timeout
        last: dict[str, Any] | None = None
        while time.time() < deadline:
            response = request(base, "GET", "/api/source_health_status")
            last = response
            body = response["body"]
            if response["status"] == 200 and isinstance(body, dict) and not body.get("running"):
                return body
            time.sleep(0.2)
        raise RuntimeError(f"{desc} 超时：{last}")

    rec("GET", "/api/source_health_status", "/api/source_health_status[initial]")
    rec("POST", "/api/source_health", "/api/source_health[start]", {})
    rec("POST", "/api/source_health", "/api/source_health[busy]", {})
    wait_done("书源体检第一轮")
    rec("GET", "/api/source_health_status", "/api/source_health_status[done1]")
    rec("GET", "/api/sources", "/api/sources[after-dead]")
    rec("POST", "/api/source_health", "/api/source_health[second]", {})
    wait_done("书源体检第二轮")
    rec("GET", "/api/source_health_status", "/api/source_health_status[done2]")
    return records


def _binary_meta(base: str, path: str) -> dict[str, Any]:
    """二进制端点只记头与 PEM 形态：证书由随机密钥签发，字节哈希不属契约。"""
    url = base.rstrip("/") + path
    req = urllib.request.Request(url, method="GET")
    try:
        with urllib.request.urlopen(req, timeout=60) as response:
            raw = response.read()
            status = response.status
            headers = response.headers
    except urllib.error.HTTPError as exc:
        raw = exc.read()
        status = exc.code
        headers = exc.headers
    body: dict[str, Any] = {
        "content_type": headers.get("Content-Type", ""),
        "content_disposition": headers.get("Content-Disposition", ""),
        "cache_control": headers.get("Cache-Control", ""),
        "pem": raw.startswith(b"-----BEGIN CERTIFICATE-----"),
    }
    if "json" in body["content_type"]:
        try:
            body["body"] = json.loads(raw.decode("utf-8"))
        except ValueError:
            body["body"] = raw.decode("utf-8", "replace")
    return {"status": status, "body": body}


def run_network(base: str, data_dir: Path) -> list[dict[str, Any]]:
    """S8a 网络/TLS：地址表 → 体检 → HTTPS 热开 → CA 下载 → 再体检 → 关闭。

    动态值（端口/指纹/pin/二维码/证书字节）不属契约，统一替换为占位；
    网卡顺序与探测错误文案由实现决定，排序后只比较状态与地址。
    """
    records: list[dict[str, Any]] = []
    port = urllib.parse.urlsplit(base).port or 0
    port_re = re.compile(rf"(?<!\d)(?:{port + 1}|{port})(?!\d)")

    def scrub(value: Any) -> Any:
        if isinstance(value, dict):
            out: dict[str, Any] = {}
            for key, item in value.items():
                if key in ("port", "http_port", "https_port") and str(item).isdigit():
                    out[key] = "<PORT>"
                elif key == "not_after":
                    out[key] = "<TIME>"
                elif key in ("fingerprint", "ca_fingerprint") and isinstance(item, str) and item:
                    out[key] = "<FP>"
                elif key == "pin" and isinstance(item, str) and item:
                    out[key] = "<PIN>"
                elif key == "qr_b64" and isinstance(item, str) and item:
                    out[key] = "<QR>"
                else:
                    out[key] = scrub(item)
            return out
        if isinstance(value, list):
            return [scrub(item) for item in value]
        if isinstance(value, str):
            text = port_re.sub(":<PORT>", value)
            text = re.sub(r"指纹 [0-9A-F:]+…", "指纹 <FP>…", text)
            return re.sub(r"[0-9A-F]{2}(?::[0-9A-F]{2}){2,}", "<FP>", text)
        return value

    def rec(method: str, path: str, label: str | None = None, payload: Any = None,
            doctor: bool = False) -> None:
        response = request(base, method, path, payload)
        body = scrub(normalize_response(label or path, response["body"], data_dir))
        if isinstance(body, dict):
            for key in ("adapters", "candidates"):
                items = body.get(key)
                if isinstance(items, list) and all(isinstance(item, dict) for item in items):
                    body[key] = sorted(items, key=lambda item: str(item.get("ip") or item.get("url") or ""))
            for key in ("ips", "hosts"):
                items = body.get(key)
                if isinstance(items, list) and all(isinstance(item, str) for item in items):
                    body[key] = sorted(items)
            if doctor and isinstance(body.get("checks"), list):
                for check in body["checks"]:
                    if not isinstance(check, dict):
                        continue
                    key = str(check.get("key") or "")
                    detail = str(check.get("detail") or "")
                    if check.get("status") == "fail" and key.startswith("nic:") and " " in detail:
                        # 网卡自连失败的异常文案由连接实现决定，保留地址、抹掉原因
                        check["detail"] = detail.split(" ", 1)[0] + " <ERR>"
                body["checks"] = sorted(body["checks"], key=lambda check: str(check.get("key") or ""))
        records.append({"method": method, "path": label or path, "status": response["status"], "body": body})

    rec("GET", "/api/network?force=1", "/api/network[initial]")
    rec("GET", "/api/net_probe")
    rec("GET", "/api/doctor", "/api/doctor[http]", doctor=True)
    rec("GET", "/api/tls", "/api/tls[initial]")
    records.append({"method": "GET", "path": "/tls/ca.crt[missing]", **_binary_meta(base, "/tls/ca.crt")})
    rec("POST", "/api/tls", "/api/tls[enable]", {"enabled": True})
    rec("GET", "/api/tls", "/api/tls[enabled]")
    rec("GET", "/api/mobile/ping", "/api/mobile/ping[enabled]")
    records.append({"method": "GET", "path": "/tls/ca.crt[present]", **_binary_meta(base, "/tls/ca.crt")})
    rec("GET", "/api/network?force=1", "/api/network[enabled]")
    rec("GET", "/api/doctor", "/api/doctor[https]", doctor=True)
    rec("POST", "/api/tls", "/api/tls[disable]", {"enabled": False})
    rec("GET", "/api/tls", "/api/tls[disabled]")
    rec("GET", "/api/mobile/ping", "/api/mobile/ping[disabled]")
    return records


def run_sshd(base: str, data_dir: Path) -> list[dict[str, Any]]:
    """S8b 内建 SSH：状态/参数校验 → 启用 → 配对 SSH 字段 → 登录与转发 → 重置密码 → 停用。

    动态值（监听端口/密码/配对码）不属契约，统一占位，密码额外校验长度与字母表。
    Python 的 sshd.stop() 只清状态、不断监听，所以停用后不再探测「连不上」。
    """
    global SSHD_PORT
    import paramiko  # noqa: PLC0415

    port = urllib.parse.urlsplit(base).port or 0
    ssh_port = free_port()
    while ssh_port in (port, 2222):
        ssh_port = free_port()
    SSHD_PORT = ssh_port
    alphabet = "abcdefghjkmnpqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789"
    passwords: set[str] = set()
    records: list[dict[str, Any]] = []

    def note_password(value: Any) -> None:
        if not isinstance(value, str) or len(value) != 14 or any(ch not in alphabet for ch in value):
            raise AssertionError(f"sshd 密码不合规: {value!r}")
        passwords.add(value)

    def scrub(value: Any) -> Any:
        if isinstance(value, dict):
            out: dict[str, Any] = {}
            for key, item in value.items():
                if key == "port" and isinstance(item, int) and item == ssh_port:
                    out[key] = "<SSH_PORT>"
                elif key == "target_port" and isinstance(item, int):
                    out[key] = "<PORT>"
                elif key in ("password", "ssh_password") and isinstance(item, str) and item:
                    out[key] = "<SSH_PASSWORD>"
                else:
                    out[key] = scrub(item)
            return out
        if isinstance(value, list):
            return [scrub(item) for item in value]
        if isinstance(value, str):
            text = value
            for secret in passwords:
                text = text.replace(secret, "<SSH_PASSWORD>")
            text = re.sub(r"pair=\d{6}", "pair=<CODE>", text)
            text = text.replace(f":{ssh_port}", ":<SSH_PORT>")
            return text.replace(f":{port}", ":<PORT>")
        return value

    def rec(method: str, path: str, payload: Any = None, label: str | None = None) -> dict[str, Any]:
        response = request(base, method, path, payload)
        body = normalize_response(label or path, response["body"], data_dir)
        if isinstance(body, dict):
            for key in ("password", "ssh_password"):
                item = body.get(key)
                if isinstance(item, str) and item:
                    note_password(item)
            target = body.get("target_port")
            if isinstance(target, int) and target != port:
                raise AssertionError(f"sshd 转发目标异常: {target} != {port}")
        records.append({
            "method": method,
            "path": label or path,
            "status": response["status"],
            "body": scrub(body),
        })
        return response

    def connect() -> "paramiko.Transport":
        transport = paramiko.Transport(("127.0.0.1", ssh_port))
        transport.start_client(timeout=15)
        if not (transport.remote_version or "").startswith("SSH-2.0"):
            raise AssertionError(f"SSH 版本串异常: {transport.remote_version!r}")
        return transport

    def auth(transport: "paramiko.Transport", user: str, password: str) -> str:
        try:
            transport.auth_password(user, password)
            return "accepted"
        except paramiko.AuthenticationException:
            return "rejected"

    def channel_state(transport: "paramiko.Transport", host: str, dest_port: int) -> str:
        try:
            chan = transport.open_channel(
                "direct-tcpip", (host, dest_port), ("127.0.0.1", 0), timeout=15)
        except Exception:  # noqa: BLE001
            return "blocked"
        try:
            chan.settimeout(10)
            try:
                data = chan.recv(64)
            except Exception:  # noqa: BLE001
                data = b""
            return "blocked" if not data else "open"
        finally:
            try:
                chan.close()
            except Exception:  # noqa: BLE001
                pass

    # ---- 初始状态 / 参数校验 ----
    initial = rec("GET", "/api/sshd", label="/api/sshd[initial]")["body"]
    assert initial["ok"] is True and initial["enabled"] is False
    assert initial["running"] is False and initial["port"] == 2222
    assert initial["user"] == "novelist" and initial["available"] is True
    assert initial["error"] == "" and initial["target_port"] == port
    password = initial["password"]

    for label, value in (("port-high", 70000), ("port-low", -1)):
        bad = rec("POST", "/api/sshd", {"enabled": True, "port": value},
                  f"/api/sshd[{label}]")
        assert bad["status"] == 400 and bad["body"]["error"] == "端口需在 1~65535 之间", bad
    text = rec("POST", "/api/sshd", {"enabled": True, "port": "abc"}, "/api/sshd[port-text]")
    assert text["status"] == 500 and text["body"].get("code") == "internal_error", text

    # ---- 启用 ----
    enable = rec("POST", "/api/sshd", {"enabled": True, "port": ssh_port}, "/api/sshd[enable]")["body"]
    assert enable["ok"] is True and enable["enabled"] is True and enable["running"] is True
    assert enable["port"] == ssh_port and enable["user"] == "novelist" and enable["error"] == ""
    assert enable["password"] == password

    enabled = rec("GET", "/api/sshd", label="/api/sshd[enabled]")["body"]
    assert enabled["enabled"] is True and enabled["running"] is True
    assert enabled["port"] == ssh_port and enabled["target_port"] == port
    assert enabled["password"] == password

    # ---- 配对二维码带内建 SSH 通道 ----
    pair = rec("POST", "/api/mobile/pair/start", {"base_url": "http://192.168.50.9:9999/"},
               "/api/mobile/pair/start[sshd]")["body"]
    expected_ssh = f"novelist@192.168.50.9:{ssh_port}"
    assert pair["ssh"] == expected_ssh, pair["ssh"]
    assert pair["ssh_password"] == password
    assert f"&ssh={expected_ssh}" in pair["uri"], pair["uri"]
    assert f"&sshp={password}" in pair["uri"]

    # ---- 真实登录与转发（目标端口一律被改写到本程序服务端口）----
    wrong = connect()
    try:
        records.append({
            "method": "SSH", "path": "ssh[bad-password]", "status": 200,
            "body": {"auth": auth(wrong, "novelist", "wrong-password-0000")},
        })
    finally:
        wrong.close()

    wrong_user = connect()
    try:
        records.append({
            "method": "SSH", "path": "ssh[bad-user]", "status": 200,
            "body": {"auth": auth(wrong_user, "someone", password)},
        })
    finally:
        wrong_user.close()

    client = connect()
    try:
        records.append({
            "method": "SSH", "path": "ssh[login]", "status": 200,
            "body": {"auth": auth(client, "novelist", password)},
        })
        forward: dict[str, Any] = {"http_status": 0, "ping": None}
        try:
            chan = client.open_channel(
                "direct-tcpip", ("127.0.0.1", 1), ("127.0.0.1", 0), timeout=15)
        except Exception:  # noqa: BLE001
            pass
        else:
            try:
                chan.settimeout(20)
                chan.sendall(b"GET /api/ping HTTP/1.0\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n")
                raw = b""
                try:
                    while len(raw) < 65536:
                        chunk = chan.recv(4096)
                        if not chunk:
                            break
                        raw += chunk
                except Exception:  # noqa: BLE001
                    pass
                head, _, payload = raw.partition(b"\r\n\r\n")
                match = re.match(rb"HTTP/1\.[01] (\d{3})", head)
                if match:
                    forward["http_status"] = int(match.group(1))
                try:
                    forward["ping"] = json.loads(payload.decode("utf-8")).get("ok")
                except ValueError:
                    pass
            finally:
                try:
                    chan.close()
                except Exception:  # noqa: BLE001
                    pass
        records.append({
            "method": "SSH", "path": "ssh[forward]", "status": 200, "body": forward,
        })
        records.append({
            "method": "SSH", "path": "ssh[forward-blocked]", "status": 200,
            "body": {"result": channel_state(client, "8.8.8.8", 80)},
        })
        shell = "blocked"
        try:
            session = client.open_session(timeout=15)
        except Exception:  # noqa: BLE001
            pass
        else:
            try:
                session.settimeout(10)
                try:
                    session.exec_command("echo probe-ok")
                    output = session.recv(64)
                except Exception:  # noqa: BLE001
                    output = b""
                if b"probe-ok" in output:
                    shell = "open"
            finally:
                try:
                    session.close()
                except Exception:  # noqa: BLE001
                    pass
        records.append({
            "method": "SSH", "path": "ssh[shell]", "status": 200, "body": {"result": shell},
        })
    finally:
        client.close()

    # ---- 重置密码 / 停用（重置后不依赖运行中的旧闭包，重新启停才验证新密码）----
    reset = rec("POST", "/api/sshd", {"enabled": True, "reset_password": True},
                "/api/sshd[reset]")["body"]
    assert reset["ok"] is True and reset["running"] is True and reset["error"] == ""
    assert reset["port"] == ssh_port and reset["user"] == "novelist"
    new_password = reset["password"]
    assert new_password != password

    after_reset = rec("GET", "/api/sshd", label="/api/sshd[after-reset]")["body"]
    assert after_reset["running"] is True and after_reset["password"] == new_password

    disable = rec("POST", "/api/sshd", {"enabled": False}, "/api/sshd[disable]")["body"]
    assert disable["ok"] is True and disable["enabled"] is False and disable["running"] is False
    assert disable["port"] == ssh_port and disable["user"] == "novelist"
    assert disable["password"] == new_password and disable["error"] == ""

    disabled = rec("GET", "/api/sshd", label="/api/sshd[disabled]")["body"]
    assert disabled["enabled"] is False and disabled["running"] is False
    assert disabled["port"] == ssh_port and disabled["target_port"] == port

    return records


def run_tunnel(base: str, data_dir: Path) -> list[dict[str, Any]]:
    """S8c 隧道：状态/预设 → 启停/已运行/缺路径 → 日志与地址抓取 → 配置持久化 → 配对候选置顶。

    用本解释器跑一个假客户端（输出厂商横幅 + 转发地址后驻留），不依赖外网。
    动态值（pid/uptime/端口/路径）占位；日志顺序由"Other link"标记行收敛后再取。
    """
    port = urllib.parse.urlsplit(base).port or 0
    script = data_dir / "fake_tunnel.py"
    script.write_text(
        "import time\n"
        "print('Fake tunnel console', flush=True)\n"
        "print('Dashboard: https://natapp.cn/console', flush=True)\n"
        "print('Forwarding HTTP traffic from https://abc-def.example.net/', flush=True)\n"
        "print('Other link https://later.example.org/path/', flush=True)\n"
        "time.sleep(600)\n",
        encoding="utf-8",
    )
    py = sys.executable
    args_text = f'-u {script.as_posix()} "arg with space" -tag=值'
    records: list[dict[str, Any]] = []

    def scrub(value: Any) -> Any:
        if isinstance(value, dict):
            out: dict[str, Any] = {}
            for key, item in value.items():
                if key == "pid" and isinstance(item, int):
                    out[key] = "<PID>"
                elif key == "uptime":
                    out[key] = "<S>"
                elif key == "clients" and isinstance(item, list):
                    out[key] = sorted(
                        (scrub(entry) for entry in item),
                        key=lambda entry: str(entry.get("path") if isinstance(entry, dict) else entry),
                    )
                else:
                    out[key] = scrub(item)
            return out
        if isinstance(value, list):
            return [scrub(item) for item in value]
        if isinstance(value, str):
            text = re.sub(r"(pid=)\d+", r"\1<PID>", value)
            if port:
                text = re.sub(rf"(?<!\d){port}(?!\d)", "<PORT>", text)
            return text
        return value

    def rec(method: str, path: str, label: str, payload: Any = None,
            raw: bytes | None = None) -> dict[str, Any]:
        response = request(base, method, path, payload, raw=raw)
        body = scrub(normalize_response(label, response["body"], data_dir))
        records.append({
            "method": method,
            "path": label,
            "status": response["status"],
            "body": body,
        })
        return response

    def wait_status(marker_count: int) -> dict[str, Any]:
        deadline = time.time() + 20
        last: dict[str, Any] = {}
        while time.time() < deadline:
            body = request(base, "GET", "/api/tunnel")["body"]
            if isinstance(body, dict):
                last = body
                tail = body.get("log_tail") or []
                marks = sum(1 for line in tail if isinstance(line, str) and "Other link" in line)
                if str(body.get("url") or "") and marks >= marker_count:
                    return body
            time.sleep(0.1)
        raise AssertionError(f"隧道未在时限内抓到地址/日志: marker={marker_count} state={last}")

    def set_status(body: dict[str, Any], label: str) -> None:
        records.append({
            "method": "GET",
            "path": label,
            "status": 200,
            "body": scrub(normalize_response(label, body, data_dir)),
        })

    # ---- 初始状态 / 厂商预设 ----
    initial = rec("GET", "/api/tunnel", "/api/tunnel[initial]")["body"]
    assert initial["running"] is False and initial["url"] == ""
    assert initial["cmd"] == "" and initial["args"] == [] and initial["pid"] is None
    assert initial["restart_count"] == 0 and initial["uptime"] == 0
    assert initial["log_tail"] == []
    assert initial["config"] == {
        "cmd": "",
        "args": [],
        "url_regex": (
            r"(?:https?://[a-zA-Z0-9][a-zA-Z0-9._-]*\.[a-zA-Z]{2,}"
            r"(?::\d{1,5})?(?:/[^\s\"']*)?)"
        ),
    }, initial["config"]

    presets = rec("GET", "/api/tunnel_presets", "/api/tunnel_presets")["body"]
    assert presets["ok"] is True
    assert set(presets["providers"]) == {"sakura", "cpolar", "natapp", "frp", "custom"}
    for item in presets["clients"]:
        assert set(item) == {"path", "name", "provider"}, item

    # ---- 参数校验 ----
    rec("POST", "/api/tunnel", "/api/tunnel[bad-json]", raw=b"{not json")
    rec("POST", "/api/tunnel", "/api/tunnel[no-body]", raw=None)
    rec("POST", "/api/tunnel", "/api/tunnel[unknown]", {"action": "zzz"})
    empty = rec("POST", "/api/tunnel", "/api/tunnel[start-empty]", {"action": "start"})["body"]
    assert empty["ok"] is False and "未填写隧道客户端路径" in empty["error"]
    missing = rec("POST", "/api/tunnel", "/api/tunnel[start-missing]",
                  {"action": "start", "cmd": str(data_dir / "no-such-tunnel.exe")})["body"]
    assert missing["ok"] is False and missing["error"].startswith("找不到客户端:")

    # ---- 启动：地址抓取（厂商横幅排除 / forwarding 覆盖 / 末尾斜杠剥离）----
    started = rec("POST", "/api/tunnel", "/api/tunnel[start]",
                  {"action": "start", "cmd": py, "args": args_text})["body"]
    assert started["ok"] is True and started["running"] is True
    assert started["url"] == "" and isinstance(started["pid"], int)
    running = wait_status(1)
    assert running["running"] is True
    assert running["url"] == "https://abc-def.example.net", running["url"]
    assert running["restart_count"] == 0
    assert running["cmd"] == py and running["args"] == ["-u", script.as_posix(),
                                                       '"arg with space"', "-tag=值"]
    assert running["config"]["cmd"] == py
    assert running["config"]["url_regex"].startswith("(?:https?://")
    set_status(running, "/api/tunnel[running]")

    # 已运行时再启动：返回当前地址，不重启
    # （注意：路由在 ok 时会持久化本次请求参数，所以这里重复传 args，避免覆盖已保存配置）
    again = rec("POST", "/api/tunnel", "/api/tunnel[already]",
                {"action": "start", "cmd": py, "args": args_text})["body"]
    assert again["ok"] is True and again["running"] is True
    assert again["url"] == "https://abc-def.example.net"
    assert again["error"] == "隧道已在运行" and "pid" not in again

    # 配对候选：base 地址在前，隧道公网地址紧随其后（手机不在局域网时的首选）
    pair = request(base, "POST", "/api/mobile/pair/start",
                   {"base_url": "http://192.168.50.9:9999/"})["body"]
    candidates = pair.get("candidates") if isinstance(pair, dict) else None
    assert isinstance(candidates, list) and len(candidates) >= 2, pair
    assert candidates[1] == "https://abc-def.example.net", candidates
    records.append({
        "method": "POST",
        "path": "/api/mobile/pair/start[tunnel-first]",
        "status": 200,
        "body": {"first": scrub(normalize_response("x", candidates[0], data_dir)),
                 "second": candidates[1]},
    })

    rec("GET", "/api/settings", "/api/settings[after-start]")

    # ---- 停止 / 保存的配置回退启动 ----
    stop = rec("POST", "/api/tunnel", "/api/tunnel[stop]", {"action": "stop"})["body"]
    assert stop == {"ok": True, "running": False}, stop
    stopped = rec("GET", "/api/tunnel", "/api/tunnel[stopped]")["body"]
    assert stopped["running"] is False and stopped["url"] == "" and stopped["pid"] is None
    assert stopped["uptime"] == 0 and stopped["restart_count"] == 0
    assert stopped["config"]["cmd"] == py and stopped["config"]["args"][0] == "-u"

    resumed = rec("POST", "/api/tunnel", "/api/tunnel[resume]", {"action": "start"})["body"]
    assert resumed["ok"] is True and resumed["running"] is True and resumed["url"] == ""
    set_status(wait_status(2), "/api/tunnel[resumed]")
    rec("POST", "/api/tunnel", "/api/tunnel[stop2]", {"action": "stop"})

    # ---- 非法正则回退默认值 ----
    bad_regex = rec("POST", "/api/tunnel", "/api/tunnel[bad-regex]",
                    {"action": "start", "cmd": py, "args": args_text,
                     "url_regex": "["})["body"]
    assert bad_regex["ok"] is True
    third = wait_status(3)
    assert third["config"]["url_regex"].startswith("(?:https?://"), third["config"]
    set_status(third, "/api/tunnel[bad-regex-running]")
    final = rec("POST", "/api/tunnel", "/api/tunnel[stop3]", {"action": "stop"})["body"]
    assert final == {"ok": True, "running": False}, final
    return records


def run_webrtc(base: str, data_dir: Path) -> list[dict[str, Any]]:
    """S8d WebRTC：连接码/hints/主题派生、会话清理、参数错误、cam 未就绪。

    SDP/QR 字节与真实 ICE/MQTT/摄像头依赖外部环境，不进契约；这里比对
    稳定语义：包装前缀、hints、topic、会话生命周期与事件文本。
    """
    records: list[dict[str, Any]] = []
    session_ids: set[str] = set()

    def scrub_text(value: str) -> str:
        value = re.sub(r"^\[\d{2}:\d{2}:\d{2}\] ", "", value)
        for sid in session_ids:
            value = value.replace(sid, "<SID>")
        return re.sub(r"\b[0-9a-f]{10}\b", "<SID>", value)

    def scrub_status(body: dict[str, Any]) -> dict[str, Any]:
        assert isinstance(body, dict), body
        sessions = []
        for item in body.get("sessions") or []:
            session_ids.add(item["session"])
            sessions.append({
                "session": "<SID>",
                "connected": item["connected"],
                "answer_ok": item["answer_ok"],
                "age": "<AGE>",
                "activity": "<ACTIVITY>",
            })
        cam = body.get("cam") or {}
        signal = body.get("signal") or {}
        return {
            "available": body.get("available"),
            "sessions": sessions,
            "connected_count": body.get("connected_count"),
            "events": [scrub_text(line) for line in body.get("events") or []],
            "cam": {
                "available": cam.get("available"),
                "running": cam.get("running"),
                "frames": "<FRAMES>",
                "error": cam.get("error"),
            },
            "signal": {
                "topic": signal.get("topic"),
                "brokers": [entry.get("url") for entry in signal.get("brokers") or []],
                "online": "<ONLINE>",
            },
        }

    def scrub_offer(body: dict[str, Any]) -> dict[str, Any]:
        assert body.get("ok") is True, body
        sid = body["session"]
        assert isinstance(sid, str) and re.fullmatch(r"[0-9a-f]{10}", sid), sid
        session_ids.add(sid)
        offer = body["offer"]
        assert body.get("qr_text") == offer.rsplit("#", 1)[0], body
        wrapped, _, hint = offer.partition("#")
        prefix = "novelist-wrtc://v1/"
        assert wrapped.startswith(prefix), wrapped[:40]
        b64 = wrapped[len(prefix):]
        hints = json.loads(base64.urlsafe_b64decode(hint + "=" * (-len(hint) % 4)))
        sdp = zlib.decompress(base64.urlsafe_b64decode(b64 + "=" * (-len(b64) % 4))).decode()
        assert sdp.startswith("v=0"), sdp[:40]
        assert "m=application" in sdp
        assert body.get("signal_auto") is True, body
        expected_topic = (
            "novelist-wrtc/v1/" + hashlib.sha256(b64.encode("utf-8")).hexdigest()[:24]
        )
        assert body.get("signal_topic") == expected_topic, body.get("signal_topic")
        qr = body.get("qr_b64")
        assert isinstance(qr, str) and qr, "二维码为空"
        return {
            "ok": True,
            "session": "<SID>",
            "offer_prefix": prefix,
            "sdp_ok": True,
            "hints": hints,
            "qr_b64": "<QR>",
            "qr_text_is_offer": True,
            "signal_auto": True,
            "signal_topic": "<TOPIC>",
        }

    def rec(method: str, path: str, label: str, payload: Any = None,
            raw: bytes | None = None, status_scrub: bool = False) -> dict[str, Any]:
        response = request(base, method, path, payload, raw=raw)
        body = response["body"]
        if status_scrub:
            body = scrub_status(body) if isinstance(body, dict) else body
        records.append({
            "method": method,
            "path": label,
            "status": response["status"],
            "body": body,
        })
        return {"status": response["status"], "body": body}

    # ---- 初始状态：无会话、摄像头未运行、信令未订阅 ----
    initial = rec("GET", "/api/webrtc/status", "/api/webrtc/status[initial]",
                  status_scrub=True)["body"]
    assert initial["available"] is True, initial
    assert initial["sessions"] == [] and initial["connected_count"] == 0, initial
    assert initial["events"] == [], initial
    assert initial["cam"] == {
        "available": True, "running": False, "frames": "<FRAMES>", "error": "",
    }, initial
    assert initial["signal"] == {
        "topic": "", "brokers": [], "online": "<ONLINE>",
    }, initial

    # ---- 无等待会话时：摄像头/参数错误都不应真的开摄像头 ----
    cam_empty = rec("POST", "/api/webrtc/cam", "/api/webrtc/cam[start-empty]",
                    {"action": "start"})["body"]
    assert cam_empty == {
        "ok": False, "error": "还没有等待连接的会话,请先点「生成连接码」",
    }, cam_empty
    stop_cam = rec("POST", "/api/webrtc/cam", "/api/webrtc/cam[stop]",
                   {"action": "stop"})["body"]
    assert stop_cam == {"ok": True, "running": False}, stop_cam
    rec("POST", "/api/webrtc/cam", "/api/webrtc/cam[unknown]", {"action": "zzz"})
    rec("POST", "/api/webrtc/cam", "/api/webrtc/cam[bad-json]", raw=b"{not json")

    # ---- 第一个连接码：解析 hints / 主题 / 状态 ----
    offer_a = rec("GET", "/api/webrtc/offer", "/api/webrtc/offer[first]")["body"]
    records[-1]["body"] = scrub_offer(offer_a)
    sid_a = offer_a["session"]
    topic_a = offer_a["signal_topic"]
    normalized = records[-1]["body"]
    assert normalized["hints"] == {
        "stun": [
            "stun:stun.l.google.com:19302",
            "stun:stun1.l.google.com:19302",
            "stun:stun.miwifi.com:3478",
        ],
        "turn": {
            "urls": ["turn:a.example.test:3478", "turns:b.example.test:5349"],
            "user": "alice",
            "pass": "secret",
        },
    }, normalized["hints"]

    status_a = rec("GET", "/api/webrtc/status", "/api/webrtc/status[first]",
                   status_scrub=True)["body"]
    assert status_a["sessions"] == [{
        "session": "<SID>", "connected": False, "answer_ok": False,
        "age": "<AGE>", "activity": "<ACTIVITY>",
    }], status_a
    assert status_a["connected_count"] == 0
    assert status_a["events"] == ["会话 <SID> 已生成 offer"], status_a
    assert status_a["signal"]["topic"] == topic_a, status_a
    status_a["signal"]["topic"] = "<TOPIC>"
    assert status_a["signal"]["brokers"] == [
        "wss://broker-cn.emqx.io:8084/mqtt",
        "wss://broker.emqx.io:8084/mqtt",
        "wss://test.mosquitto.org:8081/mqtt",
    ], status_a["signal"]["brokers"]

    # ---- answer 参数错误 ----
    rec("POST", "/api/webrtc/answer", "/api/webrtc/answer[empty]")
    rec("POST", "/api/webrtc/answer", "/api/webrtc/answer[bad-json]", raw=b"{not json")
    rec("POST", "/api/webrtc/answer", "/api/webrtc/answer[missing]",
        {"session": sid_a})
    missing_session = rec("POST", "/api/webrtc/answer", "/api/webrtc/answer[missing-session]",
                          {"session": "nope", "answer_b64": "AAAA"})["body"]
    assert missing_session == {
        "ok": False, "error": "会话不存在或已过期,请重新生成",
    }, missing_session
    bad_answer = rec("POST", "/api/webrtc/answer", "/api/webrtc/answer[bad-b64]",
                     {"session": sid_a, "answer_b64": "not-base64"})["body"]
    assert bad_answer == {"ok": False, "error": "answer 解码失败"}, bad_answer

    # ---- 第二个连接码：清理旧等待会话 ----
    offer_b = rec("GET", "/api/webrtc/offer", "/api/webrtc/offer[second]")["body"]
    records[-1]["body"] = scrub_offer(offer_b)
    sid_b = offer_b["session"]
    status_b = rec("GET", "/api/webrtc/status", "/api/webrtc/status[second]",
                   status_scrub=True)["body"]
    assert status_b["signal"]["topic"] == offer_b["signal_topic"], status_b
    status_b["signal"]["topic"] = "<TOPIC>"
    assert len(status_b["sessions"]) == 1, status_b
    assert status_b["events"] == [
        "会话 <SID> 已生成 offer",
        "清理 1 个未连接会话",
        "会话 <SID> 已生成 offer",
    ], status_b

    # ---- 断开指定会话 → 无等待会话时自动停信令 ----
    dropped = rec("POST", "/api/webrtc/stop", "/api/webrtc/stop[one]",
                  {"session": sid_b})["body"]
    assert dropped == {"ok": True}, dropped
    status_c = rec("GET", "/api/webrtc/status", "/api/webrtc/status[after-drop]",
                   status_scrub=True)["body"]
    assert status_c["sessions"] == [] and status_c["connected_count"] == 0, status_c
    assert status_c["signal"]["topic"] == "" and status_c["signal"]["brokers"] == [], status_c

    # ---- 断开全部（已空）与不存在会话 ----
    drop_all = rec("POST", "/api/webrtc/stop", "/api/webrtc/stop[all-empty]",
                   {"session": "__all__"})["body"]
    assert drop_all == {"ok": True, "dropped": 0}, drop_all
    stop_missing = rec("POST", "/api/webrtc/stop", "/api/webrtc/stop[missing]",
                       {"session": "nope"})["body"]
    assert stop_missing == {"ok": False, "error": "会话不存在"}, stop_missing

    # ---- 全部结束后再点摄像头：仍应提示先建会话 ----
    cam_after = rec("POST", "/api/webrtc/cam", "/api/webrtc/cam[start-after-stop]",
                    {"action": "start"})["body"]
    assert cam_after == {
        "ok": False, "error": "还没有等待连接的会话,请先点「生成连接码」",
    }, cam_after
    final = rec("GET", "/api/webrtc/status", "/api/webrtc/status[final]",
                status_scrub=True)["body"]
    assert final["sessions"] == [] and final["cam"]["running"] is False, final
    return records


DOWN_RUNNERS = {
    "download_txt": run_download_txt,
    "download_epub": run_download_epub,
    "task_control": run_task_control,
    "files": run_files,
    "read": run_read,
    "epub": run_epub,
    "cover": run_cover,
    "mobile": run_mobile,
    "comic": run_comic,
    "comic_net": run_comic_net,
    "comic_download": run_comic_download,
    "comic_tools": run_comic_tools,
    "opds": run_opds,
    "verify": run_verify,
    "source_health": run_source_health,
    "network": run_network,
    "tunnel": run_tunnel,
    "sshd": run_sshd,
    "webrtc": run_webrtc,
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
                patch = {"proxy": "", "search_timeout": 30}
                patch.update(scenario.get("settings") or {})
                seed(data_dir, search_sources(fixture.base), patch)
            else:
                seed(data_dir, settings_patch=scenario.get("settings"))
            if scenario.get("seed_books"):
                seed_books(data_dir)
            if scenario.get("seed_comic"):
                seed_comic_state(data_dir)
            if scenario.get("seed_comic_net"):
                seed_comic_net_state(data_dir)
            if scenario.get("seed_opds"):
                seed_opds_state(data_dir)
            if scenario.get("seed_health") and fixture is not None:
                patch = {"proxy": "", "search_timeout": 30}
                patch.update(scenario.get("settings") or {})
                seed_health_state(data_dir, fixture.base, patch)
            if scenario.get("seed_verify") and fixture is not None:
                seed_verify_state(data_dir, fixture.base)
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
                command = [
                    str(csharp_exe),
                    "--data-dir", str(data_dir),
                    "--port", str(port),
                    "--app-version", app_version(),
                    "--web-root", str(ROOT / "static"),
                ]
                cwd = csharp_exe.parent
            env = os.environ.copy()
            env["NOVEL_DATA_DIR"] = str(data_dir)
            env["PYTHONUTF8"] = "1"
            if target == "csharp" and "DOTNET_ROOT" not in env:
                # 本机 .NET 10 装在用户目录，框架依赖 exe 靠它定位运行时
                local_dotnet = Path(os.environ.get("USERPROFILE", "")) / ".dotnet"
                if (local_dotnet / "shared").exists():
                    env["DOTNET_ROOT"] = str(local_dotnet)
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