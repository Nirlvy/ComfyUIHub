"""Per-library, content-addressed plugin archives and wheels, with exact reference tracing."""
from contextlib import contextmanager
import hashlib
from pathlib import Path
import re
import tempfile

import bootstrap
import catalog
from downloads import matches
import releases
from releases import CORE, require
import sources
import transactions


def plugin_key(name, pin):
    return hashlib.sha256((name + "\0" + pin["digest"]).encode()).hexdigest()


def plugin_source(data, key, name):
    if name in bootstrap.PLUGINS and key == plugin_key(name, releases.pin(name)):
        return releases.pin(name)
    entry = data.get("pluginArchives", {}).get(key)
    require(entry and entry["name"] == name and plugin_key(name, entry["pin"]) == key,
            "仓库中找不到这个插件版本，请刷新。")
    return entry["pin"]


def core_source(data, label):
    return next((p for p in data.get("cores", {}).values() if p["label"] == label), None)


def acquire(store, data, request):
    import updates
    if request["action"] == "package-add":
        import packages
        item, prev, group, _ = updates.current(store, data, request)
        plan = packages.approved(store, item, prev, request)
        require(not plan["remove"] and plan["wheels"], "此次预览没有可下载的包。")
        bootstrap.session.packages(plan["wheels"], retain=True)
        # A download-only plan is a reusable dependency graph, not a workspace revision.
        keys = {k: p["sha256"] for k, p in plan["wheels"].items()}
        data.setdefault("wheelGraphs", {})[request["review"]] = dict(
            python=group["python"], torch=group["torch"], wheelIds=keys)
        return
    if request["action"] == "core-add":
        label = (request.get("ref") or "").strip()
        require(releases.TAG.fullmatch(label), "请选择官方正式版本，例如 v0.41.0")
        label = "v" + label.removeprefix("v")
        name = CORE
        repo = releases.pin(CORE)["repo"]
        pin = core_source(data, label)
        if pin:
            archive = releases.saved_archive(store, name, pin)
        else:
            pin, archive = releases.github_source(store, name, repo, label)
    else:
        name = releases.component(request.get("component"))
        suggestion = ""
        if request.get("local"):
            pin, archive, suggestion = sources.from_local(store, request["local"], name)
        else:
            repo = releases.repository(request.get("repo"))
            ref = (request.get("ref") or "").strip()
            if not ref:
                commits = releases.get_json(f"https://api.github.com/repos/{repo}/commits?per_page=1")
                require(isinstance(commits, list) and commits, "仓库没有可用的提交")
                ref = commits[0].get("sha", "")
            pin, archive = releases.github_source(store, name, repo, ref)
    with transactions.stage(store) as tmp:
        path = Path(tmp) / name
        sources.extract(archive, path, name.lower().endswith(".py"))
        if name == CORE:
            updates.verified_core(path, label)
            catalog.register(data, pin)
        else:
            data.setdefault("pluginArchives", {})[plugin_key(name, pin)] = dict(
                name=name, pin=pin, suggestion=suggestion)


def collect(store, data, previous_groups=()):
    """Index immutable files, never an editable custom_nodes tree or a mutable site-packages."""
    # Only tag groups created by this transaction. A package with the same name and
    # version may have distinct wheels for different Python ABIs.
    existing = {g["id"] for g in previous_groups}
    for group in data["groups"]:
        if group["id"] not in existing:
            ids = {k: key for k, key in group.get("wheelIds", {}).items()
                   if k in group["packages"] and data.get("wheels", {}).get(key, {}).get("version") == group["packages"][k]}
            ids.update({m["name"]: key for key, m in bootstrap.session.saved_wheels.items()
                        if group["packages"].get(m["name"]) == m["version"]})
            if ids:
                group["wheelIds"] = ids
            else:
                group.pop("wheelIds", None)
    for work in data["workspaces"]:
        for v in work["versions"]:
            for name, pin in v["sources"].items():
                if name != CORE and pin.get("digest"):
                    data.setdefault("pluginArchives", {}).setdefault(plugin_key(name, pin), dict(name=name, pin=pin))
    if bootstrap.session.saved_wheels:
        data.setdefault("wheels", {}).update(bootstrap.session.saved_wheels)


