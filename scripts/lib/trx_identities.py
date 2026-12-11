#!/usr/bin/env python3
"""Read TRX results strictly and check a run's test IDs against a test host's unfiltered discovery.

The one reader of TRX results for scripts/run-backend-tests.sh, scripts/run-tests-memory-safe.sh and the
`build-and-test` job of .github/workflows/build-and-test.yml; each keeps its own aggregation.

Usage:
  trx_identities.py discovered DISCOVERY_JSON    prints the number of discovered test rows
  trx_identities.py tally REPORT [REPORT ...]    prints "<results> <distinct IDs> <passed> <failed> <skipped>"; the
      REPORTs all TRX or all TUnit sidecars
  trx_identities.py failed TRX [TRX ...]         prints the method name of every failed result, sorted, once each
  trx_identities.py check DISCOVERY_JSON REPORT [REPORT ...]
      each REPORT a TRX or a TUnit sidecar (*.tunit-report.json); prints "<TRX results> <discovered rows matched>
      <passed> <failed> <skipped>" (the TRX's counts), then OK or the mismatches on stderr: the sidecars hold each
      discovered ID exactly as often as discovery lists it and no other, the TRX hold as many results with distinct
      test IDs, both reports count the same passes, failures and skips, and none failed.

DISCOVERY_JSON is the test host's `--list-tests json` output; every row needs a non-empty `uid`.
A TRX must parse as a complete document rooted at TestRun, and every UnitTestResult needs a non-empty testId
that a TestDefinitions UnitTest with a TestMethod defines. Passed is a pass, NotExecuted a skip, and any other
outcome (Failed, Error, Timeout, Aborted, an unknown or missing one) a failure.
A sidecar is the JSON TUnit writes beside its HTML report: every groups[].tests[] entry needs a non-empty `id` and
a `status`; passed is a pass, skipped a skip, anything else a failure.

Identity: the TRX report's testId is a hash of the test node UID that the reporter does not document, so the TRX
cannot be joined to discovery. TUnit's sidecar carries the raw UID as each test's `id`: discovery's uid, byte for
byte. Display names cannot serve, as some embed values made at run time (a GUID in an exception message), nor can
className.name, which every data row of a method shares. The sidecar proves which tests ran; the TRX keeps the
outcome, definition and unique-ID checks. The two are separate reports of one run: a host that wrote only one of
them, or one that disagrees in its counts, is red.

Exit codes: 0 ok, 1 a mismatch, a failed result or an unreadable input, 2 usage error.
Stdlib only, no network, no subprocesses.
"""

from __future__ import annotations

import json
import sys
import xml.etree.ElementTree as ET
from collections import Counter
from dataclasses import dataclass
from pathlib import Path

TRX_NS = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
SHOWN = 20


@dataclass(frozen=True)
class Result:
    test_id: str
    method: str
    name: str
    outcome: str
    path: Path

    @property
    def failed(self) -> bool:
        return self.outcome not in ("Passed", "NotExecuted")


SIDECAR_SUFFIX = ".tunit-report.json"


@dataclass(frozen=True)
class Ran:
    test_id: str
    name: str
    status: str


def read_discovery(path: Path) -> tuple[Counter[str], dict[str, str]]:
    """The multiset of discovered UIDs, and "<namespace>.<type>.<display name>" per UID."""
    ids: Counter[str] = Counter()
    names: dict[str, str] = {}
    for test in json.loads(path.read_text(encoding="utf-8"))["tests"]:
        uid = test.get("uid")
        if not isinstance(uid, str) or not uid:
            raise ValueError(f"{path}: discovered row {test.get('displayName')!r} has no uid")
        ids[uid] += 1
        names[uid] = f"{test['type']['namespace']}.{test['type']['typeName']}.{test['displayName']}"
    if not ids:
        raise ValueError(f"{path}: discovery lists no test")
    return ids, names


def read_sidecar(path: Path) -> list[Ran]:
    ran = []
    for group in json.loads(path.read_text(encoding="utf-8"))["groups"]:
        for test in group["tests"]:
            test_id, status = test.get("id"), test.get("status")
            if not isinstance(test_id, str) or not test_id or not isinstance(status, str):
                raise ValueError(f"{path}: test {test.get('displayName')!r} has no id or status")
            ran.append(Ran(test_id, str(test.get("displayName")), status))
    return ran


