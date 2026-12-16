# Auto7z 测试工具

只做测试，不改产品代码。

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

**最重要的一条**：全局环境清理只发生在整轮的**开始**与**结束**；
阶段二内部只允许管理测试自身拥有的资源，不允许清理环境。

以下行为一律视为回归，回归套件的「测试生命周期规范」项会自动拦住：

- 在用例内部清理全局环境（`rmtree` 整个临时根、清 `AUTO7Z_DATA_ROOT`）
- 用裸 `shutil.rmtree` 而不走 `safe_ops.safe_rmtree` 或等价窄校验
- 拉起的子进程不登记（`Lifecycle.track_process`）
- 用例之间有隐式依赖（单独跑必失败）
- `AfterAll` 不恢复环境变量
- 引入并行执行（四条隔离前提未全部满足前）

自查命令：

```powershell
python lifecyclecheck.py "<项目根>"     # L1–L7 全部符合才合格
python test_lifecycle.py                # 基础设施自检
```

理由与细则见 `TEST_LIFECYCLE.md`。

### 检查器必须能抓到自己的违规

新增或修改任何检查器之后，**必须做一次变异测试**：故意制造一处已知违规，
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

仓库里**没有** `mutation_suite.py`（截至 2026-11-29 全仓检索 0 命中），
也没有配套的 12 项注入定义。现存的是通用夹具 `mutation_runner.py`：

```powershell
python mutation_runner.py --patch <patch.json>
```

它只做「按 patch.json 描述的 find/replace 改一个文件 → 构建 → 跑指定检查器」，
**本身不含任何预置变异**，仓库里也**没有**现成的 `patch.json`（截至 2026-12-14 全仓检索 0 命中）——
需要变异时得自己写一份。`mutation_runner.py` 只接受**单个对象**格式，直接喂列表会 AttributeError。想追加变异就照 `mutation_runner.py` docstring 的格式写：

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

判据是三件事同时成立才算变异有效：变异确实改了文件、构建**成功**、
各检查器结果与 `expect` 一致。构建失败一律判该次变异无效 ——
这是夹具刻意设计的，防止拿上一轮的旧二进制跑出假绿灯。

**注意**：`mutation_runner.py` 会**临时修改产品源码**（改完自动还原），
所以不进日常回归，属于「发布前 / 大改后」的检查。跑之前先备份源码树。

### 做变异测试时的三个前提（都踩过）

1. **先弄清这个检查器管什么。**
   `configkeycheck` 管的是「`_keys`/`Save`/`ApplyValues` 三处是否漂移」，
   不是「键有没有对应属性」。三处一起加键，它照样报一致 ——
   必须**只改一处**才落在它管辖范围内。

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
3. **变异测试总表** —— 抓「判据本身不对」，前两层都抓不到

> **「检查器报了通过」这件事，本身也需要被验证。**

详细事故记录曾写在一次运行的 `reports/fake-green-incident.md` 里 —— 那是**运行期产物**，
不在仓库内，随那次运行目录一起被清理了，现在已无处可查。上面三条断言（`EXPECTED` 项数、
执行台账对账、变异总表）就是那次事故留下的**永久性防线**，它们本身足以说明踩过什么坑：
某项没跑到 → 项数断言报「预期 N 项、实际 N-1 项」；某项拿了别人的结果 → 台账按名字对账抓出来；
判据本身写错 → 只有变异测试能抓。**文档不再依赖那个文件也能读懂这三条为什么存在。**

---

## 一键跑测试

**最常用的一条**（构建 → 跑完全部套件 → 统一清理，一条命令收尾）：

```powershell
cd <项目根>\testtools      # 例如 C:\...\VSProject\Auto7z-WPF\testtools
python run_all_tests.py
```

### `run_all_tests.py` —— 全量入口，也是唯一该用来"收尾"的地方

```powershell
python run_all_tests.py                 # 构建 + 全跑 + 清理
python run_all_tests.py --no-build      # 跳过构建（已有产物时）
python run_all_tests.py --no-clean      # 跑完不清理（留现场排查）
python run_all_tests.py --keep-temp     # 清临时目录与缓存，但保留编译产物
python run_all_tests.py --only run_regress.py,run_system_test.py
python run_all_tests.py --list          # 只列出会跑哪些套件
```

它做的事，顺序不能变：

| 步 | 动作 | 为什么必须在这一步 |
|---|---|---|
| 1 | 取 `TEST` 锁 | 全程独占，清理插不进来 |
| 2 | **前置构建** Debug / Release / `Auto7zShell.dll` | 这三样的产物目录恰好都是清理目标；不重建，这次测试就会因为"上一次清理"而失败 |
| 3 | 依次跑全部套件 | 串行，互不抢单实例与配置 |
| 4 | 汇总 | 逐项列出通过/失败/耗时 |
| 5 | 清理前回收遗留产品进程 | 只由全量入口执行；结束 `Auto7z.exe` / `Auto7zGUI.exe` / `Auto7zWatchdog.exe` 及其子进程，避免映像占用清理目标 |
| 6 | **放掉 `TEST` 锁** | 不放就永远清不了——清理要取 `CLEANUP` 锁，两把锁互斥 |
| 7 | 取 `CLEANUP` 锁 → 清理 → 释放 | 此时保证没有任何测试在跑 |

**为什么把清理收到这里，而不是让每个套件自己清**：清理是全局动作，删的是所有套件
共用的东西。让"跑完自己那一份"的局部代码触发，必然误伤 —— 实测发生过两次：
`uifreeze_check` 的 XAML 基线被上一轮清理删掉后，回归退化成"首次运行"只出 1 项、
报「项数变了」；`Auto7zShell\build` 被删后 `longpath_check` 从 20 项掉到 17 项。
所以**单项测试只管跑，不再自己删临时文件**。

### 单项套件（调试时用）

```powershell
python run_cs_probes.py        # 一键跑完 cs\ 下全部 C# 探针（推荐先跑这个）
python run_regress.py          # 一键回归测试
python run_system_test.py      # 一键系统测试
python lifecyclecheck.py .     # 测试生命周期规范自查
python splitvol_test.py        # 分卷压缩 / 分卷解压专项
python extract_partial_test.py # 批量解压：失败结论不被后续成功覆盖
python heuristic_probe.py      # 启发式探测（列可疑行为，不判失败）
python tipcheck.py             # 提示文案质量（过长 / 空 / 换行 / 折行 / 标点）
python run_bench.py            # 一键性能基准（不判失败，只做前后对比）
```

单项跑完**不会**清理 —— 临时文件留在受控根里，方便看出问题时保留现场。
要清就单独调：

```powershell
python clean_test_artifacts.py        # 预演：只列出会删什么，不动手
python clean_test_artifacts.py --yes  # 真删（必须在全部测试结束后）
```

> `test_temp.py --run-all` 是另一条批量路径（整批持锁），功能上是
> `run_all_tests.py` 的子集：它**不做前置构建、也不做收尾清理**。
> 日常用 `run_all_tests.py` 就够了。

### `run_cs_probes.py` —— C# 探针的统一入口

`cs\` 下那 29 个 exe 各自要一串参数（dll 路径、CLSID、样本文件、输出目录……），
逐个手敲既麻烦又容易传错。这个脚本自动定位被测程序、按各工具真正需要的参数调起来，
最后打印一张表：

```
 工具            结果       说明
--------------------------------------------------------------------------
 langcheck     [通过]     系统语言 → 界面语言的映射
 shellcheck    [通过]     组件自检：菜单项数与谓词名
 menuprobe     [通过]     点击槽位分派：压缩/解压 × 两种调用形态
 ...
--------------------------------------------------------------------------
 合计 25 项：通过/完成 25，失败 0，跳过 0
```

```powershell
python run_cs_probes.py                 # 默认用 bin\Debug
python run_cs_probes.py --config Release
python run_cs_probes.py --app <Auto7z.exe 完整路径>
python run_cs_probes.py --verbose       # 连每个工具的原始输出一起打印
```

退出码 0 = 全通过，1 = 有失败项，2 = 找不到被测程序（脚本会告诉你要先构建什么）。

**单独跑某一个 exe 也可以。** 不带参数时它们都会打印自己的用法并以退出码 2 结束，
不会抛 `IndexOutOfRangeException`：

```powershell
& "cs\shellcheck\shellcheck.exe"
# 用法: shellcheck.exe <Auto7zShell.dll> <CLSID> [样本文件]
#   组件自检：建类工厂、建菜单、读菜单项文字与谓词名。
```

前四个是测试套件，都支持 `--app <exe>` 指定被测程序、`--config Release` 换配置、
`--keep` 保留临时目录（调试用）。退出码 0 = 全过，1 = 有失败项 / 有可疑项，2 = 环境不满足。
`run_bench.py` 是性能基准，参数是 `--app` / `--baseline` / `--keep`，不判失败。

以下三个测试入口带 **`--clear-config`**（开跑前清空隔离配置，让产品从默认值起跑）与 **`--purge-portable`**（按入口参数清理被测程序旁的便携数据目录）：`run_regress.py`、`run_system_test.py`、`splitvol_test.py`。`config_guard.py` 的独立命令行接口使用 `--clear`，不是 `--clear-config`。
之所以需要 `--purge-portable`：只要 exe 旁边存在 `.config` 目录，产品就判定自己是便携版、完全无视 `%LOCALAPPDATA%` 那份配置；测试改了另一份配置时，结果会失真。

### 配置是「链式」的：只在整条链跑完后还原一次

以前每个套件各自「开始时快照、结束时还原」。这个做法有个致命缺陷：**B 的快照取自
A 改完之后的状态** —— 只要有一个套件异常退出没还原，污染就被后一个套件当成"原始配置"
永久固化下来，越跑越偏。实测踩过：连跑几轮之后 `CompressionLevel` 从 `Ultra` 变成 `Store`、
`GenerateSHA256` 从 `True` 变成 `False`，而每个套件都声称"已还原"。

现在改成跨进程的链式会话（`config_guard.ConfigGuard.join_chain` / `leave_chain`）：

| 时机 | 行为 |
|---|---|
| 第一个套件进入 | 把**真正的原始配置**字节（base64）写进 `%TEMP%\Auto7zTest_config_chain.json` |
| 后续套件进入 | 只登记自己的 pid，**绝不覆盖**那份原始快照 |
| 某个套件退出 | 把自己从成员表里摘掉；表里还有人就不还原 |
| 最后一个退出 | 还原原始配置并删掉链文件 |

这样两个常见场景都正确：

- **嵌套**（`run_system_test.py` 内部以子进程调用 `splitvol_test.py`）：子进程退出时不还原，
  由父进程统一收尾。这条已专门验证。
- **并发**：多个套件同时跑时，只有真正最后离开的那个负责还原。

查看链状态：链文件存在说明还有套件在跑；不存在说明已收尾。

### 七个套件共用同一个互斥体

以下七个独立测试入口驱动同一个单实例产品，因此共用互斥体名称 `Auto7zTest_shared`：`run_regress.py`、`run_system_test.py`、`splitvol_test.py`、`heuristic_probe.py`、`crashrecover_test.py`、`taskkill_crash_test.py`、`watchdog_test.py`。嵌套调用通过继承标记避免重复占锁。名字各不相同等于没有保护 —— 两个套件能同时拿到各自的锁，然后一起抢产品的单实例，
把任务互相交接过去。实测并行跑出过 23 项假失败。

第二个套件被拒绝时会明确打印「已有另一份 Auto7z 测试正在跑」并以退出码 2 结束。

**但共用互斥体带来一个必须处理的副作用：嵌套调用会死锁。**

`run_system_test.py` 会以子进程方式调用 `splitvol_test.py`。父进程持有互斥体时，
子进程去抢同名互斥体必然失败、直接退出 —— 分卷那项就永远跑不成，而且看起来像"环境不满足"。
所以父进程启动子进程时传一个环境变量声明已持有：

```python
subprocess.run([sys.executable, "splitvol_test.py", "--app", app],
               env=child_env_with_inherited_checkout())   # 设 AUTO7Z_TEST_CHECKOUT_INHERITED=1
