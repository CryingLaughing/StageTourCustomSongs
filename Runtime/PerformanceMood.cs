using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Mood = RebirthCommon.Parsing.Mood;

namespace StageTourCustomSongs;

// Generated once on the playback copy. The game owns facial expressions
// and the choice and timing of individual body animations.
internal static class PerformanceMood
{
    internal const int MaxSections = 50_000;
    private const int MaxBeats = 200_000;
    private const int MoodCount = 6;
    private const int WindowBeats = 8;
    private const int StatsCount = 13;
    private const int RoleCount = 10;
    private const int ActivityCount = 9;

    // Two groups of three. The model estimates energy separately from the
    // choice of mood within each group. Never assume native enum order.
    private static readonly byte[] Native =
    {
        (byte)Mood.Neutral, (byte)Mood.Light, (byte)Mood.Serious,
        (byte)Mood.Excited, (byte)Mood.Powerful, (byte)Mood.Heavy
    };

    private static readonly string[] Roles =
        "intro verse prechorus chorus postchorus bridge solo break outro other".Split(' ');
    private static readonly string[] Activities = "avg busy rate step rest var solo localTempo bpm".Split(' ');
    private static readonly double[] Scales = { .4, .4, .4, .32, .55, .8, 1.6, 1.5, 1.2, 1.4, 1.4, .9, 1.5 };
    private static readonly double[] TransitionWeights = { .1445, .204, .272 };
    private static readonly string[] Tags = MoodFit.Features.Keys
        .Where(key => key.StartsWith("tag:", StringComparison.Ordinal)).Select(key => key[4..]).ToArray();
    private static readonly string[] Families = { "metal", "pop", "punk", "rock" };
    private static readonly string[] RoleKeys = Roles.Select(role => "sec:" + role).ToArray();
    private static readonly string[][] Interactions = Roles
        .Select(role => Activities.Select(name => role + "|" + name).ToArray()).ToArray();
    private static readonly Dictionary<string, string> Kinds = MoodFit.Features.Keys
        .Where(key => key.StartsWith("kind:", StringComparison.Ordinal)).ToDictionary(key => key[5..]);
    private static readonly char[] Digits = "0123456789".ToCharArray();

    private enum Boundary { Within, Repeat, Change }
    private readonly record struct Window(long Time, int Role, string Kind, Boundary Boundary, bool Solo);

    private struct Beat
    {
        public int Lead, Bass, Drums, Hits, Kicks, Snares;
        public int Chords, RepeatedLead, RepeatedBass;
        public long LeadHold, BassHold;
        public int Attacks => Lead + Bass + Drums;
    }

    internal static void Write(PerformanceReader chart, string genre, BinaryWriter writer)
    {
        // Bound optional work independently of the camera and lighting tracks.
        if (chart.Beats.Length is < 2 or > MaxBeats || chart.Sections.Length > MaxSections)
        {
            writer.Write(0);
            return;
        }

        var windows = Windows(chart);
        var sequence = Infer(chart.Beats, CountBeats(chart), windows, genre);
        int count = 0;
        long last = 0;
        for (int i = 0; i < sequence.Length; i++)
        {
            if (i > 0 && sequence[i] == sequence[i - 1]) continue;
            // Never start a partial track if a delta cannot be represented.
            if (windows[i].Time - last > int.MaxValue)
            {
                writer.Write(0);
                return;
            }
            count++;
            last = windows[i].Time;
        }

        writer.Write(count);
        last = 0;
        for (int i = 0; i < sequence.Length; i++)
        {
            if (i > 0 && sequence[i] == sequence[i - 1]) continue;
            writer.Write7BitEncodedInt((int)(windows[i].Time - last));
            writer.Write(Native[sequence[i]]);
            last = windows[i].Time;
        }
    }

