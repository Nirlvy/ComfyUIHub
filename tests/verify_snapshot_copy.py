"""Disposable libraries only. No user assets or network access."""
from pathlib import Path
from copy import deepcopy
import json
import shutil
import sqlite3
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parent))
from verify_workflow_index import catalog, fixture, root, snapshots, ws
import transactions


def setup(parent, interpreter=False):
    data = fixture(parent, interpreter=interpreter)
    a = data["workspaces"][0]
    store = parent / ws.DATA_NAME
    folder = store / "versions" / a["current"]
    file = folder / "ComfyUI/user/default/workflows/a.json"
    settings = folder / "ComfyUI/user/default/comfy.settings.json"
    settings.write_bytes(b'{"theme":"blue"}')
    a.update(bindings={"Brush": "test/Brush"}, locked=["Brush"], protected=["plugin:Brush"])
    first = snapshots.save(store, a, a["versions"][0], "稳定", True, note="蓝色主题")
    a.update(bindings={}, locked=[], protected=[])
    file.write_bytes(b'{"nodes":[{"id":1,"type":"SaveImage"}]}')
    settings.write_bytes(b'{"theme":"red"}')
    second = snapshots.save(store, a, a["versions"][0], "稳定", True, note="红色主题")
    second["created"] = first["created"]
    snapshots.save(store, a, a["versions"][0], "变更前")
    conn = sqlite3.connect(store / "catalog.sqlite")
    with conn:
        conn.execute("UPDATE catalog SET body=? WHERE id=1", (json.dumps(catalog.compact(data)),))
    conn.close()
    return a, first, second