```

子进程看到该变量就跳过抢锁（`claim_checkout()` 返回占位句柄 `0`，`release_checkout` 对它不做事）。
**这个标记只用于嵌套**，不要拿它绕过并行保护。

三种场景均已实测：

| 场景 | 期望 | 实测 |
|---|---|---|
| 串行（四套依次） | 全部可跑 | 全绿，配置未漂移 |
| 嵌套（父调子） | 子进程能跑 | 分卷项通过，未被误拒 |
| 并行（同时两个） | 第二个被拒 | 退出码 2 + 明确提示 |


- **回归**（`run_regress.py`）：主回归 T01–T22 + 静态检查 + 命名/region/行为/防护检查 + 词典一致性 + 注册契约 + 改名残留 + 删除守卫运行时验证 + 结果颜色契约运行时验证 + **本项目计算服务运行时验证** + 幽灵注册检查 + **死代码审查** + **崩溃残留清理** + **强制终止崩溃恢复**（共 59 项）
- **系统**（`run_system_test.py`）：命令行模式、加密包密码交互、多文件 Y/N、分卷压缩/解压、外壳扩展、界面检查（共 20 项）

跑完会自动清理临时目录，删除带白名单校验（见下面的「临时目录与删除边界」）。

## 目录结构

```
testtools/
├── README.md              本文件
├── run_all_tests.py       全量入口：构建 → 跑完全部套件 → 统一清理（推荐）
├── run_cs_probes.py       一键跑完 cs\ 下全部 C# 探针（25 项，带结果表）
├── run_regress.py         一键回归测试（59 项）
├── run_system_test.py     一键系统测试（20 项）
├── run_bench.py           一键性能基准（不判失败）
├── test_temp.py            测试临时文件位置管理：把 TEMP 统一指向
│                          %LOCALAPPDATA%\Temp\Auto7z-WPF_Test_temp
├── clean_test_artifacts.py 收尾清理：临时目录 + bin/obj/objgui/objwatchdog/Auto7zShell\build
│                          + __pycache__ / uifreeze 基线 / *_wpftmp.csproj
├── run_lock.py             一键入口的串行锁（测试与清理互斥）
├── safe_ops.py            临时目录与安全删除（白名单校验）
├── projectpaths.py        项目根解析：任何工具都不该写死绝对路径
├── product_naming.py      产物目录名契约的唯一真值来源（从产品源码解析，不在测试里抄字面量）
├── test_env.py            数据目录隔离：把产品的 AUTO7Z_DATA_ROOT 指到 %TEMP%
├── config_guard.py        配置隔离：清空 / 还原真实配置、单实例闸门、便携配置检测
├── splitvol_test.py       分卷压缩 / 分卷解压专项（三种模式对分卷的处理，48 项）
├── crashrecover_test.py    崩溃残留清理专项测试（5 场景 14 项：强杀进程后分卷残片清理）
├── taskkill_crash_test.py  强制终止崩溃恢复（10 场景 24 项：taskkill 强杀 × 双向断言 × PID 重用 × 首次运行）
├── watchdog_test.py       看门狗专项（28 项：强杀后不重启由看门狗自动清理 / 破环 /
│                         静默退场 / 人工双击重定向 / /T 退化为下次启动清理）
├── heuristic_probe.py     启发式探测（找不符合文档契约的行为，当前 31 项实测，不判失败只列可疑）
├── cs_check.py            静态检查：命名类型一致性、文档标签、路径边界、空 catch
├── namecheck.py           命名风格一致性：字段/属性/方法/局部变量各自风格
├── regioncheck.py         region 结构：配对、嵌套 ≤1、跨度 ≤150 行
├── behaviorcheck.py       行为约束断言（BC1–BC32）
├── guardcheck.py          破坏性操作防护检查（safe_ops 规则还在不在、拦不拦得住）
├── shellreg_check.py      外壳扩展注册/注销契约：Approved 两边必须指向同一个键
├── renamecheck.py         改名残留：旧名必须清零、新名定义与引用一致
├── regress.py             主回归脚本（T01–T22，22 项）
├── cmdline_test.py        命令行测试（T1–T7）
├── cmd_real_test.py       真实 cmd 语义测试（C1–C4）
├── cmdcontract_check.py   命令行参数契约：开关识别、退出码、互斥与未知开关
├── cmd_escape_test.py     参数转义与格式矩阵（含密码特殊字符往返，14 项）
├── roundtrip_test.py      压缩 → 解压 → SHA256 内容一致性（3 轮随机样本）
├── fsedge_check.py        文件系统异常场景（路径不存在 / 被占用 / 只读 / 超长等，6 项）
├── nullscan_check.py      空引用高置信度扫描（First/Single/Last、索引、链式解引用）
├── p1_concurrency_check.py P1 并发与失败恢复（22 项）
├── stress_check.py        高频短任务 / 巨量输出压力（6 项）
├── combo_matrix_test.py   细粒度全组合矩阵 + 故障/崩溃注入
├── huge_file_test.py      超大文件（可到 50 GB 档）压缩与解压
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
├── copyshare_check.py     迁移复制的源文件独占、删源窗口与临时文件名长度（28 项）
├── reparse_guard_check.py 重解析点防护（4 项）
├── reparse_root_check.py  重解析点三形态（7 项）
├── reparse_real_guard_check.py 真实重解析点上的守卫分支
├── parent_junction_check.py 父目录 Junction 守卫（5 项）
├── archive_security_test.py 压缩包安全（含 2 个跳过项）
├── password_adopt_test.py 解压密码回写（新设计：不依赖关窗，8 项）
├── overwrite_resource_test.py 覆盖行为与资源保护（8 项）
├── cancel_residue_test.py 取消与异常退出的残留检查（5 项）
├── shutdown_check.py      单实例关闭时序（4 项）
├── ui_cancel_check.py     界面取消路径的收尾
├── migration_gate_check.py 搬迁期间的写入隔离：先后关系是否真的建立（37 项）
├── migrate_guard_check.py 数据目录搬迁的目标侧前置校验与互斥/包含关系（12 项）
├── mover_atomicity_check.py 复现并验证「数据目录迁移非原子」缺陷（2 项）
├── txn_check.py           模式切换事务：闸门必须罩住「搬文件 + 提交模式」（BUG-03）
├── b06_deterministic_check.py BUG-06 的确定性验证（替代无法触发的概率性压力测试，5 项）
├── behavioral_check.py    行为级组合验证（8 项）
├── outcome_check.py       CommandOutcome 的多态语义（Success / Partial / Failed /
│                          Cancelled / TimedOut 必须彼此可分，5 项）
├── funcmatrix_check.py    功能矩阵：三入口 × 核心能力（15 项）
├── g8_check.py            RC 门禁 G8：2 个 P1 + 3 个 P2 的专项验证
├── gpt6b_check.py         GPT6 第二批 BUG（BUG-01 ~ BUG-05）的专项验证，9 项
├── ui_probe.ps1           UI 自动化：主窗口进度、右键模式进度与取消
├── ui_feed_test.ps1       拖拽入窗（接口级，走 Debug 版 --feed）
└── cs/                    需要进程内跑的 C# 检查工具（共 29 个探针）
    ├── build_all.py       编译下面所有工具（二进制放在各自目录里）
    ├── verify/            对话框按钮文字、居中、提示切换
    ├── uiwidth/           UI 文本自检：三语言下查溢出与遮挡
    ├── taborder/          Tab 顺序检查：静态 TabIndex + 运行时可聚焦性
    ├── dragprobe/         首击有效性：静止点击不被窗口拖动吞掉；自绘按钮的回车/空格激活
    ├── clickprobe/        真实鼠标点击探针：找窗口 → 定位控件 → 发真输入 → 看有没有反应
    │                      **需要解锁的交互桌面**，锁屏下所有合成输入都到不了被测窗口
    ├── portable/          便携模式：目录搬迁
    ├── bench/             性能基准：反射直调热点方法（B1–B9），机器可读输出
    ├── guardprobe/        删除守卫的运行时验证：反射直调守卫，拿真实路径试
    ├── resultprobe/       结果颜色契约的运行时验证：反射建 ViewModel、调 SetResult，验通知属性名与颜色依据
    ├── hashprobe/         本项目计算服务的运行时验证：反射直调 HashingService，逐算法校验 18 种摘要（值/长度/格式），另验目录递归/坏文件跳过/进度/取消，并断言已删的 SHA256Service 与 RelayCommand 不在
    ├── shellproto/        外壳扩展协议：共享内存传参、模式开关、单实例
    ├── shellcheck/        外壳扩展自检：建类工厂、建菜单、读菜单项文字
    ├── scopeprobe/        外壳扩展作用范围：哪些目标该出现菜单项
    ├── dataprobe/         完整链路：Initialize → InvokeCommand → 真的产出压缩包
    ├── menuprobe/         点击槽位分派：ansi / unicode-null 两种调用形态下的模式开关
    ├── iconprobe/         菜单图标：位图在不在、有没有内容
    ├── langcheck/         系统语言 → 界面语言的映射
    ├── chromecheck/       无边框窗口的标题栏命令绑定（关闭 / 最小化）
    ├── colorprobe/        结果前景色的运行时取值：MainWindow 的 ProbeResultAppearance /
    │                      ProbeClearResult / ProbeResultForegroundIsLocal 三个探针挂点
    ├── jsonrt/            配置 JSON 往返：写入 / 解析 / 类型保持 / 边界校验
    ├── nullhard/          HashAlgorithmInfo 的 Aliases/Extensions 设 null 后仍可安全遍历
    ├── volumetmp/         分卷产物清单是否包含 7-Zip 的写入中间名 <卷号>.tmp
    ├── batchprog/         批量进度不跨任务残留（GUI 与命令行两条入口一致）
    ├── crosspollute/      跨任务状态不污染：压缩 ↔ 解压的 LastTaskFailed 必须隔离
    ├── progprep/          准备阶段文案在三个入口都成立（三语各 6 条）
    ├── resultedge/        SetResult 三态重载的边界行为（枚举越界值走哪个分支、
    │                      同文本不同 severity 时标志是否更新、离开 Warning 后黄标是否残留）
    ├── ltfprobe/          任务结果三态契约 + LastTaskFailed 跨任务泄漏（人工诊断工具）
    ├── killwait/          验证 KillAllRunningProcesses 是否真的「等待 7z 退出」及其耗时是否有界（人工诊断工具）
    └── releaseaudit/      发布审计：隐蔽入口（DebugAutoDriver / TestHooks）不得出现在交付物里
