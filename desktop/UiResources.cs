using System.IO.Compression;
using System.Text.Json;

internal static partial class LocalizationJob
{
    private const string EquipmentName = "resources.assets";
    private sealed record UiResource(string Name, string Original, string Patched);
    private sealed record UiPatch(UiResource Resource, Payload Payload, byte[] Original);
    private static readonly Lazy<Dictionary<UiResource, byte[]>> PreparedUi = new(ReadBundledUi);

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

    private static Dictionary<UiResource, byte[]> ReadBundledUi()
    {
        using var stream = typeof(LocalizationJob).Assembly.GetManifestResourceStream("BundledUiPack");
        if (stream == null) return [];
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        using var catalogStream = typeof(LocalizationJob).Assembly.GetManifestResourceStream("InstallCatalog");
        using var catalog = JsonDocument.Parse(catalogStream);
        var result = new Dictionary<UiResource, byte[]>();
        foreach (var entry in catalog.RootElement.EnumerateArray())
        {
            var name = entry.GetProperty("Name").GetString();
            if (name != EquipmentName && (!name.EndsWith(".npk", StringComparison.OrdinalIgnoreCase) || IsAtlas(name))) continue;
            var resource = new UiResource(name, entry.GetProperty("Original").GetString().ToUpperInvariant(),
                entry.GetProperty("Patched").GetString().ToUpperInvariant());
            var patchEntry = zip.GetEntry(name) ?? throw new InvalidDataException($"缺少内置界面资源：{name}");
            using var patch = patchEntry.Open();
            using var bytes = new MemoryStream();
            patch.CopyTo(bytes);
            byte[] translated = bytes.ToArray();
            if (Digest(translated) != resource.Patched) throw new InvalidDataException($"内置界面资源校验失败：{name}");
            result.Add(resource, translated);
        }
        DebugDiagnostics.Log($"PREP verified bundled UI resources: {result.Count}");
        return result;
    }

    private static List<UiPatch> ReadUiPatches(string game, IReadOnlyDictionary<UiResource, byte[]> images, out string installedFontHash)
    {
        installedFontHash = null;
        var result = new List<UiPatch>();
        foreach (var (resource, translated) in PreparedUi.Value.Concat(images))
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
            result.Add(new(resource, new(path, resource.Original, translated, resource.Patched), original));
        }
        DebugDiagnostics.Log($"UI compatible resources: {result.Count}");
        return result;
    }
}
