import os
import subprocess
import sys
import time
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
    const string Name = "RawPipeAckTest_9f3a";
    static void L(string s) { Console.Write(s + "\n"); }

    static void Main()
    {
        var server = new Thread(() =>
        {
            try
            {
                using (var srv = new NamedPipeServerStream(Name, PipeDirection.InOut, 1,
                           PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
                {
                    srv.WaitForConnection();
                    srv.ReadMode = PipeTransmissionMode.Byte;

                    byte[] hdr = new byte[4];
                    int off = 0;
                    while (off < 4) { int n = srv.Read(hdr, off, 4 - off); if (n <= 0) return; off += n; }
                    int len = BitConverter.ToInt32(hdr, 0);
                    L("S-len=" + len);

                    byte[] buf = new byte[len];
                    off = 0;
                    while (off < len) { int n = srv.Read(buf, off, len - off); if (n <= 0) return; off += n; }
                    L("S-payload=" + Encoding.UTF8.GetString(buf));

                    byte[] ack = Encoding.UTF8.GetBytes("AUTO7Z_ACK_OK");
                    srv.Write(ack, 0, ack.Length);
                    srv.Flush();
                    L("S-ackwritten");
                    srv.WaitForPipeDrain();
                    L("S-drained");
                }
            }
            catch (Exception e) { L("S-EX " + e.GetType().Name + ": " + e.Message); }
        });
        server.IsBackground = true;
        server.Start();
        Thread.Sleep(500);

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

                cli.ReadTimeout = 3000;
                byte[] rbuf = new byte[32];
                int r = cli.Read(rbuf, 0, rbuf.Length);
                L("C-read=" + r);
                if (r > 0) L("C-reply=[" + Encoding.UTF8.GetString(rbuf, 0, r).Trim() + "]");
            }
        }
        catch (Exception e) { L("C-EX " + e.GetType().Name + ": " + e.Message); }

        Thread.Sleep(300);
    }
}
'''


def main():
    os.makedirs(SDK, exist_ok=True)
    cs = Path(SDK) / "p.cs"
    cs.write_text(CS, encoding="utf-8")
    exe = Path(SDK) / "p.exe"
    r = subprocess.run([r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe",
                        "/nologo", "/out:" + str(exe), str(cs)],
                       capture_output=True, text=True, encoding="utf-8", errors="replace")
    if r.returncode != 0:
        print("编译失败: " + (r.stderr or r.stdout)[:800])
        return 1

    print("=" * 66)
    print("裸管道实验：InOut + 长度前缀 + ACK 是否可行")
    print("=" * 66)
    p = subprocess.run([str(exe)], capture_output=True, text=True,
                       encoding="utf-8", errors="replace", timeout=30)
    for line in ((p.stdout or "") + (p.stderr or "")).strip().splitlines():
        print("  " + line)
    return 0


if __name__ == "__main__":
    sys.exit(main())
