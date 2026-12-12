# Architecture and code map

CommandDeck runs as a user daemon. A small bridge translates persistent stdio
JSON Lines from the QML frontend to the daemon's Unix-domain socket. Search,
indexing, persistence, network requests, and action validation stay in C#.

```mermaid
flowchart LR
  UI[Quickshell / Omarchy QML] -->|JSONL stdio| BR[commanddeck bridge]
  BR -->|Unix socket / JSONL| APP[commanddeck daemon]
  APP --> DB[(SQLite + FTS5)]
  APP --> OS[Linux / Hyprland / optional providers]
  APP --> EXT[Isolated extension processes]
  APP --> AI[Explicit AI providers / sandboxed assistant]
```

## Project ownership

| Project | Owns |
|---|---|
| `CommandDeck.Core` | Domain records, configuration, query algebra, search coordination/ranking, protocol and permission contracts |
| `CommandDeck.Infrastructure` | SQLite, filesystem indexing/watchers, Linux providers/actions, AI transports, native clipboard, extension isolation/brokers |
| `CommandDeck.App` | Composition, runtime lifecycle, daemon/socket server, bridge, CLI, search/result leases, assistant and extension sessions |
| `CommandDeck.PackageHelper` | Optional separately installed, Polkit-authorized package service |
| `CommandDeck.ExtensionProtocol` | Independent extension wire contracts and validation |
| `CommandDeck.Extensions` | Experimental author SDK; no dependency on daemon assemblies |
| `CommandDeck.Extensions.Testing` | In-memory author tests using the real SDK; no daemon dependency or isolation claim |
| `CommandDeck.ExtensionTools` | Experimental project creation/build/package/development tools |

The backend and the public extension packages target `net11.0`.
The app is designed for Native AOT. JSON wire types use explicit serialization
contexts. `Directory.Packages.props` and lock files keep dependency versions
reviewable.
Core links the extension item-ID limit from ExtensionProtocol as shared source,
without adding an assembly dependency. List item IDs have the same 256-byte
UTF-8 limit when published and when sent back for activation.

Extension runtime composition constructs one launcher, journal, connection service,
secret resolver and development service. Management, sessions and search receive
their collaborators explicitly. Registry mutation, artifact storage, contributions,
settings resolution and durable data have separate owners. Session launch/cleanup,
child requests, publication and remote confirmation likewise have separate owners;
the session facade retains phase, lifetime and current displayed view.

## Start reading here

- `src/CommandDeck.App/Cli/Program/Program.cs` dispatches executable modes; `Program.Help.cs`
  lists CLI commands.
- `src/CommandDeck.App/Runtime/CommandDeckRuntime/CommandDeckRuntime.Factory.cs` constructs owned
  resources; `RuntimeResources.cs` handles construction rollback and disposal.
- `src/CommandDeck.Core/Search/Coordination/SearchCoordinator.cs` coordinates providers.
  Query/filter/ranking contracts live beside it.
- `src/CommandDeck.Infrastructure/Storage/Catalog/SqliteCatalog.*.cs` owns catalog SQL.
  `SqliteLauncherPreferenceStore.*.cs` owns launcher personalization.
- `src/CommandDeck.App/Runtime/Assistant/AssistantRuntime.*.cs` owns assistant lifecycle
  and state; tool admission and trust are separate daemon services.
- `src/CommandDeck.App/Protocol/` owns socket/server framing and operation handlers.
- `qml/common/Launcher/CommandDeck.qml` owns the shared overlay; the Omarchy and standalone
  directories provide thin host adapters.
- `tests/CommandDeck.Specs/` groups backend specs by feature; each group's
  `Program.*Registrations.cs` files are its test inventory. `Program.cs` remains
  the shared executable entry point.
  QML event journeys live under `tests/CommandDeck.QmlSpecs/`.

## Storage and authority

Direct `Microsoft.Data.Sqlite` access provides explicit migrations, catalog
metadata, FTS5, usage, preferences, and bounded operational state. Catalog rows
are rebuildable; preferences and private stores have different retention rules.
Do not assume rebuilding the index resets personalization or credentials.

