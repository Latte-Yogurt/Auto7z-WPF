# Mandatory test lifecycle rules

[English](#english) | [中文](#zh-cn)

## English

> **On this host, the original test, cleanup and system integration entry points are `BLOCKED_SAFE`. Do not run them directly.** Never terminate processes by name, attempt destructive cleanup in a real user environment or run suites or cases in parallel.
>
> These rules set the prerequisites for running entry points in `testtools/`. They do not authorize a run, record a pass or sign off a release.
>
> **Run only approved items for which you can prove isolation and ownership.** If any prerequisite is unmet, record `BLOCKED_SAFE`, the reason and what was not run. Static checks, substitute drivers and historical results must not stand in for a run of the original entry point.

These rules apply to Auto7z 2.6.1. Earlier checks were limited in scope. Read the entry-point restrictions in section 5 first, then use the checklist in section 6. See the [test tool guide](README.md) in this directory for the inventory. Script paths below are relative to `testtools/`.

## 1. Three phases of a test run

**Global cleanup takes place only at the start and end of the entire test run. Run phase 2 serially. Do not perform global cleanup at any point in phase 2.**

“Global” covers only the copy under test, the controlled TEMP root and the `AUTO7Z_DATA_ROOT` data root, all exclusive to this run. It excludes the host, the user’s real `%LOCALAPPDATA%`, the registry, Explorer and other sessions. A cleanup window is not permission to delete. Even leftovers with the same name from the previous run must not be taken over by default.

| Phase | Required actions | Limits |
|---|---|---|
| 1. Clean up and prepare | Verify the approved scope and the copy, acquire the lock, save the original environment, create exclusive roots, and check dependencies and leftovers. | Clean up only verified leftovers approved for removal. If in doubt, preserve them and use a fresh root or stop. |
| 2. Run serially | Prepare, execute, log and finish each case in the approved order. | Touch only the current case’s resources and declared configuration keys. Do not reset the suite root, empty TEMP or undo redirection. |
| 3. Clean up and finish | Even on failure, recheck processes, save evidence, check for leftovers, restore the environment and release the lock. | Handle only resources registered and reverified for this run. If a check fails or is inconclusive, record it and stop the affected operation. |

Preparation, use and teardown of the outer temporary root also require mutual exclusion. Lock records or inherited variables from `test_temp.py` and `run_lock.py` do not prove directory exclusivity or process identity. By default, `run_lock.py` prepares and redirects the temporary root before acquiring the lock. `safe_ops.py` also attempts redirection on import and may ignore exceptions. The caller must enforce mutual exclusion before these steps and throughout the run, verify the environment and restore it.

## 2. Five hooks implementing the three phases

| Hook | Phase | Requirements |
|---|---|---|
| **BeforeAll** | 1 | Set controlled `TEMP`, `TMP` and the suite data root before importing modules that cache paths or starting child processes. Verify where writes actually go. |
| **BeforeEach** | 2 | Create a separate, empty case directory. Supply all prerequisites for the case. Verify ownership of any old resource with the same name before acting; never overwrite or delete it blindly. |
| **Execute** | 2 | Run the case and log resources, processes and raw output. Set timeouts. Never carry results over from the previous case. |
| **AfterEach** | 2 | Clean up only this case’s registered resources and exclusive directory. Verify the outcome. Do not touch shared suite directories or other cases. |
| **AfterAll** | 3 | Finish in `finally` or `__exit__`. Restore previous environment variable values; remove only variables that were originally unset. Report cleanup and restoration outcomes separately. |

## 3. Four additional principles

### Principle 1: No implicit dependencies between tests

Each case must run independently, without relying on another case having run first or left data behind. New suites must provide `--only <case>` or an equivalent case selector. Existing entry points must state what can be selected. Do not claim individual cases can run alone if only suites can be selected.

`select_cases()` in `test_lifecycle.py` selects cases, unlike the suite filter in section 5. With no filter or a final empty string (such as `--only=`), it returns all cases. A nonempty value containing only commas or whitespace yields an empty list. Check the actual selection against the approved scope before running anything.

### Principle 2: Every test resource must have a known owner

Each case or suite name must be a single safe path component. Reject absolute paths, parent traversal and path separators. The following is a logical layout for suite data, not a list of items both modules create. Choose just one initializer per suite root: `test_env.py` writes a suite marker in an empty root; `Lifecycle` creates `Auto7z` and `cases` but does not write that marker.

```text
<controlled TEMP>\Auto7zTest_data\<suite>\    ← AUTO7Z_DATA_ROOT
    .auto7z-test-suite                       ← suite marker written by test_env in an empty root
    Auto7z\                                  ← normal-mode product data shared within the suite
    cases\<case>\                            ← exclusive to this case
```

- **Paths:** Register resources through `Lifecycle.own()` or an equivalent ledger. Before each deletion, verify the entry, the exclusive root, the resolved path boundaries, the ancestors and the target tree. Both recursive and single-file deletion must pass an allowlist check. Reject out-of-bounds targets, links, reparse points, source files and anything that cannot be inspected in full. Never sweep by name pattern or use unbounded `rmtree`.
- **Configuration:** A case may write only its declared keys. Other shared keys are read-only. Verify that portable mode has not bypassed redirection. The normal-mode environment variable cannot prove that all writes are isolated.
- **Processes:** When using `Lifecycle`, register the process object with `track_process(proc)`. Every entry point must also record the launch relationship, PID, and OS-reported image path and creation time. Prove that this run started the process and that the image belongs to its exclusive copy. Recheck before termination. If identity differs or cannot be read, stop and preserve evidence. Never use `taskkill /IM`, terminate globally by name, or rely on a PID, file existence or a lock file alone for teardown.

### Principle 3: Cleanup must be idempotent

`after_each()` and `after_all()` must be safe to call repeatedly. You may skip a resource confirmed absent. Access denial, enumeration failure and unknown state do not mean absence. Even after an assertion failure or timeout, attempt safe teardown, preserve the original error and report cleanup failures separately. Catching a cleanup exception does not make cleanup successful.

### Principle 4: Every run must be auditable

- List the approved items, expected result counts and selection criteria first. The default is “not executed”, not “skipped”. Record a skip only with an explicit rule and reason. List safety blocks separately; they never count as passes. Unexplained omissions from the plan, empty results and incorrect totals are failures.
- For each item record the entry point, configuration, version of the copy, arguments, start and end times, exit code, raw stdout and stderr, report path, timeout status and cleanup status. Store original evidence in a controlled directory outside the cleanup scope. Restrict access and redact sensitive details before sharing.
- Reconcile every result against the execution ledger. Verify that the invocation in question produced each report. Do not rely on `status`, the last line or the exit code alone. When adding or removing checks, update the relevant `EXPECTED` count and verdict rules together.
- Perform approved mutation tests on the checkers: an injected violation must fail and the restored version must pass. If the check depends on a binary under test, rebuild it in an isolated copy and verify the version actually loaded.

## 4. Serial and parallel execution

**Do not run suites or cases in parallel at this stage.** Single-instance mutexes, fixed paths, configuration keys and cleanup windows can all cause contention. False failures such as lost focus can still occur with separate data roots.

You may request separate approval for parallel verification only after proving all four conditions: an independent data root per suite, independent configuration per case, no contention for resources such as mutexes and ports, and no overlap in run-level preparation and teardown. Redirection alone never lifts the serial-only restriction.

## 5. Implementation and current restrictions

Sections 1–4 set mandatory conditions. The source behavior described below does not establish compliance by existing entry points or individual cases.

### Original entry points remain `BLOCKED_SAFE`

The table explains why the blocks remain in place. It is not a set of instructions. If only an isolated substitute is approved, do not switch to the original entry point or record the substitute result as a pass for the original suite. None of `--only`, `--no-build`, `--no-clean` or `--keep-temp` grants permission to run.

| Original entry point | Why it remains blocked |
|---|---|
| `run_all_tests.py` | Can build and copy project artifacts. Default teardown still terminates processes by image name. Filtering suites does not remove the teardown risk. The handoff between the test and cleanup locks takes separate steps and does not prove continuous exclusive access. |
| `run_regress.py`, `regress.py` | The regression chain includes name-based termination and an unregistration path that may access the registry and trigger UAC. |
| `run_system_test.py` | Includes name-based termination, direct deletion and paths that automatically build or copy dependencies. |
| `run_cs_probes.py` | Launches real probes. Improvements to report evaluation and cleanup do not prove control over all child processes, artifacts and side effects. |
| `legacy_suites.py`, `combo_matrix_test.py`, `huge_file_test.py` | Can still terminate processes by image name, for example before retrying a failed legacy run. Strict configuration restoration does not remove this risk. |

Never take over old directories by forcing a reset or applying a migration in `test_temp.py`, or by confirming cleanup in `clean_test_artifacts.py`. Never try destructive cleanup in a real user environment. Real GUI interaction, Shell registration, UAC, forced termination and full suites through the original entry points are outside the scope of this verification.

### Isolation and cleanup: what each module does and does not guarantee

1. **Data roots:** `test_env.py` requires an absolute TEMP path, a fixed directory layout and a single-component suite name. Its `_assert_safe` checks ancestors, the resolved location and the target tree. Symbolic links, reparse points and enumeration errors reported by `os.walk` block deletion. Given an explicit suite, `child_env` prepares its root without resetting it and overrides the data root in the environment copy. If the suite is omitted, it preserves the setting from the supplied environment or the parent. Verify the value each child actually receives.

2. **Existing directories:** `isolate_data_root` resets by default and sets `AUTO7Z_DATA_ROOT` in the current process. It does not restore the old value. Resetting a nonempty root requires a `.auto7z-test-suite` file whose contents match the suite name. Otherwise the reset is refused. The owner should verify and preserve unmarked, nonempty directories from older versions. Use a fresh, exclusive TEMP instead. Never add a marker automatically, take over the directory or clear it. A marker is not a lock, and disabling reset does not prove ownership. The non-reset path can reuse a nonempty root without checking the marker.

3. **Configuration protection:** `config_guard.py` requires a valid isolated data root and does not fall back to the user’s `%LOCALAPPDATA%`. It checks that the executable is a regular file and binds and rechecks the identities of the data root, the executable’s parent directory and the file. The copy’s origin and exclusive use still require separate proof. It calls `lstat` on `.config` itself beside the executable. Only `FileNotFoundError` means absence. If the path exists, even as an empty directory, or its status is uncertain, preparation is refused. Portable data is not cleared automatically.

4. **Call compatibility:** `config_guard.py` blocks `--clear` and `--purge-portable` and returns 2. Some regression and system test help still mentions deleting portable data. Do not act on it. After taking a strict snapshot and entering the test, `combo_matrix_test.py` and `huge_file_test.py` both call `guard.restore(state, strict=True)` in `finally`. The strict path checks the snapshot, registered writer processes and current configuration before conditionally restoring the original bytes or removing a normal-mode configuration created by this run. It can refuse or fail. Verify restoration separately.

5. **Lifecycle orchestration:** New suites and substitute drivers should use the `Lifecycle` hooks in `test_lifecycle.py`. They must first supply equivalent safety checks. After checking the listed dependencies, `before_all()` uses exclusive creation for a new suite root. Successful creation is not a continuing lock. The hook refuses to take over the same root if already configured. It neither deletes nor reuses existing roots, even empty ones. Do not layer it over an already prepared data root.

6. **Case paths:** The separate `_assert_safe` in `Lifecycle` checks only the resolved location relative to TEMP and the `Auto7zTest_data` path component. It does not inherit all the checks in `test_env.py`. `before_each()` does not validate a case name as a safe single component. It can recursively delete an existing directory of the same name and ignore deletion errors. `own()` only records paths. `after_each()` can recursively delete a registered directory based on a path component or directly `unlink()` a registered file, then clean up the case directory. The caller must verify paths before preparation, registration and deletion.

7. **Deletion helpers:** By default, `safe_ops.py` checks resolved paths, controlled roots and a marker string. Only directories are scanned for source file extensions, and the scan may ignore `OSError`. `safe_rmtree()` can report incomplete deletion only in its return text. A normal return does not prove that all safety checks passed or that cleanup finished.

8. **Processes:** `track_process` only records objects. It does not verify identity. When handling processes, `after_all()` starts by calling `poll()` on registered objects, even if case cleanup failed. If a failure has been sealed (recorded without retrying the failed action), or the test body raised an exception and a live process is observed, it issues no further termination requests. Other paths may call `terminate()` and then `kill()` if the wait times out. Do not enter those paths without rechecking identity.

9. **Run teardown:** Unless a failure has been sealed, case teardown is attempted first. Processes are then observed and handled. The suite root is handled only if no failure has been sealed by then. Before deleting the root, the code also checks the recorded installation path and directory identity. It does not replay a failed action once the failure is sealed. On context manager exit, any nonempty `AUTO7Z_TEST_KEEP` value (for example `AUTO7Z_TEST_KEEP=1`, or even a value of `0`) requests retention of the suite root. A direct `after_all()` call defaults to `keep=False`. Keeping the root does not guarantee retention of case directories, reports or processes.

10. **Environment rollback and restoration:** Before setting `AUTO7Z_DATA_ROOT`, `Lifecycle` saves its previous value or records that it was unset. If startup fails during installation, it attempts rollback and leaves the files in place. `after_all()` attempts restoration in its outer `finally`. It restores the previous value only if the current value still matches what this run installed, removing the variable only if it was originally unset. If another writer changed or removed it, the external state is preserved and a conflict is reported. Equal values cannot rule out an intervening change and reversal. A conflict may not be detected until after the suite root has been handled. The outer caller must still ensure exclusivity, check restoration, handle other environment variables and preserve evidence.

### Scheduling and verdicts: counts are not passes

| Entry point | Current source behavior and limits |
|---|---|
| `run_all_tests.py` | Registers 22 suites. `--only` selects suites, not cases. When repeated, each group is validated and the last group takes effect. An explicitly empty selection or any unknown name, even among valid names, returns 2 before locking. Zero scheduled results also returns 2. A missing script is marked `SKIP`. A nonzero exit from `run_bench.py` is marked `WARN`, not a blocking failure. Neither is a pass. |
| `run_regress.py` / `run_system_test.py` | The `EXPECTED` counts are 61 (29 regular + 32 specialized) and 20 result items, respectively. The regression check `t_no_ghost` distinguishes a missing registry key or value from an access failure. Permission errors and other access failures count as failures. |
| `run_cs_probes.py` | `EXPECTED = 34` includes `bench`: performance numbers are for reference, but a nonzero exit is a failure. Depending on the probe, the runner checks the exit code, structured output or a report in a separate directory. Teardown uses `finally`. For example, exit code 0 from `dataprobe` cannot mask a nonzero `InvokeCommand` HRESULT. Verdicts still depend on specific text formats and do not verify the full protocol or UI. |
| `cs/build_all.py` | Identifies build candidates by directory and matching source filename. The historical count was 39; with `taskstatetmp_probe` there are now 40. The 34 scheduled items and 22 suites are unchanged. Directory counts, existing executables on disk, scheduled result items and actual invocations are not interchangeable. |

The `run_cs_probes.py` summary checks failures and the execution ledger before counting skips. Even if a missing probe or dependency is initially marked “skipped”, it counts as not executed and as a failure if the invocation count for that name did not increase. Where applicable, Release branches look for `RELEASE_NO_TEST_HOOK`; exit code 3 alone is not a reason to skip. The ledger also records timeouts and launch errors, so a ledger entry is not proof that the probe ran successfully.

**Dedicated probe outside the main schedule:** `cs/cancel_feedback/cancel_feedback.cs` is not among the 34 items. It checks that the executable exists and the specified directory is empty, points `AUTO7Z_DATA_ROOT` to `data` under that directory, and counts occurrences of “已取消” (“Cancelled”) in captured text. These checks prove neither exclusive access nor correct behavior on all cancellation paths. A separate run still requires prior approval, verification of the isolated copy and ownership of the empty directory, and process registration and rechecking.

## 6. Compliance checklist

L1 in `lifecyclecheck.py` looks for `testtools/md/TEST_LIFECYCLE.md` first and falls back to the old location beside the script. If neither exists, it fails with exit code 1. If it finds the document, it only matches keywords. It does not verify compliance.

L2 looks for lifecycle or redirection signals in a limited set of entry points. It does not cover the main runner, `run_all_tests.py`. For `test_lifecycle.py`, L3 uses the abstract syntax tree (AST) to check phases, environment operations and some deletion target expressions. For other top-level Python scripts it uses limited pattern matching. It cannot establish actual path ownership. L4 focuses on bare `rmtree` calls. A nearby guard signal or an import in the file can suffice. It does not check single-file `unlink` calls.

L5 statically checks the AST structure for environment installation, startup rollback, ownership comparisons, teardown order and restoration branches. L6 only looks for the text `track_process`. A selector provided by a shared helper can suffice for L7. **Passing static checks is not safety certification.** Review each entry point and check the runtime evidence.

- [ ] Explicit approval is in place. No unresolved blocks apply to the entry point or call chain. Substitute verification has its own record.
- [ ] Ownership of the copy, controlled TEMP/TMP, suite root and case directories is proven. The lock is held, execution is serial and actual configuration paths are verified.
- [ ] The five hooks have separate responsibilities. There is no mid-run global cleanup. Cases can be prepared and selected independently, and the actual selection granularity is recorded.
- [ ] Before every deletion, the allowlist and path boundaries are rechecked. Processes are registered and rechecked against PID, actual image path, creation time and launch relationship to this run. Processes are never terminated by name.
- [ ] Failure paths also use safe teardown. Cleanup is idempotent. Leftovers are recorded and environment restoration is verified.
- [ ] The default is not executed. Each item is checked against expected counts, actual invocations, raw logs and reports. Skips, blocks, failures and unverified scope are listed separately.
- [ ] Checkers have positive, negative and mutation evidence. Where binaries are involved, the rebuild and the versions actually loaded are verified.

## 7. Past incidents, not evidence of current test runs

| Historical observation | What to verify |
|---|---|
| Parallel runs overwrote each other’s configuration and `taborder` lost focus. | Serial execution, mutual exclusion and data isolation. |
| A cleanup sweep deleted product data, a leftover GUI locked a directory, and portable configuration interfered with the next run. | Ownership records, process rechecks, configuration redirection and restoration. |
| A case failed on its own and passed only with the whole suite. | Each case supplies its own prerequisites. |
| A tool was never wired in, or a probe reused the previous exit code yet appeared to pass. | Reconcile each item with the execution ledger, not just the result field. |
| A load failure was reported as a skip, checks missed violations, or cleanup crashed after a case finished. | Explicit skip rules, count assertions and separate cleanup results. |
| Verification still used the old binary after a mutation. | Rebuild and check what was actually loaded. |

## 8. Change history

| Date | Change |
|---|---|
| 2026-11-22 | Initial version. Established the five hooks, three principles, serial execution by default and implementation requirements for `Lifecycle`. |
| 2026-11-23 | Added the fourth principle: default to not executed and reconcile the summary item by item to catch tools left out or results reused from a previous item. |
| 2026-11-29 | Added `test_temp.py`, `clean_test_artifacts.py` and `run_lock.py` for the controlled temporary root, teardown and mutual exclusion. This does not make every entry point compliant automatically. |
| 2026-12-27 | Limited run-level cleanup and required process identity rechecks. The cancellation feedback probe is outside the main schedule. The historical R2 failure and subsequent targeted pass are recorded separately; the original result was not rewritten. |
| 2026-12-27 | Added a note: registering an object does not verify identity. Static checks, read-only reviews and file existence checks cannot replace runtime proof. |
| 2026-12-28 | Aligned document location, scope of tool safeguards, restrictions on migrating old directories, schedule counts and verdict requirements. Clarified that original entry points remain blocked. |
| 2026-12-30 | Inventory correction only: the new standalone regression probe `testtools/cs/taskstatetmp_probe/` brings the candidate count from 39 to 40. No change to L1–L7 or the schedule. |

## zh-CN

### 测试生命周期硬性规范

> **当前宿主：原始测试、清理和系统集成入口均为 `BLOCKED_SAFE`，禁止直接运行。** 不得按名终止进程、在真实用户环境尝试破坏性清理或并行运行套件和用例。
>
> 本文规定 `testtools/` 入口获准运行的必要条件，不是运行许可、通过记录或发布签核。
>
> **只运行已批准且能证明隔离与归属的项目。** 任一条件不满足，记录 `BLOCKED_SAFE`、原因与未执行范围；不得以静态检查、替代驱动或历史成绩代替原入口实测。

本规范适用于 Auto7z 2.6.1。既往验证只覆盖部分场景。先查第五节的入口限制，再按第六节核对。工具清单见同目录的[测试工具说明](README.md)。下文脚本路径相对 `testtools/`。

## 一、三个阶段（主框架）

**全局环境清理只发生在整轮测试的开始与结束。阶段二串行执行，中途不清理全局环境。**

“全局”仅指本轮独占的被测副本、受控 TEMP 根和 `AUTO7Z_DATA_ROOT` 数据根，不包括宿主机、用户真实 `%LOCALAPPDATA%`、注册表、Explorer 或其他会话。清理窗口不是删除授权，连上轮同名遗留也不得默认接管。

| 阶段 | 必做事项 | 边界 |
|---|---|---|
| 一、清理并准备 | 核对批准范围和副本，取得互斥锁，保存原环境，建立独占根，检查依赖及上轮遗留 | 仅清理已核实且获准处置的遗留；不能确认时保留现场、换新根或停止 |
| 二、串行测试 | 按批准顺序逐例准备、执行、登记、收尾 | 只动本用例的资源和声明的配置键；不重置套件根，不清空 TEMP，不撤销环境改道 |
| 三、清理并结束 | 即使失败也进入收尾：复核进程、保存证据、核查残留、恢复环境、释放锁 | 仅处理已登记且复核通过的本轮资源；失败或无法判断时记录并停止相应操作 |

外层临时根的准备、运行与收尾也必须互斥。`test_temp.py`、`run_lock.py` 的锁记录或继承变量不能证明目录独占或进程身份。`run_lock.py` 默认在取锁前就准备并改道临时根；`safe_ops.py` 在导入时也会尝试改道，异常可能被忽略。调用方须在更外层保证互斥，核对并恢复环境。

## 二、五个实现阶段（三阶段的落地细节）

| 钩子 | 阶段 | 操作约束 |
|---|---|---|
| **BeforeAll** | 一 | 先设受控 `TEMP`、`TMP` 和套件数据根，再导入会缓存路径的模块、启动子进程。核对实际写入位置。 |
| **BeforeEach** | 二 | 建立独立空用例目录，自备全部前置数据。同名旧资源先核实归属，不得直接覆盖或删除。 |
| **Execute** | 二 | 执行本例，登记资源、进程与原始输出；设置超时，不把上例的结果带入本例。 |
| **AfterEach** | 二 | 只清理本例登记的资源与独占用例目录，核查结果。不碰套件共享目录或其他用例。 |
| **AfterAll** | 三 | 在 `finally` 或 `__exit__` 中收尾；恢复原来的环境变量值，原先不存在的才移除。单列清理和恢复结果。 |

## 三、四条附加原则

### 原则一：测试之间不得存在隐式依赖

每个用例都必须能独立运行，不能以其他用例先执行或留下数据为前提。新套件须提供 `--only <case>` 或等价的用例选择机制。已有入口必须说明选择粒度；只能选套件时，不得宣称可逐例单跑。

`test_lifecycle.py` 的 `select_cases()` 选择用例，与第五节的套件筛选不同。未指定筛选条件或最终取到空字符串（如 `--only=`）时，它返回全部用例；非空值若仅含逗号或空白则返回空列表。必须在执行前核对实际选择与批准范围。

### 原则二：测试资源必须有明确归属

套件数据布局如下。用例名与套件名都须是安全单段，不接受绝对路径、父级跳转或路径分隔符。这是逻辑布局，不是两个模块都会创建的清单。每个套件根只选一个准备者：`test_env.py` 为空根写套件标记；`Lifecycle` 新建 `Auto7z` 和 `cases`，不写该标记。

```text
<受控 TEMP>\Auto7zTest_data\<suite>\    ← AUTO7Z_DATA_ROOT
    .auto7z-test-suite                 ← test_env 为空根写入的套件标记
    Auto7z\                            ← 普通模式产品数据，套件内共享
    cases\<case>\                      ← 本用例独占
```

- **路径**：通过 `Lifecycle.own()` 或等价台账登记资源。删除前逐项核对登记、独占根、解析后的路径边界、祖先和目标树；递归删除与单文件删除都必须过白名单闸门。拒绝越界、链接、重解析点、源码类文件及无法完整检查的目标。不得按名称模式扫删，禁止无边界 `rmtree`。
- **配置**：用例只写自己声明的键，其他共享键只读。必须核实便携模式没有绕过改道。普通模式的环境变量不能证明所有写入都已隔离。
- **进程**：使用 `Lifecycle` 时须以 `track_process(proc)` 登记对象。所有入口还须记录启动关系、PID、操作系统报告的实际映像路径与创建时间，证明由本轮启动且映像属于本轮独占副本。结束前再次核对，身份不符或无法读取即停止操作并留证。禁止 `taskkill /IM`、按名全局终止或仅凭 PID、文件存在、锁文件收尾。

### 原则三：清理操作必须幂等

`after_each()` 和 `after_all()` 必须可安全重复调用。已确认不存在的资源可跳过；访问被拒、枚举失败或状态未知不能当作不存在。断言失败或超时也必须尝试安全收尾，保留原始错误并另报清理失败；不能因清理异常被捕获就判为成功。

### 原则四：每次执行都必须可核对

- 先列出批准项、预期结果数与选择条件。结果默认是「未执行」而非「跳过」；只有显式规则和理由才能记跳过。安全阻断另列，不能计入通过；计划内无故漏跑、空结果、总数不符均判失败。
- 每项记录入口、配置与副本版本、参数、起止时间、退出码、原始标准输出和错误输出、报告路径、超时及清理状态。原始证据存放在清理范围外的受控目录；限制访问，分享时脱敏。
- 用执行台账逐项对照结果，核实每份报告确由当次调用生成。不能只看 `status`、末行或退出码。新增或删除检查时同步更新相应的 `EXPECTED` 和判定规则。
- 对检查器做经批准的变异验证：注入违规应失败，恢复后应通过。依赖被测二进制时须在隔离副本中重新构建并核对实际加载的版本。

## 四、串行与并行的判据

当前阶段**禁止并行执行套件或用例**。单实例互斥体、固定路径、配置键和清理窗口都可能发生竞争；即使数据根分开，也可能出现焦点丢失等假失败。

只有每套件独立数据根、每用例独立配置、互斥体与端口等资源互不争用、整轮准备与收尾互不重叠四项都已证明，才可另行申请并行验证。不得凭单项改道自行解除串行限制。

## 五、实现方式与当前准入边界

前四节规定必须满足的条件。下列源码现状不代表现有入口或每个用例都已符合规范。

### 原入口仍为 `BLOCKED_SAFE`

下表列出阻断理由，不是运行步骤。只批准隔离替代验证时，不得转跑原入口或把替代结果记成原套件通过。`--only`、`--no-build`、`--no-clean`、`--keep-temp` 都不是运行许可。

| 原入口 | 仍需阻断的原因 |
|---|---|
| `run_all_tests.py` | 可构建、复制项目产物；默认收尾仍按映像名终止进程。筛选套件不消除收尾风险。测试锁与清理锁分步交接，不能据此认定全程独占。 |
| `run_regress.py`、`regress.py` | 回归链包含按名终止进程及可能触发注册表操作、UAC 的注销路径。 |
| `run_system_test.py` | 存在按名终止、直接删除以及自动构建或复制依赖的路径。 |
| `run_cs_probes.py` | 会调起真实探针，报告判定与清理改进不能证明所有子进程、产物和副作用受控。 |
| `legacy_suites.py`、`combo_matrix_test.py`、`huge_file_test.py` | 仍有按映像名终止进程的路径，包括历史套件的失败重试；严格配置恢复也不能消除这类风险。 |

`test_temp.py` 的强制重置和实际移动旧目录的迁移、`clean_test_artifacts.py` 的确认清理也不得用来接管旧目录。不得在真实用户环境尝试破坏性清理。真实 GUI、Shell 注册、UAC、强杀和原入口完整套件不在此次验证范围。

### 隔离与清理：按模块区分保证范围

1. **数据根**：`test_env.py` 要求绝对 TEMP、固定层级和单段套件名。其 `_assert_safe` 检查祖先、解析位置和目标树；符号链接、重解析点、`os.walk` 枚举报错等都会阻止删除。`child_env` 显式指定套件时按非重置方式准备根并覆盖环境副本中的数据根；省略套件时保留传入环境或父环境中的设置。须逐个核对子进程实际收到的值。

2. **旧目录**：`isolate_data_root` 默认重置，并设置当前进程的 `AUTO7Z_DATA_ROOT`，不负责恢复旧值。非空根须有内容匹配套件名的 `.auto7z-test-suite`，否则拒绝重置。旧版非空无标记目录应由所有者核实并保全，改用新独占 TEMP；不得自动补标、接管或清除。标记不是独占锁，关闭重置也不证明归属。非重置路径可沿用非空根而不验证该标记。

3. **配置保护**：`config_guard.py` 要求有效的隔离数据根，不回退到用户 `%LOCALAPPDATA%`。它检查 exe 为普通文件，绑定并复核数据根、exe 父目录和文件身份；副本来源和独占性仍须另证。对 exe 旁的 `.config` 本体执行 `lstat`，只有 `FileNotFoundError` 才按不存在处理。存在（包括空目录）或无法判定时拒绝准备，不自动清除便携数据。

4. **调用兼容**：`config_guard.py` 的 `--clear`、`--purge-portable` 已阻断，返回 2。部分回归、系统入口帮助仍提及删除便携数据，不能据此操作。`combo_matrix_test.py`、`huge_file_test.py` 在取得严格快照并进入测试后，均在 `finally` 中调用 `guard.restore(state, strict=True)`。严格路径先核实快照、已登记写入进程的状态和当前配置，再按条件写回原字节或移除本轮新建的普通配置。可能拒绝或报错，必须另查恢复结果。

5. **生命周期编排**：新套件和替代驱动应优先按 `test_lifecycle.py` 的 `Lifecycle` 钩子组织，必须先补足等价安全闸门。`before_all()` 检查所列依赖后以独占创建方式新建套件根，创建成功不等于持续持锁；拒绝接管已配置的同一根，也不删除或复用现存根，即使目录为空。不得直接叠加在已准备好的数据根上。

6. **用例路径**：`Lifecycle` 自有的 `_assert_safe` 只查解析路径相对 TEMP 的位置和 `Auto7zTest_data` 路径段，不继承 `test_env.py` 的完整检查。`before_each()` 没有验证用例名是安全单段，可能直接递归删除同名目录并忽略删除错误。`own()` 只登记；`after_each()` 可按路径段判断递归删除登记的目录，或直接 `unlink()` 登记的文件，再清理用例目录。调用方必须在准备、登记和删除前自行核验。

7. **删除辅助函数**：`safe_ops.py` 默认检查解析后的路径、受控根和标记串，但源码类扩展名扫描只针对目录，扫描中的 `OSError` 可能被忽略。`safe_rmtree()` 可能只用返回文本报告未删净。调用成功返回不等于通过全部安全检查或已清理干净。

8. **进程**：`track_process` 只登记对象，不核实身份。`after_all()` 处理进程时先对登记对象调用 `poll()`；即使用例清理失败也尝试观察。若已封存失败（记录错误，不重试失败动作），或测试正文抛出异常且观察到存活进程时，不再发出终止动作。其他路径仍可能调用 `terminate()`，等待超时后调用 `kill()`。未经身份复核不得进入这类路径。

9. **整轮收尾**：未封存时先尝试用例收尾，再观察和处理进程；只有仍未封存才处理套件根。删除根前还核对安装时记录的路径和目录身份。封存后不重放失败动作。上下文退出时，`AUTO7Z_TEST_KEEP` 的任意非空值（例如 `AUTO7Z_TEST_KEEP=1`，甚至值为 `0` 时）都请求保留套件根；直接调用 `after_all()` 则默认 `keep=False`。保留根不保证保留用例目录、报告或进程。

10. **环境回退与恢复**：`Lifecycle` 安装 `AUTO7Z_DATA_ROOT` 前保存原值或未设置状态。启动安装阶段失败时尝试回退并保留现场；`after_all()` 在外层 `finally` 中尝试恢复。只有当前值仍等于本轮写入值时才恢复，原先不存在的才移除；外部改写或删除时保留外部状态并报告冲突。同值不能排除中途改写后又改回，且冲突可能在处理套件根之后才发现。外层仍须确保独占、复核恢复、处理其他环境变量并留证。

### 调度与判定：数量不是通过数

| 入口 | 当前源码口径与限制 |
|---|---|
| `run_all_tests.py` | 注册 22 个套件。`--only` 选的是套件，不是用例；重复指定时逐组校验，最后一组生效。显式空集合、未知名或混有未知名在加锁前返回 2，调度零结果也返回 2。缺脚本记 `SKIP`；`run_bench.py` 非零退出记 `WARN`，不计作阻断性失败。两者都不等于通过。 |
| `run_regress.py` / `run_system_test.py` | `EXPECTED` 分别为 61（29 项常规 + 32 项专项）/ 20 个结果项。回归的 `t_no_ghost` 区分注册表键或值不存在与访问失败，权限或其他访问异常记失败。 |
| `run_cs_probes.py` | `EXPECTED = 34`，含 `bench`：性能值只供参考，但非零退出记失败。按探针核对退出码、结构化输出或独立目录中的报告，收尾有 `finally`。例如 `dataprobe` 不能以退出码 0 掩盖非零 `InvokeCommand` HRESULT。判定仍依赖具体文本格式，不是完整协议或界面验证。 |
| `cs/build_all.py` | 按目录及同名源码识别构建候选，历史为 39 个目录；新增 `taskstatetmp_probe` 后为 40 个。34 个调度结果项和 22 个套件不变。目录数、磁盘已有 exe 数、调度结果项和实际执行次数不可互换。 |

`run_cs_probes.py` 的汇总先查失败和执行台账，再计跳过。缺少探针或依赖时，即使先标为“跳过”，若同名调用次数未增加，仍按未执行计入失败。适用的 Release 分支看 `RELEASE_NO_TEST_HOOK` 标记，不能只凭退出码 3 判跳过。台账也登记超时和启动错误，不能据此认定探针已成功运行。

**未接入总调度的专用探针**：`cs/cancel_feedback/cancel_feedback.cs` 不在上述 34 项内。它检查 exe 存在和指定目录为空，将 `AUTO7Z_DATA_ROOT` 指向该目录下的 `data`，按捕获文本统计“已取消”。这些检查不能证明目录独占，也不能证明所有取消路径都正确。单独运行仍须先获批、核验隔离副本和空目录归属、登记并复核进程。

## 六、违规检查清单

`lifecyclecheck.py` 的 L1 优先读取 `testtools/md/TEST_LIFECYCLE.md`，兼容旧版脚本同级文档。两处均缺失时失败并返回 1。找到文档后仅匹配关键字，不验证条款是否落实。

L2 只在有限入口内查找生命周期或改道信号，不覆盖总调度 `run_all_tests.py`。L3 对 `test_lifecycle.py` 用抽象语法树（AST）检查阶段、环境操作和部分删除目标表达式，对其他顶层 Python 脚本用有限模式匹配；不证明实际路径归属。L4 主要查裸 `rmtree`，可因附近的守卫信号或文件内的导入而放行，不核验单文件 `unlink`。

L5 静态检查环境安装、启动回退、归属比较、收尾顺序与恢复分支的 AST 结构。L6 只查 `track_process` 字样；L7 可因公共辅助函数提供选择接口而通过。**静态通过不是安全认证**，必须逐入口审查并核对运行证据。

- [ ] 已获明确批准；入口及调用链无未解除的阻断项，替代验证单独列账。
- [ ] 副本、受控 TEMP/TMP、套件根、用例目录均可证明归属，持锁且串行；已核实实际配置路径。
- [ ] 五个钩子职责分离，中途无全局清理；用例能独立准备和选择，选择粒度如实记录。
- [ ] 每次删除前复核白名单及路径边界；进程登记并复核 PID、实际映像路径、创建时间和本轮启动关系，绝不按名终止。
- [ ] 失败路径同样安全收尾，清理幂等；记录残留并核对环境恢复结果。
- [ ] 默认未执行，逐项对照预期数量、真实调用、原始日志与报告；跳过、阻断、失败及未验证范围分列。
- [ ] 检查器有正反例及变异证据；涉及二进制时已核实重新构建及加载版本。

## 七、历史事故对照（不作当前实测证据）

| 历史现象 | 应核对的要求 |
|---|---|
| 并行运行导致配置互相覆盖、`taborder` 焦点丢失 | 串行、互斥与数据隔离 |
| 扫删误伤产品数据；残留 GUI 锁住目录；便携配置干扰下一轮 | 归属登记、进程复核、配置改道和恢复 |
| 单跑失败、整套才过 | 用例自行准备前置条件 |
| 工具没有接入，或探针沿用上一项退出码却显示通过 | 执行台账逐项对账，不能只看结果字段 |
| 加载失败被报成跳过；检查漏报；用例完成后清理崩溃 | 显式跳过规则、数量断言、清理结果单列 |
| 变异后仍在验证旧二进制 | 重建并核查实际加载对象 |

## 八、变更记录

| 日期 | 变更 |
|---|---|
| 2026-11-22 | 初版。确立五个钩子、三条原则、串行默认和 `Lifecycle` 实现要求。 |
| 2026-11-23 | 新增第四条原则：默认未执行、汇总逐项对账，防止工具未接入或复用前一项结果。 |
| 2026-11-29 | 新增 `test_temp.py`、`clean_test_artifacts.py`、`run_lock.py`，用于受控临时根、收尾和互斥；不代表各入口自动合规。 |
| 2026-12-27 | 限定整轮清理边界和进程身份复核。取消反馈探针未接入总调度；历史 R2 的失败与后续定向通过分账，不回填原结果。 |
| 2026-12-27 | 补记：登记对象不是身份核验；静态检查、只读复核和文件存在检查均不能替代动态证明。 |
| 2026-12-28 | 对齐文档位置、工具保护范围、旧目录迁移限制、调度计数与判定要求；明确原入口仍受阻断。 |
| 2026-12-30 | 仅勘误盘点数：新增独立回归探针 `testtools/cs/taskstatetmp_probe/`，候选目录从 39 增至 40。L1–L7 和调度不变。 |
