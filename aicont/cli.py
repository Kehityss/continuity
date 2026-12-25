"""Minimal CLI for AI-Continuity.

Usage:
  python -m aicont.cli submit --db PATH --goal "..." --step "..." [--step ...]
  python -m aicont.cli run    --db PATH [--once]
  python -m aicont.cli status --db PATH [TASK_ID]
  python -m aicont.cli result --db PATH TASK_ID
  python -m aicont.cli profile set|show|list|delete ...

State lives in a SQLite file. Default: the per-user data dir
(%LOCALAPPDATA%\\AI-Continuity\\aicont.db on Windows,
$XDG_DATA_HOME/AI-Continuity/aicont.db or ~/.local/share/AI-Continuity/
aicont.db elsewhere); AICONT_DB overrides it and --db overrides both.
A legacy ./aicont.db in the CWD is noticed on stderr, not silently
ignored. Paths inside cloud-sync folders (OneDrive/Dropbox/Google
Drive/iCloud) trigger a one-line stderr warning; --quiet suppresses it.
Real tasks persist their route. Public routing requires explicit consent
at submission.
"""

from __future__ import annotations

import argparse
import json
import os
import sys
import time
from pathlib import Path
from typing import Optional

from .engine import RunnerConfig, TaskRunner
from . import handoff, vault
from .agents import devin_catalog
from .local import data_dir
from .providers import InstalledOllama, ProviderRegistry
from .routing import directed, registry_for, antigravity_status
from .state import (
    CURRENT_SCHEMA_VERSION, LeaseLostError, MIGRATIONS, StateStore,
    schema_status, valid_role,
)

CLOUD_SYNC_MARKERS = ("onedrive", "dropbox", "google drive", "icloud")
CLOUD_SYNC_ENV_VARS = ("OneDrive", "OneDriveConsumer", "OneDriveCommercial")


def _cloud_sync_marker(path: Path) -> Optional[str]:
    """Name of the cloud-sync root containing path, else None."""
    try:
        resolved = path.resolve()
    except OSError:
        resolved = path.absolute()
    for var in CLOUD_SYNC_ENV_VARS:
        root = os.environ.get(var)
        if not root:
            continue
        try:
            resolved.relative_to(Path(root).resolve())
            return f"{var} root"
        except (ValueError, OSError):
            pass
    text = str(resolved).lower()
    for marker in CLOUD_SYNC_MARKERS:
        if marker in text:
            return marker
    return None


def resolve_db(args) -> Path:
    """Resolve the SQLite path: --db > AICONT_DB > per-user default.

    Per-user default is %LOCALAPPDATA%\\AI-Continuity\\aicont.db on
    Windows, $XDG_DATA_HOME/AI-Continuity/aicont.db (or
    ~/.local/share/AI-Continuity/aicont.db) elsewhere — keeping the
    plaintext database out of cloud-synced working directories by
    default. Emits one-line stderr notices for a legacy ./aicont.db and
    for cloud-sync paths; --quiet suppresses both.
    """
    quiet = getattr(args, "quiet", False)
    explicit = getattr(args, "db", None) or os.environ.get("AICONT_DB")
    if explicit:
        path = Path(explicit)
    else:
        path = data_dir() / "aicont.db"
        legacy = Path("aicont.db")
        if not quiet and legacy.exists() and not path.exists():
            print("note: found aicont.db in the current directory; the "
                  "default is now the per-user location — pass --db PATH "
                  "to keep using it or move the file", file=sys.stderr)
    if not quiet:
        marker = _cloud_sync_marker(path)
        if marker:
            print(f"warning: database path is inside a cloud-sync folder "
                  f"({marker}); prompts and outputs are plaintext — "
                  "pass --db to relocate it", file=sys.stderr)
    return path


def _store(args) -> StateStore:
    return StateStore(resolve_db(args))


