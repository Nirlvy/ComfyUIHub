"""Review a set of workflow providers together and stage it in one unpublished workspace."""
from collections import defaultdict
from pathlib import Path
import shutil
import tempfile
import zipfile

from packaging.utils import canonicalize_name

import bootstrap
import releases
from releases import require
import snapshots
import sources
import updates
import transactions
import workspace as ws


def workflow(folder, target):
    require(isinstance(target, dict) and releases.DIGEST.fullmatch(target.get("digest") or ""),
            "请先检查工作流。")
    parts = sources.parts_of(target["file"])
    file = folder.joinpath("ComfyUI/user/default/workflows", *parts)
    require(file.suffix.lower() == ".json" and file.is_file() and file.resolve(strict=True) == file
            and 0 < file.stat().st_size <= 32 * 1024**2 and sources.file_digest(file) == target["digest"],
            "工作流已移出或内容发生变化，请重新检查。")
    return file


def _selection(records, prev):
    require(isinstance(records, list) and 0 < len(records) <= 40, "请勾选 1 至 40 个插件。")
    used = {n.casefold() for n in prev["sources"]}
    for row in records:
        name = releases.component(row["component"])
        require(name.casefold() not in used, f"{name} 已安装或重复选择，请检查插件版本。")
        used.add(name.casefold())
        require(bool(row.get("repo")) != bool(row.get("local")), f"请为 {name} 指定一个插件来源。")
        require(row.get("nodes") or row.get("options") or row.get("canvas"), f"没有可核对的节点 · {name}")


def _fetch(store, row):
    name = row["component"]
    if row.get("local"):
        return sources.from_local(store, row["local"], name)
    repo = releases.repository(row["repo"])
    commit = row.get("ref")
    if not commit:
        # Only the confirmed GitHub owner/repo is queried. Workflow URLs are never resolved.
        data = releases.get_json(f"https://api.github.com/repos/{repo}/commits?per_page=1")
        require(isinstance(data, list) and data, f"{repo} 没有可用提交。")
        commit = data[0].get("sha", "")
    require(releases.SHA.fullmatch(commit), f"{repo} 需要完整的提交号。")
    pin, archive = releases.github_source(store, name, repo, commit)
    return pin, archive, ""


def _conflicts(installed, requirements):
    problems = []
    for key, users in requirements.items():
        version = installed.get(key)
        specs = [req.specifier for _, req in users]
        fixed = [s.version for spec in specs for s in spec if s.operator == "==" and "*" not in s.version]
        if version or fixed:
            test = version or fixed[0]
            if any(not spec.contains(test, prereleases=True) for spec in specs):
                info = "　".join(f"{name} 要求 {req}" for name, req in users)
                problems.append(f"{key} " + (f"已安装 {version}" if version else "版本要求冲突") + f"　{info}")
    return problems


def _capture(item):
    return {key: item.get(key) for key in ("locked", "protected", "bindings")}


def review(store, data, request):
    item, prev, group, folder = updates.current(store, data, request)
    target, choices = request.get("workflow"), request.get("choices")
    workflow(folder, target)
    _selection(choices, prev)
    require(ws.matches_revision(folder, prev), "工作区文件有变化，请先检查当前版本。")
    installed = {**group["packages"], **prev["packages"]}
    requirements = defaultdict(list)
    plugins, records, warnings, sources_size = [], [], [], 0
    with tempfile.TemporaryDirectory(dir=store) as tmp:
        for row in choices:
            bootstrap.session.checkpoint()
            name = row["component"]
            bootstrap.session.status("核对插件来源", name)
            try:
                pin, archive, suggestion = _fetch(store, row)
                path = Path(tmp) / name
                sources.extract(archive, path, name.lower().endswith(".py"))
                with zipfile.ZipFile(archive) as z:
                    sources_size += sum(i.file_size for i in z.infolist())
                deps, warning, hint = sources.declarations(path, name, group["python"])
            except (ValueError, OSError, zipfile.BadZipFile) as exc:
                raise ValueError(f"{name} · {exc}") from exc
            if warning:
                warnings.append(f"{name} · {warning}")
            for req in deps:
                requirements[canonicalize_name(req.name)].append((name, req))
            plugins.append(dict(component=name, source=pin, suggestion=suggestion or hint,
                                requires=sorted(set(map(str, deps)))))
            records.append(dict(component=name, source=pin, nodes=row.get("nodes") or [],
                                options=row.get("options") or [], canvas=bool(row.get("canvas"))))
    issues = _conflicts(installed, requirements)
    wheels = {}
    if not issues:
        py = ws.verify_layer(store, "python", group["pythonId"]) / "python.exe"
        deps = [req for users in requirements.values() for _, req in users]
        try:
            # Keep private packages pinned too. Replacing any existing dependency is a separate action.
            wheels = sources.resolve(store, group["python"], py, deps, installed, installed, False,
                                     catalog=data, runtime=group)
        except ValueError as exc:
            issues.append(str(exc))
    packages = []
    for key in sorted(set(requirements) | wheels.keys()):
        users = requirements.get(key, [])
        info = wheels.get(key, {})
        packages.append(dict(name=key, version=info.get("version", installed.get(key, "未解析")),
                             added=key in wheels, size=info.get("size", 0),
                             owners=sorted({name for name, _ in users}),
                             requires=sorted({f"{name} · {req}" for name, req in users})))
    total = sum(w["size"] for w in wheels.values())
    download = sum(w["size"] for w in wheels.values() if not w.get("filename"))
    preferences = sum(p.stat().st_size for p in snapshots.preferences(folder).values())
    required = prev["privateBytes"] + preferences + sources_size + total * 3 + 128 * 1024**2
    if required > shutil.disk_usage(store).free:
        issues.append("空间不足，无法为副本准备插件和私有包。")
    plan = dict(kind="trial", workspace=item["id"], expected=prev["id"], manifest=prev["manifest"],
                workflow=target, choices=records, wheels=wheels, metadata=_capture(item), required=required)
    return dict(id=updates.save_plan(store, plan) if not issues else "", plugins=plugins, packages=packages,
                warnings=warnings, issues=issues, downloadBytes=download, required=required)


