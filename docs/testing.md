# Testing strategy

Testing must protect:

- search semantics and ranking;
- privacy exclusions;
- action safety;
- current protocol correctness and drift before the first public release;
- SQLite/FTS behavior;
- AOT/trimming compatibility;
- Omarchy focused-monitor/focus behavior;
- provider failure isolation;
- x64/ARM64 packaging.

A passing JIT unit suite is not sufficient for a Native AOT desktop service.

```mermaid
flowchart TD
  E2E[Omarchy/Hyprland end-to-end]
  AOT[Native AOT smoke and package tests]
  INT[Integration: SQLite, filesystem, socket, subprocess mocks]
  COMP[Component: providers/indexer/protocol]
  UNIT[Unit: parser, ranking, calculator, path policy]
  UNIT --> COMP --> INT --> AOT --> E2E
```

## Choosing verification

| Change | Check |
|---|---|
| Documentation | Verify claims against source, check referenced commands and local links, and run `git diff --check`. |
| Backend behavior | `scripts/test.sh` (Release executable specs). |
| C# formatting and imports | `dotnet format CommandDeck.slnx --verify-no-changes --no-restore`, in addition to behavior checks. |
| QML behavior | `scripts/test-qml-components.sh` (Quickshell component assertions and Qt 6 real-event tests); lint changed QML with Qt 6 `qmllint`. |
| Current protocol or source/filter registry | `scripts/generate-protocol-contract.sh`, then backend drift specs and affected QML checks. |
| Broad repository validation | `scripts/validate-repository.sh`. |
| Native AOT or delivery | `scripts/publish-aot.sh linux-x64` and the applicable installed acceptance checks. |

