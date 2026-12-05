using System.Text.Json;

internal static partial class LocalizationJob
{
    internal enum RestoreResult { None, Restored, AlreadyOriginal, Changed }
    private sealed record SessionRecord(string[] Build, string GroupOriginal, string IndexOriginal,
        string GroupPatched, string IndexPatched, string EquipmentOriginal = null, string EquipmentPatched = null);

    internal static bool HasSession(string game, string reports) =>
        File.Exists(Path.Combine(SessionDirectory(game, reports), "active.json"));

    private static string SessionDirectory(string game, string reports) => Path.Combine(reports,
        Digest(System.Text.Encoding.UTF8.GetBytes(Path.TrimEndingDirectorySeparator(Path.GetFullPath(game)).ToUpperInvariant())), "session");

    private static string BackupDirectory(string session, SessionRecord record) => Path.Combine(session,
        Digest(System.Text.Encoding.UTF8.GetBytes(string.Concat(record.Build) + record.GroupOriginal +
            record.IndexOriginal + record.EquipmentOriginal)));

    private static void SaveSession(string game, string reports, SessionRecord record, byte[] group,
        byte[] index, byte[] equipment)
    {
        string session = SessionDirectory(game, reports);
        string active = Path.Combine(session, "active.json");
        if (File.Exists(active)) throw new IOException("上一次汉化会话尚未处理。");
        SaveOriginals(BackupDirectory(session, record), record, group, index, equipment);
        WriteAtomic(active, JsonSerializer.SerializeToUtf8Bytes(record, Json));
        DebugDiagnostics.Log("SESSION original backup recorded");
    }

    private static void SaveOriginals(string backup, SessionRecord record, byte[] group, byte[] index, byte[] equipment)
    {
        Directory.CreateDirectory(backup);
        Save(WindowsLocalizationPack.GroupName, record.GroupOriginal, group);
        Save(WindowsLocalizationPack.IndexName, record.IndexOriginal, index);
        if (equipment != null) Save(EquipmentName, record.EquipmentOriginal, equipment);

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

    internal static RestoreResult RestoreSession(string game, string reports)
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
            if (!build.Select(FileDigest).SequenceEqual(record.Build)) return Finish(RestoreResult.Changed);
            var files = new List<(string Path, string Original, string Patched)>
            {
                (group, record.GroupOriginal, record.GroupPatched),
                (index, record.IndexOriginal, record.IndexPatched)
            };
            if (record.EquipmentOriginal != null && record.EquipmentPatched != null)
                files.Add((EquipmentPath(game), record.EquipmentOriginal, record.EquipmentPatched));

            string backup = BackupDirectory(session, record);
            var restore = new List<Payload>();
            var originals = new List<(string Path, string Hash)>();
            foreach (var (path, original, patched) in files)
            {
                RequireRegular(path, 0);
                string hash = FileDigest(path);
                if (hash == original)
                {
                    originals.Add((path, original));
                    continue;
                }
                if (hash != patched) return Finish(RestoreResult.Changed);
                byte[] bytes = ReadRegularFile(Path.Combine(backup, Path.GetFileName(path)));
                restore.Add(new(path, patched, bytes, original));
            }
            if (restore.Count == 0) return Finish(RestoreResult.AlreadyOriginal);
            ApplyPair(restore.ToArray(), () =>
            {
                if (!build.Select(FileDigest).SequenceEqual(record.Build)) throw new IOException("游戏版本在还原期间发生变化。");
                if (originals.Any(file => FileDigest(file.Path) != file.Hash))
                    throw new IOException("原版资源在还原期间发生变化。");
                EnsureIdle();
            }, EnsureIdle);
            return Finish(RestoreResult.Restored);
        }
        finally { mutex.ReleaseMutex(); }

        RestoreResult Finish(RestoreResult result)
        {
            EnsureIdle();
            File.Delete(active);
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
