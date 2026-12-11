#!/usr/bin/env python3
"""Shadow-mode affected-test selector: map a diff to the backend test namespaces it can fail, and log how it fared.

Usage:
  scripts/select-affected-tests.py [--repo <dir>]                      print the selection for the current diff as JSON
  scripts/select-affected-tests.py --repo <dir> --pre --state <file> [--run-id <id>]
  scripts/select-affected-tests.py --repo <dir> --post --state <file> [--run-id <id>] [--results-root <dir>]
                                   --failed <names|-> [--incomplete <lanes|->] --gate-exit <n>
  scripts/select-affected-tests.py --repo <dir> --replay [--log <gate-history.log>]

Shadow only: nothing reads the selection to skip a test, and the gate ignores this script's exit code.

The unit is one test namespace of a gate-run test project (XE-Local-AI-Engine.Tests, whose batched lane runs one
namespace per process, and the Client.Persistence, AI.Agent and Cli test projects); the universe is every namespace
of a file there that holds a [Test, as scripts/run-tests-memory-safe.sh enumerates it. The diff is the merge-base of
HEAD with develop (refs/heads/develop, else refs/remotes/origin/develop) against the working tree, untracked files
included. Each changed path either forces a full run ("ALL" with the reason) or adds namespaces:
  - Full run: shared MSBuild/SDK/package/analyzer files, project and solution files, scripts/, publish/, eng/,
    .github/, shared test infrastructure (Tests/Testing, Tests/Fixtures, Tests/Architecture, test-support projects,
    test project root files), DI composition and startup (the Client host's Program.cs, ConfigureServices.cs and
    their Program.*.cs partials, DependencyInjection/,
    *ServiceCollectionExtensions*, Client/Hosting, Client/Middleware, AppHost, ServiceDefaults), EF migrations and
    the DbContext, the wide fan-in AI.Contracts and Providers.Abstractions, a constructor of a type the DI
    composition names that gained a parameter type, and any path this script cannot place. These path rules are
    applied before any content is read; only the changed C# sources they leave are read (old and new side).
  - C# files: the declared type names (old and new side; private and file-local types excluded), the repo-declared
    base types and the extension method names seed a reverse reference closure over every product and test source
    (whole-word identifier match, CLOSURE_LEVELS steps, a followed name mentioned by more than FANOUT_CAP files is
    shared vocabulary and not followed); every test file the closure reaches contributes its namespace. A changed
    test file selects its own namespace.
    A product file under Endpoints/ or Hubs/ (changed or reached) also selects every namespace with its area as a
    segment and every test file that addresses one of its LocalApiRoutes routes, by constant or by the route's first
    path segment under api/local/v1, because endpoint tests reach code by route, not by type name.
  - Other files: test sources naming the file, or reading its top-level area, select their namespaces; inside a
    project, the C# files of the same folder stand in for it; a file nothing names and no folder holds is ALL.
  - Always selected: the namespaces whose tests scan repository sources (Architecture and the source guards).

--pre freezes the selection with the tip, the base, the changed files, a timestamp and the --run-id into the state
file, written to a temporary file and renamed into place only once the selection is computed, so a failed --pre
leaves the previous file as it was. --post refuses (stderr, exit 0, nothing appended) a missing state or one whose
run id is not its own --run-id, so the hook passes a fresh per-run --state path; it then appends one tab-separated
line to <main checkout>/.tmp/selector-shadow.log (the main checkout resolved through git rev-parse
--git-common-dir): time, worktree, tip, mode, selected/total, reasons, failed, covered (yes when every failing test's
and failing namespace's namespace was selected, no when one was not, unknown when a name cannot be placed, n/a when
nothing failed, partial when a narrowed selection is not a miss but --incomplete names a lane whose failures --failed
may not all name, or when --gate-exit is no 0/1 verdict (void, lock miss, signal; any selection) and it would be yes),
missed, unplaced, flakes (missed names listed in scripts/known-flakes.txt), failed-ns (every unit the
"FAILED namespaces:" lines of <results root>/*/gate.log name, the runner's own list, so not cut to three like --failed;
a lane log older than the state is a previous run's and skipped; a TEST_GROUPS group unit is unplaced under a narrowed
selection), missed-ns (failed namespaces outside the selection), incomplete (the --incomplete lanes), gate-exit. A
failing test (--failed takes <lane>:<name>, the gate lane as red= spells it or architecture, or a bare name) is placed
by the files that declare a method of its name, in its lane's test project only when it has one; its batched
declarations narrow to the failing namespaces (failed-ns, or a replayed row's red= Tests/ units) when those name one,
while a bare name keeps every sibling project's that may hold failures (all of them in --post; in --replay those whose
lane red= names or whose count does not show zero failures); a name still declared both inside and outside the
selection is unplaced, never a miss. --replay re-runs the selection over every
gate-history row whose failed= names tests, rebuilding the diff from the row's tip against its merge-base with today's
develop, and prints a markdown report; a +dirty/+moved tip, an unreachable SHA or an exit other than 0 or 1 is an
incomplete run, never a guess. A
row whose p/f/s counts hold more failures than failed= names, or that cannot count them (a lane count missing,
malformed, "?" or 0/0/0, zero on a lane red= names, a red= unit flagged with a reason such as Tests/Hosting(oom),
red= cut to "+<n>", or a lane this script does not know that red= names or whose count shows a failure), is partial
evidence when every named test was selected (the unnamed failures may lie outside the
selection); its misses are still misses.

Exit codes: 0 always for --pre and --post (errors go to stderr; the gate never reads the exit); 0 for --replay and
the plain mode after printing, 2 when they cannot run.
"""

from __future__ import annotations

