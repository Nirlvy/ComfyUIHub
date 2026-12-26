"""Resolve one user-declared distribution into an immutable, workspace-scoped change."""
from email.parser import BytesParser
from pathlib import Path
import re
import shutil
import transactions
import zipfile

from packaging.requirements import Requirement, InvalidRequirement
from packaging.specifiers import SpecifierSet
from packaging.utils import canonicalize_name
from packaging.version import Version

import bootstrap
from downloads import matches
from inventory import Inventory
from releases import CORE, require
import resources
import snapshots
import sources
import updates
import workspace as ws


def requirement(value):
    text = (value or "").strip()
    require(len(text) <= 180 and re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9_.+!<>=~,* -]*", text),
            "输入一个 PyPI 包名和可选版本条件，例如 gguf==0.17.1。不能输入命令、网址或路径。")
    try:
        req = Requirement(text)
    except InvalidRequirement as exc:
        raise ValueError("包名或版本条件无效，例如 gguf>=0.17,<0.20。") from exc
    name = canonicalize_name(req.name, validate=True)
    require(not req.url and not req.marker and not req.extras and "===" not in text
            and not req.specifier.is_unsatisfiable(), "请使用有效的包名和可同时满足的版本条件。")
    require(name not in sources.TORCH, "torch、torchvision 和 torchaudio 需要匹配运行环境，不能单独从 PyPI 安装。")
    require(name not in {"pip", "comfyui-frontend-package", "comfyui-embedded-docs"}
            and not name.startswith("comfyui-workflow-templates"), "此包由本体或解释器管理，请切换对应版本。")
    return name, req


def annotate(rev, previous, group):
    """Carry forward only matching artifact identities, never a reference to a mutable directory."""
    previous = previous or {}
    # A changed or manually reinstalled source must not inherit removal permission.
    origins = rev.get("workflowOrigins", previous.get("workflowOrigins", {}))
    if origins:
        rev["workflowOrigins"] = {k: v for k, v in origins.items()
                                  if k in rev["plan"]["plugins"] and rev["sources"][k].get("digest") == v["source"]}
    installed = {**group["packages"], **rev["packages"]}
    ids = {k: v for k, v in previous.get("wheelIds", {}).items()
           if k in rev["packages"] and previous["packages"].get(k) == rev["packages"][k]}
    ids.update(group.get("wheelIds", {}))
    ids.update(rev.get("wheelIds", {}))
    ids.update({p["name"]: key for key, p in bootstrap.session.saved_wheels.items()
                if installed.get(p["name"]) == p["version"]})
    if ids:
        rev["wheelIds"] = {k: v for k, v in ids.items() if k in installed}
    manual = rev.get("requested", previous.get("requested", {}))
    if manual:
        for name, line in manual.items():
            require(name in installed and Requirement(line).specifier.contains(installed[name], prereleases=True),
                    f"{name} 不满足手动要求 {line}，请先调整该包。")
        rev["requested"] = dict(manual)


def cached_set(store, data, group, name, req, installed, key):
    """Use the exact verified wheel graph from one compatible installation, never mix ABIs."""
    candidates = []
    for graph in data.get("wheelGraphs", {}).values():
        digest = graph["wheelIds"].get(name)
        old = data.get("wheels", {}).get(digest)
        if old and (not key or key == digest) and req.specifier.contains(old["version"], prereleases=True) and \
                (graph["python"], graph["torch"]) == (group["python"], group["torch"]):
            candidates.append((Version(old["version"]), graph))
    for item in data["workspaces"]:
        for ver in item["versions"]:
            digest = ver.get("wheelIds", {}).get(name)
            if not digest or key and digest != key:
                continue
            base = ws.find(data["groups"], ver["group"])
            old = data.get("wheels", {}).get(digest)
            if old and req.specifier.contains(old["version"], prereleases=True) and \
                    (base["python"], base["torch"]) == (group["python"], group["torch"]):
                candidates.append((Version(old["version"]), ver))
    for _, rev in sorted(candidates, key=lambda row: row[0], reverse=True):
        pending, result, inspected = [req], {}, set()
        inv = Inventory(store, group["python"])
        while pending:
            dep = pending.pop()
            k = canonicalize_name(dep.name)
            if k != name and k in installed and dep.specifier.contains(installed[k], prereleases=True) and not dep.extras:
                continue
            meta = data.get("wheels", {}).get(rev.get("wheelIds", {}).get(k))
            if (not meta or meta["name"] != k or (k != name and k in installed)
                    or not dep.specifier.contains(meta["version"], prereleases=True)):
                break
            pair = k, tuple(sorted(dep.extras))
            if pair in inspected:
                continue
            inspected.add(pair)
            file = resources.wheel_path(store, meta)
            if not matches(file, meta["sha256"]):
                break
            with zipfile.ZipFile(file) as bundle:
                info, = [i for i in bundle.infolist() if i.filename.endswith(".dist-info/METADATA")]
                require(info.file_size <= 8_000_000, "仓库内的包声明过大")
                msg = BytesParser().parsebytes(bundle.read(info), headersonly=True)
            for raw in msg.get_all("Requires-Dist", []):
                child = inv.requirement(raw, k)
                if child and inv.active(child, dep.extras, k):
                    pending.append(child)
            if inv.notes:
                break
            result[k] = meta
        else:
            if name in result:
                return result
    require(not key, "该安装包与当前 Python、PyTorch 或依赖不匹配，或文件已缺失。请按包名重新解析。")
    return None


