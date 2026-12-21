"""Keyless controls for the log checks. The real Pi matrix runs separately."""
import importlib.util
import json
from pathlib import Path
import sys
import tempfile
import unittest

SCRIPTS = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(SCRIPTS))
spec = importlib.util.spec_from_file_location("meters", SCRIPTS / "qualify-pi-meters.py")
meters = importlib.util.module_from_spec(spec)
spec.loader.exec_module(meters)


class MeterEvidence(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        directory = self.root / "app/profiles/alpha/agent/extensions"
        self.token = directory / "token-meter/sessions/root.jsonl"
        self.cache = directory / "cache-meter/turns.jsonl"
        usage = dict(model="alpha", provider="fixture", input=11, output=2, cacheRead=3, cacheWrite=4, turn=1)
        self.token_row = json.dumps(dict(usage, totalTokens=20)) + "\n"
        self.cache_row = json.dumps(dict(usage, config="alpha")) + "\n"
        meters.seed(self.token, self.token_row)
        meters.seed(self.cache, self.cache_row)

    def test_restart_preserves_prior_bytes(self):
        previous = {}
        meters.verify(self.root, "alpha", 1, previous)
        meters.seed(self.token, " " + self.token_row * 2)
        meters.seed(self.cache, self.cache_row * 2)
        with self.assertRaisesRegex(ValueError, "rewritten"):
            meters.verify(self.root, "alpha", 2, previous)
        meters.seed(self.token, self.token_row * 2)
        meters.verify(self.root, "alpha", 2, previous)

    def test_wrong_profile_duplicate_and_missing(self):
        for row in (self.cache_row.replace("alpha", "beta"), self.cache_row * 2, self.cache_row.rstrip()):
            with self.subTest(row=row), self.assertRaises(ValueError):
                meters.seed(self.cache, row)
                meters.verify(self.root, "alpha", 1, {})
        self.cache.unlink()
        with self.assertRaisesRegex(ValueError, "unexpected"):
            meters.verify(self.root, "alpha", 1, {})

    def test_disabled_profile_must_be_silent(self):
        meters.verify(self.root, "disabled", 1, {})
        meters.seed(self.root / "app/profiles/disabled/agent/extensions/extra.jsonl", self.token_row)
        with self.assertRaisesRegex(ValueError, "unexpected"):
            meters.verify(self.root, "disabled", 1, {})

    def test_hosted_restart_requires_both_real_session_ids(self):
        agent = self.root / "app/profiles/alpha/agent"
        first = self.token.with_name("first.jsonl")
        self.token.rename(first)
        previous = meters.verify_logs(agent, "alpha", {"first": 1}, {})
        counts = {"first": 1, "second": 1}
        meters.seed(self.cache, self.cache_row * 2)
        meters.seed(self.token, self.token_row)
        with self.assertRaisesRegex(ValueError, "unexpected"):
            meters.verify_logs(agent, "alpha", counts, previous)
        self.token.rename(first.with_name("second.jsonl"))
        meters.verify_logs(agent, "alpha", counts, previous)
        meters.seed(first, self.token_row * 2)
        with self.assertRaisesRegex(ValueError, "duplicated"):
            meters.verify_logs(agent, "alpha", counts, previous)
