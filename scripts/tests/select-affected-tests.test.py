#!/usr/bin/env python3
"""Contract test for scripts/select-affected-tests.py against a fixture repository shaped like this one."""

from __future__ import annotations

import importlib.util
import json
import os
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from typing import Any
from unittest import mock

SCRIPT = Path(__file__).resolve().parents[1] / "select-affected-tests.py"
GIT_ENV_SPEC = importlib.util.spec_from_file_location("git_env", SCRIPT.parent / "lib" / "git_env.py")
if GIT_ENV_SPEC is None or GIT_ENV_SPEC.loader is None:
    raise RuntimeError("could not load scripts/lib/git_env.py")
GIT_ENV: Any = importlib.util.module_from_spec(GIT_ENV_SPEC)
GIT_ENV_SPEC.loader.exec_module(GIT_ENV)
ENV = GIT_ENV.fixture_env({key: value for key, value in os.environ.items() if not key.startswith("GIT_")})
SELECTOR_SPEC = importlib.util.spec_from_file_location("select_affected_tests", SCRIPT)
if SELECTOR_SPEC is None or SELECTOR_SPEC.loader is None:
    raise RuntimeError("could not load scripts/select-affected-tests.py")
SELECTOR: Any = importlib.util.module_from_spec(SELECTOR_SPEC)
# dataclasses resolves a class's module through sys.modules while the module executes (Python 3.14 and later).
sys.modules[SELECTOR_SPEC.name] = SELECTOR
SELECTOR_SPEC.loader.exec_module(SELECTOR)

APP = "XE-Local-AI-Engine.Client.Application/Services/Billing"
TESTS = "XE-Local-AI-Engine.Tests"
NS = "XE_Local_AI_Engine.Tests"
# A gate-history row's five lane counts with one failure, in Tests; Contracts skipped as the gate records it.
FULL_COUNTS = "Tests=1/1/0\tPersistence=1/0/0\tAgent=1/0/0\tCli=1/0/0\tContracts=skipped"


def source_with_test(namespace: str, body: str) -> str:
    return f"namespace {namespace};\n\npublic sealed class Fixture{abs(hash(body))}\n{{\n    [Test]\n    {body}\n}}\n"


BASE = {
    f"{APP}/IInvoiceCalculator.cs": "namespace App;\n\npublic interface IInvoiceCalculator\n{\n    int Total();\n}\n",
    f"{APP}/InvoiceCalculator.cs": (
        "namespace App;\n\npublic sealed class InvoiceCalculator : IInvoiceCalculator\n{\n"
        "    public InvoiceCalculator(IClock clock)\n    {\n    }\n\n"
        "    public int Total() => TaxRounding.Round(3);\n}\n"
    ),
    f"{APP}/IClock.cs": "namespace App;\n\npublic interface IClock\n{\n}\n",
    f"{APP}/TaxRounding.cs": (
        "namespace App;\n\n// a record of how the class rounds\ninternal static class TaxRounding\n{\n"
        "    private sealed record State(int X);\n\n    public static int Round(int x) => x;\n}\n"
    ),
    f"{APP}/invoice-template.txt": "Invoice\n",
    "XE-Local-AI-Engine.Client.Application/Composition/ApplicationModule.cs": (
        "namespace App;\n\npublic static class ApplicationModule\n{\n"
        "    public static void Register(IServiceCollection services) =>\n"
        "        services.AddSingleton<InvoiceCalculator>();\n}\n"
    ),
    "XE-Local-AI-Engine.Client/Endpoints/Invoices/V1/GetInvoiceEndpoint.cs": (
        "namespace Host;\n\npublic sealed class GetInvoiceEndpoint\n{\n"
        "    public GetInvoiceEndpoint(IInvoiceCalculator calculator)\n    {\n"
        "        Get(LocalApiRoutes.Invoices.ById);\n        InvoiceIdRules.Check();\n    }\n}\n"
    ),
    "XE-Local-AI-Engine.Client/Endpoints/Invoices/V1/InvoiceIdRules.cs": (
        "namespace Host;\n\ninternal static class InvoiceIdRules\n{\n    public static void Check()\n    {\n    }\n}\n"
    ),
    "XE-Local-AI-Engine.Client/Endpoints/Common/LocalApiRoutes.Invoices.cs": (
        "namespace Host;\n\npublic static partial class LocalApiRoutes\n{\n    public static class Invoices\n    {\n"
        '        public const string ById = "invoices/{id}";\n    }\n}\n'
    ),
    f"{TESTS}/Integration/EndToEndTests.cs": source_with_test(
        f"{NS}.Integration", 'public void Reads() { _ = $"/api/local/v1/invoices/{7}"; }'
    ),
    f"{TESTS}/Accounting/InvoiceCalculatorTests.cs": source_with_test(
        f"{NS}.Accounting", "public void Totals() { _ = new InvoiceCalculator(null!).Total(); }"
    ),
    f"{TESTS}/Endpoints/Invoices/InvoiceEndpointTests.cs": source_with_test(
        f"{NS}.Endpoints.Invoices", 'public void Get() { _ = "/api/local/v1/invoices"; }'
    ),
    f"{TESTS}/Unrelated/UnrelatedTests.cs": source_with_test(f"{NS}.Unrelated", "public void Nothing() { }"),
    f"{TESTS}/Wiki/WikiTests.cs": source_with_test(
        f"{NS}.Wiki", 'public void Reads() { _ = Path.Combine("docs", "wiki"); }'
    ),
    f"{TESTS}/Architecture/ConventionTests.cs": source_with_test(f"{NS}.Architecture", "public void Scans() { }"),
    "XE-Local-AI-Engine.Client.Persistence.Tests/Stores/StoreTests.cs": source_with_test(
        "XE_Local_AI_Engine.Client.Persistence.Tests.Stores", "public void Stores() { }"
    ),
    "docs/wiki/Home.md": "# Home\n",
    "website/index.md": "# Site\n",
    "scripts/known-flakes.txt": "# header|x|y\nFlaky|2026-12-01|note\n",
}