import argparse
import importlib.util
import json
import os
import re
import subprocess
import sys
import time
from collections import defaultdict
from dataclasses import dataclass, field
from datetime import datetime
from pathlib import Path

SCRIPTS_DIR = Path(__file__).resolve().parent
# Variables that make git select another repository than --repo (scripts/lib/git_env.py).
_GIT_ENV_SPEC = importlib.util.spec_from_file_location("git_env", SCRIPTS_DIR / "lib" / "git_env.py")
if _GIT_ENV_SPEC is None or _GIT_ENV_SPEC.loader is None:
    raise ImportError("scripts/lib/git_env.py")
_GIT_ENV = importlib.util.module_from_spec(_GIT_ENV_SPEC)
_GIT_ENV_SPEC.loader.exec_module(_GIT_ENV)
GATE_TEST_PROJECTS = (
    "XE-Local-AI-Engine.Tests",
    "XE-Local-AI-Engine.Client.Persistence.Tests",
    "XE-Local-AI-Engine.AI.Agent.Tests",
    "XE-Local-AI-Engine.Cli.Tests",
)
# Closure depth over the reference graph. Past the changed file's own names, a declared name that more than
# FANOUT_CAP files mention is not followed: such names are shared vocabulary (Options, Entry), not callers.
CLOSURE_LEVELS = 3
FANOUT_CAP = 100

FULL_RUN_RULES = [
    (re.compile(p), reason)
    for p, reason in (
        (r"(^|/)Directory\.[^/]+$", "shared MSBuild props/targets"),
        (r"\.(csproj|props|targets|slnx|sln)$", "project, solution or MSBuild file"),
        (r"(^|/)(global\.json|nuget\.config|dotnet-tools\.json|packages\.lock\.json)$", "SDK or package config"),
        (r"(^|/)(\.editorconfig|\.globalconfig|BannedSymbols\.txt)$", "analyzer config"),
        (r"^\.gitattributes$", "checkout attributes"),
        (r"^(scripts|publish|eng|\.github)/", "gate, release or CI scripts"),
        (r"^XE-Local-AI-Engine\.Tests/(Testing|Fixtures|Architecture)/", "shared test infrastructure"),
        (r"^XE-Local-AI-Engine\.(Client\.Testing|Testing\.[^/]+)/", "shared test infrastructure"),
        (r"^XE-Local-AI-Engine\.[^/]*Tests/[^/]+$", "test project root file"),
        (r"^XE-Local-AI-Engine\.Client/(Program|ConfigureServices)(\.[^/]+)?\.cs$", "startup composition"),
        (r"/DependencyInjection/|ServiceCollectionExtensions[^/]*\.cs$", "DI composition"),
        (r"^XE-Local-AI-Engine\.Client/(Hosting|Middleware)/", "host startup or request pipeline"),
        (r"^XE-Local-AI-Engine\.(AppHost|ServiceDefaults)/", "host startup"),
        (r"/Migrations/", "EF migrations"),
        (r"^XE-Local-AI-Engine\.Client\.Persistence/.*DbContext[^/]*\.cs$", "DbContext"),
        (r"^XE-Local-AI-Engine\.(AI\.Contracts|Providers\.Abstractions)/", "wide fan-in contract project"),
    )
]
# Top-level areas outside any project: a test reads one when it names the area as a path piece.
READER_AREAS = {
    "docs": ("docs",),
    "website": ("website",),
    "catalog": ("catalog",),
    "skills": ("skills",),
    "tools": ("tools",),
    "third-party": ("third-party",),
    "XE-Local-AI-Engine.Client.React": ("Client.React",),
}
# The opt-in E2E project is not part of the gate: its changes can fail no gate namespace.
NOT_GATE_RUN = ("XE-Local-AI-Engine.Tests.E2ETests/",)
ROOT_READER_FILES = re.compile(
    r"^([^/]+\.md|LICENSE|NOTICE|\.gitignore|\.dockerignore|cliff\.toml|mise\.toml|pyproject\.toml|uv\.lock"
    r"|skills-lock\.json|install\.sh|install\.ps1|aspire\.config\.json|[^/]+\.DotSettings)$"
)
CONTAINER_DIRS = {"Services", "Endpoints", "Hubs", "BackgroundServices", "Common", "Implementation", "V1", "V2"}
HTTP_SURFACE = re.compile(r"^XE-Local-AI-Engine\.Client/(Endpoints|Hubs)/")
ROUTE_FILE = re.compile(r"^XE-Local-AI-Engine\.Client/Endpoints/Common/LocalApiRoutes[^/]*\.cs$")
ROUTE_REF = re.compile(r"\bLocalApiRoutes\.(\w+)\.(\w+)")
ROUTE_CONST = re.compile(r"\bconst\s+string\s+(\w+)\s*=\s*\"([^\"]*)\"")
ROUTE_CLASS = re.compile(r"\bclass\s+(\w+)")
API_LITERAL = re.compile(r"api/local/v1/([A-Za-z0-9_-]+)")

IDENT = re.compile(r"\b[A-Za-z_]\w*\b")
NAMESPACE = re.compile(r"^namespace\s+([\w.]+)", re.MULTILINE)
MODIFIER_WORDS = "public|internal|private|protected|file|static|sealed|abstract|partial|readonly|ref|unsafe|new"
MODIFIERS = rf"^[ \t]*((?:(?:{MODIFIER_WORDS})\s+)*)"
TYPE_DECL = re.compile(
    MODIFIERS + r"(?:record\s+)?(?:class|struct|interface|record|enum)\s+([A-Za-z_]\w*)", re.MULTILINE
)
DELEGATE_DECL = re.compile(MODIFIERS + r"delegate\s+[\w<>\[\],.?\s]+?\s+([A-Za-z_]\w*)\s*[<(]", re.MULTILINE)
BASE_LIST = re.compile(
    MODIFIERS
    + r"(?:record\s+)?(?:class|struct|interface|record)\s+[A-Za-z_]\w*(?:<[^>{]*>)?(?:\([^){]*\))?\s*:\s*([^{;]+)",
    re.MULTILINE,
)
EXTENSION_METHOD = re.compile(r"\b([A-Za-z_]\w*)\s*(?:<[^>(]*>)?\s*\(\s*this\s")
SOURCE_SCAN = re.compile(r"(?:EnumerateFiles|GetFiles)\([^;]*\"\*\.(?:cs|csproj|tsx?|md)\"")
# C# and project files may start with a UTF-8 BOM; left in, it hides the first line from the ^-anchored patterns.
TEXT_ENCODING = "utf-8-sig"