def reusable_dependencies(store, data, group, requirements, installed):
    """Prefer a complete local solution for plugins. Never silently replace an installed dependency."""
    result, available = {}, dict(installed)
    for req in requirements:
        name = canonicalize_name(req.name)
        if name in available:
            if req.extras or not req.specifier.contains(available[name], prereleases=True):
                return None
            continue
        if name in sources.TORCH or req.url:
            return None
        graph = cached_set(store, data, group, name, req, available, None)
        if not graph or sources.TORCH.intersection(graph):
            return None
        result.update(graph)
        available.update({n: w["version"] for n, w in graph.items()})
    return result


def indirect_candidates(inv, private, name):
    """Upper bound for removals before a new wheel's metadata is available."""
    previous = inv.metadata.pop(name, None)
    try:
        owners, _, _ = inv.graph()
        return sorted(private.keys() - owners.keys() - {name})
    finally:
        if previous is not None:
            inv.metadata[name] = previous


def review(store, data, request):
    item, prev, group, folder = updates.current(store, data, request)
    name, req = requirement(request.get("name"))
    text = name + str(req.specifier)
    remove = request.get("component") == "remove"
    require(ws.matches_revision(folder, prev), "工作区有外部改动，请先核对。")
    installed = {**group["packages"], **prev["packages"]}
    old = installed.get(name)
    shared = name in group["packages"]
    inv = ws.managed_inventory(folder)
    original = inv.analyze(ws.merge_plan(group["plan"], prev["plan"]))
    owners = next((p for p in original["packages"] if p["name"] == name), {})
    users = [x for x in owners.get("owners", []) if x != "额外保留"]
    manual = set(prev["plan"]["extra"])
    target = old or ""
    wheels, removed = {}, []
    if remove:
        require(name in manual, "仅支持移出当前工作区中手动添加的包。")
        require("package:" + name not in item.get("protected", []), "请先取消该包的保留标记。")
        manual.remove(name)
        remaining = ws.merge_plan(group["plan"], dict(prev["plan"], extra=sorted(manual)))
        wanted = ws.selected_packages(ws.managed_inventory(folder), remaining)
        removed = sorted(prev["packages"].keys() - wanted.keys())
        require(not any("package:" + k in item.get("protected", []) for k in removed),
                "此操作会移出其他受保护包，请先核对依赖。")
        target = old if name in wanted else ""
    else:
        require(name not in manual or not old or not req.specifier.contains(old, prereleases=True)
                or prev.get("requested", {}).get(name) != text, "此包已按该条件手动安装。")
        manual.add(name)
        constraint = owners.get("constraint") or ""
        if constraint and (SpecifierSet(constraint) & req.specifier).is_unsatisfiable():
            raise ValueError(f"{text} 与 {'、'.join(users)} 要求的 {constraint} 冲突。")
        key = request.get("ref")
        if key or not old or not req.specifier.contains(old, prereleases=True):
            # A range or bare name normally resolves via the configured index.
            if key or any(s.operator == "==" and "*" not in s.version for s in req.specifier):
                wheels = cached_set(store, data, group, name, req, installed, key)
            if not wheels:
                py = ws.verify_layer(store, "python", group["pythonId"]) / "python.exe"
                protected = installed.keys() - {name}
                wheels = sources.resolve(store, group["python"], py, [req], installed, protected, False)
            require(name in wheels, "没有找到所选包的兼容版本")
            target = wheels[name]["version"]
            require(req.specifier.contains(target, prereleases=True), "解析结果与所选版本不符")
            if constraint and not SpecifierSet(constraint).contains(target, prereleases=True):
                raise ValueError(f"{name} {target} 与 {'、'.join(users)} 要求的 {constraint} 冲突。")
    changes = [dict(name=k, before=installed.get(k, ""), after=p["version"],
                    cached=bool(p.get("filename"))) for k, p in sorted(wheels.items())]
    changes += [dict(name=k, before=installed[k], after="", cached=False) for k in removed]
    possible = indirect_candidates(inv, prev["packages"], name) if wheels and old else []
    size = sum(w["size"] for w in wheels.values() if not w.get("filename"))
    required = prev["privateBytes"] * 2 + 3 * sum(w["size"] for w in wheels.values()) + 64 * 1024**2
    if shared and wheels:
        required += sum(p.stat().st_size for p in ws.entries(ws.checked(store / "common" / group["commonId"])))
    require(required <= shutil.disk_usage(store).free, "空间不足，无法为当前工作区准备独立版本。")
    plan = dict(kind="package", workspace=item["id"], expected=prev["id"], manifest=prev["manifest"],
                name=name, request=text, target=target, remove=remove, shared=shared, extra=sorted(manual),
                removed=removed, possible=possible, wheels=wheels, protected=item.get("protected", []), required=required)
    return dict(id=updates.save_plan(store, plan), name=name, request=text, installed=old or "", target=target,
                shared=shared, remove=remove, owners=users, changes=changes,
                downloadBytes=size, required=required, possible=possible)


