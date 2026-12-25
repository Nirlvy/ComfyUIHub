"""Online end-to-end check of the unmodified Windows ZIP in a new, disposable folder."""
import argparse
import json
import os
from pathlib import Path
import socket
import subprocess
import sys
import time
import urllib.request
from xml.etree import ElementTree
import zipfile

root = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(root / "src/Backend"))
from workspace import child_env

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("--resume", action="store_true", help="Retry in the same disposable catalog after a download failure.")
options = parser.parse_args()
version = ElementTree.parse(root / "src/Desktop/Hub.csproj").findtext("PropertyGroup/Version")
archive = root / f"dist/ComfyUI-Hub-{version}-win-x64.zip"
target = root / "build/checks/空库 首装"
parent = target / "ComfyUI-Hub"
exe = parent / "ComfyUI.Hub.exe"
assert target.resolve() == target and parent.resolve() == parent
if not options.resume:
    target.mkdir(parents=True, exist_ok=False)
    with zipfile.ZipFile(archive) as z:
        assert all((target / p).resolve().is_relative_to(parent) for p in z.namelist())
        z.extractall(target)
else:
    with zipfile.ZipFile(archive) as z:
        for p in z.namelist():
            file = target / p
            assert file.resolve() == file and file.is_relative_to(parent) and file.read_bytes() == z.read(p)
env = dict(os.environ, PYTHONHOME="missing", PYTHONPATH="missing", DOTNET_ROOT="missing",
           PATH=str(Path(os.environ["WINDIR"]) / "System32"))


def invoke(*args, request=None):
    p = subprocess.run([exe, *args], input=json.dumps(request) if request else None,
                       env=env, cwd=target, timeout=3000, encoding="utf8", capture_output=True)
    assert p.returncode == 0, p.stderr
    return json.loads(p.stdout)


def workspace(action, **extras):
    return invoke("--workspace", request=dict(action=action, parent=str(parent), **extras))


def boot(path, expected):
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        port = s.getsockname()[1]
    client = urllib.request.build_opener(urllib.request.ProxyHandler({}))

    def read(resource):
        with client.open(f"http://127.0.0.1:{port}/{resource}", timeout=8) as response:
            return json.load(response)

    cmd = [path / "venv/Scripts/python.exe", "-B", "-s", "-E", "-X", "utf8", "main.py",
           "--listen", "127.0.0.1", "--port", str(port), "--cpu", "--disable-auto-launch",
           "--offline", "--disable-assets"]
    log = path / "startup.log"
    with log.open("w", encoding="utf8") as output:
        proc = subprocess.Popen(cmd, cwd=path / "ComfyUI", env=child_env(path),
                                stdout=output, stderr=subprocess.STDOUT)
        try:
            deadline = time.monotonic() + 140
            while proc.poll() is None and time.monotonic() < deadline:
                try:
                    stats = read("system_stats")["system"]
                    break
                except OSError:
                    time.sleep(.5)
            else:
                raise RuntimeError(log.read_text(encoding="utf8", errors="replace")[-1600:])
            assert str(port) in stats["argv"] and proc.poll() is None
            nodes = read("object_info")
            actual = {v.get("python_module", "").split(".")[1] for v in nodes.values()
                      if v.get("python_module", "").startswith("custom_nodes.")}
            assert actual == expected and len(nodes) > 200, actual
            assert ("UnetLoaderGGUF" in nodes) == ("ComfyUI-GGUF" in expected)
            assert not read("queue")["queue_running"]
            print("PASS startup", stats["comfyui_version"], stats["pytorch_version"], len(nodes),
                  "nodes", sorted(actual), flush=True)
        finally:
            if proc.poll() is None:
                proc.terminate()
            proc.wait(timeout=15)
    assert "IMPORT FAILED" not in log.read_text(encoding="utf8", errors="replace")


data = workspace("list")
if not options.resume:
    assert not data["groups"] and not data["workspaces"]
    print("PASS empty installation, bundled app, isolated PATH", flush=True)
assert {w["name"] for w in data["workspaces"]} <= {"纯净创作", "常用创作"}
paths = []
for key, name, plugins in (("clean", "纯净创作", set()),
                           ("common", "常用创作", {"ComfyUI-Custom-Scripts", "ComfyUI-GGUF"})):
    if name not in [w["name"] for w in data["workspaces"]]:
        print("Installing", key, flush=True)
        data = workspace("install", name=name, template=key, device="cpu", python="3.13.17", torch="2.9.1",
                         plan=dict(plugins=None, extra=None, includeResources=True))
    item = next(w for w in data["workspaces"] if w["name"] == name)
    rev = next(v for v in item["versions"] if v["id"] == item["current"])
    assert len(data["groups"]) == 1 and rev["group"] == data["groups"][0]["id"]
    assert set(rev["sources"]) == {"ComfyUI", *plugins}
    path = Path(rev["path"])
    assert path.resolve() == parent / "ComfyUI-HubData/versions" / rev["id"]
    paths.append(path)
    info = invoke("--inspect", str(path))
    packages = [p for p in info["data"]["packages"] if p["version"]]
    assert len(packages) == (89 if plugins else 87)
    assert {p["name"] for p in info["data"]["plugins"] if p["enabled"]} == plugins
    assert not info["data"]["notes"], info["data"]["notes"]
    print("PASS", key, len(packages), "packages", rev["group"], flush=True)
    boot(path, plugins)
assert paths[0] != paths[1]
assert not (paths[0] / "ComfyUI/custom_nodes/ComfyUI-GGUF").exists()
assert len(workspace("list")["workspaces"]) == 2
print("PASS two independent workspaces using a single runtime")
