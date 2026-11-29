using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

public static class WindowsTextSample
{
    private const ulong KoreanTableId = 17095413980721061292UL;
    private const ulong ChineseTableId = 5203059195523347036UL;
    private const string Key = "kUI_InventoryWindow_05";
    private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

    public sealed class Sample
    {
        public byte[] ScriptGroup { get; set; }
        public byte[] ScriptIndex { get; set; }
        public string Key { get; set; }
        public string Before { get; set; }
        public string After { get; set; }
        public int RecordOffset { get; set; }
        public int OriginalRecordSize { get; set; }
        public int SampleRecordSize { get; set; }
        public int UnchangedGroupRecords { get; set; }
        public int ShiftedIndexRecords { get; set; }
        public int ChangedTextBytes { get; set; }
    }

    private sealed class Record
    {
        public int IndexPosition { get; set; }
        public ulong Id { get; set; }
        public int Offset { get; set; }
        public int Length { get; set; }
    }

    private static List<Record> ReadGroupIndex(byte[] index)
    {
        const int headerSize = 8;
        const int recordSize = 22;
        if (index.Length < headerSize || BitConverter.ToUInt32(index, 0) != 0x53485632)
            throw new InvalidDataException("Expected a 2VHS script index.");

        int count = BitConverter.ToInt32(index, 4);
        if (count < 1 || count > (index.Length - headerSize) / recordSize)
            throw new InvalidDataException("Unexpected script index count.");

        var records = new List<Record>();
        for (int i = 0; i < count; i++)
        {
            int start = headerSize + i * recordSize;
            if (BitConverter.ToInt32(index, start + 10) != 1)
                continue;

            records.Add(new Record
            {
                IndexPosition = start,
                Id = BitConverter.ToUInt64(index, start),
                Offset = BitConverter.ToInt32(index, start + 14),
                Length = BitConverter.ToInt32(index, start + 18)
            });
        }

        return records.OrderBy(record => record.Offset).ToList();
    }

    private static void CheckCoverage(List<Record> records, int length)
    {
        int end = 0;
        foreach (var record in records)
        {
            if (record.Offset != end || record.Length < 5 || record.Length > length - end)
                throw new InvalidDataException("Group 1 records do not cover the split file in order.");
            end += record.Length;
        }
        if (end != length)
            throw new InvalidDataException("Group 1 records do not cover the end of the split file.");
    }

    private static byte[] DecodeRecord(byte[] group, Record record)
    {
        var packed = new byte[record.Length];
        Array.Copy(group, record.Offset, packed, 0, record.Length);
        return ScriptBlockReader.Read(packed);
    }

    // A literal-only sequence is valid raw LZ4 and avoids an additional native dependency.
    private static byte[] PackLiterals(byte[] decoded)
    {
        using (var stream = new MemoryStream())
        {
            stream.WriteByte((byte)(Math.Min(decoded.Length, 15) << 4));
            if (decoded.Length >= 15)
            {
                int rest = decoded.Length - 15;
                while (rest >= 255)
                {
                    stream.WriteByte(255);
                    rest -= 255;
                }
                stream.WriteByte((byte)rest);
            }
            stream.Write(decoded, 0, decoded.Length);
            byte[] footer = BitConverter.GetBytes(decoded.Length);
            stream.Write(footer, 0, footer.Length);
            return stream.ToArray();
        }
    }

