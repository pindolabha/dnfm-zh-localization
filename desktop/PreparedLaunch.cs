using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

internal static partial class LocalizationJob
{
    private sealed record LaunchFile(string Name, string Original, string Patched, string Stamp,
        string OriginalStamp = null, string RestoreStamp = null);
    private sealed record LaunchPlan(string Id, PreparedBuild Build, SessionRecord Session,
        LaunchFile[] Files, Summary Summary, string Report, string PreparedKey = null, bool SiblingStaging = false,
        string Release = null);
    private static readonly string CurrentRelease = typeof(LocalizationJob).Module.ModuleVersionId.ToString("N");

    // Older text-only batches appended "-images-pending" to the digest.
    // They can still restore an active session, but must never start another.
    private static bool IsCompleteLaunchPlan(LaunchPlan plan) =>
        plan is { SiblingStaging: true, PreparedKey.Length: 64, Summary: { ChangedRows: > 0, FallbackRows: 0 } } &&
        plan.Release == CurrentRelease && plan.PreparedKey.All(char.IsAsciiHexDigit);

    private static string LaunchRoot(string game) => Path.Combine(game, "DNFM_Data", ".dnfm-prepared");

    // Each generation owns a distinct set of temporary files. Never glob the game's directories.
    private static string ReadyPath(string live, string id) =>
        Path.Combine(Path.GetDirectoryName(live)!, $".dnfm-{id}-{Path.GetFileName(live)}.tmp");

    private static string OriginalTemp(string ready) => Path.ChangeExtension(ready, ".original.tmp");

    private static void RemoveTemps(string ready)
    {
        TryDelete(ready);
        TryDelete(OriginalTemp(ready));
    }

    private static string ReadyStamp(string path) => OriginalChangeStamp(path) ?? FileDigest(path);

    private static string StageVerified(string source, string ready, string expected, ResourceTimes times = null)
    {
        RequireRegular(Path.GetDirectoryName(ready), FileAttributes.Directory);
        RequireRegular(source, 0);
        File.Copy(source, ready);
        try
        {
            if (times != null)
            {
                File.SetCreationTimeUtc(ready, times.CreationUtc);
                File.SetLastWriteTimeUtc(ready, times.LastWriteUtc);
            }
            string stamp = ReadyStamp(ready);
            if (FileDigest(ready) != expected || ReadyStamp(ready) != stamp)
                throw new IOException("启动暂存资源校验失败。");
            return stamp;
        }
        catch
        {
            TryDelete(ready);
            throw;
        }
    }

    private static string LaunchDestination(string game, string name) => name switch
    {
        WindowsLocalizationPack.GroupName or WindowsLocalizationPack.IndexName =>
            Path.Combine(game, "DNFM_Data", "StreamingAssets", "script", name),
        _ => UiPath(game, name)
    };

