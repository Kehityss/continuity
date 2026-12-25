"""Single-use, task-specific public handoff notes. No background note ingestion."""
import re
import uuid

from . import vault
from .engine import checkpoint_prompt
from .state import Fence, TASK_HANDOFF

TARGETS = ("devin", "antigravity", "codex", "ollama", "colab", "kaggle", "opencode",
           "gemini", "groq", "cloudflare", "huggingface", "github", "omniroute", "freellmapi")


def _path(task):
    if not re.fullmatch(r"[a-f0-9]{16}", task.id):
        raise ValueError("invalid task id")
    return vault.shared() / f"AI Continuity - Handoff {task.id} {task.lease_epoch}.md"


def _prefix(store, task, target):
    if task.route != "public" or task.context or target not in TARGETS:
        raise ValueError("only explicitly public tasks can be shared")
    idx = store.pending_step_index(task.id)
    if idx is None or idx != task.current_step:
        raise ValueError("no matching pending step")
    instruction = store.handoff_step(task.id, idx)["prompt"]
    prompt = checkpoint_prompt(store, task, instruction).replace("\r\n", "\n").replace("\r", "\n")
    if vault.SECRET.search(prompt) or len(prompt) > 32000:
        raise ValueError("unsafe or oversized handoff")
    # Indent all reference text so Markdown embeds and links cannot render.
    reference = "\n".join("    " + line for line in prompt.split("\n"))
    return (f"# AI Continuity handoff for {target}\n\n"
            f"Task {task.id} · Step {idx + 1} · Revision {task.lease_epoch}\n\n"
            "Use only a verified free or included model with paid overages disabled.\n"
            "Copy the indented request into a fresh session. Review its reply, then paste\n"
            "only the answer below the final heading. Keep the text above it unchanged.\n\n"
            + reference + "\n\n## Reviewed answer\n")


def export(store, tid, target):
    task = store.get_task(tid)
    if not task or task.route != "public" or task.context or target not in TARGETS:
        raise ValueError("public task required")
    owner = "export-" + uuid.uuid4().hex
    epoch = store.claim(tid, owner, 30, due_only=True)
    if epoch is None:
        raise ValueError("task busy, paused, delayed or finished")
    try:
        task = store.get_task(tid)
        path = _path(task)
        prefix = _prefix(store, task, target)
        with path.open("x", encoding="utf-8") as f:
            f.write(prefix + "\n")
        store.park_handoff(Fence(tid, owner, epoch), target, task.current_step)
        return path
    except BaseException:
        store.release_lease(tid, owner, epoch)
        raise


def resume(store, tid, *, cancel=False):
    task = store.get_task(tid)
    if not task or task.status != TASK_HANDOFF:
        raise ValueError("no active handoff")
    answer = None
    if not cancel:
        path = _path(task)
        if path.resolve(strict=True) != path or not path.is_file():
            raise ValueError("unsafe handoff path")
        with path.open(encoding="utf-8-sig") as f:
            body = f.read(65537)
        prefix = _prefix(store, task, task.handoff_to)
        if len(body) > 65536 or not body.startswith(prefix):
            raise ValueError("wrong or edited handoff")
        answer = body[len(prefix):].strip()
        if not answer or vault.SECRET.search(answer):
            raise ValueError("missing or unsafe answer")
    store.finish_handoff(task, answer)
    return store.get_task(tid).status
