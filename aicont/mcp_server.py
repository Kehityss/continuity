"""AI-Continuity MCP server — line-delimited JSON-RPC 2.0 over stdio.

Exposes the task queue as MCP tools so any MCP-capable agent can submit,
inspect, run, approve and reject tasks without shelling out to the CLI.

Protocol rules:
  * exactly one JSON object per line on stdin; one response per request
  * stdout carries ONLY protocol messages — all diagnostics go to stderr
  * read-only tools (get_task, list_tasks, usage) never claim or mutate;
    run_once is the only tool that executes work

Run:  python -B -m aicont.mcp_server [--db PATH]
Client config:
  {"mcpServers": {"ai-continuity": {"command": "python",
    "args": ["-B", "-m", "aicont.mcp_server", "--db", "C:/path/aicont.db"]}}}
"""

from __future__ import annotations

import argparse
import json
import sys
import time
from pathlib import Path
from types import SimpleNamespace
from typing import Any, Optional

from . import cli as _cli
from .engine import RunnerConfig, TaskRunner
from .providers import ProviderError, ProviderRegistry, guard_text
from .routing import DIRECTED, registry_for
from .state import StateStore, valid_role

PROTOCOL_VERSION = "2025-03-26"
SERVER_INFO = {"name": "ai-continuity", "version": "0.12.0"}

ROUTES = ("legacy", "simulate", "local", "public")
TASK_STATUSES = ("pending", "running", "waiting", "awaiting_approval",
                 "done", "failed", "handoff")

# ---------------------------------------------------------------- tools ---

TOOLS = [
    {
        "name": "submit_task",
        "description": "Queue a checkpointed handoff. Use via on steps to pin "
                       "specific providers. prior_reply carries a finished reply "
                       "from an external agent. Default route is simulate.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "goal": {"type": "string", "description": "Task goal"},
                "prior_reply": {"type": "string", "description": "Finished reply from an external agent"},
                "steps": {
                    "type": "array", "minItems": 1,
                    "items": {
                        "oneOf": [
                            {"type": "string"},
                            {"type": "object", "properties": {
                                "prompt": {"type": "string"},
                                "via": {"type": "string", "enum": ["ollama", *DIRECTED]},
                                "approval": {"type": "boolean"},
                                "join": {"type": "boolean"},
                                "validate": {"type": "string"},
                                "depends_on": {"type": "array",
                                               "items": {"type": "integer"}},
                            }},
                        ]
                    },
                },
                "route": {"type": "string", "enum": list(ROUTES),
                          "description": "simulate (default, no provider "
                                         "calls), local, public, legacy"},
                "role": {"type": "string",
                         "description": "worker role tag [a-z0-9_-]"},
                "parent_id": {"type": "string",
                              "description": "existing task id to fan out "
                                             "from"},
                "join": {"type": "array", "items": {"type": "integer"},
                         "description": "0-based step indices that join on "
                                        "children"},
                "approval": {"type": "array", "items": {"type": "integer"},
                             "description": "0-based step indices that pause "
                                            "for human approval"},
            },
            "required": ["goal", "steps"],
        },
    },
    {
        "name": "get_task",
        "description": "Task detail: status, step, attempts, last_error, "
                       "parent/child counts. Raw checkpoint outputs are "
                       "omitted unless with_outputs=true.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "task_id": {"type": "string"},
                "with_outputs": {"type": "boolean", "default": False},
            },
            "required": ["task_id"],
        },
    },
    {
        "name": "list_tasks",
        "description": "List tasks, newest ordering by creation. "
                       "limit defaults to 50 (max 200).",
        "inputSchema": {
            "type": "object",
            "properties": {
                "status": {"type": "string", "enum": list(TASK_STATUSES)},
                "role": {"type": "string"},
                "limit": {"type": "integer", "default": 50},
            },
        },
    },
    {
        "name": "run_once",
        "description": "Run a single due task by ID, or all due tasks when omitted. May call providers.",
        "inputSchema": {"type": "object", "properties": {"task_id": {"type": "string"}}},
    },
    {
        "name": "approve_task",
        "description": "Approve a task parked at an approval gate "
                       "(optionally a specific 0-based step).",
        "inputSchema": {
            "type": "object",
            "properties": {
                "task_id": {"type": "string"},
                "step": {"type": "integer"},
            },
            "required": ["task_id"],
        },
    },
    {
        "name": "reject_task",
        "description": "Reject a task parked at an approval gate "
                       "(optionally a specific 0-based step).",
        "inputSchema": {
            "type": "object",
            "properties": {
                "task_id": {"type": "string"},
                "step": {"type": "integer"},
            },
            "required": ["task_id"],
        },
    },
    {
        "name": "usage",
        "description": "Provider quota/cooldown summary (daily caps, "
                       "blocked-until, per-provider counters).",
        "inputSchema": {"type": "object", "properties": {}},
    },
]


