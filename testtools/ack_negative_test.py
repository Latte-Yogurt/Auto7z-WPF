import os
import subprocess
import sys
import time
from pathlib import Path

# [test_temp] 导入即改道
# 本脚本在模块级把 %TEMP% 拼进常量。若不先改道，直接运行
# `python ack_negative_test.py` 会把产物建到 AppData\Local\Temp\ **根层**，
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

SDK = os.path.join(os.environ.get("TEMP", r"C:\Windows\Temp"), "ackneg")

# 验证：接收方**没有**回 ACK 时，发送方必须认定交接失败（返回 false），
# 这样调用方才会自己接住这批文件 —— 而不是以为转发成功然后退出。
CS = r'''
using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;

class P
{
    const string Name = "AckNegTest_1a2b";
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

                    byte[] buf = new byte[len];
                    off = 0;
                    while (off < len) { int n = srv.Read(buf, off, len - off); if (n <= 0) return; off += n; }
                    L("S-read ok, 故意不回 ACK，直接断开");
                    // 不回 ACK —— 模拟「接收方读完就崩了」
                }
            }
            catch (Exception e) { L("S-EX " + e.GetType().Name); }
        });
        server.IsBackground = true;
        server.Start();
        Thread.Sleep(400);

        bool ok;
        var sw = System.Diagnostics.Stopwatch.StartNew();

        using (var cli = new NamedPipeClientStream(".", Name, PipeDirection.InOut))
        {
            cli.Connect(3000);
            byte[] data = Encoding.UTF8.GetBytes("payload");
            byte[] hdr = BitConverter.GetBytes(data.Length);
            cli.Write(hdr, 0, hdr.Length);
            cli.Write(data, 0, data.Length);
            cli.Flush();

            // 与产品同构的等待：独立线程阻塞读 + 主线程限时
            bool? result = null;
            var reader = new Thread(() =>
            {
                try
                {
                    byte[] b = new byte[32];
                    int r = cli.Read(b, 0, b.Length);
                    if (r <= 0) { result = false; return; }
                    string reply = Encoding.UTF8.GetString(b, 0, r).Trim();
                    result = reply == "AUTO7Z_ACK_OK";
                }
                catch { result = false; }
            }) { IsBackground = true };
            reader.Start();

            ok = reader.Join(2000) && result == true;
        }
        sw.Stop();

        L("RESULT=" + ok);
        L("ELAPSED_MS=" + sw.ElapsedMilliseconds);
        L(ok ? "!! 失败路径不合格：没收到 ACK 却判成功"
             : "OK 没收到 ACK 时判为失败，调用方会自己接住文件");
        Thread.Sleep(200);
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
    print("负向验证：接收方不回 ACK 时必须判失败")
    print("=" * 66)
    p = subprocess.run([str(exe)], capture_output=True, text=True,
                       encoding="utf-8", errors="replace", timeout=30)
    out = (p.stdout or "") + (p.stderr or "")
    for line in out.strip().splitlines():
        print("  " + line)
    return 0 if "RESULT=False" in out else 1


if __name__ == "__main__":
    sys.exit(main())