@dataclass
class Selection:
    mode: str = "selected"
    reasons: list[str] = field(default_factory=list)
    namespaces: set[str] = field(default_factory=set)

    def force_all(self, reason: str) -> None:
        self.mode = "all"
        if reason not in self.reasons:
            self.reasons.append(reason)


def git_env() -> dict[str, str]:
    return {key: value for key, value in os.environ.items() if key not in _GIT_ENV.REPO_ENV_VARS}


def git(repo: Path, *args: str, check: bool = True) -> str:
    result = subprocess.run(
        ["git", "-C", str(repo), *args], capture_output=True, text=True, env=git_env(), check=False, timeout=120
    )
    if check and result.returncode != 0:
        raise RuntimeError(f"git {' '.join(args)}: {result.stderr.strip()}")
    return result.stdout


def read_blobs(repo: Path, specs: list[str]) -> dict[str, str | None]:
    """Contents of <rev>:<path> specs through one git cat-file --batch; None when missing."""
    if not specs:
        return {}
    payload = "".join(spec + "\n" for spec in specs).encode()
    out = subprocess.run(
        ["git", "-C", str(repo), "cat-file", "--batch"], input=payload, capture_output=True, env=git_env(), check=True
    ).stdout
    blobs: dict[str, str | None] = {}
    position = 0
    for spec in specs:
        end = out.index(b"\n", position)
        header = out[position:end].split()
        position = end + 1
        if len(header) < 3 or header[1] != b"blob":
            blobs[spec] = None
            continue
        size = int(header[2])
        blobs[spec] = out[position : position + size].decode(TEXT_ENCODING, "replace")
        position += size + 1
    return blobs


def indexed(path: str) -> bool:
    return path.endswith(".cs") and "/Migrations/" not in path and not path.endswith(".Designer.cs")


def load_sources(repo: Path, rev: str | None) -> dict[str, str]:
    """Every indexed C# source at rev, or in the working tree (untracked included) when rev is None."""
    if rev is None:
        paths = git(repo, "ls-files", "-z", "--cached", "--others", "--exclude-standard").split("\0")
        sources = {}
        for path in sorted(set(paths)):
            if indexed(path):
                try:
                    sources[path] = (repo / path).read_text(encoding=TEXT_ENCODING, errors="replace")
                except OSError:
                    continue
        return sources
    paths = [p for p in git(repo, "ls-tree", "-r", "-z", "--name-only", rev).split("\0") if indexed(p)]
    blobs = read_blobs(repo, [f"{rev}:{p}" for p in paths])
    return {p: text for p in paths if (text := blobs[f"{rev}:{p}"]) is not None}


def declared_types(text: str) -> set[str]:
    """Type names another file can reference: private and file-local types are visible only inside this file."""
    found = TYPE_DECL.findall(text) + DELEGATE_DECL.findall(text)
    return {name for modifiers, name in found if not re.search(r"\b(private|file)\b", modifiers)}


def test_project(path: str) -> str | None:
    top = path.split("/", 1)[0]
    return top if top in GATE_TEST_PROJECTS else None


class Index:
    def __init__(self, sources: dict[str, str], csproj_text: str = "") -> None:
        self.sources = sources
        self.csproj_text = csproj_text
        self.files_by_token: dict[str, set[str]] = defaultdict(set)
        self.declared: dict[str, set[str]] = {}
        self.all_declared: set[str] = set()
        self.namespaces: dict[str, set[str]] = {}
        self.universe: set[str] = set()
        self.always: set[str] = set()
        # "Group.Name" -> route template, from the LocalApiRoutes constants.
        self.routes: dict[str, str] = {}
        # A route key ("Group.Name") or a first path segment ("models") -> the test files that address it.
        self.route_users: dict[str, set[str]] = defaultdict(set)
        for path, text in sources.items():
            if ROUTE_FILE.match(path):
                group = ""
                for line in text.splitlines():
                    if found := ROUTE_CLASS.search(line):
                        group = found[1]
                    for name, value in ROUTE_CONST.findall(line):
                        self.routes[f"{group}.{name}"] = value
            for token in set(IDENT.findall(text)):
                self.files_by_token[token].add(path)
            self.declared[path] = declared_types(text)
            self.all_declared |= self.declared[path]
            if test_project(path):
                spaces = set(NAMESPACE.findall(text))
                self.namespaces[path] = spaces
                for key in {f"{g}.{n}" for g, n in ROUTE_REF.findall(text)} | set(API_LITERAL.findall(text)):
                    self.route_users[key].add(path)
                if "[Test" in text:
                    self.universe |= spaces
                    if SOURCE_SCAN.search(text) or path.startswith("XE-Local-AI-Engine.Tests/Architecture/"):
                        self.always |= spaces

    def test_namespaces(self, paths: set[str]) -> set[str]:
        return {ns for p in paths for ns in self.namespaces.get(p, ()) if ns in self.universe}

    def area_namespaces(self, area: str) -> set[str]:
        return {ns for ns in self.universe if area in ns.split(".")}

    def route_readers(self, path: str) -> set[str]:
        """Test files that address a route the endpoint file at path serves, by constant or by literal path."""
        readers: set[str] = set()
        for key in {f"{g}.{n}" for g, n in ROUTE_REF.findall(self.sources.get(path, ""))}:
            readers |= self.route_users.get(key, set())
            segment = self.routes.get(key, "").split("/", 1)[0]
            if segment and "{" not in segment:
                readers |= self.route_users.get(segment, set())
        return readers

    def mentioning(self, needle: str) -> set[str]:
        return {p for p, text in self.sources.items() if test_project(p) and needle in text}