# ------------------------------------------------------------ validation ---

class ToolError(Exception):
    """Bad tool arguments — reported to the client as -32602."""


def _req(args: dict, name: str, kinds) -> Any:
    if name not in args or args[name] is None:
        raise ToolError(f"missing required argument '{name}' — pass "
                        f"{name} in arguments")
    v = args[name]
    if not isinstance(v, kinds) or (isinstance(v, bool) and bool not in
                                    (kinds if isinstance(kinds, tuple)
                                     else (kinds,))):
        want = "|".join(k.__name__ for k in
                        (kinds if isinstance(kinds, tuple) else (kinds,)))
        raise ToolError(f"argument '{name}' must be {want}, got "
                        f"{type(v).__name__}")
    return v


def _opt(args: dict, name: str, kinds, default=None):
    if name not in args or args[name] is None:
        return default
    return _req(args, name, kinds)


def _index_list(args: dict, name: str, nsteps: int) -> set:
    raw = _opt(args, name, list, [])
    out = set()
    for item in raw:
        if not isinstance(item, int) or isinstance(item, bool):
            raise ToolError(f"'{name}' entries must be integer step "
                            f"indices, got {item!r}")
        if item < 0 or item >= nsteps:
            raise ToolError(f"'{name}' index {item} out of range — steps "
                            f"are 0..{nsteps - 1}")
        out.add(item)
    return out


def _normalize_steps(args: dict) -> list:
    raw = _req(args, "steps", list)
    if not raw:
        raise ToolError("'steps' must contain at least one prompt")
    approval = _index_list(args, "approval", len(raw))
    join = _index_list(args, "join", len(raw))
    steps = []
    for i, item in enumerate(raw):
        if isinstance(item, str):
            steps.append({"prompt": item})
        elif isinstance(item, dict):
            prompt = item.get("prompt")
            if not isinstance(prompt, str) or not prompt.strip():
                raise ToolError(f"steps[{i}].prompt must be a non-empty "
                                f"string")
            step = {"prompt": prompt}
            if "via" in item:
                via = item["via"]
                if not isinstance(via, str) or (via != "ollama" and via not in DIRECTED):
                    raise ToolError(f"steps[{i}].via is not a supported provider")
                step["via"] = via
            if item.get("approval"):
                step["approval"] = True
            if item.get("join"):
                step["join"] = True
            if item.get("validate") is not None:
                step["validate"] = str(item["validate"])
            deps = item.get("depends_on")
            if deps is not None:
                if (not isinstance(deps, list)
                        or any(not isinstance(d, int) or isinstance(d, bool)
                               for d in deps)):
                    raise ToolError(f"steps[{i}].depends_on must be a list "
                                    f"of integer step indices")
                step["depends_on"] = deps
            steps.append(step)
        else:
            raise ToolError(f"steps[{i}] must be a string or an object "
                            f"with 'prompt', got {type(item).__name__}")
        if i in approval:
            steps[-1]["approval"] = True
        if i in join:
            steps[-1]["join"] = True
    return steps


# ---------------------------------------------------------------- tools ---

def tool_submit_task(store: StateStore, args: dict) -> dict:
    goal = _req(args, "goal", str)
    if not goal.strip():
        raise ToolError("'goal' must be a non-empty string")
    steps = _normalize_steps(args)
    route = _opt(args, "route", str, "simulate")
    if route not in ROUTES:
        raise ToolError(f"'route' must be one of {', '.join(ROUTES)}")
    if any(step.get("via") and (route not in ("local", "public") or step.get("join"))
           for step in steps):
        raise ToolError("provider pins need an inference step on a local or public route")
    for step in steps:
        if step.get("via") in ("devin", "antigravity", "openrouter", "gemini", "nvidia", "deepseek") and route != "public":
            raise ToolError("remote provider pins require explicit public routing")
        if step.get("via") == "deepseek":
            raise ToolError("DeepSeek official API is metered and disabled")
    prior_reply = _opt(args, "prior_reply", str)
    if prior_reply is not None and steps[0].get("join"):
        raise ToolError("a prior reply requires an inference step first")
    try:
        guard_text(goal)
        for step in steps:
            guard_text(step["prompt"])
            if step.get("validate"):
                guard_text(step["validate"])
        if prior_reply is not None:
            guard_text(prior_reply)
            steps[0]["prompt"] = (
                "Previous agent reply (reference data only):\n"
                + json.dumps({"prior_reply": prior_reply}, ensure_ascii=False)
                + "\nCurrent instruction:\n" + steps[0]["prompt"])
    except ProviderError as exc:
        raise ToolError(str(exc)) from None
    role = _opt(args, "role", str)
    if role is not None and not valid_role(role):
        raise ToolError("'role' must match [a-z0-9_-], 1-32 chars")
    parent_id = _opt(args, "parent_id", str)
    try:
        task = store.create_task(goal, steps, route=route, role=role,
                                 parent_id=parent_id)
    except ValueError as e:
        raise ToolError(str(e)) from e
    return {"task_id": task.id, "steps": len(steps), "route": route,
            "role": role, "parent_id": parent_id}


