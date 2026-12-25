"""Re-check the selected original files against the pre-launch cold archive after the probes."""
import hashlib
import sys
import tarfile
from pathlib import Path
from time import monotonic
import runpy

files = runpy.run_path(str(Path(__file__).with_name("check_copy.py")))["files"]
root = Path(sys.argv[1]).resolve(strict=True)
expected = files(root, True)
total = len(expected)
start = monotonic()
with tarfile.open(sys.argv[2], "r:", stream=True) as archive:
    for member in archive:
        if member.isdir():
            continue
        name = Path(member.name)
        if not member.isreg() or name not in expected:
            raise RuntimeError("Unexpected archive entry")
        with archive.extractfile(member) as saved, (root / name).open("rb") as present:
            if hashlib.file_digest(saved, "sha256").digest() != hashlib.file_digest(present, "sha256").digest():
                raise RuntimeError(f"Original changed: {name}")
        expected.remove(name)
if expected or not total:
    raise RuntimeError(f"Missing files: {len(expected)}")
print(f"Original verified vs pre-probe archive: {total} files in {monotonic()-start:.1f}s")
