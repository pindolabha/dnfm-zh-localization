using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;

public static class WindowsLocalizationPack
{
    internal const string GroupName = "script_compressed_kor_1_1_u_p.bytes";
    internal const string IndexName = "script_compressed_kor_sh.bytes";
    private const int RowSize = 22;
    private const int PackSize = 3161088;
    private const ulong CommonTableId = 17095413980721061292UL;
    private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
    private static readonly Regex Hangul = new Regex(@"[\uAC00-\uD7A3]");
    private static readonly Regex Han = new Regex(@"[\u3400-\u9FFF]");
    private static readonly Regex TextLine = new Regex(@"(?m)^([^>\r\n]+)>([^\r\n]*)");
    private static readonly Regex Tokens = new Regex(@"\{[^{}\r\n]+\}|%(?:\d+\$)?[-+#0 .\d]*[a-zA-Z%]|<[^<>\r\n]+>|\\[nrt]");
    private static readonly Regex VisibleLabel = new Regex(
        @"^<(?![^<>]*::)(?=[^<>]*[\u3400-\u9FFF\uAC00-\uD7A3])[^<>/=\x60\\{}#\r\n]+>$");
    private static readonly Regex SpecialTitle = new Regex(
        @"^<special=\x60(?=[^<>\x60]*[\u3400-\u9FFF\uAC00-\uD7A3])[\w .\-]+\x60>$");
    private static readonly Regex TitleNumber = new Regex(@"[0-9]+(?:\.[0-9]+)?");
    private static readonly Dictionary<int, string> PackageGroups = new Dictionary<int, string>
    {
        {1,"f959"}, {2,"f7c3"}, {14,"f0df"}, {15,"f988"}, {16,"f9b9"}, {39,"f015"},
        {46,"f646"}, {47,"f2b8"}, {49,"fa8e"}, {51,"f909"}, {62,"ef37"}, {64,"f574"}
    };

    public sealed record PendingTranslation(string ResourceId, string Key, string Source,
        string Reason, string PreviousSource = null, string PreviousTranslation = null);

    public sealed class Result
    {
        public byte[] Group { get; set; }
        public byte[] Index { get; set; }
        public int ChangedTables { get; set; }
        public int ChangedRows { get; set; }
        public int PreservedRows { get; set; }
        public int UnmatchedRows { get; set; }
        public int ChangedSourceRows { get; set; }
        public int FallbackRows { get; set; }
        public Dictionary<ulong, Dictionary<string, string[]>> TranslationMemory { get; } = new Dictionary<ulong, Dictionary<string, string[]>>();
        public List<PendingTranslation> PendingTranslations { get; } = new List<PendingTranslation>();
        public List<string> SkippedTables { get; } = new List<string>();
        public List<string> Tables { get; } = new List<string>();
    }

    private static int Field(byte[] index, int row, int offset) => BitConverter.ToInt32(index, row + offset);
    private static ulong Id(byte[] index, int row) => BitConverter.ToUInt64(index, row);

