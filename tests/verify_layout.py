"""Check a local portable release and the relocated development samples, without changing them."""
from pathlib import Path
import json
import sqlite3
import subprocess
from xml.etree import ElementTree
import zipfile

root = Path(__file__).resolve().parents[1]
gpu = root / "本机试用/GPU"
cpu = root / "测试样本/CPU-多工作区"
exe = gpu / "ComfyUI.Hub.exe"
version = ElementTree.parse(root / "src/Desktop/Hub.csproj").findtext("PropertyGroup/Version")
archive = root / f"dist/ComfyUI-Hub-{version}-win-x64.zip"


def query(*args, data=None):
    result = subprocess.run([exe, *args], input=json.dumps(data) if data else None, capture_output=True,
                            encoding="utf-8", cwd=root, timeout=150)
    assert result.returncode == 0, result.stderr
    return json.loads(result.stdout)


with zipfile.ZipFile(archive) as z:
    for entry in z.infolist():
        path = gpu / Path(entry.filename).relative_to("ComfyUI-Hub")
        assert path.is_relative_to(gpu) and path.resolve() == path
        assert path.read_bytes() == z.read(entry), entry.filename
    assert {p.name for p in gpu.glob("*.exe")} == {exe.name} and not list(gpu.glob("*.dll"))
    print("Verified", len(z.namelist()), "files identical to portable release", flush=True)

for parent in (gpu, cpu):
    store = parent / "ComfyUI-HubData"
    db = store / "catalog.sqlite"
    before = db.read_bytes()
    data = query("--workspace", data={"parent": str(parent), "action": "list"})
    assert data["workspaces"]
    with sqlite3.connect(db.as_uri() + "?mode=ro", uri=True) as conn:
        assert conn.execute("PRAGMA quick_check").fetchone() == ("ok",)
    conn.close()
    for item in data["workspaces"]:
        for revision in item["versions"]:
            path = store / "versions" / revision["id"]
            assert path == Path(revision["path"]) and path.is_dir()
            venv = path / "venv"
            for name in ("pyvenv.cfg", "Lib/site-packages/_hub.pth"):
                assert str(store) in (venv / name).read_text(encoding="utf8")
        rev = next(v for v in item["versions"] if v["id"] == item["current"])
        report = query("--inspect", rev["path"])
        actual = {p["name"] for p in report["data"]["plugins"] if p["enabled"]}
        assert actual == rev["sources"].keys() - {"ComfyUI"}, (item["name"], actual, rev["sources"].keys())
        group = next(g for g in data["groups"] if g["id"] == rev["group"])
        assert report["python"] == group["python"]
        packages = [p for p in report["data"]["packages"] if p["version"]]
        assert any(p["name"] == "torch" and p["version"] == group["torch"] for p in packages)
        assert len(packages) == len(group["packages"]) + len(rev["packages"])
        print(parent.name, item["name"], group["torch"], len(packages), "packages", sorted(actual), flush=True)
    assert before == db.read_bytes()
print("PASS relocated catalogs, effective plugins, runtime references and read-only inspection")
