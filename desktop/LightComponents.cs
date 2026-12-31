using System.Formats.Tar;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

internal static partial class LocalizationJob
{
    private static bool IsLight => ResourceHash("ComponentLock") != "-";
    private static string DistributionDirectory => IsLight
        ? Environment.GetEnvironmentVariable("DNFM_DISTRIBUTION") ?? AppContext.BaseDirectory
        : AppContext.BaseDirectory;

    internal sealed record Component(string Name, string Url, string Sha256, long Size);
    private static Component[] Components()
    {
        using var stream = typeof(LocalizationJob).Assembly.GetManifestResourceStream("ComponentLock");
        return JsonSerializer.Deserialize<Component[]>(stream, Json);
    }

    // Only a cache miss in the preparation worker (or an explicit export) reaches here.
    // Keep the original archives. Extract executable code from verified bytes into a
    // fresh private staging area, never import from a user's Python installation.
    private static string PrepareLightWorker(string staging, Action<string> progress, CancellationToken token)
    {
        var packages = Components().Where(x => x.Name.EndsWith(".zip") || x.Name.EndsWith(".whl")
            || x.Name.EndsWith(".tar.gz")).ToArray();
        string python = Path.Combine(staging, "python");
        string site = Path.Combine(python, "Lib", "site-packages");
        using var client = NewClient();
        int ready = 0;
        Parallel.ForEachAsync(packages, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = token },
            async (item, ct) =>
            {
                using var file = await OpenComponent(client, item, null, ct);
                if (item.Name.EndsWith(".tar.gz"))
                {
                    // tpk-ar is pure Python and ships only an sdist. Never run setup.py.
                    using var gzip = new GZipStream(file, CompressionMode.Decompress);
                    using var tar = new TarReader(gzip);
                    string module = Path.Combine(site, "tpk_ar");
                    Directory.CreateDirectory(module);
                    while (tar.GetNextEntry() is { } entry)
                        if (entry.EntryType == TarEntryType.RegularFile &&
                            entry.Name.StartsWith("tpk_ar-0.2.4/tpk_ar/", StringComparison.Ordinal) &&
                            entry.Name.EndsWith(".py", StringComparison.Ordinal))
                            entry.ExtractToFile(Path.Combine(module, Path.GetFileName(entry.Name)), false);
                }
                else
                {
                    using var archive = new ZipArchive(file);
                    archive.ExtractToDirectory(item.Name.EndsWith(".zip") ? python : site);
                }
                lock (packages) progress($"正在准备图片处理组件 {++ready}/{packages.Length}…");
            }).GetAwaiter().GetResult();
        File.WriteAllText(Path.Combine(python, "python312._pth"),
            "python312.zip\n.\nLib\\site-packages\n..\\tools\n");
        using var source = typeof(LocalizationJob).Assembly.GetManifestResourceStream("BundledImageBuilder");
        using var worker = new ZipArchive(source);
        worker.ExtractToDirectory(Path.Combine(staging, "tools"));
        return Path.Combine(python, "python.exe");
    }

    private static HttpClient NewClient() => new() { Timeout = TimeSpan.FromSeconds(60) };

    private static Stream OpenModel(string name, Action<string> progress, CancellationToken token)
    {
        using var client = NewClient();
        return OpenComponent(client, Components().Single(x => x.Name == name), progress, token)
            .GetAwaiter().GetResult();
    }

    internal static async Task<FileStream> OpenComponent(HttpClient client, Component item,
        Action<string> progress, CancellationToken token, string cacheRoot = null)
    {
        var root = Directory.CreateDirectory(cacheRoot ?? Path.Combine(AppData, "components")).FullName;
        RequireRegular(root, FileAttributes.Directory);
        string path = Path.Combine(root, item.Sha256);
        async Task<FileStream> Verified(string file)
        {
            RequireRegular(file, 0);
            var input = File.OpenRead(file);
            try
            {
                if (input.Length == item.Size &&
                    Convert.ToHexString(await SHA256.HashDataAsync(input, token).ConfigureAwait(false))
                        .Equals(item.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    input.Position = 0;
                    return input;
                }
            }
            catch { input.Dispose(); throw; }
            input.Dispose();
            return null;
        }

        if (File.Exists(path) && await Verified(path).ConfigureAwait(false) is { } cached) return cached;
        string temp = path + ".part";
        try
        {
            if (File.Exists(temp)) RequireRegular(temp, 0);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            var ct = timeout.Token;
            using (var output = File.Open(temp, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
            {
                long offset = output.Length < item.Size ? output.Length : 0;
                using var request = new HttpRequestMessage(HttpMethod.Get, item.Url);
                if (offset > 0) request.Headers.Range = new(offset, null);
                progress?.Invoke($"正在下载 {item.Name}…");
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                    .ConfigureAwait(false);
                if (response.StatusCode == System.Net.HttpStatusCode.RequestedRangeNotSatisfiable)
                    output.SetLength(0);
                response.EnsureSuccessStatusCode();
                if (response.StatusCode != System.Net.HttpStatusCode.PartialContent) offset = 0;
                output.SetLength(offset);
                output.Position = offset;
                using var data = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                byte[] buffer = new byte[131072];
                long next = offset;
                while (true)
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(60));
                    int n = await data.ReadAsync(buffer, ct).ConfigureAwait(false);
                    if (n == 0) break;
                    if (output.Position + n > item.Size)
                    {
                        output.SetLength(0);
                        throw new InvalidDataException("组件大小异常。");
                    }
                    await output.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                    if (output.Position >= next)
                    {
                        progress?.Invoke($"正在下载 {item.Name} · {output.Position * 100 / item.Size}%");
                        next = output.Position + 4 * 1024 * 1024;
                    }
                }
            }
            using (var check = await Verified(temp).ConfigureAwait(false))
            {
                if (check == null)
                {
                    File.Delete(temp);
                    throw new InvalidDataException("组件校验失败。");
                }
            }
            File.Move(temp, path, true);
            return File.OpenRead(path);
        }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is HttpRequestException or IOException or OperationCanceledException or InvalidDataException)
        {
            throw new IOException($"组件下载或校验失败：{item.Name}", ex);
        }
    }
}
