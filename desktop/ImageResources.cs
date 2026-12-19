using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

internal static partial class LocalizationJob
{
    private sealed record ImageManifest(Dictionary<string, ImageEntry> Patches, string[] Skipped, OcrStatus Ocr);
    private sealed record OcrStatus(int Sprites, int Review, int Errors, int Pending, string Failure, int ModelLabels);
    private sealed record ImageEntry(string OriginalSha256, string PatchedSha256);
    private sealed record ExtraImageRules(byte[] Rules, byte[] Pixels, string[] Names);
    private static readonly Dictionary<string, (string Change, string Digest)> ImageDigests =
        new(StringComparer.OrdinalIgnoreCase);
    private sealed record ImageInputs(string Key, string Revision, string Font, ExtraImageRules Extra,
        byte[] Terms, HashSet<string> ExplicitNames, SortedDictionary<string, string> Files, string TranslationModel,
        string PendingText = null);
    internal sealed class ImagePreparationException(string message, Exception inner) : IOException(message, inner);
    private static string UiFamily(string name)
    {
        if (!name.EndsWith(".npk", StringComparison.Ordinal)
            || name.EndsWith(".unity.npk", StringComparison.Ordinal)) return null;
        if (name == "prefabs_ui.npk" || name.StartsWith("prefabs_ui_", StringComparison.Ordinal)) return "prefab";
        if (!name.StartsWith("ui_", StringComparison.Ordinal)) return null;
        int end = name.IndexOf('_', 3);
        return name[3..(end < 0 ? name.Length - 4 : end)];
    }

    internal static bool IsUiScene(string name) => UiFamily(name) is "scene" or "prefab";

    // Keep discovery aligned with atlas_discovery.py. The worker must still
    // verify the texture layout and source pixels before touching any asset.
    internal static bool IsImageCandidate(string name) =>
        name.EndsWith(".npk", StringComparison.Ordinal) && !name.EndsWith(".unity.npk", StringComparison.Ordinal) &&
        (name.StartsWith("sprite_ui_", StringComparison.Ordinal) ||
         name.StartsWith("sprite_interface", StringComparison.Ordinal) &&
             System.Text.RegularExpressions.Regex.IsMatch(name, @"^sprite_interface[0-9]*(?:_|\.npk$)") ||
         name.StartsWith("sprite_ugui_", StringComparison.Ordinal) && !name.Contains("spine", StringComparison.Ordinal) ||
         UiFamily(name) is not (null or "scene" or "prefab" or "material" or "mesh" or "shader" or "font" or "animation"));