    private static Beat[] CountBeats(PerformanceReader chart)
    {
        var times = chart.Beats;
        var beats = new Beat[times.Length - 1];
        for (int part = 0; part < 3; part++)
        {
            int index = 0, previous = -1;
            long previousTime = 0;
            foreach (var note in chart.Parts[part])
            {
                if (note.Start < times[0]) continue;
                if (note.Start >= times[^1]) break;
                while (times[index + 1] <= note.Start) index++;
                ref var beat = ref beats[index];
                int lanes = BitOperations.PopCount(note.Lanes);
                if (part == 2)
                {
                    beat.Drums++;
                    beat.Kicks += note.Lanes & 1;
                    beat.Snares += (note.Lanes >> 1) & 1;
                    beat.Hits += lanes;
                    continue;
                }

                bool repeated = previous == note.Lanes && note.Start - previousTime <= 400_000;
                long hold = Math.Min(100_000_000, note.End - note.Start);
                if (part == 0)
                {
                    beat.Lead++;
                    if (lanes > 1) beat.Chords++;
                    if (repeated) beat.RepeatedLead++;
                    beat.LeadHold += hold;
                }
                else
                {
                    beat.Bass++;
                    if (repeated) beat.RepeatedBass++;
                    beat.BassHold += hold;
                }
                previous = note.Lanes;
                previousTime = note.Start;
            }
        }
        return beats;
    }

    private static int SectionRole(string label, PerformanceLighting.Section section)
    {
        // Preserve distinctions which use the same lighting preset.
        if (label.Contains("postchorus")) return 4;
        if (label.Contains("breakdown") || label.Contains("interlude") ||
            label.EndsWith("break", StringComparison.Ordinal) || label == "drop") return 7;
        if (label.Contains("refrain")) return 3;
        return section switch
        {
            PerformanceLighting.Section.Intro => 0,
            PerformanceLighting.Section.Verse => 1,
            PerformanceLighting.Section.Build => 2,
            PerformanceLighting.Section.Chorus => 3,
            PerformanceLighting.Section.Bridge => 5,
            PerformanceLighting.Section.Solo => 6,
            PerformanceLighting.Section.Outro => 8,
            _ => 9
        };
    }

    private static List<Window> Windows(PerformanceReader chart)
    {
        var times = chart.Beats;
        var result = new List<Window>(times.Length / WindowBeats + chart.Sections.Length + 1);
        var soloIndex = new int[3];
        int section = 0, role = 0;
        string kind = "before";
        long start = 0;
        while (start < times[^1])
        {
            var boundary = Boundary.Within;
            while (section < chart.Sections.Length && chart.Sections[section] <= start)
            {
                string label = chart.SectionLabels[section].TrimEnd(Digits);
                int next = SectionRole(label, chart.SectionKinds[section]);
                boundary = section > 0 && role == next ? Boundary.Repeat : Boundary.Change;
                role = next;
                kind = Kinds.ContainsKey(label) ? label : Roles[role];
                section++;
            }

            long end = section < chart.Sections.Length ? Math.Min(times[^1], chart.Sections[section]) : times[^1];
            int index = Array.BinarySearch(times, start);
            if (index < 0) index = ~index;
            for (long time = start; ; )
            {
                bool solo = false;
                for (int part = 0; part < soloIndex.Length; part++)
                {
                    var spans = chart.Solos[part];
                    ref int cursor = ref soloIndex[part];
                    while (cursor < spans.Count && spans[cursor].End <= time) cursor++;
                    if (cursor < spans.Count && spans[cursor].Start <= time) solo = true;
                }
                result.Add(new Window(time, role, kind, boundary, solo));
                boundary = Boundary.Within;
                // Avoid placing an extra beat-grid decision right beside a section.
                do { index += WindowBeats; } while (index < times.Length && times[index] <= start + 750_000);
                if (index >= times.Length || times[index] >= end - 750_000) break;
                time = times[index];
            }
            start = end;
        }
        return result;
    }

