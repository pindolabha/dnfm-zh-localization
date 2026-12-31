using System.Diagnostics;
using System.Reflection;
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
    private const string ScriptFormatRevision = "script-pack-v3";

    private static readonly Dictionary<string, string> ResourceHashes = typeof(LocalizationJob).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>()
        .Where(attribute => attribute.Key.StartsWith("LocalizationHash.", StringComparison.Ordinal))
        .ToDictionary(attribute => attribute.Key["LocalizationHash.".Length..], attribute => attribute.Value);

    private static string ResourceHash(string name) => ResourceHashes.GetValueOrDefault(name, "-");

    internal static bool HasBundledMemory => Embedded(MemoryFile) ||
        typeof(LocalizationJob).Assembly.GetManifestResourceInfo("BundledTranslationMemory") != null;

    internal static Outcome Run(string game, string reports, Action<string> progress,
        Func<string, string> readMask = null, Func<Stream> openMemory = null, bool verifyOnly = false,
        bool afterUpdater = false, bool beforeGame = false, PreparedBuild preparedBuild = null,
        Action<PreparedBuild> onBuildVerified = null, bool prepareOnly = false, bool sessionMode = false,
        CancellationToken cancellation = default, string launchSnapshot = null)
    {
        game = Path.TrimEndingDirectorySeparator(Path.GetFullPath(game));
        string gameId = Digest(Encoding.UTF8.GetBytes(game.ToUpperInvariant()));
        using var mutex = new Mutex(false, $@"Local\DNFM-Install-{gameId}");
        bool locked;
        try { locked = mutex.WaitOne(0); }
        catch (AbandonedMutexException) { locked = true; }
        if (!locked) throw new IOException("当前目录已有汉化任务在运行。");
        try
        {
            cancellation.ThrowIfCancellationRequested();
            if (!verifyOnly) CheckCanWrite();
            if (sessionMode && (beforeGame || afterUpdater))
                return ApplyPreparedLaunch(game, reports, beforeGame, progress, launchSnapshot);
            using var memory = openMemory?.Invoke();
            if (openMemory == null && !HasBundledMemory)
                throw new InvalidDataException("此程序没有内置译文库，请使用完整的桌面发布版。");
            using var fallback = typeof(LocalizationJob).Assembly.GetManifestResourceStream("FontFallback");
            using var reviewed = openMemory == null ? typeof(LocalizationJob).Assembly.GetManifestResourceStream("ReviewedUi") : null;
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
            ImageInputs imageInputs = null;
            if (sessionMode && !verifyOnly)
            {
                try
                {
                    imageInputs = GetImageInputs(game);
                    // The distributed desktop client always has UI bundles.
                    // A missing or unreadable folder must not look like an empty queue.
                    if (imageInputs == null && openMemory == null && (Embedded("model.bin") || IsLight))
                        throw new IOException("未找到游戏界面资源，请检查游戏是否已更新完成。");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException ||
                    LocalizationWorker.IsMemoryPressure(ex))
                {
                    DebugDiagnostics.Log($"IMAGE inputs unavailable: {ex}");
                    throw new ImagePreparationException("无法检查图片资源。", ex);
                }
            }
            string memoryHash;
            if (openMemory == null) memoryHash = ResourceHash("BundledTranslationMemory");
            else if (memory.CanSeek)
            {
                long position = memory.Position;
                memoryHash = Convert.ToHexString(SHA256.HashData(memory));
                memory.Position = position;
            }
            else memoryHash = Guid.NewGuid().ToString("N");
            string generatorId = Digest(Encoding.UTF8.GetBytes(ScriptFormatRevision + memoryHash + ResourceHash("FontFallback") +
                (reviewed == null ? "-" : ResourceHash("ReviewedUi") + ResourceHash("SkillTitles"))));
            string fontPath = UiPath(game, EquipmentName);
            string fontStamp = sessionMode && File.Exists(fontPath) ? BuildStamp(fontPath) : "-";
            string preparedKey = Digest(Encoding.UTF8.GetBytes(generatorId + (imageInputs?.Key ?? "-") +
                ResourceHash("BundledUiPack") + ResourceHash("InstallCatalog") + ResourceHash("ResourceLabels") +
                ResourceHash("ExpandedHudFont") + fontStamp));
            if (prepareOnly && sessionMode &&
                TryReusePreparedLaunch(game, reports, preparedKey, buildStamps) is { } ready)
            {
                progress("正在复用已验证的汉化资源…");
                onBuildVerified?.Invoke(ready.Build);
                return new Outcome(ready.Summary, ready.Report);
            }
            bool samePreparedRoot = preparedBuild != null &&
                string.Equals(game, preparedBuild.Root, StringComparison.OrdinalIgnoreCase);
            bool reuseBuildHashes = (beforeGame || afterUpdater) && samePreparedRoot &&
                buildStamps.SequenceEqual(preparedBuild.Stamps);
            string[] buildHashes;
            string[] verifiedChanges = null;
            if (beforeGame && !samePreparedRoot)
            {
                DebugDiagnostics.Log("EARLY skip: game build not prepared");
                return null;
            }
            if (reuseBuildHashes)
            {
                buildHashes = preparedBuild.Hashes;
            }
            else
            {
                if (sessionMode && prepareOnly) verifiedChanges = buildFiles.Select(OriginalChangeStamp).ToArray();
                buildHashes = buildFiles.Select(FileDigest).ToArray();
                if (!buildFiles.Select(BuildStamp).SequenceEqual(buildStamps) ||
                    verifiedChanges != null && !buildFiles.Select(OriginalChangeStamp).SequenceEqual(verifiedChanges))
                    throw new IOException("游戏版本在校验时发生变化。");
                if (beforeGame && !buildHashes.SequenceEqual(preparedBuild.Hashes))
                {
                    DebugDiagnostics.Log("EARLY skip: game build content changed");
                    return null;
                }
                DebugDiagnostics.Log("PREP verified current game build");
                onBuildVerified?.Invoke(new(game, buildStamps, buildHashes));
            }
            cancellation.ThrowIfCancellationRequested();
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
            {
                if (!sessionMode || IsPreparedBatchInstalled(game, reports))
                    return new Outcome(previous, currentReport, AlreadyApplied: true);
                if (!verifyOnly)
                    throw new InvalidDataException("检测到旧版汉化，请先用官方启动器修复游戏，再重新开启汉化。");
                return null;
            }
            if (verifyOnly) return null;
            RejectKnownPatched(groupHash, indexHash);
            bool usePreparedOnly = beforeGame || afterUpdater;
            string installedFontHash = null;
            UiPatch fontPatch = null;
            List<UiPatch> ui = [];
            bool translatedFont = false;
            if (sessionMode)
            {
                progress("正在准备字体和文字汉化…");
                fontPatch = PrepareFont(game, out installedFontHash);
                translatedFont = installedFontHash != null || fontPatch != null;
            }
            string fontProfile = translatedFont ? "translated-font" : "original-font";
            string cache = Path.Combine(currentReportDir, $"cache-{generatorId}-{fontProfile}");
            var cachedPack = ReadCache(cache);
            if (cachedPack is { } cached)
            {
                DebugDiagnostics.Log("PACK cache hit");
                FinishUi();
                if (prepareOnly) PrepareOriginals(cached.Info, cached.Group, cached.Index, Path.Combine(cache, "pending-translations.json"));
                else Install(cached.Group, cached.Index, cached.Info);
                return new Outcome(cached.Info.Summary, Path.Combine(cache, "pending-translations.json"));
            }

            if (usePreparedOnly)
            {
                DebugDiagnostics.Log("APPLY skip: no verified cache for these source scripts");
                return null;
            }

            DebugDiagnostics.Log("PACK cache miss; building");
            if (!sessionMode) progress("正在生成汉化资源…");
            WindowsLocalizationPack.Result pack;
            using (var bundledMemory = openMemory == null ? OpenBundledMemory() : null)
                pack = WindowsLocalizationPack.BuildFromMemory(sourceGroup, sourceIndex,
                    (readMask ?? WindowsLocalizationPack.ReadGameMask)(game), bundledMemory ?? memory,
                    translatedFont ? null : fallback, reviewed);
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
                // Commit the independently verified text before launching image
                // processes, so retries and restarts never have to rebuild it.
                FinishUi();
                if (prepareOnly) PrepareOriginals(info, pack.Group, pack.Index, report);
                else Install(pack.Group, pack.Index, info);
            }
            return new Outcome(summary, report);

            void FinishUi()
            {
                if (!sessionMode) return;
                List<UiPatch> images = [];
                if (imageInputs != null)
                {
                    progress("文字已保存，正在分批处理界面和图片…");
                    var context = imageInputs with { PendingText = Path.Combine(cache, "pending-translations.json") };
                    images = GetImagePatches(game, Path.Combine(reports, gameId), context, progress, cancellation);
                }
                CheckCanWrite();
                ui = ReadUiPatches(game, images, fontPatch);
                if ((File.Exists(fontPath) ? BuildStamp(fontPath) : "-") != fontStamp)
                    throw new IOException("游戏字体资源在准备期间发生变化，请重试。");
            }

            SessionRecord Record(CachedPack info) => new(buildHashes, groupHash,
                indexHash, info.GroupHash, info.IndexHash, Ui: ui.Select(item => item.Resource).ToArray());

            void PrepareOriginals(CachedPack info, byte[] patchedGroup, byte[] patchedIndex, string report)
            {
                if (!sessionMode) return;
                if (info.Summary.FallbackRows > 0)
                    throw new InvalidDataException("游戏字体未匹配，汉化尚未就绪。请检查游戏是否已更新完成。");
                ValidateBuild();
                var files = new[]
                {
                    new Payload(group, groupHash, patchedGroup, info.GroupHash),
                    new Payload(index, indexHash, patchedIndex, info.IndexHash)
                }.Concat(ui.OrderBy(item => item.Resource.Name == EquipmentName ? 0 :
                    item.Resource.Name.StartsWith("ui_prefab_messagebox", StringComparison.Ordinal) ? 1 :
                    IsAtlas(item.Resource.Name) || item.Resource.Name.StartsWith("ui_rawimage_", StringComparison.Ordinal) ? 2 : 3)
                    .Select(item => item.Payload)).ToArray();
                var record = Record(info) with { OriginalTimes = ReadOriginalTimes(files), BuildChangeStamps = verifiedChanges };
                SaveOriginals(BackupDirectory(SessionDirectory(game, reports), record), record,
                    sourceGroup, sourceIndex, ui, parallel: true);
                string receiptDir = ReportDirectory(info.GroupHash, info.IndexHash);
                Directory.CreateDirectory(receiptDir);
                string receiptReport = Path.Combine(receiptDir, "pending-translations.json");
                if (!string.Equals(report, receiptReport, StringComparison.OrdinalIgnoreCase))
                    File.Copy(report, receiptReport, overwrite: true);
                progress("正在准备汉化临时副本…");
                CheckCanWrite();
                PrepareLaunch(game, new(game, buildStamps, buildHashes), record, files, info.Summary, receiptReport, preparedKey,
                    cancellation);
                if (imageInputs != null)
                    RetireImageCaches(Path.Combine(reports, gameId, "images"), imageInputs.Key);
            }

            void Install(byte[] patchedGroup, byte[] patchedIndex, CachedPack info)
            {
                progress("正在校验并写入汉化资源…");
                string receiptDir = ReportDirectory(info.GroupHash, info.IndexHash);
                Directory.CreateDirectory(receiptDir);
                File.Copy(Path.Combine(cache, "pending-translations.json"), Path.Combine(receiptDir, "pending-translations.json"), overwrite: true);
                WriteAtomic(Path.Combine(receiptDir, "applied.json"), JsonSerializer.SerializeToUtf8Bytes(info.Summary, Json));
                var files = new List<Payload>
                {
                    new(group, groupHash, patchedGroup, info.GroupHash),
                    new(index, indexHash, patchedIndex, info.IndexHash)
                };
                files.AddRange(ui.OrderBy(item => item.Resource.Name == EquipmentName ? 0 :
                    IsAtlas(item.Resource.Name) ? 1 : 2).Select(item => item.Payload));
                if (sessionMode)
                {
                    var originalTimes = ReadOriginalTimes(files);
                    SaveSession(game, reports, Record(info) with { OriginalTimes = originalTimes }, sourceGroup, sourceIndex, ui, usePreparedOnly);
                }
                DebugDiagnostics.Log($"WRITE prepare group={info.GroupHash} index={info.IndexHash}");
                try
                {
                    ApplyPair(files.ToArray(), ValidateBuild, CheckCanWrite, fastLaunch: usePreparedOnly);
                }
                catch
                {
                    if (sessionMode) DiscardUnappliedSession(game, reports, files);
                    throw;
                }
            }

            static Dictionary<string, ResourceTimes> ReadOriginalTimes(IEnumerable<Payload> files) =>
                files.Where(file => file.Before != file.After).ToDictionary(file => Path.GetFileName(file.Path), file =>
                {
                    var fileInfo = new FileInfo(file.Path);
                    return new ResourceTimes(fileInfo.CreationTimeUtc, fileInfo.LastWriteTimeUtc);
                }, StringComparer.Ordinal);

            void ValidateBuild()
            {
                if (!buildFiles.Select(BuildStamp).SequenceEqual(buildStamps) ||
                    (!beforeGame && !reuseBuildHashes && !buildFiles.Select(FileDigest).SequenceEqual(buildHashes)))
                    throw new IOException("游戏版本在处理期间发生变化，已停止写入。");
                if (installedFontHash != null && FileDigest(UiPath(game, EquipmentName)) != installedFontHash)
                    throw new IOException("游戏字体资源在处理期间发生变化，已停止写入。");
                CheckCanWrite();
            }

            void CheckCanWrite()
            {
                cancellation.ThrowIfCancellationRequested();
                // Only the guard's verified window-to-client handoff can use this early path.
                if (beforeGame)
                {
                    if (GameSession.UpdaterBlocksLaunch(beforeGame))
                        throw new IOException("官方更新器仍在工作，暂不写入。");
                    return;
                }
                if (GameSession.IsRunning("NGM64") || (!afterUpdater && GameSession.IsRunning("DNFM")))
                    throw new IOException("请等待官方更新器退出；首次准备汉化时也需先关闭游戏。");
            }
        }
        finally { mutex.ReleaseMutex(); }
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
        byte[] bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new IOException($"读取期间资源大小发生变化：{path}");
        return bytes;
    }

    private static FileStream OpenShared(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static string BuildStamp(string path)
    {
        RequireRegular(path, 0);
        return BuildStamp(new FileInfo(path));
    }

    private static string BuildStamp(FileInfo file) =>
        $"{file.Length}:{file.CreationTimeUtc.Ticks}:{file.LastWriteTimeUtc.Ticks}";

    private static string FileDigest(string path)
    {
        RequireRegular(path, 0);
        using var stream = OpenShared(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    internal sealed record Payload(string Path, string Before, byte[] Bytes, string After,
        ResourceTimes Times = null, string CachedFile = null)
    {
        // Image batches can contain hundreds of bundles. Copy one file at a
        // time, then verify its digest again before committing the generation.
        public void WriteNew(string destination)
        {
            if (CachedFile != null)
            {
                RequireRegular(CachedFile, 0);
                File.Copy(CachedFile, destination);
                return;
            }
            using var stream = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(Bytes ?? throw new InvalidDataException("缺少汉化资源。"));
        }
    }

    internal static void ApplyPair(Payload[] files, Action checkBuild, Action beforeWrite = null, bool fastLaunch = false)
    {
        var changed = files.Where(file => file.Before != file.After)
            .Select(file => (File: file, Stage: file.Path + ".dnfm-" + Guid.NewGuid().ToString("N"))).ToArray();
        var replaced = new List<(Payload File, string Previous)>();
        try
        {
            void Stage((Payload File, string Stage) entry)
            {
                var (file, stage) = entry;
                file.WriteNew(stage);
                if (FileDigest(stage) != file.After) throw new IOException("暂存文件校验失败。");
            }
            if (fastLaunch)
                Parallel.ForEach(changed, new ParallelOptions { MaxDegreeOfParallelism = 6 }, Stage);
            else
                foreach (var entry in changed) Stage(entry);
            checkBuild();
            CheckHashes(files, payload => payload.Before);
            long nextGuardCheck = 0;
            foreach (var (file, stage) in changed)
            {
                if (FileDigest(file.Path) != file.Before) throw new IOException($"文件已变化：{file.Path}");
                if (!fastLaunch || Environment.TickCount64 >= nextGuardCheck)
                {
                    beforeWrite?.Invoke();
                    nextGuardCheck = Environment.TickCount64 + 40;
                }
                string previous = stage + ".previous";
                DebugDiagnostics.Log($"WRITE replace begin file={Path.GetFileName(file.Path)}");
                File.Replace(stage, file.Path, previous);
                replaced.Add((file, previous));
                if (file.Times is { } times)
                {
                    File.SetCreationTimeUtc(file.Path, times.CreationUtc);
                    File.SetLastWriteTimeUtc(file.Path, times.LastWriteUtc);
                }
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
