"""Exercise the real deploy script in a temporary checkout with no network or database."""
import os
from pathlib import Path
import subprocess
import tempfile
import unittest


DEPLOY = Path(__file__).resolve().parents[1]
FAKES = r"""
git() {
    case "$1" in
        branch) echo feature/ff-access-branding ;;
        rev-parse) echo abc123 ;;
        status|fetch|merge|merge-base) return 0 ;;
        *) exit 90 ;;
    esac
}
docker() {
    echo "$*" >> calls
    case "$*" in
        *"ps -q"*) echo container ;;
        *Config.Image*) echo old-image ;;
        *revision*) echo abc123 ;;
        *RepoDigests*) echo image@sha256:123 ;;
        *State.Health*) echo healthy ;;
        *"pull "*) if [[ $scenario == pull ]]; then return 10; fi ;;
        *"run --rm"*) if [[ $scenario == restore || $scenario == restart || $scenario == migration ]]; then return 11; fi ;;
        *"up -d"*) if [[ $scenario == restart ]]; then return 12; fi ;;
        *"config --quiet"|*"stop portal api"|*" ps") return 0 ;;
        *) exit 91 ;;
    esac
}
export -f git docker
export scenario="$1"
exec bash deploy/deploy-vps.sh
"""


class DeploymentTests(unittest.TestCase):
    def deploy(self, scenario):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        root = Path(temp.name)
        scripts = root / "deploy"
        scripts.mkdir()
        for name, source in {
            "deploy-vps.sh": (DEPLOY / "deploy-vps.sh").read_text(encoding="utf-8"),
            "backup-postgres.sh": """#!/usr/bin/env bash
if [[ $scenario == backup ]]; then exit 13; fi
touch verified.dump
echo backup_path=verified.dump
""",
            "restore-postgres.sh": """#!/usr/bin/env bash
echo restore >> calls
[[ $scenario != restore ]]
""",
        }.items():
            path = scripts / name
            path.write_text(source, encoding="utf-8", newline="\n")
            path.chmod(0o700)
        result = subprocess.run(
            [os.environ.get("TEST_BASH", "bash"), "-c", FAKES, "test", scenario],
            cwd=root, capture_output=True, text=True, timeout=20,
            env={**os.environ, "CONDOTIFY_DEPLOY_HEALTH_TIMEOUT": "2"},
        )
        calls = (root / "calls").read_text()
        self.assertEqual((root / ".deploy/current.env").exists(), scenario == "success", result.stderr)
        return result, calls

    def test_missing_image_stops_before_downtime(self):
        result, calls = self.deploy("pull")
        self.assertEqual(result.returncode, 10)
        self.assertNotIn("stop portal", calls)
        self.assertIn("sha-abc123", result.stderr)

    def test_backup_failure_restarts_only_once_without_restoring(self):
        result, calls = self.deploy("backup")
        self.assertEqual(result.returncode, 13)
        self.assertNotIn("restore", calls)
        self.assertEqual(calls.count("up -d"), 1)

    def test_failed_restore_never_starts_writers(self):
        result, calls = self.deploy("restore")
        self.assertEqual(result.returncode, 11)
        self.assertIn("restore", calls)
        self.assertNotIn("up -d", calls)
        self.assertIn("rollback_status=restore_failed", result.stderr)

    def test_failed_restart_cannot_report_healthy(self):
        result, _ = self.deploy("restart")
        self.assertEqual(result.returncode, 11)
        self.assertNotIn("rollback_status=healthy", result.stderr)
        self.assertIn("rollback_status=restart_failed", result.stderr)

    def test_successful_rollback_restores_before_restart(self):
        result, calls = self.deploy("migration")
        self.assertEqual(result.returncode, 11)
        self.assertLess(calls.index("restore"), calls.index("up -d"))
        self.assertIn("rollback_status=healthy", result.stderr)

    def test_success_records_current_release(self):
        result, calls = self.deploy("success")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertNotIn("restore", calls)
        self.assertIn("deployment_commit=abc123", result.stdout)


if __name__ == "__main__":
    unittest.main()
