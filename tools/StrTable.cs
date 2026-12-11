using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

public static class StrTable
{
    private const int TextReaderFileOffset = 103137840;
    private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

    internal static string ReadTextMask(Stream metadataFile, Stream assemblyFile)
    {
        using var assembly = new BinaryReader(assemblyFile, StrictUtf8, leaveOpen: true);
        using var metadata = new BinaryReader(metadataFile, StrictUtf8, leaveOpen: true);
        // The entry point checks the assembly digest before using these build-specific offsets.
        int pe = ReadInt32(assembly, 60);
        assemblyFile.Position = pe + 6;
        int sectionCount = assembly.ReadUInt16();
        assemblyFile.Position = pe + 20;
        int sections = pe + 24 + assembly.ReadUInt16();
        int instruction = TextReaderFileOffset + 0xb3;
        assemblyFile.Position = instruction;
        if (assembly.ReadByte() != 0x4c || assembly.ReadByte() != 0x8b || assembly.ReadByte() != 0x05)
            throw new InvalidDataException("Text reader instruction did not match.");

        int displacement = assembly.ReadInt32();
        int instructionRva = FileOffsetToRva(assembly, sections, sectionCount, instruction);
        int targetRva = instructionRva + 7 + displacement;
        int target = RvaToFileOffset(assembly, sections, sectionCount, targetRva);
        assemblyFile.Position = target;
        uint usage = assembly.ReadUInt32();
        if ((usage >> 29) != 5 || (usage & 1) == 0)
            throw new InvalidDataException("Expected a string literal reference.");

        int index = (int)((usage & 0x1ffffffe) >> 1);
        int entry = ReadInt32(metadata, 8) + 8 * index;
        int length = ReadInt32(metadata, entry);
        int position = ReadInt32(metadata, 16) + ReadInt32(metadata, entry + 4);
        if (length <= 0 || length > 128)
            throw new InvalidDataException("Unexpected text mask length.");

        metadataFile.Position = position;
        byte[] mask = metadata.ReadBytes(length);
        if (mask.Length != length) throw new EndOfStreamException("Incomplete text mask.");
        return StrictUtf8.GetString(mask);
    }

    private static int ReadInt32(BinaryReader reader, int offset)
    {
        reader.BaseStream.Position = offset;
        return reader.ReadInt32();
    }

    private static int FileOffsetToRva(BinaryReader assembly, int table, int count, int offset)
    {
        for (int i = 0; i < count; i++)
        {
            int section = table + 40 * i;
            int address = ReadInt32(assembly, section + 12);
            int rawSize = assembly.ReadInt32();
            int rawOffset = assembly.ReadInt32();
            if (offset >= rawOffset && offset - rawOffset < rawSize)
                return address + offset - rawOffset;
        }

        throw new InvalidDataException("File offset is outside the assembly sections.");
    }

    private static int RvaToFileOffset(BinaryReader assembly, int table, int count, int address)
    {
        for (int i = 0; i < count; i++)
        {
            int section = table + 40 * i;
            int start = ReadInt32(assembly, section + 12);
            int rawSize = assembly.ReadInt32();
            int rawOffset = assembly.ReadInt32();
            if (address >= start && address - start < rawSize)
                return rawOffset + address - start;
        }

        throw new InvalidDataException("Address is outside the assembly sections.");
    }

    internal static byte[] Transform(byte[] bytes, string mask)
    {
        var output = new byte[bytes.Length];
        for (int i = 0; i < output.Length; i++)
            output[i] = (byte)(bytes[i] ^ mask[i % mask.Length]);
        return output;
    }

    private static byte[] ReadRecord(byte[] file, int offset, int length)
    {
        var record = new byte[length];
        Array.Copy(file, offset, record, 0, length);
        return ScriptBlockReader.Read(record);
    }

    internal static Dictionary<string, string> ReadPairs(string input)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        using (var reader = new StringReader(input))
        {
            string row;
            while ((row = reader.ReadLine()) != null)
            {
                int separator = row.IndexOf('>');
                if (separator > 0)
                    result.TryAdd(row.Substring(0, separator), row.Substring(separator + 1));
            }
        }

        return result;
    }

    public static IEnumerable<string> Audit(string scriptPath, string metadataPath, string assemblyPath)
    {
        string mask;
        using (var metadata = File.OpenRead(metadataPath))
        using (var assembly = File.OpenRead(assemblyPath))
            mask = ReadTextMask(metadata, assembly);
        byte[] file = File.ReadAllBytes(scriptPath);

        // These four byte ranges were verified against the pinned build's resource index.
        byte[] original = ReadRecord(file, 12041369, 964867);
        string koreanText = StrictUtf8.GetString(Transform(original, mask));
        var korean = ReadPairs(koreanText);
        var chinese = ReadPairs(StrictUtf8.GetString(Transform(ReadRecord(file, 11556382, 484987), mask)));
        var skills = ReadPairs(StrictUtf8.GetString(Transform(ReadRecord(file, 9814524, 657975), mask)));
        var ui = ReadPairs(StrictUtf8.GetString(Transform(ReadRecord(file, 13111745, 76732), mask)));

        yield return $"common Korean={korean.Count} common Chinese={chinese.Count} shared keys={korean.Keys.Count(chinese.ContainsKey)}";
        yield return $"skill Korean={skills.Count} shared with common Chinese={skills.Keys.Count(chinese.ContainsKey)}";
        yield return $"ui Korean={ui.Count} shared with common Chinese={ui.Keys.Count(chinese.ContainsKey)}";

        const string key = "kUI_InventoryWindow_05";
        string originalLine = key + ">" + korean[key];
        string translatedLine = key + ">" + chinese[key];
        int position = koreanText.IndexOf(originalLine, StringComparison.Ordinal);
        if (position < 0 || position != koreanText.LastIndexOf(originalLine, StringComparison.Ordinal))
            throw new InvalidDataException("Expected exactly one test line.");
        if (StrictUtf8.GetByteCount(originalLine) != StrictUtf8.GetByteCount(translatedLine))
            throw new InvalidDataException("Test translation changes the encoded length.");

        string edited = koreanText.Remove(position, originalLine.Length).Insert(position, translatedLine);
        byte[] reEncoded = Transform(StrictUtf8.GetBytes(edited), mask);
        var verified = ReadPairs(StrictUtf8.GetString(Transform(reEncoded, mask)));
        int changedRows = korean.Count(pair => !verified.TryGetValue(pair.Key, out string value) || value != pair.Value);
        if (verified.Count != korean.Count || changedRows != 1 || verified[key] != chinese[key])
            throw new InvalidDataException("Round trip changed more than the intended text record.");

        int changedBytes = Enumerable.Range(0, original.Length).Count(i => original[i] != reEncoded[i]);
        yield return $"round trip {korean[key]} -> {verified[key]} bytes changed={changedBytes} records changed={changedRows}";
    }
}