def install(store, folder, original, destination, group, prev, request):
    trial = request["action"] == "trial"
    plan = updates.load_plan(store, original, prev, request, "trial")
    require(plan["manifest"] == prev["manifest"] and plan["metadata"] == _capture(original),
            "插件锁定、保护或仓库关联发生变化，请重新预览。")
    source = store / "versions" / prev["id"]
    before = snapshots.preference_state(source)
    require(before is not None, "无法核对工作流目录。")
    workflow(source, plan["workflow"])
    require(plan["required"] <= shutil.disk_usage(store).free, "当前磁盘空间不足，请清理后重试。")
    bootstrap.session.status("核验共享环境", group["torch"])
    shared = ws.paths(store, group)
    rev = ws.duplicate(store, folder, group, prev, trial_layers=shared)
    workflow(folder, plan["workflow"])
    pins = dict(prev["sources"])
    private = ws.package_plan(prev["plan"])
    protect = set(destination["protected"])
    origins = dict(prev.get("workflowOrigins", {}))
    for row in plan["choices"]:
        bootstrap.session.checkpoint()
        name, pin = releases.component(row["component"]), row["source"]
        bootstrap.session.status("添加插件", name)
        archive = releases.saved_archive(store, name, pin)
        dest = folder / "ComfyUI/custom_nodes" / name
        require(not dest.exists() and name not in pins, "插件已存在 · " + name)
        sources.extract(archive, dest, name.lower().endswith(".py"))
        pins[name] = pin
        private["plugins"].append(name)
        if pin["kind"] == "手动导入" and (trial or request.get("manageLocal") is not True):
            protect.add("plugin:" + name)
        else:
            target = plan["workflow"]
            origins[name] = dict(file=target["file"], digest=target["digest"], source=pin["digest"],
                                 nodes=row["nodes"], options=row["options"], canvas=row["canvas"])
    destination["protected"] = sorted(protect)
    private["plugins"].sort()
    if plan["wheels"]:
        with transactions.stage(store) as tmp:
            inv = updates.prepared_wheels(Path(tmp) / "packages", shared[0], group["python"], plan["wheels"])
            ws.copy_files(ws.package_files(inv, inv.installed), folder / "venv/Lib/site-packages")
    bootstrap.session.status("验证私有依赖", group["python"])
    ownership = {}
    packages = ws.validate(folder, group, shared, ws.merge_plan(group["plan"], private), ownership)
    expected = {**prev["packages"], **{n: w["version"] for n, w in plan["wheels"].items()}}
    require(expected == packages, "副本包版本与预览不一致。")
    ws.probe(folder, group, shared, packages)
    stamp, size = ws.manifest(folder)
    for name in origins:
        origins[name] = dict(origins[name], packages=sorted(k for k in packages if name in ownership[k]))
    rev.pop("trial", None)
    rev.update(plan=private, sources=pins, packages=packages, manifest=stamp, privateBytes=size,
               workflowOrigins=origins,
               reason="试装 " + str(len(plan["choices"])) + " 个插件")
    if not trial:
        require(before == snapshots.preference_state(source) == snapshots.preference_state(folder)
                and ws.matches_revision(source, prev), "安装期间工作区文件已变化，请重新检查。")
        rev["reason"] = f"补齐 {len(plan['choices'])} 个插件 · 已安装，待启动验证"
        return rev
    from trial_server import validate
    result = validate(folder, group, plan)
    workflow(folder, plan["workflow"])
    workflow(source, plan["workflow"])
    require(ws.matches_revision(folder, rev), "启动期间插件改写了受管文件，已取消试装。")
    # Store validation against the exact workflow hash. Never use it as a live registry.
    rev["trial"] = dict(result, file=plan["workflow"]["file"], digest=plan["workflow"]["digest"])
    return rev
