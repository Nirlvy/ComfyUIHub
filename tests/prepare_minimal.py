"""One local integration fixture. Never used by the desktop app to install packages."""
from pathlib import Path
import os
import shutil
import sys
from time import monotonic

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "src/Backend"))
from inventory import Inventory, local


def prepare(source, resources=True, add_resources=False):
    lab = ROOT / "build/checks"
    if not local(lab) or lab.resolve() != lab:
        raise RuntimeError("Use a private local build/checks")
    target = lab / "精简 GGUF"
    if add_resources:
        if target.resolve() != target or not (target / "gguf.log").is_file():
            raise RuntimeError("Expected the prior local GGUF fixture")
    else:
        target.mkdir(exist_ok=False)
    core = source / "ComfyUI"
    py = source / "python"
    addon = core / "custom_nodes" / "ComfyUI-GGUF"
    info = Inventory(source, "3.13.11")
    if '"3.13.11"' not in info.read(py / "include" / "patchlevel.h"):
        raise RuntimeError("Different Python baseline")
    preview = info.analyze(dict(plugins=[addon.name], extra=[], includeResources=resources))
    keep = [p for p in preview["packages"] if p["owners"]]
    if preview["notes"] or any(p["status"] != "满足已知要求" or "recordBytes" not in p for p in keep):
        raise RuntimeError("Unknown requirements or unavailable files")
    copied = set()
    sizes = {}
    start = monotonic()

    def copy(path, category):
        rel = path.relative_to(source)
        if rel in copied:
            return
        if not local(path) or not path.is_file() or not path.resolve().is_relative_to(source):
            raise RuntimeError(f"Unexpected external file {rel}")
        dest = target / rel
        if add_resources:
            if not dest.resolve().is_relative_to(target) or dest.exists():
                raise RuntimeError("Refusing to overwrite an existing file")
            if not rel.as_posix().startswith("python/Lib/site-packages/"):
                raise RuntimeError("Only package resources can be added")
        dest.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(path, dest)
        sizes[category] = sizes.get(category, 0) + dest.stat().st_size
        copied.add(rel)

    def tree(path, category, skip=()):
        if not local(path) or not path.resolve().is_relative_to(source):
            raise RuntimeError("Unexpected link")
        for child in path.iterdir():
            if child.name in skip or child.name.startswith(".") or child.name == "__pycache__":
                continue
            if child.is_dir():
                tree(child, category)
            elif child.suffix not in (".pyc", ".pyo"):
                copy(child, category)

    if add_resources:
        for item in keep:
            if item["name"].startswith(("comfyui-workflow-templates", "comfyui-embedded-docs")):
                for path in info.distribution_files(item["name"]):
                    copy(info.site / path, "resources")
        print(len(keep), "total packages, added", len(copied), "files", sizes)
        return
    for name in ("python.exe", "python313.dll", "python3.dll", "vcruntime140.dll", "vcruntime140_1.dll"):
        copy(py / name, "Python")
    tree(py / "DLLs", "Python")
    tree(py / "Lib", "Python", {"site-packages", "test", "idlelib", "tkinter", "turtledemo", "ensurepip"})
    for item in keep:
        for path in info.distribution_files(item["name"]):
            copy(info.site / path, "packages")
    tree(core, "core", {"custom_nodes", "user", "input", "models", "output", "temp", "tests", "tests-unit",
                        "script_examples", "extra_model_paths.yaml", "extra_model_paths.yml"})
    tree(addon, "plugin", {"tools"})
    print("prepared", len(keep), "packages", len(copied), "files", sizes, sum(sizes.values()), round(monotonic()-start, 2))


if __name__ == "__main__":
    prepare(Path(sys.argv[1]).resolve(strict=True), "--omit-resources" not in sys.argv, "--add-resources" in sys.argv)
