"""Reproducible synthetic handoff, two processes and a private throwaway DB."""
import argparse
import ast
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile

from .engine import RunnerConfig, TaskRunner
from .routing import registry_for
from .state import StateStore

GOAL = "Small Python arithmetic library. Return only a single Python function per step, no explanation or Markdown."
STEPS = [
    "Define a Python function named scale_17(x) that returns x multiplied by 17. Use one return statement.",
    "Define a new Python function named pair_total(a, b) returning the sum of the previous function applied to a and to b. Call the previous function by its exact name twice. Do not redefine it.",
]


def verify(checkpoints):
    """Only exercise nodes structurally identical to the two allowed functions."""
    if len(checkpoints) != 2 or checkpoints[0]["provider"] == checkpoints[1]["provider"]:
        raise ValueError("two distinct providers required")
    templates = [
        "def scale_17(x): return x * 17",
        "def pair_total(a,b): return scale_17(a) + scale_17(b)",
    ]
    expected = [ast.dump(ast.parse(src).body[0]) for src in templates]
    verified = []
    for i, cp in enumerate(checkpoints):
        src = re.sub(r"^```(?:python)?\s*|\s*```$", "", cp["output"].strip())
        nodes = ast.parse(src).body
        if i == 1 and len(nodes) == 2 and ast.dump(nodes[0]) == expected[0]:
            nodes.pop(0)  # accept an identical copy, never a redefinition
        if len(nodes) != 1 or ast.dump(nodes[0]) != expected[i]:
            raise ValueError("unexpected code in checkpoint")
        verified.append(nodes[0])
        print(cp["provider"], ast.unparse(nodes[0]), sep="\n")
    namespace = {"__builtins__": {}}
    exec(compile(ast.Module(verified, type_ignores=[]), "<verified-demo>", "exec"), namespace)
    for a, b in [(0, 0), (2, 3), (-5, 7), (100, -110)]:
        if namespace["pair_total"](a, b) != (a + b) * 17:
            raise ValueError("wrong sum")
    print("Verified two code ASTs and four arithmetic cases")


def phase(db, route):
    store = StateStore(db)
    try:
        reg = registry_for(route)
        for provider in reg.providers:
            provider.daily_limit = 1  # force handoff after restart, not a vendor limit
        runner = TaskRunner(store, reg, RunnerConfig(
            stop_after_step=True, step_timeout=120, lease_secs=45, provider_attempts=1))
        tasks = store.list_tasks()
        tid = tasks[0].id if tasks else runner.submit(GOAL, STEPS, route=route)
        if runner.run_due() != [tid]:
            raise RuntimeError("no runnable demo task")
        print("process", os.getpid(), store.get_task(tid).status, store.usage())
        if tasks:
            verify(store.task_result(tid))
        elif len(store.task_result(tid)) != 1:
            raise RuntimeError("first provider unavailable")
    finally:
        store.close()


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--public", action="store_true", help="allow free remote synthetic inference")
    args = parser.parse_args()
    route = "public" if args.public else "local"
    with tempfile.TemporaryDirectory() as folder:
        db = str(Path(folder) / "demo.db")
        for _ in range(2):
            subprocess.run([sys.executable, "-B", "-c",
                            "import sys; from aicont.demo import phase; phase(*sys.argv[1:])",
                            db, route], check=True)


if __name__ == "__main__":
    main()
