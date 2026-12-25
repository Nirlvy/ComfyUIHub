"""Storage model for the desktop catalog. Keep selectable cores out of workspace declarations."""
from copy import deepcopy
import json
from pathlib import Path
import re

import releases
from releases import CORE, require

ID = re.compile(r"[0-9a-f]{32}")
FORMAT = 7


def index(rows, label):
    result = {}
    for row in rows:
        key = row["id"]
        require(isinstance(key, str) and ID.fullmatch(key) and key not in result,
                label + "编号重复或损坏，请检查本机管理库。")
        result[key] = row
    return result


def register(data, pin):
    require(pin["repo"] == releases.pin(CORE)["repo"] and releases.DIGEST.fullmatch(pin["digest"]),
            "本体来源标识异常")
    existing = data.setdefault("cores", {})
    for key, other in existing.items():
        if other["label"] == pin["label"]:
            require(other == pin and key == pin["digest"], "同版本本体内容不同，已保留原有版本。")
    existing[pin["digest"]] = pin
    return pin["digest"]


def select(work, combination):
    """Remember the last-used core for each revision, including after offline reuse."""
    versions = work["versions"]
    identity = combination.get("revisionId", combination["id"])
    first = next(i for i, v in enumerate(versions) if v.get("revisionId", v["id"]) == identity)
    if versions[first]["id"] != combination["id"]:
        versions.remove(combination)
        versions.insert(first, combination)
    work["current"] = combination["id"]


def expand(raw):
    """Return the execution view. Id/path/expected address one physical, verified combination."""
    if "format" not in raw:
        return raw
    require(raw["format"] == FORMAT, "管理库格式与此版本不兼容，请先核对软件版本。")
    data = dict(raw)
    data.pop("format")
    combos = data.pop("combinations")
    choices = data.pop("selected")
    for group in data["groups"]:
        pin = data["cores"][group.pop("coreId")]
        if pin != releases.pin(CORE):
            group["corePin"] = pin
    groups = index(data["groups"], "运行环境")
    for work in data["workspaces"]:
        declarations = index(work.pop("revisions"), "工作区版本")
        active = choices[work["id"]]
        require(combos[active]["revisionId"] == work["current"], "运行组合与当前版本不一致")
        work["current"] = active
        work["versions"] = []
        for identity in work.pop("history"):
            combo = combos[identity]
            rev = declarations[combo["revisionId"]]
            require(combo["workspace"] == work["id"], "运行组合归属异常")
            runtime = groups[combo["group"]]
            require(all(rev[k] == runtime[k] for k in ("pythonId", "torchId")),
                    "运行组合和工作区的 Python 或 PyTorch 不一致。")
            source = data["cores"][combo["coreId"]]
            view = {k: v for k, v in combo.items() if k not in ("workspace", "coreId")}
            if view["revisionId"] == identity:
                del view["revisionId"]
            view.update(id=identity, plan=rev["plan"], sources={CORE: source, **rev["plugins"]})
            if rev.get("requested"):
                view["requested"] = rev["requested"]
            work["versions"].append(view)
    return data


def normalize(data):
    """Idempotent, in memory only. A read of a 0.6 library never migrates the database."""
    groups = index(data["groups"], "运行环境")
    index(data["workspaces"], "工作区")
    seen = set()
    for group in groups.values():
        register(data, group.get("corePin") or releases.pin(CORE))
    for w in data["workspaces"]:
        versions = index(w["versions"], "运行组合")
        require(w["current"] in versions and not seen.intersection(versions), "工作区的当前版本缺失或重复。")
        seen.update(versions)
        for v in versions.values():
            require(v["group"] in groups, "找不到工作区引用的运行环境。请检查本机管理库。")
            group = groups[v["group"]]
            v["sources"] = releases.defaults(group, v)
            require(v["sources"][CORE] == (group.get("corePin") or releases.pin(CORE)), "工作区与运行环境的本体不一致。")
        for s in w.get("snapshots", []):
            require(s["revision"] in versions, "快照引用的运行组合缺失。")
    return data


