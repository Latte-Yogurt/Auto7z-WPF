import os
import subprocess
import sys
import tempfile
from pathlib import Path

# [test_temp] 导入即改道
# 本脚本在模块级把 %TEMP% 拼进常量。若不先改道，直接运行
# `python raw_pipe_test.py` 会把产物建到 AppData\Local\Temp\ **根层**，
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

SDK = os.path.join(os.environ.get("TEMP", r"C:\Windows\Temp"), "rawpipe")

# 不经过产品代码，直接用 .NET 原语复现「服务端 InOut + 客户端 InOut + 写长度前缀 + 回 ACK + 读 ACK」
CS = r'''
using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;

class P
{
    static readonly string Name = "RawPipeAckTest_" + Guid.NewGuid().ToString("N");
    static void L(string s) { Console.Write(s + "\n"); }

    static byte[] ReadExactly(Stream pipe, int count)
    {
        byte[] buffer = new byte[count];
        int offset = 0;
        while (offset < count)
        {
            int n = pipe.Read(buffer, offset, count - offset);
            if (n == 0) throw new EndOfStreamException();
            offset += n;
        }
        return buffer;
    }

    static int Main()
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        bool serverOk = false;
        var server = new Thread(() =>
        {
            try
            {
                using (var srv = new NamedPipeServerStream(Name, PipeDirection.InOut, 1,
                           PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
                {
                    srv.WaitForConnection();
                    srv.ReadMode = PipeTransmissionMode.Byte;

                    int len = BitConverter.ToInt32(ReadExactly(srv, 4), 0);
                    L("S-len=" + len);
                    if (len != 11) throw new InvalidDataException("length");
                    string payload = Encoding.UTF8.GetString(ReadExactly(srv, len));
                    if (payload != "hello-world") throw new InvalidDataException("payload");
                    L("S-payload=" + payload);

                    byte[] ack = Encoding.UTF8.GetBytes("AUTO7Z_ACK_OK");
                    srv.Write(ack, 0, ack.Length);
                    srv.Flush();
                    L("S-ackwritten");
                    srv.WaitForPipeDrain();
                    L("S-drained");
                }
                serverOk = true;
            }
            catch (Exception e) { L("S-EX " + e.GetType().Name + ": " + e.Message); }
        });
        server.IsBackground = true;
        server.Start();

        try
        {
            using (var cli = new NamedPipeClientStream(".", Name, PipeDirection.InOut))
            {
                cli.Connect(3000);
                L("C-connected");

                byte[] data = Encoding.UTF8.GetBytes("hello-world");
                byte[] hdr = BitConverter.GetBytes(data.Length);
                cli.Write(hdr, 0, hdr.Length);
                cli.Write(data, 0, data.Length);
                cli.Flush();
                L("C-sent");

                // .NET Framework 管道不支持 ReadTimeout。由外层进程设硬上限。
                const string expected = "AUTO7Z_ACK_OK";
                string reply = Encoding.UTF8.GetString(ReadExactly(cli, Encoding.UTF8.GetByteCount(expected)));
                if (reply != expected || cli.ReadByte() != -1) throw new InvalidDataException("ACK");
                L("C-reply=[" + reply + "]");
            }
        }
        catch (Exception e) { L("C-EX " + e.GetType().Name + ": " + e.Message); return 1; }

        return server.Join(3000) && serverOk ? 0 : 1;
    }
}
'''


def main():
    os.makedirs(SDK, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=SDK) as folder:
        return run_probe(Path(folder))


def run_probe(folder):
    cs = folder / "p.cs"
    cs.write_text(CS, encoding="utf-8")
    exe = folder / "p.exe"
    r = subprocess.run([r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe",
                        "/nologo", "/out:" + str(exe), str(cs)],
                       capture_output=True, text=True, encoding="utf-8", errors="replace")
    if r.returncode != 0:
        print("编译失败: " + (r.stderr or r.stdout)[:800])
        return 1

    print("=" * 66)
    print("裸管道实验：InOut + 长度前缀 + ACK 是否可行")
    print("=" * 66)
    try:
        p = subprocess.run([str(exe)], capture_output=True, text=True,
                           encoding="utf-8", errors="replace", timeout=10)
    except subprocess.TimeoutExpired:
        print("FAIL: 管道握手超时")
        return 1
    lines = p.stdout.splitlines()
    for line in lines + p.stderr.splitlines():
        print("  " + line)
    if p.returncode != 0 or "S-drained" not in lines or "C-reply=[AUTO7Z_ACK_OK]" not in lines:
        print("FAIL: 管道握手未完成，退出码=%d" % p.returncode)
        return 1
    print("PASS")
    return 0


if __name__ == "__main__":
    sys.exit(main())