class SnapshotTests(unittest.TestCase):
    def setUp(self):
        (root / "build/checks").mkdir(parents=True, exist_ok=True)
        temp = tempfile.TemporaryDirectory(dir=root / "build/checks")
        self.addCleanup(temp.cleanup)
        self.parent = Path(temp.name).resolve()
        self.store = self.parent / ws.DATA_NAME
        self.a, self.first, self.second = setup(self.parent)
        self.req = dict(parent=str(self.parent), workspace=self.a["id"], expected=self.a["current"])
        self.folder = self.store / "versions" / self.a["current"]
        self.archive = self.store / "snapshots" / (self.first["content"] + ".zip")
        self.review = self.check()
        self.before = self.original()

    def check(self, snap=None):
        return ws.action(dict(self.req, action="snapshot-check", version=(snap or self.first)["id"]))["result"]["snapshotCheck"]

    def original(self):
        return ws.action(dict(parent=str(self.parent), action="list"))["workspaces"]

    def unchanged(self):
        self.assertEqual(self.before, self.original())
        self.assertEqual(len(list((self.store / "versions").iterdir())), 2)

    def copy(self, **kwargs):
        request = dict(self.req, action="snapshot-copy", version=self.first["id"], review=self.review["id"], name="副本")
        return ws.action({**request, **kwargs})

    def test_copy(self):
        self.assertFalse(self.review["copyIssues"])
        self.assertLess(self.review["copyRequired"], self.review["required"])
        with patch.object(ws, "probe") as verify:
            result = self.copy()["workspaces"]
            verify.assert_called_once()
        self.assertEqual(self.before, result[:2])
        target = result[2]
        self.assertFalse(target.get("snapshots"))
        self.assertEqual(len(target["versions"]), 1)
        for key in ["locked", "bindings", "protected"]:
            self.assertEqual(target[key], self.first[key])
        new = self.store / "versions" / target["current"]
        self.assertEqual(ws.fingerprint(snapshots.files_for(new))[0], self.first["content"])
        self.assertEqual(ws.fingerprint(snapshots.files_for(self.folder))[0], self.second["content"])
        self.assertFalse((new / "ComfyUI/main.py").samefile(self.folder / "ComfyUI/main.py"))

    def test_stale(self):
        for change in (dict(review=None), dict(version=self.second["id"]), dict(expected="different")):
            with self.assertRaises(ValueError):
                self.copy(**change)
        (self.folder / "ComfyUI/user/default/comfy.settings.json").write_text("{}")
        with self.assertRaisesRegex(ValueError, "重新核对"):
            self.copy()
        self.unchanged()

    def test_missing_archive(self):
        self.archive.unlink()
        self.assertFalse(self.check()["archiveOk"])
        with self.assertRaisesRegex(ValueError, "未找到"):
            self.copy()
        self.unchanged()

    def test_corrupted(self):
        self.archive.write_bytes(b"corrupt")
        self.assertTrue(self.check()["copyIssues"])
        with self.assertRaisesRegex(ValueError, "校验失败"):
            self.copy()
        self.unchanged()

    def test_missing_layer(self):
        next((self.store / "torch").glob("*/fixture.txt")).unlink()
        self.assertFalse(self.check()["sharedOk"])
        with self.assertRaisesRegex(ValueError, "共享运行环境"):
            self.copy()
        self.unchanged()

    def test_probe_failure(self):
        with patch.object(ws, "probe", side_effect=ValueError("probe")), self.assertRaisesRegex(ValueError, "probe"):
            self.copy()
        self.unchanged()

    def test_source_change_during_restore(self):
        live = self.folder / "ComfyUI/user/default/workflows/a.json"
        with patch.object(ws, "probe", side_effect=lambda *args: live.write_bytes(b"{}")):
            with self.assertRaisesRegex(ValueError, "重新核对"):
                ws.action(dict(self.req, action="restore", review=self.review["id"], version=self.first["id"]))
        self.assertEqual(live.read_bytes(), b"{}")
        self.unchanged()

    def test_historical_combo(self):
        # Different core, group and manually requested package added after the snapshot.
        current = ws.action(dict(parent=str(self.parent), action="list"))
        item = current["workspaces"][0]
        old = item["versions"][0]
        group = deepcopy(current["groups"][0])
        pin = dict(old["sources"]["ComfyUI"], label="v0.42.0", digest="b"*64, commit="f"*40)
        group.update(id=ws.uid(), corePin=pin)
        current["groups"].append(group)
        new = deepcopy(old)
        folder = self.store / "versions" / ws.uid()
        shutil.copytree(self.folder, folder)
        (folder / "ComfyUI/comfyui_version.py").write_text('__version__ = "0.42.0"')
        (folder / "venv/Lib/site-packages/paint.py").write_text("x = 1")
        new.update(path=str(folder), id=folder.name, group=group["id"], manifest=ws.manifest(folder)[0],
                   packages={"paint": "2.0"}, requested={"paint": "paint==2.0"})
        new["sources"]["ComfyUI"] = pin
        item.update(versions=[new, old], current=new["id"], protected=["package:paint"])
        conn = sqlite3.connect(self.store / "catalog.sqlite")
        with conn:
            conn.execute("UPDATE catalog SET body=? WHERE id=1", (json.dumps(catalog.compact(current)),))
        conn.close()
        self.req["expected"] = new["id"]
        self.review = self.check()
        self.assertTrue(any(r["count"] and r["label"] == "ComfyUI 本体" for r in self.review["rows"]))
        with patch.object(ws, "probe") as probe:
            result = self.copy()["workspaces"]
            restored = result[2]["versions"][0]
            self.assertEqual(probe.call_args.args[1]["id"], old["group"])
            self.assertEqual(restored["sources"], old["sources"])
            self.assertFalse(restored.get("requested"))
            self.assertEqual(restored["restoredFrom"]["revision"], old["id"])
            self.assertEqual(result[0]["current"], new["id"])
            self.assertEqual(result[0]["protected"], ["package:paint"])
            self.assertEqual(self.original()[2]["versions"][0]["group"], old["group"])

    def test_no_mutation_during_review(self):
        db = self.store / "catalog.sqlite"
        digest = db.read_bytes()
        self.check()
        self.assertEqual(digest, db.read_bytes())
        self.assertEqual(self.review["id"], self.check()["id"])
        self.unchanged()

    def test_move_and_active_lease(self):
        with transactions.active(self.store, self.a["id"]):
            with self.assertRaisesRegex(ValueError, "正在运行"):
                self.copy()
        moved = self.parent / "moved"
        shutil.copytree(self.store, moved / ws.DATA_NAME)
        with self.assertRaisesRegex(ValueError, "重新核对"):
            self.copy(parent=str(moved))
        self.unchanged()

    def test_redirected_target(self):
        import _winapi
        versions = self.store / "versions"
        target = self.parent / "elsewhere"
        versions.rename(target)
        _winapi.CreateJunction(str(target), str(versions))
        try:
            with self.assertRaisesRegex(ValueError, "重定向"):
                self.copy()
        finally:
            versions.rmdir()
            target.rename(versions)
        self.unchanged()

    def test_target_write_during_probe(self):
        def change(folder, *args):
            (folder / "ComfyUI/main.py").write_bytes(b"altered")
        with patch.object(ws, "probe", change), self.assertRaisesRegex(ValueError, "验证期间文件已变化"):
            self.copy()
        self.unchanged()

    def test_interrupted_commit(self):
        # Leave an unarchived working edit, so the operation will have a new backup to roll back.
        file = self.folder / "ComfyUI/user/default/workflows/extra.json"
        file.write_bytes(b"{}")
        audit = self.check()
        archives = {p.name: p.read_bytes() for p in (self.store / "snapshots").glob("*.zip")}
        with patch.object(ws, "probe"), patch.object(catalog, "commit", side_effect=OSError("locked")):
            with self.assertRaisesRegex(OSError, "locked"):
                ws.action(dict(self.req, action="restore", version=self.first["id"], review=audit["id"]))
        self.assertEqual(archives, {p.name: p.read_bytes() for p in (self.store / "snapshots").glob("*.zip")})
        self.assertEqual(file.read_bytes(), b"{}")
        self.unchanged()

    def test_disk(self):
        with patch.object(snapshots.shutil, "disk_usage") as usage:
            usage.return_value.free = self.review["copyRequired"] - 1
            with self.assertRaisesRegex(ValueError, "空间不足"):
                self.copy()
            self.unchanged()
            usage.return_value.free += 1
            check = self.check()
            self.assertTrue(check["issues"])
            self.assertFalse(check["copyIssues"])
            with patch.object(ws, "probe"):
                self.copy()

    def test_missing_current(self):
        self.folder.rename(self.parent / "moved")
        self.review = self.check()
        self.assertTrue(self.review["warnings"])
        with patch.object(ws, "probe"):
            self.copy()
        self.assertFalse(self.folder.exists())

    def test_restore_roundtrip(self):
        with patch.object(ws, "probe"):
            for snap in [self.first, self.second, self.first]:
                audit = self.check(snap)
                current = ws.action(dict(self.req, action="restore", review=audit["id"],
                                         version=snap["id"]))["workspaces"][0]
                self.assertNotEqual(self.req["expected"], current["current"])
                self.req["expected"] = current["current"]
                version = self.store / "versions" / current["current"]
                self.assertEqual(ws.fingerprint(snapshots.files_for(version))[0], snap["content"])
                self.assertEqual(current["locked"], snap["locked"])
            self.assertEqual(len(current["versions"]), 4)
            self.assertEqual(self.original()[1], self.before[1])


