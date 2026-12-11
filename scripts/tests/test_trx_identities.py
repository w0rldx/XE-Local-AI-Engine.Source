#!/usr/bin/env python3
"""Contract test for scripts/lib/trx_identities.py: the strict TRX reader and the ID-by-ID discovery check."""

from __future__ import annotations

import contextlib
import importlib.util
import io
import json
import sys
import tempfile
import unittest
from pathlib import Path
from typing import Any

LIB = Path(__file__).resolve().parents[1] / "lib"
SPEC = importlib.util.spec_from_file_location("trx_identities", LIB / "trx_identities.py")
if SPEC is None or SPEC.loader is None:
    raise RuntimeError("could not load scripts/lib/trx_identities.py")
CHECK: Any = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = CHECK
SPEC.loader.exec_module(CHECK)


def uid(ns: str, type_name: str, method: str, row: int) -> str:
    # TUnit's shape: discovery's uid and the sidecar's test id are the same string.
    return f"{ns}.{type_name}.1.1.{method}.1.1.{row}"


# (namespace, type, method, display name, row): two namespaces, one data-driven method with two rows.
ROWS = [
    ("Ns.A", "ATests", "Plain", "Plain", 0),
    ("Ns.A", "ATests", "Rows", "Rows(1)", 0),
    ("Ns.A", "ATests", "Rows", "Rows(2)", 1),
    ("Ns.B", "BTests", "Other", "Other", 0),
]
# A data row of Rows that discovery never listed: same method, same counts, an ID nobody expected.
UNSEEN = ("Ns.A", "ATests", "Rows", "Rows(3)", 2)


def trx(rows: list[tuple[str, str, str, str, int]], outcome: str = "Passed", test_id: str | None = None) -> str:
    # The TRX testId is the reporter's own GUID; only its uniqueness and its definition matter.
    ids = [test_id if test_id is not None else f"guid-{uid(n, t, m, r)}" for n, t, m, _, r in rows]
    units = "".join(
        f'<UnitTest name="{d}" id="{i}"><TestMethod className="{n}.{t}" name="{m}" /></UnitTest>'
        for i, (n, t, m, d, _) in zip(ids, rows, strict=True)
    )
    results = "".join(
        f'<UnitTestResult testId="{i}" testName="{d}" outcome="{outcome}" />'
        for i, (_, _, _, d, _) in zip(ids, rows, strict=True)
    )
    return (
        '<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">'
        f"<TestDefinitions>{units}</TestDefinitions><Results>{results}</Results></TestRun>"
    )


def sidecar(rows: list[tuple[str, str, str, str, int]], status: str = "passed", test_id: str | None = None) -> str:
    """A TUnit JSON sidecar (*.tunit-report.json): groups[].tests[] with id and status."""
    tests = [
        {"id": test_id if test_id is not None else uid(n, t, m, r), "displayName": d, "className": t, "status": status}
        for n, t, m, d, r in rows
    ]
    return json.dumps({"schemaVersion": "1", "groups": [{"namespace": "Ns", "className": "X", "tests": tests}]})


def unit(
    rows: list[tuple[str, str, str, str, int]], outcome: str = "Passed", status: str = "passed"
) -> tuple[str, str]:
    """One runner unit's two reports, in agreement unless told otherwise."""
    return trx(rows, outcome), sidecar(rows, status)


