#!/usr/bin/env python3
# -*- coding: utf-8 -*-
r"""前端外观冻结：XAML 内容指纹基线。

## 为什么单独做这一个

用户对本轮有一条硬性约束：**不要修改我的前端外观**。

`appearancecheck.py` 已经验了「颜色集中定义」「布局数值未漂移」，
但那两个都是**语义**层面的检查 —— 它们允许「把 `Width="100"` 改成
`Width="120"` 之外的等价重排」，也允许调整元素顺序。
换句话说：它们通过，不等于外观没被动过。

要真正守住「外观不变」，最直接的办法是**记下每个 XAML 的内容指纹**，
下次比对。指纹一致 ⇒ 一个字节都没改。

## 指纹怎么定义

用 **SHA-256 全文哈希**，不是行数或元素数。理由：
  · 行数相同而内容不同（改了一个颜色值）→ 行数检查会漏，哈希不会；
  · 元素数相同而属性值不同 → 同理。

要求「逐字节相同」是刻意的：外观文件一旦允许「等价改写」，
review 时就得重新判断哪些改写是等价的 —— 那正是要避免的成本。

## 换行符

仓库里的 XAML 有 LF 也有 CRLF。归一化到 LF 再算哈希，
避免「只是换行符被编辑器改了」被报成外观变更。
除此之外不做任何归一化 —— 空白、缩进、属性顺序都算外观的一部分。
"""
import hashlib
import json
import os
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from projectpaths import project_root  # noqa: E402  默认路径走解析，不再写死

P = sys.argv[1] if len(sys.argv) > 1 else str(project_root())
SRC = Path(P) / "Auto7z_WPF" / "Auto7z_WPF"
# [test_temp] 导入即改道
# 本脚本在模块级把 %TEMP% 拼进常量。若不先改道，直接运行
# `python uifreeze_check.py` 会把产物建到 AppData\Local\Temp\ **根层**，
# 而不是 test_temp 管理的 Auto7z-WPF_Test_temp\ 里面。
try:
    import os as _o, sys as _s
    _d = _o.path.dirname(_o.path.abspath(__file__))
    if _d not in _s.path:
        _s.path.insert(0, _d)
    import test_temp as _t
    _t.activate_env()
except Exception:
    pass
# [test_temp] 改道结束

SDK = os.path.join(os.environ.get("TEMP", r"C:\Windows\Temp"), "Auto7zTest_data", "uifreeze")

results = []


def check(name, ok, detail=""):
    results.append({"name": name, "ok": ok, "detail": detail})
    print(("  OK   " if ok else "  !!   ") + name + ("  --- " + detail if detail else ""))


def xaml_files():
    out = []
    for f in SRC.rglob("*.xaml"):
        s = str(f)
        if "\\obj" in s or "\\bin" in s or "\\objgui" in s:
            continue
        out.append(f)
    return sorted(out)


def fingerprint(path):
    raw = path.read_bytes()
    # 只归一化换行符：编辑器改行尾不算外观变更。
    normalized = raw.replace(b"\r\n", b"\n")
    return hashlib.sha256(normalized).hexdigest()


# 基线：XAML 外观指纹的**权威值**，直接固化在代码里。
#
# 为什么不再从外部 json 读：基线必须"永远在场"才能做比对。早先它存在
# `testtools\uifreeze_baseline.json`（源码树被污染），后来改到受控临时目录
# （被清理一删，下一次回归就退化成「首次运行，只记录不比对」，项数从 2 掉到 1，
# 回归立刻报「项数变了」）。
# 固化进代码之后：删掉任何缓存/临时文件都不影响比对，回归项数恒为 2。
#
# 值来自 2026-11-25 的实测指纹；这些 XAML 至今没被改过。
BASELINE = {
    "AboutWindow.xaml":    "4b010f3becb87a0aad050e45ff1a05f220e3391275adbc2c033f76bd3126acb9",
    "App.xaml":            "0a5c2260e80cd98ac941434aaba0f3e6eea6dc7d440f22501e90a5a45e419aeb",
    "MainWindow.xaml":     "fc02102dc25f11dcde9d6cbbd89a84507d05a5619fc4bafaca846f563d627b8a",
    "MessageWindow.xaml":  "ba130041e632197431c0d804bb9ac050795ef1eca1e98e0607aaa2ba3599745b",
    "PasswordWindow.xaml": "6b0a9348543e5607ab35203266734841f94d64cb3b5e1ad4a0dd16d120af6ad8",
    "ProcessWindow.xaml":  "99a805d917152350e039ae9a79868d6bc642c619751ff9de45dd93fa6daf6879",
    "UIResource.xaml":     "553558567f0f78f43532a9010cc24b0363ba6e095c6168979342809f86962891",
    "en-US.xaml":          "d039a8b5f88596959f506c2f7c62e4f012c2c1b23d911cf262d598afe5d8f5b1",
    "zh-CN.xaml":          "b2f0b6960b589e2062475fe1ac3b660937225deffce1434063edafe6c5f793cb",
    "zh-TW.xaml":          "415fa1d561d928b2a2b45139e6a02984256d496c5719494c2d915b59f4697d07",
}

