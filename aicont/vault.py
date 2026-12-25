"""Limited Obsidian integration. No recursive reads or remote context."""
import json
import os
import re
import tempfile
from pathlib import Path

CONTEXT = "AI Continuity - Project Context.md"
STATUS = "AI Continuity - Runner Status.md"
HEADER = "<!-- aicont generated status v1 -->"
SEED = """# AI Continuity project context

Python 3.11+, standard library only. Keep task checkpoints in SQLite.
Maintain owner and expiry checks. Test crash recovery and provider handoff.
Keep additional API spend at zero. Keep this project isolated from Marrow.
Use synthetic examples. Never put credentials or personal data in this note.
"""
SECRET = re.compile(
    r"(?i)-----BEGIN .*PRIVATE KEY|(?:password|secret|token|api[_ -]?key)\s*[:=]"
    r"|bearer\s+\S+|(?:sk-|ghp_|github_pat_|AIza|nvapi-)[\w-]{10,}"
    r"|https?://[^/\s]+@|[a-zA-Z0-9_+/=-]{48,}")


def shared():
    override = os.getenv("AICONT_VAULT")
    if override:
        root = Path(override).resolve(strict=True)
    else:
        path = Path(os.environ["APPDATA"]) / "obsidian/obsidian.json"
        vaults = json.loads(path.read_text(encoding="utf-8-sig"))["vaults"]
        roots = [Path(v["path"]) for v in vaults.values()
                 if Path(v["path"]).name in ("Vikas - Brain", "Vikas - Main Brain")]
        if len(roots) != 1:
            raise ValueError("set AICONT_VAULT to the intended vault")
        root = roots[0].resolve(strict=True)
    folder = root / "Shared_Memory"
    if not (root / ".obsidian").is_dir() or folder.resolve(strict=True) != folder:
        raise ValueError("expected a vault with a regular Shared_Memory directory")
    return folder


def initialize():
    path = shared() / CONTEXT
    try:
        with path.open("x", encoding="utf-8") as note:
            note.write(SEED)
    except FileExistsError:
        read_context()
        return False
    return True


def read_context():
    path = shared() / CONTEXT
    if path.resolve(strict=True) != path or not path.is_file():
        raise ValueError("unsafe context path")
    with path.open(encoding="utf-8-sig") as f:
        data = f.read(4097)
    if len(data) > 4096 or not data.strip() or SECRET.search(data):
        raise ValueError("context must be nonempty, <=4096 characters and free of secrets")
    return data


def publish(store):
    """Generate a metadata-only local handoff without copying prompts or answers."""
    path = shared() / STATUS
    if path.resolve() != path:
        raise ValueError("unsafe status path")
    if path.exists() and not path.read_text(encoding="utf-8").startswith(HEADER + "\n"):
        raise ValueError("refusing to overwrite an unmanaged note")
    rows = [HEADER, "# AI Continuity runner status", "", "[[AI Continuity - Project Context]]",
            "", "| Task | State | Checkpoints |", "|---|---|---:|"]
    for task in store.list_tasks():
        if (task.route == "local" and task.context and re.fullmatch("[0-9a-f]{16}", task.id)
                and task.status in ("pending", "running", "waiting", "failed", "done")):
            rows.append(f"| {task.id} | {task.status} | {len(store.task_result(task.id))} |")
    with tempfile.NamedTemporaryFile(dir=path.parent, delete=False, mode="w",
                                     encoding="utf-8") as tmp:
        tmp.write("\n".join(rows) + "\n")
    try:
        os.replace(tmp.name, path)
    finally:
        Path(tmp.name).unlink(missing_ok=True)
