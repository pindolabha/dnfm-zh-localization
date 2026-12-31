using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

internal static class GameSession
{
    internal static Func<string, Process[]> FindProcesses = Process.GetProcessesByName;
    private static readonly object ResourceWatchLock = new();
    private static FileSystemWatcher resourceWatch;
    private static long resourceRevision;
    internal static long ResourceRevision => Interlocked.Read(ref resourceRevision);
    private static readonly ConcurrentDictionary<string, string> ownMoves = new(StringComparer.OrdinalIgnoreCase);

    // Notifications can coalesce. Do not keep stale name pairs from an
    // earlier launch once the guard is preparing or restoring a batch.
    internal static void ClearExpectedMoves() => ownMoves.Clear();

    // Windows ReplaceFile renames the current live file to parked, then moves
    // incoming into the live name. Match both paths on both notifications so an
    // unrelated update to the same resource is never ignored.
    internal static void ExchangePrepared(string incoming, string live, string parked)
    {
        if (Path.Exists(parked)) throw new IOException($"暂存位置已被占用：{Path.GetFileName(parked)}");
        var watch = resourceWatch;
        bool tracked = watch != null && live.StartsWith(watch.Path + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);
        if (tracked)
        {
            ownMoves[parked] = live;
            ownMoves[live] = incoming;
        }
        try { File.Replace(incoming, live, parked); }
        catch
        {
            if (tracked)
            {
                ownMoves.TryRemove(parked, out _);
                ownMoves.TryRemove(live, out _);
            }
            // ReplaceFile can fail after parking the outgoing file. Only
            // fill an empty name and never replace a newer live resource.
            if (!Path.Exists(live) && File.Exists(parked) && File.Exists(incoming) &&
                !IsRunning("NGM64") && !IsRunning("DNFM"))
                File.Move(parked, live);
            throw;
        }
    }

    // A patch can start with an unrelated bundle or a new script. Track changes
    // without walking the entire game tree on every tick. Temp files, logs and
    // launcher bookkeeping must not be mistaken for an installed resource.
    private static long ObserveStreamingAssets(string directory)
    {
        lock (ResourceWatchLock)
        {
            if (resourceWatch != null && (!Directory.Exists(directory) ||
                !string.Equals(resourceWatch.Path, directory, StringComparison.OrdinalIgnoreCase)))
            {
                resourceWatch.Dispose();
                resourceWatch = null;
                ownMoves.Clear();
                Interlocked.Increment(ref resourceRevision);
            }
            if (!Directory.Exists(directory)) return -1;
            if (resourceWatch == null)
            {
                try
                {
                    resourceWatch = new FileSystemWatcher(directory)
                    {
                        IncludeSubdirectories = true,
                        InternalBufferSize = 64 * 1024,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                        Filters = { "*.npk", "*.bytes", "*.bin", "*.mp4", "*.data" }
                    };
                    resourceWatch.Changed += ResourceChanged;
                    resourceWatch.Created += ResourceChanged;
                    resourceWatch.Deleted += ResourceChanged;
                    resourceWatch.Renamed += ResourceChanged;
                    resourceWatch.Error += (_, _) =>
                    {
                        ownMoves.Clear();
                        Interlocked.Increment(ref resourceRevision);
                    };
                    resourceWatch.EnableRaisingEvents = true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    resourceWatch?.Dispose();
                    resourceWatch = null;
                    return Directory.GetLastWriteTimeUtc(directory).Ticks;
                }
            }
            return ResourceRevision;
        }

        static void ResourceChanged(object sender, FileSystemEventArgs change)
        {
            if (change is RenamedEventArgs rename && ownMoves.TryGetValue(change.FullPath, out var source) &&
                string.Equals(source, rename.OldFullPath, StringComparison.OrdinalIgnoreCase))
            {
                ownMoves.TryRemove(new KeyValuePair<string, string>(change.FullPath, source));
                return;
            }
            Interlocked.Increment(ref resourceRevision);
        }
    }

    internal static bool IsRunning(string name)
    {
        using var process = FindRunningProcess(name);
        return process != null;
    }

    internal static Process FindRunningProcess(string name)
    {
        var processes = FindProcesses(name);
        Process found = null;
        try { return found = processes.FirstOrDefault(process => !HasExited(process)); }
        finally
        {
            foreach (var process in processes)
                if (process != found) process.Dispose();
        }
    }

