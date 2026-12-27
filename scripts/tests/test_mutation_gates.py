"""Fail-closed tests for scripts/run-mutation-gates.sh. A fake dotnet replaces Stryker.

Run: python3 -m unittest discover -s scripts/tests -p 'test_*.py' -v
"""

from __future__ import annotations

import copy
import json
import os
import re
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
SOURCE = "class Probe\n{\n    // <rule>\n    bool Allowed => a && b;\n    // </rule>\n}\n"
MANIFEST = {"gates": [{"id": "probe", "group": "probes", "why": "Test gate.", "runs": [{
    "output": "probe", "project": "Probe", "tests": "Probe.Tests", "config": "stryker-config.json",
    "total": 2, "skip": ["Ignored", "CompileError"], "match": "lines",
    "targets": [{"file": "Probe.cs", "from": "// <rule>", "before": "// </rule>", "mutants": 2,
                 "named": [{"mutator": "Logical mutation", "replacement": "a || b"}]}]}]}]}
FAKE_DOTNET = """#!/usr/bin/env bash
while [[ "$1" != --output ]]; do shift; done
[[ -f "$FAKE_REPORT" ]] && mkdir -p "$2/reports" && cp "$FAKE_REPORT" "$2/reports/mutation-report.json"
exit "$FAKE_EXIT"
"""


def mutant(status: str = "Killed", replacement: str = "a || b", line: int = 4) -> dict:
    return {"id": "1", "mutatorName": "Logical mutation", "replacement": replacement, "status": status,
            "location": {"start": {"line": line, "column": 21}, "end": {"line": line, "column": 27}}}


