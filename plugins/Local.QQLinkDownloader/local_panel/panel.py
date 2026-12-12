"""Local WebUI & CLI control panel for Local.QQLinkDownloader (with Alife hot-sync)."""
import argparse
import contextlib
import http.server
import io
import json
import os
import re
import socket
import sys
import threading
import time
import urllib.parse
import urllib.request
import webbrowser
from pathlib import Path

PANEL_DIR = Path(__file__).resolve().parent
PLUGIN_DIR = PANEL_DIR.parent
ALIFE_ROOT = PLUGIN_DIR.parents[2]
DEFAULT_CONFIG_PATH = ALIFE_ROOT / "Storage" / "Character" / "邵九璃" / "Configuration" / "Local.QQLinkDownloader.LinkDownloader.json"
MCP_URL = "http://127.0.0.1:18765/mcp"

DEFAULT_HELP_TEMPLATE = (
    "/推 @作者 2：下载最新第2个作品（省略数字取第1个）\n"
    "/推 @作者 随机：随机下载一个媒体作品\n"
    "/推 @作者 列表2：第{第二页起}—{第二页止}条（每页{每页条数}条，省略页码取第1页）\n"
    "序号按媒体作品发布时间倒序，列表显示平台总推文数和本地索引作品数。链接也可直接发送。{发送方式}\n"
    "解压密码：{解压密码}"
)

if str(PLUGIN_DIR) not in sys.path:
    sys.path.insert(0, str(PLUGIN_DIR))

import archive_backend  # noqa: E402

EXEC_LOCK = threading.Lock()
JOB_LOCK = threading.Lock()
CURRENT_JOB = {
    "running": False,
    "action": "",
    "author": "",
    "started_at": None,
    "finished_at": None,
    "result": None,
}


def load_character_config(config_path: Path | None = None) -> dict:
    path = config_path or DEFAULT_CONFIG_PATH
    if not path.is_file():
        raise FileNotFoundError(f"未找到配置文件: {path}")
    return json.loads(path.read_text(encoding="utf-8-sig"))


def save_character_config(config_path: Path, updates: dict) -> dict:
    cfg = load_character_config(config_path)
    int_bounds = {
        "MaxLinks": (1, 10),
        "CooldownSeconds": (0, 3600),
        "MaxFileMb": (1, 1024),
        "MaxTotalMb": (1, 2048),
        "TimeoutSeconds": (10, 900),
        "ZipThreshold": (2, 30),
        "ForwardThreshold": (2, 30),
        "PreviewLength": (1, 200),
        "IndexTtl": (0, 86400),
        "PageSize": (1, 20),
        "IndexLimit": (10, 10000),
        "NotificationPollSeconds": (60, 86400),
        "NotificationPages": (1, 10),
        "NotificationSendSeconds": (10, 3600),
        "NotificationBatchSize": (1, 20),
    }
    bool_keys = {
        "Enabled", "Groups", "Private", "ReturnMedia", "EncryptArchives",
        "UseZipArchives", "DailyCookieCheck", "NotificationEnabled", "NotificationQuietEnabled",
    }
    str_keys = {
        "AllowedGroups", "IgnoredUsers", "CookiesFile", "ArchiveRoot",
        "ArchivePassword", "HelpTemplate", "Proxy", "PythonPath",
        "NotificationGroup", "NotificationAuthors",
    }
    time_keys = {"CookieCheckTime", "NotificationQuietStart", "NotificationQuietEnd"}

    for key, (lo, hi) in int_bounds.items():
        if key in updates:
            try:
                val = int(updates[key])
            except (ValueError, TypeError):
                raise ValueError(f"{key} 必须是整数")
            if val < lo or val > hi:
                raise ValueError(f"{key} 必须在 {lo}—{hi} 之间")
            cfg[key] = val

    for key in bool_keys:
        if key in updates:
            cfg[key] = bool(updates[key])

    for key in str_keys:
        if key in updates:
            cfg[key] = str(updates[key] if updates[key] is not None else "")

    for key in time_keys:
        if key in updates:
            val = str(updates[key] or "").strip()
            if not re.fullmatch(r"(?:[01]\d|2[0-3]):[0-5]\d", val):
                raise ValueError(f"{key} 时间格式须为 HH:MM（00:00—23:59）")
            cfg[key] = val

    tmp = config_path.with_suffix(".json.tmp")
    tmp.write_text(json.dumps(cfg, ensure_ascii=False, indent=2), encoding="utf-8")
    os.replace(tmp, config_path)
    return cfg


