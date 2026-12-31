using System.Net;
using System.Security.Cryptography;

internal static class ComponentTests
{
    private sealed class Source(byte[] data) : HttpMessageHandler
    {
        public int Calls;
        public long? Offset;
        public bool Corrupt;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            Offset = request.Headers.Range?.Ranges.Single().From;
            var body = data[(int)(Offset ?? 0)..];
            if (Corrupt) body[0] ^= 1;
            return Task.FromResult(new HttpResponseMessage(Offset == null ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
                { Content = new ByteArrayContent(body) });
        }
    }

    internal static async Task Check(string root)
    {
        byte[] data = "example dependency"u8.ToArray();
        string id = Convert.ToHexString(SHA256.HashData(data));
        var item = new LocalizationJob.Component("test", "https://example.invalid/test", id, data.Length);
        var source = new Source(data);
        using var client = new HttpClient(source);
        Directory.CreateDirectory(root);
        string file = Path.Combine(root, id);
        async Task Read()
        {
            using var stream = await LocalizationJob.OpenComponent(client, item, null, default, root);
            if (!SHA256.HashData(stream).SequenceEqual(SHA256.HashData(data))) throw new Exception("Bad component");
        }
        File.WriteAllBytes(file + ".part", data[..4]);
        await Read();
        if (source.Offset != 4 || File.Exists(file + ".part")) throw new Exception("Resume failed");
        await Read();
        if (source.Calls != 1) throw new Exception("Warm cache used the network");
        File.WriteAllBytes(file, new byte[data.Length]);
        source.Corrupt = true;
        try { await Read(); throw new Exception("Corruption undetected"); }
        catch (IOException ex) when (ex.InnerException is InvalidDataException) { }
        source.Corrupt = false;
        await Read();
        if (source.Calls != 3 || source.Offset != null) throw new Exception("Invalid archive reused");
        Console.WriteLine("Passed: component resume, offline reuse, corruption rejection and repair.");
    }
}
