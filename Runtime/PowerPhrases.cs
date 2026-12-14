using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Nodes;

namespace StageTourCustomSongs;

// Native STSG has a single power phrase list per part. Keep the scan's
// default list intact and substitute alternates only on the playback copy.
internal sealed class PowerPhrases
{
    private static readonly string[] Tiers = { "Easy", "Medium", "Hard", "Expert" };
    private readonly Dictionary<(int, int), byte[]> lists = new();

    internal PowerPhrases(JsonObject variants)
    {
        for (int track = 4; track <= 6; ++track)
        for (int tier = 0; tier < Tiers.Length; ++tier)
        {
            if (variants[$"{track}.{Tiers[tier]}"] is not JsonValue value) continue;
            var bytes = Convert.FromBase64String(value.GetValue<string>());
            if (ListSize(bytes, long.MaxValue) != bytes.Length)
                throw new InvalidDataException("Unexpected data after power phrases.");
            lists[(track, tier)] = bytes;
        }
    }

    internal byte[][] Select(IEnumerable<(int Track, int Tier)> players)
    {
        // Players sharing a native part use the highest selected difficulty
        // on that part. A player on the default list must count as well.
        Span<int> chosen = stackalloc int[3] { -1, -1, -1 };
        foreach (var (track, tier) in players)
            if (track is >= 4 and <= 6 && tier is >= 0 and <= 3)
                chosen[track - 4] = Math.Max(chosen[track - 4], tier);
        byte[][] result = null;
        for (int i = 0; i < chosen.Length; ++i)
            if (lists.TryGetValue((i + 4, chosen[i]), out var list))
                (result ??= new byte[3][])[i] = list;
        return result;
    }

    private static int ListSize(ReadOnlySpan<byte> block, long end)
    {
        int count = BinaryPrimitives.ReadInt32LittleEndian(block);
        if ((uint)count > (block.Length - 4) / 2)
            throw new InvalidDataException("Invalid power phrase count.");
        int pos = 4;
        long start = 0;
        for (int i = 0; i < count; ++i)
        {
            start += ReadDelta(block, ref pos);
            int length = ReadDelta(block, ref pos);
            if (length == 0 || start > end - length)
                throw new InvalidDataException("Power phrase outside the playable timeline.");
        }
        return pos;
    }

    private static int ReadDelta(ReadOnlySpan<byte> bytes, ref int position)
    {
        int value = 0;
        for (int shift = 0; shift <= 28 && position < bytes.Length; shift += 7)
        {
            int b = bytes[position++];
            if (shift == 28 && b > 7) break;
            value |= (b & 127) << shift;
            if (b < 128) return value;
        }
        throw new InvalidDataException("Invalid power phrase timing.");
    }

    // The caller has already checked the chart header and ten track bounds.
    internal static byte[] ForPlayback(byte[] song, byte[][] selected, int limit)
    {
        const int header = 56;
        if (selected is null) return song;
        if (BinaryPrimitives.ReadInt64LittleEndian(song.AsSpan(24)) != header
            || BinaryPrimitives.ReadInt64LittleEndian(song.AsSpan(32)) != song.Length - header)
            throw new InvalidDataException("Expected a standalone chart.");
        long duration = BinaryPrimitives.ReadInt64LittleEndian(song.AsSpan(header + 12));
        var edits = new List<(int Header, int Size, int Original, byte[] Replacement)>();
        int next = header + 20, total = song.Length;
        for (int track = 0; track <= 6; ++track)
        {
            int start = next;
            int size = BinaryPrimitives.ReadInt32LittleEndian(song.AsSpan(start + 4));
            next = checked(start + 8 + size);
            if (track < 4 || selected[track - 4] is not { } replacement) continue;
            int original = ListSize(song.AsSpan(start + 8, size), duration);
            if (ListSize(replacement, duration) != replacement.Length)
                throw new InvalidDataException("Invalid replacement power list.");
            edits.Add((start, size, original, replacement));
            total = checked(total + replacement.Length - original);
        }
        if (total > limit) throw new InvalidDataException("Power phrases exceed the chart size limit.");
        var result = new byte[total];
        int src = 0, dst = 0;
        foreach (var edit in edits)
        {
            int count = edit.Header + 4 - src;
            Buffer.BlockCopy(song, src, result, dst, count);
            dst += count;
            BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(dst), edit.Size - edit.Original + edit.Replacement.Length);
            dst += 4;
            edit.Replacement.CopyTo(result, dst);
            dst += edit.Replacement.Length;
            src = edit.Header + 8 + edit.Original;
        }
        Buffer.BlockCopy(song, src, result, dst, song.Length - src);
        BinaryPrimitives.WriteInt64LittleEndian(result.AsSpan(32), total - header);
        return result;
    }
}