def wheel_path(store, item):
    require(releases.DIGEST.fullmatch(item["sha256"]) and
            re.fullmatch(r"[A-Za-z0-9_+.-]+\.whl", item["filename"]), "wheel 仓库标识异常")
    path = store / "wheels" / item["sha256"] / item["filename"]
    require(path.resolve() == path, "wheel 路径指向仓库之外")
    return path


def archive_path(store, name, pin):
    if name in bootstrap.ARCHIVES and pin == releases.pin(name):
        return bootstrap.TOOLS / {CORE: "core.zip", "ComfyUI-GGUF": "gguf.zip",
                                  "ComfyUI-Custom-Scripts": "scripts.zip"}[name]
    if releases.DIGEST.fullmatch(pin.get("digest", "")):
        return store / "sources" / (pin["digest"] + ".zip")


def _recorded_bytes(entries):
    """Count each catalog identity once. Missing or contradictory measurements aren't zero."""
    sizes = {}
    for key, size in entries:
        if not key or type(size) is not int or size < 0 or sizes.setdefault(key, size) != size:
            return -1
    return sum(sizes.values())


def _shared_bytes(groups):
    # Only the combined base size is recorded. Two different triples sharing just
    # Python (or Torch/common) cannot be added without counting that layer twice.
    base, addons, seen = {}, {}, set()
    for group in groups:
        triple = tuple(group.get(kind + "Id") for kind in ("python", "torch", "common"))
        extra = group.get("addonsId")
        size = group.get("sharedBytes")
        addon = group.get("addonsBytes", None if extra else 0)
        if (not all(triple) or type(size) is not int or type(addon) is not int or
                not 0 <= addon <= size or (not extra and addon)):
            return -1
        if triple not in base:
            layers = set(enumerate(triple))
            if seen & layers:
                return -1
            seen.update(layers)
        if base.setdefault(triple, size - addon) != size - addon:
            return -1
        if extra and addons.setdefault(extra, addon) != addon:
            return -1
    return sum(base.values()) + sum(addons.values())


def _space(data, archives):
    works = data["workspaces"]
    selected = {work["current"] for work in works}
    versions = [v for work in works for v in work["versions"]]
    return dict(
        current=_recorded_bytes((v["id"], v.get("privateBytes")) for v in versions if v["id"] in selected),
        history=_recorded_bytes((v["id"], v.get("privateBytes")) for v in versions if v["id"] not in selected),
        shared=_shared_bytes(data["groups"]),
        snapshots=_recorded_bytes((s.get("content"), s.get("size")) for work in works for s in work.get("snapshots", [])),
        archives=sum(size for size, _ in archives.values()),
        reclaimable=sum(size for size, unused in archives.values() if unused))


