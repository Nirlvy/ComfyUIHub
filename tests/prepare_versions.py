"""Create isolated test workspaces from shared runtime layers, without copying user data."""
from pathlib import Path
import argparse
import json
import shutil
import sqlite3
import sys

root = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(root / "src/Backend"))
import bootstrap
from workspace import action, DATA_NAME, checked

bootstrap.TOOLS = root / "build/publish/ComfyUI-Hub/app/runtime"
parser = argparse.ArgumentParser()
parser.add_argument("--gpu-workflows", action="store_true", help="prepare a separate CUDA workflow test library")
gpu = parser.parse_args().gpu_workflows
source = checked(root / ("本机试用/GPU" if gpu else "测试样本/CPU-多工作区"))
parent = root / "build/checks" / ("工作流验收" if gpu else "工作区验收")
data = action(dict(action="list", parent=str(source)))
torch = "2.9.1+cu130" if gpu else "2.9.1+cpu"
g = next(g for g in data["groups"] if not g["plan"]["plugins"] and g["torch"] == torch)
g["name"] = "日常创作"
parent.mkdir(parents=True)
checked(parent)
store = parent / DATA_NAME
store.mkdir()
for name, key in [("python", "pythonId"), ("torch", "torchId"), ("common", "commonId"), ("groups", "id")]:
    rel = Path(name) / g[key]
    shutil.copytree(checked(source / DATA_NAME / rel), store / rel)
db = sqlite3.connect(store / "catalog.sqlite")
with db:
    db.execute("CREATE TABLE catalog(id INTEGER PRIMARY KEY, body TEXT NOT NULL)")
    db.execute("INSERT INTO catalog VALUES(1,?)", (json.dumps(dict(groups=[g], workspaces=[])),))
db.close()
for name, plugins in [("图片创作", ["ComfyUI-Custom-Scripts"]), ("稳定环境", [])]:
    result = action(dict(parent=str(parent), action="create", group=g["id"], name=name, plan=dict(plugins=plugins)))
    print("Created", name, result["workspaces"][-1]["current"], flush=True)
