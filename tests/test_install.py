"""Exercises install.sh and install.ps1 against a throwaway config directory."""
import os
import pathlib
import re
import shutil
import subprocess
import sys
import tempfile
import unittest

ROOT = pathlib.Path(__file__).resolve().parent.parent
NAME = re.search(r"^name: *(\S+)", (ROOT / "SKILL.md").read_text(encoding="utf-8"), re.M).group(1)


def find_bash():
    if os.name != "nt":
        return shutil.which("bash")
    # System32\bash.exe is the WSL launcher, so look for Git Bash explicitly.
    git = shutil.which("git")
    for parent in pathlib.Path(git).resolve().parents if git else ():
        if (parent / "bin" / "bash.exe").is_file():
            return str(parent / "bin" / "bash.exe")
    return None


BASH = find_bash()
POWERSHELL = shutil.which("powershell") or shutil.which("pwsh")


class InstallerContract:
    """Both installers must behave the same way, so both run the same cases."""

    def run_installer(self, *options, project=None):
        raise NotImplementedError

    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.base = pathlib.Path(self.tmp.name).resolve()
        self.env = {**os.environ, "CLAUDE_CONFIG_DIR": str(self.base / "config")}
        self.dest = self.base / "config" / "skills" / NAME

    def tearDown(self):
        self.tmp.cleanup()

    def ok(self, *options, **kw):
        result = self.run_installer(*options, **kw)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        return result.stdout

    def refused(self, *options):
        result = self.run_installer(*options)
        self.assertEqual(result.returncode, 3, result.stdout + result.stderr)

    def backups(self):
        return list((self.base / "config" / "skill-backups" / NAME).glob("*"))

    def test_install_copies_payload_only(self):
        self.ok()
        self.assertTrue((self.dest / "SKILL.md").is_file())
        self.assertTrue((self.dest / "references" / "sources.md").is_file())
        for unwanted in ("README.md", "tests", "evals", ".github", "CHANGELOG.md"):
            self.assertFalse((self.dest / unwanted).exists(), unwanted)
        self.assertFalse(list((self.base / "config").glob(".skill-staging*")))
        self.assertIn("no local changes", self.ok("status"))

    def test_reinstall_and_uninstall(self):
        self.ok()
        self.ok()
        self.assertEqual(self.backups(), [])
        self.ok("uninstall")
        self.assertFalse(self.dest.exists())
        self.ok("uninstall")

    def test_local_changes_are_preserved(self):
        self.ok()
        with open(self.dest / "SKILL.md", "a", encoding="utf-8") as handle:
            handle.write("\nmy note\n")
        (self.dest / "mine.md").write_text("x", encoding="utf-8")
        self.refused()
        self.refused("uninstall")
        self.assertIn("my note", (self.dest / "SKILL.md").read_text(encoding="utf-8"))
        self.ok("force")
        self.assertNotIn("my note", (self.dest / "SKILL.md").read_text(encoding="utf-8"))
        self.assertEqual(len(self.backups()), 1)
        self.assertTrue((self.backups()[0] / "mine.md").is_file())

    def test_foreign_directory_is_not_touched(self):
        self.dest.mkdir(parents=True)
        (self.dest / "SKILL.md").write_text("someone else", encoding="utf-8")
        self.refused()
        self.refused("uninstall")
        self.assertEqual((self.dest / "SKILL.md").read_text(encoding="utf-8"), "someone else")

    def test_newer_version_is_not_downgraded(self):
        self.ok()
        marker = self.dest / ".skill-install"
        text = re.sub(r"^version=.*$", "version=99.0.0", marker.read_text(encoding="utf-8"), flags=re.M)
        marker.write_text(text, encoding="utf-8", newline="\n")
        self.refused()

    def test_dry_run_changes_nothing(self):
        self.ok("dry-run")
        self.assertFalse((self.base / "config").exists())

    def test_project_install(self):
        project = self.base / "my game"
        project.mkdir()
        self.ok(project=project)
        self.assertTrue((project / ".claude" / "skills" / NAME / "SKILL.md").is_file())
        self.assertFalse(self.dest.exists())


@unittest.skipUnless(BASH, "bash not found")
class BashInstaller(InstallerContract, unittest.TestCase):
    def run_installer(self, *options, project=None):
        cmd = [BASH, str(ROOT / "install.sh"), *("--" + o for o in options)]
        if project:
            cmd += ["--project", str(project)]
        return subprocess.run(cmd, env=self.env, capture_output=True, text=True)


@unittest.skipUnless(POWERSHELL, "PowerShell not found")
class PowerShellInstaller(InstallerContract, unittest.TestCase):
    FLAGS = {"status": "-Status", "uninstall": "-Uninstall", "force": "-Force", "dry-run": "-DryRun"}

    def run_installer(self, *options, project=None):
        cmd = [POWERSHELL, "-NoProfile", "-File", str(ROOT / "install.ps1"), *(self.FLAGS[o] for o in options)]
        if project:
            cmd += ["-Project", str(project)]
        return subprocess.run(cmd, env=self.env, capture_output=True, text=True)


if __name__ == "__main__":
    unittest.main(argv=[sys.argv[0], *sys.argv[1:]])
