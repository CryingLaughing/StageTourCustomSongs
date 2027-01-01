using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace StageTourCustomSongs;

// One band timeline for all players. Offsets are relative to the STct header
// and times are in microseconds. No chart or audio files are opened here.
internal sealed partial class PerformanceReader
{
    internal readonly record struct Note(long Start, long End, byte Lanes);
    internal readonly long Duration;
    internal readonly int[] Headers = new int[10];
    internal readonly int[] HandOffsets = { -1, -1 };
    internal readonly List<Note>[] Parts = { new(), new(), new(), new() };
    internal readonly List<(long Start, long End)>[] Solos = { new(), new(), new(), new() };
    internal long[] Beats { get; private set; }
    internal bool[] Downbeats { get; private set; } = Array.Empty<bool>();
    internal long[] Sections { get; private set; }
    internal PerformanceLighting.Section[] SectionKinds { get; private set; } = Array.Empty<PerformanceLighting.Section>();

    internal string[] SectionLabels { get; private set; } = Array.Empty<string>();

    private PerformanceReader(long duration) => Duration = duration;

    internal static PerformanceReader Read(ReadOnlySpan<byte> chart)
    {
        if (chart.Length < 20 || !chart[..4].SequenceEqual("STct"u8)
            || BinaryPrimitives.ReadInt32LittleEndian(chart[4..]) != 26110701
            || BinaryPrimitives.ReadInt32LittleEndian(chart[8..]) <= 0)
            throw new InvalidDataException("Invalid performance chart header.");
        long duration = BinaryPrimitives.ReadInt64LittleEndian(chart[12..]);
        if (duration <= 0 || duration > int.MaxValue * 1000L)
            throw new InvalidDataException("Invalid performance duration.");

        var result = new PerformanceReader(duration);
        int offset = 20;
        for (int i = 0; i < result.Headers.Length; ++i)
        {
            result.Headers[i] = offset;
            var header = chart[offset..];
            if (header.Length < 8 || !header[..4].SequenceEqual("STtk"u8))
                throw new InvalidDataException("Missing performance track.");
            int size = BinaryPrimitives.ReadInt32LittleEndian(header[4..]);
            if ((uint)size > (uint)(header.Length - 8))
                throw new InvalidDataException("Invalid performance track size.");
            if (i == 3 && size != 0) return null; // Never replace an authored venue.
            offset += 8 + size;
        }
        if (offset != chart.Length)
            throw new InvalidDataException("Unexpected data after performance tracks.");

        result.Beats = result.Markers(result.Track(chart, 1), false);
        result.Sections = result.Markers(result.Track(chart, 2), true);
        for (int part = 0; part < 3; ++part)
            result.Instrument(result.Track(chart, part + 4), part);
        if (!result.Track(chart, 7).IsEmpty)
        {
            var vocals = new ImportedVocalReader(chart);
            while (vocals.MoveNext())
                result.Parts[3].Add(new Note(vocals.Current.Start, vocals.Current.End, 1));
        }
        return result;
    }

    private ReadOnlySpan<byte> Track(ReadOnlySpan<byte> chart, int index) =>
        chart[(Headers[index] + 8)..Headers[index + 1]];

    private long[] Markers(ReadOnlySpan<byte> track, bool sections)
    {
        if (track.IsEmpty) return Array.Empty<long>();
        var reader = new Reader(track);
        var markers = new long[reader.Count(2, 1_000_000)];
        if (sections)
        {
            SectionKinds = new PerformanceLighting.Section[markers.Length];
            if (markers.Length <= PerformanceMood.MaxSections)
                SectionLabels = new string[markers.Length];
        }
        else Downbeats = new bool[markers.Length];
        long time = 0;
        for (int i = 0; i < markers.Length; ++i)
        {
            time += reader.Delta();
            if (time >= Duration || (!sections && i > 0 && time == markers[i - 1]))
                throw new InvalidDataException("Invalid performance marker time.");
            markers[i] = time;
            if (sections)
            {
                SectionKinds[i] = PerformanceLighting.Classify(reader.Take(reader.Delta()), out var label);
                if (SectionLabels.Length != 0) SectionLabels[i] = label;
            }
            else Downbeats[i] = reader.Take(1)[0] == 0;
        }
        reader.Finish();
        return markers;
    }

    private int drumBodyStart;