def is_alife_online() -> bool:
    try:
        with socket.create_connection(("127.0.0.1", 18765), timeout=0.35):
            return True
    except OSError:
        return False


def _parse_mcp_response(raw: str) -> dict:
    if raw.startswith("event:"):
        for line in raw.splitlines():
            if line.startswith("data: "):
                return json.loads(line[6:])
    return json.loads(raw)


def sync_alife_config(character_name: str) -> tuple[bool, str]:
    if not is_alife_online():
        return False, "Alife 当前未运行，已保存到本地配置文件（下次启动自动加载）。"
    try:
        headers = {"Accept": "application/json, text/event-stream", "Content-Type": "application/json"}
        init_body = json.dumps({
            "jsonrpc": "2.0", "id": 1, "method": "initialize",
            "params": {"protocolVersion": "2024-11-05", "capabilities": {}, "clientInfo": {"name": "qqdl-local-panel", "version": "1.0"}},
        }).encode("utf-8")
        req = urllib.request.Request(MCP_URL, data=init_body, headers=headers, method="POST")
        with urllib.request.urlopen(req, timeout=5) as resp:
            sid = resp.headers.get("Mcp-Session-Id")
            _parse_mcp_response(resp.read().decode("utf-8"))
        if sid:
            headers["Mcp-Session-Id"] = sid
        notif_body = json.dumps({"jsonrpc": "2.0", "method": "notifications/initialized"}).encode("utf-8")
        urllib.request.urlopen(urllib.request.Request(MCP_URL, data=notif_body, headers=headers, method="POST"), timeout=5).read()
        call_body = json.dumps({
            "jsonrpc": "2.0", "id": 2, "method": "tools/call",
            "params": {"name": "reload_character_config", "arguments": {"characterName": character_name}},
        }).encode("utf-8")
        with urllib.request.urlopen(urllib.request.Request(MCP_URL, data=call_body, headers=headers, method="POST"), timeout=10) as resp:
            result = _parse_mcp_response(resp.read().decode("utf-8"))
        if "error" in result:
            return False, f"本地配置已保存，但 Alife 热同步返回错误: {result['error']}"
        return True, "配置已保存并热同步到 Alife 运行时。"
    except Exception as exc:
        return False, f"本地配置已保存，但 Alife 热同步失败: {type(exc).__name__}"


def build_request(cfg: dict, action: str, author: str = "", url: str = "", index: int = 1) -> dict:
    return {
        "action": action,
        "url": url,
        "author": author.strip().lstrip("@").lower(),
        "index": index,
        "scope": "local_panel",
        "archive_root": cfg.get("ArchiveRoot", ""),
        "cookies": cfg.get("CookiesFile", ""),
        "notification_group": cfg.get("NotificationGroup", ""),
        "notification_authors": cfg.get("NotificationAuthors", ""),
        "notification_pages": max(1, min(10, int(cfg.get("NotificationPages") or 3))),
        "proxy": cfg.get("Proxy", ""),
        "max_file_mb": max(1, min(1024, int(cfg.get("MaxFileMb") or 100))),
        "max_total_mb": max(1, min(2048, int(cfg.get("MaxTotalMb") or 300))),
        "zip_enabled": bool(cfg.get("UseZipArchives", False)),
        "zip_threshold": max(2, min(30, int(cfg.get("ZipThreshold") or 4))),
        "encrypt": bool(cfg.get("EncryptArchives", False)),
        "password": cfg.get("ArchivePassword", ""),
        "preview_length": max(1, min(200, int(cfg.get("PreviewLength") or 15))),
        "page_size": max(1, min(20, int(cfg.get("PageSize") or 5))),
        "index_ttl": max(0, min(86400, int(cfg.get("IndexTtl") or 120))),
        "index_limit": max(10, min(10000, int(cfg.get("IndexLimit") or 2000))),
        "legacy_root": str(ALIFE_ROOT / "Storage" / "Character" / "邵九璃" / "QQLinkDownloader"),
    }