def read_trx(path: Path) -> list[Result]:
    root = ET.parse(path).getroot()
    if root.tag != f"{{{TRX_NS['t']}}}TestRun":
        raise ValueError(f"{path}: not a TRX document (root {root.tag})")
    methods = {
        unit.get("id"): f"{method.get('className')}.{method.get('name')}"
        for unit in root.iterfind("./t:TestDefinitions/t:UnitTest", TRX_NS)
        if (method := unit.find("t:TestMethod", TRX_NS)) is not None
    }
    results = []
    for result in root.iterfind("./t:Results/t:UnitTestResult", TRX_NS):
        test_id, name = result.get("testId"), result.get("testName")
        if not test_id:
            raise ValueError(f"{path}: result {name!r} has no testId")
        if test_id not in methods:
            raise ValueError(f"{path}: result {name!r} (id {test_id}) has no test definition")
        results.append(Result(test_id, methods[test_id], name or "", result.get("outcome") or "", path))
    return results


def read_all(paths: list[str]) -> list[Result]:
    return [result for path in paths for result in read_trx(Path(path))]


def tally(results: list[Result]) -> tuple[int, int, int]:
    passed = sum(r.outcome == "Passed" for r in results)
    skipped = sum(r.outcome == "NotExecuted" for r in results)
    return passed, len(results) - passed - skipped, skipped


def ran_tally(ran: list[Ran]) -> tuple[int, int, int]:
    passed = sum(r.status == "passed" for r in ran)
    skipped = sum(r.status == "skipped" for r in ran)
    return passed, len(ran) - passed - skipped, skipped


def report(label: str, items: list[str]) -> None:
    print(f"ERROR: {len(items)} {label}:", file=sys.stderr)
    for item in items[:SHOWN]:
        print(f"  {item}", file=sys.stderr)
    if len(items) > SHOWN:
        print(f"  … and {len(items) - SHOWN} more", file=sys.stderr)


def check(discovery: Path, paths: list[str]) -> int:
    wanted, names = read_discovery(discovery)
    results = read_all([p for p in paths if not p.endswith(SIDECAR_SUFFIX)])
    ran = [r for p in paths if p.endswith(SIDECAR_SUFFIX) for r in read_sidecar(Path(p))]
    got = Counter(r.test_id for r in ran)
    trx_ids = Counter(r.test_id for r in results)
    counts = tally(results)
    ran_counts = ran_tally(ran)
    print(len(results), sum(n for i, n in wanted.items() if got[i] == n), *counts)
    problems = (
        (
            "discovered test row(s) without a result",
            sorted(names[i] for i, n in wanted.items() for _ in range(n - got[i])),
        ),
        (
            "result(s) of a test ID discovery does not list",
            sorted(f"{r.test_id} {r.name!r}" for r in ran if r.test_id not in wanted),
        ),
        (
            "discovered test row(s) with more than one result",
            sorted(f"{names[i]} ({n} results)" for i, n in got.items() if i in wanted and n > wanted[i]),
        ),
        ("TRX test ID(s) with more than one result", sorted(f"{i} ({n} results)" for i, n in trx_ids.items() if n > 1)),
        (
            "disagreement(s) between the TRX and the sidecars",
            [f"{len(results)} TRX result(s) against {len(ran)} sidecar result(s)"] * (len(results) != len(ran))
            + [f"TRX pass/fail/skip {'/'.join(map(str, counts))} against sidecar {'/'.join(map(str, ran_counts))}"]
            * (counts != ran_counts),
        ),
        (
            "failed result(s)",
            sorted(f"{r.method} {r.name!r} {r.outcome or '<no outcome>'}" for r in results if r.failed),
        ),
    )
    for label, items in problems:
        if items:
            report(label, items)
    if any(items for _, items in problems):
        return 1
    print(f"OK: {len(results)} result(s) in {len(paths)} report(s) match the {sum(wanted.values())} discovered rows.")
    return 0


def main(argv: list[str]) -> int:
    command, args = (argv[0], argv[1:]) if argv else ("", [])
    if command == "discovered" and len(args) != 1 or len(args) < {"check": 2}.get(command, 1):
        command = ""
    try:
        if command == "discovered":
            print(sum(read_discovery(Path(args[0]))[0].values()))
        elif command == "tally" and all(p.endswith(SIDECAR_SUFFIX) for p in args):
            ran = [r for p in args for r in read_sidecar(Path(p))]
            print(len(ran), len({r.test_id for r in ran}), *ran_tally(ran))
        elif command == "tally":
            results = read_all(args)
            print(len(results), len({r.test_id for r in results}), *tally(results))
        elif command == "failed":
            for name in sorted({r.method.rsplit(".", 1)[-1] for r in read_all(args) if r.failed}):
                print(name)
        elif command == "check":
            return check(Path(args[0]), args[1:])
        else:
            print(__doc__.split("\n\n")[2], file=sys.stderr)
            return 2
    except (OSError, ValueError, KeyError, TypeError, ET.ParseError) as error:
        print(f"ERROR: {error!r}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