def inventory(store, data):
    rows = {}
    aliases = {}
    paths = {}
    groups = catalog.index(data["groups"], "运行环境")
    wheels = data.get("wheels", {})

    def add(kind, name, version, key="", path=None, origin=""):
        identity = (kind, name, version, key)
        if identity not in rows:
            size = 0
            if path and path.is_file() and path.resolve() == path and not path.is_symlink():
                info = path.stat()
                size = info.st_size
                if path.is_relative_to(store):
                    paths[identity] = path, info.st_nlink
            rows[identity] = dict(kind=kind, key=key, name=name, version=version, origin=origin, size=size,
                                  current=set(), history=set(), snapshots=set(), protected=set(), bundled=False)
        return identity

    def source(name, pin):
        key = pin["digest"] if name == CORE else plugin_key(name, pin)
        if name != CORE and pin["kind"] != "随附版本" and pin["digest"]:
            aliases.setdefault(pin["digest"], set()).add(key)
        item = add("core" if name == CORE else "plugin", name, pin["label"], key,
                   archive_path(store, name, pin), pin.get("repo") or pin["kind"])
        rows[item]["bundled"] = pin["kind"] == "随附版本"
        return item

    for name in bootstrap.ARCHIVES:
        source(name, releases.pin(name))
    for pin in data.get("cores", {}).values():
        source(CORE, pin)
    for entry in data.get("pluginArchives", {}).values():
        source(entry["name"], entry["pin"])
    for key, pkg in wheels.items():
        require(key == pkg["sha256"], "仓库记录与文件摘要不同")
        add("package", pkg["name"], pkg["version"], key, wheel_path(store, pkg), pkg["filename"])

    def package(name, ver, record, locked):
        digest = record.get("wheelIds", {}).get(name) or locked.get(name, {}).get("sha256")
        identity = ("package", name, ver, digest)
        if digest and identity in rows:
            return identity
        # A legacy installation with no known digest is not evidence that it
        # used a subsequently downloaded archive, even for the same release.
        return add("package", name, ver, origin="已安装")

    runtime = {}
    for group in groups.values():
        refs = [add("runtime", "Python", group["python"]), add("runtime", "PyTorch", group["torch"])]
        locked = bootstrap.LOCK.get(group["python"], {})
        base = locked.get("base", {})
        plugins = locked.get("plugins", {})
        refs.extend(package(n, v, group, base) for n, v in group["packages"].items())
        runtime[group["id"]] = refs, plugins
    for work in data["workspaces"]:
        title = work["name"]
        snaps = {}
        for snap in work.get("snapshots", []):
            snaps.setdefault(snap["revision"], set()).add(title + " · " + snap["title"] + " · " + snap["id"][:8])
        for v in work["versions"]:
            shared, bundled = runtime[v["group"]]
            refs = shared + [source(n, pin) for n, pin in v["sources"].items()]
            refs.extend(package(n, ver, v, bundled) for n, ver in v["packages"].items())
            current = v["id"] == work["current"]
            for item in refs:
                row = rows[item]
                row["current" if current else "history"].add(title)
                row["snapshots"].update(snaps.get(v["id"], ()))
                if current and row["kind"] + ":" + row["name"] in work.get("protected", []):
                    row["protected"].add(title)
    result = []
    shared_archives = {key for names in aliases.values() if len(names) > 1 for key in names}
    archives = {}
    for identity, row in rows.items():
        if row["kind"] in ("package", "plugin") and row["key"] and not row["size"] and not (
                row["bundled"] or row["current"] or row["history"] or row["snapshots"]):
            continue
        for key in ("current", "history", "snapshots", "protected"):
            row[key] = sorted(row[key])
        row["removable"] = bool(row["size"] and not row["bundled"] and row["kind"] in ("package", "plugin")
                                and not any(row[k] for k in ("current", "history", "snapshots", "protected")))
        row["sharedArchive"] = row["key"] in shared_archives
        if identity in paths:
            # Different plugin names or a core and a plugin can name the same zip.
            # Reclaimable only after removing every alias, and never for hard links.
            path, links = paths[identity]
            core_pin = row["kind"] == "plugin" and path.stem in data.get("cores", {})
            unused = links == 1 and row["removable"] and not core_pin and archives.get(path, (0, True))[1]
            archives[path] = row["size"], unused
        result.append(row)
    pending = 0
    if (store / "pending").is_dir() and (store / "maintenance.lock").is_file():
        try:
            with transactions.lease(store / "maintenance.lock", "busy"):
                pending = transactions.remnants(store, data)
        except ValueError as exc:
            if str(exc) != "busy":
                raise
    return dict(items=sorted(result, key=lambda r: (r["kind"], r["name"].casefold(), r["version"], r["key"])),
                pending=pending, space=_space(data, archives))


@contextmanager
def prune(store, data, request):
    """Re-read all references under the exclusive maintenance lease. Never touch installed trees."""
    key = request.get("ref")
    row = next((r for r in inventory(store, data)["items"] if r["key"] == key and r["removable"]), None)
    require(row, "该文件仍被引用、受保护或已移出仓库，请刷新。")
    if row["kind"] == "plugin":
        pin = plugin_source(data, key, row["name"])
        digest = pin["digest"]
        path = archive_path(store, row["name"], pin)
        del data["pluginArchives"][key]
        if row["sharedArchive"] or digest in data.get("cores", {}):
            yield
            return
    else:
        path, digest = wheel_path(store, data["wheels"][key]), key
        del data["wheels"][key]
        graphs = data.get("wheelGraphs", {})
        for plan, graph in list(graphs.items()):
            ids = graph["wheelIds"]
            if ids.get(row["name"]) == key:
                del ids[row["name"]]
                if not ids:
                    del graphs[plan]
    require(path and path.resolve() == path and path.stat().st_nlink == 1 and matches(path, digest),
            "资源文件发生变化，已停止移除")
    # Under the exclusive lease, put the file back if the catalog commit fails.
    with tempfile.TemporaryDirectory(dir=store) as tmp:
        staged = Path(tmp) / path.name
        path.rename(staged)
        try:
            yield
        except BaseException:
            staged.rename(path)
            raise