def seeds(text: str, index: Index, follow_bases: bool = True) -> set[str]:
    """The names a change to this file can reach others through: its types, its extension methods and, for product
    code, the repo-declared types it implements (callers that hold the interface get the new behaviour too)."""
    names = declared_types(text) | set(EXTENSION_METHOD.findall(text))
    if follow_bases:
        for _, bases in BASE_LIST.findall(text):
            names |= {t for t in IDENT.findall(bases) if t in index.all_declared and followed(t, index)}
    return names


def followed(name: str, index: Index) -> bool:
    return len(index.files_by_token.get(name, ())) <= FANOUT_CAP


def closure(names: set[str], index: Index) -> set[str]:
    """Files reached from names in CLOSURE_LEVELS reverse-reference steps."""
    reached: set[str] = set()
    frontier = set(names)
    seen = set(names)
    for _ in range(CLOSURE_LEVELS):
        hits = {p for name in frontier for p in index.files_by_token.get(name, ())} - reached
        reached |= hits
        frontier = {t for p in hits for t in index.declared[p] if followed(t, index)} - seen
        seen |= frontier
        if not frontier:
            break
    return reached


def area_of(path: str) -> str | None:
    parts = path.split("/")[1:-1]
    for part in parts:
        if part not in CONTAINER_DIRS:
            return part
    return parts[-1] if parts else None


CTOR_PARAMS = r"\b(?:public|internal|protected|private)\s+{}\s*\(([^)]*)\)"


def ctor_param_types(text: str, type_name: str) -> set[str]:
    types: set[str] = set()
    for params in re.findall(CTOR_PARAMS.format(re.escape(type_name)), text):
        depth, current, parts = 0, "", []
        for ch in params:
            if ch in "<([":
                depth += 1
            elif ch in ">)]":
                depth -= 1
            if ch == "," and depth == 0:
                parts.append(current)
                current = ""
            else:
                current += ch
        parts.append(current)
        for part in parts:
            part = re.sub(r"\[[^\]]*\]", "", part.split("=", 1)[0]).strip()
            if part:
                types.add(re.sub(r"\s+", "", part.rsplit(None, 1)[0] if " " in part else part))
    return types


def di_named(type_name: str, index: Index) -> bool:
    return any(
        "IServiceCollection" in index.sources[p] for p in index.files_by_token.get(type_name, ()) if not test_project(p)
    )


def forced_reason(path: str) -> str | None:
    """Why a path forces a full run from its name alone, or None."""
    return next((reason for rule, reason in FULL_RUN_RULES if rule.search(path)), None)


def path_only_reason(path: str) -> str | None:
    """Why a changed path forces a full run without the source index (its name and area alone), or None."""
    if path.startswith(NOT_GATE_RUN):
        return None
    if forced := forced_reason(path):
        return f"{forced}: {path}"
    top = path.split("/", 1)[0]
    if "/" not in path:
        return None if ROOT_READER_FILES.match(path) else f"unknown ownership: {path}"
    if top not in READER_AREAS and not top.startswith("XE-Local-AI-Engine."):
        return f"unknown ownership: {path}"
    return None


def needs_content(path: str) -> bool:
    """Only a C# source in a project that no path rule settles is read (select): its declared names seed the
    closure. Everything else is classified by its path alone."""
    top = path.split("/", 1)[0]
    return (
        path.endswith(".cs")
        and "/" in path
        and top not in READER_AREAS
        and not path.startswith(NOT_GATE_RUN)
        and forced_reason(path) is None
    )


def select(changes: list[tuple[str, str]], old: dict[str, str | None], new: dict[str, str | None], index: Index):
    """changes: (status, path) with status A/M/D; old/new: path contents at the base and the tip (None if absent)."""
    selection = Selection()
    selection.namespaces |= index.always
    if index.always:
        selection.reasons.append("source-scanning namespaces always selected")
    for status, path in changes:
        if path.startswith(NOT_GATE_RUN):
            continue
        if reason := path_only_reason(path):
            selection.force_all(reason)
            continue
        top = path.split("/", 1)[0]
        texts = [t for t in (old.get(path), new.get(path)) if t is not None]
        basename = path.rsplit("/", 1)[-1]
        readers = index.mentioning(basename)
        if "/" not in path or top in READER_AREAS:
            if basename in index.csproj_text:
                selection.force_all(f"a project file names {path}")
                continue
            for token in READER_AREAS.get(top, ()):
                readers |= {
                    p
                    for p in index.mentioning(token)
                    if re.search(rf"[\"/\\]{re.escape(token)}|{re.escape(token)}[/\\\"]", index.sources[p])
                }
            selection.namespaces |= index.test_namespaces(readers)
            continue
        # A changed path exists on one side at least; only C# contents are read (needs_content).
        known = index_has_project(index, top) or texts or not path.endswith(".cs")
        if not known:
            selection.force_all(f"unknown ownership: {path}")
            continue
        if path.endswith(".cs"):
            names: set[str] = set()
            for text in texts:
                names |= seeds(text, index, follow_bases=not test_project(path))
                if test_project(path):
                    selection.namespaces |= {ns for ns in NAMESPACE.findall(text) if ns in index.universe}
            if not names and not test_project(path):
                selection.force_all(f"no declared type to follow: {path}")
                continue
            if status == "M" and not test_project(path):
                for type_name in declared_types(new.get(path) or ""):
                    gained = ctor_param_types(new.get(path) or "", type_name) - ctor_param_types(
                        old.get(path) or "", type_name
                    )
                    if gained and di_named(type_name, index):
                        selection.force_all(f"constructor of DI-composed {type_name} gained {sorted(gained)[0]}")
            reached = closure(names, index)
            selection.namespaces |= index.test_namespaces(reached | readers)
            for p in reached | {path}:
                if HTTP_SURFACE.match(p):
                    selection.namespaces |= index.test_namespaces(index.route_readers(p))
                    if area := area_of(p):
                        selection.namespaces |= index.area_namespaces(area)
            continue
        folder = path.rsplit("/", 1)[0] + "/"
        siblings = {p for p in index.sources if p.startswith(folder) and "/" not in p[len(folder) :]}
        if not siblings and not readers:
            selection.force_all(f"nothing names or holds {path}")
            continue
        names = {n for p in siblings for n in seeds(index.sources[p], index)}
        reached = closure(names, index) if names else set()
        selection.namespaces |= index.test_namespaces(reached | readers | siblings)
    return selection


