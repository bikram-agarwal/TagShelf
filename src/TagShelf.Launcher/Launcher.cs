using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

[assembly: AssemblyTitle("TagShelf")]
[assembly: AssemblyDescription("TagShelf Media Organizer")]
[assembly: AssemblyCompany("Bikram Agarwal")]
[assembly: AssemblyProduct("TagShelf")]

internal static class Launcher
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args != null && args.Length >= 5 &&
            string.Equals(args[0], "--apply-update", StringComparison.OrdinalIgnoreCase))
        {
            int processId;
            if (int.TryParse(args[1], out processId))
            {
                ApplyPortableUpdate(processId, args[2], args[3], args[4]);
                return;
            }
        }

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

    /// <summary>
    /// Runs from a copy of TagShelf.exe in %TEMP% to swap the staged portable/lite update into place
    /// after the running TagShelf process exits — with zero PowerShell or cmd.exe invocation.
    /// </summary>
    private static void ApplyPortableUpdate(int processId, string installRoot, string stagingDir, string zipPath)
    {
        try { Directory.SetCurrentDirectory(Path.GetTempPath()); } catch { }

        // 1. Wait for TagShelf to exit cleanly so all file handles in app\ are released.
        try
        {
            using (Process runningProcess = Process.GetProcessById(processId))
            {
                runningProcess.WaitForExit(30000);
            }
        }
        catch (ArgumentException) { /* Already exited */ }
        catch (InvalidOperationException) { /* Already exited */ }
        catch { }

        Thread.Sleep(400);

        string appDir = Path.Combine(installRoot, "app");
        string backupDir = Path.Combine(installRoot, "app.old");
        string stagedAppDir = Path.Combine(stagingDir, "app");
        string launcherExe = Path.Combine(installRoot, "TagShelf.exe");

        bool movedOldApp = false;
        try
        {
            TryDeleteDirectory(backupDir);

            // 2. Move current app\ aside (with brief retry for transient AV/indexer locks).
            if (Directory.Exists(appDir))
            {
                bool moved = false;
                for (int attempt = 0; attempt < 20; attempt++)
                {
                    try
                    {
                        Directory.Move(appDir, backupDir);
                        moved = true;
                        movedOldApp = true;
                        break;
                    }
                    catch
                    {
                        Thread.Sleep(300);
                    }
                }

                if (!moved)
                {
                    throw new IOException("Could not replace locked app folder: " + appDir);
                }
            }

            // 3. Move staged app\ into place (atomic same-volume rename).
            Directory.Move(stagedAppDir, appDir);

            // 4. Update root-level files (including TagShelf.exe) without touching Data\ or user files.
            foreach (string stagedFile in Directory.GetFiles(stagingDir))
            {
                string fileName = Path.GetFileName(stagedFile);
                string destinationFile = Path.Combine(installRoot, fileName);
                File.Copy(stagedFile, destinationFile, true);
            }

            // Ensure .portable marker remains present for portable/lite builds.
            string portableMarker = Path.Combine(installRoot, ".portable");
            if (!File.Exists(portableMarker))
            {
                File.WriteAllBytes(portableMarker, new byte[0]);
            }
        }
        catch (Exception ex)
        {
            WriteUpdateErrorLog(installRoot, ex);

            // Roll back so the user is never left with a broken install.
            if (movedOldApp && !Directory.Exists(appDir) && Directory.Exists(backupDir))
            {
                try { Directory.Move(backupDir, appDir); } catch { }
            }
        }
        finally
        {
            // 5. Best-effort cleanup of backup, staging, and downloaded zip.
            TryDeleteDirectory(backupDir);
            TryDeleteDirectory(stagingDir);
            TryDeleteFile(zipPath);

            // 6. Relaunch TagShelf.
            if (File.Exists(launcherExe))
            {
                try
                {
                    var relaunchInfo = new ProcessStartInfo
                    {
                        FileName = launcherExe,
                        WorkingDirectory = installRoot,
                        UseShellExecute = false
                    };
                    Process.Start(relaunchInfo);
                }
                catch { }
            }
        }
    }

    private static void WriteUpdateErrorLog(string installRoot, Exception error)
    {
        try
        {
            string logDir = Path.Combine(Path.Combine(installRoot, "Data"), "diagnostics");
            if (!Directory.Exists(logDir))
            {
                logDir = Path.GetTempPath();
            }

            string errorLogPath = Path.Combine(logDir, "update-helper-error.log");
            string entry = "[" + DateTime.UtcNow.ToString("o") + "] Portable update swap failed: " + error.Message + Environment.NewLine;
            File.AppendAllText(errorLogPath, entry, Encoding.UTF8);
        }
        catch { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, true);
            }
        }
        catch { }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch { }
    }

    private static string BuildArgumentString(string[] args)
    {
        if (args == null || args.Length == 0) return string.Empty;
        string[] quoted = new string[args.Length];
        for (int index = 0; index < args.Length; index++)
        {
            string value = args[index];
            if (value.Length == 0 || value.IndexOfAny(new[] { ' ', '\t', '"' }) >= 0)
            {
                var sb = new StringBuilder();
                sb.Append('"');
                int backslashes = 0;
                foreach (char ch in value)
                {
                    if (ch == '\\')
                    {
                        backslashes++;
                    }
                    else if (ch == '"')
                    {
                        sb.Append('\\', backslashes * 2 + 1);
                        sb.Append('"');
                        backslashes = 0;
                    }
                    else
                    {
                        if (backslashes > 0)
                        {
                            sb.Append('\\', backslashes);
                            backslashes = 0;
                        }
                        sb.Append(ch);
                    }
                }
                if (backslashes > 0)
                {
                    sb.Append('\\', backslashes * 2);
                }
                sb.Append('"');
                quoted[index] = sb.ToString();
            }
            else
            {
                quoted[index] = value;
            }
        }
        return string.Join(" ", quoted);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);
}
