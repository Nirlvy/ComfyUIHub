"""Review a source tree as data, then build the exact approved change in a private revision."""
import hashlib
import json
from pathlib import Path
import re
import shutil
import tempfile
from packaging.requirements import Requirement

import bootstrap
from downloads import directory, matches
from inventory import Inventory
import releases
import resources
from releases import CORE, require
import snapshots
import sources
import transactions
import workspace as ws


def current(store, data, request):
    item = ws.find(data["workspaces"], request["workspace"])
    require(request["expected"] == item["current"], "工作区版本已变化，请重新预览。")
    rev = ws.find(item["versions"], item["current"])
    folder = store / "versions" / rev["id"]
    # Recovery can rebuild a missing current directory from a verified independent copy.
    if request["action"] not in ("restore", "rollback", "snapshot-check", "snapshot-copy") or folder.exists():
        ws.checked(folder)
    return item, rev, ws.find(data["groups"], rev["group"]), folder


def target_repo(item, group, rev, name, requested):
    pins = releases.defaults(group, rev)
    if name == CORE:
        return releases.pin(CORE)["repo"]
    releases.component(name)
    if name not in pins:
        return releases.repository(requested)
    repo = item.get("bindings", {}).get(name) or pins[name]["repo"]
    require(repo, "请先为本地插件关联公开仓库")
    require(not requested or releases.repository(requested) == repo, "仓库关联已改变，请重新检查版本。")
    return releases.repository(repo)


def core_versions(groups, group):
    family = group.get("family", group["id"])
    return [(g, g.get("corePin") or releases.pin(CORE)) for g in groups
            if g.get("family", g["id"]) == family
            and g.get("variant", False) == group.get("variant", False)]


def available(store, data, item, group, name, repo):
    if name == CORE:
        local = list(data.get("cores", {}).values()) or [source for _, source in core_versions(data["groups"], group)]
    else:
        local = [pin for rev in item["versions"] if (pin := rev["sources"].get(name))
                 and pin["repo"] == repo and pin["commit"]]
        local += [entry["pin"] for entry in data.get("pluginArchives", {}).values()
                  if entry["name"] == name and entry["pin"]["repo"] == repo and entry["pin"]["commit"]]
    try:
        result = releases.options(store, name, repo)
    except ValueError as error:
        if not local:
            raise
        result = dict(options=[], warning=f"{error} 仅列出本机历史版本。")
    options = result["options"]
    field = "label" if name == CORE else "commit"
    seen = {row[field] for row in options}
    for pin in local:
        if pin[field] not in seen:
            options.append(dict(label=pin["label"], commit=pin["commit"], date="", description="本机历史版本"))
            seen.add(pin[field])
    return result


def plugin_files(path):
    if path.is_file():
        require(path.resolve() == path, "插件脚本使用了外部链接")
        return {path.name: path}
    return ws.tree(path)


def same_content(left, right):
    if left.stat().st_size != right.stat().st_size:
        return False
    with left.open("rb") as first, right.open("rb") as second:
        while chunk := first.read(1024 * 1024):
            if chunk != second.read(len(chunk)):
                return False
        return not second.read(1)


def differences(before, after):
    added, removed = sorted(after.keys() - before.keys()), sorted(before.keys() - after.keys())
    changed = [n for n in sorted(before.keys() & after.keys())
               if not same_content(before[n], after[n])]
    files = [f"{mark}  {n}" for mark, names in (("改", changed), ("增", added), ("删", removed))
             for n in names[:30]]
    return dict(added=len(added), removed=len(removed), changed=len(changed), files=files)


def verified_core(path, version):
    contents = (path / "comfyui_version.py").read_text(encoding="utf8")
    found = re.search(r'''(?m)^__version__\s*=\s*["']([\d.]+)["']''', contents)
    require(found and found[1] == version.removeprefix("v") and (path / "main.py").is_file(),
            "本体版本号与所选发行版不一致")


