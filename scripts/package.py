"""Build and test the portable ZIP from a fresh publish directory."""
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import zipfile

from xml.etree import ElementTree

root = Path(__file__).resolve().parents[1]
out = root / "build/publish"
app = out / "ComfyUI-Hub"
runtime = app / "app"
version = ElementTree.parse(root / "src/Desktop/Hub.csproj").findtext("PropertyGroup/Version")
assert version and app.resolve() == app and runtime.resolve() == runtime
dist = root / "dist"
dist.mkdir(exist_ok=True)
archive = dist / f"ComfyUI-Hub-{version}-win-x64.zip"
expected = {"ComfyUI.Hub.exe", "使用说明.md", "app"}
folders = {"analysis", "runtime", "notices", "zh-Hans"}
assert {p.name for p in app.iterdir()} == expected, "Use a clean publish folder without user data"
assert {p.name for p in runtime.iterdir() if p.is_dir()} == folders, "Unexpected language or user directory"
files = [app / "ComfyUI.Hub.exe", app / "使用说明.md"]
for path in sorted(runtime.rglob("*")):
    assert path.resolve() == path, path
    if path.is_dir():
        continue
    if path.parent == runtime:
        assert path.suffix == ".dll" or path.name in {
            "createdump.exe", "ComfyUI.Hub.deps.json", "ComfyUI.Hub.runtimeconfig.json"}, path
    assert path.name not in {"HubSettings.json", "HubTasks.json", "catalog.sqlite"} and path.suffix not in (
        ".log", ".pyc", ".pdb", ".part", ".sqlite", ".safetensors"), path
    files.append(path)
checks = root / "build/checks"
checks.mkdir(exist_ok=True, parents=True)
with tempfile.TemporaryDirectory(dir=checks, prefix="离线 解压 ") as directory:
    pending = Path(directory) / archive.name
    with zipfile.ZipFile(pending, "w", zipfile.ZIP_DEFLATED, compresslevel=5) as bundle:
        for path in files:
            bundle.write(path, path.relative_to(out))
    print(len(files), "files", sum(p.stat().st_size for p in files), "bytes, compressed", pending.stat().st_size, flush=True)
    with zipfile.ZipFile(pending) as bundle:
        bundle.extractall(directory)
    install = Path(directory) / app.name
    assert {p.name for p in install.iterdir()} == expected
    for file in ("analysis/workspace.py", "analysis/bootstrap.py", "analysis/wheels.json",
                 "analysis/catalog.py", "analysis/resources.py", "analysis/packages.py",
                 "analysis/transactions.py", "analysis/archive_io.py",
                 "analysis/slim.py", "analysis/node_index.py", "analysis/removal.py",
                 "analysis/downloads.py", "analysis/releases.py", "analysis/updates.py", "analysis/inventory.py",
                 "analysis/snapshots.py", "analysis/sources.py", "analysis/trials.py", "analysis/trial_server.py",
                 "runtime/python.zip", "runtime/python312.zip", "runtime/core.zip",
                 "runtime/gguf.zip", "runtime/scripts.zip", "runtime/uv.exe", "notices/uv/LICENSE-MIT",
                 "ComfyUI.Hub.dll", "ComfyUI.Hub.runtimeconfig.json", "hostfxr.dll"):
        assert (install / "app" / file).is_file(), file
    for file in install.rglob("*"):
        if file.suffix in {".md", ".py", ".json"}:
            contents = file.read_text(encoding="utf8")
            assert not any(word in contents for word in ("绘世", "ComfyUI-aki", str(root))), file
    env = os.environ.copy()
    env.update(DOTNET_ROOT=str(install / "missing"), PYTHONHOME="missing", PYTHONPATH="missing",
               PATH=str(Path(env["WINDIR"]) / "System32"))
    exe = install / "ComfyUI.Hub.exe"
    listing = subprocess.run([exe, "--workspace"], cwd=directory, env=env,
                             input=json.dumps({"action": "list", "parent": str(install)}),
                             capture_output=True, timeout=80, encoding="utf-8")
    assert listing.returncode == 0, listing.stderr
    assert json.loads(listing.stdout) == {"groups": [], "workspaces": []}
    resources = subprocess.run([exe, "--workspace"], cwd=directory, env=env,
                               input=json.dumps({"action": "resources", "parent": str(install)}),
                               capture_output=True, timeout=80, encoding="utf-8")
    assert resources.returncode == 0, resources.stderr
    repo = json.loads(resources.stdout)["result"]["repository"]
    assert {r["name"] for r in repo["items"]} == {"ComfyUI", "ComfyUI-GGUF", "ComfyUI-Custom-Scripts"}
    assert all(r["size"] > 0 and r["bundled"] and not r["removable"] for r in repo["items"])
    assert repo["pending"] == 0
    assert not (install / "ComfyUI-HubData").exists()
    if len(sys.argv) == 1:
        pending.replace(archive)
        print("PASS fresh extraction, runtime assets and empty workspace", archive)
        sys.exit(0)
    parent = str(Path(sys.argv[1]).resolve())
    catalog = subprocess.run([exe, "--workspace"], cwd=directory, env=env,
                             input=json.dumps({"action": "list", "parent": parent}), check=True,
                             capture_output=True, timeout=80, encoding="utf-8")
    ws = json.loads(catalog.stdout)["workspaces"][0]
    root = next(v["path"] for v in ws["versions"] if v["id"] == ws["current"])
    proc = subprocess.run([exe, "--inspect", root], cwd=directory, env=env,
                          capture_output=True, timeout=80, encoding="utf-8")
    if proc.returncode:
        raise RuntimeError(proc.stderr or f"Process exit {proc.returncode}")
    result = json.loads(proc.stdout)
    data = result["data"]
    print("Portable scan results", result["core"], result["python"], len(data["plugins"]),
          sum(bool(item["version"]) for item in data["packages"]), "installed")
    assert result["core"] == "0.41.0" and result["python"] == "3.13.17"
    assert any(p["name"] == "torch" and p["version"] for p in data["packages"])
    assert not list(install.rglob("*.pyc"))
    pending.replace(archive)
    print("PASS fresh extraction, isolated launch and analysis", archive)
