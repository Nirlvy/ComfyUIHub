"""Bounded local import, extraction, declaration analysis and Windows wheel resolution."""
from pathlib import Path
import hashlib
import os
import re
import shutil
import stat
import subprocess
import tempfile
import time
import tomllib
from urllib.parse import unquote, urlsplit
import zipfile
from archive_io import Budget

from packaging.utils import canonicalize_name, parse_wheel_filename
from packaging.tags import cpython_tags, compatible_tags
from packaging.version import Version
from inventory import Inventory, local
import bootstrap
from downloads import directory, MAX_SOURCE_ARCHIVE
from releases import CORE, DIGEST, component, local_pin, repository, require

SKIP = {".git", ".hg", ".svn", ".venv", ".pytest_cache", "__pycache__", ".github"}
MAX_BYTES = 384 * 1024**2
TORCH = frozenset({"torch", "torchvision", "torchaudio"})


def parts_of(filename):
    parts = filename.split("/")
    require(all(p and p not in (".", "..") and not p.endswith((".", " ")) and not os.path.isreserved(p)
                and "\\" not in p and ":" not in p for p in parts), "归档包含不安全的路径")
    return parts


def members(package, limit=MAX_BYTES, count=30000):
    infos = package.infolist()
    require(0 < len(infos) <= count and sum(i.file_size for i in infos) <= limit, "归档文件数量或解压大小超过限制")
    files = []
    for item in infos:
        require(not stat.S_ISLNK(item.external_attr >> 16) and not item.flag_bits & 1, "归档含有链接或加密文件")
        require(item.orig_filename == item.filename, "归档文件名包含异常分隔符或空字符")
        parts = parts_of(item.filename.removesuffix("/"))
        if item.is_dir() or set(parts) & SKIP or item.filename.endswith((".pyc", ".pyo")):
            continue
        files.append((item, parts))
    require(files, "归档没有可用文件")
    return files


def extract(archive, dest, script=False):
    with zipfile.ZipFile(archive) as package:
        files = members(package)
        budget = Budget(MAX_BYTES)
        strip = len({p[0] for _, p in files}) == 1 and all(len(p) > 1 for _, p in files)
        if script:
            if len(files) > 1:
                files = [(item, parts) for item, parts in files
                         if len(parts) == int(strip) + 1 and parts[-1].casefold() == dest.name.casefold()]
            require(len(files) == 1 and files[0][1][-1].lower().endswith(".py"),
                    "仓库根目录没有唯一的同名 .py 脚本。若要改用完整插件，请单独添加。")
        for i, (item, parts) in enumerate(files):
            if i % 100 == 0:
                bootstrap.session.checkpoint()
            target = dest if script else dest.joinpath(*parts[int(strip):])
            target.parent.mkdir(exist_ok=True, parents=True)
            with package.open(item) as src, target.open("xb") as out:
                budget.copy(src, out, item.file_size, bootstrap.session.checkpoint)
    if not script and dest.name != CORE:
        require((dest / "__init__.py").is_file(), "插件根目录缺少 __init__.py，请检查仓库或选择单个 Python 脚本。")


