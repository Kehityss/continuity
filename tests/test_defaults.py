"""Default DB location, AICONT_DB/--db precedence, legacy-CWD notice,
cloud-sync warning, --quiet, and end-to-end default-path run.
Isolated temp dirs/env only; no real user paths touched.
"""

import contextlib
import io
import os
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))

from aicont import cli


def ns(db=None, quiet=False):
    return cli.argparse.Namespace(db=db, quiet=quiet)


class TempCwd:
    def __init__(self, testcase, d):
        self.path = Path(d)
        testcase.addCleanup(self._restore)

    def _restore(self):
        os.chdir(self._old)

    def __enter__(self):
        self._old = os.getcwd()
        os.chdir(self.path)
        return self.path

    def __exit__(self, *a):
        os.chdir(self._old)
        return False


class TestDefaultDbPath(unittest.TestCase):
    def test_windows_localappdata_default(self):
        with tempfile.TemporaryDirectory() as d:
            env = {"LOCALAPPDATA": d, "XDG_DATA_HOME": ""}
            env = {k: v for k, v in env.items() if v}
            with patch.dict(os.environ, env):
                os.environ.pop("AICONT_DB", None)
                os.environ.pop("OneDrive", None)
                os.environ.pop("OneDriveConsumer", None)
                os.environ.pop("OneDriveCommercial", None)
                with TempCwd(self, d) as cwd, \
                        contextlib.redirect_stderr(io.StringIO()):
                    path = cli.resolve_db(ns())
            self.assertEqual(path, Path(d) / "AI-Continuity" / "aicont.db")

    def test_posix_xdg_default(self):
        with tempfile.TemporaryDirectory() as d:
            with patch.dict(os.environ, {"XDG_DATA_HOME": d}):
                os.environ.pop("LOCALAPPDATA", None)
                os.environ.pop("AICONT_DB", None)
                for v in ("OneDrive", "OneDriveConsumer", "OneDriveCommercial"):
                    os.environ.pop(v, None)
                with TempCwd(self, d) as cwd, \
                        contextlib.redirect_stderr(io.StringIO()):
                    path = cli.resolve_db(ns())
            self.assertEqual(path, Path(d) / "AI-Continuity" / "aicont.db")

    def test_aicont_db_env_and_flag_precedence(self):
        with tempfile.TemporaryDirectory() as d:
            with patch.dict(os.environ, {"AICONT_DB": str(Path(d) / "env.db"),
                                         "LOCALAPPDATA": d}):
                os.environ.pop("OneDrive", None)
                os.environ.pop("OneDriveConsumer", None)
                os.environ.pop("OneDriveCommercial", None)
                with TempCwd(self, d) as cwd, \
                        contextlib.redirect_stderr(io.StringIO()):
                    self.assertEqual(cli.resolve_db(ns()),
                                     Path(d) / "env.db")
                    self.assertEqual(cli.resolve_db(ns(db=str(Path(d) / "flag.db"))),
                                     Path(d) / "flag.db")


class TestNotices(unittest.TestCase):
    def _env(self, d):
        return {"LOCALAPPDATA": d, "XDG_DATA_HOME": "",
                "AICONT_DB": ""}

    def test_legacy_cwd_db_notice_once(self):
        with tempfile.TemporaryDirectory() as d, \
                tempfile.TemporaryDirectory() as local:
            env = {k: v for k, v in self._env(local).items() if v}
            with patch.dict(os.environ, env):
                os.environ.pop("AICONT_DB", None)
                for v in ("OneDrive", "OneDriveConsumer", "OneDriveCommercial"):
                    os.environ.pop(v, None)
                with TempCwd(self, d) as cwd:
                    Path("aicont.db").write_bytes(b"x")
                    err = io.StringIO()
                    with contextlib.redirect_stderr(err):
                        path = cli.resolve_db(ns())
                    self.assertIn("aicont.db", err.getvalue())
                    self.assertIn("--db", err.getvalue())
                    # New default location used, legacy file untouched.
                    self.assertEqual(path, Path(local) / "AI-Continuity" / "aicont.db")
                    self.assertTrue(Path("aicont.db").exists())

    def test_no_notice_when_default_exists_or_no_legacy(self):
        with tempfile.TemporaryDirectory() as d, \
                tempfile.TemporaryDirectory() as local:
            env = {k: v for k, v in self._env(local).items() if v}
            with patch.dict(os.environ, env):
                os.environ.pop("AICONT_DB", None)
                for v in ("OneDrive", "OneDriveConsumer", "OneDriveCommercial"):
                    os.environ.pop(v, None)
                with TempCwd(self, d) as cwd:
                    err = io.StringIO()
                    with contextlib.redirect_stderr(err):
                        cli.resolve_db(ns())
                    self.assertEqual(err.getvalue(), "")
                    # Now create default file AND legacy file: no notice.
                    default = Path(local) / "AI-Continuity" / "aicont.db"
                    default.parent.mkdir(parents=True, exist_ok=True)
                    default.write_bytes(b"x")
                    Path("aicont.db").write_bytes(b"x")
                    err = io.StringIO()
                    with contextlib.redirect_stderr(err):
                        cli.resolve_db(ns())
                    self.assertEqual(err.getvalue(), "")


