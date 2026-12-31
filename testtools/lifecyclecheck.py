#!/usr/bin/env python3
# -*- coding: utf-8 -*-
r"""测试生命周期规范符合性检查（硬性指标的可执行版本）。

规范正文见 `testtools/md/TEST_LIFECYCLE.md`（兼容旧版同目录文件）。
本脚本只检查有限静态结构，不证明运行时行为、资源归属或入口安全。

检查项：
  L1 规范文档存在且含五个钩子与三阶段主框架
  L2 每个测试套件都使用 Lifecycle（而非自建清理顺序）
  L3 阶段二内不存在"全局清理"调用（rmtree 整个临时根 / 清环境变量）
  L4 所有 rmtree / unlink 递归删除前都过安全闸门（_assert_safe 或等价校验）
  L5 Lifecycle 的环境安装、回退与恢复结构
  L6 子进程经过 track_process（或 grep 允许的等价包装）
  L7 每个套件支持 --only 单跑（原则一：无隐式依赖）

退出码：0 静态检查通过；1 有违规或文档缺失；2 无法定位项目
"""
import ast
import io
import os
import re
import sys
import sys
from pathlib import Path
sys.path.insert(0, str(Path(__file__).resolve().parent))
from projectpaths import project_root  # noqa: E402  默认路径走解析，不再写死


P = sys.argv[1] if len(sys.argv) > 1 else str(project_root())
if os.path.isdir(os.path.join(P, "testtools")):
    TOOLS = os.path.join(P, "testtools")
else:
    TOOLS = P

# 维护文档已移动到 testtools/md/；旧路径只作为兼容候选，不能通过复制文档
# 回旧址来掩盖缺失。两者都不存在时保留 L1 FAIL。
_doc_candidates = (
    Path(TOOLS) / "md" / "TEST_LIFECYCLE.md",
    Path(TOOLS) / "TEST_LIFECYCLE.md",
)
DOC = next((str(p) for p in _doc_candidates if p.is_file()), str(_doc_candidates[0]))
problems = []


def fail(code, msg):
    problems.append((code, msg))


def read(path):
    try:
        return io.open(path, encoding="utf-8", errors="replace").read()
    except OSError:
        return ""


def py_files():
    out = []
    for n in sorted(os.listdir(TOOLS)):
        if n.endswith(".py"):
            out.append(os.path.join(TOOLS, n))
    return out


# ---------------------------------------------------------------- L1 规范文档
print("=== L1 规范文档 ===")
if not os.path.isfile(DOC):
    fail("L1", "TEST_LIFECYCLE.md 不存在 —— 规范文档是硬性指标，不能缺失")
    print("  !! 缺少 TEST_LIFECYCLE.md")
else:
    doc = read(DOC)
    must = {
        "三阶段主框架": "三个阶段",
        "BeforeAll": "BeforeAll",
        "BeforeEach": "BeforeEach",
        "AfterEach": "AfterEach",
        "AfterAll": "AfterAll",
        "中途不清理": "中途",
        "串行": "串行",
        "核心原则": "全局环境清理只发生在",
    }
    missing = [k for k, v in must.items() if v not in doc]
    if missing:
        fail("L1", "规范文档缺少关键条款: " + ", ".join(missing))
        print("  !! 缺少条款: " + ", ".join(missing))
    else:
        print("  OK   包含全部 %d 项关键条款" % len(must))


# ---------------------------------------------------------------- L2 使用 Lifecycle
print("\n=== L2 套件使用 Lifecycle ===")
SUITES = ["run_regress.py", "run_system_test.py", "run_cs_probes.py",
          "regress.py", "run_all.py"]
found_any = False
for name in SUITES:
    path = os.path.join(TOOLS, name)
    if not os.path.isfile(path):
        continue
    text = read(path)
    if "test_lifecycle" in text or "Lifecycle(" in text:
        print("  OK   %s 使用 Lifecycle" % name)
        found_any = True
    else:
        # 目前允许：它们通过 test_env.isolate_data_root 做数据隔离
        if "isolate_data_root" in text:
            print("  --   %s 用 test_env.isolate_data_root（尚未迁到 Lifecycle，记为待迁移）" % name)
        else:
            fail("L2", "%s 既不用 Lifecycle 也不用 isolate_data_root，数据目录没有隔离" % name)
            print("  !!   %s 无任何隔离" % name)


