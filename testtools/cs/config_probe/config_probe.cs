// C# 5 / .NET Framework. run_cs_probes.py passes the assembly and an empty work directory.
// No application entry point, window, archive task, migration, shell registration or user data.
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

internal static class ConfigProbe
{
    private static readonly Encoding Utf8 = new UTF8Encoding(false);
    private static readonly string[] Keys = ("Language Volume Format Password Zstd GenerateSHA256 " +
        "ChecksumAlgorithm AutoSave IsTopMost RuntimeMode OutputPath IsSolidMode IsEncFileName " +
        "CompressionLevel UnzipPassword ErrorLevel OperationMode ThemeMode ThemeColor").Split(' ');
    private const string Extra = "ProbeOnly";
    private const string Previous = "{\"Volume\":3981,\"Password\":\" old \",\"UnzipPassword\":\"   \"," +
        "\"AutoSave\":true,\"ProbeOnly\":\"retained\"}";
    private static string data, primary, backup;
    private static Type viewModel, paths;
    private static FieldInfo tracked;
    private static MethodInfo parse;
    private static object service;
    private static int total, failures;

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private static void Check(string name, bool ok)
    {
        total++;
        if (!ok) failures++;
        Console.WriteLine("CHECK|" + name + (ok ? "|PASS" : "|FAIL"));
    }

    private static object Call(object target, string name, params object[] args)
    {
        return target.GetType().GetMethod(name).Invoke(target, args);
    }

