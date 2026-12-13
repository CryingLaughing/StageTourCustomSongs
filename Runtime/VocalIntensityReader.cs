using System;
using System.Buffers.Binary;
using System.IO;

namespace StageTourCustomSongs;

// Read the scanner's solo vocal track once, before any display-specific lyric
// filtering. Empty lyric entries can still describe playable pitch changes.
internal ref struct ImportedVocalReader
{
    private const int MaxEntries = 500000;
    private const int MaxSyllables = 100000;
    private const int MaxTextBytes = 4096;

    internal readonly record struct Note(long Start, long End, int Phrase, byte Pitch, bool Slide)
    {
        internal bool IsTalkie => Pitch == 0;
    }

    internal readonly (long Start, long End)[] Phrases;
    internal readonly long Duration;
    internal readonly int Count;
    internal Note Current { get; private set; }
    internal ReadOnlySpan<byte> Lyric { get; private set; }
    private Reader lyrics, points;
    private int index, phrase;
    private long time;

    internal ImportedVocalReader(ReadOnlySpan<byte> chart)
    {
        this = default;
        if (chart.Length < 20 || !chart[..4].SequenceEqual("STct"u8)
            || BinaryPrimitives.ReadInt32LittleEndian(chart[4..]) != 26110701)
            return;
        Duration = BinaryPrimitives.ReadInt64LittleEndian(chart[12..]);
        var tracks = chart[20..];
        // Scanner layout: the eighth STtk block is lead vocals.
        for (int i = 0; i <= 7; ++i)
        {
            if (tracks.Length < 8 || !tracks[..4].SequenceEqual("STtk"u8))
                throw new InvalidDataException("Missing compiled track.");
            int size = BinaryPrimitives.ReadInt32LittleEndian(tracks[4..]);
            if ((uint)size > (uint)(tracks.Length - 8))
                throw new InvalidDataException("Invalid compiled track size.");
            if (i == 7)
            {
                if (size == 0) return;
                points = new Reader(tracks.Slice(8, size));
                break;
            }
            tracks = tracks[(8 + size)..];
        }

        Phrases = new (long Start, long End)[points.Count(MaxSyllables)];
        long last = 0;
        for (int p = 0; p < Phrases.Length; ++p)
        {
            long left = last + points.Delta();
            last = left + points.Delta();
            points.Take(1);
            Phrases[p] = (left, last);
        }
        points.SkipSeries(true, true); // Secondary phrases
        points.SkipSeries(true);       // Range shifts
        points.SkipSeries(false);      // Lyric shifts
        points.SkipSeries(true);       // Power windows
        points.SkipSeries(true);       // Power phrases
        points.Take(4);                 // Tuning
        Count = points.Count(MaxSyllables);
        lyrics = points;
        for (int i = 0; i < Count; ++i)
        {
            points.Delta();
            int length = points.Delta();
            if (length > MaxTextBytes) throw new InvalidDataException("Oversized lyric.");
            points.Take(length);
        }
        if (points.Count() != 2 * Count)
            throw new InvalidDataException("Expected two vocal pitch points per lyric.");
        if (Count == 0) CheckEnd();
    }

    internal bool MoveNext()
    {
        if (index >= Count) return false;
        time += lyrics.Delta();
        Lyric = lyrics.Take(lyrics.Delta());
        long start = Current.End + points.Delta();
        byte onset = points.Take(1)[0];
        long end = start + points.Delta();
        byte release = points.Take(1)[0];
        while (phrase < Phrases.Length && start >= Phrases[phrase].End) ++phrase;
        if (time != start || (onset & 128) == 0 || start >= end || end > Duration || phrase >= Phrases.Length
            || start < Phrases[phrase].Start || end > Phrases[phrase].End)
            throw new InvalidDataException("Invalid lyric timing.");
        Current = new Note(start, end, phrase, (byte)(onset & 127), (release & 128) != 0);
        if (++index == Count) CheckEnd();
        return true;
    }

    private void CheckEnd()
    {
        // The scanner writes empty percussion, percussion sounds and key signatures.
        if (points.Count() != 0 || points.Count() != 0 || points.Count() != 0 || !points.AtEnd)
            throw new InvalidDataException("Unexpected data after the vocal pitch points.");
    }

    private ref struct Reader
    {
        private ReadOnlySpan<byte> rest;
        internal bool AtEnd => rest.IsEmpty;
        internal Reader(ReadOnlySpan<byte> data) => rest = data;
        internal ReadOnlySpan<byte> Take(int size)
        {
            if ((uint)size > (uint)rest.Length)
                throw new InvalidDataException("Truncated vocal track.");
            var value = rest[..size];
            rest = rest[size..];
            return value;
        }
        internal int Count(int limit = MaxEntries)
        {
            int n = BinaryPrimitives.ReadInt32LittleEndian(Take(4));
            if ((uint)n > (uint)Math.Min(limit, rest.Length))
                throw new InvalidDataException("Invalid vocal entry count.");
            return n;
        }
        internal int Delta()
        {
            int result = 0;
            for (int shift = 0; shift <= 28; shift += 7)
            {
                byte b = Take(1)[0];
                if (shift == 28 && b > 7) break;
                result |= (b & 127) << shift;
                if (b < 128) return result;
            }
            throw new InvalidDataException("Invalid vocal delta.");
        }
        internal void SkipSeries(bool ranges, bool typed = false)
        {
            for (int left = Count(); left > 0; --left)
            {
                Delta();
                if (ranges) Delta();
                if (typed) Take(1);
            }
        }
    }
}
