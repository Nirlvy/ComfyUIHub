"""Follow-up to the isolated Debug workflow-deps exercise. No engine, model or plugin imports."""
from pathlib import Path
import sys
from unittest.mock import patch

root = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(root / "src/Backend"))
import snapshots
import trial_server
import workspace as ws


def verify():
    base = root / "build/checks/workflow-deps"
    store = base / ws.DATA_NAME
    data = ws.action(dict(action="list", parent=str(base)))
    item = next(w for w in reversed(data["workspaces"]) if w["name"].startswith("依赖测试 ") and len(w.get("snapshots", [])) == 3)
    other = next(w for w in data["workspaces"] if w["name"] == "独立对照 " + item["name"].split()[-1])
    current = ws.find(item["versions"], item["current"])
    control = ws.find(other["versions"], other["current"])
    snapshot = item["snapshots"][0]
    original = ws.find(item["versions"], snapshot["revision"])
    for rev in (current, original, control):
        assert ws.matches_revision(store / "versions" / rev["id"], rev)
    assert original["sources"] == control["sources"] and original["packages"] == control["packages"]
    assert original["workflowOrigins"] == control["workflowOrigins"]
    assert len(control["workflowOrigins"]) == 5 and len(control["packages"]) == 12
    assert current["plan"]["plugins"] == ["rgthree-comfy"] and set(current["packages"]) == {"pyparsing"}
    assert current["requested"] == original["requested"] and "package:pyparsing" in item["protected"]
    def prefs(rev):
        return snapshots.preference_state(store / "versions" / rev["id"])
    assert prefs(original) == prefs(control) and len(prefs(control)) == 2 and len(prefs(current)) == 1
    def private_files(rev):
        inv = ws.managed_inventory(store / "versions" / rev["id"])
        inv.installed_packages()
        inv.site = inv.locations[-1]
        return ws.fingerprint(ws.package_files(inv, ["pyparsing"]))
    assert private_files(original) == private_files(current)
    print("Verified current, manual distribution, control, source and both preference sets", flush=True)
    req = dict(parent=str(base), workspace=item["id"], expected=current["id"], version=snapshot["id"])
    plan = ws.action(dict(req, action="snapshot-check"))["result"]["snapshotCheck"]
    assert not plan["copyIssues"], plan["copyIssues"]
    restored = ws.action(dict(req, action="snapshot-copy", review=plan["id"], name="清理前副本 " + ws.uid()[:8]))
    assert data["workspaces"] == restored["workspaces"][:-1]
    copy = restored["workspaces"][-1]
    rev = copy["versions"][0]
    assert ws.matches_revision(store / "versions" / rev["id"], rev)
    assert prefs(rev) == prefs(original) and rev["workflowOrigins"] == original["workflowOrigins"]
    assert rev["packages"] == original["packages"] and rev["requested"] == original["requested"]
    assert copy["protected"] == snapshot["protected"]
    print("PASS snapshot-copy: 2 JSON, 5 plugins, 12 private packages, manual root, existing workspaces unchanged")


if __name__ == "__main__":
    with patch.object(trial_server, "validate", side_effect=AssertionError("Unexpected engine launch")):
        verify()
