#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""回归检查 run_all_tests.py 对清理状态的摘要与退出码。"""

from run_all_tests import conclusion_result

CASES = [
    (False, True, True, "全部通过；按 --no-clean 保留临时产物，未执行清理。", 0),
    (False, True, False, "全部通过，已清理。", 0),
    (False, False, False, "测试通过，但清理未完成。", 1),
    (True, True, True, "有套件失败，见上。", 1),
]


def main():
    failures = []
    for failed, clean_ok, no_clean, expected_message, expected_code in CASES:
        got = conclusion_result(failed, clean_ok, no_clean)
        want = (expected_message, expected_code)
        if got != want:
            failures.append((failed, clean_ok, no_clean, want, got))
    for case in failures:
        print("FAIL case=%r expected=%r got=%r" % (case[:3], case[3], case[4]))
    if failures:
        print("结果摘要回归：%d/%d 失败" % (len(failures), len(CASES)))
        return 1
    print("结果摘要回归：%d 个状态组合全部通过" % len(CASES))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
