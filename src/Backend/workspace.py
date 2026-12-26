"""Local workspace backend. Only the manager invokes this module after an explicit action."""
from contextlib import ExitStack
from copy import deepcopy
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import sqlite3
import stat
import subprocess
import sys
import tempfile
import time
import uuid
import zipfile
from archive_io import Budget

import bootstrap
import releases
import catalog
import transactions
from inventory import Inventory, local
from packaging.utils import canonicalize_name, parse_wheel_filename
from packaging.version import Version

DATA_NAME = "ComfyUI-HubData"
ID = re.compile(r"[0-9a-f]{32}")
# Templates are immutable descriptions, never mutable catalog rows or user directories.
TEMPLATES = {"clean": (), "common": ("ComfyUI-Custom-Scripts", "ComfyUI-GGUF")}
SKIP = {"__pycache__", ".git", ".hg", ".svn", ".venv", ".pytest_cache", ".github"}
CORE_SKIP = {"user", "models", "input", "output", "temp", "custom_nodes", "tests", "tests-unit",
             "extra_model_paths.yaml", "extra_model_paths.yml", "script_examples", ".ci", ".vscode"}


def require(condition, message):
    if not condition:
        raise ValueError(message)


def uid():
    return uuid.uuid4().hex


def checked(directory):
    path = Path(directory)
    require(path.is_absolute() and re.fullmatch("[A-Za-z]:", path.drive) and ".." not in path.parts,
            "请选择本地磁盘的绝对路径")
    require(path.is_dir() and path.resolve(strict=True) == path and not str(path).startswith("\\\\"),
            "目录不存在或使用了重定向，请选择实际路径")
    return path


def safe_name(text):
    return (isinstance(text, str) and 0 < len(text) <= 200 and not os.path.isreserved(text)
            and not re.search(r'[\\/:*?"<>|\x00-\x1f]', text) and not text.endswith((" ", ".")))


def entries(folder, skip=()):
    require(local(folder), "不支持目录联接")
    for path in sorted(folder.iterdir()):
        if path.name in SKIP or path.name in skip or path.suffix in (".pyc", ".pyo"):
            continue
        require(local(path), f"需要先处理链接 {path.name}")
        if path.is_dir():
            yield from entries(path)
        else:
            require(path.is_file(), f"无法核对 {path.name}")
            yield path


def tree(folder, skip=()):
    return {p.relative_to(folder).as_posix(): p for p in entries(folder, skip)}


def copy_files(files, dest, reuse=None):
    dirs, linked = set(), set()
    for index, (name, src) in enumerate(files.items()):
        if index % 256 == 0 and hasattr(bootstrap, "session"):
            bootstrap.session.checkpoint()
        target = dest / name
        if target.parent not in dirs:
            target.parent.mkdir(parents=True, exist_ok=True)
            dirs.add(target.parent)
        require(not target.exists(), f"两个包声明了相同文件 {name}")
        if reuse is not None and src == reuse / name:
            # Only files from the previously verified, immutable common layer are eligible.
            info = src.stat()
            if info.st_size >= 256 * 1024 and not info.st_mode & stat.S_IWRITE:
                try:
                    os.link(src, target)
                    linked.add(name)
                    continue
                except OSError:
                    pass  # A volume without hard links can still use a private copy.
        shutil.copyfile(src, target)
    return linked


def fingerprint(files, cache=None):
    digest = hashlib.sha256()
    size = 0
    for index, name in enumerate(sorted(files)):
        if index % 256 == 0 and hasattr(bootstrap, "session"):
            bootstrap.session.checkpoint()
        path = files[name]
        if cache is not None and path in cache:
            value, count = cache[path]
        else:
            with path.open("rb") as f:
                value, count = hashlib.file_digest(f, "sha256").digest(), f.tell()
            if cache is not None:
                cache[path] = value, count
        size += count
        digest.update(name.encode("utf8") + b"\0" + value)
    return digest.hexdigest(), size


def layer(store, kind, files, reuse=None):
    if reuse is not None:
        require(kind == "common" and reuse.parent == store / "common" and releases.DIGEST.fullmatch(reuse.name),
                "只能复用已核验的公共依赖")
        if os.name == "nt" and sys.getwindowsversion().build < 17763:
            reuse = None
    bootstrap.session.status("准备共享文件", {"python": "Python", "torch": "PyTorch", "common": "本体依赖",
                                              "addons": "插件依赖"}[kind])
    # Group labels and version strings are insufficient for modified builds.
    digest, size = fingerprint(files)
    dest = store / kind / digest
    # Hold the lease only for identical layers, including commit/rollback. Unrelated workspaces
    # can resolve, download and probe their own dependencies concurrently.
    session = bootstrap.session
    if hasattr(session, "locks"):
        key = hashlib.sha256((kind + digest).encode()).hexdigest()
        if key not in session.layer_keys:
            session.locks.enter_context(transactions.source_lock(store, key, session.checkpoint))
            session.layer_keys.add(key)
    if not dest.exists():
        temp = dest.parent / uid()
        pending = getattr(bootstrap.session, "pending", None)
        if pending:
            pending.track(temp)
            pending.track(dest)
        try:
            linked = copy_files(files, temp, reuse)
            require(fingerprint(tree(temp))[0] == digest, "共享文件在准备时发生变化")
            for name in files.keys() - linked:
                (temp / name).chmod(stat.S_IREAD)
            temp.rename(dest)
            bootstrap.session.created_layers.append(dest)
        except Exception:
            if temp.exists():
                discard(temp)
            raise
    else:
        verify_layer(store, kind, digest)
    return digest, size


def verify_layer(store, kind, digest):
    require(re.fullmatch("[a-f0-9]{64}", digest), "共享版本编号损坏")
    path = checked(store / kind / digest)
    require(fingerprint(tree(path))[0] == digest, f"共享文件发生变化，已阻止切换 · {kind}")
    return path


