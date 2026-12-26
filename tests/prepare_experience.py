"""One-use offline CPU library. Copy only the test runtime and clean template, never a workspace."""
from pathlib import Path
import json
import sqlite3
import sys
import shutil

root = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(root / "src/Backend"))
import catalog
from workspace import action, checked, DATA_NAME

mode = sys.argv[1:] or ["local-experience"]
if mode not in (["local-experience"], ["home-resume"], ["home-review"], ["install-test"], ["install-review"], ["workflow-deps"]):
    raise SystemExit("Expected local-experience, home-resume, home-review, install-test, install-review or workflow-deps")
parent = root / "build/checks" / mode[0]
source = checked((root / "测试样本/CPU-多工作区" if mode == ["local-experience"] else
                  root / "build/checks/local-experience") / DATA_NAME)
uri = (source / "catalog.sqlite").as_uri() + "?mode=ro&immutable=1"
db = sqlite3.connect(uri, uri=True)
try:
    raw = json.loads(db.execute("SELECT body FROM catalog WHERE id=1").fetchone()[0])
    group = next(g for g in catalog.expand(raw)["groups"] if not g["plan"]["plugins"]
                 and not g.get("addonsId") and g["torch"] == "2.9.1+cpu")
finally:
    db.close()
group["name"] = "离线 CPU"
parent.mkdir(parents=True, exist_ok=False)
store = checked(parent) / DATA_NAME
store.mkdir()
for layer, field in (("python", "pythonId"), ("torch", "torchId"), ("common", "commonId"), ("groups", "id")):
    part = Path(layer) / group[field]
    if not (source / part).is_relative_to(source / layer) or not group[field].isalnum():
        raise ValueError("Unexpected fixture path")
    shutil.copytree(checked(source / part), store / part, symlinks=True)
db = sqlite3.connect(store / "catalog.sqlite")
try:
    with db:
        db.execute("CREATE TABLE catalog(id INTEGER PRIMARY KEY, body TEXT NOT NULL)")
        db.execute("INSERT INTO catalog VALUES(1,?)", (json.dumps(catalog.compact(dict(groups=[group], workspaces=[]))),))
finally:
    db.close()
if mode[0].startswith("install-"):
    print("Ready for offline installation · no workspaces", group["python"], group["torch"])
    sys.exit(0)
for title in ["日常创作", "离线测试"]:
    result = action(dict(parent=str(parent), action="create", group=group["id"], name=title, plan={}))
    assert set(result["workspaces"][-1]["versions"][0]["sources"]) == {"ComfyUI"}
    if mode == ["home-review"] and title == "日常创作":
        revision = result["workspaces"][-1]["current"]
        folder = checked(store / "versions" / revision / "ComfyUI") / "user/default/workflows"
        shutil.copytree(root / "tests/fixtures/resume", folder, dirs_exist_ok=True)
    print(title, group["python"], group["torch"], flush=True)
