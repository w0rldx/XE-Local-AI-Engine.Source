# Worktree-safe Aspire lifecycle helpers

Use the repository wrappers rather than an unqualified `aspire start`, `aspire ps`, or
`aspire stop --all`:

```bash
scripts/dev-start.sh
scripts/dev-status.sh
scripts/dev-stop.sh
scripts/aspire-readiness-smoke.sh
```

All commands resolve the canonical AppHost path for the checkout that contains the script.
`dev-start.sh` always supplies `--apphost`, `--isolated`, and `--non-interactive`, so ports and
Aspire user secrets do not collide with another worktree. It launches the CLI in a captured session
and, on any CLI/registration/status failure or signal, identity-checks and removes survivors from
that session independently of Aspire's registry before attempting the normal scoped stop path.
Because `--non-interactive` rules out a prompt and `--isolated` rules out the shared user-secrets
store, `dev-start.sh` also seeds the AppHost's required `node-sqlite-key` parameter itself: it mints a
per-checkout, owner-only `XE-Local-AI-Engine.AppHost/.data/node.key` (base64 32 bytes, `.gitignore`d)
on first use, reuses it afterwards so encrypted dev data stays readable, and passes it as the
environment variable `Parameters__node-sqlite-key` — never on a command line.
`dev-status.sh` selects the same exact
AppHost from `aspire ps --format Json`, then emits only resource name/type/state/health and endpoint
URLs with query strings removed. It never prints resource environment, properties, connection
strings, or the dashboard login token.

`dev-stop.sh` sends an AppHost-qualified stop request and never uses `--all`. Before stopping, it
snapshots the selected AppHost, its exact-path Aspire ancestor, the Aspire 13.4 DCP sibling whose
command line contains the exact `--monitor <AppHost PID>` token pair, and their complete descendant
closure regardless of executable name. This preserves ownership across DCP children that use separate sessions/process groups
without sweeping another worktree merely because it shares a login/session SID. Every selected PID
is paired with its `/proc` start time and revalidated immediately before TERM/KILL, so PID reuse
cannot redirect cleanup. After `aspire stop` the snapshot first gets up to `XE_DEV_STOP_SETTLE_SECONDS`
(default 20, whole seconds) to exit on its own: the detached DCP stops its resources and removes their containers
in that window (about 12 s with Aspire 17), and a signal before then leaves it needing SIGKILL and its containers
behind. Survivors are terminated only from that snapshot: each gets
SIGTERM, then up to `XE_DEV_STOP_GRACE_SECONDS` (default 35, whole seconds) to finish its shutdown
drain (the app drains knowledge ingestion for up to 30 s); only a PID still alive after that budget
gets SIGKILL, and the wait ends as soon as every survivor is gone. A descendant `llama-server` is therefore
provably owned and cleaned. Processes outside the selected graph—including another worktree's DCP
or a pre-existing managed `llama-server`—are untouched and do not make scoped teardown fail; success
proves only that the selected graph and exact registration are gone. Query failures or malformed Aspire JSON are errors, never
interpreted as "not running"; start, status, readiness, and stop all fail closed. `--dry-run` sends
no stop request.

`aspire-readiness-smoke.sh` refuses to reuse an already-running instance, starts a new isolated
instance, delegates readiness to `aspire wait app`, and traps every exit path through the scoped
stop helper. Override its default 180-second readiness budget with
`XE_ASPIRE_SMOKE_TIMEOUT_SECONDS`.

The helpers export `ASPIRE_HOME=~/.aspire-versions/<Aspire.Hosting.AppHost version>` unless it is set, the
AppHost build's default too: an Aspire CLI deletes every other version's layout in its home, so a shared
`~/.aspire` lets one release's start remove the runtime another checkout's build stamped.

`ASPIRE_HOME` moves the bundle (`bundle`, `versions/`, `.aspire-bundle-version`), `cli/`, `cache/` and `logs/`.
The first AppHost build of an Aspire release extracts its bundle through dnx and needs the NuGet feed; later builds,
offline ones included, reuse the extracted bundle.
Dev certificates, the CLI socket directory and the npm launcher's native CLI (`~/.aspire/npm/<version>`) stay in
`~/.aspire`. The AppHost's user secrets live in the .NET store: `~/.microsoft/usersecrets/<UserSecretsId>/secrets.json`
on Linux and macOS, `%APPDATA%\Microsoft\UserSecrets\<UserSecretsId>\secrets.json` on Windows. A direct `dotnet run`
(dnx, the dotnet-tool route) keeps its state in the Aspire home but extracts its runtime beside its own executable.

The supported CLI is the npm package `@microsoft/aspire-cli@<version>` at the Aspire.Hosting.AppHost pin, installed
under the repo's pinned Node; it extracts its bundle into `ASPIRE_HOME`. Other install routes (Aspire's install
script, PR builds, the dotnet tool) are unsupported here: they unpack into their own prefix and ignore `ASPIRE_HOME`,
so their extraction can prune the shared `~/.aspire` runtime other checkouts use. `dev-start.sh` checks only the
release, read from the running binary's own row in `aspire doctor --self` (`aspire --version` reports
`ASPIRE_CLI_VERSION` when that is set), and refuses a CLI that is not the pin.

Set `XE_ASPIRE_APPHOST` only when intentionally targeting another explicit AppHost (the lab, the GPU
smoke and the model matrix refuse one, as they guard only their own checkout's build). The lifecycle
scripts never terminate a managed `llama-server` merely because it shares a per-user installation
directory; ownership must be present in the pre-stop ancestry snapshot.