def index_has_project(index: Index, top: str) -> bool:
    return any(p.startswith(top + "/") for p in index.sources)


def develop_base(repo: Path, rev: str) -> str | None:
    for ref in ("refs/heads/develop", "refs/remotes/origin/develop"):
        if git(repo, "rev-parse", "--verify", "-q", f"{ref}^{{commit}}", check=False).strip():
            base = git(repo, "merge-base", rev, ref, check=False).strip()
            return base or None
    return None


def parse_name_status(out: str) -> list[tuple[str, str]]:
    items = out.split("\0")
    changes = []
    for i in range(0, len(items) - 1, 2):
        changes.append((items[i][:1], items[i + 1]))
    return changes


def csproj_text(repo: Path, rev: str | None) -> str:
    if rev is None:
        return "\n".join(p.read_text(encoding=TEXT_ENCODING, errors="replace") for p in repo.glob("*/*.csproj"))
    paths = [p for p in git(repo, "ls-tree", "-r", "-z", "--name-only", rev).split("\0") if p.endswith(".csproj")]
    return "\n".join(t for t in read_blobs(repo, [f"{rev}:{p}" for p in paths]).values() if t)


def compute(repo: Path, tip: str | None) -> dict:
    """Selection for the diff of tip (None: the working tree) against its merge-base with develop."""
    started = time.monotonic()
    rev = tip or "HEAD"
    head = git(repo, "rev-parse", rev).strip()
    base = develop_base(repo, head)
    result: dict = {"tip": head, "base": base, "timestamp": datetime.now().astimezone().isoformat(timespec="seconds")}
    if base is None:
        result.update(mode="all", reasons=["no merge-base with develop"], namespaces=[], files=[], total=0)
        return result
    if tip is None:
        changes = parse_name_status(git(repo, "diff", "--name-status", "--no-renames", "-z", base))
        changes += [("A", p) for p in git(repo, "ls-files", "-z", "--others", "--exclude-standard").split("\0") if p]
    else:
        changes = parse_name_status(git(repo, "diff", "--name-status", "--no-renames", "-z", base, head))
    paths = [p for _, p in changes]
    # Path rules first: a full run they force needs no source index, project file or changed content.
    if forced := list(dict.fromkeys(r for p in paths if (r := path_only_reason(p)))):
        result.update(mode="all", reasons=forced, namespaces=[], total=0, files=paths)
        result.update(seconds=round(time.monotonic() - started, 1))
        return result
    index = Index(load_sources(repo, tip), csproj_text(repo, tip))
    readable = [p for p in paths if needs_content(p)]
    old_blobs = read_blobs(repo, [f"{base}:{p}" for p in readable])
    old = {p: old_blobs[f"{base}:{p}"] for p in readable}
    new: dict[str, str | None] = {}
    if tip is None:
        for p in readable:
            try:
                new[p] = (repo / p).read_text(encoding=TEXT_ENCODING, errors="replace")
            except OSError:
                new[p] = None
    else:
        new_blobs = read_blobs(repo, [f"{head}:{p}" for p in readable])
        new = {p: new_blobs[f"{head}:{p}"] for p in readable}
    selection = select(changes, old, new, index)
    result.update(
        mode=selection.mode,
        reasons=selection.reasons,
        namespaces=sorted(selection.namespaces),
        total=len(index.universe),
        files=paths,
        seconds=round(time.monotonic() - started, 1),
    )
    return result


# POSIX ERE for git grep -E, which has no word-boundary or \s escapes.
FAILED_DECL = r"(Task|void|ValueTask)[[:space:]]+{}[[:space:]]*\("


def failing_namespaces(repo: Path, name: str, rev: str | None) -> dict[str, set[str]]:
    """Namespaces of the test files that declare a test method of this name, at rev or in the working tree, by test
    project."""
    pattern = FAILED_DECL.format(re.escape(name))
    args = ["grep", "-l", "-E", "-e", pattern, rev] if rev else ["grep", "-l", "--untracked", "-E", "-e", pattern]
    args += ["--", *GATE_TEST_PROJECTS]
    files = [line.split(":", 1)[1] if rev else line for line in git(repo, *args, check=False).splitlines() if line]
    if rev:
        blobs = read_blobs(repo, [f"{rev}:{f}" for f in files])
        texts = [blobs[f"{rev}:{f}"] for f in files]
    else:
        texts = [(repo / f).read_text(encoding=TEXT_ENCODING, errors="replace") for f in files]
    declared: dict[str, set[str]] = defaultdict(set)
    for path, text in zip(files, texts, strict=True):
        if text and (project := test_project(path)):
            declared[project] |= set(NAMESPACE.findall(text))
    return declared


