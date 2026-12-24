using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace StageTourCustomSongs;

// Build a native venue timeline once per playback. No Unity objects, audio
// analysis, per-frame polling or dependency on the active players' parts.
internal static class PerformanceLighting
{
    internal enum Section : byte { Other, Intro, Verse, Build, Chorus, Bridge, Solo, Outro }

    internal static Section Classify(ReadOnlySpan<byte> label, out string text)
    {
        text = string.Empty;
        if (label.IsEmpty || label.Length > 512) return Section.Other;
        text = Encoding.UTF8.GetString(label).ToLowerInvariant()
            .Replace(" ", "").Replace("-", "").Replace("_", "");
        if (text.Contains("prechorus") || text.Contains("build")) return Section.Build;
        if (text.Contains("postchorus") || text.Contains("bridge") ||
            text.Contains("break") || text.Contains("interlude")) return Section.Bridge;
        if (text.Contains("solo")) return Section.Solo;
        if (text.Contains("chorus") || text.Contains("refrain")) return Section.Chorus;
        if (text.Contains("verse")) return Section.Verse;
        if (text.Contains("intro")) return Section.Intro;
        if (text.Contains("outro") || text.Contains("ending")) return Section.Outro;
        return Section.Other;
    }

    // The palette asset is named neutral_verse, but the venue looks it up by
    // this case-sensitive key in all seven stock venues.
    private static readonly string[] Verses = { "neutral_Verse", "pop_verse", "metal_verse" };
    private static readonly string[] Choruses = { "neutral_chorus", "pop_chorus", "metal_chorus" };
    private static readonly (string First, string Second)[] Pairs =
    {
        ("harmonious_1", "harmonious_2"), ("warm_1", "warm_2"),
        ("cool_1", "cool_2"), ("dissonant_1", "dissonant_2")
    };