def unlink_staged_link(path):
    """Unlink a read-only Windows staging entry without changing attributes on its other names."""
    import ctypes
    from ctypes import wintypes
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    create = kernel.CreateFileW
    create.argtypes = (wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD, wintypes.LPVOID,
                       wintypes.DWORD, wintypes.DWORD, wintypes.HANDLE)
    create.restype = wintypes.HANDLE
    dispose = kernel.SetFileInformationByHandle
    dispose.argtypes = (wintypes.HANDLE, ctypes.c_int, wintypes.LPVOID, wintypes.DWORD)
    dispose.restype = wintypes.BOOL
    kernel.CloseHandle.argtypes = (wintypes.HANDLE,)
    # DELETE, share read/write/delete, OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT
    handle = create(str(path), 0x10000, 7, None, 3, 0x00200000, None)
    if handle == wintypes.HANDLE(-1).value:
        raise ctypes.WinError(ctypes.get_last_error())
    try:
        flags = wintypes.DWORD(0x01 | 0x02 | 0x10)  # delete, POSIX semantics, ignore read-only
        if not dispose(handle, 21, ctypes.byref(flags), ctypes.sizeof(flags)):  # FileDispositionInfoEx
            raise ctypes.WinError(ctypes.get_last_error())
    finally:
        kernel.CloseHandle(handle)


def discard(folder):
    # Only called on uncommitted directories created by this operation.
    def writable(func, path, error):
        if not isinstance(error, PermissionError):
            raise error
        if os.name == "nt" and os.path.isfile(path) and os.stat(path, follow_symlinks=False).st_nlink > 1:
            unlink_staged_link(path)
            return
        os.chmod(path, stat.S_IWRITE)
        func(path)
    for attempt in range(6):
        try:
            shutil.rmtree(folder, onexc=writable)
            return
        except PermissionError as exc:
            if attempt == 5 or getattr(exc, "winerror", 0) not in (5, 32):
                raise
            time.sleep(.15 * (attempt + 1))


def package_files(inv, names):
    files = {}
    visited = set()
    for name in sorted(names):
        rows = inv.distribution_files(name)
        require(rows, f"{name} 缺少文件清单")
        for rel, size in rows.items():
            if rel.startswith("bin/"):
                continue
            path = inv.site / rel
            if path.parent not in visited:
                require(inv.allowed(path.parent), "发行包含外部路径")
                visited.add(path.parent)
            require(local(path) and path.is_file() and path.stat().st_size == size, f"缺失或大小变化 · {rel}")
            require(rel not in files or files[rel] == path, f"安装路径重叠 · {rel}")
            files[rel] = path
    return files


def selected_packages(inv, plan, ownership=None):
    result = inv.analyze(plan)
    problems = [f'{p["name"]} {p["status"]}' for p in result["packages"]
                if p["owners"] and p["status"] != "满足已知要求"]
    ambiguous = {f"{p}　无可识别的依赖声明" for p in plan["plugins"]}
    ambiguous.update(f"{p}　停用插件或独立脚本需人工核对" for p in plan["plugins"] if p.lower().endswith(".py"))
    problems += [note for note in result["notes"] if note not in ambiguous]
    require(not problems, "依赖未通过，未切换。" + " / ".join(problems[:4]))
    if ownership is not None:
        ownership.update({p["name"]: sorted(p["owners"]) for p in result["packages"] if p["owners"]})
    return {p["name"]: p["version"] for p in result["packages"] if p["owners"]}


def package_plan(selection):
    require(isinstance(selection, dict), "缺少插件清单")
    names, packages = selection.get("plugins"), selection.get("extra")
    # Omitted arrays arrive as JSON null through the desktop request record.
    names = [] if names is None else names
    packages = [] if packages is None else packages
    require(isinstance(names, list) and all(safe_name(n) for n in names), "插件目录名无效")
    require(isinstance(packages, list) and all(isinstance(n, str) for n in packages), "工具包清单无效")
    plugins = sorted(set(names))
    extra = sorted({canonicalize_name(k, validate=True) for k in packages})
    return dict(plugins=plugins, extra=extra, includeResources=bool(selection.get("includeResources", True)))


def copy_plugins(source, target, names):
    target.mkdir(exist_ok=True, parents=True)
    require(local(source), "请先将外置插件导入私有目录")
    for name in names:
        src = source / name
        require(safe_name(name) and local(src) and src.is_dir(), f"无可用插件目录 {name}")
        copy_files(tree(src), target / name)


def base_files(source, version):
    py = source / "python"
    tag = "".join(version.split(".")[:2])
    components = ["python.exe", f"python{tag}.dll", "python3.dll", "vcruntime140.dll", "vcruntime140_1.dll"]
    files = {}
    for filename in components:
        if (py / filename).exists():
            require(local(py / filename), "解释器包含外部链接")
            files[filename] = py / filename
    for part in ("DLLs", "Lib"):
        for p in entries(py / part, {"site-packages", "test", "idlelib", "tkinter", "turtledemo", "ensurepip"}):
            files[p.relative_to(py).as_posix()] = p
    launcher = "Lib/venv/scripts/nt/" + ("python.exe" if version.startswith("3.12.") else "venvlauncher.exe")
    require(launcher in files, "此 Python 缺少 Windows venv 启动器")
    return files


def make_group(store, folder, req, source, plan, lock):
    inv = Inventory(source, "")
    ver = re.search(r'(?m)^#\s*define\s+PY_VERSION\s+"(\d+\.\d+\.\d+)"',
                    inv.read(source / "python/include/patchlevel.h"))
    require(ver, "无法从本地 Python 识别确切构建")
    version = ver[1]
    require(version == req["python"], "运行时与应用声明的版本不匹配")
    inv = Inventory(source, version)
    packages = selected_packages(inv, plan)
    require(packages == lock, "本体依赖与下载清单不一致，请核对安装文件")
    require("torch" in packages, "本体未声明可用的 PyTorch")
    core = inv.core
    require((core / "main.py").is_file(), "缺少 ComfyUI 本体")
    copy_files(tree(core, CORE_SKIP), folder / "ComfyUI")
    copy_plugins(core / "custom_nodes", folder / "ComfyUI/custom_nodes", plan["plugins"])
    pyid, pysize = layer(store, "python", base_files(source, version))
    tid, tsize = layer(store, "torch", package_files(inv, {"torch"}))
    # Keep a group's optional packages separate from the (much larger) core set.
    core_packages = packages
    if plan["plugins"] or plan["extra"]:
        core_packages = selected_packages(Inventory(source, version),
                                          dict(plugins=[], extra=[], includeResources=plan["includeResources"]))
        require(core_packages.items() <= packages.items(), "运行环境与本体锁定版本不一致")
    cid, csize = layer(store, "common", package_files(inv, core_packages.keys() - {"torch"}))
    additions = packages.keys() - core_packages.keys()
    aid, asize = layer(store, "addons", package_files(inv, additions)) if additions else (None, 0)
    return dict(id=folder.name, name=req["name"], source="ComfyUI " + bootstrap.CORE, device=req["device"],
                plan=plan, python=version,
                torch=packages["torch"], packages=packages, pythonId=pyid, torchId=tid, commonId=cid,
                addonsId=aid, addonsBytes=asize, sharedBytes=pysize + tsize + csize + asize,
                template=fingerprint(tree(folder / "ComfyUI"))[0])


