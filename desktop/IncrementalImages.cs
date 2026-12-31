using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

internal static partial class LocalizationJob
{
    private const string RenderJournal = "render-progress.jsonl";
    private const string LatestRender = "render-latest.json";
    private sealed record RenderIndex(string Key, string JournalHash, Dictionary<string, string> Sources);

    internal static string ImageCacheKey(string revision, SortedDictionary<string, string> inputs) =>
        Digest(Encoding.UTF8.GetBytes(revision +
            string.Concat(inputs.Select(entry => entry.Key + "=" + entry.Value + "\n"))));

    // Only published caches reach here. Include unchanged, untranslated files:
    // an empty render result is reusable only for the exact same source bytes.
    internal static void RememberRenderInputs(string root, string revision, SortedDictionary<string, string> inputs)
    {
        try
        {
            string key = ImageCacheKey(revision, inputs);
            string journal = Path.Combine(root, key, RenderJournal);
            if (!File.Exists(journal)) return;
            var index = new RenderIndex(key, FileDigest(journal), new(inputs, StringComparer.Ordinal));
            WriteAtomic(Path.Combine(root, LatestRender), JsonSerializer.SerializeToUtf8Bytes(index, Json));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            DebugDiagnostics.Log($"IMAGE optional reuse index unavailable: {e.Message}");
        }
    }

    // Never traverse partial builds, session backups, links or user files.
    // Retire a published batch only after the new launch plan is committed.
    internal static void RetireImageCaches(string root, string current)
    {
        try
        {
            RequireRegular(root, FileAttributes.Directory);
            if (!File.Exists(Path.Combine(root, current, "activity-atlases.json"))) return;
            foreach (var dir in new DirectoryInfo(root).EnumerateDirectories())
            {
                if (dir.Name.Equals(current, StringComparison.OrdinalIgnoreCase) ||
                    dir.Name.Length != 64 || !dir.Name.All(char.IsAsciiHexDigit) ||
                    dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                string manifest = Path.Combine(dir.FullName, "activity-atlases.json");
                if (!File.Exists(manifest)) continue;
                try
                {
                    var previous = JsonSerializer.Deserialize<ImageManifest>(ReadRegularFile(manifest), Json);
                    if (previous?.Patches == null || previous.Batches?.Completed is not > 0 ||
                        !previous.IsComplete(previous.Batches.Completed.Value)) continue;
                    var files = dir.GetFiles();
                    if (dir.EnumerateDirectories().Any() || files.Any(f =>
                        f.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                        !(f.Name is "activity-atlases.json" or "activity-title-sources.json" or "partial-atlases.json"
                            or "render-count.txt" or "recognition-count.txt" or "last-failure.txt" or RenderJournal ||
                            f.Name.EndsWith(".npk", StringComparison.Ordinal) && previous.Patches.ContainsKey(f.Name))))
                        continue;
                    foreach (var file in files)
                        if (file.Name != "activity-atlases.json") file.Delete();
                    File.Delete(manifest);
                    dir.Delete();
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
                {
                    DebugDiagnostics.Log($"IMAGE old cache retained: {e.Message}");
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            DebugDiagnostics.Log($"IMAGE cache cleanup deferred: {e.Message}");
        }
    }

    // Only link immutable cache files. Game files, launch Temps and backups
    // always stay independent. The renderer publishes via atomic replacement.
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool CreateHardLink(string newPath, string existingPath, IntPtr security);

    internal static int SeedRenderProgress(string root, string revision, SortedDictionary<string, string> inputs,
        CancellationToken cancellation)
    {
        string key = ImageCacheKey(revision, inputs);
        string output = Path.Combine(root, ".partial-" + key);
        string journal = Path.Combine(output, RenderJournal);
        string indexPath = Path.Combine(root, LatestRender);
        // A real interrupted run is always more recent than the seed.
        if (Path.Exists(journal) || !File.Exists(indexPath)) return 0;
        try
        {
            var index = JsonSerializer.Deserialize<RenderIndex>(ReadRegularFile(indexPath), Json);
            if (index?.Sources == null ||
                index.Key != ImageCacheKey(revision, new(index.Sources, StringComparer.Ordinal))) return 0;
            string source = Path.Combine(root, index.Key);
            RequireRegular(source, FileAttributes.Directory);
            RequireRegular(output, FileAttributes.Directory);
            var data = ReadRegularFile(Path.Combine(source, RenderJournal));
            if (Digest(data) != index.JournalHash) return 0;
            var manifest = JsonSerializer.Deserialize<ImageManifest>(
                ReadRegularFile(Path.Combine(source, "activity-atlases.json")), Json);
            if (manifest?.IsComplete(index.Sources.Count) != true) return 0;
            var rows = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            using var reader = new StringReader(Encoding.UTF8.GetString(data));
            while (reader.ReadLine() is { } line)
            {
                cancellation.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(line)) continue;
                using var batch = JsonDocument.Parse(line);
                if (batch.RootElement.GetProperty("key").GetString() != index.Key) continue;
                foreach (var row in batch.RootElement.GetProperty("items").EnumerateArray())
                {
                    string name = row[0].GetString();
                    if (name == null || name != Path.GetFileName(name) || !inputs.TryGetValue(name, out string hash) ||
                        !index.Sources.TryGetValue(name, out string before) || before != hash) continue;
                    // Retries append to the same journal. Only the last row wins.
                    rows[name] = row.Clone();
                }
            }

            var accepted = new List<JsonElement>();
            foreach (var (name, row) in rows)
            {
                cancellation.ThrowIfCancellationRequested();
                bool scene = row[2].GetBoolean();
                var result = row[3];
                if (scene != IsUiScene(name) || (scene ? result[4].ValueKind != JsonValueKind.Null :
                    result[1].GetArrayLength() != 0)) continue;
                var patch = result[scene ? 1 : 0].Deserialize<ImageEntry>(Json);
                if (patch != manifest.Patches.GetValueOrDefault(name)) continue;
                if (patch != null)
                {
                    if (!inputs[name].Equals(patch.OriginalSha256, StringComparison.OrdinalIgnoreCase)) continue;
                    string from = Path.Combine(source, name), to = Path.Combine(output, name);
                    try
                    {
                        RequireRegular(from, 0);
                        if (!CreateHardLink(to, from, IntPtr.Zero)) File.Copy(from, to);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
                }
                // Preserve row[1]. desktop_batches._resume recomputes the OCR
                // recipe hash and verifies BOTH files before skipping the job.
                accepted.Add(row);
            }
            if (accepted.Count > 0)
                WriteAtomic(journal, JsonSerializer.SerializeToUtf8Bytes(new { key, items = accepted }));
            DebugDiagnostics.Log($"IMAGE incremental candidates={accepted.Count}/{inputs.Count}");
            return accepted.Count;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or
            InvalidOperationException or KeyNotFoundException or IndexOutOfRangeException or ArgumentException)
        {
            DebugDiagnostics.Log($"IMAGE previous render unavailable: {e.Message}");
            return 0;
        }
    }
}