```

这 29 个 exe 都遵守同一条约定：**不带参数时打印用法并返回退出码 2**，不会抛
`IndexOutOfRangeException`。想一次性跑完并看到汇总表，用 `python run_cs_probes.py`；
想单独跑某一个，直接执行它的 exe 就会看到该填哪些参数。

> `run_cs_probes.py` 当前串起 **25 项**（其中有几个探针对多种语言 / 多种调用形态各跑一遍，
> 所以项数多于探针目录里的「一个目录一项」）。`ltfprobe`、`killwait`、`resultedge` 与 `clickprobe` 是**人工诊断工具**，
> 按设计不进自动化套件，需要时手工执行并看它打印的结论（`clickprobe` 需要解锁的交互桌面，锁屏下合成输入到不了被测窗口）。

## 不要写死路径：用 `projectpaths.py`

任何工具都不该把 `C:\Users\<某人>\Desktop\VSProject\Auto7z-WPF` 写进默认值。
写死的后果不只是「换台机器跑不起来」，更糟的是**路径不存在 → 扫到 0 个文件 →
什么都不报 → 退出码 0**，把「没检查到」伪装成「检查通过」。

```python
from projectpaths import project_root, source_dir

P = sys.argv[1] if len(sys.argv) > 1 else str(project_root())
SRC = source_dir()          # 等价于 project_root() / "Auto7z_WPF" / "Auto7z_WPF"
```

解析顺序：命令行参数 → 环境变量 `AUTO7Z_PROJECT_ROOT` → 从脚本位置向上找
（判据是 `Auto7z_WPF` 与 `testtools` 并列）→ 从当前目录向上找。
找不到会直接以退出码 2 结束，**绝不给一个不存在的路径让调用方继续扫出空结果**。

## 产物目录名契约：用 `product_naming.py`

产物目录名 `<源名>_<中段词>_<16 位 base64url>` 的中段词**按界面语言本地化**，
词在语言词典的 `FolderTag_Compress` / `FolderTag_Extract` 里。测试侧**不要抄这些字面量**，
统一从 `product_naming` 取：

```python
from product_naming import folder_tags, is_product_dir_name, product_dir_name

for tag in folder_tags():        # 全部语言的两个词，共 6 个
    ...
```

为什么必须走这一个模块：产品改词时，散落在各处的字面量不会跟着改，
结果是**测试继续用旧词构造用例、继续通过，而产品已经换了词** —— 一种不报错的失配。
`product_naming` 直接从产品源码与语言词典解析真值，读不到就**报错而不是退回硬编码**。

**长度上限也在这里解析，不要在测试里写数字。** 它曾是 `50`，现在是
`MaxPathComponentLength`（255，取自文件系统对单个路径组件的硬限制）。
解析器支持「常量引用另一个常量」两种写法，所以产品把它拆成两个常量时不需要改测试。
写死 `PROD_DIR_MAXLEN = 50` 的那份副本会怎样：产品放宽之后，长名产物目录被
**合法地**生成出来，副本却判它「不是产物目录」，于是套件跳过自己的断言、
报出一个它并未赢得的通过 —— 2026-12 这次改动里，
`splitvol_test.py` 与 `heuristic_probe.py` 里的两份副本就是按这个方式一起删掉的。

**识别时必须遍历全部语言的词**，不能只认当前语言：崩溃恢复拿这个命名结构做删除白名单，
只认一种语言的话，用户切过语言之前建出来的目录会认不出来，残留永远清不掉。

## 编译 C# 检查工具

二进制放在**各自的目录里**（`cs\verify\verify.exe` 这种），不往别处扔：

```powershell
python cs\build_all.py              # 编译全部
python cs\build_all.py shellcheck   # 只编译指定的
python cs\build_all.py --clean      # 先删旧的再编译
```

一键测试脚本发现工具没编译时会自动调它。

### 命名风格检查

```powershell
python namecheck.py                          # 查被测程序的源码
python namecheck.py "<源码目录>"              # 查任意一份（变异测试用）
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

退出码 0 = 全部一致，1 = 有不一致（会逐条列出文件、成员、当前名、期望风格）。
**注意**：`private static string X => ...` 是属性不是字段，按 PascalCase 算。

## 临时文件位置管理（`test_temp.py`）

把 **所有** 测试临时产物收进一个受控目录：

```
%LOCALAPPDATA%\Temp\Auto7z-WPF_Test_temp\
├── Auto7zTest_data\...    产品运行期数据（各套件自己的根）
├── _reports\...           人要看的东西：失败日志、*_check 的 json 结论
└── .run.lock              串行锁（见下一节）
```

为什么是**重定向环境变量**而不是改三四十处源码：所有检查器都从
`os.environ["TEMP"]` / `tempfile.gettempdir()` 取位置，把这两个变量指到受控根，
既有脚本一行都不用改。于是 `safe_ops` 的白名单（"在受控根内 + 路径含标记串"）
照旧成立，**不需要放宽任何安全检查**。

```powershell
python test_temp.py --root      # 受控根在哪
python test_temp.py --prepare   # 建好（幂等）
python test_temp.py --status    # 里面有什么、占多大、锁的状态
python test_temp.py --env       # 打印要设的环境变量（供外部 shell 用）
python test_temp.py --run run_regress.py          # 在受控目录下跑一个脚本
python test_temp.py --run-all                     # 依次跑标准套件
python test_temp.py --migrate --apply             # 把 Temp 根层的旧目录搬进来
python test_temp.py --reset                       # 清空受控根（遵守锁）
```

**只有一个 `_` 目录名是有原因的**：目录名里若出现连在一起的两个下划线，
Windows 的路径规范化会把它折叠掉，同一路径出现两种写法，白名单比对就会失败。

## 收尾清理（`clean_test_artifacts.py`）

```powershell
python clean_test_artifacts.py         # 预演：只列会删什么，不动手
python clean_test_artifacts.py --yes   # 真删
python clean_test_artifacts.py --yes --only temp         # 只清测试临时目录
python clean_test_artifacts.py --yes --only build        # 只清编译产物
python clean_test_artifacts.py --yes --only cache        # 只清缓存与生成文件
python clean_test_artifacts.py --yes --only temp,cache   # 多选：清临时目录+缓存
```

`--only` 支持逗号分隔多选。拼错的取值会**直接报错退出**（不会被静默当成
"别的类别"而漏清）—— 早先靠 argparse 的 `choices` 挡，改成多选后必须显式校验，
否则 `--only temp,biuld` 会悄悄只清 temp，看起来就像"清理器删不掉产物"。

**为什么"有时删不掉"**（三个真实原因，都已修）：

