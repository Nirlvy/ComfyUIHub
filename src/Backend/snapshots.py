"""Keep an immutable copy of a workspace revision without duplicating model or runtime layers."""
from pathlib import Path
import hashlib
import json
import shutil
import transactions
import time
import zipfile
from archive_io import Budget

from downloads import directory, matches
from inventory import local
import bootstrap
import releases
import sources
import workspace as ws


def now():
    return time.strftime("%Y-%m-%d %H:%M:%S")


def preferences(folder):
    result = {}
    user = folder / "ComfyUI/user"
    default = user / "default"
    if not user.exists():
        return result
    ws.require(local(user) and local(default), "用户目录包含链接")
    if not default.is_dir():
        return result
    settings = default / "comfy.settings.json"
    ws.require(local(settings), "设置文件包含链接")
    if settings.is_file():
        result["ComfyUI/user/default/comfy.settings.json"] = settings
    workflows = default / "workflows"
    if workflows.is_dir():
        for file in ws.entries(workflows):
            if file.suffix.lower() == ".json":
                result[file.relative_to(folder).as_posix()] = file
    return result


def files_for(folder, skip=None):
    files = {"venv/" + k: v for k, v in ws.tree(folder / "venv").items()}
    for name, path in ws.tree(folder / "ComfyUI", ws.CORE_SKIP - {"custom_nodes"}).items():
        if skip and (name == f"custom_nodes/{skip}" or name.startswith(f"custom_nodes/{skip}/")):
            continue
        files["ComfyUI/" + name] = path
    files.update(preferences(folder))
    return files


def save(store, item, revision, title, manual=False, skip=None, recovery=False, note=""):
    folder = store / "versions" / revision["id"]
    if recovery and not folder.is_dir():
        return None
    ws.checked(folder)
    bootstrap.session.status("保存快照", title)
    try:
        before = {}
        unchanged = ws.matches_revision(folder, revision, skip, cache=before)
    except (ValueError, OSError):
        if recovery:
            return None
        raise
    if not unchanged:
        if recovery:
            # Restoring a known-good copy must remain possible after external edits.
            return None
        raise ValueError("当前工作区有未记录的文件变化，已保留原文件并停止操作。请检查插件，或从快照恢复。")
    files = files_for(folder, skip)
    signature, size = ws.fingerprint(files, before)
    ws.require(size <= 8 * 1024**3 and len(files) <= 180000, "快照超过本地归档上限，请先检查插件目录中的模型和缓存")
    root = directory(store / "snapshots")
    output = root / (signature + ".zip")
    # Identical workspaces can race to commit or abandon the same file.
    if hasattr(bootstrap.session, "locks"):
        bootstrap.session.locks.enter_context(transactions.source_lock(store, signature, bootstrap.session.checkpoint))
    records = item.setdefault("snapshots", [])
    previous = next((s for s in records if s["content"] == signature), None)
    if previous and matches(output, previous["digest"]):
        digest = previous["digest"]
    else:
        with transactions.stage(store) as tmp:
            archive = Path(tmp) / "snapshot.zip"
            with zipfile.ZipFile(archive, "w", zipfile.ZIP_DEFLATED, compresslevel=3, strict_timestamps=False) as z:
                for i, (name, path) in enumerate(sorted(files.items())):
                    if i % 100 == 0:
                        bootstrap.session.checkpoint()
                    info = zipfile.ZipInfo(name)
                    info.compress_type = zipfile.ZIP_DEFLATED
                    expected, info.file_size = before[path]
                    written = 0
                    digesting = hashlib.sha256()
                    with z.open(info, "w") as out, path.open("rb") as source:
                        while chunk := source.read(1024**2):
                            written += len(chunk)
                            ws.require(written <= info.file_size, "保存期间文件大小发生变化，请重新保存。")
                            digesting.update(chunk)
                            out.write(chunk)
                            if written > 1024**2:
                                bootstrap.session.checkpoint()
                    ws.require(digesting.digest() == expected, "保存期间工作区发生变化，请重新保存。")
            after = {}
            ws.require(ws.fingerprint(files_for(folder, skip), after)[0] == signature
                       and ws.matches_revision(folder, revision, skip, cache=after),
                       "保存期间工作区发生变化，请在任务结束后重试")
            digest = sources.file_digest(archive)
            if not previous and output.exists():
                # Other workspaces can retain a reference to exactly the same archive.
                ws.require(matches(output, digest), "同内容快照校验失败，请检查快照存储")
            else:
                created = not previous and not output.exists()
                archive.replace(output)
                if created:
                    bootstrap.session.created_snapshots.append(output)
    record = dict(id=ws.uid(), title=title, created=now(), revision=revision["id"], manual=manual,
                  content=signature, digest=digest, size=output.stat().st_size, files=len(files),
                  note=note, protected=list(item.get("protected", [])),
                  bindings=item.get("bindings", {}).copy(), locked=list(item.get("locked", [])))
    records.insert(0, record)
    return record


