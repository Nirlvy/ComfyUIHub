"""Offline regression tests for immutable trial plans, dependency merging and snapshot preflight."""
import json
from pathlib import Path
import sqlite3
import sys
import tempfile
import unittest
from unittest.mock import patch

root = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(root / "src/Backend"))
import bootstrap
import downloads
import releases
import snapshots
import sources
import trial_server
import trials
import transactions
import updates
import workspace as ws


class Batch(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory(dir=root / "build/checks")
        self.addCleanup(temp.cleanup)
        self.base = Path(temp.name).resolve()
        self.store = self.base / ws.DATA_NAME
        self.store.mkdir()
        bootstrap.session = downloads.Downloads(self.store)
        group = dict(id=ws.uid(), name="runtime", plan=ws.package_plan({}), packages={"numpy": "2.2.4"},
                     python="3.13.17", torch="2.9.1+cu130")
        for label in ("python", "torch", "common"):
            folder = self.store / label / "temp"
            folder.mkdir(parents=True)
            (folder / "data").write_text(label)
            digest = ws.fingerprint(ws.tree(folder))[0]
            folder.rename(folder.parent / digest)
            group[label + "Id"] = digest
        self.folder = self.store / "versions" / ws.uid()
        (self.folder / "venv/Lib/site-packages").mkdir(parents=True)
        (self.folder / "venv/Lib/site-packages/_hub.pth").write_text("# test")
        (self.folder / "ComfyUI/custom_nodes").mkdir(parents=True)
        (self.folder / "ComfyUI/main.py").write_text("# test")
        self.file = self.folder / "ComfyUI/user/default/workflows/folder/w.json"
        self.file.parent.mkdir(parents=True)
        self.file.write_text('{"nodes":[]}')
        stamp, size = ws.manifest(self.folder)
        revision = dict(id=self.folder.name, path=str(self.folder), group=group["id"], manifest=stamp, privateBytes=size,
                        sources={"ComfyUI": releases.pin("ComfyUI")}, packages={"private": "1.0"}, plan=ws.package_plan({}))
        item = dict(id=ws.uid(), name="source", current=revision["id"], versions=[revision], locked=[], protected=[],
                    bindings={}, legacyAssets={})
        self.item, self.rev, self.group = item, revision, group
        self.data = dict(groups=[group], workspaces=[item])
        self.db = self.store / "catalog.sqlite"
        self.flow = dict(file="folder/w.json", digest=sources.file_digest(self.file), nodes=["A", "B"], options=[])
        self.request = dict(parent=str(self.base), workspace=item["id"], expected=revision["id"])

    def write_db(self):
        db = sqlite3.connect(self.db)
        with db:
            db.execute("CREATE TABLE IF NOT EXISTS catalog(id INTEGER PRIMARY KEY, body TEXT NOT NULL)")
            db.execute("INSERT OR REPLACE INTO catalog VALUES(1,?)", (json.dumps(self.data),))
        db.close()

    def plugin(self, name, deps=""):
        directory = self.base / name
        directory.mkdir()
        (directory / "__init__.py").write_text("raise RuntimeError('preview must never import plugins')")
        (directory / "requirements.txt").write_text(deps)
        return dict(component=name, local=str(directory), nodes=[name])

    def review(self, *plugins):
        return trials.review(self.store, self.data, dict(self.request, action="batch-review", workflow=self.flow, choices=list(plugins)))

    def files(self, first, second):
        other = self.file.parent.parent / "w.json"
        other.write_text('{"nodes":[{"type":"SaveImage"}]}')
        return [dict(file=self.flow["file"], digest=self.flow["digest"], choices=first),
                dict(file="w.json", digest=sources.file_digest(other), choices=second)]

    def batch(self, files):
        return trials.review(self.store, self.data, dict(self.request, action="batch-review", workflows=files))

    def test_batch_reuses_provider_and_records_only_actual_origins(self):
        a, b = self.plugin("Mixed", "numpy>=1"), self.plugin("OnlySecond", "numpy<3")
        self.rev["packages"] = {}
        opt = dict(type="Scheduler", field="scheduler", value="special")
        files = self.files([dict(a, options=[opt])], [dict(a, component="MIXED", nodes=["B"], options=[opt], canvas=True), b])
        with patch.object(trials, "_fetch", wraps=trials._fetch) as fetch, \
                patch.object(sources, "resolve", return_value={}) as solve:
            review = self.batch(files)
        self.assertEqual(fetch.call_count, 2)
        solve.assert_called_once()
        self.assertEqual(review["packages"][0]["owners"], ["Mixed", "OnlySecond"])
        plan = json.loads((self.store / "plans" / (review["id"] + ".json")).read_text("utf-8"))
        self.assertNotIn("local", json.dumps(plan))
        self.assertEqual(plan["choices"][0]["nodes"], ["B", "Mixed"])
        self.assertEqual(plan["choices"][0]["options"], [opt])
        self.assertTrue(plan["choices"][0]["canvas"])
        self.write_db()
        request = dict(self.request, review=review["id"], manageLocal=True, name="copy")
        with patch.object(ws, "probe"), patch.object(ws, "validate", return_value={}), \
                patch.object(trial_server, "validate", side_effect=AssertionError("must not start")):
            self.assertRaisesRegex(ValueError, "批量", ws.action, dict(request, action="trial"))
            ws.action(dict(request, action="flow-copy"))
            data = ws.action(dict(request, action="flow-apply"))
        for item in data["workspaces"]:
            origins = item["versions"][0]["workflowOrigins"]
            self.assertEqual(origins["Mixed"]["files"], plan["workflows"])
            self.assertEqual(origins["OnlySecond"]["files"], plan["workflows"][1:])
            self.assertEqual(origins["OnlySecond"]["file"], "w.json")
            self.assertFalse(item["protected"])

    def test_batch_rejects_disagreeing_sources_before_fetch(self):
        pin = dict(component="Demo", nodes=["Node"], repo="example/repo", ref="a"*40)
        for other in (dict(pin, repo="another/repo"), dict(pin, ref="b"*40), dict(pin, ref=None),
                      dict(pin, local=str(self.base), repo=None, ref=None)):
            with patch.object(trials, "_fetch", side_effect=AssertionError("no download before checks")):
                self.assertRaisesRegex(ValueError, "来源或版本不一致", self.batch, self.files([pin], [other]))
        self.assertRaisesRegex(ValueError, "重复选择", self.batch, self.files([pin], [])[:1] * 2)
        self.assertRaisesRegex(ValueError, "没有勾选", self.batch, self.files([], []))
        self.assertRaises(ValueError, self.batch, self.files([dict(pin, component="comfy-core")], []))
        self.assertRaises(ValueError, self.batch, self.files([dict(pin, component="ComfyUI")], []))

    def test_unpicked_file_stays_bound_through_review_and_apply(self):
        self.rev["packages"] = {}
        self.write_db()
        files = self.files([self.plugin("Demo")], [])
        other = self.file.parent.parent / "w.json"
        def mutate(*args, **kwargs):
            other.write_text('{"nodes":[]}')
            return {}
        with patch.object(sources, "resolve", side_effect=mutate):
            self.assertRaisesRegex(ValueError, "工作流已移出", self.batch, files)
        self.assertFalse((self.store / "plans").exists())
        files = self.files(files[0]["choices"], [])
        review = self.batch(files)
        request = dict(self.request, action="flow-apply", review=review["id"])
        db = self.db.read_bytes()
        original = other.read_bytes()
        mutate()
        self.assertRaisesRegex(ValueError, "工作流已移出", ws.action, request)
        other.write_bytes(original)
        with patch.object(ws, "probe", side_effect=mutate), patch.object(ws, "validate", return_value={}):
            self.assertRaisesRegex(ValueError, "安装期间", ws.action, request)
        self.assertEqual(db, self.db.read_bytes())
        self.assertEqual(list((self.store / "versions").iterdir()), [self.folder])

    def test_batch_blocks_distinct_opencv_projects_before_solve(self):
        gui = self.plugin("Viewer", "opencv_python>=4")
        server = self.plugin("Headless", "opencv-python-headless")
        with patch.object(sources, "resolve") as solve:
            review = self.batch(self.files([gui], [server]))
            self.assertFalse(review["id"])
            for expected in ("cv2", "Viewer", "Headless", "opencv-python-headless"):
                self.assertIn(expected, review["issues"][0])
            self.group["packages"]["opencv-contrib-python"] = "4.7"
            review = self.review(gui)
            self.assertFalse(review["id"])
            self.assertIn("已安装 4.7", review["issues"][0])
            solve.assert_not_called()

    def test_batch_checks_transitive_opencv_projects(self):
        providers = {"opencv-python": dict(size=50, version="4.9")}
        plugin = self.plugin("ThirdParty", "helper")
        with patch.object(sources, "resolve", return_value=providers):
            self.assertTrue(self.review(plugin)["id"])
            providers["opencv-contrib-python-headless"] = dict(size=150, version="4.9")
            review = self.review(plugin)
            self.assertFalse(review["id"])
            self.assertIn("间接依赖", review["issues"][0])
            self.assertIn("opencv-contrib-python-headless", review["issues"][0])

    def test_incompatible_python_and_torch_before_resolution(self):
        self.group["packages"]["torch"] = self.group["torch"]
        old = self.plugin("OlderPython")
        Path(old["local"], "pyproject.toml").write_text('[project]\nrequires-python = "<3.13"\n')
        with patch.object(sources, "resolve", side_effect=AssertionError("must fail before solving")):
            with self.assertRaisesRegex(ValueError, r"OlderPython.*Python <3.13.*3.13.17"):
                self.review(old)
            review = self.review(self.plugin("NewTorch", "torch>=2.10"))
            self.assertIn("NewTorch", review["issues"][0])
            self.assertIn("2.9.1+cu130", review["issues"][0])

    def test_statically_merge_owners_and_freeze_all_installed(self):
        a, b = self.plugin("A", "opencv_python>=4\nnumpy"), self.plugin("B", "opencv-python>=3.9\nprivate==1.0")
        wheels = {"opencv-python": dict(version="4.8", size=123)}
        with patch.object(sources, "resolve", return_value=wheels) as solve:
            result = self.review(a, b)
        self.assertEqual(solve.call_count, 1)
        self.assertEqual(len(solve.call_args.args[3]), 4)
        self.assertEqual(solve.call_args.args[4], solve.call_args.args[5])
        self.assertTrue(result["id"])
        self.assertEqual([p["owners"] for p in result["packages"] if p["added"]], [["A", "B"]])
        self.assertEqual(result["downloadBytes"], 123)
        self.assertNotIn(str(self.base), (self.store / "plans" / (result["id"] + ".json")).read_text("utf8"))

    def test_conflict_no_plan_or_execution(self):
        with patch.object(sources, "resolve") as solver:
            result = self.review(self.plugin("A", "numpy<2\nprivate>=2\nopencv-python==4.7"),
                                 self.plugin("B", "numpy>=2\nopencv-python>=5"))
        solver.assert_not_called()
        self.assertEqual(result["id"], "")
        self.assertEqual(len(result["issues"]), 3)
        self.assertIn("A 要求", result["issues"][0])
        self.assertIn("B 要求", result["issues"][0])
        self.assertFalse((self.store / "plans").exists())

    def test_block_scripts_paths_duplicate_or_overwrite(self):
        a = self.plugin("A")
        for invalid in ([a, a], [dict(a, component="../x")], [dict(a, component="comfyui")],
                        [dict(a, repo="other/repo")], [dict(a, nodes=[])]):
            self.assertRaises(ValueError, self.review, *invalid)
        (self.base / "A/install.py").write_text("raise RuntimeError")
        self.assertRaisesRegex(ValueError, "安装脚本", self.review, a)
        self.assertRaises(ValueError, self.review, self.plugin("B", "p @ https://example.org/p.whl"))

    def test_allow_github_commit_only_via_approved_repo(self):
        choice = dict(component="A", repo="owner/repo", nodes=["A"])
        with patch.object(releases, "get_json", return_value=[{"sha": "a" * 40}]) as fetch, \
                patch.object(releases, "github_source", return_value=({}, "file")) as source:
            trials._fetch(self.store, choice)
            fetch.assert_called_once_with("https://api.github.com/repos/owner/repo/commits?per_page=1")
            source.assert_called_once_with(self.store, "A", "owner/repo", "a" * 40)
            self.assertRaises(ValueError, trials._fetch, self.store, dict(choice, repo="https://external/a"))
            self.assertRaises(ValueError, trials._fetch, self.store, dict(choice, ref="main"))

    def test_review_detects_changed_file_plan_metadata_and_type(self):
        plan = self.review(self.plugin("A"))
        req = dict(self.request, action="trial", review=plan["id"], name="copy")
        self.assertRaises(ValueError, updates.approved, self.store, self.item, self.rev, req)
        self.item["locked"].append("ComfyUI")
        self.write_db()
        before = self.db.read_bytes()
        self.assertRaisesRegex(ValueError, "发生变化", ws.action, req)
        self.assertEqual(self.db.read_bytes(), before)
        self.item["locked"].clear()
        self.write_db()
        self.file.write_text('{"nodes":[{}]}')
        self.assertRaisesRegex(ValueError, "工作流已移出", ws.action, req)
        self.assertRaises(ValueError, trials.workflow, self.folder, dict(self.flow, file="../w.json"))
        path = self.store / "plans" / (plan["id"] + ".json")
        path.write_text("{}")
        self.assertRaisesRegex(ValueError, "过期", ws.action, req)
        self.assertEqual(list((self.store / "versions").iterdir()), [self.folder])

    def test_live_lock_allows_review_but_never_trial(self):
        self.write_db()
        before = self.db.read_bytes()
        job = dict(self.request, action="batch-review", choices=[self.plugin("A")], workflow=self.flow)
        with transactions.active(self.store, self.item["id"]):
            plan = ws.action(job)["result"]["batch"]
            self.assertRaisesRegex(ValueError, "正在运行", ws.action,
                                   dict(self.request, action="trial", name="copy", review=plan["id"]))
        self.assertEqual(self.db.read_bytes(), before)

    def test_reject_duplicate_name_and_invalid_job(self):
        self.write_db()
        for name in ("SOURCE", "   ", "常用工作区", "x" * 61):
            self.assertRaises(ValueError, ws.action, dict(self.request, action="trial", name=name))
        self.assertRaises(ValueError, ws.action, dict(self.request, action="trial", name="ok", job="../../"))

    def test_live_contract_checks_selected_nodes_only_and_reports_remaining(self):
        opt = dict(type="BasicScheduler", field="scheduler", value="beta57")
        record = dict(component="Demo", nodes=["A"], canvas=True, options=[opt])
        plan = dict(choices=[record], workflow=dict(self.flow, options=[opt], pending=1))
        nodes = {"A": dict(python_module="custom_nodes.Demo"),
                 "BasicScheduler": dict(input=dict(required=dict(scheduler=["COMBO", {"options": [{"key": "beta57"}]}])))}
        run = trial_server.check_registry
        result = run(plan, nodes, ["/extensions/Demo/load.js"])
        self.assertEqual((result["matched"], result["options"], result["missing"], result["pending"]), (1, 1, ["B"], 1))
        self.assertRaisesRegex(ValueError, "前端", run, plan, nodes, ["/extensions/DemoFake/load.js"])
        record["canvas"] = False
        nodes["A"]["python_module"] = "custom_nodes.Other"
        self.assertRaisesRegex(ValueError, "同名", run, plan, nodes, [])
        nodes["A"] = {}
        nodes["BasicScheduler"]["input"]["required"]["scheduler"] = [["simple"]]
        self.assertRaisesRegex(ValueError, "beta57", run, plan, nodes, [])
        del nodes["A"]
        self.assertRaisesRegex(ValueError, "未注册", run, plan, nodes, [])

    def test_staged_failure_and_job_replay(self):
        review = self.review(self.plugin("A"))
        self.write_db()
        before = self.db.read_bytes()
        request = dict(self.request, action="trial", name="copy", job=ws.uid(), review=review["id"])
        with patch.object(ws, "probe"), patch.object(ws, "validate", return_value=self.rev["packages"]), \
                patch.object(trial_server, "validate", side_effect=ValueError("测试失败")):
            self.assertRaisesRegex(ValueError, "测试失败", ws.action, request)
        self.assertEqual(self.db.read_bytes(), before)
        self.assertEqual(list((self.store / "versions").iterdir()), [self.folder])
        with patch.object(ws, "probe"), patch.object(ws, "validate", return_value=self.rev["packages"]), \
                patch.object(trial_server, "validate", return_value={}):
            result = ws.action(request)
        self.assertEqual(len(result["workspaces"]), 2)
        self.assertEqual(result["workspaces"][0], self.item)
        self.assertEqual(result["workspaces"][1]["protected"], ["plugin:A"])
        self.assertEqual(result, ws.action(request))

    def test_install_without_engine_and_local_opt_in(self):
        self.rev["packages"] = {}
        plan = self.review(self.plugin("A"))
        self.write_db()
        with patch.object(trial_server, "validate", side_effect=AssertionError("service must not run")), \
                patch.object(ws, "probe"), patch.object(ws, "validate", return_value={}):
            for op in ("flow-copy", "flow-apply"):
                result = ws.action(dict(self.request, action=op, name="copy", review=plan["id"],
                                        manageLocal=op == "flow-apply"))
        current, copy = result["workspaces"]
        self.assertEqual(copy["protected"], ["plugin:A"])
        self.assertFalse(copy["versions"][0]["workflowOrigins"])
        self.assertEqual(current["versions"][0]["workflowOrigins"]["A"]["digest"], self.flow["digest"])
        self.assertEqual(current["snapshots"][0]["revision"], self.rev["id"])
        self.assertNotIn("trial", current["versions"][0])

    def test_snapshot_preflight_and_changed_workflow(self):
        self.item.update(protected=["package:private"], locked=["ComfyUI"])
        snap = snapshots.save(self.store, self.item, self.rev, "版本一", True, note="保存备注")
        self.item.update(protected=[], locked=[])
        self.file.write_text('{"nodes":[{}]}')
        self.write_db()
        before = self.db.read_bytes()
        review = ws.action(dict(self.request, action="snapshot-check", version=snap["id"]))["result"]["snapshotCheck"]
        self.assertEqual(review["issues"], [])
        self.assertEqual([r["count"] for r in review["rows"]], [0, 0, 0, 0, 1, 2])
        self.assertTrue(review["sharedOk"] and review["archiveOk"])
        self.assertEqual(self.db.read_bytes(), before)
        self.file.write_text('{"nodes":[{},{}]}')
        request = dict(self.request, action="restore", version=snap["id"], review=review["id"])
        self.assertRaisesRegex(ValueError, "重新核对", ws.action, request)
        self.assertEqual(self.db.read_bytes(), before)
        self.assertRaisesRegex(ValueError, "备注", ws.action, dict(self.request, action="snapshot", name="test", note="a" * 241))

    def test_snapshot_unavailable_space_and_drift(self):
        snap = snapshots.save(self.store, self.item, self.rev, "测试", True)
        def check():
            return snapshots.check(self.store, self.data, self.item, self.rev, snap["id"])
        with patch("snapshots.shutil.disk_usage") as usage:
            usage.return_value.free = 0
            self.assertIn("空间不足", check()["issues"][0])
        (self.folder / "ComfyUI/main.py").write_text("# external")
        self.assertTrue(check()["warnings"])
        (self.store / "common" / self.group["commonId"] / "data").write_text("different")
        self.assertFalse(check()["sharedOk"])
        path = self.store / "snapshots" / (snap["content"] + ".zip")
        path.write_text("invalid")
        self.assertIn("校验失败", check()["issues"][0])
        path.unlink()
        self.assertIn("未找到", check()["issues"][0])
        self.assertFalse(check()["archiveOk"])

    def test_protection_allows_version_changes_but_rejects_implicit_removal(self):
        self.item["protected"] = ["package:private"]
        ws.protect_change(self.item, [self.group], dict(self.rev, packages={"private": "2.0"}), "change")
        self.assertEqual(self.item["protected"], ["package:private"])
        self.assertRaisesRegex(ValueError, "保护", ws.protect_change, self.item, [self.group],
                               dict(self.rev, packages={}), "switch")
        ws.protect_change(self.item, [self.group], dict(self.rev, packages={}), "rollback")
        self.assertEqual(self.item["protected"], [])

    def test_reading_legacy_manual_state_does_not_write_to_db(self):
        self.rev["sources"]["hand"] = releases.local_pin("a" * 64)
        del self.item["protected"]
        self.write_db()
        before = self.db.read_bytes()
        result = ws.action(dict(parent=str(self.base), action="list"))
        self.assertEqual(result["workspaces"][0]["protected"], ["plugin:hand"])
        self.assertEqual(self.db.read_bytes(), before)
        result = ws.action(dict(self.request, action="protect", component="plugin:hand", locked=False))
        self.assertEqual(result["workspaces"][0]["protected"], [])
        self.assertEqual(result["workspaces"][0]["locked"], [])


if __name__ == "__main__":
    unittest.main()