    private static void Summarise(ReadOnlySpan<Beat> beats, double seconds, Span<double> stats, out double deviation)
    {
        stats.Clear();
        double squares = 0;
        foreach (ref readonly var beat in beats)
        {
            squares += (double)beat.Attacks * beat.Attacks;
            stats[0] += beat.Lead;
            stats[1] += beat.Bass;
            stats[2] += beat.Drums;
            stats[3] += beat.Hits;
            stats[4] += beat.Kicks;
            stats[5] += beat.Snares;
            stats[6] += beat.Chords;
            stats[7] += beat.RepeatedLead;
            stats[8] += beat.RepeatedBass;
            stats[9] += beat.LeadHold;
            stats[10] += beat.BassHold;
            stats[11] += (beat.Lead > 0 ? 1 : 0) + (beat.Bass > 0 ? 1 : 0) + (beat.Drums > 0 ? 1 : 0);
            if (beat.Attacks == 0) stats[12]++;
        }
        double mean = (stats[0] + stats[1] + stats[2]) / beats.Length;
        deviation = Math.Sqrt(Math.Max(0, squares / beats.Length - mean * mean));
        stats[6] /= stats[0] + 1;
        stats[7] /= stats[0] + 1;
        stats[8] /= stats[1] + 1;
        stats[9] /= seconds * 1e6;
        stats[10] /= seconds * 1e6;
        stats[11] /= beats.Length;
        stats[12] /= beats.Length;
        for (int i = 0; i < 6; i++) stats[i] /= seconds;
    }

    private static double Clip(double x) => Math.Clamp(x, -2, 2);
    private static double Ratio(double x, double y) => Clip(Math.Log2((x + .25) / (y + .25)));

    private static void Add(Span<double> scores, string key, double weight = 1)
    {
        if (weight == 0 || !MoodFit.Features.TryGetValue(key, out var row)) return;
        for (int i = 0; i < MoodCount; i++) scores[i] += weight * row[i];
    }

    private static void GenreScores(string genre, Span<double> scores)
    {
        string key = " " + (genre ?? "").ToLowerInvariant()
            .Replace("post-punk", "postpunk").Replace("k-rock", "krock").Replace('-', ' ')
            .Replace("postpunk", "post-punk").Replace("krock", "k-rock")
            .Replace('/', ' ').Replace(',', ' ').Replace('"', ' ')
            .Replace("alternative", "alt").Replace("progressive", "prog") + " ";
        var tags = Tags.Where(tag => key.Contains(" " + tag + " ")).ToArray();
        var families = Families.Where(f => tags.Any(tag => tag.Contains(f))).ToArray();
        Span<double> basis = stackalloc double[MoodCount];
        basis.Clear();
        Add(basis, "bias");
        foreach (string tag in tags) Add(basis, "tag:" + tag);
        for (int role = 0; role < RoleCount; role++)
        {
            var row = scores.Slice(role * MoodCount, MoodCount);
            basis.CopyTo(row);
            foreach (string family in families)
            {
                Add(row, "family:" + family);
                Add(row, Roles[role] + "|family:" + family, .6);
            }
        }
    }

