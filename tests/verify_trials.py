"""Opt-in end-to-end batch test. Only use the five reviewed providers in a disposable GPU library."""
from pathlib import Path
import argparse
import json
import shutil
import sys

root = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(root / "src/Backend"))
import bootstrap
import sources
import workspace as ws

parser = argparse.ArgumentParser()
parser.add_argument("plugins", type=Path)
parser.add_argument("--reject", action="store_true", help="require a nonexistent node and verify rollback")
args = parser.parse_args()
bootstrap.TOOLS = root / "build/publish/ComfyUI-Hub/app/runtime"
parent = ws.checked(root / "build/checks/工作流验收")
store = parent / ws.DATA_NAME
plugins = ws.checked(args.plugins)
expected = {
    "ComfyUI-PerfectVideoResolution": ("huchukato/ComfyUI-PerfectVideoResolution", ["ComfyUI-PerfectVideoResolution"]),
    "ComfyUI-Pixaroma": ("pixaroma/ComfyUI-Pixaroma", ["PixaromaSaveVideo", "PixaromaSeed", "PixaromaGroupSwitch",
                                                      "PixaromaMonitor", "PixaromaRunTimer"]),
    "rgthree-comfy": ("rgthree/rgthree-comfy", []),
    "ComfyUI-QwenVL-Mod": ("huchukato/ComfyUI-QwenVL-Mod", ["QwenVL_Unified"]),
    "RES4LYF": ("ClownsharkBatwing/RES4LYF", []),
}
if args.reject:
    expected["ComfyUI-Pixaroma"][1].append("TEST_NO_SUCH_NODE")
option = dict(type="BasicScheduler", field="scheduler", value="beta57")
choices = [dict(component=name, local=str(ws.checked(plugins / name)), nodes=nodes, canvas=name == "rgthree-comfy",
                options=[option] if name == "RES4LYF" else []) for name, (repo, nodes) in expected.items()]
data = ws.action(dict(action="list", parent=str(parent)))
source = next(i for i in data["workspaces"] if i["name"] == "图片创作")
before = (store / "catalog.sqlite").read_bytes()
versions = set((store / "versions").iterdir())
folder = ws.checked(Path(ws.find(source["versions"], source["current"])["path"]))
assert folder.parent == store / "versions"
flows = folder / "ComfyUI/user/default/workflows"
flows.mkdir(parents=True, exist_ok=True)
for sample in ws.checked(parent / "待导入").glob("*.json"):
    file = flows / sample.name
    if not file.exists():
        shutil.copyfile(sample, file)
    assert sources.file_digest(file) == sources.file_digest(sample)
file = flows / "MiniMaxH3-T2VA-Qwen3.5.json"
target = dict(file=file.name, digest=sources.file_digest(file), options=[option],
              nodes=[n for _, nodes in expected.values() for n in nodes])


def run(action, **kw):
    return ws.action(dict(parent=str(parent), action=action, workspace=source["id"], expected=source["current"], **kw))


review = run("batch-review", choices=choices, workflow=target)["result"]["batch"]
assert not review["issues"] and review["id"], review["issues"]
print("Locked", [p["name"] for p in review["packages"] if p["added"]], review["downloadBytes"], flush=True)
assert all(p["suggestion"] == expected[p["component"]][0] for p in review["plugins"])
cv = next(p for p in review["packages"] if p["name"] == "opencv-python")
assert set(cv["owners"]) == {"ComfyUI-QwenVL-Mod", "RES4LYF"}
assert (store / "catalog.sqlite").read_bytes() == before
try:
    result = run("trial", name="验证失败验收" if args.reject else "节点补齐验收", review=review["id"])
except Exception as exc:
    assert (store / "catalog.sqlite").read_bytes() == before and set((store / "versions").iterdir()) == versions
    if not args.reject or "TEST_NO_SUCH_NODE" not in str(exc):
        raise
    print("PASS failed real startup registration left catalog and original versions intact", flush=True)
else:
    assert not args.reject
    new = result["workspaces"][-1]
    assert result["workspaces"][:-1] == data["workspaces"] and result["groups"] == data["groups"]
    assert len(new["versions"]) == 1 and len(new["protected"]) == 5
    v = new["versions"][0]
    assert {p["name"]: p["version"] for p in review["packages"] if p["added"]} == v["packages"]
    assert len(set((store / "versions").iterdir()) - versions) == 1
    assert not v["trial"]["missing"] and v["trial"]["extensions"] == 1 and v["trial"]["options"] == 1
    assert v["group"] == source["versions"][0]["group"]
    print("PASS one isolated workspace and one version", json.dumps(v["trial"], ensure_ascii=False), flush=True)
