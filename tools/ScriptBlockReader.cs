using System;
using System.IO;

internal static class ScriptBlockReader
{
    // Each indexed record contains one raw LZ4 block followed by its decoded size.
    public static byte[] Read(byte[] packed)
    {
        if (packed.Length < 5)
            throw new InvalidDataException("Script block is missing its size footer.");

        int end = packed.Length - 4;
        int size = BitConverter.ToInt32(packed, end);
        if (size < 0 || size > 16 * 1024 * 1024)
            throw new InvalidDataException("Unexpected decoded script block size.");

        var decoded = new byte[size];
        int position = 0;
        int written = 0;
        while (position < end)
        {
            int token = packed[position++];
            int literalLength = ReadLength(packed, ref position, end, token >> 4);
            if (literalLength > end - position || literalLength > size - written)
                throw new InvalidDataException("Script literal exceeds the block.");

            Array.Copy(packed, position, decoded, written, literalLength);
            position += literalLength;
            written += literalLength;
            if (position == end)
                break;

            if (end - position < 2)
                throw new InvalidDataException("Script match offset is incomplete.");

            int distance = packed[position] | (packed[position + 1] << 8);
            position += 2;
            int matchLength = 4 + ReadLength(packed, ref position, end, token & 15);
            if (distance <= 0 || distance > written || matchLength > size - written)
                throw new InvalidDataException("Script match exceeds the block.");

            for (int i = 0; i < matchLength; i++, written++)
                decoded[written] = decoded[written - distance];
        }

        if (written != size)
            throw new InvalidDataException("Decoded script block does not match its size footer.");

        return decoded;
    }

    private static int ReadLength(byte[] packed, ref int position, int end, int length)
    {
        if (length != 15)
            return length;

        int extension;
        do
        {
            if (position == end)
                throw new InvalidDataException("Script length extension is incomplete.");

            extension = packed[position++];
            length = checked(length + extension);
        } while (extension == 255);
        return length;
    }
}
