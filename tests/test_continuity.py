"""Synthetic-data tests for AI-Continuity.

All providers are simulated; no network, no real model calls, no secrets.
Run:  python -m unittest discover -s tests -v
"""

import os
import sys
import tempfile
import time
import unittest
import urllib.error
import urllib.request
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))

from aicont.engine import RunnerConfig, TaskRunner
from aicont.providers import (
    OllamaProvider,
    ProviderRegistry,
    ProviderError,
    SimConfig,
    SimulatedProvider,
)
from aicont.state import (
    TASK_DONE,
    TASK_FAILED,
    TASK_WAITING,
    Fence,
    LeaseLostError,
    StateStore,
)


def make_runner(db_path, providers, **cfg):
    store = StateStore(db_path)
    reg = ProviderRegistry()
    for p in providers:
        reg.register(p)
    return TaskRunner(store, reg, RunnerConfig(**cfg)), store


class TestHappyPath(unittest.TestCase):
    def test_multi_step_completes_and_checkpoints(self):
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "t.db")
            p = SimulatedProvider(SimConfig(name="sim", template="out:{prompt}"))
            runner, store = make_runner(db, [p])
            tid = runner.submit("goal", ["s1", "s2", "s3"])
            self.assertEqual(runner.run_task(tid), TASK_DONE)

            cps = store.task_result(tid)
            self.assertEqual(len(cps), 3)
            self.assertEqual(cps[0]["output"], "out:s1")
            self.assertEqual(store.get_task(tid).status, TASK_DONE)
            store.close()


class TestRetryAndFallback(unittest.TestCase):
    def test_transient_failures_retry_then_succeed(self):
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "t.db")
            # Fails twice, succeeds on 3rd call.
            p = SimulatedProvider(SimConfig(name="flaky", fail_first=2))
            runner, store = make_runner(
                db, [p], provider_attempts=3, jitter=0.0
            )
            tid = runner.submit("g", ["only-step"])
            self.assertEqual(runner.run_task(tid), TASK_DONE)
            self.assertEqual(p.config.calls, 3)
            self.assertEqual(store.task_result(tid)[0]["provider"], "flaky")
            store.close()

    def test_fatal_error_falls_back_to_next_provider(self):
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "t.db")
            bad = SimulatedProvider(
                SimConfig(name="bad", fatal_kind="fatal")
            )
            good = SimulatedProvider(
                SimConfig(name="good", template="G:{prompt}")
            )
            runner, store = make_runner(db, [bad, good])
            tid = runner.submit("g", ["step"])
            self.assertEqual(runner.run_task(tid), TASK_DONE)
            self.assertEqual(store.task_result(tid)[0]["provider"], "good")
            store.close()

    def test_provider_order_is_respected(self):
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "t.db")
            a = SimulatedProvider(SimConfig(name="first"))
            b = SimulatedProvider(SimConfig(name="second"))
            runner, store = make_runner(db, [a, b])
            tid = runner.submit("g", ["x"])
            runner.run_task(tid)
            self.assertEqual(a.config.calls, 1)
            self.assertEqual(b.config.calls, 0)  # fallback not needed
            store.close()


