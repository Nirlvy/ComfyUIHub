"""No downloads or external workspaces. Build a small synthetic managed catalog for WPF and CLI checks."""
from pathlib import Path
import hashlib
import json
import os
import sqlite3
import sys
import tempfile
import unittest
from unittest.mock import patch

root = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(root / "src/Backend"))
import bootstrap
import catalog
import downloads
import node_index
import releases
import snapshots
import workspace as ws


def fixture(parent, *, interpreter=False):
    store = parent / ws.DATA_NAME
    store.mkdir(parents=True)
    bootstrap.session = downloads.Downloads(store)
    group = dict(id=ws.uid(), name="CPU 合成", python="3.13.17", torch="2.9.1+cpu", source="ComfyUI 0.41.0",
                 packages={"torch": "2.9.1+cpu"}, plan=ws.package_plan({}), device="cpu", sharedBytes=0,
                 addonsBytes=0)
    for kind in ("python", "torch", "common"):
        layer = store / kind / "synthetic"
        layer.mkdir(parents=True)
        (layer / ("common.txt" if kind == "common" else "fixture.txt")).write_text(kind)
        if interpreter and kind == "python":
            filename, digest = bootstrap.PYTHONS[group["python"]]
            bundled = root / ".tools/bootstrap" / filename
            bootstrap.check(bundled, digest)
            bootstrap.extract(bundled, layer, python=True)
        if kind == "torch":
            if interpreter:
                # Stub for import-path and version checking only. No real tensor operations.
                (layer / "torch.py").write_text('__version__ = "2.9.1+cpu"')
            meta = layer / "torch-2.9.1.dist-info"
            meta.mkdir()
            (meta / "METADATA").write_text("Name: torch\nVersion: 2.9.1+cpu\n")
        key = ws.fingerprint(ws.tree(layer))[0]
        layer.rename(layer.with_name(key))
        group[kind + "Id"] = key

    def make_space(name, plugin_types):
        folder = store / "versions" / ws.uid()
        core = folder / "ComfyUI"
        if interpreter:
            ws.make_env(folder, [store / k / group[k + "Id"] for k in ("python", "torch", "common")], group["python"])
        else:
            (folder / "venv/Lib/site-packages").mkdir(parents=True)
            (folder / "venv/Lib/site-packages/_hub.pth").write_text("# synthetic environment\n")
            (folder / "venv/pyvenv.cfg").write_text("version = 3.13.17\n")
        (core / "custom_nodes").mkdir(parents=True)
        (core / "main.py").write_text("raise RuntimeError('test data must not run')")
        (core / "requirements.txt").write_text("torch\n")
        (core / "comfyui_version.py").write_text('__version__ = "0.41.0"')
        pins = {"ComfyUI": releases.pin("ComfyUI")}
        for plugin, key in plugin_types.items():
            p = core / "custom_nodes" / plugin
            p.mkdir()
            (p / "__init__.py").write_text(f'raise RuntimeError("never execute")\nNODE_CLASS_MAPPINGS = {{"{key}": Widget}}\n')
            (p / "requirements.txt").write_text("torch\n")
            pins[plugin] = dict(repo="test/" + plugin, kind="GitHub", label="v1", digest=ws.fingerprint(ws.tree(p))[0], commit="a"*40)
        work = core / "user/default/workflows"
        (work / "video").mkdir(parents=True)
        (work / "video/a.json").write_text('{"nodes":[{"id":2,"type":"Painter"},{"id":4,"type":"SaveImage"}]}')
        (work / "a.json").write_text('{"1":{"class_type":"Painter","inputs":{}},"2":{"class_type":"SaveImage","inputs":{"images":["1",0]}}}')
        stamp, size = ws.manifest(folder)
        v = dict(id=folder.name, group=group["id"], path=str(folder), plan=ws.package_plan(dict(plugins=list(plugin_types))),
                 sources=pins, manifest=stamp, privateBytes=size, created="2026-01-01 10:10:10", packages={})
        return dict(id=ws.uid(), name=name, current=v["id"], versions=[v], protected=[], bindings={}, locked=[], legacyAssets={})
    a = make_space("插画", {"Brush": "Painter", "Cinema": "Film"})
    b = make_space("视频", {"Brush": "Painter", "Other": "Painter"})
    data = dict(groups=[group], workspaces=[a, b])
    db = sqlite3.connect(store / "catalog.sqlite")
    with db:
        db.execute("CREATE TABLE catalog (id INTEGER PRIMARY KEY,body TEXT NOT NULL)")
        db.execute("INSERT INTO catalog VALUES (1,?)", (json.dumps(catalog.compact(data)),))
    db.close()
    return data


