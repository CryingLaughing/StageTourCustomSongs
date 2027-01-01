using System;
using System.Buffers.Binary;
using System.IO;
using Reader = StageTourCustomSongs.PerformanceReader.Reader;

namespace StageTourCustomSongs;

// The importer preserves charge phrases and fills separately. Some drum
// charts supply only charge. Give those charts a native activation track
// on the playback copy, without changing the notes or the score revision.
internal static class DrumActivations
{
    // The caller has already validated the outer chart and track bounds.
    internal static byte[] ForPlayback(byte[] song, int tier, int limit)
    {
        const int header = 56;
        if ((uint)tier > 3 || BinaryPrimitives.ReadInt64LittleEndian(song.AsSpan(24)) != header
            || BinaryPrimitives.ReadInt64LittleEndian(song.AsSpan(32)) != song.Length - header)
            return song;

        int ppq = BinaryPrimitives.ReadInt32LittleEndian(song.AsSpan(header + 8));
        long duration = BinaryPrimitives.ReadInt64LittleEndian(song.AsSpan(header + 12));
        int cursor = header + 20;
        var sync = Track(song, ref cursor);
        var beats = Track(song, ref cursor);
        for (int i = 2; i < 6; ++i) Track(song, ref cursor);
        int sizeField = cursor + 4;
        var drums = Track(song, ref cursor);
        if (drums.IsEmpty || ppq <= 0 || duration <= 0) return song;

        var reader = new Reader(drums);
        int fillOffset = 0;
        for (int series = 0; series < 8; ++series)
        {
            if (series == 4) fillOffset = cursor - reader.Remaining;
            int count = reader.Count(2);
            if (series == 0 && count < 2) return song;
            if (series == 4 && count != 0) return song; // Preserve authored fills.
            for (int i = 0; i < count; ++i)
            {
                reader.Delta();
                reader.Delta();
            }
        }
        reader.SkipEvents(5); // Body
        reader.SkipEvents(1); // Pedal
        reader.SkipEvents(1); // Hi-hat
        for (int i = 0; i < tier; ++i) reader.SkipEvents(2);
        int notes = reader.Count(3);
        if (notes == 0) return song;

        var map = new TempoMap(sync, ppq);
        var bars = new Reader(beats);
        int beatCount = bars.Count(2, 1_000_000);
        long time = 0, previousBar = -1, previousNote = -1, nextNote = -1;
        // Keep the cached start-delta convention until NativePhrases runs.
        long lastStart = 0, lastEnd = 0;
        int skip = 0, countWritten = 0;
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data);
        for (int i = 0; i < beatCount; ++i)
        {
            time += bars.Delta();
            if (time >= duration) throw new InvalidDataException("Beat outside drum chart.");
            if (bars.Take(1)[0] != 0) continue;
            long bar = previousBar;
            previousBar = time;
            if (bar < 0) continue;
            if (skip > 0) { --skip; continue; }

            // Look either side of this downbeat. Compare chart ticks so the
            // tolerance follows tempo changes, even inside the search range.
            while (nextNote < time && notes > 0)
            {
                previousNote = nextNote;
                nextNote = Math.Max(0, previousNote) + reader.Delta();
                reader.Take(2);
                --notes;
            }
            long target = map.Tick(time);
            long end = nextNote;
            if (previousNote >= 0 && Math.Abs(map.Tick(previousNote) - target) <= Math.Abs(map.Tick(end) - target))
                end = previousNote;
            if (end <= lastEnd || end >= duration || Math.Abs(map.Tick(end) - target) > ppq / 2 + 1L)
                continue;

            // Stage Tour needs a positive interval leading into the marked
            // hit. Use the last half of the bar, ending on the actual note.
            long start = Math.Max(lastEnd, end - (time - bar) / 2);
            if (start >= end) continue;
            writer.Write7BitEncodedInt(checked((int)(start - lastStart)));
            writer.Write7BitEncodedInt(checked((int)(end - start)));
            ++countWritten;
            lastStart = start;
            lastEnd = end;
            skip = 3; // Next candidate four bars later. Retry misses after one.
        }
        if (countWritten == 0 || data.Length > limit - song.Length) return song;
        int added = (int)data.Length;
        var result = new byte[song.Length + added];
        song.AsSpan(0, fillOffset).CopyTo(result);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(fillOffset), countWritten);
        data.GetBuffer().AsSpan(0, added).CopyTo(result.AsSpan(fillOffset + 4));
        song.AsSpan(fillOffset + 4).CopyTo(result.AsSpan(fillOffset + 4 + added));
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(sizeField), drums.Length + added);
        BinaryPrimitives.WriteInt64LittleEndian(result.AsSpan(32), result.Length - header);
        return result;
    }

    private static ReadOnlySpan<byte> Track(byte[] song, ref int cursor)
    {
        int size = BinaryPrimitives.ReadInt32LittleEndian(song.AsSpan(cursor + 4));
        var track = song.AsSpan(cursor + 8, size);
        cursor += 8 + size;
        return track;
    }

    private sealed class TempoMap
    {
        private readonly (double Time, long Tick, double Period)[] changes;

        internal TempoMap(ReadOnlySpan<byte> sync, int ppq)
        {
            var reader = new Reader(sync);
            int count = reader.Count(5);
            if (count == 0) throw new InvalidDataException("Missing drum tempo.");
            changes = new (double, long, double)[count];
            long tick = 0;
            double time = 0, period = 0;
            for (int i = 0; i < count; ++i)
            {
                int delta = reader.Delta();
                tick += delta;
                time += delta * period;
                period = BinaryPrimitives.ReadInt32LittleEndian(reader.Take(4)) / (double)ppq;
                if (period <= 0 || (i == 0 && tick != 0)) throw new InvalidDataException("Invalid drum tempo.");
                changes[i] = (time, tick, period);
            }
        }

        internal long Tick(long time)
        {
            int lo = 0, hi = changes.Length;
            while (lo + 1 < hi)
            {
                int mid = (lo + hi) / 2;
                if (changes[mid].Time <= time) lo = mid;
                else hi = mid;
            }
            var change = changes[lo];
            return checked(change.Tick + (long)Math.Round((time - change.Time) / change.Period));
        }
    }
}