| 现象 | 原因 | 修法 |
|---|---|---|
| `testtools\__pycache__` 残留 | 清理器自己 `import test_temp` 时，解释器当场往里写 `.pyc`，与自己抢 | `sys.dont_write_bytecode = True`（`clean_test_artifacts.py` 与 `run_all_tests.py` 都加） |
| `--keep-temp` 跑完 `__pycache__` 必残留 | `--keep-temp` 只传 `--only temp`，缓存根本不在清理范围内 | 改传 `--only temp,cache` |
| `bin\` / `obj\` / `Auto7zShell\build\` 偶尔删不掉 | 测试遗留的 `Auto7z.exe` / `Auto7zGUI.exe` 还活着，映像文件被占用（WinError 32）；`Auto7zShell.dll` 被 explorer 加载时同理 | 清理前先 `taskkill` 收掉遗留被测进程；失败时点名占用方并**递增退避重试** |

删三类东西：

| 类别 | 范围 |
|---|---|
| 测试临时目录 | 受控根整棵 + 散落在 `%TEMP%` 根层、本该归它管的旧目录（`Auto7zTest*`、`ackneg*`、`rawpipe*`）+ 散落的独立文件（`Auto7z-WPF_clean_report.json`） |
| 编译产物 | `Auto7z_WPF\Auto7z_WPF\bin`、`obj`、`objgui`、`objwatchdog`、`Auto7zShell\build` —— 共五个目录 |
| 缓存与生成文件 | `testtools\__pycache__`、`testtools\uifreeze_baseline.json`、`Auto7z_WPF\Auto7z_WPF\*_wpftmp.csproj` |

**不删**：任何源码、`Auto7zShell\src\`（那是 C++ 源码）、`testtools\` 下的**源码与脚本**、
项目外路径。删产物目录前会扫一遍，发现**真源码**混在里面就整目录放弃并点名；
MSBuild 生成的 `.g.cs`、`AssemblyAttributes.cs` 带 `auto-generated` 标记，按生成物放行
—— 否则用户要求的 `obj`/`objgui` 永远删不掉。

### 那三个「藏在源码树里」的生成物

它们都不属于源码、也不是交付物，但都躺在项目目录里，所以单独列出来：

| 文件 | 谁生成的 | 为什么能删 |
|---|---|---|
| `testtools\__pycache__\` | Python 解释器 | 任何 `.py` 被 import 就生成，删了下一次 import 自动重建 |
| `testtools\uifreeze_baseline.json` | `uifreeze_check.py` 首次运行 | XAML 指纹基线。**已改为写进受控根 `_reports\uifreeze\`**，源码树里不该再有新的 |
| `Auto7z_WPF\Auto7z_WPF\*_wpftmp.csproj` | **MSBuild 的 WPF 标记编译** | 见下 |

`*_wpftmp.csproj` 值得单独说清楚，因为它最容易被误认成「项目里怎么多了个 csproj」：

- 名字形如 `<项目名>_<8 位随机串>_wpftmp.csproj`，官方命名规则写在
  `Microsoft.Managed.After.targets` 第 32 行：
  `$(MSBuildProjectName)*_wpftmp$(MSBuildProjectExtension)`；
  同文件第 26 行的注释也直说了 —— *“WPF projects generate a project with a
  random name at build time”*。
- 它是 XAML 编译的中间件：MSBuild 先把页面引用展开成一个临时项目再拿它去编，
  **编完不保证删除**。
- **主 `.csproj` 里没有对它任何引用**，删掉不影响构建（实测删后 Debug/Release 均 0 错误）。
- 实测：删掉后 `Rebuild`、增量 `/t:Build`、甚至显式调
  `/t:GenerateTemporaryTargetAssembly` **都不会重新生成它** —— 它更像是某条特定
  构建路径的残留，不是每次必出现的产物。

### Windows 上的三个坑（都踩过）

- `os.chmod` 改的是 POSIX 权限位，对 `FILE_ATTRIBUTE_READONLY` **无效**；
- 目录的只读位只能靠 `attrib -R /D`，`os.chmod` 对目录没用；
- 只读测试用例会造出带 `(DENY)(W)` ACE 的目录，这时连 `Remove-Item -Force` 都
  失败，必须 `icacls /reset` 才动得了。

## 串行锁（`run_lock.py`）

**测试与清理绝不允许同时跑** —— 清理会在测试跑到一半时删掉它需要的临时配置，
测试随即报出一堆与产品无关的假失败。靠"记得先跑完再清"不可靠，所以做成了锁：

| 入口 | 是否持锁 |
|---|---|
| `run_all_tests.py` / `run_regress.py` / `run_system_test.py` / `run_cs_probes.py` / `run_bench.py` / `legacy_suites.py` / `dualcheck.py` / `combo_matrix_test.py` / `huge_file_test.py` | **持锁**（独立入口运行时；由父入口调用时继承） |
| `test_temp.py --run X` | 启动器本身不持锁；目标脚本按自身入口实现决定是否取锁 |
| `test_temp.py --run-all` | 持锁（整批），并把继承变量传给子套件 |
| `clean_test_artifacts.py --yes` | 持 `CLEANUP` 锁，与 `TEST` 互斥 |

被占用时直接 `exit 2` 并打印是谁占着、占多久了。**判断陈旧用进程是否存活**，
不用超时 —— 一个跑 40 分钟的 `splitvol_test` 会被超时规则误判成死锁，
下一个进程接管后就变成两个同时写临时目录。

父进程拉起子套件时通过 `AUTO7Z_RUN_LOCK_OWNER` 传递归属，否则子套件会看到
父进程的锁还活着而 `exit 2`，表现是「单独跑 18/18 通过、在回归里报退出码 2」。

**唯一正确的顺序**：

```
python test_temp.py --run-all            # 1) 跑测试
python clean_test_artifacts.py --yes     # 2) 全部结束后清理
```

## 临时目录与删除边界

这个项目出过一次 P0 事故：测试脚本传参错误 + 删除边界模糊，
把测试工具的源码全删了，测试全线崩溃。

所以删除一律走 `safe_ops.py` 的白名单校验，四条硬性要求：

1. 目标必须在受控根目录之内（默认 `%TEMP%`）
2. 目标路径里必须含标记串 `Auto7zTest`
3. 不能是受控根本身
4. 目录里如果有源码类文件（`.cs`/`.py`/`.xaml`/`.csproj`…）直接拒绝

任何一条不满足就报错拒绝，不删。临时目录统一在**所有测试跑完之后**清理，
不边测边清 —— 中途清理一旦边界判断出错，删掉的是还在用的目录。

**变异测试的源码副本**也走这套白名单。副本里含 `.cs`/`.xaml` 源文件，
规则 4 会拒绝删除 —— 所以清理**前**要先移除副本里的源码类文件
（或改用人工确认），再调 `safe_ops` 删目录。
不要为了绕过规则把 `safe_ops.py` 的源码扩展名清单改掉 ——
`guardcheck.py` 会盯这条规则，改掉它等于拆掉护栏。

## 右键菜单注册

测试跑完的程序不是要投产的那一份。**收尾一律注销**右键菜单，
不在系统里留指向测试产物的注册（那才是真正的"幽灵注册"）。

### 跑测试会不会弹 UAC

**正常情况下不会。** UAC 只在"要写 HKLM"时才会弹，而测试已经绕开了所有这类动作：

| 原本会弹 UAC 的地方 | 现在怎么处理 |
|---|---|
| `regress.py` 收尾无条件 `Auto7z.exe -ur` | 改成**先查再动**：系统里没有注册就什么都不做 |
| 便携模式测试切模式时注册/注销右键菜单 | 产品加了 `SkipShellMenuSync` 开关（**仅 Debug 构建**），测试置成 true 跳过 |
| `cmdline_test.py` T6 直接跑 `-r` / `-ur` | 改成在**没有 Auto7zShell.dll 的隔离副本**里跑 —— 产品找不到 dll 就不会提权 |

`regsvr32` 要提权写 HKLM，Windows 会弹「用户账户控制」让人点。
以前跑一次完整测试要点 2~3 次，现在 0 次。

真正需要提权的注册/注销是**产品功能**，不在测试范围内：
要用请自己以管理员身份跑 `Auto7z.exe -r` / `Auto7z.exe -ur`。

### 便携模式测试为什么要跳过注册同步

便携模式真正要验的是"数据目录有没有搬对"。注册表只是搬目录的副产物，
跟被测逻辑无关，却要提权、要弹 UAC。跳过之后行为只差"右键菜单没跟着切换"。

`Auto7zViewModel.SkipShellMenuSync` 就是给这件事留的开关（默认 false = 正常行为）。
**它包在 `#if DEBUG` 里，只在 Debug 构建中存在** —— 见下一节。

### 便携状态怎么判定（探针容易在这里做错）

便携与否**不是配置里的键**，而是磁盘事实：`程序目录\.config\` 存在即为便携。
旧版本写在 `Auto7z.json` 里的 `IsPortable` 已不再被读取；文件里残留该键不影响使用，也不需要清理。

`cs\portable\portable.cs` 因此有两条硬性要求，违反任何一条结论都不可信：

| 要求 | 为什么 |
|---|---|
| 便携根要按**入口程序集**（`portable.exe` 自己）算，不能按被测的 `Auto7z.exe` 位置算 | 产品用的是 `Assembly.GetEntryAssembly().Location`。两者位置不同（探针在 `testtools\cs\portable`，被测程序在 `bin\Debug`），按 `asmPath` 算会去检查另一个目录 —— 曾因此误报「切回后便携目录还在」 |
| 断言只看 `IsPortable`、`DataDirectory` 与目录是否存在 | `IsPortable` 属于历史键，产品既不读也不写，断言它必然变成假失败 |

另外提醒：探针会清空并重建**数据目录**来准备夹具，但那个目录现在是
`%TEMP%\Auto7zTest_data\csprobes`（见下节），不再是用户真实的 `%LOCALAPPDATA%\Auto7z`。

---

## 数据目录隔离：测试一个字节都不许写进 `%LOCALAPPDATA%`

被测程序是**真实程序**，启动后会往数据目录写配置、日志、`TaskState.json`，
并在第一次压缩时把 `7-Zip` 组件释放到那儿。数据目录默认是 `%LOCALAPPDATA%\Auto7z` ——
也就是用户自己那份。历史问题正是这个：跑一轮测试之后，用户的 `Auto7z.json`
被改成测试用的值、`Logs` 被刷满、组件被覆盖。**靠"跑完再还原"是不够的**：
测试中途被 Ctrl+C、崩溃、或两个套件交错时，还原根本执行不到。

正确做法是**一开始就不写那里**。产品为此提供了一个明确的改道点：

```
AUTO7Z_DATA_ROOT=<绝对路径>   ⇔   普通模式的数据目录挂到该路径下（仍叫 Auto7z）
```

实现见 `Auto7z_WPF\Services\AppPaths.cs` 的 `DataRootVariable` / `GetLocalRootDirectory()`。
便携模式的判定不受影响（它看的是 `程序目录\.config`，与这个变量正交）。

### 为什么不能改 `LOCALAPPDATA` 环境变量

产品的 `Environment.GetFolderPath(SpecialFolder.LocalApplicationData)` 走的是
`SHGetFolderPath`，读的是用户配置文件里的已知文件夹，**与环境变量无关**（已实测确认：
把 `LOCALAPPDATA` 指到别处，`GetFolderPath` 仍然返回原路径）。所以必须由产品自己
提供改道点，测试再把它指到临时目录。

### 测试侧怎么用（`test_env.py`）

`test_env.isolate_data_root(<套件名>)` 在一个套件的最顶端被调用，做两件事：

1. 清掉并重建 `%TEMP%\Auto7zTest_data\<套件名>`（删除前校验在 `%TEMP%` 下且路径带标记串）；
2. 设置 `AUTO7Z_DATA_ROOT`。

**它必须在 `import config_guard` 之前调用** —— `config_guard.local_config_path()`
是在导入时按环境变量算出来的，晚一步快照/清空/还原就会指回用户真实那份文件。
`config_guard` 自己也会读同一个变量来算路径，两边因此始终指向同一个地方。

| 套件 | 数据根 |
|---|---|
| `run_cs_probes.py` | `%TEMP%\Auto7zTest_data\csprobes` |
| `run_regress.py` / `regress.py` | `%TEMP%\Auto7zTest_data\regress` |
| `run_system_test.py` | `%TEMP%\Auto7zTest_data\systemtest` |
| `splitvol_test.py` | `%TEMP%\Auto7zTest_data\splitvol` |
| `crashrecover_test.py` | `%TEMP%\Auto7zTest_data\crashrecover` |
| `heuristic_probe.py` | `%TEMP%\Auto7zTest_data\heuristic` |

### 启动被测程序时必须带上那份 env

每个套件模块顶部都有一个 `PRODUCT_ENV = test_env.child_env("<套件名>")`，
**每一处** `subprocess.Popen` / `subprocess.run` / `Process.Start` 都要传它。
漏传一处，那个用例就会写进用户真实的数据目录 —— 这类漏传没有任何测试能发现，
只能靠阅读时逐个核对。

C# 探针（`shellproto` / `portable` / `guardprobe`）自己也要按同一个变量算数据目录，
否则它们会去读 `%LOCALAPPDATA%` 那份、得出"配置没生效"的假结论。

验证隔离是否生效：跑任意套件前后各拍一次快照比对即可。

```powershell
Get-ChildItem "$env:LOCALAPPDATA\Auto7z" -Recurse -File |
    Select-Object FullName,Length,LastWriteTimeUtc
