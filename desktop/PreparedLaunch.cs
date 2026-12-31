using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

internal static partial class LocalizationJob
{
    private sealed record LaunchFile(string Name, string Original, string Patched, string Stamp,
        string OriginalStamp = null);
    private sealed record LaunchPlan(string Id, PreparedBuild Build, SessionRecord Session,
        LaunchFile[] Files, Summary Summary, string Report, string PreparedKey = null, bool SiblingStaging = false,
        string Release = null, bool Reversible = false);
    private static readonly string CurrentRelease = typeof(LocalizationJob).Module.ModuleVersionId.ToString("N");

    // Older text-only batches appended "-images-pending" to the digest.
    // They can still restore an active session, but must never start another.
    private static bool IsCompleteLaunchPlan(LaunchPlan plan) =>
        plan is { SiblingStaging: true, Reversible: true, PreparedKey.Length: 64, Summary: { ChangedRows: > 0, FallbackRows: 0 } } &&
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

    // Idle: original at the live name, translation at ReadyPath. In a game:
    // translation at the live name, original at OriginalTemp. Both directions
    // use the same two files. Only a missing/damaged original needs a copy.
    private static void RepairOriginal(string backup, string temp, string expected, ResourceTimes times)
    {
        RequireRegular(backup, 0);
        string repair = temp + ".repair-" + Guid.NewGuid().ToString("N");
        try
        {
            File.Copy(backup, repair);
            if (FileDigest(repair) != expected) throw new IOException("原版备份校验失败。");
            if (times != null)
            {
                File.SetCreationTimeUtc(repair, times.CreationUtc);
                File.SetLastWriteTimeUtc(repair, times.LastWriteUtc);
            }
            if (Path.Exists(temp)) RequireRegular(temp, 0);
            File.Move(repair, temp, overwrite: true);
        }
        finally { TryDelete(repair); }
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
        string backup = BackupDirectory(session, plan.Session);
        try
        {
            RequireRegular(backup, FileAttributes.Directory);
            return plan.Files.AsParallel().WithDegreeOfParallelism(6).All(file =>
            {
                string live = LaunchDestination(game, file.Name);
                return IsLaunchFileReady(file, live, ReadyPath(live, plan.Id)) &&
                    File.Exists(Path.Combine(backup, file.Name));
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
        return !Path.Exists(OriginalTemp(ready)) &&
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
        Payload[] payloads, Summary summary, string report, string preparedKey, CancellationToken cancellation)
    {
        string root = LaunchRoot(game);
        RequireRegular(Path.GetDirectoryName(root), FileAttributes.Directory);
        Directory.CreateDirectory(root);
        RequireRegular(root, FileAttributes.Directory);
        var previous = ReadLaunchPlan(game);
        string id = Guid.NewGuid().ToString("N");
        var files = new LaunchFile[payloads.Length];
        try
        {
            Parallel.For(0, payloads.Length, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = cancellation }, i =>
            {
                var payload = payloads[i];
                string name = Path.GetFileName(payload.Path);
                string ready = ReadyPath(payload.Path, id);
                RequireRegular(Path.GetDirectoryName(ready), FileAttributes.Directory);
                if (Path.Exists(ready) || Path.Exists(OriginalTemp(ready)))
                    throw new IOException($"暂存文件已存在：{name}");
                string originalStamp = VerifiedFileStamp(payload.Path, payload.Before);
                try
                {
                    payload.WriteNew(ready);
                    string stamp = VerifiedFileStamp(ready, payload.After) ?? payload.After;
                    files[i] = new(name, payload.Before, payload.After, stamp, originalStamp);
                }
                catch
                {
                    TryDelete(ready);
                    throw;
                }
            });
            cancellation.ThrowIfCancellationRequested();
            if (GameSession.IsRunning("NGM64") || GameSession.IsRunning("DNFM"))
                throw new IOException("游戏或更新器已启动，已停止准备汉化。");
            SaveLaunchPlan(game, new(id, build, session, files, summary, report, preparedKey,
                SiblingStaging: true, Release: CurrentRelease, Reversible: true));
        }
        catch
        {
            foreach (var file in files)
                if (file != null) TryDelete(ReadyPath(LaunchDestination(game, file.Name), id));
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

    private static Outcome ApplyPreparedLaunch(string game, string reports, bool beforeGame, Action<string> progress,
        string launchSnapshot)
    {
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        var plan = ReadLaunchPlan(game);
        if (!IsCompleteLaunchPlan(plan)) return null;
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
            GameSession.UpdaterBlocksLaunch(beforeGame))
            return null;

        long validatedAt = elapsed.ElapsedMilliseconds;
        progress("正在替换已准备的整包汉化资源…");
        long initialRevision = GameSession.ResourceRevision;
        // Catch a patch that started during validation, including new files
        // outside the prepared list. The watcher revision is process-local.
        if (GameSession.UpdaterBlocksLaunch(beforeGame) || !buildFiles.Select(BuildStamp).SequenceEqual(buildStamps) ||
            (launchSnapshot != null && GameSession.ObserveResources(game) != launchSnapshot))
            return null;
        long nextGuardCheck = Environment.TickCount64 + 40;
        WriteAtomic(active, JsonSerializer.SerializeToUtf8Bytes(plan.Session, Json));
        var replaced = new ConcurrentBag<(LaunchFile File, string Live, string Ready)>();
        try
        {
            var bootFiles = files.Where(file => file.File.Name == EquipmentName ||
                file.File.Name.EndsWith(".bytes", StringComparison.Ordinal) ||
                file.File.Name.StartsWith("ui_prefab_messagebox", StringComparison.Ordinal));
            foreach (var file in bootFiles) Replace(file);
            Parallel.ForEach(files.Except(bootFiles), new ParallelOptions { MaxDegreeOfParallelism = 3 }, Replace);
            CheckResourceChanges();
        }
        catch
        {
            // A patcher can restart during the batch. Keep the recovery record
            // rather than racing the client or the updater with rollback writes.
            if (GameSession.IsRunning("NGM64") || GameSession.IsRunning("DNFM")) throw;
            foreach (var file in replaced)
            {
                string parked = OriginalTemp(file.Ready);
                if (FileDigest(file.Live) != file.File.Patched || FileDigest(parked) != file.File.Original ||
                    GameSession.IsRunning("NGM64") || GameSession.IsRunning("DNFM"))
                    throw new IOException("替换失败，请等待助手还原原版资源。");
                GameSession.ExchangePrepared(parked, file.Live, file.Ready);
            }
            File.Delete(active);
            if (!replaced.IsEmpty && buildFiles.Select(BuildStamp).SequenceEqual(buildStamps) &&
                !GameSession.IsRunning("NGM64") && !GameSession.IsRunning("DNFM"))
            {
                // A partial rollback changes the NTFS change times. Refresh
                // stamps only if both sides still match the prepared digests.
                try { SaveLaunchPlan(game, VerifyRestoredPlan(plan)); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or AggregateException)
                {
                    DebugDiagnostics.Log($"LAUNCH rollback retained stale plan: {error.Message}");
                }
            }
            throw;
        }
        WriteAtomic(Path.Combine(Path.GetDirectoryName(plan.Report)!, "applied.json"),
            JsonSerializer.SerializeToUtf8Bytes(plan.Summary, Json));
        DebugDiagnostics.Log($"LAUNCH {files.Length} files: validation={validatedAt}ms total={elapsed.ElapsedMilliseconds}ms");
        return new Outcome(plan.Summary, plan.Report);

        void CheckResourceChanges()
        {
            if (launchSnapshot != null && GameSession.ResourceRevision != initialRevision)
                throw new IOException("游戏资源已变化，已停止汉化。");
        }

        void Replace((LaunchFile File, string Live, string Ready) file)
        {
            CheckResourceChanges();
            long now = Environment.TickCount64;
            if (now >= Interlocked.Read(ref nextGuardCheck))
            {
                if (GameSession.UpdaterBlocksLaunch(beforeGame) || !buildFiles.Select(BuildStamp).SequenceEqual(buildStamps))
                    throw new IOException("官方更新器或游戏文件发生变化，已停止汉化。");
                Interlocked.Exchange(ref nextGuardCheck, now + 40);
            }
            // The previous batch check can be stale by the time this file is reached.
            if (ReadyStamp(file.Ready) != file.File.Stamp ||
                (file.File.OriginalStamp == null || OriginalChangeStamp(file.Live) != file.File.OriginalStamp) &&
                FileDigest(file.Live) != file.File.Original)
                throw new IOException("游戏资源已变化，已停止汉化。");
            // Preserve the installed original for the reverse exchange at exit.
            try { GameSession.ExchangePrepared(file.Ready, file.Live, OriginalTemp(file.Ready)); }
            catch (UnauthorizedAccessException error)
            {
                throw new IOException($"无法替换 {file.File.Name}，请检查文件占用和写入权限。", error);
            }
            replaced.Add(file);
        }
    }

    private static LaunchPlan TryRestorePrepared(string game, SessionRecord record,
        List<(string Path, string Original, string Patched)> files, string backup, Action checkIdleBuild)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        LaunchPlan plan;
        var originals = new (string Temp, string TempStamp, string LiveStamp)[files.Count];
        try
        {
            plan = ReadLaunchPlan(game);
            if (plan?.SiblingStaging != true || plan.Files.Length != files.Count ||
                JsonSerializer.Serialize(plan.Session, Json) != JsonSerializer.Serialize(record, Json)) return null;
            var byName = plan.Files.ToDictionary(f => f.Name, StringComparer.Ordinal);
            if (!Enumerable.Range(0, files.Count).AsParallel().WithDegreeOfParallelism(6).All(i =>
            {
                var (live, original, patched) = files[i];
                if (!byName.TryGetValue(Path.GetFileName(live), out var file) ||
                    file.Original != original || file.Patched != patched) return false;
                RequireRegular(Path.GetDirectoryName(live), FileAttributes.Directory);
                string ready = ReadyPath(live, plan.Id);
                string temp = OriginalTemp(ready);
                if (Path.Exists(ready)) return false;
                string liveStamp = ReadyStamp(live);
                if (FileDigest(live) != patched) return false;
                string tempStamp = File.Exists(temp) ? ReadyStamp(temp) : null;
                if (tempStamp == null || FileDigest(temp) != original)
                {
                    checkIdleBuild();
                    RequireRegular(backup, FileAttributes.Directory);
                    RepairOriginal(Path.Combine(backup, file.Name), temp, original,
                        record.OriginalTimes?.GetValueOrDefault(file.Name));
                    tempStamp = ReadyStamp(temp);
                    if (FileDigest(temp) != original) return false;
                }
                originals[i] = (temp, tempStamp, liveStamp);
                return true;
            })) return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException ||
            error is AggregateException grouped && grouped.Flatten().InnerExceptions.All(e => e is IOException or UnauthorizedAccessException))
        {
            DebugDiagnostics.Log($"SESSION using backup: {error.Message}");
            return null;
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
                GameSession.ExchangePrepared(temp, live, ReadyPath(live, plan.Id));
                moved.Add(i);
            });
            long renamed = timer.ElapsedMilliseconds;
            checkIdleBuild();
            var restored = VerifyRestoredPlan(plan);
            checkIdleBuild();
            DebugDiagnostics.Log($"RESTORE {files.Count} files: validation={validated}ms rename={renamed - validated}ms total={timer.ElapsedMilliseconds}ms");
            return restored;
        }
        catch (Exception failure)
        {
            // An updater may return mid-operation. Leave restored originals in
            // place and keep active.json for the next idle recovery pass.
            checkIdleBuild();
            foreach (int i in moved)
            {
                var (live, original, patched) = files[i];
                string ready = ReadyPath(live, plan.Id);
                if (FileDigest(live) != original || FileDigest(ready) != patched) continue;
                checkIdleBuild();
                GameSession.ExchangePrepared(ready, live, originals[i].Temp);
            }
            throw new IOException("原版暂存还原失败，已保留恢复记录。", failure);
        }
    }

