using System.Diagnostics;
using System.Text;
using System.Text.Json;

internal static partial class LocalizationJob
{
    private sealed record ImageBuild(string Game, string Key, Dictionary<UiResource, byte[]> Patches);
    private sealed record ImageManifest(Dictionary<string, ImageEntry> Patches, string[] Skipped);
    private sealed record ImageEntry(string OriginalSha256, string PatchedSha256);
    private sealed record ExtraImageRules(byte[] Rules, byte[] Pixels, string[] Names);

    private static readonly Dictionary<UiResource, byte[]> NoImagePatches = new();
    private static ImageBuild preparedImages;
    private static readonly Lazy<string> ImageBuilderHash = new(() =>
    {
        using var stream = typeof(LocalizationJob).Assembly.GetManifestResourceStream("BundledImageBuilder");
        return stream == null ? null : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
    });

    private static Dictionary<UiResource, byte[]> GetImagePatches(string game, string reports, bool preparedOnly, Action<string> progress)
    {
        var previous = Volatile.Read(ref preparedImages);
        bool sameGame = previous != null && StringComparer.OrdinalIgnoreCase.Equals(previous.Game, game);
        if (preparedOnly) return sameGame ? previous.Patches : NoImagePatches;
        try
        {
            string workerHash = ImageBuilderHash.Value;
            if (workerHash == null) return NoImagePatches;
            using var catalogStream = typeof(LocalizationJob).Assembly.GetManifestResourceStream("InstallCatalog");
            using var catalog = JsonDocument.Parse(catalogStream);
            var extra = ReadExtraImageRules();
            var explicitNames = catalog.RootElement.EnumerateArray()
                .Select(entry => entry.GetProperty("Name").GetString())
                .Where(IsAtlas).Concat(extra?.Names ?? []).ToHashSet(StringComparer.Ordinal);
            var inputs = ImageInputStamps(game, explicitNames);
            if (inputs.Count == 0) return NoImagePatches;
            string font = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "msyhbd.ttc");
            if (!File.Exists(font)) throw new IOException("缺少用于重绘图片文字的微软雅黑粗体。");
            string revision = extra == null ? "" : Digest(extra.Rules) + Digest(extra.Pixels);
            string key = Digest(Encoding.UTF8.GetBytes(workerHash + FileDigest(font) + revision +
                string.Concat(inputs.Select(entry => entry.Key + "=" + entry.Value + "\n"))));
            if (sameGame && previous.Key == key) return previous.Patches;
            string cacheRoot = Path.Combine(reports, "images");
            string cache = Path.Combine(cacheRoot, key);
            var ready = ReadImageCache(cache, game, inputs);
            if (ready == null)
            {
                progress("正在根据本机图集生成图片汉化…");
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
                    RunImageBuilder(worker, game, output, font, extra, inputs.Keys);
                    ready = ReadImageCache(output, game, inputs) ?? throw new InvalidDataException("图片构建结果校验失败。");
                    if (!inputs.SequenceEqual(ImageInputStamps(game, explicitNames)))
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
            Volatile.Write(ref preparedImages, new(game, key, ready));
            return ready;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception)
        {
            DebugDiagnostics.Log($"IMAGE unavailable: {ex}");
            return NoImagePatches;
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
            if (names.Any(name => !IsAtlas(name) || name != Path.GetFileName(name) ||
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
                    !name.StartsWith("sprite_ui_", StringComparison.Ordinal))) continue;
            inputs.Add(name, BuildStamp(file.FullName));
        }
        return inputs;
    }

    private static Dictionary<UiResource, byte[]> ReadImageCache(string directory, string game, SortedDictionary<string, string> inputs)
    {
        try
        {
            var path = Path.Combine(directory, "activity-atlases.json");
            if (!File.Exists(path)) return null;
            RequireRegular(directory, FileAttributes.Directory);
            var manifest = JsonSerializer.Deserialize<ImageManifest>(ReadRegularFile(path), Json);
            if (manifest?.Patches == null || manifest.Skipped == null) return null;
            var result = new Dictionary<UiResource, byte[]>();
            foreach (var (name, entry) in manifest.Patches)
            {
                if (!inputs.ContainsKey(name) || entry?.OriginalSha256 == null) return null;
                string original = FileDigest(UiPath(game, name));
                if (!original.Equals(entry.OriginalSha256, StringComparison.OrdinalIgnoreCase)) return null;
                byte[] data = ReadRegularFile(Path.Combine(directory, name));
                string patched = Digest(data);
                if (patched == original || !patched.Equals(entry.PatchedSha256, StringComparison.OrdinalIgnoreCase)) return null;
                result.Add(new(name, original, patched), data);
            }
            DebugDiagnostics.Log($"IMAGE verified {result.Count} atlas patches, {manifest.Skipped.Length} skipped entries");
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private static void RunImageBuilder(string worker, string game, string output, string font, ExtraImageRules extra,
        IEnumerable<string> inputs)
    {
        var start = new ProcessStartInfo(worker)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(worker)
        };
        foreach (string argument in new[] { game, output, "--font", font, "--desktop" }) start.ArgumentList.Add(argument);
        string inputList = Path.Combine(start.WorkingDirectory, "input-list.json");
        File.WriteAllBytes(inputList, JsonSerializer.SerializeToUtf8Bytes(inputs, Json));
        start.ArgumentList.Add("--input-list");
        start.ArgumentList.Add(inputList);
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
        if (!process.WaitForExit(120_000))
        {
            process.Kill(entireProcessTree: true);
            throw new IOException("图片构建超时。");
        }
        if (process.ExitCode != 0)
            throw new IOException($"图片构建失败：{stderr.GetAwaiter().GetResult()}");
        _ = stdout.GetAwaiter().GetResult();
    }
}
