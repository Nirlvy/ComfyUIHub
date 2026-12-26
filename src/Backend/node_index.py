"""Read entry-point declarations as data. Never import plugins or evaluate expressions."""
import ast
from pathlib import Path


def declarations(path: Path, budget):
    """Return literal keys and a reason to keep plugins with unobservable behaviour."""
    try:
        entry = path if path.is_file() else path / "__init__.py"
        if entry.is_symlink() or entry.is_junction() or entry.resolve(strict=True) != entry:
            return [], "入口无法核对"
        if entry.stat().st_size > min(512 * 1024, budget[0]):
            return [], "静态索引超限"
        with entry.open("rb") as src:
            content = src.read(512 * 1024 + 1)
        budget[0] -= len(content)
        if len(content) > 512 * 1024 or budget[0] < 0:
            return [], "静态索引超限"
        tree = ast.parse(content.decode("utf-8-sig"))
        keys = set()
        name = "NODE_CLASS_MAPPINGS"
        names = [n.id for n in ast.walk(tree) if isinstance(n, ast.Name)]
        reason = ""
        if path.is_file() or "WEB_DIRECTORY" in names or any((path / f).exists() for f in
                ("web", "js", "install.py", "prestartup_script.py")):
            reason = "单脚本、前端或安装逻辑"
        if names.count(name) != 1 or "comfy_entrypoint" in names or any(
                isinstance(n, (ast.AsyncFunctionDef, ast.FunctionDef)) and n.name == "comfy_entrypoint"
                for n in tree.body):
            reason = reason or "动态或间接注册"
        for stmt in tree.body:
            if not isinstance(stmt, (ast.Assign, ast.AnnAssign)):
                continue
            targets = stmt.targets if isinstance(stmt, ast.Assign) else [stmt.target]
            if not any(isinstance(t, ast.Name) and t.id == name for t in targets):
                continue
            if not isinstance(stmt.value, ast.Dict):
                reason = "动态映射"
                continue
            for key in stmt.value.keys:
                if not (isinstance(key, ast.Constant) and isinstance(key.value, str)
                        and 0 < len(key.value) <= 180 and key.value.isprintable()):
                    reason = "含动态键"
                    continue
                keys.add(key.value)
                if len(keys) > 2048 or len(keys) > budget[1]:
                    return [], "节点索引超限"
        budget[1] -= len(keys)
        return sorted(keys), reason or ("" if keys else "未找到静态声明")
    except (OSError, ValueError, SyntaxError, RecursionError, OverflowError, RuntimeError):
        return [], "入口无法解析"


def collect(directory, plugins):
    budget = [16 * 1024**2, 12000]
    for plugin in plugins:
        if plugin["enabled"]:
            plugin["nodeTypes"], plugin["keepReason"] = declarations(directory / plugin["name"], budget)
