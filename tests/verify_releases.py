"""Offline checks for repository selection, manual imports, integrity and recovery."""
import hashlib
import io
import json
from pathlib import Path
import stat
import sys
import tempfile
import unittest
from unittest.mock import patch
import zipfile

root = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(root / "src/Backend"))
import bootstrap
import downloads
import releases
import snapshots
import sources
import updates
import workspace as ws


class Library(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory(dir=root / "build/checks")
        self.addCleanup(temp.cleanup)
        self.base = Path(temp.name).resolve()
        self.store = self.base / ws.DATA_NAME
        self.store.mkdir()
        bootstrap.session = downloads.Downloads(self.store)

    def test_repository_and_local_paths(self):
        for name in ("city96/ComfyUI-GGUF", "https://github.com/city96/ComfyUI-GGUF.git/"):
            self.assertEqual(releases.repository(name), "city96/ComfyUI-GGUF")
        for value in ("https://github.com.evil/Org/P", "https://user:pw@github.com/Org/P",
                      "https://github.com/Org/P?secret", "git://example.com/o/p", "user/..", "u/p/x"):
            self.assertRaises(ValueError, releases.repository, value)
        for value in ("ComfyUI", "NUL.py", ".", "folder/plugin", "plugin.disabled", "..\\evil", "x:ads"):
            self.assertRaises(ValueError, releases.component, value)
        self.assertEqual(releases.component("通用插件"), "通用插件")

    @patch("releases.get_json")
    def test_only_stable_core_and_last_good_cache(self, get):
        get.return_value = [{"tag_name": "v9.0.0", "prerelease": True},
                            {"tag_name": "v8.0.0", "draft": True}, {"tag_name": "v7.0.0"}]
        repo = releases.pin("ComfyUI")["repo"]
        result = releases.options(self.store, "ComfyUI", repo)
        self.assertEqual([x["label"] for x in result["options"]], ["v7.0.0", "v" + bootstrap.CORE])
        get.side_effect = ValueError("offline")
        cached = releases.options(self.store, "ComfyUI", repo)
        self.assertIn("offline", cached["warning"])
        self.assertEqual(result["options"], cached["options"])
        self.assertRaises(ValueError, releases.options, self.store, "ComfyUI", "user/fork")

    @patch("releases.get_json")
    def test_registry_dedup_and_missing_repository(self, get):
        get.return_value = {"nodes": [
            {"repository": "https://github.com/Org/Tools", "downloads": 99999},
            {"repository": "City96/ComfyUI-GGUF", "id": "comfyui-gguf", "downloads": 312},
            {"repository": "city96/ComfyUI-GGUF", "downloads": 13},
            {"repository": "user/private", "status": "NodeStatusBanned"},
            {"repository": "wrong/path/extra"}, {}]}
        results = releases.search("ComfyUI-GGUF")["matches"]
        self.assertEqual([x["repo"] for x in results], ["City96/ComfyUI-GGUF", "Org/Tools"])

    def test_safe_extraction(self):
        for name in ("repo/../x", "/absolute", "repo/a:b", "repo/aux.txt", "repo\\file", "repo./file"):
            blob = io.BytesIO()
            with zipfile.ZipFile(blob, "w") as archive:
                archive.writestr(name, "blocked")
                self.assertRaises(ValueError, sources.members, archive)
        info = zipfile.ZipInfo("repo/link")
        info.external_attr = stat.S_IFLNK << 16
        with zipfile.ZipFile(io.BytesIO(), "w") as archive:
            archive.writestr(info, "elsewhere")
            self.assertRaisesRegex(ValueError, "链接", sources.members, archive)

    def test_local_script_and_remote_selection(self):
        script = self.base / "Test.py"
        script.write_bytes(b"raise AssertionError('must never execute')")
        pin, archive, suggestion = sources.from_local(self.store, script, "Test.py")
        self.assertFalse(suggestion)
        self.assertEqual(pin["kind"], "手动导入")
        self.assertTrue(downloads.matches(archive, pin["digest"]))
        sources.extract(archive, self.base / "copied.py", True)
        self.assertEqual(script.read_bytes(), (self.base / "copied.py").read_bytes())
        with zipfile.ZipFile(self.base / "repo.zip", "w") as zip:
            zip.writestr("repo/Test.py", "replacement")
            zip.writestr("repo/nested/Test.py", "not selected")
            zip.writestr("repo/README.md", "text")
        sources.extract(self.base / "repo.zip", self.store / "Test.py", True)
        self.assertEqual((self.store / "Test.py").read_bytes(), b"replacement")
        self.assertRaises(ValueError, sources.extract, self.base / "repo.zip", self.store / "Other.py", True)

    def test_static_only(self):
        plug = self.base / "node"
        plug.mkdir()
        (plug / "__init__.py").write_text("raise AssertionError")
        (plug / "install.py").write_text("raise AssertionError")
        self.assertRaisesRegex(ValueError, "安装脚本", sources.declarations, plug, "node", "3.13.17")
        (plug / "install.py").unlink()
        (plug / "requirements.txt").write_text("pkg @ https://example.invalid/x.whl")
        self.assertRaisesRegex(ValueError, "声明", sources.declarations, plug, "node", "3.13.17")

    def test_plugin_python_version(self):
        plug = self.base / "node"
        plug.mkdir()
        (plug / "__init__.py").write_text("raise AssertionError")
        (plug / "pyproject.toml").write_text('[project]\nrequires-python = ">=3.13"\n')
        self.assertRaisesRegex(ValueError, "Python >=3.13", sources.declarations, plug, "node", "3.12.10")
        self.assertEqual(sources.declarations(plug, "node", "3.13.17")[0], [])

    def test_native_wheel_precedence_and_locks(self):
        names = ["demo-1.0-py3-none-any.whl", "demo-1.0-cp310-abi3-win_amd64.whl",
                 "demo-1.0-cp313-cp313-manylinux1_x86_64.whl"]
        wheels = [dict(url="https://files.pythonhosted.org/packages/bb/" + f,
                       hashes={"sha256": "b"*64}, size=1234) for f in names]
        lock = dict(packages=[dict(name="Demo", version="1.0", wheels=wheels)])
        self.assertTrue(sources.wheel_lock(lock, {}, {}, (3, 13))["demo"]["url"].endswith(names[1]))
        self.assertRaisesRegex(ValueError, "冲突", sources.wheel_lock, lock, {"demo": "0.9"}, {"demo"}, (3, 13))
        self.assertFalse(sources.wheel_lock(lock, {"demo": "1.0"}, {"demo"}, (3, 13)))

    def test_read_only_common_layers_reuse_only_eligible_files(self):
        common = self.store / "common"
        common.mkdir()
        unchanged, updated = self.base / "stable", self.base / "different"
        unchanged.write_bytes(b"s" * 524288)
        updated.write_bytes(b"first")
        original, _ = ws.layer(self.store, "common", {"stable": unchanged, "changed": updated})
        previous = common / original
        try:
            updated.write_bytes(b"new")
            candidates = {"stable": previous / "stable", "changed": updated}
            identity, _ = ws.layer(self.store, "common", candidates, reuse=previous)
            target = common / identity
            self.assertNotEqual(original, identity)
            self.assertEqual(ws.fingerprint(ws.tree(previous))[0], original)
            self.assertFalse((previous / "stable").stat().st_mode & stat.S_IWRITE)
            self.assertEqual((target / "changed").read_bytes(), b"new")
            ws.discard(target)
            self.assertFalse((previous / "stable").stat().st_mode & stat.S_IWRITE)
            self.assertEqual(ws.fingerprint(ws.tree(previous))[0], original)
            with patch("workspace.os.link", side_effect=OSError("unsupported")):
                other, _ = ws.layer(self.store, "common", candidates, reuse=previous)
            self.assertFalse((common / other / "stable").samefile(previous / "stable"))
            ws.discard(common / other)
        finally:
            ws.discard(previous)

    def test_local_archive_size_and_unpacked_size_checked_separately(self):
        path = self.base / "plugin.zip"
        with zipfile.ZipFile(path, "w", zipfile.ZIP_DEFLATED) as bundle:
            bundle.writestr("demo/__init__.py", "x" * 1024)
        with patch.object(sources, "MAX_SOURCE_ARCHIVE", path.stat().st_size - 1):
            self.assertRaisesRegex(ValueError, "插件 ZIP", sources.from_local, self.store, path, "demo")
        with zipfile.ZipFile(path) as bundle:
            self.assertRaisesRegex(ValueError, "解压大小", sources.members, bundle, 1023)
            self.assertEqual(len(sources.members(bundle, 1024)), 1)

    def test_synced_preset_integrity_and_snapshot_contents(self):
        folder = self.store / "versions" / ws.uid()
        (folder / "venv").mkdir(parents=True)
        plugin = folder / "ComfyUI/custom_nodes/renamed-plugin"
        remote = plugin / "presets_remote"
        remote.mkdir(parents=True)
        source = plugin / "qwenvl_presets.py"
        source.write_text("original")
        rev = dict(id=folder.name, manifest=ws.manifest(folder)[0])
        config = remote / "image.json"
        listing = remote / ".garage-manifest"
        config.write_bytes(b"{}")
        blob = hashlib.sha1(b"blob 2\0{}", usedforsecurity=False).hexdigest()
        listing.write_text(f"image.json {blob}\nnot_downloaded.json {blob}")
        self.assertTrue(ws.matches_revision(folder, rev))
        full = dict(manifest=ws.fingerprint(snapshots.files_for(folder))[0])
        self.assertNotEqual(full, dict(manifest=rev["manifest"]))
        self.assertTrue(ws.matches_revision(folder, full))  # Existing pre-cache-rule revision.
        saved = snapshots.save(self.store, {}, rev, "presets", manual=True)
        with zipfile.ZipFile(self.store / "snapshots" / (saved["content"] + ".zip")) as archive:
            self.assertEqual(archive.read(config.relative_to(folder).as_posix()), b"{}")
        for file in (config, source, remote / "my.json", remote / "hook.py"):
            with self.subTest(name=file.name):
                prior = file.read_bytes() if file.exists() else None
                file.write_bytes(b"changed")
                self.assertFalse(ws.matches_revision(folder, rev))
                self.assertFalse(ws.matches_revision(folder, full))
                if prior is None:
                    file.unlink()
                else:
                    file.write_bytes(prior)
        for invalid in ("../image.json", "tool.py", "C:/image.json", "a/b.json", "image.json\nimage.json"):
            listing.write_text(f"{invalid} {blob}")
            self.assertFalse(ws.matches_revision(folder, rev))

    def test_only_disjoint_manual_pages_may_share_a_root(self):
        shared = self.base / "common"
        private = self.base / "site"
        for folder, manual in ((shared, "isympy.1"), (private, "ttx.1")):
            dest = folder / "share/man/man1"
            dest.mkdir(parents=True)
            (dest / manual).write_text("manual")
        ws.check_module_paths([shared], private)
        for relative in ("share/man/man1/ISYMPY.1", "share/__init__.py", "share/man/man1/tool.pyd",
                         "share.py", "share/man/tool.pth", "share/config.json"):
            with self.subTest(relative=relative):
                extra = private / relative
                extra.write_text("untrusted")
                self.assertRaisesRegex(ValueError, "遮蔽共享模块.*share", ws.check_module_paths, [shared], private)
                extra.unlink()
        (shared / "TestModule").mkdir()
        (private / "testmodule.cp313-win_amd64.pyd").touch()
        self.assertRaisesRegex(ValueError, "遮蔽共享模块.*testmodule", ws.check_module_paths, [shared], private)
        site = self.base / "other"
        site.mkdir()
        self.assertRaisesRegex(ValueError, "两层共享包.*testmodule", ws.check_module_paths, [shared, private], site)

    def test_failed_change_leaves_no_unregistered_snapshot_or_candidate(self):
        import sqlite3
        code = ws.uid()
        folder = self.store / "versions" / code
        (folder / "venv").mkdir(parents=True)
        (folder / "ComfyUI").mkdir()
        (folder / "ComfyUI/main.py").write_text("# stays")
        group = dict(id=ws.uid(), plan=ws.package_plan({}))
        rev = dict(id=code, plan=ws.package_plan({}), packages={}, group=group["id"], manifest=ws.manifest(folder)[0])
        space = dict(id=ws.uid(), current=code, versions=[rev])
        payload = json.dumps(dict(groups=[group], workspaces=[space]))
        conn = sqlite3.connect(self.store / "catalog.sqlite")
        conn.execute("CREATE TABLE catalog(id INTEGER PRIMARY KEY, body TEXT NOT NULL)")
        conn.execute("INSERT INTO catalog VALUES(1,?)", (payload,))
        conn.commit()
        conn.close()
        req = dict(parent=str(self.base), action="switch", workspace=space["id"], expected=code, group=group["id"])
        db = self.store / "catalog.sqlite"
        before = db.read_bytes()
        with patch.object(ws, "paths", return_value=[]), patch.object(ws, "probe") as probe:
            verified = ws.action(dict(req, action="verify"))
            probe.assert_called_once()
            self.assertIn("ComfyUI", verified["workspaces"][0]["versions"][0]["sources"])
        self.assertEqual(db.read_bytes(), before)
        self.assertRaisesRegex(ValueError, "工作区版本已变化", ws.action, dict(req, action="verify", expected=ws.uid()))
        self.assertRaisesRegex(ValueError, "另一套运行环境", ws.action, req)
        self.assertFalse(list((self.store / "snapshots").glob("*.zip")))
        self.assertEqual(list(folder.parent.iterdir()), [folder])
        self.assertEqual(ws.manifest(folder)[0], rev["manifest"])

    def test_cache_scope(self):
        bucket = self.store / "downloads" / ("4"*64)
        bucket.mkdir(parents=True)
        for name in ("demo.whl", "second.whl.part", "keep.json", "notes.txt"):
            (bucket / name).write_bytes(b"123")
        other = self.store / "downloads" / "user"
        other.mkdir()
        (other / "example.whl").write_bytes(b"should stay")
        self.assertEqual(ws.cache_usage(self.store, True), dict(files=2, size=6, partial=1))
        self.assertEqual([p.name for p in sorted(bucket.iterdir())], ["keep.json", "notes.txt"])
        self.assertTrue((other / "example.whl").is_file())

    def test_review_pin_and_tamper(self):
        item = dict(id=ws.uid(), locked=[], bindings={})
        version = dict(id=ws.uid())
        plan = dict(workspace=item["id"], expected=version["id"], component="demo", bindings=None)
        payload = json.dumps(plan).encode()
        key = hashlib.sha256(payload).hexdigest()
        file = downloads.directory(self.store / "plans") / (key + ".json")
        file.write_bytes(payload)
        request = dict(review=key)
        self.assertEqual(updates.approved(self.store, item, version, request), plan)
        self.assertRaisesRegex(ValueError, "锁定", updates.approved, self.store, dict(item, locked=["demo"]), version, request)
        file.write_bytes(payload + b" ")
        self.assertRaisesRegex(ValueError, "过期", updates.approved, self.store, item, version, request)

    def test_snapshot_copies_dedup_drift_corruption_and_missing_revision(self):
        group = dict(id=ws.uid(), plan=ws.package_plan({}))
        version = dict(id=ws.uid(), group=group["id"], packages={}, plan=ws.package_plan({}))
        folder = self.store / "versions" / version["id"]
        item = dict(id=ws.uid(), current=version["id"], locked=["ComfyUI"], bindings={}, versions=[version])
        data = dict(workspaces=[item], groups=[group])
        for name in ("venv/pyvenv.cfg", "ComfyUI/main.py", "ComfyUI/user/default/comfy.settings.json",
                     "ComfyUI/user/default/workflows/测试.json", "ComfyUI/custom_nodes/one.py",
                     "ComfyUI/input/pic.png", "ComfyUI/output/pic.png", "ComfyUI/models/weights.safetensors"):
            f = folder / name
            f.parent.mkdir(parents=True, exist_ok=True)
            f.write_bytes(name.encode())
        version["manifest"] = ws.manifest(folder)[0]
        saved = snapshots.save(self.store, item, version, "one", True)
        again = snapshots.save(self.store, item, version, "two")
        self.assertEqual(again["digest"], saved["digest"])
        self.assertEqual(len(list((self.store / "snapshots").glob("*.zip"))), 1)
        self.assertEqual(saved["files"], 5)
        code = folder / "ComfyUI/main.py"
        code.write_bytes(b"edited")
        self.assertRaisesRegex(ValueError, "变化", snapshots.save, self.store, item, version, "bad")
        self.assertIsNone(snapshots.save(self.store, item, version, "recover", recovery=True))
        folder.rename(folder.with_name("old"))
        req = dict(action="restore", workspace=item["id"], expected=item["current"])
        self.assertEqual(updates.current(self.store, data, req)[1], version)
        item["locked"] = []
        dest = folder.parent / ws.uid()
        with patch("workspace.paths", return_value=[]), patch("workspace.probe") as probe:
            restored = snapshots.restore(self.store, dest, item, data, saved["id"])
            probe.assert_called_once()
        self.assertEqual(restored["manifest"], ws.manifest(dest)[0])
        self.assertEqual(item["locked"], ["ComfyUI"])
        self.assertFalse((dest / "ComfyUI/models").exists())
        (self.store / "snapshots" / (saved["content"] + ".zip")).write_bytes(b"bad")
        self.assertRaisesRegex(ValueError, "校验失败", snapshots.restore, self.store, dest, item, data, saved["id"])


if __name__ == "__main__":
    unittest.main()
