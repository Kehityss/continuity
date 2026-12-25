# AI-Continuity recovery handoff

Snapshot on 2026-12-25 at 18:06 IST, Windows, Python 3.11.9. Repository main, audited through 8e8f742. README and package now agree on v0.11.0. This is a local working tree checkpoint. Check git status before applying anything. Other work on extension/ was visible during this pass. Keep that work separate. No changes to Marrow.

## Current Checkpoint

**Next action** — at the reported Antigravity reset on 30 December 2026 at 19:03:58 IST, run `agy usage --json` locally. Verify positive included quota and disabled credit overages before attempting a synthetic public coding step. If still blocked, continue with the tested local route. Keep the original paused task parked until there is a reviewed answer or an explicit decision to release that handoff. Do not start a second writer on the same work.

On restart, check the repository and the historical database without migrating it. The opt-in regression below exercises a fresh synthetic task with no dependency on the real queue or vault.

```powershell
$db = Join-Path $env:LOCALAPPDATA 'AI-Continuity\devin-handoff.db'
python -B -m aicont.cli schema --db $db
git status --short --branch
python -B -m unittest discover -s tests
$prior = $env:AICONT_LIVE_RECOVERY
try {
    $env:AICONT_LIVE_RECOVERY = '1'
    python -B -m unittest tests.test_local_recovery
} finally {
    $env:AICONT_LIVE_RECOVERY = $prior
}
```

The default is %LOCALAPPDATA%\AI-Continuity\aicont.db. Explicit --db wins over AICONT_DB and the default. The two historical databases use different filenames. Do not assume a blank default database means work was lost. Only schema without --apply is a pre-migration inspection. Ordinary StateStore opens migrate. Use SQLite backup to a separate local path first. Avoid OneDrive for live databases.

- devin-handoff.db, unstamped version 0, task 825e96f01a7847da. Public synthetic exercise, epoch 2, step index 1, status handoff. Ollama checkpointed triple(x). The requested scaled_pair(a,b) calls triple twice. Shared_Memory/AI Continuity - Handoff 825e96f01a7847da 2.md matches the exported prefix. Reviewed answer is empty. The original is intentionally unconsumed.
- tasks.db, unstamped version 1, task 36e0fe37738d48b2. Done at index 2. Stored events show Antigravity quota, NVIDIA NIM checkpoint, OpenRouter Free checkpoint. Never rerun the completed task for a demo.
- Both originals returned SQLite quick_check ok. SQLite backup copies migrated to version 7 and reopened twice. integrity_check returned ok. Task IDs, statuses, step positions, lease epochs and checkpoint provider/output tuples matched originals. The paused copy was absent from due_tasks. No production migration performed.
- If the reviewed text becomes available, leave the note header intact and use `python -B -m aicont.cli resume --db $db 825e96f01a7847da` after backup. This consumes the answer once. The separate --cancel option discards the pause without importing an answer. Only the temporary rehearsal used it. Never paste credentials.

## Test Results

| Run | Outcome | Seconds |
| --- | --- | ---: |
| Baseline python -m unittest discover -s tests | 150 run, 149 passed, 1 opt-in skip | 6.611 |
| Baseline python -B -m unittest discover | 0 discovered, misleading OK | 0.000 |
| New handoff regressions before fixes | 4 failures in 9 handoff tests | 0.609 |
| Targeted handoff and invalid-role test after fixes | 10 passed | 0.661 |
| Root discovery after fixes | 155 run, 154 passed, 1 opt-in skip | 7.222 |
| Explicit discovery after fixes | 155 run, 154 passed, 1 opt-in skip | 7.153 |
| AICONT_ENABLE_OLLAMA=1 before adding live fallback regression | 155 passed, zero skipped | 9.776 |
| New AICONT_LIVE_RECOVERY=1 test alone | 1 passed | 7.743 |
| Final python -m unittest discover -s tests | 156 run, 154 passed, 2 opt-in skips | 6.706 |
| Final python -B -m unittest discover with AICONT_ENABLE_OLLAMA=1 and AICONT_LIVE_RECOVERY=1 | 156 passed, zero skipped | 15.420 |

The two opt-in tests use the installed 1.5B coder on loopback. New file tests/test_local_recovery.py starts with real Ollama generation, closes and reopens SQLite, checks that an app cap of one skips the original adapter, observes a missing model, falls through to llama.cpp and verifies both return expressions by parsing Python. Another reopen of the completed task consumes no calls. The suite also covers synthetic failure, cooldowns, lease renewal/expiry, stale writers, process death, duplicate checkpoint protection, validation, migrations, approvals, branching, role filtering and joins. Both notebooks passed Python code-cell syntax checks only. git diff --check passed with Windows line-ending notices.

