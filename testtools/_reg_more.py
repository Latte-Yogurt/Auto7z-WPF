from pathlib import Path

f = Path(r"C:\Users\Mocha\Desktop\VSProject\Auto7z-WPF\testtools\run_regress.py")
lines = f.read_bytes().decode("utf-8").split("\n")

insert_at = None
for i, line in enumerate(lines):
    if "uifreeze_check.py" in line:
        insert_at = i
        break
if insert_at is None:
    raise SystemExit("找不到 uifreeze_check 行")

new_entries = [
    '        ("funcmatrix_check.py", "功能矩阵（三入口×核心能力）", "共 15 项"),',
    '        ("ui_cancel_check.py", "产品内取消（不留孤儿）", "共 1 项"),',
    '        ("reparse_real_guard_check.py", "重解析点真实守卫分支", "共 1 项"),',
]
lines[insert_at + 1:insert_at + 1] = new_entries
print("已插入 3 个此前未引用的检查器")

for i, line in enumerate(lines):
    if "EXPECTED = 57" in line:
        lines[i] = line.replace("EXPECTED = 57", "EXPECTED = 60")
        print("EXPECTED 57 -> 60")
        break
else:
    raise SystemExit("找不到 EXPECTED = 57")

f.write_bytes("\n".join(lines).encode("utf-8"))
