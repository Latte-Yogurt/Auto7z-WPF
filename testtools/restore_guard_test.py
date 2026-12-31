#!/usr/bin/env python3
"""离线配置回归。只加载无顶层动作的 Guard；两个真实套件入口禁止导入/调用。"""
import ast
import contextlib
import importlib.util
import io
import json
import os
from pathlib import Path
import sys
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch


HERE = Path(__file__).resolve().parent


def guard_module():
    spec = importlib.util.spec_from_file_location("_isolated_guard", HERE / "config_guard.py")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def adapter(suite, env):
    """抽取准备到汇总的控制流及纯配置方法。无入口前缀、套件 import、进程或业务实现。"""
    path = HERE / ("combo_matrix_test.py" if suite == "combo" else "huge_file_test.py")
    nodes = ast.parse(path.read_bytes(), filename=str(path)).body
    main = next(n for n in nodes if isinstance(n, ast.FunctionDef) and n.name == "main")
    start = next(i for i, n in enumerate(main.body) if isinstance(n, ast.Try)
                 and any(isinstance(c, ast.Call) and ast.unparse(c.func) == "ConfigGuard"
                         for c in ast.walk(n)))
    main.name = "controlled_segment"
    main.body = main.body[start:]
    init = next(n for n in nodes if isinstance(n, ast.Assign)
                and ast.unparse(n.targets[0]) == "diagnostics")
    env["SuiteDiagnostics"] = guard_module().SuiteDiagnostics
    selected = [init, main]
    if suite == "combo":
        selected.extend(n for n in nodes if isinstance(n, ast.FunctionDef)
                        and n.name in ("case_env", "write_cfg"))
    else:
        product = next(n for n in nodes if isinstance(n, ast.ClassDef) and n.name == "Product")
        product.body = [n for n in product.body if isinstance(n, ast.FunctionDef)
                        and n.name in ("__init__", "env", "write_config")]
        selected.append(product)
    tree = ast.Module(body=selected, type_ignores=[])
    for node in ast.walk(tree):
        if isinstance(node, (ast.Import, ast.ImportFrom)) or (
                isinstance(node, ast.Name) and node.id in {"subprocess", "kill_products", "ctypes"}):
            raise AssertionError("非隔离操作进入测试片段")
    exec(compile(tree, str(path), "exec"), env)
    return env["controlled_segment"]


class Fixture(unittest.TestCase):
    def create_base(self, parent):
        tmp = tempfile.TemporaryDirectory(prefix="restore-guard-", dir=parent)
        self.addCleanup(tmp.cleanup)
        self.base = Path(tmp.name)

    def setUp(self):
        self.mod = guard_module()
        parent = Path(os.environ["TEMP"]).absolute()
        self.mod._check_chain(parent)
        self.create_base(parent)
        self.exe = self.base / "bin" / "placeholder.exe"
        self.exe.parent.mkdir()
        self.exe.touch()  # 不可执行空占位，不启动任何程序
        self.guard_error = self.mod.ConfigGuardError
        self.use_suite("hugefile")

    def use_suite(self, suite):
        self.root = self.base / "Auto7zTest_data" / suite
        self.cfg = self.root / "Auto7z" / "Auto7z.json"
        self.cfg.parent.mkdir(parents=True, exist_ok=True)
        # 只替换私有模块的 os 绑定，不改本进程环境、cwd、sys.path 或配置链位置。
        self.mod.os = SimpleNamespace(environ={"TEMP": str(self.base), "AUTO7Z_DATA_ROOT": str(self.root)},
                                      path=os.path, getpid=os.getpid, fstat=os.fstat,
                                      urandom=os.urandom, linesep=os.linesep)
        self.g = self.mod.ConfigGuard(self.exe)

    def begin(self, original=b"before"):
        if original is not None:
            self.cfg.write_bytes(original)
        self.state = self.g.snapshot(strict=True)

    def restore(self):
        self.g.restore(self.state, strict=True)


