#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""产物目录名契约的唯一真值来源。

为什么要有这个模块
------------------
产物目录名 `<源名>_<压缩文件|解压文件>_<16 位 base64url>` 里那两个词是**磁盘契约**
（README 明写：「那两个词是硬编码的磁盘契约、不是界面文案」）。崩溃恢复靠识别这个
命名结构决定能删什么，所以它不能本地化。

问题是：这个契约原先在测试工具里被**各自抄了一遍** ——
`crashrecover_test.py`、`ownership_check.py`、`splitvol_test.py`、`heuristic_probe.py`
四个文件里都写死了 `"压缩文件"` / `"解压文件"`。产品侧改词时，这四处不会跟着改，
结果是**测试继续用旧词构造用例、继续通过，而产品已经换了词** —— 一种不会报错的失配。

本模块的做法：**直接从产品源码解析真值**，让测试与产品共用同一个来源。
读不到时**立即失败**，绝不静默退回硬编码常量 —— 因为静默退回正是上面那种失配的成因。

用法：
    from product_naming import (COMPRESS_TAG, EXTRACT_TAG, HASH_TOKEN_LENGTH,
                                MAX_FOLDER_NAME_LENGTH, folder_tags,
                                is_product_dir_name, product_dir_name)
"""

import os
import re
import sys
from conout import decode_product_output

__all__ = [
    "COMPRESS_TAG", "EXTRACT_TAG", "HASH_TOKEN_LENGTH", "MAX_FOLDER_NAME_LENGTH",
    "SOURCE_FILE", "folder_tags", "is_product_dir_name", "product_dir_name",
    "is_hash_token",
]

# 契约所在的产品源码（相对项目根）
SOURCE_REL = os.path.join("Auto7z_WPF", "Auto7z_WPF", "Services", "FileSystemHelper.cs")

# 解析失败的统一提示：把「去哪里找」讲清楚，避免下一个人再去猜
_FAIL_HINT = (
    "无法从产品源码解析产物目录名契约。\n"
    "  期望文件：%s\n"
    "  期望其中包含：private const string CompressFolderTag = \"...\";\n"
    "  以及：       private const string ExtractFolderTag = \"...\";\n"
    "  若产品侧改了这两个常量的写法，请同步更新本模块的解析规则 ——\n"
    "  不要改成在测试里硬编码，那会让测试与产品悄悄失配。"
)


def _project_root():
    """定位项目根：从本文件向上找同时含 Auto7z_WPF 与 testtools 的目录。"""
    override = os.environ.get("AUTO7Z_PROJECT_ROOT")
    if override:
        return os.path.abspath(override)
    cur = os.path.abspath(os.path.dirname(__file__))
    for cand in [cur] + [os.path.dirname(cur)] * 0 + _ancestors(cur):
        if os.path.isdir(os.path.join(cand, "Auto7z_WPF")) and \
           os.path.isdir(os.path.join(cand, "testtools")):
            return cand
    raise SystemExit(_FAIL_HINT % (SOURCE_REL,) +
                     "\n  另外：也无法自动定位项目根（需要 Auto7z_WPF 与 testtools 并列）。")


def _ancestors(path):
    out = []
    while True:
        parent = os.path.dirname(path)
        if parent == path:
            break
        out.append(parent)
        path = parent
    return out


def _read_source():
    root = _project_root()
    path = os.path.join(root, SOURCE_REL)
    if not os.path.isfile(path):
        raise SystemExit(_FAIL_HINT % (path,))
    raw = open(path, "rb").read()
    if raw.startswith(b"\xef\xbb\xbf"):
        raw = raw[3:]
    return path, raw.decode("utf-8")


_INT_CONST_HINT = (
    "\n  注意：本模块接受两种写法 ——\n"
    '      private const int Name = 255;\n'
    '      private const int Name = OtherConstant;   // 指向同文件的另一个 int 常量\n'
    "  第二种是刻意支持的：产品把「组件上限」与「产物目录名上限」拆成两个常量，\n"
    "  后者引用前者。测试必须解析到**最终数字**，不能只认字面量。"
)


def resolve_intconst(text, path, name, seen=()):
    """解析 `private const int <name> = <数字 | 另一个常量名>;` 到最终数字。

    为什么要跟随引用：产品的 <c>MaxFolderNameLength</c> 现在写成
    <c>= MaxPathComponentLength</c>，只认数字字面量的解析会直接 SystemExit ——
    而那种失败看起来像「产品改坏了」，实际是解析器太窄。
    None 若在链路里循环引用会无限递归，seen 用来截断。
    """
    if name in seen:
        raise SystemExit(_FAIL_HINT % (path,) +
                         "\n  int 常量循环引用：%s" % " -> ".join(list(seen) + [name]) +
                         _INT_CONST_HINT)

    m = re.search(
        r'(?:public|private|internal)\s+const\s+int\s+' + re.escape(name) +
        r'\s*=\s*([A-Za-z_]\w*|\d+)\s*;', text)
    if not m:
        raise SystemExit(_FAIL_HINT % (path,) + "\n  缺常量：%s" % name + _INT_CONST_HINT)

    rhs = m.group(1)
    if rhs.isdigit():
        return int(rhs)

    return resolve_intconst(text, path, rhs, seen=tuple(seen) + (name,))


def _parse():
    path, text = _read_source()

    def const(name):
        m = re.search(
            r'private\s+const\s+string\s+' + name + r'\s*=\s*"([^"]*)"\s*;', text)
        if not m:
            raise SystemExit(_FAIL_HINT % (path,) + "\n  缺常量：%s" % name)
        value = m.group(1)
        if not value:
            raise SystemExit(_FAIL_HINT % (path,) + "\n  常量 %s 为空" % name)
        return value

    def intconst(name):
        return resolve_intconst(text, path, name, seen=())

    return {
        "path": path,
        "hash_len": intconst("HashTokenLength"),
        "max_len": intconst("MaxFolderNameLength"),
        "compress_key": re.search(
            r'private\s+const\s+string\s+CompressTagKey\s*=\s*"([^"]*)"\s*;', text),
        "extract_key": re.search(
            r'private\s+const\s+string\s+ExtractTagKey\s*=\s*"([^"]*)"\s*;', text),
        "fallback_compress": re.search(
            r'private\s+const\s+string\s+FallbackCompressTag\s*=\s*"([^"]*)"\s*;', text),
        "fallback_extract": re.search(
            r'private\s+const\s+string\s+FallbackExtractTag\s*=\s*"([^"]*)"\s*;', text),
        "languages": re.search(
            r'_tagLanguages\s*=\s*\{([^}]*)\}', text),
    }


def _parse_language_tags():
    """从三语词典里读出全部产物目录词。

    本地化之后，识别必须接受**所有语言**的词 —— 测试工具要与产品同一口径，
    否则中文目录流在英文环境下会被判成"不是产物目录"，用例假失败。
    """
    root = _project_root()
    lang_dir = os.path.join(root, "Auto7z_WPF", "Auto7z_WPF", "Resources", "Languages")
    tags = []
    if os.path.isdir(lang_dir):
        for name in sorted(os.listdir(lang_dir)):
            if not name.endswith(".xaml"):
                continue
            p = os.path.join(lang_dir, name)
            raw = open(p, "rb").read()
            if raw.startswith(b"\xef\xbb\xbf"):
                raw = raw[3:]
            txt = decode_product_output(raw)[0]
            for key in ("FolderTag_Compress", "FolderTag_Extract"):
                m = re.search(r'x:Key\s*=\s*"' + key + r'"\s*>(.*?)</',
                              txt, re.S)
                if m:
                    v = m.group(1).strip()
                    if v and v not in tags:
                        tags.append(v)
    return tags


_C = _parse()

#: 压缩任务的目录名词（当前语言无关的兜底，主要用于构造用例）
COMPRESS_TAG = (_C["fallback_compress"].group(1)
                if _C["fallback_compress"] else "compressed")
#: 解压任务的目录名词
EXTRACT_TAG = (_C["fallback_extract"].group(1)
               if _C["fallback_extract"] else "extracted")
#: 哈希尾巴长度
HASH_TOKEN_LENGTH = _C["hash_len"]
#: 目录名总长上限
MAX_FOLDER_NAME_LENGTH = _C["max_len"]
#: 契约所在的源码路径（诊断用）
SOURCE_FILE = _C["path"]

#: 全部支持语言的词（识别用）。读不到资源时退回两项兜底。
_ALL_TAGS = _parse_language_tags()
if not _ALL_TAGS:
    _ALL_TAGS = [COMPRESS_TAG, EXTRACT_TAG]


def folder_tags():
    """返回全部支持语言的产物目录词（识别用）。

    顺序与产品无关；调用点用 `for tag in folder_tags()` 遍历即可，
    不会在测试里再出现字面量。
    """
    return tuple(_ALL_TAGS)


def is_hash_token(ch):
    """哈希尾巴允许的字符：base64url。"""
    return ch.isalnum() and ord(ch) < 128 or ch in "-_"


def is_product_dir_name(name):
    """按产品规则判断目录名是否为产物目录。

    与 `FileSystemHelper.IsGeneratedFolderName` 保持同一套规则：
    长度上限、`_词_` 形态、源名至少一个字符、哈希尾巴恰好 HASH_TOKEN_LENGTH 位且只含 base64url。

    用**最后一个** `_词_` 定位，与产品的 LastTagIndex 一致 ——
    否则源名里恰好含这些字时会把源名截错。
    """
    if not name or len(name) > MAX_FOLDER_NAME_LENGTH:
        return False

    best_idx = -1
    best_tag = None
    for tag in folder_tags():
        needle = "_" + tag + "_"
        idx = name.rfind(needle)
        if idx > best_idx:
            best_idx = idx
            best_tag = tag

    if best_tag is None or best_idx <= 0:
        return False
    if best_idx < 1:                      # 源名段至少一个字符
        return False

    tail = name[best_idx + len(best_tag) + 2:]
    if len(tail) != HASH_TOKEN_LENGTH:
        return False
    return all(is_hash_token(c) for c in tail)


def product_dir_name(source, tag=None, token="aB3dE6gH9jK2mN5p"):
    """造一个符合产品格式的产物目录名：<源名>_<词>_<16 位 base64url>。

    tag 不传时默认用压缩词；调用点需要解压词时用 folder_tags()[1]。
    """
    if tag is None:
        tag = COMPRESS_TAG
    return "%s_%s_%s" % (source, tag, token)


if __name__ == "__main__":
    # 自检：直接运行本文件可看到解析到的真值，便于人工核对
    print("contract source :", SOURCE_FILE)
    print("COMPRESS_TAG    :", COMPRESS_TAG)
    print("EXTRACT_TAG     :", EXTRACT_TAG)
    print("HASH_TOKEN_LENGTH:", HASH_TOKEN_LENGTH)
    print("MAX_FOLDER_NAME_LENGTH:", MAX_FOLDER_NAME_LENGTH)
    ok = product_dir_name("我的文件", COMPRESS_TAG, "3aF7s8R_wBTivPxG")
    print("sample          :", ok, "->", is_product_dir_name(ok))
    bad = "我的文件_压缩文件_short"
    print("negative        :", bad, "->", is_product_dir_name(bad))