def paths(store, group, *, progress=False):
    kinds = ["python", "torch", "common"]
    if group.get("addonsId"):
        kinds.append("addons")
    verified = []
    for kind in kinds:
        if progress:
            label = {"python": "Python", "torch": "PyTorch", "common": "本体依赖", "addons": "附加依赖"}[kind]
            bootstrap.session.status("核验共享文件", label)
        verified.append(verify_layer(store, kind, group[kind + "Id"]))
    return tuple(verified)


def make_env(folder, shared, version):
    py = shared[0]
    scripts = folder / "venv/Scripts"
    site = folder / "venv/Lib/site-packages"
    scripts.mkdir(parents=True)
    site.mkdir(parents=True)
    launcher = "python.exe" if version.startswith("3.12.") else "venvlauncher.exe"
    shutil.copyfile(py / "Lib/venv/scripts/nt" / launcher, scripts / "python.exe")
    (folder / "venv/pyvenv.cfg").write_text(
        f"home = {py}\nversion = {version}\ninclude-system-site-packages = false\nexecutable = {py / 'python.exe'}\n", encoding="utf8")
    (site / "_hub.pth").write_text("".join(f"{path}\n" for path in shared[1:]), encoding="utf8")
    return site


class Resolved(Inventory):
    """Re-check package declarations against exactly what the candidate can import."""
    def __init__(self, folder, group, shared, private):
        super().__init__(folder, group["python"])
        self.locations = [*shared[1:], private]

    def allowed(self, path):
        for place in self.locations:
            if path.is_relative_to(place):
                require(path.resolve().is_relative_to(place), "包目录越界")
                return True
        return super().allowed(path)

    def installed_packages(self):
        for place in self.locations:
            self.site = place
            super().installed_packages()
        return bool(self.installed)

    def measure(self, packages):
        if getattr(self, "measuring", False):
            super().measure(packages)


def managed_inventory(folder):
    checked(folder)
    store = checked(folder.parent.parent)
    require(store.name == DATA_NAME and folder.parent.name == "versions", "无效的工作区目录")
    db = store / "catalog.sqlite"
    require(db.is_file() and local(db), "管理库不可用")
    conn = sqlite3.connect(db.as_uri() + "?mode=ro", uri=True)
    try:
        data = read_catalog(conn)
    finally:
        conn.close()
    rev = find([v for ws in data["workspaces"] for v in ws["versions"]], folder.name)
    group = find(data["groups"], rev["group"])
    shared = []
    for kind in ("python", "torch", "common", "addons"):
        key = group.get(kind + "Id")
        if key:
            require(re.fullmatch("[0-9a-f]{64}", key), "运行文件编号损坏")
            shared.append(checked(store / kind / key))
    inv = Resolved(folder, group, shared, checked(folder / "venv/Lib/site-packages"))
    owner = next(item for item in data["workspaces"] if rev in item["versions"])
    inv.sources = releases.defaults(group, rev)
    inv.manual = rev.get("requested", {})
    inv.bindings = owner.get("bindings", {}) if owner["current"] == rev["id"] else {}
    inv.measuring = True
    return inv


def top_names(folder):
    return {p.name.lower().split(".")[0] for p in folder.iterdir() if not p.name.endswith(".dist-info")}


def separate_manuals(layers):
    """Wheel data such as share/man/man1/*.1 can coexist only as disjoint documentation."""
    seen = set()
    for layer in layers:
        for root in layer.iterdir():
            if root.name.casefold().split(".")[0] != "share":
                continue
            # A module (share.py, share.pyd), another data tree or a redirected path is not a manual.
            if root.name.casefold() != "share" or not local(root) or not root.is_dir():
                return False
            prior = len(seen)
            for path in root.rglob("*"):
                relative = path.relative_to(root).as_posix().casefold()
                if not local(path):
                    return False
                if path.is_dir():
                    if not re.fullmatch(r"man(?:/man[1-9])?", relative):
                        return False
                elif (not path.is_file() or relative in seen or
                      not re.fullmatch(r"man/man([1-9])/[^/]+\.\1(?:\.gz)?", relative)):
                    return False
                else:
                    seen.add(relative)
            if len(seen) == prior:
                return False
    return bool(seen)


def check_module_paths(shared, site):
    layers = [*shared, site]
    seen = set()
    for layer in layers:
        names = top_names(layer)
        overlap = seen & names
        if "share" in overlap and separate_manuals(layers):
            overlap.remove("share")
        if overlap:
            problem = "私有包会遮蔽共享模块" if layer == site else "两层共享包提供了同名模块"
            raise ValueError(f"{problem}，已阻止切换 · {', '.join(sorted(overlap)[:5])}")
        seen.update(names)


def validate(folder, group, shared, combined, ownership=None):
    site = folder / "venv/Lib/site-packages"
    check_module_paths(shared[1:], site)
    require(not any(p.name != "_hub.pth" for p in site.glob("*.pth")), "私有包含启动脚本，需人工核对")
    require(not top_names(site).intersection({"sitecustomize", "usercustomize", "site", "pip"}), "不允许修改解释器启动路径")
    inv = Resolved(folder, group, shared, site)
    required = selected_packages(inv, combined, ownership)
    require(not inv.ambiguous, "私有包与共享包重复")
    require(inv.installed == required, "实际安装与工作区依赖清单不一致")
    return {k: v for k, v in required.items() if k not in group["packages"]}


PROBE = """import sys,json,importlib.metadata as md
import torch
print(json.dumps(dict(prefix=sys.prefix,base=sys.base_prefix,exe=sys.executable,torch=torch.__file__,
    version=torch.__version__,paths=sys.path,packages={d.name:d.version for d in md.distributions()})))
"""


