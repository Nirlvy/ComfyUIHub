"""Plan local detachments. Never mutate an existing environment or its shared resources."""
import bootstrap
import node_index
import releases
import slim
import snapshots
import updates
import workspace as ws
from releases import require


KJ = "comfyui-kjnodes"
RGTHREE = "rgthree-comfy"


def canvas_providers(types):
    # Front-end controls may have no Python declarations or saved provider IDs.
    providers = set()
    if types & {"GetNode", "SetNode"}:
        providers.add(KJ)
    if any(key.casefold().endswith("(rgthree)") for key in types):
        providers.add(RGTHREE)
    return providers


def state(item, prev, folder):
    prefs = snapshots.preference_state(folder)
    require(prefs is not None and ws.matches_revision(folder, prev), "工作区文件有变化，请先核对当前版本。")
    return dict(prefs=prefs, locked=item.get("locked", []), protected=item.get("protected", []),
                bindings=item.get("bindings", {}), manifest=prev["manifest"])


def candidates(item, prev, group, folder, files, refs, target, explicit):
    require(isinstance(refs, dict) and refs.keys() == files.keys()
            and all(isinstance(names, list) and all(isinstance(n, str) for n in names)
                    for names in refs.values()), "工作流目录已变化，请重新检查。")
    refs = {file: {name.casefold() for name in names} for file, names in refs.items()}
    remaining = files.keys() - {target}
    excluded, retained = [], []
    private = set(prev["plan"]["plugins"]) - set(group["plan"]["plugins"])
    if explicit:
        require(explicit in private, "只能卸载当前工作区的独立插件。")
    origins = prev.get("workflowOrigins", {})
    option_keys = {o["value"] for rec in origins.values() for o in rec["options"]}
    types_used, aliases_used, values = slim.raw_references(folder, {"files": files}, remaining, option_keys)
    canvas = canvas_providers(types_used)
    aliases_used.update(canvas)
    # Legacy groups can override selectors that are absent from their inner nodes.
    uncertain = any("?" in refs[f] for f in remaining) or any(key.startswith("workflow/") for key in types_used)
    budget = [16 * 1024**2, 12000]
    for name in sorted(prev["sources"].keys() - {releases.CORE}):
        pin = prev["sources"][name]
        origin = origins.get(name, {})
        # Hash matches survive renames. Never infer ownership from a basename alone.
        digests = {rec["digest"] for rec in origin.get("files", [])}
        if origin:
            digests.add(origin["digest"])
        aliases = set()
        for repo in (name, pin.get("repo"), item.get("bindings", {}).get(name)):
            if repo:
                aliases.update((repo.casefold(), repo.split("/")[-1].casefold()))
        used = sorted(f for f in remaining if aliases & refs[f] or files[f] in digests)
        reason = None
        if used:
            reason = "仍在使用 · " + "、".join(used[:3])
        elif name not in private:
            reason = "共享模板"
        elif "plugin:" + name in item["protected"] or name in item.get("locked", []):
            reason = "已保护或锁定，请先解除"
        elif explicit and name != explicit:
            reason = "未选择卸载"
        elif not explicit and (not origin or not origin["source"] or origin["source"] != pin["digest"]):
            reason = "手动安装或无工作流安装记录"
        elif not explicit and name.casefold() not in refs[target] and files[target] not in digests:
            reason = "与这份工作流无明确关联"
        elif uncertain:
            reason = "其他工作流有无法识别的引用"
        elif remaining:
            # Independent veto on the reviewed bytes, including unused subgraphs and bypassed nodes.
            keys, _ = node_index.declarations(folder / "ComfyUI/custom_nodes" / name, budget)
            types = set(keys) | set(origin.get("nodes", []))
            options = {opt["value"] for opt in origin.get("options", [])}
            if not (types or options or origin.get("canvas")):
                reason = "缺少可核对的节点声明"
            elif canvas and origin.get("canvas") and aliases.isdisjoint({KJ, RGTHREE}):
                reason = "无法核对其他工作流的画布控件来源"
            elif types & types_used or aliases & aliases_used or options & values:
                reason = "其他工作流的节点、画布或选项仍有引用"
        if reason:
            retained.append(f"{name} · {reason}")
        else:
            excluded.append(name)
    return excluded, retained


