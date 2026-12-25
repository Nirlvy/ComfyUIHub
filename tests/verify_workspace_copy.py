"""Portable app regression. Only changes the disposable CPU test library."""
from pathlib import Path
import json
import subprocess
import uuid

root = Path(__file__).resolve().parents[1]
parent = root / "build/checks/工作区验收"
store = parent / "ComfyUI-HubData"
exe = root / "build/publish/ComfyUI-Hub/ComfyUI.Hub.exe"
assert parent.resolve(strict=True) == parent and store.resolve(strict=True) == store
wheel = root / "测试样本/离线安装包/gguf-0.19.0-py3-none-any.whl"


def run(op, *, reject=None, **args):
    raw = json.dumps(dict(action=op, parent=str(parent), **args)).encode()
    p = subprocess.run([exe, "--workspace"], input=raw, capture_output=True, timeout=240)
    if reject:
        assert p.returncode and reject in p.stderr.decode(), p.stderr.decode()
        return
    assert p.returncode == 0, p.stderr.decode()
    return json.loads(p.stdout)


def current(item):
    return next(v for v in item["versions"] if v["id"] == item["current"])


def select(data, identity):
    return next(w for w in data["workspaces"] if w["id"] == identity)


before = run("list")
control = next(w for w in before["workspaces"] if w["name"] == "稳定环境")
original = next(w for w in before["workspaces"] if w["name"].startswith("GGUF 试用 "))
revision = current(original)
assert revision["packages"]["gguf"] == "0.17.1" and wheel.is_file()
run("install", reject="不能更改", name="异常请求", template="clean", device="cpu", plan={"plugins": ["ComfyUI-GGUF"]})
run("clone", reject="版本已变化", name="错误副本", workspace=original["id"], expected="outdated")
tag = uuid.uuid4().hex[:6]
job = uuid.uuid4().hex
request = dict(workspace=original["id"], expected=original["current"], name="插件验证 " + tag, job=job)
data = run("clone", **request)
duplicate = data["workspaces"][-1]
ver = current(duplicate)
assert len(data["workspaces"]) == len(before["workspaces"]) + 1
assert ver["id"] != revision["id"] and ver["manifest"] == revision["manifest"]
assert ver["group"] == revision["group"] and ver["packages"] == revision["packages"]
assert run("clone", **request) == data, "replayed job"
assert select(data, original["id"]) == original and select(data, control["id"]) == control
print("PASS clone through the packaged app, shared layers, separate identity, idempotent task", flush=True)

args = dict(workspace=duplicate["id"], expected=ver["id"])
relative = Path("ComfyUI/user/default/workflows") / ("验收-" + tag + ".json")
file = Path(ver["path"]) / relative
file.parent.mkdir(parents=True, exist_ok=True)
file.write_bytes(b'{"nodes":[]}')
saved = run("snapshot", **args, name="换包前 " + tag)
snap = select(saved, duplicate["id"])["snapshots"][0]
assert snap["manual"] and snap["revision"] == ver["id"]
updated = run("upgrade", **args, wheel=str(wheel))
new = current(select(updated, duplicate["id"]))
assert new["packages"]["gguf"] == "0.19.0" and new["id"] != ver["id"]
assert select(updated, original["id"]) == original and select(updated, control["id"]) == control
print("PASS snapshot and local GGUF 0.17.1 -> 0.19.0, original unchanged", flush=True)

changed = Path(new["path"]) / relative
assert changed.read_bytes() == file.read_bytes()
changed.write_bytes(b'{"nodes":[1]}')
restored = run("restore", workspace=duplicate["id"], expected=new["id"], version=snap["id"])
after = current(select(restored, duplicate["id"]))
assert after["id"] not in (new["id"], ver["id"]) and after["packages"]["gguf"] == "0.17.1"
assert after["manifest"] == ver["manifest"] and (Path(after["path"]) / relative).read_bytes() == file.read_bytes()
assert changed.read_bytes() != file.read_bytes()
assert select(restored, original["id"]) == original and select(restored, control["id"]) == control
assert len(restored["groups"]) == len(before["groups"])
print("PASS restored original package and workflow in a new revision, previous edits and other workspaces preserved")