BATCHED_PROJECT = GATE_TEST_PROJECTS[0]
SIBLING_PROJECTS = frozenset(GATE_TEST_PROJECTS[1:])


def lane_project(lane: str) -> str | None:
    """The test project a gate lane ("AI.Agent.Tests", the batched module's "architecture" pre-lane) runs; None for
    the contract lane or a lane this script does not know."""
    project = BATCHED_PROJECT if lane == "architecture" else f"XE-Local-AI-Engine.{lane}"
    return project if project in GATE_TEST_PROJECTS else None


def known_flakes(repo: Path) -> set[str]:
    path = repo / "scripts" / "known-flakes.txt"
    if not path.is_file():
        return set()
    lines = path.read_text(encoding="utf-8").splitlines()
    return {line.split("|", 1)[0] for line in lines if line.strip() and not line.startswith("#")}


def judge(
    repo: Path,
    state: dict,
    failed: list[str],
    rev: str | None,
    failed_ns: set[str] | None = None,
    incomplete: bool = False,
    red_ns: set[str] | None = None,
    sibling_lanes: set[str] | frozenset[str] = SIBLING_PROJECTS,
) -> tuple[str, list[str], list[str], list[str]]:
    """covered (yes/no/unknown/n/a/partial), missed names, unplaced names, missed namespaces (of failed_ns).

    A TEST_GROUPS unit ("group3[Head+5]") names no single namespace: under a narrowed selection it is unplaced.
    incomplete: some failure has no name here, so a narrowed selection that misses none of the names is partial.
    A failed entry is "<lane>:<name>" (the gate lane that ran it) or a bare name. A lane-tied name is placed only
    among its lane project's declarations; a bare one among every project's. Its batched declarations narrow to those
    failed_ns or red_ns (the batched lane's failing namespaces, used only for placement) name; when they name one, a
    bare name keeps the declarations of each sibling project in sibling_lanes (those that may hold failures), so a
    sibling failure is never credited to a selected batched namespace. A name spanning selected and unselected
    namespaces is unplaced."""
    narrowed = state.get("mode") != "all"
    if not failed and not failed_ns:
        return "partial" if incomplete and narrowed else "n/a", [], [], []
    selected = set(state.get("namespaces", []))
    missed, unplaced = [], []
    known = (failed_ns or set()) | (red_ns or set())
    for entry in failed:
        lane, _, name = entry.rpartition(":")
        declared = failing_namespaces(repo, name, rev)
        if lane:
            project = lane_project(lane)
            declared = {project: declared.get(project, set())} if project else {}
        spaces = declared.get(BATCHED_PROJECT, set()) & known
        if spaces:
            spaces |= {ns for p, found in declared.items() if p in sibling_lanes for ns in found}
        else:
            spaces = {ns for found in declared.values() for ns in found}
        if not spaces or (narrowed and spaces & selected and not spaces <= selected):
            unplaced.append(name)
        elif narrowed and not spaces & selected:
            missed.append(name)
    groups = {unit for unit in failed_ns or () if "[" in unit}
    if narrowed:
        unplaced += sorted(groups)
    missed_ns = sorted((failed_ns or set()) - groups - selected) if narrowed else []
    covered = (
        "no" if missed or missed_ns else "partial" if incomplete and narrowed else "unknown" if unplaced else "yes"
    )
    return covered, missed, unplaced, missed_ns


def failed_units(results_root: Path, since_ns: int) -> set[str]:
    """The units every "FAILED namespaces:" line of the root's lane logs names, without their (reason). A lane log
    older than since_ns (the state's publication, before any test ran) is a previous run's in a retained root."""
    units: set[str] = set()
    for log in sorted(results_root.glob("*/gate.log")):
        if log.stat().st_mtime_ns < since_ns:
            continue
        with log.open(encoding="utf-8", errors="replace") as handle:
            for line in handle:
                if line.startswith("FAILED namespaces: "):
                    units |= {unit.split("(", 1)[0] for unit in line.split()[2:]}
    return units


def main_checkout(repo: Path) -> Path:
    common = git(repo, "rev-parse", "--path-format=absolute", "--git-common-dir").strip()
    return Path(common).resolve().parent


def post(
    repo: Path,
    state_file: Path,
    failed_field: str,
    gate_exit: str,
    run_id: str | None,
    results_root: Path | None,
    incomplete_field: str = "-",
) -> None:
    state = json.loads(state_file.read_text(encoding="utf-8"))
    if run_id is not None and state.get("run") != run_id:
        raise RuntimeError(f"{state_file} holds run {state.get('run')!r}, not this run {run_id!r}; nothing posted")
    failed = [n for n in failed_field.split(",") if n and n != "-"]
    failed_ns = failed_units(results_root, state_file.stat().st_mtime_ns) if results_root else set()
    incomplete = [lane for lane in incomplete_field.split(",") if lane and lane != "-"]
    covered, missed, unplaced, missed_ns = judge(repo, state, failed, None, failed_ns, bool(incomplete))
    if covered == "yes" and not verdict(gate_exit):
        covered = "partial"
    flakes = known_flakes(repo)
    tip = git(repo, "rev-parse", "HEAD", check=False).strip() or "-"
    selected = "ALL" if state.get("mode") == "all" else f"{len(state.get('namespaces', []))}/{state.get('total', 0)}"
    fields = [
        datetime.now().astimezone().isoformat(timespec="seconds"),
        str(repo.resolve()),
        tip if tip == state.get("tip") else f"{tip}+moved-from-{state.get('tip')}",
        f"mode={state.get('mode')}",
        f"selected={selected}",
        "reasons=" + "; ".join(r for r in state.get("reasons", []) if "always selected" not in r)[:300],
        f"failed={','.join(failed) or '-'}",
        f"covered={covered}",
        f"missed={','.join(missed) or '-'}",
        f"unplaced={','.join(unplaced) or '-'}",
        f"flakes={','.join(n for n in missed if n in flakes) or '-'}",
        f"failed-ns={','.join(sorted(failed_ns)) or '-'}",
        f"missed-ns={','.join(missed_ns) or '-'}",
        f"incomplete={','.join(incomplete) or '-'}",
        f"gate-exit={gate_exit}",
    ]
    log = main_checkout(repo) / ".tmp" / "selector-shadow.log"
    log.parent.mkdir(parents=True, exist_ok=True)
    with log.open("a", encoding="utf-8") as handle:
        handle.write("\t".join(f.replace("\t", " ").replace("\n", " ") for f in fields) + "\n")