    private static ImageInputs GetImageInputs(string game)
    {
        string workerHash = ResourceHash("BundledImageBuilder");
        if (workerHash == "-") return null;
        using var catalogStream = typeof(LocalizationJob).Assembly.GetManifestResourceStream("InstallCatalog");
        using var catalog = JsonDocument.Parse(catalogStream);
        var extra = ReadExtraImageRules();
        var termsPath = Path.Combine(AppContext.BaseDirectory, "localization-terms.json");
        byte[] terms = File.Exists(termsPath) ? ReadRegularFile(termsPath) : null;
        var explicitNames = catalog.RootElement.EnumerateArray()
            .Select(entry => entry.GetProperty("Name").GetString())
            .Where(IsAtlas).Concat(extra?.Names ?? []).ToHashSet(StringComparer.Ordinal);
        var inputs = ImageInputStamps(game, explicitNames);
        if (inputs.Count == 0) return null;
        string font = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "msyhbd.ttc");
        if (!File.Exists(font)) font = null;
        string fontHash = font == null ? ResourceHash("ExpandedHudFont") : FileDigest(font);
        if (fontHash == "-") throw new IOException("缺少用于重绘图片文字的中文字体。");
        string revision = extra == null ? "" : Digest(extra.Rules) + Digest(extra.Pixels);
        if (terms != null) revision += Digest(terms);
        string model = Path.Combine(AppContext.BaseDirectory, "translation-model");
        string[] components = ["model.bin", "sentencepiece.bpe.model", "shared_vocabulary.json", "config.json"];
        if (Embedded("model.bin"))
        {
            model = null; // Expanded only for an actual image build, never for a cache hit.
            foreach (var file in ModelFiles.Concat(OcrFiles))
                revision += file + ResourceHash("Desktop." + file);
        }
        else if (components.All(name => File.Exists(Path.Combine(model, name))))
        {
            RequireRegular(model, FileAttributes.Directory);
            foreach (string component in components)
            {
                string file = Path.Combine(model, component);
                RequireRegular(file, 0);
                // A repaired model must unblock new sentences even if the
                // archive restored the original name, timestamps and length.
                revision += component + ImageContentId(file);
            }
        }
        else
        {
            DebugDiagnostics.Log("IMAGE translation-model missing; recognition and dictionary remain available");
            model = null;
        }
        string scanVersion = Digest(Encoding.UTF8.GetBytes(workerHash + fontHash + revision +
            ResourceHash("BundledTranslationMemory") + ResourceHash("BundledUiPack") + ResourceHash("InstallCatalog")));
        string key = Digest(Encoding.UTF8.GetBytes(scanVersion +
            string.Concat(inputs.Select(entry => entry.Key + "=" + entry.Value + "\n"))));
        return new(key, scanVersion, font, extra, terms, explicitNames, inputs, model);
    }

    // An idle pass works only in the private cache. It cannot install or stage
    // any game files. Starting the updater interrupts this pass, not the guard.
    internal static bool FinishImageCache(string game, string reports, CancellationToken cancellation,
        Action<string> progress = null)
    {
        cancellation.ThrowIfCancellationRequested();
        string gameId = Digest(Encoding.UTF8.GetBytes(Path.TrimEndingDirectorySeparator(Path.GetFullPath(game)).ToUpperInvariant()));
        var image = GetImageInputs(game);
        _ = GetImagePatches(game, Path.Combine(reports, gameId), image, progress ?? (_ => { }), out bool pending, cancellation);
        return !pending;
    }

    // Every restart must either advance the validated journal or fall back
    // to its completed subset. A slow machine can need many restarts.
    internal static void RunRecoverableImageBuild(Action<bool> run, Func<int> completed,
        Action<Exception> failed, CancellationToken cancellation)
    {
        int highWater = completed();
        bool serial = false;
        for (;;)
        {
            cancellation.ThrowIfCancellationRequested();
            try
            {
                run(serial);
                return;
            }
            catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception ||
                LocalizationWorker.IsMemoryPressure(error))
            {
                cancellation.ThrowIfCancellationRequested();
                failed(error);
                int current = completed();
                if (serial && current <= highWater) throw;
                highWater = Math.Max(highWater, current);
                serial = true;
            }
        }
    }

    private static int CompletedInputs(string directory, int maximum)
    {
        string path = Path.Combine(directory, "render-count.txt");
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 24) return 0;
            string[] count = Encoding.ASCII.GetString(ReadRegularFile(path)).Split('/');
            return count.Length == 2 && int.TryParse(count[0], out int n) && int.TryParse(count[1], out int total) &&
                   n >= 0 && n <= total && total <= maximum ? n : 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 0; }
    }

    private static List<UiPatch> GetImagePatches(string game, string reports, ImageInputs image,
        Action<string> progress, out bool pending, CancellationToken cancellation = default)
    {
        pending = false;
        if (image == null) return [];
        try
        {
            using var mutex = new Mutex(false, $@"Local\DNFM-Images-{image.Key}");
            bool acquired;
            try { acquired = mutex.WaitOne(0); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired) throw new IOException("仍在保存上一批图片进度。");
            try
            {
                return LoadImageCache(game, reports, image, progress, out pending, cancellation);
            }
            finally { mutex.ReleaseMutex(); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or System.ComponentModel.Win32Exception)
        {
            DebugDiagnostics.Log($"IMAGE unavailable: {ex}");
            throw new ImagePreparationException("图片汉化准备失败。" + ex.Message, ex);
        }
    }

    private static List<UiPatch> LoadImageCache(string game, string reports, ImageInputs image, Action<string> progress,
        out bool pending, CancellationToken cancellation)
    {
        pending = false;
        cancellation.ThrowIfCancellationRequested();
        string cacheRoot = Path.Combine(reports, "images");
        var inputs = image.Files;
        string cache = Path.Combine(cacheRoot, image.Key);
        var ready = ReadImageCache(cache, game, inputs);
        if (ready == null)
        {
            DebugDiagnostics.Log("IMAGE cache miss; building from installed atlases");
            Directory.CreateDirectory(cacheRoot);
            RequireRegular(cacheRoot, FileAttributes.Directory);
            string staging = Path.Combine(cacheRoot, ".build-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            try
            {
                string worker = Path.Combine(staging, "DnfmImageBuilder.exe");
                using (var source = typeof(LocalizationJob).Assembly.GetManifestResourceStream("BundledImageBuilder"))
                using (var target = File.Create(worker)) source.CopyTo(target);
                if (Embedded("model.bin"))
                {
                    ExpandFiles(Path.Combine(staging, "ocr-models"), OcrFiles, cancellation);
                    image = image with
                    {
                        TranslationModel = ExpandFiles(Path.Combine(staging, "translation-model"), ModelFiles, cancellation)
                    };
                }
                // The executable and inputs are ephemeral. Verified output batches
                // must survive a child crash or the next launch of the assistant.
                string output = Path.Combine(cacheRoot, ".partial-" + image.Key);
                Directory.CreateDirectory(output);
                RequireRegular(output, FileAttributes.Directory);
                string ocrCache = Path.Combine(cacheRoot, "ocr-" + image.Revision + ".json");
                if (File.Exists(ocrCache)) RequireRegular(ocrCache, 0);
                var checkpoint = Path.ChangeExtension(ocrCache, ".progress.jsonl");
                if (File.Exists(checkpoint)) RequireRegular(checkpoint, 0);
                string manifestName = "activity-atlases.json";
                try
                {
                    RunRecoverableImageBuild(serial =>
                    {
                        if (serial) progress("已保留处理进度，正在逐批重试…");
                        RunImageBuilder(worker, game, output, image, ocrCache, progress, cancellation, serial);
                    }, () => CompletedInputs(output, inputs.Count), error =>
                    {
                        DebugDiagnostics.Log($"IMAGE interrupted: {error.Message}");
                        try
                        {
                            string reason = error.Message;
                            WriteAtomic(Path.Combine(output, "last-failure.txt"),
                                Encoding.UTF8.GetBytes(reason.Length > 8192 ? reason[^8192..] : reason));
                        }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                    }, cancellation);
                }
                catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception ||
                    LocalizationWorker.IsMemoryPressure(error))
                {
                    if (!File.Exists(Path.Combine(output, "partial-atlases.json"))) throw;
                    manifestName = "partial-atlases.json";
                    progress("已保留完成的界面和图片，剩余部分将在空闲时继续。");
                }
                cancellation.ThrowIfCancellationRequested();
                ready = ReadImageCache(output, game, inputs, manifestName) ??
                    throw new InvalidDataException("图片构建结果校验失败。");
                if (!inputs.SequenceEqual(ImageInputStamps(game, image.ExplicitNames)))
                    throw new IOException("原版图集在生成期间发生变化。");
                var manifest = JsonSerializer.Deserialize<ImageManifest>(
                    ReadRegularFile(Path.Combine(output, manifestName)), Json);
                if (manifestName != "activity-atlases.json" || manifest.Ocr is { Pending: > 0 })
                {
                    pending = true;
                    return ready;
                }
                if (Directory.Exists(cache))
                {
                    RequireRegular(cache, FileAttributes.Directory);
                    Directory.Move(cache, Path.Combine(staging, "invalid-cache"));
                }
                Directory.Move(output, cache);
                ready = ready.Select(patch => patch with
                {
                    Payload = patch.Payload with { CachedFile = Path.Combine(cache, patch.Resource.Name) }
                }).ToList();
            }
            finally
            {
                try { Directory.Delete(staging, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        else DebugDiagnostics.Log("IMAGE cache hit");
        return ready;
    }

    private static ExtraImageRules ReadExtraImageRules()
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "image-rules");
        if (!Directory.Exists(directory)) return null;
        try
        {
            RequireRegular(directory, FileAttributes.Directory);
            byte[] rules = ReadRegularFile(Path.Combine(directory, "activity-atlas-labels.json"));
            byte[] pixels = ReadRegularFile(Path.Combine(directory, "activity-atlas-pixels.json"));
            using var config = JsonDocument.Parse(rules);
            using var baseline = JsonDocument.Parse(pixels);
            string[] names = config.RootElement.EnumerateObject().Select(item => item.Name).ToArray();
            if (names.Any(name => !(IsAtlas(name) || IsImageCandidate(name)) || name != Path.GetFileName(name) ||
                !name.EndsWith(".npk", StringComparison.Ordinal) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                !baseline.RootElement.TryGetProperty(name, out var item) || item.ValueKind != JsonValueKind.Object))
                throw new InvalidDataException("图片规则缺少有效的图集名或像素基线。");
            return new(rules, pixels, names);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or InvalidOperationException)
        {
            DebugDiagnostics.Log($"IMAGE extra rules ignored: {ex}");
            return null;
        }
    }

    // The updater occasionally keeps the length and both user-visible times.
    // Cache by NTFS change time within this process, but key the prepared
    // result by bytes so restoring an original doesn't force a full rebuild.
    internal static string ImageContentId(string path)
    {
        string stamp = OriginalChangeStamp(path);
        if (stamp == null) return FileDigest(path);
        lock (ImageDigests)
            if (ImageDigests.TryGetValue(path, out var cached) && cached.Change == stamp)
                return cached.Digest;
        string digest = FileDigest(path);
        if (OriginalChangeStamp(path) != stamp)
            throw new IOException($"读取期间图片资源发生变化，请稍后再试。{Path.GetFileName(path)}");
        lock (ImageDigests)
        {
            if (ImageDigests.Count >= 16384) ImageDigests.Clear();
            ImageDigests[path] = (stamp, digest);
        }
        return digest;
    }

    private static SortedDictionary<string, string> ImageInputStamps(string game, HashSet<string> explicitNames)
    {
        string bundles = Path.Combine(game, "DNFM_Data", "StreamingAssets", "bundles");
        var inputs = new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (!Directory.Exists(bundles)) return inputs;
        RequireRegular(bundles, FileAttributes.Directory);
        foreach (var file in new DirectoryInfo(bundles).EnumerateFiles("*.npk"))
        {
            string name = file.Name;
            if ((file.Attributes & FileAttributes.ReparsePoint) != 0 ||
                (!explicitNames.Contains(name) && !IsImageCandidate(name) && !IsUiScene(name))) continue;
            inputs.Add(name, ImageContentId(file.FullName));
        }
        return inputs;
    }

    private static List<UiPatch> ReadImageCache(string directory, string game, SortedDictionary<string, string> inputs,
        string manifestName = "activity-atlases.json")
    {
        try
        {
            string path = Path.Combine(directory, manifestName);
            if (!File.Exists(path)) return null;
            RequireRegular(directory, FileAttributes.Directory);
            var manifest = JsonSerializer.Deserialize<ImageManifest>(ReadRegularFile(path), Json);
            if (manifest?.Patches == null || manifest.Skipped == null) return null;
            var result = manifest.Patches.AsParallel().AsOrdered().WithDegreeOfParallelism(6)
                .Select(pair => ReadPatch(pair.Key, pair.Value)).ToList();
            if (result.Contains(null)) return null;
            DebugDiagnostics.Log($"IMAGE verified {result.Count} atlas patches, {manifest.Skipped.Length} skipped entries");
            if (manifest.Ocr is { } ocr)
                DebugDiagnostics.Log($"IMAGE OCR localized={ocr.Sprites} review={ocr.Review} errors={ocr.Errors} pending={ocr.Pending} modelLabels={ocr.ModelLabels} failure={ocr.Failure}");
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }

        UiPatch ReadPatch(string name, ImageEntry entry)
        {
            if (!inputs.ContainsKey(name) || entry?.OriginalSha256 == null) return null;
            try
            {
                string path = UiPath(game, name);
                RequireRegular(Path.GetDirectoryName(path), FileAttributes.Directory);
                string before = FileDigest(path);
                if (!before.Equals(entry.OriginalSha256, StringComparison.OrdinalIgnoreCase)) return null;
                string translated = Path.Combine(directory, name);
                string after = FileDigest(translated);
                if (before == after || !after.Equals(entry.PatchedSha256, StringComparison.OrdinalIgnoreCase)) return null;
                return new(new(name, before, after), new(path, before, null, after, CachedFile: translated));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }
    }

    internal static string ImageProgress(string count, bool recognition)
    {
        string fallback = recognition ? "正在识别图片文字…" : "正在处理界面和图片…";
        if (string.IsNullOrEmpty(count) || count.Length > 32) return fallback;
        string[] fields = count.Split('/');
        if (fields.Length != (recognition ? 3 : 2) || fields.Any(n => !n.All(char.IsAsciiDigit)) ||
            !int.TryParse(fields[0], out int done) || !int.TryParse(fields[1], out int total) ||
            done < 0 || done > total || total < 1) return fallback;
        if (!recognition) return $"正在封包 {done}/{total}，进度已保存。";
        if (!int.TryParse(fields[2], out int cursor) || cursor < 0) return fallback;
        string detail = cursor > 0 && done < total ? $"，本包已检查 {cursor} 张" : "";
        return $"已检查图包 {done}/{total}{detail}。";
    }

    private static void RunImageBuilder(string worker, string game, string output, ImageInputs image,
        string ocrCache, Action<string> progress, CancellationToken cancellation, bool serial)
    {
        var inputs = image.Files.Keys;
        var extra = image.Extra;
        var terms = image.Terms;
        var start = new ProcessStartInfo(worker)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(worker)
        };
        string font = image.Font;
        if (font == null)
        {
            font = Path.Combine(start.WorkingDirectory, "ExpandedHud.ttf");
            using var source = typeof(LocalizationJob).Assembly.GetManifestResourceStream("ExpandedHudFont")
                ?? throw new IOException("无法读取内置中文字体。");
            using var destination = File.Create(font);
            source.CopyTo(destination);
        }
        foreach (string argument in new[] { game, output, "--font", font, "--desktop", "--resume-key", image.Key,
                     "--memory-sha256", ResourceHash("BundledTranslationMemory") })
            start.ArgumentList.Add(argument);
        if (serial) start.ArgumentList.Add("--serial");
        if (image.TranslationModel != null)
        {
            start.ArgumentList.Add("--translation-model");
            start.ArgumentList.Add(image.TranslationModel);
        }
        // New names in the current text table can disambiguate decorative
        // lettering. Keep only caption strings, never the whole script pack.
        string titles = Path.Combine(output, "activity-title-sources.json");
        if (image.PendingText != null && File.Exists(image.PendingText))
        {
            try
            {
                var missing = JsonSerializer.Deserialize<WindowsLocalizationPack.PendingTranslation[]>(
                    ReadRegularFile(image.PendingText), Json) ?? [];
                string[] captions = missing.Where(row => row.Key?.EndsWith("_title", StringComparison.OrdinalIgnoreCase) == true
                    && row.Source is { Length: >= 3 and <= 80 }).Select(row => row.Source).Distinct().ToArray();
                WriteAtomic(titles, JsonSerializer.SerializeToUtf8Bytes(captions, Json));
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                DebugDiagnostics.Log($"IMAGE title hints unavailable: {ex.Message}");
            }
        }
        if (File.Exists(titles))
        {
            RequireRegular(titles, 0);
            start.ArgumentList.Add("--title-sources");
            start.ArgumentList.Add(titles);
        }
        if (cancellation.CanBeCanceled) start.ArgumentList.Add("--finish-ocr");
        if (ocrCache != null)
        {
            start.ArgumentList.Add("--ocr-cache");
            start.ArgumentList.Add(ocrCache);
        }
        string inputList = Path.Combine(start.WorkingDirectory, "input-list.json");
        File.WriteAllBytes(inputList, JsonSerializer.SerializeToUtf8Bytes(inputs, Json));
        start.ArgumentList.Add("--input-list");
        start.ArgumentList.Add(inputList);
        string sceneBase = Path.Combine(start.WorkingDirectory, "base-scenes");
        using (var bundled = typeof(LocalizationJob).Assembly.GetManifestResourceStream("BundledUiPack"))
        using (var pack = bundled == null ? null : new ZipArchive(bundled, ZipArchiveMode.Read))
        {
            foreach (var scene in PreparedUi.Value.Where(item => IsUiScene(item.Name) && inputs.Contains(item.Name)))
            {
                if (FileDigest(UiPath(game, scene.Name)) != scene.Original) continue;
                var entry = pack?.GetEntry(scene.Name) ?? throw new InvalidDataException("缺少内置场景资源。");
                Directory.CreateDirectory(sceneBase);
                string staged = Path.Combine(sceneBase, scene.Name);
                using (var source = entry.Open())
                using (var target = File.Create(staged)) source.CopyTo(target);
                if (FileDigest(staged) != scene.Patched) throw new InvalidDataException("内置场景校验失败。");
            }
        }
        if (Directory.Exists(sceneBase))
        {
            start.ArgumentList.Add("--base-scenes");
            start.ArgumentList.Add(sceneBase);
        }
        if (terms != null)
        {
            string termsFile = Path.Combine(start.WorkingDirectory, "localization-terms.json");
            File.WriteAllBytes(termsFile, terms);
            start.ArgumentList.Add("--user-terms");
            start.ArgumentList.Add(termsFile);
        }
        if (extra != null)
        {
            string rules = Path.Combine(start.WorkingDirectory, "rules.json");
            string pixels = Path.Combine(start.WorkingDirectory, "pixels.json");
            File.WriteAllBytes(rules, extra.Rules);
            File.WriteAllBytes(pixels, extra.Pixels);
            foreach (string argument in new[] { "--extra-rules", rules, "--extra-baseline", pixels }) start.ArgumentList.Add(argument);
        }
        cancellation.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException("无法启动图片构建程序。");
        using var stop = cancellation.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        });
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        // A slow PC can take longer than five minutes overall. Time out only
        // if neither OCR nor rendering has made progress for five minutes.
        string ocrProgress = Path.ChangeExtension(ocrCache, ".progress.jsonl");
        string renderProgress = Path.Combine(output, "render-count.txt");
        string recognitionProgress = Path.Combine(output, "recognition-count.txt");
        var idle = Stopwatch.StartNew();
        long previous = 0;
        string lastMessage = null;
        while (!process.WaitForExit(500))
        {
            long lastScan = Math.Max(File.GetLastWriteTimeUtc(ocrProgress).Ticks,
                File.GetLastWriteTimeUtc(recognitionProgress).Ticks);
            long lastRender = File.GetLastWriteTimeUtc(renderProgress).Ticks;
            long stamp = Math.Max(lastScan, lastRender);
            if (stamp != previous)
            {
                previous = stamp;
                idle.Restart();
                bool scanning = lastScan >= lastRender;
                string message = ImageProgress(null, scanning);
                string counter = scanning ? recognitionProgress : renderProgress;
                try
                {
                    if (File.Exists(counter) && new FileInfo(counter).Length <= 32)
                        message = ImageProgress(Encoding.ASCII.GetString(ReadRegularFile(counter)), scanning);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                if (message != lastMessage) progress(lastMessage = message);
            }
            if (idle.Elapsed < TimeSpan.FromMinutes(5)) continue;
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
            throw new IOException("图片处理长时间没有进展，已保存已完成的批次。");
        }
        cancellation.ThrowIfCancellationRequested();
        if (process.ExitCode != 0)
            throw new IOException($"图片进程退出 ({process.ExitCode})：{stderr.GetAwaiter().GetResult()}");
        _ = stdout.GetAwaiter().GetResult();
    }
}