```

两次输出必须**完全一致**。

### 一道硬闸门：`portable` 探针没改道就拒绝运行

`cs\portable\portable.cs` 是唯一一个**会递归删除数据目录、并驱动便携模式搬迁**的探针：
它为了准备夹具会删掉数据根下的 `Auto7z`，然后反射调 `SetPortableMode`，
而产品的「切回普通模式」又会把数据搬回 `%LOCALAPPDATA%\Auto7z`。

**实测过的事故**：不带 `AUTO7Z_DATA_ROOT` 跑一次这个探针，用户的
`Auto7z.json` / `TaskState.json` / `7-Zip` 组件全部被清掉重建。
所以它现在有两条闸门：

| 闸门 | 行为 |
|---|---|
| 启动前 `EnsureIsolated()` | 变量没设或不是绝对路径 → 打印原因并以**退出码 4** 结束，一步都不往下走 |
| 每次切换后 `CheckNotRealData(...)` | 产品报告的 `DataDirectory` 等于真实 `%LOCALAPPDATA%\Auto7z` → **退出码 5** 立即中止 |

判据取的是**产品报告的 `DataDirectory`**，不是"某个目录在不在"：
切到便携后改道根下的 `Auto7z` 本来就会消失（数据搬走了），而用户真实目录一直存在 ——
按存在性判断会把正常情况误判成越界（第一版闸门就是这么误报的）。

这两条闸门由 `behaviorcheck.py` 的 BC14 / BC15 守着，删掉就会被回归判失败。

---

## 重要：测试钩子只在 Debug 构建里

> 给以后维护本项目的人（和 AI）：
> **`Release` 产物里不存在任何测试开关。** 这不是疏漏，是有意为之。

### 规则

产品的测试基础设施一律包在 `#if DEBUG` 里，Release 构建把整段编掉。
目前有两处：

| 位置 | 作用 | Release 中的状态 |
|---|---|---|
| `Services/TestHooks.cs`（整文件）及 `App.xaml.cs` 里的调用点 | `--feed` 注入开关，走拖放之后的 `EnqueueFiles` 路径 | 不编译，类型不存在，命令行不识别 |
| `ViewModel/Auto7zViewModel.cs` 的 `SkipShellMenuSync`（属性 + 那处判断） | 便携模式测试跳过右键菜单注册（否则弹 UAC） | 属性不存在，判断编掉，永远走正常注册流程 |

已实测确认：反射在 Debug 产物里能查到 `SkipShellMenuSync` 与 `TestHooks`，
在 Release 产物里两者都返回 `null`。

### 对测试脚本的要求

1. **用 Debug 构建跑依赖测试钩子的项。** 默认 `--config Debug` 就是为此。
2. **探测钩子在不在，不要假定它一定在。** 拿不到就走"跳过"，不要判失败 ——
   Release 里没有它是正确的。
3. **`cs\portable\portable.cs` 的约定**：找不到 `SkipShellMenuSync` 时打印
   `### RELEASE_NO_TEST_HOOK` 并以**退出码 3** 结束；`regress.py` 的 T22 认这个码，
   报"本项跳过"而不是失败。

### 反射探针为什么不受影响

`guardprobe` / `resultprobe` / `hashprobe` / `bench` 都是**测试进程侧**反射加载产品程序集：

```csharp
var asm = Assembly.LoadFrom(asmPath);
var t = asm.GetType("Auto7z_WPF.Services.HashingService");
```

产品侧不需要 `InternalsVisibleTo`、不需要把 `private` 改成 `internal`、
不需要任何"为测试开的口子"。所以这些探针对 Release 同样有效 ——
它们测的是真实交付物里的真实方法。

### 判据

加任何测试便利设施时先问：**这条代码会出现在用户的 `Auto7zGUI.exe` 里吗？**
会，就必须包 `#if DEBUG`，或者改成测试侧反射实现。

## 跑回归测试

单跑主回归（不带一键包装）：

```powershell
cd "<项目根目录>\testtools"

python regress.py --app "..\Auto7z_WPF\Auto7z_WPF\bin\Debug\Auto7z.exe"
```

`regress.py` 默认按 `PROJECT / "bin" / "<config>" / "Auto7z.exe"` 定位被测程序，
所以不带参数直接跑就行。要换构建或换位置：

```powershell
python regress.py --config Release                 # 换构建
python regress.py --app "C:\path\to\Auto7z.exe"    # 指到别处
```

脚本会：

- 在 `%LOCALAPPDATA%\Auto7z\Auto7z.json` 上改配置（标准 JSON，用 Python 的 `json` 读写），**退出时自动还原**
- 报告写到 `regress/report.txt`（留在工程里方便查）；
  **测试产物**写到受控临时目录，跑完统一清
- 每项测试前清掉残留的 Auto7z 进程（单实例机制下残留会干扰后面的测试）
- **结束时检查右键菜单注册状态**：有残留才注销，没有就什么都不做
  （注销要提权写 HKLM，会弹 UAC；没有残留就不该打扰用户）

回归脚本还会顺带编译 `cs\portable\portable.cs` 跑便携模式测试，需要 `csc.exe`；没有就跳过那一项。

## 跑命令行测试

```powershell
python cmdline_test.py "C:\path\to\Auto7z.exe" "C:\temp\cmdline_test"
```

覆盖：`-h` 用法说明、三种模式开关、不带模式开关走自动模式、拖到 exe 图标（命令行传路径）、多文件一次传入、`-r` / `-ur` 参数识别。

> `-r` / `-ur` **不真的执行注册** —— 那要提权写 HKLM，会弹 UAC 让人点。
> 测试把它们放在一个**没有 Auto7zShell.dll 的隔离副本**里跑：
> 产品找不到 dll 就不会提权，参数解析照常验证。

## 跑真实 cmd 测试

`cmdline_test.py` 用 `subprocess` 直接起 exe，天然会等它结束 —— **测不出** cmd 自己的等待语义
（#13 的症状正是「cmd 立刻还回提示符」）。这一项单独由 `cmd_real_test.py` 覆盖：

```powershell
python cmd_real_test.py              # 默认测 bin\Debug\Auto7z.exe
python cmd_real_test.py --app "..\..\Auto7z.exe"
```

| 用例 | 内容 |
|---|---|
| C1 | `-h`：有用法输出；`MARK` 排在用法之后（说明 cmd 等到了输出结束） |
| C7 | 文件被独占占用：必须 60 秒内返回（不得挂起），退出码为 1，且有说明性输出 |
| C2 | 多文件 `Y/N`：问了、有产物、进度文本在 `MARK` 之前 |
| C3 | 失败路径退出码必须非 0（退出码语义：0 成功 / 1 失败或取消 / 2 没跑） |
| C4 | 加密包：控制台问密码、错密码重试提示以冒号结尾 |

> **不要用 `.bat` 包一层跑这些用例。** 批处理里 cmd 会等 GUI 程序，
> 那样即使子系统改错也会「通过」。脚本里用的是 `cmd /s /c "… & echo MARK %TIME%"` 单行命令。

## UI 自动化（进度 / 取消）

| 脚本 | 覆盖 | 说明 |
|---|---|---|
| `ui_probe.ps1 -Scenario gui` | 主窗口进度文字 | 用 UI Automation 读 `MainText`，验证压缩过程中数值在变 |
| `ui_probe.ps1 -Scenario shellmenu` | 右键模式进度 + 取消 | 读进度条数值，再用窗口消息关窗，检查 7z 是否被结束、半成品目录是否被删 |
| `ui_feed_test.ps1` | 拖拽入窗（接口级） | 用 Debug 版 `--feed` 把路径交给主窗口，走投放后的 `EnqueueFiles`，再验证 7z 真的起来、进度文本在变 |

```powershell
powershell -ExecutionPolicy Bypass -File ui_probe.ps1 -Scenario gui
powershell -ExecutionPolicy Bypass -File ui_probe.ps1 -Scenario shellmenu
```

**拖拽为什么改成接口级**：主窗口是 `AllowsTransparency` 的无边框透明窗，合成鼠标拖拽进不去；
跨进程调窗口上的 `IDropTarget` 也拿不到（那个指针只在目标进程地址空间里有效）。
所以产品里留了一个 **仅 Debug 构建** 的注入开关 `--feed`，它走的是投放之后的同一条 `EnqueueFiles` 路径；
Release 构建里这段被 `#if DEBUG` 编译掉，最终产品中不存在这个开关。

## 性能基准

`run_bench.py` 跑 `cs\bench\bench.exe`，用反射直调被测程序里的热点方法。

