"""Developer shell must be opt-in and fail before invoking an incomplete toolchain."""
import os
from pathlib import Path
import sys
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import build


class EnvironmentTest(unittest.TestCase):
    def test_default_still_initializes_visual_studio(self):
        with patch.dict(os.environ, {"CASCADED_USE_DEV_SHELL": "0"}), \
                patch.object(build, "find_vs_path", return_value=Path("fake-vs")):
            self.assertIn("vcvars64.bat", "\n".join(build._msvc_setup()))

    def test_explicit_shell_preserves_existing_tools(self):
        with patch.dict(os.environ, {"CASCADED_USE_DEV_SHELL": "1", "INCLUDE": "i", "LIB": "l"}), \
                patch.object(build.shutil, "which", side_effect=lambda name: name):
            self.assertEqual(build._msvc_setup(), ["@echo off"])

    def test_incomplete_shell_fails(self):
        with patch.dict(os.environ, {"CASCADED_USE_DEV_SHELL": "1", "LIB": ""}), \
                patch.object(build.shutil, "which", side_effect=lambda name: None if name == "rc" else name):
            with self.assertRaisesRegex(RuntimeError, "rc.*LIB"):
                build._msvc_setup()


if __name__ == "__main__":
    unittest.main()
