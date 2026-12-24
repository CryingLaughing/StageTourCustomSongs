using System;
using System.Collections.Generic;
using System.IO;

namespace StageTourCustomSongs;

// Prepared once by the source worker. The game still chooses actual cameras,
// venue effects and whether band health permits a trigger.
internal sealed class PerformanceDirections
{
    internal readonly Dictionary<long, int> Shots = new();
    internal readonly SortedDictionary<long, string> Looks = new();
    internal readonly SortedSet<long> Effects = new();

    internal readonly Dictionary<long, (long Fourth, long Until, byte Clip)> HammerBlasts = new();
    internal readonly record struct Strike(long Start, int Tick, byte Lanes, byte Cymbals = 0)
    {
        internal const byte FirstCrash = 1, SecondCrash = 2, Choke = 4;
        internal bool DoubleCrash => (Cymbals & (FirstCrash | SecondCrash)) == (FirstCrash | SecondCrash);
        internal bool StopCrash => (Cymbals & Choke) != 0 && (Lanes & 128) == 0;
    }
    internal readonly List<Strike> DrumHands = new();

    internal bool Empty => DrumHands.Count == 0 && HammerBlasts.Count == 0 && Shots.Count == 0 && Looks.Count == 0 && Effects.Count == 0;

    internal void Shot(long time, int roles)
    {
        Shots.TryGetValue(time, out int current);
        Shots[time] = current | roles;
    }

    internal List<long> MergeCuts(List<long> generated, long duration)
    {
        const long gap = 1_000_000;
        if (Shots.Count == 0) return generated;
        var times = new List<long>(Shots.Keys);
        times.Sort();
        var result = new List<long>();
        int i = 0;
        long last = 0;
        foreach (long t in times)
        {
            if (t - last < gap || t > duration - gap) continue;
            // Fill uncharted stretches, without inserting a shot beside a
            // marked cut or turning stacked camera alternatives into a burst.
            while (i < generated.Count && generated[i] <= t + 2 * gap)
            {
                long candidate = generated[i++];
                if (candidate - last >= gap && t - candidate >= 2 * gap) result.Add(candidate);
            }
            result.Add(t);
            last = t;
        }
        while (i < generated.Count) result.Add(generated[i++]);
        return result.Count > 100000 ? generated : result;
    }

    internal List<(long Time, string Preset)> MergeLights(
        List<(long Time, string Preset)> generated, long duration)
    {
        const long gap = 400_000;
        if (Looks.Count == 0) return generated;
        var result = new List<(long Time, string Preset)>();
        void Add(long t, string preset)
        {
            if (result.Count == 0 || (t - result[^1].Time >= gap && preset != result[^1].Preset))
                result.Add((t, preset));
        }

        int i = 0;
        long last = -gap;
        foreach (var (time, preset) in Looks)
        {
            if (time - last < gap || time >= duration) continue;
            while (i < generated.Count && generated[i].Time <= time - gap)
            {
                var cue = generated[i++];
                // Do not let a generated change introduce the upcoming
                // authored colour early. Always keep the opening look.
                if (cue.Time == 0 || cue.Preset != preset) Add(cue.Time, cue.Preset);
            }
            // Keep an initial look even when a cue falls within the count-in.
            long at = time < gap ? 0 : time;
            Add(at, preset);
            last = at;
            while (i < generated.Count && generated[i].Time < at + gap) ++i;
        }
        for (; i < generated.Count; ++i) Add(generated[i].Time, generated[i].Preset);
        return result.Count > 50000 ? generated : result;
    }

    internal static void WriteEffects(BinaryWriter writer, PerformanceDirections source, long duration)
    {
        long previous = 0;
        int count = 0;
        long header = writer.BaseStream.Position;
        writer.Write(0);
        if (source == null) return;
        foreach (long time in source.Effects)
        {
            if (time < 0 || time >= duration) continue;
            long delta = time - previous;
            // Native laser shutoff still runs on the first trigger's timer.
            // Restarting smoke or fireworks during that interval cuts them short.
            if (count != 0 && delta < 8_000_000) continue;
            if (delta > int.MaxValue) break;
            writer.Write7BitEncodedInt((int)delta);
            writer.Write(1);
            writer.Write("play_special_effect");
            ++count;
            previous = time;
        }
        long end = writer.BaseStream.Position;
        writer.BaseStream.Position = header;
        writer.Write(count);
        writer.BaseStream.Position = end;
    }
}