# 仍然保留外部 json 的读写能力，但**只作为补充**：
# 外部文件里有、代码里没有的条目才被采用（便于将来单独追加新 XAML 的基线），
# 代码里的值优先 —— 这样删掉外部文件不会让比对退化成"首次运行"。
BASELINE_PATH = Path(__file__).parent / "uifreeze_baseline.json"


# 基线本该写在哪：**受控临时目录**，不是源码树。
#
# 原先 `save_baseline()` 直接写 `Path(__file__).parent / "uifreeze_baseline.json"`，
# 也就是 `testtools\` 里面 —— 每跑一次就在源码树里多一个 .json，
# 既不属于源码也没人清理，还让「本次改动了哪些文件」的核对多出假差异。
#
# 现在的顺序：
#   1. 源码树里已有基线（历史遗留 / 人工放的）→ 读它，兼容旧习惯；
#   2. 否则读受控临时目录里的那份；
#   3. 都没有 → 记到受控临时目录。
# 这样既不破坏已有的基线，也不再往源码树里写新文件。
def _baseline_candidates():
    out = [BASELINE_PATH]
    try:
        sys.path.insert(0, str(Path(__file__).resolve().parent))
        import test_temp
        out.append(test_temp.report_path("uifreeze_baseline.json", sub="uifreeze"))
    except Exception:
        pass
    return out


def _writable_baseline_path():
    """返回应当写入的基线路径：优先受控临时目录，退而求其次才是源码树。"""
    try:
        import test_temp
        return test_temp.report_path("uifreeze_baseline.json", sub="uifreeze")
    except Exception:
        return BASELINE_PATH


def load_baseline():
    """返回基线字典。

    **代码里固化的 BASELINE 是权威值**，外部 json 只用来补它没有的条目。
    这样即使外部文件被清理删掉，比对也不会退化成"首次运行"——
    回归项数恒为 2，不会因为清了缓存就报「项数变了」。
    """
    merged = dict(BASELINE)
    for cand in _baseline_candidates():
        if Path(cand).is_file():
            try:
                extra = json.loads(Path(cand).read_text(encoding="utf-8"))
            except (OSError, ValueError):
                continue
            if isinstance(extra, dict):
                # 只补空缺，不覆盖代码里的权威值
                for k, v in extra.items():
                    if merged.get(k) is None:
                        merged[k] = v
    # 全都拿不到才返回 None（正常不会发生，因为代码里已有值）
    if not any(v for v in merged.values()):
        return None
    return merged


def save_baseline(data):
    target = _writable_baseline_path()
    target.parent.mkdir(parents=True, exist_ok=True)
    target.write_text(
        json.dumps(data, ensure_ascii=False, indent=2, sort_keys=True) + "\n",
        encoding="utf-8")


def main():
    os.makedirs(SDK, exist_ok=True)

    print("=" * 76)
    print("前端外观冻结（XAML 内容指纹）")
    print("=" * 76)

    files = xaml_files()
    actual = {}
    for f in files:
        actual[f.name] = fingerprint(f)

    print("\n当前 %d 个 XAML：" % len(files))
    for name in sorted(actual):
        print("    %-24s %s" % (name, actual[name][:16]))

    baseline = load_baseline()

    if baseline is None:
        # 首次运行：把当前状态记为基线
        save_baseline(actual)
        print("\n【首次运行】已把当前状态记为基线 -> %s" % _writable_baseline_path())
        check("UIFREEZE-1 已建立 XAML 内容基线", True,
              "%d 个文件" % len(actual))
        print("\n注意：基线是「此刻」的状态。若要断言「本轮没改外观」，")
        print("      必须在改动**之前**就存在基线 —— 首次运行只能记录，不能证明。")
    else:
        changed = [n for n in actual if n in baseline and actual[n] != baseline[n]]
        added = [n for n in actual if n not in baseline]
        removed = [n for n in baseline if n not in actual]

        print("\n【与基线比对】")
        if changed:
            for n in changed:
                print("    !! 已变更 %-24s %s -> %s"
                      % (n, baseline[n][:12], actual[n][:12]))
        if added:
            for n in added:
                print("    +  新增   %s" % n)
        if removed:
            for n in removed:
                print("    -  删除   %s" % n)
        if not (changed or added or removed):
            print("    10 个 XAML 全部与基线逐字节一致")

        check("UIFREEZE-1 XAML 内容未被修改",
              len(changed) == 0,
              "变更 %d 个：%s" % (len(changed), changed) if changed else "0 个变更")
        check("UIFREEZE-2 XAML 文件集合未变",
              len(added) == 0 and len(removed) == 0,
              "新增 %s 删除 %s" % (added, removed) if (added or removed) else "无增删")

    print("\n" + "=" * 76)
    bad = [r for r in results if not r["ok"]]
    print("共 %d 项，通过 %d，失败 %d" % (len(results), len(results) - len(bad), len(bad)))
    print("FAIL" if bad else "PASS")
    return 1 if bad else 0


if __name__ == "__main__":
    sys.exit(main())
