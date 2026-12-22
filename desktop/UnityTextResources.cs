using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

// Rebuild only the text objects in the installed Windows Unity file. Path IDs and
// the Font's material pointer can move independently between game releases.
internal static class UnityTextResources
{
    private const string StockFont = "617020A6D2FEA1CBE537975CF5E7F64BFD3D6C5AB5A344FFEE281A8E830C3BCE";
    private const string ChineseFont = "F35218EB0635BDE4FB53E38976105E3078490D74FCE3A150101E18679671E3B2";
    private const int FontLength = 88;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private sealed record Entry(long Id, int Type, int Row, int Start, int Size)
    {
        public ReadOnlySpan<byte> Data(byte[] bytes) => bytes.AsSpan(Start, Size);
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidDataException(message);
    }

    // Unity SerializedFile v22, little-endian Windows player, stripped type tree.
    private static Entry[] ReadEntries(byte[] bytes)
    {
        Check(bytes.Length >= 64 && BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(8)) == 22 &&
            bytes[16] == 0 && BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan(24)) == bytes.Length,
            "Unsupported Unity resource header or length");
        long data = BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan(32));
        long meta = 48L + BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20));
        Check(meta <= data && data < bytes.Length, "Invalid Unity data offset");
        int end = Array.IndexOf(bytes, (byte)0, 48, (int)meta - 48);
        Check(end >= 49 && end + 10 <= meta && bytes[end + 5] == 0, "Unsupported Unity type tree");
        int pos = end + 6;
        int Next()
        {
            Check(pos + 4 <= meta, "Truncated Unity metadata");
            int n = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(pos));
            pos += 4;
            return n;
        }
        int typeCount = Next();
        Check(typeCount is > 0 and <= 5000, "Invalid Unity type count");
        var types = new int[typeCount];
        for (int i = 0; i < types.Length; i++)
        {
            types[i] = Next();
            pos += 3 + 16 + (types[i] == 114 ? 16 : 0);
        }
        int count = Next();
        pos = (pos + 3) & ~3;
        Check(count is > 0 and <= 100000 && pos + 24L * count <= meta, "Invalid Unity object table");
        var entries = new Entry[count];
        var ids = new HashSet<long>();
        for (int i = 0; i < count; i++, pos += 24)
        {
            var row = bytes.AsSpan(pos, 24);
            long id = BinaryPrimitives.ReadInt64LittleEndian(row);
            long relative = BinaryPrimitives.ReadInt64LittleEndian(row[8..]);
            int size = BinaryPrimitives.ReadInt32LittleEndian(row[16..]);
            int type = BinaryPrimitives.ReadInt32LittleEndian(row[20..]);
            Check(ids.Add(id) && (uint)type < types.Length && relative >= 0 && size >= 0 &&
                relative <= bytes.Length - data - size, "Invalid Unity object range, ID or type");
            entries[i] = new(id, types[type], pos, (int)(data + relative), size);
        }
        Array.Sort(entries, (a, b) => a.Start.CompareTo(b.Start));
        for (int i = 1; i < entries.Length; i++)
            Check(entries[i - 1].Start + entries[i - 1].Size <= entries[i].Start, "Overlapping Unity objects");
        return entries;
    }

    private static Entry Find(byte[] file, Entry[] objects, int type, string name)
    {
        var key = Utf8.GetBytes(name);
        var matches = objects.Where(o => o.Type == type && o.Size >= 4 + key.Length &&
            BinaryPrimitives.ReadInt32LittleEndian(o.Data(file)) == key.Length &&
            o.Data(file).Slice(4, key.Length).SequenceEqual(key)).ToArray();
        Check(matches.Length <= 1, $"Ambiguous Unity object: {name}");
        return matches.FirstOrDefault();
    }

    private static ReadOnlySpan<byte> FontData(ReadOnlySpan<byte> obj, string expected)
    {
        Check(obj.Length >= FontLength + 4, "Truncated font object");
        int size = BinaryPrimitives.ReadInt32LittleEndian(obj[FontLength..]);
        Check(size > 0 && size % 4 == 0 && size <= obj.Length - FontLength - 4, "Unexpected font layout");
        var data = obj.Slice(FontLength + 4, size);
        Check(Convert.ToHexString(SHA256.HashData(data)) == expected, "Unknown font payload");
        return data;
    }

    private static byte[] TranslateTable(ReadOnlySpan<byte> obj)
    {
        if (obj.Length < 16) return null;
        int size = BinaryPrimitives.ReadInt32LittleEndian(obj[12..]);
        if (size <= 0 || size > obj.Length - 16 || obj.Length - size - 16 > 3) return null;
        string text;
        try { text = Utf8.GetString(obj.Slice(16, size)); }
        catch (DecoderFallbackException) { return null; }
        string resultText = TranslateLabels(text);
        if (resultText == null) return null;
        byte[] translated = Utf8.GetBytes(resultText);
        byte[] result = new byte[16 + ((translated.Length + 3) & ~3)];
        obj[..12].CopyTo(result);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(12), translated.Length);
        translated.CopyTo(result, 16);
        return result;
    }

    internal static string TranslateLabels(string text)
    {
        using var stream = typeof(UnityTextResources).Assembly.GetManifestResourceStream("ResourceLabels");
        var labels = JsonSerializer.Deserialize<Dictionary<string, string[]>>(stream);
        var bySource = WindowsLocalizationPack.UniqueSources(labels);
        string[] lines = text.Split('\n');
        var seen = new Dictionary<string, int>();
        for (int i = 0; i < lines.Length; ++i)
        {
            int split = lines[i].IndexOf('>');
            if (split <= 0) continue;
            string key = lines[i][..split].TrimStart('\uFEFF');
            if (key.Length > 0 && key.All(char.IsAsciiDigit) && !seen.TryAdd(key, i)) seen[key] = -1;
        }
        int changed = 0;
        foreach ((string key, int index) in seen)
        {
            if (index < 0) continue;
            string line = lines[index];
            string prefix = line[..(line.IndexOf('>') + 1)];
            string cr = line.EndsWith('\r') ? "\r" : "";
            string source = line[prefix.Length..^cr.Length];
            string target;
            // A new numeric ID can reuse a complete unambiguous label. Existing
            // IDs still require their own original, and duplicate IDs stay untouched.
            if (labels.TryGetValue(key, out var pair))
            {
                if (source != pair[0]) continue;
                target = pair[1];
            }
            else if (!bySource.TryGetValue(source, out target) || target == null) continue;
            lines[index] = prefix + target + cr;
            changed++;
        }
        DebugDiagnostics.Log($"UI dnf.str: {changed} verified rows");
        return changed == 0 ? null : string.Join('\n', lines);
    }

    internal static byte[] Build(byte[] original, byte[] template)
    {
        var entries = ReadEntries(original);
        var font = Find(original, entries, 128, "Pretendard-Medium");
        var donor = Find(template, ReadEntries(template), 128, "Pretendard-Medium");
        Check(font != null && donor != null, "Missing Pretendard-Medium");
        var raw = font.Data(original);
        var oldFont = FontData(raw, StockFont);
        var newFont = FontData(donor.Data(template), ChineseFont);
        using var expanded = typeof(UnityTextResources).Assembly.GetManifestResourceStream("ExpandedHudFont");
        if (expanded != null)
        {
            var bytes = new byte[checked((int)expanded.Length)];
            expanded.ReadExactly(bytes);
            Check(bytes.Length >= newFont.Length && bytes.Length % 4 == 0 &&
                BinaryPrimitives.ReadUInt32BigEndian(bytes) == 0x00010000, "Invalid expanded UI font");
            newFont = bytes;
        }
        byte[] updated = new byte[raw.Length - oldFont.Length + newFont.Length];
        raw[..FontLength].CopyTo(updated);
        BinaryPrimitives.WriteInt32LittleEndian(updated.AsSpan(FontLength), newFont.Length);
        newFont.CopyTo(updated.AsSpan(FontLength + 4));
        raw[(FontLength + 4 + oldFont.Length)..].CopyTo(updated.AsSpan(FontLength + 4 + newFont.Length));

        var edits = new Dictionary<long, byte[]> { [font.Id] = updated };
        var table = Find(original, entries, 49, "dnf.str");
        if (table != null && TranslateTable(table.Data(original)) is { } translated) edits.Add(table.Id, translated);

        // Retain all original alignment gaps. Shift later offsets by multiples of 16.
        int Shift(int delta) => (delta + 15) & ~15;
        int length = original.Length + entries.Where(o => edits.ContainsKey(o.Id)).Sum(o => Shift(edits[o.Id].Length - o.Size));
        var output = new byte[length];
        int from = 0, shift = 0;
        foreach (var obj in entries)
        {
            int start = obj.Start + shift;
            original.AsSpan(from, obj.Start - from).CopyTo(output.AsSpan(from + shift));
            if (shift != 0)
            {
                long offset = BinaryPrimitives.ReadInt64LittleEndian(original.AsSpan(obj.Row + 8));
                BinaryPrimitives.WriteInt64LittleEndian(output.AsSpan(obj.Row + 8), offset + shift);
            }
            if (edits.TryGetValue(obj.Id, out var value))
            {
                value.CopyTo(output, start);
                BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(obj.Row + 16), value.Length);
                shift += Shift(value.Length - obj.Size);
            }
            else obj.Data(original).CopyTo(output.AsSpan(start));
            from = obj.Start + obj.Size;
        }
        original.AsSpan(from).CopyTo(output.AsSpan(from + shift));
        BinaryPrimitives.WriteInt64BigEndian(output.AsSpan(24), output.Length);
        var verified = ReadEntries(output);
        Check(verified.Length == entries.Length, "Changed Unity object count");
        for (int i = 0; i < entries.Length; i++)
        {
            var obj = entries[i];
            var expected = edits.TryGetValue(obj.Id, out var value) ? value.AsSpan() : obj.Data(original);
            Check(verified[i].Id == obj.Id && verified[i].Type == obj.Type &&
                verified[i].Data(output).SequenceEqual(expected), "Unity object verification failed");
        }
        return output;
    }
}
