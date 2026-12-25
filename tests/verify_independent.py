"""Exercise the published app through its workspace interface. Use a disposable, empty parent only."""
import json
import os
from pathlib import Path
import subprocess
import sys

exe = Path(sys.argv[1]).resolve(strict=True)
parent = Path(sys.argv[2]).resolve(strict=True)
env = dict(os.environ, PYTHONHOME="missing", PYTHONPATH="missing", DOTNET_ROOT="missing",
           PATH=str(Path(os.environ["WINDIR"]) / "System32"))


def request(op, reject=None, **kw):
    result = subprocess.run([exe, "--workspace"], input=json.dumps(dict(parent=str(parent), action=op, **kw)),
                            env=env, timeout=4000, capture_output=True, encoding="utf8")
    if reject:
        assert result.returncode and reject in result.stderr, result.stderr
        return
    assert result.returncode == 0, result.stderr
    return json.loads(result.stdout)


def current(data):
    ws = data["workspaces"][0]
    return next(r for r in ws["versions"] if r["id"] == ws["current"])


def inspect(rev):
    result = subprocess.run([exe, "--inspect", rev["path"]], env=env, capture_output=True, encoding="utf8", timeout=90)
    assert not result.returncode, result.stderr
    report = json.loads(result.stdout)
    packages = report["data"]["packages"]
    assert report["python"] == "3.13.17" and report["core"] == "0.41.0"
    assert len([p for p in packages if p["version"]]) == 89
    assert any(p["name"] == "gguf" and "ComfyUI-GGUF" in p["owners"] for p in packages)
    assert not report["data"]["notes"], report["data"]["notes"]
    return [p["name"] for p in report["data"]["plugins"]]


def selection(name):
    return dict(plugins=[name], extra=[], includeResources=True)


data = request("list")
if not data["groups"]:
    data = request("install", device="cpu", name="本地创作", plan=selection("ComfyUI-GGUF"))
ws = data["workspaces"][0]
assert ws["name"] == "本地创作" and data["groups"][0]["source"] == "ComfyUI 0.41.0"
first = current(data)
assert inspect(first) == ["ComfyUI-GGUF"]
print("PASS managed inventory, no system Python, no system Git", flush=True)
extra = "ComfyUI-Custom-Scripts"
changed = request("plugins", workspace=ws["id"], expected=first["id"], plan=selection(extra))
second = current(changed)
assert second["id"] != first["id"] and second["packages"] == first["packages"]
assert set(inspect(second)) == {"ComfyUI-GGUF", extra}
assert (Path(second["path"]) / "ComfyUI/custom_nodes" / extra / "__init__.py").is_file()
assert inspect(first) == ["ComfyUI-GGUF"]
print("PASS downloaded and added Custom Scripts to a private revision", flush=True)
request("plugins", reject="工作区版本已变化", workspace=ws["id"], expected=first["id"], plan=selection(extra))
final = request("rollback", workspace=ws["id"], expected=second["id"], version=first["id"])
assert current(final) == first and inspect(first) == ["ComfyUI-GGUF"]
print("PASS rollback, GGUF restored", flush=True)