The daemon creates typed actions and binds invocation authority to current
results/sessions. QML renders and requests actions; it does not receive arbitrary
shell strings to execute. Extension features negotiate compatibility; declared
permissions and current grants separately govern effects. AI model text and
tool results cannot approve themselves or raise trust.

The daemon keeps at most 4,096 presented results across clients, including
preview-generated rows. Each store gives a result a fresh invocation reference
and a two-minute monotonic lifetime and moves it to the newest position; reads
do not renew it, and overflow evicts the oldest entry. An expired or evicted
result requires a new search before invocation or customization.

Clipboard capture observes policy changes through a store-owned signal published
with the capture epoch under the store lock. Disabled and paused capture wait for
that signal; retention runs separately on expiry deadlines. The native helper
waits on Wayland, content and eventfd descriptors, with timeouts only for outstanding
work. Cancellation also wakes its nonblocking transport I/O, so partial input and
full output pipes cannot keep a shutdown alive. Failed helper starts and short-lived
sessions retry with exponential delays from one to thirty seconds; a policy change
ends the wait immediately.

Bounded processes use Linux `prlimit` address-space limits when available. The
wrapper installs both limits before executing the target and fails without running
it if enforcement fails. RSS sampling remains the fallback when a finite limit has
no kernel wrapper; unlimited runs need no sampler. Output bounds, deadlines and
process-group cleanup apply in either case.

See [search](search-and-ranking.md), [security](security.md),
[AI](ai.md), and [extension contracts](extensions/README.md)
before changing these boundaries.

Indexed-folder preferences use migration 22; quicklink preferences follow in
migration 23. Quicklink edits update user records, exclusions,
search rows, and any fallback reset in one SQLite transaction. Only quicklink
rows are republished. Full-index publication reads the current preferences in
its publication transaction, so an older scan cannot restore removed links.
The Settings quicklink controller serializes writes and queues actions during
refresh; repeated refreshes share one pending reload.
Dispatch waits for protocol readiness, including the reconnect probe. Quicklink
alias lookup uses a partial expression index, so unrelated catalog rows do not
add search work. Frontend alias rules and validation messages are generated from
the backend validators by `scripts/generate-reference-docs.sh`; backend and QML
tests share URL, host, alias, and error-message cases in
`tests/fixtures/QuicklinkUrls.js`.

Catalog schema versions 20 and 21 link item rows to FTS rowids and persist title
and metadata search inclusion. Applied migrations keep their existing version
numbers. Initialization rejects a newer ledger before changing journal mode or
creating bootstrap tables. Projection repair preserves excluded fields, stale
path paging uses the path index, and explicit optimization vacuums only when
at least a quarter of the database pages are free. Scheduled optimization uses
a bounded FTS merge. Activation checkpoints do not wait for active readers.

Schema version 26 groups existing catalog rows by source and kind once.
Triggers update the counts in the same transaction as inserts, deletes and
changes to either field. Status, inspection and source discovery read those
counts. Full publication and purge temporarily remove the delete trigger
inside the writer transaction to let SQLite clear each index in bulk.
A rollback restores both the counts and the trigger. Keep a database backup
before upgrading if an older binary will need to read the catalog.

Schema version 27 rebuilds the item table and its indexes in one transaction.
SQLite allocates local rowids for storage. The unique, non-null text stable ID
still identifies an item in preferences, history, aliases and search. FTS
rowids are preserved. The case-insensitive ID index covers applications only,
and the extractor index omits the duplicate path string. A one-digit JSON
number encodes the exact five root-default policy entries. Bits 1, 2 and 4
represent title, path plus metadata, and content plus configuration. Custom
rules and other provenance retain their full JSON. Reads expand the code
before returning policy details. The upgrade needs temporary space for the
new table, indexes and WAL. A failed copy rolls back with its ledger entry.