class IndexTests(unittest.TestCase):
    def setUp(self):
        (root / "build/checks").mkdir(parents=True, exist_ok=True)
        temp = tempfile.TemporaryDirectory(dir=root / "build/checks")
        self.addCleanup(temp.cleanup)
        self.parent = Path(temp.name).resolve()
        self.store = self.parent / ws.DATA_NAME
        self.data = fixture(self.parent)
        self.a, self.b = self.data["workspaces"]
        self.folder = self.store / "versions" / self.a["current"]
        self.files = self.folder / "ComfyUI/user/default/workflows"
        self.request = dict(parent=str(self.parent), workspace=self.a["id"], expected=self.a["current"])
        self.scope = dict(locked=[], protected=[], bindings={}, selected=["a.json"], candidates=["Cinema"],
                          files={p.relative_to(self.files).as_posix(): hashlib.sha256(p.read_bytes()).hexdigest()
                                 for p in self.files.rglob("*.json")})

    def run_copy(self):
        return ws.action(dict(self.request, action="slim", name="独立精简", scope=self.scope, plan=dict(plugins=["Cinema"])))

    def unchanged(self):
        self.assertEqual(len(ws.action(dict(parent=str(self.parent), action="list"))["workspaces"]), 2)
        self.assertEqual(len(list((self.store / "versions").iterdir())), 2)

    def test_copy(self):
        with patch.object(ws, "probe", side_effect=AssertionError("runtime must not start")):
            result = self.run_copy()
        self.assertEqual(result["workspaces"][:2], self.data["workspaces"])
        new = result["workspaces"][2]["versions"][0]
        self.assertEqual(new["omittedPlugins"], ["Cinema"])
        self.assertEqual(set(new["sources"]), {"ComfyUI", "Brush"})
        target = Path(new["path"])
        self.assertEqual(new["manifest"], ws.manifest(target)[0])
        self.assertEqual(len(list(target.rglob("a.json"))), 1)
        self.assertEqual(len(list(self.files.rglob("a.json"))), 2)
        self.assertFalse((target / "ComfyUI/custom_nodes/Cinema").exists())
        self.assertFalse((target / "ComfyUI/main.py").samefile(self.folder / "ComfyUI/main.py"))
        self.assertEqual(new["packages"], self.a["versions"][0]["packages"])
        self.assertEqual(ws.action(dict(parent=str(self.parent), action="list"))["workspaces"][2]["current"], new["id"])

    def record_dependencies(self, requirements, manual, protected):
        rev = self.a["versions"][0]
        for name, text in requirements.items():
            plugin = self.folder / "ComfyUI/custom_nodes" / name
            (plugin / "requirements.txt").write_text(text)
            rev["sources"][name]["digest"] = ws.fingerprint(ws.tree(plugin))[0]
        rev["manifest"], rev["privateBytes"] = ws.manifest(self.folder)
        rev["plan"]["extra"] = sorted(manual)
        rev["requested"] = manual
        self.scope["protected"] = self.a["protected"] = ["package:" + key for key in protected]
        with sqlite3.connect(self.store / "catalog.sqlite") as db:
            db.execute("UPDATE catalog SET body=? WHERE id=1", (json.dumps(catalog.compact(self.data)),))
        db.close()
        return rev

    def test_install_after_omitting_a_plugin_with_private_dependencies(self):
        self.add_packages([("movie", "codec"), ("codec", ""), ("paint", ""), ("manual", "")])
        rev = self.record_dependencies({"Cinema": "movie\npaint\n", "Brush": "paint\n"},
                                       {"manual": "manual==1.0"}, ["manual"])
        copy = self.run_copy()["workspaces"][2]
        request = dict(self.request, workspace=copy["id"], expected=copy["current"])
        plugin = self.parent / "Third"
        plugin.mkdir()
        (plugin / "__init__.py").write_text("raise AssertionError('do not import')\n")
        (plugin / "requirements.txt").write_text("torch\n")
        doc = dict(file="a.json", digest=self.scope["files"]["a.json"],
                   choices=[dict(component="Third", local=str(plugin), canvas=True)])
        review = ws.action(dict(request, action="batch-review", workflows=[doc]))["result"]["batch"]
        self.assertEqual(review["issues"], [])
        self.assertEqual(review["downloadBytes"], 0)
        with patch.object(ws, "probe"):
            result = ws.action(dict(request, action="flow-apply", review=review["id"], manageLocal=True))
        self.assertEqual(result["workspaces"][:2], self.data["workspaces"])
        updated = result["workspaces"][2]
        self.assertEqual(updated["protected"], ["package:manual"])
        self.assertEqual(updated["versions"][0]["plan"]["plugins"], ["Brush", "Third"])
        for version in updated["versions"]:
            self.assertEqual(version["packages"], rev["packages"])
            self.assertEqual(version["requested"], rev["requested"])
            self.assertEqual(version["plan"]["extra"], ["codec", "manual", "movie"])

    def test_static(self):
        p = self.folder / "ComfyUI/custom_nodes/Brush"
        self.assertEqual(node_index.declarations(p, [1024, 9]), (["Painter"], ""))
        for code in ["NODE_CLASS_MAPPINGS = make()", "NODE_CLASS_MAPPINGS={'A':C, **others}",
                     "NODE_CLASS_MAPPINGS={'A':C}\nWEB_DIRECTORY='js'", "NODE_CLASS_MAPPINGS={'A':C}\nNODE_CLASS_MAPPINGS.update(other)",
                     "async def comfy_entrypoint(): pass", "broken syntax"]:
            (p / "__init__.py").write_text(code)
            self.assertTrue(node_index.declarations(p, [1024, 9])[1])

    def test_omission_veto(self):
        self.scope["candidates"] = []
        with self.assertRaisesRegex(ValueError, "候选范围"):
            self.run_copy()
        self.scope["candidates"] = ["Cinema"]
        for value in [
            '{"prompt":{"1":{"class_type":"Film"}}}',
            '{"nodes":[{"type":"Film","mode":4}]}',
            '{"nodes":[],"definitions":{"subgraphs":[{"nodes":[{"type":"Film"}]}]}}',
            '{"nodes":[{"type":"X","properties":{"aux_id":"test/Cinema"}}]}',
            '{"nodes":[{"type":"Film","type":"X"}]}'
        ]:
            (self.files / "a.json").write_bytes(value.encode())
            self.scope["files"]["a.json"] = hashlib.sha256(value.encode()).hexdigest()
            with self.assertRaisesRegex(ValueError, "仍引用|重复字段"):
                self.run_copy()
            self.unchanged()

    def test_stale(self):
        for key, change in [("locked", ["Cinema"]), ("protected", ["plugin:Cinema"]), ("bindings", {"Brush":"x/test"})]:
            self.scope[key] = change
            with self.assertRaisesRegex(ValueError, "绑定"):
                self.run_copy()
            self.scope[key] = self.a[key]
        p = self.files / "video/a.json"
        st = p.stat()
        p.write_text(p.read_text().replace("Painter","Changed"))
        os.utime(p, ns=(st.st_atime_ns, st.st_mtime_ns))
        with self.assertRaisesRegex(ValueError, "内容已改变"):
            self.run_copy()
        self.unchanged()

    def test_concurrent_edit(self):
        original = ws.copy_files
        def race(*args):
            original(*args)
            (self.files / "new.json").write_text("{}")
        with patch.object(ws, "copy_files", race), self.assertRaisesRegex(ValueError, "内容已改变"):
            self.run_copy()
        self.unchanged()

    def test_protected(self):
        ws.action(dict(self.request, action="protect", component="plugin:Cinema", locked=True))
        self.scope["protected"] = ["plugin:Cinema"]
        with self.assertRaisesRegex(ValueError, "保护"):
            self.run_copy()
        self.unchanged()

    def review_removal(self, plugin=None, file=None, refs=None):
        scope = dict(self.scope, references=refs or {"a.json": ["Brush"], "video/a.json": ["Brush"]})
        return ws.action(dict(self.request, action="removal-review", component=plugin,
                              name=file, scope=scope))["result"]["removal"]

    def apply_removal(self, plan):
        def make_site(folder, *_):
            path = folder / "venv/Lib/site-packages"
            path.mkdir(parents=True)
            return path
        with patch.object(ws, "make_env", side_effect=make_site), patch.object(ws, "probe"):
            return ws.action(dict(self.request, action="removal-apply", review=plan["id"]))["workspaces"]

    def test_batch_shared_canvas_reference_survives_rename_then_last_detach(self):
        def extension(name):
            path = self.parent / name
            path.mkdir()
            (path / "__init__.py").write_text("raise AssertionError('do not import')\n")
            (path / "requirements.txt").write_text("torch\n")
            return dict(component=name, local=str(path), canvas=True)

        shared, solo = extension("Shared"), extension("Solo")
        docs = [dict(file=f, digest=d, choices=[shared, solo] if f == "a.json" else [shared])
                for f, d in self.scope["files"].items()]
        review = ws.action(dict(self.request, action="batch-review", workflows=docs))["result"]["batch"]
        with patch.object(ws, "probe"):
            space = ws.action(dict(self.request, action="flow-apply", review=review["id"],
                                   manageLocal=True))["workspaces"][0]
        self.request["expected"] = space["current"]
        active = self.store / "versions" / space["current"] / "ComfyUI/user/default/workflows"
        (active / "video/a.json").rename(active / "video/renamed.json")
        self.scope["files"]["video/renamed.json"] = self.scope["files"].pop("video/a.json")
        # No Python node mapping for a front-end extension. Both original digests matter.
        refs = {"a.json": ["Brush"], "video/renamed.json": ["Brush"]}
        # If the edited document uses a canvas control and the provider is unknown, keep both.
        edited = active / "video/renamed.json"
        original = edited.read_bytes()
        edited.write_bytes(b'{"nodes":[{"type":"SetNode"}]}')
        self.scope["files"]["video/renamed.json"] = hashlib.sha256(edited.read_bytes()).hexdigest()
        self.assertFalse(self.review_removal(file="a.json", refs=refs)["id"])
        edited.write_bytes(original)
        self.scope["files"]["video/renamed.json"] = hashlib.sha256(original).hexdigest()
        plan = self.review_removal(file="a.json", refs=refs)
        self.assertEqual(plan["plugins"], ["Solo"])
        self.assertTrue(any("Shared" in r and "video/renamed.json" in r for r in plan["retained"]))

        space, control = self.apply_removal(plan)
        self.assertEqual(control["current"], self.b["current"])
        self.request["expected"] = space["current"]
        self.scope["files"].pop("a.json")
        refs.pop("a.json")
        self.assertEqual(self.review_removal(file="video/renamed.json", refs=refs)["plugins"], ["Shared"])

    def test_uninstall_rechecks_scope_and_preserves_history(self):
        self.assertFalse(self.review_removal(plugin="Brush")["id"])
        self.assertFalse(self.review_removal(file="video/a.json")["id"])  # no installation provenance
        plan = self.review_removal(plugin="Cinema")
        self.assertEqual(plan["plugins"], ["Cinema"])
        apply = dict(self.request, action="removal-apply", review=plan["id"])
        target = self.files / "a.json"
        original = target.read_bytes()
        target.write_bytes(original + b" ")
        self.assertRaisesRegex(ValueError, "重新预览", ws.action, apply)
        self.unchanged()
        target.write_bytes(original)
        updated, other = self.apply_removal(plan)
        self.assertEqual(other["current"], self.b["current"])
        self.assertEqual(updated["snapshots"][0]["revision"], self.a["current"])
        rev = updated["versions"][0]
        self.assertEqual(rev["plan"]["plugins"], ["Brush"])
        self.assertFalse((Path(rev["path"]) / "ComfyUI/custom_nodes/Cinema").exists())
        self.assertTrue((self.folder / "ComfyUI/custom_nodes/Cinema").exists())
        self.assertEqual(snapshots.preference_state(Path(rev["path"])), snapshots.preference_state(self.folder))

    def test_uninstall_veto_for_ambiguous_metadata_and_hidden_subgraphs(self):
        self.assertFalse(self.review_removal(plugin="Cinema", refs={"video/a.json": ["?"], "a.json": []})["id"])
        (self.files / "video/a.json").rename(self.files / "video/renamed.json")
        self.scope["files"]["video/renamed.json"] = self.scope["files"].pop("video/a.json")
        refs = {"a.json": [], "video/renamed.json": []}
        self.assertFalse(self.review_removal(plugin="Brush", refs=refs)["id"])
        content = b'{"nodes":[{"type":"SaveImage"}],"definitions":{"subgraphs":[{"nodes":[{"type":"Film"}]}]}}'
        (self.files / "a.json").write_bytes(content)
        self.scope["files"]["a.json"] = hashlib.sha256(content).hexdigest()
        self.assertFalse(self.review_removal(plugin="Cinema", refs=refs)["id"])
        self.unchanged()

    def test_canvas_veto_matches_provider_and_exact_kj_control(self):
        # Existing component names may differ from their pinned or manually bound repositories.
        rev = self.a["versions"][0]
        rev["sources"]["Brush"]["repo"] = "kijai/COMFYUI-KJNodes"
        self.a["bindings"]["Cinema"] = "rgthree/rgthree-comfy"
        rev["workflowOrigins"] = {
            name: dict(file="a.json", digest=self.scope["files"]["a.json"], source=rev["sources"][name]["digest"],
                       canvas=True, options=[], nodes=[]) for name in ("Brush", "Cinema")
        }
        with sqlite3.connect(self.store / "catalog.sqlite") as db:
            db.execute("UPDATE catalog SET body=? WHERE id=1", (json.dumps(catalog.compact(self.data)),))
        db.close()
        for types, expected in [
            (["GetNode"], ["Cinema"]),
            (["SetNode"], ["Cinema"]),
            (["Label (rgthree)"], ["Brush"]),
            (["Reroute (rgthree)", "GetNode"], []),
            (["MyGetNode", "SetNodeV2"], ["Brush", "Cinema"]),
        ]:
            with self.subTest(types=types):
                content = json.dumps({"nodes": [{"type": t} for t in types]}).encode()
                (self.files / "video/a.json").write_bytes(content)
                self.scope["files"]["video/a.json"] = hashlib.sha256(content).hexdigest()
                plan = self.review_removal(file="a.json", refs={"a.json": [], "video/a.json": []})
                self.assertEqual(plan["plugins"], expected)
        self.unchanged()

    def test_keep_for_casefolded_reference_or_legacy_group_override(self):
        refs = {"a.json": [], "video/a.json": ["cINEMA"]}
        self.assertFalse(self.review_removal(plugin="Cinema", refs=refs)["id"])
        refs["video/a.json"] = []
        content = (b'{"nodes":[{"type":"workflow/Old"}],'
                   b'"extra":{"groupNodes":{"Old":{"nodes":[{"type":"SaveImage"}]}}}}')
        (self.files / "video/a.json").write_bytes(content)
        self.scope["files"]["video/a.json"] = hashlib.sha256(content).hexdigest()
        self.assertFalse(self.review_removal(plugin="Cinema", refs=refs)["id"])
        self.unchanged()

    def test_retain_locked_and_protected_plugins(self):
        for action, key in (("lock", "Cinema"), ("protect", "plugin:Cinema")):
            ws.action(dict(self.request, action=action, component=key, locked=True))
            self.assertFalse(self.review_removal(plugin="Cinema")["id"])
            ws.action(dict(self.request, action=action, component=key, locked=False))

    def add_packages(self, packages):
        rev = self.a["versions"][0]
        site = self.folder / "venv/Lib/site-packages"
        for name, child in packages:
            meta = site / (name + "-1.0.dist-info")
            meta.mkdir()
            deps = "Requires-Dist: " + child + "\n" if child else ""
            (meta / "METADATA").write_text(f"Name: {name}\nVersion: 1.0\n" + deps)
            size = (meta / "METADATA").stat().st_size
            (meta / "RECORD").write_bytes(f"{meta.name}/METADATA,,{size}\n{meta.name}/RECORD,,\n".encode())
            rev["packages"][name] = "1.0"

    def test_unrelated_removal_does_not_make_temporary_protection_permanent(self):
        self.add_packages([("paint", "color"), ("color", ""), ("movie", "codec"), ("codec", "encoder"),
                           ("encoder", ""), ("manual", ""), ("orphan", "")])
        content = b'{"nodes":[{"id":1,"type":"SaveImage"}]}'
        for file in self.scope["files"]:
            (self.files / file).write_bytes(content)
            self.scope["files"][file] = hashlib.sha256(content).hexdigest()
        refs = {file: [] for file in self.scope["files"]}
        rev = self.record_dependencies({"Brush": "paint\n", "Cinema": "movie\n"},
                                       {"manual": "manual==1.0"}, ["codec", "color", "paint"])

        # Cinema is the last owner of protected codec. Brush still needs paint and color.
        plan = self.review_removal(plugin="Cinema", refs=refs)
        self.assertEqual(plan["packages"], ["movie"])
        updated, other = self.apply_removal(plan)
        self.assertEqual(other, self.b)
        self.assertEqual(updated["protected"], self.a["protected"])
        self.request["expected"] = updated["current"]
        for name in ["paint", "color"]:
            ws.action(dict(self.request, action="protect", component="package:" + name, locked=False))
        plan = self.review_removal(plugin="Brush", refs=refs)
        self.assertEqual(plan["packages"], ["color", "paint"])
        updated, other = self.apply_removal(plan)
        self.assertEqual(other, self.b)
        self.assertEqual(updated["protected"], ["package:codec"])
        active = updated["versions"][0]
        self.assertEqual(active["plan"]["extra"], ["codec", "manual", "orphan"])
        self.assertEqual(active["requested"], rev["requested"])
        self.assertEqual(set(active["packages"]), {"codec", "encoder", "manual", "orphan"})

    def test_remove_only_dependencies_losing_their_last_owner(self):
        self.add_packages([("standalone", "indirect"), ("indirect", ""), ("protected", "keepchild"),
                           ("keepchild", ""), ("orphan", ""), ("exclusive", "unique"), ("unique", "")])
        # A manual root still counts if the user removed its protection flag.
        self.record_dependencies({"Cinema": "exclusive\nindirect\nprotected\n"},
                                 {"standalone": "standalone"}, ["protected"])
        plan = self.review_removal(plugin="Cinema")
        self.assertEqual(plan["packages"], ["exclusive", "unique"])
        self.assertTrue(any("orphan" in line for line in plan["retained"]))


if __name__ == "__main__":
    if sys.argv[1:] == ["--fixture"]:
        parent = root / "build/checks/workflow-ui-08"
        parent.mkdir(parents=True, exist_ok=False)
        fixture(parent)
    else:
        unittest.main()
