using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

[assembly: AssemblyTitle("TagShelf")]
[assembly: AssemblyDescription("TagShelf Media Organizer")]
[assembly: AssemblyCompany("Bikram Agarwal")]
[assembly: AssemblyProduct("TagShelf")]

internal static class Launcher
{
    [STAThread]
    private static void Main(string[] args)
    {
        string rootDir = AppDomain.CurrentDomain.BaseDirectory;
        string appDir = Path.Combine(rootDir, "app");
        string targetExe = Path.Combine(appDir, "TagShelf.exe");

        if (!File.Exists(targetExe))
        {
            MessageBoxW(
                IntPtr.Zero,
                "Could not find TagShelf runtime at:\n" + targetExe,
                "TagShelf",
                0x10 /* MB_ICONERROR */);
            return;
        }

        string arguments = BuildArgumentString(args);
        var startInfo = new ProcessStartInfo
        {
            FileName = targetExe,
            Arguments = arguments,
            WorkingDirectory = appDir,
            UseShellExecute = false
        };

        Process.Start(startInfo);
    }

    private static string BuildArgumentString(string[] args)
    {
        if (args == null || args.Length == 0) return string.Empty;
        string[] quoted = new string[args.Length];
        for (int index = 0; index < args.Length; index++)
        {
            string value = args[index];
            quoted[index] = value.IndexOfAny(new[] { ' ', '\t', '"' }) >= 0
                ? "\"" + value.Replace("\"", "\\\"") + "\""
                : value;
        }
        return string.Join(" ", quoted);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);
}