def review(store, data, request):
    item, prev, group, folder = current(store, data, request)
    name = request["component"]
    core = name == CORE
    local = request.get("local")
    artifact = request.get("artifact")
    require(not artifact or (not local and not core), "请只选择一种插件来源。")
    if not core:
        releases.component(name)
    require(name not in item.get("locked", []), "该组件已锁定。请先解锁再更换版本。")
    pins = releases.defaults(group, prev)
    require(not any(n != name and n.casefold() == name.casefold() for n in pins), "存在同名插件，请使用已登记的名称。")
    require(not local or (not core and name not in pins), "导入本地插件需要一个未使用的名称，原文件不会覆盖。")
    old_core = folder / "ComfyUI"
    previous = old_core if core else old_core / "custom_nodes" / name
    adopt = None
    if local and Path(local) == previous and name not in pins:
        adopt = name
    require(ws.matches_revision(folder, prev, adopt),
            "工作区文件已变化，无法安全更新。手动放入的新插件可从本地目录导入。")
    require(name in pins or not previous.exists() or adopt, "目录中存在同名文件，请先核对。")
    suggestion = ""
    reuse = None
    if artifact:
        pin = resources.plugin_source(data, artifact, name)
        suggestion = data.get("pluginArchives", {}).get(artifact, {}).get("suggestion", "")
        bound = item.get("bindings", {}).get(name)
        if name in pins:
            bound = bound or pins[name].get("repo")
        require(not bound or bound == pin["repo"], "仓库来源与工作区关联不同，请先核对插件的仓库。")
        archive = releases.saved_archive(store, name, pin)
    elif local:
        pin, archive, suggestion = sources.from_local(store, local, name)
    else:
        repo = target_repo(item, group, prev, name, request.get("repo"))
        ref = request.get("ref") or ""
        if core:
            ref = "v" + ref if ref and not ref.startswith("v") else ref
            reuse = next(((g, p) for g, p in core_versions(data["groups"], group) if p["label"] == ref), None)
        if reuse:
            pin = reuse[1]
            require(pin["repo"] == repo, "本机本体来源与所选仓库不符。")
        elif core and (pin := resources.core_source(data, ref)):
            archive = releases.saved_archive(store, name, pin)
        else:
            pin, archive = releases.github_source(store, name, repo, ref)
    old = pins.get(name)
    require(not old or old["digest"] != pin["digest"] and (
            not old["commit"] or old["commit"] != pin["commit"] or old["repo"] != pin["repo"]),
            "该版本已在当前工作区使用。")
    with tempfile.TemporaryDirectory(dir=store) as tmp:
        if reuse:
            new = ws.checked(store / "groups" / reuse[0]["id"] / CORE)
            require(ws.fingerprint(ws.tree(new))[0] == reuse[0]["template"], "本机本体模板已发生变化。")
        else:
            new = Path(tmp) / name
            sources.extract(archive, new, name.lower().endswith(".py"))
        if core:
            verified_core(new, pin["label"])
        before = ws.tree(previous, ws.CORE_SKIP) if core else plugin_files(previous) if old else {}
        after = ws.tree(new, ws.CORE_SKIP) if core else plugin_files(new)
        if name == "ComfyUI-Custom-Scripts":
            before.pop("pysssss.json", None)
        changes = differences(before, after)
        deps, warning, hint = sources.declarations(new, name, group["python"])
        bootstrap.session.status("检查依赖", name)
        python = ws.verify_layer(store, "python", group["pythonId"]) / "python.exe"
        installed = group["packages"] if core else {**group["packages"], **prev["packages"]}
        if reuse:
            wheels = {}
            warning = "本机已有该版本的运行环境，确认后将核验并复用，无需重复下载。"
        else:
            fixed = group["packages"].keys() | prev.get("requested", {}).keys()
            wheels = sources.resolve(store, group["python"], python, deps, installed, fixed, core,
                                     catalog=data, runtime=group)
            if any(p.get("filename") for p in wheels.values()):
                warning += " 已找到与当前环境兼容的仓库安装包，可离线复用。"
    if old and old["kind"] == "手动导入" and pin["kind"] != "手动导入":
        warning += " 新版将使用上游文件，本地副本保存在更新前快照中。"
    if name.lower().endswith(".py") and not local:
        warning += " 只更新仓库根目录下的同名脚本，不安装仓库内的其他文件。"
    plan = dict(workspace=item["id"], expected=prev["id"], component=name, source=pin, wheels=wheels,
                reuse=reuse[0]["id"] if reuse else None, adopt=adopt,
                suggestion=(suggestion or hint) if pin["kind"] == "手动导入" else "", original=old,
                bindings=item.get("bindings", {}).get(name))
    identity = save_plan(store, plan)
    packages = [f"{n}    {installed.get(n, '新增')} → {p['version']}" for n, p in sorted(wheels.items())]
    if reuse:
        target = reuse[0]["packages"]
        packages = [f"{n}    {installed.get(n, '新增')} → {target.get(n, '移除')}"
                    for n in sorted(installed.keys() | target.keys()) if installed.get(n) != target.get(n)]
    return dict(review=dict(id=identity, component=name, source=pin, suggestion=plan["suggestion"],
                            original=old, warning=warning.strip(), packages=packages,
                            downloadBytes=sum(p["size"] for p in wheels.values() if not p.get("filename")), **changes))


