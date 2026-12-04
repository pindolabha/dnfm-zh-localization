using System.ComponentModel;
using System.Diagnostics;
using System.Security;
using Microsoft.Win32;

internal static class GameDirectory
{
    internal sealed record Detection(string Path, bool Multiple = false);

    internal static Detection Detect(string saved) => Detect(saved, RunningGames(), InstalledGames);

    internal static Detection Detect(string saved, IEnumerable<string> running, Func<IEnumerable<string>> installed)
    {
        if (Verify(saved) is { } chosen) return new Detection(chosen);
        var live = Candidates(running);
        if (live.Length != 0) return Select(live);
        return Select(Candidates(installed()));
    }

    private static Detection Select(string[] paths) =>
        paths.Length == 1 ? new Detection(paths[0]) : new Detection(null, Multiple: paths.Length > 1);

    private static string[] Candidates(IEnumerable<string> paths) => paths.Select(Verify)
        .Where(path => path != null).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();

    internal static string Verify(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return null;
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            return File.Exists(Path.Combine(full, "DNFM.exe")) && Directory.Exists(Path.Combine(full, "DNFM_Data"))
                ? full : null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { return null; }
    }

    private static IEnumerable<string> RunningGames()
    {
        var paths = new List<string>();
        foreach (var process in Process.GetProcessesByName("DNFM"))
        {
            using (process)
            {
                try { paths.Add(Path.GetDirectoryName(process.MainModule?.FileName)); }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException) { }
            }
        }
        return paths;
    }

    private static IEnumerable<string> InstalledGames()
    {
        foreach (var path in RegistryLocations())
        {
            yield return path;
            if (Path.IsPathFullyQualified(path)) yield return Path.Combine(path, "DNFM");
        }
        var roots = DriveInfo.GetDrives().Where(drive => drive.DriveType == DriveType.Fixed).Select(drive => drive.Name)
            .Concat(new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) });
        foreach (var root in roots.Where(root => !string.IsNullOrWhiteSpace(root)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            yield return Path.Combine(root, "DNFM");
            yield return Path.Combine(root, "DNFM", "DNFM");
            yield return Path.Combine(root, "Nexon", "DNFM");
            yield return Path.Combine(root, "Nexon", "DNFM", "DNFM");
        }
    }

    private static IEnumerable<string> RegistryLocations()
    {
        const string branch = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        foreach (var (hive, view) in new[] { (RegistryHive.CurrentUser, RegistryView.Default),
            (RegistryHive.LocalMachine, RegistryView.Registry64), (RegistryHive.LocalMachine, RegistryView.Registry32) })
        {
            var locations = new List<string>();
            try
            {
                using var registry = RegistryKey.OpenBaseKey(hive, view);
                using var uninstall = registry.OpenSubKey(branch);
                if (uninstall == null) continue;
                foreach (string name in uninstall.GetSubKeyNames())
                {
                    try
                    {
                        using var app = uninstall.OpenSubKey(name);
                        if (app?.GetValue("InstallLocation") is string location && location.Trim(' ', '"') is { Length: > 0 } path)
                            locations.Add(path);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException) { }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException) { }
            foreach (var location in locations) yield return location;
        }
    }
}