class TestOfflineAndResume(unittest.TestCase):
    def test_all_offline_parks_task_without_data_loss(self):
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "t.db")
            off1 = SimulatedProvider(SimConfig(name="o1", offline=True))
            off2 = SimulatedProvider(SimConfig(name="o2", offline=True))
            runner, store = make_runner(db, [off1, off2], provider_attempts=1)
            tid = runner.submit("g", ["a", "b"])
            status = runner.run_task(tid)
            self.assertEqual(status, TASK_WAITING)
            t = store.get_task(tid)
            self.assertGreater(t.next_retry_at, time.time())
            self.assertIsNotNone(t.last_error)
            store.close()

    def test_restart_resumes_from_checkpoint(self):
        """Simulated crash: step 0 done, process 'restarts', resumes at step 1."""
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "t.db")

            # Phase 1: provider dies after step 0 via fatal on step-1 prompt.
            class DieOnSecond:
                name = "die-second"
                def __init__(self):
                    self.calls = 0
                def is_available(self):
                    return True
                def complete(self, prompt, *, timeout=30.0):
                    self.calls += 1
                    if "second" in prompt:
                        raise ProviderError("boom", kind="fatal")
                    return f"done:{prompt}"

            p1 = DieOnSecond()
            backup = SimulatedProvider(SimConfig(name="backup"))
            runner1, store1 = make_runner(db, [p1, backup], provider_attempts=1)
            tid = runner1.submit("g", ["first", "second", "third"])
            # 'second' fails on p1 but backup succeeds -> actually completes.
            # To force a mid-task stop, use only the dying provider:
            runner1b, store1b = make_runner(db, [p1], provider_attempts=1,
                                            max_step_attempts=1)
            tid2 = runner1b.submit("g2", ["first", "second"])
            self.assertEqual(runner1b.run_task(tid2), TASK_FAILED)

            # Phase 2: 'restart' — brand-new store + runner on same db file.
            p2 = SimulatedProvider(SimConfig(name="restarted"))
            runner2, store2 = make_runner(db, [p2])
            # Task tid (first run) should still be waiting/done; check resume
            # semantics on a fresh waiting task instead:
            off_then_on = SimulatedProvider(SimConfig(name="flaky-off"))
            # Simulate: create task, manually checkpoint step 0 as if a prior
            # process completed it, then verify resume skips it.
            tid3 = runner2.submit("resume-me", ["already-done", "remaining"])
            store2.mark_step_done(tid3, 0, "ghost", "checkpointed-output")
            self.assertEqual(runner2.run_task(tid3), TASK_DONE)
            cps = store2.task_result(tid3)
            self.assertEqual(cps[0]["provider"], "ghost")
            self.assertEqual(cps[0]["output"], "checkpointed-output")
            self.assertEqual(cps[1]["provider"], "restarted")
            # Provider only saw the remaining step.
            self.assertEqual(p2.config.calls, 1)
            store2.close()
            store1.close()
            store1b.close()

    def test_waiting_task_becomes_due_and_completes(self):
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "t.db")
            off = SimulatedProvider(SimConfig(name="off", offline=True))
            runner, store = make_runner(db, [off], provider_attempts=1)
            tid = runner.submit("g", ["x"])
            runner.run_task(tid)
            self.assertEqual(store.get_task(tid).status, TASK_WAITING)

            # Provider 'comes back' — same db, new runner (restart).
            off.config.offline = False
            runner2, store2 = make_runner(db, [off])
            # Force due now.
            store2._conn.execute(
                "UPDATE tasks SET next_retry_at = 0 WHERE id = ?", (tid,)
            )
            store2._conn.commit()
            due = store2.due_tasks()
            self.assertIn(tid, [t.id for t in due])
            self.assertEqual(runner2.run_task(tid), TASK_DONE)
            store2.close()
            store.close()


class TestBounds(unittest.TestCase):
    def test_attempts_bounded_then_failed(self):
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "t.db")
            dead = SimulatedProvider(SimConfig(name="dead", offline=True))
            runner, store = make_runner(
                db, [dead], provider_attempts=1, max_step_attempts=2,
                backoff=lambda a: 0.0,
            )
            tid = runner.submit("g", ["x"])
            runner.run_task(tid)          # attempt 1 -> waiting
            store._conn.execute(
                "UPDATE tasks SET next_retry_at = 0 WHERE id = ?", (tid,)
            )
            store._conn.commit()
            status = runner.run_task(tid) # attempt 2 >= max -> failed
            self.assertEqual(status, TASK_FAILED)
            self.assertEqual(store.get_task(tid).attempts, 2)
            # Terminal: further runs are no-ops.
            self.assertEqual(runner.run_task(tid), TASK_FAILED)
            store.close()

    def test_no_providers_fails_cleanly(self):
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "t.db")
            runner, store = make_runner(db, [])
            tid = runner.submit("g", ["x"])
            self.assertEqual(runner.run_task(tid), TASK_FAILED)
            store.close()


