# Code Organization Conventions

> Reviewed: 2026-11-26 · Code-grounded.
> Updated 2026-08-07: endpoint areas now fold DTOs/mappers/validators into `V1/{Dtos,Mappers,Validators}/`
> subfolders (only endpoints stay at the top level); `Dtos/` keeps a flat namespace by design.
> Updated 2026-09-17: the backend sections below state the **C# baseline** — conventional constructors,
> `sealed class` DTOs, contextual `ConfigureAwait`, `*Store`-only data access, comment budgets. The baseline
> is the rule for code you write or touch **now**; the migration of existing code proceeds incrementally.
> **Existing code that still shows the old shape is migration debt,
> not a pattern to copy** — and equally, it is not to be "repaired" back to the old shape.

**What this page covers.** Where a new type or file goes and which house patterns to follow, in the .NET backend and
the React client: one FastEndpoints endpoint per file, the `V1/{Dtos,Mappers,Validators}/` folding, `*Store`-only data
access, feature folders and the hey-api client. Rules already enforced by analyzers or linters are left out on
purpose; what is here can drift while the build stays green. Existing code in the old shape is migration debt, not a
pattern to copy.

**Read this if you are** adding a type, endpoint, store, component or feature folder, or reviewing a change for
convention drift. **Skip to** [Backend (.NET)](#backend-net) or
[Frontend](#frontend-react--xe-local-ai-engineclientreact); **related pages:** [Project Layout](02-project-layout.md),
[Writing Tests](17-writing-tests.md).

## Contents

- [Backend (.NET)](#backend-net)
- [Frontend (React / `XE-Local-AI-Engine.Client.React`)](#frontend-react--xe-local-ai-engineclientreact)
- [See also](#see-also)

This page states **where a new type or file goes and which house patterns to follow** — the conventions
that [02-project-layout.md](02-project-layout.md) (the *project* inventory and layering map) does not
cover. Every rule below was verified against the actual code on the baseline commit; each carries an
evidence citation. These are conventions, not always analyzer-enforced: the build can stay green while
they drift, so a reviewer (human or agent) has to know them.

> **Why this page exists.** These conventions are otherwise discoverable only by reading the code and
> inferring the pattern from a "gold-standard" example — and that inference is easy to get wrong. The
> `Services/Development/` folder was built the *opposite* way from `Services/AgentHome/` and the
> divergence went unnoticed for months because nothing enforced it. Writing the rules down lets drift be
> caught at PR time.
>
> **What is deliberately NOT here.** Rules already enforced by `.editorconfig` + analyzers (Release =
> warnings-as-errors) or by biome/tsc are not restated — documenting them is noise. That covers: C#
> interface `I`-prefix, `_camelCase` private fields, file-scoped namespaces, `Nullable=enable`, the
> `Async` suffix, one-`CancellationToken`-per-async-method; and, on the TS side, `import type` placement,
> import ordering, and string-literal-unions over `enum`. Trust the linters for those. The `@/` alias and the
> `*Props` interface shape are **not** linter-enforced — they are conventions, and are stated under Frontend below.

---

## Backend (.NET)

### Endpoints: FastEndpoints, one per file — **not** MediatR/CQRS

The API layer is **FastEndpoints**. The shape is **one endpoint class per `*Endpoint.cs` file**
under `Endpoints/{Area}/V1/`, and the file is named after the class. `EndpointConventionTests` enforces it with an empty allowlist: a
new plural file fails the gate. There is **no MediatR / `ISender` / CQRS vertical-slice layer** anywhere; an
endpoint injects and calls `Client.Application` services directly and stays **orchestration-only**
(no business logic, no persistence). It returns a **DTO, never an EF entity** — and a DTO is a `sealed class`
with `required`/`init` members (see [DTOs, records and type choice](#dtos-records-and-type-choice)).

Canonical shape: sealed, one endpoint per `*Endpoint.cs`, route derived from `LocalApiRoutes`, a conventional
constructor guarding its dependencies into `private readonly` fields, the request's `CancellationToken` threaded
through every call, no `ConfigureAwait` (the host is not a library — see
[ConfigureAwait is contextual](#configureawait-is-contextual)), DTO return.
`Endpoints/LocalChat/V1/DeleteNodeChatConversationEndpoint.cs` is the structural reference, its constructor
included.

Both halves of that shape are now regression guards rather than review habits.
`EndpointConventionTests` freezes the file and type conventions: one endpoint per `*Endpoint.cs` file named
after the type it declares, the plural `*Endpoints.cs` groupings named in an allowlist and nothing else plural,
every endpoint `sealed`, and every route derived from `LocalApiRoutes` rather than written as a string literal.
`EndpointDependencyTests` enforces the dependency rule above the same way, for every endpoint in the host and with
no exemption list. Generic arguments are walked recursively, so a forbidden type wrapped in an allowed generic
counts too. The rule now covers the **whole host**, not only its request edge: every SignalR hub, every
DI-constructed class under `Endpoints/`, and every other class in the host assembly that DI builds — hosted
services, hub-side event publishers, exception handlers, authentication handlers, boot backfills. The composition
root is outside it by construction rather than by exemption (`Program`, `ConfigureServices` and the
`Add*Extensions` classes are static or parameterless, and naming a concrete implementation is what composing the
object graph *is*), and so is the Data Protection key ring, whose decryptor type name is persisted inside every
encrypted key-ring element and therefore cannot move. `HostServiceResolutionTests` closes the other half of the
same rule with a source scan: a host class may not pull a forbidden type out of the container with
`GetRequiredService<T>` either, which is how three retention sweepers held persistence stores that no constructor
scan could see. A host type that genuinely cannot move down — the model proxy's forwarder owns an `HttpContext` — takes what it
needs through an application-layer service instead, which is what `LlamaCppRuntimeOrchestrationService` is. The test once carried a shrink-only allowlist keyed by
fully-qualified endpoint-and-parameter pairs,
frozen at the persistence-store and concrete-provider injections that existed when the rule was written; those
sites migrated area by area until it was empty and then deleted it. Nothing may be added back: a
violation is fixed by moving the dependency into a `Client.Application` service the endpoint injects instead. Such
a service is a concrete `sealed class` with no interface, registered as itself; add an interface only when a
specific test must substitute it, and move the displaced behavioural assertions to a service-level test when you
do. The last such site was the tool-catalog endpoint's `AI.Agent` approval policy, which went behind
`ToolCatalogService`; `AI.Agent` is deliberately not in the rule's allowed set. When you move an endpoint body into
such a service, register the service at the lifetime of what it wraps and move `HandleAsync` verbatim: a rewrite
changes behaviour that the untouched endpoint tests miss.

### A service's own model types live in `*ServiceModels.cs`

Gold standard: `Services/AgentHome/` in `Client.Application` — interfaces in `IAgentHome*.cs`, shared
models/exceptions in `AgentHomeServiceModels.cs`, concrete class under `Implementation/`. A service
(`*Service.cs`, `*Runner.cs`, `*Coordinator.cs`, `*Manager.cs`, `*Detector.cs`) should **not** inline its
own top-level input/result types, `enum`s, or exceptions; move them to a sibling
`<ServiceName>Models.cs` in the same folder. Those models are `sealed class`es — see
[DTOs, records and type choice](#dtos-records-and-type-choice).

**Stays put:** `private`/nested types scoped inside a service. A top-level param/result type sharing a file with
its only consumer is migration debt under the one-type-per-file rule below, not an exemption.

### Subfolders under `V1/` must nest their namespace — IDE0130 is a build error

**IDE0130** (namespace-must-match-folder) is `severity = error` in Release. Moving a file into a subfolder
therefore requires nesting its namespace to match: a file in `Endpoints/{Area}/V1/Mappers/` must be
`namespace …{Area}.V1.Mappers;`, and every consumer in the parent `…{Area}.V1` namespace must add a
`using …{Area}.V1.Mappers;` (a **child** namespace is *not* auto-visible to its parent). A **parent**
namespace *is* auto-visible to its children, so a mapper in `…V1.Mappers` sees the DTOs in `…V1` with no
`using`. Moving a type between files *in the same folder* stays a zero-risk pure move (no namespace/`using`
change).

**The one deliberate exception — `Dtos/`.** DTO files live in `Endpoints/{Area}/V1/Dtos/` but keep the
**flat** `…{Area}.V1` namespace, and IDE0130 is disabled for `**/Endpoints/**/V1/Dtos/*.cs` in
`.editorconfig`. Reason: FastEndpoints/NSwag derives OpenAPI **schema IDs from the full type namespace**
(`XE_…EndpointsSkillsV1SkillResponse`); nesting a `.Dtos` segment would rename ~361 schema keys and churn
the entire generated hey-api client for no behavioural gain. Flat DTO namespaces keep the contract stable
*and* keep them same-namespace as the endpoints that consume them (no `using` needed). `Mappers/` and
`Validators/` are **not** serialized, so they nest normally (IDE0130 stays enforced there).

### `using` directives go **inside** the file-scoped namespace

Contrary to the near-universal C# convention: `.editorconfig` sets
`csharp_using_directive_placement = inside_namespace:warning`, and with warnings-as-errors that makes the
"normal" placement a **build error**. Every file is `namespace X;` first, then `using …;`
(the namespace/using order in `DeleteNodeChatConversationEndpoint.cs`). Do not "fix" it back to usings-on-top.

### An area folds into `V1/{Dtos,Mappers,Validators}/` — only endpoints stay at the top

Each `Endpoints/{Area}/V1/` folder keeps **only endpoint classes** (`*Endpoint.cs` / plural `*Endpoints.cs`)
at its top level. Supporting types are sorted into subfolders:

- **`Dtos/`** — request/response DTO files (`{Area}EndpointDtos.cs`, `{Area}Contracts.cs`). Flat namespace
  (see the IDE0130 exception above).
- **`Mappers/`** — the `internal static` endpoint↔DTO/entity mappers, one concern per file. Nested
  `…V1.Mappers` namespace; consumers add `using …V1.Mappers;`.
- **`Validators/`** — FastEndpoints `Validator<T>` classes. Nested `…V1.Validators` namespace.

Small endpoint-support helpers that are neither DTO, mapper, nor validator (a route-name constant, a wire
enum, a request-size-limit, a filename sanitizer) may **stay colocated at the top level** — they are
endpoint infrastructure, not a category worth a folder of one. An endpoint's **own** request/response DTO does
**not**: it is a DTO like any other and belongs in `Dtos/`.

### One top-level type per file — the family files are the exception

A `.cs` file declares one top-level type, named after the file. Five shapes are exceptions, and nothing else is:

- a **family file** — `*Dtos.cs`, `*Contracts.cs`, `*ServiceModels.cs`, `*Models.cs` — which groups a related
  family on purpose (see the section below);
- an **interface beside its single implementation**, `IFoo` and `Foo`;
- one **primary type beside only enums and delegates**, the vocabulary it takes or returns;
- a file of **enums only**;
- an **`I<Name>.cs` contract bundle** declaring `interface I<Name>` plus its own command, snapshot, result and
  exception types — functionally a family file named after its contract, which a split would scatter. Its classes
  and structs hold data only (no public method), except in an `I*Store.cs` or `I*Service.cs`.

Everything else is drift in one of two directions: a DTO inlined in an `*Endpoint.cs`, or a stray type riding
along in a `*Service.cs`. Both move out — the DTO to the area's `Dtos/` folder (the namespace stays flat, so
this is a pure move), the stray type to the service's sibling `*ServiceModels.cs`.

`FilePlacementConventionTests` fails the gate on any production file that declares more than one top-level type
without one of those five shapes, against `XE-Local-AI-Engine.Tests/Architecture/FilePlacementAllowlist.txt` —
one `file|count` line per file still carrying inherited debt, shrink-only in both directions, so the commit that
splits a file lowers or deletes its line and the room cannot be spent twice. It reads source, because IL carries
no file identity, and counts brace depth so a nested type is never mistaken for a top-level one.
`ServiceModelColocationTests` keeps its narrower rule over the `Services/` folders it covers, and
`EndpointConventionTests` owns the endpoint half by reflection (below).

The family-file exemption buys room for **data**, not for behaviour. In a family file that declares more than one
type, a class or struct may not declare a non-private method that is not an `override`, and a class or struct
nested inside one is judged by the same rule: enums, interfaces, delegates, exceptions, constants-only static
classes (hub event names, JSON-schema strings) and wire plumbing that only overrides (`JsonConverter<T>.Read`/`Write`)
stay; a parser, validator, calculator, prompt builder, hasher, `IValidateOptions<T>` or buffer moves to its own file
named after the type, same folder and namespace. Records are exempt by kind, deliberately: a record is the
repository's data shape, and the methods it may carry are the value semantics that come with it. `FilePlacementConventionTests.FamilyFiles_DeclareOnlyDataShapedTypes` enforces it with no allowlist,
because the fix is always a pure move.

### DTO families still aggregate in one `*Dtos.cs` / `*Contracts.cs` — on purpose

Inside `Dtos/`, a file like `DevelopmentContracts.cs` (40+ types) deliberately holds a whole family of
related request/response DTOs. Intentional — do **not** explode into one-type-per-file. The family holds the
types; the code that parses, validates or builds them lives beside it in files of its own (rule above).

### Mappers are standalone files under `Mappers/`

Each `internal static` mapper is its own `{Name}Mapper.cs` in the area's `Mappers/` subfolder (e.g.
`DevelopmentContractMapper`, `CloudSettingsEndpointDtoMapper`, `NodeSettingsEndpointDtoMapper`,
`GraphWorkflowContractMapper`, `InvocationMonitorResponseMapper`, `SkillMapper`,
`TutorialStateMapper`). A mapper inlined inside a `*Dtos.cs`/`*Contracts.cs` or among endpoint classes in
an `*Endpoint(s).cs` file is the outlier — extract it into `Mappers/`.

### Persistence: EF Core + SQLite behind a `*Store` layer

`Client.Persistence` is EF Core + **SQLite** with per-column AEAD encryption (`UseSqlite` in
`NodeIdentityDbContextFactory.cs`), **not** Npgsql/PostgreSQL. Reads use `AsNoTracking`; set operations use
`ExecuteUpdate/DeleteAsync`.

### The repository abstraction is `*Store` — an Application service never holds a `DbContext`

There is no `IRepository` in this repo and none is to be introduced: the abstraction over persisted state is a
`*Store` (`Client.Persistence/Stores` + `/Implementation`). A service or endpoint that needs data injects a store;
EF and raw SQL stay behind it, in `Client.Persistence`. A query the stores cannot express is a missing store
method, not a reason to inject `NodeChatDbContext`/`NodeIdentityDbContext` into `Client.Application`.

A `DbContext` outside `Client.Persistence` is legitimate only where the code creates or owns its scope for
infrastructure reasons rather than doing domain work: the **composition root** (DI registration, ASP.NET
Identity's `AddEntityFrameworkStores<T>` generic argument), the **health check**, the **migration bootstrap**, the
**retention sweeper**, and the **database-maintenance jobs** whose subject is the file or the schema itself
(backup, migration recovery, the downgrade safety check). Every other holder is migration debt.

The **chat persistence path** is legitimate too, by an operator decision of 2026-09-21 rather than by the rule
above: `NodeChatPersistenceWriter` already is the store seam — it owns the scope that resolves the context and
the conversation-scoped write lock its collaborators route through — and relocating the SQL would carry the chat
domain vocabulary into `Client.Persistence` with it, because the raw statements bind
`NodeChatMessageStatusValues` members as parameters and take `NodeChatMessageCorrelation` in every correlated
write. The permanent entries name the eight types individually, so a *new* chat type that takes a context is
unlisted and still fails.

**Knowledge retrieval and ingestion** is a further reasoned exception, ruled permanent rather than migrated: its
status vocabulary is bound as a SQL parameter *and* shipped as an OpenAPI schema id and a SignalR parameter, two
of its transactions stay open across application-layer work (an embedding-model staleness decision; an encrypted
blob write and its atomic rename), and four of its interfaces are injected by host endpoints. The allowlist
entries state this per type.

The boundary is also closed from the other side: `Client.Persistence` grants `InternalsVisibleTo` to its own test
project and to no production assembly, so the application layer cannot bind an internal entity, cipher or store
and bypass the store contract. `LayerDependencyTests` fails a re-added grant. A member the application layer
genuinely needs is exposed deliberately — as the store interface, or as a method on the context beside the
existing cipher helpers — never by widening the friend list. Where that made a store public that a decorator
wraps, `ConcreteStoreConstructionArchitectureTests` keeps the concrete name to the module that registers it, so
no caller can resolve the undecorated store and skip the event publishing every other caller gets.

Providers follow the same rule: every `Providers.*` project grants `InternalsVisibleTo` to test projects only
(`LayerDependencyTests.Providers_GrantTheirInternalsToNoProductionAssembly`, enrolled from the solution file). A
member the host or application layer needs is public in the provider's `Contracts/` — for example
`LlamaServerConnectionFailure.IsServerGone`, which the raw-model proxy shares with the provider's own clients.

`ApplicationDbContextFenceTests` in `XE-Local-AI-Engine.Tests/Architecture/` fails the build for any application
type that depends on either context, on an `IDbContextFactory<>` of one, or on the raw ADO reached through one,
unless `Architecture/DbContextUserAllowlist.txt` lists it. That file is the authoritative list of holders — read
it rather than trusting this page — and it has two sections: `permanent` for the legitimate set above, `migrate`
for what still has to move, grouped by feature area. Each entry states its reason. It is
shrink-only in both directions: an unlisted holder fails, and a listed type that no longer holds a context fails
as stale, so a migration deletes its line in the same commit.

The fence is type-based rather than a text scan, which is not a stylistic preference: the measurement it was
built from found files whose only mention of the context is a lowercase `dbContext` lambda parameter, and most
holders resolve it inside a method body instead of by constructor. NetArchTest reads IL through Mono.Cecil, so a
constructor parameter, a body resolution inside an async state machine, a lambda parameter inside a display
class, a static method parameter and a generic argument all count; the guard asserts that it still sees each of
those shapes, naming a live holder per shape. Compiler-generated nested types fold onto the type that declares
them, so an entry names something a reader can go and edit.

*Migration status:* the image rows, the conversation-upload rows, the identity queries and the tutorial state have
migrated; the chat path and knowledge are ruled permanent, which leaves the `migrate` section empty. A store that an
endpoint injects directly cannot simply be relocated into
`Client.Persistence` — `EndpointDependencyTests` forbids a `Persistence.*` constructor parameter anywhere in the
host — so such a store stays in `Client.Application` and the rows move behind a narrow `*RowStore` beneath it.

### DI + class house style

**Conventional constructors — no primary constructors on classes or structs.** Each dependency is assigned to a
`private readonly` field, and a dependency that is guarded is guarded with `ArgumentNullException.ThrowIfNull(x)`,
never `?? throw new ArgumentNullException(...)`; converting a primary constructor adds no guard that was not
already there, because a guard that did not exist is a behaviour change. This is a project convention, not a judgement about the language
feature: a uniform shape keeps the guard, the field and the injected name in one readable block, and keeps
constructor bodies (validation, derived state) available without a later rewrite from primary-ctor form.

A class whose constructor takes **many** dependencies is a responsibility smell. Converting it to a conventional
constructor makes that visible — which is the point; **report it, do not hide it** behind a terser syntax.
Decomposing such a class is its own reviewed change, never a drive-by inside a mechanical pass.

Classes are `sealed` by default. Options bind from config via the `*Options` pattern. Never read ambient time
(`DateTimeOffset.UtcNow`/`.Now`, `DateTime.*`) directly; inject `TimeProvider` (registered once in
`Client/ConfigureServices.cs`, no `?? TimeProvider.System` defaults) and call `GetUtcNow()`/`GetLocalNow()` —
enforced by `BannedSymbols.txt` (RS0030), documented in [Security & Privacy](12-security-and-privacy.md) §8.
The same file bans `Thread.Sleep` (await `Task.Delay` with the token instead) and `GC.Collect`; it applies to
production projects only, and 12 §8 carries the full list with each replacement.

`.editorconfig` sets `csharp_style_prefer_primary_constructors = false`, but IDE0290 does not flag a primary
constructor that already exists, so a source scan enforces the rule: `PrimaryConstructorConventionTests` fails on
any class or struct declaration that carries a parameter list (records are out of scope). It derives its coverage
from the solution and fences every project in it, plus the C# under `tools/`. There is no exemption list.
`ArgumentNullGuardConventionTests` fences the same files against the `?? throw new ArgumentNullException` guard.

### DTOs, records and type choice

**Default to a `sealed class` with `required`/`init` members.** That covers API request/response DTOs, SignalR hub
payloads, `Client.Application` service models, `Client.Persistence` store models and the shared `AI.Contracts`
types — everything whose job is to carry named values across a boundary.

A **`record`** is for a type that genuinely wants **value semantics**: it is used as a dictionary or `HashSet` key,
it is copied with `with`, or it is compared structurally (including by a test's equality assertion). When a record
is right, declare it **non-positional** — properties in a body, not a parameter list — so the member list, its
docs and its attributes stay where a reader expects them.

EF entities are classes: an entity has identity, not value equality.

**A response DTO and a hub payload take `required` on every member the server always writes.** Both are built
by the host and only ever read by a client, so a member with no sensible default is `public required T P { get; init; }`
and a member with one carries that value as an initializer instead. On the wire this is a tightening that costs
nothing — the host serializes with `DefaultIgnoreCondition = Never`, so it already writes every member — and it
buys three things: NSwag emits a `required` array for the schema, the generated hey-api types drop their `?:` and
the Zod schemas drop their `.optional()`, and a construction site that forgets a member is a compile error rather
than a silently defaulted value. The frontend consequence is a cost, not a bonus: a test fixture that builds a
partial literal of a generated DTO stops compiling, and a mocked response body that omits a member starts failing
response validation. Completing those fixtures belongs to the same change as the regenerated client. The one
exception is a member the serializer may leave out — `[JsonIgnore(Condition = JsonIgnoreCondition.WhenWriting…)]` —
which is never `required`, because the schema would demand the key the host is free to omit and the client would
reject the response; `RequiredMemberSerializationTests` refuses the combination.

**A request DTO never takes `required` on a member a client may omit, and never on one bound from the route or
query.** A `required` member turns a tolerated omission into a `JsonException`, which FastEndpoints answers as a
400 the caller never saw before — and no gate catches it, because the OpenAPI document happily describes the
stricter contract. Route and query members are worse than that: the JSON body is deserialized *before* the route
values are overlaid, so a `required` route-bound member rejects every request, including the correct ones. Request
DTOs therefore stay plain `init` members with initializers for their defaults.

**`required` is wrong wherever something the host did not write fills the object.** The modifier promises that
whoever builds the instance sets the member, and it holds only while this build is also the writer — which is why a
response DTO above takes it and everything below does not. Each failure below is a deserializer being held to a
promise a different writer made:

- A type `JsonSerializer` **reads back** from something persisted or foreign — a stored SQLite row, a journal or
  catalog file on disk, a response body from an external API, a `[JsonSerializable]` entry on a source-generated
  context that reads a request, or a type argument that reaches `Deserialize<T>` through a generic base class or
  generic method. That last one is the dangerous shape: at the call site the type is `T`, so nothing at the
  declaration says the type is deserialized at all. A document an older build wrote lacks the member, and a read
  that used to default it throws instead.
- An EF **`SqlQuery<T>`/`SqlQueryRaw<T>` row type**, which EF materializes by reflection, binding columns to
  members by name. `required` is a promise C# enforces at construction sites and reflection never reaches one, so
  the modifier is decoration — and because no C# code assigns the members, the type as a class fails the Release
  build with `S1144` on every unused accessor. The tell is `S1144: Remove the unused private set accessor` on a
  type you only ever see come out of a query.
- A SignalR **client** `On<T>`/`InvokeAsync<T>`/`StreamAsync<T>` registration against a hub **this build does not
  also write** — the hub protocol materializes `T` with the connection's own JSON options, which the node leaves
  unconfigured, and a missing `required` member throws inside the protocol, so the handler never runs and the event
  is dropped with no log line and no failing test. A client reading this host's own server-push payload is the
  opposite case and is fine: the host writes every member.
- Anything **nested inside** such a type, reached through one of its members: the same old document arrives there.
- A FastEndpoints **request** type or an inbound **hub-method argument**, per the paragraph above.
- A member the serializer may leave out — `[JsonIgnore(Condition = JsonIgnoreCondition.WhenWriting…)]` — which
  `RequiredMemberSerializationTests` refuses outright.

Only the last of those is caught by a gate; the others are caught by this rule or not at all. A type in that
position keeps a shape where every member is optional at the deserializer, which is what the positional `record`
form already gives it, so such a type stays positional and says so in the allowlist below.

**A positional `record` needs a reason, and the reason is written down.**
`PositionalRecordConventionTests` fails on any `record` of class kind that carries a parameter list unless
`XE-Local-AI-Engine.Tests/Architecture/PositionalRecordAllowlist.txt` lists that declaration; it reads source over
the same roots as the primary-constructor guard, because the positional form leaves nothing in IL that a
non-positional record does not. `record struct` is out of scope — a value type is what the positional form is for.
The allowlist is grouped by reason, and those groups are the whole set of reasons: the type is read back by a
serializer or nested in one that is, code **deconstructs** it positionally, it belongs to a **record inheritance
hierarchy** that converts as a unit or not at all, it hand-writes **`PrintMembers`** so `ToString()` keeps secrets
out of logs, it is a **request or hub contract**, or its **body reads a positional parameter** — legal in a record,
`CS0236` in a class. The list is shrink-only in both directions: an unreasoned declaration and an entry that no
longer matches a positional record fail the same test, so a conversion deletes its line in the same commit.

Converting a record to a class degrades a structural `AssertEx.Equal` on that type into a reference comparison
with no compiler warning, so such a conversion is judged on the full backend gate, never on the classes it
touched.

**Production code uses no tuples.** A tuple type (`(bool Ok, string Error)`, `Task<(…)>`, `List<(…)>`,
`ValueTuple<…>`, `Tuple<…>`) and a tuple-valued expression (a return, an argument, a collection element, a
LINQ projection, a dictionary key, `var x = (a, b)`) are both out: the shape gets a name. The default name is a
nested positional `readonly record struct` with the member's accessibility, named for what it carries
(`ParseOutcome`, not `Pair`): it keeps the tuple's value semantics and zero allocation, deconstructs at the call
site, and `record struct` is outside the positional-record rule above. A shape that carries a secret becomes a
`sealed class` so no generated `ToString()` can print it; a shape that crosses an interface or several types
goes to the folder's family file; a purely local projection is an anonymous type. What stays allowed is syntax
that only takes things apart: a tuple as the subject of a `switch`, a deconstruction target or swap
(`(a, b) = (b, a)`), `var (a, b) = call;`, `foreach (var (k, v) in dictionary)`, and positional patterns.
`NoTupleConventionTests` walks every enforced file's syntax tree and holds production at zero;
`XE-Local-AI-Engine.Tests/Architecture/TupleAllowlist.txt` grandfathers the test projects per file and is
shrink-only in both directions, so a test that loses a tuple lowers or deletes its line in the same commit.

### Absence: `T?`, `Try*`, outcome types and not-found exceptions

`T?` is not banned: with `Nullable=enable` and warnings as errors, a caller that ignores a nullable return fails the
Release build, a check an exception for an expected miss would lose. What is fixed is which shape each case takes.

1. **A lookup where absence is normal returns `T?`** and is named `Find*`/`Get*` (or `*OrDefault`), never `Try*`.
   Caches, registries and "is there a running turn" stay here, and so does every store lookup.
2. **`Try*` means `bool Try*(…, [NotNullWhen(true)] out T? x)`**, or `[MaybeNullWhen(false)]` for an unconstrained
   generic. An error out parameter takes `[NotNullWhen(false)]`. An out parameter is never assigned `null!` or
   `default!`.
3. **A mutation that can fail in more than one way returns an outcome type and never null**: an enum when the caller
   needs no payload (`ImageJobDeleteOutcome`), a closed record hierarchy when it does (`ProviderMapMutationResult`).
   No generic `Result<T>`. A mutation whose only failure is "not found" may keep `T?`. With rule 4 in place, rule 3
   covers the business failures that remain: wrong state, conflict, superseded.
4. **A missing client-supplied id throws.** An Application-service command or read by an id the client supplied throws
   the domain `*NotFoundException`, and the host maps it to 404. Every such type derives from the abstract
   `ResourceNotFoundException` (`Client.Persistence/Stores`, itself a `KeyNotFoundException`), and the one
   `ResourceNotFoundExceptionHandler` answers all of them with the bodyless 404 the endpoints used to send. Endpoints
   do not write `if (x is null) { await Send.NotFoundAsync(ct); return; }`. A hub has no exception handler, so it
   keeps its own catch and turns the exception into a `HubException`. The Training and Benchmark families keep their
   own handlers and wire bodies, and a bare `KeyNotFoundException` still reaches the default 500.
5. **`!` on a value that can genuinely be null is a defect.** Check it, or change the producing signature so it cannot
   be null.

`TryMethodConventionTests` (Architecture) holds rules 1 and 2 over the production assemblies, private members
included: no `Try*` method returns `T?`, `Nullable<T>` or a `Task`/`ValueTask` of one, and every nullable out
parameter of a `bool Try*` carries `[NotNullWhen]`, `[MaybeNullWhen]` or `[NotNullIfNotNull]`. A `Try*` that means
"attempt this and swallow the failure" may still return `void`, `bool`, `Task`, an outcome type or an enum. An out
parameter that is null on success as well (an absent optional flag, a skipped value) has no honest condition; it is
listed with its reason in `TryOutParameterNullOnSuccessAllowlist.txt` beside the test, and that list is shrink-only.

Before moving an existing exception onto `ResourceNotFoundException`, audit every `catch` and `is` check of its old
base type it can flow through: a `catch (InvalidOperationException)` that used to see it no longer does, and a
`KeyNotFoundException` filter now does.

### `ConfigureAwait` is contextual

`ConfigureAwait(false)` is written in the **library** projects — `Providers.*`, `AI.Agent`, `AI.Contracts` — which
may be consumed from a caller that has a synchronization context, and every awaited call in one carries it. It is
**not** written anywhere else: the host is ASP.NET Core, the launcher is a console process and the test host is
TUnit, none of which installs a synchronization context, so there the call is noise on every `await` with no
behavioural effect. The two halves are one rule with one enforcement point, `ConfigureAwaitPolicyTests`: it refuses
the token outright in every project that is not a library, and requires a configuration for every awaited call in
the ones that are. The library list in that test is closed, so a project added to the solution is an application
project by default and a new library project has to be named there on purpose.

The disposal of an `await using` **declaration** is outside the rule. Configuring it means letting the declared
variable become a `ConfiguredAsyncDisposable`, which stops the file compiling wherever that variable is then used,
so those declarations in the library projects keep the shape they have. That is also why the type-aware
analyzers are off rather than path-scoped: **CA2007** reports every one of those declarations — its own code fix is
known to produce code that does not compile — and **MA0004** reports the identical set, so neither can gate the
library projects and both stay `none` with that reason recorded in `.editorconfig`.

### Blocking calls and cancellation forwarding are enforced

Meziantou's blocking-call and cancellation rules are build errors in Release (`.editorconfig` sets them to
`warning`, `TreatWarningsAsErrors` promotes them): **MA0042** (a blocking call — `.Result`, `.Wait()`,
`GetAwaiter().GetResult()`, a sync `File`/`Stream`/`Process` API with an async twin, a `using` over an
`IAsyncDisposable` — inside an `async` method), **MA0045** (the same shapes inside a method that could become
async), **MA0079**/**MA0080** (`await foreach` without the in-scope token or `.WithCancellation(...)`),
**MA0040**/**MA0032** (a `CancellationToken` overload exists and the argument was omitted, with and without a token in
scope) and **CA2016** (the CA twin of MA0040, already a warning under `AnalysisMode=All`). Fix shape: `await`, `await
using`, the `*Async` twin, thread the token that is already in scope (`stoppingToken`, a hub's
`Context.ConnectionAborted`, the class's own CTS); pass `CancellationToken.None` explicitly only where no token is
architecturally available (a DI factory delegate, disposal) — the analyzers treat the explicit `None` as the
documented "intentionally not propagating" opt-out. A `#pragma warning disable MA00xx // <reason>` is allowed only where
the sync shape is forced by a contract — sync `Main` (Velopack), `IDisposable.Dispose` drains, a DI factory delegate,
a constructor, a third-party sync member (`TokenCredential.GetToken`, `IChatClient.GetService`), a sync event
handler, a zero-timeout `Wait(0)` poll — one reason per site, restored on the next line after the span. A text-literal
ban on `.Result` would hit the DTO properties named `Result`; these rules are type-aware, which is why they replace a
`BannedSymbols.txt` line.

### Custom Tools keep authoring, offering, and execution gates aligned

Custom Tools follow the same endpoint/service/store separation as other areas, but their executable safety checks
are intentionally shared across boundaries: `CustomToolService` validates authoring input, `CustomToolCatalog` reads
live persisted definitions and applies the node switch + enabled + acknowledged + approval gates, and each
`ICustomToolExecutor` re-runs execution-time guards. Do not move SSRF or executable-path validation into the React form
alone, and do not treat the desktop executable probe as authorization to skip `HostExecutableGuard.Validate()` at
launch. Secret configuration belongs in encrypted `config_json`; DTOs expose only the mask sentinel.

### Providers depend only on `Providers.Abstractions`

The provider layering rule is in [02-project-layout.md](02-project-layout.md). A distinct, self-contained
collaborator (its own interface + result + class) that has accreted at the tail of a large provider
service belongs in its own file (same folder/namespace).

The reverse direction is fenced too: a third-party runtime SDK belongs to the provider that owns it, and
`ThirdPartySdkBoundaryTests` keeps `Docker.DotNet`, `Azure.*` and `Microsoft.Identity.Client` out
of the host, application, persistence, agent and contracts layers. Nothing in the project
graph says so on its own, because those packages are referenced by `Client.Application` itself, so every such
reference compiles. That is why the rule is a source scan with its own shrink-only allowlist per SDK. The Docker
entries are the two `ADR 0004` sanctions.

A provider whose third-party SDK must not leak marks that `PackageReference` `PrivateAssets="compile"`, and
`LayerDependencyTests` fences a direct re-add in a consumer project the same way it fences `ProjectReference`s —
a per-project allowlist test alone does not stop a transitive compile-asset leak, because a `ProjectReference`
flows the referenced project's package compile assets by default.

A background job that builds its own chat client wraps it: every `provider.CreateChatClient(...)` call under
`Client.Application/Services` ends in `.WithProviderTelemetry()`, or that provider round emits no gen_ai span and
nothing else notices. `ProviderTelemetryWrapGuardTests` is a source scan that fails on a new unwrapped site and on a
deleted suffix; its one allowed exception is `ModelRoutingLocalChatClient`, whose client the interactive pipeline
already decorates. Why the wrapper exists: [Agent Mode](04-agent-mode.md).

### Placement is pinned by architecture tests, not by review

IDE0130 checks that a file's namespace matches the folder the file **already** sits in; it cannot tell you the
file is in the wrong folder. These rules in `XE-Local-AI-Engine.Tests/Architecture/` close that gap and fail the
build's test gate, not the reviewer's memory:

| Convention | Enforced by |
| --- | --- |
| A public **interface** in a `Providers.*` project lives in `…Providers.<Name>.Contracts`. `Providers.Abstractions` is out of scope — it *is* the contracts layer. | `PlacementConventionTests.ProviderPublicInterfaces_ResideInTheProviderContractsNamespace` |
| A public **`*Options`** class in a `Providers.*` project lives in `…Providers.<Name>.Options`. | `PlacementConventionTests.ProviderOptionsClasses_ResideInTheProviderOptionsNamespace` |
| In the host: a FastEndpoints endpoint lives in a `.V1` namespace, a `*Mapper` in `.V1.Mappers`, an `IValidator` in `.V1.Validators`. | `PlacementConventionTests.ClientEndpointsMappersAndValidators_ResideInTheirVersionedNamespaces` |
| A service implementation file under `Client.Application/Services/{AgentHome,Benchmarks,Capacity,Development,DocumentIngestion,Inference,Integrations,Knowledge,Models,Training,WorkSessions}/` declares the service and nothing else — its records and enums go in a sibling `*Models` / `*ServiceModels` / `*Contracts` / `*Dtos` file. | `ServiceModelColocationTests.ServiceImplementationFiles_DoNotAlsoDeclareContractTypes` |
| A production `.cs` file declares one top-level type, unless it is a family file, an `IFoo`+`Foo` pair, one type beside only enums and delegates, enums only, or an `I<Name>.cs` contract bundle. | `FilePlacementConventionTests.ProductionProjects_DeclareOneTopLevelTypePerFile` |
| **File size**: a production `.cs` file stays at or under 1000 lines. A file already over it is listed in `FileSizeAllowlist.txt` with a ceiling (its size when listed, rounded up to a multiple of 50) it may not pass; the list only shrinks, and `XE_FILE_SIZE_SHRINK=1` lowers the ceilings. A file that grows past the limit is split at a real seam in that commit, or the split is rejected with a recorded reason. | `FileSizeRatchetTests.ProductionFiles_StayUnderTheLineLimitOrTheirCeiling` |
| **No single-implementation interface** in `Client.Application`: an interface it declares has two production implementations, an `IEnumerable<T>` consumer, an implementation outside `Client.Application`, or a test that substitutes or fakes it. Anything else is listed with its reason in `SingleImplementationInterfaceAllowlist.txt`, shrink-only. | `SingleImplementationInterfaceTests.ClientApplicationInterfaces_HaveMoreThanOneImplementationOrAListedReason` |
| A **test class is not a support host**: no file reads `NameTests.Member` from a `*Tests` class declared in another file; the shared member moves to a support type. Today's edges sit in `TestClassHostAllowlist.txt`, shrink-only. | `TestClassHostConventionTests.NoFileUsesATestClassAsItsSupportHost` |
| An endpoint class is alone in a file named after it; no plural `*Endpoints.cs` may declare one. | `EndpointConventionTests.EveryEndpointTypeIsDeclaredInExactlyOneFileNamedAfterIt`, `…PluralEndpointFilesAreOnlyTheNamedGroupingExceptions` |
| A concrete store that a publishing decorator wraps (`GraphWorkflowStore`, and `AgentWorkSessionStore` pre-emptively) is named only in the DI module that registers it, so no caller resolves the undecorated store and skips its events. | `ConcreteStoreConstructionArchitectureTests.ProductionCallers_NameAConcreteStoreOnlyWhereItIsRegistered` |
| The model-provider map is reached only through `ICoordinatedModelProviderMapStore`: `IModelProviderMapStore` / `ModelProviderMapStore` are named only by the facade and its DI module, and that module registers the shared lock domain and coordinators. | `ProviderMapCoordinationArchitectureTests.ProductionCallers_CannotBypassCoordinatedProviderMapFacade`, `…ProductionComposition_RegistersSharedCoordinationDomainAndFacades` |

`PlacementConventionTests` is **ArchUnitNET** (`TngTech.ArchUnitNET`, test-project only) over compiled IL; it
sits alongside NetArchTest, which pins dependency *direction* between assemblies rather than placement inside
one. The rest read source, because IL records no source file and file identity is the whole point of those
rules. `ServiceModelColocationTests` covers the `Services/` folders it names and nothing else;
`FilePlacementConventionTests` covers every production project against a shrink-only allowlist of the debt it
inherited; `EndpointConventionTests` takes reflection over the compiled host as ground truth for which types are
endpoints, and has no allowlist at all.

Concrete implementations are **not** required to sit under `Implementation/`: providers legitimately keep
root-level DTOs, enums, exceptions and value records (`LlamaBinary`, `GpuVariant`, `LlamaRuntimeException`, …),
and no rule forces those to move.

### Comments and XML documentation

Docs and comments are part of the code's surface: they are read far more often than they are written, and an
oversized one is skipped rather than read. The budgets below are limits, not targets — the best comment is the
one the code made unnecessary.

**`//` comments.** One line preferred, **two consecutive lines maximum**, on its own line above the code it
explains. Say *why*, not *what the next line already says*. A `/* */` block is for a file header, never for
explanation. **No commented-out code** — git has it (Sonar S125 already fails the Release build on it).

**XML documentation.**

| Element | Budget |
|---|---|
| `<summary>` | one sentence, ≤ 240 characters |
| `<param>` / `<returns>` / `<value>` | ≤ 160 characters, and **only when it adds information** the name does not |
| `<remarks>` | only for non-obvious behaviour; ≤ 5 content lines / 600 characters on an ordinary member |
| whole doc block | more than **15 doc lines** on a normal member; the ratchet below counts it like the other four, so an existing one stays until its batch cleans it and a new one fails the gate |

Use `<inheritdoc/>` instead of copying an interface's docs onto its implementation. A doc block that has grown
into a design article belongs in `docs/wiki/` or an ADR, with the member's doc reduced to a sentence and a
pointer.

**No history narration.** "Previously we…", "changed in…", a commit SHA — git records that. Design history goes
to `docs/adr/`; architecture goes to `docs/wiki/`. A historically-worded invariant is **rewritten** as the
present-tense rule it actually states, not deleted.

**No delivery labels.** A comment carries no delivery label or id (phase, round, slice, finding id): keep the fact and
drop the label, because `scripts/docs-inventory-check.py` cannot catch a bare id and this rule is the only guard.

**A remaining TODO states what, why, and a reference.** A bare `TODO`/`FIXME`/`HACK` fails the Release build
(S1135); the fix is to describe the present limitation directly, or to link the ADR/issue that owns it — not to
reword the marker.

**A deliberate simplification is marked `simplified:`.** A comment that admits a cut corner with a known ceiling —
a process-wide lock, an O(n²) scan, a flat heuristic — names that ceiling and the upgrade path behind the
`simplified:` keyword, and the keyword stays neutral because no optional tool, editor or agent product name belongs
in product code, tests, gates or instructions.

**Suppressing a static-analysis finding is the last step, in this order:** understand what the rule is telling
you → fix the root cause → verify the finding is gone → only then suppress, at the **smallest** scope
(`#pragma` around the one span, restored on the next line, or a `[SuppressMessage]` on the one member) **with a
reason**. A file-wide or project-wide suppression, or one with no reason, is a defect.

**Four shapes that satisfy a budget while being wrong.** A `///` block carries at most one `<summary>` and at most
one `<remarks>` — a second of either is a split doc, not a longer one. A `<seealso>` is a pointer, not a slot for
prose: it carries a `cref` or an `href` and no body. A block that explains a member in `<remarks>` also names it in
a `<summary>`, unless it is an `<inheritdoc>`; a block of `<param>`/`<returns>` tags alone continues documentation
that lives elsewhere and is fine. Every block is well-formed XML, and here the scan and the compiler agree:
`Directory.Build.props` sets `GenerateDocumentationFile` — which is what makes IDE0005 (unnecessary `using`) run at
all — so csc parses every block and a `<remarks>` closed by `</summary>`, an orphan closer or a bare `&` is a build
warning (`CS1570`) as well as a ratchet item. `CS1591`/`CS1573`/`CS1572` are suppressed there because they contradict
the rules above; every other XML-doc diagnostic (`CS1574`, `CS0419`, `CS1587`, `CS1734` included) is a build error.

`CommentBudgetConventionTests` ratchets all five budgets and all four shapes over every solution project plus
`tools/`, against `XE-Local-AI-Engine.Tests/Architecture/CommentBudgetAllowlist.txt` — one `file|rule|count` line
per file and rule, recording how many items in that file break that rule today. A file with no line for a rule must
measure zero. The list is shrink-only in both directions: measuring more than the count fails, and measuring less fails as
stale, so the commit that cleans a file lowers or deletes its line in the same change and the room cannot be spent
twice. After a cleanup batch, `XE_COMMENT_BUDGET_SHRINK=1` rewrites the whole file — it lowers counts, drops
emptied entries, never adds a key, never raises a count, and always fails afterwards, so a regeneration can never
be mistaken for a green run.

The scan reads source text: no analyzer in the three active families measures the length of a summary or the
height of a comment run. Comment recognition comes from `SourceCommentStripper`, so a `//` or `///` inside a
regular, verbatim, interpolated or raw literal is content and never an item.

*Migration status:* the ratchet is live and holds the whole tree. Production measures zero for the four shape
rules; test projects carry the ratchet only.

### Tests: TUnit, not xUnit

Backend tests are **TUnit** (`[Test]`) on Microsoft.Testing.Platform, with a project **`AssertEx`** helper
(`AssertEx.Equal/NotNull`) and **NSubstitute** for mocks — **no** xUnit/Shouldly/FluentAssertions/Moq.
Reach for a substitute only after the real thing and the repo's fake seam (`FakeOpenAiGateway`,
`RecordingHubMessageSender`, MSW) have been ruled out, and never for the gate, cipher or migration the test exists
to verify — [17-writing-tests.md §1a](17-writing-tests.md#1a-test-principles). Every test class carries exactly
one `[Category(TestCategories.…)]`, enforced by `TestCategoryConventionTests` —
[17-writing-tests.md §1b](17-writing-tests.md#1b-test-categories).
Running and scoping tests: [17-writing-tests.md §6](17-writing-tests.md#6-running-what-you-changed).

---

## Frontend (React / `XE-Local-AI-Engine.Client.React`)

### Components and hooks are named function declarations

**A component is `export function ComponentName(props: ComponentNameProps)`** — a named function
declaration with a named export. Not an arrow-function const, not `React.FC<…>` (zero occurrences in the
tree), not a default export. The two `export default function` components are strays, not a second school.

Two sanctioned exceptions:

- **`export const Foo = memo(function Foo(props: FooProps) { … })`** for a component that needs render-skip
  memoization — keep the inner function named so stack traces and Devtools still say `Foo`. Reference:
  `core/chat/components/MessageParts.tsx`, `core/ui/components/CodeBlock/CodeBlock.tsx`.
- **A Zustand store hook stays `export const useFooStore = create<T>()(…)`** — it is a factory invocation,
  not a declaration; do not "fix" one back to `function`. Every other hook is `export function useFoo()`.

### Props are an `interface <Component>Props`, colocated

**The props type is an `interface` named after the component, declared in the component's own file** —
nearly every component does this and `type FooProps = …` does not appear, so do not introduce it. A bare `interface Props`
is drift: name it after the component.

Export the interface only when another file imports it. **Open decision:** many of them are exported and
nothing mechanical separates a genuinely shared one from a leftover, so this page states no rule on pruning
them. Likewise `Readonly<Props>` is a minority stricter-typing choice with no majority behind
it — neither adding nor removing it is a violation today.

### Feature-folder layout

`src/features/<x>/{pages, components, models, api, hooks, queries, stores}`. Placement rules:
- **Domain types, reducers, and action unions → `models/`.** A `FormState`/`FormAction` union, a
  `PartDraft` shape, or a stream-state type declared inline in a component belongs in the feature's
  `models/` folder. **Component-local `*Props` interfaces stay colocated** — idiomatic, not a violation.
- **No `mutations/` folder.** Despite the generic template, this repo has none — `useMutation` hooks are
  colocated in each feature's **`queries/`** folder alongside reads.
- **No API/data-fetch logic inside components** — it lives in `queries/`, `stores/`, or the generated
  client.
- **A feature's `components/` folder is flat: `components/Foo.tsx`**. A
  `components/<Parent>/` folder exists only to hold the sub-parts of a decomposed parent component, not as
  the default shape for a single component.
- **A shared `core/` component gets its own folder: `core/**/components/<Name>/<Name>.tsx`**, with its test
  and any `.module.css` beside it. Reference:
  `core/ui/components/FullHeightPage/FullHeightPage.tsx`. The two halves of the tree follow different rules
  on purpose — match the half you are editing.
- **No `index.ts` barrels** anywhere under `src/features` — import the file directly.
- **There is no `types/`, `utils/`, or `constants/` folder** in any feature, and adding one starts a fourth
  category. A domain type goes in `models/`, a helper sits beside its only
  caller or in `core/` when shared. `api/` exists in four features only.

### Imports use the `@/` alias; their order is Biome's output

**Import across folders through the `@/` alias, never a `../../` climb** — the codebase has no two-level relative
imports. A single `../` to a sibling inside the same feature is fine.

**Import order and `import type` placement are `biome check --write` output, not a style choice.**
`organizeImports` is on with explicit `:PACKAGE:`/`:ALIAS:`/`:PATH:` groups and `useImportType` is an error,
so Biome decides top-level `import type { … }` versus inline `{ type X }` per import. Do not hand-tune
either; a reordering diff means the file was not formatted.

### Data layer = the hey-api generated client, not hand-written axios

Keep `src/core/api/generated/` **read-only**. After contract changes regenerate the spec and client from root
with `OPENAPI_LIVE_SCRIPT=openapi scripts/openapi-live-check.sh`. `pnpm run openapi:check` reads the saved spec.
Use the generated
`*Options()` / `*Mutation()` TanStack adapters from `@/core/api/generated/@tanstack/react-query.gen`
(e.g. `features/mcp/queries/useMcpServers.ts`). The generated options wire the **shared axios instance +
TanStack Query `AbortSignal` automatically** (`src/core/api/Generated.runtime.ts`) — do **not** thread
`signal` by hand or write bespoke request functions. Every generated call throws (the client plugin sets
`throwOnError: true`), so pass no per-call flag. A Zod response-shape mismatch arrives as a raw `ZodError`; the shared
error sinks (`apiErrorMessage`, `getErrorStatus`, `describeError`) turn it into a generic sentence, a non-retried 422
and a redacted breadcrumb, so a feature neither wraps nor catches it.

### Forms are manual — no form library

There is **no schema-bound form library** in the dependency set. Forms are controlled Mantine
inputs in local `useState`, validated by a **shared Zod schema on submit**, with `fieldErrors` state; a
dialog-hosted form exposes `submit()` via `useImperativeHandle` so the dialog footer button drives
validate-then-submit. Reference: `features/agents/components/AgentDefinitionForm.tsx`.

### State: server in TanStack Query, UI-only in Zustand

Server data lives in TanStack Query and is **never mirrored** into a store. Zustand stores hold only
ephemeral UI state, use a **nested `actions: { … }`** object (the shape to write for a new store
anywhere), and are read with **one atomic selector per value**
(`useStore((s) => s.actions.x)`). `useShallow` is **deliberately unused** (0 occurrences) — avoid object
selectors rather than reaching for it. Reference: `features/mcp/stores/McpManagementStore.ts`.

Some stores predate the nested shape and expose flat top-level action fields — `core/layout/stores/SidebarStore`,
`core/locales/stores/UserLanguageStore`, `core/theme/stores/ThemeStore`,
`core/ui/components/TablePagination/useTablePaginationStore`, `features/model-fit/stores/CpuFallbackBannerStore`,
`features/node-settings/stores/RuntimeUpdateBannerStore`. **Open decision:** converting them is an API change at
every call site and nothing has decided it is worth doing, so they are a documented exception, not a bug.

**Push first, poll only as a bounded fallback.** Server state the node itself changes reaches the SPA over a SignalR
hub (wiki 09), and the REST GET hydrates once on mount. A `refetchInterval` needs one of four reasons, named in a
comment at the call site: (a) a sampled value with no event (`model-fit/resources`); (b) the fallback while the hub is
degraded (the hub hooks hand out the fast `pollIntervalMs` only then), with at most a floor of 60 s or slower behind
a live hub as the net for a change no event announces; (c) an active job no hub covers; (d) a page-scoped view
of state that changes outside the SPA and has no hub, at 5 s or slower. It is never a fast poll beside a live hub that
invalidates the same query, and app-wide only under (a) or (b). The backend half is the same idea: an in-process
waiter wakes on a signal and keeps a timer only as a slow safety sweep.

### An unsaved-changes guard on a search-param page needs `allowSameRoute`

`useUnsavedChangesGuard({ isDirty })` blocks every navigation, including one that only rewrites a search
param. On a page whose selections live in search params — the [Graph Workflows](21-graph-workflows.md)
editor is the one that hit this — that turns clicking a node into a leave prompt. Pass `allowSameRoute: true`
there: it compares pathnames and blocks a real route change while letting a same-route search-param write
through. The default is unchanged, and the other seven callers do not set it.

### Auth / error interceptors live once on the shared axios instance

The generated client’s `auth` sets the bearer on secured calls. `src/core/api/axios/Interceptors.ts`
updates existing bearers, handles 401 refresh and drops Content-Type for FormData. Keep this logic shared.
User-facing toast/error strings route through `react-i18next` keys with an `apiErrorMessage`
fallback.

### `pnpm run lint` is the gate; `react-doctor` is advisory

The enforced gate is `pnpm run lint` (`tsc --noEmit` + `biome` + `stylelint` +
`CheckEventCurrentTargetInUpdaters`) and must be green. Over production `src/` (tests, test folders and generated
code excluded) Biome enforces `noExcessiveLinesPerFile` at 500 lines (blank and comment-only lines do not count)
and `noNestedComponentDefinitions`. The files over 500 lines today are turned off in their own `biome.json`
override; `scripts/BiomeFileLengthOffList.test.mjs` fails when a listed file is back under the limit, so that list
only shrinks. `pnpm run knip` runs Knip twice: the default run, and a production run (`--production`, the `!`
patterns in `Knip.ts`) that reports a production export only a test imports. Its baseline
`config/knip-production-baseline.json` is shrink-only; a deliberate test seam carries `@internal`. **`npx react-doctor` is advisory only** — its
score has no overlap with the gate; a low score with green lint means "review the findings," not "build
broken." Config is `doctor.config.jsonc` (JSONC for comments; a `.json` with `//` fails biome).

### Load-bearing suppressions — do not "fix" these

Some findings are intentional idioms carrying a justification comment; removing the suppression
reintroduces a real bug:
- **`effect-needs-cleanup`** on the shared-connection SignalR hub hooks (`useSchedulerHub`,
  `useModelFitSchedulerEvents`, `useRuntimeResidencyHub`) — the cleanup is real but hidden behind a shared
  refcount (`hub.release()` + `connection.off(...)`); the rule only recognises teardown of a connection
  created inline in the effect.
- **`async-await-in-loop`** in the chat SignalR transport (`NodeChatConnection`, `NodeChatStreamTransport`,
  `NodeChatStreamGuard`) — wire-order sequential awaits; parallelizing would race one connection.

### God-component decomposition is a reviewed pass, not a drive-by

Large orchestration components (`chat/pages/Chat.tsx` and peers) carry `no-giant-component` suppressions
with justifications. Decomposing them changes render structure and is regression-prone — do it as its own
reviewed change with lint + test + build run, preferably starting from a component whose sub-parts already
exist in-file (a mechanical extract, as done for `ImageModelManager.tsx`).

### Styling: Mantine props first, `.module.css` next, inline `style` last

**Reach for Mantine's style props (`mt`, `p`, `gap`, `w`, …) first** — they are the dominant mechanism by an
order of magnitude. Escalate only when they cannot express the thing:

1. **`.module.css`** for pseudo-selectors, keyframes, and React Flow node styling — the handful of modules in
   the tree are almost all canvas nodes in `graphWorkflows`.
2. **Inline `style={{ … }}` only for a genuinely computed value** (a measured offset, a progress width). A
   static inline style object is a Mantine prop that has not been written yet, and such sites are the app's largest
   style drift.

**UnoCSS utility classNames are not this app's convention.** They belong only to the app
shell's static layout classes (`core/layout/components/Layout/Layout.tsx`). Do not introduce them in a feature.

### Responsive layout: breakpoints come from `LayoutBreakpoints.ts`

**Never write a breakpoint literal.** Every cutoff lives in `core/layout/constants/LayoutBreakpoints.ts`
(`COMPACT_CONTROLS_BREAKPOINT`, `DESKTOP_NAV_BREAKPOINT`, `DESKTOP_NAV_MIN_HEIGHT`, `TWO_PANE_BREAKPOINT`), and its
sibling test pins them to the Mantine theme so a theme change fails loudly instead of drifting the shell apart.
The desktop shell (sidebar + desktop header) is one predicate, `isDesktopShell(width, height)`: theme `lg` wide AND
tall enough, so a portrait tablet and a phone in landscape get the mobile shell. `isCompactViewport(width, height)`
marks where a page must spend the least on chrome (chat composer overflow menu, node-settings section select). Branch
on these, never on `DESKTOP_NAV_BREAKPOINT` alone; and remember a page beside the sidebar has ~250px less than the
viewport, so a grid that adds columns at `md` usually wants `lg`.

Three mechanisms cover the app; copy the one that matches what has to change:

- **`SimpleGrid cols={{ base, sm, lg }}`** when a card or list grid only needs to reflow. Reference:
  `features/home/pages/Home.tsx`.
- **`useWindowDimensions` compared against a named `LayoutBreakpoints` constant** when the layout swaps a
  whole subtree (a pane becomes a Drawer) and the VIEWPORT really is the space in question. Reference:
  `core/layout/components/Layout/Layout.tsx`. Mantine's `visibleFrom`/`hiddenFrom` is used in one file
  (`features/node-settings/components/NodeSettingsUsageRatesCard.tsx`, three call sites), for a pure show/hide
  at `sm`: fine for CSS-only visibility, not the pattern for swapping a subtree. `useMediaQuery` is not used at
  all — it reads asynchronously and flashed the wrong layout on first paint.
- **`usePaneLayoutMode` (`core/ui/components/ResponsivePaneLayout/`)** for the three-pane pages. It measures
  the page's own container with a `ResizeObserver` instead of the viewport, because the panes sit inside the
  app shell: the sidebar and the content padding take ~250px first, and the sidebar collapses with no window
  resize at all. The page makes the decision ONCE for the surfaces the PAGE owns and hands the same boolean to
  its Drawers, its header toggles and `ResponsivePaneLayout`; the viewport constant survives only as the
  fallback while the container is still unmeasured. The threshold is derived from the grid's own track sizes,
  so it cannot drift from them. That decision does not reach inside a pane, though: a pane that is responsive
  in its own right still reads the viewport for itself — the chat embedded in the work-session grid does
  exactly that, in `features/chat/components/ChatDisplayShell.tsx` (its message list, against
  `TWO_PANE_BREAKPOINT`) and `ChatInputArea.tsx` (its composer's context-usage readout).

**A list of records is a `ResponsiveTable`.** A page or section list with per-row actions uses
`core/ui/components/ResponsiveTable/`: the striped table wherever it fits or the desktop shell is up, one card per row
(primary column as title, actions as a wrapping button row) when its own container is narrower than `minWidth`, so
no action hides behind a horizontal scroll on a tablet or phone. Reference: `features/mcp/components/McpServerList.tsx`.

**Other wide content owns its own horizontal scroller.** The shell clips both axes (`Layout`) and `FullHeightPage`
deliberately clips X, so an analysis grid, an inline table inside a form or detail view, or a diagram wider than its
pane must carry its own `Table.ScrollContainer` or `ScrollArea` — otherwise it is silently cut off, not scrollable.
Dialogs scroll vertically only (`DialogShell` holds its content to the dialog width), and every Popover, Menu and
Combobox dropdown is capped to the viewport by a theme default, so neither needs per-site sizing.

### Tests: colocated, `renderWithProviders`, role queries in new tests

**Test files are colocated `*.test.tsx` beside the file under test and use `describe`/`it`** — zero
`__tests__/` folders, zero bare `test()`.

**A component test needing Mantine theme or TanStack Query context uses `renderWithProviders` from
`src/test/RenderWithProviders.tsx`.** A hand-rolled `MantineProvider` + `QueryClientProvider` wrapper
duplicates it; the test files that still do are the drift, not the pattern.

**In a new or touched test, prefer `getByRole`/`findByRole` where the element has a semantic role** and keep
`getByTestId` for elements that genuinely have none. This is forward-looking only: existing `*ByTestId` sites
outnumber role queries roughly twelve to one and **are not to be rewritten in bulk** — nothing lints this, and
a loose role match fails a test silently.

### No user-facing string is a literal

**Every user-facing string — text node and attribute alike — goes through `useTranslation()` / `t()`.**
Attribute strings (`label`, `placeholder`, `title`, `aria-label`) are already free of literals; JSX text nodes
are the remaining gap. Module-scope `i18next.t()` is reserved for non-component formatters that cannot call a
hook (`core/formatting/TimeFormatting.ts`).

`<Trans>` is unused here. A string with embedded markup is currently split into separate keys — introducing
`<Trans>` as a third pattern is a team decision, not a drive-by.

---

## See also

- [02-project-layout.md](02-project-layout.md) — project inventory, dependency graph, layering rule.
- [09-api-and-hubs.md](09-api-and-hubs.md) — FastEndpoints route families, hubs, OpenAPI→hey-api.
- [10-react-client.md](10-react-client.md) — React client architecture.
- [13-testing-and-validation.md](13-testing-and-validation.md) — the gates these conventions ride on.
- `docs/agent-knowledge.md` — the hard-won traps.
- `.editorconfig`, `Directory.Build.props`, `doctor.config.jsonc` — where the auto-enforced rules live.
