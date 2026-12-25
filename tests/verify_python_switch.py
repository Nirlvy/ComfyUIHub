"""Cross-Python CPU acceptance after verify_versions.py. Only uses the dedicated local fixture."""
from pathlib import Path
import subprocess
import sys

root = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(root / "src/Backend"))
import bootstrap
import workspace as ws

bootstrap.TOOLS = root / "build/publish/ComfyUI-Hub/app/runtime"
parent = ws.checked(root / "build/checks/工作区验收")
ws.checked(parent / ws.DATA_NAME)
target, trial = "Python 3.12 独立验收", "跨 Python 验收"


def execute(action, w=None, **kwargs):
    if w:
        kwargs.update(workspace=w["id"], expected=w["current"])
    return ws.action(dict(action=action, parent=str(parent), **kwargs))


def space(name):
    return next(w for w in data["workspaces"] if w["name"] == name)


def active(item):
    revision = ws.find(item["versions"], item["current"])
    return revision, ws.find(data["groups"], revision["group"])


def inspect_interpreter(revision, expected):
    folder = ws.checked(Path(revision["path"]))
    assert folder.parent == parent / ws.DATA_NAME / "versions"
    result = subprocess.check_output([folder / "venv/Scripts/python.exe", "-I", "-B", "-c",
        "import sys, torch, gguf;print(sys.version.split()[0], torch.__version__)"],
        cwd=folder, env=ws.child_env(folder), timeout=120, encoding="utf8")
    assert result.strip() == expected + " 2.9.1+cpu", result


data = execute("list")
base = space("图片创作")
control = space("稳定环境")
v, g = active(base)
assert g["python"] == "3.13.17" and g["torch"] == "2.9.1+cpu"
assert v["sources"]["ComfyUI"]["label"] == "v0.49.0" and "ComfyUI-GGUF" in v["sources"]
if not any(w["name"] == target for w in data["workspaces"]):
    data = execute("install", name=target, template="clean", python="3.12.10", torch="2.9.1", device="cpu")
baseline = space(target)
_, runtime = active(baseline)
assert runtime["python"] == "3.12.10" and runtime["source"] == "ComfyUI 0.41.0"
if not any(w["name"] == trial for w in data["workspaces"]):
    data = execute("clone", base, name=trial)
item = space(trial)
original = item["versions"][-1]
assert original["sources"] == v["sources"] and original["group"] == g["id"]
if active(item)[1]["python"] != "3.12.10":
    assert item["current"] == original["id"]
    data = execute("switch", item, group=runtime["id"])
item = space(trial)
changed, group = active(item)
assert changed["sources"] == original["sources"] and changed["group"] != runtime["id"]
assert group["python"] == "3.12.10" and group["source"] == "ComfyUI 0.49.0"
assert [space(w["name"]) for w in (base, control, baseline)] == [base, control, baseline]
inspect_interpreter(changed, group["python"])
print("PASS kept the selected ComfyUI and plugin revisions while switching to Python 3.12", flush=True)
data = execute("rollback", item, version=original["id"])
restored, restored_group = active(space(trial))
assert restored == original and restored_group == g
inspect_interpreter(restored, g["python"])
assert [space(w["name"]) for w in (base, control, baseline)] == [base, control, baseline]
print("PASS restored Python 3.13, three control workspaces unchanged", flush=True)
