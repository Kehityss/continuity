# AI-Continuity v0.11.0

A zero-extra-cost, stdlib-only task continuity layer: durable task/checkpoint
state, atomic cross-process claims with bounded leases and owner fencing,
bounded retry/backoff with provider fallback, and restart recovery.
Python 3.11+, no installs, no services, no remote calls unless explicitly
opted in.

See [verification results and provider audit](VERIFICATION.md) for the
tested configuration and observed limitations.

## Run a task

Use one database for workers that share a queue and provider limits. Keep
the live SQLite file on one machine, outside cloud sync folders. PowerShell
examples below use the local application data directory — which is now
also the default (`%LOCALAPPDATA%\AI-Continuity\aicont.db`; `AICONT_DB`
overrides it, `--db` overrides both, and a legacy `./aicont.db` in the
CWD produces a one-line stderr notice rather than being silently ignored).
If the resolved path lands inside a cloud-sync folder (OneDrive, Dropbox,
Google Drive, iCloud — detected via env roots and path names), the CLI
prints a one-line stderr warning; `--quiet` suppresses both notices.

```powershell
$db = Join-Path $env:LOCALAPPDATA 'AI-Continuity\tasks.db'
python -B -m aicont.cli providers --route local
python -B -m aicont.cli submit --db $db --route local --goal 'Python helper' --step 'Define double(x)' --step 'Write tests using the saved helper'
python -B -m aicont.cli run --db $db --one-step
python -B -m aicont.cli run --db $db --once
python -B -m aicont.cli status --db $db
python -B -m aicont.cli usage --db $db
```

Use `result --db $db TASK_ID` to inspect answers. Run without `--once`
or `--one-step` for foreground polling. Restart that command with the same
database to recover. Each pass handles up to ten due tasks. A worker
that exits unexpectedly leaves its task reclaimable after lease expiry.

### Routing and cost controls

- New CLI tasks persist their route across restarts. The default is
  `simulate`, unless `AICONT_ENABLE_OLLAMA=1` selects `local`. Older tasks
  retain the environment-selected legacy route. Simulators never appear
  in the real CLI chains.
