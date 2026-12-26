"""Short catalog commits, OS lifetime leases and ownership of unfinished directories."""
from contextlib import contextmanager
import ctypes
from ctypes import wintypes
import json
import os
from pathlib import Path
import re
import tempfile
import time
import uuid

from downloads import directory
from releases import require

READ = frozenset(("list", "verify", "cache", "snapshot-check", "resources"))
PREVIEW = frozenset(("search", "releases", "review", "batch-review", "package-review", "core-list", "removal-review"))
MAINTENANCE = frozenset(("clear-cache", "recover", "prune"))
NEW = frozenset(("install", "create", "core-add", "plugin-add", "plugin-import", "package-add"))
WORKSPACE = frozenset(("clone", "slim", "plugins", "upgrade", "switch", "rollback", "trial", "snapshot",
                       "flow-copy", "flow-apply", "removal-apply",
                       "restore", "snapshot-copy", "bind", "lock", "protect", "change", "package-apply"))
ALL = READ | PREVIEW | MAINTENANCE | NEW | WORKSPACE
ID = re.compile(r"[0-9a-f]{32}")
LAYER = re.compile(r"[0-9a-f]{64}")
LAYERS = ("python", "torch", "common", "addons")

_kernel = ctypes.WinDLL("kernel32", use_last_error=True)
_open = _kernel.CreateFileW
_open.restype = wintypes.HANDLE
_open.argtypes = (wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD, wintypes.LPVOID, wintypes.DWORD,
                  wintypes.DWORD, wintypes.HANDLE)
_close = _kernel.CloseHandle
_close.argtypes = (wintypes.HANDLE,)


@contextmanager
def lease(path, message, *, shared=False, transient=False, checkpoint=None):
    """OPEN_ALWAYS takes over a stale lease; no existence-test/delete race on Windows."""
    deadline = time.monotonic() + 120
    while True:
        try:
            require(path.resolve() == path and not path.is_symlink() and
                    (not path.exists() or (path.is_file() and path.stat().st_nlink == 1)), "锁文件路径异常")
            # Open reparse points themselves. Session leases disappear with the owning process.
            access = 0x80000000 | (0x10000 if transient else 0)
            flags = 0x00200000 | (0x04000000 if transient else 0)
            handle = _open(str(path), access, 1 if shared else 0, None, 4, flags, None)
            if handle != wintypes.HANDLE(-1).value:
                break
            code = ctypes.get_last_error()
        except FileNotFoundError:
            continue
        except PermissionError:
            code = 5
        if code not in (5, 32, 33):
            raise ctypes.WinError(code)
        if checkpoint is None or time.monotonic() >= deadline:
            raise ValueError(message)
        checkpoint()
        time.sleep(.15)
    try:
        yield
    finally:
        _close(handle)


def active(store, identity):
    require(isinstance(identity, str) and ID.fullmatch(identity), "缺少有效的记录编号")
    return lease(store / ("active-" + identity + ".lock"), "工作区正在运行或正在修改，请先停止服务或等待任务结束。",
                 transient=True)


def source_lock(store, key, checkpoint):
    require(LAYER.fullmatch(key), "下载标识无效")
    return lease(directory(store / "locks") / (key + ".lock"), "同一资源仍在下载，请稍后再试。",
                 transient=True, checkpoint=checkpoint)


@contextmanager
def stage(store):
    """A large build tree is disposable even if the manager dies before its finally block."""
    import bootstrap
    import workspace as ws
    pending = getattr(getattr(bootstrap, "session", None), "pending", None)
    if not pending or pending.store != store or pending.finished:
        with tempfile.TemporaryDirectory(dir=store) as path:
            yield Path(path)
        return
    directory(store / "staging")
    temp = pending.allocate("staging")
    try:
        yield temp
    finally:
        if temp.exists():
            ws.discard(temp)


class Pending:
    """Track only paths reserved for this operation, never infer orphans from directory names alone."""
    def __init__(self, store):
        self.store = store
        self.record = directory(store / "pending") / (uuid.uuid4().hex + ".json")
        self.paths = []
        self.finished = False

    def track(self, target):
        self.paths.append(target.relative_to(self.store).as_posix())
        with tempfile.NamedTemporaryFile(dir=self.record.parent, delete=False) as out:
            out.write(json.dumps(self.paths).encode())
            out.flush()
            os.fsync(out.fileno())
        Path(out.name).replace(self.record)

    def allocate(self, kind):
        target = self.store / kind / uuid.uuid4().hex
        require(not target.exists(), "候选目录已被占用")
        self.track(target)
        target.mkdir()
        return target

    def done(self):
        self.finished = True
        self.record.unlink(missing_ok=True)


def remnants(store, data, remove=False):
    """Only under exclusive maintenance. Re-check references even after a successful commit/crash."""
    import workspace as ws
    root = store / "pending"
    if not root.exists():
        return 0
    used = {"groups/" + g["id"] for g in data["groups"]}
    used.update("versions/" + v["id"] for w in data["workspaces"] for v in w["versions"])
    used.update(k + "/" + g[k + "Id"] for g in data["groups"] for k in LAYERS if g.get(k + "Id"))
    targets, records = set(), []
    for record in ws.checked(root).glob("*.json"):
        if not ID.fullmatch(record.stem):
            continue
        require(record.resolve() == record and record.stat().st_size <= 16384 and record.stat().st_nlink == 1,
                "未完成任务记录异常")
        records.append(record)
        for name in json.loads(record.read_text(encoding="utf8")):
            pieces = name.split("/")
            require(len(pieces) == 2 and ((pieces[0] in ("versions", "groups", "staging") and ID.fullmatch(pieces[1])) or
                     (pieces[0] in LAYERS and (ID.fullmatch(pieces[1]) or LAYER.fullmatch(pieces[1])))),
                    "未完成任务的目录标识不正确")
            target = store / name
            if name not in used and target.exists():
                targets.add(ws.checked(target))
    if remove:
        for target in targets:
            ws.discard(target)
        for record in records:
            record.unlink()
    return len(targets)