    private static byte[] ReadZip(ZipArchive zip, string name)
    {
        var entry = zip.Entries.Single(item => item.Name == name);
        var bytes = new byte[checked((int)entry.Length)];
        using var stream = entry.Open();
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static byte[] Recover(byte[] index, byte[] packedIndex, int row, Dictionary<int, byte[]> packages)
    {
        int group = Field(index, row, 10), start = Field(index, row, 14), length = Field(index, row, 18);
        if (!packages.TryGetValue(group, out var package) || start < 0 || length < 5 || start > PackSize - length)
            return null;
        var block = new byte[length];
        for (int offset = 0; offset < length; offset++)
            block[offset] = (byte)(package[start + offset] ^ packedIndex[start + offset]);
        return block;
    }

    private static string ReadText(byte[] packed, string mask)
    {
        return Utf8.GetString(StrTable.Transform(ScriptBlockReader.Read(packed), mask));
    }

    private static byte[] Pack(byte[] bytes)
    {
        using var output = new MemoryStream();
        output.WriteByte((byte)(Math.Min(bytes.Length, 15) << 4));
        if (bytes.Length >= 15)
        {
            int length = bytes.Length - 15;
            while (length >= 255) { output.WriteByte(255); length -= 255; }
            output.WriteByte((byte)length);
        }
        output.Write(bytes);
        output.Write(BitConverter.GetBytes(bytes.Length));
        return output.ToArray();
    }

    private static string[] GetTokens(string value) => Tokens.Matches(value)
        .Select(match => GetTokenShape(match.Value)).ToArray();

    private static string GetTokenShape(string token)
    {
        if (VisibleLabel.IsMatch(token)) return "<visible label>";
        if (SpecialTitle.IsMatch(token))
            return "<special title:" + string.Join(",", TitleNumber.Matches(token).Select(match => match.Value)) + ">";
        return token;
    }

    public static Result Build(string archive, string game, string originalRoot, string memoryPath, string fallbackPath)
    {
        string mask = ReadGameMask(game);
        byte[] originalGroup = File.ReadAllBytes(Path.Combine(originalRoot, GroupName));
        byte[] originalPackedIndex = File.ReadAllBytes(Path.Combine(originalRoot, IndexName));
        using var memory = string.IsNullOrEmpty(memoryPath) ? null : File.OpenRead(memoryPath);
        using var fallback = File.OpenRead(fallbackPath);
        return BuildCore(archive, originalGroup, originalPackedIndex, mask, memory, fallback, allowNoChanges: false);
    }

    internal static string ReadGameMask(string game)
    {
        using var metadata = File.OpenRead(Path.Combine(game, "DNFM_Data", "il2cpp_data", "Metadata", "global-metadata.dat"));
        using var assembly = File.OpenRead(Path.Combine(game, "GameAssembly.dll"));
        return StrTable.ReadTextMask(metadata, assembly);
    }

    internal static Result BuildFromMemory(byte[] originalGroup, byte[] originalPackedIndex, string mask,
        Stream memory, Stream fallback) =>
        BuildCore(null, originalGroup, originalPackedIndex, mask, memory, fallback, allowNoChanges: true);

    private static Result BuildCore(string archive, byte[] originalGroup, byte[] originalPackedIndex, string mask,
        Stream memoryInput, Stream fallbackInput, bool allowNoChanges)
    {
        byte[] originalIndex = ScriptBlockReader.Read(originalPackedIndex);
        var memory = memoryInput == null ? null :
            JsonSerializer.Deserialize<Dictionary<ulong, Dictionary<string, string[]>>>(memoryInput)
                ?? throw new InvalidDataException("Expected a translation memory JSON object.");
        Dictionary<ulong, HashSet<string>> fallback = fallbackInput == null
            ? [] : JsonSerializer.Deserialize<Dictionary<ulong, HashSet<string>>>(fallbackInput);
        byte[] samplePackedIndex = null;
        byte[] sample = null;
        Dictionary<int, byte[]> packages = null;
        if (originalIndex.Length < 8 || BitConverter.ToUInt32(originalIndex, 0) != 0x53485632)
            throw new InvalidDataException("Unsupported Windows resource index.");
        int count = Field(originalIndex, 0, 4);
        if (count < 1 || count > (originalIndex.Length - 8) / RowSize)
            throw new InvalidDataException("Unsupported Windows resource index.");
        if (memory == null)
        {
            using var zip = ZipFile.OpenRead(archive);
            samplePackedIndex = ReadZip(zip, "f398");
            sample = ScriptBlockReader.Read(samplePackedIndex);
            packages = PackageGroups.ToDictionary(pair => pair.Key, pair => ReadZip(zip, pair.Value));
            if (originalIndex.Length != sample.Length || count != Field(sample, 0, 4) ||
                BitConverter.ToUInt32(sample, 0) != 0x53485632 || packages.Values.Any(value => value.Length < PackSize))
                throw new InvalidDataException("Incompatible Shifeng resource archive.");
        }

        var groupRows = new List<int>();
        for (int i = 0; i < count; i++)
        {
            int row = 8 + i * RowSize;
            if (sample != null && Id(originalIndex, row) != Id(sample, row))
                throw new InvalidDataException("Resource identities do not match.");
            if (Field(originalIndex, row, 10) == 1) groupRows.Add(row);
        }
        var decoded = new HashSet<ulong>();
        var replacements = new Dictionary<int, byte[]>();
        var expected = new Dictionary<int, byte[]>();
        var result = new Result();
        foreach (int row in groupRows)
        {
            if (memory == null && !packages.ContainsKey(Field(sample, row, 10))) continue;
            string plain;
            try
            {
                plain = ReadText(originalGroup.AsSpan(Field(originalIndex, row, 14), Field(originalIndex, row, 18)).ToArray(), mask);
            }
            catch (DecoderFallbackException) { continue; }
            if (!Hangul.IsMatch(plain)) continue;
            var original = StrTable.ReadPairs(plain);
            if (original.Count == 0) continue;
            ulong id = Id(originalIndex, row);
            decoded.Add(id);
            string resourceId = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            byte[] recovered = null;
            string translated = null;
            Dictionary<string, string> translations = null;
            Dictionary<string, string[]> saved = null;
            if (memory == null)
            {
                recovered = Recover(sample, samplePackedIndex, row, packages);
                if (recovered == null)
                {
                    result.SkippedTables.Add($"{id}: incomplete byte coverage");
                    continue;
                }
                try { translated = ReadText(recovered, mask); }
                catch (Exception ex) when (ex is DecoderFallbackException || ex is InvalidDataException)
                {
                    result.SkippedTables.Add($"{id}: invalid decoded text");
                    continue;
                }
                translations = StrTable.ReadPairs(translated);
                if (original.Count != translations.Count || original.Keys.Any(key => !translations.ContainsKey(key)))
                {
                    result.SkippedTables.Add($"{id}: different key set");
                    continue;
                }
            }
            else if (!memory.TryGetValue(id, out saved) || saved == null)
            {
                foreach (var entry in original.Where(entry => Hangul.IsMatch(entry.Value)))
                {
                    result.UnmatchedRows++;
                    result.PendingTranslations.Add(new PendingTranslation(resourceId, entry.Key, entry.Value, "missingTranslation"));
                }
                continue;
            }
            fallback.TryGetValue(id, out var originalTextKeys);
            var approved = allowNoChanges ? null : new Dictionary<string, string[]>(StringComparer.Ordinal);
            int changed = 0;
            int retained = 0;
            var changedKeys = new HashSet<string>(StringComparer.Ordinal);
            string merged = TextLine.Replace(plain, match =>
            {
                string key = match.Groups[1].Value, before = match.Groups[2].Value;
                string after;
                if (saved != null)
                {
                    if (!saved.TryGetValue(key, out var entry) || entry == null || entry.Length != 2)
                    {
                        if (Hangul.IsMatch(before))
                        {
                            result.UnmatchedRows++;
                            result.PendingTranslations.Add(new PendingTranslation(resourceId, key, before, "missingTranslation"));
                        }
                        return match.Value;
                    }
                    if (entry[0] != before)
                    {
                        if (Hangul.IsMatch(before))
                        {
                            result.ChangedSourceRows++;
                            result.PendingTranslations.Add(new PendingTranslation(resourceId, key, before, "changedSource", entry[0], entry[1]));
                        }
                        return match.Value;
                    }
                    after = entry[1];
                }
                else if (!translations.TryGetValue(key, out after)) return match.Value;
                if (memory == null && id == CommonTableId && key == "Start_Game") after = "\u5f00\u59cb\u6e38\u620f";
                if (after == before) return match.Value;
                if (after == null || after.IndexOfAny(new[] { '\r', '\n', '\0' }) >= 0 ||
                    !Han.IsMatch(after) || !GetTokens(before).SequenceEqual(GetTokens(after)))
                {
                    retained++;
                    return match.Value;
                }
                approved?.TryAdd(key, new[] { before, after });
                if (originalTextKeys != null && originalTextKeys.Contains(key))
                {
                    result.FallbackRows++;
                    return match.Value;
                }
                changed++;
                changedKeys.Add(key);
                return key + ">" + after;
            });
            result.PreservedRows += retained;
            if (approved?.Count > 0) result.TranslationMemory.Add(id, approved);
            if (changed == 0) continue;
            var verified = StrTable.ReadPairs(merged);
            if (verified.Count != original.Count || original.Count(item => verified[item.Key] != item.Value) != changedKeys.Count)
                throw new InvalidDataException($"Text verification failed for resource {id}.");
            if (memory == null && id == CommonTableId && verified["Start_Game"] != "\u5f00\u59cb\u6e38\u620f")
                throw new InvalidDataException("The in-game test button is missing from the merged table.");
            byte[] mergedBytes = Utf8.GetBytes(merged);
            replacements.Add(row, merged == translated ? recovered : Pack(StrTable.Transform(mergedBytes, mask)));
            expected.Add(row, SHA256.HashData(mergedBytes));
            result.ChangedRows += changedKeys.Count;
            result.Tables.Add($"{id}: keys={original.Count}, changed={changedKeys.Count}, retained={retained}");
        }
        foreach (ulong required in new[] { CommonTableId, 3581813010790274758UL, 12111912313159667006UL, 14966726418525964176UL })
            if (!decoded.Contains(required) || (memory == null && !replacements.Keys.Any(row => Id(originalIndex, row) == required)))
                throw new InvalidDataException($"Required text table {required} was not recovered: {string.Join("; ", result.SkippedTables)}");

        if (replacements.Count == 0)
        {
            if (!allowNoChanges) throw new InvalidDataException("No compatible translations were found.");
            result.Group = originalGroup;
            result.Index = originalPackedIndex;
            return result;
        }

        var outputIndex = (byte[])originalIndex.Clone();
        int groupSize = checked(originalGroup.Length + replacements.Sum(pair => pair.Value.Length - Field(originalIndex, pair.Key, 18)));
        result.Group = new byte[groupSize];
        using var newGroup = new MemoryStream(result.Group, writable: true);
        int oldEnd = 0;
        foreach (int row in groupRows.OrderBy(row => Field(originalIndex, row, 14)))
        {
            int offset = Field(originalIndex, row, 14), length = Field(originalIndex, row, 18);
            if (offset != oldEnd) throw new InvalidDataException("Original group contains a gap or overlap.");
            BitConverter.GetBytes(checked((int)newGroup.Position)).CopyTo(outputIndex, row + 14);
            if (replacements.TryGetValue(row, out var record))
            {
                BitConverter.GetBytes(record.Length).CopyTo(outputIndex, row + 18);
                newGroup.Write(record);
            }
            else newGroup.Write(originalGroup, offset, length);
            oldEnd += length;
        }
        if (oldEnd != originalGroup.Length) throw new InvalidDataException("Original group coverage failed.");
        result.Index = Pack(outputIndex);
        var decodedIndex = ScriptBlockReader.Read(result.Index);
        if (!decodedIndex.AsSpan().SequenceEqual(outputIndex)) throw new InvalidDataException("Rebuilt index did not round trip.");
        foreach (int row in groupRows)
        {
            var rebuilt = result.Group.AsSpan(Field(decodedIndex, row, 14), Field(decodedIndex, row, 18));
            if (expected.TryGetValue(row, out var translated))
            {
                byte[] roundTrip = StrTable.Transform(ScriptBlockReader.Read(rebuilt.ToArray()), mask);
                if (!SHA256.HashData(roundTrip).AsSpan().SequenceEqual(translated))
                    throw new InvalidDataException("Rebuilt text failed verification.");
            }
            else if (!rebuilt.SequenceEqual(originalGroup.AsSpan(Field(originalIndex, row, 14), Field(originalIndex, row, 18))))
                throw new InvalidDataException("An unrelated resource changed.");
        }
        result.ChangedTables = replacements.Count;
        return result;
    }
}