def approved(store, item, prev, request):
    plan = updates.load_plan(store, item, prev, request, "package")
    require(plan["manifest"] == prev["manifest"] and plan["protected"] == item.get("protected", []),
            "文件或保留标记已变化，请重新预览。")
    required = plan["required"] if request["action"] == "package-apply" else sum(w["size"] for w in plan["wheels"].values())
    require(required <= shutil.disk_usage(store).free, "当前磁盘空间不足。")
    return plan


def fork_common(store, group, shared, changed, groups, pending):
    """Build a separate dependency layer for a compatible replacement of a common distribution."""
    template = ws.checked(store / "groups" / group["id"] / CORE)
    require(ws.fingerprint(ws.tree(template))[0] == group["template"], "本体模板已变化")
    target = pending.allocate("groups")
    ws.copy_files(ws.tree(template), target / CORE)
    inv = updates.Overlay(target, group, shared, changed)
    required = ws.selected_packages(inv, group["plan"])
    existing = updates.packages_at(shared[2], group["python"])
    changed_names = changed.installed.keys()
    addons = updates.packages_at(shared[3], group["python"]).installed if len(shared) == 4 else {}
    require(not changed_names & addons.keys(), "请先将附带此包的旧运行环境切换到纯净运行环境。")
    common = required.keys() - addons.keys() - {"torch"}
    files = updates.join_files(ws.package_files(existing, common - changed_names),
                               ws.package_files(changed, common & changed_names))
    ident, size = ws.layer(store, "common", files, reuse=shared[2])
    delta = size - sum(p.stat().st_size for p in ws.entries(shared[2]))
    new = dict(group, id=target.name, name="独立依赖 · " + target.name[:8], commonId=ident,
               sharedBytes=group["sharedBytes"] + delta, packages=required,
               variant=True, family=target.name)
    groups.append(new)
    return new, (shared[0], shared[1], store / "common" / ident, *shared[3:])


def apply(store, folder, group, prev, plan, item, groups, pending):
    name = plan["name"]
    origin = ws.checked(store / "versions" / prev["id"])
    require(ws.matches_revision(origin, prev), "预览后源文件已变化，请重新预览。")
    layers = ws.paths(store, group)
    ws.copy_files(ws.tree(origin / CORE, ws.CORE_SKIP - {"custom_nodes"}), folder / CORE)
    (folder / CORE / "custom_nodes").mkdir(exist_ok=True)
    ws.copy_files(snapshots.preferences(origin), folder)
    request_map = dict(prev.get("requested", {}))
    key = "package:" + name
    if plan["remove"]:
        request_map.pop(name, None)
    else:
        request_map[name] = plan["request"]
        item["protected"] = sorted(set(item.get("protected", [])) | {key})
    local_plan = dict(prev["plan"], extra=plan["extra"])
    with transactions.stage(store) as tmp:
        bootstrap.session.status("准备工作区依赖", name)
        changed = updates.prepared_wheels(Path(tmp) / "packages", layers[0], group["python"], plan["wheels"])
        if changed.installed and plan["shared"]:
            group, layers = fork_common(store, group, layers, changed, groups, pending)
        site = ws.make_env(folder, layers, group["python"])
        existing = updates.packages_at(origin / "venv/Lib/site-packages", group["python"])
        added = changed.installed.keys() - group["packages"].keys()
        kept = existing.installed.keys() - added - set(plan["removed"])
        if changed.installed and name in prev["packages"]:
            # A new release can drop an indirect dependency. Keep everything
            # still needed by a plugin or a second manual root.
            overlay = updates.Overlay(folder, group, [*layers, existing.site], changed)
            desired = ws.selected_packages(overlay, ws.merge_plan(group["plan"], local_plan))
            require((kept - desired.keys()).issubset(plan.get("possible", [])),
                    "实际需要移出的包超出预览范围，请重新预览。")
            kept &= desired.keys()
        files = updates.join_files(ws.package_files(existing, kept), ws.package_files(changed, added))
        ws.copy_files(files, site)
    packages = ws.validate(folder, group, layers, ws.merge_plan(group["plan"], local_plan))
    selected = {**group["packages"], **packages}
    require(selected.get(name, "") == plan["target"], "实际版本和预览不一致。")
    for k, wheel in plan["wheels"].items():
        require(selected.get(k) == wheel["version"], "解析与安装的依赖不一致。")
    bootstrap.session.status("核对 Python 和包版本", name)
    ws.probe(folder, group, layers, packages)
    digest, size = ws.manifest(folder)
    return dict(id=folder.name, group=group["id"], path=str(folder), sources=prev["sources"].copy(),
                created=snapshots.now(), plan=local_plan, requested=request_map, packages=packages,
                manifest=digest, privateBytes=size, reason=("移出手动要求 · " if plan["remove"] else "安装 · ") + name)