class TestLeases(unittest.TestCase):
    """Cross-process claim / fencing / crash-recovery tests.

    Two StateStore instances on one db file simulate two processes; SQLite
    serializes the claim UPDATE, which is the atomicity boundary.
    """

    def _two_stores(self, d):
        db = os.path.join(d, "lease.db")
        return StateStore(db), StateStore(db)

    def test_claim_is_exclusive_until_expiry(self):
        with tempfile.TemporaryDirectory() as d:
            s1, s2 = self._two_stores(d)
            t = s1.create_task("g", ["x"])
            e1 = s1.claim(t.id, "owner-A", lease_secs=60)
            self.assertIsNotNone(e1)
            # Second owner cannot claim while lease is live.
            self.assertIsNone(s2.claim(t.id, "owner-B", lease_secs=60))
            # Epoch did not advance for the rejected claim.
            self.assertEqual(s2.get_task(t.id).lease_epoch, e1)
            s1.close(); s2.close()

    def test_expired_lease_is_reclaimable_and_fences_stale_owner(self):
        with tempfile.TemporaryDirectory() as d:
            s1, s2 = self._two_stores(d)
            t = s1.create_task("g", ["x"])
            e1 = s1.claim(t.id, "owner-A", lease_secs=60)
            # Force expiry (simulates crash: owner never released).
            s1._conn.execute(
                "UPDATE tasks SET lease_expires_at = 0 WHERE id = ?",
                (t.id,),
            )
            s1._conn.commit()
            e2 = s2.claim(t.id, "owner-B", lease_secs=60)
            self.assertIsNotNone(e2)
            self.assertGreater(e2, e1)  # fencing epoch advanced
            # Stale owner A can no longer mutate anything.
            with self.assertRaises(LeaseLostError):
                s1.mark_step_done(t.id, 0, "p", "out",
                                  Fence(t.id, "owner-A", e1))
            with self.assertRaises(LeaseLostError):
                s1.set_done(t.id, Fence(t.id, "owner-A", e1))
            # Checkpoint was NOT written by the stale owner.
            self.assertEqual(s1.task_result(t.id), [])
            # New owner can.
            s2.mark_step_done(t.id, 0, "p", "out",
                              Fence(t.id, "owner-B", e2))
            self.assertEqual(len(s2.task_result(t.id)), 1)
            s1.close(); s2.close()

    def test_renew_rejects_stale_epoch(self):
        with tempfile.TemporaryDirectory() as d:
            s1, s2 = self._two_stores(d)
            t = s1.create_task("g", ["x"])
            e1 = s1.claim(t.id, "A", lease_secs=60)
            s1._conn.execute(
                "UPDATE tasks SET lease_expires_at = 0 WHERE id = ?", (t.id,))
            s1._conn.commit()
            e2 = s2.claim(t.id, "B", lease_secs=60)
            # A's renewal attempt with old epoch must fail.
            self.assertFalse(
                s1.renew_lease(t.id, "A", e1, 60)
            )
            self.assertTrue(s2.renew_lease(t.id, "B", e2, 60))
            s1.close(); s2.close()

    def test_runner_contention_second_runner_gets_contended(self):
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "c.db")
            store_a, store_b = StateStore(db), StateStore(db)
            reg = ProviderRegistry()
            reg.register(SimulatedProvider(SimConfig(name="p")))
            ra = TaskRunner(store_a, reg, owner="runner-A")
            rb = TaskRunner(store_b, reg, owner="runner-B")
            tid = ra.submit("g", ["x"])
            # A claims via run_task; B racing gets CONTENDED only if A's
            # lease still held — but run_task completes fast. Instead test
            # claim-level contention directly:
            e = store_a.claim(tid, "runner-A", lease_secs=60)
            self.assertIsNotNone(e)
            # B's runner must not be able to claim the same task.
            self.assertIsNone(store_b.claim(tid, "runner-B", lease_secs=60))
            store_a.release_lease(tid, "runner-A", e)
            # Now B can claim.
            self.assertIsNotNone(store_b.claim(tid, "runner-B", lease_secs=60))
            store_a.close(); store_b.close()

    def test_crash_mid_task_recovers_under_new_owner(self):
        """Owner A checkpoints step 0 then 'crashes' (lease expires).
        Owner B claims and resumes at step 1 — step 0 not re-run."""
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "crash.db")
            store_a = StateStore(db)
            reg_a = ProviderRegistry()
            pa = SimulatedProvider(SimConfig(name="provA"))
            reg_a.register(pa)
            ra = TaskRunner(store_a, reg_a, owner="A",
                            config=RunnerConfig(lease_secs=60))
            tid = ra.submit("g", ["first", "second"])

            # Simulate A finishing step 0 then dying before step 1.
            e = store_a.claim(tid, "A", lease_secs=60)
            store_a.mark_running(tid, Fence(tid, "A", e))
            store_a.mark_step_done(tid, 0, "provA", "checkpoint-0",
                                   Fence(tid, "A", e))
            # A dies: expire its lease without releasing.
            store_a._conn.execute(
                "UPDATE tasks SET lease_expires_at = 0 WHERE id = ?", (tid,))
            store_a._conn.commit()
            store_a.close()  # process gone

            # Owner B: fresh store + runner, same db file.
            store_b = StateStore(db)
            reg_b = ProviderRegistry()
            pb = SimulatedProvider(SimConfig(name="provB"))
            reg_b.register(pb)
            rb = TaskRunner(store_b, reg_b, owner="B")
            status = rb.run_task(tid)
            self.assertEqual(status, TASK_DONE)
            cps = store_b.task_result(tid)
            self.assertEqual(cps[0]["provider"], "provA")   # kept
            self.assertEqual(cps[0]["output"], "checkpoint-0")
            self.assertEqual(cps[1]["provider"], "provB")   # resumed step
            # provB only ever saw the second prompt.
            self.assertEqual(pb.config.calls, 1)
            store_b.close()

    def test_stale_runner_cannot_commit_after_takeover(self):
        """End-to-end: runner A mid-task loses lease; its fenced writes fail."""
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "stale.db")
            store_a, store_b = StateStore(db), StateStore(db)
            reg = ProviderRegistry()
            reg.register(SimulatedProvider(SimConfig(name="p")))
            ra = TaskRunner(store_a, reg, owner="A",
                            config=RunnerConfig(lease_secs=60))
            tid = ra.submit("g", ["s1", "s2"])

            # A claims, then B steals the lease after expiry.
            e_a = store_a.claim(tid, "A", lease_secs=60)
            store_a._conn.execute(
                "UPDATE tasks SET lease_expires_at = 0 WHERE id = ?", (tid,))
            store_a._conn.commit()
            e_b = store_b.claim(tid, "B", lease_secs=60)
            self.assertGreater(e_b, e_a)

            # A tries to checkpoint with its stale fence -> LeaseLostError,
            # and run_task-level path would return LEASE_LOST.
            with self.assertRaises(LeaseLostError):
                store_a.mark_step_done(tid, 0, "p", "stale-output",
                                       Fence(tid, "A", e_a))
            self.assertEqual(store_b.task_result(tid), [])
            store_a.close(); store_b.close()


