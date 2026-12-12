using System;
using System.Buffers.Binary;

namespace StageTourCustomSongs;

internal static class LipDictionary
{
    private const string ResourceName = "StageTourCustomSongs.Pronunciation";
    private const int HeaderBytes = 12;
    private const int WordsPerBlock = 16;
    private const int RecordHeaderBytes = 3;
    private const int MaxResourceBytes = 4 * 1024 * 1024;
    private const uint FileMagic = 0x3144504c; // LPD1

    private static class Resource
    {
        internal static readonly byte[] Bytes = ReadPronunciations();
    }

    internal static byte[] Lookup(string lowerCaseWord)
    {
        if (string.IsNullOrEmpty(lowerCaseWord))
            return null;

        var data = Resource.Bytes.AsSpan();
        if (data.IsEmpty)
            return null;
        var wordCount = ReadInt32(data, 4);
        var maxWord = ReadInt32(data, 8);
        if (lowerCaseWord.Length > maxWord)
            return null;

        var blocks = (wordCount + WordsPerBlock - 1) / WordsPerBlock;
        var block = FindBlock(data, lowerCaseWord, blocks);
        if (block < 0)
            return null;

        var position = BlockOffset(data, block);
        var end = block + 1 < blocks ? BlockOffset(data, block + 1) : data.Length;
        var records = Math.Min(WordsPerBlock, wordCount - block * WordsPerBlock);
        Span<byte> key = stackalloc byte[maxWord];
        var keyLength = 0;
        for (var record = 0; record < records; record++)
        {
            if (end - position < RecordHeaderBytes)
                return null;
            var prefix = data[position++];
            var suffix = data[position++];
            var phones = data[position++];
            var phoneBytes = (phones * 5 + 7) / 8;
            if (prefix > keyLength || prefix + suffix > key.Length || suffix + phoneBytes > end - position)
                return null;

            data.Slice(position, suffix).CopyTo(key[prefix..]);
            keyLength = prefix + suffix;
            position += suffix;
            var comparison = CompareWord(lowerCaseWord, key[..keyLength]);
            if (comparison == 0)
                return DecodePhones(data.Slice(position, phoneBytes), phones);
            if (comparison < 0)
                return null;
            position += phoneBytes;
        }
        return null;
    }

    private static int FindBlock(ReadOnlySpan<byte> data, string word, int blocks)
    {
        var low = 0;
        var high = blocks;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            var start = BlockOffset(data, middle);
            var key = data.Slice(start + RecordHeaderBytes, data[start + 1]);
            if (CompareWord(word, key) < 0)
                high = middle;
            else
                low = middle + 1;
        }
        return low - 1;
    }

    private static int CompareWord(string word, ReadOnlySpan<byte> key)
    {
        for (var index = 0; index < Math.Min(word.Length, key.Length); index++)
        {
            var difference = word[index] - key[index];
            if (difference != 0)
                return difference;
        }
        return word.Length - key.Length;
    }

    private static byte[] DecodePhones(ReadOnlySpan<byte> packed, int count)
    {
        var phones = new byte[count];
        var bitBuffer = 0;
        var bitsAvailable = 0;
        var offset = 0;
        for (var index = 0; index < count; index++)
        {
            if (bitsAvailable < 5)
            {
                bitBuffer |= packed[offset++] << bitsAvailable;
                bitsAvailable += 8;
            }
            phones[index] = (byte)(bitBuffer & 31);
            bitBuffer >>= 5;
            bitsAvailable -= 5;
        }
        return phones;
    }

    private static int ReadInt32(ReadOnlySpan<byte> data, int offset)
        => BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset, 4));

    private static int BlockOffset(ReadOnlySpan<byte> data, int block)
        => ReadInt32(data, HeaderBytes + 4 * block);

    private static byte[] ReadPronunciations()
    {
        using var asset = typeof(LipDictionary).Assembly.GetManifestResourceStream(ResourceName);
        if (asset is null || asset.Length is < HeaderBytes or > MaxResourceBytes)
            return Array.Empty<byte>();

        var bytes = new byte[(int)asset.Length];
        var offset = 0;
        while (offset < bytes.Length)
        {
            var count = asset.Read(bytes, offset, bytes.Length - offset);
            if (count == 0)
                return Array.Empty<byte>();
            offset += count;
        }
        var data = bytes.AsSpan();
        if (BinaryPrimitives.ReadUInt32LittleEndian(data) != FileMagic)
            return Array.Empty<byte>();

        var wordCount = ReadInt32(data, 4);
        var maxWord = ReadInt32(data, 8);
        if (wordCount <= 0 || wordCount > bytes.Length || maxWord is < 1 or > 255)
            return Array.Empty<byte>();
        var blocks = (wordCount + WordsPerBlock - 1) / WordsPerBlock;
        var firstRecord = HeaderBytes + 4 * blocks;
        if (firstRecord >= bytes.Length)
            return Array.Empty<byte>();

        var previous = firstRecord - 1;
        for (var block = 0; block < blocks; block++)
        {
            var position = BlockOffset(data, block);
            if (position <= previous || position > data.Length - RecordHeaderBytes)
                return Array.Empty<byte>();
            if (data[position] != 0 || data[position + 1] is 0 || data[position + 1] > maxWord
                || data[position + 1] > data.Length - position - RecordHeaderBytes)
                return Array.Empty<byte>();
            previous = position;
        }
        return bytes;
    }
}