def child_env(folder):
    system = os.environ["SystemRoot"]
    cache = folder / "cache"
    cache.mkdir(exist_ok=True)
    env = {key: os.environ[key] for key in ("SystemRoot", "WINDIR", "COMSPEC", "SystemDrive", "NUMBER_OF_PROCESSORS",
                                          "PROCESSOR_ARCHITECTURE") if key in os.environ}
    env.update(PATH=os.pathsep.join((str(folder / "venv/Scripts"), system + "\\System32", system)),
               USERPROFILE=str(cache), LOCALAPPDATA=str(cache), APPDATA=str(cache), TEMP=str(cache), TMP=str(cache),
               PYTHONNOUSERSITE="1", PYTHONDONTWRITEBYTECODE="1", PIP_NO_INDEX="1",
               HF_HUB_OFFLINE="1", TORCH_HOME=str(cache / "torch"), HF_HOME=str(cache / "hf"))
    return env


def probe(folder, group, shared, packages):
    exe = folder / "venv/Scripts/python.exe"
    done = subprocess.run([exe, "-I", "-B", "-X", "utf8", "-c", PROBE], cwd=folder,
                          capture_output=True, encoding="utf8", errors="replace", env=child_env(folder), timeout=100)
    require(done.returncode == 0, "运行验证失败 " + done.stderr.strip()[-500:])
    data = json.loads(done.stdout.strip().splitlines()[-1])
    require(Path(data["prefix"]) == folder / "venv" and Path(data["base"]) == shared[0]
            and Path(data["exe"]) == exe and Path(data["torch"]).is_relative_to(shared[1])
            and data["version"] == group["torch"], "Python 或 PyTorch 未从指定运行时加载")
    require(all(any(Path(p).is_relative_to(base) for base in [folder / "venv", *shared])
                for p in data["paths"]), "检测到非受管 Python 路径")
    actual = {canonicalize_name(k): str(Version(v)) for k, v in data["packages"].items()}
    require(actual == {**group["packages"], **packages}, "实际包版本与锁定记录不一致")


def wheel_target(path, previous):
    require(path.is_file() and local(path) and path.suffix == ".whl", "请选择本地 wheel 文件")
    name, version, _, tags = parse_wheel_filename(path.name)
    require(name in previous, "只可更新当前工作区的私有包。共享依赖请在环境维护中准备新组合后切换。")
    require(str(version) != previous[name], "已安装此版本")
    require(any(str(t) == "py3-none-any" for t in tags), "单包更新仅支持 py3-none-any 类型的 wheel")
    return name, str(version)


def install_wheel(path, dest):
    """Extract a private distribution without invoking pip or any install hooks."""
    budget = Budget(512 * 1024**2)
    with zipfile.ZipFile(path) as wheel:
        infos = wheel.infolist()
        require(len(infos) <= 30000 and sum(i.file_size for i in infos) <= 512 * 1024**2, "wheel 超出本地更新限制")
        dirs = {i.filename.split("/")[0] for i in infos if i.filename.endswith(".dist-info/METADATA")}
        require(len(dirs) == 1, "wheel 元数据异常")
        dist = dirs.pop()
        require(dist.endswith(".dist-info") and "/" not in dist, "wheel 元数据位置异常")
        for item in infos:
            if item.is_dir():
                continue
            parts = item.filename.split("/")
            require(all(safe_name(part) for part in parts) and not parts[0].lower().endswith(".data")
                    and not item.filename.lower().endswith((".pyd", ".dll", ".exe", ".pth", ".pyc"))
                    and not stat.S_ISLNK(item.external_attr >> 16), "wheel 包含不支持的文件或路径")
            target = dest.joinpath(*parts)
            target.parent.mkdir(exist_ok=True, parents=True)
            with target.open("xb") as output, wheel.open(item) as source:
                budget.copy(source, output, item.file_size)


def merge_plan(base, extra):
    return dict(plugins=sorted(set(base["plugins"] + extra["plugins"])),
                extra=sorted(set(base["extra"] + extra["extra"])),
                includeResources=base["includeResources"])


def synced_presets(files):
    """Recognize QwenVL's generated Garage cache without exempting a whole plugin directory."""
    for key, listing in files.items():
        if not key.endswith("/.garage-manifest"):
            continue
        match = re.fullmatch(r"(ComfyUI/custom_nodes/[^/]+/)presets_remote/\.garage-manifest", key)
        if not match or match[1] + "qwenvl_presets.py" not in files or listing.stat().st_size > 64 * 1024:
            continue
        try:
            rows = listing.read_text(encoding="ascii").splitlines()
        except UnicodeError:
            continue
        if not rows:
            continue
        base = match[1] + "presets_remote/"
        verified = {key}
        for line in rows:
            entry = re.fullmatch(r"([A-Za-z0-9_-]+\.json) ([0-9a-f]{40})", line)
            if not entry or base + entry[1] in verified:
                break
            name = base + entry[1]
            path = files.get(name)
            if path is None:  # The remote list also includes files that failed to download.
                continue
            if path.stat().st_size > 8 * 1024**2:
                break
            data = path.read_bytes()
            # Git blob IDs identify unedited presets, never executable files or install sources.
            blob = hashlib.sha1(f"blob {len(data)}\0".encode() + data, usedforsecurity=False).hexdigest()
            if blob != entry[2]:
                break
            verified.add(name)
        else:
            yield from verified


def matches_revision(folder, revision, skip_plugin=None, *, cache=None):
    return manifest(folder, skip_plugin, expected=revision["manifest"], cache=cache)[0] == revision["manifest"]


def manifest(folder, skip_plugin=None, *, expected=None, cache=None):
    files = tree(folder / "venv")
    for name, path in tree(folder / "ComfyUI", CORE_SKIP - {"custom_nodes"}).items():
        if skip_plugin and (name == f"custom_nodes/{skip_plugin}" or name.startswith(f"custom_nodes/{skip_plugin}/")):
            continue
        files["ComfyUI/" + name] = path
    # This pinned plugin copies its default config on first import. Keep checking
    # the shipped default and source, and still reject linked files via tree().
    settings = "ComfyUI/custom_nodes/ComfyUI-Custom-Scripts/pysssss"
    if settings + ".default.json" in files:
        files.pop(settings + ".json", None)
    # Snapshots still archive the full data set. Older revisions may have recorded the
    # complete cache at import, so accept their exact original fingerprint as well.
    synced = set(synced_presets(files))
    if not synced:
        return fingerprint(files, cache)
    result = fingerprint({k: v for k, v in files.items() if k not in synced}, cache)
    if expected is not None and result[0] != expected:
        return fingerprint(files, cache)
    return result


