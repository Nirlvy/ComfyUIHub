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
    require(isinstance(target, dict) and isinstance(target.get("file"), str)
            and isinstance(target.get("digest"), str) and releases.DIGEST.fullmatch(target["digest"]),
            "请先检查工作流。")
    parts = sources.parts_of(target["file"])
    file = folder.joinpath("ComfyUI/user/default/workflows", *parts)
    require(file.suffix.lower() == ".json" and file.is_file() and file.resolve(strict=True) == file
            and 0 < file.stat().st_size <= 32 * 1024**2 and sources.file_digest(file) == target["digest"],
            f"工作流已移出或内容发生变化，请重新检查 · {target['file']}")
    return file


def _selection(records, prev):
    require(isinstance(records, list) and 0 < len(records) <= 40, "请勾选 1 至 40 个插件。")
    used = {n.casefold() for n in prev["sources"]} | {"comfy-core"}
    for row in records:
        require(isinstance(row, dict), "缺少插件选择。")
        name = releases.component(row.get("component"))
        require(name.casefold() not in used, f"{name} 已安装或重复选择，请检查插件版本。")
        used.add(name.casefold())
        require(bool(row.get("repo")) != bool(row.get("local")), f"请为 {name} 指定一个插件来源。")
        require(all(row.get(k) is None or isinstance(row[k], str) for k in ("repo", "local", "ref")),
                f"{name} 的插件来源格式无效。")
        require(not row.get("ref") or (not row.get("local") and releases.SHA.fullmatch(row["ref"])),
                f"{name} 需要完整的仓库提交号，本地来源请留空。")
        nodes, options = row.get("nodes") or [], row.get("options") or []
        require(isinstance(nodes, list) and all(isinstance(n, str) for n in nodes), f"{name} 的节点格式无效。")
        require(isinstance(options, list) and all(isinstance(o, dict) and
                all(isinstance(o.get(k), str) for k in ("type", "field", "value")) for o in options),
                f"{name} 的选项格式无效。")
        require(nodes or options or row.get("canvas") is True, f"没有可核对的节点 · {name}")


def _source_key(row):
    if row.get("local"):
        return Path(row["local"])
    return releases.repository(row["repo"]).casefold(), row.get("ref") or ""


def _batch(folder, prev, request):
    """Bind every selected file, but acquire and solve each selected plugin only once."""
    inputs = request["workflows"]
    require(isinstance(inputs, list) and 0 < len(inputs) <= 1000 and request.get("workflow") is None
            and request.get("choices") is None, "请选择 1 至 1000 份工作流，不能混用单文件与批量预览。")
    targets, merged = {}, {}
    total = 0
    for doc in inputs:
        total += workflow(folder, doc).stat().st_size
        require(total <= 128 * 1024**2, "工作流总量超过 128 MiB。")
        key = doc["file"].casefold()
        require(key not in targets, "重复选择了同一份工作流。")
        targets[key] = target = dict(file=doc["file"], digest=doc["digest"])
        rows = doc.get("choices")
        if rows == []:
            continue
        _selection(rows, prev)
        for row in rows:
            name = row["component"]
            entry = merged.setdefault(name.casefold(), dict(row, nodes=set(), options={}, files=[]))
            require(len(merged) <= 40, "合并后超过 40 个插件，请分批安装。")
            if entry["files"]:
                require(_source_key(row) == _source_key(entry),
                        f"{name} 的来源或版本不一致，请核对 {entry['files'][0]['file']} 和 {doc['file']}。")
            entry["files"].append(target)
            entry["nodes"].update(row.get("nodes") or [])
            for opt in row.get("options") or []:
                entry["options"][opt["type"], opt["field"], opt["value"]] = opt
            entry["canvas"] = entry.get("canvas") is True or row.get("canvas") is True
    require(merged, "所选工作流没有勾选需要补齐的插件。")
    return list(targets.values()), [dict(r, nodes=sorted(r["nodes"]), options=list(r["options"].values()))
                                    for r in merged.values()]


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


def _opencv_conflicts(installed, requirements, wheels):
    # PyPI treats these as independent projects, but all four install into cv2/.
    providers = {"opencv-python", "opencv-python-headless", "opencv-contrib-python", "opencv-contrib-python-headless"}
    found = providers & (installed.keys() | requirements.keys() | wheels.keys())
    if len(found) < 2:
        return []
    details = []
    for key in sorted(found):
        owners = sorted({name for name, _ in requirements.get(key, [])})
        if key in installed:
            owners.insert(0, "已安装 " + installed[key])
        details.append(f"{key}（{'、'.join(owners) or '间接依赖'}）")
    return ["OpenCV 发行包冲突，共用 cv2 模块。" + "、".join(details) +
            "。请分开安装到不同工作区，或选择要求相同发行包的插件版本。"]


def _capture(item):
    return {key: item.get(key) for key in ("locked", "protected", "bindings")}


def review(store, data, request):
    item, prev, group, folder = updates.current(store, data, request)
    if request.get("workflows") is not None:
        targets, choices = _batch(folder, prev, request)
        binding = dict(workflows=targets)
    else:
        target, choices = request.get("workflow"), request.get("choices")
        workflow(folder, target)
        _selection(choices, prev)
        targets, binding = [target], dict(workflow=target)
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
            if "workflows" in binding:
                records[-1]["files"] = row["files"]
    wheels = {}
    issues = _conflicts(installed, requirements) + _opencv_conflicts(installed, requirements, wheels)
    if not issues:
        py = ws.verify_layer(store, "python", group["pythonId"]) / "python.exe"
        deps = [req for users in requirements.values() for _, req in users]
        try:
            # Keep private packages pinned too. Replacing any existing dependency is a separate action.
            wheels = sources.resolve(store, group["python"], py, deps, installed, installed, False,
                                     catalog=data, runtime=group)
            issues.extend(_opencv_conflicts(installed, requirements, wheels))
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
        issues.append("空间不足，无法准备插件和私有包。")
    for target in targets:
        workflow(folder, target)
    plan = dict(kind="trial", workspace=item["id"], expected=prev["id"], manifest=prev["manifest"],
                choices=records, wheels=wheels, metadata=_capture(item), required=required, **binding)
    return dict(id=updates.save_plan(store, plan) if not issues else "", plugins=plugins, packages=packages,
                warnings=warnings, issues=issues, downloadBytes=download, required=required)


def install(store, folder, original, destination, group, prev, request):
    trial = request["action"] == "trial"
    plan = updates.load_plan(store, original, prev, request, "trial")
    require(not trial or "workflow" in plan, "批量补齐不启动服务。需要启动验证时请返回单文件检查。")
    targets = plan.get("workflows") or [plan["workflow"]]
    require(plan["manifest"] == prev["manifest"] and plan["metadata"] == _capture(original),
            "插件锁定、保护或仓库关联发生变化，请重新预览。")
    source = store / "versions" / prev["id"]
    before = snapshots.preference_state(source)
    require(before is not None, "无法核对工作流目录。")
    for target in targets:
        workflow(source, target)
    require(plan["required"] <= shutil.disk_usage(store).free, "当前磁盘空间不足，请清理后重试。")
    bootstrap.session.status("核验共享环境", group["torch"])
    shared = ws.paths(store, group)
    rev = ws.duplicate(store, folder, group, prev, trial_layers=shared)
    for target in targets:
        workflow(folder, target)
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
            files = row.get("files") or [dict(file=targets[0]["file"], digest=targets[0]["digest"])]
            origins[name] = dict(**files[0], files=files, source=pin["digest"],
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
