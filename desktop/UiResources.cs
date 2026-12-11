using System.IO.Compression;
using System.Text.Json;

internal static partial class LocalizationJob
{
    private const string EquipmentName = "resources.assets";
    private sealed record UiResource(string Name, string Original, string Patched);
    private sealed record UiPatch(UiResource Resource, Payload Payload, byte[] Original);
    private static readonly Lazy<List<UiResource>> PreparedUi = new(ReadBundledUiCatalog);

    private static bool IsAtlas(string name) => name.StartsWith("ui_atlas_", StringComparison.Ordinal) ||
        name.StartsWith("sprite_item_", StringComparison.Ordinal) || name.StartsWith("sprite_ui_", StringComparison.Ordinal);

    private static string UiPath(string game, string name)
    {
        if (name == EquipmentName) return Path.Combine(game, "DNFM_Data", EquipmentName);
        if (!name.EndsWith(".npk", StringComparison.OrdinalIgnoreCase) ||
            name != Path.GetFileName(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidDataException($"无效的界面资源文件名：{name}");
        return Path.Combine(game, "DNFM_Data", "StreamingAssets", "bundles", name);
    }

    private static List<UiResource> ReadBundledUiCatalog()
    {
        if (typeof(LocalizationJob).Assembly.GetManifestResourceInfo("BundledUiPack") == null) return [];
        using var catalogStream = typeof(LocalizationJob).Assembly.GetManifestResourceStream("InstallCatalog");
        using var catalog = JsonDocument.Parse(catalogStream);
        var result = new List<UiResource>();
        foreach (var entry in catalog.RootElement.EnumerateArray())
        {
            var name = entry.GetProperty("Name").GetString();
            if (name != EquipmentName && (!name.EndsWith(".npk", StringComparison.OrdinalIgnoreCase) || IsAtlas(name))) continue;
            result.Add(new UiResource(name, entry.GetProperty("Original").GetString().ToUpperInvariant(),
                entry.GetProperty("Patched").GetString().ToUpperInvariant()));
        }
        DebugDiagnostics.Log($"PREP verified bundled UI resources: {result.Count}");
        return result;
    }

    private static bool HasTranslatedFontForBuild(string game)
    {
        var font = PreparedUi.Value.Find(resource => resource.Name == EquipmentName);
        if (font == null) return false;
        string path = UiPath(game, EquipmentName);
        if (!File.Exists(path)) return false;
        RequireRegular(Path.GetDirectoryName(path), FileAttributes.Directory);
        string hash = FileDigest(path);
        return hash == font.Original || hash == font.Patched;
    }

    private static bool UsesTranslatedFont(List<UiPatch> patches, string installedHash) =>
        installedHash != null || patches.Any(item => item.Resource.Name == EquipmentName);

    private static List<UiPatch> ReadUiPatches(string game, IReadOnlyDictionary<UiResource, string> images, out string installedFontHash)
    {
        installedFontHash = null;
        var result = new List<UiPatch>();
        using var zipStream = typeof(LocalizationJob).Assembly.GetManifestResourceStream("BundledUiPack");
        using var zip = zipStream == null ? null : new ZipArchive(zipStream, ZipArchiveMode.Read);
        var generatedNames = images.Keys.Select(resource => resource.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var resource in PreparedUi.Value.Where(resource => !generatedNames.Contains(resource.Name)).Concat(images.Keys))
        {
            string name = resource.Name;
            string path = UiPath(game, name);
            if (!File.Exists(path)) continue;
            RequireRegular(Path.GetDirectoryName(path), FileAttributes.Directory);
            byte[] original = ReadRegularFile(path);
            string hash = Digest(original);
            if (hash != resource.Original)
            {
                if (images.ContainsKey(resource))
                    throw new ImagePreparationException($"图片汉化准备失败。原版资源在准备期间发生变化：{name}", null);
                if (name == EquipmentName && hash == resource.Patched) installedFontHash = hash;
                else DebugDiagnostics.Log($"UI skipped: {name} differs from the supported original");
                continue;
            }
            byte[] translated;
            bool generated = images.TryGetValue(resource, out var cachedPath);
            if (generated)
            {
                try { translated = ReadRegularFile(cachedPath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new ImagePreparationException($"图片汉化准备失败。无法读取已处理的图片：{name}", ex);
                }
            }
            else
            {
                var entry = zip?.GetEntry(name) ?? throw new InvalidDataException($"缺少内置界面资源：{name}");
                using var patch = entry.Open();
                translated = new byte[checked((int)entry.Length)];
                patch.ReadExactly(translated);
            }
            if (Digest(translated) != resource.Patched)
            {
                if (!generated) throw new InvalidDataException($"界面资源校验失败：{name}");
                throw new ImagePreparationException($"图片汉化准备失败。已处理的图片校验失败：{name}", null);
            }
            result.Add(new(resource, new(path, resource.Original, translated, resource.Patched), original));
        }
        DebugDiagnostics.Log($"UI compatible resources: {result.Count}");
        return result;
    }
}