On Linux the background indexer halves its write budget when the ten-second
pressure average reaches 5% for I/O or 1% for memory. The OS continues to
manage swap and filesystem discard. Active catalog searches also reduce the
rate. Independent journal work shares an estimated page budget and an 8 MB
allowance for estimated extraction and staging. A single directory move or
rename stays atomic even when it exceeds that budget. Background directory
scans temporarily allow a 32 MiB cache for the file-backed TEMP database.
The stage closes its private TEMP database before returning the connection
to the pool. Reusing the free pages of a previous full scan can force SQLite
to journal those pages again on each staged insert.

The private staging tables group incoming background items into deferred
transactions with a 4 MB payload estimate and a secondary 2,048-item limit.
A single larger item stays intact. Only TEMP changes during these transactions.
The durable journal owns the change until publication succeeds. Restart
discards any incomplete stage and replays its events. The admission estimate
also includes the bytes of bodies and configuration keys being retired.

Path updates use the unique stable ID index to resolve duplicates during
enumeration. A full scan builds this temporary index in one sort after the
last batch. This avoids journaling scattered index pages in every batch.
Duplicate IDs abort the scan before the catalog writer is acquired.

The daemon uses SQLite WAL snapshots for versioning. The final transaction
applies only the staged paths. Its commit record switches item pages, grouped
counts and the entire FTS index, including BM25 statistics, together. A stable
ID can keep its catalog rowid while taking a new FTS rowid. Deletions use the
recorded FTS link. No global rowid cutoff or shared index of hidden postings
is needed. The publishing handle temporarily allows a 48 MiB page cache.
The ceiling rises to 96 MiB at an estimate of 40 MB and to 192 MiB at
110 MB to reduce WAL checksum rewrites after cache spills. Full scans
estimated at 160 MB or more may use up to 352 MiB when the runtime reports
at least 16 GiB available and the pressure check is clear. The publisher
restores the old limit and releases the cache when publication finishes.

On 64-bit Linux, catalog connections select a private wrapper of SQLite's
unix VFS. It delegates the existing locking, sync and shared-memory methods.
The wrapper meters synchronous write requests for staging, incremental
publication, full scans, scheduled FTS merges and checkpoints. A 4 MB burst
and 26 MB/s refill limit each catalog's
short bursts. Scattered small writes are charged at least 4 KiB because a WAL
checksum rewrite can dirty a whole page. This limits requests issued to the
filesystem. Linux process and device counters can still differ. The sustained
budget is reserved outside the writer transaction. The final atomic commit
can hold SQLite's writer lock longer while its physical writes are paced.
WAL readers continue to see the previous version until commit.

Automatic scans and requested full rebuilds share the recovery budget.
They publish the staged rows in one transaction. The idle maintenance worker
merges FTS segments in bounded steps. After commit the publisher reserves
the copy cost, runs a passive checkpoint and attempts a nonblocking WAL
truncation only when the copy finished. Cancellation after commit leaves
the checkpoint to the retry worker.

During publication the first overlapping bookmark, alias, hidden item or
history mutation opens a private SQLite database beside the catalog.
It copies the six personalization tables and attaches the published catalog
read-only. Search, Home and subsequent edits use that snapshot. SQLite
commits each foreground operation with FULL synchronization. Triggers
record the affected keys. Once the catalog writer releases its lock, the
daemon copies the final values for those keys back in one transaction,
including on rollback of an index update. Changes to launcher settings,
quicklinks, AI preferences and agent preferences wait asynchronously for
this handoff before opening the catalog writer. Cancellation stops a queued
change. A failed merge wakes waiting requests with an error and preserves
the durable edits for retry on the next publication or restart.

The catalog stores a random recovery token before allowing concurrent
edits. The merge replaces it in the same commit, so a restart can recover
an acknowledged edit once even if the process died before file cleanup.
The index excludes the entire `.index-` family. For backup, stop the daemon
and keep the database, WAL and adjacent `.index-personalization-*` files
together. Preserve the basename and private permissions. After an abrupt
stop, reopen with this version to finish recovery before using a backup
tool that copies only the catalog.