def _indicators(state, rev):
    result = {f"仓库 · {k}": v for k, v in state.get("bindings", {}).items()}
    result.update({f"手动要求 · {k}": v for k, v in rev.get("requested", {}).items()})
    result.update({f"锁定 · {k}": "已锁定" for k in state.get("locked", [])})
    result.update({f"保护{'插件' if k.startswith('plugin:') else '包'} · {k.split(':', 1)[-1]}": "已保护"
                   for k in state.get("protected", ws.protected_defaults(rev))})
    return result


def _row(label, before, after, unit="", *, unavailable=False):
    changes = []
    if not unavailable:
        for name in sorted(before.keys() | after.keys(), key=str.casefold):
            if name not in before:
                changes.append(f"添加　{name}  {after[name]}")
            elif name not in after:
                changes.append(f"移出　{name}  {before[name]}")
            elif before[name] != after[name]:
                changes.append(f"变更　{name}    {before[name]} → {after[name]}")

    def display(values):
        return f"{len(values)} {unit}" if unit else " / ".join(values.values())

    return dict(label=label, before=display(before), after="无法核对" if unavailable else display(after),
                changes=changes[:300], count=len(changes))


def _pin(pin):
    return pin["label"] + (" · " + pin["digest"][:10] if pin.get("digest") else "")


def _plugins(rev):
    return {n: _pin(p) for n, p in rev["sources"].items() if n != releases.CORE}


def _runtime(group):
    return {"Python": group["python"], "PyTorch": group["torch"]}


def preference_state(root):
    try:
        ws.checked(root)
        return {key: sources.file_digest(file) for key, file in preferences(root).items()}
    except (OSError, ValueError):
        return None


def state_id(store, prefs):
    # The UUID of the new directory does not exist at preview time. Bind its local parent and volume.
    target = store / "versions"
    if target.exists() or not local(target):
        ws.checked(target)
        ws.require(target.stat().st_dev == store.stat().st_dev, "版本目录与管理库不在同一卷。")
    return hashlib.sha256(json.dumps([str(target), store.stat().st_dev, prefs], sort_keys=True).encode()).hexdigest()


