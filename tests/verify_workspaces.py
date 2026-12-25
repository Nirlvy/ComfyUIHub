"""Usage: verify_workspaces.py Hub.exe [--groups-only].

Uses only the dedicated build/checks/依赖升降级 fixture and a verified local GGUF wheel.
"""
import hashlib
import json
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

root = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(root / "src/Backend"))
from workspace import manifest, child_env, fingerprint, tree, DATA_NAME

exe = Path(sys.argv[1]).resolve(strict=True)
parent = root / "build/checks/依赖升降级"
parent.mkdir(exist_ok=True, parents=True)
assert parent.resolve() == parent
store = parent / DATA_NAME
wheel = root / "测试样本/离线安装包/gguf-0.19.0-py3-none-any.whl"


def request(action, reject=None, **details):
    payload = dict(action=action, parent=str(parent), **details)
    response = subprocess.run([exe, "--workspace"], input=json.dumps(payload).encode(),
                              capture_output=True, timeout=1200)
    error = response.stderr.decode("utf8", errors="replace")
    if reject:
        assert response.returncode and reject in error, (reject, response.returncode, error)
        print("Rejected", action, error.strip(), flush=True)
        return
    if response.returncode:
        raise RuntimeError(error)
    return json.loads(response.stdout)


def current(data, name):
    space = next(w for w in data["workspaces"] if w["name"] == name)
    active = next(r for r in space["versions"] if r["id"] == space["current"])
    return space, active


def observe(rev, serve=False):
    folder = Path(rev["path"])
    script = """import torch,sys,gguf,importlib.metadata as m,json
print(json.dumps([sys.prefix,sys.base_prefix,torch.__file__,torch.__version__,gguf.__file__,m.version('gguf')]))
"""
    py = folder / "venv/Scripts/python.exe"
    env = child_env(folder)
    env["PYTHONUTF8"] = "1"
    data = json.loads(subprocess.check_output([py, "-I", "-B", "-X", "utf8", "-c", script], cwd=folder, env=env))
    assert Path(data[0]) == folder / "venv" and Path(data[4]).is_relative_to(folder / "venv")
    assert data[5] == rev["packages"]["gguf"]
    if serve:
        script = """import runpy,sys
from pathlib import Path
fn=runpy.run_path(sys.argv[1])["probe_server"]
fn.__globals__.update(BASE=Path.cwd(),CORE=Path.cwd()/"ComfyUI")
fn(True)
"""
        subprocess.run([py, "-I", "-B", "-X", "utf8", "-c", script, root / "tests/probe_copy.py"],
                       cwd=folder, env=env, timeout=160, check=True)
    return data


parent.mkdir(exist_ok=True)
data = request("list")
if not data["groups"]:
    data = request("install", device="cpu", name="本地创作", plan=dict(plugins=["ComfyUI-GGUF"], extra=[], includeResources=True))
group = data["groups"][0]
assert group["name"] == "本地创作" and "packaging" in group["packages"]
for name in ("A", "B"):
    if not any(w["name"] == name for w in data["workspaces"]):
        data = request("create", group=group["id"], name=name,
                       plan=dict(plugins=["ComfyUI-GGUF"], extra=[], includeResources=True))
a, before = current(data, "A")
b, control = current(data, "B")
assert before["packages"]["gguf"] == control["packages"]["gguf"] == "0.17.1"
base = observe(before)
second = observe(control)
assert base[1:4] == second[1:4] and base[0] != second[0] and base[4] != second[4]
assert manifest(Path(control["path"]))[0] == control["manifest"]
print("Shared base and torch; separate site-packages:", base, second, flush=True)
first = dict(workspace=a["id"], expected=before["id"])
request("rollback", reject="记录不存在", version=control["id"], **first)
with tempfile.TemporaryDirectory(dir=parent) as temp:
    common = Path(temp) / "packaging-26.4-py3-none-any.whl"
    shutil.copyfile(root / ".tools/packaging.whl", common)
    request("upgrade", reject="只可更新当前工作区的私有包", wheel=str(common), **first)
