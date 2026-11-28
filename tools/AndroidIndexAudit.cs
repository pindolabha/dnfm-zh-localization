public static class AndroidIndexAudit
{
    private const int HeaderSize = 8;
    private const int RecordSize = 22;

    // These IDs are xxHash64 of the lowercase resource paths encoded as UTF-16LE.
    private static readonly System.Collections.Generic.Dictionary<ulong, string> SamplePaths =
        new System.Collections.Generic.Dictionary<ulong, string>
        {
            { 3581813010790274758UL, "script/skill/skill.kor.str" },
            { 12111912313159667006UL, "script/equipment/equipment.kor.str" },
            { 14966726418525964176UL, "script/ui/ui.kor.str" },
            { 5203059195523347036UL, "script/string/string.chn.str" },
            { 5303467793822069516UL, "script/skill/swordman/handlingsword.skl" }
        };

    private static string Describe(byte[] index, int start)
    {
        int group = System.BitConverter.ToInt32(index, start + 10);
        int offset = System.BitConverter.ToInt32(index, start + 14);
        int size = System.BitConverter.ToInt32(index, start + 18);
        return $"group={group}, offset={offset}, bytes={size}";
    }

    public static System.Collections.Generic.IEnumerable<string> Compare(byte[] windowsPacked, byte[] androidPacked)
    {
        byte[] windows = ScriptBlockReader.Read(windowsPacked);
        byte[] android = ScriptBlockReader.Read(androidPacked);
        int count = System.BitConverter.ToInt32(windows, 4);
        if (windows.Length != android.Length || windows.Length < HeaderSize ||
            System.BitConverter.ToUInt32(windows, 0) != 0x53485632 ||
            System.BitConverter.ToUInt32(android, 0) != 0x53485632 ||
            count <= 0 || count != System.BitConverter.ToInt32(android, 4) ||
            count > (windows.Length - HeaderSize) / RecordSize)
            throw new System.IO.InvalidDataException("Unexpected index header or record count.");

        int changed = 0;
        int matchedSamples = 0;
        var updatedGroups = new System.Collections.Generic.SortedSet<int>();
        for (int row = 0; row < count; row++)
        {
            int start = HeaderSize + row * RecordSize;
            for (int field = 0; field < 10; field++)
                if (windows[start + field] != android[start + field])
                    throw new System.IO.InvalidDataException($"Unexpected index identity change at row {row}.");

            bool changedRow = false;
            for (int field = 10; field < RecordSize; field++)
                changedRow |= windows[start + field] != android[start + field];
            if (changedRow)
            {
                changed++;
                updatedGroups.Add(System.BitConverter.ToInt32(android, start + 10));
            }

            if (SamplePaths.TryGetValue(System.BitConverter.ToUInt64(windows, start), out string label))
            {
                matchedSamples++;
                yield return $"{label}: Windows [{Describe(windows, start)}] Android [{Describe(android, start)}]";
            }
        }

        if (matchedSamples != SamplePaths.Count)
            throw new System.IO.InvalidDataException("Missing one or more reference records.");

        yield return $"index records={count} changed references={changed}";
        yield return $"Android groups={updatedGroups.Count}: {string.Join(", ", updatedGroups)}";
    }
}
