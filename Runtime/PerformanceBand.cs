using System;
using System.Collections.Generic;
using System.IO;

namespace StageTourCustomSongs;

// These blocks are inputs to the venue's animation controllers only. Putting
// even a body cue on the playable chart can make a missing part look available.
internal sealed class PerformanceBand
{
    internal readonly byte[][] Tracks = new byte[3][];
    private const int MaxPulses = 100_000;
    private const byte Backbeat = 3, BusyBackbeat = 11, Idle = 200;

    internal static PerformanceBand Create(PerformanceReader chart)
    {
        // Also preserve non-playable blocks containing only authored cues.
        bool Missing(int part) => chart.Headers[5 + part] == chart.Headers[4 + part] + 8;
        if (!Missing(0) && !Missing(1) && !Missing(2)) return null;

        var beats = chart.Beats;
        var pulses = new List<long>();
        var positions = new List<(long, byte)>();
        var body = new List<(long, byte)>();
        var kicks = new List<long>();
        var next = new int[4];
        int section = 0;
        var kind = PerformanceLighting.Section.Other;
        long until = -1;
        int count = 0;
        for (int i = 0; i < beats.Length; ++i)
        {
            long t = beats[i];
            long upcoming = long.MaxValue;
            for (int part = 0; part < next.Length; ++part)
            {
                var notes = chart.Parts[part];
                while (next[part] < notes.Count && notes[next[part]].Start <= t + 100_000)
                    until = Math.Max(until, notes[next[part]++].End);
                if (next[part] < notes.Count)
                    upcoming = Math.Min(upcoming, notes[next[part]].Start);
            }

            // Bridge short spaces between attacks. Leave the count-in, long
            // rests across the whole chart and the tail of the song quiet.
            if (until < 0 || (t > until + 200_000 && upcoming - until > 4_000_000))
            {
                if (count != 0) body.Add((t, Idle));
                count = 0;
                continue;
            }
            // Don't try to strum every subdivision on very fast grids.
            if (pulses.Count > 0 && t - pulses[^1] < 200_000) continue;
            if (pulses.Count == MaxPulses) return null;
            if (Missing(2) && count % 8 == 0)
            {
                while (section < chart.Sections.Length && chart.Sections[section] <= t)
                    kind = chart.SectionKinds[section++];
                // Follow the busiest fretted part. Chords count as a single
                // attack and two players doubling a riff do not double its speed.
                int end = Math.Min(i + 8, beats.Length);
                long stop = end < beats.Length ? beats[end] : chart.Duration;
                int attacks = 0;
                for (int part = 0; part < 2; ++part)
                {
                    var notes = chart.Parts[part];
                    int j = next[part];
                    while (j > 0 && notes[j - 1].Start >= t) --j;
                    int first = j;
                    while (j < notes.Count && notes[j].Start < stop) ++j;
                    attacks = Math.Max(attacks, j - first);
                }
                byte clip = attacks * 2 >= (end - i) * 3 ? BusyBackbeat : Backbeat;
                if (kind is PerformanceLighting.Section.Chorus or PerformanceLighting.Section.Solo)
                    ++clip; // Ride version of the same native groove.
                if (body.Count == 0 || body[^1].Item2 != clip) body.Add((t, clip));
            }
            if (count % 4 == 0) positions.Add((t, (byte)(3 + count / 4 % 3 * 2)));
            if (count % 2 == 0) kicks.Add(t);
            pulses.Add(t);
            ++count;
        }
        if (pulses.Count < 2) return null;
        var band = new PerformanceBand();
        if (Missing(0) || Missing(1))
        {
            var guitar = Guitar(pulses, positions);
            if (Missing(0)) band.Tracks[0] = guitar;
            if (Missing(1)) band.Tracks[1] = guitar;
        }
        if (Missing(2)) band.Tracks[2] = Drums(body, kicks);
        return band;
    }

    // Match the native track layouts in Tools/chart_codec.py. The game uses
    // the Expert events to build its own seekable wrist and pedal timelines.
    private static byte[] Guitar(List<long> pulses, List<(long, byte)> positions)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(new byte[16]); // Empty phrases
        WriteChanges(writer, positions, false);
        writer.Write(new byte[16]); // No stem changes or lower tiers
        WritePulses(writer, pulses, 2); // Fretted strum, zero sustain
        return stream.ToArray();
    }

    private static byte[] Drums(List<(long, byte)> body, List<long> kicks)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(new byte[32]); // Empty phrases
        WriteChanges(writer, body, true);
        writer.Write(new byte[20]); // No pedal overrides, hats or lower tiers
        WritePulses(writer, kicks, 1); // Kick, default dynamics
        writer.Write(0); // No Expert flags
        return stream.ToArray();
    }

    private static void WriteChanges(BinaryWriter writer, List<(long, byte)> items, bool body)
    {
        writer.Write(items.Count);
        long previous = 0;
        foreach (var (time, value) in items)
        {
            writer.Write7BitEncodedInt(checked((int)(time - previous)));
            writer.Write(value);
            if (body) writer.Write(1f); // Native clip speed follows tempo.
            previous = time;
        }
    }

    private static void WritePulses(BinaryWriter writer, List<long> times, byte lane)
    {
        writer.Write(times.Count);
        long previous = 0;
        foreach (long time in times)
        {
            writer.Write7BitEncodedInt(checked((int)(time - previous)));
            writer.Write(lane);
            writer.Write((byte)0);
            previous = time;
        }
    }
}
