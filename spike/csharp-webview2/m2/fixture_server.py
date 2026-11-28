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
所有页面都带 `?q=` 回显标题，便于排查；端口由调用方分配。
"""
from __future__ import annotations

import base64
import re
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