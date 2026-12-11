using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

internal static partial class LocalizationJob
{
    private sealed record ImageManifest(Dictionary<string, ImageEntry> Patches, string[] Skipped, OcrStatus Ocr);
    private sealed record OcrStatus(int Sprites, int Review, int Errors, int Pending, string Failure);
    private sealed record ImageEntry(string OriginalSha256, string PatchedSha256);
    private sealed record ExtraImageRules(byte[] Rules, byte[] Pixels, string[] Names);
    private sealed record ImageInputs(string Key, string Revision, string Font, ExtraImageRules Extra,
        byte[] Terms, HashSet<string> ExplicitNames, SortedDictionary<string, string> Files);
    internal sealed class ImagePreparationException(string message, Exception inner) : IOException(message, inner);
    private static bool IsUiScene(string name) => name.StartsWith("ui_prefab_messagebox", StringComparison.Ordinal) ||
        name.StartsWith("ui_scene_", StringComparison.Ordinal) &&
        !name.EndsWith(".unity.npk", StringComparison.Ordinal) &&
        (name.EndsWith("_uisublayer.npk", StringComparison.Ordinal) ||
         name.Contains("_uisublayer_", StringComparison.Ordinal) ||
         name.EndsWith("window.npk", StringComparison.Ordinal) || name.Contains("popup", StringComparison.Ordinal));

    private static readonly Dictionary<UiResource, string> NoImagePatches = new();
    private static readonly Lazy<string> ImageBuilderHash = new(() =>
    {
        using var stream = typeof(LocalizationJob).Assembly.GetManifestResourceStream("BundledImageBuilder");
        return stream == null ? null : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
    });

    private static ImageInputs GetImageInputs(string game)
    {
        string workerHash = ImageBuilderHash.Value;
        if (workerHash == null) return null;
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
        if (!File.Exists(font)) throw new IOException("缺少用于重绘图片文字的微软雅黑粗体。");
        string revision = extra == null ? "" : Digest(extra.Rules) + Digest(extra.Pixels);
        if (terms != null) revision += Digest(terms);
        string scanVersion = Digest(Encoding.UTF8.GetBytes(workerHash + FileDigest(font) + revision +
            ResourceHash("BundledTranslationMemory") + ResourceHash("BundledUiPack") + ResourceHash("InstallCatalog")));
        string key = Digest(Encoding.UTF8.GetBytes(scanVersion +
            string.Concat(inputs.Select(entry => entry.Key + "=" + entry.Value + "\n"))));
        return new(key, scanVersion, font, extra, terms, explicitNames, inputs);
    }

    private static Dictionary<UiResource, string> GetImagePatches(string game, string reports, ImageInputs image)
    {
        if (image == null) return NoImagePatches;
        try
        {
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
                    string output = Path.Combine(staging, "result");
                    string ocrCache = Path.Combine(cacheRoot, "ocr-" + image.Revision + ".json");
                    if (File.Exists(ocrCache)) RequireRegular(ocrCache, 0);
                    RunImageBuilder(worker, game, output, image.Font, image.Extra, image.Terms, inputs.Keys, ocrCache);
                    ready = ReadImageCache(output, game, inputs, finalDirectory: cache) ??
                        throw new InvalidDataException("图片构建结果校验失败。");
                    if (!inputs.SequenceEqual(ImageInputStamps(game, image.ExplicitNames)))
                        throw new IOException("原版图集在生成期间发生变化。");
                    if (Directory.Exists(cache))
                    {
                        RequireRegular(cache, FileAttributes.Directory);
                        Directory.Move(cache, Path.Combine(staging, "invalid-cache"));
                    }
                    Directory.Move(output, cache);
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or System.ComponentModel.Win32Exception)
        {
            DebugDiagnostics.Log($"IMAGE unavailable: {ex}");
            throw new ImagePreparationException("图片汉化准备失败。" + ex.Message, ex);
        }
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
            if (names.Any(name => !(IsAtlas(name) || name.StartsWith("ui_rawimage_", StringComparison.Ordinal)) || name != Path.GetFileName(name) ||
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
                (!explicitNames.Contains(name) && !name.StartsWith("ui_atlas_", StringComparison.Ordinal) &&
                    !name.StartsWith("sprite_ui_", StringComparison.Ordinal) &&
                    !name.StartsWith("ui_rawimage_", StringComparison.Ordinal) && !IsUiScene(name))) continue;
            inputs.Add(name, BuildStamp(file.FullName));
        }
        return inputs;
    }

    private static Dictionary<UiResource, string> ReadImageCache(string directory, string game, SortedDictionary<string, string> inputs,
        string finalDirectory = null)
    {
        try
        {
            var path = Path.Combine(directory, "activity-atlases.json");
            if (!File.Exists(path)) return null;
            RequireRegular(directory, FileAttributes.Directory);
            var manifest = JsonSerializer.Deserialize<ImageManifest>(ReadRegularFile(path), Json);
            if (manifest?.Patches == null || manifest.Skipped == null) return null;
            var result = new Dictionary<UiResource, string>();
            foreach (var (name, entry) in manifest.Patches)
            {
                if (inputs.ContainsKey(name) && entry?.OriginalSha256 != null)
                {
                    try
                    {
                        string original = FileDigest(UiPath(game, name));
                        if (original.Equals(entry.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                        {
                            string patched = FileDigest(Path.Combine(directory, name));
                            if (patched != original && patched.Equals(entry.PatchedSha256, StringComparison.OrdinalIgnoreCase))
                            {
                                result.Add(new(name, original, patched), Path.Combine(finalDirectory ?? directory, name));
                                continue;
                            }
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        DebugDiagnostics.Log($"IMAGE skipped {name}: {ex.Message}");
                    }
                }
                return null;
            }
            DebugDiagnostics.Log($"IMAGE verified {result.Count} atlas patches, {manifest.Skipped.Length} skipped entries");
            if (manifest.Ocr is { } ocr)
                DebugDiagnostics.Log($"IMAGE OCR localized={ocr.Sprites} review={ocr.Review} errors={ocr.Errors} pending={ocr.Pending} failure={ocr.Failure}");
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private static void RunImageBuilder(string worker, string game, string output, string font, ExtraImageRules extra,
        byte[] terms, IEnumerable<string> inputs, string ocrCache)
    {
        var start = new ProcessStartInfo(worker)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(worker)
        };
        foreach (string argument in new[] { game, output, "--font", font, "--desktop" })
            start.ArgumentList.Add(argument);
        if (ocrCache != null)
        {
            start.ArgumentList.Add("--ocr-cache");
            start.ArgumentList.Add(ocrCache);
        }
        using (var source = typeof(LocalizationJob).Assembly.GetManifestResourceStream("BundledTranslationMemory"))
        {
            if (source != null)
            {
                string memory = Path.Combine(start.WorkingDirectory, "translation-memory.json");
                using (var target = File.Create(memory)) source.CopyTo(target);
                start.ArgumentList.Add("--translation-memory");
                start.ArgumentList.Add(memory);
            }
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
        using var process = Process.Start(start) ?? throw new IOException("无法启动图片构建程序。");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(300_000))
        {
            process.Kill(entireProcessTree: true);
            throw new IOException("图片构建超时。");
        }
        if (process.ExitCode != 0)
            throw new IOException($"图片构建失败：{stderr.GetAwaiter().GetResult()}");
        _ = stdout.GetAwaiter().GetResult();
    }
}
