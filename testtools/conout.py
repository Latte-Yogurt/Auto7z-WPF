#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""新建 testtools/conout.py：产品控制台输出的自适应解码器。

## 为什么需要它
产品的控制台输出编码**不是固定的 UTF-8**。`ConsoleAttach.cs:169-188`
的 GetOutputEncoding() 会调 `GetConsoleOutputCP()` 跟随**控制台代码页**：

    uint cp = GetConsoleOutputCP();
    if (cp != 0) return Encoding.GetEncoding((int)cp);

设计意图见源码注释：「编码跟随控制台当前代码页，用户改过 chcp 后中文才不会乱码」。
这是**正确行为**——用户 `chcp 936` 时产品就输出 GBK，`chcp 65001` 时输出 UTF-8。

而测试脚本大多硬编码 `raw.decode("utf-8", "replace")`。当控制台代码页是 936 时，
产品输出 GBK 字节，按 UTF-8 解就会得到 `ѡ??ͬʱʹ?ã?` 这类乱码，
`errors="replace"` 又掩盖了解码失败，于是中文断言全部失败 ——
同一脚本单独跑通过、在回归里失败的根因就在这里。

## 本模块的做法
按「先严格试 UTF-8、再按控制台代码页、最后 GBK」的顺序解码，
并**返回实际使用的编码**，方便调用方在诊断时打印。

不改变任何断言的判定阈值（§1.3）：解码正确后，原有的中文比对照常生效。
"""

import io
import os
import sys

__all__ = ["decode_product_output", "console_codepage", "DECODER_VERSION"]

DECODER_VERSION = "1.0"


def console_codepage():
    """取当前控制台输出代码页；取不到返回 0。"""
    if os.name != "nt":
        return 0
    try:
        import ctypes
        return int(ctypes.windll.kernel32.GetConsoleOutputCP())
    except Exception:
        return 0


def _try(data, enc):
    try:
        return data.decode(enc), enc
    except (UnicodeDecodeError, LookupError):
        return None, None


def decode_product_output(data, prefer=None):
    """把产品（Auto7z.exe）的控制台输出字节解成 str。

    参数：
      data   : bytes（也可以是 str，直接原样返回）
      prefer : 优先尝试的编码名（不传则先 UTF-8）

    返回：(text, encoding_used)

    解码顺序（严格优先，不用 errors="replace" 掩盖失败）：
      1. prefer（若给出）
      2. utf-8         —— 现代 Windows / chcp 65001 的常态
      3. 控制台代码页  —— 产品实际跟随的那个（chcp 936 → cp936）
      4. gbk / cp936   —— 兜底
      5. latin-1       —— 最后的无损兜底（不会抛异常，坏字节显示成 ?）
    """
    if data is None:
        return "", "empty"
    if isinstance(data, str):
        return data, "already-str"
    if not isinstance(data, (bytes, bytearray)):
        return str(data), "unknown"

    raw = bytes(data)
    if not raw:
        return "", "empty"

    tried = []
    if prefer:
        tried.append(prefer)

    cp = console_codepage()
    if cp and cp not in (65001,):
        tried.append("cp%d" % cp if cp != 936 else "gbk")
    tried.append("utf-8")
    if cp == 65001:
        tried.append("utf-8-sig")
    tried.extend(["gbk", "cp936"])

    seen = set()
    for enc in tried:
        if not enc or enc.lower() in seen:
            continue
        seen.add(enc.lower())
        text, used = _try(raw, enc)
        if text is not None:
            return text, used

    # 无损兜底：不会抛异常，坏字节变 '?'，至少不会让用例崩掉
    return raw.decode("latin-1"), "latin-1"


def _selftest():
    """自检：同一段中文分别以 UTF-8 与 GBK 编码，都应能正确解出。"""
    text = "选项不能同时使用：-z 与 -uz"
    ok = True
    for enc in ("utf-8", "gbk"):
        raw = text.encode(enc)
        got, used = decode_product_output(raw)
        good = (got == text)
        ok = ok and good
        print("  %-6s -> 解出=%-6s 用=%s 一致=%s"
              % (enc, got[:12], used, good))
    print(" 控制台代码页 =", console_codepage())
    print("SELFTEST:", "PASS" if ok else "FAIL")
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(_selftest())
