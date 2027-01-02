"""TT-09 纯字节回归：不启动产品、不读取真实输出或配置。"""
import unittest
from codecs import BOM_UTF8
from itertools import product
from types import SimpleNamespace

from probe_output import combined_output, decode_output, decode_streams, decoded_result


class OutputContractTest(unittest.TestCase):
    def test_valid(self):
        texts = ('', 'OK', '中文', '🚀', '行一\r\n行二\r\n', ' \t', 'a\ufeffb', '\ufffd', '\0')
        for entry, stream, text in product(('cli', 'gui'), ('stdout', 'stderr'), texts):
            with self.subTest(entry=entry, stream=stream, text=text):
                raw = text.encode('utf-8')
                self.assertEqual(decode_output(raw, entry, stream), text)

    def test_reject(self):
        invalid = (BOM_UTF8, BOM_UTF8 + b'OK', b'\xff', b'\xe4\xb8', b'\x80',
                   b'\xc0\x80', b'\xed\xa0\x80', b'\xf4\x90\x80\x80', b'\xd6\xd0\xce\xc4')
        for entry, stream, raw in product(('cli', 'gui'), ('stdout', 'stderr'), invalid):
            with self.subTest(entry=entry, stream=stream, raw=raw):
                with self.assertRaises(ValueError):
                    decode_output(raw, entry, stream)

    def test_api(self):
        self.assertEqual(decode_output(b'OK', 'cli'), 'OK')
        for entry, stream in (('unknown', 'stdout'), ('cli', 'log')):
            with self.assertRaises(ValueError):
                decode_output(b'', entry, stream)
        for raw in (None, '', bytearray(), memoryview(b'')):
            with self.assertRaises(TypeError):
                decode_output(raw, 'gui')

    def test_stream_boundaries(self):
        for entry in ('cli', 'gui'):
            self.assertEqual(decode_streams(b'', b'err', entry), ('', 'err'))
            self.assertEqual(decode_streams(b'out', b'', entry), ('out', ''))
            # 合并后可解码，分流却非法：不能让两端补齐字符，也不能掩盖 stderr 的 BOM。
            for out, err in ((b'\xe4', b'\xb8\xad'), (b'OK', BOM_UTF8), (BOM_UTF8, b''), (b'', b'\xff')):
                result = SimpleNamespace(stdout=out, stderr=err, returncode=2)
                with self.assertRaises(ValueError) as caught:
                    combined_output(result, entry)
                self.assertEqual((caught.exception.raw_stdout, caught.exception.raw_stderr), (out, err))
                self.assertEqual((result.stdout, result.stderr, result.returncode), (out, err, 2))

    def test_text_adapter(self):
        raw = ('中文\r\n'.encode(), '🚀'.encode())
        result = SimpleNamespace(stdout=raw[0], stderr=raw[1], returncode=1)
        self.assertEqual(combined_output(result), '中文\r\n🚀')
        self.assertIs(decoded_result(result), result)
        self.assertEqual((result.raw_stdout, result.raw_stderr), raw)
        self.assertEqual((result.stdout, result.stderr, result.returncode), ('中文\r\n', '🚀', 1))


if __name__ == '__main__':
    unittest.main()