def verdict(gate_exit: str) -> bool:
    """Only 0 and 1 are a gate verdict; a void (75), lock miss (69), signal or setup exit stopped lanes whose
    failures nobody named, so its failing names earn no credit."""
    return gate_exit in ("0", "1")


def reachable(repo: Path, sha: str) -> bool:
    return git(repo, "rev-parse", "--verify", "-q", f"{sha}^{{commit}}", check=False).strip() != ""


def history_rows(lines: list[str]) -> list[tuple[list[str], dict[str, str]]]:
    rows = []
    for line in lines:
        fields = line.rstrip("\n").split("\t")
        if len(fields) < 4 or not fields[-1].startswith("exit=") or fields[3].startswith("lane="):
            continue
        named = dict(f.split("=", 1) for f in fields[3:] if "=" in f)
        if named.get("failed", "-") not in ("", "-"):
            rows.append((fields, named))
    return rows


HISTORY_COUNTS = re.compile(r"^\d+/(\d+)/\d+$")


# The row's lane counts by the red= entry naming that lane (run-backend-tests.sh, "Gate history").
HISTORY_LANES = {
    "Tests": "Tests",
    "Client.Persistence.Tests": "Persistence",
    "AI.Agent.Tests": "Agent",
    "Cli.Tests": "Cli",
    "release-contract-tests": "Contracts",
}


def failure_count(named: dict[str, str]) -> int | None:
    """Failed tests the row's p/f/s lane counts hold; None when one cannot be counted: missing, malformed or "?"
    (Contracts=skipped ran nothing), 0/0/0 (a lane that ran nothing is red; rows before red= cannot say), zero on
    a lane red= names, a batched unit red= flags with a reason (Tests/Hosting(oom): the lane total skips or cuts
    its failures), the "+<n>" overflow hiding entries, or a lane HISTORY_LANES does not know (a sibling enrolled
    later writes its own <short name>= field) that red= names or whose count shows a failure."""
    entries = named.get("red", "-").split(",")
    if any(entry.startswith("+") or ("/" in entry and "(" in entry) for entry in entries):
        return None
    unknown = [
        e for e in entries if e != "-" and not e.startswith("Tests/") and e.split("(", 1)[0] not in HISTORY_LANES
    ]
    lanes = set(HISTORY_LANES.values())
    if unknown or any(
        key not in lanes and (found := HISTORY_COUNTS.match(value)) and int(found[1]) > 0
        for key, value in named.items()
    ):
        return None
    red = {HISTORY_LANES.get(entry.split("(", 1)[0]) for entry in entries}
    total = 0
    for lane in HISTORY_LANES.values():
        value = named.get(lane, "")
        if lane == "Contracts" and value == "skipped":
            continue
        found = HISTORY_COUNTS.match(value)
        if not found or value == "0/0/0" or (lane in red and int(found[1]) == 0):
            return None
        total += int(found[1])
    return total


def failing_siblings(named: dict[str, str]) -> set[str]:
    """The sibling test projects a row may hold failures in: a lane red= names (or hides behind "+<n>"), or whose
    count shows a failure or cannot say it has none (missing, malformed, "?" or 0/0/0)."""
    entries = named.get("red", "-").split(",")
    red = {entry.split("(", 1)[0] for entry in entries}
    hidden = any(entry.startswith("+") for entry in entries)
    siblings = set()
    for key, lane in HISTORY_LANES.items():
        project = lane_project(key)
        if project not in SIBLING_PROJECTS:
            continue
        value = named.get(lane, "")
        found = HISTORY_COUNTS.match(value)
        if hidden or key in red or not found or value == "0/0/0" or int(found[1]) > 0:
            siblings.add(project)
    return siblings


OUTCOMES = (
    ("observable red, ALL", "Observable reds under a full-run selection"),
    ("observable red, narrowed", "Observable reds under a narrowed selection"),
    (
        "partial, narrowed",
        "Partial evidence under a narrowed selection: every named failing test was selected, but the row "
        "names fewer failures than it counts or cannot count them",
    ),
    ("MISS", "Misses: a failing test outside the selection on a non-empty diff, not a known flake"),
    ("miss, empty diff", "Misses on an empty diff (nothing changed, so no change can explain the red)"),
    ("miss, known flake", "Misses whose failing tests are all in scripts/known-flakes.txt"),
    (
        "unplaced",
        "Unplaced: a failing test name not found at the tip, or declared inside and outside the selection with no "
        "failing namespace naming one",
    ),
)


def classify(state: dict, covered: str, missed: list[str], flakes: set[str]) -> str:
    if covered == "yes":
        return "observable red, ALL" if state["mode"] == "all" else "observable red, narrowed"
    if covered == "partial":
        return "partial, narrowed"
    if covered != "no":
        return "unplaced"
    if not state["files"]:
        return "miss, empty diff"
    return "MISS" if any(name not in flakes for name in missed) else "miss, known flake"