class TestLeaseExpiry(unittest.TestCase):
    """Fencing must require an UNEXPIRED lease, not just owner+epoch.

    Deterministic: lease_expires_at is moved via SQL instead of sleeping.
    """

    def _expire(self, store, task_id):
        store._conn.execute(
            "UPDATE tasks SET lease_expires_at = ? WHERE id = ?",
            (time.time() - 1, task_id),
        )
        store._conn.commit()

    def test_expired_before_takeover_cannot_commit_or_partially_write(self):
        """The reported defect: fence matched but lease long dead.
        mark_step_done must fail AND roll back the steps-row update."""
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "exp.db")
            s = StateStore(db)
            t = s.create_task("g", ["x"])
            epoch = s.claim(t.id, "A", lease_secs=60)
            fence = Fence(t.id, "A", epoch)
            self._expire(s, t.id)
            with self.assertRaises(LeaseLostError):
                s.mark_step_done(t.id, 0, "p", "out", fence)
            # Nothing committed: no checkpoint, step still pending,
            # attempts untouched, task current_step unchanged.
            self.assertEqual(s.task_result(t.id), [])
            step = s.get_steps(t.id)[0]
            self.assertEqual(step["status"], "pending")
            self.assertEqual(step["attempts"], 0)
            self.assertEqual(s.get_task(t.id).current_step, 0)
            # Same for every other fenced mutation.
            for fn in (
                lambda: s.set_waiting(t.id, 0, "e", fence),
                lambda: s.set_failed(t.id, "e", fence),
                lambda: s.set_done(t.id, fence),
                lambda: s.bump_attempt(t.id, fence),
                lambda: s.mark_step_failed(t.id, 0, fence),
                lambda: s.mark_running(t.id, fence),
            ):
                with self.assertRaises(LeaseLostError):
                    fn()
            s.close()

    def test_expired_after_takeover_still_fenced(self):
        """Owner A's lease expires AND owner B claims; A's fence is dead
        on both epoch and expiry grounds."""
        with tempfile.TemporaryDirectory() as d:
            s1, s2 = StateStore(os.path.join(d, "x.db")), \
                     StateStore(os.path.join(d, "x.db"))
            t = s1.create_task("g", ["x"])
            e1 = s1.claim(t.id, "A", lease_secs=60)
            self._expire(s1, t.id)
            e2 = s2.claim(t.id, "B", lease_secs=60)
            self.assertGreater(e2, e1)
            with self.assertRaises(LeaseLostError):
                s1.mark_step_done(t.id, 0, "p", "stale",
                                  Fence(t.id, "A", e1))
            s1.close(); s2.close()

    def test_unexpired_lease_still_commits(self):
        with tempfile.TemporaryDirectory() as d:
            s = StateStore(os.path.join(d, "ok.db"))
            t = s.create_task("g", ["x"])
            e = s.claim(t.id, "A", lease_secs=3600)
            fence = Fence(t.id, "A", e)
            self.assertTrue(s.lease_valid(t.id, "A", e))
            s.mark_step_done(t.id, 0, "p", "out", fence)
            self.assertEqual(len(s.task_result(t.id)), 1)
            s.close()

    def test_slow_provider_result_after_expiry_cannot_commit(self):
        """Provider returns AFTER the lease lapsed: checkpoint must not
        land, runner reports lease_lost, provider is not called again."""
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "slow.db")
            store = StateStore(db)

            class ExpireDuringCall:
                name = "slowpoke"
                def __init__(self):
                    self.calls = 0
                def is_available(self):
                    return True
                def complete(self, prompt, *, timeout=30.0):
                    self.calls += 1
                    # Simulate a slow call: lease dies while provider runs.
                    store._conn.execute(
                        "UPDATE tasks SET lease_expires_at = ?"
                        " WHERE status = 'running'",
                        (time.time() - 1,),
                    )
                    store._conn.commit()
                    return "late-output"

            prov = ExpireDuringCall()
            reg = ProviderRegistry(); reg.register(prov)
            runner = TaskRunner(store, reg, owner="A",
                                config=RunnerConfig(
                                    provider_attempts=1,
                                    lease_secs=60,
                                ))
            tid = runner.submit("g", ["only"])
            status = runner.run_task(tid)
            self.assertEqual(status, "lease_lost")
            # Provider was called exactly once — no retries after loss.
            self.assertEqual(prov.calls, 1)
            # Late output did NOT commit.
            self.assertEqual(store.task_result(tid), [])
            step = store.get_steps(tid)[0]
            self.assertNotEqual(step["status"], "done")
            store.close()

    def test_lease_check_happens_before_each_provider_call(self):
        """Once lease_valid fails, remaining providers are not invoked."""
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "pre.db")
            store = StateStore(db)
            reg = ProviderRegistry()
            calls = []

            class KillLease:
                name = "killer"
                def is_available(self): return True
                def complete(self, prompt, *, timeout=30.0):
                    calls.append("killer")
                    store._conn.execute(
                        "UPDATE tasks SET lease_expires_at = ?"
                        " WHERE status = 'running'",
                        (time.time() - 1,),
                    )
                    store._conn.commit()
                    raise ProviderError("transient", kind="transient")

            class Bystander:
                name = "bystander"
                def is_available(self): return True
                def complete(self, prompt, *, timeout=30.0):
                    calls.append("bystander")
                    return "should-not-happen"

            reg.register(KillLease()); reg.register(Bystander())
            runner = TaskRunner(store, reg, owner="A",
                                config=RunnerConfig(
                                    provider_attempts=3,
                                    lease_secs=60,
                                ))
            tid = runner.submit("g", ["x"])
            status = runner.run_task(tid)
            self.assertEqual(status, "lease_lost")
            # killer tried once, then lease check stopped everything else.
            self.assertEqual(calls, ["killer"])
            store.close()

    def test_recovery_after_expiry_via_new_claim(self):
        """Expired lease -> new owner claims -> task completes; the dead
        owner's fence stays useless."""
        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "rec.db")
            s1 = StateStore(db)
            reg = ProviderRegistry()
            reg.register(SimulatedProvider(SimConfig(name="p")))
            ra = TaskRunner(s1, reg, owner="A")
            tid = ra.submit("g", ["s1", "s2"])
            e = s1.claim(tid, "A", lease_secs=60)
            s1.mark_running(tid, Fence(tid, "A", e))
            s1.mark_step_done(tid, 0, "p", "cp0", Fence(tid, "A", e))
            self._expire(s1, tid)
            s1.close()  # A 'dies'

            s2 = StateStore(db)
            rb = TaskRunner(s2, reg, owner="B")
            self.assertEqual(rb.run_task(tid), TASK_DONE)
            cps = s2.task_result(tid)
            self.assertEqual(cps[0]["provider"], "p")
            self.assertEqual(cps[1]["provider"], "p")
            s2.close()