def add_plugins(store, shared, target, site, names, installed, version):
    require(names <= bootstrap.PLUGINS, "所选插件暂时不在安装目录中")
    for name in names:
        bootstrap.extract(bootstrap.archive(store, name), target / "custom_nodes" / name)
    if "ComfyUI-GGUF" in names:
        extra = {k: v for k, v in bootstrap.LOCK[version]["plugins"].items() if k not in installed}
        if extra:
            with transactions.stage(store) as temp:
                inv = Inventory(Path(temp), version)
                inv.site.mkdir(parents=True)
                bootstrap.wheels(shared[0] / "python.exe", inv.site, extra)
                inv.installed_packages()
                require(inv.installed == {k: v["version"] for k, v in extra.items()}, "插件工具包版本不符")
                copy_files(package_files(inv, extra), site)


def reusable_runtime(req, groups):
    """An existing template containing plugins must not inject them into a clean copy."""
    version = req.get("python") or bootstrap.PYTHON
    rows = bootstrap.resolve(version, req.get("torch") or "2.9.1", req.get("device"))
    lock = {k: v["version"] for k, v in rows.items()}
    return next((g for g in groups if g["python"] == version and g.get("device") == req.get("device")
                 and g["source"] == "ComfyUI " + bootstrap.CORE and g["packages"] == lock
                 and not g["plan"]["plugins"] and not g["plan"]["extra"] and not g.get("addonsId")
                 and not g.get("corePin") and not g.get("variant")), None)


def duplicate(store, target, group, previous, *, trial_layers=None):
    import snapshots
    source = checked(store / "versions" / previous["id"])
    require(matches_revision(source, previous), "源工作区已被外部修改，请先核对文件")
    shared = trial_layers or paths(store, group)
    bootstrap.session.status("复制工作区", "插件、独立依赖、界面设置与工作流")
    # No hardlinks to a writable plugin tree. The venv itself only references this store's
    # immutable layers, so its launcher and private wheels can be copied byte for byte.
    copy_files(snapshots.files_for(source), target)
    (target / "ComfyUI/custom_nodes").mkdir(exist_ok=True)
    stamp, size = manifest(target, expected=previous["manifest"])
    require(stamp == previous["manifest"], "复制过程中源文件已变化，请重试")
    if not trial_layers:
        bootstrap.session.status("验证副本", group["torch"])
        probe(target, group, shared, previous["packages"])
    return dict(previous, id=target.name, path=str(target), privateBytes=size, manifest=stamp,
                created=time.strftime("%Y-%m-%d %H:%M:%S"), reason="复制工作区")


def install_group(store, folder, req, plan, groups):
    device = req.get("device")
    version = req["python"] = req.get("python") or bootstrap.PYTHON
    packages = bootstrap.resolve(version, req.get("torch") or "2.9.1", device)
    lock = {k: v["version"] for k, v in packages.items()}
    previous = next((g for g in groups if not g.get("variant") and g.get("device") == device and g["python"] == version
                     and g["source"] == "ComfyUI " + bootstrap.CORE
                     and all(g["packages"].get(k) == v for k, v in lock.items())), None)
    with transactions.stage(store) as working:
        stage = Path(working)
        if previous is None:
            versions = bootstrap.prepare(store, stage, device, plan["plugins"], version, packages)
            return make_group(store, folder, req, stage, plan, versions)
        bootstrap.session.status("复用已安装的运行环境", previous["name"])
        # The new workspace probes every referenced layer again before publishing.
        template = checked(store / "groups" / previous["id"] / "ComfyUI")
        require(fingerprint(tree(template))[0] == previous["template"], "原运行环境模板已被修改")
        target = folder / "ComfyUI"
        copy_files(tree(template, {"custom_nodes"}), target)
        (target / "custom_nodes").mkdir()
        aid, size = None, 0
        for name in plan["plugins"]:
            bootstrap.extract(bootstrap.archive(store, name), target / "custom_nodes" / name)
        if "ComfyUI-GGUF" in plan["plugins"]:
            extra = bootstrap.LOCK[version]["plugins"]
            lock.update({k: v["version"] for k, v in extra.items()})
            if previous.get("addonsId") and previous["packages"] == lock:
                aid, size = previous["addonsId"], previous["addonsBytes"]
            else:
                py = verify_layer(store, "python", previous["pythonId"])
                inv = Inventory(stage, version)
                inv.site.mkdir(parents=True)
                bootstrap.wheels(py / "python.exe", inv.site, extra)
                inv.installed_packages()
                aid, size = layer(store, "addons", package_files(inv, extra))
        return dict(previous, id=folder.name, name=req["name"], plan=plan, packages=lock,
                    addonsId=aid, addonsBytes=size, template=fingerprint(tree(target))[0],
                    sharedBytes=previous["sharedBytes"] - previous.get("addonsBytes", 0) + size)


def build(store, folder, group, plan, previous, wheel, adding=False):
    expected = wheel_target(Path(wheel), previous["packages"]) if wheel else None
    shared = paths(store, group, progress=True)
    bootstrap.session.status("创建工作区")
    site = make_env(folder, shared, group["python"])
    combined = merge_plan(group["plan"], plan)
    target = folder / "ComfyUI"
    if wheel or adding:
        old = checked(store / "versions" / previous["id"])
        require(matches_revision(old, previous), "当前版本存在外部改动，请核对后再更新")
        copy_files(tree(old / "ComfyUI", CORE_SKIP - {"custom_nodes"}), target)
        meta = Inventory(old, group["python"])
        meta.site = old / "venv/Lib/site-packages"
        meta.installed_packages()
        keep = set(previous["packages"])
        if wheel:
            install_wheel(Path(wheel), site)
            keep.remove(expected[0])
        copy_files(package_files(meta, keep), site)
        if adding:
            present = set(previous["plan"]["plugins"]) | set(group["plan"]["plugins"])
            additions = set(plan["plugins"]) - present
            require(additions, "所选插件已在当前工作区内")
            add_plugins(store, shared, target, site, additions, group["packages"].keys() | keep, group["python"])
    else:
        bootstrap.session.status("准备本体", "ComfyUI")
        template = checked(store / "groups" / group["id"] / "ComfyUI")
        require(fingerprint(tree(template))[0] == group["template"], "运行环境模板已被修改")
        copy_files(tree(template), target)
        addons = set(plan["plugins"]) - set(group["plan"]["plugins"])
        require(not plan["extra"], "无法自动准备未锁定的额外工具包")
        add_plugins(store, shared, target, site, addons, group["packages"], group["python"])
    (target / "custom_nodes").mkdir(exist_ok=True)
    bootstrap.session.status("核验工作区依赖")
    packages = validate(folder, group, shared, combined)
    if expected:
        require(packages == {**previous["packages"], expected[0]: expected[1]}, "wheel 名称、版本或依赖变化超出预期")
    bootstrap.session.checkpoint()
    bootstrap.session.status("验证运行时", group["torch"])
    probe(folder, group, shared, packages)
    stamp, size = manifest(folder)
    return dict(id=folder.name, group=group["id"], plan=plan, packages=packages,
                manifest=stamp, privateBytes=size, path=str(folder),
                created=time.strftime("%Y-%m-%d %H:%M:%S"))


