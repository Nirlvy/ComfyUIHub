"""Live Windows release check. Only writes under build/checks/工作区验收, never an installed app directory.

Pass --prepare to install an empty dedicated Python 3.13 CPU library. The '图片创作'
workspace contains Custom Scripts and '稳定环境' is the untouched control.
Applies the selected upstream core release if needed. Public GitHub / PyPI access
may be required. The offline reuse check runs after the initial live test.
"""
import hashlib
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import uuid
import zipfile

root = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(root / "src/Backend"))
import bootstrap
import releases
import sources
import workspace as ws

exe = Path(sys.argv[1]).resolve(strict=True)
parent = root / "build/checks/工作区验收"
if "--prepare" in sys.argv:
    if parent.exists() or parent.resolve() != parent:
        raise RuntimeError("Refusing to prepare an existing or redirected test library")
    parent.mkdir(parents=True)
assert parent.resolve(strict=True) == parent
store = parent / ws.DATA_NAME
bootstrap.TOOLS = exe.parent / "app/runtime"
bootstrap.session = bootstrap.Downloads(store)
plugin = "ComfyUI-GGUF"
custom = "ComfyUI-Custom-Scripts"
old_commit = "9ecc3c48e7ec48ec6fee95de90197ae7aee6644e"
old_scripts = "6f5ed1fb597bda57b6b8fb059cf70ad14ed9521a"
new_tag = "v0.49.0"


def execute(action, reject=None, **details):
    proc = subprocess.run([exe, "--workspace"], input=json.dumps(dict(parent=str(parent), action=action, **details)).encode(),
                          capture_output=True, timeout=3600)
    message = proc.stderr.decode("utf8", errors="replace")
    if reject:
        assert proc.returncode and reject in message, (reject, proc.returncode, message)
        print("Rejected", action, message[:110], flush=True)
        return
    if proc.returncode:
        raise RuntimeError(f"{action}: {message}")
    return json.loads(proc.stdout)


def current(data, name="图片创作"):
    w = next(w for w in data["workspaces"] if w["name"] == name)
    v = ws.find(w["versions"], w["current"])
    return w, v, ws.find(data["groups"], v["group"])


def run(action, **kw):
    global data
    w, v, _ = current(data)
    result = execute(action, workspace=w["id"], expected=v["id"], **kw)
    if result is not None:
        assert current(result, "稳定环境") == control
        data = result
        return current(result)


def review(**kw):
    run("review", **kw)
    proposal = data["result"]["review"]
    print("Reviewed", proposal["component"], proposal["source"]["label"], proposal["added"], proposal["changed"],
          proposal["removed"], proposal["packages"], flush=True)
    return proposal


def apply(plan):
    before, old, _ = current(data)
    job = uuid.uuid4().hex
    args = dict(review=plan["id"], job=job)
    if "--offline-reuse" in sys.argv:
        args["network"] = dict(mode="official", proxy="http://127.0.0.1:1")
    after, new, group = result = run("change", **args)
    assert new["id"] != old["id"] and after["snapshots"][0]["revision"] == old["id"]
    assert new["sources"][plan["component"]] == plan["source"]
    assert current(execute("change", workspace=before["id"], expected=old["id"], **args)) == result
    execute("change", workspace=before["id"], expected=old["id"], review=plan["id"], reject="工作区版本已变化")
    print("Applied once", new["id"], group["source"], new["packages"], flush=True)
    return result


def boot(rev, gguf):
    path = Path(rev["path"])
    code = """import runpy,sys
from pathlib import Path
fn=runpy.run_path(sys.argv[1])["probe_server"]
fn.__globals__.update(BASE=Path.cwd(),CORE=Path.cwd()/"ComfyUI")
fn(sys.argv[2] == "yes")
"""
    subprocess.run([path / "venv/Scripts/python.exe", "-I", "-B", "-X", "utf8", "-c", code,
                    root / "tests/probe_copy.py", "yes" if gguf else "no"],
                   cwd=path, env=ws.child_env(path), timeout=160, check=True)


def unchanged(rev):
    assert ws.manifest(Path(rev["path"]))[0] == rev["manifest"]


