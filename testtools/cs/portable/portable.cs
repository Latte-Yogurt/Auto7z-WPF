using System;
using System.IO;

// Retired driver: the old probe deleted fixtures before checking a Debug-only
// bypass. Neither configuration permits that bypass. Do not load the product,
// start WPF, prepare directories or request registration from this entry point.
class Portable
{
    static bool EnsureIsolated()
    {
        // A necessary precondition only, never evidence of ownership.
        string root = Environment.GetEnvironmentVariable("AUTO7Z_DATA_ROOT");
        return !string.IsNullOrWhiteSpace(root) && Path.IsPathRooted(root);
    }

    static int Main()
    {
        Console.Error.WriteLine("BLOCKED_SAFE: portable migration and Shell synchronization not run.");
        if (!EnsureIsolated()) return 4;
        return 6;
    }
}