    internal static void Write(PerformanceReader chart, BinaryWriter writer, PerformanceDirections directions = null)
    {
        var beats = chart.Beats;
        var cues = new List<(long Time, string Preset)>();
        const long minGap = 400_000;
        void Cue(long time, string preset)
        {
            if (cues.Count >= 50_000 || time >= chart.Duration) return;
            if (cues.Count != 0 && (time - cues[^1].Time < minGap || preset == cues[^1].Preset)) return;
            cues.Add((time, preset));
        }

        // Attack counts use the highest available part on each instrument.
        // A chord is one attack. Count on the beat grid so tempo changes
        // alone don't turn a sparse section into a busy one.
        int total = 0;
        for (int p = 0; p < 3; ++p) total += chart.Parts[p].Count;
        double mean = total / (double)Math.Max(1, beats.Length);
        int palette = (int)((chart.Duration / 1000 + beats.Length) % 3);
        int pair = (int)((chart.Duration / 10000 + beats.Length) % Pairs.Length);
        int[] notes = new int[3], solos = new int[3];
        int section = 0, beat = 0, window = 0;
        int priorAttacks = 0, priorLength = 0, priorParts = 0;
        long start = 0;
        Section kind = chart.Sections.Length > 0 && chart.Sections[0] > 0 ? Section.Intro : Section.Other;
        while (start < chart.Duration && cues.Count < 50_000)
        {
            int firstSection = section;
            while (section < chart.Sections.Length && chart.Sections[section] <= start)
            {
                Section next = chart.SectionKinds[section++];
                // "Chorus 1A" and "Chorus 1B" form a single passage.
                if (kind != next) window = 0;
                kind = next;
            }
            long end = section < chart.Sections.Length ? chart.Sections[section] : chart.Duration;
            int first = beat;
            // Re-evaluate long passages on the next bar after 16 beats.
            while (beat < beats.Length && beats[beat] < end)
            {
                if (beat - first >= 16 && chart.Downbeats[beat])
                {
                    end = beats[beat];
                    break;
                }
                ++beat;
            }

            int attacks = 0, parts = 0;
            bool solo = false;
            for (int p = 0; p < 3; ++p)
            {
                var part = chart.Parts[p];
                int prev = notes[p];
                while (notes[p] < part.Count && part[notes[p]].Start < end) ++notes[p];
                attacks += notes[p] - prev;
                if (notes[p] > prev) parts |= 1 << p;
                var spans = chart.Solos[p];
                while (solos[p] < spans.Count && spans[solos[p]].End <= start) ++solos[p];
                solo |= solos[p] < spans.Count && spans[solos[p]].Start < end;
            }
            int length = beat - first;
            bool busy = attacks >= Math.Max(6, length * mean * 1.25);
            bool feature = kind == Section.Solo || solo;
            string look = kind switch
            {
                Section.Intro => "cool_blend",
                Section.Verse => Verses[palette],
                Section.Build => "warm_blend",
                Section.Chorus => Choruses[palette],
                Section.Solo => "harmonious_1",
                Section.Bridge => "cool_blend",
                Section.Outro => "neutral",
                _ => (window / 2 + pair) % 2 == 0 ? "warm_blend" : "cool_blend"
            };
            // Keep the count-in distinct from a marked intro. The first
            // actual section can then start with its own native colours.
            if (start == 0 && section == 0 && chart.Sections.Length > 0 &&
                chart.Sections[0] >= minGap && chart.SectionKinds[0] == Section.Intro)
                look = "neutral";

            // A repeated section can change character without changing its name.
            // Compare attacks per beat, so a tempo change alone cannot trigger it.
            if (section > firstSection && kind != Section.Other && cues.Count != 0 &&
                cues[^1].Preset == look && start - cues[^1].Time >= 3_000_000 &&
                end - start >= 1_500_000 && length >= 2 && priorLength >= 2)
            {
                long before = (long)priorAttacks * length;
                long after = (long)attacks * priorLength;
                bool changed = parts != priorParts || Math.Abs(after - before) * 4 >= Math.Max(before, after);
                if (attacks > 0 && (window == 0 || changed))
                {
                    string accentLook = after >= before ? "warm_blend" : "cool_blend";
                    look = look == accentLook ? "neutral" : accentLook;
                }
            }
            priorLength = length;
            priorAttacks = attacks;
            priorParts = parts;
            Cue(start, look);
            // Short alternating runs, with a return to the section look.
            // Use only colour pairs, never a flash, blackout or strobe.
            bool accent = feature || kind == Section.Chorus || (busy && kind == Section.Build);
            if (attacks >= 4 && length >= 6 && accent && (window == 0 || (feature && window % 3 == 0)))
            {
                var colors = Pairs[(pair + (int)kind) % Pairs.Length];
                int step = feature || (busy && kind == Section.Chorus) ? 1 : 2;
                int limit = feature || busy ? 8 : 4;
                int switches = 0;
                for (int i = first + 2; i < beat && switches < limit; i += step)
                {
                    if (end - beats[i] < minGap || beats[i] - cues[^1].Time < minGap) continue;
                    Cue(beats[i], (switches++ & 1) == 0 ? colors.First : colors.Second);
                }
                if (switches != 0 && beats[beat - 1] - cues[^1].Time >= 1_000_000 && end - beats[beat - 1] >= minGap)
                    Cue(beats[beat - 1], look);
            }
            start = end;
            ++window;
        }

        if (directions != null) cues = directions.MergeLights(cues, chart.Duration);

        // A long silent gap may exceed the native delta limit. Keep the
        // camera and performer tracks intact even on such a chart.
        for (int i = 1; i < cues.Count; ++i)
            if (cues[i].Time - cues[i - 1].Time > int.MaxValue)
            {
                writer.Write(0);
                return;
            }
        writer.Write(cues.Count);
        long previous = 0;
        foreach (var cue in cues)
        {
            writer.Write7BitEncodedInt(checked((int)(cue.Time - previous)));
            writer.Write(1); // One native preset name per event.
            writer.Write(cue.Preset);
            previous = cue.Time;
        }
    }
}
