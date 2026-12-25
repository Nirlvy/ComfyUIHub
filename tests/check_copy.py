"""Compare the disposable cold restore with the two selected source trees. Never write."""
import hashlib
import os
import sys
from pathlib import Path
from concurrent.futures import ThreadPoolExecutor
from time import monotonic

SKIP = {"user", "models", "temp", "input", "output", ".git"}


def files(base, source=False):
    found = set()
    for section in ("ComfyUI", "python"):
        for root, dirs, names in os.walk(base / section, onerror=fail):
            rel = Path(root).relative_to(base)
            if source and rel == Path("ComfyUI"):
                dirs[:] = [d for d in dirs if d not in SKIP]
            for child in [*dirs, *names]:
                path = base / rel / child
                if path.is_symlink() or path.is_junction():
                    raise RuntimeError(f"Unexpected link {rel / child}")
            found.update(rel / name for name in names)
    return found


def fail(error):
    raise error


def compare(roots, file):
    digests = []
    for root in roots:
        with (root / file).open("rb") as f:
            digests.append(hashlib.file_digest(f, "sha256").digest())
    if len(set(digests)) != 1:
        raise RuntimeError(f"Content mismatch {file}")
    return (roots[0] / file).stat().st_size


def main():
    roots = [Path(arg).resolve(strict=True) for arg in sys.argv[1:]]
    if len(set(roots)) != 3:
        raise ValueError("Specify source, copy, restore")
    start = monotonic()
    paths = files(roots[0], True)
    if not paths:
        raise RuntimeError("No source files")
    for root in roots[1:]:
        delta = paths.symmetric_difference(files(root))
        if delta:
            raise RuntimeError(f"{len(delta)} path mismatches including {next(iter(delta))}")
    with ThreadPoolExecutor(max_workers=6) as executor:
        total = sum(executor.map(lambda path: compare(roots, path), paths))
    print(f"Matched source, A and B: {len(paths)} files, {total} bytes, {monotonic()-start:.1f}s")


if __name__ == "__main__":
    main()