def save_plan(store, plan):
    payload = json.dumps(plan, ensure_ascii=False, sort_keys=True).encode("utf8")
    identity = hashlib.sha256(payload).hexdigest()
    root = directory(store / "plans")
    with tempfile.NamedTemporaryFile(dir=root, delete=False) as temp:
        temp.write(payload)
    Path(temp.name).replace(root / (identity + ".json"))
    return identity


def load_plan(store, item, prev, request, kind):
    token = request.get("review") or ""
    require(releases.DIGEST.fullmatch(token), "请先预览版本变更")
    file = directory(store / "plans") / (token + ".json")
    require(matches(file, token), "变更清单已过期，请重新预览。")
    plan = json.loads(file.read_bytes())
    require(plan.get("kind", "change") == kind, "变更类型不匹配，请重新预览。")
    require(plan["workspace"] == item["id"] and plan["expected"] == prev["id"], "工作区版本已变化，请重新预览。")
    return plan


def approved(store, item, prev, request):
    plan = load_plan(store, item, prev, request, "change")
    name = plan["component"]
    if name != CORE:
        releases.component(name)
    require(name not in item.get("locked", []), "组件已锁定，请先解锁。")
    require(item.get("bindings", {}).get(name) == plan["bindings"], "关联仓库已更改，请重新预览。")
    return plan


def packages_at(directory, py):
    inv = Inventory(directory, py)
    inv.site = directory
    inv.installed_packages()
    require(not inv.ambiguous and not inv.notes, "工具包文件记录不完整")
    return inv


def prepared_wheels(directory, python, version, wheels):
    directory.mkdir()
    bootstrap.wheels(python / "python.exe", directory, wheels)
    inv = packages_at(directory, version)
    require(inv.installed == {n: v["version"] for n, v in wheels.items()}, "新安装的包与预览版本不一致")
    return inv


class Overlay(ws.Resolved):
    """Resolve dependencies against staged metadata without mixing import paths."""
    def __init__(self, folder, group, layers, replacement):
        super().__init__(folder, group, layers, replacement.site)
        self.replacement = replacement

    def installed_packages(self):
        for place in self.locations[:-1]:
            self.site = place
            Inventory.installed_packages(self)
        for name in self.replacement.installed:
            self.installed.pop(name, None)
            self.metadata.pop(name, None)
            self.dist_dirs.pop(name, None)
        self.site = self.replacement.site
        Inventory.installed_packages(self)
        return bool(self.installed)


def join_files(first, second):
    require(not first.keys() & second.keys(), "新旧依赖包含重名文件")
    return {**first, **second}