def check(store, data, item, current, identity):
    """Read-only preflight. Match the archive and the target runtime independently of the live revision."""
    snap = ws.find(item.get("snapshots", []), identity)
    target = ws.find(item["versions"], snap["revision"])
    before = ws.find(data["groups"], current["group"])
    after = ws.find(data["groups"], target["group"])
    issues, warnings = [], []
    root = store / "versions" / current["id"]
    prefs = preference_state(root)
    state = state_id(store, prefs)
    settings = {}
    saved_settings = {}
    config = "ComfyUI/user/default/comfy.settings.json"
    backup = 0
    prefix = "ComfyUI/user/default/workflows/"
    live = {k[len(prefix):]: v for k, v in (prefs or {}).items() if k.startswith(prefix)}
    if prefs and config in prefs:
        settings["界面设置"] = prefs[config]
    try:
        ws.require(prefs is not None, "无法核对当前偏好")
        if ws.matches_revision(root, current):
            backup = sum(p.stat().st_size for p in files_for(root).values())
        else:
            warnings.append("当前版本含外部修改，无法自动备份。将保留原目录。")
    except (OSError, ValueError):
        warnings.append("当前版本文件不完整，无法自动备份。将保留原目录。")
    expanded, archived, archive_ok, shared_ok = 0, {}, False, False
    try:
        ws.require(releases.DIGEST.fullmatch(snap["content"]), "快照标识损坏")
        archive = store / "snapshots" / (snap["content"] + ".zip")
        ws.require(archive.is_file(), "未找到本机快照归档，请找回原文件或切换历史版本。")
        ws.checked(archive.parent)
        ws.require(matches(archive, snap["digest"]), "快照归档校验失败，请找回完整归档。")
        with zipfile.ZipFile(archive) as z:
            for member, parts in sources.members(z, 8 * 1024**3, 180000):
                ws.require(parts[0] in ("venv", "ComfyUI"), "快照包含异常路径")
                expanded += member.file_size
                if member.filename.startswith(prefix) and member.filename.lower().endswith(".json"):
                    with z.open(member) as f:
                        archived[member.filename[len(prefix):]] = hashlib.file_digest(f, "sha256").hexdigest()
                elif member.filename == config:
                    with z.open(member) as f:
                        saved_settings["界面设置"] = hashlib.file_digest(f, "sha256").hexdigest()
        archive_ok = True
    except (OSError, ValueError, zipfile.BadZipFile) as exc:
        issues.append("归档 · " + str(exc))
    try:
        if archive_ok:
            ws.paths(store, after)
            shared_ok = True
    except (OSError, ValueError) as exc:
        issues.append("共享运行环境不可用 · " + str(exc))
    available = shutil.disk_usage(store).free
    # Include space for a possible automatic backup and extraction overhead.
    copy_required = expanded + 64 * 1024**2
    required = copy_required + backup
    copy_issues = list(issues)
    if archive_ok and available < copy_required:
        copy_issues.append("空间不足，无法解压到新工作区。")
    if archive_ok and available < required:
        issues.append("空间不足，请预留新版本和恢复前备份所需的空间。")
    core = releases.CORE
    rows = [_row("ComfyUI 本体", {core: _pin(current["sources"][core])}, {core: _pin(target["sources"][core])}),
            _row("Python / PyTorch", _runtime(before), _runtime(after)),
            _row("插件", _plugins(current), _plugins(target), "个"),
            _row("Python 包", {**before["packages"], **current["packages"]},
                 {**after["packages"], **target["packages"]}, "个"),
            _row("工作流", {k: v[:12] for k, v in live.items()}, {k: v[:12] for k, v in archived.items()},
                 "份", unavailable=not archive_ok)]
    if settings or saved_settings:
        rows.append(_row("界面设置", {k: v[:12] for k, v in settings.items()},
                         {k: v[:12] for k, v in saved_settings.items()}, "份", unavailable=not archive_ok))
    markings = _indicators(item, current), _indicators(snap, target)
    if markings[0] != markings[1]:
        rows.append(_row("仓库与标记", *markings, "项"))
    signature = json.dumps([item["id"], current["id"], snap, target, after, state, markings, warnings],
                           sort_keys=True).encode()
    return dict(id=hashlib.sha256(signature).hexdigest(), archiveOk=archive_ok, sharedOk=shared_ok,
                copyRequired=copy_required, copyIssues=copy_issues, stateId=state,
                issues=issues, warnings=warnings, required=required, available=available, rows=rows)


def restore(store, folder, item, data, identity, origin=None):
    origin = item if origin is None else origin
    snapshot = ws.find(origin.get("snapshots", []), identity)
    original = ws.find(origin["versions"], snapshot["revision"])
    group = ws.find(data["groups"], original["group"])
    key = snapshot["content"]
    ws.require(releases.DIGEST.fullmatch(key), "快照标识损坏")
    archive = directory(store / "snapshots") / (key + ".zip")
    bootstrap.session.status("核对快照", snapshot["title"])
    ws.require(matches(archive, snapshot["digest"]), "快照归档已缺失或校验失败，已保留当前版本。")
    shared = ws.paths(store, group)
    budget = Budget(8 * 1024**3)
    with zipfile.ZipFile(archive) as z:
        for i, (member, parts) in enumerate(sources.members(z, 8 * 1024**3, 180000)):
            if i % 100 == 0:
                bootstrap.session.checkpoint()
            ws.require(parts[0] in ("venv", "ComfyUI"), "快照包含异常路径")
            path = folder.joinpath(*parts)
            path.parent.mkdir(parents=True, exist_ok=True)
            with path.open("xb") as out, z.open(member) as src:
                budget.copy(src, out, member.file_size, bootstrap.session.checkpoint)
    (folder / "ComfyUI/custom_nodes").mkdir(exist_ok=True)
    verified = {}
    ws.require(ws.fingerprint(files_for(folder), verified)[0] == key and ws.matches_revision(folder, original, cache=verified),
               "快照解压内容未通过校验，已保留当前版本。")
    ws.probe(folder, group, shared, original["packages"])
    ws.require(ws.fingerprint(files_for(folder))[0] == key, "运行验证期间文件已变化，请重新核对快照。")
    item["bindings"] = snapshot.get("bindings", {}).copy()
    item["locked"] = list(snapshot.get("locked", []))
    item["protected"] = list(snapshot.get("protected", ws.protected_defaults(original)))
    reason = "恢复 " if origin is item else "快照副本 · "
    result = dict(original, id=folder.name, path=str(folder), created=now(), reason=reason + snapshot["title"],
                  restoredFrom=dict(workspace=origin["id"], snapshot=identity, revision=original["id"], content=key))
    result.pop("trial", None)
    return result
