"""Exercise template and workspace copying only in the scratch library prepared by prepare_versions."""
import uuid
from pathlib import Path
import sys

root = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(root / "src/Backend"))
import bootstrap
import workspace as ws

bootstrap.TOOLS = root / "build/publish/ComfyUI-Hub/app/runtime"
parent = ws.checked(root / "build/checks/工作区验收")
tag = uuid.uuid4().hex[:6]


def run(op, **args):
    return ws.action(dict(parent=str(parent), action=op, **args))


def rejected(op, match, **args):
    try:
        run(op, **args)
    except ValueError as e:
        assert match in str(e), str(e)
    else:
        raise AssertionError("Expected rejection: " + match)


def current(item):
    return ws.find(item["versions"], item["current"])


data = run("list")
source = next(w for w in data["workspaces"] if w["name"] == "图片创作")
before = current(source)
control = next(w for w in data["workspaces"] if w["name"] == "稳定环境")
runtime = ws.find(data["groups"], current(control)["group"])
assert runtime["source"] == "ComfyUI " + bootstrap.CORE
settings = dict(device="cpu", python="3.13.17", torch="2.9.1")
rejected("install", "不能更改", name="无效", template="clean", plan=dict(plugins=["ComfyUI-GGUF"]), **settings)
rejected("install", "只允许复制", name="无效", template="common", share=True, **settings)
rejected("install", "内置模板", name="纯净工作区", template="clean", **settings)
rejected("lock", "编号", workspace="clean", expected="clean", component="ComfyUI", locked=True)
rejected("clone", "版本已变化", name="失效", workspace=source["id"], expected="old")
for template in ("clean", "common"):
    latest = run("install", name=("纯净副本 " if template == "clean" else "日常创作 ") + tag, template=template, **settings)
    item = latest["workspaces"][-1]
    v = current(item)
    assert v["group"] == runtime["id"] and len(latest["groups"]) == len(data["groups"])
    assert set(v["sources"]) == {"ComfyUI", *ws.TEMPLATES[template]}
    assert set(v["packages"]) == ({"gguf", "protobuf"} if template == "common" else set())
    assert current(ws.find(latest["workspaces"], source["id"]))["manifest"] == before["manifest"]
    print(template, v["packages"], "reused", v["group"], flush=True)

original = Path(v["path"])
flow = original / "ComfyUI/user/default/workflows/分组/复制验证.json"
flow.parent.mkdir(parents=True)
flow.write_text('{"nodes":[]}', encoding="utf8")
material = original / "ComfyUI/input/保留.png"
material.parent.mkdir()
material.write_bytes(b"placeholder")
opts = dict(workspace=item["id"], expected=v["id"])
run("lock", **opts, component="ComfyUI-GGUF", locked=True)
latest = run("clone", **opts, name="GGUF 试用 " + tag)
duplicate = latest["workspaces"][-1]
copied = current(duplicate)
assert duplicate["id"] != item["id"] and not duplicate.get("snapshots")
assert duplicate["locked"] == ["ComfyUI-GGUF"]
assert copied["manifest"] == v["manifest"] and copied["group"] == runtime["id"]
assert copied["packages"] == v["packages"] and copied["sources"] == v["sources"]
target = Path(copied["path"])
assert not (target / material.relative_to(original)).exists()
new_flow = target / flow.relative_to(original)
assert new_flow.read_bytes() == flow.read_bytes()
new_flow.write_bytes(b'{"nodes": [1]}')
assert new_flow.read_bytes() != flow.read_bytes()
plugin = Path("ComfyUI/custom_nodes/ComfyUI-GGUF/__init__.py")
assert not (original / plugin).samefile(target / plugin)
assert not ws.find(latest["workspaces"], item["id"]).get("snapshots")
print("PASS independent content, immutable templates, shared runtime, unchanged original")