def cmd_submit(args) -> int:
    store = _store(args)
    try:
        profile = store.get_profile(args.role) if args.role else None
        route = (args.route
                 or (profile or {}).get("route")
                 or ("local" if args.vault or os.getenv("AICONT_ENABLE_OLLAMA") == "1"
                     else "simulate"))
        if args.vault and route != "local":
            raise ValueError("vault requires local routing")
        if any(vault.SECRET.search(text) for text in [args.goal, *args.step]):
            print("Rejected a possible credential. Tasks are stored in plaintext.", file=sys.stderr)
            return 2
        context = vault.read_context() if args.vault else ""
        profile_spec = (profile or {}).get("validate_spec") or ""
        gated = set(args.approval or [])
        validations = {}
        for item in args.validate or []:
            idx_s, sep, spec = item.partition("=")
            if not sep or not idx_s.strip().isdigit():
                raise ValueError("--validate expects IDX=SPEC (0-based step index)")
            idx = int(idx_s)
            if idx >= len(args.step):
                raise ValueError(f"--validate index {idx} out of range")
            validations[idx] = spec
        dependencies = {}
        for item in args.depends_on or []:
            idx_s, sep, dep_s = item.partition("=")
            if not sep or not idx_s.strip().isdigit():
                raise ValueError("--depends-on expects IDX=DEP,DEP,...")
            idx = int(idx_s)
            if idx >= len(args.step):
                raise ValueError(f"--depends-on index {idx} out of range")
            try:
                dependencies[idx] = [int(d) for d in dep_s.split(",") if d.strip()]
            except ValueError:
                raise ValueError("--depends-on deps must be integer indices") from None
        join_steps = set()
        for item in args.join or []:
            if not item.strip().isdigit() or int(item) >= len(args.step):
                raise ValueError("--join expects a 0-based step index in range")
            join_steps.add(int(item))
        steps = []
        for i, s in enumerate(args.step):
            step = {"prompt": s, "approval": i in gated}
            if i in join_steps:
                step["join"] = True
            # Explicit --validate wins; the role profile supplies the
            # default spec for steps that don't name one.
            spec = validations.get(i, profile_spec)
            if spec:
                step["validate"] = spec
            if i in dependencies:
                step["depends_on"] = dependencies[i]
            steps.append(step)
        task_id = store.create_task(args.goal, steps, route=route, context=context,
                                    complexity=args.complexity,
                                    role=args.role,
                                    parent_id=args.parent).id
        print(json.dumps({"task_id": task_id, "steps": len(args.step),
                          "role": args.role, "parent_id": args.parent}))
        return 0
    finally:
        store.close()


def cmd_run(args) -> int:
    if args.via and not args.task_id:
        print("--via requires --task-id", file=sys.stderr)
        return 2
    if args.role is not None and not valid_role(args.role):
        raise ValueError("invalid role (lowercase [a-z0-9_-], 1-32 chars)")
    store = _store(args)
    profile = store.get_profile(args.role) if args.role else None
    mvr_default = ((profile or {}).get("max_validate_retries")
                   if (profile or {}).get("max_validate_retries") else 3)
    if args.task_id:
        try:
            task = store.get_task(args.task_id)
            if task is None:
                raise ValueError("missing task")
            if args.via:
                try:
                    reg = directed(task.route, args.via)
                except ValueError:
                    print(json.dumps({"error": "runtime unavailable or disallowed for this route",
                                      "via": args.via, "route": task.route}))
                    return 2
            else:
                reg = registry_for(task.route)
            config = RunnerConfig(stop_after_step=bool(args.via or args.one_step),
                                  step_timeout=240, provider_attempts=1,
                                  on_validate_fail=args.on_validate_fail,
                                  max_validate_retries=(
                                      args.max_validate_retries
                                      if args.max_validate_retries is not None
                                      else mvr_default),
                                  on_step_failure=args.on_step_failure,
                                  join_poll_secs=args.join_poll)
            status = TaskRunner(store, reg, config).run_task(task.id, due_only=True)
            if args.publish:
                vault.publish(store)
            current = store.get_task(task.id)
            print(json.dumps({"task_id": task.id, "status": status,
                              "current_step": current.current_step, "handoff_to": current.handoff_to}))
            return 0 if status == "done" or current.current_step > task.current_step else 1
        finally:
            store.close()
    config = RunnerConfig(stop_after_step=args.one_step, step_timeout=120,
                          on_validate_fail=args.on_validate_fail,
                          max_validate_retries=(
                              args.max_validate_retries
                              if args.max_validate_retries is not None
                              else mvr_default),
                          on_step_failure=args.on_step_failure,
                          join_poll_secs=args.join_poll)
    runner = TaskRunner(store, ProviderRegistry(), config, registry_for=registry_for)
    if args.once or args.one_step:
        ran = runner.run_due(role=args.role)
        if args.publish:
            vault.publish(store)
        print(json.dumps({"ran": ran}))
    else:
        # Bounded foreground loop; Ctrl+C to stop. Not a service.
        try:
            while True:
                ran = runner.run_due(role=args.role)
                if ran and args.publish:
                    vault.publish(store)
                if not ran:
                    time.sleep(args.poll)
        except KeyboardInterrupt:
            pass
    store.close()
    return 0