class TestOllamaOptIn(unittest.TestCase):
    def test_not_registered_without_opt_in(self):
        os.environ.pop("AICONT_ENABLE_OLLAMA", None)
        from aicont.providers import default_registry
        reg = default_registry()
        self.assertTrue(all(not p.name.startswith("ollama") for p in reg.providers))

    def test_from_env_requires_flag(self):
        os.environ.pop("AICONT_ENABLE_OLLAMA", None)
        self.assertIsNone(OllamaProvider.from_env())
        os.environ["AICONT_ENABLE_OLLAMA"] = "1"
        try:
            p = OllamaProvider.from_env()
            self.assertIsNotNone(p)
            self.assertTrue(p.base_url.startswith("http://127.0.0.1"))
        finally:
            os.environ.pop("AICONT_ENABLE_OLLAMA", None)

    def test_is_available_never_raises(self):
        # Daemon may or may not be running; must return bool, not raise.
        p = OllamaProvider()
        self.assertIsInstance(p.is_available(), bool)


class TestOllamaUrlValidation(unittest.TestCase):
    """Fail-closed URL validation: literal http://127.0.0.1:<port> only."""

    GOOD = [
        "http://127.0.0.1:11434",
        "http://127.0.0.1:1",
        "http://127.0.0.1:65535",
        "  http://127.0.0.1:11434  ",
    ]
    BAD = [
        "https://127.0.0.1:11434",          # non-http scheme
        "http://localhost:11434",           # hostname, not literal IP
        "http://0.0.0.0:11434",             # wildcard, not loopback literal
        "http://[::1]:11434",               # IPv6 loopback
        "http://127.0.0.1",                 # missing port
        "http://127.0.0.1:",                # empty port
        "http://127.0.0.1:99999",           # port out of range
        "http://127.0.0.1:11434/api",       # path
        "http://127.0.0.1:11434/?x=1",      # query
        "http://127.0.0.1:11434/#frag",     # fragment
        "http://user:pw@127.0.0.1:11434",   # credentials
        "http://user@127.0.0.1:11434",      # username only
        "http://example.com:11434",         # remote host
        "http://127.0.0.2:11434",           # other 127.x — not literal .1
        "ftp://127.0.0.1:11434",            # other scheme
        "not-a-url",
        "",
    ]

    def test_good_urls_accepted_and_normalized(self):
        for u in self.GOOD:
            p = OllamaProvider(base_url=u)
            self.assertRegex(p.base_url, r"^http://127\.0\.0\.1:\d+$")

    def test_bad_urls_rejected_before_any_request(self):
        for u in self.BAD:
            with self.assertRaises(ValueError, msg=u):
                OllamaProvider(base_url=u)

    def test_env_url_is_validated_fail_closed(self):
        os.environ["AICONT_ENABLE_OLLAMA"] = "1"
        try:
            os.environ["AICONT_OLLAMA_URL"] = "http://example.com:11434"
            with self.assertRaises(ValueError):
                OllamaProvider.from_env()
            os.environ["AICONT_OLLAMA_URL"] = "http://127.0.0.1:11434"
            p = OllamaProvider.from_env()
            self.assertIsNotNone(p)
            self.assertEqual(p.base_url, "http://127.0.0.1:11434")
        finally:
            os.environ.pop("AICONT_ENABLE_OLLAMA", None)
            os.environ.pop("AICONT_OLLAMA_URL", None)