    // Substitute only the matching generic frontbeat in the drummer's
    // private view. Preserve the chart, fills, speed, pedals and hi-hats.
    internal byte[] DrumView(ReadOnlySpan<byte> chart, PerformanceDirections directions)
    {
        if (drumBodyStart == 0) return null;
        var track = Track(chart, 6);
        if (directions == null || directions.HammerBlasts.Count == 0)
            return SeparateRolls(track, directions);
        var body = new Reader(track[drumBodyStart..]);
        byte[] copy = null;
        int count = body.Count(6);
        long at = count == 0 ? 0 : body.Delta();
        for (int i = 0; i < count; ++i)
        {
            int index = track.Length - body.Remaining;
            var cue = body.Take(5);
            long next = i + 1 < count ? at + body.Delta() : Duration;
            if (cue[0] is 15 or 16 && BinaryPrimitives.ReadSingleLittleEndian(cue[1..]) == 1f &&
                directions.HammerBlasts.TryGetValue(at, out var blast) &&
                blast.Clip == cue[0] + 14 && next > blast.Fourth && next <= blast.Until)
            {
                copy ??= track.ToArray();
                copy[index] = blast.Clip;
            }
            at = next;
        }
        return SeparateRolls(copy == null ? track : copy, directions) ?? copy;
    }

    private void Instrument(ReadOnlySpan<byte> track, int part)
    {
        if (track.IsEmpty) return;
        var reader = new Reader(track);
        bool drums = part == 2;
        // Both formats store power first and solos second.
        for (int series = 0; series < (drums ? 8 : 4); ++series)
        {
            long start = 0;
            for (int left = reader.Count(2); left > 0; --left)
            {
                start += reader.Delta();
                long end = start + reader.Delta();
                if (end <= start || end > Duration)
                    throw new InvalidDataException("Invalid performance phrase.");
                if (series == 1) Solos[part].Add((start, end));
            }
        }
        if (drums)
        {
            drumBodyStart = track.Length - reader.Remaining;
            reader.SkipEvents(5); // Body
            reader.SkipEvents(1); // Pedal
            reader.SkipEvents(1); // Hi-hat
        }
        else
        {
            int offset = Headers[part + 4] + 8 + track.Length - reader.Remaining;
            if (reader.SkipEvents(1) == 0) HandOffsets[part] = offset;
            if (reader.Count(1) != 0)
                throw new InvalidDataException("Unexpected stem changes in imported guitar track.");
        }

        // Tiers are ordered Easy to Expert. Reuse the same buffer and only
        // replace the previous tier when the next one has actual notes.
        var notes = Parts[part];
        for (int tier = 0; tier < 4; ++tier)
        {
            int count = reader.Count(3);
            if (count == 0) continue;
            notes.Clear();
            notes.EnsureCapacity(count);
            long start = 0;
            for (int i = 0; i < count; ++i)
            {
                start += reader.Delta();
                byte lanes = reader.Take(1)[0];
                long end = start;
                if (drums) reader.Take(1); // Dynamics
                else
                {
                    lanes &= 0x3f; // Strip strum, HOPO and tap flags.
                    end += reader.Delta();
                }
                if (lanes == 0 || start >= Duration || end > Duration)
                    throw new InvalidDataException("Invalid performance note.");
                // Each sustain length of a chord is encoded separately.
                if (notes.Count > 0 && notes[^1].Start == start)
                {
                    var prior = notes[^1];
                    notes[^1] = new Note(start, Math.Max(prior.End, end), (byte)(prior.Lanes | lanes));
                }
                else notes.Add(new Note(start, end, lanes));
            }
        }
        if (drums) reader.SkipEvents(1); // Expert flags
        reader.Finish();
    }

    internal ref struct Reader
    {
        private ReadOnlySpan<byte> rest;
        internal Reader(ReadOnlySpan<byte> track) => rest = track;
        internal int Remaining => rest.Length;
        internal ReadOnlySpan<byte> Take(int size)
        {
            if ((uint)size > (uint)rest.Length)
                throw new InvalidDataException("Truncated performance track.");
            var value = rest[..size];
            rest = rest[size..];
            return value;
        }
        internal int Count(int minBytes, int limit = 500_000)
        {
            int count = BinaryPrimitives.ReadInt32LittleEndian(Take(4));
            if ((uint)count > (uint)Math.Min(limit, rest.Length / minBytes))
                throw new InvalidDataException("Invalid performance entry count.");
            return count;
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
            throw new InvalidDataException("Invalid performance delta.");
        }
        internal int SkipEvents(int width)
        {
            int count = Count(1 + width);
            for (int i = 0; i < count; ++i)
            {
                Delta();
                Take(width);
            }
            return count;
        }
        internal void Finish()
        {
            if (!rest.IsEmpty) throw new InvalidDataException("Unexpected data after performance events.");
        }
    }
}