def cmd_status(args) -> int:
    store = _store(args)
    if args.task_id:
        t = store.get_task(args.task_id)
        if t is None:
            store.close()
            print(json.dumps({"error": "not found"}))
            return 1
        counts = store.child_status_counts(t.id)
        detail = {
            "id": t.id, "goal": t.goal, "status": t.status, "route": t.route,
            "role": t.role, "parent_id": t.parent_id,
            "children": {"total": sum(counts.values()), "by_status": counts},
            "current_step": t.current_step, "attempts": t.attempts, "handoff_to": t.handoff_to,
            "pending_approval": store.pending_approval(t.id),
            "steps": [
                {"idx": s["idx"], "status": s["status"],
                 "skipped": s["status"] == "skipped",
                 "join": bool(s.get("is_join")),
                 "depends_on": (json.loads(s["depends_on"])
                                if s.get("depends_on") else []),
                 "validate_spec": s["validate_spec"][:160],
                 "validate_retries": s["validate_retries"],
                 "validate_error": s["validate_error"]}
                for s in store.get_steps(t.id)
            ],
            "next_retry_at": t.next_retry_at, "last_error": t.last_error,
        }
        if getattr(args, "children", False):
            detail["children_detail"] = [
                {"child_id": c["child_id"], "role": c["role"],
                 "status": c["status"],
                 "last_checkpoint_preview": (
                     (c["last_checkpoint"]["output"] or "")[:80]
                     if c["last_checkpoint"] else None)}
                for c in store.children_results(t.id)
            ]
        print(json.dumps(detail))
    else:
        if getattr(args, "parent", None):
            tasks = store.children(args.parent)
        else:
            tasks = store.list_tasks(role=getattr(args, "role", None))
        print(json.dumps({"tasks": [
            {"id": t.id, "status": t.status, "step": t.current_step,
             "attempts": t.attempts, "goal": t.goal[:60], "route": t.route,
             "role": t.role, "parent_id": t.parent_id}
            for t in tasks
        ]}, indent=2))
    store.close()
    return 0


def cmd_result(args) -> int:
    store = _store(args)
    t = store.get_task(args.task_id)
    if t is None:
        print(json.dumps({"error": "not found"}))
        store.close()
        return 1
    print(json.dumps({
        "task": {"id": t.id, "status": t.status, "goal": t.goal},
        "checkpoints": store.task_result(t.id),
    }, indent=2))
    store.close()
    return 0


def cmd_metrics(args) -> int:
    store = _store(args)
    try:
        stats = store.contention_stats()
        print(json.dumps({
            **stats,
            "contend_backoff_secs": [0.05, 0.25],
            "note": "contended_count is persisted per task in SQLite; "
                    "backoff bounds are per-runner RunnerConfig "
                    "(defaults shown)",
        }, indent=2))
        return 0
    finally:
        store.close()


def cmd_usage(args):
    store = _store(args)
    print(json.dumps(store.usage(), indent=2))
    store.close()
    return 0


def cmd_providers(args):
    rows = []
    for provider in registry_for(args.route).providers:
        row = {"provider": provider.name, "daily_cap": getattr(provider, "daily_limit", None)}
        if isinstance(provider, InstalledOllama):
            try:
                row["installed"] = provider.installed()
            except Exception:
                row["installed"] = False
        rows.append(row)
    report = {"configured_order": rows}
    if args.check_antigravity:
        report["antigravity"] = antigravity_status()
    if args.check_devin:
        status, entries = devin_catalog()
        report["devin"] = {"status": status, "listed": [name for name, _ in entries],
                           "verified_free_uids": [uid for _, uid in entries if uid]}
    print(json.dumps(report, indent=2))
    return 0


def cmd_review(args) -> int:
    store = _store(args)
    try:
        if args.cmd == "approve":
            n = store.approve(args.task_id, args.step)
            out = {"task_id": args.task_id, "approved": n,
                   "status": store.get_task(args.task_id).status}
        else:
            ok = store.reject(args.task_id, args.step)
            out = {"task_id": args.task_id, "rejected": ok,
                   "status": store.get_task(args.task_id).status}
        print(json.dumps(out))
        # Nonzero exit when the review changed nothing (e.g. approve/reject
        # aimed at a skipped step, which is refused).
        changed = n if args.cmd == "approve" else ok
        return 0 if changed else 1
    finally:
        store.close()