| 编号 | 测什么 | 怎么读 |
|---|---|---|
| B1 | `HashingService.Calculate` 单文件 256MB | 跟 B2 对比：B1 ≈ B2 说明 SHA256 已到算法/IO 上限 |
| B2 | 裸 `SHA256.Create()` 流式 | 上限参照 |
| B3 | `HashingService.Calculate` 可压缩文本 | 接近真实压缩包场景 |
| B4 | `SevenZipService` 压缩 | 吞吐 |
| B5 | `SevenZipService` 解压 | 吞吐 |
| B6 | `ConfigService` 读 / 写 | per_op 毫秒 |
| B7 | `FileSystemHelper.GetSizeInBytes` 5000 文件目录 | 元数据查询开销 |
| B8 | `FileSystemHelper.GenerateTaskFolderName`（源名 + 任务类型 → 目录名） | 20 万次/秒量级 |
| B9 | `Auto7zViewModel.SetPendingFiles`（拖入接收路径） | **界面线程上那一步**，越小越好 |

**B9 是关键**：拖入一个 5000 文件的目录时，界面线程只做存在性检查，
目录大小统计移到任务线程（`PendingFile.CreateLazy` / `EnsureSizes`）。
改造前这一步会把界面冻住（约 80ms），改造后约 0.04ms。

用法：

```powershell
python run_bench.py                                  # 跑一轮，结果落临时目录
python run_bench.py --baseline bench/baseline.json   # 跟基线对比
python run_bench.py --app <Auto7z.exe>               # 指定被测程序
```

退出码 0 只代表跑完，**不设硬门槛** —— 性能基准用来观察趋势，不拿来判失败。
结果写到 `%TEMP%\Auto7zTest_data\bench\bench-out\last.json`（每次跑自动写），
**不再落进 `testtools\bench\`** —— 那里每次跑都会多出一个未跟踪文件。

`run_bench.py` 与其它四个套件一样做了数据目录隔离：它会 `isolate_data_root("bench")`
并把改道后的 env 传给 `bench.exe`。这一点对本脚本是必需的而非可选的 ——
B6 那项会反射调用 `ConfigService.Save` 共 200 次，不隔离就会把**用户真实**的
`%LOCALAPPDATA%\Auto7z\Auto7z.json` 改成默认值（Language / RuntimeMode / CompressionLevel 全被覆盖）。
要跟历史值比就自己留一份基线，再显式传进去：

```powershell
python run_bench.py --baseline bench\baseline.json
```

> `--baseline` 指到 `last.json` 自己是没有意义的：脚本先写 `last.json` 再读基线，
> 那样比的是本次结果本身，永远显示 `+0.0%`。


## 本项目的计算服务（SHA256）

`Auto7z_WPF\Auto7z_WPF\Services\Hash\HashingService.cs` 是本项目所有 SHA256 调用的唯一入口
（`SevenZipService.GenerateSHA256` 转手交给它）。调用方不要再内联第二份哈希循环。

源码层面的几条关键约定（改动时别只改一处）：

| 约定 | 含义 |
|---|---|
| `BufferSize = 1024 * 1024` | 1MB 缓冲区，顺序扫描大文件时明显快于小缓冲 |
| `UiRefreshMs = 100` | 进度回调节流 100ms |
| `FileShare.ReadWrite` | 允许读被别的进程占用的文件；代价是文件可能在读取途中被改动，所以**必须**配合下面那条指纹比对 |
| `FileOptions.SequentialScan` | 顺序扫描 |
| `"{0} *{1}"` | 输出行格式 `hash *filename` |
| `new UTF8Encoding(false)` | 写 `.sha256` 用 UTF-8 **不带 BOM**（BOM 会让不少校验解析软件把首行哈希当成无效内容） |
| 读前/读后指纹 | 每个文件读前读后各取一次 `Length + LastWriteTimeUtc`；不一致的行**照样写出**，但记进 `HashBatchResult.ChangedDuringReadFiles` 并判 `IsComplete == false`。取不到指纹算「无法判定」，不算失败。2.5.0 新增 |

静态约定证明不了**跑起来算得对**，所以另有一份运行时验证（回归第 12 项）：

```powershell
python cs\build_all.py hashprobe       # 改了探针才需要重编
```

`cs\hashprobe` 用反射直调产品程序集里的真实方法：

| 断言 | 内容 |
|---|---|
| 已删类型 | `SHA256Service` 与非泛型 `RelayCommand` **不得再存在**于程序集（2.4.0 已删除；若被加回来，本项立刻报错） |
| 算法目录 | `HashAlgorithms.All` 的算法数必须与标准值表相等（18），且两边集合**互为子集** —— 产品多一个少一个都算失败 |
| **逐算法数值** | **18 种算法各算一次**：摘要必须与独立实现（Python hashlib / zlib）算出的标准值逐字符相等，长度必须等于 `DigestBytes * 2`，行格式必须是 `hash *payload.bin`。**这是本探针存在的理由**：只验默认算法等于放掉其余 17 条路径，而哈希算错是静默的 |
| 单文件 | 返回一行、行格式 `hash *filename`、哈希等于独立计算值 |
| 多文件 | 条数、逐行哈希 |
| 目录 | 递归展开成逐文件结果；深层文件的哈希值正确 |
| 坏文件 | 读不到的文件跳过，其余照常产出（不是整体失败） |
| 进度 | 0–100 单调不减，结束时到达 100 |
| 取消 | 已取消的令牌立即中止并抛 `OperationCanceledException` |

标准值表的来源与用途：载荷固定为 ASCII `Auto7z hash algorithm probe`（28 字节），
18 个期望值由 **Python hashlib / zlib** 独立算出并写死在探针里 —— 与被测代码完全无关。
这样验的是「产品算得对不对」，不是「产品算得跟自己一样」。
覆盖的算法：md5、sha1、sha224、sha256、sha384、sha512、sha512-224、sha512-256、
sha3-224、sha3-256、sha3-384、sha3-512、blake2s-256、blake2b-256、blake2b-512、blake3、crc32、crc64。

## 空 catch 规则：可以吞，但必须写明为什么

`cs_check.py` 会把**空 catch**（只有注释、没有语句的 catch 块）分成两档：

| 形态 | 处理 |
|---|---|
| `catch { /* 删不掉不影响结果 */ }` | 已说明 → 登记，不判失败 |
| `catch { }` | 未说明 → **判失败** |

它做的是**括号配对**，`catch` 与 `}` 分行、中间只有注释的写法也照样查得出来。
说明必须写在**花括号内部**——写在 `catch` 上方不算数。

规则的含义是「异常可以吞，但必须让读代码的人看到你为什么吞」。
工具只能保证**有说明**，判断不了说明是否站得住 —— 语义仍靠评审。

跑法：

```powershell
python cs_check.py "<Auto7z_WPF源码目录>"      # 退出码 1 = 有未说明的空 catch
```

报告里 `TOTAL PROBLEMS` 只统计**未说明**的；已说明的另列在
`--- 已登记（不计失败）---` 下，末尾给 `REGISTERED: N` 计数，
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

1. **读**的一侧：`Get-Content -Raw` 在中文 Windows 上按系统 ANSI(GBK) 解码 UTF-8 字节，
   于是每个中文字符都变成两三个乱码字（`解压` → `瑙ｅ帇`）；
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

会话日志里完整记录了每一次 `edit` / `write` 的 `old_string` 与 `new_string`，
可以按顺序把它们重放到一份干净基底上，精确重建文件：

```powershell
python replay_session_edits.py <session.v4.jsonl> Auto7zViewModel.cs `
    --base <2.4.0 备份里的同名文件> --out <重建结果>
```

脚本**只读**会话日志。任一补丁找不到 `old_string` 就立即报错 ——
说明基底不对，不能糊过去。会话日志是 `.jsonl.zstd`，可以用随包发布的
`7z.exe x` 解开（`Type = zstd`）。

### 检查项与判据

| 命中 | 判失败？ |
|---|---|
| 文件不是合法 UTF-8 | 是 |
| 文件带 UTF-8 BOM | 是（项目约定无 BOM） |
| 出现 GBK 乱码特征串（`瑙ｅ帇` / `鍘嬬缉` / `鏂囦欢` …） | 是 |
| 出现 Unicode 私用区（U+E000–U+F8FF）或替换字符 U+FFFD | 是 |

私用区那一条专门针对这种损坏：GBK 把无法映射的字节塞进 PUA，
UTF-8 源文件里本不该出现这类字符。

收集源文件时排除 `bin` 与一切 `obj*` 目录（含 WPF 的 `objgui`）——
那里是 MSBuild 生成的 `.g.cs`，按设计带 BOM，不该按项目源文件来衡量。


## 外壳扩展相关的检查

右键菜单能不能出来，取决于几件事，工具分别查。

**`Auto7zShell.dll` 不在产物目录时，`run_system_test.py` 会自己构建并部署**（见 `ensure_shell_dll`）：
先调 `buildtool.py` 编出 `buildtool.exe`，再用它编组件（自动探测 VS 2022 的 `vcvars64.bat`），
最后把 `Auto7zShell\build\Auto7zShell.dll` 拷到主程序旁边。

这条能力是补上的，不是本来就有的。原先的写法是「找不到 DLL 就跳过」，
结果菜单项、作用范围、图标、完整链路这四项**长期没有真正执行过** ——
外壳扩展就在工程里，构建它只要一条命令，跳过反而给回归留了盲区。
实测：补齐之后，回归里那项「系统里无右键菜单残留注册」也随之从失败转为通过，
因为注销动作终于有了真实的 DLL 可调。

工具已经编译成二进制放在各自目录里（`cs\shellcheck\shellcheck.exe`），
不用现编。要重新编译就跑 `python cs\build_all.py`。

```powershell
$bin = "..\Auto7z_WPF\Auto7z_WPF\bin\Debug"
$clsid = "{6C3F8A21-4B7D-4E5A-9A2C-3D710E5B8841}"

# 1) 注册表: 菜单挂载点、COM 类、Approved 列表
python check_reg.py

# 2) 组件能不能建出菜单, 菜单项文字对不对
& "cs\shellcheck\shellcheck.exe" "$bin\Auto7zShell.dll" $clsid "$env:TEMP\t.txt"

# 3) 作用范围: 哪些地方该出现菜单项
& "cs\scopeprobe\scopeprobe.exe" "$bin\Auto7zShell.dll" $clsid $env:TEMP

# 4) 完整链路: Initialize → InvokeCommand → 真的产出压缩包
& "cs\dataprobe\dataprobe.exe" "$bin\Auto7zShell.dll" $clsid "$env:TEMP\t.txt"

# 5) 菜单图标
& "cs\iconprobe\iconprobe.exe" "$bin\Auto7zShell.dll" $clsid "$env:TEMP\t.txt"

# 6) 点击槽位分派: 点压缩必须 -z, 点解压必须 -uz
& "cs\menuprobe\menuprobe.exe" --style ansi         "$bin\Auto7zShell.dll" $clsid extract "$env:TEMP\t.txt"
& "cs\menuprobe\menuprobe.exe" --style unicode-null "$bin\Auto7zShell.dll" $clsid extract "$env:TEMP\t.txt"
```

