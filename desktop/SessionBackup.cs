using System.Text.Json;

internal static partial class LocalizationJob
{
    internal enum RestoreResult { None, Restored, AlreadyOriginal, Changed, NeedsPreparation }
    internal sealed record ResourceTimes(DateTime CreationUtc, DateTime LastWriteUtc);
    private sealed record SessionRecord(string[] Build, string GroupOriginal, string IndexOriginal,
        string GroupPatched, string IndexPatched, string EquipmentOriginal = null, string EquipmentPatched = null,
        UiResource[] Ui = null, Dictionary<string, ResourceTimes> OriginalTimes = null, string[] BuildChangeStamps = null);

    internal static bool HasSession(string game, string reports) =>
        File.Exists(Path.Combine(SessionDirectory(game, reports), "active.json"));

    private static string SessionDirectory(string game, string reports) => Path.Combine(reports,
        Digest(System.Text.Encoding.UTF8.GetBytes(Path.TrimEndingDirectorySeparator(Path.GetFullPath(game)).ToUpperInvariant())), "session");

    private static string BackupDirectory(string session, SessionRecord record) => Path.Combine(session,
        Digest(System.Text.Encoding.UTF8.GetBytes(string.Concat(record.Build) + record.GroupOriginal +
            record.IndexOriginal + record.EquipmentOriginal +
            string.Concat((record.Ui ?? []).Select(resource => resource.Name + resource.Original)))));

    private static void SaveSession(string game, string reports, SessionRecord record, byte[] group,
        byte[] index, List<UiPatch> ui, bool fastLaunch)
    {
        string session = SessionDirectory(game, reports);
        string active = Path.Combine(session, "active.json");
        if (File.Exists(active)) throw new IOException("上一次汉化会话尚未处理。");
        SaveOriginals(BackupDirectory(session, record), record, group, index, ui, fastLaunch);
        WriteAtomic(active, JsonSerializer.SerializeToUtf8Bytes(record, Json));
        DebugDiagnostics.Log("SESSION original backup recorded");
    }

    private static void SaveOriginals(string backup, SessionRecord record, byte[] group, byte[] index,
        List<UiPatch> ui, bool parallel = false)
    {
        Directory.CreateDirectory(backup);
        Save(WindowsLocalizationPack.GroupName, record.GroupOriginal, group);
        Save(WindowsLocalizationPack.IndexName, record.IndexOriginal, index);
        if (parallel)
            Parallel.ForEach(ui, new ParallelOptions { MaxDegreeOfParallelism = 6 }, SaveUi);
        else
            foreach (var patch in ui) SaveUi(patch);

        void SaveUi(UiPatch patch)
        {
            string path = Path.Combine(backup, patch.Resource.Name);
            if (File.Exists(path) && FileDigest(path) == patch.Resource.Original) return;
            string stage = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                RequireRegular(patch.Payload.Path, 0);
                File.Copy(patch.Payload.Path, stage);
                if (FileDigest(stage) != patch.Resource.Original)
                    throw new IOException($"原版资源在备份期间发生变化：{patch.Resource.Name}");
                File.Move(stage, path, overwrite: true);
            }
            finally { TryDelete(stage); }
        }