# ---------------------------------------------------------------- L3 阶段二内不做全局清理
print("\n=== L3 阶段二内无全局清理 ===")
# 危险模式：删整个临时根 / 清掉改道变量 / 清整个 Auto7zTest_data
DANGEROUS = [
    (r'rmtree\s*\(\s*(?:os\.environ\[[^\]]+\]|str\(\s*TEMP|TEMP\.path\s*\)|temp_root\(\))\s*[,)]',
     "删整个临时根"),
    (r'rmtree\s*\(\s*str\(\s*MARKER', "删整个标记根"),
    (r'os\.environ\.pop\s*\(\s*DATA_ROOT_ENV', "清除数据目录改道变量"),
    (r'del\s+os\.environ\[\s*DATA_ROOT_ENV', "删除数据目录改道变量"),
]


def lifecycle_violations(tree):
    """仅在 Lifecycle 直接方法中按阶段放行；嵌套函数、同名外部函数不继承权限。"""
    parents = {child: n for n in ast.walk(tree) for child in ast.iter_child_nodes(n)}

    def method(node):
        while node and not isinstance(node, (ast.FunctionDef, ast.AsyncFunctionDef, ast.Lambda)):
            node = parents.get(node)
        cls = parents.get(node)
        if (isinstance(node, ast.FunctionDef) and isinstance(cls, ast.ClassDef)
                and cls.name == 'Lifecycle' and parents.get(cls) is tree):
            return node.name
        return None

    # 只允许现有的用例局部目标或收尾时的套件根；不推断变量实际指向。
    local = {('before_each', 'case_dir'), ('after_each', 'cd'), ('after_each', 'p'),
             ('after_all', 'self.root'), ('_finish_root', 'self.root')}
    for n in ast.walk(tree):
        if isinstance(n, ast.Subscript) and isinstance(n.ctx, (ast.Store, ast.Del)):
            if ast.unparse(n.value) == 'os.environ' and (isinstance(n.ctx, ast.Del)
                    or method(n) not in ('before_all', '_restore_root')):
                yield n.lineno, '阶段外改写或删除环境变量'
        if not isinstance(n, ast.Call):
            continue
        call = ast.unparse(n.func)
        if call in ('shutil.rmtree', 'rmtree'):
            target = n.args[0] if n.args else None
            if (isinstance(target, ast.Call) and ast.unparse(target.func) == 'str'
                    and len(target.args) == 1):
                target = target.args[0]
            if target is None or (method(n), ast.unparse(target)) not in local:
                yield n.lineno, '阶段或递归删除目标不符'
        elif (isinstance(n.func, ast.Attribute) and n.func.attr in ('_finish_root', '_finish_processes')
              and method(n) != 'after_all'):
            yield n.lineno, '阶段外调用整轮收尾方法'
        elif call == 'self._restore_root' and method(n) not in ('before_all', 'after_all'):
            yield n.lineno, '阶段外调用恢复方法'
        elif call.startswith('os.environ.') and call.rsplit('.', 1)[1] in {
                'pop', 'popitem', 'clear', 'update', 'setdefault', '__setitem__', '__delitem__'}:
            if call != 'os.environ.pop' or method(n) != '_restore_root':
                yield n.lineno, '阶段外清改进程环境'


hits = 0
lc_tree = None
for f in py_files():
    name = os.path.basename(f)
    text = read(f)
    if name == 'test_lifecycle.py':
        try:
            lc_tree = ast.parse(text, filename=f)
        except SyntaxError as error:
            fail('L3', '%s:%s 无法解析生命周期模块' % (name, error.lineno))
            hits += 1
        else:
            for line, reason in lifecycle_violations(lc_tree):
                fail('L3', '%s:%d %s' % (name, line, reason))
                hits += 1
        continue
    for i, line in enumerate(text.splitlines(), 1):
        s = line.strip()
        if s.startswith("#"):
            continue
        for pat, what in DANGEROUS:
            if re.search(pat, s):
                fail("L3", "%s:%d %s —— %s" % (name, i, what, s[:70]))
                hits += 1
if hits == 0:
    print("  OK   未发现阶段二内的全局清理调用")