    private static LaunchPlan ReadLaunchPlan(string game)
    {
        string root = LaunchRoot(game);
        string path = Path.Combine(root, "plan.json");
        if (!File.Exists(path)) return null;
        RequireRegular(root, FileAttributes.Directory);
        var plan = JsonSerializer.Deserialize<LaunchPlan>(ReadRegularFile(path), Json);
        if (plan == null || !Guid.TryParseExact(plan.Id, "N", out _) || plan.Files == null || plan.Build == null ||
            plan.Session == null || !string.Equals(game, plan.Build.Root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("预备资源清单无效，请重新开启汉化。");
        if (plan.Files.Select(file => file.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != plan.Files.Length)
            throw new InvalidDataException("预备资源清单包含重复文件。");
        foreach (var file in plan.Files) _ = LaunchDestination(game, file.Name);
        return plan;
    }

    private static LaunchPlan TryReusePreparedLaunch(string game, string reports, string key, string[] buildStamps)
    {
        var plan = ReadLaunchPlan(game);
        if (!IsCompleteLaunchPlan(plan) || plan.PreparedKey != key ||
            !buildStamps.SequenceEqual(plan.Build.Stamps)) return null;
        string session = SessionDirectory(game, reports);
        var reportRoot = Path.GetDirectoryName(Path.GetDirectoryName(plan.Report));
        if (!string.Equals(reportRoot, Path.GetFullPath(Path.GetDirectoryName(session)), StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(plan.Report) || File.Exists(Path.Combine(session, "active.json"))) return null;
        string directory = Path.Combine(LaunchRoot(game), plan.Id);
        string source = Path.Combine(directory, "source");
        string backup = BackupDirectory(session, plan.Session);
        try
        {
            foreach (string path in new[] { directory, source, backup })
                RequireRegular(path, FileAttributes.Directory);
            return plan.Files.AsParallel().WithDegreeOfParallelism(6).All(file =>
            {
                string live = LaunchDestination(game, file.Name);
                return IsLaunchFileReady(file, live, ReadyPath(live, plan.Id)) &&
                    File.Exists(Path.Combine(source, file.Name)) && File.Exists(Path.Combine(backup, file.Name));
            }) ? plan : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException || error is AggregateException grouped &&
            grouped.Flatten().InnerExceptions.All(inner => inner is IOException or UnauthorizedAccessException))
        {
            return null;
        }
    }

    private static bool IsLaunchFileReady(LaunchFile file, string live, string ready)
    {
        RequireRegular(Path.GetDirectoryName(live), FileAttributes.Directory);
        return file.RestoreStamp != null && ReadyStamp(OriginalTemp(ready)) == file.RestoreStamp &&
            ReadyStamp(ready) == file.Stamp &&
            (file.OriginalStamp != null && OriginalChangeStamp(live) == file.OriginalStamp || FileDigest(live) == file.Original);
    }

    private static bool IsPreparedBatchInstalled(string game, string reports)
    {
        var plan = ReadLaunchPlan(game);
        if (!IsCompleteLaunchPlan(plan) || !HasSession(game, reports)) return false;
        try
        {
            return plan.Files.AsParallel().WithDegreeOfParallelism(6).All(file =>
                FileDigest(LaunchDestination(game, file.Name)) == file.Patched);
        }
        catch (AggregateException error) when (error.Flatten().InnerExceptions.All(inner =>
            inner is IOException or UnauthorizedAccessException))
        {
            return false;
        }
    }

    private static void PrepareLaunch(string game, PreparedBuild build, SessionRecord session,
        Payload[] payloads, Summary summary, string report, string preparedKey)
    {
        string root = LaunchRoot(game);
        RequireRegular(Path.GetDirectoryName(root), FileAttributes.Directory);
        Directory.CreateDirectory(root);
        RequireRegular(root, FileAttributes.Directory);
        var previous = ReadLaunchPlan(game);
        string id = Guid.NewGuid().ToString("N");
        string directory = Path.Combine(root, id);
        string source = Path.Combine(directory, "source");
        Directory.CreateDirectory(source);
        var files = new LaunchFile[payloads.Length];
        try
        {
            Parallel.For(0, payloads.Length, new ParallelOptions { MaxDegreeOfParallelism = 6 }, i =>
            {
                var payload = payloads[i];
                string name = Path.GetFileName(payload.Path);
                string saved = Path.Combine(source, name);
                payload.WriteNew(saved);
                if (FileDigest(saved) != payload.After) throw new IOException("预备资源校验失败。");
                string originalStamp = VerifiedOriginalStamp(payload.Path, payload.Before);
                string ready = ReadyPath(payload.Path, id);
                string stamp = StageVerified(saved, ready, payload.After);
                files[i] = new(name, payload.Before, payload.After, stamp, originalStamp);
                string restoreStamp = StageVerified(payload.Path, OriginalTemp(ready), payload.Before,
                    session.OriginalTimes?.GetValueOrDefault(name));
                files[i] = files[i] with { RestoreStamp = restoreStamp };
            });
            WriteAtomic(Path.Combine(root, "plan.json"), JsonSerializer.SerializeToUtf8Bytes(
                new LaunchPlan(id, build, session, files, summary, report, preparedKey, SiblingStaging: true, Release: CurrentRelease), Json));
        }
        catch
        {
            foreach (var file in files)
                if (file != null) RemoveTemps(ReadyPath(LaunchDestination(game, file.Name), id));
            Directory.Delete(directory, recursive: true);
            throw;
        }
        if (previous != null)
        {
            if (previous.SiblingStaging)
                foreach (var file in previous.Files)
                    RemoveTemps(ReadyPath(LaunchDestination(game, file.Name), previous.Id));
            try
            {
                string old = Path.Combine(root, previous.Id);
                if (Directory.Exists(old))
                {
                    RequireRegular(old, FileAttributes.Directory);
                    Directory.Delete(old, recursive: true);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static Outcome ApplyPreparedLaunch(string game, string reports, bool beforeGame, Action<string> progress)
    {
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        var plan = ReadLaunchPlan(game);
        if (!IsCompleteLaunchPlan(plan)) return null;
        string directory = Path.Combine(LaunchRoot(game), plan.Id);
        RequireRegular(directory, FileAttributes.Directory);
        string[] buildFiles = [Path.Combine(game, "DNFM.exe"), Path.Combine(game, "GameAssembly.dll"),
            Path.Combine(game, "DNFM_Data", "il2cpp_data", "Metadata", "global-metadata.dat")];
        string[] buildStamps = buildFiles.Select(BuildStamp).ToArray();
        if (!buildStamps.SequenceEqual(plan.Build.Stamps) && !buildFiles.Select(FileDigest).SequenceEqual(plan.Build.Hashes))
            return null;
        string session = SessionDirectory(game, reports);
        string active = Path.Combine(session, "active.json");
        if (File.Exists(active)) return null;
        var files = plan.Files.Select(file =>
        {
            string live = LaunchDestination(game, file.Name);
            return (File: file, Live: live, Ready: ReadyPath(live, plan.Id));
        }).ToArray();
        try
        {
            // Verify one complete batch before touching any installed resources.
            if (!files.AsParallel().WithDegreeOfParallelism(6).All(file =>
                IsLaunchFileReady(file.File, file.Live, file.Ready))) return null;
        }
        catch (AggregateException error) when (error.Flatten().InnerExceptions.All(ex => ex is IOException or UnauthorizedAccessException))
        {
            return null;
        }
        if (!buildFiles.Select(BuildStamp).SequenceEqual(buildStamps) ||
            (beforeGame ? GameSession.ObserveUpdater().HasWindow : GameSession.IsRunning("NGM64")))
            return null;

        long validatedAt = elapsed.ElapsedMilliseconds;
        progress("正在替换已准备的整包汉化资源…");
        WriteAtomic(active, JsonSerializer.SerializeToUtf8Bytes(plan.Session, Json));
        var replaced = new ConcurrentBag<(LaunchFile File, string Live, string Ready)>();
        try
        {
            var bootFiles = files.Where(file => file.File.Name == EquipmentName ||
                file.File.Name.EndsWith(".bytes", StringComparison.Ordinal) ||
                file.File.Name.StartsWith("ui_prefab_messagebox", StringComparison.Ordinal));
            foreach (var file in bootFiles) Replace(file);
            Parallel.ForEach(files.Except(bootFiles), new ParallelOptions { MaxDegreeOfParallelism = 3 }, Replace);
        }
        catch
        {
            string backup = BackupDirectory(session, plan.Session);
            foreach (var file in replaced)
            {
                string original = Path.Combine(backup, file.File.Name);
                if (FileDigest(file.Live) != file.File.Patched || FileDigest(original) != file.File.Original)
                    throw new IOException("替换失败，请等待助手还原原版资源。");
                string rollback = file.Ready + ".rollback-" + Guid.NewGuid().ToString("N");
                try
                {
                    File.Copy(original, rollback);
                    File.Replace(rollback, file.Live, null);
                }
                finally { TryDelete(rollback); }
            }
            File.Delete(active);
            if (!replaced.IsEmpty) RearmPreparedLaunch(game);
            throw;
        }
        WriteAtomic(Path.Combine(Path.GetDirectoryName(plan.Report)!, "applied.json"),
            JsonSerializer.SerializeToUtf8Bytes(plan.Summary, Json));
        DebugDiagnostics.Log($"LAUNCH {files.Length} files: validation={validatedAt}ms total={elapsed.ElapsedMilliseconds}ms");
        return new Outcome(plan.Summary, plan.Report);

        void Replace((LaunchFile File, string Live, string Ready) file)
        {
            // Same-directory rename. All data copies were done before the launch window.
            try { File.Move(file.Ready, file.Live, overwrite: true); }
            catch (UnauthorizedAccessException error)
            {
                throw new IOException($"无法替换 {file.File.Name}，请检查文件占用和写入权限。", error);
            }
            replaced.Add(file);
        }
    }

    private static bool TryRestorePrepared(string game, SessionRecord record,
        List<(string Path, string Original, string Patched)> files, Action checkIdleBuild)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        LaunchPlan plan;
        var originals = new (string Temp, string TempStamp, string LiveStamp)[files.Count];
        try
        {
            plan = ReadLaunchPlan(game);
            if (plan?.SiblingStaging != true || plan.Files.Length != files.Count ||
                JsonSerializer.Serialize(plan.Session, Json) != JsonSerializer.Serialize(record, Json)) return false;
            var byName = plan.Files.ToDictionary(f => f.Name, StringComparer.Ordinal);
            if (!Enumerable.Range(0, files.Count).AsParallel().WithDegreeOfParallelism(6).All(i =>
            {
                var (live, original, patched) = files[i];
                if (!byName.TryGetValue(Path.GetFileName(live), out var file) ||
                    file.RestoreStamp == null || file.Original != original || file.Patched != patched) return false;
                RequireRegular(Path.GetDirectoryName(live), FileAttributes.Directory);
                string temp = OriginalTemp(ReadyPath(live, plan.Id));
                originals[i] = (temp, file.RestoreStamp, ReadyStamp(live));
                return FileDigest(live) == patched && ReadyStamp(temp) == file.RestoreStamp &&
                    FileDigest(temp) == original;
            })) return false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException ||
            error is AggregateException grouped && grouped.Flatten().InnerExceptions.All(e => e is IOException or UnauthorizedAccessException))
        {
            DebugDiagnostics.Log($"SESSION using backup: {error.Message}");
            return false;
        }

        checkIdleBuild();
        long validated = timer.ElapsedMilliseconds;
        long nextCheck = Environment.TickCount64 + 40;
        var gate = new object();
        var moved = new ConcurrentBag<int>();
        try
        {
            Parallel.For(0, files.Count, new ParallelOptions { MaxDegreeOfParallelism = 3 }, i =>
            {
                lock (gate)
                {
                    if (Environment.TickCount64 >= nextCheck)
                    {
                        checkIdleBuild();
                        nextCheck = Environment.TickCount64 + 40;
                    }
                }
                string live = files[i].Path;
                var (temp, tempStamp, liveStamp) = originals[i];
                if (ReadyStamp(live) != liveStamp || ReadyStamp(temp) != tempStamp)
                    throw new IOException($"还原前文件发生变化：{Path.GetFileName(live)}");
                File.Move(temp, live, overwrite: true);
                moved.Add(i);
            });
            long renamed = timer.ElapsedMilliseconds;
            if (!files.AsParallel().WithDegreeOfParallelism(6).All(f => FileDigest(f.Path) == f.Original))
                throw new IOException("还原后的原版资源校验失败。");
            DebugDiagnostics.Log($"RESTORE {files.Count} files: validation={validated}ms rename={renamed - validated}ms total={timer.ElapsedMilliseconds}ms");
            return true;
        }
        catch (Exception failure)
        {
            // Keep active.json for retry. Only undo files still matching our own writes.
            foreach (int i in moved)
            {
                var (live, original, patched) = files[i];
                string source = Path.Combine(LaunchRoot(game), plan.Id, "source", Path.GetFileName(live));
                string rollback = originals[i].Temp + ".rollback-" + Guid.NewGuid().ToString("N");
                StageVerified(source, rollback, patched);
                try
                {
                    if (FileDigest(live) == original) File.Move(rollback, live, overwrite: true);
                }
                finally { TryDelete(rollback); }
            }
            throw new IOException("原版暂存还原失败，已保留恢复记录。", failure);
        }
    }

    private static void RearmPreparedLaunch(string game)
    {
        var plan = ReadLaunchPlan(game);
        if (plan == null) return;
        string root = LaunchRoot(game);
        string directory = Path.Combine(root, plan.Id);
        RequireRegular(directory, FileAttributes.Directory);
        string source = Path.Combine(directory, "source");
        RequireRegular(source, FileAttributes.Directory);
        var files = new LaunchFile[plan.Files.Length];
        Parallel.For(0, files.Length, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 4, 12) }, i =>
        {
            var file = plan.Files[i];
            string saved = Path.Combine(source, file.Name);
            string live = LaunchDestination(game, file.Name);
            string ready = ReadyPath(live, plan.Id);
            RequireRegular(Path.GetDirectoryName(live), FileAttributes.Directory);
            string stamp = Refill(saved, ready, file.Patched, file.Stamp);
            string original = OriginalTemp(ready);
            // A newly copied and hashed Original Temp also verifies its source if the
            // source change stamp stays stable across the copy.
            string before = File.Exists(original) ? null : OriginalChangeStamp(live);
            string restoreStamp = Refill(live, original, file.Original, file.RestoreStamp,
                plan.Session.OriginalTimes?.GetValueOrDefault(file.Name));
            if (before == null || OriginalChangeStamp(live) != before)
                before = VerifiedOriginalStamp(live, file.Original);
            files[i] = file with
            {
                OriginalStamp = before, Stamp = stamp, RestoreStamp = restoreStamp
            };
        });
        WriteAtomic(Path.Combine(root, "plan.json"), JsonSerializer.SerializeToUtf8Bytes(
            plan with { Files = files, SiblingStaging = true }, Json));

        string Refill(string sourcePath, string temp, string hash, string stamp, ResourceTimes times = null)
        {
            if (File.Exists(temp))
            {
                RequireRegular(temp, 0);
                if (plan.SiblingStaging && stamp != null && ReadyStamp(temp) == stamp) return stamp;
                File.Delete(temp);
            }
            return StageVerified(sourcePath, temp, hash, times);
        }
    }

    private static string OriginalChangeStamp(string path)
    {
        RequireRegular(path, 0);
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return GetFileInformationByHandleEx(file, 0, out var info, (uint)Marshal.SizeOf<FileBasicInfo>()) && info.Changed != 0
            ? $"{info.Created}:{info.Written}:{info.Changed}:{RandomAccess.GetLength(file)}"
            : null;
    }

    private static string VerifiedOriginalStamp(string path, string expected)
    {
        string before = OriginalChangeStamp(path);
        if (FileDigest(path) != expected || before != OriginalChangeStamp(path))
            throw new IOException($"原版资源在准备期间发生变化：{Path.GetFileName(path)}");
        return before;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileBasicInfo
    {
        internal long Created;
        internal long Accessed;
        internal long Written;
        internal long Changed;
        internal uint Attributes;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass,
        out FileBasicInfo info, uint size);
}