class _FakeResp:
    def __init__(self, code, body=b"{}"):
        self._code = code
        self._body = body
    def getcode(self):
        return self._code
    def read(self):
        return self._body
    def __enter__(self):
        return self
    def __exit__(self, *a):
        return False


class _FakeOpener:
    """Stands in for the real opener — records requests, returns canned
    responses. No socket is ever opened."""
    def __init__(self, resp=None, exc=None):
        self.resp = resp
        self.exc = exc
        self.requests = []
    def open(self, req, timeout=None):
        self.requests.append(req)
        if self.exc is not None:
            raise self.exc
        return self.resp


class TestOllamaTransportSafety(unittest.TestCase):
    """Prove proxies are disabled and redirects refused — no network."""

    def _provider(self):
        return OllamaProvider(base_url="http://127.0.0.1:11434",
                              model="m")

    def test_opener_has_no_proxies(self):
        # Either no ProxyHandler at all (direct connection) or one
        # explicitly emptied — never one carrying env-derived proxies.
        import urllib.request
        p = self._provider()
        for h in p._opener.handlers:
            if isinstance(h, urllib.request.ProxyHandler):
                self.assertEqual(h.proxies, {})
        # Redirect refusal handler must be installed.
        from aicont.providers import _NoRedirect
        self.assertTrue(
            any(isinstance(h, _NoRedirect) for h in p._opener.handlers)
        )

    def test_redirect_is_refused_not_followed(self):
        # Simulate a daemon answering 302 -> http://evil.example/.
        # _NoRedirect makes urllib raise HTTPError before any second request.
        p = self._provider()
        err = urllib.error.HTTPError(
            "http://127.0.0.1:11434/api/tags", 302, "Found",
            {"Location": "http://evil.example/"}, None,
        )
        p._opener = _FakeOpener(exc=err)
        self.assertFalse(p.is_available())
        # complete() must surface it as ProviderError, not follow.
        with self.assertRaises(ProviderError) as cm:
            p.complete("hi")
        self.assertEqual(cm.exception.kind, "offline")
        # Exactly one request was attempted — no redirect follow.
        self.assertEqual(len(p._opener.requests), 2)  # tags + generate
        for req in p._opener.requests:
            self.assertTrue(req.full_url.startswith("http://127.0.0.1:"))

    def test_requests_target_only_validated_base(self):
        p = self._provider()
        p._opener = _FakeOpener(resp=_FakeResp(200, b'{"response":"ok"}'))
        self.assertTrue(p.is_available())
        self.assertEqual(p.complete("hello"), "ok")
        urls = [r.full_url for r in p._opener.requests]
        self.assertEqual(urls[0], "http://127.0.0.1:11434/api/tags")
        self.assertEqual(urls[1], "http://127.0.0.1:11434/api/generate")


