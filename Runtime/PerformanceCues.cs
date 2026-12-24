using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace StageTourCustomSongs;

// Only the playback copy gets stage directions. The game's camera manager
// chooses actual shots, and its cut events let performers switch body clips.
internal static class PerformanceCues
{
    private const int All = 15; // PerformerKindFlag: guitar, bass, drums, vocals.
    private const int MaxCuts = 100000;

    internal static byte[] ForPlayback(byte[] song, int offset, int length, int limit, out PerformanceBand band,
        List<PerformanceReader.Note> lyricActivity = null, string genre = null,
        PerformanceDirections directions = null)
    {
        band = null;
        // Scanned packages contain a standalone chart. Never displace other
        // payloads or overwrite existing venue directions.
        if (offset != 56 || length != song.Length - offset) return song;
        var reader = PerformanceReader.Read(song.AsSpan(offset, length));
        if (reader is null) return song;
        // Gaps beyond the native delta limit only affect extra performers.
        try
        {
            band = PerformanceBand.Create(reader);
            if (reader.DrumView(song.AsSpan(offset, length), directions) is { } drums)
            {
                band ??= new PerformanceBand();
                band.Tracks[2] = drums;
            }
        }
        catch (OverflowException) { }
        // A lyric-only singer affects framing, never playable tracks or lighting.
        if (reader.Headers[8] != reader.Headers[7] + 8 ||
            BinaryPrimitives.ReadInt64LittleEndian(song.AsSpan(40)) != -1 ||
            BinaryPrimitives.ReadInt64LittleEndian(song.AsSpan(48)) != 0)
            lyricActivity = null;
        var venue = Venue(reader, lyricActivity, genre, directions);
        var edits = new List<(int Track, int Position, int Remove, byte[] Data)>(3);
        if (venue is not null)
            edits.Add((3, reader.Headers[3] + 8, 0, venue));
        for (int i = 0; i < 2; ++i)
            if (reader.HandOffsets[i] >= 0 && PerformanceHands.Generate(reader.Parts[i]) is { } hand)
                edits.Add((4 + i, reader.HandOffsets[i], 4, hand));
        if (edits.Count == 0) return song;

        int total = song.Length;
        foreach (var edit in edits) total = checked(total + edit.Data.Length - edit.Remove);
        if (total > limit) return song;
        var result = new byte[total];
        int src = 0, dst = 0;
        foreach (var edit in edits)
        {
            int size = offset + reader.Headers[edit.Track] + 4;
            int count = offset + edit.Position - src;
            Buffer.BlockCopy(song, src, result, dst, count);
            int before = BinaryPrimitives.ReadInt32LittleEndian(song.AsSpan(size));
            BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(dst + size - src), before + edit.Data.Length - edit.Remove);
            src += count + edit.Remove;
            dst += count;
            edit.Data.CopyTo(result, dst);
            dst += edit.Data.Length;
        }
        Buffer.BlockCopy(song, src, result, dst, song.Length - src);
        BinaryPrimitives.WriteInt64LittleEndian(result.AsSpan(32), total - offset);
        return result;
    }

    private static byte[] Venue(PerformanceReader chart, List<PerformanceReader.Note> lyricActivity, string genre,
        PerformanceDirections directions)
    {
        // Pick times on the beat grid, not a fixed number of beats. This keeps
        // slow intros moving and very fast passages from becoming a strobe.
        var cuts = new List<long>();
        var random = new Random(unchecked((int)chart.Duration ^ chart.Beats.Length));
        long time = 0;
        while (time + 2_500_000 < chart.Duration)
        {
            long target = time + 1_450_000 + random.Next(850_000) + random.Next(1_000_000);
            long next = Snap(chart.Beats, target, 300_000, halfBeats: true);
            next = Snap(chart.Sections, next, 400_000, halfBeats: false);
            if (next < time + 1_250_000) next = target;
            if (next + 1_200_000 > chart.Duration) break;
            if (cuts.Count == MaxCuts) return null;
            cuts.Add(next);
            time = next;
        }
        if (cuts.Count == 0) return null;
        AlignCuts(cuts, chart);
        if (directions != null) cuts = directions.MergeCuts(cuts, chart.Duration);

        var priorities = new Flags();
        var avoidances = new Flags();
        var noteIndex = new int[4];
        var soloIndex = new int[3];
        var soloUntil = new long[3];
        var soundingUntil = new long[4];
        int nextFocus = 0, lastFocus = -2, lastSinger = -5;
        const int singer = 8;
        for (int i = 0; i < cuts.Count; ++i)
        {
            long start = cuts[i];
            long end = i + 1 < cuts.Count ? cuts[i + 1] : chart.Duration;
            long lookAhead = start + Math.Min(1_000_000, (end - start) / 2);
            int playing = 0, solo = 0, soloEntry = 0;
            for (int part = 0; part < 4; ++part)
            {
                var notes = part == 3 && lyricActivity != null ? lyricActivity : chart.Parts[part];
                while (noteIndex[part] < notes.Count && notes[noteIndex[part]].Start <= lookAhead)
                {
                    var note = notes[noteIndex[part]++];
                    soundingUntil[part] = Math.Max(soundingUntil[part], note.End);
                }
                // Allow a brief gap between attacks, and keep held notes in view.
                if (soundingUntil[part] + 250_000 < start) continue;
                playing |= 1 << part;
                if (part == 3) continue; // Only instrument tracks carry solos.
                var solos = chart.Solos[part];
                while (soloIndex[part] < solos.Count && solos[soloIndex[part]].Start <= lookAhead)
                {
                    var phrase = solos[soloIndex[part]++];
                    soloUntil[part] = Math.Max(soloUntil[part], phrase.End);
                    if (phrase.Start == start) soloEntry |= 1 << part;
                }
                if (soloUntil[part] > start) solo |= 1 << part;
            }

            // Reserve most cuts for native variety (including stage and crowd).
            // A solo entrance takes precedence even after a recent close-up.
            // Give singing its own turn without interrupting the instrument rotation.
            int focus = 0;
            if (directions != null && directions.Shots.TryGetValue(start, out int preferred))
            {
                focus = preferred & playing;
                if (focus == playing && (focus & (focus - 1)) != 0) focus = 0;
                if ((focus & singer) != 0) lastSinger = i;
            }
            else if (solo == 0 && (playing & singer) != 0 && soundingUntil[3] >= start &&
                i - lastSinger >= 5 && i - lastFocus >= 2)
            {
                focus = singer;
                lastSinger = i;
            }
            else if (soloEntry != 0 || ((playing & ~singer) != 0 && i - lastFocus >= (solo != 0 ? 2 : 3)))
            {
                int candidates = soloEntry != 0 ? soloEntry : solo != 0 ? solo : playing;
                while ((candidates & (1 << nextFocus)) == 0) nextFocus = (nextFocus + 1) % 3;
                focus = 1 << nextFocus;
                nextFocus = (nextFocus + 1) % 3;
            }
            if (focus != 0) lastFocus = i;
            priorities.Change(start, focus);
            avoidances.Change(start, All ^ playing);
        }

        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(cuts.Count);
        long previous = 0;
        foreach (long cut in cuts)
        {
            writer.Write7BitEncodedInt(checked((int)(cut - previous)));
            writer.Write(0); // No named shots. Let the selected venue choose.
            previous = cut;
        }
        PerformanceLighting.Write(chart, writer, directions);
        PerformanceDirections.WriteEffects(writer, directions, chart.Duration);
        priorities.Write(writer);
        avoidances.Write(writer);
        writer.Write(0); // Spotlights
        writer.Write(0); // Sing-alongs
        PerformanceMood.Write(chart, genre, writer);
        return stream.ToArray();
    }

    // Reposition nearby cuts rather than adding more. Reserve solo entrances
    // first so a nearby section cannot pull the shot away from the solo.
    private static void AlignCuts(List<long> cuts, PerformanceReader chart)
    {
        const long gap = 1_000_000;
        var reserved = new bool[cuts.Count];
        foreach (var solos in chart.Solos)
            foreach (var solo in solos) Align(solo.Start, 1_200_000);
        foreach (long section in chart.Sections) Align(section, 900_000);

        void Align(long time, long limit)
        {
            if (time < gap || time > chart.Duration - gap) return;
            int index = cuts.BinarySearch(time);
            if (index >= 0)
            {
                reserved[index] = true;
                return;
            }
            int right = ~index, left = right - 1;
            int closest = right == cuts.Count || (left >= 0 && time - cuts[left] <= cuts[right] - time)
                ? left : right;
            if (!Move(closest, time, limit)) Move(closest == left ? right : left, time, limit);
        }

        bool Move(int i, long time, long limit)
        {
            if ((uint)i >= (uint)cuts.Count || reserved[i] || Math.Abs(cuts[i] - time) > limit ||
                (i > 0 && time - cuts[i - 1] < gap) ||
                (i + 1 < cuts.Count && cuts[i + 1] - time < gap)) return false;
            cuts[i] = time;
            reserved[i] = true;
            return true;
        }
    }

    private static long Snap(long[] grid, long target, long tolerance, bool halfBeats)
    {
        int index = Array.BinarySearch(grid, target);
        if (index >= 0 || grid.Length == 0) return target;
        index = ~index;
        long best = index < grid.Length ? grid[index] : grid[^1];
        if (index > 0)
        {
            long left = grid[index - 1];
            if (halfBeats && index < grid.Length && best - left < 2_000_000)
            {
                long mid = left + (best - left) / 2;
                if (Math.Abs(mid - target) < Math.Abs(best - target)) best = mid;
            }
            if (target - left < Math.Abs(best - target)) best = left;
        }
        return Math.Abs(best - target) <= tolerance ? best : target;
    }

    private sealed class Flags
    {
        private readonly List<(int Delta, byte Mask)> events = new();
        private long previous;

        internal void Change(long time, int mask)
        {
            // Native flags persist until changed. Refresh before the delta
            // would overflow a signed 7-bit encoded integer on long songs.
            int current = events.Count == 0 ? 0 : events[^1].Mask;
            if (mask == current && time - previous < 2_000_000_000) return;
            events.Add((checked((int)(time - previous)), (byte)mask));
            previous = time;
        }

        internal void Write(BinaryWriter writer)
        {
            writer.Write(events.Count);
            foreach (var e in events)
            {
                writer.Write7BitEncodedInt(e.Delta);
                writer.Write(e.Mask);
            }
        }
    }
}
