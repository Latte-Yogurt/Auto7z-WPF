// C# 5; compile with framework csc.exe, no reference to Auto7z required.
// Metadata only, on an independently verified fresh build. No migration, fixture
// writes or private invocations. The old runtime scenarios remain BLOCKED_SAFE.
using System;
using System.IO;
using System.Reflection;

internal static class MoveProbe
{
    const BindingFlags Flags = BindingFlags.Static | BindingFlags.Instance
                             | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    static string LocalAbsolute(string path)
    {
        if (path.Length < 4 || path[1] != ':' || path[2] != '\\' || path.IndexOf(':', 2) >= 0
            || !String.Equals(path, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase)
            || new DriveInfo(path.Substring(0, 3)).DriveType != DriveType.Fixed)
            throw new ArgumentException("Use absolute, normalized local paths on a fixed drive");
        return path;
    }

    static void CheckParents(string path)
    {
        DirectoryInfo dir = Directory.GetParent(path);
        if (dir == null) throw new ArgumentException("Missing parent");
        while (dir != null)
        {
            if (!dir.Exists || (dir.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Missing or linked parent: " + dir.FullName);
            dir = dir.Parent;
        }
    }

    static int Main(string[] args)
    {
        // Reject the old two-argument invocation without touching either path.
        Console.Error.WriteLine("BLOCKED_SAFE: migration, concurrent changes and rollback NOT exercised.");
        if (args.Length != 1) return 6;
        try
        {
            string exe = LocalAbsolute(args[0]);
            CheckParents(exe);
            if (!String.Equals(Path.GetFileName(exe), "Auto7z.exe", StringComparison.OrdinalIgnoreCase)
                || (File.GetAttributes(exe) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new ArgumentException("Expected an ordinary Auto7z.exe file");

            Type mover = Assembly.ReflectionOnlyLoadFrom(exe).GetType("Auto7z_WPF.Services.DataDirectoryMover", true);
            MethodInfo entry = mover.GetMethod("MoveDataDirectory", BindingFlags.Static | BindingFlags.Public,
                null, new Type[] { typeof(string), typeof(string) }, null);
            if (entry == null || entry.ReturnType != typeof(bool)
                || mover.GetMember("CopyThenDeleteSource", Flags).Length != 0
                || mover.GetMember("CopyOneFile", Flags).Length != 0)
            {
                Console.Error.WriteLine("FAIL: public transaction missing or retired copy wrapper present");
                return 1;
            }
            Console.WriteLine("Metadata only: transaction present; retired wrappers absent.");
            return 6; // Never publish a runtime pass based on metadata.
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.GetType().Name);
            return 2;
        }
    }
}