def new_core_group(store, group_dir, groups, group, shared, plan, archive):
    source = plan["source"]
    tag = source["label"]
    old = ws.checked(store / "groups" / group["id"] / CORE)
    require(ws.fingerprint(ws.tree(old))[0] == group["template"], "运行环境模板已变化，已停止操作")
    core = group_dir / CORE
    with transactions.stage(store) as tmp:
        stage = Path(tmp)
        sources.extract(archive, stage / CORE)
        verified_core(stage / CORE, tag)
        ws.copy_files(ws.tree(stage / CORE, ws.CORE_SKIP), core)
        ws.copy_plugins(old / "custom_nodes", core / "custom_nodes", group["plan"]["plugins"])
        wheels = prepared_wheels(stage / "wheels", shared[0], group["python"], plan["wheels"])
        overlay = Overlay(group_dir, group, shared[:3], wheels)
        required = ws.selected_packages(overlay, ws.package_plan({}))
        require(required.get("torch") == group["torch"] and required.get("torchvision") == group["packages"]["torchvision"],
                "新本体需要调整 PyTorch，请先在环境维护中准备新的运行环境。")
        existing = packages_at(shared[2], group["python"])
        wanted = set(required) - {"torch"}
        files = join_files(ws.package_files(existing, wanted - wheels.installed.keys()),
                           ws.package_files(wheels, wanted & wheels.installed.keys()))
        common_id, size = ws.layer(store, "common", files, reuse=shared[2])
    if group.get("addonsId"):
        extra = packages_at(shared[3], group["python"]).installed
        require(not extra.keys() & required.keys(), "本体和原有插件重复提供依赖，请选择纯净运行环境")
        required.update(extra)
    family = group.get("family", group["id"])
    original = ws.find(groups, family)
    title = f"{original['name'][:40]} · {tag}"
    if any(g["name"].casefold() == title.casefold() for g in groups):
        title += " " + group_dir.name[:6]
    previous_size = sum(f.stat().st_size for f in ws.entries(shared[2]))
    return dict(group, id=group_dir.name, name=title, source="ComfyUI " + tag.removeprefix("v"),
                packages=required, commonId=common_id, sharedBytes=group["sharedBytes"] - previous_size + size,
                family=family, corePin=source, template=ws.fingerprint(ws.tree(core))[0])


def copy_plugin(directory, dest, plugin):
    releases.component(plugin)
    origin = directory / plugin
    if origin.is_file():
        require(origin.resolve() == origin, "插件文件不能使用链接")
        shutil.copyfile(origin, dest / plugin)
    else:
        ws.copy_files(ws.tree(origin), dest / plugin)


def compatible_group(store, groups, target, source, pending):
    """Changing Python or Torch must not implicitly change the selected ComfyUI release."""
    require(not target.get("variant"), "请选择基础运行环境，独立依赖只随原工作区版本恢复。")
    existing = next((g for g, pin in core_versions(groups, target) if pin == source), None)
    if existing:
        return existing
    shared = ws.paths(store, target)
    archive = releases.saved_archive(store, CORE, source)
    with transactions.stage(store) as tmp:
        core = Path(tmp) / CORE
        sources.extract(archive, core)
        verified_core(core, source["label"])
        deps, _, _ = sources.declarations(core, CORE, target["python"])
        wheels = sources.resolve(store, target["python"], shared[0] / "python.exe", deps, target["packages"],
                                 target["packages"], True)
    group = new_core_group(store, pending.allocate("groups"), groups, target, shared,
                           dict(source=source, wheels=wheels), archive)
    groups.append(group)
    return group


