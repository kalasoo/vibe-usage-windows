using System;
using System.IO;

namespace VibeUsage.App.Shell;

internal static class AppIdentity
{
#if EXTERNAL_TEST
    public const string Product = "Vibe Usage Test";
    private const string DataFolder = "ai.vibecafe.vibe-usage.windows.external-test";
    private const string WindowPrefix = "VibeUsage.Test.Native";
#else
    public const string Product = "Vibe Usage";
    private const string DataFolder = "ai.vibecafe.vibe-usage.windows";
    private const string WindowPrefix = "VibeUsage.Native";
#endif
    public const string MutexName = @"Local\" + WindowPrefix + ".SingleInstance";
    public const string TrayClass = WindowPrefix + ".TrayHost";

    public static string LocalData =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), DataFolder);

    public static string RoamingConfig =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), DataFolder);
}