def read_catalog(conn):
    return catalog.read(conn)


def hydrate(data, store):
    for item in data["workspaces"]:
        if "legacyAssets" not in item:
            item["legacyAssets"] = legacy_assets(store, item)
        if "protected" not in item:
            item["protected"] = protected_defaults(find(item["versions"], item["current"]))
    return data


def find(rows, code):
    require(isinstance(code, str) and ID.fullmatch(code), "缺少有效的记录编号")
    item = next((r for r in rows if r["id"] == code), None)
    require(item, "记录不存在，请刷新")
    return item


def cache_usage(store, clean=False):
    root = store / "downloads"
    count = size = incomplete = 0
    if root.is_dir():
        for bucket in checked(root).iterdir():
            if local(bucket) and bucket.is_dir() and releases.DIGEST.fullmatch(bucket.name):
                for path in bucket.iterdir():
                    if (local(path) and path.is_file() and path.stat().st_nlink == 1 and
                            re.fullmatch(r"[a-zA-Z0-9_.+-]+\.whl(?:\.part)?", path.name)):
                        count += 1
                        size += path.stat().st_size
                        incomplete += int(path.suffix == ".part")
                        if clean:
                            path.unlink()
                if clean and not any(bucket.iterdir()):
                    bucket.rmdir()
    return dict(files=count, size=size, partial=incomplete)


def legacy_assets(store, item):
    """Keep populated media folders from the previous app version in place."""
    identity = item["current"]
    if not ID.fullmatch(identity):
        return {}
    result = {}
    for key in ("models", "input", "output"):
        folder = store / "versions" / identity / "ComfyUI" / key
        if folder.is_dir() and folder.resolve() == folder and any(folder.iterdir()):
            result[key] = identity
    return result


def verify_revision(store, group, revision):
    folder = checked(store / "versions" / revision["id"])
    require(matches_revision(folder, revision), "版本文件被修改，无法安全切换")
    probe(folder, group, paths(store, group), revision["packages"])


def protected_defaults(version):
    pins = version.get("sources", {})
    return sorted(["plugin:" + name for name, pin in pins.items() if pin["kind"] == "手动导入"] +
                  ["package:" + name for name in version.get("plan", {}).get("extra", [])])


def protection_keys(group, revision):
    plugins = {"plugin:" + n for n in revision["sources"] if n != releases.CORE}
    packages = {"package:" + n for n in [*revision["packages"], *group["packages"]]}
    return plugins | packages


def protect_change(item, groups, new_revision, action):
    """Protection guards removal, separately from version pinning. History is an explicit replacement."""
    keep = set(item.get("protected", protected_defaults(new_revision)))
    if action == "rollback":
        keep.update("package:" + k for k in new_revision.get("requested", {}))
    remaining = protection_keys(find(groups, new_revision["group"]), new_revision)
    missing = keep - remaining
    if missing and action not in ("rollback", "restore"):
        names = "、".join(n.split(":", 1)[-1] for n in sorted(missing)[:6])
        raise ValueError(f"此变更会移出已保护的项目 {names}，请先核对并取消保护。")
    item["protected"] = sorted(keep & remaining)


