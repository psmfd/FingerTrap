"""Exercise the installer with inert files, the current user and a private root."""

import hashlib
from pathlib import Path
import shlex
import stat
import subprocess
import tempfile
import unittest


INSTALLER = Path(__file__).resolve().parents[1] / "ci/install-softnet-helper.sh"


class SoftnetInstallTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.source = self.root / "source"
        self.source.write_bytes(b"expected fixture")
        self.destination = self.root / "helpers"
        self.destination.mkdir()
        self.helper = self.destination / "softnet"
        self.helper.write_bytes(b"previous fixture")

    def install(self, *, change_source=False):
        # Keep the copy, digest, mode change and rename real. Substitute only
        # host paths, administrator identity and the macOS-only status display.
        script = INSTALLER.read_text()
        script = script.replace('test "$(id -u)" = 0', ":")
        script = script.replace("-o root -g wheel ", "")
        lines = []
        for line in script.splitlines():
            if line.startswith("source="):
                line = "source=" + shlex.quote(str(self.source))
            elif line.startswith("destination="):
                line = "destination=" + shlex.quote(str(self.destination))
            elif line.startswith("expected="):
                line = (
                    "expected=" + hashlib.sha256(self.source.read_bytes()).hexdigest()
                )
            elif line.startswith("stat -f "):
                continue
            elif (
                change_source
                and line.startswith("/usr/bin/install ")
                and '"$source"' in line
            ):
                lines.append('printf changed > "$source"')
            lines.append(line)
        script = "\n".join(lines)
        self.assertNotIn("/Library/", script)
        self.assertNotIn("/opt/homebrew/", script)
        return subprocess.run(
            ["/bin/bash", "-xc", script], cwd=self.root, capture_output=True, text=True
        )

    def test_changed_source_preserves_previous_helper(self):
        result = self.install(change_source=True)
        self.assertEqual(self.source.read_bytes(), b"changed")
        self.assertNotEqual(result.returncode, 0)
        self.assertNotIn("chmod 4755", result.stderr)
        self.assertEqual(self.helper.read_bytes(), b"previous fixture")
        self.assertEqual(list(self.destination.iterdir()), [self.helper])

    def test_verified_copy_replaces_helper_atomically(self):
        with self.helper.open("rb") as original:
            result = self.install()
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertEqual(original.read(), b"previous fixture")
        self.assertEqual(self.helper.read_bytes(), self.source.read_bytes())
        self.assertEqual(stat.S_IMODE(self.helper.stat().st_mode), 0o4755)
        self.assertEqual(list(self.destination.iterdir()), [self.helper])

    def test_existing_symlink_is_refused(self):
        self.helper.unlink()
        self.helper.symlink_to(self.source)
        self.assertNotEqual(self.install().returncode, 0)
        self.assertTrue(self.helper.is_symlink())
        self.assertEqual(self.source.read_bytes(), b"expected fixture")