class Files(Fixture):
    def test_bytes_permissions_and_multiple_writes(self):
        raw = b"\xef\xbb\xbf{\r\n}\r\n"
        self.begin(raw)
        before = self.cfg.stat()
        for payload in (b"a much longer replacement", b"x"):
            self.g.write_local(self.state, payload)
            self.assertEqual(self.cfg.read_bytes(), payload)
        self.restore()
        self.assertEqual(self.cfg.read_bytes(), raw)
        self.assertEqual(self.cfg.stat().st_mode, before.st_mode)
        self.assertEqual(self.cfg.stat().st_ino, before.st_ino)
        self.assertRaises(self.guard_error, self.restore)

    def test_empty_is_not_absent(self):
        self.begin(b"")
        self.g.write_local(self.state, b"new")
        self.restore()
        self.assertEqual(self.cfg.read_bytes(), b"")

    def test_absent_and_owned_creation(self):
        self.begin(None)
        self.restore()
        self.begin(None)
        self.g.write_local(self.state, b"new")
        self.restore()
        self.assertRaises(FileNotFoundError, self.cfg.lstat)

    def test_owned_creation_already_removed(self):
        self.begin(None)
        self.g.write_local(self.state, b"mine")
        self.cfg.unlink()
        with patch.object(Path, "unlink", side_effect=AssertionError("unexpected unlink")):
            self.restore()

    def test_refuse_prior_temp_or_replacement(self):
        work = self.base / "Auto7zTest_synthetic"
        self.g.check_target(work)
        work.mkdir()
        self.assertRaises(self.guard_error, self.g.check_target, work)
        self.g.bind_work(work)
        work.rename(self.base / "saved-work")
        work.mkdir()
        self.assertRaises(self.guard_error, self.g.finish_work, False, self.fail)

    def test_permission_change_rejected(self):
        self.begin()
        self.g.write_local(self.state, b"mine")
        real = self.g._file_id
        def changed(info):
            device, inode, mode = real(info)
            return device, inode, mode ^ 0o200
        with patch.object(self.g, "_file_id", changed):
            self.assertRaises(self.guard_error, self.restore)
        self.assertEqual(self.cfg.read_bytes(), b"mine")

    def test_read_only_unchanged_never_opens_for_write(self):
        self.begin()
        real = Path.open
        def readonly(path, mode="r", *args, **kw):
            if mode != "rb":
                raise PermissionError("read only")
            return real(path, mode, *args, **kw)
        before = self.cfg.stat().st_mtime_ns
        with patch.object(Path, "open", readonly):
            self.restore()
        self.assertEqual(self.cfg.stat().st_mtime_ns, before)

    def test_state_identity_shape_and_reentry(self):
        self.begin()
        other = self.mod.ConfigGuard(self.exe).snapshot(strict=True)
        for bad in (None, {}, dict(self.state), other):
            self.assertRaises(self.guard_error, self.g.restore, bad, strict=True)
        self.assertRaises(self.guard_error, self.g.snapshot, strict=True)
        for key, bad in (("local", None), ("local", bytearray(b"before")), ("portable", b"x"), ("x", 1)):
            with patch.dict(self.state, {key: bad}):
                self.assertRaises(self.guard_error, self.restore)
        del self.state["local"]
        self.assertRaises(self.guard_error, self.restore)
        self.assertEqual(self.cfg.read_bytes(), b"before")

    def test_unknown_new_file_preserved(self):
        self.begin(None)
        self.cfg.write_bytes(b"foreign")
        self.assertRaises(self.guard_error, self.restore)
        self.assertEqual(self.cfg.read_bytes(), b"foreign")

    def test_unknown_change_not_overwritten(self):
        self.begin()
        self.g.write_local(self.state, b"mine")
        self.cfg.write_bytes(b"foreign")
        self.assertRaises(self.guard_error, self.g.write_local, self.state, b"second")
        self.assertRaises(self.guard_error, self.restore)
        self.assertEqual(self.cfg.read_bytes(), b"foreign")

    def test_same_content_replacement_rejected(self):
        self.begin()
        self.g.write_local(self.state, b"mine")
        self.cfg.rename(self.cfg.with_suffix(".old"))
        self.cfg.write_bytes(b"mine")
        self.assertRaises(self.guard_error, self.restore)
        self.assertEqual(self.cfg.read_bytes(), b"mine")

    def test_changed_root_or_environment(self):
        self.begin()
        with patch.dict(self.mod.os.environ, AUTO7Z_DATA_ROOT=str(self.base)):
            self.assertRaises(self.guard_error, self.restore)
        self.root.rename(self.root.with_name("saved"))
        self.cfg.parent.mkdir(parents=True)
        self.assertRaises(self.guard_error, self.restore)
        self.assertFalse(self.cfg.exists())

    def test_parent_replaced(self):
        self.begin(None)
        self.cfg.parent.rename(self.root / "saved")
        self.cfg.parent.mkdir()
        self.assertRaises(self.guard_error, self.restore)

    def test_exe_replaced(self):
        self.begin()
        self.exe.rename(self.exe.with_suffix(".old"))
        self.exe.touch()
        self.assertRaises(self.guard_error, self.restore)

    def test_portable_marker(self):
        self.begin()
        (self.exe.parent / ".config").mkdir()
        self.assertRaises(self.guard_error, self.restore)

    def test_denied_read_not_absent(self):
        self.begin()
        with patch.object(Path, "read_bytes", side_effect=PermissionError):
            with self.assertRaises(self.guard_error) as cm:
                self.restore()
        self.assertIsInstance(cm.exception.__cause__, PermissionError)

    def test_delete_refusal_and_noop(self):
        self.begin(None)
        self.g.write_local(self.state, b"mine")
        with patch.object(Path, "unlink", side_effect=PermissionError):
            with self.assertRaises(self.guard_error) as cm:
                self.restore()
        self.assertIsInstance(cm.exception.__cause__, PermissionError)
        with patch.object(Path, "unlink", return_value=None):
            self.assertRaises(self.guard_error, self.restore)
        self.assertEqual(self.cfg.read_bytes(), b"mine")

    def write_fault(self, fault_kind):
        self.begin()
        self.g.write_local(self.state, b"mine")
        real = Path.open
        def faulty(path, mode="r", *a, **kw):
            if path != self.cfg or mode != "r+b":
                return real(path, mode, *a, **kw)
            if fault_kind == "deny":
                raise PermissionError
            stream = real(path, mode, *a, **kw)
            write = stream.write
            def fault(data):
                if fault_kind == "wrong":
                    return write(b"x" * len(data))
                n = write(data[:1])
                if fault_kind == "partial":
                    raise OSError("partial")
                return n
            stream.write = fault
            return stream
        with patch.object(Path, "open", faulty):
            with self.assertRaises(self.guard_error) as cm:
                self.restore()
        if fault_kind == "deny":
            self.assertIsInstance(cm.exception.__cause__, PermissionError)
            self.assertEqual(self.cfg.read_bytes(), b"mine")
        else:
            copies = list(self.cfg.parent.glob("Auto7z.json.restore-*"))
            self.assertEqual([p.read_bytes() for p in copies], [b"before"])
            self.assertNotEqual(self.cfg.read_bytes(), b"before")

    def test_denied_write(self):
        self.write_fault("deny")

    def test_short_write(self):
        self.write_fault("short")

    def test_partial_write_raises(self):
        self.write_fault("partial")

    def test_bad_readback(self):
        self.write_fault("wrong")

    def test_legacy_chain_and_default_error_behavior(self):
        chain = self.base / "synthetic-chain.json"
        self.g._chain_path = lambda: chain
        self.cfg.write_bytes(b"\xef\xbb\xbf{}\r\n")
        token = self.g.join_chain()
        self.cfg.write_bytes(b"changed")
        self.assertTrue(self.g.leave_chain(token))
        self.assertFalse(chain.exists())
        self.assertEqual(self.cfg.read_bytes(), b"\xef\xbb\xbf{}\r\n")
        self.g.restore(None)
        with patch.object(Path, "write_bytes", side_effect=PermissionError), contextlib.redirect_stdout(io.StringIO()) as log:
            self.g.restore({"local": b"x", "portable": None})
        self.assertIn("还原配置失败", log.getvalue())