def switch_group(store, folder, old_group, group, prev, locked):
    """Keep selected code and configuration, resolve its private packages for the new Python."""
    pins = releases.defaults(old_group, prev)
    target_core = group.get("corePin") or releases.pin(CORE)
    require(pins[CORE] == target_core, "本体版本不匹配，请先准备兼容的运行环境。")
    old = ws.checked(store / "versions" / prev["id"])
    require(ws.matches_revision(old, prev), "工作区已被修改，请先核对。")
    template = ws.checked(store / "groups" / group["id"] / CORE)
    require(ws.fingerprint(ws.tree(template))[0] == group["template"], "运行环境模板已变化")
    shared = ws.paths(store, group)
    target = folder / CORE
    ws.copy_files(ws.tree(template, {"custom_nodes"}), target)
    nodes = target / "custom_nodes"
    nodes.mkdir()
    for name in pins.keys() - {CORE}:
        copy_plugin(old / CORE / "custom_nodes", nodes, name)
    for name in group["plan"]["plugins"]:
        if name not in pins:
            copy_plugin(template / "custom_nodes", nodes, name)
            pins[name] = releases.pin(name)
    names = pins.keys() - {CORE}
    require(len({name.casefold() for name in names}) == len(names), "两个运行环境存在重名插件")
    plan = ws.package_plan(prev["plan"])
    plan["plugins"] = sorted(names - set(group["plan"]["plugins"]))
    combined = ws.merge_plan(group["plan"], plan)
    ws.copy_files(snapshots.preferences(old), folder)
    private = ws.make_env(folder, shared, group["python"])
    compatible = old_group["python"] == group["python"] and old_group["torch"] == group["torch"]
    available = dict(group["packages"])
    reusable = {}
    if compatible:
        reusable = {k: v for k, v in prev["packages"].items() if k not in available}
        available.update(reusable)
    wheels = {}
    # For the built-in GGUF source, prefer the verified artifacts for that Python.
    if pins.get("ComfyUI-GGUF") == releases.pin("ComfyUI-GGUF"):
        wheels.update({k: v for k, v in bootstrap.LOCK[group["python"]]["plugins"].items() if k not in available})
        available.update({k: v["version"] for k, v in wheels.items()})
    deps = [Requirement(prev.get("requested", {}).get(n, n)) for n in plan["extra"]]
    for name in names:
        deps.extend(sources.declarations(nodes / name, name, group["python"])[0])
    wheels.update(sources.resolve(store, group["python"], shared[0] / "python.exe", deps,
                                  available, group["packages"], False))
    with transactions.stage(store) as tmp:
        staged = Path(tmp) / "private"
        staged.mkdir()
        if reusable:
            previous = packages_at(old / "venv/Lib/site-packages", group["python"])
            ws.copy_files(ws.package_files(previous, reusable.keys() - wheels.keys()), staged)
        if wheels:
            installed = prepared_wheels(Path(tmp) / "wheels", shared[0], group["python"], wheels)
            ws.copy_files(ws.package_files(installed, wheels), staged)
        staged_inv = packages_at(staged, group["python"])
        required = ws.selected_packages(ws.Resolved(folder, group, shared, staged), combined)
        ws.copy_files(ws.package_files(staged_inv, required.keys() - group["packages"].keys()), private)
    packages = ws.validate(folder, group, shared, combined)
    bootstrap.session.status("验证运行时", group["torch"])
    ws.probe(folder, group, shared, packages)
    stamp, size = ws.manifest(folder)
    return dict(id=folder.name, group=group["id"], plan=plan, packages=packages, manifest=stamp,
                privateBytes=size, path=str(folder), created=snapshots.now(), sources=pins, reason="切换运行环境")


def reusable_combination(store, item, groups, prev, change):
    """A verified physical combination may be selected only for the very same logical declaration."""
    if change["component"] != CORE or not change.get("reuse"):
        return None
    def user_files(path):
        files = snapshots.preferences(path)
        config = "ComfyUI/custom_nodes/ComfyUI-Custom-Scripts/pysssss.json"
        if (path / config).is_file():
            files[config] = path / config
        return ws.fingerprint(files)
    logical = prev.get("revisionId", prev["id"])
    for v in item["versions"]:
        if (v.get("revisionId", v["id"]) != logical or v["group"] != change["reuse"] or
                v["sources"][CORE] != change["source"] or v.get("requested") != prev.get("requested")):
            continue
        try:
            path = ws.checked(store / "versions" / v["id"])
            if not ws.matches_revision(path, v) or user_files(path) != user_files(store / "versions" / prev["id"]):
                continue
        except (OSError, ValueError):
            continue
        ws.verify_revision(store, ws.find(groups, v["group"]), v)
        return v
    return None