def replay(repo: Path, log: Path) -> str:
    flakes = known_flakes(repo)
    rows = history_rows(log.read_text(encoding="utf-8").splitlines())
    lines = ["| time | tip | reason | outcome | selected | failed | missed |", "|---|---|---|---|---|---|---|"]
    counts: dict[str, int] = defaultdict(int)
    all_reasons: dict[str, int] = defaultdict(int)
    sizes: list[float] = []
    for fields, named in rows:
        tip = fields[2]
        failed = [n for n in named["failed"].split(",") if n]
        selected, missed = "-", []
        if "+" in tip or tip == "-":
            outcome = "incomplete, uncommitted state"
        elif not reachable(repo, tip):
            outcome = "incomplete, unreachable SHA"
        elif not verdict(fields[-1].removeprefix("exit=")):
            outcome = "incomplete, void or interrupted exit"
        else:
            state = compute(repo, tip)
            red = {e.split("(", 1)[0] for e in named.get("red", "-").split(",") if e.startswith("Tests/")}
            red_ns = {f"XE_Local_AI_Engine.Tests.{unit[len('Tests/') :]}" for unit in red}
            # failed= names carry no lane: a sibling that may have failed keeps its declarations as candidates.
            siblings = failing_siblings(named)
            covered, missed, _, _ = judge(repo, state, failed, tip, red_ns=red_ns, sibling_lanes=siblings)
            count = failure_count(named)
            if covered == "yes" and state["mode"] != "all" and (count is None or count > len(failed)):
                covered = "partial"
            outcome = classify(state, covered, missed, flakes)
            counts["complete"] += 1
            if state["mode"] == "all":
                selected = "ALL"
                counts["all"] += 1
                for reason in {r.split(":", 1)[0] for r in state["reasons"] if "always selected" not in r}:
                    all_reasons[reason] += 1
            else:
                selected = f"{len(state['namespaces'])}/{state['total']}"
                sizes.append(len(state["namespaces"]) / max(state["total"], 1))
        counts[outcome] += 1
        lines.append(
            f"| {fields[0]} | {tip[:12]} | {named.get('reason', '')} | {outcome} | {selected} | {','.join(failed)} "
            f"| {','.join(missed) or '-'} |"
        )
    complete = counts["complete"]

    def rate(n: int) -> str:
        return "unmeasured (zero denominator)" if complete == 0 else f"{n}/{complete} ({100 * n / complete:.0f} %)"

    summary = [f"Rows naming failing tests: {len(rows)}", f"Complete runs (clean tip, reachable SHA): {complete}"]
    summary += [f"{label}: {rate(counts[key])}" for key, label in OUTCOMES]
    summary.append(f"Selections that were ALL: {rate(counts['all'])}")
    summary += [f"  ALL because of {reason}: {n}" for reason, n in sorted(all_reasons.items(), key=lambda i: -i[1])]
    summary.append(
        f"Incomplete runs: {counts['incomplete, uncommitted state']} uncommitted state (+dirty/+moved tip), "
        f"{counts['incomplete, unreachable SHA']} unreachable SHA, "
        f"{counts['incomplete, void or interrupted exit']} void or interrupted exit (not 0 or 1)"
    )
    if sizes:
        sizes.sort()
        summary.append(
            f"Selected share of namespaces when not ALL: median {100 * sizes[len(sizes) // 2]:.0f} %, "
            f"max {100 * sizes[-1]:.0f} %"
        )
    return "\n".join(f"- {line}" for line in summary) + "\n\n" + "\n".join(lines) + "\n"


def publish_state(state_file: Path, state: dict) -> None:
    """Rename a complete file into place, so a reader never sees a partial state."""
    temporary = state_file.with_name(f".{state_file.name}.{os.getpid()}.tmp")
    try:
        temporary.write_text(json.dumps(state, indent=1) + "\n", encoding="utf-8")
        os.replace(temporary, state_file)
    finally:
        temporary.unlink(missing_ok=True)


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--repo", type=Path, default=SCRIPTS_DIR.parent)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--pre", action="store_true")
    mode.add_argument("--post", action="store_true")
    mode.add_argument("--replay", action="store_true")
    parser.add_argument("--state", type=Path)
    parser.add_argument("--failed", default="-")
    parser.add_argument("--incomplete", default="-")
    parser.add_argument("--gate-exit", default="-")
    parser.add_argument("--log", type=Path)
    parser.add_argument("--run-id")
    parser.add_argument("--results-root", type=Path)
    args = parser.parse_args(argv)
    repo = args.repo.resolve()
    if args.pre or args.post:
        if args.state is None:
            print("select-affected-tests: --pre and --post need --state", file=sys.stderr)
            return 0
        try:
            if args.pre:
                publish_state(args.state, {**compute(repo, None), "run": args.run_id})
            else:
                post(repo, args.state, args.failed, args.gate_exit, args.run_id, args.results_root, args.incomplete)
        except Exception as error:  # noqa: BLE001 - the shadow hook must never break the gate
            print(f"select-affected-tests: {error}", file=sys.stderr)
        return 0
    try:
        if args.replay:
            print(replay(repo, args.log or main_checkout(repo) / ".tmp" / "gate-history.log"), end="")
        else:
            print(json.dumps(compute(repo, None), indent=1))
    except (OSError, RuntimeError, subprocess.SubprocessError) as error:
        print(f"select-affected-tests: {error}", file=sys.stderr)
        return 2
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main(sys.argv[1:]))
    except SystemExit as exit_:
        # argparse errors exit 2; the hook modes promise 0.
        sys.exit(0 if any(a in ("--pre", "--post") for a in sys.argv) else exit_.code)
