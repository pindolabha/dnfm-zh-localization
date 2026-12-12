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

    private static List<UiPatch> ReadUiPatches(string game, List<UiPatch> images, out string installedFontHash)
    {
        installedFontHash = null;
        var result = new List<UiPatch>();
        using var zipStream = typeof(LocalizationJob).Assembly.GetManifestResourceStream("BundledUiPack");
        using var zip = zipStream == null ? null : new ZipArchive(zipStream, ZipArchiveMode.Read);
        var generatedNames = images.Select(patch => patch.Resource.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var resource in PreparedUi.Value.Where(resource => !generatedNames.Contains(resource.Name)))
        {
            string name = resource.Name;
            string path = UiPath(game, name);
            if (!File.Exists(path)) continue;
            RequireRegular(Path.GetDirectoryName(path), FileAttributes.Directory);
            byte[] original = ReadRegularFile(path);
            string hash = Digest(original);
            if (hash != resource.Original)
            {
                if (name == EquipmentName && hash == resource.Patched) installedFontHash = hash;
                else DebugDiagnostics.Log($"UI skipped: {name} differs from the supported original");
                continue;
            }
            var entry = zip?.GetEntry(name) ?? throw new InvalidDataException($"缺少内置界面资源：{name}");
            using var patch = entry.Open();
            byte[] translated = new byte[checked((int)entry.Length)];
            patch.ReadExactly(translated);
            if (Digest(translated) != resource.Patched) throw new InvalidDataException($"界面资源校验失败：{name}");
            result.Add(new(resource, new(path, resource.Original, translated, resource.Patched), original));
        }
        result.AddRange(images);
        DebugDiagnostics.Log($"UI compatible resources: {result.Count}");
        return result;
    }
}
