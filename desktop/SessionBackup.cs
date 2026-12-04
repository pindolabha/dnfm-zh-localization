using System.Text.Json;

internal static partial class LocalizationJob
{
    internal enum RestoreResult { None, Restored, AlreadyOriginal, Changed }
    private sealed record SessionRecord(string[] Build, string GroupOriginal, string IndexOriginal,
        string GroupPatched, string IndexPatched);

    internal static bool HasSession(string game, string reports) =>
        File.Exists(Path.Combine(SessionDirectory(game, reports), "active.json"));

    private static string SessionDirectory(string game, string reports) => Path.Combine(reports,
        Digest(System.Text.Encoding.UTF8.GetBytes(Path.TrimEndingDirectorySeparator(Path.GetFullPath(game)).ToUpperInvariant())), "session");

    private static string BackupDirectory(string session, SessionRecord record) => Path.Combine(session,
        Digest(System.Text.Encoding.UTF8.GetBytes(string.Concat(record.Build) + record.GroupOriginal + record.IndexOriginal)));

    private static void SaveSession(string game, string reports, SessionRecord record, byte[] group, byte[] index)
    {
        string session = SessionDirectory(game, reports);
        string active = Path.Combine(session, "active.json");
        if (File.Exists(active)) throw new IOException("上一次汉化会话尚未处理。");
        SaveOriginals(BackupDirectory(session, record), record, group, index);
        WriteAtomic(active, JsonSerializer.SerializeToUtf8Bytes(record, Json));
        DebugDiagnostics.Log("SESSION original backup recorded");
    }

    private static void SaveOriginals(string backup, SessionRecord record, byte[] group, byte[] index)
    {
        Directory.CreateDirectory(backup);
        Save(WindowsLocalizationPack.GroupName, record.GroupOriginal, group);
        Save(WindowsLocalizationPack.IndexName, record.IndexOriginal, index);

        void Save(string name, string hash, byte[] bytes)
        {
            string path = Path.Combine(backup, name);
            if (File.Exists(path) && FileDigest(path) == hash) return;
            WriteAtomic(path, bytes);
            if (FileDigest(path) != hash) throw new IOException("原版脚本备份校验失败。");
        }
    }

    private static void DiscardUnappliedSession(string game, string reports, string group, string index, string groupHash, string indexHash)
    {
        try
        {
            if (FileDigest(group) == groupHash && FileDigest(index) == indexHash)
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
            string groupHash = FileDigest(group), indexHash = FileDigest(index);
            if (groupHash == record.GroupOriginal && indexHash == record.IndexOriginal)
                return Finish(RestoreResult.AlreadyOriginal);
            if (groupHash != record.GroupPatched || indexHash != record.IndexPatched)
                return Finish(RestoreResult.Changed);
            string backup = BackupDirectory(session, record);
            ApplyPair([
                new(group, record.GroupPatched, ReadRegularFile(Path.Combine(backup, WindowsLocalizationPack.GroupName)), record.GroupOriginal),
                new(index, record.IndexPatched, ReadRegularFile(Path.Combine(backup, WindowsLocalizationPack.IndexName)), record.IndexOriginal)
            ], () =>
            {
                if (!build.Select(FileDigest).SequenceEqual(record.Build)) throw new IOException("游戏版本在还原期间发生变化。");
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