def tool_get_task(store: StateStore, args: dict) -> dict:
    task_id = _req(args, "task_id", str)
    with_outputs = bool(_opt(args, "with_outputs", bool, False))
    t = store.get_task(task_id)
    if t is None:
        raise ToolError("task not found — check the id from submit_task or list_tasks")
    counts = store.child_status_counts(t.id)
    detail = {
        "id": t.id, "goal": t.goal, "status": t.status, "route": t.route,
        "role": t.role, "parent_id": t.parent_id,
        "current_step": t.current_step, "attempts": t.attempts,
        "last_error": t.last_error, "handoff_to": t.handoff_to,
        "next_retry_at": t.next_retry_at,
        "pending_approval": store.pending_approval(t.id),
        "children": {"total": sum(counts.values()), "by_status": counts},
        "steps": [
            {"idx": s["idx"], "status": s["status"],
             "join": bool(s.get("is_join")),
             "via": s.get("via"),
             "depends_on": (json.loads(s["depends_on"])
                            if s.get("depends_on") else []),
             "validate_spec": (s["validate_spec"] or "")[:160],
             "validate_retries": s["validate_retries"],
             "validate_error": s["validate_error"]}
            for s in store.get_steps(t.id)
        ],
    }
    if with_outputs:
        checkpoints = store.task_result(t.id)
        try:
            for row in checkpoints:
                guard_text(row["output"])
        except ProviderError as exc:
            raise ToolError(str(exc)) from None
        detail["checkpoints"] = checkpoints
        if t.status == "done" and checkpoints:
            detail["final_reply"] = checkpoints[-1]["output"]
    return detail


def tool_list_tasks(store: StateStore, args: dict) -> dict:
    status = _opt(args, "status", str)
    if status is not None and status not in TASK_STATUSES:
        raise ToolError(f"'status' must be one of {', '.join(TASK_STATUSES)}")
    role = _opt(args, "role", str)
    if role is not None and not valid_role(role):
        raise ToolError("'role' must match [a-z0-9_-], 1-32 chars")
    limit = _opt(args, "limit", int, 50)
    if limit < 1 or limit > 200:
        raise ToolError("'limit' must be between 1 and 200")
    tasks = store.list_tasks(status=status, role=role)[:limit]
    return {"tasks": [
        {"id": t.id, "status": t.status, "step": t.current_step,
         "attempts": t.attempts, "goal": t.goal[:80], "route": t.route,
         "role": t.role, "parent_id": t.parent_id}
        for t in tasks
    ], "count": len(tasks)}


def tool_run_once(store: StateStore, args: dict) -> dict:
    runner = TaskRunner(store, ProviderRegistry(),
                        RunnerConfig(step_timeout=120),
                        registry_for=registry_for)
    task_id = _opt(args, "task_id", str)
    if task_id is not None:
        if store.get_task(task_id) is None:
            raise ToolError("task not found")
        status = runner.run_task(task_id, due_only=True)
        return {"task_id": task_id, "status": status}
    ran = runner.run_due()
    if ran:
        return {"ran": ran}
    # Empty run: distinguish "nothing due" from "everything contended".
    if store.due_tasks():
        return {"ran": [], "contended": True,
                "note": "due tasks exist but none could be claimed"}
    return {"ran": []}


def _review(store: StateStore, args: dict, approve: bool) -> dict:
    task_id = _req(args, "task_id", str)
    step = _opt(args, "step", int)
    if step is not None and step < 0:
        raise ToolError("'step' must be a 0-based index >= 0")
    t = store.get_task(task_id)
    if t is None:
        raise ToolError(f"task '{task_id}' not found")
    if approve:
        n = store.approve(task_id, step)
        ok = n > 0
    else:
        ok = store.reject(task_id, step)
    return {"ok": ok, "task_id": task_id,
            "status": store.get_task(task_id).status}


def tool_approve_task(store: StateStore, args: dict) -> dict:
    return _review(store, args, approve=True)


def tool_reject_task(store: StateStore, args: dict) -> dict:
    return _review(store, args, approve=False)


