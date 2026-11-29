#!/usr/bin/env python3
"""搜索/下载契约用的本地书源夹具（不访问真实站点）。

路由：
  GET  /search?q=      span.name 结构，含封面/简介/无关结果
  GET  /fallback?q=    无 span.name，仅靠 book_href_pattern 回退匹配
  GET  /gbk?q=         GBK 编码、响应头不带 charset（验证书源 charset 兜底）
  POST /post           form 表单搜索（param=q）
  GET  /empty?q=       无匹配结果
  GET  /book/1/        详情页（h1/og:image/meta description/h2 全部章节 + 3 章）
  GET  /chapter/1..3/  正文页（div#content，含噪声行与广告行）
  GET  /covers/1.jpg   封面（固定 JPEG 字节）

漫画契约路由（S6b）：
  GET  /comic/search?q=      Cimoc selector 搜索页（li.item / split_href / title_replace）
  GET  /m/<cid>/             Cimoc 目录页（ul.chapters，data-ch/data-vol）
  GET  /m/<cid>/<ep>/        Cimoc 页图页（regex 提取，含转义/重复/相对/广告项）
  GET  /comic/img/<n>.jpg    漫画页/封面图（APP15 填充撑过 1000B 图片下限）
  GET  /comic/sub-rules.json 规则订阅（1 条有效 + 1 条缺 base）
  GET  /comic/sub-base.json  地址修正表（dmzj v2 让位 / 同址跳过 / 未收录）
  GET  /comic/sub-bad.json   非 JSON 订阅内容
  GET  /comic/sub-404.json   404 订阅
  GET  /comic/manga-status/<code> 固定状态码（测 4xx/5xx 错误语义）
所有页面都带 `?q=` 回显标题，便于排查；端口由调用方分配。
"""
from __future__ import annotations

import base64
import json
import re
import struct
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import parse_qs, urlparse

_JPEG = base64.b64decode(
    "/9j/4AAQSkZJRgABAQEAYABgAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDAsLDBkSEw8UHRofHh0a"
    "HBwgJC4nICIsIxwcKDcpLDAxNDQ0Hyc5PTgyPC4zNDL/wAALCAABAAEBAREA/8QAFAABAAAAAAAA"
    "AAAAAAAAAAAACf/EABQQAQAAAAAAAAAAAAAAAAAAAAD/2gAIAQEAAD8AVN//2Q=="
)


def _utf8_page(title: str, body: str) -> bytes:
    return (
        "<html><head><meta charset=\"utf-8\"><title>"
        + title
        + "</title></head><body><ul>"
        + body
        + "</ul></body></html>"
    ).encode("utf-8")


def _gbk_page(title: str, body: str) -> bytes:
    return (
        "<html><head><meta charset=\"gbk\"><title>"
        + title
        + "</title></head><body><ul>"
        + body
        + "</ul></body></html>"
    ).encode("gbk")


def _span_item(href: str, title: str, cover: str = "", desc: str = "") -> str:
    img = f'<img src="{cover}">' if cover else ""
    p = f"<p>{desc}</p>" if desc else ""
    return f'<li>{img}<span class="name"><a href="{href}" title="{title}">{title}</a></span>{p}</li>'


def _book_page() -> bytes:
    body = (
        "<h1>星海</h1>"
        '<meta property="og:image" content="/covers/1.jpg">'
        '<meta name="description" content="星海是一部用于契约测试的小说。">'
        "<h2>全部章节</h2>"
        "<ul>"
        '<li><a href="/chapter/1/">第1章 星火</a></li>'
        '<li><a href="/chapter/2/">第2章 暗流</a></li>'
        '<li><a href="/chapter/3/">第3章 归途</a></li>'
        "</ul>"
    )
    return (
        '<html><head><meta charset="utf-8"><title>星海_最新章节列表</title>'
        "</head><body>" + body + "</body></html>"
    ).encode("utf-8")


