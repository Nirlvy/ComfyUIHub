"""Independent Windows install sources. The distribution contains CPython, uv and a wheel lock."""
from pathlib import Path
import hashlib
import json
import os
import shutil
import stat
import subprocess
import tempfile
from downloads import Downloads, directory
import zipfile
from archive_io import Budget

HERE = Path(__file__).resolve().parent
TOOLS = HERE.parent / "runtime"
PYTHON = "3.13.17"
CORE = "0.41.0"
PYTHONS = {
    "3.13.17": ("python.zip", "dce409744b088f94c6e37ba41f8100c384c27e029e843237364c602d30d475e5"),
    "3.12.10": ("python312.zip", "0eb85c2dfccccf1b17352de4c397f69194035b7d37149eacc16f1147d93de3b8")
}
# The manager starts a dedicated process for each workspace transaction.
session: Downloads
UV_DIGEST = "6f6a56ca3972fb9cee588969bb47ae8578c8a19e484eb3cb6bea3aeaca8f4646"
ARCHIVES = {
    "ComfyUI": ("Comfy-Org/ComfyUI", "refs/tags/v" + CORE,
                "6c7b57d07aa2f54300676adb046680e25d41a4138d05e1dc6cafac7cc6c7bae3"),
    "ComfyUI-GGUF": ("city96/ComfyUI-GGUF", "6ea2651e7df66d7585f6ffee804b20e92fb38b8a",
                     "aad273a0b774684285b4496f6edff7e2293bd29d71ef89926d6861bfdf4947ac"),
    "ComfyUI-Custom-Scripts": ("pythongosssss/ComfyUI-Custom-Scripts", "609f3afaa74b2f88ef9ce8d939626065e3247469",
                               "c82b520f2a1eb769742ea1c385d2c3522257a8b6a732f7def128871352334337")
}
PLUGINS = ARCHIVES.keys() - {"ComfyUI"}
LOCK = json.loads((HERE / "wheels.json").read_text(encoding="utf8"))


def check(path, digest):
    if path.is_symlink() or not path.is_file():
        raise ValueError(f"缺少必要文件 · {path.name}")
    with path.open("rb") as stream:
        if hashlib.file_digest(stream, "sha256").hexdigest() != digest:
            raise ValueError(f"文件校验未通过 · {path.name}")


def archive(store, name):
    repo, ref, digest = ARCHIVES[name]
    bundled = TOOLS / {"ComfyUI": "core.zip", "ComfyUI-GGUF": "gguf.zip",
                       "ComfyUI-Custom-Scripts": "scripts.zip"}[name]
    if bundled.exists():
        check(bundled, digest)
        return bundled
    cache = directory(store / "archives")
    return session.fetch(name, f"https://codeload.github.com/{repo}/zip/{ref}", digest, cache / (digest + ".zip"))


def extract(archive_path, dest, python=False):
    budget = Budget(1024 * 1024**2)
    with zipfile.ZipFile(archive_path) as bundle:
        for member in bundle.infolist():
            if member.is_dir():
                continue
            head, *parts = member.filename.split("/")
            if python and (head != "tools" or parts[:2] == ["Lib", "site-packages"]):
                continue
            if (not parts or stat.S_ISLNK(member.external_attr >> 16) or any(
                    p in ("", ".", "..") or os.path.isreserved(p) or "\\" in p or ":" in p for p in parts)):
                raise ValueError(f"压缩包路径无效 · {member.filename}")
            path = dest.joinpath(*parts)
            path.parent.mkdir(parents=True, exist_ok=True)
            with path.open("xb") as out, bundle.open(member) as source:
                budget.copy(source, out, member.file_size)


def wheels(python, site, packages, *, retain=True):
    if not packages:
        return
    paths = session.packages(packages, retain=retain)
    session.checkpoint()
    session.status("安装依赖")
    uv = TOOLS / "uv.exe"
    check(uv, UV_DIGEST)
    with tempfile.TemporaryDirectory(dir=site.parent) as working:
        req = Path(working) / "wheels.txt"
        req.write_text("".join(f"{k} @ {paths[k].as_uri()} --hash=sha256:{v['sha256']}\n"
                               for k, v in packages.items()), encoding="ascii")
        env = dict(os.environ, UV_HTTP_TIMEOUT="300", TEMP=working, TMP=working,
                   UV_NO_PROGRESS="1", UV_CONCURRENT_DOWNLOADS="4")
        done = subprocess.run([uv, "pip", "install", "--offline", "--no-config", "--no-python-downloads",
                               "--python", python, "--no-cache", "--no-build", "--no-index", "--require-hashes",
                               "--no-deps", "--link-mode", "copy", "--target", site, "-r", req],
                              cwd=working, env=env, capture_output=True, encoding="utf8", errors="replace", timeout=3000)
        if done.returncode:
            raise ValueError("依赖下载或安装失败 · " + done.stderr.strip()[-850:])


def resolve(version, torch, device):
    profile = LOCK.get(version, {})
    builds = profile.get("torch", {}).get(torch, {})
    if device not in builds or version not in PYTHONS:
        raise ValueError("此 Python、PyTorch 和 CUDA 组合没有已核验的安装清单")
    return {**profile["base"], **builds[device]}


def prepare(store, dest, device, plugins, version, lock):
    py = dest / "python"
    filename, digest = PYTHONS[version]
    session.status("准备 Python", version)
    check(TOOLS / filename, digest)
    extract(TOOLS / filename, py, True)
    core = dest / "ComfyUI"
    extract(archive(store, "ComfyUI"), core)
    for name in plugins:
        extract(archive(store, name), core / "custom_nodes" / name)
    if "ComfyUI-GGUF" in plugins:
        lock.update(LOCK[version]["plugins"])
    site = py / "Lib/site-packages"
    site.mkdir(parents=True, exist_ok=True)
    wheels(py / "python.exe", site, lock, retain=False)
    return {k: v["version"] for k, v in lock.items()}
