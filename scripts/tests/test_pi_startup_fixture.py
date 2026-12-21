"""Synthetic controls for managed Pi extension discovery."""
import json
from pathlib import Path
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from pi_startup_fixture import Fixture


class ResourceDiscovery(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.fixture = Fixture.create(Path(temp.name))

    def observed(self, *events):
        items = []
        for event in events:
            if event in ("load", "ready"):
                items.append({"kind": event})
            else:
                items.append({"kind": "start", "reason": event,
                              "cwd": str(self.fixture.project), "prompt": str(self.fixture.literal)})
        self.fixture.observed.write_text("".join(json.dumps(item) + "\n" for item in items))
        return self.fixture.checks()["oneExtensionPerGeneration"]

    def test_each_generation_requires_its_own_load(self):
        self.assertTrue(self.observed("load", "startup", "load", "new", "load", "reload", "ready"))
        self.assertFalse(self.observed("load", "load", "startup", "new", "load", "reload"))
        self.assertFalse(self.observed("load", "startup", "load", "new", "load", "new"))
        self.assertFalse(self.observed("load", "startup", "load", "new", "load"))

    def test_duplicate_new_callback_fails_even_with_three_loads(self):
        self.assertFalse(self.observed("load", "startup", "load", "new", "new", "load", "reload"))
        self.assertEqual(self.fixture.lifecycle(), ["load", "startup", "load", "new", "new", "load", "reload"])
        self.assertFalse(self.observed("load", "private-value"))
        self.assertEqual(self.fixture.lifecycle(), ["load", "unknown"])

    def test_package_marker_is_independent_of_package_manager_execution(self):
        settings = json.loads((self.fixture.project / ".pi/settings.json").read_text())
        package = Path(settings["packages"][0])
        entry = json.loads((package / "package.json").read_text())["pi"]["extensions"][0]
        marker = self.fixture.root / "ambient-package-imported"
        self.assertIn(json.dumps(str(marker)), (package / entry).read_text())
        self.assertTrue(self.fixture.checks()["noLocalPackageImport"])
        marker.write_text("unexpected")
        checks = self.fixture.checks()
        self.assertFalse(checks["noLocalPackageImport"])
        self.assertTrue(checks["noPackageOrHelperCommand"])