def review(store, data, request):
    item, prev, group, folder = updates.current(store, data, request)
    scope = request.get("scope") or {}
    before = state(item, prev, folder)
    files = {k[len(slim.PREFIX):]: v for k, v in before["prefs"].items() if k.startswith(slim.PREFIX)}
    target, explicit = request.get("name"), request.get("component")
    require(bool(target) != bool(explicit) and (not target or target in files)
            and files == scope.get("files"), "工作流清单或内容已改变，请重新检查。")
    plugins, retained = candidates(item, prev, group, folder, files, scope.get("references"), target, explicit)
    protected = {k[8:] for k in item["protected"] if k.startswith("package:")}
    manual = set(prev["plan"]["extra"]) | prev.get("requested", {}).keys()
    excluded = set(plugins)
    # Solve against installed metadata, without downloading or selecting newer versions.
    # A slim copy may already contain unowned packages. Only detach packages that lose
    # their last known owner in this exact change. Verify layer bytes on apply.
    inv = ws.managed_inventory(folder)
    inv.measuring = False
    previous_owners = {}
    old = ws.selected_packages(inv, ws.merge_plan(group["plan"], prev["plan"]), previous_owners)
    orphaned = prev["packages"].keys() - old.keys()
    # Protection is reversible while an owner remains. Persist a protected package
    # as a root only when this removal takes away all direct and indirect owners.
    keep = {key for key in protected & prev["packages"].keys() & old.keys()
            if set(previous_owners[key]) <= excluded}
    local = dict(prev["plan"], plugins=sorted(set(prev["plan"]["plugins"]) - excluded),
                 extra=sorted(manual | orphaned | keep))
    inv = ws.managed_inventory(folder)
    inv.measuring = False
    owners = {}
    needed = ws.selected_packages(inv, ws.merge_plan(group["plan"], local), owners)
    removed = sorted(prev["packages"].keys() - needed.keys()) if plugins else []
    for key in sorted((prev["packages"].keys() & needed.keys()) | manual):
        why = "手动安装或额外保留" if key in manual else "已保护" if key in protected else "、".join(owners[key])
        if key in orphaned:
            why = "先前已有，来源待核对"
        retained.append(f"{key} · {why}")
    plan = dict(kind="removal", workspace=item["id"], expected=prev["id"], before=before,
                file=target, plugins=plugins, packages=removed, local=local)
    return dict(id=updates.save_plan(store, plan) if plugins else "", plugins=plugins, packages=removed,
                retained=retained)


def apply(store, folder, item, group, prev, request):
    plan = updates.load_plan(store, item, prev, request, "removal")
    origin = ws.checked(store / "versions" / prev["id"])
    before = plan["before"]
    require(before == state(item, prev, origin), "工作流、插件或保留设置已变，请重新预览。")
    shared = ws.paths(store, group)
    excluded = set(plan["plugins"])
    bootstrap.session.status("重建当前工作区", "保留其他工作流和手动安装项")
    files = ws.tree(origin / "ComfyUI", ws.CORE_SKIP - {"custom_nodes"})
    ws.copy_files({k: path for k, path in files.items()
                   if not (k.startswith("custom_nodes/") and k.split("/")[1] in excluded)}, folder / "ComfyUI")
    (folder / "ComfyUI/custom_nodes").mkdir(exist_ok=True)
    prefs = snapshots.preferences(origin)
    expected = before["prefs"].copy()
    if plan["file"]:
        key = slim.PREFIX + plan["file"]
        prefs.pop(key)
        expected.pop(key)
    ws.copy_files(prefs, folder)
    site = ws.make_env(folder, shared, group["python"])
    existing = updates.packages_at(origin / "venv/Lib/site-packages", group["python"])
    kept = {k: v for k, v in prev["packages"].items() if k not in plan["packages"]}
    ws.copy_files(ws.package_files(existing, kept), site)
    private = plan["local"]
    installed = ws.validate(folder, group, shared, ws.merge_plan(group["plan"], private))
    require(kept == installed, "实际包与清理预览不一致。")
    ws.probe(folder, group, shared, installed)
    stamp, size = ws.manifest(folder)
    require(before == state(item, prev, origin) and snapshots.preference_state(folder) == expected,
            "操作期间工作区发生变化，请重新预览。")
    for name in excluded:
        item.get("bindings", {}).pop(name, None)
    return dict(id=folder.name, path=str(folder), group=group["id"], created=snapshots.now(),
                sources={k: v for k, v in prev["sources"].items() if k not in excluded},
                plan=private, packages=installed, manifest=stamp, privateBytes=size,
                reason=("移出工作流并清理" if plan["file"] else "卸载插件") + f" · {len(excluded)} 个插件")