def compact(data):
    """Normalize once per commit. Several core selections can refer to the same workspace revision."""
    data = deepcopy(normalize(data))
    data.update(format=FORMAT, combinations={}, selected={})
    groups = index(data["groups"], "运行环境")
    for group in groups.values():
        group["coreId"] = register(data, group.pop("corePin", None) or releases.pin(CORE))
    for work in data["workspaces"]:
        history, revisions = [], {}
        for combo in work.pop("versions"):
            identity = combo.pop("id")
            logical = combo.setdefault("revisionId", identity)
            group = groups[combo["group"]]
            pins = combo.pop("sources")
            core_id = register(data, pins.pop(CORE))
            declaration = dict(id=logical, plan=combo.pop("plan"), plugins=pins,
                               pythonId=group["pythonId"], torchId=group["torchId"])
            manual = combo.pop("requested", {})
            if manual:
                declaration["requested"] = manual
            require(revisions.setdefault(logical, declaration) == declaration, "不同运行组合的工作区声明不一致")
            combo.update(workspace=work["id"], coreId=core_id)
            data["combinations"][identity] = combo
            history.append(identity)
        data["selected"][work["id"]] = work["current"]
        work.update(current=data["combinations"][work["current"]]["revisionId"],
                    revisions=list(revisions.values()), history=history)
    return data


def read(conn):
    row = conn.execute("SELECT body FROM catalog WHERE id=1").fetchone()
    if not row:
        return dict(groups=[], workspaces=[])
    try:
        return normalize(expand(json.loads(row[0])))
    except (KeyError, TypeError, AttributeError, json.JSONDecodeError) as exc:
        raise ValueError("管理库记录不完整，请检查本机 catalog.sqlite 或使用备份。") from exc


def merge(base, edited, latest):
    """Merge independent writers. Never overwrite an earlier commit with an old full catalog."""
    for key in ("groups", "workspaces"):
        before = index(base[key], key)
        now = index(latest[key], key)
        for item in edited[key]:
            identity = item["id"]
            if before.get(identity) == item:
                continue
            require(now.get(identity) == before.get(identity), "工作区已被其他窗口修改，请刷新后重试。")
            if key == "workspaces":
                require(not any(v["name"].casefold() == item["name"].casefold() and k != identity
                                for k, v in now.items()), "工作区名称已使用")
            if identity in now:
                now[identity].clear()
                now[identity].update(item)
            else:
                latest[key].append(item)
    for source in edited.get("cores", {}).values():
        register(latest, source)
    for section in ("wheels", "pluginArchives", "wheelGraphs"):
        for key in base.get(section, {}).keys() - edited.get(section, {}).keys():
            require(latest.get(section, {}).get(key) == base[section][key], "仓库记录有变化，请刷新后重试。")
            del latest[section][key]
        for key, meta in edited.get(section, {}).items():
            if base.get(section, {}).get(key) != meta:
                latest.setdefault(section, {})[key] = meta
    return latest


def commit(conn, store, base, edited, hydrate, job):
    """Only the compare, merge and single-row write hold a SQLite writer lock."""
    conn.execute("BEGIN IMMEDIATE")
    try:
        row = conn.execute("SELECT body FROM catalog WHERE id=1").fetchone()
        if row and "format" not in json.loads(row[0]):
            # A small catalog backup is enough. The migration leaves existing version trees untouched.
            backup = store / "catalog.before-0.7.json"
            if not backup.exists():
                from tempfile import NamedTemporaryFile
                with NamedTemporaryFile(dir=store, delete=False) as handle:
                    handle.write(row[0].encode("utf-8"))
                Path(handle.name).rename(backup)
        latest = hydrate(read(conn))
        if job:
            require(job not in latest.get("receipts", []), "此任务已由其他窗口完成，请刷新。")
            latest["receipts"] = [job, *latest.get("receipts", [])[:499]]
        result = merge(base, edited, latest)
        body = json.dumps(compact(result), ensure_ascii=False, separators=(",", ":"))
        conn.execute("INSERT OR REPLACE INTO catalog VALUES (1,?)", (body,))
        conn.commit()
        return result
    except BaseException:
        conn.rollback()
        raise
