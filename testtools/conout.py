#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""交互式控制台与外部工具的试解码器，用于文案诊断。

仍连接控制台的流可跟随输出代码页；此处尝试多种编码，返回实际选中的编码，
不证明原始字节合规。直接捕获的 Auto7z 文件与管道必须改用 probe_output，
不能因 CLI、GUI、控制台代码页或内容是否为纯 ASCII 而放宽规则。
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
    """兼容旧接口：试解码控制台或工具文本，不用于产品重定向验收。

    参数：
      data   : bytes（也可以是 str，直接原样返回）
      prefer : 优先尝试的编码名；省略时从下列第 2 步开始

    返回：(text, encoding_used)

    解码顺序（严格优先，不用 errors="replace" 掩盖失败）：
      1. prefer（若给出）
      2. 非零且非 65001 的控制台代码页（936 用 gbk，其他用 cp 加页码）
      3. utf-8；若控制台代码页为 65001，再试 utf-8-sig
      4. gbk、cp936（以上编码名忽略大小写去重，取首个严格解码成功者）
      5. latin-1（逐字节映射为同码值字符，不替换为问号）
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

    # Latin-1 逐字节映射，保留字节值，但不保证文本可读。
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
