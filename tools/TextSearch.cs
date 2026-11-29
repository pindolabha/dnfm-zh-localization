using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

public static class TextSearch
{
    private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
    private const int RowSize = 22;

    private static ulong Id(byte[] index, int row) => BitConverter.ToUInt64(index, row);
    private static int Field(byte[] index, int row, int offset) => BitConverter.ToInt32(index, row + offset);

    private sealed class Entry
    {
        public int Group;
        public int Offset;
        public int Size;
        public ulong Id;
    }

    public static IEnumerable<string> Find(string originalRoot, string gameRoot, string metadataPath, string assemblyPath, string needle)
    {
        string mask = StrTable.ReadTextMask(File.ReadAllBytes(metadataPath), File.ReadAllBytes(assemblyPath));
        byte[] index = ScriptBlockReader.Read(File.ReadAllBytes(Path.Combine(originalRoot, "script_compressed_kor_sh.bytes")));
        int count = Field(index, 0, 4);
        var entries = new List<Entry>(count);
        for (int i = 0; i < count; i++)
        {
            int row = 8 + i * RowSize;
            int group = Field(index, row, 10);
            int offset = Field(index, row, 14);
            int size = Field(index, row, 18);
            if (group <= 0 || size <= 0) continue;
            entries.Add(new Entry { Group = group, Offset = offset, Size = size, Id = Id(index, row) });
        }
        entries.Sort((a, b) => a.Group.CompareTo(b.Group));

        int currentGroup = -1;
        byte[] file = null;
        foreach (var entry in entries)
        {
            if (entry.Group != currentGroup)
            {
                currentGroup = entry.Group;
                string name = $"script_compressed_kor_{entry.Group}_{entry.Group}_u_p.bytes";
                string path = Path.Combine(originalRoot, name);
                if (!File.Exists(path)) path = Path.Combine(gameRoot, name);
                file = File.Exists(path) ? File.ReadAllBytes(path) : null;
            }
            if (file == null || entry.Offset < 0 || entry.Size > file.Length - entry.Offset) continue;
            string text;
            try
            {
                byte[] packed = new byte[entry.Size];
                Array.Copy(file, entry.Offset, packed, 0, entry.Size);
                text = Utf8.GetString(StrTable.Transform(ScriptBlockReader.Read(packed), mask));
            }
            catch
            {
                continue;
            }
            if (text.IndexOf('>') < 0) continue;
            foreach (var pair in StrTable.ReadPairs(text))
            {
                if (pair.Value.IndexOf(needle, StringComparison.Ordinal) < 0) continue;
                yield return string.Format("table={0} group={1} key={2}: {3}", entry.Id, entry.Group, pair.Key, pair.Value);
            }
        }
    }
}