if "--prepare" in sys.argv:
    first = execute("install", name="图片创作", python="3.13.17", torch="2.9.1", device="cpu",
                    plan=dict(plugins=[custom], extra=[], includeResources=True))
    execute("create", group=first["groups"][0]["id"], name="稳定环境")
data = execute("list")
control = current(data, "稳定环境")
assert control[2]["source"] == "ComfyUI 0.41.0" and control[2]["device"] == "cpu"
w, v, group = current(data)
assert group["device"] == "cpu" and custom in v["sources"]
if group["source"] == "ComfyUI 0.41.0":
    w, v, group = apply(review(component="ComfyUI", ref=new_tag))
assert v["sources"]["ComfyUI"]["label"] == new_tag
assert group["commonId"] != control[2]["commonId"] and group["torchId"] == control[2]["torchId"]
assert group["pythonId"] == control[2]["pythonId"]
for name in ("comfyui-frontend-package", "comfyui-workflow-templates"):
    assert group["packages"][name] != control[2]["packages"][name]
print("PASS shared runtime with independent core, frontend and workflow templates", flush=True)
if "--offline-reuse" in sys.argv:
    count = len(data["groups"])
    offline = dict(mode="official", proxy="http://127.0.0.1:1")
    run("releases", component="ComfyUI", network=offline)
    choices = {x["label"] for x in data["result"]["options"]}
    assert new_tag in choices and "v0.41.0" in choices
    before = v
    for tag in ("v0.41.0", new_tag):
        plan = review(component="ComfyUI", ref=tag, network=offline)
        assert plan["downloadBytes"] == 0 and plan["packages"]
        assert "复用" in plan["warning"]
        _, after, target = apply(plan)
        assert after["sources"]["ComfyUI"]["label"] == tag
        assert len(data["groups"]) == count
        assert after["packages"] == before["packages"]
        unchanged(after)
    assert before["group"] == after["group"] and before["sources"] == after["sources"]
    unchanged(control[1])
    print("PASS both core releases available offline, no new common layers or package downloads", flush=True)
    sys.exit(0)
initial = next(s for s in reversed(w["snapshots"]) if ws.find(w["versions"], s["revision"])["group"] == control[2]["id"])
if plugin not in v["sources"]:
    repo = releases.pin(plugin)["repo"]
    pin, archive = releases.github_source(store, plugin, repo, old_commit)
    with tempfile.TemporaryDirectory(dir=parent) as tmp:
        imported = Path(tmp) / plugin
        sources.extract(archive, imported)
        (imported / ".git").mkdir()
        (imported / ".git/config").write_text('[remote "origin"]\n    url = git@github.com:' + repo + '.git\n', encoding="utf8")
        (imported / "local-note.txt").write_text("local changes survive in the snapshot", encoding="utf8")
        original = ws.fingerprint(ws.tree(imported))
        proposal = review(component=plugin, local=str(imported))
        assert proposal["suggestion"] == repo and not proposal["source"]["repo"]
        w, v, group = apply(proposal)
        assert ws.fingerprint(ws.tree(imported)) == original
        assert not (Path(v["path"]) / "ComfyUI/custom_nodes" / plugin / ".git").exists()
        unchanged(v)
assert v["packages"]["gguf"]
if v["sources"][plugin]["kind"] == "手动导入":
    repo = releases.pin(plugin)["repo"]
    before = v
    w, v, _ = run("bind", component=plugin, repo=f"https://github.com/{repo}.git")
    assert before == v and w["bindings"][plugin] == repo
    unchanged(v)
    run("lock", component=plugin, locked=True)
    run("bind", component=plugin, repo="other/repo", reject="解锁")
    run("review", component=plugin, ref=releases.pin(plugin)["commit"], reject="锁定")
    run("lock", component=plugin, locked=False)
    plan = review(component=plugin, ref=releases.pin(plugin)["commit"])
    assert plan["removed"] > 0 and any("local-note.txt" in s for s in plan["files"])
    run("bind", component=plugin, repo="other/repo")
    run("change", review=plan["id"], reject="关联仓库已更改")
    run("bind", component=plugin, repo=repo)
    w, v, group = apply(plan)
    unchanged(before)
    assert not (Path(v["path"]) / "ComfyUI/custom_nodes" / plugin / "local-note.txt").exists()
    print("PASS local import, explicit repository binding, lock and targeted plugin update", flush=True)