class MutationGateTests(unittest.TestCase):
    def setUp(self) -> None:
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()
        for folder in ("scripts", "bin", "src/Probe", "src/Probe.Tests"):
            (self.root / folder).mkdir(parents=True)
        shutil.copy(ROOT / "scripts/run-mutation-gates.sh", self.root / "scripts")
        (self.root / "src/Probe.Tests/stryker-config.json").write_text("{}")
        (self.root / "src/Probe/Probe.cs").write_text(SOURCE)
        (self.root / "bin/dotnet").write_text(FAKE_DOTNET)
        (self.root / "bin/dotnet").chmod(0o755)

    def run_gate(self, *args: str, manifest: dict = MANIFEST, mutants: list | None = None, exit_code: int = 0):
        (self.root / "scripts/mutation-gates.json").write_text(json.dumps(manifest))
        report = self.root / "report.json"
        report.unlink(missing_ok=True)
        if mutants is not None:
            report.write_text(json.dumps({"files": {str(self.root / "src/Probe/Probe.cs"): {"source": SOURCE, "mutants": mutants}}}))
        env = {**os.environ, "PATH": f"{self.root}/bin:{os.environ['PATH']}", "FAKE_REPORT": str(report), "FAKE_EXIT": str(exit_code)}
        env.pop("GITHUB_STEP_SUMMARY", None)
        return subprocess.run([str(self.root / "scripts/run-mutation-gates.sh"), *(args or ("probe",))],
                              env=env, capture_output=True, text=True, check=False)

    def assert_fails(self, message: str, *args: str, **kwargs) -> None:
        result = self.run_gate(*args, **kwargs)
        self.assertNotEqual(0, result.returncode, result.stdout)
        self.assertIn(message, result.stderr)

    def changed(self, target: dict | None = None, **run) -> dict:
        manifest = copy.deepcopy(MANIFEST)
        manifest["gates"][0]["runs"][0]["targets"][0].update(target or {})
        manifest["gates"][0]["runs"][0].update(run)
        return manifest

    def test_all_expected_mutants_dead_passes(self) -> None:
        for args in (("probe",), ("--group", "probes")):
            result = self.run_gate(*args, mutants=[mutant(), mutant(replacement="b"), mutant("Ignored"), mutant("CompileError")])
            self.assertEqual(0, result.returncode, result.stderr)

    def test_report_that_breaks_a_rule_fails(self) -> None:
        self.assert_fails("report is missing")
        for status in ("Survived", "NoCoverage", "Timeout", "Ignored", "CompileError"):
            self.assert_fails("found 1 detected", mutants=[mutant(), mutant(status, "b")])
        self.assert_fails("found 1 detected", mutants=[mutant()])
        self.assert_fails("found 3 detected", mutants=[mutant(), mutant(), mutant()])
        self.assert_fails("found 3.", mutants=[mutant(), mutant(replacement="b"), mutant(line=1)])
        self.assert_fails("expected mutant did not run", mutants=[mutant(replacement="a"), mutant(replacement="b")])
        self.assert_fails("exit code 1", mutants=[mutant(), mutant(replacement="b")], exit_code=1)

    def test_report_of_an_earlier_run_does_not_pass(self) -> None:
        self.assertEqual(0, self.run_gate(mutants=[mutant(), mutant(replacement="b")]).returncode)
        self.assertEqual(0, self.run_gate("--verify-only", "probe").returncode)
        self.assert_fails("report is missing")
        self.assertEqual(0, self.run_gate(mutants=[mutant(), mutant(replacement="b")]).returncode)
        self.assert_fails("fresh mutation output", manifest=self.changed(freshOutput=True))

    def test_source_drift_fails(self) -> None:
        source = self.root / "src/Probe/Probe.cs"
        for text, message in ((SOURCE.replace("// </rule>", ""), "marker is missing"), (SOURCE + "// <rule>\n", "marker is duplicated")):
            source.write_text(text)
            self.assert_fails(message, "--dry-run", "probe")
            self.assert_fails(message, mutants=[mutant(), mutant(replacement="b")])

    def test_once_text_outside_the_search_limits_fails(self) -> None:
        source = self.root / "src/Probe/Probe.cs"
        limits = {"after": "// <rule>", "until": "// </rule>", "from": "a &&", "before": ";"}
        source.write_text(SOURCE + "// a && b\n")
        self.assertEqual(0, self.run_gate("--dry-run", "probe", manifest=self.changed(limits)).returncode)
        once = self.changed(limits | {"once": ["a && b"]})
        self.assert_fails("marker is duplicated", manifest=once, mutants=[mutant(), mutant(replacement="b")])
        source.write_text(SOURCE)
        self.assertEqual(0, self.run_gate(manifest=once, mutants=[mutant(), mutant(replacement="b")]).returncode)
        self.assert_fails("need a list of texts", manifest=self.changed({"once": "a && b"}))

    def test_unknown_names_and_bad_manifest_entries_fail(self) -> None:
        self.assert_fails("Unknown mutation gate", "other")
        self.assert_fails("Unknown CI group", "--group", "other")
        for manifest, message in (
                (self.changed(typo=1), "unknown fields ['typo']"),
                (self.changed({"mutants": 0}), "not a positive number"),
                (self.changed({"until": "x"}), "until needs after"),
                (self.changed(match="line"), "match is missing or unknown"),
                (self.changed(total="all"), "total is not valid"),
                (self.changed(total=3), "add up to 2, not 3"),
                (self.changed(targets=[]), "no targets")):
            self.assert_fails(message, manifest=manifest)

    def test_ci_matrix_has_each_manifest_group(self) -> None:
        workflow = (ROOT / ".github/workflows/pr_validation.yml").read_text(encoding="utf-8")
        job = workflow[workflow.index("\n  mutation-gates:"):]
        matrix = re.search(r"\n        group:\n((?:          - \S+\n)+)", job).group(1).split()[1::2]
        gates = json.loads((ROOT / "scripts/mutation-gates.json").read_text(encoding="utf-8"))["gates"]
        self.assertEqual(sorted(matrix), sorted({gate["group"] for gate in gates if gate["group"]}))

    def test_each_marker_in_the_manifest_resolves(self) -> None:
        result = subprocess.run([str(ROOT / "scripts/run-mutation-gates.sh"), "--dry-run"], capture_output=True, text=True, check=False)
        self.assertEqual(0, result.returncode, result.stderr)


if __name__ == "__main__":
    unittest.main()
