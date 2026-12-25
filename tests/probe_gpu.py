"""Verify the local GPU trial using an isolated copy of the application code and venv."""
import argparse
import json
from pathlib import Path
import socket
import subprocess
import sys
import tempfile
import time
import urllib.request

root = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(root / "src/Backend"))
from workspace import action, child_env, manifest, copy_files, tree, CORE_SKIP, paths

parser = argparse.ArgumentParser()
parser.add_argument("--workflow-plugins", action="store_true", help="load reviewed plugins in a disposable offline copy")
workflow = parser.parse_args().workflow_plugins
parent = root / ("build/checks/工作流验收" if workflow else "本机试用/GPU")
catalog = action(dict(parent=str(parent), action="list"))
item = next(w for w in catalog["workspaces"] if w["name"] == "节点补齐验收") if workflow else catalog["workspaces"][0]
version = next(v for v in item["versions"] if v["id"] == item["current"])
folder = Path(version["path"]).resolve()
assert folder.is_relative_to(parent / "ComfyUI-HubData/versions")
assert manifest(folder)[0] == version["manifest"], "The trial was modified"
if workflow:
    assert set(version["plan"]["plugins"]) == {"ComfyUI-Custom-Scripts", "ComfyUI-PerfectVideoResolution",
        "ComfyUI-Pixaroma", "rgthree-comfy", "ComfyUI-QwenVL-Mod", "RES4LYF"}
else:
    assert set(version["plan"]["plugins"]) <= {"ComfyUI-Custom-Scripts"} and not version["packages"]
group = next(g for g in catalog["groups"] if g["id"] == version["group"])
assert set(group["plan"]["plugins"]) <= {"ComfyUI-Custom-Scripts"}
paths(parent / "ComfyUI-HubData", group)
print("PASS verified shared runtime files, private application and plugin code", flush=True)


def probe(folder):
    exe = folder / "venv/Scripts/python.exe"
    env = child_env(folder)
    env.update(CUDA_CACHE_PATH=str(folder / "cache/cuda"), TRANSFORMERS_OFFLINE="1", HF_HUB_DISABLE_TELEMETRY="1",
               MPLCONFIGDIR=str(folder / "cache/mpl"), XDG_CACHE_HOME=str(folder / "cache"), DO_NOT_TRACK="1")
    cmd = [exe, "-I", "-B", "-X", "utf8", "-c", """
import torch
assert torch.cuda.is_available()
assert torch.version.cuda == '13.0'
x = torch.ones(32, 32, device='cuda')
assert (x @ x)[0, 0].item() == 32
print(torch.cuda.get_device_name(), torch.__version__, torch.version.cuda, 'matmul OK')
"""]
    subprocess.run(cmd, cwd=folder, env=env, check=True, timeout=90)
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        port = sock.getsockname()[1]
    client = urllib.request.build_opener(urllib.request.ProxyHandler({}))

    def read(resource):
        with client.open(f"http://127.0.0.1:{port}/{resource}", timeout=8) as response:
            return json.load(response)

    args = [exe, "-B", "-s", "-E", "-X", "utf8", "main.py", "--listen", "127.0.0.1",
            "--port", str(port), "--disable-auto-launch", "--offline", "--disable-assets"]
    log = folder / "gpu.log"
    with log.open("w", encoding="utf8") as stream:
        proc = subprocess.Popen(args, cwd=folder / "ComfyUI", env=env, stdout=stream, stderr=subprocess.STDOUT)
        try:
            deadline = time.monotonic() + 120
            while proc.poll() is None and time.monotonic() < deadline:
                try:
                    stats = read("system_stats")
                    break
                except OSError:
                    time.sleep(.5)
            else:
                raise RuntimeError(log.read_text(encoding="utf8", errors="replace")[-1400:])
            assert str(port) in stats["system"]["argv"] and proc.poll() is None
            assert any(d["type"] == "cuda" for d in stats["devices"]), stats["devices"]
            nodes = read("object_info")
            assert len(nodes) > 200
            queue = read("queue")
            assert not queue["queue_running"] and not queue["queue_pending"]
            print("ComfyUI", stats["system"]["comfyui_version"], stats["devices"][0]["name"], len(nodes), "nodes")
            if workflow:
                required = {"ComfyUI-PerfectVideoResolution", "PixaromaSaveVideo", "PixaromaSeed",
                            "PixaromaGroupSwitch", "PixaromaMonitor", "PixaromaRunTimer", "QwenVL_Unified"}
                missing = required - nodes.keys()
                scheduler = nodes["BasicScheduler"]["input"]["required"]["scheduler"]
                options = scheduler[0] if isinstance(scheduler[0], list) else scheduler[1]["options"]
                scripts = [s for s in read("extensions") if "/rgthree-comfy/" in s]
                print("Providers", {n: nodes[n].get("python_module") for n in sorted(required - missing)})
                print("Unregistered", sorted(missing), "beta57", "beta57" in options, "rgthree scripts", len(scripts))
                diagnostics = log.read_text(encoding="utf8", errors="replace").splitlines()
                failures = [s for s in diagnostics if "IMPORT FAILED" in s or "Error:" in s]
                if failures:
                    print("Diagnostics", "\n".join(failures)[-1400:])
                assert not missing and "beta57" in options and scripts and not any("IMPORT FAILED" in s for s in failures)
        finally:
            if proc.poll() is None:
                proc.terminate()
            proc.wait(timeout=15)
    if manifest(folder)[0] != version["manifest"]:
        source = Path(version["path"]) / "ComfyUI/custom_nodes"
        new = tree(folder / "ComfyUI/custom_nodes")
        old = tree(source)
        diff = [k for k in new.keys() & old.keys() if new[k].read_bytes() != old[k].read_bytes()]
        raise AssertionError(("First launch changed verified files", sorted(new.keys() - old.keys()),
                              sorted(old.keys() - new.keys()), diff))

# Only the disposable private copy may write files. Do not copy personal workflows or preferences.
with tempfile.TemporaryDirectory(prefix="gpu-probe-", dir=root / "build/checks") as temp:
    trial = Path(temp)
    copy_files(tree(folder / "venv"), trial / "venv")
    copy_files(tree(folder / "ComfyUI", CORE_SKIP - {"custom_nodes"}), trial / "ComfyUI")
    (trial / "ComfyUI/custom_nodes").mkdir(exist_ok=True)
    assert manifest(trial)[0] == version["manifest"]
    probe(trial)
assert manifest(folder)[0] == version["manifest"]
print("PASS original private files unchanged", flush=True)
