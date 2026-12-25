"""Download only pinned archives. No remote name, redirect or mirror selects executable content."""
import hashlib
import http.client
import json
from pathlib import Path
import re
import sys
import threading
import time
from concurrent.futures import ThreadPoolExecutor
from urllib.error import HTTPError, URLError
from urllib.parse import urlsplit, unquote
from urllib.request import build_opener, HTTPRedirectHandler, ProxyHandler, Request

# Applies to compressed source archives only. Extraction enforces separate size and file limits.
MAX_SOURCE_ARCHIVE = 256 * 1024**2


class Cancelled(Exception):
    pass


class SlowMirror(Exception):
    pass


class SecureRedirect(HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        if urlsplit(newurl).scheme != "https":
            raise ValueError("镜像重定向到非 HTTPS 地址")
        return super().redirect_request(req, fp, code, msg, headers, newurl)


def matches(path, digest):
    if path.is_symlink() or path.is_junction():
        raise ValueError("缓存文件不可使用链接")
    if not path.is_file():
        return False
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest() == digest


def directory(path):
    path.mkdir(exist_ok=True)
    if path.resolve() != path:
        raise ValueError("下载目录不可重定向")
    return path


def proxy_config(value):
    if not value:
        return {}
    if value == "system":
        return None
    url = urlsplit(value)
    if (url.scheme != "http" or not url.hostname or not url.port or url.username is not None
            or url.path not in ("", "/") or url.query or url.fragment or any(c.isspace() for c in value)):
        raise ValueError("请输入无账号密码的 HTTP 代理地址和端口")
    return {"https": value, "http": value}


def mirror_roots(value):
    if value is None:
        return []
    if not isinstance(value, list) or len(value) > 8:
        raise ValueError("每类最多设置 8 个镜像")
    result = []
    for raw in value:
        parts = urlsplit(raw)
        if (parts.scheme != "https" or not parts.hostname or parts.username is not None or
                parts.port == 0 or parts.query or parts.fragment or "\\" in raw or
                any(c.isspace() for c in raw) or len(raw) > 1024):
            raise ValueError("镜像必须是无凭证、无查询参数的 HTTPS 地址")
        if raw.rstrip("/") not in result:
            result.append(raw.rstrip("/"))
    return result


def sources(url, mode, pypi=(), torch=()):
    origin = urlsplit(url)
    if origin.scheme != "https":
        raise ValueError("仅支持 HTTPS 下载")
    if mode == "cn":
        if origin.hostname == "files.pythonhosted.org" and origin.path.startswith("/packages/"):
            for base in pypi:
                yield urlsplit(base).hostname, base + origin.path
            yield "清华 TUNA", "https://mirrors.tuna.tsinghua.edu.cn/pypi/web" + origin.path
        if origin.hostname in ("download-r2.pytorch.org", "download.pytorch.org") and origin.path.startswith("/whl/"):
            for base in torch:
                yield urlsplit(base).hostname, base + "/" + origin.path[5:]
            yield "上海交大", "https://mirror.sjtu.edu.cn/pytorch-wheels/" + origin.path[5:]
    yield "官方", url


class Downloads:
    def __init__(self, store, settings=None):
        self.store = store
        s = settings or {}
        self.mode = s.get("mode", "cn")
        if self.mode not in ("cn", "official"):
            raise ValueError("未知下载源")
        self.pypi = mirror_roots(s.get("pypiMirrors"))
        self.torch = mirror_roots(s.get("torchMirrors"))
        self.proxy = proxy_config(s.get("proxy"))
        ident = s.get("task")
        if ident and not re.fullmatch("[a-f0-9]{32}", ident):
            raise ValueError("下载任务编号无效")
        self.control = store / (".task-" + ident) if ident else None
        self.abort = threading.Event()
        self.lock = threading.Lock()
        self.total = self.completed = self.received = self.last_bytes = self.rate = 0
        self.tick = time.monotonic()
        self.last = 0
        self.files = set()
        self.saved_wheels = {}
        self.created_layers = []
        self.created_snapshots = []

    def status(self, stage, item="", source="", offset=0, size=0, force=True, added=0):
        if not self.control:
            return
        with self.lock:
            self.received += added
            now = time.monotonic()
            if not force and now - self.last < .2:
                return
            if now - self.tick > .65:
                self.rate = int((self.received - self.last_bytes) / (now - self.tick))
                self.tick, self.last_bytes = now, self.received
            self.last = now
            data = dict(stage=stage, item=item, source=source, offset=offset, size=size,
                        done=self.completed, total=self.total, received=self.received, speed=self.rate)
            sys.stderr.buffer.write(b"@hub " + json.dumps(data).encode("ascii") + b"\n")
            sys.stderr.buffer.flush()

    def checkpoint(self):
        while True:
            if self.abort.is_set():
                raise Cancelled("下载已停止")
            if self.control is None:
                return
            try:
                state = self.control.read_text(encoding="ascii") if self.control.is_file() else ""
            except (PermissionError, FileNotFoundError):
                time.sleep(.05)
                continue
            if state == "cancel":
                raise Cancelled("已取消，下载进度已保留")
            if state != "pause":
                return
            time.sleep(.2)

    def transfer(self, item, source, url, part, size, opener):
        start = part.stat().st_size if part.exists() else 0
        headers = {"Accept-Encoding": "identity", "User-Agent": "ComfyUI-Hub/0.7"}
        if start:
            headers["Range"] = f"bytes={start}-"
        self.status("连接中", item, source, start, size)
        with opener.open(Request(url, headers=headers), timeout=30) as response:
            length = int(response.headers.get("Content-Length", "0"))
            if response.status == 206:
                bounds = re.fullmatch(r"bytes (\d+)-(\d+)/(\d+)", response.headers.get("Content-Range", ""))
                if not bounds or int(bounds[1]) != start or int(bounds[2])+1 != int(bounds[3]):
                    raise ValueError("分段范围异常")
                total = int(bounds[3])
            elif response.status == 200:
                start = 0
                total = length or size
            else:
                raise ValueError("响应状态异常")
            source_zip = urlsplit(url).hostname == "codeload.github.com"
            limit = MAX_SOURCE_ARCHIVE if source_zip else size or (5 * 1024**3 if url.endswith(".whl") else 96 * 1024**2)
            if source_zip and total > limit:
                raise ValueError(f"源码压缩包超过 {limit // 1024**2} MiB 上限")
            if total > limit or (size and total != size) or response.headers.get_content_type() == "text/html":
                raise ValueError("文件长度或类型不符")
            count = baseline = start
            window = time.monotonic()
            with part.open("ab" if start else "wb") as out:
                while True:
                    before = time.monotonic()
                    self.checkpoint()
                    window += time.monotonic() - before
                    chunk = response.read(256 * 1024)
                    if not chunk:
                        break
                    count += len(chunk)
                    if count > limit:
                        if source_zip:
                            raise ValueError(f"源码压缩包超过 {limit // 1024**2} MiB 上限")
                        raise ValueError("文件超出限制")
                    out.write(chunk)
                    self.status("下载中", item, source, count, total, False, len(chunk))
                    elapsed = time.monotonic() - window
                    if not source_zip and source != "官方" and elapsed >= 15 and total - count > 4 * 1024**2:
                        if (count - baseline) / elapsed < 128 * 1024:
                            raise SlowMirror()
                        baseline, window = count, time.monotonic()
            if total and count != total:
                raise URLError("下载中断")

    def fetch(self, item, url, digest, target, size=0):
        if not re.fullmatch("[a-f0-9]{64}", digest) or target.parent.resolve() != target.parent:
            raise ValueError("缓存路径或摘要无效")
        self.checkpoint()
        part = target.with_name(target.name + ".part")
        if part.is_symlink() or part.is_junction() or (part.exists() and part.stat().st_nlink > 1):
            raise ValueError("临时文件不可使用链接")
        if matches(target, digest):
            self.status("复用缓存", item, "本地")
            return target
        opener = build_opener(ProxyHandler(self.proxy), SecureRedirect())
        error = ""
        for source, link in sources(url, self.mode, self.pypi, self.torch):
            for attempt in range(2):
                self.checkpoint()
                try:
                    if not (size and part.exists() and part.stat().st_size == size):
                        self.transfer(item, source, link, part, size, opener)
                    self.checkpoint()
                    if not matches(part, digest):
                        part.unlink(missing_ok=True)
                        raise ValueError("SHA-256 校验未通过")
                    part.replace(target)
                    return target
                except SlowMirror:
                    self.status("镜像低速，切换官方", item, source)
                    break
                except HTTPError as ex:
                    error = f"HTTP {ex.code}"
                    ex.close()
                    if ex.code == 416:
                        part.unlink(missing_ok=True)
                    elif ex.code < 500 and ex.code not in (408, 429):
                        break
                except ValueError as ex:
                    part.unlink(missing_ok=True)
                    error = str(ex)
                except (URLError, TimeoutError, ConnectionError, http.client.HTTPException) as ex:
                    error = type(ex).__name__
                if attempt == 0:
                    self.status("重试", item, source)
                    time.sleep(.4)
            self.status("来源不可用", item, source)
        raise ValueError(f"{item} 下载失败 · {error}。请检查网络、代理或下载源后重试。")

    def packages(self, packages, *, retain=False):
        import transactions
        root = directory(self.store / ("wheels" if retain else "downloads"))
        self.total += len(packages)
        def get(entry):
            name, pkg = entry
            filename = unquote(urlsplit(pkg["url"]).path.rsplit("/", 1)[1])
            if not re.fullmatch(r"[A-Za-z0-9_+.-]+\.whl", filename):
                raise ValueError("wheel 文件名无效")
            if not re.fullmatch("[a-f0-9]{64}", pkg["sha256"]):
                raise ValueError("下载摘要无效")
            target = directory(root / pkg["sha256"]) / filename
            with transactions.source_lock(self.store, pkg["sha256"], self.checkpoint):
                path = self.fetch(name, pkg["url"], pkg["sha256"], target, pkg.get("size", 0))
            with self.lock:
                if retain:
                    self.saved_wheels[pkg["sha256"]] = dict(pkg, name=name, filename=filename, size=path.stat().st_size)
                else:
                    self.files.add(path)
                self.completed += 1
            self.status("校验通过", name)
            return name, path
        with ThreadPoolExecutor(max_workers=4) as pool:
            try:
                return dict(pool.map(get, packages.items()))
            except Exception:
                self.abort.set()
                raise

    def committed(self):
        # Keep partial files on failure. Avoid a second full Torch copy after commit.
        for file in self.files:
            try:
                file.unlink(missing_ok=True)
                file.parent.rmdir()
            except OSError:
                pass
