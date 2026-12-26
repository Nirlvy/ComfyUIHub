"""Static analysis only. The selected installation is data, never an import or command target."""
import csv
import json
import os
import re
import sys
import tomllib
from collections import defaultdict, deque
from email.parser import Parser
from pathlib import Path

from packaging.markers import default_environment
from packaging.requirements import Requirement, InvalidRequirement
from packaging.specifiers import SpecifierSet, InvalidSpecifier
from packaging.utils import canonicalize_name, InvalidName
from packaging.version import Version, InvalidVersion


def name_of(requirement):
    return canonicalize_name(requirement.name)


def local(path):
    return not (path.is_symlink() or path.is_junction())


def display_repo(address):
    # Only display known public hosting paths, never userinfo, query strings or local paths.
    match = re.fullmatch(r"(?:https?://|git@|ssh://git@)(github\.com|gitlab\.com|gitee\.com)[:/]"
                         r"([a-zA-Z0-9_.-]+/[a-zA-Z0-9_.-]+?)(?:\.git)?/?", address, re.I)
    return "/".join(match.groups()) if match else ""


class Inventory:
    def __init__(self, root, python_version):
        self.root = root
        self.core = root / "ComfyUI"
        self.site = root / "python" / "Lib" / "site-packages"
        self.py = python_version
        self.notes = []
        self.plugins = []
        self.installed = {}
        self.metadata = {}
        self.dist_dirs = {}
        self.ambiguous = set()
        self.roots = []
        self.env = default_environment()
        self.env.update(python_full_version=python_version, implementation_version=python_version,
                        python_version=".".join(python_version.split(".")[:2]))
        self.invalid = set()

    def note(self, title, reason):
        if len(self.notes) < 1200:
            self.notes.append(f"{title}　{reason}")

    def allowed(self, path):
        current = self.root
        for part in path.relative_to(self.root).parts:
            current /= part
            if not local(current):
                self.note(current.name, "目录联接或符号链接，已跳过")
                return False
        return True

    def read(self, path, limit=2_000_000):
        if not self.allowed(path):
            return ""
        try:
            with path.open("rb") as stream:
                data = stream.read(limit + 1)
            if len(data) > limit:
                raise ValueError("size")
            return data.decode("utf-8-sig")
        except FileNotFoundError:
            return ""
        except (OSError, ValueError):
            self.note(path.relative_to(self.root), "文件过大、无法访问或编码异常，未解析")
            return ""

    def installed_packages(self):
        if not self.allowed(self.site) or not self.site.is_dir():
            self.note("Python", "未找到可读取的 Lib/site-packages，不能确认安装状态")
            return False
        for folder in sorted(self.site.glob("*.dist-info")):
            data = self.read(folder / "METADATA", 8_000_000)
            if not data:
                self.note(folder.name, "未读到发行包元数据")
                continue
            info = Parser().parsestr(data.split("\n\n", 1)[0], headersonly=True)
            try:
                name = canonicalize_name(info["Name"] or "", validate=True)
                version = str(Version(info["Version"] or ""))
            except (ValueError, InvalidName):
                self.note(folder.name, "发行名或版本无效")
                continue
            if name in self.installed:
                self.ambiguous.add(name)
                self.note(name, "发现多份元数据，请确认实际加载版本")
                continue
            self.installed[name] = version
            self.metadata[name] = info
            self.dist_dirs[name] = folder
        return bool(self.installed)

    def requirement(self, raw, title):
        try:
            req = Requirement(raw)
            if req.url:
                self.note(title, f"{name_of(req)} 使用直接来源，未联网核实")
                self.invalid.add(name_of(req))
            return req
        except (InvalidRequirement, TypeError, ValueError):
            self.note(title, "包含选项、嵌套引用、非标准依赖或无法解析的声明，待核对")
            return None

    def active(self, req, extras, title):
        if not req.marker:
            return True
        if not self.py and re.search(r"(python_version|python_full_version|implementation_version)", str(req.marker)):
            self.note(title, "缺少目标 Python 版本，条件依赖待确认")
            return False
        try:
            return any(req.marker.evaluate({**self.env, "extra": extra}) for extra in ("", *extras))
        except (ValueError, KeyError, TypeError, ArithmeticError, LookupError):
            self.note(title, "条件表达式待确认")
            return False

    def declarations(self, path, owner, enabled):
        project, methods, declared = {}, [], []
        deps = self.read(path / "requirements.txt")
        if deps:
            methods.append("requirements.txt")
            for i, line in enumerate(deps.splitlines(), 1):
                line = re.sub(r"\s+#.*", "", line).strip()
                if line and not line.startswith("#"):
                    declared.append((line, f"requirements.txt:{i}"))
        data = self.read(path / "pyproject.toml")
        if data:
            methods.append("pyproject.toml")
            try:
                project = tomllib.loads(data).get("project", {})
                if not isinstance(project, dict) or not isinstance(project.get("dependencies", []), list):
                    raise ValueError()
                declared.extend((dep, "pyproject.toml") for dep in project.get("dependencies", []))
                if "dependencies" in project.get("dynamic", []):
                    self.note(owner, "依赖由构建过程动态生成，未执行")
            except (ValueError, TypeError, RecursionError):
                self.note(owner, "pyproject.toml 无法完整读取")
                project = {}
        python = project.get("requires-python")
        if python and self.py:
            try:
                if not isinstance(python, str) or not SpecifierSet(python).contains(self.py, prereleases=True):
                    self.note(owner, f"要求 Python {str(python)[:90]}，当前为 {self.py}")
            except (TypeError, InvalidSpecifier, InvalidVersion):
                self.note(owner, "Python 版本要求无法解析")
        setup = path / "install.py"
        if self.allowed(setup) and setup.is_file():
            methods.append("install.py")
            self.note(owner, "有安装脚本，未执行，依赖可能不完整")
        unique = set()
        for raw, source in declared:
            req = self.requirement(raw, f"{owner} · {source}") if isinstance(raw, str) else None
            if req and self.active(req, (), owner):
                unique.add(f"{name_of(req)}  ·  直接来源" if req.url else str(req))
                if enabled:
                    self.roots.append((owner, req, source))
        if not methods:
            self.note(owner, "无可识别的依赖声明")
        return project, methods, sorted(unique)

    def plugins_from(self, directory, disabled=False, selected=None):
        if not self.allowed(directory) or not directory.is_dir():
            return
        for path in sorted(directory.iterdir()):
            if not self.allowed(path):
                continue
            if path.name == ".disabled" and path.is_dir() and not disabled:
                self.plugins_from(path, True, selected)
                continue
            if path.name.startswith(".") or path.name == "__pycache__":
                continue
            off = disabled or path.name.endswith(".disabled")
            script = path.is_file() and path.name.removesuffix(".disabled").lower().endswith(".py")
            if not path.is_dir() and not script:
                continue
            title = path.relative_to(self.core / "custom_nodes").as_posix()
            if selected is not None and title not in selected:
                continue
            if selected is not None and (off or script):
                self.note(title, "停用插件或独立脚本需人工核对")
            project, methods, deps = ({}, [], []) if script else self.declarations(path, title, not off)
            version = project.get("version", "")
            version = version[:80] if isinstance(version, str) else ""
            info = project.get("urls")
            url = next((v for k, v in info.items() if k.lower() in ("repository", "source") and isinstance(v, str)), "") if isinstance(info, dict) else ""
            repo = display_repo(url)
            revision, kind = "", "独立脚本" if script else "本地目录"
            if not script:
                git = path / ".git"
                if self.allowed(git) and git.exists():
                    kind = "Git"
                    if git.is_dir():
                        head = self.read(git / "HEAD").strip()
                        ref = head.removeprefix("ref: ")
                        if head.startswith("ref: ") and re.fullmatch(r"refs/[\w./-]+", ref) and ".." not in ref:
                            head = self.read(git / ref).strip()
                            if not head:
                                head = next((l.split(" ")[0] for l in self.read(git / "packed-refs").splitlines()
                                             if l.endswith(" " + ref)), "")
                        if re.fullmatch(r"[0-9a-fA-F]{40}|[0-9a-fA-F]{64}", head):
                            revision = head
                        config = self.read(git / "config")
                        origin = re.search(r'(?im)^\s*\[remote\s+"origin"\]\s*$([^[]*)', config)
                        address = re.search(r"(?im)^\s*url\s*=\s*(.+)$", origin[1]) if origin else None
                        repo = display_repo(address[1].strip()) if address else ""
                    if not revision:
                        self.note(title, "Git 修订未知，未跟随外部工作树")
                elif self.allowed(path / ".tracking") and (path / ".tracking").is_file():
                    kind = "注册表候选"
                elif repo:
                    kind = "声明仓库"
            pin = getattr(self, "sources", {}).get(title)
            if pin:
                revision = pin["commit"]
                kind = pin["kind"]
                repo = self.bindings.get(title) or pin["repo"]
                if repo:
                    repo = "github.com/" + repo
                if not revision and not version:
                    version = pin["label"]
            self.plugins.append(dict(name=title, kind=kind, enabled=not off, version=version,
                                     revision=revision, repository=repo, declarations=methods, requires=deps))


    def graph(self):
        owners = defaultdict(dict)
        constraints = defaultdict(set)
        via = defaultdict(dict)
        expanded = set()
        children = {}
        queue = deque((owner, req, file, ()) for owner, req, file in self.roots)
        while queue:
            owner, req, file, trail = queue.popleft()
            name = name_of(req)
            spec = str(req.specifier)
            constraints[name].add(spec)
            chain = " → ".join((owner, *trail, name + spec)) + f"  ·  {file}"
            owners[name].setdefault(owner, chain)
            # A second declaration on a different path may be the one imposing the conflicting bound.
            via[name].setdefault((owner, trail[-1] if trail else "", spec, file), chain)
            key = name, tuple(sorted(req.extras))
            if (owner, key) in expanded or name not in self.metadata or name in self.ambiguous:
                continue
            expanded.add((owner, key))
            if len(expanded) > 50000:
                raise ValueError("依赖图过大，已停止扫描")
            if key not in children:
                edges = []
                for raw in self.metadata[name].get_all("Requires-Dist", []):
                    child = self.requirement(raw, name)
                    if child and self.active(child, key[1], name):
                        edges.append(child)
                children[key] = edges
            for child in children[key]:
                queue.append((owner, child, f"{name} · METADATA", (*trail, name)))
        return owners, constraints, via

    def distribution_files(self, name):
        """Read package-relative RECORD rows as data. Never resolve a RECORD path against the host."""
        source = self.read(self.dist_dirs[name] / "RECORD", 16_000_000)
        if not source:
            return {}
        result = {}
        try:
            for row in csv.reader(source.splitlines(), strict=True):
                if len(row) != 3:
                    return {}
                path = row[0].replace("\\", "/")
                parts = path.split("/")
                if ("__pycache__" in parts or path.endswith((".pyc", ".pyo")) or ":" in path
                        or any(p in ("", ".", "..") or p.endswith((" ", ".")) or os.path.isreserved(p)
                               for p in parts)):
                    continue
                if row[2].isascii() and row[2].isdigit() and len(row[2]) < 14:
                    result[path] = int(row[2])
                elif path.endswith(".dist-info/RECORD"):
                    result[path] = len(source.encode("utf8"))
        except csv.Error:
            return {}
        return result

    def measure(self, packages):
        # Count a shared file once, preferring a required distribution when owners overlap.
        seen = set()
        for package in sorted(packages, key=lambda item: not item["owners"]):
            name = package["name"]
            if name not in self.dist_dirs or name in self.ambiguous:
                continue
            files = self.distribution_files(name)
            if files:
                size = 0
                for path, count in files.items():
                    key = path.casefold()
                    if key not in seen:
                        size += count
                        seen.add(key)
                package["recordBytes"] = size

    def analyze(self, plan=None):
        available = self.installed_packages()
        self.declarations(self.core, "ComfyUI 本体", True)
        selected = None
        if plan is not None:
            selected = set(plan["plugins"])
            if not self.roots:
                raise ValueError("未识别到本体依赖，不能生成精简清单")
            if not plan["includeResources"]:
                self.roots = [(owner, req, src) for owner, req, src in self.roots
                              if name_of(req) not in {"comfyui-embedded-docs", "comfyui-workflow-templates"}]
            for item in set(plan["extra"]):
                name = canonicalize_name(item, validate=True)
                if name not in self.installed:
                    raise ValueError("指定的额外包不在安装记录中")
                self.roots.append(("额外保留", Requirement(name), "用户选择"))
        else:
            for line in getattr(self, "manual", {}).values():
                self.roots.append(("手动安装", Requirement(line), "工作区"))
        self.plugins_from(self.core / "custom_nodes", selected=selected)
        if selected is not None and {p["name"] for p in self.plugins if p["enabled"]} != selected:
            raise ValueError("所选插件不存在或已停用，请重新盘点")
        owners, constraints, evidence = self.graph()
        packages = []
        for name in sorted(set(self.installed) | set(owners)):
            installed = self.installed.get(name, "")
            spec = ",".join(sorted({part for spec in constraints[name] for part in spec.split(",") if part}))
            conflict = []
            flags = []
            if name in self.ambiguous or name in self.invalid:
                flags.append("待核对")
            try:
                combined = SpecifierSet(spec)
                if combined.is_unsatisfiable():
                    flags.insert(0, "版本冲突")
                    # Remove redundant declarations only while the remaining set is still inconsistent.
                    examples = {}
                    for (_, _, requirement, _), trace in evidence[name].items():
                        if requirement:
                            examples.setdefault(requirement, trace)
                    if len(examples) <= 64:
                        for bound in list(examples):
                            rest = ",".join(k for k in examples if k != bound)
                            if rest and SpecifierSet(rest).is_unsatisfiable():
                                del examples[bound]
                    conflict = list(examples.values())
                if not installed:
                    flags.append("未安装" if available else "未知")
                elif name not in self.ambiguous and not combined.contains(installed, prereleases=True):
                    flags.append("版本不满足")
                python_req = self.metadata.get(name, {}).get("Requires-Python", "")
                if python_req:
                    if not self.py:
                        flags.append("Python 未知")
                    elif not SpecifierSet(python_req).contains(self.py):
                        flags.append("Python 不兼容")
            except (InvalidSpecifier, InvalidVersion, ValueError):
                flags.append("待核对")
                self.note(name, "版本条件无法完整判断")
            if not flags:
                flags.append("满足已知要求" if owners[name] else "未找到引用")
            packages.append(dict(name=name, version=installed, status=flags[0], flags=flags,
                                 constraint=spec, conflict=conflict, owners=list(owners[name]), paths=list(evidence[name].values())))
        if plan is not None:
            self.measure(packages)
        return dict(plugins=self.plugins, packages=packages, notes=list(dict.fromkeys(self.notes)))


def main():
    request = json.loads(sys.stdin.buffer.read(65536))
    if request["protocol"] != 1:
        raise ValueError("Unsupported protocol")
    root = Path(request["root"])
    if (root / "venv").is_dir():
        from workspace import managed_inventory
        inventory = managed_inventory(root)
    else:
        inventory = Inventory(root, request["python"])
    result = inventory.analyze(request.get("plan"))
    if request.get("plan") is None and (root / "venv").is_dir():
        import node_index
        node_index.collect(inventory.core / "custom_nodes", result["plugins"])
        # For per-workspace estimates only read RECORDs from this private layer.
        site = root / "venv/Lib/site-packages"
        inventory.measure([p for p in result["packages"] if p["name"] in inventory.dist_dirs
                           and inventory.dist_dirs[p["name"]].parent == site])
    sys.stdout.buffer.write(json.dumps(dict(protocol=1, python=inventory.py, **result), ensure_ascii=False).encode("utf-8") + b"\n")


if __name__ == "__main__":
    main()