class Control(Fixture):
    def create_base(self, parent):
        # 不让外层自动递归清理吞掉未知条目或掩盖模拟回调漏删。
        self.base = Path(tempfile.mkdtemp(prefix="restore-guard-", dir=parent))
        self.owned = {}
        self.record(self.base)
        self.addCleanup(self.remove_owned, self.base)

    def setUp(self):
        super().setUp()
        self.record(self.exe.parent)
        self.record(self.exe, file=True)
        for directory in (self.root.parent, self.root, self.cfg.parent):
            self.record(directory)

    def stamp(self, path, file):
        self.mod._check_chain(path, file=file)
        info = path.lstat()
        self.assertTrue(info.st_ino)
        return info.st_dev, info.st_ino, path.read_bytes() if file else None

    def record(self, path, *, file=False):
        # 只在夹具创建点登记，不通过遍历目录推断所有权。
        if path != self.base:
            self.assertIn(path.parent, self.owned)
        self.assertNotIn(path, self.owned)
        self.owned[path] = self.stamp(path, file)

    def remove_owned(self, target):
        self.assertIn(target, self.owned)
        for path in reversed(list(self.owned)):
            if path != target and target not in path.parents:
                continue
            for parent in path.parents:
                if parent == self.base.parent:
                    break
                self.assertIn(parent, self.owned)
                self.assertEqual(self.stamp(parent, False), self.owned[parent])
            stamp = self.owned[path]
            file = stamp[2] is not None
            self.assertEqual(self.stamp(path, file), stamp)
            if file:
                path.unlink()
            else:
                path.rmdir()  # 只删空目录；额外条目保留且报错。
            self.assertRaises(FileNotFoundError, path.lstat)
            del self.owned[path]

    def test_cleanup_refuses_unknown(self):
        work = self.base / "Auto7zTest_synthetic"
        work.mkdir()
        self.record(work)
        extra = work / "extra.json"
        with extra.open("xb") as stream:
            stream.write(b"sentinel")
        identity = self.stamp(extra, True)
        self.assertRaises(AssertionError, self.remove_owned, extra)
        with self.assertRaises(OSError):
            self.remove_owned(work)
        self.assertEqual(self.stamp(extra, True), identity)
        self.assertEqual(extra.read_bytes(), b"sentinel")
        self.record(extra, file=True)  # 仅测试自己独占创建的哨兵。
        self.remove_owned(work)
        self.assertRaises(FileNotFoundError, work.lstat)

    def test_cleanup_rejects_noop(self):
        with patch.object(Path, "unlink", return_value=None):
            self.assertRaises(AssertionError, self.remove_owned, self.exe)
        self.assertEqual(self.stamp(self.exe, True), self.owned[self.exe])

    def exercise(self, suite, failure, stream="healthy"):
        self.use_suite(suite)
        if suite == "combo":
            self.record(self.root)
            self.record(self.cfg.parent)
        events = []
        root = self.base / "Auto7zTest_synthetic"
        report = self.base / "rows.json"
        module = self.mod
        sentinel = RuntimeError("body sentinel")
        cause = LookupError("original cause")
        received = []
        finishes = []
        class Probe(module.ConfigGuard):
            def finish_work(probe, keep, cleanup):
                finishes.append(keep)
                return super().finish_work(keep, cleanup)
            def snapshot(probe, *, strict):
                events.append("snapshot")
                if failure == "snapshot":
                    raise PermissionError("never log payload")
                if failure == "invalid":
                    return None
                state = super().snapshot(strict=strict)
                received.append(state)
                return state
            def restore(probe, state, *, strict):
                events.append("restore")
                received.append(state)
                if failure in ("restore", "both", "exception"):
                    raise PermissionError("never log payload")
                return super().restore(state, strict=strict)
        def ensure():
            events.append("ensure")
            root.mkdir()
            self.record(root)
            return root
        def cleanup(target):
            if target == root / "c001" / "work":
                if failure == "case_cleanup":
                    return "没能删干净"
                self.remove_owned(target)
                return None
            events.append("cleanup")
            self.assertEqual(target, root)
            if failure in ("cleanup", "both", "exception"):
                raise PermissionError("never log payload")
            if failure == "residue":
                return "没能删干净"
            self.remove_owned(target)
        def body(guard):
            events.append("body")
            if failure == "exception":
                raise sentinel from cause
            if failure == "busy":
                guard.watch(SimpleNamespace(poll=lambda: None))
            return failure != "business"
        def combo_body(exe, gui, case, combo, guard):
            self.assertEqual(case, root / "c001")
            self.record(case)
            (case / "work").mkdir()
            self.record(case / "work")
            for fault in (False, True):
                data, child = env["case_env"](guard, case, fault=fault)
                self.assertEqual(data, case / ("fault_data" if fault else "data"))
                self.assertEqual(child["AUTO7Z_DATA_ROOT"], str(data))
                self.record(data)
                env["write_cfg"](data, combo)
                self.assertTrue((data / "Auto7z" / "Auto7z.json").is_file())
                self.record(data / "Auto7z")
                self.record(data / "Auto7z" / "Auto7z.json", file=True)
            return body(guard), [], 1.0
        def huge_body(res, prod, *args):
            self.assertIs(prod.state, received[0])
            self.assertEqual(json.loads(self.cfg.read_bytes())["Volume"], 2048)
            self.record(root / "payload")
            self.record(root / "payload" / "work")
            self.record(self.cfg, file=True)
            ok = body(prod.guard)
            res.items.append(("case", ok, ""))
            if not ok:
                res.failed.append(res.items[-1])
            return None, None, 0
        combo = SimpleNamespace(name="case", volume=0, fmt="7z", level="Store", runtime="Low",
                                as_dict=lambda: dict.fromkeys(("entry", "runtime", "level", "format", "duration"), "case"))
        res = SimpleNamespace(items=[], failed=[])
        env = dict(ConfigGuard=Probe, ConfigGuardError=self.guard_error, _check_chain=module._check_chain,
                   DATA_ROOT=self.base if failure == "path" else self.root, exe=self.exe, gui=None,
                   os=module.os, Path=Path, sys=sys, time=SimpleNamespace(time=lambda: 0), json=json,
                   log=lambda msg: None, size_gb=1, res=res, combos=[combo], run_combo=combo_body,
                   a=SimpleNamespace(keep=failure == "keep", only="compress", timeout=0, report=str(report)),
                   SafeTemp=lambda name: SimpleNamespace(ensure=ensure, path=root), safe_rmtree=cleanup,
                   make_sample=lambda *args: events.append("sample") or 1,
                   case_compress_survives_long_task=huge_body)
        run = adapter(suite, env)
        out, err = io.StringIO(), io.StringIO()
        def broken(*args):
            raise BrokenPipeError("never log payload")
        def flush_error():
            raise OSError("never log payload")
        if stream in ("broken", "dual"):
            err.write = broken
        elif stream == "closed":
            err.close()
        elif stream == "missing":
            err = None
        elif stream == "ascii":
            err.write = lambda text: len(text.encode("ascii"))
        elif stream == "flush":
            err.flush = flush_error
        if stream in ("stdout", "dual"):
            out.write = broken
        with contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
            if failure == "exception":
                with self.assertRaises(RuntimeError) as cm:
                    run()
                self.assertIs(cm.exception, sentinel)
                self.assertIs(sentinel.__cause__, cause)
                self.assertIsNone(sentinel.__context__)
            else:
                code = run()
        stderr = err.getvalue() if err is not None and not err.closed else ""
        notes = getattr(sentinel, "__notes__", [])
        self.assertNotIn("never log payload", stderr + out.getvalue() + str(notes))
        count = env["diagnostics"].failures
        if stream == "healthy":
            self.assertEqual(count, 0)
        elif stream == "stdout":
            self.assertGreater(count, 0)
            self.assertEqual(stderr.count("诊断失败: stdout BrokenPipeError"), count)
        else:
            kind = {"closed": "ValueError", "ascii": "UnicodeEncodeError",
                    "missing": "OSError", "flush": "OSError"}.get(stream, "BrokenPipeError")
            if stream != "dual":
                self.assertIn("诊断失败: stderr " + kind, out.getvalue())
            if failure == "exception" and hasattr(BaseException, "add_note"):
                self.assertEqual(notes, ["诊断失败: stderr %s；%s: PermissionError" % (kind, stage)
                                         for stage in ("配置还原失败", "临时目录收尾失败")])
        if failure in ("snapshot", "invalid", "path"):
            self.assertEqual(code, 2)
            self.assertEqual(events, [] if failure == "path" else ["snapshot"])
            self.assertEqual(finishes, [])
            self.assertEqual(count, int(stream != "healthy"))
            self.assertIn("配置准备失败", stderr if stream == "healthy" else out.getvalue())
            return
        self.assertEqual(finishes, [failure == "keep"])
        if suite == "combo" and failure != "exception":
            self.record(report, file=True)
        if suite == "hugefile" and failure not in ("restore", "both", "busy", "exception"):
            self.assertRaises(FileNotFoundError, self.cfg.lstat)
            del self.owned[self.cfg]
        if failure in ("cleanup", "both", "exception", "residue", "keep", "busy"):
            self.assertEqual(self.stamp(root, False), self.owned[root])
        else:
            self.assertRaises(FileNotFoundError, root.lstat)
        order = ["snapshot", "ensure"] + (["sample"] if suite == "hugefile" else []) + ["body", "restore"]
        if failure not in ("keep", "busy"):
            order.append("cleanup")
        self.assertEqual(events, order)
        self.assertIs(received[0], received[1])
        errors = 2 if failure in ("both", "exception", "busy") else int(failure in ("restore", "cleanup", "residue", "case_cleanup"))
        if suite == "combo" and failure == "busy":
            errors += 1  # 本例工作目录、配置和套件目录均不得动。
        if stream == "healthy":
            self.assertEqual(err.getvalue().count("失败"), errors)
            if failure == "keep":
                self.assertIn("保留临时目录: %s" % root, out.getvalue())
        elif stream != "stdout":
            self.assertEqual(count, errors * (2 if stream == "dual" else 1))
        if failure == "exception":
            return
        self.assertEqual(code, int(bool(errors or failure == "business" or stream == "stdout")))
        if stream != "stdout":
            self.assertIn("收尾失败: %d" % errors, out.getvalue())
            if count:
                self.assertIn("诊断失败: %d" % count, out.getvalue())
        if suite == "combo":
            rows = json.loads(report.read_bytes())
            self.assertEqual([r["ok"] for r in rows], [failure != "business"])
            self.assertFalse(self.cfg.exists())
        else:
            self.assertEqual(len(res.items), 1)
            self.assertEqual(len(res.failed), int(failure == "business"))
            self.assertEqual(self.cfg.exists(), failure in ("restore", "both", "busy"))


def scenario(suite, failure, stream="healthy"):
    return lambda self: self.exercise(suite, failure, stream)


for _suite in ("combo", "hugefile"):
    for _fault in ("path", "snapshot", "invalid", "success", "business", "exception", "restore", "cleanup", "both", "residue", "keep", "busy"):
        setattr(Control, "test_%s_%s" % (_suite, _fault), scenario(_suite, _fault))
    for _fault, _stream in ([("exception", s) for s in ("closed", "broken", "missing", "ascii", "flush", "dual")]
                            + [("snapshot", "closed"), ("both", "broken"), ("success", "stdout"), ("keep", "stdout")]):
        setattr(Control, "test_%s_%s_%s" % (_suite, _fault, _stream), scenario(_suite, _fault, _stream))
Control.test_combo_case_cleanup = scenario("combo", "case_cleanup")
Control.test_combo_case_cleanup_broken = scenario("combo", "case_cleanup", "broken")


if __name__ == "__main__":
    unittest.main(verbosity=2)