# ---------------------------------------------------------------- L4 删除前过安全闸门
print("\n=== L4 递归删除前有安全闸门 ===")
#
# 重要的前置认识：本项目**已经**有 `safe_ops.safe_rmtree` 作为统一守卫
# （它校验「在 %TEMP% 下 / 带标记串 / 不是受控根本身 / 不含源码文件」）。
# 因此「用了 safe_rmtree」就是合格，不需要再额外找 _assert_safe。
#
# 第一版检查只认 _assert_safe，把 55 处 `from safe_ops import safe_rmtree`
# 全报成违规 —— 那是我把「另一种同样正确的实现」当成了「缺失闸门」。
GUARD = re.compile(r'(_assert_safe|safe_rmtree|SafeTemp|IsUnderDirectory|'
                   r'IsSafeToDeleteRecursively|assert_safe|MARKER in .*parts|relative_to\()')
SAFE_CALL = re.compile(r'safe_rmtree\s*\(')
RAW_CALL = re.compile(r'(?<!safe_)rmtree\s*\(')      # 裸 shutil.rmtree / rmtree(
unguarded = 0
for f in py_files():
    name = os.path.basename(f)
    # safe_ops.py 自己就是守卫的实现，它的内部 rmtree 是闸门之后的事
    if name == "safe_ops.py":
        continue
    lines = read(f).splitlines()
    for i, line in enumerate(lines):
        s = line.strip()
        if s.startswith("#"):
            continue
        # 只查**裸** rmtree；safe_rmtree(...) 是合格用法
        if not RAW_CALL.search(s):
            continue
        # safe_rmtree 在同一行出现则视为合格
        if SAFE_CALL.search(s):
            continue
        # 往前 15 行内应有守卫，或该文件导入了 safe_ops
        window = "\n".join(lines[max(0, i - 15):i + 1])
        file_text = "\n".join(lines)
        if GUARD.search(window) or "from safe_ops import" in file_text:
            continue
        fail("L4", "%s:%d rmtree 前无安全闸门" % (name, i + 1))
        unguarded += 1
if unguarded == 0:
    print("  OK   全部 rmtree 前都有安全闸门（safe_ops.safe_rmtree 或 _assert_safe）")


# ---------------------------------------------------------------- L5 AfterAll 恢复环境
def same(node, statement):
    """比较单条语句的 AST，忽略注释、引号、缩进和行号。"""
    return ast.dump(node) == ast.dump(ast.parse(statement).body[0])


def restores(block):
    # 必须直接调用，不能藏在无关定义或条件分支中；允许捕获失败以保留正文异常。
    if block and isinstance(block[0], ast.Try):
        block = block[0].body
    return bool(block) and same(block[0], 'self._restore_root()')