def apply_change(store, folder, group_dir, groups, group, prev, plan):
    name = plan["component"]
    old = ws.checked(store / "versions" / prev["id"])
    require(ws.matches_revision(old, prev, plan["adopt"]), "预览之后工作区有新的变化，请检查文件。")
    pins = releases.defaults(group, prev)
    source = plan["source"]
    archive = None if plan.get("reuse") else releases.saved_archive(store, name, source)
    pins[name] = source
    core_change = name == CORE
    bootstrap.session.status("核验共享文件", group["name"])
    shared = ws.paths(store, group)
    if core_change:
        if plan.get("reuse"):
            reuse = ws.find(groups, plan["reuse"])
            require((reuse, source) in core_versions(groups, group), "本机运行环境已变化，请重新预览。")
            group = reuse
            shared = ws.paths(store, group)
            group_dir.rmdir()
        else:
            group = new_core_group(store, group_dir, groups, group, shared, plan, archive)
            groups.append(group)
            shared = (shared[0], shared[1], store / "common" / group["commonId"], *shared[3:])
        template = ws.checked(store / "groups" / group["id"] / CORE)
        require(ws.fingerprint(ws.tree(template))[0] == group["template"], "本体模板校验失败")
        ws.copy_files(ws.tree(template, {"custom_nodes"}), folder / CORE)
    else:
        ws.copy_files(ws.tree(old / CORE, ws.CORE_SKIP), folder / CORE)
    dest = folder / CORE / "custom_nodes"
    dest.mkdir(exist_ok=True)
    for plugin in pins:
        if plugin in (CORE, name):
            continue
        copy_plugin(old / CORE / "custom_nodes", dest, plugin)
    if not core_change:
        sources.extract(archive, dest / name, name.lower().endswith(".py"))
        if name == "ComfyUI-Custom-Scripts":
            settings = old / CORE / "custom_nodes" / name / "pysssss.json"
            if settings.is_file() and not (dest / name / "pysssss.json").exists():
                shutil.copyfile(settings, dest / name / "pysssss.json")
    ws.copy_files(snapshots.preferences(old), folder)
    private = ws.make_env(folder, shared, group["python"])
    local_plan = ws.package_plan(prev["plan"])
    if not core_change and name not in group["plan"]["plugins"]:
        local_plan["plugins"] = sorted(set(local_plan["plugins"]) | {name})
    combined = ws.merge_plan(group["plan"], local_plan)
    current = packages_at(old / "venv/Lib/site-packages", group["python"])
    with transactions.stage(store) as tmp:
        updates = prepared_wheels(Path(tmp) / "packages", shared[0], group["python"],
                                  {} if core_change else plan["wheels"])
        overlay = Overlay(folder, group, [*shared, current.site], updates)
        wanted = ws.selected_packages(overlay, combined)
        private_names = wanted.keys() - group["packages"].keys()
        files = join_files(ws.package_files(current, private_names - updates.installed.keys()),
                           ws.package_files(updates, private_names & updates.installed.keys()))
        ws.copy_files(files, private)
    packages = ws.validate(folder, group, shared, combined)
    bootstrap.session.status("验证运行时", source["label"])
    ws.probe(folder, group, shared, packages)
    stamp, size = ws.manifest(folder)
    return dict(id=folder.name, group=group["id"], plan=local_plan, packages=packages, manifest=stamp,
                privateBytes=size, path=str(folder), created=snapshots.now(), sources=pins,
                reason=f"{name} · {source['label']}")