    public static Sample Build(string groupPath, string indexPath, string metadataPath, string assemblyPath, bool characterSelect = false)
    {
        byte[] group = File.ReadAllBytes(groupPath);
        byte[] index = ScriptBlockReader.Read(File.ReadAllBytes(indexPath));
        var records = ReadGroupIndex(index);
        CheckCoverage(records, group.Length);
        var target = records.Single(record => record.Id == KoreanTableId);
        var chinese = records.Single(record => record.Id == ChineseTableId);

        string mask = StrTable.ReadTextMask(File.ReadAllBytes(metadataPath), File.ReadAllBytes(assemblyPath));
        byte[] originalText = StrTable.Transform(DecodeRecord(group, target), mask);
        string koreanText = Utf8.GetString(originalText);
        var koreanRows = StrTable.ReadPairs(koreanText);
        var chineseRows = StrTable.ReadPairs(Utf8.GetString(StrTable.Transform(DecodeRecord(group, chinese), mask)));
        string key = characterSelect ? "Start_Game" : Key;
        string before = koreanRows[key];
        string after = characterSelect ? "\u5F00\u59CB\u6E38\u620F" : chineseRows[key];
        if (characterSelect ? before != "\uAC8C\uC784\uC2DC\uC791" : before != "\uC7A5\uBE44" || after != "\u88C5\u5907")
            throw new InvalidDataException("Unexpected sample text values.");

        string oldLine = key + ">" + before;
        int position = koreanText.IndexOf(oldLine, StringComparison.Ordinal);
        if (position < 0 || position != koreanText.LastIndexOf(oldLine, StringComparison.Ordinal))
            throw new InvalidDataException("Expected exactly one sample text record.");
        string edited = koreanText.Remove(position, oldLine.Length).Insert(position, key + ">" + after);
        byte[] sampleText = Utf8.GetBytes(edited);
        if (sampleText.Length != originalText.Length)
            throw new InvalidDataException("The sample should preserve the decoded text length.");

        byte[] newRecord = PackLiterals(StrTable.Transform(sampleText, mask));
        int delta = newRecord.Length - target.Length;
        int suffix = target.Offset + target.Length;
        byte[] newGroup = new byte[checked(group.Length + delta)];
        Array.Copy(group, newGroup, target.Offset);
        Array.Copy(newRecord, 0, newGroup, target.Offset, newRecord.Length);
        Array.Copy(group, suffix, newGroup, suffix + delta, group.Length - suffix);

        int shifted = 0;
        foreach (var record in records)
        {
            if (record.Id == target.Id)
            {
                BitConverter.GetBytes(newRecord.Length).CopyTo(index, record.IndexPosition + 18);
            }
            else if (record.Offset >= suffix && delta != 0)
            {
                BitConverter.GetBytes(checked(record.Offset + delta)).CopyTo(index, record.IndexPosition + 14);
                shifted++;
            }
        }

        byte[] newIndex = PackLiterals(index);
        byte[] verifiedIndex = ScriptBlockReader.Read(newIndex);
        if (!verifiedIndex.AsSpan().SequenceEqual(index.AsSpan()))
            throw new InvalidDataException("Repacked index did not round-trip.");
        var newRecords = ReadGroupIndex(verifiedIndex);
        CheckCoverage(newRecords, newGroup.Length);
        if (newRecords.Count != records.Count)
            throw new InvalidDataException("Unexpected group 1 record count.");

        for (int i = 0; i < records.Count; i++)
        {
            var oldRecord = records[i];
            var check = newRecords[i];
            if (oldRecord.Id != check.Id)
                throw new InvalidDataException("Group 1 record order changed.");
            if (oldRecord.Id != target.Id && (oldRecord.Length != check.Length ||
                !group.AsSpan(oldRecord.Offset, oldRecord.Length).SequenceEqual(newGroup.AsSpan(check.Offset, check.Length))))
                throw new InvalidDataException("A second group 1 record changed.");
        }

        var indexedTarget = newRecords.Single(record => record.Id == KoreanTableId);
        byte[] verifiedText = StrTable.Transform(DecodeRecord(newGroup, indexedTarget), mask);
        var verifiedRows = StrTable.ReadPairs(Utf8.GetString(verifiedText));
        int changedRows = koreanRows.Count(pair => !verifiedRows.TryGetValue(pair.Key, out string value) || value != pair.Value);
        if (!verifiedText.AsSpan().SequenceEqual(sampleText.AsSpan()) ||
            changedRows != 1 || verifiedRows.Count != koreanRows.Count || verifiedRows[key] != after)
            throw new InvalidDataException("Repacked resource failed the single-record verification.");

        return new Sample
        {
            ScriptGroup = newGroup,
            ScriptIndex = newIndex,
            Key = key,
            Before = before,
            After = after,
            RecordOffset = target.Offset,
            OriginalRecordSize = target.Length,
            SampleRecordSize = newRecord.Length,
            UnchangedGroupRecords = records.Count - 1,
            ShiftedIndexRecords = shifted,
            ChangedTextBytes = Enumerable.Range(0, originalText.Length).Count(i => originalText[i] != verifiedText[i])
        };
    }
}
