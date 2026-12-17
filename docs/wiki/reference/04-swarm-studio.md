# Swarm Studio

Start with [team setup in Agent Mode](../04-agent-mode.md#6-swarm-studio). Each workspace belongs to its
creator. The same team can work independently, pass a draft to a reviewer or revisit a shared problem.

## Continue with the same team

Choose **Keep this team for more rounds** during setup. In an existing workspace, pause before the first turn
or finish the current work. Then select **Rounds** and **Enable continuing rounds**. Existing answers and spent
attempts carry over.

A round gives each selected participant one assignment. Order the participants before choosing inputs.
**Earlier answers this round** waits for specific participants. **Previous round answers** starts on round two
and requires the immediately preceding result. If that result disappears, review the inputs before starting
again.

| Advancement | When work stops |
| --- | --- |
| **Manual** | The current assignments finish. Edit the next assignments and select **Prepare next round** when ready. |
| **Repeat with limits** | The first applicable limit stops new work. Set one or more totals for rounds, assignments, attempts or elapsed seconds. |
| **Run until stopped** | The saved assignments repeat until you intervene, a review comes due or a resource or permission check stops work. |

Totals include work already spent. Elapsed time includes pauses. Each claimed answer, summary batch or document
analysis batch uses an attempt, including a failed one. **Review every N rounds** pauses at multiples of that
number. Closing the browser leaves the node running. Pause before editing the saved assignments. After a
restart or pause, confirm automatic continuation again.

If an input disappears after work starts, pause and resolve outstanding decisions. **End this round** withdraws
unfinished assignments and keeps published answers and spent attempts. Review removed inputs, then prepare a
new round. Use **Past rounds** to inspect earlier answers and their warnings.

## Run a tabletop session

Start in **Manual** so you can make a choice after each scene.

1. Give a narrator a longer reply limit and a rules reviewer a shorter one. Give the reviewer access to the
   narrator’s answer. Give the narrator access to the reviewer’s previous answer for feedback from round two.
2. In **Confirmed state**, record location and inventory under **Environment**. Choose each value’s audience,
   then select those values for the relevant assignments in **Rounds**. Keep private clues separate.
3. Review the scene. Confirm changes yourself, then prepare the next round. To correct a value, edit it or
   restore an older version as a new one. An agent’s proposal needs your confirmation.
4. Use **Private memory** to inspect the narrator’s summary. **Rebuild from originals** rereads eligible
   original answers. **Forget summary** discards the working summary and leaves published answers in place.

**Rounds** shows only the confirmed values each participant can still use. Removing a source or revoking a
grant can remove a value from the assignment even when the original audience still appears in its history.
After cancellation, **Withdraw value** withdraws the current version and keeps the workspace cancelled.
You can still inspect available versions, but you cannot confirm or restore a value.

**Private compaction** controls how each participant uses its own history. Automatic compaction makes space
during authorized work. **Compact now** finishes without starting another assignment. **Off** uses only recent
answers that fit. Check the coverage and omitted turns before relying on a summary.

Summaries can lose details. **Pause on a drift warning** can flag repeated answers, missing required document
references or mismatched fact references. A plausible wrong answer can still pass these checks. Keep important
facts in confirmed state and review the originals periodically.

## Ask specialists to review one document

1. Give two readers distinct instructions, such as extracting dates and checking figures. Give an editor
   permission to read both answers.
2. In **Sources**, paste text, upload a supported file, select a copied workspace file or search a Knowledge
   collection. Check the extracted text. Select only the participants allowed to use the material, including
   downstream readers of derived answers.
3. In **Rounds**, give each specialist the document and select **Use only selected inputs**. Leave their peer
   inputs empty. Give the editor the two earlier answers. You can omit the document from the editor’s
   assignment.
4. Check coverage and cited sources on each task. Compare answers against the originals before confirming a finding.

**Full text** requires the selected input to fit. **Analysis in batches** reads consecutive ranges and reduces
them to notes for the final answer. Read coverage describes what the model received. It cannot guarantee the
notes retained every detail. **Excerpt** and **Search results** cover only selected passages. Knowledge search
uses local text matching. Recheck a source after its document changes.

Use **Setup templates** to save reusable role instructions and input relationships. Review the contents before
saving. Opening a template replaces the setup form. Choose models and review recipients again. The new
workspace starts paused with fresh identities. Add documents and confirmed values separately.

## Membership

Pause the workspace to **Invite participant**. Select the definition, model, reasoning effort and
objective. A new participant starts with no grants to other participants' results. Grant access explicitly.

You can let one ready participant request a child. Review the proposed objective and the parent's binding
before accepting. If the request depends on material the child cannot read, withdraw it and prepare an
assignment with shareable inputs. An accepted child can exchange results with its parent under the selected
grants. It cannot request another child, use a tool or contact an external provider. It shares the family's
remaining turn budget. In a continuing session the child expires after at most 30 minutes or at an earlier
session deadline. A turn that uses the child's work shares that deadline, even when the parent runs it.
Retiring a parent also retires its children. The node withdraws dependent work and access and preserves the
journal. In continuing sessions the next round frees retired slots. Spent attempts still count.

Keep one regular participant available to prepare the next round. If the board or roster is full, advance
before replacing that participant. A replacement needs room for its first assignment in the session limits.

## Messages and shared state

The owner can send one message to up to four recipients or select a route on an assignment.
A route can deliver a result as a message, delegate to one available participant or update a named
blackboard or environment value. Participants need a grant from the sender. The node records the
author from the committed attempt and treats the content as untrusted data. A message cannot change
its route. Shared values use schema version 1. Each update checks the previous version of that key.

A listening assignment wakes for a matching sender, publication or key. Waiting uses no inference slot.
Routed messages expire after 1 to 30 minutes if left unread. Commit records which attempt consumed each delivery.
Revocation invalidates the affected live references, including dependent answers. The active board admits
32 posts, up to eight per sender per minute. Continuing sessions track up to 32 distinct blackboard and
environment keys. After a round ends, expired keys retain their latest version without occupying message
slots. You can update those keys or send unrelated messages. A thread allows four hops and four replies per parent.
Circular waits are rejected. A configured deadline wakes an idle group even when no messages arrive.
A routed value can serve as a proposal. Only the owner can add a confirmed value to the next assignment.

## Turn limits

Leave limits empty to inherit them. Workspace defaults apply first. A participant can override individual
fields. In **Turn limits**, pause and wait for active turns to finish. Set values for the round, then
override them for specific participants. A turn keeps the limits it claimed. Context includes instructions,
input, history and the reserved reply. The actual model window and node policy can reduce available space.
A reply limit includes reasoning on providers that charge it there. It does not guarantee a response length.

## Execution and recovery

Up to eight groups can be active. A group can use two simultaneous turns when the provider and measured
capacity allow it. Each participant uses its own history. Ordinary turns have no tools or skills.
Each turn checks its participant and the authors of its inputs, including private history. A changed definition
or missing model blocks affected turns. Creation, resume, automatic round advancement and invitations check
the active roster. See [turn limits and model checks](04-application-services.md#swarm-turns-and-approvals).

Studio reports device-wide utilization, RAM and VRAM, resident models, admitted slots and per-turn timing.
Preview fragments are cumulative and keyed to the exact attempt. After reconnect the client compares the live
snapshots with the committed task identities and reads the journal from its cursor.

**Pause** interrupts queued work and lets running turns finish. **Cancel work** closes the workspace and keeps
published results. Revoking a grant interrupts active work and invalidates affected inputs and derived history.
After a node restart, inspect interrupted work and resume explicitly. Each retry gets a new attempt ID.

### Storage and rollback

The active board stays bounded. Past rounds, retained answers and the event journal still take disk space.
An open run can pause when the node has too little space to continue. Check available storage before long runs.

The node encrypts archive and template payloads. The rollback guard in `AddSwarmContinuity.Down` refuses to
drop saved archives or templates and rejects revision numbers the earlier schema cannot represent. Keep the
[pre-upgrade backup](../08-data-and-persistence.md) if you might need to return to the older version.

## Publication and access

`SwarmArtifacts` stages up to 16 KiB of plain text by default or up to 1 MiB for a configured local turn in a
verified encrypted blob. `SwarmStore.CommitAsync`
checks the workspace version, owner, pinned definition versions and revision parent inside a SQLite transaction.
It commits the task, revision, deliveries and event together. Startup removes old unreferenced blobs before dispatch.
In **Files**, the workspace owner can copy a valid Work Session artifact into a private workspace. Check the
session, audience and digest before confirming. The service rechecks the live Work Sessions setting and the
source version. A copy can contain up to 1 MiB, subject to the session limit. It survives later replacement
or deletion of the source. Ordinary Work Session saves still replace the previous same-name artifact.
Studio previews supported UTF-8 text. Other content downloads as an opaque file under a generated name.

**Share this revision** gives one participant access to one revision. In **Files**, use **Shared revisions**
to withdraw a specific participant’s access even after that answer leaves the current board.

A publication subscription delivers
future results from an authorized sender. `SwarmTopics` records a delivery for each subscription and moves
its cursor when the recipient commits a result. If the recipient cannot fit the full answer, check the
turn limits and retry. A large or binary file copy supplies a notice. Add readable files in **Sources**
for text analysis. Only the owning operator can read or control the workspace.
`SwarmAssignments` checks the current grants through inputs, deliveries and private history. Revoking a
reference or deleting a revision blocks future use of dependent results. Deletion keeps a journal entry
and removes the encrypted bytes. Copies already released elsewhere follow the destination's retention rules.

**Release to session** sends a retained copy to node operators. It targets one draft or paused Work
Session and rejects a conflicting name. `SwarmStore` commits both records together and announces the change
after commit. The workspace journal retains transitions. Live answer fragments bypass chat resume.

**Keep private reference** records a finding, hypothesis or decision about an exact task revision. To share
a copy, select a named, existing collection and **Publish to node knowledge**. Check the revision digest
and confirm node-wide access and retention. The default collection is unavailable here. Indexing uses
the node's existing ingestion queue. Studio shows duplicates, indexing failures and deleted documents.
Withdrawing a reference blocks further promotion. Removing an already published copy requires deletion
at the destination.

## Approvals and uncertain results

On a paused board, select a ready assignment without a route, wait or child request. In **Approvals**,
prepare one request. Review the exact arguments or input revisions, target, audience and digest. Select
**Approve once** and resume. Waiting for approval uses no inference slot. Approval expires after five
minutes. A change to the source, binding or permissions can invalidate the request before dispatch.

An external provider receives only the task and eligible input revisions. In continuing sessions you cannot
send a different participant’s answer, private sources or confirmed state to a provider or tool. Tool arguments
must match an
offered tool and its schema. Check the [provider and tool limits](04-application-services.md#swarm-turns-and-approvals)
before approving an operation.

After a disconnect or restart, check the journal before taking another action. An uncertain operation
might have reached its destination. Check there first, then select **Record as reviewed**. The node never
resends an uncertain operation automatically. **Return to local model** requires an explicit decision.

## Live display summaries

The node setting `Swarms:AllowReasoningSummaries` defaults to false. When enabled at startup, a registered
Responses model with declared reasoning support can offer a display summary. Approve the request and
select **Show live summary** during the attempt. Only the owner can watch. One reader can receive new
summary fragments at a time. Disconnecting, revoking or finishing discards the live view. A new connection
requires a new subscription. The node does not save these fragments or expose raw model reasoning.
See [security and privacy](../12-security-and-privacy.md#private-swarm-actions) for the enforcement points.


## Local routes

Use the `/api/local/v1/swarms` prefix. `LocalApiRoutes.Swarms` defines the paths. All workspace reads and
commands check the signed-in operator. Send the expected version and a new operation ID for each command.
Use the same ID and body when retrying the same request after a lost response.

| Method | Path after the prefix | Purpose |
| --- | --- | --- |
| GET, POST | Root | List or create workspaces |
| GET, POST | `/templates` | List or save setup templates |
| DELETE | `/templates/{templateId}/versions/{version}` | Delete the selected template version |
| GET | `/{workspaceId}` | Read the board and eligible confirmed value IDs by participant in `factIdsByParticipant` |
| POST | `/{workspaceId}/commands` | Change a workspace |
| GET | `/{workspaceId}/events` | Read events after a sequence |
| GET | `/{workspaceId}/rounds/{ordinal}` | Inspect a past round |
| GET | `/{workspaceId}/revisions/{revisionId}` | Read one authorized artifact revision |
| GET | `/{workspaceId}/memory/{participantId}` | Read the participant’s private summary |
| POST | `/{workspaceId}/sources/{operationId}/{expectedVersion}` | Upload one multipart file |
| GET | `/{workspaceId}/sources/{sourceId}/parts/{index}` | Read one extracted text part |
| GET | `/{workspaceId}/facts/{factId}/versions/{version}` | Read a confirmed version |