class LocalInterpreterTests(unittest.TestCase):
    def test_missing_version_real_interpreter(self):
        checks = root / "build/checks"
        checks.mkdir(parents=True, exist_ok=True)
        with tempfile.TemporaryDirectory(dir=checks) as base:
            parent = Path(base).resolve()
            store = parent / ws.DATA_NAME
            source, first, _ = setup(parent, interpreter=True)
            expected = source["current"]
            old = store / "versions" / expected
            old.rename(parent / "unavailable")
            request = dict(parent=str(parent), workspace=source["id"], expected=expected, version=first["id"])
            review = ws.action(dict(request, action="snapshot-check"))["result"]["snapshotCheck"]
            self.assertTrue(review["warnings"])
            for op in ("snapshot-copy", "restore"):
                result = ws.action(dict(request, action=op, name="独立恢复", review=review["id"]))
                current = result["workspaces"][2 if op == "snapshot-copy" else 0]
                folder = store / "versions" / current["current"]
                self.assertEqual(ws.fingerprint(snapshots.files_for(folder))[0], first["content"])
                self.assertEqual(current["locked"], ["Brush"])
                self.assertFalse(old.exists())
                ws.action(dict(parent=str(parent), action="verify", workspace=current["id"], expected=current["current"]))


if __name__ == "__main__":
    if sys.argv[1:] == ["--fixture"]:
        parent = root / "build/checks/snapshot-ui-09"
        parent.mkdir(parents=True, exist_ok=False)
        setup(parent, interpreter=True)
    else:
        unittest.main()
