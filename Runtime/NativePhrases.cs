using System;
using System.Buffers.Binary;
using System.IO;
using Reader = StageTourCustomSongs.PerformanceReader.Reader;

namespace StageTourCustomSongs;

// Scans and our analysis tools use start-to-start deltas. Stage Tour's
// LoadPhraseList advances past the duration before reading the next gap.
// Translate once, after all edits, only on copies sent to the game's decoder.
internal static class NativePhrases
{
    private const int Header = 56;

    internal static byte[] ForPlayback(byte[] song, int limit)
    {
        if (BinaryPrimitives.ReadInt64LittleEndian(song.AsSpan(24)) != Header
            || BinaryPrimitives.ReadInt64LittleEndian(song.AsSpan(32)) != song.Length - Header)
            return song;

        // Only rewrite the leading range lists. Note onsets (including
        // sustains), animation and beat markers use the previous start.
        // Vocal ranges already use end-relative gaps in the cache.
        Span<(int Offset, int Old, int New)> edits = stackalloc (int, int, int)[3];
        using var ranges = new MemoryStream();
        using var writer = new BinaryWriter(ranges);
        int cursor = Header + 20, size = song.Length, count = 0;
        for (int part = 0; part <= 6; ++part)
        {
            int length = BinaryPrimitives.ReadInt32LittleEndian(song.AsSpan(cursor + 4));
            int offset = cursor + 8;
            var track = song.AsSpan(offset, length);
            cursor = offset + length;
            if (part < 4 || track.IsEmpty) continue;
            int start = (int)ranges.Length;
            int old = WriteRanges(writer, track, part == 6 ? 8 : 4);
            int written = (int)ranges.Length - start;
            if (old == written && track[..old].SequenceEqual(ranges.GetBuffer().AsSpan(start, written)))
            {
                ranges.SetLength(start);
                continue;
            }
            edits[count++] = (offset, old, written);
            size = checked(size - old + written);
        }
        if (count == 0) return song;
        if (size > limit) throw new InvalidDataException("Native phrases exceed the chart size limit.");

        var result = new byte[size];
        int src = 0, dst = 0, pos = 0;
        foreach (var edit in edits[..count])
        {
            int prefix = edit.Offset - src;
            song.AsSpan(src, prefix).CopyTo(result.AsSpan(dst));
            dst += prefix;
            int length = BinaryPrimitives.ReadInt32LittleEndian(song.AsSpan(edit.Offset - 4));
            BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(dst - 4), length - edit.Old + edit.New);
            ranges.GetBuffer().AsSpan(pos, edit.New).CopyTo(result.AsSpan(dst));
            pos += edit.New;
            dst += edit.New;
            src = edit.Offset + edit.Old;
        }
        song.AsSpan(src).CopyTo(result.AsSpan(dst));
        BinaryPrimitives.WriteInt64LittleEndian(result.AsSpan(32), size - Header);
        return result;
    }

    // The drummer can receive an independent track with extra movement cues.
    internal static byte[] DrumView(byte[] track)
    {
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data);
        int old = WriteRanges(writer, track, 8);
        if (track.AsSpan(0, old).SequenceEqual(data.GetBuffer().AsSpan(0, (int)data.Length))) return track;
        writer.Write(track.AsSpan(old));
        return data.ToArray();
    }

    private static int WriteRanges(BinaryWriter writer, ReadOnlySpan<byte> track, int lists)
    {
        var reader = new Reader(track);
        for (int i = 0; i < lists; ++i)
        {
            int count = reader.Count(2);
            writer.Write(count);
            int previousLength = 0;
            for (int j = 0; j < count; ++j)
            {
                // Native gaps are signed. Preserve overlapping phrases exactly.
                int gap = reader.Delta() - previousLength;
                previousLength = reader.Delta();
                writer.Write7BitEncodedInt(gap);
                writer.Write7BitEncodedInt(previousLength);
            }
        }
        return track.Length - reader.Remaining;
    }
}
