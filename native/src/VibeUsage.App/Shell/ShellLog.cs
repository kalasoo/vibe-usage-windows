using System;
using System.IO;

namespace VibeUsage.App.Shell;

/// <summary>
/// One line per shell decision (tray, open, close and why, activation), so a
/// tester follows the steps and the log explains what happened. Other
/// programs' windows appear by class name only, never by title; no input,
/// settings values or credentials are written.
/// The product's local logs\shell.log rolls over to shell.old.log past 1 MB at start.
/// </summary>
internal static class ShellLog
{
    private const long MaxBytes = 1024 * 1024;
    private static readonly object Gate = new();
    private static string dir = Path.Combine(AppIdentity.LocalData, "logs");

    public static string FilePath => Path.Combine(dir, "shell.log");

    public static void UseDirectory(string? directory)
    {
        if (!string.IsNullOrWhiteSpace(directory)) dir = directory;
        try
        {
            var file = new FileInfo(FilePath);
            if (file.Exists && file.Length > MaxBytes) file.MoveTo(Path.Combine(dir, "shell.old.log"), overwrite: true);
        }
        catch (Exception)
        {
            // Logging never takes the app down.
        }
    }

    public static void Write(string line)
    {
        string text = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{Environment.ProcessId}] {line}{Environment.NewLine}";
        lock (Gate)
        {
            // A second start of the exe appends to the same file at the same
            // moment (「asked the running app to open the panel」); the file is
            // held for a few milliseconds, so wait for it rather than drop the line.
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    Directory.CreateDirectory(dir);
                    File.AppendAllText(FilePath, text);
                    return;
                }
                catch (IOException) when (attempt < 4)
                {
                    System.Threading.Thread.Sleep(10 * (attempt + 1));
                }
                catch (Exception)
                {
                    // Logging never takes the app down.
                    return;
                }
            }
        }
    }
}
