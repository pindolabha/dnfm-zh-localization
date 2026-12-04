using System.ComponentModel;
using System.Diagnostics;

internal static class DebugDiagnostics
{
    private static readonly object Gate = new();
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static string logPath;
    private static GuardSchedule.Action? previousDecision;
    private static readonly Dictionary<string, string> LastObserved = new();

    [Conditional("DEBUG")]
    internal static void Start(string directory)
    {
        logPath = Path.Combine(directory, "desktop-debug.log");
        Log($"DEBUG START pid={Environment.ProcessId} build={typeof(DebugDiagnostics).Module.ModuleVersionId:N} exe={Environment.ProcessPath}");
    }

    [Conditional("DEBUG")]
    internal static void Log(string message)
    {
        if (logPath == null) return;
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(logPath));
                if (new FileInfo(logPath) is { Exists: true, Length: >= 1024 * 1024 })
                    File.Move(logPath, logPath + ".1", overwrite: true);
                File.AppendAllText(logPath, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} +{Clock.ElapsedMilliseconds}ms {message}{Environment.NewLine}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Debug.WriteLine(ex);
            }
        }
    }

    [Conditional("DEBUG")]
    internal static void ResetObservation()
    {
        LastObserved.Clear();
        previousDecision = null;
    }

    [Conditional("DEBUG")]
    internal static void Decision(GuardSchedule.Action action, bool updating, bool playing)
    {
        if (previousDecision == action) return;
        previousDecision = action;
        Log($"GUARD action={action} updater={updating} game={playing}");
    }

    [Conditional("DEBUG")]
    internal static void Observe(string game)
    {
        // Read only process details and file metadata; this does not observe the game's actual file reads.
        if (logPath == null) return;
        try
        {
            ObserveProcess("NGM64");
            ObserveProcess("DNFM");
            if (game == null) return;
            foreach (var folder in new[] { "script", "ifix" })
            foreach (var name in new[] { WindowsLocalizationPack.GroupName, WindowsLocalizationPack.IndexName })
            {
                string relative = $"{folder}/{name}";
                var file = new FileInfo(Path.Combine(game, "DNFM_Data", "StreamingAssets", folder, name));
                Changed($"FILE {relative}", file.Exists
                    ? $"bytes={file.Length} modified={file.LastWriteTime:yyyy-MM-dd HH:mm:ss.fff}"
                    : "missing");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            Changed("OBSERVE_ERROR", ex.Message);
        }
    }

    private static void ObserveProcess(string name)
    {
        var processes = Process.GetProcessesByName(name);
        try
        {
            var entries = processes.OrderBy(p => p.Id).Select(p =>
                $"pid={p.Id} start={TryRead(() => p.StartTime.ToString("HH:mm:ss.fff"))} " +
                $"mainWindow={TryRead(() => p.MainWindowHandle == IntPtr.Zero ? "none" : "present")}");
            Changed($"PROCESS {name}", processes.Length == 0 ? "absent" : string.Join("; ", entries));
        }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    private static string TryRead(Func<string> read)
    {
        try { return read(); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException) { return "unavailable"; }
    }

    private static void Changed(string key, string value)
    {
        if (LastObserved.TryGetValue(key, out var previous) && previous == value) return;
        LastObserved[key] = value;
        Log($"{key} {value}");
    }
}