def file_digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def from_local(store, path, name):
    component(name)
    path = Path(path)
    require(path.is_absolute() and re.fullmatch("[A-Za-z]:", path.drive) and path.resolve(strict=True) == path
            and not store.is_relative_to(path), "需要选择本地磁盘上的真实插件路径")
    script = path.is_file() and path.suffix.lower() == ".py"
    require(script == name.lower().endswith(".py"), "单脚本插件名须保留 .py 扩展名")
    root = directory(store / "sources")
    suggestion = ""
    with tempfile.TemporaryDirectory(dir=root) as tmp:
        archive = Path(tmp) / "local.zip"
        if path.is_file() and not script:
            require(path.suffix.lower() == ".zip" and path.stat().st_size <= MAX_SOURCE_ARCHIVE,
                    f"只支持 {MAX_SOURCE_ARCHIVE // 1024**2} MiB 以内的插件 ZIP")
            shutil.copyfile(path, archive)
        else:
            require(script or (path / "__init__.py").is_file(), "请选择含 __init__.py 的插件目录或 .py 文件")
            if not script:
                config = path / ".git/config"
                if local(path / ".git") and local(config) and config.is_file() and config.stat().st_size < 512000:
                    remote = re.search(r'(?im)^\s*\[remote\s+"origin"\]\s*$([^[]*)', config.read_text("utf8", errors="replace"))
                    match = re.search(r"(?im)^\s*url\s*=\s*(.+)$", remote[1]) if remote else None
                    if match:
                        try:
                            suggestion = repository(match[1].strip().removeprefix("git@github.com:"))
                        except ValueError:
                            suggestion = ""
            with zipfile.ZipFile(archive, "w", compression=zipfile.ZIP_DEFLATED) as bundle:
                size = 0
                def include(node):
                    nonlocal size
                    if node.name in SKIP or node.suffix in (".pyc", ".pyo"):
                        return
                    require(local(node), "插件包含目录联接或符号链接")
                    if node.is_dir():
                        for entry in sorted(node.iterdir()):
                            include(entry)
                        return
                    size += node.stat().st_size
                    require(node.is_file() and size <= MAX_BYTES and len(bundle.filelist) < 30000,
                            "插件目录过大，请移出权重或缓存再导入")
                    bundle.write(node, node.relative_to(path.parent))
                include(path)
        require(archive.stat().st_size <= MAX_SOURCE_ARCHIVE,
                f"插件压缩后超过 {MAX_SOURCE_ARCHIVE // 1024**2} MiB，请先移出权重和缓存。")
        digest = file_digest(archive)
        result = root / (digest + ".zip")
        archive.replace(result)
    return local_pin(digest), result, suggestion


def declarations(path, name, py):
    inv = Inventory(path.parent, py)
    if path.is_file():
        return [], "独立脚本没有包声明，启动时会执行脚本。", ""
    project, methods, _ = inv.declarations(path, name, True)
    if methods:
        require(not inv.notes, "声明无法静态确认，已阻止更新。" + " / ".join(inv.notes[:3]))
    require(all(not r.url for _, r, _ in inv.roots), "不能自动安装直接链接依赖")
    require(len(inv.roots) < 250, "依赖声明数量过多")
    urls = project.get("urls") or {}
    suggestion = ""
    if isinstance(urls, dict):
        for key, value in urls.items():
            if key.lower() in ("source", "repository") and isinstance(value, str):
                try:
                    suggestion = repository(value)
                    break
                except ValueError:
                    continue
    warning = "" if methods else "未发现标准依赖声明，实际加载结果需启动后确认。"
    return [r for _, r, _ in inv.roots], warning, suggestion


def wheel_lock(data, installed, protected, version_pair):
    # An abi3 extension can have a different pure-Python fallback for the same release.
    platforms = ["win_amd64"]
    cp = "cp" + "".join(map(str, version_pair))
    supported = [*cpython_tags(version_pair, abis=[cp], platforms=platforms),
                 *compatible_tags(version_pair, interpreter=cp, platforms=platforms)]
    order = {tag: rank for rank, tag in enumerate(supported)}
    result = {}
    for entry in data["packages"]:
        name = canonicalize_name(entry["name"], validate=True)
        version = str(Version(entry["version"]))
        if installed.get(name) == version:
            continue
        require(name not in TORCH and name not in protected,
                f"所需 {name} {version} 与已锁定版本冲突，请选择其他运行环境。")
        choices = []
        for option in entry.get("wheels", []):
            tags = parse_wheel_filename(unquote(urlsplit(option["url"]).path.split("/")[-1]))[3]
            if tags.intersection(order):
                choices.append((min(order[t] for t in tags if t in order), option))
        require(choices and name not in result, f"{name} 没有与当前 Python 兼容的 Windows wheel")
        wheel = min(choices, key=lambda x: x[0])[1]
        url = urlsplit(wheel["url"])
        digest = wheel["hashes"].get("sha256", "")
        filename = unquote(url.path.split("/")[-1])
        package, ver, _, _ = parse_wheel_filename(filename)
        require(url.scheme == "https" and url.netloc == "files.pythonhosted.org" and url.path.startswith("/packages/")
                and not url.query and not url.fragment and DIGEST.fullmatch(digest)
                and package == name and str(ver) == version, f"{name} 缺少可信的 PyPI 下载地址或摘要")
        size = int(wheel.get("size", 0))
        require(0 <= size <= 5 * 1024**3, "依赖包大小异常")
        result[name] = dict(version=version, url=wheel["url"], sha256=digest, size=size)
    return result