- `local` checks the loopback Ollama catalog for installed GGUF weights.
  Defaults are `qwen2.5-coder:1.5b` followed by `qwen2.5-coder:7b`.
  Set `AICONT_OLLAMA_MODEL` to an ordered comma-separated list to override.
  The worker never pulls models. Use a trusted local daemon. For extra
  isolation [Ollama supports disabling cloud](https://docs.ollama.com/faq).
- `public` permits remote processing of the goal, current instruction and
  prior answers. Only use public, nonsensitive material. The first eligible
  provider wins. Unavailable providers fall through to the next one.
  `providers --route public` shows configuration and checks local weights.
  It makes no remote inference or account verification calls.
- First priority is the official `agy` CLI. Set `AICONT_AGY_INCLUDED=1`
  only for a signed-in personal included-quota session with no API key,
  pay-as-you-go account or paid overrides. This flag is your confirmation
  of that account type. The adapter requires CLI support for
  [session settings](https://antigravity.google/docs/settings/?tab=cli),
  disables credit overages and runs in sandboxed plan mode in a temporary
  directory. It does not switch accounts. Public prompts appear in the CLI
  command line. [Plan details](https://antigravity.google/docs/plans/).
- Next is the opt-in Devin Local CLI when a free target can be verified.
  See [agent handoffs](#agent-handoffs) for eligibility and manual resume.
- Then [OpenRouter Free](https://openrouter.ai/docs/guides/routing/routers/free-router)
  with [price caps](https://openrouter.ai/docs/guides/routing/provider-selection)
  of zero for input, output and requests. The underlying free model may
  vary. No paid model, proxy, redirects, gateway or tool plugins are requested.
  Supply `OPENROUTER_API_KEY` in the worker environment.
  Optional local Codex and direct Ollama follow. Missing remote credentials
  leave the local chain available.

```powershell
python -B -m aicont.cli providers --route public
python -B -m aicont.demo --public
```

The demo uses a separate temporary database and synthetic arithmetic only.
It limits each provider to one call, exits after the first checkpoint,
then starts a second Python process to generate a dependent function.
It requires two distinct provider names, matches both Python syntax trees
against exact allowlisted functions and checks four sums. Use
`python -B -m aicont.demo` for the two-model local version. Normal task
outputs are never executed.

### Agent handoffs

Use one SQLite database for every step of a task. Agents exchange the goal,
the next instruction and recent saved answers. They do not transfer native
chat histories, private reasoning, file changes or credentials. For a directed
step, use `run --task-id ID --via NAME`. This limits execution to the named
runtime and pauses before another step. A paused step with status `waiting`
is immediately eligible for a polling worker. Use a separate queue without
other polling workers when choosing every step by hand.

```powershell
$db = Join-Path $env:LOCALAPPDATA 'AI-Continuity\local-agents.db'
$task = python -B -m aicont.cli submit --db $db --route local --goal 'Python helper' --step 'Define times7(x)' --step 'Add a function that calls the saved helper twice' | ConvertFrom-Json
python -B -m aicont.cli run --db $db --task-id $task.task_id --via codex
python -B -m aicont.cli run --db $db --task-id $task.task_id --via ollama
python -B -m aicont.cli result --db $db $task.task_id
```

- `codex` runs [Codex CLI](https://developers.openai.com/codex/cli/reference/)
  with `exec --oss --local-provider ollama` using installed `qwen3.5:4b` on
  loopback port 11434. It uses a temporary profile, read-only sandbox,
  disabled web search and no API keys. It never selects ChatGPT inference.
  Set `AICONT_CODEX_LOCAL=1` to include it before direct Ollama in automatic
  routing. CPU inference may take several minutes.
- `ollama` uses the local Ollama list directly. Both local choices work for
  local and public tasks. `devin` and `antigravity` require public tasks and
  their respective opt-ins. If a directed provider is unavailable, use
  another runtime or the manual workflow. For automatic fallback, omit
  `--via`.
- `python -B -m aicont.cli providers --route public --check-devin` queries
  the [Devin CLI model catalog](https://docs.devin.ai/cli/reference/commands)
  without inference. On Windows the adapter searches the existing Devin
  Desktop bundle and PATH. Desktop and CLI login states can differ.
- Devin automation is off by default. Only use an existing account with
  confirmed free access and no paid overages. For a supported account,
  set `AICONT_DEVIN_FREE_UID` to one exact UID listed under
  `verified_free_uids` and `AICONT_DEVIN_WORKDIR` to an absolute, empty,
  already trusted scratch directory. Do not use a repository or vault.
  Each call rechecks the account catalog for an exact SWE-2 Flash Medium or
  SWE-1.6 Slow entry with matching UID, explicit availability and free flags,
  and no conflicting price. These are conservative local checks. CLI
  versions without those fields remain blocked. No model aliases, Cloud,
  Smart mode, login automation or trust overrides are used. The CLI prompt
  is visible to local process inspection. The sign-in and pricing checks
  do not constitute a provider-side spending lock.

#### Manual Obsidian resume

This path works without CLI login. Only explicitly public tasks can be
exported. Private vault snapshots and simulated tasks cannot be exported.
Use a dedicated queue, with no polling worker while arranging the handoff.

```powershell
$db = Join-Path $env:LOCALAPPDATA 'AI-Continuity\handoffs.db'
$task = python -B -m aicont.cli submit --db $db --route public --goal 'Synthetic helper' --step 'Write triple(x)' --step 'Use it to triple a sum' | ConvertFrom-Json
$id = $task.task_id
python -B -m aicont.cli run --db $db --task-id $id --via ollama
python -B -m aicont.cli handoff --db $db $id --to devin
```

1. Open the printed note in Obsidian. Use a fresh session with verified
   no-cost access. Copy only the indented request. If free use is uncertain,
   cancel the handoff and continue locally.
2. Review the response, paste it under **Reviewed answer**, and save. Leave
   the generated header and request unchanged. Notes are plaintext and may
   sync with your vault. Model output is untrusted text.
3. Run the following commands to import exactly one answer and inspect it.

```powershell
python -B -m aicont.cli resume --db $db $id
python -B -m aicont.cli result --db $db $id
```

Use `resume --db $db $id --cancel` instead to release a task without adding
an answer. A handoff can target `devin`, `antigravity`, `codex` or `ollama`.
The runner skips status `handoff` across restarts. A revision-specific
filename, validated request and atomic SQLite update reject stale or
duplicate imports. A successful import marks the task done or makes its
next step runnable. The note remains in the vault. Manual attribution
records your chosen target and cannot verify who wrote the answer.

### Human approval gates

A step can require human review before later steps run. Submit with
`--approval IDX` (0-based, repeatable):

```powershell
python -B -m aicont.cli submit --db $db --goal 'Draft release notes' `
  --step 'Summarize changes' --step 'Publish announcement' --approval 0
python -B -m aicont.cli run --db $db --once
# status: awaiting_approval — step 0 checkpointed, step 1 not attempted
python -B -m aicont.cli approve --db $db $id          # all pending gates
python -B -m aicont.cli approve --db $db $id 0        # or one step index
python -B -m aicont.cli run --db $db --once           # resumes, finishes
python -B -m aicont.cli reject --db $db $id           # discard + re-run step
```

While `awaiting_approval` the task holds no lease and is not claimable.
The gate is checked before every step, so it also catches checkpoints
injected by handoffs or foreign writers. `approve` only clears
**completed** gated steps — a not-yet-run step cannot be pre-approved.
`reject` deletes that step's checkpoint and resets it to pending; the
next run re-executes it (at-least-once applies to the re-run too).
Approvals are operator actions like `handoff resume` — deliberate human
transitions, not fenced runner mutations. Approval is not an override:
`approve` re-validates the checkpoint and re-parks if its spec still
fails — there is no accept-invalid path; use `reject` to re-run.

### Output validation

A step can declare a validator spec checked against its checkpoint output.
Submit with `--validate IDX=SPEC` (0-based, repeatable). SPEC is a
comma-separated clause list:

| Clause | Passes when |
|---|---|
| `nonempty` | output has non-whitespace content |
| `maxlen=N` | `len(output) <= N` |
| `contains=TEXT` | TEXT appears verbatim |
| `regex=PATTERN` | `re.search` matches |
| `json` | output parses as JSON |
| `json_keys=k1\|k2` | parsed JSON object has all keys |
| `py_ast` | output parses as a Python module |
| `py_allow=f1\|f2` | AST has only those top-level defs; imports limited to a fixed stdlib allowlist (no `os`/`sys`/`subprocess`/...) — **static check only, not a sandbox**: it does not block `exec`/`eval`/`__import__` or attribute tricks. The safety property is that task outputs are **never executed** (see demo note), not that `py_allow` confines them. |

#### Validator spec grammar

- Clauses are evaluated left to right; the first failure wins and its
  `clause: reason` is what gets persisted.
- **Comma rule:** split on `,`; a segment starts a new clause only if it
  begins with a recognised clause head (`nonempty`, `maxlen=`,
  `contains=`, `regex=`, `json_keys=`, `py_allow=`, or exactly `json` /
  `py_ast`). Otherwise it folds back into the previous clause's value.
  So `regex=a{2,3}` keeps its comma, and `contains=foo,bar` is one
  clause. **Ambiguity:** `contains=foo,maxlen=10` is TWO clauses — the
  comma terminates the value whenever the next segment looks like a
  clause head, even if you meant it as literal text. There is no escape
  syntax, so these strings are **unrepresentable**: any `contains=` or
  `regex=` value containing a comma immediately followed by a recognised
  clause head — e.g. the literal text `,maxlen=`, `,contains=`, `,json`,
  `,nonempty`, `,py_ast`. Work around it by matching the text
  differently (e.g. `regex` with the comma spelled as `[,]` or `\x2c`).
- `=` inside a value is fine (`contains=maxlen=10` is one clause whose
  value is `maxlen=10`); `|` separates `json_keys`/`py_allow` items.
- `json_keys` checks **top-level keys of a JSON object only** — no
  nested paths.
- Unknown clauses, bad `maxlen`, or empty values fail closed: the spec
  can never pass.
- Persisted errors are always `clause: reason` — raw output is never
  echoed into `last_error`/`validate_error`.

```powershell
python -B -m aicont.cli submit --db $db --goal 'Emit a result object' `
  --step 'Return JSON with an answer key' `
  --validate '0=json_keys=answer,nonempty'
python -B -m aicont.cli run --db $db --once                 # default: retry
python -B -m aicont.cli run --db $db --once --on-validate-fail park
python -B -m aicont.cli run --db $db --once --max-validate-retries 5
```

Validation runs immediately after a checkpoint commits **and again at
every approval-gate check**, so injected or human-approved checkpoints
cannot bypass it. **Approval is not an override:** `approve` re-runs
validation and re-parks on failure; there is no accept-invalid / force
path — `reject` is the only way forward for a persistently invalid step.

Retry budgets are separate counters with separate caps:
`validate_retries` (per step, persisted) counts validation failures and
is capped by `max_validate_retries` (RunnerConfig, default 3, CLI
`--max-validate-retries`); `attempts` counts provider-call failures and
is capped by `max_step_attempts`. The cap arithmetic is exact: with
`max_validate_retries=N`, `retry` mode discards and re-runs on failures
1..N-1 and fails the task on the Nth; `park` mode parks for human review
on failures 1..N-1 and fails outright on the Nth — park/approve cycles
are bounded the same way. `validate_retries` is persisted per step while
`max_validate_retries` is runtime policy: resuming a task under a lower
cap can fail it immediately — runtime policy wins, by design. Neither
cap is persisted; they are per-run policy like the other RunnerConfig
limits.

On `retry`-mode failure the checkpoint is discarded, the step returns to
pending and re-runs through the normal bounded backoff; persistent
failure ends in `failed`. `park` mode keeps the rejected output visible
via `result` and `status` (per-step `validate_spec`, `validate_retries`,
`validate_error` — clause id + reason only, never raw output) and parks
the task at `awaiting_approval` for human inspection.

### Dependency gating

Steps still execute strictly in index order — no parallelism — but a
step can declare dependencies on earlier steps. Submit with
`--depends-on IDX=DEPS` (DEPS = comma-separated 0-based indices) or the
step dict `"depends_on": [0, 1]`:

```powershell
python -B -m aicont.cli submit --db $db --goal 'Conditional pipeline' `
  --step 'Risky analysis' `
  --step 'Use the analysis' --depends-on '1=0' `
  --step 'Always-run summary'
python -B -m aicont.cli run --db $db --once
```

Rules:

- Every dep index must be **lower** than the step's own index — forward
  and self dependencies are rejected at submit time (fail closed).
- Deps are stored as a JSON array on the step row (`depends_on` column,
  additive migration; NULL/empty = today's behavior).
- Before running step N the runner checks dep statuses: all `done` →
  run; any `failed` or `skipped` → mark N `skipped` — a fenced mutation
  like `mark_step_done`, no provider call, no checkpoint.
- `skipped` is terminal **for the step, not the task**: later
  independent steps still run, and a task whose remaining steps are all
  done or skipped reaches `done`. In the example above, if step 0
  fails, step 1 is skipped but step 2 still runs and the task completes.
- A dep parked at an approval gate or validation park pauses the whole
  task first — sequential order means step N is never reached while a
  lower dep is unresolved.
- `approve`/`reject` on a skipped step are refused (no-op, nonzero CLI
  exit). `status <id>` shows per-step `status`, `skipped`, and
  `depends_on`.

### Roles and worker profiles

Tasks can carry a **role** tag so specialized workers pick up only their
share of the queue. Submit with `--role NAME` (lowercase `[a-z0-9_-]`,
1–32 chars; stored on `tasks.role`, additive migration — NULL means
"any worker", today's behavior):

```powershell
python -B -m aicont.cli submit --db $db --goal 'Review the patch' `
  --step 'Check diff for bugs' --role reviewer
python -B -m aicont.cli run --db $db --once --role reviewer
```

`run --role NAME` claims tasks tagged `NAME` **plus unroled tasks** — a
role-less task is work for anyone; a role-tagged task is for that role
only. A worker started without `--role` claims anything, exactly as
before, so every existing command keeps working. `status` (list and
single-task) shows `role`; `status --role NAME` filters the listing with
the same unroled-inclusive semantics.

**Profiles** map a role to submit/run defaults — a convenience, never a
lock; explicit flags always win:

```powershell
python -B -m aicont.cli profile set reviewer --route simulate `
  --validate nonempty --max-validate-retries 5 --notes 'strict review'
python -B -m aicont.cli profile show reviewer
python -B -m aicont.cli profile list
python -B -m aicont.cli profile delete reviewer
```

Precedence at `submit --role`: `--route`/`--validate` flags > profile
values > built-in defaults. The profile's `validate_spec` applies to
every step that doesn't name its own `--validate`. At `run --role`, the
profile's `max_validate_retries` becomes the default cap (an explicit
`--max-validate-retries` still wins). Profiles live in the `profiles`
table; an empty table is normal and old databases migrate unchanged.

#### Worker swarm

Many workers can share one queue — claims, leases and fencing are
already per-task, so role workers never cross-claim:

```powershell
1..30 | ForEach-Object -Parallel {
  python -B -m aicont.cli run --db $db --role coder --quiet
} -ThrottleLimit 8
```

Honest ceiling: **this is a pattern, not a scheduler** — `run` stays a
foreground loop per process and there is no orchestrator, fan-out, or
worker registry. Local Ollama realistically serves 2–6 concurrent
contexts depending on RAM/VRAM; each remote adapter is capped at 25
attempts/day. A realistic pool is **4–8 active inference workers** with
the rest parked or polling lightly — there is deliberately no
worker-count cap in code; size it to your provider budget.

### Fan-out (parent/child joins)

A task can spawn **child tasks** and wait on them at a **join step** —
the primitive for map/reduce-style pipelines across specialized workers.
Children are ordinary tasks: role, validation, approval gates and
dependency gating all behave exactly as for top-level tasks, and a child
may itself be a parent (nesting works; depth is uncapped in code but
deep nesting is untested).

```powershell
# Parent: setup, join barrier, then a summary step
python -B -m aicont.cli submit --db $db --goal 'Review pipeline' `
  --step 'Collect diffs' --step 'join' --join 1 --step 'Summarize reviews'
# Children fan out to roles
python -B -m aicont.cli submit --db $db --goal 'Review auth diff' `
  --step 'Check auth changes' --role reviewer --parent PARENT_ID
python -B -m aicont.cli submit --db $db --goal 'Review UI diff' `
  --step 'Check UI changes' --role reviewer --parent PARENT_ID
```

Semantics:

- `--parent TASK_ID` requires the parent to exist (unknown id → submit
  error; cycles are impossible through the API and the ancestor chain
  is checked defensively). `tasks.parent_id` is an additive column —
  old databases migrate unchanged.
- `--join IDX` marks step IDX as a join: **no provider call, no
  checkpoint**. When the drive loop reaches it:
  - every child `done` (or no children at all — an empty fan-out joins
    immediately) → join step `done`, execution continues;
  - any child `failed` → the task's failure policy applies: default
    `fail` marks the join failed and fails the task; `--on-step-failure
    continue` marks the join `skipped`, so its dependents skip via dep
    gating and independent steps still run;
  - any child still non-terminal (`pending`/`running`/`waiting`/
    `awaiting_approval`/`handoff`) → the parent parks as `waiting` with
    `next_retry_at = now + --join-poll` (default 5s, clamped 0.1–300s)
    and **holds no lease** while parked — the polling loop re-checks.
    Join waits survive restarts.
- `--on-step-failure continue` also applies to ordinary steps whose
  provider attempts are exhausted: the step is `skipped` instead of
  failing the task.
- `status <parent_id>` shows `children.total` + `by_status` counts and
  per-step `join` flags; `status --parent ID` lists the children;
  `status <id> --children` adds a per-child preview (id, role, status,
  first ~80 chars of the last checkpoint output — the only view that
  shows raw child output).

#### Children results (map/reduce)

Fan-out is a **map/reduce** shape: children map, the join gathers, and
steps *after* the join reduce over what the children produced. Once a
join step has been passed (done or skipped), every later provider step
gets a `"children"` block inside its prompt context JSON — one entry
per child with `child_id`, `role`, `status`, and `last_checkpoint`
(`step_index`, `output`, `provider`, `created_at`) or `null` when the
child produced nothing. A child that **failed after partial output
still surfaces its last checkpoint** — there is no automatic filtering;
the parent step sees it and decides what to do with it.

- Steps before the join, and tasks with no join step, get no children
  block — behavior is unchanged.
- The block shares the existing ~12,000-char reference budget with
  checkpoint history. When over budget, **oldest children truncate
  first** (newest keep priority, same rule as history); truncation
  happens inside the `output` string with `"truncated": true` — the
  JSON is always valid and every child entry is still present.
- The injected block is **prompt context only**: never persisted as a
  checkpoint, never validated, never executed (same rule as all
  provider output).
- No new columns — everything is derived from `tasks`/`checkpoints`.

Fan-out scales with **workers, not children**: the v0.8.0 swarm ceiling
still applies (4–8 active inference workers on a typical PC; 25
attempts/day per remote adapter). A parent parked at a join consumes no
provider budget — only its children's steps do.

### Quotas and continuity

Workers reserve calls in SQLite under a write lock before inference.
The three remote adapters each have a conservative 25-attempt UTC-day cap
per database. These are application limits, independent of account balances
and other applications. Failed attempts and crashed calls count. The
`usage` command reports the UTC day number since the Unix epoch, attempts
for that day, lifetime quota hits and the cooldown deadline in Unix seconds.
OpenRouter HTTP 429 honors Retry-After, defaulting to 300 seconds.
Antigravity quota errors trigger a 900-second cooldown. Devin quota errors
trigger a 3,600-second cooldown shared by both variants. These are local
retry policies. Manual sessions remain subject to provider limits and
are outside the automatic counters. If a quota blocks
progress after fallback, the worker parks until the earliest known reset.
The next due pass rechecks eligibility. No account rotation or quota bypass.

Real tasks include recent checkpoint outputs in a JSON reference block.
The history budget is about 12,000 characters, newest first for selection.
The runner rejects empty answers. A checkpoint records a returned answer,
without certifying its correctness. Review generated code before using it.

### Obsidian

The vault workflow reads one dedicated note in `Shared_Memory`. It detects
a single registered Windows vault named `Vikas - Main Brain` or `Vikas - Brain`.
Use `AICONT_VAULT` for an explicit vault path. A vault must have
`.obsidian` and `Shared_Memory` directories.

```powershell
python -B -m aicont.cli vault-init
python -B -m aicont.cli submit --db $db --vault --goal 'Synthetic context check' --step 'Which database stores checkpoints?'
python -B -m aicont.cli run --db $db --once --publish
```

Edit `AI Continuity - Project Context.md` to share up to 4,096 characters
of nonsensitive context. Initialization preserves existing content. Each
submission snapshots that note in SQLite and requires the local route.
`--publish` refreshes the generated `AI Continuity - Runner Status.md`
with IDs, states and checkpoint counts of vault tasks in the selected DB.
Keep personal notes separate from this generated file. No recursive indexing.

## What works (verified)

- **Durable state** — SQLite (`aicont.db`, WAL mode) stores tasks, steps,
  checkpoints, and lease fields. Schema migrates idempotently
  (`ALTER TABLE … ADD COLUMN`) for databases created by v0.1.
- **Atomic cross-process claims** — `StateStore.claim()` is a single
  `UPDATE … WHERE lease free-or-expired`, so exactly one owner wins a task.
  Claims carry a fencing epoch that increments on every takeover.
- **Owner fencing + lease expiry** — every mutation (`mark_step_done`,
  `mark_step_failed`, `set_waiting`, `set_failed`, `set_done`,
  `bump_attempt`, `renew_lease`) requires BOTH the current
  `(owner, epoch)` pair AND an unexpired `lease_expires_at`, evaluated
  inside one SQLite transaction — a stale owner, or a live owner whose
  lease lapsed, cannot commit checkpoints, steps, or status changes even
  before a replacement claims the task; partial writes roll back. The
  runner also checks `lease_valid()` before every provider call, so
  authority loss stops retries and further provider invocations
  immediately.
- **Bounded leases + expiry/recovery** — claims expire after `lease_secs`
  (default 60s) and are renewed between steps when <50% remains, and every
  third of the TTL during provider calls up to their time budget. A crashed
  owner's task becomes claimable once the lease expires; `due_tasks` also
  resurfaces `running` tasks whose lease lapsed. Terminal states clear the
  lease; `waiting` tasks release it so backoff, not the lease, gates retry.
- **Provider registry + adapter interface** — `ProviderAdapter` protocol;
  ordered fallback chain.
- **Bounded retry/backoff** — exponential backoff (0.5s→30s cap, injectable),
  per-provider and per-step attempt caps, per-task time budget.
  `transient` retries same provider; `fatal`/`offline` skips to next.
- **Checkpoint resume** — completed steps are checkpointed before the next
  step; restarts resume at the first un-checkpointed step.
- **Human approval gates** — `needs_approval` steps park the task as
  `awaiting_approval` (lease released, not claimable) until `approve`
  resumes it or `reject` discards the checkpoint and re-runs the step.
  Gates are re-checked every loop iteration, catching injected
  checkpoints; only completed steps can be approved.
- **Declarative output validation** — per-step `validate_spec` clauses
  (`nonempty`, `maxlen`, `contains`, `regex`, `json`, `json_keys`,
  `py_ast`, `py_allow`) evaluated after every checkpoint commit and at
  every gate check; failure discards+retries within bounds or parks for
  human review; errors persist clause id + reason only.
- **Dependency gating** — `depends_on` step deps (backward indices
  only, enforced at submit); a step is `skipped` when any dep ended
  `failed`/`skipped`, transitively; skipped steps make no provider call
  and write no checkpoint; skipping is fenced; the task still completes
  when all non-skipped steps are done.
- **Two simulated providers** — `SimulatedProvider`, deterministic, no
  network. Default for CLI and tests.
- **Opt-in local Ollama adapter** — enabled by real routes or the local flag.
  Fail-closed networking: `base_url`/`AICONT_OLLAMA_URL` must be exactly
  `http://127.0.0.1:<port>` — literal IP, valid port, no credentials,
  path, query, or fragment; `localhost`, `0.0.0.0`, `::1`, other 127.x
  addresses, DNS names, and non-http schemes are all rejected with
  `ValueError` before any request. All traffic uses a dedicated opener
  with proxies disabled (env `http_proxy`/`https_proxy` ignored) and
  redirects refused — a misbehaving daemon cannot bounce requests to a
  remote host. Sends the task prompt and its bounded handoff context.
- **Live-verified against real Ollama** — `qwen2.5-coder:1.5b` (already
  installed locally, nothing pulled) handled a synthetic step end-to-end
  through the hardened adapter; checkpoint records
  `provider: "ollama:qwen2.5-coder:1.5b"`.
- **CLI** — `python -m aicont.cli --help`.

## Concurrency semantics — read before real use

- Claims give **at-most-one active writer** per task. Checkpoints give
  **at-least-once step execution**: a runner can crash after a provider call
  returns but before the checkpoint commits; that step re-runs under the
  new lease. **This layer does NOT provide exactly-once execution of
  external side effects** — steps must be idempotent or tolerate repeats.
- Contention is per-task, not global: independent tasks run in parallel
  across processes safely.
- **Claim-race backoff + metrics** — a runner that loses a claim
  (`CONTENDED`) sleeps a bounded jittered interval (default 50–250ms,
  `RunnerConfig.contend_min_secs`/`contend_max_secs`, injectable
  `sleep`) before returning to the poll loop, so it never spins hot
  against another process's lease. Each loss increments the task's
  persisted `contended_count`; `python -m aicont.cli metrics --db $db`
  reports the database-wide total, contended-task count, and the
  configured backoff bounds. The counter is a metric, not fenced state.

## Privacy warning

- Goals, vault snapshots, **prompts and checkpoint outputs are stored as PLAINTEXT** in
  `aicont.db` (SQLite, no encryption at rest).
- Provider error **bodies are never persisted** — only provider name and
  error `kind` reach `last_error`.
- **This prototype must not handle sensitive project data.** If real use
  needs confidentiality, encrypt the db file at the filesystem level
  (e.g., OS full-disk encryption) or add an envelope-encryption layer
  before submitting anything sensitive. Pattern checks catch some accidental
  credentials. They cannot guarantee detection. Never include secrets in inputs.

## Tests

```
python -B -m unittest discover -s tests -v
$env:AICONT_ENABLE_OLLAMA = '1'
python -B -m unittest discover -s tests -v
```

| Area | Coverage |
|---|---|
| Happy path | 3-step task completes; ordered checkpoints |
| Retry/fallback | transient retry, fatal→next provider, order respected |
| Offline/resume | all-offline parks `waiting`; restart resumes at first undone step; provider call counts prove no re-run |
| Bounds | attempt caps → `failed`; terminal no-op; zero providers fails cleanly |
| **Leases** | exclusive claim until expiry; expired lease reclaimable with epoch bump; stale owner fenced out of all mutations; renewal rejects stale epoch; runner-level `contended` |
| **Crash recovery** | owner checkpoints step 0, "dies"; new owner resumes at step 1 with prior checkpoint intact |
| **Fencing** | stale `(owner, epoch)` cannot write checkpoint/status — `LeaseLostError`, zero rows committed |
| **Lease expiry** | expired-before-takeover fence rejected on all 7 mutation types with full rollback (steps/checkpoints/status untouched); expired-after-takeover fenced; unexpired commits; slow provider finishing post-expiry cannot commit (`lease_lost`, 1 provider call); `lease_valid` gate stops further provider calls; recovery via new claim completes task |
| **Approval gates** | gated step parks task `awaiting_approval` before next step; approve resumes across restart; reject deletes checkpoint and re-runs; multiple gates each fire; per-index approve; injected checkpoints still gated; plain steps unaffected |
| **Dependency gating** | dep-on-done runs; dep-on-failed skips dependent while independent step runs; transitive skip; forward/self/negative deps rejected; skipped = no provider call + no checkpoint; fenced skip; approve/reject refused; restart + v0.6 migration |
| **Output validation** | every clause pass/fail; persistent bad output retries then `failed`; transient bad→good passes; `park` mode keeps output + gates for human; `validate_retries` cap fires in BOTH retry and park modes; validator survives restart; injected checkpoints re-validated; approved checkpoints still validated; plain steps unaffected; v0.4 db migrates idempotently; `status` exposes spec/retries/error without raw output; ambiguous-comma rule tested |
| Ollama opt-in | gated by env; fail-closed URL validation (15 bad-URL cases rejected pre-request); env path validated; proxies disabled; redirects refused without network; **live test** proves real adapter (skipped unless opted in and model present) |

## Files

```
aicont/state.py         SQLite store + leases/fencing + schema migration
aicont/providers.py     ProviderAdapter, registry, SimulatedProvider, OllamaProvider
aicont/engine.py        TaskRunner: claim/renew/fence + retry/backoff/fallback
aicont/cli.py           submit/run/status/result/approve/reject/metrics CLI
aicont/validate.py      Declarative per-step output validators
aicont/routing.py       Ordered public and local adapters
aicont/agents.py        Devin CLI and Codex local runtime
aicont/handoff.py       Export, resume and cancel single-use Obsidian handoffs
aicont/vault.py         Dedicated Obsidian snapshot and metadata export
aicont/demo.py          Synthetic two-process coding handoff
tests/test_continuity.py Original continuity and Ollama regression suite
tests/test_routing.py   Routing, quota, process recovery and vault tests
tests/test_agents.py    Agent isolation, transfer, replay and price gates
tests/test_approval.py  Per-step human approval gates
tests/test_validation.py Declarative output validators + failure routes
tests/test_contention.py Claim-race backoff, contention metrics
tests/test_branching.py   Dependency gating, skipped steps, migration
tests/test_defaults.py    Default DB path, env precedence, path warnings
tests/test_swarm.py       Roles, profiles, role-filtered claiming
tests/test_fanout.py      Parent/child fan-out, join steps, nesting,
                          children-results context + truncation
tests/test_migrations.py  Schema versioning, detection, rollback, guard
```

## Schema and migrations

The database schema is versioned by numbered forward migrations
(`aicont/state.py`: `MIGRATIONS`, `CURRENT_SCHEMA_VERSION`). Every
`StateStore` open stamps or reads `meta.schema_version`:

- **Fresh databases** are created directly at the latest shape and
  stamped — no migration replay.
- **Older databases** (v0.1–v0.10, all the way back to the original
  lease/route columns) are detected by column/table signatures and
  forward-migrated on open. Every migration is idempotent; each runs
  DDL + the version bump in one transaction, so a failure leaves the
  DB at the last good version.
- **Newer databases** (stamped above this build's
  `CURRENT_SCHEMA_VERSION`) are refused with a clear error — the tool
  never silently downgrades or ignores a newer schema; upgrade
  `aicont` instead.

`python -m aicont.cli schema --db $db` prints the DB's version, this
build's version, and pending migrations without changing anything;
`schema --apply` runs pending migrations deliberately (they also run
implicitly on any open).

## Browser extension (optional)

`extension/` contains an optional Manifest V3 Chrome extension —
"AI-Continuity Relay" — that is a convenience wrapper around the
Devin, DeepSeek, and Gemini chat UIs, completely independent of the
`aicont` Python core. Open the extension on a chat tab, review the latest
answer, choose the other chat and press **Send**. A floating shortcut
also offers a one-click send and an optional **Auto** exchange.
Find the site checks under **Settings → Advanced settings**.
See
`extension/README.md` for install and selector-maintenance notes; it
is ToS-risky and selector-fragile by nature.

### AX-tree extraction (opt-in)

The extension can also read the latest reply through the Chrome
DevTools Protocol Accessibility tree instead of CSS selectors — the
same snapshot model used by chrome-devtools-mcp. It is **off by
default**: set `"use_ax_tree": true` per site in `selectors.json` (or
the popup's selector editor). While attached, Chrome shows its
"Chrome is debugging this tab" banner; the debugger detaches
immediately after each extraction. Optional per-site knobs:
`ax_message_roles`, `ax_ignore_roles`, `ax_ignore_names`,
`ax_container_hint`, `ax_min_chars`.

Extraction order per send: **extractor registry → AX tree → CSS
selector**. The registry (`extension/extractors.js`, the Obsidian
Clipper `_conversation.ts` pattern) runs curated per-host extractors
over a DOMParser snapshot clone — never the live document. AX failure
(`ax_unavailable`) or low confidence (`ax_ambiguous`: empty, <20
chars, duplicate last blocks, intermediate markers) falls back to the
selector path with a non-fatal status warning. Every path ends in the
same trim / zero-width / newline-collapse / 50k-cap cleanup.

### Packaging the extension

```powershell
powershell -ExecutionPolicy Bypass -File scripts\build_extension.ps1
# -> dist/ai-continuity-extension-v<VERSION>.zip (version from manifest.json)

powershell -ExecutionPolicy Bypass -File scripts\install_extension.ps1
# -> extracts to %LOCALAPPDATA%\AI-Continuity\extension\ and prints
#    the Load-unpacked folder path + instructions
```

A `.zip` **cannot** be loaded via Chrome's "Load unpacked" — you must
extract it first. The install helper does this for you. The zip is
for archiving/sharing, not for one-step installation. `dist/` is
git-ignored.

## Windows overlay (desktop/)

`desktop/` contains an independent C#/WinForms companion — "AI
Continuity for Windows" — that relays between the ChatGPT, Devin
Local, Antigravity and DeepSeek desktop/web apps via Windows UI
Automation plus the clipboard (no DOM selectors). Its Reply tier uses
smart extraction: it waits for the answer to finish streaming, filters
thinking/tool/UI chrome through `desktop/extraction_rules.json`, and
refuses to send when it cannot confidently identify the final answer.
Its reply candidates come from a snapshot→ref→generation model
(`desktop/Snapshot.cs`, the same contract Windows desktop MCP servers
use): every capture is a bounded UIA walk flattened into
`w<gen>e<n>` refs, rebuilds bump the generation so stale refs are
rejected rather than re-resolved, `root_ref` drill-downs re-observe
one subtree without invalidating siblings, budget cuts mark the
capture PARTIAL with "[truncated — N children, not all shown]"
markers, and `Diff` reports added/changed/removed nodes. UIA
patterns are tried before the SendInput fallback, unchanged.
v0.6 adds a `--probe` UIA tree dump (`dist\uia_probe_<app>.txt`,
SHALLOW marker under 20 nodes), an optional CDP transport for
Electron/Chromium apps (`AICONT_<SITE>_CDP` env or `cdp_ports` in
`extraction_rules.json`; falls back to UIA, status shows the
transport), a system-aware dark/light theme with a manual toggle
(`overlay.json`), a Copy button that never sends, and stricter
multi-line paste verification (`paste_incomplete` /
`unsent_draft` aborts). Build with `scripts\build_overlay.ps1`
(`-Check` adds live `--check`); see `desktop/README.md`.

## MCP server (aicont/mcp_server.py)

`aicont` exposes its task queue as MCP tools over stdio — any
MCP-capable agent can drive it with no extra dependencies:

```json
{"mcpServers": {"ai-continuity": {"command": "python",
  "args": ["-B", "-m", "aicont.mcp_server", "--db", "C:/path/aicont.db"]}}}
```

Line-delimited JSON-RPC 2.0; `--db` or `AICONT_DB` selects the
database (per-user default otherwise). Tools: `submit_task`,
`get_task`, `list_tasks`, `run_once`, `approve_task`, `reject_task`,
`usage`. `get_task`/`list_tasks`/`usage` are read-only and never
claim; `run_once` is the only tool that executes work (same path as
`run --once`). Bad arguments return `-32602` naming the field and the
fix; unknown tools return `-32601`.

### Zero-cost provider handoffs

Configure the same stdio server and database in each MCP-capable agent. Use
`submit_task` to queue text-only work and `run_once` with the returned
`task_id` to run that task. Provider pins are stored with each step, and
completed checkpoints are passed forward as reference data. If a pinned
provider is unavailable, the task waits. Use `get_task` with
`with_outputs: true` to read `final_reply` from a completed task.

```json
{
  "goal": "Review the implementation summary",
  "route": "public",
  "prior_reply": "An external agent added a parser and its tests.",
  "steps": [
    {"via": "devin", "prompt": "Identify gaps in the summary."},
    {"via": "openrouter", "prompt": "Review Devin's findings and produce a final reply."}
  ]
}
```

The optional `prior_reply` can come from an agent that calls MCP without
having a registered inference adapter. Select `local` for private work and
use local providers. Select `public` only for content approved for external
processing. The queue stores accepted prompts and replies in plaintext.
Credential checks equivalent to desktop `Bridge.Guard` run at the MCP and
provider boundaries. Supply credentials in the server's environment, or
inject them into that environment from your local secret manager.

| Step pin | Configuration |
| --- | --- |
| `openrouter` | Set `OPENROUTER_API_KEY`. The default model is `openrouter/free`. Set `AICONT_OPENROUTER_MODEL` to a specific `:free` ID if desired. Requests enforce zero price caps. |
| `gemini` | Set `AICONT_GEMINI_FREE=1`, `AICONT_GEMINI_MODEL` to a free-tier model ID, and `GEMINI_API_KEY` for a dedicated project with billing disabled. Supply a short-lived Google Cloud OAuth token via `AICONT_GOOGLE_BILLING_TOKEN` with API Keys lookup and Cloud Billing project-read permissions. Each inference verifies the API key's project and checks that billing is disabled and no billing account is attached. |
| `deepseek` | The official endpoint is metered, so the ₹0 policy blocks it even when `DEEPSEEK_API_KEY` is set. |
| `self-hosted` | Set `AICONT_ENABLE_SELF_HOSTED=1`, `AICONT_SELF_HOSTED_URL=http://127.0.0.1:<port>`, and `AICONT_SELF_HOSTED_MODEL`. Use a trusted local open-weight model server. Set `AICONT_SELF_HOSTED_API_KEY` if the local server requires it. The endpoint is restricted to literal loopback. |

Use the existing Colab and Kaggle notebooks for interactive work and bring
the finished text back as `prior_reply`. Free notebook sessions do not
provide a supported persistent relay endpoint.

Run verification from the repository root:

```powershell
python -B -m unittest tests.test_provider_handoff tests.test_routing tests.test_mcp tests.test_migrations
python -B -m unittest discover -s tests
python -B -m scripts.verify_provider_handoff
```

The last command needs a running local Ollama instance with
`qwen2.5-coder:1.5b` already installed. It uses a temporary database and
exercises a native Ollama step followed by the loopback OpenAI-compatible
step. It does not call cloud services.

## Design lineage

Three upstream projects informed this pass: **obsidian-clipper**
(conversation extractor registry, DOMParser snapshot instead of live
DOM, lazy-loading discipline), **chrome-devtools-mcp** (snapshot→uid
refs, self-healing errors, progressive disclosure), and Windows
desktop MCP servers (scoped snapshots, root_ref drill-down,
stale-ref rejection, PARTIAL markers, diff deltas). The shared
principle: never act on a stale or ambiguous view of the UI —
snapshot, reference, verify, then act once.

## Remaining gaps

- Steps are sequential only — dependency gating (`depends_on` →
  `skipped`), role tagging, and parent/child fan-out with join steps
  are implemented, but there is still no true parallel execution
  within a task and no conditions beyond dep/join status. Cross-child
  data passing exists (post-join `children` prompt block), but there
  is no condition/loop/retry-per-child policy and no structured
  reduction — the parent step reads child outputs as untrusted
  reference text and decides for itself.
- Validators are declarative pattern checks, not semantic correctness —
  a spec can pass wrong output; `py_allow` constrains shape, not behavior.
- No exactly-once side effects (see above) — no idempotency keys handed to
  providers.
- `due_tasks` polling only; `run` is a foreground loop, no scheduler.
- `aicont.db` plaintext (see Privacy warning). Schema is now
  numbered forward migrations (`meta.schema_version`), but there is
  still no destructive-migration story — dropped columns/tables are
  never removed, only added.
- Ollama live test requires the daemon and model pre-installed. Remote
  adapter tests use doubles. The public demo exercises configured providers.
- Lease timing uses wall clock; large clock skew between machines sharing
  one db file could cause premature expiry (single-machine use assumed).
- A step whose provider call outlives the lease despite renewal will lose authority
  mid-flight: its result is discarded (`lease_lost`) and the step re-runs
  under a new lease — reinforcing the at-least-once caveat above.
- `claim()` contention now backs off (bounded jitter) and is counted —
  see Concurrency semantics. Metrics are a persisted per-task counter;
  there is no per-runner breakdown or alerting.
- `aicont/vault.py` hardcodes user vault names (`Vikas - Main Brain`,
  `Vikas - Brain`) — redact before any public mirror.
- `_first_invalid_step` re-evaluates every done step's spec on every
  drive-loop iteration — O(done steps × iterations); fine at current
  scale, could be cached by (output hash, spec hash) later.


## Desktop Relay v0.7.1

The Windows desktop overlay (`dist\AI-Continuity.exe`) supports **9 AI applications** and **72 ordered source-destination pairs**: `DeepSeek`, `Gemini`, `ChatGPT`, `ChatGPT Web`, `Claude` (Windows MSIX, dynamically discovered), `Claude Web` (`https://claude.ai/`), `Antigravity`, `Devin`, and `Devin Web`. Features a **`44×44` px** collapsed green floating logo, expandable toolbar (`486×96`), 8-section Console (`Ctrl+Alt+C`), `Create AI Prompt` marker protocol, hybrid Windows OCR + Tesseract 5, `Send when ready`, metadata-only history, and global hotkeys (`Ctrl+Alt+Space`, `Ctrl+Alt+S`, `Ctrl+Alt+O`, `Ctrl+Alt+C`, `Esc`). The optional Chrome extension (`0.6.6`) now also includes `https://claude.ai/*`. See `desktop/README.md` and `HANDOFF.md` for details and rollback.
