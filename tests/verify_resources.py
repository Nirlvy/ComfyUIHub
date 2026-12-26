"""Offline checks for the 0.7 catalog, workspace isolation, warehouse and transaction boundaries."""
from copy import deepcopy
from email.parser import Parser
import hashlib
import io
import json
from pathlib import Path
import sqlite3
import sys
import tempfile
import unittest
from unittest.mock import patch
import zipfile

root = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(root / "src/Backend"))
from packaging.requirements import Requirement
from archive_io import Budget
import bootstrap
import catalog
import downloads
import packages
import releases
import resources
import sources
import transactions
import trial_server
import updates
import workspace as ws


class Storage(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory(dir=root / "build/checks")
        self.addCleanup(temp.cleanup)
        self.parent = Path(temp.name).resolve()
        self.store = self.parent / ws.DATA_NAME
        self.store.mkdir()
        self.db = self.store / "catalog.sqlite"
        bootstrap.session = downloads.Downloads(self.store)
        self.group = dict(id=ws.uid(), name="runtime", pythonId="1" * 64, torchId="2" * 64, commonId="3" * 64,
                          python="3.13.17", torch="2.9.1+cpu", plan=ws.package_plan({}), packages={"torch": "2.9.1+cpu"})
        self.a, self.b = (self.space(name) for name in ("A", "B"))
        self.data = dict(groups=[self.group], workspaces=[self.a, self.b])
        with self.connection() as con:
            con.execute("CREATE TABLE catalog(id INTEGER PRIMARY KEY, body TEXT NOT NULL)")
            con.execute("INSERT INTO catalog VALUES(1,?)", (json.dumps(self.data),))

    def connection(self):
        conn = sqlite3.connect(self.db, timeout=.1)
        self.addCleanup(conn.close)
        return conn

    def space(self, title):
        folder = self.store / "versions" / ws.uid()
        (folder / "venv").mkdir(parents=True)
        (folder / "ComfyUI/custom_nodes").mkdir(parents=True)
        (folder / "ComfyUI/main.py").write_text("pass")
        digest, size = ws.manifest(folder)
        rev = dict(id=folder.name, group=self.group["id"], plan=ws.package_plan({}), privateBytes=size,
                   packages={}, sources={"ComfyUI": releases.pin("ComfyUI")}, path=str(folder), manifest=digest)
        return dict(id=ws.uid(), name=title, current=rev["id"], versions=[rev], protected=[], legacyAssets={})

    def call(self, action, **args):
        return ws.action(dict(parent=str(self.parent), action=action, **args))

    def test_migrate_only_on_write_and_round_trip_logical_revision(self):
        original = self.db.read_bytes()
        d = self.call("list")
        self.call("resources")
        self.assertEqual(self.db.read_bytes(), original)
        self.assertFalse((self.store / "catalog.before-0.7.json").exists())
        a = d["workspaces"][0]
        before = a["versions"][0]
        before["plan"]["extra"] = ["sample"]
        before["requested"] = {"sample": "sample>=1"}
        pin = dict(before["sources"]["ComfyUI"], label="v0.49.0", commit="f" * 40, digest="7" * 64, kind="GitHub")
        group = dict(self.group, id=ws.uid(), corePin=pin)
        d["groups"].append(group)
        new = dict(before, id=ws.uid(), group=group["id"], revisionId=before["id"], sources={"ComfyUI": pin})
        a["versions"].insert(0, new)
        a["current"] = new["id"]
        compact = catalog.compact(d)
        declaration, = compact["workspaces"][0]["revisions"]
        self.assertNotIn("ComfyUI", json.dumps(declaration))
        self.assertEqual(declaration["requested"], {"sample": "sample>=1"})
        self.assertEqual(compact["workspaces"][0]["current"], before["id"])
        self.assertEqual(compact["selected"][a["id"]], new["id"])
        self.assertEqual(len(compact["cores"]), 2)
        self.assertEqual(catalog.normalize(catalog.expand(deepcopy(compact))), d)
        self.call("lock", workspace=self.b["id"], expected=self.b["current"], component="ComfyUI", locked=True)
        self.assertEqual(json.loads((self.store / "catalog.before-0.7.json").read_bytes()), self.data)
        raw = json.loads(self.connection().execute("SELECT body FROM catalog").fetchone()[0])
        self.assertEqual(raw["format"], 7)
        self.assertEqual(self.call("list")["workspaces"][0], self.a)

    def test_independent_writers_merge_and_stale_writer_rejected(self):
        one, two = self.connection(), self.connection()
        first, second = catalog.read(one), catalog.read(two)
        edit1, edit2 = deepcopy(first), deepcopy(second)
        edit1["workspaces"][0]["protected"] = ["package:torch"]
        edit2["workspaces"][1]["locked"] = ["ComfyUI"]
        jobs = [ws.uid(), ws.uid()]
        catalog.commit(one, self.store, first, edit1, lambda d: d, jobs[0])
        merged = catalog.commit(two, self.store, second, edit2, lambda d: d, jobs[1])
        self.assertEqual(merged["workspaces"][0], edit1["workspaces"][0])
        self.assertEqual(merged["workspaces"][1], edit2["workspaces"][1])
        self.assertCountEqual(merged["receipts"], jobs)
        with self.assertRaisesRegex(ValueError, "其他窗口"):
            catalog.commit(two, self.store, second, edit2, lambda d: d, None)
        self.assertFalse(two.in_transaction)
        self.assertEqual(catalog.read(one), merged)

    def test_history_keeps_the_last_used_combination_without_changing_other_revisions(self):
        a = self.a
        original = a["versions"][0]
        other = dict(original, id=ws.uid(), revisionId=original["id"])
        recent = dict(original, id=ws.uid())
        a["versions"] = [recent, other, original]
        catalog.select(a, original)
        catalog.select(a, recent)
        expanded = catalog.expand(catalog.compact(self.data))["workspaces"][0]
        self.assertEqual(expanded["current"], recent["id"])
        self.assertEqual([v["id"] for v in expanded["versions"]], [recent["id"], original["id"], other["id"]])

    def test_writes_are_unlocked_during_preparation_and_previews(self):
        with self.connection() as con:
            con.execute("BEGIN IMMEDIATE")
            self.call("list")
            self.call("resources")
            self.call("clear-cache")
            req = dict(workspace=self.a["id"], expected=self.a["current"])
            with patch.object(ws, "verify_revision"):
                self.call("verify", **req)
            with patch.object(updates, "review", return_value={}):
                self.call("review", **req)
            with patch.object(packages, "review", return_value={}):
                self.call("package-review", **req)
        def preparation(*_):
            with self.connection() as other:
                other.execute("BEGIN IMMEDIATE")
            raise ValueError("probe failed intentionally")
        with patch.object(ws, "mutate", side_effect=preparation):
            self.assertRaisesRegex(ValueError, "intentionally", self.call, "snapshot", **req)
        self.assertEqual(self.call("list")["workspaces"], [self.a, self.b])

    def test_active_lease_stale_live_and_independent(self):
        a, b = self.a["id"], self.b["id"]
        stale = self.store / ("active-" + a + ".lock")
        stale.touch()
        with transactions.active(self.store, a), transactions.active(self.store, b):
            with self.assertRaisesRegex(ValueError, "正在运行"):
                with transactions.active(self.store, a):
                    self.fail("double lease")
            self.call("list")
        self.assertFalse(stale.exists())
        self.assertEqual(len(transactions.ALL), sum(len(s) for s in (
            transactions.READ, transactions.PREVIEW, transactions.NEW, transactions.WORKSPACE, transactions.MAINTENANCE)))

    def test_recovery_rechecks_references_and_limits_cleanup(self):
        orphan = transactions.Pending(self.store)
        candidate = orphan.allocate("versions")
        other = self.store / "versions" / ws.uid()
        other.mkdir()
        original = self.store / "versions" / self.a["current"]
        orphan.track(original)
        with transactions.lease(self.store / "maintenance.lock", "busy", shared=True):
            self.assertRaisesRegex(ValueError, "仓库", self.call, "recover")
            self.assertEqual(self.call("resources")["result"]["repository"]["pending"], 0)
        self.assertEqual(self.call("resources")["result"]["repository"]["pending"], 1)
        self.call("recover")
        self.assertTrue(original.exists() and other.exists())
        self.assertFalse(candidate.exists() or orphan.record.exists())
        orphan.record.write_text('["versions/../catalog.sqlite"]')
        self.assertRaises(ValueError, self.call, "recover")
        self.assertTrue(self.db.exists())

    def test_malformed_catalog_stops_before_mutating(self):
        for change in ("reference", "duplicate", "snapshots"):
            data = deepcopy(self.data)
            w = data["workspaces"][0]
            if change == "reference":
                w["versions"][0]["group"] = ws.uid()
            if change == "duplicate":
                data["workspaces"].append(w)
            if change == "snapshots":
                w["snapshots"] = [{"revision": ws.uid()}]
            with self.assertRaises(ValueError):
                catalog.compact(data)
        broken = catalog.compact(self.data)
        broken["workspaces"][0]["revisions"][0]["pythonId"] = "f" * 64
        with self.assertRaisesRegex(ValueError, "Python"):
            catalog.expand(broken)

    def test_space_counts_distinct_combinations_layers_and_snapshots_from_catalog(self):
        self.group["sharedBytes"] = 100
        extra = dict(self.group, id=ws.uid(), addonsId="4" * 64, addonsBytes=20, sharedBytes=120)
        self.data["groups"].extend([extra, dict(extra, id=ws.uid())])
        self.a["versions"][0]["privateBytes"] = 10
        self.b["versions"][0].update(privateBytes=15, group=extra["id"])
        self.a["versions"].append(dict(self.a["versions"][0], id=ws.uid(), privateBytes=30))
        for work in self.data["workspaces"]:
            work["snapshots"] = [dict(revision=work["current"], title="same", id=ws.uid(), content="5" * 64, size=8)]
        def space():
            return resources.inventory(self.store, self.data)["space"]
        self.assertEqual(space(), dict(current=25, history=30, shared=120, snapshots=8, archives=0, reclaimable=0))
        extra["commonId"] = "6" * 64
        self.assertEqual(space()["shared"], -1)
        extra.update(pythonId="7" * 64, torchId="8" * 64)
        self.assertEqual(space()["shared"], 220)
        del self.b["snapshots"][0]["size"]
        del self.a["versions"][1]["privateBytes"]
        self.assertEqual((space()["snapshots"], space()["history"]), (-1, -1))

    def test_space_counts_archives_once_and_checks_all_aliases(self):
        data = self.data
        digest = hashlib.sha256(b"archive").hexdigest()
        path = self.store / "sources" / (digest + ".zip")
        path.parent.mkdir()
        path.write_bytes(b"archive")
        pin = dict(digest=digest, kind="GitHub", label="test", repo="example/plugin")
        data["pluginArchives"] = {resources.plugin_key(name, pin): dict(name=name, pin=pin)
                                  for name in ("demo", "another")}
        pkg = dict(name="sample", version="1", sha256=hashlib.sha256(b"wheel").hexdigest(),
                   filename="sample-1-py3-none-any.whl")
        data["wheels"] = {pkg["sha256"]: pkg}
        wheel = resources.wheel_path(self.store, pkg)
        wheel.parent.mkdir(parents=True)
        wheel.write_bytes(b"wheel")
        def sizes():
            space = resources.inventory(self.store, data)["space"]
            return space["archives"], space["reclaimable"]
        self.assertEqual(sizes(), (12, 12))
        data["cores"] = {digest: pin}
        self.assertEqual(sizes(), (12, 5))
        del data["cores"]
        self.a["versions"][0]["sources"]["demo"] = pin
        self.assertEqual(sizes(), (12, 5))
        self.b["versions"][0].update(packages={"sample": "1"}, wheelIds={"sample": pkg["sha256"]})
        self.assertEqual(sizes(), (12, 0))

    def test_first_use_can_import_and_remove_before_any_runtime_exists(self):
        target = self.parent / "empty"
        target.mkdir()
        plugin = self.parent / "node.py"
        plugin.write_text("pass")
        request = dict(parent=str(target), component="node.py", local=str(plugin))
        self.assertFalse(ws.action(dict(request, action="resources"))["groups"])
        self.assertFalse((target / ws.DATA_NAME).exists())
        saved = ws.action(dict(request, action="plugin-import"))
        key, = saved["pluginArchives"]
        self.assertFalse(saved["workspaces"])
        self.assertFalse(ws.action(dict(request, action="prune", ref=key))["pluginArchives"])
        self.assertFalse((target / ws.DATA_NAME / "catalog.before-0.7.json").exists())
        self.assertEqual(plugin.read_text(), "pass")

    def test_reference_types_cannot_be_pruned(self):
        demo = self.parent / "demo"
        demo.mkdir()
        (demo / "__init__.py").write_text("raise RuntimeError('must not be imported')")
        d = self.call("plugin-import", component="demo", local=str(demo))
        key, = d["pluginArchives"]
        self.assertEqual(d["workspaces"], [self.a, self.b])
        a = d["workspaces"][0]
        v = a["versions"][0]
        v["sources"]["demo"] = d["pluginArchives"][key]["pin"]
        a["snapshots"] = [dict(revision=v["id"], title="before", id=ws.uid())]
        a["protected"] = ["plugin:demo"]
        with self.connection() as con:
            con.execute("UPDATE catalog SET body=?", (json.dumps(catalog.compact(d)),))
        def ref():
            return next(r for r in self.call("resources")["result"]["repository"]["items"] if r["key"] == key)
        r = ref()
        self.assertEqual((r["current"], r["protected"], len(r["snapshots"])), (["A"], ["A"], 1))
        self.assertFalse(r["removable"])
        a["current"] = ws.uid()
        a["versions"].insert(0, dict(v, id=a["current"], sources={"ComfyUI": v["sources"]["ComfyUI"]}))
        with self.connection() as con:
            con.execute("UPDATE catalog SET body=?", (json.dumps(catalog.compact(d)),))
        self.assertEqual(ref()["history"], ["A"])
        self.assertRaisesRegex(ValueError, "引用", self.call, "prune", ref=key)
        self.assertTrue((demo / "__init__.py").exists())

    def test_unused_local_archive_prune_and_bundles(self):
        demo = self.parent / "demo.py"
        demo.write_text("pass")
        d = self.call("plugin-import", component="demo.py", local=str(demo))
        key, = d["pluginArchives"]
        rows = self.call("resources")["result"]["repository"]["items"]
        self.assertTrue(any(r["key"] == key and r["removable"] for r in rows))
        self.assertFalse(any(r["bundled"] and r["removable"] for r in rows))
        with patch.object(catalog, "commit", side_effect=ValueError("test rollback")):
            self.assertRaisesRegex(ValueError, "rollback", self.call, "prune", ref=key)
        self.assertEqual(self.call("resources")["result"]["repository"]["items"], rows)
        self.assertNotIn(key, self.call("prune", ref=key)["pluginArchives"])
        rows = self.call("resources")["result"]["repository"]["items"]
        self.assertFalse(any(r["key"] == key for r in rows))
        self.assertEqual(demo.read_text(), "pass")

    def test_pruning_an_alias_keeps_the_shared_archive(self):
        demo = self.parent / "demo.py"
        demo.write_text("pass")
        d = self.call("plugin-import", component="demo.py", local=str(demo))
        key, = d["pluginArchives"]
        pin = d["pluginArchives"][key]["pin"]
        other = resources.plugin_key("other.py", pin)
        d["pluginArchives"][other] = dict(name="other.py", pin=pin)
        with self.connection() as con:
            con.execute("UPDATE catalog SET body=?", (json.dumps(catalog.compact(d)),))
        path = resources.archive_path(self.store, "demo.py", pin)
        self.assertIn(other, self.call("prune", ref=key)["pluginArchives"])
        self.assertTrue(path.exists())
        self.call("prune", ref=other)
        self.assertFalse(path.exists())

    def test_unused_wheel_removal_also_forgets_its_download_plan(self):
        content = b"only an archive fixture"
        key = hashlib.sha256(content).hexdigest()
        package = dict(name="sample", version="1", sha256=key, filename="sample-1-py3-none-any.whl")
        path = resources.wheel_path(self.store, package)
        path.parent.mkdir(parents=True)
        path.write_bytes(content)
        d = dict(self.data, wheels={key: package}, wheelGraphs={"plan": dict(wheelIds={"sample": key})})
        with self.connection() as con:
            con.execute("UPDATE catalog SET body=?", (json.dumps(catalog.compact(d)),))
        self.call("prune", ref=key)
        cleaned = self.call("list")
        self.assertFalse(cleaned["wheels"] or cleaned["wheelGraphs"] or path.exists())

    def test_reuse_wheel_hash_abi_and_plugin_dependencies(self):
        wheel = self.parent / "demo-1.0-py3-none-any.whl"
        with zipfile.ZipFile(wheel, "w") as z:
            z.writestr("demo-1.0.dist-info/METADATA", "Name: demo\nVersion: 1.0\n")
        key = sources.file_digest(wheel)
        meta = dict(sha256=key, name="demo", version="1.0", filename=wheel.name, size=wheel.stat().st_size)
        path = resources.wheel_path(self.store, meta)
        path.parent.mkdir(parents=True)
        wheel.rename(path)
        data = dict(self.data, wheels={key: meta}, wheelGraphs={"test": dict(python=self.group["python"],
                    torch=self.group["torch"], wheelIds={"demo": key})})
        result = sources.resolve(self.store, self.group["python"], None, [Requirement("demo>=1")], {}, {}, False,
                                 catalog=data, runtime=self.group)
        self.assertEqual(result, {"demo": meta})
        self.assertRaisesRegex(ValueError, "不匹配", packages.cached_set, self.store, data,
                               dict(self.group, python="3.12.10"), "demo", Requirement("demo"), {}, key)
        # A matching installed version must not bypass validation of an explicit warehouse file.
        self.a["versions"][0]["packages"] = {"demo": "1.0"}
        data["groups"][0]["python"] = "3.12.10"
        with patch.object(ws, "managed_inventory") as inv:
            inv.return_value.analyze.return_value = dict(packages=[])
            self.assertRaisesRegex(ValueError, "不匹配", packages.review, self.store, data,
                                   dict(action="package-review", workspace=self.a["id"], expected=self.a["current"],
                                        name="demo==1.0", ref=key))
        data["groups"][0]["python"] = "3.13.17"
        path.write_bytes(b"changed")
        self.assertRaisesRegex(ValueError, "不匹配", packages.cached_set, self.store, data, self.group,
                               "demo", Requirement("demo"), {}, key)

    def test_package_input_and_torch_policy(self):
        self.assertEqual(packages.requirement("My_Package >=1.0, <3")[0], "my-package")
        for invalid in ("", "a==0,>1", "--index-url fake", "a; os_name=='nt'", "a[b]", "a @ https://invalid/",
                        "torch", "torchvision==0.24", "torchaudio", "ComfyUI_frontend_package", "a\nb", "../x.whl"):
            with self.subTest(invalid=invalid), self.assertRaises(ValueError):
                packages.requirement(invalid)
        self.assertRaisesRegex(ValueError, "torchaudio", sources.resolve, self.store, "3.13", None,
                               [Requirement("torchaudio")], {}, {}, False)
        self.assertRaisesRegex(ValueError, "冲突", sources.wheel_lock, dict(packages=[dict(name="torchaudio",
                               version="2.9.1")]), {}, {}, (3, 13))

    def test_only_dependencies_exclusive_to_the_replaced_package_can_drop(self):
        inv = packages.Inventory(self.store, "3.13.17")
        inv.roots = [("手动", Requirement("sample"), ""), ("插件", Requirement("shared"), "")]
        inv.metadata = {"sample": Parser().parsestr("Requires-Dist: old\nRequires-Dist: shared\n"),
                        "old": Parser().parsestr("Requires-Dist: transitive\n")}
        private = dict.fromkeys(("sample", "old", "shared", "transitive"), "1.0")
        self.assertEqual(packages.indirect_candidates(inv, private, "sample"), ["old", "transitive"])
        self.assertEqual(set(inv.graph()[0]), set(private))
        inv.roots.append(("保留", Requirement("old"), ""))
        self.assertEqual(packages.indirect_candidates(inv, private, "sample"), [])

    def test_wheel_usage_distinguishes_python_builds_without_guessing(self):
        data = deepcopy(self.data)
        a, b = data["workspaces"]
        current = data["groups"][0]
        other = dict(current, id=ws.uid(), python="3.12.10")
        data["groups"].append(other)
        b["versions"][0]["group"] = other["id"]
        data["wheels"] = {}
        for g, tag in ((current, "cp313"), (other, "cp312")):
            key = hashlib.sha256(tag.encode()).hexdigest()
            g["packages"] = dict(g["packages"], sample="1.0")
            g["wheelIds"] = {"sample": key}
            data["wheels"][key] = dict(name="sample", version="1.0", sha256=key,
                                       filename=f"sample-1.0-{tag}-{tag}-win_amd64.whl")
        def refs():
            return {r["key"]: r["current"] for r in resources.inventory(self.store, data)["items"]
                    if r["name"] == "sample"}
        self.assertEqual(refs(), {current["wheelIds"]["sample"]: ["A"], other["wheelIds"]["sample"]: ["B"]})
        del data["wheels"][other["wheelIds"]["sample"]]
        self.assertEqual(refs(), {current["wheelIds"]["sample"]: ["A"], "": ["B"]})

    def test_bounded_stream_and_large_file_compare(self):
        out = io.BytesIO()
        budget = Budget(5)
        budget.copy(io.BytesIO(b"abc"), out, 3)
        self.assertRaisesRegex(ValueError, "实际内容", budget.copy, io.BytesIO(b"xyz"), out, 2)
        self.assertEqual(out.getvalue(), b"abc")
        self.assertRaisesRegex(ValueError, "不完整", budget.copy, io.BytesIO(b""), out, 1)
        self.assertRaisesRegex(ValueError, "限制", budget.copy, io.BytesIO(b"xyz"), out, 3)
        a, b = self.parent / "a", self.parent / "b"
        a.write_bytes(b"a" * (2**20 + 1))
        b.write_bytes(b"a" * (2**20) + b"b")
        with patch.object(Path, "read_bytes", side_effect=AssertionError("whole-file read")):
            self.assertFalse(updates.same_content(a, b))

    def test_trial_flags_and_archive_retry(self):
        args = self.parent / "ComfyUI/comfy/cli_args.py"
        args.parent.mkdir(parents=True)
        self.assertFalse(trial_server.optional_flags(self.parent))
        args.write_text('parser.add_argument("--offline")\nparser.add_argument("--disable-assets-old")')
        self.assertEqual(trial_server.optional_flags(self.parent), ["--offline"])
        sha = "e" * 40
        def save(name, source, url, dest, *_):
            with zipfile.ZipFile(dest, "w") as stream:
                stream.comment = sha.encode()
                stream.writestr("name/__init__.py", "pass")
        counter = 0
        def retry(*args):
            nonlocal counter
            counter += 1
            if counter == 1:
                raise TimeoutError()
            save(*args)
        with patch.object(bootstrap.session, "transfer", side_effect=retry):
            pin, archive = releases.github_source(self.store, "name", "test/name", sha)
        self.assertEqual(counter, 2)
        self.assertEqual(pin["digest"], hashlib.sha256(archive.read_bytes()).hexdigest())


if __name__ == "__main__":
    unittest.main()