def cmd_handoff(args):
    store = _store(args)
    try:
        if args.cmd == "handoff":
            note = handoff.export(store, args.task_id, args.to)
            print(json.dumps({"note": str(note), "status": "handoff"}))
        else:
            status = handoff.resume(store, args.task_id, cancel=args.cancel)
            print(json.dumps({"task_id": args.task_id, "status": status}))
        return 0
    finally:
        store.close()


def cmd_profile(args) -> int:
    store = _store(args)
    try:
        if args.profile_action == "set":
            if not args.role:
                raise ValueError("profile set requires a role")
            out = store.set_profile(
                args.role, route=args.p_route,
                validate_spec=args.p_validate,
                max_validate_retries=args.p_max_validate_retries,
                notes=args.p_notes)
            print(json.dumps({"profile": out}))
            return 0
        if args.profile_action == "show":
            if not args.role:
                raise ValueError("profile show requires a role")
            prof = store.get_profile(args.role)
            print(json.dumps({"profile": prof} if prof else {"error": "not found"}))
            return 0 if prof else 1
        if args.profile_action == "list":
            print(json.dumps({"profiles": store.list_profiles()}, indent=2))
            return 0
        # delete
        if not args.role:
            raise ValueError("profile delete requires a role")
        ok = store.delete_profile(args.role)
        print(json.dumps({"deleted": ok, "role": args.role}))
        return 0 if ok else 1
    finally:
        store.close()


def cmd_schema(args) -> int:
    path = resolve_db(args)
    if args.apply:
        # Opening the store runs pending migrations implicitly; this is
        # for operators who want the migration to be deliberate.
        store = _store(args)
        store.close()
    if not path.exists():
        print(json.dumps({
            "path": str(path), "schema_version": None,
            "current": CURRENT_SCHEMA_VERSION,
            "pending": [name for _v, name, _s, _a in MIGRATIONS],
            "note": "no database file yet",
        }, indent=2))
        return 0
    print(json.dumps({"path": str(path), **schema_status(path)}, indent=2))
    return 0


def cmd_vault_init(args):
    print(json.dumps({"created": vault.initialize(), "note": vault.CONTEXT}))
    return 0