def action(req):
    import snapshots
    import updates
    import trials
    parent = checked(req["parent"])
    store = parent / DATA_NAME
    for ancestor in (parent, *parent.parents):
        require(ancestor.name.casefold() != DATA_NAME.casefold() and not (
            (ancestor / "python").is_dir() and (ancestor / "ComfyUI").is_dir()),
            "请把完整程序解压到其他运行环境和管理库之外的本地目录")
    require(not req.get("source"), "安装使用 Hub 内置的发行清单")
    op = req["action"]
    require(op in transactions.ALL, "未知操作")
    template = req.get("template")
    if template is not None:
        require(op == "install" and template in TEMPLATES and not req.get("share"), "内置模板只允许复制")
        requested = package_plan(req.get("plan") or {})
        require(not requested["extra"] and (not requested["plugins"] or
                requested["plugins"] == list(TEMPLATES[template])), "不能更改内置模板的插件")
        req["plan"] = {"plugins": list(TEMPLATES[template])}
    bootstrap.session = bootstrap.Downloads(store, req.get("network"))
    db = store / "catalog.sqlite"
    if not db.exists() and op in ("resources", "core-list"):
        import resources
        empty = dict(groups=[], workspaces=[])
        if op == "resources":
            return dict(empty, result=dict(repository=resources.inventory(store, empty)))
        # An empty library does not need to exist for a public release list.
        with tempfile.TemporaryDirectory(dir=parent) as tmp:
            return dict(empty, result=releases.options(Path(tmp), releases.CORE, releases.pin(releases.CORE)["repo"]))
    if op == "cache" and not store.exists():
        return dict(groups=[], workspaces=[], result=dict(cache=cache_usage(store)))
    if op == "list" and not store.exists():
        return dict(groups=[], workspaces=[])
    if not store.exists():
        require(op in ("install", "core-add", "plugin-add", "plugin-import"), "请先安装 ComfyUI")
        store.mkdir()
    checked(store)
    require(local(db) and (db.exists() or not any(store.iterdir())), "ComfyUI-HubData 目录异常，请检查该目录中的 catalog.sqlite")
    if op == "list" and not db.exists():
        return dict(groups=[], workspaces=[])
    with ExitStack() as locks:
        bootstrap.session.locks = locks
        bootstrap.session.layer_keys = set()
        if op not in transactions.READ:
            locks.enter_context(transactions.lease(store / "maintenance.lock", "有任务正在使用此仓库，请稍后再试。",
                                                    shared=op not in transactions.MAINTENANCE))
        if op in transactions.WORKSPACE:
            locks.enter_context(transactions.active(store, req.get("workspace")))
        if op == "install":
            locks.enter_context(transactions.lease(store / "runtime.lock", "正在准备共享运行环境，请稍后再试。",
                                                    transient=True, checkpoint=bootstrap.session.checkpoint))
        if op in transactions.READ | transactions.PREVIEW:
            conn = sqlite3.connect(db.as_uri() + "?mode=ro", uri=True, timeout=5)
        else:
            conn = sqlite3.connect(db, timeout=5)
        locks.callback(conn.close)
        if op in ("install", "core-add", "plugin-add", "plugin-import"):
            conn.execute("CREATE TABLE IF NOT EXISTS catalog(id INTEGER PRIMARY KEY, body TEXT NOT NULL)")
        data = hydrate(read_catalog(conn), store)
        groups, spaces = data["groups"], data["workspaces"]
        if op == "list":
            return data
        if op == "verify":
            _, revision, group, _ = updates.current(store, data, req)
            verify_revision(store, group, revision)
            return data
        if op == "snapshot-check":
            item, prev, group, _ = updates.current(store, data, req)
            return dict(data, result=dict(snapshotCheck=snapshots.check(store, data, item, prev, req.get("version"))))
        if op == "batch-review":
            return dict(data, result=dict(batch=trials.review(store, data, req)))
        if op == "removal-review":
            import removal
            return dict(data, result=dict(removal=removal.review(store, data, req)))
        if op == "package-review":
            import packages
            return dict(data, result=dict(package=packages.review(store, data, req)))
        if op == "core-list":
            return dict(data, result=releases.options(store, releases.CORE, releases.pin(releases.CORE)["repo"]))
        if op == "resources":
            import resources
            return dict(data, result=dict(repository=resources.inventory(store, data)))
        if op == "recover":
            transactions.remnants(store, data, True)
            return data
        if op == "prune":
            import resources
            base = deepcopy(data)
            with resources.prune(store, data, req):
                return catalog.commit(conn, store, base, data, lambda d: hydrate(d, store), None)
        if op in ("cache", "clear-cache"):
            return dict(data, result=dict(cache=cache_usage(store, op == "clear-cache")))
        if op == "search":
            return dict(data, result=releases.search(req.get("name")))
        if op == "releases":
            item, prev, group, _ = updates.current(store, data, req)
            name = req["component"]
            repo = updates.target_repo(item, group, prev, name, req.get("repo"))
            return dict(data, result=updates.available(store, data, item, group, name, repo))
        if op == "review":
            return dict(data, result=updates.review(store, data, req))
        job = req.get("job")
        if job:
            require(ID.fullmatch(job), "无效的队列任务编号")
            if job in data.get("receipts", []):
                return data
        base = deepcopy(data)
        pending = transactions.Pending(store)
        bootstrap.session.pending = pending
        try:
            if op in ("core-add", "plugin-add", "plugin-import", "package-add"):
                import resources
                resources.acquire(store, data, req)
            else:
                mutate(store, data, req, pending)
            import resources
            resources.collect(store, data, base["groups"])
            bootstrap.session.checkpoint()
            result = catalog.commit(conn, store, base, data, lambda d: hydrate(d, store), job)
        except BaseException:
            # A failed operation owns its UUID directories and still holds every layer lease.
            for rel in reversed(pending.paths):
                path = store / rel
                if path.exists():
                    discard(path)
            for archive in bootstrap.session.created_snapshots:
                archive.unlink(missing_ok=True)
            pending.done()
            raise
        # A crash here leaves a journal, never an unregistered current version.
        try:
            pending.done()
        except OSError:
            pass  # Exclusive maintenance compares every journal against the committed catalog.
        bootstrap.session.committed()
        return result