`menuprobe` 末行固定输出 `MODE=<开关>`，便于脚本断言。

**为什么需要两种 `--style`**：资源管理器不保证 `lpVerbW` 有值。它可能置了
`CMIC_MASK_UNICODE`，却只填 ANSI 的 `lpVerb`。组件若不特判 `lpVerbW == NULL`，
`LOWORD(NULL)` 会等于 0，被当成「压缩」槽 —— 于是**点解压却执行压缩**，
而 `InvokeCommand` 照样返回 `S_OK`，日志与子进程全都正常。这种形态 `dataprobe` 测不到，
因为它只构造 `fMask = 0`。

这些工具都要 `Auto7zShell.dll` 跟 `Auto7z.exe` 在同一个目录（`$bin`），菜单图标要从主程序取。

**作用范围的期望值**（scopeprobe）：

| 目标 | 菜单项数 |
|---|---|
| 普通文件 | 2 |
| 普通文件夹 | 2 |
| C 盘 / D 盘根目录 | 0 |
| 回收站里的项目 | 0 |
| 虚拟路径 | 0 |

## 回归覆盖范围

一键回归除了主回归 T01–T22，还跑下面这些项：

| 项 | 工具 | 查什么 |
|---|---|---|
| 静态检查（空 catch 必须写明原因） | `cs_check.py` | 命名/类型不一致、文档标签、路径边界、空 catch、**源文件编码**（⑤ 之后新增 ⑥：非 UTF-8 / 带 BOM / GBK 乱码特征 / 私用区字符，任一命中即失败。理由见「源文件编码」一节 —— 这里真出过事故）。**未说明**的空 catch 判失败；已说明的登记计数（会随代码增减，以报告里的 `REGISTERED: N` 为准） |
| 命名风格一致 | `namecheck.py` | 字段/常量/属性/方法/局部变量各自的风格，**判失败** |
| region 结构一致 | `regioncheck.py` | 配对、嵌套 ≤1、跨度 ≤150 行 |
| 手工诊断工具均可执行 | `manual_tools_check.py` | 把 `check_reg` / `diff_reg` / `ack_negative_test` / `raw_pipe_test` / `mutation_runner` / `replay_session_edits` 这 6 个**只能手工敲**的工具串起来跑一遍，**只验「还跑得起来」**（退出码在允许集合内、无未处理异常），**不在回归里复制它们各自的业务判据**。加这一项的理由：这些工具从未进入任何自动化，历史上出现过「19 个工具零引用，其中 4 个一调用就 NameError 崩溃」，坏了没人知道 |
| 行为约束成立 | `behaviorcheck.py` | BC1–BC32，32 条关键行为断言。BC14–BC18 是 2.5.4 产物丢失路径的守卫；BC19 守「准备中」文案；BC20–BC22 守「崩溃恢复不许删完整归档 / 查不清不许当损坏 / 首次运行无组件也要能清理」；BC23–BC28 与 BC30 是**看门狗**的结构守卫（只在建锁后启动 / 破坏环变量双向一致 / 整份包在 `#if WATCHDOG_ENTRY` 里 / 不依赖产品类型 / 只写问题日志）；BC29、BC31、BC32 钉住三个 exe 各自的图标声明。**注意这一项只能证明「源码里写着这句话」**，运行时行为由 `watchdog_test.py` 覆盖 |
| 破坏性操作防护完好 | `guardcheck.py` | `safe_ops.py` 的四条规则还在不在、拿真实危险输入实测拦不拦得住 |
| 三语词典键集合一致 | `find_dead2.py` | 各语言键数相等且无「多出」的键 |
| 残留目录归属校验 | `ownership_check.py` | 崩溃恢复的删除白名单：名字符合产物格式且带本次 `JobId` 标记的目录才允许清理；无标记、`JobId` 不匹配、标记是链接一律保留。夹具用的目录名必须符合 **`<源名>_<压缩文件\|解压文件>_<16 位 hash>`** —— 按「43 个字符」之类旧长度判据识别会在格式变更后静默匹配不到，从而报出一个并未赢得的通过 |
| 提示文案质量 | `tipcheck.py` | `Tip_*` 文案的**内容**质量：显示宽度是否超阈值（默认 200，CJK 记 2）、有无空文案 / 真实换行符 / 连续空格手工折行 / 英文里的无空格长串、三语 `Tip_*` 键集合是否一致、中英标点风格是否各自统一。**为什么单列一项**：`langkeycheck` 只验键在不在、`uiwidth` 只验控件上的可见文案，两边都不管 tooltip —— 英文提示涨到 150+ 字符也没人发现，而 WPF 用纯字符串设 tooltip 时默认模板 `TextWrapping=NoWrap`，会拉成一条读不完的长条。产品侧已改成显式 `TextBlock + Wrap + MaxWidth=340`，这一项负责守住「别再把长文案塞回来」 |
| 外壳扩展注册/注销契约 | `shellreg_check.py` | 注册写 Approved 的 hive 与注销删的必须是**同一个**（B02 的回归保护） |
| 改名无残留且引用一致 | `renamecheck.py` | 旧名清零、新名在 XAML 有定义且被引用、控件名不带错的类型词（B04 的回归保护） |
| 递归删除守卫运行时验证 | `cs\guardprobe` | **反射直调**守卫方法，拿真实路径验证它真的拦得住 —— 守卫「写了但不生效」只有这条能查出来。共 26 条断言，分三组：(a) 递归删除守卫 12 项（数据目录本身/子目录应放行；根目录/无关路径/空串/null/`..` 越界应拦住）；(b) 2.5.0 写盘边界 `FileSystemHelper.IsUnderDirectory` 11 项 —— 目录本身、直接子文件、深层子文件、仍在根下的 `..`、大小写翻转路径应放行；名字把根当后缀的兄弟目录（`根X` vs `根\`）、越出根的 `..`、无关绝对路径、空/null 路径与空根应拒绝；(c) 2.5.0 体积统计 `GetSizeInBytesDetailed` 3 项 —— 正常目录的字节数与 `skipped` 必须准确（遍历写错会直接体现成字节数不对），不存在的路径必须回 -1。**每个方向都断言**，守卫无法靠「永远给同一个答案」通过 |
| 结果颜色契约运行时验证 | `cs\resultprobe` | **反射建** `Auto7zViewModel`、调 `SetResult`，在 `PropertyChanged` 回调里查：通知的属性名是不是 `ResultText`（`SetProperty` 靠 `[CallerMemberName]`，从方法里调用会把名字写成方法名）、通知到来时 `IsResultFailed` 是不是已经是新值（决定红字/绿字）、文本没变时是不是照样通知。静态检查报不出这三点 |
| 首击有效性与自绘按钮的键盘激活 | `cs\dragprobe` | 六组，全部走进程内判定（合成鼠标输入在锁屏/无交互桌面上送不到被测窗口）。**(A)** 反射调 `WindowHelper.IsInteractive`：按钮模板里的内部元素、标题、最小化/关闭的 `Path` 必须判为**不拖动**，而 `RootGrid` 空白处必须**仍可拖动** —— 两个方向都断言，「永远判可交互」与「永远判不可交互」都会失败。**(A2)** 内联复现**旧**判定并断言它误判（当前 3/3），这是探针区分力的来源；没有它，`[A]` 通过只说明新代码自洽。**(B)** 合成按下后必须立即返回（不进模态移动循环）。**(C)** 标题回车/空格切换模式面板并切回、最小化回车生效。**(D)** 面板展开时三个模式按钮加标题/最小化/关闭都在 Tab 走查里。**(E)** 进度窗无 `InputBindings`，走补发按下/抬起的回退路径激活。**注意 `[B]` 里的旧行为对照在锁屏环境下不具备区分力**，报告里如实写成「否」而不是当作通过 |
| Tab 覆盖与顺序 | `cs\taborder` | 静态扫描 + **运行时焦点走查**双份。静态侧按 `TabIndex` 排序打印，并报出同页重号（WPF 对同号控件按可视化树先后决定顺序，与视觉顺序无关，是「Tab 跳着走」的典型来源）；运行时侧真的调 `MoveFocus(Next)` 走一圈，断言**每个可见可聚焦控件都走到了**、环内无重复。非 `Control` 的自绘站点（`Grid`/`TextBlock` 加 `KeyboardNavigation.TabIndex`）一并纳入 —— 只认 CLR 的 `TabIndex` 会让这些站点打印成 `-1`、从而**看不见**编号是否正确。覆盖五个窗口：主窗口 23 站、消息 4、密码 5、关于 4、进度 3 |
| 本项目计算服务运行时验证 | `cs\hashprobe` | **反射直调** `HashingService`：**18 种算法逐一**比对独立算出的标准摘要（值 + 长度 + 行格式），另验目录递不递归、坏文件跳不跳过、进度单不单调、取消响不响应；并断言已删的 `SHA256Service` 与非泛型 `RelayCommand` 不在程序集里。**为什么必须逐算法**：产品支持 18 种摘要，只验 SHA-256 时其余 17 条是黑的，而算错不报错、校验文件照样生成 |
| 系统里无右键菜单残留注册 | 注册表查询 | 测试不往系统里留注册 |

静态检查（`cs_check.py ⑤`）只看删除点前有没有写边界校验的**关键字**，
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
| T22 | 便携模式：目录搬迁（勾选 / 取消） |

## shellproto 覆盖范围

| 编号 | 内容 |
|---|---|
| T1 | 共享内存传多个文件（`#映射名:字节数:事件名`） |
| T2 | 200 个文件 —— 命令行放不下的场景 |
| T3 | 模式开关 `-z` / `-uz` / `-a` |
| T4 | 直接给路径（不带共享内存标记） |
| T5 | 单实例：第二个实例交接后自己退出 |

