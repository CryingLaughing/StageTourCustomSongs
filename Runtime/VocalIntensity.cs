using System;
using System.IO;

namespace StageTourCustomSongs;

// Estimate a single native vocal radar from the scanner's compiled chart.
// This runs on the rating worker, without reading stems or decoding lyric text.
internal static class VocalIntensity
{
    private const double Second = 1_000_000d; // STct timestamps are in microseconds.

    internal static float[] Calculate(ReadOnlySpan<byte> chart, int songLengthMs = 0)
    {
        try
        {
            var vocals = new ImportedVocalReader(chart);
            if (!vocals.MoveNext()) return null;
            var stats = new Measurements();
            long start = vocals.Current.Start;
            bool more = true;
            for (int i = 0; i < vocals.Phrases.Length; i++)
            {
                var (left, right) = vocals.Phrases[i];
                if (right <= left || right > vocals.Duration) return null;
                int events = 0;
                while (more && vocals.Current.Phrase == i)
                {
                    var note = vocals.Current;
                    if (!note.IsTalkie && note.Pitch is < 36 or > 84) return null;
                    more = vocals.MoveNext();
                    // A slide counts as an extra note for rate measurements.
                    // It extends the outgoing pitch up to the next syllable.
                    if (note.Slide && (!more || note.IsTalkie || vocals.Current.IsTalkie || vocals.Current.Phrase != i))
                        return null;
                    stats.Add(note, note.Slide ? vocals.Current.Start : note.End, events == 0);
                    events += note.Slide ? 2 : 1;
                }
                if (events == 0) return null;
                stats.FinishPhrase(events, right - left);
            }
            // An authored end marker may trim the chart before the recording ends.
            double seconds = songLengthMs > 0 ? songLengthMs / 1000d : vocals.Duration / Second;
            return stats.Rate(vocals.Count, seconds, start);
        }
        catch (InvalidDataException)
        {
            // An unreadable vocal part must not block the other instruments.
            return null;
        }
    }

    // Measure continuous runs twice. Short gaps inform syllable density,
    // while longer gaps give the singer a chance to take a breath.
    private struct Runs
    {
        private long start;
        internal long Total, Longest, Strain;
        internal int Count;

        internal void Begin(long time) => start = time;

        internal void End(long time)
        {
            long length = time - start;
            Total += length;
            ++Count;
            Longest = Math.Max(Longest, length);
            Strain += Math.Max(0, length - 6_000_000);
        }
    }

    private struct Measurements
    {
        private Runs shortRuns, breathRuns;
        private long end, pitched, spoken, phraseVoiced, longestVoiced;
        private double phraseTime, peakRate, pitchSum, pitchSquares;
        private ulong pitches;
        private int events, talkies, unique, low, high;
        private int previousPitch, direction, changes, steps, reversals, connected, phraseSteps;

        internal void Add(ImportedVocalReader.Note note, long release, bool firstInPhrase)
        {
            long length = release - note.Start;
            long gap = note.Start - end;
            if (end == 0 || gap >= 300_000)
            {
                if (end != 0) shortRuns.End(end);
                shortRuns.Begin(note.Start);
            }
            if (end == 0 || gap >= 500_000)
            {
                if (end != 0) breathRuns.End(end);
                breathRuns.Begin(note.Start);
            }

            int pitch = note.Pitch;
            if (note.IsTalkie)
            {
                ++talkies;
                spoken += length;
            }
            else
            {
                ulong bit = 1UL << (pitch - 36);
                if ((pitches & bit) == 0)
                {
                    low = unique == 0 ? pitch : Math.Min(low, pitch);
                    high = Math.Max(high, pitch);
                    ++unique;
                    pitches |= bit;
                }
                pitched += length;
                pitchSum += pitch * length;
                pitchSquares += pitch * pitch * length;
            }

            int change = pitch - previousPitch;
            if (pitch == 0 || previousPitch == 0 || gap > 800_000)
                direction = 0;
            else if (change != 0)
            {
                ++changes;
                steps += Math.Abs(change);
                if (change * direction < 0) ++reversals;
                if (gap < 5_000) ++connected;
                direction = change;
            }
            if (!firstInPhrase && pitch != 0 && previousPitch != 0) phraseSteps += Math.Abs(change);
            phraseVoiced += length;
            previousPitch = pitch;
            end = release;
        }

        internal void FinishPhrase(int count, long duration)
        {
            events += count;
            phraseTime += duration / Second;
            peakRate = Math.Max(peakRate, count * Second / duration);
            longestVoiced = Math.Max(longestVoiced, phraseVoiced);
            phraseVoiced = 0;
        }