    internal static bool UpdaterBlocksLaunch(bool beforeGame)
    {
        var updater = ObserveUpdater();
        return updater.Running && (!beforeGame || updater.HasWindow);
    }

    internal static (bool Running, bool HasWindow) ObserveUpdater()
    {
        var processes = FindProcesses("NGM64");
        bool running = false;
        try
        {
            foreach (var process in processes)
            {
                if (HasExited(process)) continue;
                running = true;
                try { if (process.MainWindowHandle != IntPtr.Zero) return (true, true); }
                catch (InvalidOperationException) when (HasExited(process)) { }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
                {
                    return (true, true); // Unknown visibility: don't use the early write path.
                }
            }
            return (running, false);
        }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    // Called only after explicit confirmation. Never closes the updater or other installations.
    internal static async Task CloseSelectedGameAsync(string game)
    {
        string target = Path.GetFullPath(Path.Combine(game, "DNFM.exe"));
        bool matched = false;
        bool identityUnavailable = false;
        var processes = FindProcesses("DNFM");
        try
        {
            foreach (var process in processes)
            {
                if (HasExited(process)) continue;
                // Query only the executable path; enumerating MainModule can fail across elevation or bitness.
                using var identity = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, process.Id);
                var image = new StringBuilder(32768);
                int length = image.Capacity;
                if (identity.IsInvalid || !QueryFullProcessImageName(identity, 0, image, ref length))
                {
                    identityUnavailable |= Marshal.GetLastWin32Error() != 87; // A process that exited may no longer have a valid PID.
                    continue;
                }
                if (!string.Equals(image.ToString(), target, StringComparison.OrdinalIgnoreCase)) continue;
                matched = true;
                try
                {
                    if (process.CloseMainWindow() && process.WaitForExit(2000)) continue;
                    if (!process.HasExited) process.Kill();
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (InvalidOperationException) when (HasExited(process)) { }
                catch (Win32Exception ex) when (ex.NativeErrorCode == 5)
                {
                    if (HasExited(process)) continue;
                    throw new CloseGameException("Windows 拒绝关闭游戏。请手动退出游戏，或以管理员身份重新打开汉化工具。", ex);
                }
                catch (Exception ex) when (ex is Win32Exception or TimeoutException or InvalidOperationException)
                {
                    throw new CloseGameException("未能确认游戏已退出，请手动关闭后重试。", ex);
                }
            }
        }
        finally { foreach (var process in processes) process.Dispose(); }
        if (!IsRunning("DNFM")) return;
        if (identityUnavailable)
            throw new CloseGameException("无法确认运行中的游戏属于所选目录。为避免关闭其他程序，请手动退出游戏后重试。");
        throw new CloseGameException(matched ? "检测到游戏仍在运行，请完全退出后重试。" :
            "正在运行的游戏不在所选目录中。请检查游戏目录或手动退出游戏。");
    }

    private static bool HasExited(Process process)
    {
        try { return process.HasExited; }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { return false; }
    }

    internal sealed class CloseGameException(string message, Exception inner = null) : IOException(message, inner);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, int flags, StringBuilder name, ref int size);

    internal static string ObserveResources(string game)
    {
        string streaming = Path.Combine(game, "DNFM_Data", "StreamingAssets");
        string scripts = Path.Combine(streaming, "script");
        return string.Join("|", new[] {
            Path.Combine(game, "DNFM.exe"), Path.Combine(game, "GameAssembly.dll"),
            Path.Combine(game, "DNFM_Data", "il2cpp_data", "Metadata", "global-metadata.dat"),
            Path.Combine(scripts, WindowsLocalizationPack.GroupName), Path.Combine(scripts, WindowsLocalizationPack.IndexName),
            Path.Combine(game, "DNFM_Data", "resources.assets"), Path.Combine(streaming, "patch_list.bytes"),
            Path.Combine(streaming, "script_list.bytes"), Path.Combine(streaming, "ifix_list.bytes")
        }.Select(path =>
        {
            var info = new FileInfo(path);
            return info.Exists ? $"{info.Length}:{info.LastWriteTimeUtc.Ticks}:{info.CreationTimeUtc.Ticks}" : "missing";
        })) + "|" + ObserveStreamingAssets(streaming);
    }
}