class TrxIdentitiesTests(unittest.TestCase):
    def setUp(self) -> None:
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.dir = Path(scratch.name)
        tests = [
            {"uid": uid(n, t, m, r), "displayName": d, "type": {"namespace": n, "typeName": t, "methodName": m}}
            for n, t, m, d, r in ROWS
        ]
        self.discovery = self.dir / "discovery.json"
        self.discovery.write_text(json.dumps({"schemaVersion": 1, "tests": tests}), encoding="utf-8")

    def write(self, *documents: str) -> list[str]:
        paths = []
        for index, text in enumerate(documents):
            suffix = ".trx" if text.startswith("<") else ".tunit-report.json"
            path = self.dir / f"unit{index}{suffix}"
            path.write_text(text, encoding="utf-8")
            paths.append(str(path))
        return paths

    def run_main(self, *argv: str) -> tuple[int, str, str]:
        out, err = io.StringIO(), io.StringIO()
        with contextlib.redirect_stderr(err), contextlib.redirect_stdout(out):
            code = CHECK.main(list(argv))
        return code, out.getvalue(), err.getvalue()

    def run_check(self, *documents: str) -> tuple[int, str, str]:
        return self.run_main("check", str(self.discovery), *self.write(*documents))

    def test_units_that_partition_discovery_pass(self) -> None:
        code, out, err = self.run_check(*unit(ROWS[:3]), *unit(ROWS[3:]))
        self.assertEqual((code, err), (0, ""))
        self.assertEqual(out.splitlines()[0], "4 4 4 0 0")

    def test_a_namespace_no_unit_ran_fails(self) -> None:
        code, out, err = self.run_check(*unit(ROWS[:3]))
        self.assertEqual(code, 1)
        self.assertEqual(out.splitlines()[0], "3 3 3 0 0")
        self.assertIn("1 discovered test row(s) without a result", err)
        self.assertIn("Ns.B.BTests.Other", err)

    def test_a_namespace_two_units_ran_fails(self) -> None:
        code, _, err = self.run_check(*unit(ROWS), trx(ROWS[3:]), sidecar(ROWS[3:]))
        self.assertEqual(code, 1)
        self.assertIn("1 discovered test row(s) with more than one result", err)
        self.assertIn("1 TRX test ID(s) with more than one result", err)

    def test_a_data_row_replaced_by_an_unseen_row_of_the_same_method_fails(self) -> None:
        code, out, err = self.run_check(*unit([*ROWS[:2], UNSEEN, ROWS[3]]))
        self.assertEqual(code, 1)
        self.assertEqual(out.splitlines()[0], "4 3 4 0 0")
        self.assertIn("Ns.A.ATests.Rows(2)", err)
        self.assertIn("1 result(s) of a test ID discovery does not list", err)
        self.assertIn("'Rows(3)'", err)

    def test_a_repeated_discovered_id_needs_as_many_results(self) -> None:
        # Discovery is a multiset: an ID listed twice is owed two results.
        tests = json.loads(self.discovery.read_text(encoding="utf-8"))["tests"]
        self.discovery.write_text(json.dumps({"tests": [*tests, tests[3]]}), encoding="utf-8")
        self.assertEqual(self.run_main("discovered", str(self.discovery))[1], "5\n")
        code, out, err = self.run_check(*unit(ROWS))
        self.assertEqual(code, 1)
        self.assertEqual(out.splitlines()[0], "4 3 4 0 0")
        self.assertIn("1 discovered test row(s) without a result", err)

    def test_a_unit_without_its_sidecar_fails(self) -> None:
        code, out, err = self.run_check(*unit(ROWS[:3]), trx(ROWS[3:]))
        self.assertEqual(code, 1)
        self.assertEqual(out.splitlines()[0], "4 3 4 0 0")
        self.assertIn("Ns.B.BTests.Other", err)
        self.assertIn("4 TRX result(s) against 3 sidecar result(s)", err)

    def test_a_sidecar_status_the_trx_passed_fails(self) -> None:
        for status in ("failed", "skipped", "timedOut", ""):
            code, out, err = self.run_check(*unit(ROWS[:3]), *unit(ROWS[3:], status=status))
            self.assertEqual(code, 1, status)
            self.assertEqual(out.splitlines()[0], "4 4 4 0 0", status)
            self.assertIn("TRX pass/fail/skip 4/0/0 against sidecar", err)

    def test_a_skip_in_both_reports_passes(self) -> None:
        code, out, err = self.run_check(*unit(ROWS[:3]), *unit(ROWS[3:], outcome="NotExecuted", status="skipped"))
        self.assertEqual((code, err), (0, ""))
        self.assertEqual(out.splitlines()[0], "4 4 3 0 1")

    def test_a_sidecar_test_without_an_id_or_groups_fails(self) -> None:
        for broken in (sidecar(ROWS[3:], test_id=""), '{"schemaVersion": "1"}', sidecar(ROWS[3:])[:-5]):
            code, _, err = self.run_check(*unit(ROWS[:3]), trx(ROWS[3:]), broken)
            self.assertEqual(code, 1, broken)
            self.assertIn("ERROR:", err)

    def test_a_result_without_an_id_fails_in_every_command(self) -> None:
        paths = self.write(trx(ROWS[:3]), trx(ROWS[3:], test_id=""))
        for command in (["check", str(self.discovery)], ["tally"], ["failed"]):
            code, _, err = self.run_main(*command, *paths)
            self.assertEqual(code, 1, command)
            self.assertIn("result 'Other' has no testId", err)

    def test_a_result_that_failed_where_the_summary_passed_fails_the_check(self) -> None:
        code, out, err = self.run_check(*unit(ROWS[:3]), *unit(ROWS[3:], outcome="Failed", status="failed"))
        self.assertEqual(code, 1)
        self.assertEqual(out.splitlines()[0], "4 4 3 1 0")
        self.assertIn("Ns.B.BTests.Other 'Other' Failed", err)

    def test_an_unknown_outcome_counts_as_failed(self) -> None:
        code, out, _ = self.run_main(
            "tally", *self.write(trx(ROWS[:1], outcome="Inconclusive"), trx(ROWS[1:2], outcome=""))
        )
        self.assertEqual((code, out), (0, "2 2 0 2 0\n"))

    def test_tally_reads_sidecars_and_counts_any_other_status_as_failed(self) -> None:
        paths = self.write(
            sidecar(ROWS[:2]), sidecar(ROWS[2:3], status="skipped"), sidecar(ROWS[3:], status="timedOut")
        )
        self.assertEqual(self.run_main("tally", *paths), (0, "4 4 2 1 1\n", ""))
        # One kind per call: a TRX among sidecars is read as a TRX and fails.
        self.assertEqual(self.run_main("tally", *paths, *self.write(trx(ROWS)))[0], 1)

    def test_failed_lists_every_failed_method_once(self) -> None:
        code, out, _ = self.run_main(
            "failed", *self.write(trx(ROWS[:1]), trx(ROWS[1:3], outcome="Failed"), trx(ROWS[3:], outcome="Error"))
        )
        self.assertEqual((code, out), (0, "Other\nRows\n"))

    def test_a_truncated_trx_fails(self) -> None:
        code, _, err = self.run_check(trx(ROWS)[:-20], sidecar(ROWS))
        self.assertEqual(code, 1)
        self.assertIn("ParseError", err)

    def test_a_result_without_a_definition_fails(self) -> None:
        document = trx(ROWS)
        code, _, err = self.run_check(
            document.replace(f'id="guid-{uid("Ns.B", "BTests", "Other", 0)}"', 'id="x"'), sidecar(ROWS)
        )
        self.assertEqual(code, 1)
        self.assertIn("'Other' (id", err)
        self.assertIn("has no test definition", err)

    def test_discovery_rows_need_a_uid(self) -> None:
        tests = json.loads(self.discovery.read_text(encoding="utf-8"))["tests"]
        for broken in ([{**tests[0], "uid": ""}], []):
            self.discovery.write_text(json.dumps({"tests": broken}), encoding="utf-8")
            code, _, err = self.run_main("discovered", str(self.discovery))
            self.assertEqual(code, 1)
            self.assertIn("ERROR:", err)

    def test_discovered_counts_the_rows(self) -> None:
        self.assertEqual(self.run_main("discovered", str(self.discovery)), (0, "4\n", ""))

    def test_missing_arguments_are_a_usage_error(self) -> None:
        for argv in ([], ["check", str(self.discovery)], ["tally"], ["discovered"], ["nonsense", "x"]):
            self.assertEqual(self.run_main(*argv)[0], 2, argv)


if __name__ == "__main__":
    unittest.main()
