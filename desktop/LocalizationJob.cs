using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;

internal static partial class LocalizationJob
{
    internal static readonly string AppData = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DNFM-Localization");
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        WriteIndented = true
    };

    internal sealed record Summary(int ChangedRows, int ChangedTables, int UnmatchedRows,
        int ChangedSourceRows, int PreservedRows, int FallbackRows);
    internal sealed record Outcome(Summary Summary, string Report, bool AlreadyApplied = false);
    internal sealed record PreparedBuild(string Root, string[] Stamps, string[] Hashes);
    private sealed record CachedPack(string GroupHash, string IndexHash, Summary Summary);
    private static readonly string GeneratorId = typeof(LocalizationJob).Module.ModuleVersionId.ToString("N");

    internal static bool HasBundledMemory => typeof(LocalizationJob).Assembly.GetManifestResourceInfo("BundledTranslationMemory") != null;

    internal static Outcome Run(string game, string reports, Action<string> progress,
        Func<string, string> readMask = null, Func<Stream> openMemory = null, bool verifyOnly = false,
        bool afterUpdater = false, bool beforeGame = false, PreparedBuild preparedBuild = null,
        Action<PreparedBuild> onBuildVerified = null, bool prepareOnly = false, bool sessionMode = false)
    {
        using var memory = openMemory == null
            ? typeof(LocalizationJob).Assembly.GetManifestResourceStream("BundledTranslationMemory")
                ?? throw new InvalidDataException("此程序没有内置译文库，请使用完整的桌面发布版。")
            : openMemory();
        using var fallback = typeof(LocalizationJob).Assembly.GetManifestResourceStream("FontFallback");
        game = Path.TrimEndingDirectorySeparator(Path.GetFullPath(game));
        string gameId = Digest(Encoding.UTF8.GetBytes(game.ToUpperInvariant()));
        using var mutex = new Mutex(false, $@"Local\DNFM-Install-{gameId}");
        bool locked;
        try { locked = mutex.WaitOne(0); }
        catch (AbandonedMutexException) { locked = true; }
        if (!locked) throw new IOException("当前目录已有汉化任务在运行。");
        try
        {
            if (!verifyOnly) CheckCanWrite();
            string scripts = Path.Combine(game, "DNFM_Data", "StreamingAssets", "script");
            // Check the parent chain before inspecting or replacing any installed resources.
            for (var directory = new DirectoryInfo(scripts); directory != null; directory = directory.Parent)
                RequireRegular(directory.FullName, FileAttributes.Directory);
            string group = Path.Combine(scripts, WindowsLocalizationPack.GroupName);
            string index = Path.Combine(scripts, WindowsLocalizationPack.IndexName);
            string exe = Path.Combine(game, "DNFM.exe");
            string assembly = Path.Combine(game, "GameAssembly.dll");
            string metadata = Path.Combine(game, "DNFM_Data", "il2cpp_data", "Metadata", "global-metadata.dat");
            string[] buildFiles = [exe, assembly, metadata];
            string[] buildStamps = buildFiles.Select(BuildStamp).ToArray();
            string[] buildHashes;
            if (beforeGame)
            {
                if (preparedBuild == null || !string.Equals(game, preparedBuild.Root, StringComparison.OrdinalIgnoreCase) ||
                    !buildStamps.SequenceEqual(preparedBuild.Stamps))
                {
                    DebugDiagnostics.Log("EARLY skip: game build not prepared or changed");
                    return null;
                }
                buildHashes = preparedBuild.Hashes;
            }
            else
            {
                buildHashes = buildFiles.Select(FileDigest).ToArray();
                if (!buildFiles.Select(BuildStamp).SequenceEqual(buildStamps))
                    throw new IOException("游戏版本在校验时发生变化。");
                DebugDiagnostics.Log("PREP verified current game build");
                onBuildVerified?.Invoke(new(game, buildStamps, buildHashes));
            }
            byte[] sourceGroup = ReadRegularFile(group), sourceIndex = ReadRegularFile(index);
            string groupHash = Digest(sourceGroup), indexHash = Digest(sourceIndex);
            DebugDiagnostics.Log($"INPUT group={groupHash} index={indexHash} verifyOnly={verifyOnly}");
            string ReportDirectory(string g, string i) => Path.Combine(reports, gameId,
                Digest(Encoding.UTF8.GetBytes(string.Concat(buildHashes) + g + i)));

            string currentReportDir = ReportDirectory(groupHash, indexHash);
            string currentReport = Path.Combine(currentReportDir, "pending-translations.json");
            string currentReceipt = Path.Combine(currentReportDir, "applied.json");
            if (File.Exists(currentReport) && File.Exists(currentReceipt) &&
                JsonSerializer.Deserialize<Summary>(File.ReadAllText(currentReceipt), Json) is { ChangedRows: > 0 } previous)
                return new Outcome(previous, currentReport, AlreadyApplied: true);
            if (verifyOnly) return null;
            RejectKnownPatched(groupHash, indexHash);
            string cache = Path.Combine(currentReportDir, "cache-" + GeneratorId);
            var cachedPack = ReadCache(cache);
            if (cachedPack == null && sessionMode && Directory.Exists(currentReportDir))
            {
                // Allow migration from an earlier desktop build only for the exact original pair,
                // and only if that build recorded this exact patched pair as applied.
                foreach (var prior in Directory.EnumerateDirectories(currentReportDir, "cache-*"))
                {
                    if (prior == cache || ReadCache(prior) is not { } previousPack ||
                        !File.Exists(Path.Combine(ReportDirectory(previousPack.Info.GroupHash, previousPack.Info.IndexHash), "applied.json"))) continue;
                    cache = prior;
                    cachedPack = previousPack;
                    break;
                }
            }
            if (cachedPack is { } cached)
            {
                DebugDiagnostics.Log("PACK cache hit");
                if (prepareOnly) PrepareOriginals(cached.Info);
                else Install(cached.Group, cached.Index, cached.Info);
                return new Outcome(cached.Info.Summary, Path.Combine(cache, "pending-translations.json"));
            }

            if (beforeGame)
            {
                DebugDiagnostics.Log("EARLY skip: no verified cache for these source scripts");
                return null;
            }

            DebugDiagnostics.Log("PACK cache miss; building");
            progress("正在生成汉化资源…");
            var pack = WindowsLocalizationPack.BuildFromMemory(sourceGroup, sourceIndex,
                (readMask ?? WindowsLocalizationPack.ReadGameMask)(game), memory, fallback);
            var summary = new Summary(pack.ChangedRows, pack.ChangedTables, pack.UnmatchedRows,
                pack.ChangedSourceRows, pack.PreservedRows, pack.FallbackRows);
            string outputGroupHash = Digest(pack.Group), outputIndexHash = Digest(pack.Index);
            string reportDir = ReportDirectory(outputGroupHash, outputIndexHash);
            Directory.CreateDirectory(reportDir);
            string report = Path.Combine(reportDir, "pending-translations.json");
            File.WriteAllText(report, JsonSerializer.Serialize(pack.PendingTranslations, Json));
            if (pack.ChangedRows > 0)
            {
                Directory.CreateDirectory(cache);
                WriteAtomic(Path.Combine(cache, WindowsLocalizationPack.GroupName), pack.Group);
                WriteAtomic(Path.Combine(cache, WindowsLocalizationPack.IndexName), pack.Index);
                File.Copy(report, Path.Combine(cache, "pending-translations.json"), overwrite: true);
                var info = new CachedPack(outputGroupHash, outputIndexHash, summary);
                WriteAtomic(Path.Combine(cache, "pack.json"), JsonSerializer.SerializeToUtf8Bytes(info, Json));
                if (prepareOnly) PrepareOriginals(info);
                else Install(pack.Group, pack.Index, info);
            }
            return new Outcome(summary, report);

            SessionRecord Record(CachedPack info, EquipmentPatch equipment) => new(buildHashes, groupHash,
                indexHash, info.GroupHash, info.IndexHash, equipment?.Payload.Before, equipment?.Payload.After);

            void PrepareOriginals(CachedPack info)
            {
                if (!sessionMode) return;
                var equipment = ReadEquipmentPatch(game);
                var record = Record(info, equipment);
                SaveOriginals(BackupDirectory(SessionDirectory(game, reports), record), record,
                    sourceGroup, sourceIndex, equipment?.Original);
            }

            void Install(byte[] patchedGroup, byte[] patchedIndex, CachedPack info)
            {
                progress("正在校验并写入汉化资源…");
                string receiptDir = ReportDirectory(info.GroupHash, info.IndexHash);
                Directory.CreateDirectory(receiptDir);
                File.Copy(Path.Combine(cache, "pending-translations.json"), Path.Combine(receiptDir, "pending-translations.json"), overwrite: true);
                WriteAtomic(Path.Combine(receiptDir, "applied.json"), JsonSerializer.SerializeToUtf8Bytes(info.Summary, Json));
                var equipment = sessionMode ? ReadEquipmentPatch(game) : null;
                var files = new List<Payload>
                {
                    new(group, groupHash, patchedGroup, info.GroupHash),
                    new(index, indexHash, patchedIndex, info.IndexHash)
                };
                if (equipment != null) files.Insert(0, equipment.Payload);
                if (sessionMode) SaveSession(game, reports, Record(info, equipment),
                    sourceGroup, sourceIndex, equipment?.Original);
                DebugDiagnostics.Log($"WRITE prepare group={info.GroupHash} index={info.IndexHash}");
                try
                {
                    ApplyPair(files.ToArray(), () =>
                    {
                        if (!buildFiles.Select(BuildStamp).SequenceEqual(buildStamps) ||
                            (!beforeGame && !buildFiles.Select(FileDigest).SequenceEqual(buildHashes)))
                            throw new IOException("游戏版本在处理期间发生变化，已停止写入。");
                        CheckCanWrite();
                    }, CheckCanWrite);
                }
                catch
                {
                    if (sessionMode) DiscardUnappliedSession(game, reports, files);
                    throw;
                }
            }

            void CheckCanWrite()
            {
                // The caller observed the update window close; this cache-only path can run with DNFM open.
                if (beforeGame)
                {
                    if (GameSession.ObserveUpdater().HasWindow)
                        throw new IOException("更新窗口仍在显示，暂不写入。");
                    return;
                }
                if (GameSession.IsRunning("NGM64") || (!afterUpdater && GameSession.IsRunning("DNFM")))
                    throw new IOException("请等待官方更新器退出；首次准备汉化时也需先关闭游戏。");
            }
        }
        finally { mutex.ReleaseMutex(); }
    }

    private const string EquipmentName = "resources.assets";
    internal static string EquipmentPath(string game) => Path.Combine(game, "DNFM_Data", EquipmentName);
    private sealed record EquipmentPatch(Payload Payload, byte[] Original);

    private static EquipmentPatch ReadEquipmentPatch(string game)
    {
        using var patchStream = typeof(LocalizationJob).Assembly.GetManifestResourceStream("BundledEquipmentAssets");
        string path = EquipmentPath(game);
        if (patchStream == null || !File.Exists(path)) return null;

        using var catalogStream = typeof(LocalizationJob).Assembly.GetManifestResourceStream("InstallCatalog");
        using var catalog = JsonDocument.Parse(catalogStream);
        var entry = catalog.RootElement.EnumerateArray().Single(value => value.GetProperty("Name").GetString() == EquipmentName);
        string originalHash = entry.GetProperty("Original").GetString();
        string patchedHash = entry.GetProperty("Patched").GetString();
        byte[] original = ReadRegularFile(path);
        if (Digest(original) != originalHash)
        {
            DebugDiagnostics.Log("EQUIPMENT skipped: resources.assets does not match the supported original");
            return null;
        }
        using var bytes = new MemoryStream();
        patchStream.CopyTo(bytes);
        byte[] patch = bytes.ToArray();
        if (Digest(patch) != patchedHash) throw new InvalidDataException("内置装备面板资源校验失败。");
        return new(new(path, originalHash, patch, patchedHash), original);
    }

    private static (CachedPack Info, byte[] Group, byte[] Index)? ReadCache(string cache)
    {
        try
        {
            if (!File.Exists(Path.Combine(cache, "pending-translations.json"))) return null;
            var info = JsonSerializer.Deserialize<CachedPack>(File.ReadAllText(Path.Combine(cache, "pack.json")), Json);
            if (info?.Summary?.ChangedRows is not > 0) return null;
            byte[] group = ReadRegularFile(Path.Combine(cache, WindowsLocalizationPack.GroupName));
            byte[] index = ReadRegularFile(Path.Combine(cache, WindowsLocalizationPack.IndexName));
            return Digest(group) == info.GroupHash && Digest(index) == info.IndexHash ? (info, group, index) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private static void WriteAtomic(string path, byte[] bytes)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, path, overwrite: true);
        }
        finally { TryDelete(temporary); }
    }

    private static void RejectKnownPatched(string groupHash, string indexHash)
    {
        using var stream = typeof(LocalizationJob).Assembly.GetManifestResourceStream("InstallCatalog");
        using var catalog = JsonDocument.Parse(stream);
        foreach (var entry in catalog.RootElement.EnumerateArray())
        {
            string hash = entry.GetProperty("Name").GetString() switch
            {
                WindowsLocalizationPack.GroupName => groupHash,
                WindowsLocalizationPack.IndexName => indexHash,
                _ => null
            };
            if (hash != null && (entry.GetProperty("Patched").GetString() == hash ||
                entry.GetProperty("LegacyPatched").EnumerateArray().Any(value => value.GetString() == hash)))
                throw new InvalidDataException("检测到已有的旧汉化文件，请使用当前版本的原版脚本资源。");
        }
    }

    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static void RequireRegular(string path, FileAttributes kind)
    {
        if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != kind)
            throw new IOException($"不是普通文件或目录：{path}");
    }

    private static byte[] ReadRegularFile(string path)
    {
        RequireRegular(path, 0);
        using var stream = OpenShared(path);
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        return bytes.ToArray();
    }

    private static FileStream OpenShared(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static string BuildStamp(string path)
    {
        RequireRegular(path, 0);
        var file = new FileInfo(path);
        return $"{file.Length}:{file.CreationTimeUtc.Ticks}:{file.LastWriteTimeUtc.Ticks}";
    }

    private static string FileDigest(string path)
    {
        RequireRegular(path, 0);
        using var stream = OpenShared(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    internal sealed record Payload(string Path, string Before, byte[] Bytes, string After);

    internal static void ApplyPair(Payload[] files, Action checkBuild, Action beforeWrite = null)
    {
        var changed = files.Where(file => file.Before != file.After)
            .Select(file => (File: file, Stage: file.Path + ".dnfm-" + Guid.NewGuid().ToString("N"))).ToArray();
        var replaced = new List<(Payload File, string Previous)>();
        try
        {
            foreach (var (file, stage) in changed)
            {
                using (var stream = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    stream.Write(file.Bytes);
                if (FileDigest(stage) != file.After) throw new IOException("暂存文件校验失败。");
            }
            checkBuild();
            CheckHashes(files, payload => payload.Before);
            foreach (var (file, stage) in changed)
            {
                if (FileDigest(file.Path) != file.Before) throw new IOException($"文件已变化：{file.Path}");
                beforeWrite?.Invoke();
                string previous = stage + ".previous";
                DebugDiagnostics.Log($"WRITE replace begin file={Path.GetFileName(file.Path)}");
                File.Replace(stage, file.Path, previous);
                replaced.Add((file, previous));
                DebugDiagnostics.Log($"WRITE replace done file={Path.GetFileName(file.Path)}");
            }
            CheckHashes(files, payload => payload.After);
            DebugDiagnostics.Log($"WRITE verified files={files.Length}");
        }
        catch (Exception failure)
        {
            var recovery = new List<string>();
            foreach (var (file, previous) in replaced.AsEnumerable().Reverse())
            {
                try
                {
                    if (FileDigest(file.Path) != file.After || FileDigest(previous) != file.Before)
                        throw new IOException("文件在安装期间被其他程序修改。");
                    File.Replace(previous, file.Path, null);
                }
                catch (Exception) { recovery.Add(previous); }
            }
            if (recovery.Count > 0)
                throw new IOException($"写入失败，以下原文件未被清理：{string.Join("；", recovery)}", failure);
            throw;
        }
        finally
        {
            foreach (var (_, stage) in changed) TryDelete(stage);
        }
        foreach (var (_, previous) in replaced) TryDelete(previous);
    }

    private static void CheckHashes(IEnumerable<Payload> files, Func<Payload, string> expected)
    {
        foreach (var file in files)
            if (FileDigest(file.Path) != expected(file)) throw new IOException($"文件校验失败：{file.Path}");
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
