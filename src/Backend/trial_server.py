"""Short-lived ComfyUI health check. Never enqueue prompts, import a workflow, or open a browser."""
import json
from pathlib import Path
import re
import socket
import subprocess
import tempfile
import time
import urllib.request

import bootstrap
from releases import require
import workspace as ws


def optional_flags(folder):
    source = folder / "ComfyUI/comfy/cli_args.py"
    if not source.is_file() or source.resolve() != source or source.stat().st_size > 1024**2:
        return []
    text = source.read_text(encoding="utf8", errors="replace")
    return [flag for flag in ("--offline", "--disable-assets") if re.search(
        r"""add_argument\s*\(\s*["']""" + re.escape(flag) + """["']""", text)]


class LocalOnly(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        raise ValueError("试装服务返回异常重定向。")


def _listed(nodes, option):
    schema = nodes.get(option["type"], {}).get("input", {})
    name = option["field"]
    field = schema.get("required", {}).get(name) or schema.get("optional", {}).get(name)
    if not isinstance(field, list) or not field:
        return False
    items = field[0]
    if not isinstance(items, list):
        items = field[1].get("options") if len(field) > 1 and isinstance(field[1], dict) else []
    return any((x.get("key") if isinstance(x, dict) else x) == option["value"] for x in (items or []))


def check_registry(plan, nodes, extensions):
    require(isinstance(nodes, dict) and nodes and isinstance(extensions, list), "无法读取副本的节点或前端扩展清单。")
    problems, canvases = [], 0
    for row in plan["choices"]:
        name = row["component"]
        for node in row["nodes"]:
            if node not in nodes:
                problems.append(f"{name} 未注册 {node}")
                continue
            module = nodes[node].get("python_module") or ""
            owner = module.removeprefix("custom_nodes.").split(".")[0]
            if module and (not module.startswith("custom_nodes.") or owner.casefold() != name.removesuffix(".py").casefold()):
                problems.append(f"{node} 实际由 {module} 提供，请核对同名节点。")
        for option in row["options"]:
            if not _listed(nodes, option):
                problems.append(f"{name} 未提供 {option['type']}.{option['field']} = {option['value']}")
        if row["canvas"]:
            if any(isinstance(x, str) and f"/{name.casefold()}/" in x.casefold() for x in extensions):
                canvases += 1
            else:
                problems.append(f"{name} 未加载前端扩展。")
    require(not problems, "副本验证未通过 · " + " / ".join(problems[:5]))
    graph = plan["workflow"]
    missing = sorted(set(graph["nodes"]) - nodes.keys())
    unsupported = [f"{o['type']}.{o['field']} = {o['value']}" for o in graph["options"] if not _listed(nodes, o)]
    return dict(registered=len(nodes), matched=len(set(graph["nodes"])) - len(missing),
                options=len(graph["options"]) - len(unsupported), extensions=canvases,
                missing=(missing + unsupported)[:100], pending=graph.get("pending", 0))


def _diagnostics(log):
    with log.open("rb") as stream:
        stream.seek(max(log.stat().st_size - 512 * 1024, 0))
        return stream.read().decode("utf8", errors="replace")


def validate(folder, group, plan):
    bootstrap.session.status("启动副本", "本机临时端口 · 不提交生成任务")
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        port = sock.getsockname()[1]
    client = urllib.request.build_opener(urllib.request.ProxyHandler({}), LocalOnly())

    def read(path, limit=2 * 1024**2):
        with client.open(f"http://127.0.0.1:{port}/{path}", timeout=12) as response:
            body = response.read(limit + 1)
        require(len(body) <= limit, "服务返回内容过大，无法核对。")
        return json.loads(body)

    base = Path(tempfile.mkdtemp(dir=folder))
    try:
        user = base / "user"
        user.mkdir()
        log = base / "startup.log"
        env = ws.child_env(base)
        # The Windows CUDA driver can retain a .gclock handle briefly after process exit.
        # A one-shot import check does not need a persistent kernel compilation cache.
        env.update(PATH=ws.child_env(folder)["PATH"], CUDA_CACHE_DISABLE="1", CUDA_CACHE_PATH=str(base / "cuda"),
                   TRANSFORMERS_OFFLINE="1", HF_HUB_DISABLE_TELEMETRY="1", MPLCONFIGDIR=str(base / "mpl"),
                   XDG_CACHE_HOME=str(base / "cache"), DO_NOT_TRACK="1", PYTHONUNBUFFERED="1")
        args = [folder / "venv/Scripts/python.exe", "-B", "-s", "-E", "-u", "-X", "utf8", "main.py",
                "--listen", "127.0.0.1", "--port", str(port), "--disable-auto-launch", *optional_flags(folder),
                "--user-directory", str(user), "--input-directory", str(base / "input"),
                "--output-directory", str(base / "output"), "--temp-directory", str(base / "temp")]
        if group.get("device") == "cpu" or group["torch"].endswith("+cpu"):
            args.append("--cpu")
        with log.open("wb") as stream:
            proc = subprocess.Popen(args, cwd=folder / "ComfyUI", env=env, stdin=subprocess.DEVNULL,
                                    stdout=stream, stderr=subprocess.STDOUT, creationflags=subprocess.CREATE_NO_WINDOW)
            try:
                deadline = time.monotonic() + 150
                while proc.poll() is None and time.monotonic() < deadline:
                    bootstrap.session.checkpoint()
                    try:
                        stats = read("system_stats")
                        break
                    except OSError:
                        time.sleep(.4)
                else:
                    raise ValueError("副本未能启动，已保留原工作区。\n" + _diagnostics(log)[-1100:])
                argv = stats.get("system", {}).get("argv", [])
                require(str(port) in argv and str(user) in argv and proc.poll() is None, "无法确认副本服务的归属。")
                bootstrap.session.status("核对节点和选项", "检查已注册节点、参数和前端扩展")
                failed = [x.strip() for x in _diagnostics(log).splitlines() if "IMPORT FAILED" in x]
                require(not failed, "副本有插件导入失败 · " + " / ".join(failed[:4]))
                result = check_registry(plan, read("object_info", 64 * 1024**2), read("extensions"))
                queue = read("queue")
                require(proc.poll() is None and not queue["queue_running"] and not queue["queue_pending"],
                        "验证期间服务中断或队列不为空。")
                bootstrap.session.checkpoint()
                return result
            finally:
                if proc.poll() is None:
                    proc.terminate()
                try:
                    proc.wait(timeout=12)
                except subprocess.TimeoutExpired:
                    proc.kill()
                    proc.wait(timeout=10)
    finally:
        ws.discard(base)