Choose checks that can detect defects in the changed behavior. After they pass,
repeat or broaden them only for a new change, failure, or unresolved concern.
For UI changes, the
[keyboard and mouse rules](../CONTRIBUTING.md#keyboard-first-mouse-complete-ui)
still apply. For security boundaries, retain the relevant rejection and containment
fixtures. Report the commands actually run and their results; prior reports
remain evidence only for their recorded snapshot.

`dotnet scripts/validate.cs PROFILE` composes the existing gates and writes
`build/validation-profile.json` with passed, failed, and skipped outcomes. Profiles:

| Profile | Required scope |
|---|---|
| `partial` (default) | Existing repository gate; unavailable desktop tools are explicit skips. |
| `qml` | Focused QML lint, Quickshell components, and Qt 6 real-event tests. Quickshell, both Qt tools, and Omarchy's `qs.Commons` module are mandatory; the Omarchy CLI is unnecessary. |
| `desktop` | Repository gate with no backend skips, plus mandatory Quickshell, Omarchy validation, Qt 6 lint and event runner. Existing test-count floors still apply. |
| `extensions` | Repository gate, author test kit, independent SDK consumer, and host/child sandbox journey; Bubblewrap is mandatory. |
| `aot` | Repository gate followed serially by linux-x64 AOT publish/smoke on a native x64 Linux host. |
| `linux` | Repository gate once, followed by all extension and Native AOT checks; Bubblewrap and a native x64 Linux host are mandatory. Desktop tools remain optional. |
| `all` | All of the above; excludes installed desktop and privileged-helper acceptance. |

Use `--preflight-only` to inspect tool requirements without executing suites; its
report is tool availability evidence only. `dotnet scripts/test-validation.cs`
checks missing-tool failure/skip behavior and Linux check composition in child
processes. Extension wire/SDK changes require `extensions`; host/native-lifetime
changes also require `aot`.
QML changes require `qml`; plugin integration additionally requires `desktop`.
Set `OMARCHY_PATH` to an Omarchy checkout containing `shell/Commons/qmldir` when
the module is not installed at `/usr/share/omarchy`. Helper changes require backend contracts and
separately authorized installed Polkit/disposable-machine acceptance. The tracked
GitHub Actions workflow runs the combined `linux` profile and a separate `qml` job
on pushes to `main`, ready PRs, and manual dispatch. Draft PR jobs are skipped;
marking a PR ready starts validation. Feature-branch pushes do not duplicate PR
runs. Build, backend specs, formatting, and quality checks execute once per run.
The QML job provisions Quickshell and Qt in Arch, pins Omarchy's shell module,
and starts headless Sway for the production layer-shell surface. It also exercises
buttons under Qt's generic platform theme. The Linux job provisions a user
systemd manager, a session bus, and Bubblewrap for real child isolation.
Each job uploads its applicable validation evidence. Desktop acceptance
requires its own environment. Local scripts
and the workflow do not establish remote branch protection or required checks.

## Executable specifications

`tests/CommandDeck.Specs` is a console test harness without a test-framework
package. Specs are registered explicitly in `Program.*Registrations.cs` and
run through `dotnet run`, not test-runner discovery. The suite covers search
and ranking, real SQLite contention, indexing/watchers, process/socket/CLI
behavior, actions, provider contracts, privacy, and the embedded assistant.
Use the registrations and current output for the test inventory and counts.
Changing test frameworks is a separate decision, not a prerequisite for adding
coverage.

Source files are grouped by feature under the project directory:

| Folder | Scope |
|---|---|
| `Core/`, `Harness/` | Core contracts, architecture/generated-reference checks, test selection/reporting |
| `Calculator/` | Calculator engine and exchange rates |
| `Search/`, `Catalog/`, `Indexing/` | Queries, ranking/corpora, personalization, SQLite, filesystem/index policies |
| `Actions/`, `Workflows/` | Typed actions, desktop launches, projects, snippets, picker, previews, and the install scripts and release archive |
| `Ai/`, `Agents/` | Direct AI, assistant authority/lifecycle, Codex and CLI backends |
| `Clipboard/` | Capture, native transport, storage, views, and actions in separate subfolders |
| `Extensions/`, `Packages/` | Extension contracts and package catalog/helper boundaries |
| `Protocol/`, `Runtime/` | CLI/socket operations, request and runtime lifetimes |
| `Providers/`, `Performance/` | Built-in providers, HEY/Herdr, and opt-in benchmarks |

`Program.cs` stays at the root. Partial-class filenames and namespaces are
preserved; moving a file does not change its spec names or category. Place new
tests and their feature-specific fixtures beside related tests. The SDK includes
subfolder source files automatically, and the file-size guard scans recursively.

Use `dotnet run --project tests/CommandDeck.Specs -c Release -- --list` to list
names in deterministic order. `--filter TEXT` selects case-insensitive name
substrings; `--category Core` selects the registration group. They can be combined.
`--results PATH` writes JSON with each selected name, category, duration, outcome,
full failure diagnostic, and prerequisite skip reason. `executed` counts passed
and failed tests; `skipped` is separate. `--require-no-skips` (or
`COMMANDDECK_REQUIRE_NO_SKIPS=1`) fails when a selected fixture cannot run.
Unmatched selections fail. All fixtures remain serial,
including environment and log-sink fixtures; list mode executes no fixtures.
The harness sets `COMMANDDECK_HEY=off` before any fixture, so runtimes under
test never use the developer's own HEY CLI; HEY specs inject their own runner.

Specs place temporary files in a fresh `tmp/` run directory on the checkout's
filesystem, so SQLite fixtures do not compete for shared `/tmp` tmpfs capacity.
Each disposable run directory carries a `CACHEDIR.TAG` so a daemon watching
the checkout can skip the fixture tree even across its nested Git boundary.
The tag applies only to the owned run directory. Explicit fixture roots below
it still exercise normal indexing. Set `COMMANDDECK_SPEC_TEMP_ROOT` to choose
a different parent.
Use `SpecTemporaryFiles.CreateDirectory` and `SpecTemporaryFiles.PathFor` for
fixture names. Unix endpoints use `SpecTemporaryFiles.SocketPath` (or `PathFor`
for `.sock` files) under a private, short `/tmp/cds-*` directory, independent of
checkout length. Private Wayland fixtures use `CreateSocketDirectory` for their
runtime sockets; databases remain on the checkout filesystem. The harness removes
both directories on normal exit, Ctrl+C, and SIGTERM and reports filesystem free
bytes for SQLite I/O/full errors. On the next run it reclaims marked directories
older than one day only when their exclusive owner lease is unlocked. Live runs,
unmarked directories, and directory symlinks are left alone.
Child fixture directories nest beneath that run, including children deliberately
terminated by crash tests. Sandboxed children receive only that synthetic writable
root. Home-authority fixtures use it when it is under the user's home; otherwise
they retain a dedicated home fixture to preserve the trust-boundary test.
An empty `.git` directory isolates fixtures from the checkout's ignore rules,
while each indexing fixture still supplies and tests its own rules.

QML event readiness uses `DeadlineTestCase` conditions and comparisons with a
30-second minimum deadline; failures include observed values. Component journeys
use the same deadline and report search, focus, geometry and request state.
Their windows reject compositor pointer input through an empty input region;
QtTest still sends real key and mouse events directly to the production controls.
Negative checks observe an interval deliberately, and the slow search-retention
regression deliberately crosses two minutes. These are elapsed-time contracts,
rather than readiness sleeps. The component harness has a separate 300-second
hang limit, configurable with `COMMANDDECK_QML_COMPONENT_TIMEOUT`.

Fixtures must contain synthetic data only. Never commit a real home directory,
browser database, prompt, token, or private config. Security boundaries are
covered by rejection and containment specs; see
[the threat model](threat-model.md#verification-boundaries) for what they do and
do not establish.

### Clipboard idle and teardown checks

The native clipboard journey uses a synthetic Wayland server and samples the
helper's voluntary context switches while idle, then exercises receive deadlines,
backpressure, cancellation, serving and reuse. Its Shutdown cases leave input
pipes open, including an incomplete frame and a full output pipe; successful exit
must come from the control request. The same journey runs against the published
binary through `--clipboard-native-aot` during AOT validation.

The helper expires a source after two seconds without readable content, with a
separate 60-second total transfer bound that also applies under output
backpressure. Ready bytes and EOF are handled before inactivity expiry, and full
event queues wait for capacity or control without an inactivity timer. The
five-second offer deadline bounds waiting for admission and the next offer
request; an active receive uses the two receive deadlines instead.
The native journeys require the full 16 MiB transfer to complete, including under
CPU contention, while stalled and continuously trickling sources must still be
cancelled.

Separate child fixtures measure idle capture while disabled, paused and active,
and bounded process execution with finite kernel limits and unlimited memory.
The limits fixture reads the child's real soft and hard limits. A Bubblewrap
fixture hides `prlimit` only inside its child namespace and verifies that the RSS
fallback stops an allocating child; an unavailable sandbox is reported as a skip. Retention uses the
store's existing `TimeProvider` to advance expiry and timer deadlines, checking the
database directly so read-time pruning cannot conceal a missing scheduled pass.
These fixtures do not access the desktop clipboard or establish installed compositor
behavior.

### Protocol contract

`tests/fixtures/protocol/current-contract.json` and
`docs/generated/current-protocol-contract.md` are generated from the Core
operation/message constants plus source/filter registries. Run
`scripts/generate-protocol-contract.sh` after an intentional current-contract
change; the executable drift spec rejects stale artifacts and unknown QML
operation literals.

Before the first public release, these fixtures describe only the current
tree: Core, daemon, bridge, CLI, and QML move together, and no old/new client
matrix is required. The first public release establishes the baseline from
which explicit compatibility fixtures and upgrade tests are added.

### Extensions

Extension session specs run the real SDK through an in-process launcher, without
Bubblewrap or systemd; the `extensions` validation profile separately checks
confinement.

The author test package references only the SDK and protocol. Its conformance
specs exercise the real SDK; `scripts/test-extension-testing.cs` independently
packs the local preview feed and runs LocalDraft.Tests under .NET 11 in managed
and Native AOT modes. Renderer golden fixtures retain normalized pre-refactor
payloads, including paging, forms, images, deep stacks and Back. The address-policy
spec compares the prior implementation at CIDR boundaries and across seeded IPv4,
IPv6 and mapped-address samples; changing the policy requires an explicit decision.

### Assistant

The embedded assistant has four test layers.

1. **Contract specs.** Trust levels, preference bounds, package-name grammar,
   argv validation, the generated `config.toml`, the Bubblewrap and
   transient-unit argv, the credential store, the context broker's protected
   paths and grant identity checks, the command tool's plan and digest, and
   the trust service's challenges and leases run without any process.
2. **Fake App Server specs.** An in-process JSON-RPC peer scripts model lists,
   login routes, thread and turn lifecycles, tool calls, user-input requests,
   failures, interrupts, and declined server requests. The Codex adapter is
   driven end to end, including credential copy-back and runtime-home wipe,
   with a fake `codex` binary that only reports its version.
3. **Socket specs.** A scripted `IAgentBackend` replaces Codex through the
   runtime's test seam. The specs prove that turns stream under one request,
   continue when a client disconnects, park questions for a second client,
   expose Home rows, reuse the safe output path, reject forged trust changes,
   and reset authority on disable.
4. **QML and CLI.** Component assertions and real-event tests cover the
   controller, the conversation surface, the settings section (specs select
   the page they exercise with `showPage`; a tab fence keeps focus inside the
   dialog, which the twenty-Tab spec now proves on a short page), and the
   Escape ordering. A process-level spec covers `commanddeck agent` and the
   doctor checks.

Two things are not automated and stay owner tasks: the Codex tool inventory
probe against a real login, and the privileged helper's Polkit prompt plus the
disposable Arch install proof, which need the helper installed with `sudo`.

### QML

Display sizing has a production-function matrix in `tst_display_sizing.qml`:
every 5% zoom step and Width/Height choice from 80–140%, font scales 0.8–2,
laptops/desktops, equivalent logical workspaces, ultrawide, portrait, 720p, and
constrained fallbacks. It checks the maximum fitting 5% step, independent
text/control metrics, panel-size and font-size monotonicity, and top-inset
adaptation before scaling down, preserving fitting standard and narrow layouts
unchanged. The legacy profile has independent parity cases for every old preset across that
matrix, including constrained layouts. It keeps the a1b1ec8 text/control metrics,
fixed insets, panel clamps and Settings rounding; only Recommended adapts its
top inset and fits its metrics. At 2304×1296 with a 2160-pixel mode and a 14-pixel
shell font, legacy xlarge retains 21-pixel body text and 96-pixel rows. A fitting
maximum excludes scrolling; zero means no offered percentage fits.

An asynchronous FileView fixture covers frontend startup before daemon migration,
completed external reads and pending local writes. The viewport event regression
keeps footer Help focused while resizing into and within scrolling mode.

Window/theme tests cover full-strength text zoom, requested values surviving
geometry changes, and launcher descriptions/maximums while Settings is open.
Real-event tests cover dragging during live resizing, reset focus, the dimmed
track above the maximum, profile-aware accessible text, Width/Height reset focus,
and keyboard/mouse selection through the full range. The production-host journey
measures the existing work area before adding its 48-pixel exclusive zone, so desktops with existing bars
and desktops without reservations both check the extra reservation. It also
verifies that another monitor gaining focus cannot resize the presenting window.

Render the shared production calculation and controls across logical geometry
and raster-density combinations with:

```bash
dotnet scripts/check-display-sizing.cs
dotnet scripts/capture-gallery.cs sizing --width 2304 --height 1296 --dpr 1.666667 --percent 150 --font-scale 1.25 --panel-width 140 --panel-height 120 --output build/sizing-review
```

The matrix writes 36 configurations and 252 PNGs under
`build/display-sizing-matrix/`, with containment checks on launcher, Settings,
the filtered Layout card, help, actions, confirmation and extension surfaces.
Help and Actions checks use their own visible controls and include ancestor
clipping viewports. It compares rendered layout and text measurements across DPRs and checks PNG pixel dimensions
to confirm Qt applied each raster density. Larger panels must show more rows or
a wider preview with unchanged text and row size. Gallery Settings also checks the fitting-limit
marker and accessible description, including the 105% maximum at 1280×720.
A DPR changes raster density, not logical geometry.
The production-host journey also checks full-screen backdrop coverage with a
real top-bar exclusive zone and Ctrl+0 preserving the legacy sizing profile.
These isolated renders and compositor checks do not establish real desktop fractional
scaling, installed input routing, physical readability, or output hot-plug.

QML event journeys live in `tests/CommandDeck.QmlSpecs/tst_*_events.qml`, with
shared controls in `EventPathFixture.qml` and shared setup in
`EventPathTestCase.qml`. Other focused `tst_*.qml` suites remain alongside them.
The Quickshell component harness in `shell.qml` delegates assertions and fixtures
to the `Assertions/` components. `scripts/test-qml-components.sh` stages these
components together and reports assertion and named event-test counts separately.
The production-host journey waits for request, row, and focus readiness with
bounded deadlines. Its delayed-search and delayed-result fixtures exercise
asynchronous replacement without changing production timings.
Kept-search journeys enumerate success and failure before Escape, after Escape,
after reopening, after a second close, after a second reopen, and after editing.
Real Enter, Escape, and editing keys check final restoration and focus. Query
and filter edits, including edits back to the same text, create new search
identities; reopening preserves the retained identity. Detached replies leave
visibility, focus, output, and requests alone. `tst_search_retention.qml` also
checks overlapping actions, one-time completion, revision reuse, and pruning
when a revision is edited away, replaced, dropped, or expires. Its slow-action
regression takes 121 seconds: success must invalidate both a current search and
one kept shortly before the former two-minute deadline. Associations live as
long as their revision remains current or restorable; only the kept search has
an expiry, driven by a QML elapsed-time timer.

`OmarchyCloseJourneyAssertions.qml` instantiates the production `qml/omarchy`
plugin. Real keys accept an action from `alpha`, edit to `beta`, and press Escape.
The fake shell receives the deferred `hide` and calls the plugin's `close()`
again before reopening. Reopening keeps `beta`; editing to `gamma` and closing
again verifies that a new session updates retention and restores search focus.

Saved-search shortcut journeys use one monitor and wait for the Qt window to
be active as well as the expected editor to have focus, including after reopen.
The CI compositor holds a virtual keyboard open without typing so its headless
seat can activate the window; QtTest supplies the key events.

The headless component gate has two layers: Quickshell instantiates the real
`CommandDeck` surfaces with protocol I/O disabled, and Qt Quick Test delivers
keyboard and pointer events to the same search, action, alias, source-toggle,
and confirmation components used by the panel. Installed desktop focus and
screenshots belong to desktop acceptance.

## Native AOT

`scripts/publish-aot.sh [linux-x64|linux-arm64]` publishes the app to
`artifacts/publish/RID`, fails on IL trimming or AOT warnings, and records `file`
output, plus `ldd` output for linux-x64. On a matching host it then runs a smoke
sequence with isolated XDG directories, including `version` (which must report
Native AOT), `config init`, `reindex`, `doctor`, Home and calculator searches,
preference commands, and AI provider queries. For a different RID it publishes
without the runtime smoke. The `aot` validation profile runs it for linux-x64 on
a native x64 host.

The profile also runs `--native-index-aot` in the spec harness against the
published daemon. An isolated indexed root receives create, edit, rename and
delete events, while an excluded subtree stays absent from search. The public
socket reports watcher readiness, and SIGTERM must finish graceful shutdown.
The same native fixture restarts the isolated daemon, moves a batch into
the watched root and saves a bookmark during WAL growth. It edits a file
twice, updates another, deletes and renames files and adds a late arrival.
The fixture kills its child before the move becomes visible. After restart
it checks the bookmark, searches for the final tokens and compares every
file path and linked FTS body to a clean full rebuild.
This qualifies native watcher execution without installing the app.

## Performance

### Index recovery and journal replay

The executable specs use small fixtures by default. For a large Linux replay,
choose a disposable directory outside all watched roots with room for the files,
SQLite database and journal. The following example assumes `/tmp` qualifies.

```bash
export COMMANDDECK_SPEC_TEMP_ROOT="$(mktemp -d /tmp/commanddeck-replay.XXXXXXXX)"
export COMMANDDECK_REPLAY_FILES=440000
export COMMANDDECK_REPLAY_EVENTS=50000
dotnet run --project tests/CommandDeck.Specs -c Release -- --filter "unchanged overflow"
dotnet run --project tests/CommandDeck.Specs -c Release -- --filter "ordinary journal replay"
```

The first spec injects loss before and after 100 same-size edits with restored
timestamps. SQLite triggers count catalog and FTS content changes. The second
spec replays a durable backlog of unchanged paths after restart and counts
deletions. Set `COMMANDDECK_REPLAY_EVENTS=200000` for the longer run.

Both report search latency in milliseconds, elapsed time, process resident
bytes and the change in Linux `/proc/self/io` `wchar` during replay. This
includes fixture edits and audit triggers. Measure physical writes separately
on a controlled filesystem. The specs assert correctness regardless of speed.

### Disk-backed publication and recovery

Run the foreground and generation regressions in Release mode.

```bash
dotnet run --project tests/CommandDeck.Specs -c Release -- --filter "foreground mutations during paced"
dotnet run --project tests/CommandDeck.Specs -c Release -- --filter "publication handoff"
dotnet run --project tests/CommandDeck.Specs -c Release -- --filter "paced generation"
dotnet run --project tests/CommandDeck.Specs -c Release -- --native-index-aot artifacts/publish/linux-x64/commanddeck
```

The foreground fixtures start another connection after the writer acquires
the transaction. The writer continues as soon as the save starts. Each test
checks the response within 500 ms, rapid toggles, cancellation, alias and
usage state, immediate search visibility and persistence after reopen.
The handoff fixtures hold a generation transaction while another connection
changes settings. They verify cancellation, alias conflicts after merge and
recovery after a forced merge failure with a reset already waiting.
The generation tests distinguish a first scan, clean restart, folder edit
and requested rebuild. Oversized rows exercise TEMP spills, wide UTF-8 paths
and byte estimates for a removal-only batch.

For native timing, use 320 and 900 files of 65,536 bytes on disk and
2,100 on tmpfs. Start with one already indexed bookmark target. After moving
the files into the root, issue a protocol save when the WAL has grown by
1 MB while the old count is still visible. Measure the complete response,
verify the bookmark after drain and compare with a post-publication save.
Repeat the 320-file disk case with the files already present before startup,
then request a full rebuild. Record each phase separately. Use the same
sampling tail and disk limits as the directory replay below.

In status, compare deltas of `writerWaitMilliseconds`, `writerHeldMilliseconds`
and `writerPacingMilliseconds`. The latter measures limiter sleep during
writer ownership. Full scans have separate `generation*` counters and
`lastGenerationKind`. Staging size counts occupied TEMP pages. Written
bytes count requests charged by the VFS, including its rounding of scattered
writes. Scheduled merge counters cover the later maintenance step. Use
process samples and device counters to assess actual disk behavior.

For a Linux disk replay, set `COMMANDDECK_SPEC_TEMP_ROOT` to a fresh directory
outside all indexed roots. Check space and inodes before seeding. Use an
isolated Btrfs volume with headroom for the database, WAL and staging. Point
`COMMANDDECK_REPLAY_IO` at a separate output directory. Set
`COMMANDDECK_REPLAY_DEVICE` to the corresponding name under `/sys/block` to
include device statistics. Leave the enforcement flag unset on shared CI.

```bash
export COMMANDDECK_REPLAY_ENFORCE=1
COMMANDDECK_REPLAY_FILES=15000 dotnet run --project tests/CommandDeck.Specs -c Release -- --filter "repeated directory churn"
COMMANDDECK_REPLAY_FILES=15000 COMMANDDECK_REPLAY_LONG_NAMES=1 dotnet run --project tests/CommandDeck.Specs -c Release -- --filter "repeated directory churn"
COMMANDDECK_REPLAY_FILES=440000 dotnet run --project tests/CommandDeck.Specs -c Release -- --filter "unchanged overflow"
COMMANDDECK_PROFILE_PRUNING=1 dotnet run --project tests/CommandDeck.Specs -c Release -- --filter "localized policy pruning"
COMMANDDECK_REPLAY_BODIES=1 dotnet run --project tests/CommandDeck.Specs -c Release -- --filter "repeated directory churn"
COMMANDDECK_PINNED_REPLAY=1 dotnet run --project tests/CommandDeck.Specs -c Release -- --filter "checkpoint backlog"
COMMANDDECK_VERSIONED_FILES=30000 dotnet run --project tests/CommandDeck.Specs -c Release -- --filter "versioned publication"
```

With the output directory set, the disk replays sample the spec process
every 100 ms through 60 seconds after drain. JSONL includes PID, timestamps,
RSS, logical, written and cancelled bytes, host pressure and optional disk
counters. For churn, the adjacent `.phases` file pairs monotonic stopwatch
timestamps with cumulative SQLite cache writes and spills and Linux process
I/O counters at staging, publication, checkpoint and cleanup. Compare counter
differences within each publication on the same connection. The long-name
variant appends four copies of `-long-generated-file-name` before `.txt`.
The churn fixture moves the same directory in and out twice and
checks complete publication, FTS links and queue drain within 180 seconds per
move. The gates use decimal MB from Linux `write_bytes` before cancellation,
with overlapping windows divided by actual elapsed time. The limits are
50 MB/s over one second, 5 MB/s over 60 seconds for churn, 20 MB/s over
60 seconds for recovery, under 500 MB per cycle on average and catalog search
p95 below 100 ms. These are in-process searches. Measure protocol latency and
provider timeouts separately against an isolated daemon. Device counters
include unrelated traffic. A tmpfs run only checks logical behavior.

The bodies variant moves 900 files of 65,536 bytes each. Repeat the native
test with content disabled, a rename inside the root and removal of the old
bodies. The backlog cases keep a reader open over two 15,000-file changes.
One releases it and immediately saves a favorite and usage history. The
other releases it and waits for idle copying. Check the latest
`remainingCheckpointFrames` and independently inspect
`PRAGMA wal_checkpoint(NOOP)`. Cumulative frame counters can include multiple
attempts on the same frames. Include the post-cleanup tail after copying.

The publication visibility specs compare actual ranked order, scores and
customizations against a separate catalog through staging, the uncommitted
FTS update, activation and checkpoint. They include Home-only filters,
short prefixes, negative terms and a file whose item and FTS rowids differ.

The versioned publication experiment uses a separate synthetic SQLite
schema in the specs. It stages up to 1,000 rows per transaction and switches
one scope's visible generation. Each generation gets its own FTS index.
The fixture replays two distinct edits, a deletion and a rename by identity
and sequence, keeps a later edit pending and resumes interrupted cleanup. Its timings cover
visibility checks and include cleanup in the write samples. It does not
exercise daemon ranking, arbitrary overlapping moves or schema upgrades.

For schema 27 comparisons, preserve a stopped disposable schema 26 catalog
and its index state. Restore a fresh copy at the same path for each binary.
Record startup and migration I/O separately. During a large move, search
for an incoming file and save a favorite after publication while indexing
still has work pending. Check main database growth before and after the
favorite, then verify the checkpoint after drain. Repeat with an older
snapshot and verify that the WAL catches up when the reader closes.

### Search

Personalization/search budgets use the opt-in disposable fixture:

```bash
dotnet run --project tests/CommandDeck.Specs -c Release -- --search-benchmark
```

It creates 100,000 catalog rows and 10,000 usage rows and reports warm p95
bootstrap, exact-alias, and home-query latency. Source-preference overhead is a
paired p95 delta between otherwise identical coordinators over the same
preloaded candidates, with alternating execution order and no zero clipping.
It remains separate from the correctness suite. Additional performance budgets
need representative baselines before becoming gates.

The repository gate also runs a machine-readable five-dimension quality
fixture:

```bash
scripts/quality-gate.sh [build/quality-metrics.json]
```

It indexes 100,000 rows, runs the versioned catalog/provider ranking corpus,
and fails when top-one accuracy or MRR falls below 1.0, warm search p95 reaches
20 ms, allocation reaches 2,000,000 bytes per search, runtime process startup
p95 reaches 2,000 ms, or SQLite growth reaches 2,048 bytes per item. The same
run checks fuzzy-search p95 against 20 ms in a separate skewed fixture: 100,000
disabled-source rows, 512 hidden selected-source rows, and 64 visible rows across
two sources. The JSON includes `sparseFuzzyFixtureItems`,
`sparseFuzzyP95Milliseconds`, and `sparseFuzzyP95BudgetMilliseconds`. A backend
regression also measures actual SQLite instruction work at 5,000 and 100,000
disabled rows, avoiding machine-dependent timing as its correctness gate.
It also records the Linux `relevanceCases` pass count, top-one accuracy, mean
reciprocal rank, and visible recall. Those aggregates are gated at their
measured 1.0 baseline and do not replace the strict pipeline gate. Case
failures in that section still fail the spec. The JSON
artifact contains every observed value and its budget so CI can retain and
trend it without scraping console prose. These are regression ceilings, not
claims that all devices will match the development machine.

The shared GitHub runner records search and startup latency without enforcing
their machine-specific ceilings. Its quality gate still enforces ranking,
allocation, and database size. The JSON report records `latencyEnforced`,
`latencyPassed`, and `rankingAndFootprintPassed` explicitly. Local validation
continues to enforce every ceiling.

## Installed desktop acceptance

Offscreen suites do not establish installed Wayland behavior. Check an installed
build manually across:

- one monitor and two monitors;
- focus moved left or right before opening, and focus changes while open;
- a full-screen window and a scaled or rotated monitor;
- the native launcher retained and replaced;
- a missing bridge, a missing daemon, and daemon or shell restarts;
- theme changes;
- the keyboard-only action panel;
- window commands on a scaled, rotated, or second monitor;
- long and Unicode results;
- an AI response.

### Hotkey-to-visible latency

`scripts/measure-toggle-latency.cs` is a manual acceptance check for an
installed build on a live Omarchy session. CI and the validation profiles do
not run it.

```bash
dotnet scripts/measure-toggle-latency.cs --self-test
dotnet scripts/measure-toggle-latency.cs --live --samples 50 --monitor DP-1
dotnet scripts/measure-toggle-latency.cs --live --samples 20 --path shell
```

The script reads the launcher's own report of each open, so the installed
plugin must come from the same checkout. After
`./scripts/install-omarchy-plugin.sh`, restart the shell with
`omarchy-restart-shell`. A plugin rescan can keep the earlier QML types.

Each sample sends `hl.dsp.global("commanddeck:toggle")` through Hyprland's
request socket. This is the dispatcher that the hotkey binding calls. A sample
reports five times from that request:

| Time | Meaning | Source |
|---|---|---|
| card | The first frame that shows the final card: fully opaque, in its final position, with rows that answer the current query, or a finished search with none | The launcher |
| actionable | The shown results can run: Home rows searched while the launcher was closed wait for the open's own search | The launcher |
| first frame | The first frame of the open | The launcher |
| keyboard | Hyprland gives the launcher layer exclusive keyboard focus | Hyprland, polled |
| close | After the second toggle, Hyprland no longer gives the launcher the keyboard | Hyprland, polled |

The launcher records a frame when its window reports the frame as swapped
(`QQuickWindow::frameSwapped`). This is the time that the frame went to the
compositor, not the time that the monitor showed it. With the software
renderer, the launcher handles that signal at once. With Qt's threaded
renderer, the signal reaches the launcher through its event loop, so a busy
launcher can record a frame late. The launcher answers
`omarchy-shell shell call local.commanddeck presentationState` with these times
and counts. The report holds no query text and no results. The launcher uses
`Date.now()`, so its times have 1 ms resolution. The script compares them with
its own wall-clock start. It rejects a sample when the wall clock and the
monotonic clock differ by more than 2 ms during the sample.

A layer that stays mapped sends no Hyprland event when it takes or returns the
keyboard. Thus the script asks Hyprland for the keyboard mode of the launcher
layer with a Lua query (`/repl`) on the request socket, once each millisecond.
The keyboard and close times are the first poll that saw the change. A sample
also needs the launcher's report that its window became active with focus in
the search field.

Each line also shows the time until the launcher received the toggle, the time
until `openlayer>>commanddeck` when the open mapped a new surface, the frames
before the complete one, the device pixel ratio of the first and the complete
frame, and the monitor. The summary gives the renderer, and the nearest-rank
p50 and p95, the minimum, and the maximum of each time.

`--monitor` focuses that monitor before each open, and rejects a sample that
opens on another monitor. Without it, the launcher opens on the focused
monitor. A close returns the keyboard to the last window, and that can move
the focus to another monitor. Run the check once for each monitor. Each open
waits 250 ms after the previous sample. Cleanup always sends
`omarchy-shell shell hide local.commanddeck`, including after a timeout or
cancellation with Ctrl+C or SIGTERM, so a late open cannot leave the launcher
visible. Hide runs in a separate session, away from the terminal's process
group, with a two-second timeout and one retry. Cancellation waits for cleanup
before exiting.
The script never types keys, so the result does not include the time for a key
press to reach Hyprland's binding. `--path shell` starts
`omarchy-shell shell toggle` for each toggle. This is the process-per-press path
of the earlier binding, for comparison. The timeout applies to each open, to the
complete frame, and to each close. Cancellation or timeout terminates and awaits
a pending shell toggle before protected hide.

The script refuses to run without `--live` or without a Hyprland session. It
also refuses when `commanddeck:toggle` is not registered, when Hyprland does not
answer the Lua layer query, when the running plugin has no report, or when
CommandDeck is open. Close other overlays first, and do not use the desktop
during a run: each open takes the keyboard. Record the machine, the monitors,
the renderer, the build, and the Reduce motion preference with the result,
because latency depends on them.

#### Recorded result

2026-11-05, on the maintainer's desktop (Ryzen 9 7950X): Hyprland 0.56.2,
Quickshell 0.3.2, Qt 6.12, and one 3840×2160 monitor at 166% scale and 60 Hz
(DP-1). The session sets `QT_QUICK_BACKEND=software`, so Qt Quick draws on the
CPU. Reduce motion was on. Each build had 50 samples with
`--samples 50 --monitor DP-1`, one after the other on an idle machine:

| Build | Card p50 / p95 | Actionable p50 | First frame p50 | Keyboard p50 |
|---|---|---|---|---|
| A new surface for each open (`ca66854`) | 81.0 / 97.2 ms | as card | 34.8 ms | 39.0 ms |
| Kept surface, Home searched while closed | 5.9 / 8.5 ms | 50.6 ms | 5.9 ms | 9.1 ms |

The first build's probe had no actionable time; its card waited for the
search, so the card time is also when its results could run. With the kept
surface, the first frame shows the Home rows searched while closed, and those
rows can run once the open's own search commits.

Before 2026-11-05, this check timed only the new surface
(`openlayer>>commanddeck`): a median of 25.0 ms on 2026-10-22, on the same
desktop. That time does not include the results or the fade. On that date, the
daemon cold start took a median of 117 ms over 5 runs (fastest 113 ms). This is
the time from a restart of the user service to the first answered search.

`--self-test` needs no session. Run it from the repository root. It checks event
matching, report and layer-reply parsing, options, session refusal, and
percentiles on recorded data. It also checks that `CommandDeckWindow.qml`
declares the `commanddeck` layer namespace and that the launcher answers
`presentationState`. Isolated child processes use private Hyprland sockets and
a fake shell. One runs a whole sample against a fake launcher that takes the
keyboard, reports a complete frame, and gives the keyboard back. The others
check cleanup when a pending open times out or receives SIGINT or SIGTERM. They also signal the entire measurement process group during a
deliberately delayed hide and verify retry after failure or timeout; they do
not use the desktop.
Hung `--path shell` toggles also receive an open event before SIGINT, SIGTERM,
or the toggle deadline. These checks require the toggle process to exit before
the protected hide starts, and require the measurement to finish cleanup.
The picker and the HUD use `commanddeck-picker` and `commanddeck-hud`.

### Daemon startup readiness

`scripts/measure-daemon-startup.cs` is a manual performance check for a
published Native AOT daemon. CI does not run it.

```bash
dotnet scripts/measure-daemon-startup.cs --self-test
dotnet scripts/measure-daemon-startup.cs --binary artifacts/publish/linux-x64/commanddeck --samples 15
dotnet scripts/measure-daemon-startup.cs --binary OLD --compare NEW --samples 15 --directories 10000
```

The script builds an isolated fixture: its own XDG folders, a configuration,
and an optional index root of `--directories` empty folders. It removes the
desktop session variables, so the daemon cannot reach the installed daemon or
the desktop. For each executable it reindexes once and runs one warm-up start.
Each sample then starts `commanddeck daemon` and measures two times from
process start:

- the first accepted socket connection;
- the end of a successful Home search on that connection.

An error reply, an incomplete search (a provider failed or missed its
deadline), an early exit or a missed deadline fails the run. The daemon is
always stopped. With `--compare`, the two executables alternate, so neither
always runs on a warmer cache. The output gives nearest-rank p50 and p95, the
minimum, the maximum and the sample count.

The managed `status` timing in the quality gate is a different endpoint, and
these numbers do not replace it. Each daemon start also logs one
`event=daemon.startup` line with its stage durations; see
[install.md](install.md#check-and-troubleshoot).

#### Recorded baseline

2026-10-23, on the maintainer's desktop (Ryzen 9 7950X), warm cache,
15 alternating samples per executable. A is the `a67890c` build. B adds the
policy-restore cache.

| Fixture | A: socket accepted p50 | B: socket accepted p50 | A: Home done p50 | B: Home done p50 |
| --- | --- | --- | --- | --- |
| No index root | 13.1 ms | 13.2 ms | 24.0 ms | 24.3 ms |
| 1,000 directories | 36.9 ms | 33.3 ms | 48.2 ms | 44.7 ms |
| 10,000 directories | 257.6 ms | 215.4 ms | 268.7 ms | 226.4 ms |

## C# formatting

Run `dotnet format CommandDeck.slnx --no-restore` to repair solution formatting
and unused imports, then run the verification command above. Restore the solution
first. Use `--include PATH...` to limit a repair to selected files, and inspect
the resulting diff.

The repository uses LF for all text, including C#, C# scripts, and Razor.
`.editorconfig` and `.gitattributes` agree on this convention, so Linux editing
tools and Git checkouts do not conflict with the C# formatter. Binary files are
not converted. Existing working files may retain old CRLF endings until formatted
or rewritten; a clean Git diff alone does not prove their on-disk line endings.
File-based scripts outside the solution need their own formatting check.

Ordinary builds do not run the full formatting/import check. Passing backend
specs alone does not establish formatting compliance. The existing full repository
validation also runs the solution formatter in verification mode.

## Validation evidence

The repository gate generates `build/validation-report.md` from the same
uninterrupted run. The report is intentionally ignored rather than committed: it
names the exact tested commit, dirty/clean state, source snapshot digest, tool
versions, and executed suite counts. Repositories without commits report
`unborn (no commit)` and retain the actual source snapshot digest; validation
does not create Git history. Tracked minimum counts in
`scripts/validation-baseline.env` reject zero discovery and accidental test
removal.
The backend floor counts passed and explicitly skipped registrations together;
reports show each separately. Desktop/all profiles still reject every backend
skip. Native prerequisites unavailable on a partial or AOT host cannot be
reported as passing tests.