**Additional live fallback rehearsal** — on an independent backup of the paused database, cancel the pause, close and reopen, use an explicit registry containing InstalledOllama with deliberately absent continuity-missing:1b followed by the installed LlamaCpp. The real availability probe returned missing_model. The runner automatically chose llama.cpp and persisted step 2. After reopening, status was done and checkpoint 1 was unchanged. The returned expression was triple(a) + triple(b). Restricted AST evaluation passed (0,0), (1,2), (-5,3) and (12,-10). No generated code was executed. Temporary copy removed. This demonstrated cross-runtime recovery using the same GGUF, without a Devin answer or cloud call.

**Quota replay** — used a fresh backup and reserved the single daily attempt for the installed 7B Ollama adapter under a valid fence. After lease release and restart, the engine skipped the capped adapter. Only llama.cpp recorded a new event. The original checkpoint survived, the same four AST checks passed and another run after reopen consumed zero calls or additional checkpoints. This used a synthetic application cap with live local inference.

## Execution History

The working handoff, README, VERIFICATION.md, Git history, project-specific vault notes and SQLite events were compared. Devin attribution below follows commit metadata and verification addenda. The first import consolidated earlier work from several sessions, so line-by-line authorship cannot be inferred.

| Commit or phase | Previously implemented and tested |
| --- | --- |
| Foundation through c566e58 | SQLite WAL, owner and epoch fences, renewals, atomic checkpoint writes, retry and fallback, restart, simulation, Ollama. Historical baseline 31 tests. Agent adapters and handoffs reached 63 tests. The initial import also includes CLI, vault, catalog, benchmark and notebooks. |
| Devin verification through v0.7, c566e58 | Fixed Windows child environment in process-exit test. Approval and rejection with pre-approval blocked (70 tests), declarative validators (82), bounded validation retries and sanitized failure paths (86), contention jitter and metrics (91), ordered dependencies and skip propagation (100). |
| 2f28575 and 18e7e41 | Repository hygiene, local database defaults, overrides and cloud-sync warning (110). |
| ed54dec | Roles, filtered claims and persistent profiles (121). |
| 89154cd | Parent and child tasks, cycle checks, fenced joins, wait and failure policies (134). |
| c139896 | Child checkpoints in ordered, bounded post-join prompts, CLI preview (142). |
| 3f25535 | Seven transactional migrations, old-schema detection, idempotent reopen, rollback and future-version rejection (150). |
| d7d9588 | Separate Chromium relay for Devin and DeepSeek. Independent of Python. No browser execution verified here. Subsequent extension edits belong to another workstream. |
| 8e8f742 | Concurrent Devin commit added Gemini and target selection to the relay. Only extension and documentation files changed. No Python changes. |

**This recovery pass** changed aicont/state.py (shared checkpoint validation, manual eligibility, review status, child filtering), aicont/engine.py (public child visibility, approval completion without inference), aicont/handoff.py (check before export and import), aicont/__init__.py (match README), tests/test_agents.py (five regression tests), tests/test_swarm.py (assert expected CLI error and exit code), tests/__init__.py (root discovery) and HANDOFF.md. Obsidian snapshot files are listed below. No provider settings, installed runtimes, credentials, extension files or existing vault notes were changed by this pass.

## Provider Status

The detailed 22-entry registry is aicont/catalog.json. Its timestamps and limits are historical observations. Recheck entitlement before using any cloud route. No remote inference was made in this recovery pass.