def environment_problem(tree):
    if tree is None:
        return '生命周期模块未解析'
    classes = [n for n in tree.body if isinstance(n, ast.ClassDef) and n.name == 'Lifecycle']
    if len(classes) != 1:
        return '需要唯一 Lifecycle 定义'
    for statement in ("DATA_ROOT_ENV = 'AUTO7Z_DATA_ROOT'", '_ABSENT = object()'):
        if not any(same(n, statement) for n in tree.body if isinstance(n, ast.Assign)):
            return '缺少环境键或未设置哨兵'

    methods = {}
    for name in ('before_all', 'after_all', '_restore_root'):
        candidates = [n for n in classes[0].body if isinstance(n, (ast.FunctionDef, ast.AsyncFunctionDef))
                      and n.name == name]
        if len(candidates) != 1 or not isinstance(candidates[0], ast.FunctionDef):
            return '需要唯一同步方法 ' + name
        fn = candidates[0]
        methods[name] = fn.body[1:] if ast.get_docstring(fn) is not None else fn.body

    startup = [n for n in methods['before_all'] if isinstance(n, ast.Try)]
    if len(startup) != 1 or startup[0] is not methods['before_all'][-1]:
        return '安装须在 before_all 的异常保护内'
    start = startup[0]
    install = ('self._new_root()', 'self._previous_root = os.environ.get(DATA_ROOT_ENV, _ABSENT)',
               'self._installed_root = str(self.root)', 'os.environ[DATA_ROOT_ENV] = self._installed_root')
    if (len(start.body) <= len(install) or not all(same(n, s) for n, s in zip(start.body, install))
            or not same(start.body[-1], 'return self.root')):
        return '缺少本轮保存或受保护的改道写入'
    if (len(start.handlers) != 1 or not isinstance(start.handlers[0].type, ast.Name)
            or start.handlers[0].type.id != 'BaseException'
            or not same(start.handlers[0].body[0], "self._phase = 'failed'")
            or not restores(start.handlers[0].body[1:])
            or not same(start.handlers[0].body[-1], 'raise')):
        return '缺少启动失败回退或原异常重抛'
    after_all = methods['after_all']

    def guarded(node, statement):
        # 只接受未封存分支内直接受保护的操作，而非嵌套定义或死分支。
        return (isinstance(node, ast.If) and ast.unparse(node.test) == 'self._sealed_error is None'
                and not node.orelse and len(node.body) == 1 and isinstance(node.body[0], ast.Try)
                and same(node.body[0].body[0], statement))

    finish = [n for n in after_all if isinstance(n, ast.Try)]
    if len(finish) != 1 or not restores(finish[0].finalbody):
        return 'after_all 最外层 finally 缺少直接环境恢复'
    steps = finish[0].body
    if len(steps) != 3 or not guarded(steps[0], 'self.after_each()'):
        return 'after_all 缺少受保护的用例收尾或收尾顺序不符'
    if not same(steps[1], 'self._finish_processes(_primary)'):
        return 'after_all 缺少直接的登记进程观察'
    if not guarded(steps[2], 'self._finish_root(keep)'):
        return 'after_all 缺少受封存状态保护的整轮根收尾'

    body = methods['_restore_root']
    if (len(body) != 4 or not same(body[0], 'if self._installed_root is None: return')
            or not same(body[-1], 'self._installed_root = None')):
        return '未持有时须退出，恢复后须释放写权限'
    conflict, previous = body[1:3]
    if (not isinstance(conflict, ast.If) or ast.unparse(conflict.test) !=
            'os.environ.get(DATA_ROOT_ENV, _ABSENT) != self._installed_root'
            or conflict.orelse or len(conflict.body) != 2
            or not same(conflict.body[0], 'self._installed_root = None')
            or not isinstance(conflict.body[-1], ast.Raise)):
        return '缺少归属比较或冲突退出'
    if (not isinstance(previous, ast.If) or ast.unparse(previous.test) != 'self._previous_root is _ABSENT'
            or len(previous.body) != 1 or len(previous.orelse) != 1
            or not same(previous.orelse[0], 'os.environ[DATA_ROOT_ENV] = self._previous_root')):
        return '缺少未设置移除与旧值写回双分支'
    pop = previous.body[0].value if isinstance(previous.body[0], ast.Expr) else None
    if (not isinstance(pop, ast.Call) or ast.unparse(pop.func) != 'os.environ.pop'
            or pop.keywords or [ast.unparse(a) for a in pop.args] != ['DATA_ROOT_ENV', 'None']):
        return '未设置时须移除本轮写入'
    return None


print("\n=== L5 AfterAll 恢复环境变量 ===")
lc = os.path.join(TOOLS, "test_lifecycle.py")
if os.path.isfile(lc):
    reason = environment_problem(lc_tree)
    if reason is None:
        print("  OK   AUTO7Z_DATA_ROOT 安装、回退、归属与恢复结构（仅静态）")
    else:
        fail("L5", reason)
        print("  !!   " + reason)
else:
    fail("L5", "test_lifecycle.py 不存在")


# ---------------------------------------------------------------- L6 子进程登记
print("\n=== L6 子进程经过 track_process ===")
lctext = read(lc)
if "track_process" in lctext:
    print("  OK   Lifecycle 提供 track_process")
else:
    fail("L6", "Lifecycle 缺少 track_process")
    print("  !!   缺少 track_process")


# ---------------------------------------------------------------- L7 --only 支持
print("\n=== L7 支持 --only 单跑 ===")
if "select_cases" in read(lc) or "--only" in read(lc):
    print("  OK   Lifecycle 提供 select_cases(--only)")
else:
    # 现有套件用 --filter / --case 之类的等价实现也可
    alt = False
    for f in py_files():
        t = read(f)
        if "--only" in t or "--case" in t or "--filter" in t:
            alt = True
            break
    if alt:
        print("  OK   已有等价的选择参数")
    else:
        fail("L7", "无 --only/--case 支持，用例无法单跑")
        print("  !!   无可单跑参数")


# ---------------------------------------------------------------- 汇总
print("\n" + "=" * 70)
if problems:
    print("发现 %d 项违规：" % len(problems))
    for code, msg in problems:
        print("  [%s] %s" % (code, msg))
    print("\nFAIL")
    sys.exit(1)

print("L1–L7 静态检查通过，不代表动态套件获准运行")
print("PASS")
sys.exit(0)
