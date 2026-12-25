"""Opt-in MiniMax H3 test. Stage trusted local plugin copies only in the disposable GPU library."""
import argparse
from pathlib import Path
import sys

root = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(root / "src/Backend"))
import bootstrap
import workspace as ws

parser = argparse.ArgumentParser()
parser.add_argument("plugins", type=Path, help="reviewed local custom_nodes directory")
args = parser.parse_args()
bootstrap.TOOLS = root / "build/publish/ComfyUI-Hub/app/runtime"
parent = ws.checked(root / "build/checks/工作流验收")
plugins = ws.checked(args.plugins)
store = parent / ws.DATA_NAME
expected = {
    "ComfyUI-PerfectVideoResolution": "huchukato/ComfyUI-PerfectVideoResolution",
    "ComfyUI-Pixaroma": "pixaroma/ComfyUI-Pixaroma",
    "rgthree-comfy": "rgthree/rgthree-comfy",
    "ComfyUI-QwenVL-Mod": "huchukato/ComfyUI-QwenVL-Mod",
    "RES4LYF": "ClownsharkBatwing/RES4LYF",
}


def run(action, space=None, **kw):
    if space is not None:
        kw.update(workspace=space["id"], expected=space["current"])
    return ws.action(dict(action=action, parent=str(parent), **kw))


def current(space):
    return ws.find(space["versions"], space["current"])


data = run("list")
baseline = next(w for w in data["workspaces"] if w["name"] == "图片创作")
control = next(w for w in data["workspaces"] if w["name"] == "稳定环境")
previous = [baseline, control]
assert ws.find(data["groups"], current(baseline)["group"])["device"] == "cu130"
dest = "节点补齐验收"
sample = next((w for w in data["workspaces"] if w["name"] == dest), None)
if sample is None:
    sample = run("clone", baseline, name=dest)["workspaces"][-1]
assert sample["id"] not in {w["id"] for w in previous}
assert current(sample)["group"] == current(baseline)["group"]
for name, repo in expected.items():
    local = ws.checked(plugins / name)
    if name in current(sample)["sources"]:
        print("Already staged", name, flush=True)
        continue
    before = current(sample)
    plan = run("review", sample, component=name, local=str(local))["result"]["review"]
    assert plan["component"] == name and plan["suggestion"] == repo and not plan["original"]
    print("Reviewed", name, plan["packages"], plan["downloadBytes"], flush=True)
    result = run("change", sample, review=plan["id"])
    sample = ws.find(result["workspaces"], sample["id"])
    assert sample["snapshots"][0]["revision"] == before["id"] and sample["current"] != before["id"]
    assert current(sample)["sources"][name] == plan["source"]
    assert [ws.find(result["workspaces"], w["id"]) for w in previous] == previous
    print("Added", name, "private packages", len(current(sample)["packages"]), flush=True)
before = (store / "catalog.sqlite").read_bytes()
run("verify", sample)
assert (store / "catalog.sqlite").read_bytes() == before
all_plugins = set(current(sample)["sources"])
assert all_plugins == set(current(baseline)["sources"]) | set(expected)
assert {"accelerate", "bitsandbytes", "opencv-python", "matplotlib", "pywavelets"} <= current(sample)["packages"].keys()
inventory = ws.managed_inventory(Path(current(sample)["path"])).analyze()
cv2 = [r for r in inventory["packages"] if r["name"] == "opencv-python"]
assert len(cv2) == 1 and {"ComfyUI-QwenVL-Mod", "RES4LYF"}.issubset(cv2[0]["owners"])
assert not [r for r in inventory["packages"] if r["status"] == "版本冲突"]
print("PASS", len(sample["snapshots"]), "snapshots", sorted(current(sample)["packages"]),
      "one opencv-python for", cv2[0]["owners"], flush=True)
