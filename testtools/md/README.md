# Auto7z Test Tools

[English](#english) | [中文](#zh-cn)

## English

Tests only. Do not change product code.

> **On this host, the original test, cleanup and system integration entry points are all `BLOCKED_SAFE`. Do not run them directly.**
> Legacy scripts may terminate other processes by image name, erase real data, or trigger registration, unregistration and UAC. Copying the project, setting environment variables or promising to restore state on exit is not enough to eliminate these risks.
> The interfaces and coverage tables below are for reference only. Read “Current safety boundaries” and “Scope of verification and historical records” first. This guide covers **Auto7z 2.6.1**. The recorded checks cover only selected scenarios and do not establish a full regression pass for this version.

[Safety boundaries](#current-safety-boundaries-read-first) · [Verification scope](#scope-of-verification-and-historical-records) · [Directory layout](#directory-layout) · [Design decisions](#decisions-on-design-limitations) · [Historical decisions](#historical-decisions)

---

## ⚠ Read first: mandatory test lifecycle rules

**Read [`TEST_LIFECYCLE.md`](TEST_LIFECYCLE.md) before changing anything under `testtools/`.**

The three main phases:

```
Phase 1  Clean up the environment and prepare the tests
   ↓
Phase 2  Run tests serially     ← No mid-run environment cleanup. Rely on isolation, not cleanup.
   ↓
Phase 3  Clean up the environment and finish testing
```

**The most important rule**: global environment cleanup takes place only at the **start** and **end** of the entire run, and only for copies and temporary data verified to belong exclusively to this run.
During phase 2, tests may manage only their own resources. They must not clean up the environment.

The following are always regressions. `lifecyclecheck.py` performs static checks only. Besides symbols, arguments and similar checks, L3 applies AST rules to the lifecycle module and L5 checks the AST structure of environment setup, rollback and restoration in `Lifecycle`. Each item still needs a runtime or manual check:

- Cleaning up the global environment inside a case (`rmtree` on the whole temp root, clearing `AUTO7Z_DATA_ROOT`)
- Calling `shutil.rmtree` directly instead of using `safe_ops.safe_rmtree` or equivalent narrowly scoped validation
- Starting child processes without registering them (`Lifecycle.track_process`)
- Introducing hidden dependencies between cases (a case always fails in isolation)
- Failing to restore environment variables in `AfterAll`
- Introducing parallel execution before all four isolation prerequisites are met

Self-check interface examples (reviewed, exclusive copy only; never run directly in the real repository or a user environment). The placeholder means the root of that copy:

```powershell
python lifecyclecheck.py "<exclusive-copy-root>" # All of L1–L7 must be satisfied
python test_lifecycle.py                # Infrastructure self-check
```

For the rationale and details, see the [test lifecycle rules](TEST_LIFECYCLE.md) in this directory. `lifecyclecheck.py` reads `testtools/md/TEST_LIFECYCLE.md` first and falls back to the old `testtools/TEST_LIFECYCLE.md` only if the new file is absent. L1 fails if both are missing. L1–L7 check static rules; they do not prove that child processes were registered, cleanup stayed within bounds, or every case can run on its own.

### A checker must catch the violations it tests for

After adding or changing any checker, **perform a mutation test in an approved, exclusive copy**: introduce a known violation,
verify that the checker reports FAIL, restore the source and verify that it reports PASS.

Adding a checker, seeing PASS and stopping there is unreliable. These problems have occurred before:

| Checker | Past defect | Consequence |
|---|---|---|
| `hashcore_check.py` H3 | Looked for `new HashAlgorithmInfo(`, but the actual syntax was `Simple("md5", …)` | PASS with zero identifiers |
| `is_release_skip` | Treated any exit code 3 as a Release skip | A LoadLibrary failure looked like a normal skip |
| `run_cs_probes.py` | Omitted `run()` for four probes and reused variables from the preceding probe | **Reported a pass without ever running the probe** |
| `appearancecheck.py` K4 | The regex used `\s`, which includes line breaks, so the two styles overlapped | All 40 files were incorrectly flagged as mixing styles |
| `run_system_test.py` | A `try/finally` swallowed a `NameError` in a new function | The new item never ran, but the report still showed 18 items and 0 failures |
| `run_cs_probes.py` | No import for `safe_rmtree` during cleanup | All passed, but exit code 1 |
| 19 test tools | No references; no suite ever called them | 4 crashed with `NameError` as soon as they were called |

Only a generic fixture, `mutation_runner.py` (argument `--patch <patch.json>`), is available; there is no built-in mutation catalog. One object describes a temporary find/replace in one file. The fixture builds, then runs the specified checkers. The patch must be supplied separately. The translated example below names a mutation that removes a pre-publication recheck; `find` and `replace` stand for the exact substring and its replacement:

```json
{
  "name": "Example: remove the pre-publication recheck",
  "file": "Auto7z_WPF/Auto7z_WPF/Services/SingleInstanceService.cs",
  "find": "exact substring",
  "replace": "replacement",
  "config": "Debug",
  "checkers": [["lifecycle_race_check.py"]],
  "expect": "fail"
}
```

At a minimum, a valid mutation must actually change the file, the build must **succeed**,
and each checker's result must match `expect`. The fixture uses exit codes; the failure reason still needs manual verification. A failed byte-for-byte restoration check or failed rebuild after restoration also disqualifies the run. Any build failure invalidates the mutation.
The fixture deliberately enforces this to prevent a false pass from stale binaries left by a previous run.

**`BLOCKED_SAFE`**: `mutation_runner.py` temporarily modifies product source and also terminates processes by image name. Do not run it directly or rely on automatic restoration. This is not part of routine regression testing. Only disposable copies may be changed; replace hazardous operations and review build and checker side effects first.

### Three prerequisites for mutation testing (all learned the hard way)

1. **Know what the checker checks.**
   `configkeycheck` looks for drift between `_keys`, `Save` and `ApplyValues`. It also checks whether the persistent `AppConfig` properties it recognizes (excluding `TotalSize`) are read and written.
   It does not check in reverse that every key has a corresponding property. Adding the same key in all three places can leave the sets consistent.
   To test drift detection, introduce a discrepancy, for example by **changing just one place**.

2. **Rebuild first for checkers that run the product.**
   `cmdcontract_check` runs the product binary. Change product source without rebuilding
   and it still runs the old program. That looks like a missed defect, but the mutation never took effect.
   Source-only scans (`cleanliness` / `arch` / `configkey` / `hashcore` /
   `reskey` / `langkey`) do not require a build.

3. **Match expected keywords to the checker's actual wording.**
   `langkeycheck` reports `en-US 独有: [...]` (unique to en-US), not `缺失` (missing).
   The wrong keyword can make a working checker look as though it missed a defect.

### Four kinds of false passes and how to prevent them

| Type | Appearance | Why it is hard to spot |
|---|---|---|
| Swallowed exception | Total short by one, 0 failures | The item **does not exist** in the report; it has not failed |
| Confused exit codes | Reported as skipped | A skip looks normal |
| Never executed | Reported as passed | **A pass attracts the least suspicion** |
| Cleanup crash | Report shows 20/20 | Only the exit code is wrong |

What they share: **the report misrepresents what ran, and the discrepancy makes the result look better.**

All three layers of defense are necessary:

1. **`EXPECTED` item-count assertion** — a missing result produces a discrepancy such as “expected N, got N-1”
2. **Execution ledger and reconciliation by name** (`run_cs_probes.py`) — catch results borrowed from another probe
3. **Mutation testing** — verify the criteria against known counterexamples; prepare a separate fixture rather than assuming automatic coverage exists

> **Even a checker's claim that a test passed needs verification.**

---

## Test entry points and orchestration (historical interfaces, not a runbook)

### Current safety boundaries (read first)

The following describes the tools' original lifecycle. Under the current safety rules, **never point the original entry points directly at the real
project root or a user environment**. Actual verification requires a complete, exclusive copy and dedicated values for
`TEMP`/`TMP`, `AUTO7Z_DATA_ROOT` and, where applicable, `AUTO7Z_SAFE_ROOT`. Review all nested entry points as well.
Replace name-based termination, global cleanup and system-state operations in the copy. Only an adapted driver may run tests, serially and within verified boundaries.

- Register every process under test and every 7-Zip child in this run's inventory. At teardown, terminate only PIDs started by this run, after verifying
  the actual image path and creation time. Stop if verification fails. **No `taskkill /IM`, no global process termination by name, and no interference with
  Auto7z/7z processes belonging to the user or other sessions.**
- Do not directly use the original `run_all_tests.py`, `run_regress.py`, `run_system_test.py`, `regress.py`, `run_cs_probes.py` or their hazardous subcommands. The top-level driver may build automatically and reap processes by image name. `kill_running()` in `regress.py` and `run_system_test.py` still forcibly terminates processes by name. Probe timeout handling cannot prove that all descendants have exited. Without a safe adaptation or if ownership cannot be verified, record `BLOCKED_SAFE` / `NOT_EXECUTED`, never a pass.
- `-r` / `-ur`, actual HKLM/HKCU Shell registration, UAC, the Explorer context menu and real desktop windows are outside
  routine automated regression testing. They require separate authorization and a restorable environment. Passing a probe or tool self-check does not establish that the Shell extension is registered or
  that Explorer acceptance testing is complete.
- **Isolation checks (2026-12-30).** In an isolation adapter, `AssertPlainDir` must look up each ancestor again by `FullName` before checking directory type and reparse attributes. A bare parent object may lack provider properties. For `config_guard.py --show`, use the tool-specific `%TEMP%/Auto7zTest_data/<name>` with a single name component. Deeper roots must still be rejected.
- **Read-only exception, not suite approval.** `uifreeze_check.py` now reads the built-in baseline by default without importing `test_temp`, redirecting TEMP or writing files. Only `--temp-baseline DIR` reads a prepared `_reports/uifreeze/uifreeze_baseline.json` under DIR. The caller must hold the lock and own DIR exclusively. It must be a local absolute subdirectory of `AUTO7Z_SAFE_ROOT`, match both TEMP and TMP and have no links or reparse points in the path. Invalid prerequisites return 2 with a reason. Extra entries never replace built-ins; no fallback to the source tree. The old orchestrators remain `BLOCKED_SAFE`.

### `run_all_tests.py` — full orchestration design (`BLOCKED_SAFE`)

`SUITES` lists **22 suites**; `--list` only displays the inventory. `--only` filters by **suite filename**, not by individual case. Each group is comma-separated; empty elements are ignored. An entirely empty group or any unknown name (including mixed known and unknown names) returns 2 before the build. If all groups are valid, the last group applies. Zero results after scheduling also returns 2. The overall summary can record a missing script as `SKIP` and treats nonzero status from `run_bench.py` as `WARN`, not a blocking failure. Neither is a pass.

`--no-build`, `--no-clean`, `--keep-temp` and `--only` are not isolation controls. In particular, `--keep-temp` retains build artifacts but still cleans temporary directories and caches.
A safe adaptation must follow the order below. This does not mean the original scripts satisfy these requirements:

| Step | Action | Why here |
|---|---|---|
| 1 | Acquire the `TEST` lock | Exclusive access throughout; cleanup cannot intervene |
| 2 | **Build first**: Debug / Release / `Auto7zShell.dll` | Cleanup targets all three output directories. Without a rebuild, the previous cleanup can break this run |
| 3 | Run the suites in order | Serial execution prevents contention over the single instance and configuration |
| 4 | Summarize | List passes, failures and elapsed time for each item |
| 5 | Reap leftover product processes before cleanup | Only the safely adapted entry point in the isolated copy may do this. Use this run's registered PIDs, actual image paths and verified launch ownership, not image names or global process cleanup |
| 6 | **Release the `TEST` lock** | Otherwise cleanup can never start: it needs the mutually exclusive `CLEANUP` lock |
| 7 | Acquire the `CLEANUP` lock → clean up → release | Excludes tests following the same locking protocol. Still verify that there are no other users of the resources |

**Why centralize cleanup instead of having each suite clean up separately?** Cleanup is global. It removes resources
shared by all suites. Triggering it when just one suite finishes affects other suites. Two incidents were observed:
a previous cleanup removed the `uifreeze_check` XAML baseline, so regression reverted to a first run, produced just 1 item and
reported a changed count. Removing `Auto7zShell\build` reduced `longpath_check` from 20 items to 17.
Individual tests must therefore manage only their own resources and must not clean up the shared environment.

### Individual suites (original entry points `BLOCKED_SAFE`)

See “Directory layout” below for entry points and purposes. Running one suite is not isolation. Do not start an original suite directly or invoke a separate cleaner.
`--run-all` in `test_temp.py` holds a lock for the batch, without a preliminary build or final cleanup. It does not bypass the boundaries above.

### `run_cs_probes.py` — common entry point for C# probes

**Original driver and individual exe files: `BLOCKED_SAFE`. Do not run them directly.** `--config` (default Debug), `--app` and `--verbose` control the build configuration, application path and raw output. The same-name `.cs` discovery rule in `cs/build_all.py` identifies **40 candidate directories** (formerly 39). A historical inventory found **29 exe files** there. This does not establish freshness, scheduling or a pass.

- `EXPECTED = 34` constrains the **summary result count**. A count mismatch, missing ledger execution or unassigned result cannot count as a pass. The summary checks execution records before counting skips. An item initially marked as skipped, for example because a tool was missing, can still count as a failure for not running. `is_release_skip` checks for `RELEASE_NO_TEST_HOOK`; exit code 3 alone does not establish a skip. `portable` and `move_probe` keep their two rows but are not launched. Both are `BLOCKED_SAFE`, counted as not run and against the suite result, not as product failures.
- Ordinary text-based checks require exit code 0, then check the tool-specific final success line, failure indicators and structured counts. For example, the CHECK count for `config_probe` and `state_probe` must match TOTAL and FAIL must be 0. Finding `PASS` is not enough. `dataprobe` requires exactly one `InvokeCommand` HRESULT, equal to zero, and the closing success message. This does not verify every initialization field or actual archive creation. `menuprobe` also checks the exit code of each combination.
- `verify`, `progprep`, `taborder`, `dragprobe` and `uiwidth` each use a newly created, exclusive report directory. Completion markers, fields or counts are checked against the relevant format; `progprep` is checked by language. `finally` attempts cleanup but does not prove that every process and all temporary data were reclaimed.
- The `langcheck` mapping table and `bench` reference values do not use the generic PASS rule. Even with summary exit code 0, review the details, skips and internal assertions. Code 1 indicates failure; 2 can mean the application under test was not found.

Some suites also support `--keep` to retain temporary directories for debugging.
`run_bench.py` is a performance benchmark with `--app` / `--baseline` / `--keep`. Performance variation is not a failure, but a missing application, missing benchmark rows or an absent specified baseline can still return 2.

> **Clearing configuration or deleting portable data: `BLOCKED_SAFE`.** Never touch user configuration or data alongside an installed program. Prepare fixtures only in an exclusive copy with verified ownership.

`run_regress.py`, `run_system_test.py` and `splitvol_test.py` still have `--clear-config` / `--purge-portable` options. Help text describing deletion of portable data is obsolete. `ConfigGuard.prepare()` does not automatically clean up even if purge is requested. The standalone `config_guard.py` CLI returns 2 (`BLOCKED_SAFE`) immediately for either `--clear` (not `--clear-config`) or `--purge-portable`. Stop if a portable marker is found. Prepare another clean copy; do not delete the marker to proceed.

### Independent state-file checks (2026-12-30)

These are outside the 34 C# results and 22 suites. Execution requires prior approval, an exclusive copy without `.git`, a new sibling work directory, an isolated interpreter (`-I -B -S`), serial locking and process ownership checks. For an execution plan, `--work` and `--only` identify the scope. Without explicit approval of the matching plan digest the result is `NOT_EXECUTED`, even if the planner exits 0. Do not use an everyday checkout.

- `run_taskstatetmp.py` adds `--config` and requires `--approve` for execution. It drives `cs/taskstatetmp_probe/` independently. `EXPECTED` gives five modes per configuration: `replace` 10, `move` 4, `occupied` 10, `empty` 22 and `done` 22. All five give **68 CHECK per configuration**; Debug and Release together passed **10 cases / 136 CHECK** in isolation. Reconcile the selected cases and individual records, not just totals.
- In `empty` and `done`, the first liveness check must receive the candidate PID and its result must control the skip. Count the direct second check separately (1 call, live). During normal recovery, extra handle opens and second checks for a live writer must both be 0. Passing a dead PID instead caused 3 extra opens per sample; the strengthened test rejects it even when the file survives.
- `run_taskstate_startup.py` requires separate `--approve-recovery` approval. The nonportable Release `Auto7z.exe -recover` plan has three cases and four launches: `empty` once, `done` once and `busy` twice (held, then released). Verify removal of the stale file, preservation while busy and unchanged controls on disk. This is not a GUI, forced-termination or watchdog test.
- `run_taskstatetmp.py` also has two contract self-tests without product processes. They do **not** add to the 68 CHECK. `--self-test-wording` (3) checks log and console claims: never claim an intact archive after failure or `Unknown`; after successful compression and checksum-only cancellation, report retention and no manifest. `--self-test-verifier` (4) checks the evidence for extra `7z t` processes: 0 on the normal committed-header path, 1 for an abnormal header and 1 for a suspect result. It also rejects an unnecessary test when the header check always returns false. Separately, optional password evidence must show `Unknown` and retention. Self-tests do not replace observations of actual processes or three-language output.

### Independent watchdog check (2026-12-30)

`run_watchdog_independent.py` plans **9 core cases and 31 controls per configuration** as one group, with no `--only` option. It is not part of the 22 suites in `run_all_tests.py` or the `EXPECTED = 34` results in `run_cs_probes.py`. The original drivers remain `BLOCKED_SAFE`.

- **Plan first.** Only in a reviewed, exclusive Windows Rebuild copy without `.git` or a portable marker, with PowerShell 7 available, use `python -I -B -S -X utf8 testtools/run_watchdog_independent.py --work <directory> --config <Debug|Release>`. Both options are required. Choose one configuration and a fresh absolute sibling directory for each run. Without `--approve` this prints the plan and `NOT_EXECUTED`. Execution requires explicit approval: repeat the same command with `--approve <SHA-256>` using that plan’s digest. The driver takes the test lock itself.
- **Cases.** For each of the CLI and GUI entries: normal exit, forced termination with a matching lock, forced termination without a lock, and manual `-recover`. The last case passes `--pid` without a value to the watchdog. The driver terminates only its own verified process by handle, never by image name or by killing the tree.
- **Parent check.** In the six monitored cases the watchdog PPID reported by the kernel must differ from the main PID (`WATCHDOG_CHILD` on equality). In one Toolhelp snapshot both processes must be alive, the watchdog PPID must match the kernel value and the `cmd.exe` launcher must already be gone. Check its identity and lifetime too. Only the matching-lock case should trigger one automatic `-recover`, remove the owned test fragment and lock, and leave the state `done`, without another watchdog.
- **Log evidence (2026-12-31, source criteria, not execution results).** Four launch controls, nine state controls and 18 routing controls supplement the core cases. Use explicit `Info` for startup traces, not as a requirement for monitoring. Check all new records: `Info` sends I to the normal log and W/E to Issue; `Warning` (also the default) admits only W/E, `Error` only E. Test missing or damaged configuration, backup selection, existing log bytes and obsolete environment values. An active state without a lock produces a real W, not an E. The separate `run_log_hygiene.py` plan expects 52 ordered checks including real configuration saves, failure handling and path visibility (TTH-09); it disables the watchdog. Neither plan authorizes execution.

### Configuration chains: restore once, only at the end of the chain

Each suite used to take a snapshot on entry and restore it on exit. The fatal flaw: **B took its snapshot
after A's changes**. If even one suite exited abnormally without restoring state, the next suite would permanently enshrine the contamination as the “original configuration”.
The drift accumulated. In a past incident, after several runs `CompressionLevel` changed from `Ultra` to `Store`
and `GenerateSHA256` from `True` to `False`, while every suite claimed it had restored the configuration.

The cross-process chain session (`config_guard.ConfigGuard.join_chain` / `leave_chain`) is designed as follows. The chain file `Auto7zTest_config_chain.json` is located via `test_temp.report_path(..., sub="chain")` first; an exception can cause a fallback to the TEMP root. Verify ownership of both locations beforehand.

| When | Behavior |
|---|---|
| First suite joins | Write the isolated configuration bytes (base64) to the chain file |
| Later suite joins | If the chain file is readable and holds a valid original snapshot, register only its pid; **do not replace** the snapshot. The chain may be rebuilt if reading fails or `original` is absent |
| A suite exits | Remove it from the membership list. Do not restore if members remain |
| Last member exits | Attempt to restore the snapshot and remove the chain file |

This applies only to chain members sharing the same target. One snapshot cannot establish that different child suite roots are all restorable. It does not replace serial execution, ownership checks or exceptional teardown. `combo_matrix_test.py` and `huge_file_test.py` now call `guard.restore(state, strict=True)` in `finally`. The snapshot is verified before conditional restoration, which can still be refused or raise an error.

### Seven suites share one mutex

These seven standalone entry points drive the same single-instance product and therefore share the mutex name `Auto7zTest_shared`: `run_regress.py`, `run_system_test.py`, `splitvol_test.py`, `heuristic_probe.py`, `crashrecover_test.py`, `taskkill_crash_test.py` and `watchdog_test.py`. Nested calls use an inheritance flag to avoid taking the lock again. Different names would provide no protection: two suites could each obtain a lock, compete for the product's single instance
and hand tasks off to one another. A past parallel run produced 23 false failures.

When `claim_checkout()` returns `None`, the first four entry points report that another Auto7z test is already running and return 2. The last three report a skip and return 0; **that is not a pass**. Mutex creation failure can also return `None`.

**Sharing a mutex has a side effect that must be handled: a nested call that tries to acquire it again will be rejected.**

`run_system_test.py` invokes `splitvol_test.py` as a child process. While the parent holds the mutex,
a child trying to acquire the same mutex would fail and exit immediately. The split-volume case would never run and would appear to lack an environmental prerequisite.
The parent therefore passes an environment variable declaring that it already holds the mutex. The example shows only mutex inheritance; the actual call also sets a separate root via `child_env("splitvol", ...)`. `BLOCKED_SAFE`: do not invoke separately.

```python
subprocess.run([sys.executable, "splitvol_test.py", "--app", app],
               env=child_env_with_inherited_checkout())   # Sets AUTO7Z_TEST_CHECKOUT_INHERITED=1
```

When the child sees the value `1` it skips acquisition (`claim_checkout()` returns the placeholder handle `0`; `release_checkout` does nothing with it).
**This flag is for nesting only.** Never use it to bypass concurrency protection.

- **Regression** (`run_regress.py`): main regression T01–T22 + static checks + naming/region/behavior/safeguard checks + dictionary consistency + registration contract + remnants of renaming + runtime deletion-guard checks + runtime result-color contract checks + **runtime checks of this project's computation service** + stale registration checks + **dead-code review** + **crash residue cleanup** + **crash recovery after forced termination** (61 items)
- **System** (`run_system_test.py`): command-line mode, password interaction for encrypted archives, multi-file Y/N prompts, split-volume compression/extraction, Shell extension and UI checks (20 items)

61 / 20 are the two drivers' respective `EXPECTED` values, not counts executed or passed. Regression has 29 single results plus 32 separate specialized results, not two new tests added to the historical count of 59. The C# schedule still has 34 entries. See “Temporary directories and deletion boundaries” for cleanup requirements. Do not rely on automatic script teardown.

`regression_evidence.py` checks captured results, not execution identity. For the checks it covers, a nonzero exit with `PASS`, empty naming statistics, a truncated lifecycle report or missing or conflicting totals do not qualify. The migration checks in `toctou_check.py` cover both write gates and rejection of an existing or unsafe target inbox; these are static checks, not runtime guarantees.

`dualcheck.py` requires both builds and seven ordered suite records: regression, system and C# for Debug and Release, then one legacy record covering nine items per build. Missing builds, empty plans, incomplete or duplicate records cannot pass. Only specified Release probes lacking test hooks may count as documented skips, not passes. These rules do not lift the safety restrictions or establish that the suites ran.

## Directory layout

> **`BLOCKED_SAFE`:** This guide to the original tools includes default paths and historical capabilities. It is not an instruction to run, clean up or register anything. Case, round and skip counts for individual tests in the tree are historical and may vary with version or conditions. Drivers' expected counts are not counts actually run or passed either.

```
testtools/
├── md/
│   ├── README.md           This file
│   └── TEST_LIFECYCLE.md   Test lifecycle rules
├── lifecyclecheck.py      Static checks L1–L7
├── test_lifecycle.py      Lifecycle framework: suite root, environment ownership, case resources and process registration
├── lifecycle_env_test.py  Regression tests for lifecycle ownership of environment variables
├── lifecycle_race_check.py Single-instance pipe publication vs. shutdown race
├── restore_guard_test.py  Offline configuration restoration guard regression tests
├── run_all_summary_test.py Top-level cleanup status, summary and exit-code regression tests
├── legacy_suites.py       Legacy suite aggregator; retries and risk of process termination by name
├── dualcheck.py           Orchestrates verification of both Debug and Release builds
├── regression_evidence.py Validates captured summaries and the two-build schedule
├── cs_scan.py             Shared source traversal and lexical masking for static checks
├── configkeycheck.py      Configuration key sets and reading/writing persistent properties
├── appearancecheck.py     Structural UI appearance constraints and layout baseline
├── uifreeze_check.py      XAML content fingerprint baseline
├── hashcore_check.py      Static consistency checks on the hash core
├── longpath_check.py      Shell extension long-path checks
├── govern_regressions.py  Static checks of cleanup, migration and Shell code; synthetic load evidence; helpers shared with longpath_check.py
├── extract_partial_test.py A later success must not override an earlier failure in batch extraction
├── crash_entry_check.py   Crash recovery via the CLI, GUI feed and Shell progress entry points
├── owner_recovery_check.py Ownership registration, deletion retries and stale task recovery
├── ownership_check.py     Directory ownership scenarios for task residue cleanup (no per-file ownership guarantee)
├── run_all_tests.py       22 suites: build → serial scheduling → centralized cleanup (original entry point prohibited)
├── run_cs_probes.py       Expects 34 results (includes bench reference data; not all 40 candidate directories)
├── run_taskstatetmp.py    Independent state-file gate; five modes plus separate contract self-tests
├── run_taskstate_startup.py Separately approved Release recovery; checks files after startup
├── run_watchdog_independent.py Independent watchdog parent and recovery check; 9 core cases + 31 controls per configuration
├── log_evidence.py        Read-only incremental routing and recovery assertions for isolated fixtures
├── log_evidence_check.py  In-memory positive and negative examples for the evidence parser
├── run_log_hygiene.py     Standalone log checks in an exclusive copy; a valid plan without --approve returns NOT_EXECUTED (exit 0)
├── log_hygiene_probe.cs   Built separately by that driver; checks filtering and routing, including real 7-Zip calls
├── run_regress.py         One-step regression suite (61 items)
├── run_system_test.py     One-step system suite (20 items)
├── run_bench.py           One-step performance benchmark (variation is not a failure)
├── test_temp.py            Manages test temp locations and redirects TEMP; a common layout is
│                          %LOCALAPPDATA%\Temp\Auto7z-WPF_Test_temp
├── clean_test_artifacts.py Final cleanup: temp directories + bin/obj/objgui/objwatchdog/Auto7zShell\build
│                          + __pycache__ / uifreeze baseline / *_wpftmp.csproj
├── run_lock.py             Serial lock for one-step drivers (testing and cleanup are mutually exclusive)
├── safe_ops.py            Temporary directories and guarded deletion (allowlist checks)
├── projectpaths.py        Project root resolution: no tool should hard-code absolute paths
├── product_naming.py      Single source for the output directory naming contract (parse product source, do not copy literals into tests)
├── test_env.py            Suite data root: %TEMP%\Auto7zTest_data\<suite name>
├── config_guard.py        Configuration snapshot and restoration (isolated data only), single-instance gate, portable marker check
├── configbak_test.py      Configuration and task state backup scenarios; see assertion limits below
├── splitvol_test.py       Split-volume compression/extraction (volume handling in three modes, 48 items)
├── crashrecover_test.py    Crash residue cleanup (5 scenarios, 14 items: volume fragments after forced termination)
├── taskkill_crash_test.py  Forced-termination crash recovery (10 scenarios, 24 items: taskkill × two-way assertions × PID reuse × first run)
├── watchdog_test.py       Watchdog tests (28 items: automatic cleanup after forced termination without restarting / breaking loops /
│                         silent exit / redirection on manual double-click / fallback to next-start cleanup with /T)
├── heuristic_probe.py     Heuristics for deviations from documented contracts (historically 31 items; now lists 21 probe functions, returns 1 on findings)
├── probe_output.py        Shared strict decoder for redirected CLI and GUI streams in this environment
├── cs_check.py            Static checks: naming/type consistency, documentation tags, path boundaries, empty catch blocks
├── namecheck.py           Consistent naming styles for fields, properties, methods and local variables
├── regioncheck.py         Region structure: pairing, nesting ≤1; spans over 150 lines counted separately
├── behaviorcheck.py       Static assertions on behavioral constraints (BC1–BC33)
├── guardcheck.py          Safeguards for destructive operations (are the safe_ops rules present and effective?)
├── shellreg_check.py      Static comparison of the hives used for Approved registration and unregistration
├── renamecheck.py         Rename remnants: no old names; new definitions and references agree
├── regress.py             Main regression script (T01–T22, 22 items)
├── cmdline_test.py        Command-line tests (T1–T7)
├── cmd_real_test.py       Real cmd semantics (C1–C4); direct launches (C3, C5–C7)
├── cmdcontract_check.py   Command-line argument contract: switch recognition, exit codes, conflicts and unknown switches
├── cmd_escape_test.py     Argument escaping and format matrix (includes password special-character round trips, 14 items)
├── roundtrip_test.py      Compress → extract → verify content by SHA256 (3 rounds of random samples)
├── fsedge_check.py        File system errors (missing / locked / read-only / excessively long paths, etc., 6 items) [retired: BLOCKED_SAFE]
├── nullscan_check.py      High-confidence null reference scan (First/Single/Last, indexing, chained dereferences)
├── p1_concurrency_check.py P1 concurrency and failure recovery (22 items) [retired: BLOCKED_SAFE]
├── stress_check.py        Stress from frequent short tasks / very large output (6 items)
├── combo_matrix_test.py   Combination matrix (default: short tier, sample target 48) + fault/crash injection
├── huge_file_test.py      Large-file compression and extraction (default 50 GB; --large targets 100 GB, falling back to 50 GB if only that tier fits the budget; nonzero --size-gb takes precedence)
├── check_reg.py           Context menu registration status (manual diagnostic, print only)
├── diff_reg.py            Compare 7-Zip and Auto7z registry layouts (manual diagnostic, print only)
├── ack_negative_test.py   Negative check: no ACK from the receiver must mean failure
├── raw_pipe_test.py       Raw pipe feasibility experiment (InOut + length prefix + ACK)
├── mutation_runner.py     Generic mutation fixture (supply patch.json separately; not in routine regression)
├── replay_session_edits.py Disaster recovery: replay edit/write operations from DSH session logs to reconstruct files
├── manual_tools_check.py  Combined driver for the manual tools above (only checks that they can still run)
├── find_dead2.py          Broader unused-key review (includes exported C++ functions)
├── tipcheck.py            Hint text quality: excessive length / empty text / actual line breaks / manual wrapping / punctuation style
├── deadcode.py            Dead code: unreferenced members / write-only state / unused dictionary keys / dead enums / uncalled tools
├── archcheck.py           Architectural constraints A1–A6: prevent renewed coupling from duplicating the same knowledge
│                          (switch-to-enum mapping / fallback direction / all-static classes / avoid flagging intentional decoupling)
├── cleanlinesscheck.py    Code hygiene guard: blank lines / whitespace / tabs / brace style
├── cleanliness2_check.py  Second group of code hygiene checks (4 rules)
├── langkeycheck.py        Language key consistency: every key used by code must exist in all three dictionaries
├── reskeycheck.py         Resource key differences across three languages (missing / redundant)
├── shellconst_check.py    Exact agreement of C# and C++ CLSID / Handler names
├── orphan_check.py        Orphan symbols
├── coupling_check.py      Coupling (3 thresholds)
├── conout.py              Console output encoding regression (includes self-check)
├── fsboundary_check.py    File system semantics of path boundary validation (BUG-01, 25 items)
├── toctou_check.py        Migration TOCTOU mitigation (BUG-06, 16 items)
├── dirlock_check.py       Deletion behavior when a directory is in use (22 items)
├── copyshare_check.py     Exclusive source access during migration, source deletion window and temp filename length (28 items) [retired: BLOCKED_SAFE]
├── reparse_guard_check.py Reparse point safeguards (4 items) [retired: BLOCKED_SAFE]
├── reparse_root_check.py  Three forms of reparse point (7 items)
├── reparse_real_guard_check.py Guard branches on real reparse points
├── parent_junction_check.py Parent directory junction guard (5 items)
├── archive_security_test.py Archive safety (includes 2 skipped items)
├── password_adopt_test.py Save the extraction password (new design: independent of window closure, 8 items)
├── overwrite_resource_test.py Overwrite behavior and resource protection (8 items)
├── cancel_residue_test.py Residue after cancellation or abnormal exit (5 items)
├── shutdown_check.py      Single-instance shutdown timing (4 items)
├── ui_cancel_check.py     Teardown on UI cancellation paths
├── migration_gate_check.py Write isolation during migration (37 results expected on the full path; see regression coverage)
├── migrate_guard_check.py Migration destination prechecks, mutual exclusion and path containment (12 items)
├── mover_atomicity_check.py Reproduce and verify the non-atomic data directory migration defect (2 items) [retired: BLOCKED_SAFE]
├── txn_check.py           Mode-switch transaction: the gate must cover moving files and committing the mode (BUG-03)
├── b06_deterministic_check.py Deterministic BUG-06 checks (replace probabilistic stress tests that could not trigger it, 5 items)
├── behavioral_check.py    Combined behavior-level checks (8 items)
├── outcome_check.py       CommandOutcome variants (Success / Partial / Failed /
│                          Cancelled / TimedOut must be distinguishable, 5 items)
├── funcmatrix_check.py    Feature matrix: three entry points × core capabilities (15 items)
├── g8_check.py            RC gate G8: focused verification of 2 P1 + 3 P2 issues
├── gpt6b_check.py         Second group of GPT6 bugs (BUG-01 ~ BUG-05), 9 targeted checks [retired: BLOCKED_SAFE]
├── ui_probe.ps1           UI automation: main window progress, context-menu mode progress and cancellation
├── ui_feed_test.ps1       Drop into a window (interface level, via Debug --feed)
└── cs/                    In-process C# checkers (currently 40 candidate directories)
    ├── build_all.py       Builds the tools below (binaries in their respective directories)
    ├── verify/            Dialog button text, centering and hint switching
    ├── uiwidth/           Overflow and occlusion in three languages; exempt only qualifying hollow focus outlines in the same template
    ├── batchcontract/     Multi-selection extraction, pre-cancellation, warning exits and recovery of encrypted output
    ├── stream_parts/      Single-stream continuation volumes: missing first volume, completion, deduplication and ordinary numeric suffixes
    ├── watchdog_probe/    Watchdog directory switching, lock times and legacy lock compatibility
    ├── move_probe/        Metadata only; runtime receipts, same-length edits and rollback BLOCKED_SAFE
    ├── config_probe/      Configuration read locking, backups and whitespace in passwords
    ├── password_prompt/   Password dialog threading, empty strings, cancellation, owner window closure and exit
    ├── state_probe/       Empty state and recovery candidates
    ├── taskstatetmp_probe/ State-file publication failure and stale PID recovery (independent gate)
    ├── queue_probe/       Batch queue and pipe byte boundaries
    ├── size_probe/        Volume scanning, cancellation and measurement
    ├── cancel_feedback/   Dedicated batch cancellation feedback probe (not in the common driver)
    ├── taborder/          Tab order: static TabIndex + runtime focusability
    ├── dragprobe/         First-click behavior: a stationary click must not be consumed by window dragging; Enter/Space on custom-drawn buttons
    ├── clickprobe/        Real mouse clicks: find a window → locate a control → send real input → observe the response
    │                      **Requires an unlocked interactive desktop**; synthetic input cannot reach the target window on a locked screen
    ├── portable/          Retired migration entry point: always BLOCKED_SAFE
    ├── bench/             Performance benchmark: invoke hot methods directly via reflection (B1–B9), machine-readable output
    ├── guardprobe/        Runtime deletion guard checks: call guards by reflection with actual paths
    ├── resultprobe/       Runtime result-color contract: create ViewModel by reflection, call SetResult, check notified property names and color criteria
    ├── hashprobe/         Runtime computation service: call HashingService by reflection, check 18 digests by algorithm (value/length/format), directory recursion, skipping bad files, progress and cancellation; assert removed SHA256Service and RelayCommand are absent
    ├── shellproto/        Shell extension protocol: shared-memory argument passing, mode switches, single instance
    ├── shellcheck/        Shell extension self-check: create class factory and menu, read item text
    ├── scopeprobe/        Shell extension scope: which targets should show menu items
    ├── dataprobe/         Attempt Initialize → InvokeCommand and report the result; does not establish actual archive creation, success or process ownership
    ├── menuprobe/         Click-slot dispatch: mode switches using ansi / unicode-null call forms
    ├── iconprobe/         Menu icons: bitmap presence and content
    ├── langcheck/         System language → UI language mapping
    ├── chromecheck/       Title bar command bindings for borderless windows (close / minimize)
    ├── colorprobe/        Runtime foreground color of results: three probe hooks on MainWindow, ProbeResultAppearance /
    │                      ProbeClearResult / ProbeResultForegroundIsLocal
    ├── jsonrt/            In-memory public JSON codec, raw tokens and round trip; no file publication
    ├── nullhard/          HashAlgorithmInfo: Aliases/Extensions remain safe to enumerate after assignment of null
    ├── volumetmp/         Whether the volume output list includes the 7-Zip intermediate name <volume number>.tmp
    ├── batchprog/         No batch progress left over between tasks (same behavior in GUI and command-line entry points)
    ├── crosspollute/      No cross-task state contamination: isolate LastTaskFailed between compression ↔ extraction
    ├── progprep/          Preparation text in all three entry points (6 strings per language, three languages)
    ├── resultedge/        SetResult three-state overload boundaries (branch for out-of-range enum values,
    │                      flag updates for identical text with different severity, yellow indicator left behind after leaving Warning)
    ├── ltfprobe/          Three-state task result contract + LastTaskFailed leaking across tasks (manual diagnostic)
    ├── killwait/          Whether KillAllRunningProcesses really waits for 7z to exit and whether the wait is bounded (manual diagnostic)
    └── releaseaudit/      Release audit: hidden entry points (DebugAutoDriver / TestHooks) must not be in deliverables; no Shell sync bypass in either build
```

Compared with the older version, the ten directories from `batchcontract` through `cancel_feedback` above (excluding the later `taskstatetmp_probe`) are new probes. The first nine have rows in `run_cs_probes.py` (including the blocked `move_probe`); `uiwidth` is a revision of an existing probe. Check each probe's source for its arguments. Do not launch a probe just to check usage.

> Of the 34 items, `progprep` counts once per language for three languages; one `menuprobe` item runs four combinations. `bench` counts as completed on exit code 0 and failed on nonzero, regardless of speed.
> Of the 40 candidate directories, `cancel_feedback`, `clickprobe`, `colorprobe`, `killwait`, `ltfprobe`, `releaseaudit`, `resultedge` and `taskstatetmp_probe` **do not appear in this driver's results table**. Their manual or dedicated procedures require separate review. The original entry points remain `BLOCKED_SAFE`. Compiled does not mean scheduled or verified.

### Limits of cancellation feedback and backup assertions

`cs/cancel_feedback/cancel_feedback.cs` takes, in order, the isolated copy's `Auto7z.exe`, an exclusive empty directory and an optional `expectedCancelLines` (default 1). The probe temporarily switches to UTF-8 during capture and restores the setting in `finally`. It counts occurrences of “已取消” (cancelled) in the captured text, not individual lines, and checks `LastTaskFailed`. This is a specific batch scenario. The product's duplicate feedback suppression requires the batch token to have been cancelled; do not infer that every cancellation timing produces only one line. Do not run this probe directly on the host.

`configbak_test.py` still has weak assertions: some paths treat forced termination after a timeout as a normal close. B3.2 does not compare the previous generation byte for byte, B6.3 can accept any readable backup and B8.4 requires only one matching sample. This cannot establish a normal close, the right backup generation or correct recovery of every corrupt sample. The original entry point remains `BLOCKED_SAFE`.

### Scope of verification and historical records

The recorded results apply only to the builds and checks identified for each run. The same `2.6.0.0` assembly version does not carry a pass over to changed code or a revised checker.

- Current tool checks cover only source, isolated copies or stand-ins. Copy-based checks of lifecycle document lookup distinguished preference for the new path, fallback when only the old path exists and failure when both are missing. Simulations of other gates are not verification of actual scheduling, real Windows permissions, reparse points or concurrent replacement.
- Historical builds, selected probes and substitute CLI / archive subsets do not count as current results. The two original failures of the historical cancellation probe stand; targeted results after correcting capture do not retroactively replace them. Skips, unexecuted items and completed benchmarks do not count as observed passes.
- **Earlier unverified scope** (see the dated update below): the original 59 regression and 20 system items, the full 34-item C# schedule, real GUI / screen reader / DPI, Explorer, registration and elevation, forced termination / Watchdog / recovery, the full password / split-volume / large-file matrix, and release gates. Before rechecking, review the isolated driver and verify the actual data root, process ownership, reports, return codes and teardown records.

#### Targeted checks and four heuristic rounds — 2026-12-30

- **Static:** 14 of 15 original checks ran, with 0 nonzero exits and 0 new failures. The old `uifreeze_check.py` chain was `BLOCKED_SAFE`; neither the substitute result nor the subsequent read-only run changes that record. Unreferenced methods, resource keys and standalone tools are review candidates, not deletion instructions. The earlier 91 registered static findings were not new defects. Region length warnings are distinct from pairing errors; splitting one region reduced the long-region count from 10 to 9.
- **Behavior:** 21/21 adapted Release probes reported 31 ok / 0 suspect. One handoff was a false pass: the processes never overlapped. Two preliminary batches were discarded in full (undefined `outdir`, then a failed `verify DACL` in the fixture). Only the fresh third batch counted after restoration was checked. These were driver faults, not product failures.
- **Mutation:** 11 KILLED / 3 SURVIVED = 11 of 14 mutation–criterion pairs (78.57%). Later improvements do not rewrite this score. **Boundary review:** all `ArchiveIntegrity` references were inspected; no consumer swapped the three outcomes. This was a static review, not execution of every branch.
- **File evidence:** the separate identity fixture checks existence before comparing bytes, times and object identity so an unexpected deletion fails the assertion instead of crashing the reader. Separate normal and portable fixtures distinguish initially empty state from unchanged `done` state and backup. For a round trip, check the unique extraction directory under the actual archive parent, not a guessed working directory.

#### Still unverified — 2026-12-30

The dedicated startup gate and five isolated watchdog comparison groups, including a monitored task interruption, do not establish real-world forced-termination coverage or portable crash recovery. Real GUI drag and drop, full keyboard traversal, screen readers, multiple displays, DPI scaling, high contrast, the three-language `progprep` run, the live Explorer/Shell protocol chain, registration and elevation still need separate acceptance. Release lacks the Debug race hooks and `--feed` by design, so those paths are **not covered** there. The original 59/20/34 schedules, full password/volume/large-file matrix and release gates remain unverified. Only three additional prerequisite checks were strengthened in the wider review (`lifecycle_race_check.py`, `ui_feed_test.ps1`, `cs/shellproto/`); the 1,524 candidate signals were not individually verified.

**Independent watchdog evidence (2026-12-30).** Debug and Release each passed 9/9 in isolation. All 12 monitored samples showed the exited launcher’s PID rather than the main PID. Restoring direct creation made all six monitored cases fail with `WATCHDOG_CHILD`. With the launcher missing, each main entry logged one warning, started no watchdog and exited with code 0. These checks used noninteractive entries and synthetic task data, not a live archive operation or Task Manager’s UI.

## Do not hard-code paths: use `projectpaths.py`

No tool should put an absolute project path from a development machine in its defaults.
The problem goes beyond “it won't run on a different computer”. Worse, **missing path → 0 files scanned →
no issues reported → exit code 0** makes “nothing checked” look like “checks passed”.

```python
from projectpaths import project_root, source_dir

P = sys.argv[1] if len(sys.argv) > 1 else str(project_root())
SRC = source_dir()          # Equivalent to project_root() / "Auto7z_WPF" / "Auto7z_WPF"
```

Resolution order in `project_root()`: caller-supplied `override` (its parent is also checked) → `AUTO7Z_PROJECT_ROOT` environment variable → upward search from the script's location
(look for sibling `Auto7z_WPF` and `testtools` directories) → upward search from the current directory.
An invalid explicit or environment value, or failed automatic lookup, exits with code 2. In the example, the command-line argument is assigned only to `P`, **neither validated nor passed to `source_dir()`**. The caller must explicitly pass a verified root to share it.

## Output directory naming contract: use `product_naming.py`

In `<source name>_<middle tag>_<16-character token>`, the middle tag is **localized by UI language**. New tokens use the base64url alphabet excluding `_`, but the character check still allows `_` in old tokens.
The tags come from `FolderTag_Compress` / `FolderTag_Extract` in the language dictionaries. **Do not copy these literals into tests.**
Obtain them through `product_naming`:

```python
from product_naming import folder_tags, is_product_dir_name, product_dir_name

for tag in folder_tags():        # Both tags in all languages, 6 in total
    ...
```

Why use one module? When the product changes a tag, scattered literals do not change with it.
The result is a silent mismatch: **tests keep constructing cases with the old tags and passing even though the product has switched tags**.
`product_naming` parses the product source and language dictionaries. Failure to parse required integer constants raises an error. Language tags are deduplicated. If no tags are found, two fallback tags are used (`compressed` / `extracted` if the source definitions do not match). A partial set is not guaranteed to be filled in.

**The length limit is parsed here too. Do not embed the number in tests.** It used to be `50`; it is now
`MaxPathComponentLength` (255, the product's limit for a single path component).
The parser accepts numeric literals and references to constants, so splitting the value across two constants in the product requires no test change.
What happens to a duplicate that hard-codes `PROD_DIR_MAXLEN = 50`? Once the product raises its limit, it can **legitimately**
generate a long output directory name that the duplicate rejects as “not an output directory”. The suite skips its own assertions
and reports an unearned pass. That is why the two duplicates in
`splitvol_test.py` and `heuristic_probe.py` were removed together in the 2026-12 change.

**Recognition must consider tags in every language**, not just the current one. Crash recovery uses this naming pattern as a deletion allowlist criterion.
Recognizing just one language can leave directories created before a language change unrecognized and uncleaned. A name match does not prove ownership or authorize deletion.

**Old names can still be missed.** Both `FileSystemHelper.ProductNaming.cs` and `product_naming.py` locate the last `_tag_` before checking the token length. In the synthetic example `s_compressed_A_extracted_1234`, they find `_extracted_` inside the 16-character token and see only four characters after it. Both reject the name. `TaskStateService.DeleteOutputDirectoryCore` retains the directory on a name mismatch; a test using the same matcher can overlook that residue. Check the expected path independently.

## Building the C# checkers

> **`BLOCKED_SAFE` in the real repository.** The build interfaces below apply only to an exclusive copy with verified paths. `--clean` deletes existing artifacts. Building does not mean executing.

Binaries belong **in their own directories** (such as `cs\verify\verify.exe`), not scattered elsewhere:

```powershell
python cs\build_all.py              # Build all tools
python cs\build_all.py shellcheck   # Build only the specified tool
```

`run_system_test.py` and `run_bench.py` have paths that invoke the builder for missing tools. Not every entry point builds them automatically. `run_cs_probes.py` initially marks a missing tool as skipped, but the summary may still count it as a failure for not running.

### Naming style checks

Source-check examples for isolated copies only (the placeholder means the copy's source directory):

```powershell
python namecheck.py                          # Check the source of the application under test
python namecheck.py "<copy-source-directory>"          # Check the specified copy for mutation testing
```

Rules (based on the styles observed most often in the project):

| Member | Style |
|---|---|
| Private instance field | `_camelCase` |
| Private static field (including `static readonly`) | `_camelCase` |
| Private constant `const` | PascalCase |
| Property (including `=>` expression bodies) | PascalCase |
| Method | PascalCase |
| Local variable | camelCase |

Exit code 0 = no inconsistency detected among matches; 1 = inconsistencies found (each listed with file, member, current name and expected style). An explicit path is scanned directly. An empty scan may also return 0, so check the path and coverage separately.
**Note**: `private static string X => ...` is a property, not a field. It takes PascalCase.

## Managing temporary file locations (`test_temp.py`)

> **`BLOCKED_SAFE`: the following is a common historical layout.** Do not prepare, migrate or reset a user's temporary directory or launch the original suites through this entry point on the current host. `temp_base()` uses `TEMP` or, if empty, `TMP`. If that is not an absolute path, it falls back to `Temp` under the local application data directory. If already pointed at the managed root of the same name, it takes the parent before appending the name. Verify that the resolved root is inside this run's exclusive area. The variable name alone is insufficient.

```
%LOCALAPPDATA%\Temp\Auto7z-WPF_Test_temp\
├── Auto7zTest_data\...    Runtime product data (a separate root for each suite)
├── _reports\...           Human-readable results: failure logs and JSON conclusions from *_check
└── .run.lock              Serial lock (see the section on locking below)
```

Why **redirect environment variables** instead of changing thirty or forty places in the source? Many checkers derive locations from
`os.environ["TEMP"]` / `tempfile.gettempdir()`. On success, `activate_env()` sets `TEMP`, `TMP`, `TMPDIR` and `AUTO7Z_TEST_ROOT`.
Some exceptions can leave it returning a path without redirecting anything. Cached paths may not change. Prepare and verify the root before imports, keeping the `safe_ops` allowlist (inside a managed root + marker in the path, among other checks).
**There is no need to relax any safety checks.**

Original interface: `--root`, `--status`, `--env` display the root, status and environment. `--prepare` creates directories, `--run` / `--run-all` launch a script or suites, `--migrate --apply` moves old directories, and `--reset` attempts to clear and recreate the managed root. A refusal or incomplete cleanup may merely print a message and return 0. A lock cannot prove directory ownership.

**Use the exact `TEST_TEMP_NAME` value `Auto7z-WPF_Test_temp`**. Its two `_` characters are separated.
Do not assume Windows collapses consecutive underscores into one. Verify the actual path before matching the allowlist.

## Final cleanup (`clean_test_artifacts.py`)

> **The original cleaner is `BLOCKED_SAFE`. Do not run it directly.** The original interface defaults to a dry run. `--yes` actually deletes; `--only` accepts `temp`, `build` and `cache`. The following historical target list does not authorize deletion. Do not scan user TEMP to delete by prefix or clean build directories in the real repository. Handle only targets registered in the isolated area and rechecked for ownership.

`--only` supports multiple comma-separated values. A misspelling **causes an immediate error and exit**; it is not silently treated as
another category and omitted from cleanup. The old interface relied on argparse `choices`. Multiple selection requires explicit validation,
or `--only temp,biuld` could silently clean only temp and make it look as though the cleaner could not remove build artifacts.

**Why deletion sometimes fails** (three historical causes; the first two have corresponding changes, the third is a requirement for a safe adaptation. The original entry points still risk terminating processes by name):

| Symptom | Cause | Remedy |
|---|---|---|
| `testtools\__pycache__` left behind | The cleaner competed with itself: the interpreter wrote `.pyc` files there during `import test_temp` | `sys.dont_write_bytecode = True` in both `clean_test_artifacts.py` and `run_all_tests.py` |
| `__pycache__` always left behind after `--keep-temp` | `--keep-temp` passed only `--only temp`, leaving caches outside the cleanup scope | Pass `--only temp,cache` instead |
| Intermittent failure to remove `bin\` / `obj\` / `Auto7zShell\build\` | Leftover test processes still held their images open (WinError 32). The same applies when Explorer loads `Auto7zShell.dll` | Only in an exclusive copy, reap this run's registered PIDs with verified path ownership. On failure identify the holder and **retry with increasing backoff**. No image-name termination or global `taskkill` |

The original cleaner targets three categories:

| Category | Scope |
|---|---|
| Test temporary directories | Entire managed root + legacy directory candidates under the temp base whose names contain `Auto7zTest`, `ackneg` or `rawpipe` (case-insensitive, not just prefixes) + loose files (`Auto7z-WPF_clean_report.json`) |
| Build artifacts | `Auto7z_WPF\Auto7z_WPF\bin`, `obj`, `objgui`, `objwatchdog`, `Auto7zShell\build` — five directories |
| Caches and generated files | `testtools\__pycache__`, `testtools\uifreeze_baseline.json`, `Auto7z_WPF\Auto7z_WPF\*_wpftmp.csproj` |

**Never delete** any source, `Auto7zShell\src\` (C++ source), **source and scripts** under `testtools\`,
or paths outside this run's exclusive scope. At planning time the original cleaner screens build directories by extension. If it detects source, it marks the entire directory unsafe and lists examples.
Files with `.g.cs` or `.g.i.cs` suffixes or names containing `AssemblyAttributes.cs` can qualify as generated by name alone. Other `.cs` files can qualify by header markers such as `auto-generated`.
This accommodates generated files in `obj`/`objgui`. It does not guarantee detection of all source or replace ownership checks.

### Three generated artifacts hidden in the source tree

These are neither source nor deliverables, but all three can remain in the project directory, so they are listed separately:

| File | Generated by | Why it can be removed |
|---|---|---|
| `testtools\__pycache__\` | Python interpreter | Importing `.py` can generate bytecode when writes are enabled. The cache can be regenerated after deletion |
| `testtools\uifreeze_baseline.json` | Historical output from `uifreeze_check.py` | Built-in XAML fingerprints take precedence; an external file can supplement them. Earlier versions wrote to the source tree or could fall back to it. The checker now writes nothing. Only `--temp-baseline DIR` reads a prepared supplement under the isolated DIR, subject to the safety checks above |
| `Auto7z_WPF\Auto7z_WPF\*_wpftmp.csproj` | **MSBuild WPF markup compilation** | See below |

`*_wpftmp.csproj` deserves a closer look because it is easily mistaken for an unexpected extra project file:

- Names look like `<project name>_<8 random characters>_wpftmp.csproj`. The historical record cites the naming rule in
  `Microsoft.Managed.After.targets`, line 32:
  `$(MSBuildProjectName)*_wpftmp$(MSBuildProjectExtension)`.
  The comment at line 26 of that file also states: *“WPF projects generate a project with a
  random name at build time”*.
- This is an XAML compilation intermediate. MSBuild expands page references into a temporary project and compiles that project.
  **Removal after compilation is not guaranteed.**
- **No direct reference was found in the main `.csproj`** (a historical test after deletion recorded 0 errors in both Debug and Release; this does not authorize deletion).
- In that test, after deletion, `Rebuild`, an incremental `/t:Build` and even an explicit call to
  `/t:GenerateTemporaryTargetAssembly` **did not regenerate it**. It appears to be residue from a particular
  build path, not a file produced on every build.

### Windows cleanup failures (historical issue)

Read-only attributes and `(DENY)(W)` ACEs may prevent cleanup. If permissions or ownership are unclear, preserve the evidence and report it. Do not force deletion, reset host ACLs or elevate privileges.

## Serial lock (`run_lock.py`)

**Testing and cleanup must never run concurrently.** Cleanup could remove temporary configuration halfway through a test,
causing a cascade of false failures unrelated to the product. Remembering to finish testing before cleanup is not reliable, hence the lock:

| Entry point | Does it hold the lock? |
|---|---|
| `run_all_tests.py` / `run_regress.py` / `run_system_test.py` / `run_cs_probes.py` / `run_bench.py` / `legacy_suites.py` / `dualcheck.py` / `combo_matrix_test.py` / `huge_file_test.py` | **Yes** when run independently; inherited when called by a parent driver |
| `test_temp.py --run X` | The launcher itself takes no lock. The target script's entry point determines whether it takes one |
| `test_temp.py --run-all` | Holds the lock for the batch and passes the inheritance variable to child suites |
| `clean_test_artifacts.py --yes` | Normally attempts to acquire the `CLEANUP` lock, mutually exclusive with `TEST`. The original script has a force path that can skip lock acquisition. Do not use it |

On detecting a conflict, `guard_test_run` terminates with `exit 2` and prints the holder and start time. **An ordinary lock is considered stale according to PID liveness**,
not a timeout. A timeout could mistake a 40-minute `splitvol_test` for a deadlock.
If the next process took over, both would write to the temp directory. I/O or parsing errors while reading a lock may be treated as a stale lock. Reading and then writing is not atomic acquisition; do not rely on this lock alone for exclusivity.

A parent can pass the lock holder's PID to a child suite via `AUTO7Z_RUN_LOCK_OWNER` (matching a non-stale lock enables inheritance but does not prove parentage). Without correct propagation the child may see
its parent's live lock and terminate with `exit 2`. The historical symptom was 18/18 passes in isolation but exit code 2 in regression.

**Ordering requirement**: run tests serially first. Only after all have finished may the run's own resources be cleaned up. Original batch and cleanup entry points remain `BLOCKED_SAFE`; holding a lock does not lift the restriction.

## Temporary directories and deletion boundaries

> **`BLOCKED_SAFE`:** Here `%TEMP%` refers only to this run's exclusive temp root. A matching name or allowlist entry cannot replace ownership registration. Do not operate on the host's actual temporary directory.

This project had a P0 incident: incorrect arguments in a test script and ill-defined deletion boundaries
wiped out the test tools' source code, breaking the entire test infrastructure.

Temporary resource deletion **must** therefore use the `safe_ops.py` allowlist or equivalent narrowly scoped checks. Do not assume every entry point complies. Four requirements are mandatory:

1. The target must be inside a managed root (the default uses `%TEMP%` after the redirection attempt during `safe_ops` import. If absent, it falls back to `C:\Windows\Temp`. Do not treat that fallback as isolated).
2. The target path must contain the marker `Auto7zTest`.
3. The target must not be the managed root itself.
4. Reject directories containing source-like files (`.cs`/`.py`/`.xaml`/`.csproj`…).

Reject deletion if any requirement is unmet. In practice, the source-extension check applies only to directories and may ignore an `OSError` during scanning; it does not protect individual files. The text returned by `safe_rmtree` can also indicate incomplete deletion. Clean up shared temporary directories together **only after all tests have finished**.
Do not clean up mid-test: an incorrect boundary check could delete a directory still in use.

**Source copies for mutation testing** are subject to the same allowlist. These copies contain `.cs`/`.xaml` source files.
Rule 4 should reject deletion when it detects them. Preserve the evidence for a maintainer to verify. Never remove source files first to evade validation.
Do not change the source extension list in `safe_ops.py` to work around this rule.
`guardcheck.py` watches this rule; weakening it removes a safeguard.

## Context menu registration

> **Registration, unregistration and UAC are `BLOCKED_SAFE` on this host.** Do not write to the real registry, trigger elevation, restart Explorer or unregister an existing menu at teardown. Real integration testing requires separate authorization and a restorable environment.

### Can tests trigger UAC?

The original scripts **can still trigger UAC**. These historical workarounds do not prove an absence of system side effects:

| Original path | Historical design and limitations |
|---|---|
| `regress.py` teardown | Checks registration state and may still invoke product-wide `-ur` if it detects residue, possibly affecting other copies. Do not try it on this machine |
| Switching modes in the old portable test | `SkipShellMenuSync` used to bypass synchronization in Debug. Neither build offers this switch now. Do not run old binaries |
| `cmdline_test.py` T6 passes `-r` / `-ur` | Designed to test argument recognition with a copy missing `Auto7zShell.dll`. Even without the DLL, unregistration checks for registry residue. This does not guarantee the whole path is free of elevation or side effects |

### Mode commit and menu synchronization are separate results

After a successful mode change, the application requests unregistration for portable mode or registration for normal mode. A failed synchronization produces a standard Warning subject to the logging threshold; it does not undo the migration. `true` means the mode was committed, not that registration succeeded. Do not report success if migration fails or if the `.config` directory remains after switching back to normal mode. BC5 checks the source only. Neither bypassing synchronization nor missing logs can prove success.

### Determining portable mode (a common probe mistake)

Portable mode **is not a configuration key**. On ordinary startup it is determined from disk: detecting the `program-directory\.config\` directory (`.config` in the program directory) means portable mode; detection failure is treated as non-portable. The recovery entry point can specify the mode separately.
The old `IsPortable` key in `Auto7z.json` is no longer read. A leftover key has no effect and need not be removed.

Any future isolated migration driver must meet both requirements:

| Requirement | Reason |
|---|---|
| Calculate the portable root from the **entry assembly** (`portable.exe` itself), not the target `Auto7z.exe` | The product prefers `Assembly.GetEntryAssembly().Location`, falling back to the application domain base directory if the location or directory is empty. The locations differ (probe in `testtools\cs\portable`, application in `bin\Debug`). Using `asmPath` would check a different directory. This once falsely reported that the portable directory still existed after switching back |
| Check runtime `AppPaths.IsPortable`, `DataDirectory` and the actual directories | The runtime property is distinct from the obsolete `IsPortable` JSON key. The old key cannot substitute for actual state |

> **`BLOCKED_SAFE`:** The retired probe cleared and recreated the normal data directory **before** checking for the Debug hook. It could later recursively delete `.config` beside the probe. Verify both the exclusive root for normal mode and the copy containing `.config` beside the entry assembly. Normal-mode redirection does not isolate portable mode. Never use the user's real `%LOCALAPPDATA%\Auto7z`.

---

## Data directory isolation: tests must not write a single byte to `%LOCALAPPDATA%`

> **The host's real data directory is `BLOCKED_SAFE`.** These are isolation requirements and historical incidents, not a guarantee that the original entry points are safe.

The application under test is **the real program**. It may write configuration, logs and `TaskState.json` to its data directory while running,
and check and extract `7-Zip` components as needed for compression, extraction and other operations. Normal mode defaults to `%LOCALAPPDATA%\Auto7z`,
the user's own directory. That caused a past incident: one test run left the user's `Auto7z.json`
containing test values, filled `Logs` and overwrote components. **Restoring everything after the run is not enough**:
Ctrl+C, a crash or interleaved suites can prevent or interrupt restoration.

The correct approach is **never to write there in the first place**. The product provides an explicit redirection point:

```
AUTO7Z_DATA_ROOT=<absolute-path>   ⇔   Put the normal-mode data directory under this absolute path (still named Auto7z)
```

See `DataRootVariable` / `GetLocalRootDirectory()` in `Auto7z_WPF/Auto7z_WPF/Services/AppPaths.cs`. If the variable is blank, unreadable or fails the product's path checks, normal mode falls back to the system's local application data directory. Ordinary startup checks for a `.config` **directory** in the program directory; no JSON file is required. Portable paths do not follow the normal-mode override.

### Why changing the `LOCALAPPDATA` environment variable is not enough

The product looks up the Windows known folder with `Environment.GetFolderPath(SpecialFolder.LocalApplicationData)`. Changing only the `LOCALAPPDATA` environment variable does not reliably redirect it. Use the product's normal-mode override.

### Test-side redirection requirements (`test_env.py`)

> **`BLOCKED_SAFE` until the exclusive root is confirmed.** Some modules initialize or reset the data root on import. Importing first and setting the environment later does not provide isolation.

1. `isolate_data_root(suite, reset=True)` requires an absolute `TEMP` and a valid single-component suite name. The path is fixed at `%TEMP%\Auto7zTest_data\<suite name>`; it cannot be TEMP itself or merely match a path prefix. Initial preparation and reset both validate ancestors, the actual resolved path and the target tree. Symbolic links and reparse points are rejected. An `os.walk` scan error stops the operation; deletion does not proceed.
2. An empty directory gets an exclusively created `.auto7z-test-suite`. Resetting a nonempty directory requires marker contents matching the suite name. **A nonempty, unmarked legacy directory is rejected for reset**. Preserve its contents and use a new exclusive TEMP. Do not add a marker, take over or delete the directory. Neither a non-reset path nor the presence of a marker proves exclusive use by this run.
3. Successful preparation sets `AUTO7Z_DATA_ROOT`. Prepare isolation before importing suites and creating `ConfigGuard`. The guard requires a valid TEMP, a data root at the prescribed level and a regular file as the target exe. It binds the identities of the root, exe parent and file. A failed recheck is rejected without fallback to the user's `%LOCALAPPDATA%`. These checks do not prove the provenance of the copy or exclusive use of TEMP.
4. The guard calls `lstat` on the `.config` entry itself beside the exe. Only `FileNotFoundError` means it is absent. If the entry exists or permissions or other errors prevent a decision, preparation is refused without automatic removal. This is stricter than the product's directory check.

**Do not mix the two preparation mechanisms.** `Lifecycle.before_all()` in `test_lifecycle.py` exclusively creates a new root. It refuses to take over the same configured root or reuse an existing one and does not write the suite marker above. It saves the old value before installing `AUTO7Z_DATA_ROOT`. At teardown, it restores the old value only if the current value still matches what it installed (removing it only if previously absent). External changes or deletion are left intact and reported as a conflict. Startup failure also triggers an attempt to undo redirection while preserving the evidence. Equal values cannot rule out an intervening change that was later reversed.

`before_each` and `after_each` still perform direct deletions. `own` and `track_process` only register resources; they do not automatically prove path ownership or verify PIDs, images and creation times. Unless a failure has already been sealed, `after_all()` attempts case teardown before checking registered processes. It still checks them if case teardown fails. It issues no further termination requests once an error has sealed the run, or when an exception in the test body leaves live processes, among other cases. Other paths may still call `terminate` / `kill`. On context exit, a nonempty `AUTO7Z_TEST_KEEP` can retain the suite root (a direct `after_all()` call defaults to not keeping it). This does not guarantee that every case, item of evidence or process will be retained. The outer driver must still verify ownership, preserve evidence and restore state as required.


| Suite | Data root |
|---|---|
| `run_cs_probes.py` | `%TEMP%\Auto7zTest_data\csprobes` |
| `run_regress.py` / `regress.py` | `%TEMP%\Auto7zTest_data\regress` |
| `run_system_test.py` | `%TEMP%\Auto7zTest_data\systemtest` |
| `splitvol_test.py` | `%TEMP%\Auto7zTest_data\splitvol` |
| `crashrecover_test.py` | `%TEMP%\Auto7zTest_data\crashrecover` |
| `heuristic_probe.py` | `%TEMP%\Auto7zTest_data\heuristic` |

### Pass that environment when launching the application under test

Given an explicit suite name, `test_env.child_env(suite, base=...)` prepares the child root without resetting it, using **the current process's TEMP**, and overrides the inherited `AUTO7Z_DATA_ROOT`. Only omitting the suite name preserves an existing value. Check whether parent and child TEMP values agree. For example, `regress → crashrecover` and `systemtest → splitvol` should each use separate roots for parent and child.

Check the environment actually passed to each `subprocess.Popen`, `subprocess.run` and `Process.Start`. A module merely defining `PRODUCT_ENV` is not enough.

The C# probes (`shellproto` / `guardprobe`) must also use the same variable to calculate the data directory,
or they may read the copy in `%LOCALAPPDATA%` and incorrectly conclude that the configuration did not take effect.

First verify that the actual data roots, portable directories and temp roots of both parent and child belong to this run. Then compare boundary snapshots within the isolated area.
Matching snapshots show only that no change was observed in the inspected objects. They cannot prove isolation of every write. Never try the original suites to see whether the host is affected.

### Hard stop for the retired `portable` driver

The old `cs\portable\portable.cs` recursively deleted `Auto7z` under the data root and called `SetPortableMode` by reflection. Switching back to normal mode without correct redirection of the normal root may affect `%LOCALAPPDATA%\Auto7z`.

**Historical incident**: running this probe without `AUTO7Z_DATA_ROOT` cleared and recreated the user's
`Auto7z.json` / `TaskState.json` / `7-Zip` components.
The current entry point prints `BLOCKED_SAFE` and exits before loading the product or preparing files. A missing or unrooted `AUTO7Z_DATA_ROOT` returns 4; even a rooted value returns 6. The check cannot establish ownership. A future driver must reject missing, unresolved or unexpected paths **before** any write and recheck the actual data directory after each switch.

The criterion uses **the product's reported `DataDirectory`**, not the existence of a particular directory.
After a successful switch to portable mode, `Auto7z` under the redirected root may disappear because the data moved, while the user's real directory may still exist.
An existence check can misclassify this normal situation as a boundary violation, as the first version of the gate did.

BC14 / BC15 in `behaviorcheck.py` check the redirection precondition and unconditional stop in source. They cannot establish the behavior of an older executable.

---

## Important: test hooks exist only in Debug builds

> Test-only injection must stay out of Release. No build may bypass registration synchronization. Normal-mode data root redirection is not one of these Debug switches.

### Rules

Examples of test hooks controlled by `#if DEBUG` (paths relative to `Auto7z_WPF/Auto7z_WPF/`):

| Location | Purpose | Status in Release |
|---|---|---|
| `Services/TestHooks.cs` (entire file) and call sites in `App.xaml.cs` | The `--feed` injection switch takes the `EnqueueFiles` path used after a drop | Not compiled; type absent and command-line switch not recognized |
| `Services/TestHooks.cs` and `Services/SingleInstanceService.cs` | `lifecycle_race_check.py` installs an observation point before pipe creation via `SetBeforePipeCreate` | No observation point |
| `Views/MainWindow.xaml.cs` | `colorprobe` uses `ProbeResultAppearance`, `ProbeClearResult` and `ProbeResultForegroundIsLocal` | All three methods absent |

These are source-level conditions, not reflection results for current binaries.

### Requirements for test scripts

1. **Items that depend on test hooks require a Debug build.** For example, `run_cs_probes.py` defaults to `--config Debug`. This is not permission to run it.
2. **Check for the hook; do not assume it exists.** If its absence is confirmed to be due to a Release build, record a skip, neither a failure nor a pass.
   Its absence in Release is correct.
3. `releaseaudit` requires `SetPortableMode(bool)` and rejects `SkipShellMenuSync` in **both** configurations. `regress.py` T22 reports the missing runtime coverage as `BLOCKED_SAFE` and records an issue, not a Release skip. It does not start the portable probe. Other parts of this suite, including teardown, remain unsafe.

### Why reflection probes are unaffected

`guardprobe` / `resultprobe` / `hashprobe` / `bench` all load the product assembly by reflection **in the test process**:

```csharp
var asm = Assembly.LoadFrom(asmPath);
var t = asm.GetType("Auto7z_WPF.Services.HashingService");
```

The product needs no `InternalsVisibleTo`, no change from `private` to `internal`,
and no special opening for tests. These probes are therefore designed to work with Release too.
They target real methods in the product assembly. This does not mean the current deliverables have been verified.

### Decision rule

Before adding any test convenience, ask: **Will this code appear in the user's `Auto7zGUI.exe`?**
If so, put it inside `#if DEBUG` or implement it via reflection on the test side.

## Main regression and system tests (historical entry points)

> **`BLOCKED_SAFE`: Do not run `regress.py`, `run_regress.py` or `run_system_test.py` directly on this host.**
> Even if `--app` points to a copy or `--config` selects another configuration, `kill_running()` in `regress.py` and `run_system_test.py` still forcibly terminates `Auto7z.exe` and `Auto7zGUI.exe` by image name. This can affect other sessions.

`regress.py` calls `isolate_data_root` before importing `config_guard`, but redirecting data does not isolate processes, windows or the registry.
Portable-mode tests may clear data. If teardown detects a leftover registration, it may attempt to unregister the extension and trigger UAC. Do not change the user's `%LOCALAPPDATA%\Auto7z` or rely on restoration at exit.

**The original 59 / 20 checks were not run.** `t_no_ghost` in `run_regress.py` checks only the default value of the Auto7z context menu handler for file type `*` under HKLM. A missing key or value (`FileNotFoundError` / WinError 2) counts as unregistered; insufficient permissions and other access errors mean failure. This does not rule out leftovers at other attachment points, in COM or in Approved.

## Command-line tests (historical entry point)

> **`BLOCKED_SAFE`:** T6 in the original `cmdline_test.py` involves `-r` / `-ur`: `check_switch_parsing()` actually attempts to launch a copy; it is not a parser-only check. A missing Shell DLL does not rule out registration risks. The historical substitute CLI checks excluded T6 and were not equivalent to the original T1–T7 below.

## Tests with a real cmd shell (historical entry point)

> **`BLOCKED_SAFE`:** The following describes the original test design. It is not a set of instructions for this host.

`cmdline_test.py` starts the executable directly with `subprocess` and waits for it to exit. This **cannot test** whether cmd itself waits
(the symptom in #13 was that cmd returned to the prompt immediately). `cmd_real_test.py` covers this separately and also launches the executable directly for some checks:

| Case | Scope |
|---|---|
| C1 | `-h`: usage appears; `MARK` comes after it, indicating that cmd waited for the output to finish. |
| C7 | Simulates a file held open for writing (does not prove exclusive access): must return in under 60 seconds without hanging, with exit code 1 and an explanation; the script checks for nonempty output. |
| C2 | Multiple files, `Y/N`: a prompt, an output archive and progress text before `MARK`. |
| C3 | A failing invocation must return a nonzero code. In these cases, 0 means success, 1 failure or cancellation, and 2 no task run. |
| C4 | Encrypted archive: a console password prompt and a colon at the end of the wrong-password retry prompt. Check that cmd does not take the input. |
| C5 | Missing input for `-z` / `-uz`: nonzero exit code and an error message. |
| C6 | Relative path: exit code 0 and a `.7z` archive. |

> **Do not wrap these cases in a `.bat` file.** In a batch file, cmd waits for GUI programs,
> so even a build with the wrong subsystem could “pass.” The script uses a single command line such as `cmd /s /c "… & echo MARK %TIME%"` to check whether cmd waits.

## UI automation (progress / cancellation)

> **`BLOCKED_SAFE`:** These are historical scenarios. Do not send input, messages or close requests to the real desktop or to windows whose ownership has not been verified. The real UI was not verified in this round.

| Script | Scope | Details |
|---|---|---|
| `ui_probe.ps1 -Scenario gui` | Progress text in the main window | Logs distinct UI Automation text samples matching `%` or `MD5`; it neither targets `MainText` by name nor requires a change. |
| `ui_probe.ps1 -Scenario shellmenu` | Progress and cancellation in context menu mode | Samples progress, calls `WindowPattern.Close()` and logs the wait result, system-wide 7z count and directories matching a name pattern under the sample. This does not prove that this task’s 7z exited or its partial output was removed. |
| `ui_feed_test.ps1` | Dropping files into the window (interface level) | Pass paths to the main window through `--feed` in a Debug build, enter the post-drop `EnqueueFiles` path and check that 7z actually starts and the progress text changes. Verify the GUI and sender images, window PID, sender exit and the 7z image, parent PID and start time. Missing ownership evidence or an unsupported build means not covered. |

**Do not run `ui_probe.ps1`.** Its `finally` forcibly stops `Auto7zGUI`, `Auto7z` and `7z` processes by name, without checking ownership.

**Why the drop test moved to the interface level:** The main window is borderless and transparent (`AllowsTransparency`); simulated mouse drags did not reach it.
The window's `IDropTarget` pointer could not be used across processes either: it was valid only in the target process's address space.
The product therefore has a **Debug-only** injection switch, `--feed`, which follows the same `EnqueueFiles` path as a completed drop.
`#if DEBUG` excludes this code from Release builds. The final product does not have this switch.

## Performance benchmarks

> **Original entry point: `BLOCKED_SAFE`.** The design and figures below are historical. No benchmarks were run in this round. Without verified isolation, B6 may overwrite the user's settings.

`run_bench.py` runs `cs\bench\bench.exe`, which uses reflection to call performance-sensitive methods directly in the program under test.

| ID | Measurement | Interpretation |
|---|---|---|
| B1 | `HashingService.CalculateDetailed` on one 256 MB file | Compare with B2. B1 ≈ B2 suggests SHA256 is close to the algorithm or I/O limit for that workload. |
| B2 | Streaming with bare `SHA256.Create()` | Reference for the upper bound. |
| B3 | `HashingService.CalculateDetailed` on compressible text | Approximates an archive workload. |
| B4 | Compression with `SevenZipService` | Throughput. |
| B5 | Extraction with `SevenZipService` | Throughput. |
| B6 | `ConfigService` reads / writes | Milliseconds per operation (`per_op_ms`). |
| B7 | `FileSystemHelper.GetSizeInBytes` on a directory with 5,000 files | Metadata lookup cost. |
| B8 | `FileSystemHelper.GenerateTaskFolderName` (source name + task type → directory name) | Historical rate: around 200,000 operations per second. |
| B9 | `Auto7zViewModel.SetPendingFiles` (receiving dropped files) | **The step on the UI thread**; lower is better. |

**B9 matters:** When a directory with 5,000 files is dropped, the receiving code classifies the inputs and creates lazy entries (`PendingFile.CreateLazy`),
without recursively measuring directory size on the UI thread. Compression measures input for split volumes as needed (`MeasureForVolume`), rather than calling `EnsureSizes` unconditionally.
Historically, this step froze the UI for about 80 ms before the change; afterwards it took about 0.04 ms.

Exit code 0 means the wrapper parsed at least one `BENCH` row and finished processing, **not** that every case ran successfully. There is **no hard threshold**: the benchmark tracks trends, not pass/fail performance.
Once it has rows, the script writes `%TEMP%\Auto7zTest_data\bench\bench-out\last.json` automatically,
**not `testtools\bench\`**, where each run used to leave an untracked file.

Like other suites, `run_bench.py` redirects its data directory with `isolate_data_root("bench")`
and passes the resulting environment to `bench.exe`. This is essential, not optional:
B6 is designed to call `ConfigService.Save` through reflection 200 times. Without effective redirection, this can overwrite the **real user's**
`%LOCALAPPDATA%\Auto7z\Auto7z.json` with defaults (Language / RuntimeMode / CompressionLevel were all overwritten in the incident).
`--baseline` specifies a historical baseline saved separately.

> Pointing `--baseline` at `last.json` itself is meaningless: the script writes `last.json` before reading the baseline.
> This compares the result with itself, giving `+0.0%` for positive baselines and `n/a` for nonpositive ones.


## The project's hashing service (SHA256)

`Auto7z_WPF\Auto7z_WPF\Services\Hash\HashingService.cs` implements hashing for checksum manifests. `GenerateSHA256` is a switch, not a call to `SevenZipService.GenerateSHA256`.
The view model creates a `HashingService` and calls `WriteChecksumManifest`. This method and the probe’s `CalculateDetailed` entry point both use `CalculateBatch`; only the manifest path supplies a destination and rejects conflicts with inputs or duplicate file names. The default algorithm is `sha256`. Other uses, such as data migration, compute SHA256 separately. Manifest callers should not inline another hashing loop.

**Application contract, not a `hashprobe` result:** Distinguish unconfirmed job closure (skip checksums) and checksum-only cancellation (DL-30) from a non-cancellation exception while generating or writing a manifest. Neither of the first two alone fails compression. For the exception, check that the completed archive and volumes remain, `LastTaskFailed` is set, `ReportChecksumWarning` emits a console warning in CLI mode and the local CLI exits `1`. Incomplete collection or hashing also counts as failure even if some rows were written. A same-named list is not proof of success.

Key source-level conventions (keep the related code in sync):

| Convention | Meaning |
|---|---|
| `BufferSize = 1024 * 1024` | A 1 MiB buffer for large sequential reads. With a positive total and an average file size below 1 MiB, the batch uses `SmallFileBufferSize = 64 * 1024` instead. |
| `UiRefreshMs = 100` | Throttles progress callbacks during reads to a 100 ms interval, not compression throughput. |
| `FileShare.ReadWrite` | Allows concurrent access where sharing permits it; it does not override exclusive locks. Files can change during a read, so the fingerprint comparison below is **required**. |
| `FileOptions.SequentialScan` | Sequential scan. |
| `"{0} *{1}"` | Output line format: `hash *filename`. |
| `new UTF8Encoding(false)` | Write `.sha256` in UTF-8 **without a BOM**. Many checksum parsers would treat the first digest as invalid with a BOM. |
| Fingerprints before and after a read | Compare `Length + LastWriteTimeUtc` when both samples are available. A mismatch **does not suppress the line** but adds the file to `HashBatchResult.ChangedDuringReadFiles` and sets `IsComplete == false`. An unavailable fingerprint is inconclusive, not itself a failure. Added in 2.5.0. Files that cannot be hashed go into `FailedFiles`; available lines may still be written to an incomplete manifest. If processing a nonempty set of valid paths yields no lines, the service attempts to remove any stale manifest and reports the outcome. |

Static conventions cannot establish that **the implementation computes the right values at runtime**. There is a separate runtime check (`t_hashprobe` in `run_regress.py`; a changed probe requires a rebuild in an authorized isolated copy).

`cs\hashprobe` uses reflection to call the real methods in the product assembly:

| Assertion | What it checks |
|---|---|
| Removed types | `SHA256Service` and the non-generic `RelayCommand` **must not exist** in the assembly. Removed in 2.4.0; reintroducing either trips the check. |
| Algorithm catalog | `HashAlgorithms.All` must have the same count as the reference table (18), with **set inclusion in both directions**. An extra or missing algorithm fails the check. |
| **Values for each algorithm** | **Compute all 18 digests individually.** Compare each with the fixed reference value, ignoring hex case. The length must be `DigestBytes * 2` and the line format must be `hash *payload.bin`. **This is why the probe exists:** checking only the default leaves 17 paths untested, and an incorrect digest can go unnoticed. |
| Single file | One line in `hash *filename` format; the digest matches a separate calculation. |
| Multiple files | Line count and the digest on each line. |
| Directory | Recursive expansion into per-file results; correct digest for a nested file. |
| Bad file | A missing file produces no line, but the good file still does. This does not mean the batch is complete. |
| Progress | Nondecreasing values in 0–100, reaching 100 at the end. |
| Cancellation | An already-cancelled token aborts the operation immediately with `OperationCanceledException`. |

Reference table and purpose: the fixed payload is the ASCII string `Auto7z hash algorithm probe` (27 bytes).
The probe hard-codes 18 expected values rather than generating them with the product. Its comment names **Python hashlib / zlib**, but the external source of each value has not been independently verified.
The point is to check whether the product is right, not whether it agrees with itself.
Algorithms covered: md5, sha1, sha224, sha256, sha384, sha512, sha512-224, sha512-256,
sha3-224, sha3-256, sha3-384, sha3-512, blake2s-256, blake2b-256, blake2b-512, blake3, crc32, crc64.

## Empty catch blocks: explain why an exception can be ignored

`cs_check.py` puts **empty catch blocks** (no statements, with or without comments) into two groups:

| Form | Handling |
|---|---|
| `catch { /* Failure to delete does not affect the result. */ }` | Explained → recorded, not a failure. |
| `catch { }` | Unexplained → **failure**. |

It **matches braces**, so it also detects a `catch` and a closing `}` on different lines with only comments in between.
Put the explanation **inside the braces**. A comment above `catch` does not count.

The rule allows an exception to be ignored only if readers can see why.
The tool checks for a comment, not **whether the reason holds up**. That still requires review.

Source check example for an isolated copy only:

```powershell
python cs_check.py "<Auto7z_WPF source directory>"      # Exit code 1 = problems, including unexplained empty catches
```

Of the empty catches, only **unexplained** ones contribute to `TOTAL PROBLEMS`, which also counts other problems. Explained catches appear under
`--- 已登记（不计失败）(N) ---` (recorded, not counted as failures), with `REGISTERED: N` at the end.
This makes it possible to spot explanations that have disappeared.


## Source encoding: do not rewrite files containing Chinese with PowerShell text cmdlets

Check ⑥ in `cs_check.py` examines source encoding because **an actual incident occurred here**.

### What happened

Reading with `Get-Content -Raw` and writing with `Set-Content -Encoding UTF8` looked like an ordinary string replacement:

```powershell
# Do NOT do this!
$c = Get-Content $f -Raw
$c = $c -replace 'old', 'new'
Set-Content $f -Value $c -Encoding UTF8 -NoNewline
```

Three things went wrong together:

1. On **read**, `Get-Content -Raw` in the affected Chinese Windows PowerShell 5.x environment decoded BOM-less UTF-8 bytes using the system ANSI code page (GBK).
   Chinese text turned into gibberish (`解压` → `瑙ｅ帇`, for example).
2. On **write**, `-Encoding UTF8` in Windows PowerShell 5.x added a BOM.
3. Line endings and some line breaks were lost as well, reducing the file from over 2,400 lines to just over 2,300.

The result was a garbled source file of more than 90,000 characters. Compilation failed outright and **there was no backup on disk**.

### Correct approach

For C# source, use tools such as `edit` / `write` that read and write UTF-8 precisely,
or specify the encoding explicitly through the .NET API:

```powershell
$t = [System.IO.File]::ReadAllText($p, [System.Text.Encoding]::UTF8)
[System.IO.File]::WriteAllText($p, $t, (New-Object System.Text.UTF8Encoding $false))
```

`[System.Text.UTF8Encoding] $false` explicitly requests **no BOM**, as required by the project.

### If the file is already corrupt

In the incident, the session log contained the `edit` operations (`old_string` and `new_string`) and `write` content.
These can be replayed in order on a clean base in an authorized isolated copy. Use only your own sanitized logs, write to a new file and never overwrite the live repository:

```powershell
python replay_session_edits.py <session.v4.jsonl> Auto7zViewModel.cs `
    --base <same file from the 2.4.0 backup> --out <reconstructed file>
```

The script only **reads** the session log. A patch whose `old_string` cannot be found stops replay with an error.
The base and patch sequence do not match; do not ignore this. The incident log was a `.jsonl.zstd` file. In the original recovery,
the bundled `7z.exe x` could unpack it (`Type = zstd`).

### Checks and failure criteria

| Finding | Failure? |
|---|---|
| Not valid UTF-8 | Yes. |
| UTF-8 BOM present | Yes (the project requires no BOM). |
| Known GBK corruption patterns (`瑙ｅ帇` / `鍘嬬缉` / `鏂囦欢` …) | Yes. |
| Unicode private-use character (U+E000–U+F8FF) or replacement character U+FFFD | Yes. |

The private-use check targets this kind of corruption: GBK decoding can map bytes to private-use characters,
which should not occur in this project's UTF-8 source files.

Source collection excludes `bin`, `build` and all `obj*` directories (including WPF's `objgui`).
MSBuild-generated `.g.cs` files there can carry a BOM by design; they should not be judged as project source.


## Checks related to the Shell extension

> **`BLOCKED_SAFE` on this host:** The following documents historical implementations and parameters. Do not run the original system suite or Shell probes directly, deploy to a user's directory, modify the registry or operate Explorer. Building the DLL does not verify real registration or context menu behavior.

Several conditions determine whether the context menu appears. The tools check them separately.

**Do not rely on the original suite to deploy `Auto7zShell.dll` automatically.** `ensure_shell_dll` in `run_system_test.py` may reuse a DLL already present. It tries to compile the tool only if `buildtool.exe` is absent and to build the component only if the build output is missing.
Do not run the existing legacy `buildtool.exe`, even with `--clean`: it lacks the newer output-directory safeguards. Entry points such as `run_all_tests.py` may reuse an old tool with `--clean`, declare success merely because a DLL exists and copy a stale file. The current **source** checks for a fixed drive and pins paths. After validation, `--clean` removes existing items from a reserved list of five files individually, not recursively. It uses a new, exclusive GUID staging directory, publishes the outputs and then clears staging. Publication is not atomic across the set.
This remains `BLOCKED_SAFE`. Only in an authorized, isolated environment should the tool and component be rebuilt independently from current source. Verify the tool's identity, each exit code and the provenance of this build's DLL before deployment. See the [Shell maintenance notes](../../Auto7zShell/README.md).

This support was added later. Originally the suite skipped the checks if it could not find the DLL.
As a result, four checks—menu items, scope, icons and the end-to-end path—**went unexecuted for a long time**.
The extension was already part of the project and took only one command to build. Skipping it left a gap in regression coverage.
Historical observation: once the missing step was added, the regression check for leftover context menu registration changed from failure to success,
because unregistration finally had an actual DLL to call.

Component CLSID: `{6C3F8A21-4B7D-4E5A-9A2C-3D710E5B8841}`. Original division of checks:

| Tool | What it checks |
|---|---|
| `check_reg.py` | Menu attachment points, COM class and Approved list. |
| `shellcheck`, `scopeprobe` | Menu creation, labels and scope. The `used == count` expectation in `shellcheck` applies to its sample with both items inserted, not all slot combinations. `scopeprobe` can report problems and still return 0. |
| `dataprobe`, `iconprobe` | `dataprobe` attempts `Initialize` → `InvokeCommand` directly and reports the result. It skips `QueryContextMenu` and `GetCommandString`, so on a fresh object there is no inserted slot for `ResolveCommandSlot` to resolve. Reaching the end returns 0 even if invocation failed. This proves neither actual archive creation, success nor process ownership. `iconprobe` checks menu icons. |
| `menuprobe` | Slot dispatch for compression `-z` and extraction `-uz` with both `--style ansi` and `--style unicode-null`. |

On its normal completion path, `menuprobe` prints `MODE=<switch>` or `MODE=none` last for scripts to inspect. The default quick path can forcibly terminate processes by image name. **Do not run it.**

**Why two `--style` variants?** Explorer does not guarantee a value for `lpVerbW`. It can set
`CMIC_MASK_UNICODE` but supply only the ANSI `lpVerb`. Without a special case for `lpVerbW == NULL`,
`LOWORD(NULL)` is 0 and can be interpreted as the compression slot. Historically this meant **clicking Extract could start compression**,
even though `InvokeCommand` returned `S_OK` and both the logs and the child process looked normal. `dataprobe` cannot exercise that shape
because it sets only `fMask = 0`. The current code falls back to the ANSI verb and requires that the selected slot was actually inserted.

The historical probe setup places `Auto7zShell.dll` and `Auto7z.exe` in the same copy's output directory. Menu icons come from the main executable.

**Expected scope** (`scopeprobe` samples; these are menu item counts, not a general formula for the return value of `QueryContextMenu`):

| Target | Menu items |
|---|---|
| Ordinary file | 2 |
| Ordinary folder | 2 |
| Root of drive C or D | 0 |
| Item in the Recycle Bin | 0 |
| Virtual path | 0 |

## Regression coverage

> **The original regression suite, `shellproto` and `cmdline_test` are all `BLOCKED_SAFE`.** These tables describe the design, not current test results or permission to run anything.

The CP936 and UTF-8 BOM comparison below records an earlier run. It is not the expected encoding for current redirected output; see the TT-09 clarification below.

In addition to main regression cases T01–T22, the table lists selected regression checks and related probes. It is not the complete schedule of `run_regress.py`: `dragprobe` and `taborder` appear in `run_cs_probes.py`, and the system suite also checks `taborder`.

| Check | Tool | Scope |
|---|---|---|
| Static checks (empty catches must be explained) | `cs_check.py` | Naming/type mismatches, documentation tags, path boundaries, empty catches and **source encoding**. Check ⑥ followed ⑤: invalid UTF-8, a BOM, GBK corruption patterns, private-use characters or the replacement character each constitute a failure. See the source encoding section for the real incident behind this rule. **Unexplained** empty catches fail; explained ones are recorded. The count varies with the code; see `REGISTERED: N` in the report. |
| Naming consistency | `namecheck.py` | Checks the conventions for fields, constants, properties, methods and local variables separately. Violations **fail** the check. |
| Consistent region structure | `regioncheck.py` | Unmatched delimiters or nesting deeper than one level fail. Spans over 150 lines are reported separately, not failed on length alone. |
| Write isolation during migration | `migration_gate_check.py` | B1 confirms writer entry; B2 requires a wait of at least 1,000 ms. B3 samples the end-of-work signal immediately on obtaining exclusive access, requiring a non-null scope and a closed gate. The writer sets the signal **while still holding the read lock**. B4 separately checks that work and lock release returned normally and the thread exited. E uses `ConfigService.Save` with a synthetic `Info` configuration, then reloads and checks the read-only threshold before comparing closed/open writes. F expects the lock file to remain if finalization cannot acquire the gate and to be removed on retry once it reopens. G checks acquisition, action and release in the actual logging, configuration and task registration methods and rejects `IsClosed` or a separate diagnostic channel without exemptions. `run_regress.py` expects 37 results. Missing required evidence fails the check. |
| Manual diagnostic tools can still run | `manual_tools_check.py` | Exercises the six formerly **manual-only** tools `check_reg` / `diff_reg` / `ack_negative_test` / `raw_pipe_test` / `mutation_runner` / `replay_session_edits` in sequence. It **only checks that they still run** (allowed exit codes and no unhandled exceptions). It **does not duplicate their individual functional criteria in the regression suite**. They used to be outside all automation: historically, 19 tools had no references and 4 crashed with `NameError` as soon as they were called. Breakage went unnoticed. |
| Behavioral constraints | `behaviorcheck.py` | BC1–BC33: 33 distinct static assertions. BC5 checks mode commit, normal Shell synchronization and independent failure reporting. BC14–BC15 guard `portable` redirection and the unconditional stop. BC16 excludes the old two-state overload. BC17–BC18 cover the two 2.5.4 output-loss paths: retain completed archives on checksum cancellation and end the fallback wait only after the worker exits. BC19 guards the “Preparing” progress event; BC20–BC22 check for an integrity decision before crash cleanup, retention when the result is unknown and extraction of the components before verification even on first use. BC23–BC28 and BC30 guard **Watchdog** structure: bind the log context before recovery, start after the recovery return and before injection or command routing, not at task registration, use the same loop-breaking variable at both ends, enclose the source in `#if WATCHDOG_ENTRY`, redirect manual launches to the GUI, verify and pin an existing candidate root without loading the UI, and submit relay and watchdog events at their actual severity through `WriteLog` without private filtering or file writes. BC29, BC31 and BC32 check the icon declarations for the three executables. BC33 puts explicit help ahead of GUI drop handling. **These are static source checks, including call order for BC23.** `watchdog_test.py` targets runtime Watchdog behavior. |
| Protection against destructive operations | `guardcheck.py` | Checks for four rule markers in `safe_ops.py` and exercises the guard with dangerous sample inputs. |
| Matching dictionary key sets across three languages | `find_dead2.py` | Target: equal key counts and no extra keys. `t_dead_keys` compares the counts it parses and looks for reports of extra keys. Failure to parse any counts does not by itself fail this check. |
| Ownership of leftover directories | `ownership_check.py` | Cases C/H expect unmarked samples to be retained. Case I uses the real startup recovery path to contrast failed continuation volumes with a complete set. The old expectation—only clean generated names marked with this `JobId`; always retain unmarked directories and those with mismatched or linked markers—is **not a global guarantee**. Current crash recovery preserves `Complete` and `Unknown`; only `Incomplete` can proceed to cleanup, subject to generated-name, path and reparse-point checks. A matching marker can allow broad deletion, including unrelated files and subdirectories added later. A detected but mismatched or unverifiable marker does not qualify for the missing-marker fallback. With no marker, cleanup can still remove top-level files by name: `.7z/.zip/.tar/.gz/.zst/.xz/.bz2` followed by `.tmp` or `.NNN`, or any name followed by `.NNN.tmp` (exactly three ASCII digits, including `000`). User files with matching names are at risk. Fixtures must follow the product's naming structure, e.g. **`<source name>_<压缩文件\|解压文件>_<16-character hash>`** (the compression or extraction tag is recognized across supported languages). An old length test such as “43 characters” can silently miss all outputs after a format change and yield an unwarranted pass. |
| State and locks | `cs/state_probe/`, `g8_check.py` | The helper checks limited top-level removal without a marker, and the risk of recursive deletion of mixed files with a matching marker. This does not certify end-to-end recovery. P2-02a recognizes the array/loop writer. Registration tests verify the four-line lock including UTC process start and compatibility with old three-line locks. |
| Resources and JSON | `langkeycheck.py`, `cs/progprep/`, `cs/jsonrt/` | Distinguish shared resource keys from the implicit caption style and the two precisely scoped link focus rings. `progprep` switches resources without invoking Shell synchronization; only source and compilation were checked, not three-language execution. It remains restricted. For flat JSON fixtures check raw numeric tokens as well as round trips, with quoted numbers as negative controls. `jsonrt` takes only the subject assembly and calls public `Build` / `Parse` in memory. `fsboundary_check.py` C checks `ConfigService.Save` / `Update`, target and backup checks and publication in source, not real writes or refusal on disk. |
| Layout and freeze | `appearancecheck.py`, `uifreeze_check.py` | The reviewed `eed6b57` refactor changed the count from 520 to **525** (overlay +4, palette +1). Count values by file, control and attribute, including repeats; **149** is the global count of distinct `attribute=value` pairs. An existing-value substitution or a swap within a file must be detected. Of 11 built-in XAML fingerprints, 10 changed; `App.xaml` did not. The regression still has **2** items: UIFREEZE-1 checks contents (CRLF normalized to LF); UIFREEZE-2 checks the file set. Neither is visual acceptance. |
| Single instance | `heuristic_probe.py` | First prove that the receiver is ready and still alive, then check sender exit, receiver processing and the archive created exclusively by the receiver, including its contents. No overlap is reported as not covered, never a pass. The receiving service host is not a real GUI window. No process cleanup by image name. |
| Single archive and entry comparison | `heuristic_probe.py`, `probe_output.py` | Absence of volumes is insufficient. Check expected exit code, format, entries and contents or absence of output independently for each entry; reject extra output. Save both raw streams before comparing full text, not just the first line. In this controlled run `decode_output(raw, entry, stream)` uses strict CP936 for CLI and UTF-8 with BOM for GUI. Empty streams and BOM-only stderr mean no text. On four pairs, forced strict UTF-8 failed 4/4, replacement decoding gave 4/4 false differences and the entry-specific text matched 4/4. Do not generalize this encoding to other hosts. |
| Pipe publication race | `lifecycle_race_check.py` | Check the loaded image and hashes before and after, mutex, observation point, stop before release, elapsed time and actual listener exit. Missing hooks or incomplete timing evidence give an uncovered result (summary exit 2), not success. |
| Tooltip quality | `tipcheck.py` | Checks `Tip_*` **content**: width above the threshold (default 200, CJK counts as 2), empty text, actual newlines, repeated spaces used to force wrapping, long unbroken strings in English, matching `Tip_*` keys across three languages and consistent Chinese and English punctuation. **Why a separate check?** `langkeycheck` checks key presence and `uiwidth` checks visible control labels; neither covers tooltips. English tips grew past 150 characters unnoticed. For a plain string, the default WPF tooltip template uses `TextWrapping=NoWrap`, creating one long unreadable line. The product switched to an explicit `TextBlock + Wrap + MaxWidth=340`; this check guards against excessively long text returning. |
| Shell extension registration/unregistration contract | `shellreg_check.py` | Statically compares the hives used to write and remove Approved entries. It also checks the path, order, transaction and copy binding, and the explicit `DllInstall` export and elevation path. This does not establish actual permissions, every registry entry or Explorer loading behavior. |
| No stale names; consistent references | `renamecheck.py` | Old names gone, new names defined and referenced in XAML, and no incorrect type terms in control names (regression protection for B04). |
| Runtime check of the recursive deletion guard | `cs\guardprobe` | **Calls the guard directly via reflection** on real paths to detect a guard that exists but has no effect. There are 26 planned checks in three groups. (a) 12 recursive deletion checks: allow the data directory and its descendants; reject the containing roots, unrelated paths, empty strings, null and escapes via `..`. (b) 11 checks for the 2.5.0 write boundary `FileSystemHelper.IsUnderDirectory`: allow the directory itself, direct and nested files, `..` that stays within the root and changes of case. Reject a sibling sharing the root's name prefix (`rootX` vs `root\`), `..` escaping the root, unrelated absolute paths, empty/null paths and an empty root. (c) 3 checks for the 2.5.0 size calculation `GetSizeInBytesDetailed`: byte and `skipped` counts must be accurate for a normal directory (incorrect traversal shows up in the byte count); a nonexistent path must return -1. **Both directions are tested** so a guard cannot pass by always returning the same answer. |
| Runtime result-color contract | `cs\resultprobe` | **Creates** `Auto7zViewModel` **via reflection**. Requires `SetResult(string, ResultSeverity)` and rejects `SetResult(string,bool)`. The `PropertyChanged` callback checks whether the notification names `ResultText` (`SetProperty` uses `[CallerMemberName]`, which would otherwise supply the method name), whether `IsResultFailed` already has the new value at notification time (red or green in the failure/success samples), and whether unchanged text still triggers notification. Static checks cannot establish those three behaviors. |
| First click and keyboard activation of custom-drawn buttons | `cs\dragprobe` | Six groups, all evaluated in-process because simulated mouse input cannot reach the target window on a locked or noninteractive desktop. **(A)** Call `WindowHelper.IsInteractive` via reflection: elements inside button templates, the title and the minimize/close `Path` elements must **not start a drag**; blank space on `RootGrid` **must still allow dragging**. Both directions are checked; always-interactive and never-interactive implementations both fail. **(A2)** Reproduce the **old** test inline and require at least one misclassification (historically 3/3). This shows the probe can tell the implementations apart. Without it, `[A]` would show only that the new code is self-consistent. **(B)** A simulated press must return immediately without entering the modal move loop. **(C)** Enter and Space on the title toggle the mode panel and toggle it back; Enter on minimize must work. **(D)** With the panel open, the three mode buttons, title, minimize and close must all be in the Tab sequence. **(E)** The progress window's custom buttons have no `InputBindings`; activation uses the fallback that replays press/release events. **The old-behavior control for `[B]` could not distinguish the two behaviors on a locked desktop.** The report recorded “No,” not a pass. |
| Tab coverage and order | `cs\taborder` | Static scan plus **runtime focus traversal**. The static scan lists controls in `TabIndex` order and reports duplicates on a page, except the intentionally shared index 23 for the mutually exclusive `CheckBox_SolidMode` and `CheckBox_Zstd`. For ties WPF uses visual-tree order, which need not match the visible layout; this often makes Tab appear to jump around. At runtime the probe actually calls `MoveFocus(Next)` around the cycle and checks that **all eligible visible, enabled, focusable stops are reached** with no repeats inside the cycle. Custom-drawn non-`Control` stops (`Grid`/`TextBlock` with `KeyboardNavigation.TabIndex`) count too. Reading only the CLR `TabIndex` would print `-1` for these stops and **hide** numbering errors. Five windows are covered. Historical counts: main window 23, message 4, password 5, About 4, progress 3. These are not fixed current counts. |
| Runtime check of the project's hashing service | `cs\hashprobe` | **Calls** `HashingService.CalculateDetailed` **via reflection**. Checks **each of 18 algorithms** against fixed reference digests (value, length and line format), plus directory recursion, skipping a bad file, monotonic progress and cancellation. The removed `SHA256Service` and non-generic `RelayCommand` must be absent from the assembly. **Why every algorithm?** The product supports 18 digests. Testing only SHA-256 leaves 17 paths untested; an incorrect computation can still produce a checksum file without reporting an error. |
| No leftover context menu registration | Registry query | The aim is to leave no registration behind. `t_no_ghost` checks only the default value of the Auto7z handler for `*` under HKLM. |

The static check (`cs_check.py` ⑤) looks only for **keywords** indicating a boundary check before a recursive deletion site.
It **cannot tell** if a guard has been changed to “always allow” or “always reject.”
That is why the runtime probe `guardprobe` is also needed.

Main regression case IDs:

| ID | Scope |
|---|---|
| T01 | Archive formats: 7z / zip / tar. |
| T02 | Compression levels Store / Normal / Ultra (compare using compressible text). |
| T03 | Split volume sizes: 0 / 1 / 2 MB. |
| T04 | SHA256 checksum file (compare the actual digest). |
| T05 | Password encryption: the correct password allows extraction; the wrong one must fail. |
| T06 | Two-step tar + zstd workflow (check for a leftover intermediate .tar). |
| T07 | Compression/extraction round trip. |
| T08 | Empty folder (the output should not end in .001). |
| T09 | Filenames with special characters. |
| T10 | Deeply nested directories. |
| T11 | Merge question (prompt in the console in command-line mode). |
| T12 | Output path: fall back for an invalid path and write to a valid path. |
| T13 | Mixed input in automatic mode (archive + ordinary file). |
| T14 | Preserve historical configuration keys (no longer removed). |
| T15 | Warning for an invalid format value. |
| T16 | Key counts, duplicates and consistency across the three language dictionaries. |
| T17 | Separate log streams and cleanup of expired issue logs. |
| T18 | Damaged archive and empty file. |
| T19 | Invalid volume sizes (negative / nonnumeric / overflow). |
| T20 | Rebuilding a damaged configuration file. |
| T21 | Leftover 7z processes. |
| T22 | Portable migration in both directions — `BLOCKED_SAFE`, not run; registration requires separate verification. |

## shellproto coverage

| ID | Scope |
|---|---|
| T1 | Multiple files via shared memory (`#mappingName:byteCount:eventName`). |
| T2 | 200 files, modeling a list that could exceed the command-line length limit. |
| T3 | Mode switches `-z` / `-uz` / `-a`. The `-a` case sets `expectedCount = 0`, so it does not assert the received count. |
| T4 | Direct paths without a shared-memory marker. |
| T5 | Single instance: require an isolated absolute data root, watchdog suppression, both executables and no conflicting instance. Verify a ready, live GUI receiver, both images, sender exit 0, a mapping receipt, one remaining instance and a single archive in the directory for this request. Missing evidence means not covered. A mapping receipt alone is not an enqueue ACK. **`BLOCKED_SAFE`: do not run directly.** |

### How the probe waits: conditions rather than a fixed sleep

Before 2.5.0, each T1–T4 case used `Sleep(6000)` → `Kill` if still running → `Sleep(800)` → only then look for
the “N files in total” line in the log. **Every step was a gamble.** On a busy machine, or if the 200 files in T2 simply took slightly longer,
the process could be killed before it wrote that line. The log then showed zero files and a perfectly healthy product was reported as
having “received no files.” That was the cause of the intermittent, hard-to-reproduce `shellproto` failure:
it measured whether the run could finish within 6 seconds, not whether the shared-memory arguments were correct.

`WaitForReceivedCount` now polls new log data every 200 ms. It returns once a positive expected count is reached;
if the process exits, it allows another 300 ms for the final writes before reading again. The polling budget is 20 seconds. If it has not exited after a further 3 seconds, T1–T4 report failure and retain evidence rather than force termination.
For positive targets the received count must still match exactly. This removes the implicit 6-second deadline, not all time limits. **Do not use the original entry point or terminate processes without verified ownership.**

## cmdline_test coverage

| ID | Scope |
|---|---|
| T1 | `-h` displays usage and exits with 0. Usage must list `-a` / `-z` / `-uz` / `-r` / `-ur` / `-h`. |
| T2 | Three mode switches on an ordinary file: `-z` and `-a` produce an archive; `-uz` does not. |
| T3 | No mode switch → automatic mode. |
| T4 | Simulates dropping onto the executable icon by passing a path on the command line. This is not a real desktop drop. |
| T5 | Pass multiple files in one invocation. |
| T6 | Recognize `-r` / `-ur` as switches rather than file paths. The script tries to launch a copy; this is not a parser-only test (original entry point `BLOCKED_SAFE`; not run in this round). |
| T7 | The unknown switch `-X` must produce an error, exit with 2 and create no archive. The product used to ignore it silently and return 0. |

## Notes and precautions

- **Do not hard-code absolute paths again.** The check scripts once defaulted to a personal directory on the developer's machine. On another machine they would
  raise `SystemExit(2)`. Worse, “path does not exist → zero files scanned → nothing reported →
  exit code 0” made “not checked” look like “passed.” `projectpaths.py` provides shared path helpers:

  - `projectpaths.project_root()` looks up the directory tree from the script location and then, if necessary, from the working directory. It looks for
    `Auto7z_WPF` and `testtools` side by side. An explicit override or `AUTO7Z_PROJECT_ROOT` takes precedence and must pass validation.
    Support for a positional path and the kind of directory expected depend on the script.
  - **Empty-scan protection: `guard_scan()` exists, but the checkers do not call it.**
    `projectpaths.guard_scan()` exits with code 2 if the scan has fewer than the minimum number of results (default 1).
    Its comments explain why: scanning zero files is not passing a check. The helper is defined and exported in
    `projectpaths.__all__`, but the scripts below do not call it. Distinguish invalid paths from existing directories with no matches:

    | Behavior | Script | What the source shows |
    |---|---|---|
    | **Checks for required inputs** | `tipcheck.py` `shellreg_check.py` `guardcheck.py` | **exit 2** for no dictionary, missing `ShellExtension.cpp` or missing `safe_ops.py`, respectively. This is not a general check on scan counts. |
    | **Checks the directory, not the count** | `cs_check.py` `regioncheck.py` | **exit 2** for a missing directory (`cs_check.py` also requires a path argument). An existing empty directory can still produce **exit 0**. |
    | **Checks specified source text** | `behaviorcheck.py` | **exit 2** for a missing directory; **exit 1** when required files are absent in an existing empty directory. This is a failed assertion, not a pass or a specific empty-scan diagnostic. |
    | **Potential false passes** | `namecheck.py` `find_dead2.py` `nullscan_check.py` `cleanlinesscheck.py` `cleanliness2_check.py` | An empty main scan does not in itself force failure. The outcome also depends on path resolution, other inputs and the checks performed. |
    | **Required scan evidence** | `orphan_check.py` `coupling_check.py` | The former rejects missing product XAML or no scanned private/internal members. The latter rejects a scan with no product types. Neither proves the input tree is complete. |
    | **Candidate report** | `deadcode.py` | Uses its own search roots. An unexpected positional path can cause an argument error (exit 2); that is not empty-scan protection. Normal completion returns 0, even with candidates. |

    **Implication:** A wrong path or an empty source tree can lead to a false pass. For example, an invalid `AUTO7Z_PROJECT_ROOT` is rejected
    by `project_root()`, but that does not guarantee that every script scanned the intended files. Even output such as `PASS`, `全部一致 ✓` (“all consistent”)
    or `TOTAL PROBLEMS: 0` does not prove coverage. Check the resolved path, the actual files and the number of items checked.
    Where a checker collects a source list, `projectpaths.guard_scan(sources)` could validate it before the results are evaluated.
    Checkers that use fixed files, multiple roots or reports need their own input and coverage checks.
    `cs_scan.py` reports traversal errors and rejects links or nonregular source files encountered in the scan. It is not a semantic parser. `archcheck.py` and `coupling_check.py` now narrow exceptions to specific code locations; `renamecheck.py` still uses textual reference counts. Five private `ArchiveReceipt.cs` candidates remain under `ORPHAN-1`; they require review and are not proven dead code.
  - By default, `regress.py` locates the target at `PROJECT / "bin" / "<config>" / "Auto7z.exe"`.
  - `find_dead2.py`, `cs_check.py`, `namecheck.py`, `regioncheck.py`, `behaviorcheck.py`, `shellreg_check.py`, `renamecheck.py` and `tipcheck.py` accept paths. `cs_check.py` requires one; `shellreg_check.py` expects the project root. All of these except `cs_check.py` have project-relative defaults.
    `tipcheck.py` accepts the product source root or a language dictionary directory, including `--dir <language dictionary directory>`.
    `--max-width` changes the threshold; `--json` requests machine-readable output.
- **Check each output stream separately.** For files and pipes, capture raw `stdout` and `stderr` before any shell conversion. Check strict UTF-8 without a BOM, including help, unknown or conflicting options, task output and diagnostics. An empty stream should contain zero bytes. Check exit codes independently.
  A stream still connected to an interactive console follows its output code page (for example, 936 or 65001). `decode_console` in `run_system_test.py` tries UTF-8 before GBK, preferring a result without replacement characters. That heuristic cannot verify redirected bytes.
- **Two main executables serve different launch contexts.** `Auto7z.exe` is the console entry point (without arguments it prints usage and exits with 2).
  `Auto7zGUI.exe` is the GUI entry point (double-click / Start menu / context menu / drag and drop). With no arguments it normally opens the main window if it owns the instance.
  `run_regress.py` delegates the main cases to `regress.py`, which prefers the GUI for argument-free launches such as rebuilding the configuration. Its fallback to the supplied executable if the GUI is missing does not guarantee equivalent behavior. `shellproto` now requires both CLI and GUI; T5 does not fall back.

  **The third executable is `Auto7zWatchdog.exe`.** It is not the application entry point to pass to ordinary tests.
  Watchdog itself is the subject of `watchdog_test.py`. Both main entries can start it automatically at program startup, before any task.
  For scenarios **not testing Watchdog**, the test requirement is to suppress it with `AUTO7Z_NO_WATCHDOG=1`.
  Otherwise cleanup cannot be attributed reliably: the recovery instance and the test's own restart compete for the same lock.

  **A switch alone does not make the two main executables interchangeable.** GUI launches with paths normally follow drop handling; the console entry point considers the Explorer parent when identifying a drop.
  A Shell shared-memory argument plus a mode switch still follows the context menu path. Explicit help takes precedence over task dispatch; unknown or conflicting switches must be rejected before help is handled.
  For plain `Auto7zGUI.exe` paths without a switch, check the receiving main window’s selection when the batch starts, including a change while queued. Check the actual output: `Zip` packs a selected `.002`, not `.001`. Contrast explicit `-a`, `-z` and `-uz` with the CLI and small-window defaults (both `Auto`).
  Only calls with console semantics share `RunConsolePipeline`. The GUI then tries to attach to the parent console (`AttachConsole`). The `-X` comparison in `heuristic_probe.py` establishes only the behavior of the cases compared.
  If no console can be attached, text may not appear, but the process still returns an exit code.
- **Local command-line tasks do not use the GUI for task prompts.** The multi-file merge question goes to the console.
  End of input or a read error defaults to merging. An open input stream may still block waiting for a line. The regression script uses `stdin=DEVNULL` to disconnect input.
  **Command-line task failures go to the console rather than an error dialog.** Output need not be exactly one line. Registration and elevation are separate.
- **System-state changes are `BLOCKED_SAFE`.** This describes the product contract only: both registration (`-r`) and unregistration (`-ur`) can trigger UAC.
  The Approved list is under HKLM and menu attachment points are under `HKLM\Software\Classes`. The application notifies Explorer through
  `SHChangeNotify(SHCNE_ASSOCCHANGED)`. Do not edit the registry manually or restart Explorer on this host.
- **On success, `QueryContextMenu` returns the highest relative command slot actually inserted plus one**, not the menu item count or a fixed `S_OK`.
  With no insertion it returns 0 (no commands for Explorer). If only extraction slot 1 was inserted, it still returns 2. Error HRESULTs are separate.
- **With C++ multiple inheritance, `QueryInterface` must return the pointer for the requested interface.**
  `IContextMenu` and `IShellExtInit` have different offsets in the object.
  Always returning the `IContextMenu` address can make Explorer call the wrong method and silently disable the extension.
- **Cleaning the real component directory is `BLOCKED_SAFE`.** Never delete files in `%LOCALAPPDATA%\Auto7z\7-Zip`. A dummy component can trigger an “unsupported 16-bit application” error. In case of contamination, use a fresh, exclusive data root.
- **Other tests can clear the 7-Zip components.** Portable-mode regression tests can clear the data directory,
  taking the components with it. If the component is missing, `splitvol_test.py` first attempts a small compression task to get the product to unpack it again
  (the message says “component missing, run a task first”). If the component is still absent, the script exits with 2.
  Any component warm-up must also be confined to an isolated copy and the current run's data root.
- `close_gracefully` in `regress.py` first calls `kill_running()` by image name, then starts the program and waits for it to exit.
  If it is still running, the script tries to send WM_CLOSE to visible windows for the PID so that settings can be saved on exit. A timeout can lead to forced termination. A live process does not establish GUI mode or ownership. **`BLOCKED_SAFE`: do not run.**

## What automation cannot establish on its own

> **`BLOCKED_SAFE` on this machine:** The following are outstanding acceptance scenarios, not operating instructions. The real desktop, registration, elevation and portable-mode migration require separate authorization and a dedicated, restorable environment.

1. **Explorer context menu** — Whether the context menu for files shows “Compress with Auto7z” and “Extract with Auto7z” (`用 Auto7z 压缩` / `用 Auto7z 解压`).
2. **Multiple selection** — For three files selected for “Compress with Auto7z,” check that they arrive as one batch. The product may ask whether to merge. The answer determines whether the files are packed together or separately. A sending process and a Watchdog helper may also exist; neither one process nor one archive is guaranteed.
3. **UAC elevation** — The elevation prompt during registration and the registration result.
4. **Portable mode** — Assess data migration and menu synchronization separately. On entry, check `.config\Auto7z` and the unregistration result. On exit, check the normal data root, whether `.config` was removed and the re-registration result. Cancelled elevation, a directory in use or a failed operation can leave data or registrations behind. Automatic restoration is not guaranteed; if the `.config` directory remains, the next launch may still enter portable mode.
5. **Interactive prompts** — Whether the default to merging when command-line input is unavailable is appropriate.
6. **Single instance** — Distinguish the main window and small progress window from an interactive CLI owner that only saves incoming work without using the script’s input or changing its exit code. Check the scope and READY handshake, rejection of old or mismatched clients, and a verified local write before a positive ACK. This is not task completion. An unknown handoff result requires verification; do not blindly resubmit.
7. **No new main window in context menu mode** — A locally handled compression task should show the small progress window, not open a main window. A request accepted by an existing main window is a different path.
8. **No command-line task error dialog** — A local command-line task should report failure in the console rather than display an error dialog. The number of output lines is not the criterion.
9. **Automatic queuing (successive context menu requests)** — For the main and small windows, check that a new valid second batch accepted while the first is running starts once, automatically and only after the first ends. Closing a busy main window should stop new admissions, request cancellation of the current batch and drain accepted batches before exit. Repeated close requests should not cancel those later batches.
10. **Pending requests** — Only the main window reviews previously saved pending requests. Check Continue, Discard without deleting inputs, and Keep for later by default, including Esc and close. No automatic replay of claimed or uncertain work. Unresolved work can block migration; receiving at a new data root requires a restart.
11. **Portable mode and incoming requests** — After a failed switch or exception, check that the original inbox reopens only when the mode on disk agrees with the running mode and the listener scope still matches. If it cannot reopen, expect a queue warning and restart prompt. After success, the old listener must not accept requests, even if another switch is attempted before restart.
12. **Small-window exit code** — Check the executing process, not the mapping event, `InvokeCommand` or sender ACK. Expect `0` for all-success and `1` for a failed or cancelled task, a batch exception, an interrupted wait, outstanding batches or unconfirmed claim or completion. Check both success/failure orders and skipped inputs mixed with usable ones (including a whole skipped batch): `1`. Only no usable input across all batches with no other failure gives `2`.

## Decisions on design limitations

These test design criteria from historical release notes still apply. They are neither instructions to run tests nor a statement of current coverage. The `BLOCKED_SAFE` restrictions above and the [mandatory test lifecycle rules](TEST_LIFECYCLE.md) remain in effect. Entry points, test data and operations used in older versions do not confer permission to run them.

<!--
AI / Agent：**Retention rule:** Keep this section and the original IDs, order and decision records of the entries already listed. Only factual corrections or additions at the end of this section are allowed. Record superseded practices separately under “Historical decisions.”
-->

### Isolation and results

- **TT-01 Each case supplies its own prerequisites (v2.0.0, v2.3.0, v2.5.1).** Do not rely on configuration, components or logging levels left by the previous suite. Both standalone and parent-suite runs require a data root verified for the current run and passed to every product child process. Never fall back to a real user directory or redirect independently in a way that sends the parent suite looking in the wrong place for components. Passing all assertions does not rule out contamination.
- **TT-02 Establish ownership before teardown (v2.0.0, v2.5.8).** Use an explicit allowlist for deleting temporary artifacts. Act only on processes started during this run whose ownership has been rechecked; never clear processes by image name. Results obtained with an isolated copy and protective adapters establish behavior only in that environment. If cleanup is skipped, report what was retained. Check the test outcome and the cleanup outcome separately. Success in one cannot cancel out failure in the other.
- **TT-03 A skip is not a pass (v2.5.1, v2.5.5, v2.5.8).** Record separately why an environment restriction prevented a check or the observation window was missed. Distinguish a skipped scenario from a skipped suite. If the subject should have appeared but was absent, that is a failure, not an environmental skip. Account for safety blocks separately under the current rules. Do not substitute historical passes.
- **TT-04 Evidence has a version and a scope (v2.0.0, v2.5.8).** Append coverage history by run; do not rewrite previous results. Record builds, individual probes, isolated targeted tests, full orchestration and real-desktop checks separately. A pre-fix baseline cannot substitute for a post-fix rerun. Even an exact match between the test copy and the original does not extend coverage.

### Criteria and controls

- **TT-05 Define the contract before looking at the implementation (v2.2.0, v2.5.0, v2.5.4–2.5.8).** A set of split volumes gets one manifest. Do not turn the old program's “one per volume” behavior into the expected result. Include samples for both allowing and rejecting, and for both deleting and retaining. Use old behavior or an isolated mutation to show that the bad case actually fails, then verify restoration. If the control produces no difference, record that it could not discriminate; do not count it as a pass.
- **TT-06 Establish a baseline before extraction (v2.5.1).** Boundary checks compare actual files in the protected area before and after execution, including additions, deletions, contents, sizes and timestamps. Do not rely on exit codes alone or compare two after-the-fact snapshots. Fixtures must target the actual output location. A directory link and a link inside an archive are different scenarios.
- **TT-07 Static rules need counterexamples (v2.1.1, v2.5.6).** To detect duplicated mode mappings, examine distinct enum values in expressions, mapping tables and branches, not just one method signature. This is still a text check, not a semantic proof. Dead-code checks must account for interfaces and reflection; after excluding false positives they must still catch real violations. A missed mutation is a gap in tool coverage, not evidence of a product defect or a product pass.
- **TT-08 Do not calculate the appearance baseline from the files under test (v2.4.0, v2.5.3, v2.5.6–2.5.7).** Update affected fingerprints manually only after an intentional change and review. Otherwise the check merely shows that a file equals itself. Distinguish fixed width from minimum width, visible text from logs, and navigation metadata from layout. Do not relax thresholds to suppress false positives. Actual widths in the three languages and focus traversal have separate criteria.
- **TT-09 Console decoding is not source encoding (v2.1.0–2.1.1, v2.5.0, v2.5.3, v2.5.7).** The parent console's code page affects output. The functional matrix tries UTF-8 before GBK and prefers a result without replacement characters; do not hard-code one encoding. Source checks distinguish generated files from maintained source and look for unintended transcoding. The repository uses an attributes file to enforce LF for text, independent of machine settings. Do not rewrite binary files or the original text of third-party licenses.

### Entry points, outputs and timing

- **TT-10 Distinguish real invocations from substitute drivers (v2.0.0–2.2.0, v2.5.1, v2.5.7).** Starting the process directly cannot test whether `cmd` waits or takes input meant for the application. Debug-only injection can test the queue but is not a real drop. Instantiate the UI, traverse focus and check the actual action or display. Synthetic events cannot replace acceptance testing on an interactive desktop, with an input method or in Explorer.
- **TT-11 Evaluate the path from menu to output in stages (v2.2.0, v2.3.0, v2.5.0, v2.5.8).** A canonical verb round trip is not an actual invocation. For compression and extraction separately, cover both ANSI calls and calls with the Unicode flag set but the wide verb null. For shared-memory handoff, separately check the presence or absence of the progress window and main window, and the final output type. A folder background menu is a different path from a menu for selected items. Wait for the target evidence or process exit, with an upper bound. Fixed sleeps measure machine speed.
- **TT-12 Identify outputs by the product contract (v2.5.2, v2.5.4).** Share the structured directory-name rules. Do not use total length, most recent modification time or a simple split on underscores. When identifying old names, still allow underscores in the final 16 characters. Distinguish probe artifacts, single archives and split volumes. Verify both that the intended target was matched and that the assertion actually ran.
- **TT-13 Digests need independent answers (v2.2.0–2.4.0).** Compare the algorithm sets in both directions. Check independent reference values, hexadecimal length and manifest format for each algorithm. For split volumes, also check manifest count, line count, file correspondence and each line's digest. Checking only that a manifest exists or testing only the default algorithm misses silent computation errors.
- **TT-14 Benchmarks and long-running tasks establish different things (v2.1.0, v2.3.0, v2.5.2, v2.5.4, v2.5.8).** Benchmark real services rather than reproducing their logic. Keep controls and do not mistake cache effects or variation in external processes for performance conclusions. For long-running tasks, use a comparable fixed workload, prove that the target duration was exceeded, then check volume order and the contents read back. A small-sample self-check cannot replace boundary coverage.
- **TT-15 Trigger the failure at the intended stage (v2.5.4–2.5.5, v2.5.8).** Cooperative cancellation, main process exit and exit of the entire process tree are different events. The retention criteria are opposite while a volume is being written and during verification after the archive is on disk. Identify the stage using live evidence such as output writes, temporary volumes and ownership markers, not a fixed delay. Check outputs and inputs as well as logs, state and locks. Distinguish runtime observations from source guards.
- **TT-16 Missing leftovers do not identify who cleaned them up (v2.5.5).** In a Watchdog scenario the test must not restart the product itself. Observe automatic recovery and include a negative control that should fail without Watchdog. Distinguish a normal silent exit, nonrecursive recovery and the fallback to the next launch when the entire process tree exits. Do not count startup recovery results as Watchdog coverage.

**TT-09 clarification (2027-01-01, redirected output corrected).** Isolated file and pipe captures verified UTF-8 without a BOM for redirected streams. The console code page applies only to streams still on the console. Historical decoder results stand; they do not verify the current contract. Windowless assembly checks of mode selection do not establish desktop acceptance (TT-10) or unblock the original suites.

## Historical decisions

These records describe superseded testing methods and why they changed. They are not current test criteria, authorization to run tests or acceptance conclusions. For current criteria see “Decisions on design limitations” above.

- **TTH-01 From manual-only boundaries to layered verification.** In v2.1.1 the transparent borderless window did not receive simulated mouse events, so the entire UI interaction was left to manual testing. By v2.5.1 and v2.5.7, focus traversal and some event probes could operate on real windows. It is no longer accurate to say that no UI behavior can be automated. The old failure could not be reproduced in the control on a locked desktop; this still does not justify claiming a real-desktop pass.
- **TTH-02 From method signatures to mapping patterns.** In v2.5.6 the architecture check stopped matching only a specific private method declaration: changing visibility, using an expression or using a dictionary could all duplicate the same knowledge. The replacement checks distinct enum values, mapping tables and combinations of branches. A default value by itself is not duplication.
- **TTH-03 From a single-algorithm probe to the algorithm catalog.** Early versions tested only the default SHA256 and the old probe depended on a compatibility class by name. In v2.4.0 the compatibility layer was removed and testing switched to the real service and all algorithms. v2.5.1 records removal of the old probe. The algorithm count and class names from that period do not define current coverage.
- **TTH-04 Directory-name criteria follow the contract.** Early tools located outputs by the length of an opaque directory name. Once v2.5.2 introduced readable names, that could miss every output, so the tools switched to structural matching. v2.5.4 further clarified that an old suffix can contain underscores; simply splitting from the right on the separator is not sufficient.
- **TTH-05 Separate evidence for handoff and delivery (verified correction, 2026-12-30).** In `heuristic_probe.py`, two successful exits without overlapping lifetimes could pass as a handoff; identical errors could pass the entry comparison. Receiver evidence and independent expectations now come first. `shellproto` previously allowed a GUI fallback and used fixed waits, counts and forced termination by image name in T5. It now checks the request and process evidence; T1–T4 also preserve timeout evidence rather than force termination. This does not unblock the suite.
- **TTH-06 Freeze without writing back (verified correction, 2026-12-30).** `uifreeze_check.py` used to write `uifreeze_baseline.json` into the source tree or fall back there. The unconditional `test_temp` dependency also blocked the original chain. The read-only default now passes both checks on 11 files; explicit isolated supplements cannot override the built-in baseline. `appearancecheck.py` no longer relies on global distinct values alone.

**Inventory and coverage corrections, 2026-12-30 — verified against source; earlier records retained.** The standalone `cs/taskstatetmp_probe/` raises the matching-source count from 39 to 40 (`cs/build_all.py`); `run_cs_probes.py` still expects 34 results, `run_all_tests.py` still lists 22 suites. BC23 in `behaviorcheck.py` now checks startup rather than waiting for the task lock. The dated coverage section separates targeted evidence from unverified scenarios; none of these changes authorizes running the old drivers.

**TT-16 clarification (2026-12-30, verified against `WatchdogLauncher.TryLaunch` and `run_watchdog_independent.py`; original record retained).** The fallback to the next launch concerns losing the watchdog too. Once the launcher exits, ending the main process’s live tree is not the same as ending the whole Windows Job. The check terminates only the monitored main process; it does not exercise **End process tree** or verify Task Manager’s **Apps** grouping.

- **TTH-07 Standard logging evidence (superseded practices, 2026-12-31; based on `LogService.WriteLog` and `TaskStateService.CleanupConfirmedResidue`).** Retire direct threshold assignment, the diagnostic exemption, watchdog-specific filtering and matching a full recovery path. For one isolated incomplete task at `Info` or `Warning`, require two fresh Issue warnings with the same anonymous `recoveryId`: `decision` states the prior task, lock and marker evidence; `outcome` agrees with whether the directory remains. Reject leaked targets, old records and reversed or mismatched pairs. Absence is an observation, not proof of successful deletion. These source criteria do not unblock historical drivers or establish runtime coverage.

- **TTH-08 Retired test paths (2026-12-31, superseded under WPF DL-43).** No separate JSON file writer, Debug registration bypass or private migration shortcut. The old `portable` and `move_probe` runtime cases and the six migration scripts marked `BLOCKED_SAFE` above need new, authorized drivers. Use a fresh isolated build and exclusive `TEMP`, `TMP` and `AUTO7Z_DATA_ROOT`. Test the public transaction, not `CopyTree` or a fabricated lock or receipt. Check admission, refusal, actual source and target contents, rollback before cleanup and preservation after cleanup starts. A source or metadata check is not a runtime pass.

- **TTH-09 Paths in diagnostic logs (2026-12-31; supersedes only the path restriction in TTH-07).** To diagnose invalid inputs, `WriteLog` must preserve drive and UNC paths, spaces, Unicode and following text. Check escaped line breaks and reject forged records. Keep passwords, command lines, raw 7-Zip output and process exception messages out of command diagnostics. Match the full observed output directory at the end of both `CleanupConfirmedResidue` warnings, in addition to checking the fresh `recoveryId`, order, evidence and actual outcome. No special writer or change to cleanup rules.

---

## zh-CN

### Auto7z 测试工具

只做测试，不改产品代码。

> **当前宿主：原始测试、清理与系统集成入口均为 `BLOCKED_SAFE`，禁止直接运行。**
> 历史脚本可能按映像名终止其他进程、清空真实数据或触发注册/注销与 UAC。复制项目、设置环境变量或承诺退出时恢复，都不能单独消除这些风险。
> 下文的接口和覆盖表只供查阅。先看「当前安全执行边界」和「验证范围与历史记录」。本说明适用于 **Auto7z 2.6.1**。既往检查只覆盖部分场景，不代表本版已通过完整回归测试。

[当前安全执行边界](#zh-safety) · [验证范围与历史记录](#zh-verification) · [目录结构](#zh-layout) · [设计局限决策](#zh-limits) · [历史决策](#zh-history)

---

## ⚠ 动手前必读：测试生命周期硬性规范

**改 `testtools/` 下任何东西之前，先读 [`TEST_LIFECYCLE.md`](TEST_LIFECYCLE.md)。**

三阶段主框架：

```
阶段一 清理环境 + 准备测试
   ↓
阶段二 按串行顺序测试      ← 中途不清理环境，靠隔离而非靠清理
   ↓
阶段三 清理环境 + 结束测试
```

**最重要的一条**：全局环境清理只发生在整轮的**开始**与**结束**，且仅限本轮独占、已核实归属的副本和临时数据；
阶段二内部只允许管理测试自身拥有的资源，不允许清理环境。

以下行为一律视为回归；`lifecyclecheck.py` 只做静态检查，除符号、参数等外，L3 还对生命周期模块做 AST 规则检查，L5 检查 `Lifecycle` 环境安装、回退与恢复的 AST 结构。仍需逐项动态/人工检查：

- 在用例内部清理全局环境（`rmtree` 整个临时根、清 `AUTO7Z_DATA_ROOT`）
- 用裸 `shutil.rmtree` 而不走 `safe_ops.safe_rmtree` 或等价窄校验
- 拉起的子进程不登记（`Lifecycle.track_process`）
- 用例之间有隐式依赖（单独跑必失败）
- `AfterAll` 不恢复环境变量
- 引入并行执行（四条隔离前提未全部满足前）

自查接口示例（仅限经审查的独占副本；不得在实仓或用户环境直接运行）：

```powershell
python lifecyclecheck.py "<独占副本根>" # L1–L7 全部符合才合格
python test_lifecycle.py                # 基础设施自检
```

理由与细则见同目录的 [测试生命周期规范](TEST_LIFECYCLE.md)。`lifecyclecheck.py` 优先读取 `testtools/md/TEST_LIFECYCLE.md`，仅在缺失时兼容旧位置 `testtools/TEST_LIFECYCLE.md`；两处都缺失则 L1 失败。L1–L7 是静态规则检查，不证明子进程已登记、清理无越界或每个用例可单跑。

### 检查器必须能抓到自己的违规

新增或修改任何检查器之后，**必须在获准的独占副本做一次变异测试**：故意制造一处已知违规，
确认它 FAIL；恢复源码，确认它 PASS。

只在「加完检查器、看它 PASS」就收工是不可靠的。已经踩过的坑：

| 检查器 | 曾经的缺陷 | 后果 |
|---|---|---|
| `hashcore_check.py` H3 | 匹配 `new HashAlgorithmInfo(`，而实际语法是 `Simple("md5", …)` | 「0 个标识」却 PASS |
| `is_release_skip` | 把退出码 3 一律当成 Release 跳过 | 「LoadLibrary 失败」被伪装成正常跳过 |
| `run_cs_probes.py` | 四个探针的 `run()` 调用漏了，沿用上一个探针的变量 | **探针从未执行，却显示通过** |
| `appearancecheck.py` K4 | 正则用 `\s`（含换行），两种风格互相重叠 | 40 个文件全被误报成风格混用 |
| `run_system_test.py` | 新函数里的 `NameError` 被 `try/finally` 吞掉 | 新增项根本没跑，仍显示「18 项失败 0」 |
| `run_cs_probes.py` | 清理阶段 `safe_rmtree` 未 import | 全过但退出码 1 |
| 19 个测试工具 | 零引用，从未被任何套件调用 | 其中 4 个一调用就 `NameError` 崩溃 |

当前只有通用夹具 `mutation_runner.py`（参数 `--patch <patch.json>`），不含预置变异总表。它按单个对象描述的 find/replace 临时修改一个文件，构建后运行指定检查器。需要自行准备补丁，格式示例：

```json
{
  "name": "示例：去掉发布前复查",
  "file": "Auto7z_WPF/Auto7z_WPF/Services/SingleInstanceService.cs",
  "find": "精确子串",
  "replace": "替换成",
  "config": "Debug",
  "checkers": [["lifecycle_race_check.py"]],
  "expect": "fail"
}
```

变异有效至少要求：变异确实改了文件、构建**成功**、
各检查器结果与 `expect` 一致。夹具按退出码判断，还须人工核实失败原因；还原字节复核或还原后重建失败也不合格。构建失败一律判该次变异无效 ——
这是夹具刻意设计的，防止拿上一轮的旧二进制跑出假绿灯。

**`BLOCKED_SAFE`**：`mutation_runner.py` 会临时修改产品源码，还会按映像名终止进程；禁止直接运行，不能依赖自动还原。该检查不进日常回归；只允许改可丢弃副本，须先替换危险操作并核对构建和检查器的副作用。

### 做变异测试时的三个前提（都踩过）

1. **先弄清这个检查器管什么。**
   `configkeycheck` 核对「`_keys`/`Save`/`ApplyValues` 三处是否漂移」，还检查匹配到的 `AppConfig` 持久化属性（排除 `TotalSize`）是否参与读写，
   不反查「每个键有没有对应属性」。三处一起加同一新键，集合仍可一致 ——
   验证漂移判据时，应故意制造差异，如**只改一处**。

2. **「跑产品」的检查器要先重新编译。**
   `cmdcontract_check` 跑的是产品二进制。改了产品源码不重编，
   它跑的还是旧程序 —— 看起来像检查器漏报，其实是变异没生效。
   纯源码扫描类（`cleanliness` / `arch` / `configkey` / `hashcore` /
   `reskey` / `langkey`）不需要编译。

3. **期望关键字要对上检查器的实际措辞。**
   `langkeycheck` 报的是「`en-US 独有: [...]`」，不是「缺失」。
   写错关键字会让有效的检查器看起来像漏报。

### 四类「假绿」及对应的防护

| 类型 | 表象 | 为什么难发现 |
|---|---|---|
| 异常被吞 | 总数少一项，失败 0 | 那一项**不存在**，不是失败 |
| 码值混淆 | 显示「跳过」 | 跳过看起来是正常状态 |
| 未执行 | 显示「通过」 | **通过是最不引起怀疑的状态** |
| 清理崩溃 | 显示「20/20」 | 只有退出码是错的 |

共同点：**报告出来的结论与实际执行情况不一致，且偏向「更好看」。**

三层防护，缺一不可：

1. **`EXPECTED` 项数断言** —— 某项没跑到会报「预期 N 项、实际 N-1 项」
2. **执行台账 + 按名字对账**（`run_cs_probes.py`）—— 抓「拿别人的结果」
3. **变异测试** —— 用已知反例验证判据；须另备夹具，不能假定已有自动覆盖

> **「检查器报了通过」这件事，本身也需要被验证。**

---

## 测试入口与编排（历史接口，非运行指南）

<a id="zh-safety"></a>

### 当前安全执行边界（必须先看）

以下说明描述的是工具原本的生命周期；在当前安全基线下，**不得把原始入口直接指向真实
项目根或用户环境**。若要实际验证，只能先复制出独占的完整副本，并同时设置独占的
`TEMP`/`TMP`、`AUTO7Z_DATA_ROOT` 和（如适用）`AUTO7Z_SAFE_ROOT`。还须审查所有子入口，
在副本中替换按名终止、全局清理及系统状态操作；只允许在已验证边界内用适配驱动串行执行。

- 所有被测进程和 7-Zip 子进程必须登记到本轮清单；收尾只允许结束本轮启动、且已核对
  实际映像路径和创建时间的 PID；核验失败就停止操作。**禁止 `taskkill /IM`、按名称全局杀进程，禁止碰用户或
  其他会话的 Auto7z/7z。**
- 原始 `run_all_tests.py`、`run_regress.py`、`run_system_test.py`、`regress.py`、`run_cs_probes.py` 及其危险子入口禁止直接使用。总入口可能自动构建并按映像名回收进程；`regress.py`、`run_system_test.py` 的 `kill_running()` 也仍按名强杀。探针超时处理不能证明所有派生进程已退出。无安全适配或无法复核归属时记 `BLOCKED_SAFE` / `NOT_EXECUTED`，不得计为通过。
- `-r` / `-ur`、真实 HKLM/HKCU Shell 注册、UAC、Explorer 右键菜单和真实桌面窗口不属于
  普通自动回归；需要单独授权和可还原环境。探针或工具自检通过不等于 Shell 已注册或
  Explorer 已验收。
- **隔离核查（2026-12-30）。** 隔离适配器的 `AssertPlainDir` 应按 `FullName` 逐级重新取得祖先目录，再检查目录类型和重解析属性。仅取父对象可能缺少提供程序属性。`config_guard.py --show` 只用工具专属根 `%TEMP%/Auto7zTest_data/<name>`，名称限单段，越层仍须拒绝。
- **只读例外，不是放行套件。** `uifreeze_check.py` 现默认只读内置基线，不导入 `test_temp`、不改道 TEMP、不写文件。仅 `--temp-baseline DIR` 读取 DIR 下预置的 `_reports/uifreeze/uifreeze_baseline.json`。调用方须持锁并独占 DIR；它必须是 `AUTO7Z_SAFE_ROOT` 下的本地绝对子目录，与 TEMP 和 TMP 均一致，路径中不得有链接或重解析点。前提无效时说明原因并返回 2。补充项不覆盖内置值，不回落源码树。旧总控仍为 `BLOCKED_SAFE`。

### `run_all_tests.py` —— 全量编排设计（`BLOCKED_SAFE`）

`SUITES` 登记 **22 个套件**；`--list` 仅列清单。`--only` 按**套件文件名**筛选，不选套件内部用例。每组选项以逗号分隔，忽略空元素；整组为空、含未知名称（包括合法与未知混用）均在构建前返回 2，多组均合法时取最后一组。调度后零结果也返回 2。总表中缺脚本可记 `SKIP`，`run_bench.py` 非零记 `WARN` 而非阻断失败，均不是通过。

`--no-build`、`--no-clean`、`--keep-temp` 和 `--only` 都不是隔离开关。尤其 `--keep-temp` 指保留编译产物，仍清临时目录和缓存。
以下是安全适配后必须满足的顺序，不表示原脚本已满足这些约束：

| 步 | 动作 | 为什么必须在这一步 |
|---|---|---|
| 1 | 取 `TEST` 锁 | 全程独占，清理插不进来 |
| 2 | **前置构建** Debug / Release / `Auto7zShell.dll` | 这三样的产物目录恰好都是清理目标；不重建，这次测试就会因为"上一次清理"而失败 |
| 3 | 依次跑全部套件 | 串行，互不抢单实例与配置 |
| 4 | 汇总 | 逐项列出通过/失败/耗时 |
| 5 | 清理前回收遗留产品进程 | 只由隔离副本的安全适配入口执行；必须按本轮登记的 PID、实际映像路径和启动归属回收，不能按映像名或全局进程清理 |
| 6 | **放掉 `TEST` 锁** | 不放就永远清不了——清理要取 `CLEANUP` 锁，两把锁互斥 |
| 7 | 取 `CLEANUP` 锁 → 清理 → 释放 | 排斥遵循同一锁协议的测试，仍须核实没有其他使用者 |

**为什么把清理收到这里，而不是让每个套件自己清**：清理是全局动作，删的是所有套件
共用的东西。让"跑完自己那一份"的局部代码触发，必然误伤 —— 实测发生过两次：
`uifreeze_check` 的 XAML 基线被上一轮清理删掉后，回归退化成"首次运行"只出 1 项、
报「项数变了」；`Auto7zShell\build` 被删后 `longpath_check` 从 20 项掉到 17 项。
所以单项测试只能管理自己拥有的资源，不得清理公共环境。

### 单项套件（原始入口 `BLOCKED_SAFE`）

入口及用途见下文「目录结构」。单跑不等于隔离，不得直接启动原套件或另调清理器。
`test_temp.py` 的 `--run-all` 整批持锁，不做前置构建和收尾清理，也不能绕过上述边界。

### `run_cs_probes.py` —— C# 探针的统一入口

**原调度器及单独 exe：`BLOCKED_SAFE`，不得直接运行。** `--config`（默认 Debug）、`--app`、`--verbose` 控制构建配置、程序路径和原始输出。按 `cs/build_all.py` 的同名 `.cs` 发现规则有 **40 个候选目录**（原为 39 个）；历史盘点时其中已有 **29 个 exe**，不代表构建新鲜、已调度或已通过。

- `EXPECTED = 34` 约束的是**汇总结果项**。数量不符、台账漏执行或未赋结果均不能算通过。汇总先核执行记录再统计跳过，缺工具等虽初标跳过，未执行仍可计败。`is_release_skip` 查 `RELEASE_NO_TEST_HOOK` 标记，不能单凭退出码 3 认定跳过。`portable` 与 `move_probe` 保留两行但不启动，均为 `BLOCKED_SAFE`，计入未执行并阻止套件通过，不代表产品失败。
- 普通文本判定要求退出码 0，再按工具检查成功尾行、失败标识和结构化计数；例如 `config_probe`、`state_probe` 的 CHECK 数须匹配 TOTAL 且 FAIL 为 0。不是搜到 `PASS` 就通过。`dataprobe` 须有唯一的零 `InvokeCommand` HRESULT 和成功尾句；这不是对全部初始化字段或真实产包的验证。`menuprobe` 还检查各组合的退出码。
- `verify`、`progprep`、`taborder`、`dragprobe`、`uiwidth` 各用新建的独占报告目录，按各自格式检查完成标志、字段或计数；`progprep` 分语言核对。`finally` 尝试清理，不证明所有进程和临时数据都已回收。
- `langcheck` 的映射表、`bench` 的参考值不套用通用 PASS 规则。汇总退出码 0 仍须核对明细、跳过和内部断言；1 表示失败，2 可表示找不到被测程序。

部分套件另支持 `--keep` 保留临时目录（调试用）。
`run_bench.py` 是性能基准，参数是 `--app` / `--baseline` / `--keep`，不因性能波动判失败；缺程序、没有基准行或缺指定基线等仍可返回 2。

> **清配置、删便携数据：`BLOCKED_SAFE`。** 禁止触及用户配置或已安装程序旁的数据；只能在确认归属的独占副本内准备夹具。

`run_regress.py`、`run_system_test.py`、`splitvol_test.py` 仍有 `--clear-config` / `--purge-portable` 参数，帮助里“删掉便携数据”的说明已过时。`ConfigGuard.prepare()` 即使收到 purge 请求也不自动清理。`config_guard.py` 独立 CLI 的 `--clear`（不是 `--clear-config`）和 `--purge-portable` 均直接返回 2（`BLOCKED_SAFE`）。发现便携标识时应停止，另备干净副本，不得删除标识来放行。

### 独立状态文件检查（2026-12-30）

以下不计入 C# 的 34 个结果项或 22 个套件。执行前须另获批准，使用不含 `.git` 的独占副本、新的同级工作目录和隔离解释器（`-I -B -S`），串行持锁并复核进程归属。执行计划用 `--work` 和 `--only` 标明范围。未显式批准对应的计划摘要，即使规划器退出码为 0 也只记 `NOT_EXECUTED`。勿直接使用日常工作树。

- `run_taskstatetmp.py` 另用 `--config` 指定配置，执行须有 `--approve`，独立驱动 `cs/taskstatetmp_probe/`。每配置 `EXPECTED` 五模式：`replace` 10、`move` 4、`occupied` 10、`empty` 22、`done` 22。全选五模式为**每配置 68 CHECK**；Debug 和 Release 隔离合计通过 **10 例 / 136 CHECK**。应逐例核对所选范围和记录，不能只看总数。
- `empty` 和 `done` 中，首门必须传入候选 PID，且判活结果必须控制跳过分支。直接调用的次检单独计数（1 次，存活）。正常回收时，活写者的额外开柄、次检增量必须分别为 0。误传死 PID 的反例每例额外开柄 3 次，即使文件未被删，新判据也能拒绝。
- `run_taskstate_startup.py` 须独立取得 `--approve-recovery` 批准。非便携 Release `Auto7z.exe -recover` 计划为三场景四次启动：`empty`、`done` 各一次，`busy` 两次（先占用再释放）。核对死进程暂存回收、占用时保留以及磁盘对照件不变。不计入 GUI、强杀或看门狗验证。
- `run_taskstatetmp.py` 另有两组不依赖产品进程的契约自检，**不计入 68 CHECK**。`--self-test-wording`（3 项）核日志与控制台措辞：失败或 `Unknown` 不得宣称归档完整；压缩成功后仅取消摘要，要说明归档保留而清单未生成。`--self-test-verifier`（4 项）核额外 `7z t` 进程证据：正常已回填头为 0，异常头为 1，可疑结果为 1；还要拒绝起始头检查恒假导致的多余全检。另有可选的密码诊断证据，须表明 `Unknown` 且保留归档。自检不能代替实际进程或三语输出观测。

### 独立看门狗检查（2026-12-30）

`run_watchdog_independent.py` 计划按配置整组执行，**每配置 9 个主例及 31 个对照**，不支持 `--only`。它不接入 `run_all_tests.py` 的 22 个套件，也不计入 `run_cs_probes.py` 的 `EXPECTED = 34` 个结果项。原调度器仍为 `BLOCKED_SAFE`。

- **先核计划。** 仅在经审查、独占、已 Rebuild、无 `.git` 和便携标记的 Windows 副本中，备好 PowerShell 7，使用 `python -I -B -S -X utf8 testtools/run_watchdog_independent.py --work <目录> --config <Debug|Release>`。两个选项均必填。每次选一个配置，用全新的同级工作目录绝对路径。不带 `--approve` 只输出计划和 `NOT_EXECUTED`。执行须明确批准：在原命令后加 `--approve <SHA-256>`，填入该计划的摘要。入口自行取测试锁。
- **用例。** 命令行、图形入口各测正常退出、有匹配锁时强杀、无锁时强杀和手动 `-recover`；最后一例给看门狗传入缺值的 `--pid`。只凭句柄终止本次创建且已核实的进程，不按映像名结束进程，不杀整棵树。
- **父链判据。** 六个监视用例中，内核报告的看门狗 PPID 必须不同于被监视主进程的 PID（相同则报 `WATCHDOG_CHILD`）。Toolhelp 同帧快照须显示二者同时存活、看门狗 PPID 与内核值一致且 `cmd.exe` 中继已退出，另核中继身份和存活时间。只有匹配锁场景应自动触发一次 `-recover`，清除归属明确的测试残片与锁，状态置为 `done`，不再派生看门狗。
- **日志证据（2026-12-31，源码判据，不是执行结果）。** 主例之外有 4 个启动对照、9 个状态对照和 18 个分流对照。需要启动链日志时显式用 `Info`，监视本身不以此为前提。检查所有新增行：`Info` 的 I 进常规、W/E 进 Issue；`Warning`（也是默认值）仅 W/E，`Error` 仅 E。覆盖配置缺失或损坏、备件选择、既有日志字节及旧环境值。活动状态缺锁是真实 W，不升为 E。独立的 `run_log_hygiene.py` 计划按序核 52 项，含实际保存配置、故障处理和路径可见性（TTH-09），禁用看门狗。两种计划都不构成执行授权。

### 配置是「链式」的：只在整条链跑完后还原一次

以前每个套件各自「开始时快照、结束时还原」。这个做法有个致命缺陷：**B 的快照取自
A 改完之后的状态** —— 只要有一个套件异常退出没还原，污染就被后一个套件当成"原始配置"
永久固化下来，越跑越偏。实测踩过：连跑几轮之后 `CompressionLevel` 从 `Ultra` 变成 `Store`、
`GenerateSHA256` 从 `True` 变成 `False`，而每个套件都声称"已还原"。

跨进程链式会话（`config_guard.ConfigGuard.join_chain` / `leave_chain`）的设计如下。链文件 `Auto7zTest_config_chain.json` 优先通过 `test_temp.report_path(..., sub="chain")` 定位，异常时可退回 TEMP 根层。两种路径都须预先核实归属。

| 时机 | 行为 |
|---|---|
| 第一个套件进入 | 将隔离配置字节（base64）写入链文件 |
| 后续套件进入 | 链文件可读且含有效原始快照时，只登记自己的 pid，**不替换**那份快照；读入失败或缺 `original` 时可重建链 |
| 某个套件退出 | 把自己从成员表里摘掉；表里还有人就不还原 |
| 最后一个退出 | 尝试还原快照并清理链文件 |

这只适用于共享同一目标的链成员。不能用同一份快照证明不同子套件根都能还原，不能代替串行、归属核验和异常收尾。`combo_matrix_test.py`、`huge_file_test.py` 已在 `finally` 中调用 `guard.restore(state, strict=True)`；先核验快照再按条件恢复，仍可拒绝或报错。

### 七个套件共用同一个互斥体

以下七个独立测试入口驱动同一个单实例产品，因此共用互斥体名称 `Auto7zTest_shared`：`run_regress.py`、`run_system_test.py`、`splitvol_test.py`、`heuristic_probe.py`、`crashrecover_test.py`、`taskkill_crash_test.py`、`watchdog_test.py`。嵌套调用通过继承标记避免重复占锁。名字各不相同等于没有保护 —— 两个套件能同时拿到各自的锁，然后一起抢产品的单实例，
把任务互相交接过去。实测并行跑出过 23 项假失败。

`claim_checkout()` 返回 `None` 时，前四个入口提示「已有另一份 Auto7z 测试正在跑」并返回 2；后三个提示跳过并返回 0，**不是通过**。创建互斥体失败也可返回 `None`。

**但共用互斥体带来一个必须处理的副作用：嵌套调用若重复抢锁会被拒绝。**

`run_system_test.py` 会以子进程方式调用 `splitvol_test.py`。父进程持有互斥体时，
子进程去抢同名互斥体必然失败、直接退出 —— 分卷那项就永远跑不成，而且看起来像"环境不满足"。
所以父进程启动子进程时传一个环境变量声明已持有（下例只示意互斥体继承；实际还经 `child_env("splitvol", ...)` 指定独立根；`BLOCKED_SAFE`，不得单独调用）：

```python
subprocess.run([sys.executable, "splitvol_test.py", "--app", app],
               env=child_env_with_inherited_checkout())   # 设 AUTO7Z_TEST_CHECKOUT_INHERITED=1
```

子进程看到该变量为 `1` 就跳过抢锁（`claim_checkout()` 返回占位句柄 `0`，`release_checkout` 对它不做事）。
**这个标记只用于嵌套**，不要拿它绕过并行保护。

- **回归**（`run_regress.py`）：主回归 T01–T22 + 静态检查 + 命名/region/行为/防护检查 + 词典一致性 + 注册契约 + 改名残留 + 删除守卫运行时验证 + 结果颜色契约运行时验证 + **本项目计算服务运行时验证** + 幽灵注册检查 + **死代码审查** + **崩溃残留清理** + **强制终止崩溃恢复**（共 61 项）
- **系统**（`run_system_test.py`）：命令行模式、加密包密码交互、多文件 Y/N、分卷压缩/解压、外壳扩展、界面检查（共 20 项）

61 / 20 分别是两套入口的 `EXPECTED`，不是执行数或通过数。回归是 29 个单项结果加 32 个分别登记的专项结果，并非在历史计数 59 上新增两项测试。C# 调度仍为 34 项。清理约束见「临时目录与删除边界」，不依赖脚本自动收尾。

`regression_evidence.py` 核验捕获的结果，不认证执行身份。对其覆盖的检查，非零退出码伴随 `PASS`、命名统计全空、生命周期报告截断、汇总缺失或冲突均不算通过。`toctou_check.py` 的搬迁检查覆盖两段写闸及目标收件箱已存在或不安全时的拒绝条件；这是静态检查，不是运行时保证。

`dualcheck.py` 要求两种构建齐备，且按顺序有七笔套件记录：Debug 和 Release 各回归、系统、C# 三笔，再加一笔覆盖每种构建九项的历史套件记录。缺构建、空计划、记录不全或重复都不能通过。只有指定 Release 探针缺测试钩子时可按规定记跳过，不算通过。上述规则不解除安全限制，也不证明套件已经运行。

<a id="zh-layout"></a>

## 目录结构

> **`BLOCKED_SAFE`：** 以下为原始工具导航，含默认路径和历史能力，不是执行、清理或注册指令。树中各专项的用例数、轮数及跳过数按历史记录列示，可能随版本或条件变化；调度器预期项数也不是实际执行数或通过数。

```
testtools/
├── md/
│   ├── README.md           本文件
│   └── TEST_LIFECYCLE.md   测试生命周期规范
├── lifecyclecheck.py      L1–L7 静态规则检查
├── test_lifecycle.py      生命周期框架：套件根、环境归属、用例资源与进程登记
├── lifecycle_env_test.py  生命周期环境变量归属回归
├── lifecycle_race_check.py 单实例管道发布与停止竞态
├── restore_guard_test.py  离线配置恢复守卫回归
├── run_all_summary_test.py 总入口清理状态、摘要与退出码回归
├── legacy_suites.py       历史套件聚合，含重试与按名终止风险
├── dualcheck.py           Debug / Release 双构建验证编排
├── regression_evidence.py 核验捕获的汇总与双构建计划
├── cs_scan.py             静态检查共用的源码遍历和词法遮罩
├── configkeycheck.py      配置键集合与持久化属性读写检查
├── appearancecheck.py     外观结构约束与布局基线
├── uifreeze_check.py      XAML 内容指纹基线
├── hashcore_check.py      Hash 核心静态一致性检查
├── longpath_check.py      外壳扩展长路径检查
├── govern_regressions.py  清理、搬迁与外壳源码静态检查，另核合成加载证据；部分函数与 longpath_check.py 共用
├── extract_partial_test.py 批量解压失败结论不得被后续成功覆盖
├── crash_entry_check.py   命令行、GUI 投递与外壳进度入口的崩溃恢复
├── owner_recovery_check.py 归属登记、删除重试与残留任务恢复
├── ownership_check.py     任务残留清理的目录归属场景（非逐文件归属保证）
├── run_all_tests.py       22 个套件：构建 → 串行调度 → 统一清理（原始入口禁用）
├── run_cs_probes.py       预期 34 个结果项（含 bench 参考项；不是全部 40 个候选目录）
├── run_taskstatetmp.py    独立状态暂存门禁，五种模式，另有契约自检
├── run_taskstate_startup.py 另行批准的 Release 恢复，启动后核对文件
├── run_watchdog_independent.py 独立看门狗父链及恢复检查，每配置 9 个主例及 31 个对照
├── log_evidence.py        只读核对隔离夹具的日志分流增量和恢复关联
├── log_evidence_check.py  日志证据解析器的纯内存正反例
├── run_log_hygiene.py     独占副本中的独立日志检查；计划有效但未提供 --approve 时为 NOT_EXECUTED（退出码 0）
├── log_hygiene_probe.cs   由该驱动单独编译；检查日志过滤与分流，包含真实 7-Zip 调用
├── run_regress.py         一键回归测试（61 项）
├── run_system_test.py     一键系统测试（20 项）
├── run_bench.py           一键性能基准（不因性能波动判失败）
├── test_temp.py            管理测试临时文件位置，重定向 TEMP；常见布局为
│                          %LOCALAPPDATA%\Temp\Auto7z-WPF_Test_temp
├── clean_test_artifacts.py 收尾清理：临时目录 + bin/obj/objgui/objwatchdog/Auto7zShell\build
│                          + __pycache__ / uifreeze 基线 / *_wpftmp.csproj
├── run_lock.py             一键入口的串行锁（测试与清理互斥）
├── safe_ops.py            临时目录与安全删除（白名单校验）
├── projectpaths.py        项目根解析：任何工具都不该写死绝对路径
├── product_naming.py      产物目录名契约的唯一真值来源（从产品源码解析，不在测试里抄字面量）
├── test_env.py            套件数据根：%TEMP%\Auto7zTest_data\<套件名>
├── config_guard.py        配置快照与还原（仅限隔离数据）、单实例闸门、便携标识检查
├── configbak_test.py      配置与任务状态备份场景；实际断言限制见下文
├── splitvol_test.py       分卷压缩 / 分卷解压专项（三种模式对分卷的处理，48 项）
├── crashrecover_test.py    崩溃残留清理专项测试（5 场景 14 项：强杀进程后分卷残片清理）
├── taskkill_crash_test.py  强制终止崩溃恢复（10 场景 24 项：taskkill 强杀 × 双向断言 × PID 重用 × 首次运行）
├── watchdog_test.py       看门狗专项（28 项：强杀后不重启由看门狗自动清理 / 破环 /
│                         静默退场 / 人工双击重定向 / /T 退化为下次启动清理）
├── heuristic_probe.py     启发式探测（找不符合文档契约的行为，历史 31 项；现列 21 个探测函数，有发现时返回 1）
├── probe_output.py        本环境中 CLI 与 GUI 重定向输出流共用的严格解码器
├── cs_check.py            静态检查：命名类型一致性、文档标签、路径边界、空 catch
├── namecheck.py           命名风格一致性：字段/属性/方法/局部变量各自风格
├── regioncheck.py         region 结构：配对、嵌套 ≤1；超过 150 行单独计数
├── behaviorcheck.py       行为约束静态断言（BC1–BC33）
├── guardcheck.py          破坏性操作防护检查（safe_ops 规则还在不在、拦不拦得住）
├── shellreg_check.py      静态对照 Approved 注册与注销所用的 hive
├── renamecheck.py         改名残留：旧名必须清零、新名定义与引用一致
├── regress.py             主回归脚本（T01–T22，22 项）
├── cmdline_test.py        命令行测试（T1–T7）
├── cmd_real_test.py       真实 cmd 语义测试（C1–C4）；直接启动程序（C3、C5–C7）
├── cmdcontract_check.py   命令行参数契约：开关识别、退出码、互斥与未知开关
├── cmd_escape_test.py     参数转义与格式矩阵（含密码特殊字符往返，14 项）
├── roundtrip_test.py      压缩 → 解压 → SHA256 内容一致性（3 轮随机样本）
├── fsedge_check.py        文件系统异常场景（路径不存在 / 被占用 / 只读 / 超长等，6 项） [已停用：BLOCKED_SAFE]
├── nullscan_check.py      空引用高置信度扫描（First/Single/Last、索引、链式解引用）
├── p1_concurrency_check.py P1 并发与失败恢复（22 项） [已停用：BLOCKED_SAFE]
├── stress_check.py        高频短任务 / 巨量输出压力（6 项）
├── combo_matrix_test.py   组合矩阵（默认短档，抽样目标 48 个）+ 故障/崩溃注入
├── huge_file_test.py      超大文件压缩与解压（默认 50 GB；--large 目标为 100 GB，预算只够 50 GB 档时降至该档；非零 --size-gb 优先）
├── check_reg.py           右键菜单注册状态检查（手工诊断，只打印）
├── diff_reg.py            7-Zip 与 Auto7z 注册表结构对比（手工诊断，只打印）
├── ack_negative_test.py   负向验证：接收方不回 ACK 时必须判失败
├── raw_pipe_test.py       裸管道可行性实验（InOut + 长度前缀 + ACK）
├── mutation_runner.py     通用变异夹具（需自备 patch.json，不进日常回归）
├── replay_session_edits.py 灾后恢复：从 DSH 会话日志重放 edit/write 重建文件
├── manual_tools_check.py  上面这些手工工具的串联入口（只验「还跑得起来」）
├── find_dead2.py          更全面的废键审查（含 C++ 导出函数）
├── tipcheck.py            提示文案质量：过长 / 空文案 / 真实换行 / 手工折行 / 标点风格
├── deadcode.py            死代码审查（零引用成员 / 只写不读状态 / 废词典键 / 死枚举 / 无人调用的工具）
├── archcheck.py           架构约束 A1–A6：防止「同一份知识写多遍」的耦合回潮
│                          开关→枚举映射 / 兜底方向 / 全静态类 / 刻意解耦不误伤）
├── cleanlinesscheck.py    代码清洁度守卫：空行 / 空白 / Tab / 大括号风格
├── cleanliness2_check.py  清洁度第二批（4 项卫生规则）
├── langkeycheck.py        语言键一致性：代码取用的每个键都必须存在于三语词典
├── reskeycheck.py         资源键三语差集（缺失 / 冗余）
├── shellconst_check.py    C# 与 C++ 的 CLSID / Handler 名必须完全一致
├── orphan_check.py        孤儿符号
├── coupling_check.py      耦合度（3 项阈值）
├── conout.py              控制台输出编码回归（含自检）
├── fsboundary_check.py    路径边界校验的**文件系统**语义验证（BUG-01，25 项）
├── toctou_check.py        搬迁的 TOCTOU 缓解（BUG-06，16 项）
├── dirlock_check.py       目录被占用时的删除行为（22 项）
├── copyshare_check.py     迁移复制的源文件独占、删源窗口与临时文件名长度（28 项） [已停用：BLOCKED_SAFE]
├── reparse_guard_check.py 重解析点防护（4 项） [已停用：BLOCKED_SAFE]
├── reparse_root_check.py  重解析点三形态（7 项）
├── reparse_real_guard_check.py 真实重解析点上的守卫分支
├── parent_junction_check.py 父目录 Junction 守卫（5 项）
├── archive_security_test.py 压缩包安全（含 2 个跳过项）
├── password_adopt_test.py 解压密码回写（新设计：不依赖关窗，8 项）
├── overwrite_resource_test.py 覆盖行为与资源保护（8 项）
├── cancel_residue_test.py 取消与异常退出的残留检查（5 项）
├── shutdown_check.py      单实例关闭时序（4 项）
├── ui_cancel_check.py     界面取消路径的收尾
├── migration_gate_check.py 搬迁期间的写入隔离（完整路径预期 37 个结果项，见回归覆盖范围）
├── migrate_guard_check.py 数据目录搬迁的目标侧前置校验与互斥/包含关系（12 项）
├── mover_atomicity_check.py 复现并验证「数据目录迁移非原子」缺陷（2 项） [已停用：BLOCKED_SAFE]
├── txn_check.py           模式切换事务：闸门必须罩住「搬文件 + 提交模式」（BUG-03）
├── b06_deterministic_check.py BUG-06 的确定性验证（替代无法触发的概率性压力测试，5 项）
├── behavioral_check.py    行为级组合验证（8 项）
├── outcome_check.py       CommandOutcome 的多态语义（Success / Partial / Failed /
│                          Cancelled / TimedOut 必须彼此可分，5 项）
├── funcmatrix_check.py    功能矩阵：三入口 × 核心能力（15 项）
├── g8_check.py            RC 门禁 G8：2 个 P1 + 3 个 P2 的专项验证
├── gpt6b_check.py         GPT6 第二批 BUG（BUG-01 ~ BUG-05）的专项验证，9 项 [已停用：BLOCKED_SAFE]
├── ui_probe.ps1           UI 自动化：主窗口进度、右键模式进度与取消
├── ui_feed_test.ps1       拖拽入窗（接口级，走 Debug 版 --feed）
└── cs/                    需要进程内跑的 C# 检查工具（当前 40 个候选目录）
    ├── build_all.py       编译下面所有工具（二进制放在各自目录里）
    ├── verify/            对话框按钮文字、居中、提示切换
    ├── uiwidth/           三语文本溢出与遮挡；仅豁免同模板内符合条件的空心焦点描边
    ├── batchcontract/     多选解压、预取消、警告退出与加密产物恢复
    ├── stream_parts/      单流续卷缺首卷、补齐、去重与普通数字后缀
    ├── watchdog_probe/    看门狗目录切换、锁时间和旧锁兼容
    ├── move_probe/        仅查元数据，复制凭据、同长改写与回滚实测 BLOCKED_SAFE
    ├── config_probe/      配置读取锁定、备份与密码空白
    ├── password_prompt/   密码窗的线程、空串、取消、所属窗口关闭与退出
    ├── state_probe/       空状态与恢复候选
    ├── taskstatetmp_probe/ 状态文件发布失败与失效 PID 回收（独立门禁）
    ├── queue_probe/       批次队列和管道字节边界
    ├── size_probe/        分卷扫描、取消和计量
    ├── cancel_feedback/   批量取消反馈专用探针（未接统一调度）
    ├── taborder/          Tab 顺序检查：静态 TabIndex + 运行时可聚焦性
    ├── dragprobe/         首击有效性：静止点击不被窗口拖动吞掉；自绘按钮的回车/空格激活
    ├── clickprobe/        真实鼠标点击探针：找窗口 → 定位控件 → 发真输入 → 看有没有反应
    │                      **需要解锁的交互桌面**，锁屏下所有合成输入都到不了被测窗口
    ├── portable/          旧便携迁移入口已停用，始终 BLOCKED_SAFE
    ├── bench/             性能基准：反射直调热点方法（B1–B9），机器可读输出
    ├── guardprobe/        删除守卫的运行时验证：反射直调守卫，拿真实路径试
    ├── resultprobe/       结果颜色契约的运行时验证：反射建 ViewModel、调 SetResult，验通知属性名与颜色依据
    ├── hashprobe/         本项目计算服务的运行时验证：反射直调 HashingService，逐算法校验 18 种摘要（值/长度/格式），另验目录递归/坏文件跳过/进度/取消，并断言已删的 SHA256Service 与 RelayCommand 不在
    ├── shellproto/        外壳扩展协议：共享内存传参、模式开关、单实例
    ├── shellcheck/        外壳扩展自检：建类工厂、建菜单、读菜单项文字
    ├── scopeprobe/        外壳扩展作用范围：哪些目标该出现菜单项
    ├── dataprobe/         尝试 Initialize → InvokeCommand，报告调用结果；不证明真实产包、成功或进程归属
    ├── menuprobe/         点击槽位分派：ansi / unicode-null 两种调用形态下的模式开关
    ├── iconprobe/         菜单图标：位图在不在、有没有内容
    ├── langcheck/         系统语言 → 界面语言的映射
    ├── chromecheck/       无边框窗口的标题栏命令绑定（关闭 / 最小化）
    ├── colorprobe/        结果前景色的运行时取值：MainWindow 的 ProbeResultAppearance /
    │                      ProbeClearResult / ProbeResultForegroundIsLocal 三个探针挂点
    ├── jsonrt/            公开 JSON 内存编解码、原始标记和往返，不测试文件发布
    ├── nullhard/          HashAlgorithmInfo 的 Aliases/Extensions 设 null 后仍可安全遍历
    ├── volumetmp/         分卷产物清单是否包含 7-Zip 的写入中间名 <卷号>.tmp
    ├── batchprog/         批量进度不跨任务残留（GUI 与命令行两条入口一致）
    ├── crosspollute/      跨任务状态不污染：压缩 ↔ 解压的 LastTaskFailed 必须隔离
    ├── progprep/          准备阶段文案在三个入口都成立（三语各 6 条）
    ├── resultedge/        SetResult 三态重载的边界行为（枚举越界值走哪个分支、
    │                      同文本不同 severity 时标志是否更新、离开 Warning 后黄标是否残留）
    ├── ltfprobe/          任务结果三态契约 + LastTaskFailed 跨任务泄漏（人工诊断工具）
    ├── killwait/          验证 KillAllRunningProcesses 是否真的「等待 7z 退出」及其耗时是否有界（人工诊断工具）
    └── releaseaudit/      发布审计：隐蔽入口（DebugAutoDriver / TestHooks）不得出现在交付物里；两种构建均禁止壳同步旁路
```

相较旧版，以上从 `batchcontract` 到 `cancel_feedback` 的十个目录（不含后来加入的 `taskstatetmp_probe`）是新增探针，前九个在 `run_cs_probes.py` 有结果项（含阻塞的 `move_probe`）；`uiwidth` 是既有探针的调整。参数按各自源码核对，不要为查用法直接启动探针。

> 34 项中，`progprep` 按三种语言各计一项，`menuprobe` 一项内部跑四种组合；`bench` 退出码 0 记“完成”，非零记失败，不按快慢判定。
> 40 个候选目录中，`cancel_feedback`、`clickprobe`、`colorprobe`、`killwait`、`ltfprobe`、`releaseaudit`、`resultedge`、`taskstatetmp_probe` **不在该调度器的结果表中**；它们需另行审查手工/专用流程，原入口仍为 `BLOCKED_SAFE`，不能把“已编译”当成“已调度或已验证”。

### 取消反馈与备份断言的边界

`cs/cancel_feedback/cancel_feedback.cs` 的参数依次为隔离副本的 `Auto7z.exe`、独占空目录和可选的 `expectedCancelLines`（默认 1）。探针在捕获期间临时切换 UTF-8，`finally` 恢复；统计捕获区中“已取消”的出现次数（不是逐行计数），并检查 `LastTaskFailed`。这是指定批量场景，产品抑制重复反馈有批次令牌已取消的前提；不能推断所有取消时序都只输出一行。不得在宿主直接运行该探针。

`configbak_test.py` 仍有较弱的断言：部分路径将超时后强制结束当作正常关闭，B3.2 未逐字节比对上一代，B6.3 可接受任意可读备份，B8.4 只要求命中一个样本。不能据此认定正常关闭、备份代际或全部损坏样本恢复正确。原入口仍为 `BLOCKED_SAFE`。

<a id="zh-verification"></a>

### 验证范围与历史记录

每次记录只适用于当时核对的构建和检查项。即使程序集版本同为 `2.6.0.0`，也不能把通过结果沿用到变更后的代码或检查器。

- 当前工具检查只涉及源码、隔离副本或替身。生命周期文档查找已在副本区分新位置优先、仅旧位置兼容和双缺失失败。其他门禁的模拟结果不等于实际调度、真实 Windows 权限、重解析点或并发替换验证。
- 历史构建、选定探针和替代 CLI / 归档子集不是当前成绩。历史取消探针的两次原始失败保留；修正捕获后的专项结果不回填。跳过、未执行、基准完成均不计为实测通过。
- **此前未验证范围**（下文按日期补记）：原回归 59 项、系统 20 项、完整 C# 34 项调度、真实 GUI / 读屏 / DPI、Explorer、注册与提权、强杀 / 看门狗 / 恢复、完整密码 / 分卷 / 大文件矩阵及发布门禁。复验须先审查隔离驱动，核对实际数据根、进程归属、报告、返回码和收尾记录。

#### 专项核查与四轮启发式检查（2026-12-30）

- **静态**：15 个原入口中执行 14 个，非零退出 0，新增红项 0。旧 `uifreeze_check.py` 整链为 `BLOCKED_SAFE`；替代成绩和后续只读复测均不冲抵原记录。零引用方法、资源键和独立工具只列为复核候选，不据此删除。此前 91 条静态登记不是新增缺陷。区域超长提示不同于配对错误，拆分一个区域后超长数从 10 降为 9。
- **行为**：21/21 个安全适配的 Release 探针报告 31 ok / 0 suspect。其中一次交接是假绿：两个进程生命期不重合。两个先导批次均整批作废（先是 `outdir` 未定义，随后夹具 `verify DACL` 失败）。核实还原后只计全新第三批。这是驱动故障，不是产品失败。
- **变异**：11 KILLED / 3 SURVIVED，按“变异×判据”计 14 对中拦截 11 对（78.57%），后续补强不改原分。**边界**：已查 `ArchiveIntegrity` 的全部引用点，未发现消费者互换三态。这是静态复核，不代表所有分支均已执行。
- **文件证据**：独立身份夹具先查存在性，再比字节、时间和对象身份，意外删除会触发断言失败而非读取异常。普通与便携专用夹具区分初始空态和 `done` 主备不变。往返结果须在归档实际父目录下核对唯一解压目录，不猜工作目录。

#### 仍未验证的范围（2026-12-30）

独立启动门禁和五组看门狗隔离对照虽含受监视任务中断，仍不能证明真实强杀联动或便携模式崩溃恢复已验收。真实 GUI 拖放、完整键盘走查、读屏、多屏、DPI 缩放、高对比度、`progprep` 三语动态、Explorer/外壳协议真实全链、注册与提权仍需单独验收。Release 按设计没有 Debug 竞态钩子和 `--feed`，这些路径在该配置下记**未覆盖**。原 59/20/34 项调度、完整密码/分卷/大文件矩阵及发布门禁仍未验证。同类横筛只另补强三处前提（`lifecycle_race_check.py`、`ui_feed_test.ps1`、`cs/shellproto/`），1,524 条候选信号未逐条核实。

**独立看门狗证据（2026-12-30）。** Debug、Release 隔离验证各通过 9/9。12 个监视样本的父 PID 均为已退出的中继 PID，而非主 PID。改回直接创建后，六个监视用例均因 `WATCHDOG_CHILD` 失败。中继缺失时，两个主入口各记一条告警、未启动看门狗、退出码为 0。使用非交互入口和合成任务数据，未执行实际压缩解压任务，也未操作任务管理器界面。

## 不要写死路径：用 `projectpaths.py`

任何工具都不该把开发机的绝对项目路径写进默认值。
写死的后果不只是「换台机器跑不起来」，更糟的是**路径不存在 → 扫到 0 个文件 →
什么都不报 → 退出码 0**，把「没检查到」伪装成「检查通过」。

```python
from projectpaths import project_root, source_dir

P = sys.argv[1] if len(sys.argv) > 1 else str(project_root())
SRC = source_dir()          # 等价于 project_root() / "Auto7z_WPF" / "Auto7z_WPF"
```

`project_root()` 的解析顺序：调用方传入的 `override`（也检查其父目录）→ 环境变量 `AUTO7Z_PROJECT_ROOT` → 从脚本位置向上找
（判据是 `Auto7z_WPF` 与 `testtools` 并列）→ 从当前目录向上找。
显式值或环境值无效、自动查找失败时退出码为 2。上例直接取的命令行参数只赋给 `P`，**不经验证，也不传给 `source_dir()`**；要共用已核实的根，须由调用方显式传入。

## 产物目录名契约：用 `product_naming.py`

产物目录名 `<源名>_<中段词>_<16 位标记>` 的中段词**按界面语言本地化**。新标记使用去掉 `_` 的 base64url 字符集，检查旧标记的字符时仍允许 `_`。
词在语言词典的 `FolderTag_Compress` / `FolderTag_Extract` 里。测试侧**不要抄这些字面量**，
统一从 `product_naming` 取：

```python
from product_naming import folder_tags, is_product_dir_name, product_dir_name

for tag in folder_tags():        # 全部语言的两个词，共 6 个
    ...
```

为什么必须走这一个模块：产品改词时，散落在各处的字面量不会跟着改，
结果是**测试继续用旧词构造用例、继续通过，而产品已经换了词** —— 一种不报错的失配。
`product_naming` 解析产品源码与语言词典。必要整数常量解析失败会报错；语言词去重，未取到任何词时用两项兜底词（源码未匹配时为 `compressed` / `extracted`），只取到部分词不保证补齐。

**长度上限也在这里解析，不要在测试里写数字。** 它曾是 `50`，现在是
`MaxPathComponentLength`（255，产品采用的单个路径组件上限）。
解析器支持数字字面量和常量引用，所以产品把它拆成两个常量时不需要改测试。
写死 `PROD_DIR_MAXLEN = 50` 的那份副本会怎样：产品放宽之后，长名产物目录被
**合法地**生成出来，副本却判它「不是产物目录」，于是套件跳过自己的断言、
报出一个它并未赢得的通过 —— 2026-12 这次改动里，
`splitvol_test.py` 与 `heuristic_probe.py` 里的两份副本就是按这个方式一起删掉的。

**识别时必须遍历全部语言的词**，不能只认当前语言：崩溃恢复拿这个命名结构做删除白名单，
只认一种语言的话，用户切换语言前建立的目录可能认不出来、留下残留。名称匹配不证明归属，也不是删除授权。

**旧目录名仍可能漏识。** `FileSystemHelper.ProductNaming.cs` 和 `product_naming.py` 都先找最后一个 `_中段词_`，再核对尾长。以合成样本 `s_compressed_A_extracted_1234` 为例，两者都定位到 16 位旧标记内部的 `_extracted_`，其后只剩 4 位，因而拒识。名称不符时，`TaskStateService.DeleteOutputDirectoryCore` 会保留目录；测试若只用同一判据查找，也可能漏掉这处残留。应另行核对预期路径。

## 编译 C# 检查工具

> **实仓 `BLOCKED_SAFE`。** 下面的编译接口仅适用于已核实路径的独占副本，`--clean` 会删除既有产物；编译不代表执行。

二进制放在**各自的目录里**（`cs\verify\verify.exe` 这种），不往别处扔：

```powershell
python cs\build_all.py              # 编译全部
python cs\build_all.py shellcheck   # 只编译指定的
```

`run_system_test.py`、`run_bench.py` 有缺工具时调用构建器的路径，不是所有入口都会补编。`run_cs_probes.py` 缺工具时先标跳过，汇总仍可能按未执行计败。

### 命名风格检查

仅限隔离副本内的源码检查示例：

```powershell
python namecheck.py                          # 查被测程序的源码
python namecheck.py "<副本源码目录>"          # 查指定副本（变异测试用）
```

规则（按工程实测多数派定的）：

| 成员 | 风格 |
|---|---|
| 私有实例字段 | `_camelCase` |
| 私有静态字段（含 `static readonly`） | `_camelCase` |
| 私有常量 `const` | PascalCase |
| 属性（含 `=>` 表达式体） | PascalCase |
| 方法 | PascalCase |
| 局部变量 | camelCase |

退出码 0 = 匹配范围内未检出不一致，1 = 有不一致（会逐条列出文件、成员、当前名、期望风格）。显式路径直接用于扫描，空扫描也可能返回 0，须另核路径与覆盖范围。
**注意**：`private static string X => ...` 是属性不是字段，按 PascalCase 算。

## 临时文件位置管理（`test_temp.py`）

> **`BLOCKED_SAFE`：以下是历史常见布局。** 不得在当前宿主准备、迁移、重置用户临时目录或通过此入口启动原套件。`temp_base()` 取 `TEMP` 或其为空时的 `TMP`，不是绝对路径则退回本地应用数据目录下的 `Temp`；已指向同名受控根时取父层再拼接。须先确认实际解析的根位于本轮独占区，不能只看变量名。

```
%LOCALAPPDATA%\Temp\Auto7z-WPF_Test_temp\
├── Auto7zTest_data\...    产品运行期数据（各套件自己的根）
├── _reports\...           人要看的东西：失败日志、*_check 的 json 结论
└── .run.lock              串行锁（见下一节）
```

为什么是**重定向环境变量**而不是改三四十处源码：许多检查器从
`os.environ["TEMP"]` / `tempfile.gettempdir()` 取位置。`activate_env()` 成功时设置 `TEMP`、`TMP`、`TMPDIR` 和 `AUTO7Z_TEST_ROOT`，
但部分异常下可只返回路径而未改道，已缓存的路径也未必更新。须在导入前准备并复核根，保持 `safe_ops` 的白名单（在受控根内 + 路径含标记串等），
照旧成立，**不需要放宽任何安全检查**。

原接口：`--root`、`--status`、`--env` 显示根、状态和环境；`--prepare` 建目录，`--run` / `--run-all` 启动脚本或套件，`--migrate --apply` 移动旧目录，`--reset` 尝试清空并重建受控根；拒绝或未清净也可能只打印说明并返回 0。锁不能证明目录归属。

**目录名以 `TEST_TEMP_NAME` 的字面值 `Auto7z-WPF_Test_temp` 为准**。其中两处 `_` 彼此分开，
不要假设 Windows 会把连续下划线折叠为一个；应核对实际路径再做白名单比对。

## 收尾清理（`clean_test_artifacts.py`）

> **原清理器 `BLOCKED_SAFE`，禁止直接执行。** 原接口默认预演，`--yes` 真删，`--only` 可选 `temp`、`build`、`cache`。下面是历史目标清单，不是删除授权。禁止扫描用户 TEMP 按前缀删除，禁止清实仓构建目录；只处理隔离区中登记且再次核实归属的目标。

`--only` 支持逗号分隔多选。拼错的取值会**直接报错退出**（不会被静默当成
"别的类别"而漏清）—— 早先靠 argparse 的 `choices` 挡，改成多选后必须显式校验，
否则 `--only temp,biuld` 会悄悄只清 temp，看起来就像"清理器删不掉产物"。

**为什么“有时删不掉”**（三个历史原因；前两项有对应改动，第三项是安全适配要求，原入口仍有按名终止风险）：

| 现象 | 原因 | 修法 |
|---|---|---|
| `testtools\__pycache__` 残留 | 清理器自己 `import test_temp` 时，解释器当场往里写 `.pyc`，与自己抢 | `sys.dont_write_bytecode = True`（`clean_test_artifacts.py` 与 `run_all_tests.py` 都加） |
| `--keep-temp` 跑完 `__pycache__` 必残留 | `--keep-temp` 只传 `--only temp`，缓存根本不在清理范围内 | 改传 `--only temp,cache` |
| `bin\` / `obj\` / `Auto7zShell\build\` 偶尔删不掉 | 测试遗留的被测进程还活着，映像文件被占用（WinError 32）；`Auto7zShell.dll` 被 Explorer 加载时同理 | 仅在独占副本中，按本轮已登记且路径归属明确的 PID 收尾；失败时点名占用方并**递增退避重试**。不得按映像名或全局 `taskkill` |

原清理器涉及三类目标：

| 类别 | 范围 |
|---|---|
| 测试临时目录 | 受控根整棵 + 临时基目录下名称含 `Auto7zTest`、`ackneg`、`rawpipe` 任一标记的旧目录候选（不区分大小写，不限前缀）+ 散落的独立文件（`Auto7z-WPF_clean_report.json`） |
| 编译产物 | `Auto7z_WPF\Auto7z_WPF\bin`、`obj`、`objgui`、`objwatchdog`、`Auto7zShell\build` —— 共五个目录 |
| 缓存与生成文件 | `testtools\__pycache__`、`testtools\uifreeze_baseline.json`、`Auto7z_WPF\Auto7z_WPF\*_wpftmp.csproj` |

**禁止删除**：任何源码、`Auto7zShell\src\`（那是 C++ 源码）、`testtools\` 下的**源码与脚本**、
本轮独占范围外的路径。原清理器在计划阶段按扩展名筛查产物目录，若判为混入源码则标记整目录不安全并列举样本；
`.g.cs`、`.g.i.cs` 后缀或名称含 `AssemblyAttributes.cs` 的文件等可直接按生成物放行；其他 `.cs` 也可凭文件头的 `auto-generated` 等标记放行。
这是为处理 `obj`/`objgui` 的生成文件，不保证识别所有源码，不能替代归属核验。

### 那三个「藏在源码树里」的生成物

它们都不属于源码、也不是交付物，但都可能留在项目目录里，所以单独列出来：

| 文件 | 谁生成的 | 为什么能删 |
|---|---|---|
| `testtools\__pycache__\` | Python 解释器 | 允许写字节码时，导入 `.py` 可能生成，删除后可重建 |
| `testtools\uifreeze_baseline.json` | `uifreeze_check.py` 历史生成文件 | XAML 指纹基线以内置值为准，外部文件可补充。旧版曾写入源码树，或在异常时回落到源码树。当前检查器不写文件；只有 `--temp-baseline DIR` 会按上文安全条件读取隔离 DIR 下的预置补充项 |
| `Auto7z_WPF\Auto7z_WPF\*_wpftmp.csproj` | **MSBuild 的 WPF 标记编译** | 见下 |

`*_wpftmp.csproj` 值得单独说清楚，因为它最容易被误认成「项目里怎么多了个 csproj」：

- 名字形如 `<项目名>_<8 位随机串>_wpftmp.csproj`，历史记录引用的命名规则见
  `Microsoft.Managed.After.targets` 第 32 行：
  `$(MSBuildProjectName)*_wpftmp$(MSBuildProjectExtension)`；
  同文件第 26 行的注释也直说了 —— *“WPF projects generate a project with a
  random name at build time”*。
- 它是 XAML 编译的中间件：MSBuild 先把页面引用展开成一个临时项目再拿它去编，
  **编完不保证删除**。
- **主 `.csproj` 中未见对它的直接引用**（历史实测删后 Debug/Release 均 0 错误，不是删除授权）。
- 当时实测：删掉后 `Rebuild`、增量 `/t:Build`、甚至显式调
  `/t:GenerateTemporaryTargetAssembly` **都不会重新生成它** —— 它更像是某条特定
  构建路径的残留，不是每次必出现的产物。

### Windows 清理失败（历史问题）

只读属性和 `(DENY)(W)` ACE 可能阻止清理。遇到权限或归属不明时保留现场并报告，不得强删、重置宿主 ACL 或提权。

## 串行锁（`run_lock.py`）

**测试与清理绝不允许同时跑** —— 清理会在测试跑到一半时删掉它需要的临时配置，
测试随即报出一堆与产品无关的假失败。靠"记得先跑完再清"不可靠，所以做成了锁：

| 入口 | 是否持锁 |
|---|---|
| `run_all_tests.py` / `run_regress.py` / `run_system_test.py` / `run_cs_probes.py` / `run_bench.py` / `legacy_suites.py` / `dualcheck.py` / `combo_matrix_test.py` / `huge_file_test.py` | **持锁**（独立入口运行时；由父入口调用时继承） |
| `test_temp.py --run X` | 启动器本身不持锁；目标脚本按自身入口实现决定是否取锁 |
| `test_temp.py --run-all` | 持锁（整批），并把继承变量传给子套件 |
| `clean_test_artifacts.py --yes` | 通常尝试取 `CLEANUP` 锁，与 `TEST` 互斥；原脚本的强制路径可跳过取锁，禁止使用 |

`guard_test_run` 检出冲突时以 `exit 2` 结束，并打印占用方和开始时间。**正常锁按 PID 存活情况判断陈旧**，
不用超时 —— 一个跑 40 分钟的 `splitvol_test` 会被超时规则误判成死锁，
下一个进程接管后就变成两个同时写临时目录。读锁遇到 I/O 或解析错误可按陈旧处理；先读再写不是原子抢占，不能单靠此锁保证独占。

父进程拉起子套件时可通过 `AUTO7Z_RUN_LOCK_OWNER` 传递持锁 PID（匹配非陈旧锁即可继承，不证明亲子关系）；未正确传递时子套件可能看到
父进程的锁还活着而 `exit 2`；历史表现是「单独跑 18/18 通过、在回归里报退出码 2」。

**顺序约束**：先串行测试，全部结束后再清理本轮自有资源。原批量与清理入口仍为 `BLOCKED_SAFE`，持锁不解除限制。

## 临时目录与删除边界

> **`BLOCKED_SAFE`：** 下文 `%TEMP%` 只指本轮独占的临时根。名称或白名单匹配不能替代归属登记，不得在宿主真实临时目录操作。

这个项目出过一次 P0 事故：测试脚本传参错误 + 删除边界模糊，
把测试工具的源码全删了，测试全线崩溃。

所以临时资源删除**应当**走 `safe_ops.py` 白名单或等价窄校验，不能假定各入口均已落实。四条硬性要求：

1. 目标必须在受控根目录之内（默认取 `safe_ops` 导入期间改道尝试后的 `%TEMP%`，变量缺失时回落到 `C:\Windows\Temp`；不能把回落位置视为已隔离）
2. 目标路径里必须含标记串 `Auto7zTest`
3. 不能是受控根本身
4. 目录里如果有源码类文件（`.cs`/`.py`/`.xaml`/`.csproj`…）直接拒绝

任何一条不满足都应拒绝。实际源码扩展名检查只针对目录，扫描 `OSError` 可被忽略，单文件不受这项检查保护；`safe_rmtree` 返回文字也可能表示没删干净。共享临时目录只在**所有测试跑完之后**统一清理，
不边测边清 —— 中途清理一旦边界判断出错，删掉的是还在用的目录。

**变异测试的源码副本**也走这套白名单。副本里含 `.cs`/`.xaml` 源文件，
规则 4 检出时应拒绝删除。此时保留现场交维护者核实，禁止先移除源码来规避校验。
不要为了绕过规则把 `safe_ops.py` 的源码扩展名清单改掉 ——
`guardcheck.py` 会盯这条规则，改掉它等于拆掉护栏。

## 右键菜单注册

> **注册、注销及 UAC：当前宿主 `BLOCKED_SAFE`。** 不得写真实注册表、触发提权、重启 Explorer 或在收尾时注销已有菜单。真实集成测试需单独授权及可还原环境。

### 跑测试会不会弹 UAC

原脚本**仍可能触发 UAC**。以下历史规避措施不能证明没有系统副作用：

| 原始路径 | 历史设计及局限 |
|---|---|
| `regress.py` 收尾 | 会检查注册状态，判为残留时仍可能调用产品级 `-ur`，可能影响其他副本；不允许在本机试跑 |
| 旧便携测试切换模式 | `SkipShellMenuSync` 曾在 Debug 中跳过同步。现在两种构建都没有该开关，不得运行旧二进制 |
| `cmdline_test.py` T6 传 `-r` / `-ur` | 设计上使用缺少 `Auto7zShell.dll` 的副本测试参数识别；缺 DLL 时注销仍检查注册表残留，不能据此保证整条路径无提权或副作用 |

### 模式提交和菜单同步分开判定

成功切换后，便携模式请求注销，普通模式请求注册。同步失败报标准 Warning，受日志门槛约束，不回滚迁移。返回 `true` 表示模式已提交，不表示登记成功。迁移失败，或切回普通模式后 `.config` 目录仍在，都不得报切换成功。BC5 只查源码，不能用跳过同步或没有日志证明成功。

### 便携状态怎么判定（探针容易在这里做错）

便携与否**不是配置里的键**。常规启动按磁盘事实判定：检测到 `程序目录\.config\` 目录即为便携，探测失败按非便携处理；恢复入口另可按恢复模式指定。
旧版本写在 `Auto7z.json` 里的 `IsPortable` 已不再被读取；文件里残留该键不影响使用，也不需要清理。

今后独立隔离的迁移驱动仍须满足以下两项要求：

| 要求 | 为什么 |
|---|---|
| 便携根要按**入口程序集**（`portable.exe` 自己）算，不能按被测的 `Auto7z.exe` 位置算 | 产品优先用 `Assembly.GetEntryAssembly().Location`，位置或目录为空时退回应用域基目录。两者位置不同（探针在 `testtools\cs\portable`，被测程序在 `bin\Debug`），按 `asmPath` 算会去检查另一个目录 —— 曾因此误报「切回后便携目录还在」 |
| 依据运行时 `AppPaths.IsPortable`、`DataDirectory` 和实际目录核对 | 运行时属性不同于 JSON 中已废弃的 `IsPortable` 键，不能用旧键代替实际状态 |

> **`BLOCKED_SAFE`：** 旧便携探针会清空并重建普通数据目录，且发生在检测 Debug 钩子**之前**；后续还可能递归删除探针旁的 `.config`。既要核验普通模式的独占数据根，也要核验入口程序集旁的 `.config` 所在副本；不能把普通模式改道当作便携隔离，更不能使用用户真实的 `%LOCALAPPDATA%\Auto7z`。

---

## 数据目录隔离：测试一个字节都不许写进 `%LOCALAPPDATA%`

> **宿主真实数据目录 `BLOCKED_SAFE`。** 以下是隔离要求和历史事故，不是对原入口的安全保证。

被测程序是**真实程序**，运行中可能往数据目录写配置、日志、`TaskState.json`，
并在压缩、解压等需要时检查并按需释放 `7-Zip` 组件。普通模式默认数据目录是 `%LOCALAPPDATA%\Auto7z` ——
也就是用户自己那份。历史问题正是这个：跑一轮测试之后，用户的 `Auto7z.json`
被改成测试用的值、`Logs` 被刷满、组件被覆盖。**靠"跑完再还原"是不够的**：
测试中途被 Ctrl+C、崩溃、或两个套件交错时，还原可能未执行或不完整。

正确做法是**一开始就不写那里**。产品为此提供了一个明确的改道点：

```
AUTO7Z_DATA_ROOT=<绝对路径>   ⇔   普通模式的数据目录挂到该路径下（仍叫 Auto7z）
```

实现见 `Auto7z_WPF/Auto7z_WPF/Services/AppPaths.cs` 的 `DataRootVariable` / `GetLocalRootDirectory()`。变量为空、读不到或未通过产品路径检查时，普通模式会回落到系统本地应用数据目录。常规启动看程序目录下的 `.config` **目录**，不要求其中已存在 JSON；便携路径不随普通模式变量改道。

### 为什么不能改 `LOCALAPPDATA` 环境变量

产品用 `Environment.GetFolderPath(SpecialFolder.LocalApplicationData)` 查 Windows 已知文件夹。仅改 `LOCALAPPDATA` 环境变量不能可靠改道，必须使用产品提供的普通模式改道点。

### 测试侧改道要求（`test_env.py`）

> **未确认独占根时 `BLOCKED_SAFE`。** 部分模块在导入时就会初始化或重置数据根，不能靠先导入再设置环境来隔离。

1. `isolate_data_root(suite, reset=True)` 要求绝对 `TEMP` 和合法单段套件名，固定为 `%TEMP%\Auto7zTest_data\<套件名>`，不能指向 TEMP 自身或仅匹配路径前缀。首次准备与重置均校验祖先、实际解析路径和目标树；拒绝符号链接和重解析点。`os.walk` 扫描报错即停止，不继续删除。
2. 空目录独占创建 `.auto7z-test-suite`。重置非空目录前，标记内容须与套件名匹配。**旧版未标记的非空目录会拒绝重置**：保全原内容，改用新的独占 TEMP，不要补标、接管或删除。非重置路径或存在标记都不能证明本轮独占。
3. 准备成功后设置 `AUTO7Z_DATA_ROOT`。在套件导入和创建 `ConfigGuard` 之前准备隔离环境；守卫要求有效 TEMP、固定层级的数据根及普通文件形式的被测 exe，绑定根、exe 父目录和文件身份，复核失败即拒绝，不回退到用户 `%LOCALAPPDATA%`。这些检查不证明副本来源或 TEMP 独占。
4. 守卫对 exe 旁 `.config` 本体做 `lstat`，只有 `FileNotFoundError` 表示不存在；条目存在或权限等原因无法判断时拒绝准备，不自动清除。这比产品的目录判据更保守。

**不要混用两套准备逻辑。** `test_lifecycle.py` 的 `Lifecycle.before_all()` 独占创建新根，拒绝接管已配置的同根或复用已有根，不写上述套件标记。安装 `AUTO7Z_DATA_ROOT` 前保存旧值；收尾时仅在值仍匹配时恢复旧值（原先缺失才移除），外部改写或删除则保留现状并报告冲突。启动失败也尝试撤回改道并保留现场。值相等不能排除中途改写后又改回。

`before_each`、`after_each` 仍有直接删除；`own`、`track_process` 只是登记，不自动证明路径归属或核对 PID、映像和创建时间。未封存失败时，`after_all()` 先尝试用例收尾，再观察已登记进程；用例收尾失败也会观察。已封存或正文异常且仍有存活进程等情况下不再发终止动作，其他路径仍可能 `terminate` / `kill`。上下文退出时非空 `AUTO7Z_TEST_KEEP` 可保留套件根（直接调用 `after_all()` 默认不保留），不保证每例、证据或进程都保留。外层仍须按规范核验、留证和恢复。


| 套件 | 数据根 |
|---|---|
| `run_cs_probes.py` | `%TEMP%\Auto7zTest_data\csprobes` |
| `run_regress.py` / `regress.py` | `%TEMP%\Auto7zTest_data\regress` |
| `run_system_test.py` | `%TEMP%\Auto7zTest_data\systemtest` |
| `splitvol_test.py` | `%TEMP%\Auto7zTest_data\splitvol` |
| `crashrecover_test.py` | `%TEMP%\Auto7zTest_data\crashrecover` |
| `heuristic_probe.py` | `%TEMP%\Auto7zTest_data\heuristic` |

### 启动被测程序时必须带上那份 env

`test_env.child_env(suite, base=...)` 显式给出套件名时按**当前进程的 TEMP** 以非重置方式准备子根，覆盖继承的 `AUTO7Z_DATA_ROOT`；省略套件名才保留已有值。核对父子 TEMP 是否一致，例如 `regress → crashrecover` 和 `systemtest → splitvol` 应分别使用自己的根。

逐一核对 `subprocess.Popen`、`subprocess.run` 和 `Process.Start` 实际传递的环境，不能只看模块是否定义了 `PRODUCT_ENV`。

C# 探针（`shellproto` / `guardprobe`）自己也要按同一个变量算数据目录，
否则它们会去读 `%LOCALAPPDATA%` 那份、得出"配置没生效"的假结论。

验证时先核实父子进程的实际数据根、便携目录和临时根均归本轮，再比对隔离区内的边界快照。
快照一致仅说明受检对象未见变化，不能证明所有写入均已隔离；禁止以试跑原套件验证宿主是否受影响。

### 硬阻断：旧 `portable` 驱动已停用

旧 `cs\portable\portable.cs` 会递归删除数据根下的 `Auto7z`，并反射调用 `SetPortableMode`。切回普通模式时，若普通根未正确改道，可能影响 `%LOCALAPPDATA%\Auto7z`。

**历史事故**：不带 `AUTO7Z_DATA_ROOT` 跑这个探针，用户的
`Auto7z.json` / `TaskState.json` / `7-Zip` 组件全部被清掉重建。
现入口打印 `BLOCKED_SAFE`，在加载产品、准备文件之前停止。`AUTO7Z_DATA_ROOT` 缺失或未通过根路径检查返回 4；即使通过也返回 6，检查本身不证明归属。新驱动须在**任何写入之前**拒绝缺失、无法解析或不符预期的路径，并在每次切换后复核实际数据目录。

判据取的是**产品报告的 `DataDirectory`**，不是"某个目录在不在"：
成功切到便携后改道根下的 `Auto7z` 可能消失（数据搬走了），而用户真实目录可能一直存在 ——
按存在性判断会把正常情况误判成越界（第一版闸门就是这么误报的）。

`behaviorcheck.py` 的 BC14 / BC15 静态检查改道前置和无条件阻断，不能证明旧可执行文件的行为。

---

## 重要：测试钩子只在 Debug 构建里

> 测试专用的注入不应进入 Release。两种构建都不能跳过注册同步。普通模式数据根改道不是这类 Debug 开关。

### 规则

以下是受 `#if DEBUG` 控制的测试钩子示例（路径相对 `Auto7z_WPF/Auto7z_WPF/`）：

| 位置 | 作用 | Release 中的状态 |
|---|---|---|
| `Services/TestHooks.cs`（整文件）及 `App.xaml.cs` 里的调用点 | `--feed` 注入开关，走拖放之后的 `EnqueueFiles` 路径 | 不编译，类型不存在，命令行不识别 |
| `Services/TestHooks.cs` 和 `Services/SingleInstanceService.cs` | `lifecycle_race_check.py` 通过 `SetBeforePipeCreate` 在创建管道前设置观察点 | 无此观察点 |
| `Views/MainWindow.xaml.cs` | `colorprobe` 使用 `ProbeResultAppearance`、`ProbeClearResult` 和 `ProbeResultForegroundIsLocal` | 三个方法均不存在 |

这是源码条件，不是当前产物的反射验证结果。

### 对测试脚本的要求

1. **依赖测试钩子的项须用 Debug 构建。** 例如 `run_cs_probes.py` 默认 `--config Debug`；这不是运行许可。
2. **探测钩子在不在，不要假定它一定在。** 确认因 Release 缺少专用钩子时应记跳过，不判失败，也不算通过 ——
   Release 里没有它是正确的。
3. `releaseaudit` 在**两种构建**中均要求存在 `SetPortableMode(bool)`、不存在 `SkipShellMenuSync`。`regress.py` 的 T22 对缺失的运行覆盖报 `BLOCKED_SAFE` 并记入问题，不按 Release 跳过，不启动便携探针。套件其余流程（包括收尾）仍不安全。

### 反射探针为什么不受影响

`guardprobe` / `resultprobe` / `hashprobe` / `bench` 都是**测试进程侧**反射加载产品程序集：

```csharp
var asm = Assembly.LoadFrom(asmPath);
var t = asm.GetType("Auto7z_WPF.Services.HashingService");
```

产品侧不需要 `InternalsVisibleTo`、不需要把 `private` 改成 `internal`、
不需要任何“为测试开的口子”。所以这些探针的设计也适用于 Release ——
它们针对产品程序集里的实际方法，不代表已验证当前交付物。

### 判据

加任何测试便利设施时先问：**这条代码会出现在用户的 `Auto7zGUI.exe` 里吗？**
会，就必须包 `#if DEBUG`，或者改成测试侧反射实现。

## 主回归与系统测试（历史入口）

> **`BLOCKED_SAFE`：当前宿主禁止直接运行 `regress.py`、`run_regress.py` 或 `run_system_test.py`。**
> 即使 `--app` 指向副本、切换了 `--config`，`regress.py` 和 `run_system_test.py` 的 `kill_running()` 仍会按映像名强杀 `Auto7z.exe`、`Auto7zGUI.exe`，可能误伤其他会话。

`regress.py` 在导入 `config_guard` 前调用 `isolate_data_root`，但数据改道不能隔离进程、窗口或注册表。
便携测试可能清空数据，收尾判定存在注册残留时可能注销并触发 UAC。不得改用户的 `%LOCALAPPDATA%\Auto7z`，也不能依赖退出时恢复。

**原 59 / 20 项未执行。** `run_regress.py` 的 `t_no_ghost` 只查 HKLM 下文件类型 `*` 的 Auto7z 菜单处理程序默认值。键或值缺失（`FileNotFoundError` / WinError 2）按未注册处理；权限不足及其他访问异常判失败。它不能证明其他挂载点、COM 或 Approved 均无残留。

## 命令行测试（历史入口）

> **`BLOCKED_SAFE`：** 原 `cmdline_test.py` 的 T6 涉及 `-r` / `-ur`：`check_switch_parsing()` 实际会尝试启动副本，不是纯解析，不能依赖缺少 Shell DLL 就排除注册风险。历史 CLI 替代检查不含 T6，也不等于下面的原 T1–T7。

## 真实 cmd 测试（历史入口）

> **`BLOCKED_SAFE`：** 以下是原脚本的用例设计，不是当前宿主的执行指令。

`cmdline_test.py` 用 `subprocess` 直接起 exe，天然会等它结束 —— **测不出** cmd 自己的等待语义
（#13 的症状正是「cmd 立刻还回提示符」）。这一项单独由 `cmd_real_test.py` 覆盖；其中部分检查也直接启动 exe：

| 用例 | 内容 |
|---|---|
| C1 | `-h`：有用法输出；`MARK` 排在用法之后（说明 cmd 等到了输出结束） |
| C7 | 模拟文件被占用（持有可写句柄，不足以证明独占）：必须在 60 秒内返回（不得挂起），退出码为 1，且有说明性输出（脚本只查输出非空） |
| C2 | 多文件 `Y/N`：问了、有产物、进度文本在 `MARK` 之前 |
| C3 | 失败路径退出码必须非 0（这些用例的退出码语义：0 成功 / 1 失败或取消 / 2 没跑） |
| C4 | 加密包：控制台问密码、错密码重试提示以冒号结尾，检查 cmd 没有抢输入 |
| C5 | `-z` / `-uz` 输入不存在：退出码非 0 且有错误提示 |
| C6 | 相对路径：退出码为 0 且有 `.7z` 产物 |

> **不要用 `.bat` 包一层跑这些用例。** 批处理里 cmd 会等 GUI 程序，
> 那样即使子系统改错也会「通过」。脚本检查 cmd 等待时用的是 `cmd /s /c "… & echo MARK %TIME%"` 这类单行命令。

## UI 自动化（进度 / 取消）

> **`BLOCKED_SAFE`：** 下表为历史场景。不得向真实桌面或未核实归属的窗口发送输入、消息或关闭请求。本轮未验真实 UI。

| 脚本 | 覆盖 | 说明 |
|---|---|---|
| `ui_probe.ps1 -Scenario gui` | 主窗口进度文字 | 记录 UI Automation 采样中含 `%` 或 `MD5` 的不同文本，不按名定位 `MainText`，也不要求文本发生变化 |
| `ui_probe.ps1 -Scenario shellmenu` | 右键模式进度 + 取消 | 采样进度，调用 `WindowPattern.Close()`，记录等待结果、全机 7z 进程数及样本目录下按名称模式匹配的目录数；不证明本任务的 7z 已退出或半成品已删除 |
| `ui_feed_test.ps1` | 拖拽入窗（接口级） | 用 Debug 版 `--feed` 把路径交给主窗口，走投放后的 `EnqueueFiles`，再验证 7z 真的起来、进度文本在变。核实 GUI 和发送方映像、窗口 PID、发送方退出及 7z 映像、父 PID 和启动时间。归属证据不足或构建不支持时记未覆盖 |

**禁止运行 `ui_probe.ps1`。** 它在 `finally` 中按名称强制结束 `Auto7zGUI`、`Auto7z` 和 `7z` 进程，不核实归属。

**拖拽为什么改成接口级**：主窗口是 `AllowsTransparency` 的无边框透明窗，合成鼠标拖拽进不去；
跨进程调窗口上的 `IDropTarget` 也拿不到（那个指针只在目标进程地址空间里有效）。
所以产品里留了一个 **仅 Debug 构建** 的注入开关 `--feed`，它走的是投放之后的同一条 `EnqueueFiles` 路径；
Release 构建里这段被 `#if DEBUG` 编译掉，最终产品中不存在这个开关。

## 性能基准

> **原入口 `BLOCKED_SAFE`。** 下文是历史基准设计与数据；本轮未跑，未核实隔离时 B6 可能覆盖用户配置。

`run_bench.py` 跑 `cs\bench\bench.exe`，用反射直调被测程序里的热点方法。

| 编号 | 测什么 | 怎么读 |
|---|---|---|
| B1 | `HashingService.CalculateDetailed` 单文件 256MB | 跟 B2 对比：B1 ≈ B2 提示 SHA256 在该负载下已接近算法/IO 上限 |
| B2 | 裸 `SHA256.Create()` 流式 | 上限参照 |
| B3 | `HashingService.CalculateDetailed` 可压缩文本 | 接近真实压缩包场景 |
| B4 | `SevenZipService` 压缩 | 吞吐 |
| B5 | `SevenZipService` 解压 | 吞吐 |
| B6 | `ConfigService` 读 / 写 | 每次操作毫秒数（`per_op_ms`） |
| B7 | `FileSystemHelper.GetSizeInBytes` 5000 文件目录 | 元数据查询开销 |
| B8 | `FileSystemHelper.GenerateTaskFolderName`（源名 + 任务类型 → 目录名） | 历史数据：20 万次/秒量级 |
| B9 | `Auto7zViewModel.SetPendingFiles`（拖入接收路径） | **界面线程上那一步**，越小越好 |

**B9 是关键**：拖入一个 5000 文件的目录时，接收侧分类输入并延迟创建大小信息（`PendingFile.CreateLazy`），
不在界面线程递归统计目录大小；压缩时按分卷需要调用 `MeasureForVolume`，不是无条件调用 `EnsureSizes`。
历史记录：改造前这一步会把界面冻住（约 80ms），改造后约 0.04ms。

退出码 0 只代表脚本解析到至少一条 `BENCH` 记录并处理完，**不表示所有项都成功跑完**。**不设硬门槛** —— 性能基准用来观察趋势，不拿来判失败。
有结果行时自动写到 `%TEMP%\Auto7zTest_data\bench\bench-out\last.json`，
**不再落进 `testtools\bench\`** —— 那里每次跑都会多出一个未跟踪文件。

`run_bench.py` 与其它套件一样做了数据目录隔离：它会 `isolate_data_root("bench")`
并把改道后的 env 传给 `bench.exe`。这一点对本脚本是必需的而非可选的 ——
B6 那项设计为反射调用 `ConfigService.Save` 共 200 次，改道不生效时可能把**用户真实**的
`%LOCALAPPDATA%\Auto7z\Auto7z.json` 改成默认值（历史事故中 Language / RuntimeMode / CompressionLevel 全被覆盖）。
`--baseline` 用于指定独立保存的历史基线。

> `--baseline` 指到 `last.json` 自己是没有意义的：脚本先写 `last.json` 再读基线，
> 那样比的是本次结果本身，基线为正时显示 `+0.0%`，非正时显示 `n/a`。


## 本项目的计算服务（SHA256）

`Auto7z_WPF\Auto7z_WPF\Services\Hash\HashingService.cs` 提供校验清单的哈希计算服务。`GenerateSHA256` 是开关，不是调用 `SevenZipService.GenerateSHA256`。
视图模型创建 `HashingService` 并调用 `WriteChecksumManifest`。它与探针调用的 `CalculateDetailed` 共用 `CalculateBatch`；只有写清单的路径传入目标位置并拒绝目标与输入冲突或文件名重复的情况。默认算法是 `sha256`。数据迁移等另有独立的 SHA256 用途。清单调用方不要再内联第二份哈希循环。

**应用层契约，不是 `hashprobe` 的实测结果：** 请区分收尾未确认（跳过校验）、只取消校验（DL-30）与生成或写入清单时的非取消异常。前两者本身不判压缩失败。对异常分支，核对已完成的归档及各卷仍在、`LastTaskFailed` 已置位、命令行模式下 `ReportChecksumWarning` 输出警告且本地命令行返回 `1`。收集或计算不完整，即使写出了部分行也计入失败。存在同名清单不能证明本次成功。

源码层面的几条关键约定（改动时别只改一处）：

| 约定 | 含义 |
|---|---|
| `BufferSize = 1024 * 1024` | 顺序读大文件用 1 MiB 缓冲区；总大小为正且平均文件大小低于 1 MiB 时，该批改用 `SmallFileBufferSize = 64 * 1024` |
| `UiRefreshMs = 100` | 读取时进度回调节流 100ms，不是压缩限速 |
| `FileShare.ReadWrite` | 在共享方式允许时可并发访问，不能绕过独占锁；文件可能在读取途中被改动，所以**必须**配合下面那条指纹比对 |
| `FileOptions.SequentialScan` | 顺序扫描 |
| `"{0} *{1}"` | 输出行格式 `hash *filename` |
| `new UTF8Encoding(false)` | 写 `.sha256` 用 UTF-8 **不带 BOM**（BOM 会让不少校验解析软件把首行哈希当成无效内容） |
| 读前/读后指纹 | 读前读后均取到指纹时比对 `Length + LastWriteTimeUtc`；不一致的行**照样写出**，但记进 `HashBatchResult.ChangedDuringReadFiles` 并判 `IsComplete == false`。取不到指纹本身算「无法判定」，不算失败。2.5.0 新增。计算失败的文件记入 `FailedFiles`，有可用行仍可写出不完整清单；有非空有效路径但一行也算不出时，尝试删除旧清单并报告结果 |

静态约定证明不了**跑起来算得对**，所以另有一份运行时验证（`run_regress.py` 的 `t_hashprobe`，探针变更后须在获准的隔离副本重编）。

`cs\hashprobe` 用反射直调产品程序集里的真实方法：

| 断言 | 内容 |
|---|---|
| 已删类型 | `SHA256Service` 与非泛型 `RelayCommand` **不得再存在**于程序集（2.4.0 已删除；若被加回来，本项立刻报错） |
| 算法目录 | `HashAlgorithms.All` 的算法数必须与标准值表相等（18），且两边集合**互为子集** —— 产品多一个少一个都算失败 |
| **逐算法数值** | **18 种算法各算一次**：摘要与固定参考值比对（忽略十六进制大小写），长度必须等于 `DigestBytes * 2`，行格式必须是 `hash *payload.bin`。**这是本探针存在的理由**：只验默认算法等于放掉其余 17 条路径，而哈希算错是静默的 |
| 单文件 | 返回一行、行格式 `hash *filename`、哈希等于独立计算值 |
| 多文件 | 条数、逐行哈希 |
| 目录 | 递归展开成逐文件结果；深层文件的哈希值正确 |
| 坏文件 | 缺失文件不出行，好文件仍有结果（不表示整批完整） |
| 进度 | 0–100 单调不减，结束时到达 100 |
| 取消 | 已取消的令牌立即中止并抛 `OperationCanceledException` |

标准值表的来源与用途：载荷固定为 ASCII `Auto7z hash algorithm probe`（27 字节），
18 个期望值写死在探针里，不由产品现场生成。探针注释提到 **Python hashlib / zlib**，未逐种独立核实外部生成来源。
这样验的是「产品算得对不对」，不是「产品算得跟自己一样」。
覆盖的算法：md5、sha1、sha224、sha256、sha384、sha512、sha512-224、sha512-256、
sha3-224、sha3-256、sha3-384、sha3-512、blake2s-256、blake2b-256、blake2b-512、blake3、crc32、crc64。

## 空 catch 规则：可以吞，但必须写明为什么

`cs_check.py` 会把**空 catch**（没有语句，可有注释的 catch 块）分成两档：

| 形态 | 处理 |
|---|---|
| `catch { /* 删不掉不影响结果 */ }` | 已说明 → 登记，不判失败 |
| `catch { }` | 未说明 → **判失败** |

它做的是**括号配对**，`catch` 与 `}` 分行、中间只有注释的写法也照样查得出来。
说明必须写在**花括号内部**——写在 `catch` 上方不算数。

规则的含义是「异常可以吞，但必须让读代码的人看到你为什么吞」。
工具只能保证**有说明**，判断不了说明是否站得住 —— 语义仍靠评审。

仅限隔离副本内的源码检查示例：

```powershell
python cs_check.py "<Auto7z_WPF源码目录>"      # 退出码 1 = 有问题，包括未说明的空 catch
```

空 catch 中只有**未说明**的计入报告的 `TOTAL PROBLEMS`（另计其他问题）；已说明的另列在
`--- 已登记（不计失败）(N) ---` 下，末尾给 `REGISTERED: N` 计数，
这样「存量说明被删掉」也能被看出来。


## 源文件编码：别用 PowerShell 改写带中文的源文件

`cs_check.py` 的第 ⑥ 类检查盯着源文件编码，因为**这里踩过真实的坑**。

### 事故经过

用 `Get-Content -Raw` 读、`Set-Content -Encoding UTF8` 写，看起来是一次普通的字符串替换：

```powershell
# 不要这么做！
$c = Get-Content $f -Raw
$c = $c -replace 'old', 'new'
Set-Content $f -Value $c -Encoding UTF8 -NoNewline
```

实际发生了三件互相叠加的坏事：

1. **读**的一侧：当时中文 Windows 的 Windows PowerShell 5.x 用 `Get-Content -Raw` 按系统 ANSI(GBK) 解码无 BOM 的 UTF-8 字节，
   于是中文变成了乱码（如 `解压` → `瑙ｅ帇`）；
2. **写**的一侧：`-Encoding UTF8` 在 Windows PowerShell 5.x 里会加上 BOM；
3. 顺带把行尾与部分换行吃掉，整个文件从 2400 多行塌成 2300 多行。

结果是九万多字符的源文件全成乱码、编译直接失败，而**磁盘上没有备份**。

### 正确做法

改 C# 源文件请用 `edit` / `write` 这类按 UTF-8 精确读写的工具，
或显式指定编码的 .NET API：

```powershell
$t = [System.IO.File]::ReadAllText($p, [System.Text.Encoding]::UTF8)
[System.IO.File]::WriteAllText($p, $t, (New-Object System.Text.UTF8Encoding $false))
```

`[System.Text.UTF8Encoding] $false` 明确表示**不写 BOM**，与项目约定一致。

### 已经被写坏了怎么办

当时会话日志记录了 `edit` 的 `old_string` 与 `new_string` 及 `write` 的文件内容，
可在获准的隔离副本中按顺序重放到干净基底。只用已脱敏的自有日志，输出到新文件，禁止覆盖实仓：

```powershell
python replay_session_edits.py <session.v4.jsonl> Auto7zViewModel.cs `
    --base <2.4.0 备份里的同名文件> --out <重建结果>
```

脚本**只读**会话日志。任一补丁找不到 `old_string` 就立即报错 ——
说明基底与补丁链不匹配，不能糊过去。当时的会话日志是 `.jsonl.zstd`，原恢复方案可以用随包发布的
`7z.exe x` 解开（`Type = zstd`）。

### 检查项与判据

| 命中 | 判失败？ |
|---|---|
| 文件不是合法 UTF-8 | 是 |
| 文件带 UTF-8 BOM | 是（项目约定无 BOM） |
| 出现 GBK 乱码特征串（`瑙ｅ帇` / `鍘嬬缉` / `鏂囦欢` …） | 是 |
| 出现 Unicode 私用区（U+E000–U+F8FF）或替换字符 U+FFFD | 是 |

私用区那一条专门针对这种损坏：GBK 解码可能把字节映射到 PUA，
本项目的 UTF-8 源文件里本不该出现这类字符。

收集源文件时排除 `bin`、`build` 与一切 `obj*` 目录（含 WPF 的 `objgui`）——
那里的 MSBuild 生成文件 `.g.cs` 按设计可能带 BOM，不该按项目源文件来衡量。


## 外壳扩展相关的检查

> **当前宿主 `BLOCKED_SAFE`：** 以下是历史实现和参数说明。不得直接运行原系统套件或 Shell 探针，不得部署到用户目录、改动注册表或操作 Explorer。构建 DLL 不等于真实注册或右键验收。

右键菜单能不能出来，取决于几件事，工具分别查。

**不要依赖原套件自动部署 `Auto7zShell.dll`。** `run_system_test.py` 的 `ensure_shell_dll` 可能复用已有 DLL；没有 `buildtool.exe` 时才尝试编译工具，没有组件产物时才尝试构建。
现存旧版 `buildtool.exe` 没有新版输出目录保护，禁止运行（包括 `--clean`）。`run_all_tests.py` 等入口可能直接复用旧工具并传 `--clean`，还可能只根据 DLL 是否存在就判成功并复制旧件。当前**源码**检查固定盘并固定路径对象；`--clean` 核验后仅逐项移除五个保留文件中实际存在的项，不递归删树；独占新建 GUID 暂存目录，发布后清暂存，不是整组原子发布。
仍按 `BLOCKED_SAFE` 处理。仅在授权的隔离环境中从当前源码独立重建，核实工具身份、每一步返回码及本次 DLL 的来源后再部署。详见 [Shell 维护说明](../../Auto7zShell/README.md)。

这条能力是补上的，不是本来就有的。原先的写法是「找不到 DLL 就跳过」，
结果菜单项、作用范围、图标、完整链路这四项**长期没有真正执行过** ——
外壳扩展就在工程里，构建它只要一条命令，跳过反而给回归留了盲区。
历史实测：补齐之后，回归里那项「系统里无右键菜单残留注册」也随之从失败转为通过，
因为注销动作终于有了真实的 DLL 可调。

组件 CLSID：`{6C3F8A21-4B7D-4E5A-9A2C-3D710E5B8841}`。原检查分工：

| 工具 | 检查对象 |
|---|---|
| `check_reg.py` | 菜单挂载点、COM 类、Approved 列表 |
| `shellcheck`、`scopeprobe` | 创建菜单、文字与作用范围。`shellcheck` 的 `used == count` 预期只适用于其两项均插入的样本，不是通用槽位规则；`scopeprobe` 即使报告了问题也可能返回 0 |
| `dataprobe`、`iconprobe` | `dataprobe` 直接尝试 `Initialize` → `InvokeCommand` 并报告调用结果，跳过 `QueryContextMenu` 和 `GetCommandString`，新对象没有已插入的槽可供 `ResolveCommandSlot` 解析。即使调用失败，走到末尾也返回 0，不证明真实产包、成功或进程归属；`iconprobe` 检查菜单图标 |
| `menuprobe` | `--style ansi` / `--style unicode-null` 两种形态下压缩 `-z`、解压 `-uz` 的槽位分派 |

`menuprobe` 在正常收尾路径的末行输出 `MODE=<开关>` 或 `MODE=none`，便于脚本断言。默认快速路径可能按映像名强杀进程，**禁止运行**。

**为什么需要两种 `--style`**：资源管理器不保证 `lpVerbW` 有值。它可能置了
`CMIC_MASK_UNICODE`，却只填 ANSI 的 `lpVerb`。组件若不特判 `lpVerbW == NULL`，
`LOWORD(NULL)` 会等于 0，被当成「压缩」槽 —— 历史上于是出现了**点解压却执行压缩**，
而 `InvokeCommand` 照样返回 `S_OK`，日志与子进程全都正常。这种形态 `dataprobe` 测不到，
因为它只构造 `fMask = 0`。当前实现回退到 ANSI 谓词，并要求所选槽确实已插入。

历史探针布置将 `Auto7zShell.dll` 跟 `Auto7z.exe` 放在同一个副本产物目录，菜单图标从主程序取。

**作用范围的期望值**（`scopeprobe` 样本；下表为实际菜单项数预期，不是 `QueryContextMenu` 返回值的通用算法）：

| 目标 | 菜单项数 |
|---|---|
| 普通文件 | 2 |
| 普通文件夹 | 2 |
| C 盘 / D 盘根目录 | 0 |
| 回收站里的项目 | 0 |
| 虚拟路径 | 0 |

## 回归覆盖范围

> **原回归、`shellproto` 与 `cmdline_test` 均为 `BLOCKED_SAFE`。** 下列覆盖表是设计清单，不是当前实测记录或运行授权。

下表中 CP936 和带 BOM 的 UTF-8 对照是历史实测，不是当前重定向输出的预期编码，见下文 TT-09 补充。

除主回归 T01–T22 外，下表选列回归检查及相关探针，不是 `run_regress.py` 完整调度表：`dragprobe` 和 `taborder` 见 `run_cs_probes.py`，系统套件也查 `taborder`。

| 项 | 工具 | 查什么 |
|---|---|---|
| 静态检查（空 catch 必须写明原因） | `cs_check.py` | 命名/类型不一致、文档标签、路径边界、空 catch、**源文件编码**（⑤ 之后新增 ⑥：非 UTF-8 / 带 BOM / GBK 乱码特征 / 私用区字符或替换字符，任一命中即失败。理由见「源文件编码」一节 —— 这里真出过事故）。**未说明**的空 catch 判失败；已说明的登记计数（会随代码增减，以报告里的 `REGISTERED: N` 为准） |
| 命名风格一致 | `namecheck.py` | 字段/常量/属性/方法/局部变量各自的风格，**判失败** |
| region 结构一致 | `regioncheck.py` | 配对错误或嵌套深度超过 1 判失败；超过 150 行单列，不因超长本身判失败 |
| 搬迁期间的写入隔离 | `migration_gate_check.py` | B1 确认写入方已入闸，B2 要求等待至少 1,000 ms。B3 在取得独占时立即查看工作结束信号，并要求作用域非空且闸门已关。写入方**仍持有读锁时**就发出该信号；B4 另查工作及退锁正常完成、线程已退出。E 用 `ConfigService.Save` 保存合成 `Info` 配置，重读并核实只读门槛后对比关闸与开闸写入。F 要求收尾取不到闸时保留锁文件，开闸后重试才删除。G 静态核对日志、配置和任务登记真实写方法内取闸、动作与释放顺序，不豁免 `IsClosed` 或独立诊断通道。`run_regress.py` 预期 37 个结果项；缺少必验证据判失败。 |
| 手工诊断工具均可执行 | `manual_tools_check.py` | 把 `check_reg` / `diff_reg` / `ack_negative_test` / `raw_pipe_test` / `mutation_runner` / `replay_session_edits` 这 6 个**原先只能手工敲**的工具串起来跑一遍，**只验「还跑得起来」**（退出码在允许集合内、无未处理异常），**不在回归里复制它们各自的业务判据**。加这一项的理由：这些工具原先没有进入任何自动化，历史上出现过「19 个工具零引用，其中 4 个一调用就 NameError 崩溃」，坏了没人知道 |
| 行为约束成立 | `behaviorcheck.py` | BC1–BC33，33 个不同的静态断言。BC5 核对模式提交、标准壳同步和独立失败报告；BC14–BC15 守 `portable` 改道和无条件阻断；BC16 禁旧两态重载；BC17–BC18 才是 2.5.4 两条产物丢失路径的守卫（取消校验保留已完成归档、等待兜底只在 worker 退出后结束等待）；BC19 守「准备中」进度事件；BC20–BC22 守「崩溃清理前判完整性 / 查不清要保留 / 首次运行也要在校验前释放组件」；BC23–BC28 与 BC30 是**看门狗**的结构守卫（先绑日志上下文再恢复，恢复早退后、注入和命令行分流前启动，不在任务登记时启动 / 破环变量双向一致 / 整份源码在 `#if WATCHDOG_ENTRY` 里 / 手工启动转 GUI / 核实并固定已存在的候选根，不加载 UI / 中继和看门狗用真实严重度调用 `WriteLog`，不自行过滤或写文件）；BC29、BC31、BC32 钉住三个 exe 各自的图标声明；BC33 守显式帮助优先于 GUI 拖放。**这些是静态源码检查，BC23 还核对调用顺序**，看门狗运行时行为另由 `watchdog_test.py` 针对性检查 |
| 破坏性操作防护完好 | `guardcheck.py` | `safe_ops.py` 的四条规则还在不在、拿真实危险输入实测拦不拦得住 |
| 三语词典键集合一致 | `find_dead2.py` | 目标是各语言键数相等且无「多出」的键。`t_dead_keys` 比对解析出的键数并查找多出键的报告，没解析到键数本身不会判失败 |
| 残留目录归属校验 | `ownership_check.py` | C/H 期望保留无标记样本；I 走真实启动恢复，区分失败续卷与完整分卷。旧预期「名字符合产物格式且带本次 `JobId` 标记才可清理；无标记、标记不匹配或是链接一律保留」**不是全局保证**。当前崩溃恢复保留 `Complete` / `Unknown`，仅 `Incomplete` 才可能进入清理，仍受生成名、路径和重解析点等检查约束。标记匹配时可能宽删后来混入的无关文件和子目录；检测到标记却不匹配或无法核实时不按缺失降级。完全无标记时仍可能按顶层文件名删除：`.7z/.zip/.tar/.gz/.zst/.xz/.bz2` 加 `.tmp` 或 `.NNN`，或任意名称加 `.NNN.tmp`（恰三位 ASCII 数字，含 `000`），同名用户文件也有风险。夹具须按产品结构命名，如 **`<源名>_<压缩文件\|解压文件>_<16 位 hash>`**（中段词按支持语言识别）；按「43 个字符」之类旧长度判据识别会在格式变更后静默匹配不到，从而报出一个并未赢得的通过 |
| 状态与锁 | `cs/state_probe/`、`g8_check.py` | helper 核对无标记时仅按规则清理顶层，以及匹配标记时可能递归删除混入文件的风险，不证明恢复全链通过。P2-02a 识别数组循环写法。登记测试核对含进程启动 UTC 的四行锁及旧三行锁兼容性。 |
| 资源与 JSON | `langkeycheck.py`、`cs/progprep/`、`cs/jsonrt/` | 区分共享资源键、隐式标题按钮样式和两处严格限定作用域的链接焦点环。`progprep` 改走资源切换，不触发外壳同步；只核源码和编译，未实测三语动态，入口仍受限。平面 JSON 夹具同时检查原始数字标记和往返结果，以带引号数字作负例。`jsonrt` 只接收被测程序集，在内存调用公开 `Build` / `Parse`。`fsboundary_check.py` 的 C 组静态核对 `ConfigService.Save` / `Update`、目标及备份核验和发布，不代表已实测落盘与拒写。 |
| 布局与冻结 | `appearancecheck.py`、`uifreeze_check.py` | 经复核的 `eed6b57` 重构使布局总次数从 520 变为 **525**（覆盖层 +4、色板 +1）。按文件、控件和属性绑定取值并计重复次数；**149** 是全局不同 `attribute=value`（属性名=值） 的种类数。替换成已有值或在同文件内交换值也须检出。11 份内置 XAML 指纹中更新 10 份，`App.xaml` 不变。回归仍为 **2** 项：UIFREEZE-1 核内容（CRLF 归一为 LF），UIFREEZE-2 核文件集合。均不等于视觉验收。 |
| 单实例 | `heuristic_probe.py` | 先证接收端已就绪且仍存活，再查发送方退出、接收方处理请求及其独占生成的归档与内容。生命期不重合记未覆盖，不能判通过。接收服务宿主不是真实 GUI 窗口。不按映像名清场。 |
| 单包及双入口对照 | `heuristic_probe.py`、`probe_output.py` | 无分卷不足以判绿。分别核对每个入口的预期退出码、格式、条目和内容或应无产物，并排除额外产物。分流保存原始字节再比全文，不只比首行。本批受控环境中 `decode_output(raw, entry, stream)` 对 CLI 严格按 CP936、GUI 按带 BOM 的 UTF-8 解码。空流和只有 BOM 的 stderr 均视为无文本。四对样本中强制严格 UTF-8 解码 4/4 抛错，替换式解码 4/4 假差异，按入口解码 4/4 全文相同。不外推其他环境。 |
| 管道发布竞态 | `lifecycle_race_check.py` | 核实加载映像、前后哈希、互斥权、观察点、放行前已停止、耗时和监听线程实际退出。缺钩子或时序证据不全记未覆盖（汇总退出 2），不算成功。 |
| 提示文案质量 | `tipcheck.py` | `Tip_*` 文案的**内容**质量：显示宽度是否超阈值（默认 200，CJK 记 2）、有无空文案 / 真实换行符 / 连续空格手工折行 / 英文里的无空格长串、三语 `Tip_*` 键集合是否一致、中英标点风格是否各自统一。**为什么单列一项**：`langkeycheck` 只验键在不在、`uiwidth` 只验控件上的可见文案，两边都不管 tooltip —— 英文提示涨到 150+ 字符也没人发现，而 WPF 用纯字符串设 tooltip 时默认模板 `TextWrapping=NoWrap`，会拉成一条读不完的长条。产品侧已改成显式 `TextBlock + Wrap + MaxWidth=340`，这一项负责守住「别再把长文案塞回来」 |
| 外壳扩展注册/注销契约 | `shellreg_check.py` | 静态对照写入与删除 Approved 所用的 hive 是否一致，另查路径、顺序、事务与副本绑定、显式 `DllInstall` 导出及提权通道；不证明实际权限、全部键值或 Explorer 加载结果 |
| 改名无残留且引用一致 | `renamecheck.py` | 旧名清零、新名在 XAML 有定义且被引用、控件名不带错的类型词（B04 的回归保护） |
| 递归删除守卫运行时验证 | `cs\guardprobe` | **反射直调**守卫方法，拿真实路径检查守卫是否「写了但不生效」。设计共 26 条断言，分三组：(a) 递归删除守卫 12 项（数据目录本身/子目录应放行；根目录/无关路径/空串/null/`..` 越界应拦住）；(b) 2.5.0 写盘边界 `FileSystemHelper.IsUnderDirectory` 11 项 —— 目录本身、直接子文件、深层子文件、仍在根下的 `..`、大小写翻转路径应放行；名字把根当作前缀的兄弟目录（`根X` vs `根\`）、越出根的 `..`、无关绝对路径、空/null 路径与空根应拒绝；(c) 2.5.0 体积统计 `GetSizeInBytesDetailed` 3 项 —— 正常目录的字节数与 `skipped` 必须准确（遍历写错会直接体现成字节数不对），不存在的路径必须回 -1。**每个方向都断言**，守卫无法靠「永远给同一个答案」通过 |
| 结果颜色契约运行时验证 | `cs\resultprobe` | **反射建** `Auto7zViewModel`，要求 `SetResult(string, ResultSeverity)` 并拒绝 `SetResult(string,bool)`；在 `PropertyChanged` 回调里查：通知的属性名是不是 `ResultText`（`SetProperty` 靠 `[CallerMemberName]`，从方法里调用会把名字写成方法名）、通知到来时 `IsResultFailed` 是不是已经是新值（失败/成功样本的红字/绿字）、文本没变时是不是照样通知。静态检查报不出这三点 |
| 首击有效性与自绘按钮的键盘激活 | `cs\dragprobe` | 六组，全部走进程内判定（合成鼠标输入在锁屏/无交互桌面上送不到被测窗口）。**(A)** 反射调 `WindowHelper.IsInteractive`：按钮模板里的内部元素、标题、最小化/关闭的 `Path` 必须判为**不拖动**，而 `RootGrid` 空白处必须**仍可拖动** —— 两个方向都断言，「永远判可交互」与「永远判不可交互」都会失败。**(A2)** 内联复现**旧**判定并断言至少有一个误判（历史记录 3/3），这是探针区分力的来源；没有它，`[A]` 通过只说明新代码自洽。**(B)** 合成按下后必须立即返回（不进模态移动循环）。**(C)** 标题回车/空格切换模式面板并切回、最小化回车生效。**(D)** 面板展开时三个模式按钮加标题/最小化/关闭都在 Tab 走查里。**(E)** 进度窗无 `InputBindings`，走补发按下/抬起的回退路径激活。**注意 `[B]` 里的旧行为对照当时在锁屏环境下不具备区分力**，报告里如实写成「否」而不是当作通过 |
| Tab 覆盖与顺序 | `cs\taborder` | 静态扫描 + **运行时焦点走查**双份。静态侧按 `TabIndex` 排序打印，并报出同页重号，互斥的 `CheckBox_SolidMode` 和 `CheckBox_Zstd` 有意共用编号 23 除外（WPF 对同号控件按可视化树先后决定顺序，与视觉顺序无关，是「Tab 跳着走」的典型来源）；运行时侧真的调 `MoveFocus(Next)` 走一圈，断言**每个符合条件、可见、启用、可聚焦的站点都走到了**、环内无重复。非 `Control` 的自绘站点（`Grid`/`TextBlock` 加 `KeyboardNavigation.TabIndex`）一并纳入 —— 只认 CLR 的 `TabIndex` 会让这些站点打印成 `-1`、从而**看不见**编号是否正确。覆盖五个窗口。历史记录：主窗口 23 站、消息 4、密码 5、关于 4、进度 3，不是当前固定站数 |
| 本项目计算服务运行时验证 | `cs\hashprobe` | **反射直调** `HashingService.CalculateDetailed`：**18 种算法逐一**比对固定参考摘要（值 + 长度 + 行格式），另验目录递不递归、坏文件跳不跳过、进度单不单调、取消响不响应；并断言已删的 `SHA256Service` 与非泛型 `RelayCommand` 不在程序集里。**为什么必须逐算法**：产品支持 18 种摘要，只验 SHA-256 时其余 17 条是黑的，而算错不报错、校验文件照样生成 |
| 系统里无右键菜单残留注册 | 注册表查询 | 目标是测试不往系统里留注册；`t_no_ghost` 只查 HKLM 下 `*` 的 Auto7z 处理程序默认值 |

静态检查（`cs_check.py ⑤`）只看递归删除点前有没有写边界校验的**关键字**，
守卫被改成「永远放行」或「永远拒绝」时它**报不出来** ——
这就是为什么还要有 `guardprobe` 这个运行时探针。

主回归编号：

| 编号 | 内容 |
|---|---|
| T01 | 压缩格式 7z / zip / tar |
| T02 | 压缩等级 Store / Normal / Ultra（用可压缩文本比较） |
| T03 | 分卷 0 / 1 / 2 MB |
| T04 | SHA256 校验文件（比对实际哈希） |
| T05 | 密码加密：正确密码可解、错误密码正确失败 |
| T06 | tar + zstd 两步流程（查中间 .tar 残留） |
| T07 | 解压往返 |
| T08 | 空文件夹（产物名不应是 .001） |
| T09 | 特殊字符文件名 |
| T10 | 深层嵌套目录 |
| T11 | 合并询问（命令行模式在控制台提示） |
| T12 | 输出路径：无效路径回退、有效路径写入 |
| T13 | 自动模式混合输入（压缩包 + 普通文件） |
| T14 | 配置历史键保留（不再清理） |
| T15 | 非法格式值是否给出警告 |
| T16 | 三语词典键数、重复、互相一致 |
| T17 | 日志分流、过期问题日志清理 |
| T18 | 损坏压缩包、空文件 |
| T19 | 非法分卷大小（负数 / 非数字 / 溢出） |
| T20 | 配置文件损坏后能否重建 |
| T21 | 7z 进程残留 |
| T22 | 便携模式双向迁移：`BLOCKED_SAFE`，未执行，登记结果另验 |

## shellproto 覆盖范围

| 编号 | 内容 |
|---|---|
| T1 | 共享内存传多个文件（`#映射名:字节数:事件名`） |
| T2 | 200 个文件 —— 模拟命令行可能放不下的场景 |
| T3 | 模式开关 `-z` / `-uz` / `-a`；`-a` 用例设置 `expectedCount = 0`，不对接收数量作断言 |
| T4 | 直接给路径（不带共享内存标记） |
| T5 | 单实例：须有隔离绝对数据根、抑制看门狗、两份主程序齐备且无冲突实例。核实 GUI 接收方已就绪仍存活、双方映像、发送方退出 0、映射回执、仅余一个实例及本次请求目录内唯一归档。缺证记未覆盖。映射回执本身不是入队 ACK。**`BLOCKED_SAFE`，禁止直接运行。** |

### 等待方式：条件等待，不是固定睡眠

2.5.0 之前，T1–T4 每一档都是 `Sleep(6000)` → 没退出就 `Kill` → `Sleep(800)` → 才去日志里找
「共 N 个文件」那一行。**这条链上每一步都是赌**：机器一忙，或者只是 T2 的 200 个文件稍慢，
进程会在写出那行日志之前被杀掉 —— 于是日志里读到 0 个文件，一个完全正常的产品被判成
「没有收到文件」。这就是「`shellproto` 有一个无法复现的偶发失败」的真正来源：
它测的其实是「6 秒内能不能跑完」，而不是「共享内存传参是否正确」。

现在改成 `WaitForReceivedCount`：每 200 ms 读一次日志增量，期望值为正时凑够就立即返回；
进程自己退出就再等 300 ms 让最后一波落盘后再读。轮询预算 20 秒；再等 3 秒进程仍未退出时，T1–T4 报失败并保留证据，不强杀。
正数目标仍要求接收数完全相等。去掉的是隐含的 6 秒门槛，不是所有时限。**禁止使用原入口，未经归属核验不得终止进程。**

## cmdline_test 覆盖范围

| 编号 | 内容 |
|---|---|
| T1 | `-h` 显示用法，退出码为 0，说明里要列全 `-a` / `-z` / `-uz` / `-r` / `-ur` / `-h` |
| T2 | 对普通文件使用三种模式开关：`-z` 与 `-a` 产出压缩包，`-uz` 不产出 |
| T3 | 不带模式开关 → 按自动模式处理 |
| T4 | 用命令行传路径模拟拖到 exe 图标，不是真实桌面拖放 |
| T5 | 多个文件一次传入 |
| T6 | `-r` / `-ur` 被识别成开关，不被当成文件路径；脚本会尝试启动副本，并非纯解析（原入口 `BLOCKED_SAFE`；本轮未跑） |
| T7 | 未知开关 `-X` 必须报错、退出码 2、且不产出压缩包（原先产品会静默忽略并返回 0） |

## 注意事项

- **不要再写死绝对路径**。项目曾把所有检查脚本的默认路径钉在开发机的个人目录上，换一台机器就
  `SystemExit(2)`；更糟的是「路径不存在 → 扫到 0 个文件 → 什么都不报 →
  退出码 0」，把「没检查」伪装成「通过」。`projectpaths.py` 提供共用路径辅助函数：

  - `projectpaths.project_root()` 默认从脚本位置向上找，必要时再从工作目录向上找（认
    `Auto7z_WPF` 与 `testtools` 并列的那一层）；显式覆盖值或 `AUTO7Z_PROJECT_ROOT` 优先，须通过校验。
    是否支持位置路径参数、要哪一层目录，取决于各脚本。
  - **空扫描防护：`guard_scan()` 已经写好，但检查器没有接入。**
    `projectpaths.guard_scan()` 的语义是「扫描结果少于下限（默认 1）→ 以退出码 2 结束」，
    注释里也点明了理由（扫到 0 个文件不等于检查通过）。该函数已有定义并列入
    `projectpaths.__all__`，但以下脚本没有调用它。需区分路径无效与目录存在却没有匹配项：

    | 行为 | 脚本 | 源码所示边界 |
    |---|---|---|
    | **核对必要输入** | `tipcheck.py` `shellreg_check.py` `guardcheck.py` | 分别在没有词典、缺少 `ShellExtension.cpp`、缺少 `safe_ops.py` 时 **exit 2**，不是通用扫描计数校验 |
    | **查目录，不查数量** | `cs_check.py` `regioncheck.py` | 目录不存在时 **exit 2**（`cs_check.py` 还必须传路径）；目录存在但为空仍可能 **exit 0** |
    | **查指定源码字面量** | `behaviorcheck.py` | 目录不存在时 **exit 2**；现有空目录缺少目标文件时 **exit 1**，属于断言失败，不是通过，也非专门的空扫描诊断 |
    | **有假绿风险** | `namecheck.py` `find_dead2.py` `nullscan_check.py` `cleanlinesscheck.py` `cleanliness2_check.py` | 主扫描为空本身不强制失败；结果还取决于路径解析、其他输入和具体检查 |
    | **须有扫描证据** | `orphan_check.py` `coupling_check.py` | 前者拒绝没有产品 XAML 或未扫到任何私有/内部成员的结果，后者拒绝没有产品类型的结果。两者都不证明输入树完整。 |
    | **候选清单** | `deadcode.py` | 自行确定搜索根。传入意外的位置路径参数可能是参数错误（exit 2），不等于空扫描防护；正常结束即使有候选也返回 0 |

    **这意味着**：路径配错或源码树为空可能导致假绿。比如 `AUTO7Z_PROJECT_ROOT` 无效时，
    `project_root()` 会拒绝，但这不保证每个脚本都扫到了目标文件。即使输出 `PASS`、`全部一致 ✓`
    或 `TOTAL PROBLEMS: 0` 也不能证明覆盖。须核对解析后的路径、实际文件及检查项数。
    对收集源码列表的检查器，可在判定结果前用 `projectpaths.guard_scan(sources)` 校验。
    固定文件、多根或报告型检查器还需按各自输入和覆盖方式核对。
    `cs_scan.py` 报告遍历错误，拒绝扫描遇到的链接或非常规源文件，不是语义解析器。`archcheck.py` 和 `coupling_check.py` 已把例外收窄到具体代码位置；`renamecheck.py` 仍按文本计引用。`ORPHAN-1` 下 `ArchiveReceipt.cs` 仍有五个私有候选待核，不能据此认定是死代码。
  - `regress.py` 默认按 `PROJECT / "bin" / "<config>" / "Auto7z.exe"` 定位被测程序；
  - `find_dead2.py`、`cs_check.py`、`namecheck.py`、`regioncheck.py`、`behaviorcheck.py`、`shellreg_check.py`、`renamecheck.py`、`tipcheck.py` 都可以传路径参数。`cs_check.py` 必须传路径，`shellreg_check.py` 要项目根；除 `cs_check.py` 外，这些脚本都有基于工程的默认值。
    `tipcheck.py` 可传产品源码根或语言词典目录，也可用 `--dir <语言词典目录>`；
    阈值可用 `--max-width` 调整，`--json` 给机器可读输出。
- **逐流核对输出。** 重定向到文件或管道时，在外层命令解释器转码前分别保留 `stdout` 和 `stderr` 的原始字节。严格核对不带 BOM 的 UTF-8，涵盖帮助、未知或冲突选项、任务输出和诊断。空流应为零字节。退出码另行核对。
  仍连接交互式控制台的流跟随其输出代码页（如 936 或 65001）。`run_system_test.py` 里的 `decode_console` 先试 UTF-8 再试 GBK，优先取没有替换字符的结果。这种试解码不能验证重定向字节是否合规。
- **两个主程序入口各有分工**：`Auto7z.exe` 是控制台入口（不带参数时打印用法并以退出码 2 结束），
  `Auto7zGUI.exe` 是图形入口（双击 / 开始菜单 / 右键 / 拖拽），无参数且取得单实例权时通常打开主窗口。
  `run_regress.py` 把主回归交给 `regress.py`，后者无参数启动（如重建配置）时优先选图形入口；缺少 GUI 时回退到传入的 exe 不保证行为等价。`shellproto` 现须 CLI 和 GUI 齐备，T5 不回退。

  **第三个 exe 是 `Auto7zWatchdog.exe`**，它不该被普通测试当成应用入口——
  看门狗本身由 `watchdog_test.py` 专门覆盖。两个主入口都可能在程序启动时、任务开始前自动拉起它，
  所以凡是**不测看门狗**的场景，测试规范要求设 `AUTO7Z_NO_WATCHDOG=1` 把它抑制掉，
  否则「残留是谁清的」不可归因（恢复实例与测试自己的重启会抢同一把锁）。

  **不能只因带开关就互换两个入口**：GUI 带路径通常按拖放处理，控制台入口判拖放还要看父进程是不是 Explorer。
  右键共享内存参数加模式开关仍走右键路径。显式帮助优先于任务分派；未知或冲突开关在处理帮助前就须拒绝。
  普通 `Auto7zGUI.exe` 传入路径但不带开关时，核对接收主窗在该批启动时选中的模式，含排队期间切换的情况。核查实际产物：`Zip` 应打包所选的 `.002` 而不是 `.001`。另以显式 `-a`、`-z`、`-uz` 和命令行、小窗的默认模式（均为 `Auto`）作对照。
  只有命中控制台语义时才共用 `RunConsolePipeline`，GUI 此时先尝试 `AttachConsole` 借父控制台。`heuristic_probe.py` 的 `-X` 对照只说明所测用例。
  借不到控制台时文字可能不可见，但仍有进程退出码。
- **本地命令行任务不靠图形界面问答**：多文件压缩的「是否合并」改成在控制台里问，
  遇到输入结束或读取错误时默认合并，输入流保持打开时仍可能等待一行输入。回归脚本用 `stdin=DEVNULL` 断开输入。
  **命令行任务失败时在控制台报告，不弹任务错误窗**，输出不一定恰好一行。注册与提权另论。
- **系统状态操作 `BLOCKED_SAFE`。** 以下只说明产品契约：`-r` 注册、`-ur` 注销均可能触发 UAC。
  产品的 Approved 列表位于 HKLM，菜单挂载点位于 `HKLM\Software\Classes`；程序通过
  `SHChangeNotify(SHCNE_ASSOCCHANGED)` 通知资源管理器。禁止在当前宿主手工改注册表或重启资源管理器。
- **`QueryContextMenu` 成功时返回实际插入的最高相对命令槽 + 1**，不是菜单项个数，也不是固定返回 `S_OK`。
  未插入返回 0（通知资源管理器没有命令）；只插入解压槽 1 也返回 2。错误 HRESULT 另计。
- **C++ 多重继承下 `QueryInterface` 要按接口分别返回指针**。
  `IContextMenu` 和 `IShellExtInit` 在对象里的偏移不同，
  一律返回 `IContextMenu` 的地址会让资源管理器调错函数、静默禁用扩展。
- **清理真实组件目录 `BLOCKED_SAFE`。** 不得删除 `%LOCALAPPDATA%\Auto7z\7-Zip` 内的文件。假组件可能导致「不支持的 16 位应用程序」；遇到污染应改用全新独占数据根。
- **7-Zip 组件可能被别的测试清空**：回归里的便携模式测试可能清掉数据目录，
  组件跟着一起没掉。组件缺失时，`splitvol_test.py` 会先尝试一次小压缩让产品自行重新释放
  （输出中会看到「组件缺失，先跑一次任务」），若仍缺失则返回 2。
  依赖组件的预热也必须限定在隔离副本和本轮数据根内。
- `regress.py` 的 `close_gracefully` 先调用按映像名清场的 `kill_running()`，再启动程序并等它自己结束；
  还在跑时尝试向该 PID 的可见窗口发 WM_CLOSE 以便保存配置退出，超时可能强杀。进程仍在不证明是界面模式或归属已核实。**`BLOCKED_SAFE`，禁止运行。**

## 自动化做不到的部分

> **本机 `BLOCKED_SAFE`：** 以下是待验收场景，不是操作步骤。真实桌面、注册、提权与便携迁移须另行授权并使用专用可还原环境。

1. **资源管理器右键菜单** —— 右键文件看是否出现「用 Auto7z 压缩 / 用 Auto7z 解压」
2. **多选** —— 对 3 个文件选择「用 Auto7z 压缩」时，核对它们是否作为一批送达。可能询问是否合并，按回答合包或分别压缩；还可能有发送进程及看门狗辅助进程，不保证只开一个进程或只产一个包。
3. **UAC 提权** —— 注册流程中的提权提示及注册结果
4. **便携模式** —— 分开验收数据搬迁与菜单同步：切入时核对 `.config\Auto7z` 和注销结果，切回时核对普通数据根、`.config` 是否移除以及重新注册结果。提权取消、目录占用或操作失败可能留下数据或注册项，不保证自动恢复；若 `.config` 目录仍在，下次启动仍可能进入便携模式。
5. **交互问答** —— 命令行模式读不到输入时默认合并，确认这符合预期
6. **单实例** —— 区分主窗、小进度窗与只代收外来请求的交互式命令行首实例，后者不借用脚本输入，也不因此改变自身退出码。核对作用域和 READY 握手、拒绝旧客户端或作用域不符的交接，以及成功 ACK 前的本机落盘复核。ACK 不代表任务完成；交接结果不明时先核实，不要盲目重投。
7. **右键菜单模式不弹新主窗口** —— 本地处理的右键压缩任务应显示小进度窗口，不应打开主窗口；已有主窗口接收请求是另一条路径。
8. **命令行模式不弹任务错误窗** —— 本地命令行任务失败时应在控制台报告，不应弹出错误窗体，不以输出行数为判据。
9. **自动排队（连续右键）** —— 对主窗和小进度窗都要核对：第一批运行时新接收的有效第二批，应在第一批结束后自动启动且只启动一次。关闭忙碌的主窗口时，应停止接收新请求、请求取消当前批次，处理完已接收的后续批次再退出。重复关窗不应取消这些后续批次。
10. **待处理队列** —— 只有主窗口核对先前保存的待办。核对继续、丢弃不删输入，以及默认保留（含 Esc 和关闭）。已领取或结果不明的任务不自动重放。未决任务可能阻止搬迁；更换数据根后须重启才能接收新请求。
11. **便携切换与收件** —— 切换失败或抛出异常后，核对只有磁盘模式与运行模式一致、监听作用域仍匹配时才尝试重开原收件箱。若无法恢复，应有队列警告和重启提示。切换成功后旧监听端应保持停收，即使重启前再次尝试切换也一样。
12. **小窗退出码** —— 核对执行进程，不以映射事件、`InvokeCommand` 或发送端 ACK 代替。全部成功应返回 `0`；任务失败或取消、批次异常、等待中断、仍有未处理批次、领取或结案无法确认时应返回 `1`。分别核对先成功后失败、先失败后成功，以及有效输入与跳过项并存（含跳过整批），均应返回 `1`。仅当所有批次均无有效输入且没有其他失败时返回 `2`。

<a id="zh-limits"></a>

## 设计局限决策

以下是历史发布说明中仍适用的测试设计判据，不是执行步骤，也不是当前覆盖声明。上文 `BLOCKED_SAFE` 限制和[测试生命周期硬性规范](TEST_LIFECYCLE.md)不变；旧版本使用过的入口、测试数据与操作不构成运行授权。

<!--
AI / Agent：**保留规则：** 保留本节及已登记条目的原编号、顺序和决策记录。只可据实更正或在本节末尾追加；已被替代的做法另记入“历史决策”。
-->

### 隔离与结果

- **TT-01 用例自带前提（v2.0.0、v2.3.0、v2.5.1）。** 不能靠上一套留下配置、组件或日志级别。独立运行与被父套件调用都要有本轮核实过的数据根，传给每个产品子进程；不能回落到真实用户目录，也不能擅自改道让父套件找错组件。断言全过不证明没有污染。
- **TT-02 能归因，才能收尾（v2.0.0、v2.5.8）。** 临时物删除有明确白名单，进程只针对本轮启动且已复核归属的对象，不按映像名清场。用隔离副本和保护性适配器得到的结果只证明该环境。跳过清理就报告保留，测试成败与清理结果独立核对，不能用一方成功覆盖另一方失败。
- **TT-03 跳过不是通过（v2.5.1、v2.5.5、v2.5.8）。** 受环境限制或观察窗口未命中时单列原因；场景跳过与整套跳过分开。被测对象本该出现却缺失是失败，不是环境跳过。安全阻断按现行规范单列，不用历史绿色结果替代。
- **TT-04 证据有版本和层次（v2.0.0、v2.5.8）。** 覆盖历史按轮追加，不改写前次结果。构建、局部探针、隔离专项、完整调度和真实桌面分别记录；修前基线不能替修后补跑，测试副本与原件相符也不能扩大覆盖范围。

### 判据与对照

- **TT-05 先定契约，再看实现（v2.2.0、v2.5.0、v2.5.4–2.5.8）。** 分卷一套一份清单，不把旧程序的“每卷一份”写成预期。允许和拒绝、应删和应留都要有样本。用旧行为或隔离变异验证坏例确实判红，之后核对还原；对照激不出差异就注明无区分力，不能算验证通过。
- **TT-06 解压前就要有基线（v2.5.1）。** 越界检查比较执行前后保护区域的真实文件状态，含增删、内容、大小和时间；不能只看退出码或比较两张事后快照。夹具须对准实际输出位置，目录链接和归档内部链接不是同一种场景。
- **TT-07 静态规则要有反例（v2.1.1、v2.5.6）。** 防止模式映射复制时看表达式、映射表和分支中的不同枚举值，不只盯一个方法签名；仍是文本检查，不是语义证明。死代码判断考虑接口和反射引用；排除误报后仍要能抓住真正的违规。变异漏检是工具覆盖缺口，不等于产品缺陷或产品已通过。
- **TT-08 外观基线不能现场自算（v2.4.0、v2.5.3、v2.5.6–2.5.7）。** 只在有意修改且复核后手工更新受影响的指纹，否则只能证明文件等于自己。区分固定宽与最小宽、可见文案与日志、导航元数据与布局；排除误报不靠放宽阈值。三语实际宽度和焦点走查各有判据。
- **TT-09 控制台解码与源码编码不是一件事（v2.1.0–2.1.1、v2.5.0、v2.5.3、v2.5.7）。** 控制台输出受父控制台代码页影响，功能矩阵先试 UTF-8 再试 GBK，优先取无替换字符的结果，不能写死一种。源码检查区分生成文件与受管源码，检查异常转码；仓库用属性文件统一文本 LF，不依赖机器设置，不改写二进制和第三方许可原文。

### 入口、产物和时序

- **TT-10 真实调用与替代驱动要分清（v2.0.0–2.2.0、v2.5.1、v2.5.7）。** 直接起进程测不到 `cmd` 是否等待和抢输入。仅 Debug 的注入能测队列，不等于真实拖放。界面要实例化、走焦点、核对实际动作或显示；合成事件不能代替互动桌面、输入法或 Explorer 验收。
- **TT-11 从菜单到产物分层判定（v2.2.0、v2.3.0、v2.5.0、v2.5.8）。** 规范谓词往返不等于实际调用。压缩和解压分别覆盖 ANSI 及 Unicode 标志下宽谓词为空的调用；共享内存交接另看进度窗、主窗是否出现及最终产物类型。文件夹背景菜单和有选择项也不是同一路径。等目标证据出现或进程退出，并设上限；固定睡眠测到的是机器速度。
- **TT-12 按产品契约认产物（v2.5.2、v2.5.4）。** 共用结构化目录名判据，不按总长度、最新修改时间或简单下划线切分；识别旧名时仍须允许末尾 16 位含下划线。区分探针产物、单包和分卷，既要确认命中目标，也要确认断言实际执行。
- **TT-13 摘要要有独立答案（v2.2.0–2.4.0）。** 对照算法集合的两侧差异，逐种核对独立参考值、十六进制长度和清单格式；分卷还查份数、行数、对应文件和每行摘要。只看到清单存在或只测默认算法，发现不了静默算错。
- **TT-14 基准与长任务不是同一结论（v2.1.0、v2.3.0、v2.5.2、v2.5.4、v2.5.8）。** 基准测真实服务而非复刻逻辑，保留对照，不把缓存和外部进程波动当成性能结论。长任务用可比较的固定负载，证明实际越过目标时长，再查卷序与回读内容；小样本自检不能替代边界覆盖。
- **TT-15 故障必须落在目标阶段（v2.5.4–2.5.5、v2.5.8）。** 协作取消、主进程退出与整树退出不是同一事件；正在写卷与归档落地后的校验是相反的保留判据。用输出写入、临时卷、所有权标记等现场信号定位阶段，不靠固定延时。既查产物和输入，也查日志、状态及锁，区分运行时观察与源码守卫。
- **TT-16 残留消失不能证明是谁清的（v2.5.5）。** 看门狗场景不由测试主动重启产品；要观察自行恢复，并有缺少看门狗时应失败的反向对照。另分正常静默退出、恢复不递归、整树退出退化为下次启动。不把启动恢复的成绩算作看门狗覆盖。

**TT-09 补充（2027-01-01，重定向输出已修正）。** 隔离的文件和管道捕获已验证重定向流使用不带 BOM 的 UTF-8。控制台代码页只适用于仍连接控制台的流。原解码成绩保留，不能替代现行契约验证。模式选择的无窗口程序集检查不能替代桌面验收（TT-10），也不解除原套件的运行限制。

<a id="zh-history"></a>

## 历史决策

以下记录已被替代的测试方法及变更原因，不是现行测试判据、运行授权或验收结论。现行判据见上文“设计局限决策”。

- **TTH-01 从人工边界到分层验证。** v2.1.1 因透明无边框窗口接不到合成鼠标事件，把整段界面交互留给人工验证。v2.5.1、v2.5.7 已能对真实窗口做焦点走查和部分事件探测，不能再概括为“界面都不可自动测”。旧故障对照在锁屏时未能复现，仍不能据此宣称真实桌面已通过。
- **TTH-02 从方法签名到映射形态。** v2.5.6 放弃只匹配特定私有方法声明的架构检查：改可见性、用表达式或字典都能复制同一知识。改为检查不同枚举值、映射表和分支组合；只出现默认值不算复制。
- **TTH-03 从单算法探针到算法目录。** 早期只测默认 SHA256，旧探针还按名依赖兼容类。v2.4.0 移除兼容层并改测实际服务及全部算法，v2.5.1 记录清除旧探针。当前不以当年的算法数量或旧类名界定覆盖。
- **TTH-04 目录名判据随契约更新。** 早期工具按不透明目录名长度寻找产物，v2.5.2 引入可读名称后可能一个也匹配不到，故改用结构化识别。v2.5.4 又明确旧尾记内部可能有下划线，不能简单按分隔符从右拆段。
- **TTH-05 交接与交付各须举证（2026-12-30 已验证更正）。** `heuristic_probe.py` 曾把生命期不重合的两次正常退出判成交接，也可能把相同错误判为双入口一致。现先要求接收方证据和各自独立的预期。`shellproto` 以前允许 GUI 缺失时回退，T5 固定等待、计数并按映像名强杀。现核对请求与进程证据，T1–T4 超时也保留证据而不强杀。套件未解禁。
- **TTH-06 冻结不再写回（2026-12-30 已验证更正）。** `uifreeze_check.py` 曾将 `uifreeze_baseline.json` 写入源码树，或在异常时回落到源码树。无条件依赖 `test_temp` 还曾阻断原始整链。现默认只读，11 份文件的两项检查均已通过；显式隔离补充项不覆盖内置基线。`appearancecheck.py` 不再只看全局去重值。

**盘点与覆盖勘误（2026-12-30 已核源码，保留原记录）。** 新增独立 `cs/taskstatetmp_probe/` 使同名源码候选从 39 增至 40（`cs/build_all.py`）；`run_cs_probes.py` 仍预期 34 个结果项，`run_all_tests.py` 仍列 22 个套件。`behaviorcheck.py` 的 BC23 由建锁后启动改查程序启动期。注明日期的验证范围将专项证据与未验场景分列；以上变更均不授权运行旧调度器。

**TT-16 澄清（2026-12-30，已据 `WatchdogLauncher.TryLaunch` 和 `run_watchdog_independent.py` 验证，保留原记录）。** 退回下次启动指连看门狗也一并失去的情况。中继退出后，结束主进程的存活子树不等于结束整个 Windows 作业（Job）。本检查只强制结束被监视的主进程，未操作**结束进程树**按钮，也未目验任务管理器的**应用**分组。

- **TTH-07 标准日志证据（2026-12-31，旧做法已取代；依据 `LogService.WriteLog` 和 `TaskStateService.CleanupConfirmedResidue`）。** 停用手设门槛、诊断豁免、看门狗专用过滤和匹配恢复完整路径。单个隔离残缺任务在 `Info` 或 `Warning` 档须有同一匿名 `recoveryId` 的两条新增 Issue 警告：`decision` 记原任务状态、锁与标记依据；`outcome` 与目录是否仍在一致。拒绝目标泄漏、旧记录、倒序或错配。未检出只代表观察结果，不证明删除成功。源码判据不解禁历史驱动，也不证明运行覆盖。

- **TTH-08 停用旧测试路径（2026-12-31，依据 WPF DL-43，旧做法已取代）。** 不再有独立 JSON 文件写口、Debug 跳过登记或私有迁移捷径。旧 `portable` 和 `move_probe` 运行用例及上文标为 `BLOCKED_SAFE` 的六个迁移脚本均须另审并授权新驱动。使用全新隔离构建及独占 `TEMP`、`TMP`、`AUTO7Z_DATA_ROOT`。验证公开事务，不直调 `CopyTree`，不伪造锁或凭据。核对放行、拒绝、源与目标实际内容、清源前回滚和清源开始后保留。源码或元数据检查不算运行通过。

- **TTH-09 诊断日志中的路径（2026-12-31，仅取代 TTH-07 的路径限制）。** 为排查无效输入，`WriteLog` 应保留盘符与 UNC 路径、空格、Unicode 和后续文字。核对换行转义，拒绝伪造记录。命令诊断不得回显密码、命令行、7-Zip 原始输出和进程异常正文。`CleanupConfirmedResidue` 的两条警告除核对新 `recoveryId`、顺序、依据和实际处置外，末尾的完整产物目录也必须与实测值一致。不新增专用写口，不改变清理规则。