def mutate(store, data, req, pending):
    import snapshots
    import updates
    import trials
    op, template = req["action"], req.get("template")
    import packages
    groups, spaces = data["groups"], data["workspaces"]
    group_folder = None
    for directory in ("groups", "versions", "common", "addons", "python", "torch"):
        child = store / directory
        child.mkdir(exist_ok=True)
        checked(child)
    if op in ("install", "create", "clone", "trial", "flow-copy", "slim", "snapshot-copy"):
        name = req["name"].strip()
        require(bool(name) and len(name) <= 60, "名称须为 1 至 60 个字符")
        require(name not in ("纯净工作区", "常用工作区"), "请给副本取一个与内置模板不同的名称")
        require(not any(r["name"].casefold() == name.casefold() for r in spaces), "名称已使用")
        req["name"] = name
    if op == "install":
        selected = package_plan(req.get("plan") or {})
        require(not selected["extra"] and set(selected["plugins"]) <= bootstrap.PLUGINS, "插件清单不受支持")
        base = selected if req.get("share") else package_plan({})
        group = reusable_runtime(req, groups) if template else None
        if group is None:
            group_folder = pending.allocate("groups")
            group = install_group(store, group_folder, req, base, groups)
            groups.append(group)
        else:
            bootstrap.session.status("复用已安装的运行环境", group["torch"])
        req["group"] = group["id"]
        if req.get("share"):
            req["plan"] = {}
        op = "create"
    if op in ("clone", "trial", "flow-copy", "slim", "snapshot-copy"):
        source, prev, group, _ = updates.current(store, data, req)
        ws = dict(id=uid(), name=req["name"], current=None, versions=[], legacyAssets={},
                  bindings=source.get("bindings", {}).copy(), locked=source.get("locked", []).copy(),
                  protected=list(source["protected"]))
        spaces.append(ws)
    elif op == "create":
        ws = dict(id=uid(), name=req["name"], current=None, versions=[], legacyAssets={})
        if template:
            ws["template"] = template
        spaces.append(ws)
        prev = None
        plan = package_plan(req.get("plan") or {})
        group = find(groups, req["group"])
    else:
        ws, prev, group, _ = updates.current(store, data, req)
        plan = prev["plan"]
        if op == "plugins":
            plan = merge_plan(plan, package_plan(req["plan"]))
    if op == "protect":
        key = req["component"]
        valid = protection_keys(group, prev)
        require(key in valid and isinstance(req.get("locked"), bool), "此项目不在当前工作区中")
        keep = set(ws["protected"])
        (keep.add if req["locked"] else keep.discard)(key)
        ws["protected"] = sorted(keep)
    elif op in ("bind", "lock"):
        name = req["component"]
        require(name in prev["sources"], "此组件不在当前工作区中")
        if op == "bind":
            require(name != releases.CORE, "本体仓库固定为官方来源")
            require(name not in ws.get("locked", []), "请先解锁该插件。")
            binding = ws.setdefault("bindings", {})
            if req.get("repo"):
                binding[name] = releases.repository(req["repo"])
            else:
                binding.pop(name, None)
        else:
            require(isinstance(req.get("locked"), bool), "缺少锁定状态")
            locked = set(ws.get("locked", []))
            (locked.add if req["locked"] else locked.discard)(name)
            ws["locked"] = sorted(locked)
    elif op == "snapshot":
        title = (req.get("name") or "").strip()
        require(0 < len(title) <= 60, "快照名称须为 1 至 60 个字符")
        paths(store, group)
        note = (req.get("note") or "").strip()
        require(len(note) <= 240, "备注不能超过 240 个字符")
        snapshots.save(store, ws, prev, title, manual=True, note=note)
    else:
        change = updates.approved(store, ws, prev, req) if op == "change" else None
        reasons = {"plugins": "添加插件", "upgrade": "更换私有包", "switch": "切换运行环境",
                   "flow-apply": "补齐工作流依赖", "removal-apply": "移出并清理依赖",
                   "rollback": "切换历史版本", "restore": "恢复快照", "create": "创建工作区"}
        if op == "package-apply":
            package = packages.approved(store, ws, prev, req)
            reasons[op] = "更改 Python 包 " + package["name"]
        if change:
            reasons[op] = "更换 " + change["component"]
        if op in ("restore", "snapshot-copy"):
            origin = source if op == "snapshot-copy" else ws
            check = snapshots.check(store, data, origin, prev, req.get("version"))
            issues = check["copyIssues" if op == "snapshot-copy" else "issues"]
            require(not issues, " / ".join(issues))
            require((op == "restore" and not req.get("review")) or check["id"] == req.get("review"),
                    "当前状态发生变化，请重新核对恢复差异。")
        if prev and op not in ("clone", "trial", "flow-copy", "slim", "snapshot-copy"):
            backup = snapshots.save(store, ws, prev, reasons[op] + " 前", skip=change and change["adopt"],
                                    recovery=op in ("restore", "rollback"))
            if op == "restore":
                require(backup or check["warnings"], "当前文件已发生变化，请重新核对备份。")
        reusable = updates.reusable_combination(store, ws, groups, prev, change) if change else None
        if reusable:
            rev = reusable
        elif op == "rollback":
            rev = find(ws["versions"], req["version"])
            group = find(groups, rev["group"])
            verify_revision(store, group, rev)
            if "locked" in ws:
                ws["locked"] = [n for n in ws["locked"] if n in rev["sources"]]
            if "bindings" in ws:
                ws["bindings"] = {n: repo for n, repo in ws["bindings"].items() if n in rev["sources"]}
        else:
            candidate = pending.allocate("versions")
            if op == "clone":
                rev = duplicate(store, candidate, group, prev)
            elif op == "slim":
                import slim
                rev = slim.create(store, candidate, source, ws, group, prev, req)
            elif op in ("trial", "flow-copy", "flow-apply"):
                rev = trials.install(store, candidate, ws if op == "flow-apply" else source, ws, group, prev, req)
            elif op == "removal-apply":
                import removal
                rev = removal.apply(store, candidate, ws, group, prev, req)
            elif op == "package-apply":
                rev = packages.apply(store, candidate, group, prev, package, ws, groups, pending)
            elif op in ("restore", "snapshot-copy"):
                rev = snapshots.restore(store, candidate, ws, data, req.get("version"), origin)
                current = snapshots.preference_state(store / "versions" / prev["id"])
                require(snapshots.state_id(store, current) == check["stateId"],
                        "验证期间工作流、设置或目标路径发生变化，请重新核对。")
            elif op == "switch":
                target_group = find(groups, req["group"])
                target_group = updates.compatible_group(store, groups, target_group, prev["sources"][releases.CORE], pending)
                require(target_group["id"] != prev["group"], "当前已使用这套 Python 和 PyTorch，请选择另一套运行环境。")
                rev = updates.switch_group(store, candidate, group, target_group, prev, ws.get("locked", []))
            elif change:
                if change["component"] == releases.CORE:
                    group_folder = pending.allocate("groups")
                rev = updates.apply_change(store, candidate, group_folder, groups, group, prev, change)
                if change["original"] is None:
                    ws["protected"] = sorted(set(ws["protected"]) | {"plugin:" + change["component"]})
            else:
                if op == "upgrade":
                    require(req.get("wheel"), "未选择安装包")
                rev = build(store, candidate, group, plan, prev, req.get("wheel") if op == "upgrade" else None,
                            adding=op == "plugins")
                if prev:
                    copy_files(snapshots.preferences(store / "versions" / prev["id"]), candidate)
                    rev["sources"] = prev["sources"].copy()
                rev["sources"] = releases.defaults(group, rev)
                rev["reason"] = reasons[op]
            rev.pop("revisionId", None)
            if change and change["component"] == releases.CORE:
                rev["revisionId"] = prev.get("revisionId", prev["id"])
            packages.annotate(rev, None if op in ("restore", "snapshot-copy") else prev, find(groups, rev["group"]))
            ws["versions"].insert(0, rev)
        catalog.select(ws, rev)
        protect_change(ws, groups, rev, op)



if __name__ == "__main__":
    sys.modules["workspace"] = sys.modules[__name__]
    try:
        query = json.loads(sys.stdin.buffer.read(1024 * 1024))
        result = action(query)
        sys.stdout.buffer.write(json.dumps(result, ensure_ascii=False).encode("utf8"))
    except Exception as exc:
        sys.stderr.buffer.write((str(exc) or type(exc).__name__).encode("utf8"))
        sys.exit(1)