def run_backend(req: dict) -> dict:
    with EXEC_LOCK:
        try:
            with contextlib.redirect_stdout(io.StringIO()), contextlib.redirect_stderr(io.StringIO()):
                return archive_backend.execute(req)
        except archive_backend.PublicError as exc:
            return {"ok": False, "text": str(exc), "posts": []}
        except Exception as exc:
            return {"ok": False, "text": f"本地执行异常：{type(exc).__name__}", "posts": []}


def get_overview(cfg: dict) -> dict:
    root = Path(cfg.get("ArchiveRoot") or "")
    db_path = root / "updates.sqlite3"
    cookie_status = None
    cookie_file = root / "cookie-status.json"
    if cookie_file.is_file():
        try:
            cookie_status = json.loads(cookie_file.read_text(encoding="utf-8"))
        except Exception:
            cookie_status = None
    info = {
        "archive_root": str(root) if str(root) else "未设置",
        "cookies_configured": bool(cfg.get("CookiesFile")),
        "proxy_configured": bool(cfg.get("Proxy")),
        "alife_online": is_alife_online(),
        "authors": 0,
        "media_posts": 0,
        "total_posts": 0,
        "downloaded_posts": 0,
        "db_exists": db_path.is_file(),
        "cookie_status": cookie_status,
    }
    if not db_path.is_file():
        return info
    with contextlib.closing(archive_backend.connect(root)) as db:
        info["authors"] = db.execute("SELECT COUNT(DISTINCT author) FROM posts").fetchone()[0]
        info["media_posts"] = db.execute("SELECT COUNT(*) FROM posts WHERE listed=1").fetchone()[0]
        info["total_posts"] = db.execute("SELECT COUNT(*) FROM posts").fetchone()[0]
        info["downloaded_posts"] = db.execute("SELECT COUNT(*) FROM posts WHERE downloaded=1").fetchone()[0]
    return info


def list_authors(cfg: dict) -> list[dict]:
    root = Path(cfg.get("ArchiveRoot") or "")
    db_path = root / "updates.sqlite3"
    if not db_path.is_file():
        return []
    with contextlib.closing(archive_backend.connect(root)) as db:
        rows = db.execute(
            """
            SELECT p.author AS handle,
                   COALESCE(a.nickname, p.author) AS nickname,
                   a.total_tweets AS total_tweets,
                   COALESCE(a.full_synced, 0) AS full_synced,
                   COUNT(*) AS total_posts,
                   SUM(CASE WHEN p.listed=1 THEN 1 ELSE 0 END) AS media_posts,
                   SUM(CASE WHEN p.downloaded=1 THEN 1 ELSE 0 END) AS downloaded_posts
            FROM posts p
            LEFT JOIN authors a ON a.handle = p.author
            GROUP BY p.author
            ORDER BY total_posts DESC, p.author ASC
            """
        ).fetchall()
        return [dict(r) for r in rows]


def list_author_posts(cfg: dict, author: str, filter_mode: str = "all", limit: int = 100) -> list[dict]:
    root = Path(cfg.get("ArchiveRoot") or "")
    db_path = root / "updates.sqlite3"
    if not db_path.is_file():
        return []
    where = "author=?"
    if filter_mode == "media":
        where += " AND media_count > 0"
    elif filter_mode == "text":
        where += " AND (media_count IS NULL OR media_count = 0)"
    with contextlib.closing(archive_backend.connect(root)) as db:
        rows = db.execute(
            f"""
            SELECT id, author, published, content, media_count, downloaded, folder,
                   reply_count, favorite_count, retweet_count, quote_count, bookmark_count, view_count
            FROM posts
            WHERE {where}
            ORDER BY published DESC, CAST(id AS INTEGER) DESC
            LIMIT ?
            """,
            (author.lower().lstrip("@"), max(1, min(500, int(limit)))),
        ).fetchall()
        return [dict(r) for r in rows]


