using System;
using System.IO;

internal static class LauncherWarningProbe
{
    private static int Main(string[] args)
    {
        if (args.Length != 1 || !File.Exists(args[0])) return 42;
        Console.Error.WriteLine("simulated live collector timeout");
        Console.WriteLine("process continued after warning");
        return 23;
    }
}