assert current(request("list"), "A")[0] == a
if "--groups-only" in sys.argv:
    group2 = next((g for g in data["groups"] if g["name"] == "GGUF 生图"), None)
    if not group2:
        group2 = request("install", device="cpu", name="GGUF 生图", share=True,
                         plan=dict(plugins=["ComfyUI-GGUF"], extra=[], includeResources=True))["groups"][-1]
    for kind in ("python", "torch"):
        assert group[kind + "Id"] == group2[kind + "Id"]
        assert len(list((store / kind).iterdir())) == 1
    assert group2["commonId"] == group["commonId"] and group2["addonsId"]
    assert group2["sharedBytes"] == group["sharedBytes"] + group2["addonsBytes"]
    print("Shared base, extra group bytes", group2["addonsBytes"], flush=True)
    clean = request("list")
    if not any(w["name"] == "仅本体" for w in clean["workspaces"]):
        clean = request("create", group=group["id"], name="仅本体")
    bare = current(clean, "仅本体")[1]
    assert bare["packages"] == {} and not list((Path(bare["path"]) / "ComfyUI/custom_nodes").iterdir())
    assert current(clean, "A")[0] == a and current(clean, "B")[0] == b
    print("Core-only install has no extra packages or plugins", flush=True)
    switched = request("switch", group=group2["id"], **first)
    _, other = current(switched, "A")
    assert other["group"] == group2["id"] and other["packages"] == {}
    assert current(switched, "B")[0] == b and observe(control) == second
    assert not list((Path(other["path"]) / "venv/Lib/site-packages").glob("*.dist-info"))
    folder = Path(other["path"])
    path = subprocess.check_output([folder / "venv/Scripts/python.exe", "-I", "-B", "-X", "utf8", "-c",
                                    "import gguf; print(gguf.__file__)"], cwd=folder, env=child_env(folder))
    assert Path(path.decode("utf8").strip()).is_relative_to(store / "addons" / group2["addonsId"])
    final = request("rollback", workspace=a["id"], expected=other["id"], version=before["id"])
    assert current(final, "B")[0] == b and current(final, "A")[1] == before
    assert manifest(Path(control["path"]))[0] == control["manifest"] and observe(before) == base
    print("PASS shared Python/Torch across groups, A switched to zero private packages then restored, B unchanged")
    sys.exit()

assert hashlib.sha256(wheel.read_bytes()).hexdigest() == "70bcd10edfe697fb2dad6e40af2234b9d8ece9a41a99761405121ebda1c3c1cd"
next_data = request("upgrade", wheel=str(wheel), **first)
changed, active = current(next_data, "A")
assert active["id"] != before["id"] and active["packages"]["gguf"] == "0.19.0"
assert current(next_data, "B")[0] == b
request("upgrade", reject="工作区版本已变化", wheel=str(wheel), **first)
print("A 0.19.0 and B 0.17.1; stale request rejected", flush=True)
assert observe(active, True)[1:4] == base[1:4]
assert observe(control, True) == second
with tempfile.TemporaryDirectory(dir=Path(before["path"]) / "venv") as change:
    (Path(change) / "detected.test").write_bytes(b"outside change")
    request("rollback", workspace=a["id"], expected=active["id"], version=before["id"],
            reject="版本文件被修改")
    assert current(request("list"), "A")[1] == active
final = request("rollback", workspace=a["id"], expected=active["id"], version=before["id"])
assert current(final, "A")[1] == before
assert observe(before, True) == base
assert current(final, "B")[0] == b and observe(control) == second
for rev in (before, control):
    assert manifest(Path(rev["path"]))[0] == rev["manifest"]
for kind in ["python","torch","common"]:
    identity = data["groups"][0][kind + "Id"]
    assert fingerprint(tree(store / kind / identity))[0] == identity
print("PASS rollback A 0.17.1, B path/version/files identical, all shared digests unchanged")