def start_background_job(cfg: dict, action: str, author: str = "", url: str = "", index: int = 1) -> tuple[bool, dict]:
    with JOB_LOCK:
        if CURRENT_JOB["running"]:
            return False, dict(CURRENT_JOB)
        CURRENT_JOB.update({
            "running": True,
            "action": action,
            "author": author,
            "started_at": time.time(),
            "finished_at": None,
            "result": None,
        })

    def worker():
        req = build_request(cfg, action, author=author, url=url, index=index)
        res = run_backend(req)
        with JOB_LOCK:
            CURRENT_JOB["running"] = False
            CURRENT_JOB["finished_at"] = time.time()
            CURRENT_JOB["result"] = res

    threading.Thread(target=worker, daemon=True).start()
    with JOB_LOCK:
        return True, dict(CURRENT_JOB)


class PanelHandler(http.server.BaseHTTPRequestHandler):
    config_path: Path = DEFAULT_CONFIG_PATH

    def log_message(self, format, *args):
        return

    def _send_json(self, data: dict | list, status: int = 200):
        raw = json.dumps(data, ensure_ascii=False, default=str).encode("utf-8")
        self.send_response(status)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(raw)))
        self.end_headers()
        self.wfile.write(raw)

    def _send_html(self, html_path: Path):
        raw = html_path.read_bytes()
        self.send_response(200)
        self.send_header("Content-Type", "text/html; charset=utf-8")
        self.send_header("Content-Length", str(len(raw)))
        self.end_headers()
        self.wfile.write(raw)

    def do_GET(self):
        parsed = urllib.parse.urlparse(self.path)
        qs = urllib.parse.parse_qs(parsed.query)
        try:
            cfg = load_character_config(self.config_path)
        except Exception as exc:
            self._send_json({"ok": False, "text": str(exc)}, 500)
            return

        if parsed.path in ("/", "/index.html"):
            self._send_html(PANEL_DIR / "index.html")
        elif parsed.path == "/api/overview":
            with JOB_LOCK:
                job = dict(CURRENT_JOB)
            self._send_json({"ok": True, "overview": get_overview(cfg), "job": job})
        elif parsed.path == "/api/config":
            self._send_json({
                "ok": True,
                "config": cfg,
                "default_help_template": DEFAULT_HELP_TEMPLATE,
                "alife_online": is_alife_online(),
                "character_name": self.config_path.parents[1].name,
            })
        elif parsed.path == "/api/authors":
            self._send_json({"ok": True, "authors": list_authors(cfg)})
        elif parsed.path == "/api/posts":
            author = (qs.get("author") or [""])[0]
            mode = (qs.get("filter") or ["all"])[0]
            limit = int((qs.get("limit") or ["100"])[0])
            self._send_json({"ok": True, "posts": list_author_posts(cfg, author, mode, limit)})
        elif parsed.path == "/api/job":
            with JOB_LOCK:
                self._send_json({"ok": True, "job": dict(CURRENT_JOB)})
        else:
            self._send_json({"ok": False, "text": "Not found"}, 404)

    def do_POST(self):
        parsed = urllib.parse.urlparse(self.path)
        try:
            length = int(self.headers.get("Content-Length") or "0")
            body = json.loads(self.rfile.read(length).decode("utf-8") or "{}")
            cfg = load_character_config(self.config_path)
        except Exception as exc:
            self._send_json({"ok": False, "text": f"请求无效: {exc}"}, 400)
            return

        if parsed.path == "/api/config":
            try:
                saved = save_character_config(self.config_path, body.get("config") or body)
            except ValueError as exc:
                self._send_json({"ok": False, "text": str(exc)}, 400)
                return
            except Exception as exc:
                self._send_json({"ok": False, "text": f"保存失败: {exc}"}, 500)
                return
            synced, message = sync_alife_config(self.config_path.parents[1].name)
            self._send_json({"ok": True, "synced": synced, "text": message, "config": saved})
            return

        if parsed.path == "/api/open_folder":
            target = Path(str(body.get("path") or cfg.get("ArchiveRoot") or ""))
            if not target.exists():
                self._send_json({"ok": False, "text": "目录不存在，请先设置有效的归档目录。"}, 400)
                return
            try:
                os.startfile(str(target))
                self._send_json({"ok": True, "text": f"已打开目录: {target}"})
            except Exception as exc:
                self._send_json({"ok": False, "text": f"无法打开目录: {exc}"}, 500)
            return

        if parsed.path != "/api/run":
            self._send_json({"ok": False, "text": "Not found"}, 404)
            return

        action = str(body.get("action") or "")
        author = str(body.get("author") or "").strip().lstrip("@").lower()
        url = str(body.get("url") or "").strip()
        index = int(body.get("index") or 1)
        allowed = ("stats", "check_cookie", "list", "author", "random", "download_all", "post", "notification_status")
        if action not in allowed:
            self._send_json({"ok": False, "text": "不支持的操作"}, 400)
            return

        if action == "download_all" or body.get("async"):
            started, job = start_background_job(cfg, action, author=author, url=url, index=index)
            self._send_json({"ok": started, "async": True, "job": job, "text": "已在后台启动任务" if started else "已有任务正在运行中"})
            return

        req = build_request(cfg, action, author=author, url=url, index=index)
        res = run_backend(req)
        self._send_json(res)


