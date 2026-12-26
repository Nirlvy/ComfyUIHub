"""Verify the built-in core declarations using only a local checkout with release tags.

python scripts/verify-core-capabilities.py PATH_TO_COMFYUI
Use --emit to inspect regenerated C# on stdout. Never imports the checkout.
"""
import argparse
import ast
import collections
from functools import cache
import os
from pathlib import Path
import re
import subprocess

TABLE = Path(__file__).resolve().parents[1] / "src/Desktop/Services/Workflows/WorkflowCoreData.cs"
# Checked contiguous window. Extending this requires review of the upstream widget layouts.
FIRST, LAST = (0, 10, 0), (0, 49, 3)
EXTRAS = ("minimax_h3", "moss_image", "sparse_attention", "model_advanced",
          "resolution", "seed", "math", "primitive", "video")
NODES = set("""MOSSImageLayoutPrompt MOSSImageControl TextEncodeMOSSImageEdit
    EmptyMiniMaxH3LatentAV MiniMaxH3ImageToVideo MiniMaxH3SigmaShift MiniMaxH3ReferenceToVideo
    MiniMaxH3AddGuide MiniMaxH3FunControlNetApply MiniMaxH3ImageConditioning PH3ImageConditioning
    MiniMaxH3LatentUpscaleWithModel ModelMergeMiniMaxH3 ModelAttentionBackend BlockSparseAttention
    ResolutionSelector SeedNode ComfyMathExpression PrimitiveFloat PrimitiveInt PrimitiveString
    PrimitiveBoolean PrimitiveStringMultiline CreateVideo SaveVideo""".split())


@cache
def registered_nodes(source):
    # A declared node that is not returned by get_node_list does not ship.
    tree = ast.parse(source)
    methods = [m for m in ast.walk(tree) if isinstance(m, ast.AsyncFunctionDef) and m.name == "get_node_list"]
    if len(methods) != 1 or not isinstance(methods[0].body[-1], ast.Return):
        raise ValueError("Review dynamic get_node_list")
    nodes = methods[0].body[-1].value
    if not isinstance(nodes, ast.List) or not all(isinstance(n, ast.Name) for n in nodes.elts):
        raise ValueError("Review dynamic node registration")
    classes = {n.id for n in nodes.elts}
    return {arg.value.value for cls in tree.body if isinstance(cls, ast.ClassDef) and cls.name in classes
            for arg in ast.walk(cls) if isinstance(arg, ast.keyword) and arg.arg == "node_id"
            and isinstance(arg.value, ast.Constant)}


def scan(sources):
    """Read only reviewed declarative layouts. Fail if the upstream format changes."""
    nodes = sources["nodes.py"]
    for loader, prefix in (("CLIPLoader", ["clip_name"]), ("DualCLIPLoader", ["clip_name1", "clip_name2"])):
        body = nodes.split(f"class {loader}:", 1)[1].split("\nclass ", 1)[0]
        inputs = body.split('"required":', 1)[1].split('"optional"', 1)[0]
        if f'"{loader}": {loader},' not in nodes or re.findall(r'"(\w+)"\s*:', inputs) != prefix + ["type"]:
            raise ValueError(f"Review {loader} widget order")
        options = ast.literal_eval(re.search(r'"type":\s*\((\[[^\]]+\])', inputs)[1])
        yield loader, "type", set(options)
    names = set()
    for name in EXTRAS:
        path = f"nodes_{name}.py"
        if f'"{path}"' not in nodes:
            continue
        body = sources["comfy_extras/" + path]
        if not body:
            raise ValueError(f"Unable to read {path}")
        if name == "model_advanced":
            if '"ModelAttentionBackend": ModelAttentionBackend' in body:
                names.add("ModelAttentionBackend")
            continue
        names.update(NODES.intersection(registered_nodes(body)))
        if name == "sparse_attention":
            choices = re.findall(r'io.DynamicCombo.Option\("([\w-]+)"', body)
            if not choices or 'io.DynamicCombo.Input("selection",' not in body:
                raise ValueError("Review BlockSparseAttention choices")
            yield "BlockSparseAttention", "selection", set(choices)
    yield None, None, names


def generate(folder):
    def git(*args, stdin=None):
        return subprocess.check_output(["git", "-C", str(folder), *args], input=stdin,
                                       env={**os.environ, "GIT_NO_LAZY_FETCH": "1"})

    tags = sorted(tuple(map(int, t[1:].split("."))) for t in git("tag", "--list", "v0.*").decode().splitlines()
                  if re.fullmatch(r"v0\.\d+\.\d+", t))
    tags = [t for t in tags if FIRST <= t <= LAST]
    if not tags or tags[0] != FIRST or tags[-1] != LAST:
        raise ValueError("Missing release tags")
    files = ["nodes.py", *(f"comfy_extras/nodes_{name}.py" for name in EXTRAS)]
    labels = ["v%d.%d.%d" % tag for tag in tags]
    commits = git("cat-file", "--batch-check=%(objectname)",
                  stdin="".join(t+"^{commit}\n" for t in labels).encode()).decode().splitlines()
    if len(set(commits)) != len(tags) or not all(re.fullmatch("[a-f0-9]{40}", c) for c in commits):
        raise ValueError("Ambiguous or missing commit")
    # Batch reads also preserve the distinction between absent extra modules and empty declarations.
    raw = git("cat-file", "--batch", stdin="".join(f"{c}:{f}\n" for c in commits for f in files).encode())
    pos = 0
    previous = collections.defaultdict(set)
    revisions, additions = [], []
    for tag, commit in zip(tags, commits):
        version = "new(%d, %d, %d)" % tag
        revisions.append(f'        ["{commit}"] = {version},')
        sources = {}
        for path in files:
            end = raw.index(b"\n", pos)
            length = raw[pos:end].split()[-1]
            pos = end + 1
            if length != b"missing":
                n = int(length)
                sources[path] = raw[pos:pos+n].decode()
                pos += n + 1
        entries = {(t, f): values for t, f, values in scan(sources)}
        for key, values in previous.items():
            if values - entries.get(key, set()):
                raise ValueError(f"Removed capability in {tag}, cannot use monotone evidence")
        for key, values in entries.items():
            added = values - previous[key]
            if added:
                if not all(re.fullmatch(r"[\w-]+", n) for n in added):
                    raise ValueError("Review selector format")
                selector = '"%s", "%s"' % key if key[0] else "null, null"
                for start in range(0, len(added), 5):
                    names = ", ".join(f'"{n}"' for n in sorted(added)[start:start+5])
                    additions.append(f"        ({version}, {selector}, [{names}]),")
            previous[key] = values
    if previous[None, None] != NODES:
        raise ValueError(f"Missing node evidence: {NODES - previous[None, None]}")
    return """// Generated by scripts/verify-core-capabilities.py from local upstream release tags.
// Available means declared in the release. No extrapolation outside the reviewed commits.
namespace Hub;

internal static class WorkflowCoreData
{
    internal static readonly (Version First, string? Type, string? Field, string[] Names)[] Additions =
    [
%s
    ];

    internal static readonly Dictionary<string, Version> Releases = new(StringComparer.OrdinalIgnoreCase)
    {
%s
    };
}
""" % ("\n".join(additions), "\n".join(revisions))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("checkout", type=Path)
    parser.add_argument("--emit", action="store_true")
    args = parser.parse_args()
    actual = generate(args.checkout)
    if args.emit:
        print(actual, end="")
    elif actual != TABLE.read_text(encoding="utf-8"):
        raise SystemExit("Core capability data differs. Review --emit output.")
    else:
        print("Verified all reviewed ComfyUI release commits and capability additions.")