def _chapter_page(idx: int) -> bytes:
    body = (
        f"<p>第{idx}章正文第一段，星海翻涌，测试文本片段甲。</p>"
        f"<p>第{idx}章正文第二段，风起云涌，测试文本片段乙。</p>"
        "<p>一秒记住【测试夹具站点】，精彩无弹窗。</p>"
        "<p>本章由广告位赞助更新。</p>"
        f"<p>第{idx}章正文第三段，落笔终章，测试文本片段丙。</p>"
    )
    return (
        f'<html><head><meta charset="utf-8"><title>第{idx}章</title></head>'
        f'<body><div id="content">{body}</div></body></html>'
    ).encode("utf-8")


_JPEG_16 = base64.b64decode(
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


def comic_jpeg(name: str) -> bytes:
    """漫画页/封面图：16×16（img2pdf 要求页宽 ≥3pt），SOI 后插 APP15 段把体积撑到 1000B 以上
    （两端 fetcher 都会丢弃过小响应）。"""
    payload = (("M2-COMIC:" + name + "|").encode("ascii")) * 64
    segment = b"\xff\xef" + struct.pack(">H", len(payload) + 2) + payload
    return _JPEG_16[:2] + segment + _JPEG_16[2:]


def comic_rule(base: str, name: str, reverse: bool = True) -> dict:
    """完整 Cimoc 规则：搜索/目录/页图全部指向本夹具。

    目录 reverse 默认 True（star 源倒序返回两话），副源传 False 覆盖正序。
    """
    return {
        "name": name,
        "base": base,
        "search": {
            "url": "{base}/comic/search",
            "params": {"q": "{kw}"},
            "parse": {
                "type": "selector",
                "selector": "li.item",
                "fields": {
                    "id": "a split_href:1",
                    "title": "a attr:title",
                    "cover": "img attr:src",
                    "desc": "p text",
                },
                "title_replace": [["（全）", ""]],
            },
        },
        "toc": {
            "url": "{base}/m/{cid}/",
            "parse": {
                "type": "selector",
                "selector": "ul.chapters li",
                "fields": {
                    "id": "a split_href:2",
                    "title": "a attr:title",
                    "chapter": "a attr:data-ch",
                    "tag": "a attr:data-vol",
                },
                "reverse": reverse,
            },
        },
        "pages": {
            "url": "{base}/m/{cid}/{ep}/",
            "parse": {
                "type": "regex",
                "url_regex": "https?:[^\"'\\s]+?\\.jpg[^\"'\\s]*",
                "url_exclude": ["ad=1"],
            },
        },
    }


def _request_root(handler: BaseHTTPRequestHandler) -> str:
    host = handler.headers.get("Host") or f"127.0.0.1:{handler.server.server_address[1]}"
    return f"http://{host}"


class _Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, fmt, *args):  # noqa: A003
        pass

    def _send(self, data: bytes, content_type: str = "text/html") -> None:
        self.send_response(200)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def do_GET(self) -> None:  # noqa: N802
        parsed = urlparse(self.path)
        query = parse_qs(parsed.query)
        q = (query.get("q") or [""])[0]
        if parsed.path == "/search":
            body = (
                _span_item("/book/1/", f"{q} 全集下载", "/covers/1.jpg", f"作者：张三 关键词 {q}")
                + _span_item("/book/2/", f"{q}之梦", "/covers/2.jpg", f"简介：一段关于{q}的旅程")
                + _span_item("/book/3/", "无关书籍", "", "这本不该出现")
            )
            self._send(_utf8_page(f"搜索 {q}", body))
            return
        if parsed.path == "/fallback":
            body = (
                f'<li><img src="/covers/9.jpg"><a href="/book/9/">{q}传</a>'
                f"<p>链接模式的简介 {q}</p></li>"
                f'<li><a href="/other/1/">{q}广告位</a></li>'
            )
            self._send(_utf8_page(f"回退 {q}", body))
            return
        if parsed.path == "/gbk":
            body = _span_item("/book/10/", f"{q}gbk")
            self._send(_gbk_page(f"GBK {q}", body))
            return
        if parsed.path == "/empty":
            body = _span_item("/book/11/", "别的书")
            self._send(_utf8_page("空", body))
            return
        if parsed.path == "/comic/search":
            root = _request_root(self)
            body = (
                f'<li class="item"><img src="{root}/comic/img/cover1.jpg">'
                f'<a href="/m/star-1/" title="{q}漫画（全）">{q}漫画（全）</a>'
                f"<p>作者：夹具 关键词 {q}</p></li>"
                f'<li class="item"><img src="{root}/comic/img/cover2.jpg">'
                f'<a href="/m/moon-2/" title="{q}之梦">{q}之梦</a>'
                f"<p>简介：关于{q}的旅程</p></li>"
            )
            self._send(_utf8_page(f"漫画搜索 {q}", body), "text/html; charset=utf-8")
            return
        comic_toc = re.match(r"^/m/(star-1|moon-2)/$", parsed.path)
        if comic_toc:
            cid = comic_toc.group(1)
            if cid == "star-1":
                rows = [("star-1-1", "启程", "1", "1"), ("star-1-2", "月蚀", "2", "1")]
            else:
                rows = [("moon-2-1", "序章", "1", "")]
            items = "".join(
                f'<li><a href="/m/{cid}/{eid}/" title="{title}" '
                f'data-ch="{ch}" data-vol="{vol}">{title}</a></li>'
                for eid, title, ch, vol in rows
            )
            self._send(_utf8_page(f"漫画目录 {cid}", f'<ul class="chapters">{items}</ul>'),
                       "text/html; charset=utf-8")
            return
        comic_pages = re.match(r"^/m/(?:star-1|moon-2)/([a-z0-9-]+)/$", parsed.path)
        if comic_pages:
            ep = comic_pages.group(1)
            root = _request_root(self)
            escaped = root.replace("/", "\\/")
            html = (
                '<html><body><meta charset="utf-8">'
                f'<div class="p"><img src="{root}/comic/img/{ep}-1.jpg"></div>'
                f'<div class="p"><img src="{root}/comic/img/{ep}-2.jpg?v=1&amp;w=2"></div>'
                f'<script>var dup="{escaped}\\/comic\\/img\\/{ep}-1.jpg";</script>'
                f'<div class="p"><img src="/comic/img/{ep}-rel.jpg"></div>'
                f'<div class="p"><img src="{root}/comic/img/ad.jpg?ad=1"></div>'
                "</body></html>"
            )
            self._send(html.encode("utf-8"), "text/html; charset=utf-8")
            return
        comic_img = re.match(r"^/comic/img/([A-Za-z0-9\-]+\.jpg)$", parsed.path)
        if comic_img:
            self._send(comic_jpeg(comic_img.group(1)), "image/jpeg")
            return
        if parsed.path == "/comic/sub-rules.json":
            root = _request_root(self)
            rules = [comic_rule(root, "订阅夹具源"), {"name": "坏源"}]
            self._send(
                json.dumps(rules, ensure_ascii=False).encode("utf-8"), "application/json"
            )
            return
        if parsed.path == "/comic/sub-base.json":
            root = _request_root(self)
            table = {
                "dmzj": "https://dmzj.fixture.test",
                "DMZJV2": "https://dmzj.fixture.test",
                "custom_订阅夹具源": root + "/comic2",
                "custom_同址源": root,
                "noduchkey": "https://nu.fixture.test",
                "BACKUP_UPDATE": {"url": "https://backup.fixture.test/x.json"},
                "noBaseEntry": {"nothing": 1},
            }
            self._send(
                json.dumps(table, ensure_ascii=False).encode("utf-8"), "application/json"
            )
            return
        if parsed.path == "/comic/sub-bad.json":
            self._send(b"{bad json", "application/json")
            return
        if parsed.path == "/comic/sub-404.json":
            self.send_error(404)
            return
        comic_status = re.match(r"^/comic/manga-status/(\d{3})$", parsed.path)
        if comic_status:
            self.send_error(int(comic_status.group(1)))
            return
        if parsed.path == "/book/1/":
            self._send(_book_page())
            return
        chapter = re.match(r"^/chapter/(\d+)/$", parsed.path)
        if chapter:
            idx = int(chapter.group(1))
            if 1 <= idx <= 3:
                self._send(_chapter_page(idx))
                return
            self.send_error(404)
            return
        if parsed.path == "/covers/1.jpg":
            self._send(_JPEG, "image/jpeg")
            return
        self.send_error(404)

    def do_POST(self) -> None:  # noqa: N802
        parsed = urlparse(self.path)
        if parsed.path != "/post":
            self.send_error(404)
            return
        length = int(self.headers.get("Content-Length") or 0)
        raw = self.rfile.read(length).decode("utf-8", "replace")
        q = (parse_qs(raw).get("q") or [""])[0]
        body = _span_item("/book/12/", f"{q}post", "/covers/12.jpg")
        self._send(_utf8_page(f"POST {q}", body))


