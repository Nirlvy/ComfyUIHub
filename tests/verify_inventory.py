"""End-to-end checks for a published build, with inert fixtures and no working target Python."""
from pathlib import Path
import json
import subprocess
import sys
import tempfile


def put(path, data):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(data, encoding="utf-8", newline="")


def observe(exe, root, selection=None):
    args = ["--inspect", root] if selection is None else ["--plan", root, *selection]
    run = subprocess.run([exe, *args], capture_output=True, timeout=40, encoding="utf-8")
    if run.returncode:
        raise RuntimeError(run.stderr or f"inspect returned {run.returncode}")
    return json.loads(run.stdout)


def snapshot(root):
    return {p.relative_to(root): (p.read_bytes(), p.stat().st_mtime_ns) for p in root.rglob("*") if p.is_file()}


def verify(exe, root):
    core, py = root / "ComfyUI", root / "python"
    nodes = core / "custom_nodes"
    pkgs = py / "Lib/site-packages"
    put(py / "include/patchlevel.h", '#define PY_VERSION "3.11.7"\n')
    poison = "raise RuntimeError('must not execute target')"
    put(core / "main.py", poison)
    put(core / "requirements.txt", "Other>=3\n")
    put(core / "comfyui_version.py", '__version__ = "0.10.20"\n' + poison)
    put(nodes / "本地节点" / "install.py", poison)
    put(nodes / "本地节点" / "__init__.py", poison)
    put(nodes / "本地节点" / "requirements.txt",
        'Foo_Bar[x]>=2\nOther>=3\nMismatch>=2\nLegacy; python_version < "3.12"\n'
        'Future; python_version >= "3.12"\nPrivate @ https://token:secret@example.invalid/path\n')
    put(nodes / "本地节点" / "pyproject.toml", '[project]\ndependencies = ["from-project", "nested>=2"]\n')
    put(nodes / "git" / ".git/HEAD", "ref: refs/heads/main\n")
    put(nodes / "git" / ".git/packed-refs", "a"*40 + " refs/heads/main\n")
    put(nodes / "git" / ".git/config", '[remote "origin"]\nurl = https://user:secret@github.com/name/repo\n')
    put(nodes / "git" / "requirements.txt", "Other>=4\n")
    put(nodes / "inactive.disabled" / "requirements.txt", "Other<1\n")
    put(nodes / "脚本.py", poison)
    put(pkgs / "foo_bar-2.1.dist-info/METADATA",
        'Name: Foo-Bar\nVersion: 2.1\nRequires-Dist: nested<2; extra == "x"\nRequires-Dist: cycle\n')
    put(pkgs / "cycle-1.dist-info/METADATA", "Name: cycle\nVersion: 1\nRequires-Dist: foo-bar\n")
    put(pkgs / "Mismatch-1.dist-info/METADATA", "Name: Mismatch\nVersion: 1\n")
    put(pkgs / "other-4.dist-info/METADATA", "Name: Other\nVersion: 4\n")
    put(pkgs / "other-4.dist-info/RECORD", "common/data,,120\nother/a,,35\n../Scripts/a.exe,,3000\n")
    put(pkgs / "cycle-1.dist-info/RECORD", "common/data,,120\ncycle/a,,10\n")
    put(pkgs / "trigger.pth", "import nosuchpackage")
    put(py / "Scripts/pip.exe", '#!"C:\\not here\\python.exe"\r\n')
    before = snapshot(root)
    result = observe(exe, core)
    assert before == snapshot(root)
    assert result["python"] == "3.11.7" and result["core"] == "0.10.20"
    assert "secret" not in json.dumps(result)
    assert len(result["data"]["plugins"]) == 4
    assert any(i["revision"] == "a"*40 for i in result["data"]["plugins"])
    by_name = {x["name"]: x for x in result["data"]["packages"]}
    assert "legacy" in by_name and "future" not in by_name
    assert "from-project" in by_name
    assert by_name["nested"]["status"] == "版本冲突" and len(by_name["nested"]["conflict"]) == 2
    assert by_name["mismatch"]["status"] == "版本不满足"
    assert by_name["other"]["status"] == "满足已知要求"
    assert set(by_name["other"]["owners"]) == {"git", "本地节点", "ComfyUI 本体"}
    assert by_name["foo-bar"]["status"] == "满足已知要求"
    assert result["launchers"][0]["status"] == "指向其他路径", result["launchers"]
    bare = observe(exe, root, [])["data"]
    assert not bare["plugins"]
    kept = {p["name"]: p for p in bare["packages"] if p["owners"]}
    assert list(kept) == ["other"] and kept["other"]["recordBytes"] == 155
    assert sum(p["recordBytes"] or 0 for p in bare["packages"]) == 165
    selected = observe(exe, root, ["本地节点"])["data"]
    assert len(selected["plugins"]) == 1
    selected_names = {p["name"] for p in selected["packages"] if p["owners"]}
    assert {"other", "foo-bar", "nested", "cycle", "legacy"}.issubset(selected_names)
    assert "future" not in selected_names
    assert next(p for p in selected["packages"] if p["name"] == "nested")["status"] == "版本冲突"
    inactive = subprocess.run([exe, "--plan", root, "inactive.disabled"], capture_output=True, timeout=30)
    assert inactive.returncode != 0 and not inactive.stdout
    assert before == snapshot(root)
    print("PASS: selection, exclusion, shared RECORD paths, disabled source, dependency closure")
    print("PASS: read-only fixture, Unicode path, broken Python, flags, extras, cycle, Git, redaction, launchers")
    bad = subprocess.run([exe, "--inspect", root.parent], capture_output=True, timeout=30)
    assert bad.returncode != 0 and not bad.stdout
    print("PASS: invalid directory rejected")


if __name__ == "__main__":
    exe = Path(sys.argv[1]).resolve(strict=True)
    with tempfile.TemporaryDirectory(prefix="Hub 检查 ", dir=Path("build/checks").resolve()) as tmp:
        verify(exe, Path(tmp))
    if len(sys.argv) > 2:
        report = observe(exe, sys.argv[2])
        data = report["data"]
        print("Read-only scan", report["python"], report["core"], len(data["plugins"]),
              sum(bool(p["version"]) for p in data["packages"]))
        for p in data["packages"]:
            if "opencv" in p["name"] or p["status"] not in ("满足已知要求", "未找到引用"):
                print(p["name"], p["version"], p["flags"])
        for status in sorted({x["status"] for x in report["launchers"]}):
            print(status, sum(x["status"] == status for x in report["launchers"]))