Catalog connections replace automatic foreground checkpoints with a commit
hook that wakes a background worker. It inspects the WAL after the commit,
checks the normal 1,000-frame threshold and coalesces retries. A separate
reader protects the publication until the checkpoint budget is available.
When another reader pins WAL pages or cancellation follows commit, the worker
retries with a delay of up to four seconds. Startup checks for outstanding
frames too. Admission defers a subsequent background publication if unresolved
frames plus the estimate exceed 64 MB. A single larger change can proceed once
earlier work clears. This estimate does not cap an individual transaction or
unrelated foreground writes. The latest remaining frame count is independent
of cumulative attempts. An empty event queue alone does not imply a clean WAL.

Bulk removals and insert-only batches aggregate count changes by source and
kind under the writer lock. The transaction temporarily drops the relevant
count trigger. For both operations it also rebuilds the partial quicklink alias
index. Its JSON expression can otherwise cause SQLite to journal file rows
a second time. Rollback restores the indexes, triggers, counts and rows
together.

Directory and overflow rescans stream into file-backed staging before one atomic
publication. Mixed file/directory batches publish together, including FTS rowid
links and search inclusion. Traversal caches directory policy while revalidating
the path before content reads and after them. Changed ignore files refresh the
rules and recheck previously entered ancestors. Native timestamps remain Unix
milliseconds without a calendar-range conversion. The journal group-commits
pending events. A durable open-window marker forces reconciliation after a reboot could have lost
unflushed events. Offline metadata comparisons remain size plus modification
time, and a failing root no longer abandons the remaining roots.

ProtocolRoutes owns each operation's handler family and connection admission.
Handlers receive the existing owner-bound request context and fail closed for
unserved operations. ClientSession depends on IClientLifecycle: revoke client
authority, cancel and drain requests, close extension sessions, then release
client state. Daemon-owned assistant turns survive ordinary disconnects. Pacman
preview and helper commit compile one shared database identity definition.

On Linux, each index root owns an inotify instance and one shared reader sleeps
until events or shutdown. Only directories admitted by traversal policy consume
tree watches. Nested roots are watched once; watch-limit failures preserve the
indexed snapshot and report remediation. Resume and reindex rebuild the watcher
set from current root identities, including roots that appeared later.
Resume journals events while rewalking healthy roots to cover directories
moved in during a pause. It rechecks external policy inputs after registering
their watchers and clears the durable pause per successfully covered root.
External rule watchers track directory identity. A failed instance retires
before its affected scopes are rescanned. A late error from a retired
watcher cannot remove its replacement. Newly armed watchers recheck the
observed rule fingerprints after both normal indexing and resume.
A retargeted root still requires a shared generation rebuild.
A sorted range lookup limits policy pruning to the
changed subtrees and shared control files registered by those subtrees.

Folder edits commit preferences, coverage revocation, and a durable reindex flag
in one transaction. A background worker coalesces edits into a full scan.
Discovery and extraction run outside the catalog gate; publication reacquires
the gate and checks cancellation. Later edits cancel the old generation.
Startup resumes pending work in the background, so the daemon can serve Search
and Settings while extraction runs. Incremental publication pauses until the
full scan completes; watches continue buffering events. Purge and repair cancel
the pending worker and hold incremental publication in that runtime until an
explicit full scan or a later folder edit. The durable rebuild flag remains set
during that hold.

Overflow recovery replaces affected tree watches before scanning, includes
interrupted overlapping roots in that scan, and preserves other roots' buffered
events. Journal acknowledgement follows successful publication. Folder scans
leave pending events for the incremental worker after publication. A changed
canonical root requires a full catalog scan. Watch admission
rechecks canonical ancestry before adding a kernel watch or enumerating children.
Directory counts are local diagnostics; the wire contract is unchanged.

Native clipboard pipes each own one reusable I/O worker with a bounded queue.
Indefinite pipe waits leave shared workers available for control acknowledgements.
The host cancels and joins transport operations before stream disposal joins these
workers and releases their cancellation descriptors.

Client AI ordering and preflight transport admission share an internal revision
gate. Each owner keeps its own revision and advances it at its existing boundary.
A waiter rechecks after admission, and disposing a lease twice releases it once.
Assistant authority remains owned by AgentAuthority.
