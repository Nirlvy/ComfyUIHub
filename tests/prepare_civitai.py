"""Read locally supplied public archives only. Never use archive paths or execute their contents."""
import hashlib
import io
import json
from pathlib import Path
import zipfile


def workflows(data):
    if not data.startswith(b"PK"):
        yield data
        return
    with zipfile.ZipFile(io.BytesIO(data)) as archive:
        entries = [item for item in archive.infolist() if item.filename.lower().endswith(".json")]
        remaining = 20 * 1024**2
        for item in entries:
            limit = min(remaining, 5 * 1024**2)
            with archive.open(item) as stream:
                content = stream.read(limit + 1)
            if len(content) > limit:
                raise ValueError("Sample too large")
            remaining -= len(content)
            yield content


lab = Path(__file__).resolve().parents[1] / "build/checks/civitai-lab"
samples = json.loads(Path(__file__).with_name("civitai-samples.json").read_bytes())
count = 0
for version, meta in samples.items():
    source = lab / f"{version}.data"
    if not source.exists():
        continue
    with source.open("rb") as stream:
        payload = stream.read(5 * 1024**2)
    if hashlib.sha256(payload).hexdigest() != meta["sha256"] or source.stat().st_size != len(payload):
        raise SystemExit(f"Unexpected archive digest {version}")
    output = lab / "json"
    output.mkdir(exist_ok=True)
    accepted = 0
    for index, raw in enumerate(workflows(payload)):
        doc = json.loads(raw)
        if not isinstance(doc, dict) or not isinstance(doc.get("nodes"), list):
            continue
        dest = output / f"{version}-{index}.json"
        if not dest.exists():
            with dest.open("xb") as f:
                f.write(raw)
        elif dest.read_bytes() != raw:
            raise SystemExit(f"Existing fixture differs for {dest.name}")
        accepted += 1
    if accepted != meta["graphs"]:
        raise SystemExit(f"Unexpected graph count {version}")
    count += accepted
if not count:
    raise SystemExit("No input files. See tests/README.md.")
print(f"Checked {count} public graphs.")