def main(argv=None) -> int:
    p = argparse.ArgumentParser(prog="aicont")
    sub = p.add_subparsers(dest="cmd", required=True)

    def add_db(sp):
        sp.add_argument("--db", default=None,
                        help="SQLite path (default: per-user data dir; "
                             "AICONT_DB env also honored)")
        sp.add_argument("--quiet", action="store_true",
                        help="suppress path notices/warnings")

    sp = sub.add_parser("submit"); add_db(sp)
    sp.add_argument("--route", choices=["simulate", "local", "public"],
                    help="public permits remote processing of goal, steps and checkpoints")
    sp.add_argument("--vault", action="store_true", help="snapshot local-only project context")
    sp.add_argument("--goal", required=True)
    sp.add_argument("--complexity", choices=("simple","complex"), default="simple")
    sp.add_argument("--step", action="append", required=True,
                    help="one prompt per step; repeat for multi-step tasks")
    sp.add_argument("--approval", action="append", type=int, default=[],
                    metavar="IDX", help="0-based step index that pauses for human approval")
    sp.add_argument("--validate", action="append", default=[], metavar="IDX=SPEC",
                    help="output validator for a 0-based step; SPEC is a comma-separated "
                         "clause list: nonempty, maxlen=N, contains=TEXT, regex=PAT, "
                         "json, json_keys=k1|k2, py_ast, py_allow=f1|f2")
    sp.add_argument("--depends-on", action="append", default=[],
                    metavar="IDX=DEPS", help="step IDX depends on earlier steps "
                    "DEPS (comma-separated 0-based indices); skipped if any dep fails")
    sp.add_argument("--role", default=None, metavar="NAME",
                    help="worker role tag (lowercase [a-z0-9_-], 1-32 chars); "
                         "only workers run --role NAME (or no role) claim it")
    sp.add_argument("--parent", default=None, metavar="TASK_ID",
                    help="make this a child of an existing task (fan-out)")
    sp.add_argument("--join", action="append", default=[], metavar="IDX",
                    help="0-based step index that joins on child tasks: "
                         "no provider call, no checkpoint; parks as waiting "
                         "until children finish")
    sp.set_defaults(fn=cmd_submit)

    sp = sub.add_parser("run"); add_db(sp)
    sp.add_argument("--once", action="store_true")
    sp.add_argument("--task-id", help="process only this task once")
    sp.add_argument("--via", choices=("ollama","codex","opencode","devin","antigravity","llama.cpp",
                                      "lmstudio","nvidia","openrouter"), help="direct one step")
    sp.add_argument("--one-step", action="store_true", help="pause after one step per due task")
    sp.add_argument("--on-validate-fail", choices=("retry", "park"), default="retry",
                    help="retry (default): discard bad output and re-run within attempt "
                         "bounds; park: keep output and pause at an approval gate")
    sp.add_argument("--max-validate-retries", type=int, default=None,
                    help="cap on validation failures per step (default 3, or the "
                         "role profile's value); shared by retry and park modes")
    sp.add_argument("--role", default=None, metavar="NAME",
                    help="claim only tasks tagged with this role plus unroled "
                         "tasks; omit to claim anything")
    sp.add_argument("--on-step-failure", choices=("fail", "continue"),
                    default="fail",
                    help="fail (default): a terminal step failure fails the "
                         "task; continue: mark it skipped so dependents skip "
                         "and independent steps still run")
    sp.add_argument("--join-poll", type=float, default=5.0, metavar="SECS",
                    help="seconds between join-step re-checks while children "
                         "are unfinished (clamped to 0.1-300)")
    sp.add_argument("--publish", action="store_true", help="update the vault status note")
    sp.add_argument("--poll", type=float, default=5.0)
    sp.set_defaults(fn=cmd_run)

    sp = sub.add_parser("status"); add_db(sp)
    sp.add_argument("task_id", nargs="?")
    sp.add_argument("--role", default=None, metavar="NAME",
                    help="list only tasks for this role plus unroled tasks")
    sp.add_argument("--parent", default=None, metavar="TASK_ID",
                    help="list the child tasks of TASK_ID")
    sp.add_argument("--children", action="store_true",
                    help="with a task id: per-child last-checkpoint preview "
                         "(explicit view; raw output only shown here)")
    sp.set_defaults(fn=cmd_status)

    sp = sub.add_parser("result"); add_db(sp)
    sp.add_argument("task_id")
    sp.set_defaults(fn=cmd_result)

    sp = sub.add_parser("usage"); add_db(sp)
    sp.set_defaults(fn=cmd_usage)
    sp = sub.add_parser("metrics"); add_db(sp)
    sp.set_defaults(fn=cmd_metrics)

    sp = sub.add_parser("schema"); add_db(sp)
    sp.add_argument("--apply", action="store_true",
                    help="open the store now, running pending migrations "
                         "explicitly (they also run implicitly on open)")
    sp.set_defaults(fn=cmd_schema)

    sp = sub.add_parser("profile"); add_db(sp)
    sp.add_argument("profile_action",
                    choices=["set", "show", "list", "delete"])
    sp.add_argument("role", nargs="?", help="role name for set/show/delete")
    sp.add_argument("--route", dest="p_route", default=None,
                    choices=["simulate", "local", "public", "legacy"])
    sp.add_argument("--validate", dest="p_validate", default=None, metavar="SPEC",
                    help="default validator spec applied to submitted steps")
    sp.add_argument("--max-validate-retries", dest="p_max_validate_retries",
                    type=int, default=None)
    sp.add_argument("--notes", dest="p_notes", default=None)
    sp.set_defaults(fn=cmd_profile)

    for name in ("approve", "reject"):
        sp = sub.add_parser(name); add_db(sp)
        sp.add_argument("task_id")
        sp.add_argument("step", nargs="?", type=int, default=None,
                        help="0-based step index; default = all pending gates")
        sp.set_defaults(fn=cmd_review)
    sp = sub.add_parser("providers")
    sp.add_argument("--check-devin", action="store_true", help="query the installed CLI catalog")
    sp.add_argument("--check-antigravity", action="store_true", help="check included Gemini quota")
    sp.add_argument("--route", choices=["simulate", "local", "public"], default="local")
    sp.set_defaults(fn=cmd_providers)
    for name in ("handoff", "resume"):
        sp = sub.add_parser(name)
        add_db(sp)
        sp.add_argument("task_id")
        if name == "handoff":
            sp.add_argument("--to", required=True, choices=handoff.TARGETS)
        else:
            sp.add_argument("--cancel", action="store_true", help="release without importing")
        sp.set_defaults(fn=cmd_handoff)
    sub.add_parser("vault-init").set_defaults(fn=cmd_vault_init)
    args = p.parse_args(argv)
    try:
        return args.fn(args)
    except (ValueError, LeaseLostError, KeyError, OSError) as exc:
        p.error(f"{type(exc).__name__} — check provider, path and local-only vault settings")


if __name__ == "__main__":
    sys.exit(main())