        internal float[] Rate(int syllables, double seconds, long start)
        {
            shortRuns.End(end);
            breathRuns.End(end);
            double active = (end - start) / Second;
            double mean = pitchSum / Math.Max(1, pitched);
            double spread = Math.Sqrt(Math.Max(0, pitchSquares / Math.Max(1, pitched) - mean * mean));
            double audible = (pitched + spoken) / Second;
            double pitchRate = (events - talkies) / seconds;
            double strain = breathRuns.Strain / Second;

            // Four ridge regressions calibrated against 95 official expert vocal
            // charts. Clamp each input to its observed bounds before applying the
            // fitted coefficient, so unusual charts do not extrapolate unchecked.
            float density = HalfPoint(2.1036576165486034
                + Term(events / active, 0.9158895762164158, 4.727515570879344, 0.682000919258725)
                + Term(syllables / seconds, 0.6132594433804653, 4.019230769230769, 0.31394318331422094)
                + Term(events / seconds, 0.7579153253738642, 4.544871794871795, 0.5156835977830304)
                + Term(phraseTime / seconds, 0.2651175583717044, 0.8830480193629441, -1.1412288926294558)
                + Term(strain / active, 0, 0.6398700434089649, 2.8142971035042317)
                + Term(audible / seconds, 0.17431976605636135, 0.6337924407244306, -0.823873470721783)
                + Term(shortRuns.Total / Second / shortRuns.Count, 1.2520970495049495, 9.792071363636365, 0.34429834703226064));

            float pitch = HalfPoint(1.7789146759770276
                + Term(unique, 0, 34, 0.11117282591845544)
                + Term(high - low, 0, 41, 0.03138496449226576)
                + Term(spread, 0, 6.541687859557145, 0.030274777761645517)
                + Term(pitchRate, 0, 3.9088455387378964, 0.14641615630117963)
                + Term(connected / active, 0, 1.103452582568445, 2.0330096582645165)
                + Term(Math.Max(0, (double)talkies / events - 0.5), 0, 0.5, -3.7986357920071976)
                + Term(peakRate, 3.8856862199578166, 16.761589750440244, 0.19374331026504016)
                + Term(changes / seconds, 0, 2.3215287828218685, 0.6494089581793476));

            float breath = HalfPoint(3.219857804191725
                + Term(strain, 0, 131.97306400000002, 0.024051961257342987)
                + Term(breathRuns.Longest / Second, 5.095560999999989, 113.035601, 0.023485065662570512)
                + Term(strain / seconds, 0, 0.6061206058768958, 0.8559642836994044)
                + Term(pitchRate, 0, 3.9088455387378964, 0.3741096272574937)
                + Term(phraseTime / seconds, 0.2651175583717044, 0.8830480193629441, -2.6312161099772666)
                + Term(steps / seconds, 0, 5.954455504031663, 0.4325428902388083)
                + Term(audible / seconds, 0.17431976605636135, 0.6337924407244306, 1.5585915061629947)
                + Term(peakRate, 3.8856862199578166, 16.761589750440244, 0.12476480970301926));

            float talkie = HalfPoint(2.1833330433166775
                + Term(connected / phraseTime, 0, 1.5990866711560248, 0.5046779943079741)
                + Term(unique, 0, 34, 0.13069056549376185)
                + Term((events - syllables) / seconds, 0, 1.012725514725762, 1.617573959408232)
                + Term(spoken / Second / audible, 0, 1, -1.377101600721973)
                + Term(reversals, 0, 274, -0.005484812563062992)
                + Term(peakRate, 3.8856862199578166, 16.761589750440244, 0.30203525816229826)
                + Term(phraseSteps / phraseTime, 0, 7.893372313847069, -0.0008281949549797273)
                + Term(longestVoiced / Second, 1.9326860000000001, 13.862065000000001, 0.12627281027917905));

            // All 95 reference radars use the strongest axis as Peak and
            // average all five values to obtain the overall intensity.
            float peak = Math.Max(Math.Max(density, pitch), Math.Max(breath, talkie));
            float rating = (density + peak + pitch + breath + talkie) / 5;
            return new[] { rating, density, peak, pitch, breath, talkie };
        }
    }

    private static double Term(double value, double min, double max, double weight)
        => Math.Clamp(value, min, max) * weight;

    private static float HalfPoint(double value)
        => (float)(Math.Round(Math.Clamp(value, 1, 15) * 2) / 2);
}
