"""Build a reduced workspace from reviewed files, with no imports from the target environment."""
import hashlib
import json
import time

import bootstrap
import node_index
import snapshots
import workspace as ws
from releases import require


PREFIX = "ComfyUI/user/default/workflows/"


def check_scope(item, folder, scope):
    require(isinstance(scope, dict) and scope.get("files") and isinstance(scope["files"], dict),
            "请先完整检查工作流目录。")
    require(all(scope.get(k) == item.get(k, default) for k, default in
                (("protected", []), ("locked", []), ("bindings", {}))),
            "保护、锁定或仓库绑定已改变，请重新分析。")
    selected = scope.get("selected")
    require(isinstance(selected, list) and selected and set(selected) <= scope["files"].keys(),
            "所选工作流不在本次索引中。")
    files = snapshots.preferences(folder)
    current = {}
    for key, path in files.items():
        if key.startswith(PREFIX):
            require(0 < path.stat().st_size <= 32 * 1024**2, "工作流大小已变化。")
            with path.open("rb") as stream:
                current[key[len(PREFIX):]] = hashlib.file_digest(stream, "sha256").hexdigest()
    require(current == scope["files"], "工作流清单或内容已改变，请重新分析。")
    return set(selected)


def raw_references(folder, scope, chosen, options=()):
    """Read each remaining document once, including bypassed and unused definitions."""
    def unique(pairs):
        result = dict(pairs)
        require(len(result) == len(pairs), "工作流含重复字段，请保留全部插件。")
        return result

    types, aliases, values = set(), set(), set()
    total = 0
    for path, file in snapshots.preferences(folder).items():
        if not path.startswith(PREFIX) or path[len(PREFIX):] not in chosen:
            continue
        with file.open("rb") as stream:
            raw = stream.read(32 * 1024**2 + 1)
        total += len(raw)
        require(len(raw) <= 32 * 1024**2 and total <= 128 * 1024**2 and
                hashlib.sha256(raw).hexdigest() == scope["files"][path[len(PREFIX):]],
                "工作流已改变或体积超限，请重新分析。")
        doc = json.loads(raw.decode("utf-8-sig"), object_pairs_hook=unique)
        pending = [doc]
        found = False
        while pending:
            value = pending.pop()
            if isinstance(value, str) and value in options:
                values.add(value)
            if isinstance(value, list):
                pending.extend(value)
            if not isinstance(value, dict):
                continue
            pending.extend(value.values())
            for field in ("class_type", "type"):
                key = value.get(field)
                if isinstance(key, str):
                    found = True
                    types.add(key)
            for field in ("cnr_id", "aux_id"):
                ref = value.get(field)
                if isinstance(ref, str):
                    aliases.add(ref.casefold())
        require(found, "工作流节点不明确，请保留全部插件。")
    return types, aliases, values


def verify_omissions(folder, scope, chosen, types, aliases):
    used, sources, _ = raw_references(folder, scope, chosen)
    for key in types & used:
        raise ValueError(f"工作流仍引用 {key}，不能省略对应插件。")
    require(not sources & aliases, "工作流仍引用该插件来源，请保留。")


def create(store, folder, source, copy, group, previous, req):
    root = ws.checked(store / "versions" / previous["id"])
    scope = req.get("scope")
    chosen = check_scope(source, root, scope)
    exclude = set(ws.package_plan(req["plan"])["plugins"])
    require(isinstance(scope.get("candidates"), list) and exclude <= set(scope["candidates"]),
            "省略清单超出本次候选范围，请重新分析。")
    plugins = set(previous["plan"]["plugins"])
    require(exclude <= plugins and not exclude.intersection(group["plan"]["plugins"]),
            "不能省略共享模板或未知插件。")
    shared = ws.paths(store, group)
    require(ws.matches_revision(root, previous), "原工作区文件已变化，请核对本地修改。")
    types, aliases = set(), set()
    for name in exclude:
        pin = previous["sources"][name]
        require(pin["kind"] != "手动导入" and pin.get("repo") and name not in copy["locked"]
                and "plugin:" + name not in copy["protected"], "请保留本地、锁定或受保护的插件。")
        keys, keep = node_index.declarations(root / "ComfyUI/custom_nodes" / name, [512 * 1024, 2048])
        require(keys and not keep, "无法核对插件静态声明，请保留该插件。")
        types.update(keys)
        for alias in (name, pin["repo"], source.get("bindings", {}).get(name)):
            if alias:
                aliases.update((alias.casefold(), alias.split("/")[-1].casefold()))
        copy["bindings"].pop(name, None)
    if exclude:
        verify_omissions(root, scope, chosen, types, aliases)
    bootstrap.session.status("复制所选工作流", "保留 Python 包，不执行插件")
    files = snapshots.files_for(root)
    keep_files = {}
    for key, path in files.items():
        if key.startswith(PREFIX) and key[len(PREFIX):] not in chosen:
            continue
        if key.startswith("ComfyUI/custom_nodes/") and key.split("/")[2] in exclude:
            continue
        keep_files[key] = path
    signature = ws.fingerprint(keep_files)
    ws.copy_files(keep_files, folder)
    (folder / "ComfyUI/custom_nodes").mkdir(exist_ok=True)
    require(ws.fingerprint(snapshots.files_for(folder)) == signature,
            "副本内容与原文件不符，已取消。")
    plan = dict(previous["plan"], plugins=sorted(plugins - exclude))
    if exclude and previous["packages"]:
        # The copy keeps all private packages. Retain otherwise unowned ones as
        # extras so later installs can validate the copy without new manual requests.
        inv = ws.Resolved(folder, group, shared, folder / "venv/Lib/site-packages")
        needed = ws.selected_packages(inv, ws.merge_plan(group["plan"], plan))
        plan["extra"] = sorted(set(plan["extra"]) | (previous["packages"].keys() - needed.keys()))
    check_scope(copy, folder, dict(scope, bindings=copy["bindings"], files={k: scope["files"][k] for k in chosen}))
    check_scope(source, root, scope)
    require(ws.matches_revision(root, previous), "复制期间原工作区已变化，请重新分析。")
    stamp, size = ws.manifest(folder)
    rev = dict(previous, id=folder.name, path=str(folder), privateBytes=size, manifest=stamp,
               plan=plan,
               sources={k: v for k, v in previous["sources"].items() if k not in exclude},
               created=time.strftime("%Y-%m-%d %H:%M:%S"), reason=f"精简副本 · {len(chosen)} 份工作流",
               omittedPlugins=sorted(exclude))
    rev.pop("trial", None)
    return rev