def run_cli(args: argparse.Namespace) -> int:
    cfg = load_character_config(Path(args.config) if args.config else DEFAULT_CONFIG_PATH)
    cmd = args.cli
    if cmd == ["stats"]:
        res = run_backend(build_request(cfg, "stats"))
    elif cmd == ["check-cookie"]:
        res = run_backend(build_request(cfg, "check_cookie"))
    elif len(cmd) == 1 and cmd[0].startswith(("http://", "https://")):
        res = run_backend(build_request(cfg, "post", url=cmd[0]))
    else:
        author = cmd[0].lstrip("@")
        sub = cmd[1] if len(cmd) > 1 else ""
        if sub == "一口气全下载":
            res = run_backend(build_request(cfg, "download_all", author=author))
        elif sub == "随机":
            res = run_backend(build_request(cfg, "random", author=author))
        elif sub == "列表":
            page = int(cmd[2]) if len(cmd) > 2 else 1
            res = run_backend(build_request(cfg, "list", author=author, index=page))
        elif sub.startswith("列表") and sub[2:].isdigit():
            res = run_backend(build_request(cfg, "list", author=author, index=int(sub[2:])))
        elif sub.isdigit():
            res = run_backend(build_request(cfg, "author", author=author, index=int(sub)))
        elif not sub:
            res = run_backend(build_request(cfg, "author", author=author, index=0))
        else:
            print("用法示例: @作者 [序号|随机|列表 [页码]|一口气全下载] | <推文URL> | stats | check-cookie")
            return 2

    if res.get("text"):
        print(res["text"])
    for post in res.get("posts") or []:
        print(f"@{post.get('author')} {post.get('id')} -> {post.get('folder')} ({len(post.get('files') or [])} 个媒体)")
    return 0 if res.get("ok") else 1


def main():
    parser = argparse.ArgumentParser(description="Local.QQLinkDownloader 本地控制面板")
    parser.add_argument("--host", default="127.0.0.1")
    parser.add_argument("--port", type=int, default=18788)
    parser.add_argument("--config", default="", help="角色配置文件路径")
    parser.add_argument("--no-browser", action="store_true", help="启动 WebUI 时不自动打开浏览器")
    parser.add_argument("--cli", nargs="+", help="直接执行本地命令行操作并退出")
    args = parser.parse_args()

    if args.cli:
        sys.exit(run_cli(args))

    PanelHandler.config_path = Path(args.config) if args.config else DEFAULT_CONFIG_PATH
    server = http.server.ThreadingHTTPServer((args.host, args.port), PanelHandler)
    url = f"http://{args.host}:{args.port}/"
    print(f"Local.QQLinkDownloader 本地控制面板已启动: {url}")
    print("按 Ctrl+C 停止服务。")
    if not args.no_browser:
        threading.Timer(0.5, lambda: webbrowser.open(url)).start()
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        print("\n已停止。")
    finally:
        server.server_close()


if __name__ == "__main__":
    main()
