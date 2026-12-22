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
    private const ulong SkillTableId = 3581813010790274758UL;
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
        int extra = bytes.Length < 15 ? 0 : (bytes.Length - 15) / 255 + 1;
        var block = new byte[checked(1 + extra + bytes.Length + 4)];
        int offset = 0;
        block[offset++] = (byte)(Math.Min(bytes.Length, 15) << 4);
        if (bytes.Length >= 15)
        {
            int length = bytes.Length - 15;
            while (length >= 255) { block[offset++] = 255; length -= 255; }
            block[offset++] = (byte)length;
        }
        bytes.CopyTo(block, offset);
        BitConverter.TryWriteBytes(block.AsSpan(block.Length - 4), bytes.Length);
        return block;
    }

    // A translated skill description can still contain Korean section headings.
    // Only replace whole, reviewed captions after the original token check passes.
    private static readonly Lazy<Dictionary<string, string>> SkillTitles = new(() =>
    {
        using var input = typeof(WindowsLocalizationPack).Assembly.GetManifestResourceStream("SkillTitles");
        var titles = new Dictionary<string, string>(StringComparer.Ordinal);
        if (input == null) return titles;
        var caption = new Regex(@"\A(?:[\p{L}0-9 .:：·!~-]|\\n)+\z");
        var layout = new Regex(@"[0-9]+(?:\.[0-9]+)?|\\n");
        foreach (var pair in JsonSerializer.Deserialize<string[][]>(input))
        {
            if (pair is not [string source, string target] ||
                !caption.IsMatch(source) || !caption.IsMatch(target) ||
                !Hangul.IsMatch(source) || !Han.IsMatch(target) || Hangul.IsMatch(target) ||
                !layout.Matches(source).Select(m => m.Value).SequenceEqual(layout.Matches(target).Select(m => m.Value)) ||
                !titles.TryAdd($"<special=`{source}`>", $"<special=`{target}`>"))
                throw new InvalidDataException("Invalid skill title translation.");
        }
        return titles;
    });

    internal static string TranslateSkillTitles(string text) =>
        text.Contains("<special=`", StringComparison.Ordinal) && Hangul.IsMatch(text)
            ? Tokens.Replace(text, m => SkillTitles.Value.GetValueOrDefault(m.Value, m.Value))
            : text;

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
        Stream memory, Stream fallback, Stream reviewed = null) =>
        BuildCore(null, originalGroup, originalPackedIndex, mask, memory, fallback, allowNoChanges: true, reviewed);

    // Index the top-level JSON object without constructing a quarter-million
    // string arrays. Only the table currently being merged is materialized.
    private sealed class TranslationTables
    {
        private readonly Stream input;
        private readonly Dictionary<ulong, (long Start, int Length)> ranges = new();
        private readonly Dictionary<ulong, Dictionary<string, string[]>> sequential;

        internal TranslationTables(Stream stream)
        {
            if (!stream.CanSeek)
            {
                sequential = JsonSerializer.Deserialize<Dictionary<ulong, Dictionary<string, string[]>>>(stream)
                    ?? throw new InvalidDataException("Expected a translation memory JSON object.");
                return;
            }
            input = stream;
            long position = stream.Position;
            Span<byte> prefix = stackalloc byte[3];
            if (stream.ReadAtLeast(prefix, 3, throwOnEndOfStream: false) == 3 &&
                prefix.SequenceEqual("\uFEFF"u8)) position += 3;
            stream.Position = position;
            var buffer = new byte[65536];
            var state = new JsonReaderState();
            int remaining = 0;
            long start = 0;
            ulong id = 0;
            bool root = false;
            for (;;)
            {
                int read = stream.Read(buffer, remaining, buffer.Length - remaining);
                int length = remaining + read;
                var reader = new Utf8JsonReader(buffer.AsSpan(0, length), read == 0, state);
                while (reader.Read())
                {
                    if (!root)
                    {
                        if (reader.TokenType != JsonTokenType.StartObject)
                            throw new InvalidDataException("Expected a translation memory JSON object.");
                        root = true;
                    }
                    else if (reader.CurrentDepth == 1)
                    {
                        switch (reader.TokenType)
                        {
                            case JsonTokenType.PropertyName:
                                if (!ulong.TryParse(reader.GetString(), out id))
                                    throw new InvalidDataException("Invalid translation table ID.");
                                break;
                            case JsonTokenType.StartObject:
                                start = position + reader.TokenStartIndex;
                                break;
                            case JsonTokenType.EndObject:
                                ranges[id] = (start, checked((int)(position + reader.BytesConsumed - start)));
                                break;
                            case JsonTokenType.Null:
                                ranges.Remove(id);
                                break;
                            default:
                                throw new InvalidDataException("Expected a translation table.");
                        }
                    }
                }
                if (read == 0) break;
                state = reader.CurrentState;
                int consumed = checked((int)reader.BytesConsumed);
                position += consumed;
                remaining = length - consumed;
                if (remaining > 0) Buffer.BlockCopy(buffer, consumed, buffer, 0, remaining);
                if (remaining == buffer.Length) Array.Resize(ref buffer, checked(buffer.Length * 2));
            }
            if (!root) throw new InvalidDataException("Empty translation memory.");
        }

        internal Dictionary<string, string[]> Read(ulong id)
        {
            if (sequential != null) return sequential.GetValueOrDefault(id);
            if (!ranges.TryGetValue(id, out var range)) return null;
            input.Position = range.Start;
            var bytes = new byte[range.Length];
            input.ReadExactly(bytes);
            return JsonSerializer.Deserialize<Dictionary<string, string[]>>(bytes);
        }
    }

    // New keys often carry text already reviewed elsewhere in the same table.
    // Never choose between conflicting translations or infer a match from a partial string.
    internal static Dictionary<string, string> UniqueSources(Dictionary<string, string[]> saved)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in saved.Values)
        {
            if (pair is not [string source, string target] || source.Length < 2 || !Hangul.IsMatch(source)) continue;
            if (!result.TryAdd(source, target) && result[source] != target) result[source] = null;
        }
        return result;
    }

    // A new class can add a single response to a long conversation. Only
    // reuse complete, independently voiced turns, including every tag in
    // the source key. Never split ordinary UI prose or skill descriptions.
    internal sealed class DialogueLines
    {
        private static readonly Regex Speaker = new(
            @"^(?:<[^<>\\\r\n]{1,160}>){0,10}<(?:R?s(?:npc|user|monster|apc)::-?[0-9]+,-?[0-9]+|nar)>");
        private readonly Dictionary<string, string> lines = new(StringComparer.Ordinal);

        internal static bool Conversation(string text) =>
            text.StartsWith('<') && text.Contains(@"\n", StringComparison.Ordinal) &&
            (text.Contains("::", StringComparison.Ordinal) || text.Contains("<nar>", StringComparison.Ordinal));

        private static bool Independent(string[] parts, int i) =>
            Speaker.IsMatch(parts[i]) && Hangul.IsMatch(parts[i]) &&
            (i + 1 == parts.Length || Speaker.IsMatch(parts[i + 1]) ||
             string.IsNullOrWhiteSpace(Tokens.Replace(parts[i + 1], "")));

        private static bool Intact(string source, string target) =>
            Speaker.IsMatch(target) && Han.IsMatch(target) && !Hangul.IsMatch(target) &&
            target.IndexOfAny(new[] { '\r', '\n', '\0' }) < 0 &&
            Tokens.Matches(source).Select(m => m.Value).SequenceEqual(Tokens.Matches(target).Select(m => m.Value)) &&
            TitleNumber.Matches(source).Select(m => m.Value).SequenceEqual(TitleNumber.Matches(target).Select(m => m.Value));

        internal DialogueLines(Dictionary<string, string> current, Dictionary<string, string[]> saved)
        {
            // Bound the index by unrecognized turns in this table, not by
            // the size of the player's entire translation memory.
            var wanted = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (key, text) in current)
            {
                if (!Conversation(text) || (saved.TryGetValue(key, out var old) &&
                    old is [string known, string] && known == text)) continue;
                var parts = text.Split(@"\n");
                for (int i = 0; i < parts.Length; i++)
                    if (Independent(parts, i)) wanted.Add(parts[i]);
            }
            if (wanted.Count == 0) return;
            foreach (var pair in saved.Values)
            {
                if (pair is not [string before, string after] || !before.StartsWith('<')) continue;
                var source = before.Split(@"\n");
                var target = after.Split(@"\n");
                if (source.Length != target.Length) continue;
                for (int i = 0; i < source.Length; i++)
                {
                    string text = source[i];
                    if (!wanted.Contains(text) || !Independent(source, i)) continue;
                    string translated = Intact(text, target[i]) ? target[i] : null;
                    if (!lines.TryAdd(text, translated) && lines[text] != translated)
                        lines[text] = null;
                }
            }
        }

        internal string Resolve(string text)
        {
            if (!Conversation(text) || lines.Count == 0) return text;
            string[] parts = text.Split(@"\n");
            for (int i = 0; i < parts.Length; i++)
                if (lines.TryGetValue(parts[i], out var target) && target != null && Independent(parts, i))
                    parts[i] = target;
            return string.Join(@"\n", parts);
        }
    }

    private static Result BuildCore(string archive, byte[] originalGroup, byte[] originalPackedIndex, string mask,
        Stream memoryInput, Stream fallbackInput, bool allowNoChanges, Stream reviewedInput = null)
    {
        byte[] originalIndex = ScriptBlockReader.Read(originalPackedIndex);
        var memory = memoryInput == null ? null : new TranslationTables(memoryInput);
        Dictionary<ulong, HashSet<string>> fallback = fallbackInput == null
            ? [] : JsonSerializer.Deserialize<Dictionary<ulong, HashSet<string>>>(fallbackInput);
        var reviewed = reviewedInput == null ? null :
            JsonSerializer.Deserialize<Dictionary<ulong, Dictionary<string, string[]>>>(reviewedInput);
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
            else if (reviewed != null && reviewed.TryGetValue(id, out var additions))
            {
                saved = memory.Read(id) ?? new Dictionary<string, string[]>(StringComparer.Ordinal);
                foreach (var pair in additions)
                    if (pair.Value is [string source, string] && original.GetValueOrDefault(pair.Key) == source)
                        saved[pair.Key] = pair.Value;
            }
            else if ((saved = memory.Read(id)) == null)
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
            Dictionary<string, string> sameSource = null;
            DialogueLines dialogue = null;
            string merged = TextLine.Replace(plain, match =>
            {
                string key = match.Groups[1].Value, before = match.Groups[2].Value;
                string after;
                if (saved != null)
                {
                    bool changedSource = false;
                    if (!saved.TryGetValue(key, out var entry) || entry == null || entry.Length != 2)
                    {
                        if (!Hangul.IsMatch(before)) return match.Value;
                        sameSource ??= UniqueSources(saved);
                        if (!sameSource.TryGetValue(before, out after) || after == null || Hangul.IsMatch(after))
                            after = null;
                    }
                    else if (entry[0] != before)
                    {
                        if (!Hangul.IsMatch(before)) return match.Value;
                        changedSource = true;
                        after = null;
                    }
                    else after = entry[1];
                    if (after == null)
                    {
                        // Keep partial dialogues out of exported translation
                        // memory. Preserve the entire original in the report.
                        after = allowNoChanges && DialogueLines.Conversation(before)
                            ? (dialogue ??= new DialogueLines(original, saved)).Resolve(before) : before;
                        if (Hangul.IsMatch(after))
                        {
                            if (changedSource) result.ChangedSourceRows++;
                            else result.UnmatchedRows++;
                            result.PendingTranslations.Add(changedSource
                                ? new PendingTranslation(resourceId, key, before, "changedSource", entry[0], entry[1])
                                : new PendingTranslation(resourceId, key, before, "missingTranslation"));
                        }
                    }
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
                if (id == SkillTableId && reviewed != null) after = TranslateSkillTitles(after);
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

        // This decoded index is private to this operation. Keep the original
        // row offsets for verification instead of cloning the entire index.
        var rows = groupRows.Select(row => (Row: row, Offset: Field(originalIndex, row, 14),
            Length: Field(originalIndex, row, 18))).OrderBy(r => r.Offset).ToArray();
        var outputIndex = originalIndex;
        int groupSize = checked(originalGroup.Length + replacements.Sum(pair => pair.Value.Length - Field(originalIndex, pair.Key, 18)));
        result.Group = new byte[groupSize];
        using var newGroup = new MemoryStream(result.Group, writable: true);
        int oldEnd = 0;
        foreach (var (row, offset, length) in rows)
        {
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
        result.ChangedTables = replacements.Count;
        replacements.Clear();
        result.Index = Pack(outputIndex);
        var decodedIndex = ScriptBlockReader.Read(result.Index);
        if (!decodedIndex.AsSpan().SequenceEqual(outputIndex)) throw new InvalidDataException("Rebuilt index did not round trip.");
        foreach (var (row, offset, length) in rows)
        {
            var rebuilt = result.Group.AsSpan(Field(decodedIndex, row, 14), Field(decodedIndex, row, 18));
            if (expected.TryGetValue(row, out var translated))
            {
                byte[] roundTrip = StrTable.Transform(ScriptBlockReader.Read(rebuilt.ToArray()), mask);
                if (!SHA256.HashData(roundTrip).AsSpan().SequenceEqual(translated))
                    throw new InvalidDataException("Rebuilt text failed verification.");
            }
            else if (!rebuilt.SequenceEqual(originalGroup.AsSpan(offset, length)))
                throw new InvalidDataException("An unrelated resource changed.");
        }
        return result;
    }
}
