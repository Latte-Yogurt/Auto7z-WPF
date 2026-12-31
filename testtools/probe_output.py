"""双入口重定向控制台解码的唯一实现点，本阶段新增；F6 引用，勿复制第二份（F4 维护）。

这是本批受控 Windows 运行环境的约定，不是自动检测，也不适用于普通文件。
调用者应在解码前分别保存原始 stdout/stderr；无输出时没有编码可推断。
"""
from codecs import BOM_UTF8


def decode_output(raw: bytes, entry: str, stream: str = 'stdout') -> str:
    """严格验证并解码；不替换坏字节，不裁剪空白或归一化换行。"""
    if entry not in ('cli', 'gui') or stream not in ('stdout', 'stderr'):
        raise ValueError('unknown entry or stream: %s/%s' % (entry, stream))
    if not isinstance(raw, bytes):
        raise TypeError('raw output must be bytes')
    if not raw or (stream == 'stderr' and raw == BOM_UTF8):
        return ''
    if raw.startswith(BOM_UTF8) != (entry == 'gui'):
        raise ValueError('unexpected BOM state: %s/%s' % (entry, stream))
    return raw.decode('cp936' if entry == 'cli' else 'utf-8-sig', errors='strict')