def resolve(store, version, python, requirements, installed, shared, core, *, catalog=None, runtime=None):
    """Only ask uv to resolve root requirements missing from the verified environment."""
    if not core and catalog and runtime and catalog.get("wheels"):
        from packages import reusable_dependencies
        cached = reusable_dependencies(store, catalog, runtime, requirements, installed)
        if cached is not None:
            return cached
    changes = {}
    protected = TORCH if core else TORCH.union(shared)
    for req in requirements:
        name = canonicalize_name(req.name)
        if name in TORCH and name not in installed:
            raise ValueError(f"该运行环境未提供匹配的 {name}。请使用与 PyTorch、CUDA 配套的构建，已停止从 PyPI 单独安装。")
        if name in installed and req.specifier.contains(installed[name], prereleases=True) and not req.extras:
            continue
        if name in protected and name in installed and not req.specifier.contains(installed[name], prereleases=True):
            raise ValueError(f"{req} 与当前运行环境的 {name} {installed[name]} 冲突，请更换运行环境。")
        safe = name + ("[" + ",".join(sorted(req.extras)) + "]" if req.extras else "") + str(req.specifier)
        changes[safe] = name
    if not changes:
        return {}
    bootstrap.session.status("解析依赖", "官方 PyPI · pypi.org")
    uv = bootstrap.TOOLS / "uv.exe"
    bootstrap.check(uv, bootstrap.UV_DIGEST)
    constraints = [f"{name}=={value}" for name, value in installed.items()
                   if name not in TORCH and not (core and name.startswith("comfy"))
                   and (name not in changes.values() or name in protected)]
    with tempfile.TemporaryDirectory(dir=store) as tmp:
        base = Path(tmp)
        (base / "changes.in").write_text("\n".join(changes), encoding="utf8")
        (base / "fixed.txt").write_text("\n".join(constraints), encoding="utf8")
        (base / "exclude.txt").write_text("\n".join(sorted(TORCH)) + "\n", encoding="ascii")
        env = {k: v for k, v in os.environ.items() if k.upper() in
               ("SYSTEMROOT", "WINDIR", "SYSTEMDRIVE", "NUMBER_OF_PROCESSORS", "PROCESSOR_ARCHITECTURE", "PATH")}
        env.update(TEMP=tmp, TMP=tmp, USERPROFILE=tmp, LOCALAPPDATA=tmp, APPDATA=tmp,
                   UV_NO_PROGRESS="1", UV_HTTP_TIMEOUT="35", UV_HTTP_RETRIES="1", UV_KEYRING_PROVIDER="disabled")
        proxy = bootstrap.session.proxy
        if proxy is None:
            from urllib.request import getproxies
            proxy = getproxies()
        if proxy.get("https") or proxy.get("http"):
            env["HTTPS_PROXY"] = proxy.get("https") or proxy["http"]
        args = [uv, "pip", "compile", "--no-config", "--no-cache", "--system-certs",
                "--no-python-downloads", "--python", python, "--no-build",
                "--default-index", "https://pypi.org/simple", "--excludes", "exclude.txt",
                "--constraints", "fixed.txt", "-o", "pylock.toml", "--quiet", "changes.in"]
        with subprocess.Popen(args, cwd=base, env=env, stdin=subprocess.DEVNULL,
                              stdout=subprocess.DEVNULL, stderr=subprocess.PIPE,
                              creationflags=subprocess.CREATE_NO_WINDOW, encoding="utf8", errors="replace") as process:
            try:
                deadline = time.monotonic() + 210
                while True:
                    bootstrap.session.checkpoint()
                    try:
                        _, stderr = process.communicate(timeout=.3)
                        break
                    except subprocess.TimeoutExpired:
                        require(time.monotonic() < deadline, "依赖解析超时，请检查 pypi.org 或代理连接。")
            finally:
                if process.poll() is None:
                    process.kill()
                    process.communicate()
        if process.returncode:
            msg = re.sub(r"https?://\S+", "[源地址]", stderr.strip())[-650:]
            raise ValueError("依赖解析失败。请检查版本条件和 pypi.org 的直连或代理连接。镜像用于下载已校验的包。" + msg)
        return wheel_lock(tomllib.loads((base / "pylock.toml").read_text(encoding="utf8")), installed, protected,
                          Version(version).release[:2])
