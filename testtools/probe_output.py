"""Auto7z 双入口重定向输出的唯一解码规则（TT-09）。

仅用于直接捕获的文件和管道；真实控制台、外部命令和日志另行处理。
两路原件应在解码前分别保留，只有零字节表示空流。
"""
from codecs import BOM_UTF8


def decode_output(raw: bytes, entry: str, stream: str = 'stdout') -> str:
    """严格验证并解码；不替换坏字节，不裁剪空白或归一化换行。"""
    if entry not in ('cli', 'gui') or stream not in ('stdout', 'stderr'):
        raise ValueError('unknown entry or stream: %s/%s' % (entry, stream))
    if not isinstance(raw, bytes):
        raise TypeError('raw output must be bytes')
    if raw.startswith(BOM_UTF8):
        raise ValueError('unexpected BOM: %s/%s' % (entry, stream))
    return raw.decode('utf-8', errors='strict')


def decode_streams(stdout: bytes, stderr: bytes, entry: str = 'cli') -> tuple[str, str]:
    """每个流独立检查开头和结尾，禁止跨流拼成合法字符或隐藏 BOM。"""
    try:
        return decode_output(stdout, entry), decode_output(stderr, entry, 'stderr')
    except ValueError as error:
        # 供离线复核，不把可能敏感的原始输出写进错误消息。
        error.raw_stdout, error.raw_stderr = stdout, stderr
        raise


def combined_output(result, entry='cli'):
    """保留原始进程结果，仅为既有文案断言合并校验后的文本。"""
    return ''.join(decode_streams(result.stdout, result.stderr, entry))


def decoded_result(result):
    """兼容原先使用 text=True 的 CLI 调用者，同时保留两路原始字节。"""
    stdout, stderr = decode_streams(result.stdout, result.stderr)
    result.raw_stdout, result.raw_stderr = result.stdout, result.stderr
    result.stdout, result.stderr = stdout, stderr
    return result