### 等待方式：条件等待，不是固定睡眠

2.5.0 之前，T1–T4 每一档都是 `Sleep(6000)` → 没退出就 `Kill` → `Sleep(800)` → 才去日志里找
「共 N 个文件」那一行。**这条链上每一步都是赌**：机器一忙，或者只是 T2 的 200 个文件稍慢，
进程会在写出那行日志之前被杀掉 —— 于是日志里读到 0 个文件，一个完全正常的产品被判成
「没有收到文件」。这就是「`shellproto` 有一个无法复现的偶发失败」的真正来源：
它测的其实是「6 秒内能不能跑完」，而不是「共享内存传参是否正确」。

现在改成 `WaitForReceivedCount`：每 200 ms 读一次日志增量，凑够期望值立刻继续；
进程自己退出就再等 300 ms 让最后一波落盘后收尾；只有真的等满 20 秒才 `Kill`。
判定条件仍是原来那一条，只是不再附带一个隐含的时间上限。

## cmdline_test 覆盖范围

| 编号 | 内容 |
|---|---|
| T1 | `-h` 显示用法，退出码为 0，说明里要列全 `-a` / `-z` / `-uz` / `-r` / `-ur` / `-h` |
| T2 | 三种模式开关：`-z` 与 `-a` 产出压缩包，`-uz` 不产出 |
| T3 | 不带模式开关 → 按自动模式处理 |
| T4 | 拖到 exe 图标（等价于命令行传路径） |
| T5 | 多个文件一次传入 |
| T6 | `-r` / `-ur` 被识别成开关，不被当成文件路径（**不真的执行注册**，在隔离副本里跑） |
| T7 | 未知开关 `-X` 必须报错、退出码 2、且不产出压缩包（原先产品会静默忽略并返回 0） |

## 注意事项

- **不要再写死绝对路径**。项目曾把所有检查脚本的默认路径钉在
  `C:\Users\...\Desktop\VSProject\Auto7z Project\...` 上，换一台机器就
  `SystemExit(2)`；更糟的是「路径不存在 → 扫到 0 个文件 → 什么都不报 →
  退出码 0」，把「没检查」伪装成「通过」。现在统一走 `projectpaths.py`：

  - 默认值由 `projectpaths.project_root()` 从脚本位置向上找（认
    `Auto7z_WPF` 与 `testtools` 并列的那一层），可用 `AUTO7Z_PROJECT_ROOT`
    或命令行第一个参数覆盖；
  - **空扫描防护：`guard_scan()` 已经写好，但还没接满。**
    `projectpaths.guard_scan()` 的语义是「扫描结果为空 → 以退出码 2 结束」，
    注释里也点明了理由（扫到 0 个文件不等于检查通过）。但它目前**只在
    `projectpaths.__all__` 里出现，没有任何脚本调用它**，所以实际效果分两档：

    | 行为 | 脚本 | 扫到 0 个文件时 |
    |---|---|---|
    | **已正确拒绝** | `deadcode.py` `tipcheck.py` `shellreg_check.py` `guardcheck.py` | **exit 2**（自己实现了目录/文件存在性校验） |
    | **仍会报通过** | `cs_check.py` `namecheck.py` `regioncheck.py` `find_dead2.py` `nullscan_check.py` `behaviorcheck.py`* `cleanlinesscheck.py` `cleanliness2_check.py` `orphan_check.py` `coupling_check.py` | **exit 0**，输出「PASS」/「全部一致 ✓」/「TOTAL PROBLEMS: 0」 |

    > \* `behaviorcheck.py` 传空目录时返回 exit 1（它的字面量断言查不到目标，反而报了「被破坏」），
    > 也算**没有**把空扫当通过，但报的是「失败」而非「路径错误」，归因不准。

    **这意味着**：只要路径配错（例如把 `PROJECT_ROOT` 指向一个空目录），
    上表第二档的 10 个检查器会一路绿灯。它们目前**依赖调用方传对路径**，
    而不是自己保证「扫到东西了」。要彻底堵住这个口子，需要给这 10 个脚本
    在 `main()` 拿到 `sources` 之后加一行 `projectpaths.guard_scan(sources)`。
    这条按「现状如实记录」处理，**未改动任何测试脚本**；
    想收口时按上表逐个接入即可。
  - `regress.py` 按 `PROJECT / "bin" / "<config>" / "Auto7z.exe"` 定位被测程序；
  - `find_dead2.py`、`cs_check.py`、`namecheck.py`、`regioncheck.py`、`behaviorcheck.py`、`shellreg_check.py`、`renamecheck.py`、`tipcheck.py` 都可以传路径参数，默认指向当前工程。
    `tipcheck.py` 两种入参都收：传产品源码根（和其它工具一致），或传 `--dir <语言词典目录>`；
    阈值可用 `--max-width` 调整，`--json` 给机器可读输出。
- **控制台输出的编码跟着控制台代码页走**，不固定是 GBK：
  父 cmd 默认 936(GBK)，用了 `chcp 65001` 就是 UTF-8。
  解码要两种都试（见 `run_system_test.py` 里的 `decode_console`），
  写死一种会在另一种环境下全是乱码。
- **入口分成两个 exe**：`Auto7z.exe` 只做命令行（不带参数时打印用法并以退出码 2 结束），
  `Auto7zGUI.exe` 只做图形（双击 / 开始菜单 / 右键 / 拖拽）。
  `run_regress.py` 与 `shellproto` 已按入口选 exe：需要「启动一次让它重建配置」的用例走图形入口。

  **第三个 exe 是 `Auto7zWatchdog.exe`**，它不该被测试当成「被测程序」——
  它是被测对象，由 `watchdog_test.py` 专门覆盖。其它套件跑任务时它会自动出现，
  所以凡是**不测看门狗**的场景都要设 `AUTO7Z_NO_WATCHDOG=1` 把它抑制掉，
  否则「残留是谁清的」不可归因（恢复实例与测试自己的重启会抢同一把锁）。

  **但带开关参数时两个入口走同一条命令行管道**：图形入口会先 `AttachConsole` 借到父控制台，
  再执行与命令行入口完全相同的 `RunConsolePipeline`。所以测开关行为时两个 exe 可以直接互换——
  这正是「命令行语义只有一处实现」的验证方式（见 `heuristic_probe.py` 里对 `-X` 的双入口对照）。
  借不到控制台时（双击启动）字面输出会落空，但退出码依然正确。
- **命令行模式不弹界面**：多文件压缩的「是否合并」改成在控制台里问，
  读不到输入时按「合并」处理，不会卡住。回归脚本用 `stdin=DEVNULL` 断开输入。
  同理，命令行模式**失败时也只往控制台写一行文字，不弹窗**。
- **右键菜单注册要管理员权限**。COM 只认 `HKCR\CLSID`，写 `HKCU` 不生效。
  用 `Auto7z.exe -r` 注册、`-ur` 注销，权限不够会弹 UAC 提权。
  测试**不碰**这两个动作（见上面「跑测试会不会弹 UAC」）。
- **Approved 列表必须写 HKLM**。写在 HKCU 的话资源管理器会静默禁用这个扩展，
  右键菜单完全不出现，而且没有任何错误提示。
- **菜单挂载点要写 `HKLM\Software\Classes`**，不能写 `HKEY_CLASSES_ROOT` 的 `*` 下面，
  那样写会被系统拒绝（错误 5）。
- **注册完要通知资源管理器**，不然它还拿着启动时缓存的列表。程序里已经调了
  `SHChangeNotify(SHCNE_ASSOCCHANGED)`；手工改注册表后要自己发这个通知。
- **`QueryContextMenu` 的返回值是加进去的菜单项个数**，不是 `S_OK`。
  返回 0 等于告诉资源管理器「没有菜单项」。
- **C++ 多重继承下 `QueryInterface` 要按接口分别返回指针**。
  `IContextMenu` 和 `IShellExtInit` 在对象里的偏移不同，
  一律返回 `IContextMenu` 的地址会让资源管理器调错函数、静默禁用扩展。
- 部署 dll 后如果菜单没出现，先重启一下资源管理器。
- 测试前先清掉 `%LOCALAPPDATA%\Auto7z\7-Zip` 里的假组件：
  假组件会让 7z.exe 报「不支持的 16 位应用程序」。
  应用已能自愈（组件大小与资源不符会自动重新释放），但测试拿到的是失败结论。
- **7-Zip 组件会被别的测试清空**：回归里的便携模式测试会清掉数据目录，
  组件跟着一起没掉。`splitvol_test.py` 现在会先跑一次无足轻重的压缩让它自行重新释放
  （缺失时你会在输出里看到「组件缺失，先跑一次任务」），不再直接报错退出。
  其它脚本如果也依赖组件，请照这个模式加一次预热，别让人误判成产品缺陷。
- `regress.py` 的 `close_gracefully` 会先等程序自己结束；
  还在跑说明是界面模式，才发 WM_CLOSE 让它保存配置再退。

## 自动化做不到的部分

物理鼠标模拟、UIAutomation `Invoke` 都试过，进不去；UAC 提示框也点不了，
所以下面几项**必须人工点**：

1. **资源管理器右键菜单** —— 右键文件看是否出现「用 Auto7z 压缩 / 用 Auto7z 解压」
2. **多选** —— 选中 3 个文件点「用 Auto7z 压缩」，应只开一个进程，合成一个包
3. **UAC 提权** —— 跑 `Auto7z.exe -r` 是否弹出 UAC，确认后注册是否成功
4. **便携模式** —— 勾选便携模式，数据目录应搬到程序旁的 `.config\Auto7z`，右键菜单应消失；取消后应搬回并恢复注册，且 `.config` 被删除（否则下次启动会被判回便携）
5. **交互问答** —— 命令行模式读不到输入时默认合并，确认这符合预期
6. **单实例** —— Auto7z 开着时再右键，文件应交给已有窗口排队处理
7. **右键菜单模式不弹主窗口** —— 右键压缩时只应出现小进度窗口，不应冒出主窗口
8. **命令行模式不弹窗** —— 命令行下失败时应只在控制台出现一行文字，不应弹出错误窗体
9. **自动排队（连续右键）** —— 任务运行中再右键一次，第二批应在第一个任务结束后自动接着跑