assert v["sources"][plugin] == releases.pin(plugin)
if v["sources"][custom]["commit"] != old_scripts:
    w, v, group = apply(review(component=custom, ref=old_scripts))
assert v["sources"][custom]["commit"] == old_scripts and v["sources"][plugin] == releases.pin(plugin)
inspection = json.loads(subprocess.check_output([exe, "--inspect", v["path"]], timeout=100))["data"]
scripts = next(p for p in inspection["plugins"] if p["name"] == custom)
assert scripts["revision"] == old_scripts and scripts["kind"] == "GitHub"
assert plugin in next(p["owners"] for p in inspection["packages"] if p["name"] == "gguf")
unchanged(v)
boot(v, True)
original = Path(v["path"])
settings = original / "ComfyUI/user/default"
flow = settings / "workflows/验收.json"
flow.parent.mkdir(parents=True, exist_ok=True)
flow.write_bytes(b'{"nodes":[]}')
(settings / "comfy.settings.json").write_bytes(b'{"Comfy.Locale":"zh"}')
run("lock", component=custom, locked=True)
w, v, group = run("snapshot", name="工作流与界面 · 已验证")
saved = w["snapshots"][0]
assert saved["manual"]
archive = store / "snapshots" / (saved["content"] + ".zip")
assert hashlib.sha256(archive.read_bytes()).hexdigest() == saved["digest"]
with zipfile.ZipFile(archive) as package:
    assert package.testzip() is None
    assert not any(n.startswith(("ComfyUI/models/", "ComfyUI/input/", "ComfyUI/output/", "cache/")) for n in package.namelist())
    assert "ComfyUI/user/default/workflows/验收.json" in package.namelist()
run("lock", component=custom, locked=False)
run("lock", component="ComfyUI", locked=True)
run("switch", group=control[2]["id"], reject="当前已使用")
run("review", component="ComfyUI", ref="v0.41.0", reject="已锁定")
run("lock", component="ComfyUI", locked=False)
w, switched, older = apply(review(component="ComfyUI", ref="v0.41.0"))
assert switched["sources"][custom] == v["sources"][custom] and switched["sources"][plugin] == v["sources"][plugin]
assert older["source"] == control[2]["source"] and older["id"] == control[2]["id"]
assert switched["revisionId"] == (v.get("revisionId") or v["id"])
print("PASS changing the runtime never implicitly changes the core; intentional core switch retains plugin pins", flush=True)
w, clean, group0 = run("restore", version=initial["id"])
assert group0["id"] == control[2]["id"] and plugin not in clean["sources"]
assert len(w["snapshots"]) > 3 and not w.get("bindings") and not w.get("locked")
boot(clean, False)
# A user edit to the active source blocks updates. Recovery must still work and leave the edit alone.
edit = Path(clean["path"]) / "ComfyUI/custom_nodes" / custom / "user-edited.py"
assert not edit.exists()
edit.write_bytes(b"# keep me\n")
run("review", component=custom, ref=old_scripts, reject="工作区文件已变化")
flow.write_bytes(b'{"nodes":["modified"]}')
w, recovered, current_group = run("restore", version=saved["id"])
assert recovered["id"] not in (v["id"], clean["id"]) and recovered["sources"] == v["sources"]
assert current_group == group and recovered["packages"] == v["packages"]
assert custom in w["locked"] and w["bindings"][plugin] == releases.pin(plugin)["repo"]
assert edit.read_bytes() == b"# keep me\n" and b"modified" in flow.read_bytes()
new_flow = Path(recovered["path"]) / flow.relative_to(original)
assert new_flow.read_bytes() == b'{"nodes":[]}'
assert (new_flow.parents[1] / "comfy.settings.json").read_bytes() == b'{"Comfy.Locale":"zh"}'
unchanged(recovered)
unchanged(control[1])
boot(recovered, True)
assert current(execute("list"), "稳定环境") == control
print("PASS restored exact versions, files, user preferences, workflow, bindings, locks and private wheels", flush=True)
print("PASS control remained unchanged", control[1]["id"], control[2]["source"], flush=True)