    private static object Get(object target, string name)
    {
        return target.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).GetValue(target, null);
    }

    private static void Set(object target, string name, object value)
    {
        target.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).SetValue(target, value, null);
    }

    private static bool Same(string file, byte[] bytes)
    {
        return File.Exists(file) && File.ReadAllBytes(file).SequenceEqual(bytes);
    }

    private static Dictionary<string, string> Document()
    {
        return (Dictionary<string, string>)parse.Invoke(null, new object[] { File.ReadAllText(primary, Utf8) });
    }

    private static bool HasKeys(bool extension)
    {
        Dictionary<string, string> doc = Document();
        return doc != null && doc.Count == Keys.Length + (extension ? 1 : 0) && Keys.All(doc.ContainsKey)
            && (!extension || (doc.ContainsKey(Extra) && doc[Extra] == "retained"));
    }

    private static void ValidatePath(string path)
    {
        Require(path.Length > 3 && path[1] == ':' && path[2] == '\\' && path.IndexOf(':', 2) < 0
            && Path.GetFullPath(path) == path, "Expected a normalized local absolute path");
        for (string p = path; p != null; p = Path.GetDirectoryName(p))
            Require((File.GetAttributes(p) & FileAttributes.ReparsePoint) == 0, "Refusing redirected path");
    }

    private static void CheckPaths()
    {
        Require(!(bool)paths.GetProperty("IsPortable").GetValue(null, null)
            && (string)paths.GetProperty("DataDirectory").GetValue(null, null) == data
            && (string)paths.GetProperty("LogDirectory").GetValue(null, null) == Path.Combine(data, "Logs")
            && (string)Get(service, "ConfigPath") == primary && (string)Get(service, "BackupPath") == backup,
            "Unexpected configuration or log location");
    }

    private static void Setup(string[] args)
    {
        Require(args.Length == 2, "Expected product assembly and existing empty work directory");
        ValidatePath(args[0]);
        ValidatePath(args[1]);
        Require(File.Exists(args[0]) && Directory.GetFileSystemEntries(args[1]).Length == 0,
            "Expected product assembly and existing empty work directory");
        Environment.SetEnvironmentVariable("AUTO7Z_DATA_ROOT", args[1], EnvironmentVariableTarget.Process);
        Environment.SetEnvironmentVariable("AUTO7Z_NO_WATCHDOG", "1", EnvironmentVariableTarget.Process);
        data = Path.Combine(args[1], "Auto7z");
        primary = Path.Combine(data, "Auto7z.json");
        backup = primary + ".bak";
        Assembly product = Assembly.LoadFrom(args[0]);
        paths = product.GetType("Auto7z_WPF.Services.AppPaths", true);
        paths.GetProperty("IsPortable").SetValue(null, false, null);
        service = Activator.CreateInstance(product.GetType("Auto7z_WPF.Services.ConfigService", true));
        CheckPaths();
        parse = product.GetType("Auto7z_WPF.Services.JsonConfig", true).GetMethod("Parse");
        tracked = product.GetType("Auto7z_WPF.Services.SevenZipService", true).GetField("_runningProcesses",
            BindingFlags.Static | BindingFlags.NonPublic);
        viewModel = product.GetType("Auto7z_WPF.Auto7zViewModel", true);
    }

    private static object NewModel()
    {
        // The constructor checks for .config alongside this isolated probe, not the product.
        Require(!(bool)paths.GetMethod("DetectPortableFromDisk").Invoke(null, null), "Portable path not allowed");
        object vm = Activator.CreateInstance(viewModel);
        CheckPaths();
        return vm;
    }

    private static void Close(object vm)
    {
        // OnClosing only visits this assembly's in-process tracking list. Never run with any entries.
        Require(tracked != null && ((ICollection)tracked.GetValue(null)).Count == 0, "Unexpected tracked processes");
        Call(vm, "OnClosing");
    }

    private static void RoundTrip()
    {
        object cfg = Call(service, "Load");
        Check("new_19_keys_no_backup", HasKeys(false) && !File.Exists(backup) && (string)Get(cfg, "Volume") == "2000");
        Check("theme_defaults", (string)Get(cfg, "ThemeMode") == "Light" && (string)Get(cfg, "ThemeColor") == "#1C71D8");
        string partial = "{\"Language\":\" en-US \",\"Volume\":\" 3107 \",\"Password\":\" \\tseed  \"," +
            "\"UnzipPassword\":\"  \\t \",\"Zstd\":\"invalid\",\"ProbeOnly\":\"retained\"}";
        File.WriteAllText(primary, partial, Utf8);
        cfg = Call(service, "Load");
        Check("fill_keys_keeps_extension", HasKeys(true) && Same(backup, Utf8.GetBytes(partial)));
        Check("legacy_theme", Document()["ThemeMode"] == "Light" && Document()["ThemeColor"] == "#1C71D8");
        Check("normalization_non_password", (string)Get(cfg, "Volume") == "3107"
            && (string)Get(cfg, "Language") == "en-US" && (bool)Get(cfg, "Zstd"));
        Check("preserve_zip_edges", (string)Get(cfg, "Password") == " \tseed  ");
        Check("preserve_unzip_whitespace", (string)Get(cfg, "UnzipPassword") == "  \t ");
        const string zip = " \t\u3000 ";
        const string unzip = "  \u4e2d\"ab\\cd\t ";
        Set(cfg, "Password", zip);
        Set(cfg, "UnzipPassword", unzip);
        byte[] before = File.ReadAllBytes(primary);
        Check("changed_save_rotates", (bool)Call(service, "Save", cfg) && Same(backup, before) && HasKeys(true));
        byte[] saved = File.ReadAllBytes(primary);
        cfg = Call(service, "Load");
        Check("save_load_both_exact", (string)Get(cfg, "Password") == zip && (string)Get(cfg, "UnzipPassword") == unzip);
        DateTime lastBackup = File.GetLastWriteTimeUtc(backup);
        Check("unchanged_save_no_rotation", (bool)Call(service, "Save", cfg) && Same(backup, before) && Same(primary, saved)
            && File.GetLastWriteTimeUtc(backup) == lastBackup);
        Check("single_key_update", (bool)Call(service, "Update", "UnzipPassword", "  \t  "));
        cfg = Call(service, "Load");
        Check("update_preserves_other_keys", (string)Get(cfg, "Password") == zip
            && (string)Get(cfg, "UnzipPassword") == "  \t  " && HasKeys(true));
    }

    private static void CheckOverrides(string root)
    {
        // 只调用无副作用的解析器，不允许非法样本进入配置读写路径。
        MethodInfo resolve = paths.GetMethod("GetDataRootOverride", BindingFlags.Static | BindingFlags.NonPublic);
        try
        {
            foreach (string sample in new[] { "relative", @"\rooted", "/rooted", root.Substring(0, 2) + "relative" })
            {
                Environment.SetEnvironmentVariable("AUTO7Z_DATA_ROOT", sample);
                Check("reject_partial_" + sample, resolve.Invoke(null, null) == null);
            }
            Environment.SetEnvironmentVariable("AUTO7Z_DATA_ROOT", "  " + root.Replace('\\', '/') + "  ");
            Check("absolute_slashes", (string)resolve.Invoke(null, null) == root);
        }
        finally { Environment.SetEnvironmentVariable("AUTO7Z_DATA_ROOT", root); }
        CheckPaths();
    }

    private static void ModeAndVolume()
    {
        MethodInfo mode = paths.Assembly.GetType("Auto7z_WPF.Services.ShellCommandService", true).GetMethod("ParseOperationMode");
        foreach (string invalid in new[] { "1", "2", "Auto,Zip", "Zip,Zip", "-1" })
            Check("invalid_mode_" + invalid, mode.Invoke(null, new object[] { invalid }).ToString() == "Auto");
        foreach (string name in new[] { " zIp ", "-Z", "壓縮", "压缩" })
            Check("zip_mode_" + name, mode.Invoke(null, new object[] { name }).ToString() == "Zip");
        foreach (string name in new[] { "unzip", "-UZ", "解壓", "解压" })
            Check("unzip_mode_" + name, mode.Invoke(null, new object[] { name }).ToString() == "UnZip");
        object cfg = Call(service, "Load");
        foreach (string volume in new[] { "", "  ", "0", " 37 " })
        {
            Set(cfg, "Volume", volume);
            Check("volume_restart_" + volume, (bool)Call(service, "Save", cfg)
                && (string)Get(Call(service, "Load"), "Volume") == volume.Trim());
        }
    }

    private static void ThemeRoundTrip()
    {
        File.WriteAllText(primary, "{\"ThemeMode\":\"nightly\",\"ThemeColor\":\"#12345678\",\"ProbeOnly\":\"retained\"}", Utf8);
        object vm = NewModel();
        Call(vm, "LoadConfig");
        Check("theme_malformed", (string)Get(vm, "ThemeMode") == "Light" && (string)Get(vm, "ThemeColor") == "#1C71D8");
        Set(vm, "ThemeColor", "#16aBcD");
        Set(vm, "ThemeMode", "Dark");
        Check("theme_explicit_save", (bool)Call(vm, "SaveConfig") && HasKeys(true)
            && Document()["ThemeColor"] == "#16ABCD" && Document()["ThemeMode"] == "Dark");
        vm = NewModel();
        Call(vm, "LoadConfig");
        Check("theme_restart", (string)Get(vm, "ThemeColor") == "#16ABCD" && (string)Get(vm, "ThemeMode") == "Dark");
        Set(vm, "ThemeMode", "Light");
        Set(vm, "ThemeColor", "#000000");
        Set(vm, "AutoSave", false);
        Close(vm);
        Check("theme_autosave_off", Document()["ThemeMode"] == "Dark" && Document()["ThemeColor"] == "#16ABCD" && HasKeys(true));
        vm = NewModel();
        Call(vm, "LoadConfig");
        Set(vm, "ThemeMode", "Auto");
        Set(vm, "ThemeColor", "#FFFFFF");
        Set(vm, "AutoSave", true);
        Close(vm);
        Check("theme_autosave_on", Document()["ThemeMode"] == "Auto" && Document()["ThemeColor"] == "#FFFFFF" && HasKeys(true));
        // 显式选择的 Auto 必须跨启动保留，只有重置命令才回到 Light。
        vm = Activator.CreateInstance(viewModel.Assembly.GetType("Auto7z_WPF.MainWindowViewModel", true), true);
        Call(vm, "LoadConfig");
        Check("theme_auto_restart", (string)Get(vm, "ThemeMode") == "Auto" && Document()["ThemeMode"] == "Auto");
        ((System.Windows.Input.ICommand)Get(vm, "ResetThemeCommand")).Execute(null);
        Check("theme_reset", (string)Get(vm, "ThemeMode") == "Light" && (string)Get(vm, "ThemeColor") == "#1C71D8"
            && (bool)Call(vm, "SaveConfig") && Document()["ThemeMode"] == "Light" && HasKeys(true));
    }

    private static void LockedPrimary(bool autoSave)
    {
        string label = autoSave ? "auto_on" : "auto_off";
        object vm = NewModel();
        Call(vm, "LoadConfig"); // A prior successful load must not authorize a later failed one.
        File.WriteAllText(primary, Previous, Utf8);
        byte[] prior = File.ReadAllBytes(backup);
        using (File.Open(primary, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Call(vm, "LoadConfig");
            Check(label + "_temporary_defaults", (string)Get(vm, "Volume") == "2000" && (string)Get(vm, "Password") == "");
            Check(label + "_locked_save_rejected", !(bool)Call(vm, "SaveConfig"));
            Check(label + "_locked_update_rejected", !(bool)Call(service, "Update", "Volume", "4055"));
        }
        Set(vm, "AutoSave", autoSave);
        Close(vm);
        Check(label + "_unlocked_close_preserves_bytes", Same(primary, Utf8.GetBytes(Previous)) && Same(backup, prior));
    }

    private static void ExplicitSave()
    {
        File.WriteAllText(primary, Previous, Utf8);
        object vm = NewModel();
        using (File.Open(primary, FileMode.Open, FileAccess.Read, FileShare.None)) Call(vm, "LoadConfig");
        Set(vm, "Volume", "4281");
        Set(vm, "Password", "  synthetic  ");
        Check("explicit_retry_succeeds", (bool)Call(vm, "SaveConfig") && HasKeys(true)
            && Document()["Volume"] == "4281" && Same(backup, Utf8.GetBytes(Previous)));
        Set(vm, "Volume", "4282");
        Close(vm);
        Check("explicit_save_reenables_automatic_save", Document()["Volume"] == "4282" && HasKeys(true));
        vm = NewModel();
        Call(vm, "LoadConfig");
        Set(vm, "Volume", "9999");
        Set(vm, "AutoSave", false);
        Close(vm);
        Check("successful_load_auto_off_only_switch", Document()["Volume"] == "4282"
            && !Boolean.Parse(Document()["AutoSave"]) && Document()["Password"] == "  synthetic  " && HasKeys(true));
    }

    private static string[] Evidence()
    {
        return Directory.GetFiles(data, "Auto7z.json.broken-*");
    }

    private static void Recovery()
    {
        byte[] broken = Utf8.GetBytes("\ufeff{\r\n  \"Volume\": 1,\r\n}\r\n");
        byte[] good = Utf8.GetBytes(Previous);
        File.WriteAllBytes(primary, broken);
        File.WriteAllBytes(backup, good);
        object vm = NewModel();
        int evidenceCount = Evidence().Length;
        using (File.Open(backup, FileMode.Open, FileAccess.Read, FileShare.None)) Call(vm, "LoadConfig");
        Close(vm);
        Check("locked_backup_no_reset_or_rotation", Same(primary, broken) && Same(backup, good)
            && Evidence().Length == evidenceCount);

        File.WriteAllBytes(primary, broken);
        File.WriteAllBytes(backup, good);
        vm = NewModel();
        // Allow reads and evidence copying but refuse the atomic replacement until after LoadConfig.
        using (File.Open(primary, FileMode.Open, FileAccess.Read, FileShare.Read)) Call(vm, "LoadConfig");
        Check("failed_rollback_uses_backup_in_memory", (string)Get(vm, "Volume") == "3981"
            && (string)Get(vm, "Password") == " old ");
        Close(vm);
        Check("failed_rollback_no_automatic_retry", Same(primary, broken) && Same(backup, good));

        File.WriteAllBytes(primary, broken);
        File.WriteAllBytes(backup, good);
        string[] previous = Evidence();
        object recovered = Call(service, "Load");
        string[] evidence = Evidence().Except(previous).ToArray();
        Check("recovery_keeps_evidence_exact", evidence.Length == 1 && Same(evidence[0], broken));
        Check("recovery_keeps_backup_exact", Same(backup, good) && HasKeys(true) && Document()["Volume"] == "3981");
        Check("recovery_preserves_both_passwords", (string)Get(recovered, "Password") == " old "
            && (string)Get(recovered, "UnzipPassword") == "   ");
        File.WriteAllBytes(primary, broken);
        File.WriteAllText(backup, "[invalid]", Utf8);
        previous = Evidence();
        object rebuilt = Call(service, "Load");
        evidence = Evidence().Except(previous).ToArray();
        Check("both_malformed_rebuild_defaults", HasKeys(false) && (string)Get(rebuilt, "Volume") == "2000"
            && evidence.Length == 1 && Same(evidence[0], broken));
        Check("no_temp_residue", Directory.GetFiles(data, "Auto7z.json.tmp.*").Length == 0
            && Directory.GetFiles(data, "Auto7z.json.rollback.*").Length == 0);
    }

    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            Setup(args);
            CheckOverrides(args[1]);
            RoundTrip();
            ModeAndVolume();
            ThemeRoundTrip();
            LockedPrimary(true);
            LockedPrimary(false);
            ExplicitSave();
            Recovery();
            Console.WriteLine("TOTAL=" + total + " FAIL=" + failures);
            return failures == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("PROBE_ERROR|" + ex.GetBaseException().GetType().Name + "|after=" + total);
            return 2;
        }
    }
}