| Provider | Classification and evidence |
| --- | --- |
| Antigravity | Blocked by quota. CLI reports 0% remaining with reset 2026-12-30 13:33:58 UTC (19:03:58 IST). Check agy usage --json locally before reconsidering. Plan name unconfirmed. Keep additional credits off. |
| Devin Local | Blocked for automatic use. Authenticated catalog lists SWE-2 Flash Medium and SWE-1.6 Slow, neither labelled free. Account quota reported exhausted. No billable test. Manual reviewed handoff working. |
| Codex | Subscription manual only, no automatic overage guarantee. Earlier live local --oss with Qwen 3.5 4B handed off to Ollama. |
| NVIDIA NIM and OpenRouter Free | Previously live on public samples. SQLite confirms the two-provider run. Earlier basic, streaming, coding and tool selection checks succeeded. App cap on NIM induced the switch. Provider limits can change. No active opt-in switches observed. |
| Ollama and llama.cpp | Working live. Six tags installed on Ollama. Only known local GGUFs eligible. llama.cpp b13710 reuses Qwen 2.5 Coder 1.5B and launches a transient loopback server. |
| OpenCode | Previously live in local pure mode. Local profile types checked for NVIDIA, OpenRouter and GitHub without printing credentials. No global configuration edits. |
| LM Studio | Partial adapter, blocked live. No lms found on PATH or at the expected user bin location. Temporary 53,218,350-byte archive failed ZIP recognition. Do not execute or extract. |
| OmniRoute | Blocked. Original stored NVIDIA and Moonshot entries report errors, earlier encryption material unavailable. Separate profile mixes local and remote routes. Neither database showed API keys or combos in those tables. Earlier isolated Ollama smoke only. |
| FreeLLMAPI | Blocked. Loopback catalog returned HTTP 401. Earlier local-only smoke recorded, mixed default chain remains uncertified. |
| Gemini API, Groq, Workers AI, Hugging Face | Blocked. Credential slots alone establish no free-only billing guarantee. No direct auto routes. |
| Colab, Kaggle | Partial. Notebooks and manual handoff exist. Live accelerator, model load, session persistence and quota tests outstanding. |
| GitHub Copilot | Manual only. Existing profile, allowance unverified. |
| MUSE, Mistral, Cerebras | Blocked. No current verified zero-charge entitlement in this installation. |

Earlier CPU benchmarks on Ryzen 5 5600G (6 cores, 12 threads), 14.79 GiB usable RAM, integrated Radeon, no NVIDIA GPU detected. Q4_K_M simple 1.5B at 4K produced 22.35 tokens/s, 4B at 8K 7.90, 7B at 8K 5.83. Only 4B passed exact tool selection in that run. Retain a single large-model slot and CPU settings. These timings were not rerun here.

## Errors and Solutions

- The explicit baseline suite exited successfully. The visible argparse error was expected for Bad Role. The test now captures stderr and checks exit 2. Root discovery previously found zero tests. Packaging tests fixed discovery. Older WinError 87 and missing-home failures were already addressed in the checked-out tree.
- A manual final answer could skip validation, approval or a join. The importer now rejects invalid outputs within the transaction and keeps the generation available for correction. The exporter checks earlier approvals, dependencies and validation. Approval can finish after restart even when the registry is empty.
- A public parent could include a local child's checkpoint. Public prompt construction now selects only explicitly public, context-free children. Local operator history remains complete. No historical notes were rewritten. Review old exports before sharing them.
- Windows PowerShell uses $env:TEMP. A pre-existing literal %TEMP% directory in this repository was left alone. SQLite data and handoffs are plaintext. Never include secrets or unapproved project content.

## Decisions

- Maintain ₹0 additional API and subscription expenditure. Keep unverified routes disabled. A successful login or a past smoke test cannot establish present billing safety. Do not use browser relays as automatic fallback.
- Use local routes for private work. Only explicitly public samples may leave the machine. Fencing limits checkpoint commits to the current owner. Provider calls remain at-least-once, so external edits still need idempotency and a single writer.
- Treat the existing vault root Vikas - Main Brain as the configured Vikas - Brain vault. Shared_Memory/AI-Continuity holds Handoff.md, Current Checkpoint.md, Provider Registry.md, Provider Status.md, Active Tasks.md, Execution History.md, Decisions.md, Errors and Solutions.md and Test Results.md. These are dated snapshots. The existing runner status and per-task handoff mechanisms remain separate.

## Active Tasks

1. **Working** — durable core, quota counters and cooldowns, local coding continuity, access-controlled handoffs, approval, validation, dependency and migration tests. Preserve the paused original. Follow Current Checkpoint for the next provider check.
2. **Partial** — CLI status, usage, metrics and vault status exist. Automatic refresh of these nine snapshots and a separate monitoring dashboard remain unfinished. The router supports configured ordering for eligible adapters. Manual targets do not execute unattended.
3. **Untested or blocked** — cloud eligibility and remaining quotas, LM Studio, accelerator notebooks, browser relay and shared gateway isolation. Recheck official account usage before live testing. No login interaction currently required for the two authenticated agent catalogs.
4. **Missing** — independent file-edit conflict protection across unrelated agents, a supervised worker pool with resource limits and semantic verification of arbitrary generated programs. Do not transfer this work to Marrow.