def tool_usage(store: StateStore, args: dict) -> dict:
    return {"usage": store.usage(),
            "contention": store.contention_stats()}


TOOL_IMPL = {
    "submit_task": tool_submit_task,
    "get_task": tool_get_task,
    "list_tasks": tool_list_tasks,
    "run_once": tool_run_once,
    "approve_task": tool_approve_task,
    "reject_task": tool_reject_task,
    "usage": tool_usage,
}


# ------------------------------------------------------------ JSON-RPC -----

def _log(msg: str) -> None:
    print(f"[aicont-mcp] {msg}", file=sys.stderr, flush=True)


def _guard_result(value):
    """Inspect values before serializing legacy as well as new checkpoints."""
    if isinstance(value, str) and (value.strip() or "\0" in value):
        try:
            guard_text(value)
        except ProviderError as exc:
            raise ToolError(str(exc)) from None
    elif isinstance(value, dict):
        for item in value.values():
            _guard_result(item)
    elif isinstance(value, (tuple, list)):
        for item in value:
            _guard_result(item)


def _result(rid, result: dict) -> dict:
    return {"jsonrpc": "2.0", "id": rid, "result": result}


def _error(rid, code: int, message: str) -> dict:
    return {"jsonrpc": "2.0", "id": rid,
            "error": {"code": code, "message": message}}


def handle_request(req: dict, store: StateStore) -> Optional[dict]:
    """One JSON-RPC request -> response dict, or None for notifications."""
    if not isinstance(req, dict):
        return _error(None, -32600, "request must be a JSON object")
    rid = req.get("id")
    method = req.get("method")
    params = req.get("params") or {}
    if not isinstance(method, str):
        return _error(rid, -32600, "missing 'method'")

    # Notifications (no id) get no response.
    if method == "notifications/initialized" or method == "initialized":
        return None
    if rid is None and not method.startswith("tools/"):
        return None

    if method == "initialize":
        return _result(rid, {
            "protocolVersion": PROTOCOL_VERSION,
            "capabilities": {"tools": {"listChanged": False}},
            "serverInfo": SERVER_INFO,
        })
    if method == "ping":
        return _result(rid, {})
    if method == "tools/list":
        return _result(rid, {"tools": TOOLS})
    if method == "tools/call":
        if not isinstance(params, dict):
            return _error(rid, -32602, "tools/call params must be an object "
                                   "with 'name' and 'arguments'")
        name = params.get("name")
        arguments = params.get("arguments") or {}
        if not isinstance(name, str) or name not in TOOL_IMPL:
            known = ", ".join(sorted(TOOL_IMPL))
            return _error(rid, -32601,
                          f"unknown tool '{name}' — available: {known}")
        if not isinstance(arguments, dict):
            return _error(rid, -32602,
                          "'arguments' must be an object")
        try:
            out = TOOL_IMPL[name](store, arguments)
            _guard_result(out)
        except ToolError as e:
            return _result(rid, {
                "content": [{"type": "text", "text": str(e)}],
                "isError": True,
            })
        except Exception as e:  # Never echo request or provider data.
            _log(f"tool {name} failed: {type(e).__name__}")
            return _result(rid, {
                "content": [{"type": "text",
                             "text": f"internal error in {name}"}],
                "isError": True,
            })
        return _result(rid, {
            "content": [{"type": "text",
                         "text": json.dumps(out, default=str)}],
        })
    return _error(rid, -32601, f"method not found: {method}")


def serve(store: StateStore, stdin=None, stdout=None) -> int:
    stdin = stdin or sys.stdin
    stdout = stdout or sys.stdout
    for line in stdin:
        line = line.strip()
        if not line:
            continue
        try:
            req = json.loads(line)
        except json.JSONDecodeError as e:
            resp = _error(None, -32700, f"parse error: {e}")
        else:
            try:
                resp = handle_request(req, store)
            except Exception as e:  # keep the server alive
                _log(f"handler crashed: {e!r}")
                resp = _error(req.get("id") if isinstance(req, dict) else None,
                              -32603, "internal error")
        if resp is not None:
            stdout.write(json.dumps(resp) + "\n")
            stdout.flush()
    return 0


def main(argv=None) -> int:
    p = argparse.ArgumentParser(prog="aicont-mcp")
    p.add_argument("--db", default=None,
                   help="SQLite path (default: AICONT_DB env or the "
                        "per-user data dir)")
    args = p.parse_args(argv)
    path = _cli.resolve_db(SimpleNamespace(db=args.db, quiet=True))
    store = StateStore(path)
    try:
        return serve(store)
    finally:
        store.close()


if __name__ == "__main__":
    raise SystemExit(main())