class SelectAffectedTestsTests(unittest.TestCase):
    def git(self, *args: str, repo: Path | None = None) -> str:
        return subprocess.run(
            ["git", "-C", str(repo or self.repo), *args], env=ENV, check=True, capture_output=True, text=True
        ).stdout

    def write(self, files: dict[str, str], commit: bool = True) -> None:
        for relative, text in files.items():
            path = self.repo / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text(text, encoding="utf-8")
        if commit:
            self.git("add", "-A")
            self.git("commit", "-q", "--allow-empty", "-m", "change")

    def setUp(self) -> None:
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.repo = self.root / "main"
        self.repo.mkdir()
        self.git("init", "-q", "-b", "develop")
        self.git("config", "user.email", "fixture@example.invalid")
        self.git("config", "user.name", "Contract Fixture")
        self.write(BASE)
        self.git("switch", "-q", "-c", "feature")

    def run_script(self, *args: str, repo: Path | None = None) -> subprocess.CompletedProcess[str]:
        return subprocess.run(
            [sys.executable, str(SCRIPT), "--repo", str(repo or self.repo), *args],
            env=ENV,
            capture_output=True,
            text=True,
            timeout=60,
            check=False,
        )

    def select(self) -> dict:
        result = self.run_script()
        self.assertEqual(0, result.returncode, result.stderr)
        return json.loads(result.stdout)

    def edit(self, relative: str, old: str, new: str, commit: bool = True) -> None:
        text = (self.repo / relative).read_text(encoding="utf-8")
        self.assertIn(old, text)
        self.write({relative: text.replace(old, new)}, commit=commit)

    def test_a_helper_change_selects_the_tests_of_its_caller_in_a_differently_named_namespace(self) -> None:
        self.edit(f"{APP}/TaxRounding.cs", "=> x;", "=> x + 1;")
        selection = self.select()
        self.assertEqual("selected", selection["mode"], selection["reasons"])
        self.assertIn(f"{NS}.Accounting", selection["namespaces"])
        self.assertIn(f"{NS}.Architecture", selection["namespaces"], "the source-scanning namespace is always in")
        self.assertNotIn(f"{NS}.Unrelated", selection["namespaces"])
        self.assertEqual([f"{APP}/TaxRounding.cs"], selection["files"])

    def test_a_private_nested_type_or_a_word_in_a_comment_reaches_no_other_file(self) -> None:
        # TaxRounding declares the private record State and its comment says "record of": neither is a name another
        # file can reference, so the selection must not grow by every file that says State or of.
        self.write(
            {f"{TESTS}/Other/StateTests.cs": source_with_test(f"{NS}.Other", "public void State() { _ = 1 is of; }")}
        )
        self.git("switch", "-q", "develop")
        self.git("merge", "-q", "feature")
        self.git("switch", "-q", "feature")
        self.edit(f"{APP}/TaxRounding.cs", "=> x;", "=> x + 1;")
        self.assertNotIn(f"{NS}.Other", self.select()["namespaces"])

    def test_a_service_change_reaches_endpoint_tests_that_call_it_by_route(self) -> None:
        self.edit(f"{APP}/InvoiceCalculator.cs", "TaxRounding.Round(3)", "TaxRounding.Round(4)")
        selection = self.select()
        self.assertEqual("selected", selection["mode"], selection["reasons"])
        self.assertIn(f"{NS}.Endpoints.Invoices", selection["namespaces"])
        self.assertIn(f"{NS}.Accounting", selection["namespaces"])

    def test_an_endpoint_helper_change_selects_tests_that_address_its_route_from_any_namespace(self) -> None:
        # The Integration test names no type on the path: it reaches the endpoint by the route's literal path.
        self.edit("XE-Local-AI-Engine.Client/Endpoints/Invoices/V1/InvoiceIdRules.cs", "Check()", "Check(/*x*/)")
        selection = self.select()
        self.assertEqual("selected", selection["mode"], selection["reasons"])
        self.assertIn(f"{NS}.Integration", selection["namespaces"])
        self.assertNotIn(f"{NS}.Unrelated", selection["namespaces"])

    def test_a_constructor_of_a_di_composed_type_gaining_a_parameter_type_is_a_full_run(self) -> None:
        self.edit(f"{APP}/InvoiceCalculator.cs", "(IClock clock)", "(IClock clock, IInvoiceCalculator other)")
        selection = self.select()
        self.assertEqual("all", selection["mode"])
        self.assertTrue(any("InvoiceCalculator gained IInvoiceCalculator" in r for r in selection["reasons"]))

    def test_dropping_a_constructor_parameter_is_no_full_run(self) -> None:
        self.edit(f"{APP}/InvoiceCalculator.cs", "(IClock clock)", "()")
        self.assertEqual("selected", self.select()["mode"])

    def test_paths_the_mapping_cannot_narrow_force_a_full_run_naming_the_path(self) -> None:
        for path in (
            "Directory.Build.props",
            "Directory.Packages.props",
            "global.json",
            "XE-Local-AI-Engine.Client/XE-Local-AI-Engine.Client.csproj",
            "scripts/run-backend-tests.sh",
            ".github/workflows/build.yml",
            f"{TESTS}/Testing/AssertEx.cs",
            f"{TESTS}/Fixtures/TestServerWebAppFactory.cs",
            "XE-Local-AI-Engine.Client/Program.cs",
            "XE-Local-AI-Engine.Client.Application/DependencyInjection/Module.cs",
            "XE-Local-AI-Engine.Client.Persistence/Migrations/20260101_Add.cs",
            "XE-Local-AI-Engine.Client.Persistence/NodeDbContext.cs",
            "XE-Local-AI-Engine.Providers.Abstractions/IProvider.cs",
            "brand-new-area/file.txt",
            "unknown-root-file.cfg",
            "XE-Local-AI-Engine.Client.Application/Services/Billing/Empty.cs",
        ):
            with self.subTest(path=path):
                self.git("reset", "-q", "--hard", "develop")
                self.write({path: "// nothing declared here\n"})
                selection = self.select()
                self.assertEqual("all", selection["mode"])
                self.assertTrue(any(path in reason for reason in selection["reasons"]), selection["reasons"])

    def test_a_docs_change_selects_only_the_tests_that_read_docs(self) -> None:
        self.edit("docs/wiki/Home.md", "# Home", "# Start")
        selection = self.select()
        self.assertEqual("selected", selection["mode"], selection["reasons"])
        self.assertIn(f"{NS}.Wiki", selection["namespaces"])
        self.assertNotIn(f"{NS}.Accounting", selection["namespaces"])

    def test_a_data_file_in_a_project_folder_stands_in_for_the_code_of_its_folder(self) -> None:
        self.edit(f"{APP}/invoice-template.txt", "Invoice", "Bill")
        selection = self.select()
        self.assertEqual("selected", selection["mode"], selection["reasons"])
        self.assertIn(f"{NS}.Accounting", selection["namespaces"])

    def test_a_changed_test_file_selects_its_own_namespace(self) -> None:
        self.edit(f"{TESTS}/Unrelated/UnrelatedTests.cs", "Nothing()", "StillNothing()")
        self.assertIn(f"{NS}.Unrelated", self.select()["namespaces"])

    def test_staged_unstaged_and_untracked_changes_all_count(self) -> None:
        self.edit(f"{APP}/TaxRounding.cs", "=> x;", "=> x + 2;", commit=False)
        self.write({"website/new-page.md": "# New\n"}, commit=False)
        self.git("add", "website/new-page.md")
        self.write({"brand-new-area/untracked.txt": "x\n"}, commit=False)
        selection = self.select()
        self.assertEqual(
            sorted([f"{APP}/TaxRounding.cs", "website/new-page.md", "brand-new-area/untracked.txt"]),
            sorted(selection["files"]),
        )
        self.assertEqual("all", selection["mode"], "the untracked file in an unknown area forces a full run")

    def test_without_a_develop_ref_the_selection_is_all(self) -> None:
        self.git("branch", "-q", "-m", "develop", "trunk")
        selection = self.select()
        self.assertEqual("all", selection["mode"])
        self.assertIn("no merge-base with develop", selection["reasons"])

    def test_pre_then_post_from_a_linked_worktree_appends_one_line_to_the_main_checkout_log(self) -> None:
        worktree = self.root / "wt"
        self.git("worktree", "add", "-q", "-b", "wt-branch", str(worktree), "develop")
        text = (worktree / f"{APP}/TaxRounding.cs").read_text(encoding="utf-8")
        (worktree / f"{APP}/TaxRounding.cs").write_text(text.replace("=> x;", "=> -x;"), encoding="utf-8")
        state = self.root / "state.json"
        log = self.repo / ".tmp" / "selector-shadow.log"
        result = self.run_script("--pre", "--state", str(state), repo=worktree)
        self.assertEqual(0, result.returncode, result.stderr)
        frozen = json.loads(state.read_text(encoding="utf-8"))
        self.assertEqual(self.git("rev-parse", "develop").strip(), frozen["tip"])
        self.assertEqual([f"{APP}/TaxRounding.cs"], frozen["files"])
        self.assertTrue(frozen["timestamp"])
        for failed, covered, missed in (
            ("Totals", "yes", "-"),
            ("Totals,Nothing", "no", "Nothing"),
            ("NoSuchTest", "unknown", "-"),
            ("-", "n/a", "-"),
        ):
            result = self.run_script(
                "--post", "--state", str(state), "--failed", failed, "--gate-exit", "1", repo=worktree
            )
            self.assertEqual(0, result.returncode, result.stderr)
            fields = dict(f.split("=", 1) for f in log.read_text(encoding="utf-8").splitlines()[-1].split("\t")[3:])
            with self.subTest(failed=failed):
                self.assertEqual(covered, fields["covered"])
                self.assertEqual(missed, fields["missed"])
                self.assertEqual("1", fields["gate-exit"])
                self.assertEqual("selected", fields["mode"])
        self.assertEqual(4, len(log.read_text(encoding="utf-8").splitlines()))
        self.assertFalse((worktree / ".tmp" / "selector-shadow.log").exists())

    def test_post_marks_a_missed_known_flake(self) -> None:
        self.write({f"{TESTS}/Unrelated/FlakyTests.cs": source_with_test(f"{NS}.Unrelated", "public void Flaky() { }")})
        self.git("switch", "-q", "develop")
        self.git("merge", "-q", "feature")
        self.git("switch", "-q", "feature")
        state = self.root / "state.json"
        self.assertEqual(0, self.run_script("--pre", "--state", str(state)).returncode)
        self.run_script("--post", "--state", str(state), "--failed", "Flaky", "--gate-exit", "1")
        line = (self.repo / ".tmp" / "selector-shadow.log").read_text(encoding="utf-8").splitlines()[-1]
        self.assertIn("\tmissed=Flaky\t", line)
        self.assertIn("\tflakes=Flaky\t", line)

    def test_the_hook_modes_exit_zero_on_their_own_errors_and_write_nothing(self) -> None:
        missing = self.root / "absent" / "state.json"
        for args in (
            ("--post", "--state", str(missing), "--failed", "-", "--gate-exit", "0"),
            ("--pre", "--state", str(missing)),
            ("--pre",),
            ("--pre", "--state", str(missing), "--no-such-flag"),
        ):
            with self.subTest(args=args):
                result = self.run_script(*args)
                self.assertEqual(0, result.returncode)
                self.assertTrue(result.stderr.strip())
        self.assertFalse((self.repo / ".tmp").exists())

    def test_a_host_startup_partial_forces_a_full_run(self) -> None:
        for path in ("XE-Local-AI-Engine.Client/Program.Host.cs", "XE-Local-AI-Engine.Client/Program.Startup.cs"):
            with self.subTest(path=path):
                self.git("reset", "-q", "--hard", "develop")
                self.write({path: "namespace Host;\n\npublic static partial class Program\n{\n}\n"})
                selection = self.select()
                self.assertEqual("all", selection["mode"], selection["reasons"])
                self.assertIn(f"startup composition: {path}", selection["reasons"])

    def test_a_path_only_full_run_never_reads_the_file(self) -> None:
        big = "publish/payload.bin"
        self.write({big: "x" * 4096})
        self.write({big: "y" * 4096}, commit=False)
        self.edit(f"{APP}/TaxRounding.cs", "=> x;", "=> x + 5;", commit=False)
        specs: list[str] = []
        opened: list[str] = []
        loaded: list[str] = []
        read_blobs, read_text = SELECTOR.read_blobs, Path.read_text
        load_sources, csproj_text = SELECTOR.load_sources, SELECTOR.csproj_text

        def spy_blobs(repo: Path, wanted: list[str]) -> dict:
            specs.extend(wanted)
            return read_blobs(repo, wanted)

        def spy_text(path: Path, *args: Any, **kwargs: Any) -> str:
            opened.append(path.as_posix())
            return read_text(path, *args, **kwargs)

        def spy_sources(repo: Path, rev: str | None) -> dict:
            loaded.append(f"sources@{rev}")
            return load_sources(repo, rev)

        def spy_csproj(repo: Path, rev: str | None) -> str:
            loaded.append(f"csproj@{rev}")
            return csproj_text(repo, rev)

        with (
            mock.patch.dict(os.environ, ENV, clear=True),
            mock.patch.object(SELECTOR, "read_blobs", spy_blobs),
            mock.patch.object(Path, "read_text", spy_text),
            mock.patch.object(SELECTOR, "load_sources", spy_sources),
            mock.patch.object(SELECTOR, "csproj_text", spy_csproj),
        ):
            for tip in (None, "HEAD"):
                selection = SELECTOR.compute(self.repo, tip)
                self.assertEqual("all", selection["mode"])
                self.assertIn(f"gate, release or CI scripts: {big}", selection["reasons"])
            self.assertEqual([], loaded, "a path-only full run built the source index or read project files")
            self.assertEqual([], specs, "a path-only full run fetched a blob")
            self.assertEqual([], opened, "a path-only full run opened a working copy")
            # Control: the same C# edit without the forcing path builds the index and reads the source.
            self.git("reset", "-q", "--hard", "develop")
            self.edit(f"{APP}/TaxRounding.cs", "=> x;", "=> x + 5;", commit=False)
            opened.clear()
            self.assertEqual("selected", SELECTOR.compute(self.repo, None)["mode"])
        self.assertEqual(["sources@None", "csproj@None"], loaded)
        self.assertTrue([p for p in opened if p.endswith(f"{APP}/TaxRounding.cs")], "a C# source is still read")

    def test_a_byte_order_mark_hides_no_namespace_from_selection_or_failure_attribution(self) -> None:
        # Visual Studio saves C# files with a UTF-8 BOM; it must not sit in front of the first "namespace".
        bom_ns = f"{NS}.Bom"
        bom_test = "\ufeff" + source_with_test(
            bom_ns, "public void Boms() { _ = new InvoiceCalculator(null!).Total(); }"
        )
        self.write({f"{TESTS}/Bom/BomTests.cs": bom_test})
        self.assertTrue((self.repo / TESTS / "Bom" / "BomTests.cs").read_bytes().startswith(b"\xef\xbb\xbf"))
        self.git("switch", "-q", "develop")
        self.git("merge", "-q", "feature")
        self.git("switch", "-q", "feature")
        self.edit(f"{APP}/TaxRounding.cs", "=> x;", "=> x + 6;")
        tip = self.git("rev-parse", "HEAD").strip()
        with mock.patch.dict(os.environ, ENV, clear=True):
            for rev in (None, tip):
                with self.subTest(rev=rev, part="prediction"):
                    selection = SELECTOR.compute(self.repo, rev)
                    self.assertEqual("selected", selection["mode"], selection["reasons"])
                    self.assertIn(bom_ns, selection["namespaces"], "the BOM-prefixed test file was not indexed")
                with self.subTest(rev=rev, part="attribution"):
                    self.assertEqual({TESTS: {bom_ns}}, SELECTOR.failing_namespaces(self.repo, "Boms", rev))

    def test_post_refuses_a_state_another_run_published(self) -> None:
        # Two gate runs share one state path; the second run's --pre fails, so the file still holds the first run's.
        state = self.root / "state.json"
        log = self.repo / ".tmp" / "selector-shadow.log"
        self.assertEqual(0, self.run_script("--pre", "--state", str(state), "--run-id", "run-1").returncode)
        failing = self.run_script("--pre", "--state", str(state), "--run-id", "run-2", repo=self.root / "absent")
        self.assertEqual(0, failing.returncode)
        self.assertTrue(failing.stderr.strip(), "the second --pre failed")
        self.assertEqual("run-1", json.loads(state.read_text(encoding="utf-8"))["run"])
        self.assertEqual(["state.json"], sorted(p.name for p in self.root.iterdir() if "state" in p.name))
        refused = self.run_script(
            "--post", "--state", str(state), "--run-id", "run-2", "--failed", "Totals", "--gate-exit", "1"
        )
        self.assertEqual(0, refused.returncode)
        self.assertIn("run-1", refused.stderr)
        self.assertFalse(log.exists(), "nothing is posted for a state this run did not publish")
        posted = self.run_script(
            "--post", "--state", str(state), "--run-id", "run-1", "--failed", "Totals", "--gate-exit", "1"
        )
        self.assertEqual(0, posted.returncode, posted.stderr)
        self.assertEqual(1, len(log.read_text(encoding="utf-8").splitlines()))

    def test_post_judges_coverage_on_every_failing_namespace_of_the_results_root(self) -> None:
        state = self.root / "state.json"
        self.edit(f"{APP}/TaxRounding.cs", "=> x;", "=> x - 1;")
        results = self.root / "results"
        # A retained results root still holds an earlier run's lane log: written before this run's --pre.
        (results / "Earlier").mkdir(parents=True)
        (results / "Earlier" / "gate.log").write_text(f"FAILED namespaces: {NS}.Wiki\n", encoding="utf-8")
        os.utime(results / "Earlier" / "gate.log", ns=(1, 1))
        self.assertEqual(0, self.run_script("--pre", "--state", str(state)).returncode)
        (results / TESTS).mkdir(parents=True)
        (results / TESTS / "gate.log").write_text(
            f"TOTAL: pass=1 fail=2 skip=0\nFAILED namespaces: {NS}.Accounting {NS}.Unrelated(exit=1)\n",
            encoding="utf-8",
        )
        log = self.repo / ".tmp" / "selector-shadow.log"
        for failed in ("Totals", "-"):
            result = self.run_script(
                "--post", "--state", str(state), "--results-root", str(results), "--failed", failed, "--gate-exit", "1"
            )
            self.assertEqual(0, result.returncode, result.stderr)
            fields = dict(f.split("=", 1) for f in log.read_text(encoding="utf-8").splitlines()[-1].split("\t")[3:])
            with self.subTest(failed=failed):
                self.assertEqual("no", fields["covered"], "Totals was selected, but Unrelated failed outside")
                self.assertEqual(f"{NS}.Unrelated", fields["missed-ns"])
                self.assertEqual(f"{NS}.Accounting,{NS}.Unrelated", fields["failed-ns"], "the stale log is skipped")
                self.assertEqual("1", fields["gate-exit"])
        # A TEST_GROUPS unit names no single namespace: it can be neither covered nor a miss.
        (results / TESTS / "gate.log").write_text(
            f"FAILED namespaces: {NS}.Accounting group3[Unrelated+4](exit=1)\n", encoding="utf-8"
        )
        result = self.run_script("--post", "--state", str(state), "--results-root", str(results), "--gate-exit", "1")
        self.assertEqual(0, result.returncode, result.stderr)
        fields = dict(f.split("=", 1) for f in log.read_text(encoding="utf-8").splitlines()[-1].split("\t")[3:])
        self.assertEqual(
            ("unknown", "group3[Unrelated+4]", "-"), (fields["covered"], fields["unplaced"], fields["missed-ns"])
        )
        # A state this run never published is refused: the fresh per-run path does not exist.
        lines = len(log.read_text(encoding="utf-8").splitlines())
        absent = self.run_script(
            "--post", "--state", str(self.root / "fresh.json"), "--results-root", str(results), "--gate-exit", "1"
        )
        self.assertEqual(0, absent.returncode)
        self.assertIn("fresh.json", absent.stderr)
        self.assertEqual(lines, len(log.read_text(encoding="utf-8").splitlines()), "nothing posted without a state")

    def test_post_never_credits_a_lane_whose_failure_names_are_incomplete(self) -> None:
        state = self.root / "state.json"
        self.edit(f"{APP}/TaxRounding.cs", "=> x;", "=> x + 1;")
        self.assertEqual(0, self.run_script("--pre", "--state", str(state)).returncode)
        log = self.repo / ".tmp" / "selector-shadow.log"
        for failed, incomplete, covered, missed in (
            ("Totals", "-", "yes", "-"),
            ("Totals", "Agent.Tests", "partial", "-"),
            ("Totals,Nothing", "Agent.Tests", "no", "Nothing"),
            ("-", "Agent.Tests,Cli.Tests", "partial", "-"),
        ):
            args = ("--failed", failed, "--incomplete", incomplete, "--gate-exit", "1")
            result = self.run_script("--post", "--state", str(state), *args)
            self.assertEqual(0, result.returncode, result.stderr)
            fields = dict(f.split("=", 1) for f in log.read_text(encoding="utf-8").splitlines()[-1].split("\t")[3:])
            with self.subTest(failed=failed, incomplete=incomplete):
                self.assertEqual("selected", fields["mode"])
                self.assertEqual(
                    (covered, missed, incomplete), (fields["covered"], fields["missed"], fields["incomplete"])
                )
        self.assertEqual(4, len(log.read_text(encoding="utf-8").splitlines()), result.stderr)

    def test_post_never_credits_a_void_or_interrupted_gate_exit(self) -> None:
        # Architecture and an unselected Agent test fail while another lane voids (75): only the selected name
        # reaches --failed, with no --incomplete. Signals, a lock miss or any other exit is no verdict either.
        log = self.repo / ".tmp" / "selector-shadow.log"
        for mode in ("selected", "all"):
            self.git("reset", "-q", "--hard", "develop")
            self.edit(f"{APP}/TaxRounding.cs", "=> x;", "=> x + 1;")
            if mode == "all":
                self.write({"scripts/run-backend-tests.sh": "# changed\n"})
            state = self.root / f"state-{mode}.json"
            self.assertEqual(0, self.run_script("--pre", "--state", str(state)).returncode)
            for gate_exit, covered in (
                ("1", "yes"),
                ("0", "yes"),
                ("75", "partial"),
                ("130", "partial"),
                ("143", "partial"),
                ("69", "partial"),
                ("2", "partial"),
            ):
                result = self.run_script(
                    "--post", "--state", str(state), "--failed", "architecture:Totals", "--gate-exit", gate_exit
                )
                self.assertEqual(0, result.returncode, result.stderr)
                fields = dict(f.split("=", 1) for f in log.read_text(encoding="utf-8").splitlines()[-1].split("\t")[3:])
                with self.subTest(mode=mode, gate_exit=gate_exit):
                    self.assertEqual(
                        (mode, covered, gate_exit), (fields["mode"], fields["covered"], fields["gate-exit"])
                    )

    def test_a_method_name_declared_in_two_namespaces_is_judged_by_the_namespace_that_failed(self) -> None:
        # Totals is declared in Accounting (selected for a TaxRounding change) and in Unrelated (not selected).
        self.write(
            {f"{TESTS}/Unrelated/TotalsTests.cs": source_with_test(f"{NS}.Unrelated", "public void Totals() { }")}
        )
        self.git("switch", "-q", "develop")
        self.git("merge", "-q", "feature")
        self.git("switch", "-q", "feature")
        self.edit(f"{APP}/TaxRounding.cs", "=> x;", "=> x - 2;")
        state = self.root / "state.json"
        self.assertEqual(0, self.run_script("--pre", "--state", str(state)).returncode)
        results = self.root / "results"
        (results / TESTS).mkdir(parents=True)
        log = self.repo / ".tmp" / "selector-shadow.log"
        for failed_ns, failed, covered, missed, unplaced in (
            (f"{NS}.Accounting", "Totals", "yes", "-", "-"),
            (f"{NS}.Unrelated", "Totals", "no", "Totals", "-"),
            (None, "Totals", "unknown", "-", "Totals"),
            (None, "Nothing", "no", "Nothing", "-"),
        ):
            args = ["--failed", failed, "--gate-exit", "1"]
            if failed_ns:
                (results / TESTS / "gate.log").write_text(f"FAILED namespaces: {failed_ns}\n", encoding="utf-8")
                args += ["--results-root", str(results)]
            result = self.run_script("--post", "--state", str(state), *args)
            self.assertEqual(0, result.returncode, result.stderr)
            fields = dict(f.split("=", 1) for f in log.read_text(encoding="utf-8").splitlines()[-1].split("\t")[3:])
            with self.subTest(failed_ns=failed_ns, failed=failed):
                self.assertEqual("selected", fields["mode"])
                self.assertEqual((covered, missed, unplaced), (fields["covered"], fields["missed"], fields["unplaced"]))

        tip = self.git("rev-parse", "HEAD").strip()
        history = self.root / "gate-history.log"
        for red, outcome in (
            ("Tests(exit=1),Tests/Accounting", "observable red, narrowed"),
            ("Tests(exit=1),Tests/Unrelated", "MISS"),
            ("Tests(exit=1)", "unplaced"),
        ):
            fields = ("T", "/wt", tip, FULL_COUNTS, "reason=tests", "failed=Totals", f"red={red}", "exit=1")
            history.write_text("\t".join(fields) + "\n", encoding="utf-8")
            report = self.run_script("--replay", "--log", str(history))
            self.assertEqual(0, report.returncode, report.stderr)
            with self.subTest(red=red):
                self.assertIn(f"| {outcome} |", report.stdout)

    def test_a_sibling_failure_is_never_credited_to_a_selected_batched_test_of_the_same_name(self) -> None:
        # Totals is declared in Accounting (selected for a TaxRounding change) and in the unselected Agent project.
        agent_ns = "XE_Local_AI_Engine.AI.Agent.Tests.Agents"
        self.write(
            {
                f"{TESTS}/Accounting/OtherTests.cs": source_with_test(f"{NS}.Accounting", "public void Other() { }"),
                "XE-Local-AI-Engine.AI.Agent.Tests/Agents/AgentTests.cs": source_with_test(
                    agent_ns, "public void Totals() { }"
                ),
            }
        )
        self.git("switch", "-q", "develop")
        self.git("merge", "-q", "feature")
        self.git("switch", "-q", "feature")
        self.edit(f"{APP}/TaxRounding.cs", "=> x;", "=> x - 3;")
        state = self.root / "state.json"
        self.assertEqual(0, self.run_script("--pre", "--state", str(state)).returncode)
        self.assertNotIn(agent_ns, json.loads(state.read_text(encoding="utf-8"))["namespaces"])
        results = self.root / "results"
        (results / TESTS).mkdir(parents=True)
        (results / TESTS / "gate.log").write_text(f"FAILED namespaces: {NS}.Accounting\n", encoding="utf-8")
        log = self.repo / ".tmp" / "selector-shadow.log"
        for failed, covered, missed, unplaced in (
            ("Tests:Totals", "yes", "-", "-"),
            ("AI.Agent.Tests:Totals", "no", "Totals", "-"),
            ("Tests:Totals,AI.Agent.Tests:Totals", "no", "Totals", "-"),
            ("architecture:Totals", "yes", "-", "-"),
            # A name without its lane (an older gate) may be the sibling's: never credited.
            ("Totals", "unknown", "-", "Totals"),
        ):
            args = ("--failed", failed, "--results-root", str(results), "--gate-exit", "1")
            result = self.run_script("--post", "--state", str(state), *args)
            self.assertEqual(0, result.returncode, result.stderr)
            fields = dict(f.split("=", 1) for f in log.read_text(encoding="utf-8").splitlines()[-1].split("\t")[3:])
            with self.subTest(failed=failed):
                self.assertEqual((covered, missed, unplaced), (fields["covered"], fields["missed"], fields["unplaced"]))

        tip = self.git("rev-parse", "HEAD").strip()
        history = self.root / "gate-history.log"
        for tests, agent, red, outcome in (
            # Agent recorded a failure, or cannot say it had none: the row does not tie Totals to a lane.
            ("1/1/0", "1/1/0", "AI.Agent.Tests(exit=1),Tests(exit=1),Tests/Accounting", "unplaced"),
            ("1/1/0", "1/0/0", "AI.Agent.Tests(hollow),Tests(exit=1),Tests/Accounting", "unplaced"),
            ("1/1/0", "?", "Tests(exit=1),Tests/Accounting", "unplaced"),
            # Agent recorded none: both failures are the batched lane's.
            ("1/2/0", "1/0/0", "Tests(exit=1),Tests/Accounting", "observable red, narrowed"),
        ):
            lanes = FULL_COUNTS.replace("Tests=1/1/0", f"Tests={tests}").replace("Agent=1/0/0", f"Agent={agent}")
            fields = ("T", "/wt", tip, lanes, "reason=tests", "failed=Other,Totals", f"red={red}", "exit=1")
            history.write_text("\t".join(fields) + "\n", encoding="utf-8")
            report = self.run_script("--replay", "--log", str(history))
            self.assertEqual(0, report.returncode, report.stderr)
            with self.subTest(agent=agent, red=red):
                self.assertIn(f"| {outcome} |", report.stdout)

    def test_replay_reports_each_outcome_separately_and_never_a_rate_over_zero(self) -> None:
        tip = self.git("rev-parse", "develop").strip()
        log = self.root / "gate-history.log"

        def row(sha: str, failed: str, counts: str = FULL_COUNTS) -> str:
            return "\t".join(("T", "/wt", sha, counts, "scope=full", "reason=tests", f"failed={failed}", "exit=1"))

        log.write_text(row(tip + "+dirty", "Totals") + "\n", encoding="utf-8")
        report = self.run_script("--replay", "--log", str(log))
        self.assertEqual(0, report.returncode, report.stderr)
        self.assertIn("Complete runs (clean tip, reachable SHA): 0", report.stdout)
        self.assertIn("unmeasured (zero denominator)", report.stdout)
        self.assertIn("1 uncommitted state", report.stdout)

        self.edit(f"{APP}/TaxRounding.cs", "=> x;", "=> x * 3;")
        feature = self.git("rev-parse", "HEAD").strip()
        lines = [
            row(feature, "Totals"),
            row(feature, "Nothing"),
            row(tip, "Nothing"),
            row("0" * 40, "Totals"),
            "\t".join(("T", "/wt", feature, "lane=frontend", "lane-exit=1")),
            row(feature, "-"),
            row(feature, "Totals", FULL_COUNTS.replace("Tests=1/1/0", "Tests=1/3/0")),
            row(feature, "Nothing", "Tests=1/4/0"),
        ]
        log.write_text("\n".join(lines) + "\n", encoding="utf-8")
        report = self.run_script("--replay", "--log", str(log)).stdout
        self.assertIn("Rows naming failing tests: 6", report)
        self.assertIn("Complete runs (clean tip, reachable SHA): 5", report)
        self.assertIn("Observable reds under a narrowed selection: 1/5", report)
        # The row counting three failures under one selected name cannot show where the other two were.
        self.assertIn("Partial evidence under a narrowed selection", report)
        self.assertIn("names fewer failures than it counts or cannot count them: 1/5", report)
        self.assertIn("not a known flake: 2/5", report, "a confirmed miss stays a miss on a partial row")
        self.assertIn("Misses on an empty diff (nothing changed, so no change can explain the red): 1/5", report)
        self.assertIn("1 unreachable SHA", report)

    def test_replay_never_credits_a_row_whose_sibling_counts_cannot_be_read(self) -> None:
        self.edit(f"{APP}/TaxRounding.cs", "=> x;", "=> x * 3;")
        feature = self.git("rev-parse", "HEAD").strip()
        log = self.root / "gate-history.log"

        def row(counts: str, red: str | None = "Tests(exit=1)") -> str:
            red_field = () if red is None else (f"red={red}",)
            return "\t".join(("T", "/wt", feature, counts, "reason=tests", "failed=Totals", *red_field, "exit=1"))

        log.write_text(
            "\n".join(
                (
                    row(FULL_COUNTS),
                    # One selected failure beside a sibling whose count is missing, unknown or unreadable.
                    row(FULL_COUNTS.replace("\tCli=1/0/0", "")),
                    row(FULL_COUNTS.replace("Cli=1/0/0", "Cli=?")),
                    row(FULL_COUNTS.replace("Cli=1/0/0", "Cli=1/0")),
                    # A sibling the row holds red with no failure counted: its failures were never counted.
                    row(FULL_COUNTS.replace("Cli=1/0/0", "Cli=0/0/0"), "Cli.Tests(exit=134),Tests(exit=1)"),
                    # A batched unit red for a reason, not a count: its failures are in no lane count.
                    row(FULL_COUNTS, "Tests(exit=1),Tests/Unrelated(result-unreadable)"),
                    # A row from before red= with a sibling that ran nothing: red, its failures never counted.
                    row(FULL_COUNTS.replace("Cli=1/0/0", "Cli=0/0/0"), None),
                )
            )
            + "\n",
            encoding="utf-8",
        )
        report = self.run_script("--replay", "--log", str(log))
        self.assertEqual(0, report.returncode, report.stderr)
        self.assertIn("Complete runs (clean tip, reachable SHA): 7", report.stdout)
        self.assertIn("Observable reds under a narrowed selection: 1/7", report.stdout)
        self.assertIn("names fewer failures than it counts or cannot count them: 6/7", report.stdout)

    def test_replay_never_credits_a_row_whose_unknown_fourth_lane_failed(self) -> None:
        self.edit(f"{APP}/TaxRounding.cs", "=> x;", "=> x * 3;")
        feature = self.git("rev-parse", "HEAD").strip()
        log = self.root / "gate-history.log"

        def row(extra: str, red: str) -> str:
            counts = FULL_COUNTS.replace("\tContracts=", f"\t{extra}\tContracts=")
            return "\t".join(("T", "/wt", feature, counts, "reason=tests", "failed=Totals", f"red={red}", "exit=1"))

        log.write_text(
            "\n".join(
                (
                    # A green fourth lane: the one named failure is every failure the row counts.
                    row("Extra=5/0/0", "Tests(exit=1)"),
                    # One named failure in Tests, one unnamed in a lane this script cannot place.
                    row("Extra=5/1/0", "Extra.Tests(exit=1),Tests(exit=1)"),
                    # The same lane red with no count at all.
                    row("Extra=", "Extra.Tests(no-result),Tests(exit=1)"),
                )
            )
            + "\n",
            encoding="utf-8",
        )
        report = self.run_script("--replay", "--log", str(log))
        self.assertEqual(0, report.returncode, report.stderr)
        self.assertIn("Complete runs (clean tip, reachable SHA): 3", report.stdout)
        self.assertIn("Observable reds under a narrowed selection: 1/3", report.stdout)
        self.assertIn("names fewer failures than it counts or cannot count them: 2/3", report.stdout)

    def test_replay_never_credits_a_void_or_interrupted_row(self) -> None:
        self.edit(f"{APP}/TaxRounding.cs", "=> x;", "=> x * 3;")
        feature = self.git("rev-parse", "HEAD").strip()
        log = self.root / "gate-history.log"
        rows = [
            "\t".join(("T", "/wt", feature, FULL_COUNTS, f"reason={reason}", "failed=Totals", f"exit={code}"))
            for reason, code in (("tests", 1), ("contaminated", 75), ("killed", 143), ("killed", 130))
        ]
        log.write_text("\n".join(rows) + "\n", encoding="utf-8")
        report = self.run_script("--replay", "--log", str(log))
        self.assertEqual(0, report.returncode, report.stderr)
        self.assertIn("Rows naming failing tests: 4", report.stdout)
        self.assertIn("Complete runs (clean tip, reachable SHA): 1", report.stdout)
        self.assertIn("Observable reds under a narrowed selection: 1/1", report.stdout)
        self.assertIn("3 void or interrupted exit", report.stdout)


if __name__ == "__main__":
    unittest.main()
