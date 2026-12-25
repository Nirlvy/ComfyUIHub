"""Real Windows CPU acceptance after prepare_versions.py. Uses two new, independent workspaces."""
import argparse
import json
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile
import time

root = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(root / "src/Backend"))
import bootstrap
import workspace as ws

cli = argparse.ArgumentParser()
cli.add_argument("--prefix", default="包管理")
cli.add_argument("--offline", action="store_true", help="requires the package versions from a previous pass")
options = cli.parse_args()
bootstrap.TOOLS = root / "build/publish/ComfyUI-Hub/app/runtime"
parent = ws.checked(root / "build/checks/工作区验收")
store = ws.checked(parent / ws.DATA_NAME)
offline = dict(mode="official", proxy="http://127.0.0.1:1")
a, b = options.prefix + " A", options.prefix + " B"
plugin = "Hub-Offline-Example"


def run(action, title=None, **args):
    if title:
        current = space(title)
        args.update(workspace=current["id"], expected=current["current"])
    if options.offline:
        args["network"] = offline
    return ws.action(dict(action=action, parent=str(parent), **args))


def space(title):
    return next(w for w in run("list")["workspaces"] if w["name"] == title)


def active(workspace):
    return ws.find(workspace["versions"], workspace["current"])


def actual(title, module):
    folder = Path(active(space(title))["path"])
    return subprocess.check_output([folder / "venv/Scripts/python.exe", "-I", "-B", "-c",
        "import " + module + ";print(" + module + ".__version__)"], env=ws.child_env(folder),
        cwd=folder, encoding="utf8", timeout=90).strip()


def reject(text, *args, **kwargs):
    try:
        run(*args, **kwargs)
    except ValueError as exc:
        assert text in str(exc), str(exc)
    else:
        raise AssertionError("Expected rejection " + text)


def install(title, spec, local=False, store_only=False, remove=False):
    settings = dict(network=offline) if local else {}
    plan = run("package-review", title, name=spec, component="remove" if remove else None, **settings)["result"]["package"]
    if local or options.offline:
        assert plan["downloadBytes"] == 0
    before = space(title)
    run("package-add" if store_only else "package-apply", title, review=plan["id"], **settings)
    after = space(title)
    if store_only:
        assert before == after
    else:
        assert before["current"] != after["current"] and after["snapshots"][0]["revision"] == before["current"]
    print(title, spec, "bytes", plan["downloadBytes"], "stored" if store_only else "applied", flush=True)
    return plan


def items(name):
    return [r for r in run("resources")["result"]["repository"]["items"] if r["name"] == name]


control = space("稳定环境")
assert not {a, b}.intersection(w["name"] for w in run("list")["workspaces"]), "Choose a new --prefix"
assert actual("稳定环境", "colorama") == "0.4.6"
run("clone", "稳定环境", name=a)
run("clone", "稳定环境", name=b)
install(a, "humanize==4.12.0")
install(b, "humanize==4.12.0", local=True)
before_b = space(b)
install(a, "humanize==4.13.0")
assert [actual(t, "humanize") for t in (a, b)] == ["4.13.0", "4.12.0"]
assert space(b) == before_b
snapshot = space(a)["snapshots"][0]
plan = install(a, "colorama==0.4.5")
assert plan["shared"] and [actual(t, "colorama") for t in (a, b)] == ["0.4.5", "0.4.6"]
groups = run("list")["groups"]
g, h = [ws.find(groups, active(space(t))["group"]) for t in (a, b)]
assert g["pythonId"] == h["pythonId"] and g["torchId"] == h["torchId"] and g["commonId"] != h["commonId"]
colorama = {r["version"]: r for r in items("colorama")}
assert colorama["0.4.5"]["key"] == g["wheelIds"]["colorama"]
assert a in colorama["0.4.5"]["current"] and b not in colorama["0.4.5"]["current"]
assert b in colorama["0.4.6"]["current"]
check = run("snapshot-check", a, version=snapshot["id"])["result"]["snapshotCheck"]
assert not check["issues"]
run("restore", a, version=snapshot["id"], review=check["id"])
assert actual(a, "colorama") == "0.4.6" and actual(a, "humanize") == "4.12.0" and space(b) == before_b
assert active(space(a))["requested"] == {"humanize": "humanize==4.12.0"}
install(a, "humanize==4.11.0", store_only=True)
available = {r["version"]: r for r in items("humanize")}
assert {"4.11.0", "4.12.0", "4.13.0"} <= available.keys()
assert a in available["4.13.0"]["history"] and b in available["4.12.0"]["protected"]
# An unrelated install may still hold the shared maintenance lease. Require the
# second, reference-specific rejection once that install finishes.
deadline = time.monotonic() + 300
while True:
    try:
        run("prune", ref=available["4.13.0"]["key"])
    except ValueError as exc:
        if "有任务正在使用此仓库" in str(exc) and time.monotonic() < deadline:
            time.sleep(1)
            continue
        assert "引用" in str(exc), str(exc)
        break
    raise AssertionError("A historical reference was pruned")
before_a = space(a)
with tempfile.TemporaryDirectory(dir=parent) as tmp:
    original = Path(tmp) / plugin
    original.mkdir()
    keys = []
    for version in (1, 2):
        (original / "__init__.py").write_text(f"VERSION={version}\nNODE_CLASS_MAPPINGS={{}}\n# {before_b['id']}\n")
        (original / "requirements.txt").write_text("humanize==4.12.0\n")
        known = {r["key"] for r in items(plugin)}
        data = run("plugin-import", component=plugin, local=str(original))
        choices = [r["key"] for r in items(plugin) if r["key"] not in known]
        assert len(choices) == 1
        keys.append(choices[0])
        assert space(b) == before_b

for index, key in enumerate(keys, 1):
    proposal = run("review", b, component=plugin, artifact=key, network=offline)["result"]["review"]
    assert not proposal["downloadBytes"]
    run("change", b, review=proposal["id"], network=offline)
    v = active(space(b))
    if index == 1:
        first = v["id"]
    assert (Path(v["path"]) / "ComfyUI/custom_nodes" / plugin / "__init__.py").read_text().startswith(f"VERSION={index}")
    assert space(a) == before_a
    reject(plugin, "package-review", b, name="humanize==4.13.0", network=offline)
assert all(not r["removable"] for r in items(plugin) if r["key"] in keys)
run("rollback", b, version=first, network=offline)
assert space(b)["current"] == first and space(a) == before_a
reject("保留", "package-review", b, name="humanize", component="remove")
run("protect", b, component="package:humanize", locked=False)
removal = install(b, "humanize", local=True, remove=True)
assert removal["target"] == "4.12.0" and removal["owners"] == [plugin] and not removal["changes"]
assert not active(space(b)).get("requested") and actual(b, "humanize") == "4.12.0"
assert space(a) == before_a and space("稳定环境") == control
with sqlite3.connect((store / "catalog.sqlite").as_uri() + "?mode=ro", uri=True) as conn:
    raw = json.loads(conn.execute("select body from catalog").fetchone()[0])
    for title in (a, b):
        row = next(w for w in raw["workspaces"] if w["name"] == title)
        assert all("ComfyUI" not in rev["plugins"] and "coreId" not in rev for rev in row["revisions"])
print("PASS separate private and shared upgrades, exact restore, offline plugin rollback, protection and ownership")