    private static byte[] Infer(long[] times, Beat[] beats, List<Window> windows, string genre)
    {
        var gaps = new long[beats.Length];
        for (int i = 0; i < gaps.Length; i++) gaps[i] = times[i + 1] - times[i];
        Array.Sort(gaps);
        double median = (gaps[(gaps.Length - 1) / 2] + gaps[gaps.Length / 2]) * .5;
        double duration = (times[^1] - times[0]) / 1e6;
        Span<double> song = stackalloc double[StatsCount];
        Span<double> local = stackalloc double[StatsCount];
        Span<double> activity = stackalloc double[ActivityCount];
        Summarise(beats, duration, song, out _);
        double mean = (song[0] + song[1] + song[2]) * duration / beats.Length;
        Span<double> byRole = stackalloc double[RoleCount * MoodCount];
        GenreScores(genre, byRole);
        Span<double> scores = stackalloc double[MoodCount];
        Span<double> values = stackalloc double[MoodCount];
        var previous = new byte[windows.Count * MoodCount];
        long sectionStart = 0;
        int first = 0;
        for (int i = 0; i < windows.Count; i++)
        {
            var (time, role, kind, boundary, solo) = windows[i];
            if (boundary == Boundary.Change) sectionStart = time;
            while (first < beats.Length - 1 && times[first] < time) first++;
            int length = Math.Min(WindowBeats, beats.Length - first);
            double seconds = (times[first + length] - times[first]) / 1e6;
            Summarise(beats.AsSpan(first, length), seconds, local, out double deviation);
            double rate = local[0] + local[1] + local[2];
            double average = rate * seconds / length;
            double prior = 0;
            for (int j = Math.Max(first - WindowBeats, 0); j < first; j++) prior += beats[j].Attacks;
            prior = first == 0 ? average : prior / Math.Min(WindowBeats, first);

            activity[0] = Ratio(mean, 3);
            activity[1] = Ratio(average, mean);
            activity[2] = Ratio(rate, 8);
            activity[3] = Ratio(average, prior);
            activity[4] = local[12];
            activity[5] = Clip(deviation / (mean + .5));
            activity[6] = solo ? 1 : 0;
            activity[7] = Clip((60 * length / seconds - 6e7 / median) / 50);
            activity[8] = Clip((6e7 / median - 130) / 50);

            double energy = 2 * MoodFit.Energy[role];
            for (int j = 0; j < ActivityCount - 1; j++)
                energy += .65 * activity[j] * MoodFit.Energy[RoleCount + j];
            for (int j = 0; j < StatsCount; j++)
                energy += Clip((local[j] - song[j]) * Scales[j]) * MoodFit.Energy[RoleCount + ActivityCount - 1 + j];

            byRole.Slice(role * MoodCount, MoodCount).CopyTo(values);
            Add(values, RoleKeys[role], 2);
            if (Kinds.TryGetValue(kind, out string key)) Add(values, key);
            Add(values, "age", Clip((time - sectionStart) / 16e6));
            if (time < 12_000_000) Add(values, "opening");
            if (times[^1] - time <= 12_000_000) Add(values, "ending");
            for (int j = 0; j < ActivityCount; j++)
            {
                Add(values, Activities[j], activity[j]);
                Add(values, Interactions[role][j], .6 * activity[j]);
            }
            Advance(scores, values, energy, role, boundary, i, previous);
        }

        byte best = 0;
        for (byte i = 1; i < MoodCount; i++)
            if (scores[i] > scores[best]) best = i;
        var result = new byte[windows.Count];
        for (int i = result.Length - 1; i >= 0; i--)
        {
            result[i] = best;
            best = previous[i * MoodCount + best];
        }
        return result;
    }

    // Viterbi step. Score all six destinations against the preceding window,
    // so a brief change in note density need not interrupt a sustained mood.
    private static void Advance(Span<double> scores, ReadOnlySpan<double> values, double energy,
        int role, Boundary boundary, int index, byte[] previous)
    {
        Span<double> next = stackalloc double[MoodCount];
        int matrix = ((int)boundary * RoleCount + role) * MoodCount * MoodCount;
        double emphasis = boundary == Boundary.Change && index > 0 ? 1.3 : 1;
        for (int group = 0; group < MoodCount; group += 3)
        {
            double normaliser = Math.Log(Math.Exp(values[group]) +
                Math.Exp(values[group + 1]) + Math.Exp(values[group + 2]));
            for (int to = group; to < group + 3; to++)
            {
                double best = 0;
                if (index > 0)
                {
                    best = double.NegativeInfinity;
                    for (byte from = 0; from < MoodCount; from++)
                    {
                        double transition = MoodFit.Transitions[matrix + from * MoodCount + to];
                        double candidate = scores[from] + TransitionWeights[(int)boundary] * transition;
                        if (candidate <= best) continue;
                        previous[index * MoodCount + to] = from;
                        best = candidate;
                    }
                }
                next[to] = best + (values[to] - normaliser + (group == 3 ? energy : 0)) * emphasis;
            }
        }
        next.CopyTo(scores);
    }
}