class TestCloudSyncWarning(unittest.TestCase):
    def test_onedrive_env_root_warns(self):
        with tempfile.TemporaryDirectory() as d:
            sync = Path(d) / "OneDriveRoot"
            sync.mkdir()
            db = sync / "aicont.db"
            with patch.dict(os.environ, {"OneDrive": str(sync)}):
                err = io.StringIO()
                with contextlib.redirect_stderr(err):
                    cli.resolve_db(ns(db=str(db)))
            self.assertIn("cloud-sync", err.getvalue())

    def test_path_substring_warns_without_env(self):
        with tempfile.TemporaryDirectory() as d:
            db = Path(d) / "My Dropbox" / "aicont.db"
            for v in ("OneDrive", "OneDriveConsumer", "OneDriveCommercial"):
                os.environ.pop(v, None)
            err = io.StringIO()
            with contextlib.redirect_stderr(err):
                cli.resolve_db(ns(db=str(db)))
            self.assertIn("cloud-sync", err.getvalue())

    def test_outside_roots_is_silent(self):
        with tempfile.TemporaryDirectory() as d:
            for v in ("OneDrive", "OneDriveConsumer", "OneDriveCommercial"):
                os.environ.pop(v, None)
            err = io.StringIO()
            with contextlib.redirect_stderr(err):
                cli.resolve_db(ns(db=str(Path(d) / "plain" / "aicont.db")))
            self.assertEqual(err.getvalue(), "")

    def test_quiet_suppresses_both(self):
        with tempfile.TemporaryDirectory() as d, \
                tempfile.TemporaryDirectory() as local:
            # OneDrive root == LOCALAPPDATA -> the default db path is
            # inside a cloud-sync root, so BOTH notices would fire.
            env = {"LOCALAPPDATA": local, "OneDrive": local}
            with patch.dict(os.environ, env):
                os.environ.pop("AICONT_DB", None)
                with TempCwd(self, d) as cwd:
                    Path("aicont.db").write_bytes(b"x")
                    # Sanity: without --quiet both notices appear.
                    err = io.StringIO()
                    with contextlib.redirect_stderr(err):
                        cli.resolve_db(ns())
                    self.assertIn("aicont.db", err.getvalue())
                    self.assertIn("cloud-sync", err.getvalue())
                    err = io.StringIO()
                    with contextlib.redirect_stderr(err):
                        cli.resolve_db(ns(quiet=True))
                    self.assertEqual(err.getvalue(), "")


class TestEndToEnd(unittest.TestCase):
    def test_submit_run_with_default_path(self):
        with tempfile.TemporaryDirectory() as d, \
                tempfile.TemporaryDirectory() as local, \
                tempfile.TemporaryDirectory() as cwd:
            env = {"LOCALAPPDATA": local}
            with patch.dict(os.environ, env):
                os.environ.pop("AICONT_DB", None)
                for v in ("OneDrive", "OneDriveConsumer", "OneDriveCommercial"):
                    os.environ.pop(v, None)
                with TempCwd(self, cwd):
                    rc1 = cli.main(["submit", "--goal", "g", "--step", "s"])
                    self.assertEqual(rc1, 0)
                    db = Path(local) / "AI-Continuity" / "aicont.db"
                    self.assertTrue(db.exists())
                    rc2 = cli.main(["run", "--once"])
                    self.assertEqual(rc2, 0)
                    rc3 = cli.main(["status"])
                    self.assertEqual(rc3, 0)
                    # Nothing written to the CWD.
                    self.assertFalse((Path(cwd) / "aicont.db").exists())


if __name__ == "__main__":
    unittest.main()
