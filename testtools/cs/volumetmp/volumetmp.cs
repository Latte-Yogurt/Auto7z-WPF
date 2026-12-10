using System;
using System.IO;
using System.Reflection;

// 验证 SevenZipService.CollectProducedFiles 对「7-Zip 分卷中间名」的处理。
//
// 背景：7-Zip 写分卷时，正在写的那一卷叫 x.7z.001.tmp，写满改名成 x.7z.001
// 再开下一个 .tmp。进程被强杀时磁盘上留下「若干正式卷 + 一个 .tmp」。
// 早先 CollectProducedFiles 只认纯数字后缀，于是那个 .tmp 既不在校验清单里、
// 也不会被当成产物清理 —— 崩溃残留里永远留着一个含义不明的文件。
//
// 用法: volume_tmp_probe.exe <Auto7z.exe 路径>
// 退出码: 0 = 全部符合预期, 1 = 有不符合, 2 = 环境问题
class VolumeTmpProbe
{
    static int failures = 0;

    static void Check(string name, bool ok, string detail)
    {
        if (!ok) failures++;
        Console.WriteLine("  {0} {1,-46} {2}", ok ? "OK  " : "!!  ", name, detail);
    }

    static void Main(string[] args)
    {
        if (args.Length < 1)
        {
            Console.WriteLine("用法: volume_tmp_probe.exe <Auto7z.exe 路径>");
            Environment.Exit(2);
        }

        string asmPath = Path.GetFullPath(args[0]);
        if (!File.Exists(asmPath))
        {
            Console.WriteLine("!! 找不到被测程序: " + asmPath);
            Environment.Exit(2);
        }

        Assembly asm = Assembly.LoadFrom(asmPath);
        Type svc = asm.GetType("Auto7z_WPF.Services.SevenZipService");
        if (svc == null)
        {
            Console.WriteLine("!! 找不到 SevenZipService");
            Environment.Exit(2);
        }

        MethodInfo collect = svc.GetMethod("CollectProducedFiles",
            BindingFlags.Public | BindingFlags.Instance);
        if (collect == null)
        {
            Console.WriteLine("!! 找不到 CollectProducedFiles");
            Environment.Exit(2);
        }

        object instance = Activator.CreateInstance(svc);
        string root = Path.Combine(Path.GetTempPath(), "Auto7zTest_voltmp_" + Guid.NewGuid().ToString("N").Substring(0, 8));

        try
        {
            Directory.CreateDirectory(root);
            string archive = Path.Combine(root, "x.7z");
            string full = root + Path.DirectorySeparatorChar;

            // 现场：3 个正式卷 + 1 个正在写的 .tmp + 1 个无关文件
            //
            // **不能创建名为 x.7z 的文件**：CollectProducedFiles 的第一条分支是
            // 「逻辑名存在就返回它自己」（单卷形态），一旦 x.7z 存在就不会再枚举分卷。
            // 分卷场景的前提恰恰是「只有 .001…落地、没有逻辑名文件」。
            File.WriteAllBytes(Path.Combine(root, "x.7z.001"), new byte[1024]);
            File.WriteAllBytes(Path.Combine(root, "x.7z.002"), new byte[1024]);
            File.WriteAllBytes(Path.Combine(root, "x.7z.003"), new byte[1024]);
            File.WriteAllBytes(Path.Combine(root, "x.7z.004.tmp"), new byte[0]);
            // 无关：卷号后面带字母，不该被当成产物
            File.WriteAllBytes(Path.Combine(root, "x.7z.abc"), new byte[10]);

            var result = (System.Collections.IList)collect.Invoke(instance, new object[] { archive });
            var names = new System.Collections.Generic.List<string>();
            foreach (var o in result) names.Add(Path.GetFileName((string)o));
            names.Sort(StringComparer.OrdinalIgnoreCase);

            Check("正式卷 .001/.002/.003 都被收进产物清单",
                names.Contains("x.7z.001") && names.Contains("x.7z.002") && names.Contains("x.7z.003"),
                "实际=" + string.Join(",", names));

            Check("正在写的 .004.tmp 也被收进产物清单",
                names.Contains("x.7z.004.tmp"),
                names.Contains("x.7z.004.tmp") ? "已收录" : "**漏了**（崩溃残留里会留下含义不明的文件）");

            Check("非数字后缀（x.7z.abc）不被误解为分卷",
                !names.Contains("x.7z.abc"),
                names.Contains("x.7z.abc") ? "**误收**" : "未收录");

            // 单卷场景：逻辑名文件存在时，直接返回单个文件，不枚举。
            string single = Path.Combine(root, "y.7z");
            File.WriteAllBytes(single, new byte[64]);
            var singleResult = (System.Collections.IList)collect.Invoke(instance, new object[] { single });
            Check("单卷归档只返回它自己", singleResult.Count == 1,
                "返回 " + singleResult.Count + " 项");
        }
        catch (Exception e)
        {
            Console.WriteLine("!! 探针异常: " + e.Message);
            Environment.Exit(1);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }

        Console.WriteLine();
        Console.WriteLine(failures == 0 ? "全部通过" : ("失败 " + failures + " 项"));
        Environment.Exit(failures == 0 ? 0 : 1);
    }
}