class FixtureServer:
    def __init__(self) -> None:
        self.server = ThreadingHTTPServer(("127.0.0.1", 0), _Handler)
        self.port = self.server.server_address[1]
        self.thread = threading.Thread(target=self.server.serve_forever, daemon=True)

    @property
    def base(self) -> str:
        return f"http://127.0.0.1:{self.port}"

    def start(self) -> "FixtureServer":
        self.thread.start()
        return self

    def stop(self) -> None:
        self.server.shutdown()
        self.server.server_close()


def search_sources(base: str) -> list[dict]:
    """返回契约场景用的书源列表（名称前缀 夹具，避免与默认源冲突）。"""
    return [
        {
            "name": "夹具源",
            "base": base,
            "charset": "utf-8",
            "search": {"method": "GET", "path": "/search", "param": "q"},
            "search_interval": 0,
            "book_href_pattern": r"/book/\d+/",
            "chapter_href_pattern": r"/chapter/\d+/",
            "toc_container": "全部章节",
            "content_selector": "#content",
            "custom": True,
            "enabled": True,
        },
        {
            "name": "夹具回退源",
            "base": base,
            "charset": "utf-8",
            "search": {"method": "GET", "path": "/fallback", "param": "q"},
            "search_interval": 0,
            "book_href_pattern": r"/book/\d+/",
            "custom": True,
            "enabled": True,
        },
        {
            "name": "夹具GBK源",
            "base": base,
            "charset": "gbk",
            "search": {"method": "GET", "path": "/gbk", "param": "q"},
            "search_interval": 0,
            "custom": True,
            "enabled": True,
        },
        {
            "name": "夹具POST源",
            "base": base,
            "charset": "utf-8",
            "search": {"method": "POST", "path": "/post", "param": "q"},
            "search_interval": 0,
            "custom": True,
            "enabled": True,
        },
        {
            "name": "夹具空源",
            "base": base,
            "charset": "utf-8",
            "search": {"method": "GET", "path": "/empty", "param": "q"},
            "search_interval": 0,
            "custom": True,
            "enabled": True,
        },
        {
            # 端口 1 必然拒连：验证单源失败不影响整体，错误文案在对比时归一化
            "name": "夹具错误源",
            "base": "http://127.0.0.1:1",
            "charset": "utf-8",
            "search": {"method": "GET", "path": "/search", "param": "q"},
            "search_interval": 0,
            "custom": True,
            "enabled": True,
        },
    ]


if __name__ == "__main__":
    server = FixtureServer().start()
    print(server.base)
    try:
        threading.Event().wait()
    except KeyboardInterrupt:
        server.stop()