    private static void SaveLaunchPlan(string game, LaunchPlan plan) =>
        WriteAtomic(Path.Combine(LaunchRoot(game), "plan.json"), JsonSerializer.SerializeToUtf8Bytes(plan, Json));

    private static LaunchPlan VerifyRestoredPlan(LaunchPlan plan)
    {
        var files = new LaunchFile[plan.Files.Length];
        Parallel.For(0, files.Length, new ParallelOptions { MaxDegreeOfParallelism = 6 }, i =>
        {
            var file = plan.Files[i];
            string live = LaunchDestination(plan.Build.Root, file.Name);
            string ready = ReadyPath(live, plan.Id);
            RequireRegular(Path.GetDirectoryName(live), FileAttributes.Directory);
            if (Path.Exists(OriginalTemp(ready))) throw new IOException("原版资源尚未还原。");
            files[i] = file with
            {
                OriginalStamp = VerifiedFileStamp(live, file.Original),
                Stamp = VerifiedFileStamp(ready, file.Patched) ?? file.Patched
            };
        });
        return plan with { Files = files };
    }

    private static string OriginalChangeStamp(string path)
    {
        RequireRegular(path, 0);
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return GetFileInformationByHandleEx(file, 0, out var info, (uint)Marshal.SizeOf<FileBasicInfo>()) && info.Changed != 0
            ? $"{info.Created}:{info.Written}:{info.Changed}:{RandomAccess.GetLength(file)}"
            : null;
    }

    private static string VerifiedFileStamp(string path, string expected)
    {
        string before = OriginalChangeStamp(path);
        if (FileDigest(path) != expected || before != OriginalChangeStamp(path))
            throw new IOException($"资源校验期间文件发生变化：{Path.GetFileName(path)}");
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