@unittest.skipUnless(
    os.environ.get("AICONT_ENABLE_OLLAMA") == "1",
    "set AICONT_ENABLE_OLLAMA=1 to run the live local-Ollama check",
)
class TestOllamaLive(unittest.TestCase):
    """Opt-in live check against 127.0.0.1 only. Requires the model to
    already be pulled locally — this test never pulls anything."""

    def test_real_adapter_handles_step(self):
        model = os.environ.get("AICONT_OLLAMA_MODEL", "qwen2.5-coder:1.5b")
        p = OllamaProvider(model=model)
        if not p.is_available():
            self.skipTest("ollama daemon not reachable on 127.0.0.1")
        # Confirm the exact model exists locally; do NOT pull.
        import json
        import urllib.request
        with urllib.request.urlopen(
            f"{p.base_url}/api/tags", timeout=3
        ) as resp:
            names = [m["name"] for m in json.loads(resp.read())["models"]]
        if model not in names:
            self.skipTest(f"model {model} not present locally: {names}")

        with tempfile.TemporaryDirectory() as d:
            db = os.path.join(d, "live.db")
            reg = ProviderRegistry()
            reg.register(p)  # ONLY the real adapter — no simulated fallback
            runner, store = make_runner(db, [])
            runner.registry = reg
            tid = runner.submit(
                "synthetic continuity check",
                ["Reply with exactly: PONG"],
            )
            status = runner.run_task(tid)
            self.assertEqual(status, TASK_DONE)
            cps = store.task_result(tid)
            self.assertEqual(len(cps), 1)
            # Prove the REAL adapter handled it, not a simulator.
            self.assertTrue(cps[0]["provider"].startswith("ollama:"))
            self.assertIn(model, cps[0]["provider"])
            self.assertTrue(cps[0]["output"].strip())
            store.close()


if __name__ == "__main__":
    unittest.main()