        void Save(string name, string hash, byte[] bytes)
        {
            string path = Path.Combine(backup, name);
            if (File.Exists(path) && FileDigest(path) == hash) return;
            WriteAtomic(path, bytes);
            if (FileDigest(path) != hash) throw new IOException($"原版资源备份校验失败：{name}");
        }
    }

    private static void DiscardUnappliedSession(string game, string reports, List<Payload> files)
    {
        try
        {
            if (files.All(file => FileDigest(file.Path) == file.Before))
                File.Delete(Path.Combine(SessionDirectory(game, reports), "active.json"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DebugDiagnostics.Log($"SESSION retained recovery record: {ex.Message}");
        }
    }

    internal static RestoreResult RestoreSession(string game, string reports, Action<string> progress = null,
        bool rearm = true)
    {
        game = Path.TrimEndingDirectorySeparator(Path.GetFullPath(game));
        string session = SessionDirectory(game, reports);
        string active = Path.Combine(session, "active.json");
        using var mutex = new Mutex(false, $@"Local\DNFM-Install-{Path.GetFileName(Path.GetDirectoryName(session))}");
        bool locked;
        try { locked = mutex.WaitOne(0); }
        catch (AbandonedMutexException) { locked = true; }
        if (!locked) throw new IOException("当前目录已有汉化任务在运行。");
        try
        {
            if (!File.Exists(active)) return RestoreResult.None;
            EnsureIdle();
            var record = JsonSerializer.Deserialize<SessionRecord>(File.ReadAllText(active), Json)
                ?? throw new InvalidDataException("无法读取汉化会话备份记录。");
            if (record.Build is not { Length: 3 }) throw new InvalidDataException("汉化会话版本记录无效。");
            string[] build = [Path.Combine(game, "DNFM.exe"), Path.Combine(game, "GameAssembly.dll"),
                Path.Combine(game, "DNFM_Data", "il2cpp_data", "Metadata", "global-metadata.dat")];
            string scripts = Path.Combine(game, "DNFM_Data", "StreamingAssets", "script");
            for (var directory = new DirectoryInfo(scripts); directory != null; directory = directory.Parent)
                RequireRegular(directory.FullName, FileAttributes.Directory);
            string group = Path.Combine(scripts, WindowsLocalizationPack.GroupName);
            string index = Path.Combine(scripts, WindowsLocalizationPack.IndexName);
            // Only reuse hashes tied to unchanged NTFS change times. Older records and
            // volumes without change times always fall back to the full build hashes.
            var buildStamps = build.Select(OriginalChangeStamp).ToArray();
            var buildMetadata = build.Select(BuildStamp).ToArray();
            bool knownBuild = record.BuildChangeStamps != null && !buildStamps.Contains(null) &&
                buildStamps.SequenceEqual(record.BuildChangeStamps);
            if (!knownBuild && !build.AsParallel().AsOrdered().Select(FileDigest).ToArray().SequenceEqual(record.Build))
                return Finish(RestoreResult.Changed);
            var files = new List<(string Path, string Original, string Patched)>
            {
                (group, record.GroupOriginal, record.GroupPatched),
                (index, record.IndexOriginal, record.IndexPatched)
            };
            if (record.EquipmentOriginal != null && record.EquipmentPatched != null)
                files.Add((UiPath(game, EquipmentName), record.EquipmentOriginal, record.EquipmentPatched));
            foreach (var resource in record.Ui ?? [])
                files.Add((UiPath(game, resource.Name), resource.Original, resource.Patched));

            string backup = BackupDirectory(session, record);
            if (TryRestorePrepared(game, record, files, backup, CheckIdleBuild) is { } swapped)
                return Finish(RestoreResult.Restored, swapped);

            // Old sessions and mixed or externally modified files need selective recovery.
            var restore = new List<Payload>();
            var originals = new List<(string Path, string Hash)>();
            bool changed = false;
            bool scriptsChanged = false;
            for (int i = 0; i < files.Count; i++)
            {
                var (path, original, patched) = files[i];
                RequireRegular(Path.GetDirectoryName(path), FileAttributes.Directory);
                string hash = File.Exists(path) ? FileDigest(path) : null;
                if (hash == original)
                {
                    originals.Add((path, original));
                    continue;
                }
                if (hash != patched)
                {
                    changed = true;
                    scriptsChanged |= i < 2;
                    continue;
                }
                // ApplyPair stages and hashes each file before writing. Keep
                // only its path in memory, even when a whole old batch needs recovery.
                string name = Path.GetFileName(path);
                restore.Add(new(path, patched, null, original, record.OriginalTimes?.GetValueOrDefault(name),
                    CachedFile: Path.Combine(backup, name)));
            }
            // Mixed original and translated files also signal an interrupted
            // session. Recover what we still own, but never rearm that batch.
            if (originals.Count > 0 && restore.Count > 0) changed = true;
            if (scriptsChanged) restore.RemoveAll(file => file.Path == group || file.Path == index);
            if (restore.Count == 0) return Finish(changed ? RestoreResult.Changed : RestoreResult.AlreadyOriginal);
            ApplyPair(restore.ToArray(), () =>
            {
                if (!build.Select(FileDigest).SequenceEqual(record.Build)) throw new IOException("游戏版本在还原期间发生变化。");
                if (originals.Any(file => FileDigest(file.Path) != file.Hash))
                    throw new IOException("原版资源在还原期间发生变化。");
                EnsureIdle();
            }, EnsureIdle);
            return Finish(changed ? RestoreResult.Changed : RestoreResult.Restored);

            void CheckIdleBuild()
            {
                EnsureIdle();
                if (!build.Select(OriginalChangeStamp).SequenceEqual(buildStamps) ||
                    !build.Select(BuildStamp).SequenceEqual(buildMetadata))
                    throw new IOException("游戏版本在还原期间发生变化。");
            }
        }
        finally { mutex.ReleaseMutex(); }

        RestoreResult Finish(RestoreResult result, LaunchPlan swapped = null)
        {
            EnsureIdle();
            if (!rearm && swapped != null)
            {
                // Explicit stop / update: never leave a launchable stale batch.
                foreach (var file in swapped.Files)
                    TryDelete(ReadyPath(LaunchDestination(game, file.Name), swapped.Id));
            }
            else if (rearm && result is (RestoreResult.Restored or RestoreResult.AlreadyOriginal))
            {
                try
                {
                    // Only the manifest changes after a successful exchange.
                    // Missing stages or older releases require new preparation.
                    if (IsCompleteLaunchPlan(swapped)) SaveLaunchPlan(game, swapped);
                    else if (ReadLaunchPlan(game) != null) result = RestoreResult.NeedsPreparation;
                }
                catch (Exception ex)
                {
                    DebugDiagnostics.Log($"SESSION manifest refresh failed: {ex}");
                    result = RestoreResult.NeedsPreparation;
                }
            }
            EnsureIdle();
            File.Delete(active);
            if (result is RestoreResult.Restored or RestoreResult.AlreadyOriginal)
                progress?.Invoke("原版已还原。");
            DebugDiagnostics.Log($"SESSION restore {result}");
            return result;
        }

        static void EnsureIdle()
        {
            if (GameSession.IsRunning("DNFM") || GameSession.IsRunning("NGM64"))
                throw new IOException("游戏或官方更新器仍在运行，暂不还原。");
        }
    }
}
