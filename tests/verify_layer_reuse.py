"""Rebuild two real public-dependency layers in scratch space and check NTFS reuse and cleanup."""
from pathlib import Path
import stat
import sys
import tempfile

root = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(root / "src/Backend"))
import bootstrap
import updates
import workspace as ws

parent = root / "build/checks/工作区验收"
catalog = ws.action(dict(parent=str(parent), action="list"))
store = parent / ws.DATA_NAME
first, second = [next(g for g in catalog["groups"] if g["source"] == "ComfyUI " + tag)
                 for tag in ("0.41.0", "0.49.0")]
assert first["torchId"] == second["torchId"] and first["pythonId"] == second["pythonId"]
old = ws.verify_layer(store, "common", first["commonId"])
new = ws.verify_layer(store, "common", second["commonId"])
scratch = (root / "build/checks").resolve()
with tempfile.TemporaryDirectory(dir=scratch, prefix="layer-reuse-") as td:
    dest = Path(td)
    assert dest.resolve().parent == scratch
    (dest / "common").mkdir()
    bootstrap.session = bootstrap.Downloads(dest)
    try:
        before, original_size = ws.layer(dest, "common", ws.tree(old))
        assert before == first["commonId"]
        prior = dest / "common" / before
        src = updates.packages_at(prior, first["python"])
        next_src = updates.packages_at(new, second["python"])
        unchanged = {k for k, v in next_src.installed.items() if src.installed.get(k) == v}
        chosen = updates.join_files(ws.package_files(src, unchanged),
                                    ws.package_files(next_src, next_src.installed.keys() - unchanged))
        after, size = ws.layer(dest, "common", chosen, reuse=prior)
        latest = dest / "common" / after
        assert after == second["commonId"] and after != before
        linked = [p for n, p in ws.tree(latest).items() if (prior / n).exists() and p.samefile(prior / n)]
        reused = sum(f.stat().st_size for f in linked)
        assert not any(f.stat().st_mode & stat.S_IWRITE for f in linked)
        print(f"Actual shared files {len(linked)}, reused {reused:,} / {size:,} bytes, "
              f"new file bytes {size-reused:,}, saved {100*reused/size:.1f}%", flush=True)
        ws.discard(latest)
        assert ws.verify_layer(dest, "common", before) == prior
        assert not any(p.stat().st_mode & stat.S_IWRITE for p in ws.entries(prior))
        print("PASS original immutable layer and both real digests verified", flush=True)
    finally:
        for path in reversed(bootstrap.session.created_layers):
            if path.exists():
                assert path.resolve().parent == dest / "common"
                ws.discard(path)
