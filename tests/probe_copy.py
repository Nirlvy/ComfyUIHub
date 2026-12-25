"""Run ONLY with the disposable copy's Python, never with the original installation."""
import importlib.metadata as metadata
import json
import os
from pathlib import Path
import re
import socket
import subprocess
import sys
import time
import urllib.request

LAB = Path(__file__).resolve().parents[1] / "build/checks" / "带空格 测试"
BASE = Path(sys.executable).resolve().parent.parent
PY = BASE / "python"
CORE = BASE / "ComfyUI"
HEADER = re.compile(rb'#!("?)([^\r\n"]{1,1500}?pythonw?\.exe)\1(?=\r?\n)', re.I)


def require(condition, reason):
    if not condition:
        raise RuntimeError(reason)


def verify_location():
    require(BASE in (LAB / "A", LAB / "B", LAB.parent / "精简 GGUF"), "Expected a disposable test directory")
    require(PY == Path(sys.prefix).resolve(), "Foreign prefix")
    require(all(Path(entry).resolve().is_relative_to(PY) for entry in sys.path), "Foreign module path")
    for item in [LAB, BASE, CORE, PY, PY / "Scripts", CORE / "custom_nodes"]:
        require(item.resolve() == item and not item.is_junction(), "Unexpected redirected folder")
    for name in ("extra_model_paths.yaml", "extra_model_paths.yml"):
        require(not (CORE / name).exists(), "Remove external paths before testing")


def redirect_scripts():
    from pip._vendor.distlib.scripts import ScriptMaker
    scripts = PY / "Scripts"
    maker = ScriptMaker(None, str(scripts))
    maker.variants = {""}
    maker.clobber = True
    entries = {ep.name: ep.value for ep in metadata.entry_points(group="console_scripts")}
    paths = {}
    wrong, other = 0, []
    for binary in scripts.glob("*.exe"):
        match = HEADER.search(binary.read_bytes())
        if not match:
            other.append(binary.name)
            continue
        old = Path(match[2].decode("utf-8"))
        if old.resolve() != Path(sys.executable):
            wrong += 1
        name = binary.stem
        entry = entries.get(name)
        if not entry and name == f"pip{sys.version_info.major}.{sys.version_info.minor}":
            entry = entries["pip"]
        require(entry and not binary.is_symlink() and binary.stat().st_nlink == 1, name)
        paths[binary] = entry
    require(paths and (scripts / "pip.exe") in paths, "Bad launcher inventory")
    for binary, entry in paths.items():
        maker.make(f"{binary.stem} = {entry}")
        match = HEADER.search(binary.read_bytes())
        require(match and Path(match[2].decode("utf-8")) == Path(sys.executable), binary.name)
    print("Generated", len(paths), "initially stale", wrong, "non-Python", sorted(other), flush=True)
    for command in ([sys.executable, "-I", "-B", "-X", "utf8", "-m", "pip"], [str(scripts / "pip.exe")]):
        output = subprocess.check_output([*command, "--version"], encoding="utf-8").strip()
        require(str(PY) in output, output)
        print(output, flush=True)


def probe_server(gguf):
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        port = sock.getsockname()[1]
    args = [sys.executable, "-B", "-s", "main.py", "--listen", "127.0.0.1", "--port", str(port),
            "--cpu", "--disable-auto-launch", "--disable-all-custom-nodes", "--offline", "--disable-assets"]
    if gguf:
        args += ["--whitelist-custom-nodes", "ComfyUI-GGUF"]
    client = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    def fetch(endpoint):
        with client.open(f"http://127.0.0.1:{port}/{endpoint}", timeout=8) as response:
            return json.load(response)
    log = BASE / ("gguf.log" if gguf else "bare.log")
    start = time.monotonic()
    with log.open("w", encoding="utf-8") as output:
        proc = subprocess.Popen(args, cwd=CORE, stdout=output, stderr=subprocess.STDOUT)
        try:
            while time.monotonic() - start < 120 and proc.poll() is None:
                try:
                    status = fetch("system_stats")["system"]
                    break
                except OSError:
                    time.sleep(0.5)
            else:
                raise RuntimeError(log.read_text(encoding="utf-8", errors="replace")[-1400:])
            require(proc.poll() is None and str(port) in status["argv"], "Wrong listener")
            nodes = fetch("object_info")
            queue = fetch("queue")
            require(not queue["queue_running"] and not queue["queue_pending"], "Busy queue")
            providers = {v.get("python_module", "") for v in nodes.values()
                         if v.get("python_module", "").startswith("custom_nodes.")}
            require(providers == ({"custom_nodes.ComfyUI-GGUF"} if gguf else set()), str(providers))
            require(("UnetLoaderGGUF" in nodes) == gguf, "Wrong GGUF visibility")
            print("ready", BASE.name, status.get("comfyui_version"), status.get("pytorch_version"),
                  len(nodes), providers, round(time.monotonic() - start, 2), flush=True)
        finally:
            if proc.poll() is None:
                proc.terminate()
            proc.wait(timeout=15)


if __name__ == "__main__":
    verify_location()
    os.chdir(BASE)
    for key in list(os.environ):
        if key.upper().startswith(("PIP_", "PYTHON", "COMFY", "HF_", "TORCH_")):
            del os.environ[key]
    os.environ.update(PATH=os.pathsep.join(map(str, [PY, PY / "Scripts", Path(os.environ["SystemRoot"]) / "System32",
                                                    os.environ["SystemRoot"]])),
                      PYTHONUTF8="1", PYTHONDONTWRITEBYTECODE="1", PYTHONNOUSERSITE="1",
                      HF_HUB_OFFLINE="1", HF_HOME=str(BASE / "hf"), TORCH_HOME=str(BASE / "torch"),
                      PIP_NO_INDEX="1", PIP_DISABLE_PIP_VERSION_CHECK="1", NO_PROXY="localhost,127.0.0.1")
    minimal = BASE == LAB.parent / "精简 GGUF"
    if minimal:
        require(not (PY / "Scripts").exists(), "Unexpected launcher directory")
        require(sorted(p.name for p in (CORE / "custom_nodes").iterdir()) == ["ComfyUI-GGUF"],
                "Unexpected plugins")
        packages = {d.metadata["Name"].lower() for d in metadata.distributions()}
        require(not packages.intersection({"tensorrt-cu13-libs", "nvidia-vfx", "comfyui-manager"}), "Unexpected packages")
        print("Isolated package count", len(packages), flush=True)
    else:
        redirect_scripts()
    import torch
    require(Path(torch.__file__).resolve().is_relative_to(PY), "Foreign torch")
    if not minimal:
        import pip
        require(Path(pip.__file__).resolve().is_relative_to(PY), "Foreign pip")
    print("torch", torch.__version__, "CUDA", torch.cuda.is_available(), flush=True)
    probe_server(False)
    probe_server(True)
    if minimal and "comfyui-workflow-templates" in packages:
        for filename in ("bare.log", "gguf.log"):
            log = (BASE / filename).read_text(encoding="utf-8", errors="replace")
            require("[ERROR]" not in log and "IMPORT FAILED" not in log, log[-1000:])
