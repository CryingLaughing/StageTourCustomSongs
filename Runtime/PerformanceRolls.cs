using System;
using Strike = StageTourCustomSongs.PerformanceDirections.Strike;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace StageTourCustomSongs;

internal sealed partial class PerformanceReader
{
    private readonly record struct Motion(long Time, byte Clip, float Speed);
    private readonly record struct Roll(long Start, long End, byte Clip, float Speed, long Crash, long SecondCrash);
    private const long MinCue = 75_000;
    // Native body transitions occupy 200 ms on the animation timeline.
    private const long BlendTime = 200_000;
    private const byte CrashHit = 102, Idle = 200;

    // Use only one source of hand timing. A playable kick can accompany a
    // strike, but never counts as a hand. Legacy yellow pads can mean hi-hat.
    private List<Roll> FindRolls(PerformanceDirections directions, out List<Strike> hands)
    {
        bool authored = directions?.DrumHands.Count > 0;
        hands = directions?.DrumHands;
        if (Beats.Length < 2) return null;
        if (!authored)
        {
            if (Parts[2].Count < 4) return null;
            hands = new List<Strike>(Parts[2].Count);
            foreach (var note in Parts[2])
                if ((note.Lanes & ~1) != 0)
                    hands.Add(new Strike(note.Start, 0, (byte)(note.Lanes & ~1)));
        }

        var rolls = new List<Roll>();
        for (int i = 0; i + 3 < hands.Count; ++i)
        {
            int mask = hands[i].Lanes;
            byte clip = mask switch { 2 => 33, 4 when authored => 34, 8 => 35, 16 => 36, _ => 0 };
            if (clip == 0 || hands[i + 1].Lanes != mask) continue;
            long start = hands[i].Start;
            long gap = hands[i + 1].Start - start;
            if (gap is < 35_000 or > 155_000) continue;
            // In MIDI, a tempo change can stretch an evenly charted roll.
            long interval = authored ? hands[i + 1].Tick - hands[i].Tick : gap;
            int j = i + 2;
            while (j < hands.Count && hands[j].Lanes == mask)
            {
                long step = hands[j].Start - hands[j - 1].Start;
                long distance = authored ? hands[j].Tick - hands[j - 1].Tick : step;
                if (step is < 35_000 or > 155_000 || Math.Abs(distance - interval) * 100 > interval * 12) break;
                ++j;
            }
            if (j - i < 4) continue;

            int beat = Array.BinarySearch(Beats, start);
            beat = Math.Clamp(beat < 0 ? ~beat - 1 : beat, 0, Beats.Length - 2);
            long period = Beats[beat + 1] - Beats[beat];
            long last = hands[j - 1].Start;
            double spacing = (last - start) / (double)(j - i - 1);
            if (spacing > period * .55) { i = j - 1; continue; }
            // Keep the beat-based estimate for toms. The snare loop has a
            // measured period independent of the chart tempo.
            double rate = period / (4 * spacing);
            float speed = rate <= .625 ? .5f : rate <= .875 ? .75f : rate <= 1.25 ? 1f : rate <= 1.75 ? 1.5f : 2f;

            if (clip == 33)
            {
                // Local tempo changes at either end can skew a long roll.
                int middle = (i + j) / 2;
                speed = SnareSpeed((hands[middle + 1].Start - hands[middle - 1].Start) / 2.0);
            }

            long crash = -1, second = -1;
            if (j < hands.Count && hands[j].Lanes == 128 && hands[j].Start - last <= 500_000)
            {
                crash = hands[j++].Start;
                // Native consecutive crash cues can be more than half a second
                // apart. Use the scanner's shortest phrase break as the limit.
                if (j < hands.Count && hands[j].Lanes == 128 &&
                    hands[j].Start - crash is >= MinCue and < 900_000)
                    second = hands[j++].Start;
            }
            long end = j < hands.Count ? Math.Min(hands[j].Start, Duration) : Duration;
            rolls.Add(new Roll(start, end, clip, speed, crash, second));
            i = j - 1;
        }
        return rolls;
    }

    // At 1x, each hand on the native snare loop repeats about every
    // 261 ms. Adjust the playback rate once per phrase, never per frame.
    private static float SnareSpeed(double spacing) =>
        (float)Math.Clamp(130_500 / spacing, .5, 2);

    private const byte Snare = 2, High = 4, Middle = 8, Floor = 16, Ride = 64, Crash = 128;

    private static bool CrashMotion(byte clip) => clip is 2 or 5 or 9 or 13 or 17 or 21 or 24
        or 39 or 40 or 101 or 102 or 105;

    private static byte SingleHit(byte mask) => mask switch
    {
        Snare => 100, Ride => 103, Snare | Ride => 104,
        Crash => CrashHit, Snare | Crash => 105, Ride | Crash => 101,
        Middle | Floor => 106, _ => Idle
    };

    private static Motion Fill(List<Strike> hands, int i, Motion cue, long end, bool authored)
    {
        // Legacy yellow pads can be hi-hats. Only use an explicit tom.
        if (!authored || i + 3 >= hands.Count || hands[i + 3].Start >= end ||
            (hands[i].Lanes & Snare) == 0 || hands[i + 1].Lanes != High ||
            hands[i + 3].Start - cue.Time > 900_000) return cue;
        return (hands[i + 2].Lanes, hands[i + 3].Lanes) switch
        {
            (Floor, Floor) => new Motion(cue.Time, 112, 2f),
            (Floor, High) => new Motion(cue.Time, 113, 1f),
            _ => cue
        };
    }

    // Use one-shots at isolated snare/crash changes. Leave a steady
    // repeating groove alone, and never turn a roll's last stroke into a flam.
    private static bool IsAccent(byte previous, byte mask, byte next)
    {
        const byte both = Snare | Crash;
        return mask switch
        {
            Snare => previous != Snare && next != Snare && (previous == Crash || next == Crash),
            Crash => previous is Snare or both || next is Snare or both,
            both => previous is Snare or Crash || next is Snare or Crash,
            _ => false
        };
    }

    // Two close crashes followed by a roll can just miss the native
    // three-cue spacing limit. Borrow at most 13 ms on either side from
    // the adjacent movements. Never shift the chart or the second stroke.
    private static void FitPair(List<Motion> result, List<Strike> hands, int i, ref Motion roll, long end)
    {
        if (i < 2 || result.Count == 0 || result[^1].Clip != CrashHit ||
            hands[i - 2].Lanes != Crash || hands[i - 1].Lanes != Crash ||
            hands[i - 2].DoubleCrash || hands[i - 1].DoubleCrash ||
            hands[i - 2].Start != result[^1].Time || roll.Time - result[^1].Time > BlendTime) return;
        long second = hands[i - 1].Start;
        const long side = BlendTime / 2 + 1_000;
        long first = Math.Min(result[^1].Time, second - side);
        long last = Math.Max(roll.Time, second + side);
        if (first < 0 || result[^1].Time - first > 13_000 || last - roll.Time > 13_000 ||
            end - last < MinCue || end - second <= BlendTime ||
            (result.Count >= 2 && (first - result[^2].Time < MinCue || second - result[^2].Time <= BlendTime)) ||
            (result.Count >= 3 && first - result[^3].Time <= BlendTime)) return;
        result[^1] = result[^1] with { Time = first };
        result.Add(new Motion(second, CrashHit, 1));
        roll = roll with { Time = last };
    }

    // In a rapid exchange between two cymbals and two snares, firing
    // every crash separately can crowd out the next roll. Use one short
    // native swell where the snare cue can stop it after two strokes.
    private static bool ShortSwell(List<Strike> hands, int i, long gap)
    {
        if (gap is < 100_000 or > 150_000 || i + 2 >= hands.Count ||
            hands[i + 2].Lanes != Snare || hands[i + 1].DoubleCrash ||
            hands[i].Cymbals == hands[i + 1].Cymbals ||
            Math.Abs(hands[i + 2].Start - hands[i + 1].Start - gap) > gap / 8) return false;
        return (i >= 4 && hands[i - 4].Lanes == Crash && hands[i - 3].Lanes == Crash &&
                hands[i - 2].Lanes == Snare && hands[i].Start - hands[i - 4].Start < 600_000) ||
               (i + 5 < hands.Count && hands[i + 3].Lanes == Snare &&
                hands[i + 4].Lanes == Crash && hands[i + 5].Lanes == Crash &&
                hands[i + 4].Start - hands[i].Start < 600_000);
    }

    // Merge source accents with the already spaced body cues. Look ahead
    // to the next two mandatory changes before inserting a new one.
    private List<Motion> RefinePhrases(List<Motion> cues, List<Strike> hands, bool authored)
    {
        var result = new List<Motion>(cues.Count);
        int k = 0;
        long resume = -1;
        Motion groove = default;
        for (int i = 0; i < hands.Count; ++i)
        {
            var hand = hands[i];
            long time = hand.Start;
            while (k < cues.Count && cues[k].Time < time)
            {
                result.Add(cues[k++]);
                resume = -1;
            }
            if (time >= Duration) break;
            bool existing = k < cues.Count && cues[k].Time == time;
            if (existing) resume = -1;
            if (!existing && result.Count == 0) continue;
            var cue = existing ? cues[k++] : result[^1];
            long end = k < cues.Count ? cues[k].Time : Duration;
            if (cue.Clip is 29 or 30 || (existing && cue.Clip == Idle))
            {
                if (existing) result.Add(cue);
                continue;
            }
            if (!existing && (time - cue.Time < MinCue || end - time < MinCue ||
                (result.Count > 1 && time - result[^2].Time <= BlendTime) ||
                (k < cues.Count && end - cue.Time <= BlendTime) ||
                (k + 1 < cues.Count && cues[k + 1].Time - time <= BlendTime))) continue;

            byte mask = hand.Lanes;
            long gap = i + 1 < hands.Count ? hands[i + 1].Start - time : Duration - time;
            byte previous = i > 0 && time - hands[i - 1].Start < 900_000 ? hands[i - 1].Lanes : (byte)0;
            byte next = i + 1 < hands.Count && gap < 900_000 ? hands[i + 1].Lanes : (byte)0;
            var motion = cue;
            if (hand.StopCrash && (CrashMotion(cue.Clip) || (resume >= 0 && CrashMotion(groove.Clip))))
                motion = new Motion(time, SingleHit(mask), 1);
            else if (hand.DoubleCrash || mask == (Ride | Crash))
                // Only one crash is available. The native two-arm accent
                // strikes the ride with the other hand.
                motion = new Motion(time, 101, 1);
            else if (authored && previous == Snare && mask == Crash && next == Crash &&
                     ShortSwell(hands, i, gap) &&
                     (end >= hands[i + 2].Start || (end == time + gap && cues[k].Clip == CrashHit &&
                      k + 1 < cues.Count && cues[k + 1].Time >= hands[i + 2].Start)))
            {
                if (end == time + gap) ++k;
                motion = new Motion(time, 39, 75_000f / gap);
                ++i;
            }
            else if (existing && cue.Clip == 111)
                motion = Fill(hands, i, cue, end, authored);
            else if (mask == Snare && next == Snare && gap is >= 35_000 and <= 155_000 &&
                     time + gap < end && (existing || i == 0 || hands[i - 1].Lanes != Snare) &&
                     (cue.Clip == 33 || CrashMotion(cue.Clip) || cue.Clip == 111) &&
                     (i + 2 == hands.Count || hands[i + 2].Lanes != Snare || hands[i + 2].Start >= end))
                motion = new Motion(time, 33, SnareSpeed(gap));
            else if (authored && IsAccent(previous, mask, next) &&
                     (CrashMotion(cue.Clip) || cue.Clip is 33 or 100))
                motion = new Motion(time, SingleHit(mask), 1);
            else if (!existing && resume >= 0 && time >= resume && mask != 0)
                motion = groove with { Time = time };

            if (!existing && motion.Time != time) continue;
            if (authored && motion.Clip == 33 && (k + 1 >= cues.Count ||
                cues[k + 1].Time - time > BlendTime + 13_000))
                FitPair(result, hands, i, ref motion, end);
            if ((motion.Clip is >= 100 and <= 106 or Idle) &&
                cue.Clip <= 18 && time + gap < end)
            {
                groove = cue;
                resume = time + gap;
            }
            else if (motion.Clip != Idle && motion.Clip < 100) resume = -1;
            result.Add(motion);
        }
        while (k < cues.Count) result.Add(cues[k++]);
        LimitBlends(result);
        return result;
    }

    // The controller queues each blend behind the last one. Even a run
    // of evenly spaced 150 ms cues eventually overruns its two slots.
    // Keep a rest or roll boundary in preference to a spare accent.
    private static void LimitBlends(List<Motion> cues)
    {
        long ready = -BlendTime, prior = -BlendTime;
        int kept = 0;
        for (int i = 0; i < cues.Count; ++i)
        {
            var cue = cues[i];
            if (cue.Time <= ready || (kept > 0 && cue.Time - cues[kept - 1].Time < MinCue))
            {
                if (cue.Clip != Idle && cue.Clip is not (>= 29 and <= 36) &&
                    !(cue.Clip == CrashHit && cues[kept - 1].Clip <= 18)) continue;
                --kept;
                ready = prior;
            }
            prior = ready;
            // A faster preceding loop also needs room for its scaled
            // transition, even if the queue was empty at its start.
            long boundary = kept == 0 ? 0 : cues[kept - 1].Time +
                (long)Math.Ceiling(BlendTime * (double)cues[kept - 1].Speed);
            ready = Math.Max(cue.Time, Math.Max(ready + BlendTime, boundary));
            cues[kept++] = cue;
        }
        cues.RemoveRange(kept, cues.Count - kept);
    }

    // Splice only the body series in the animation controller's private copy.
    // The remaining track includes the original pedal, hat and playable data.
    private byte[] SeparateRolls(ReadOnlySpan<byte> track, PerformanceDirections directions)
    {
        var rolls = FindRolls(directions, out var hands);
        if (rolls == null) return null;
        var input = new Reader(track[drumBodyStart..]);
        int count = input.Count(6);
        if (count == 0 || count > 100_000) return null;
        var original = new Motion[count];
        long t = 0;
        for (int i = 0; i < count; ++i)
        {
            t += input.Delta();
            var value = input.Take(5);
            original[i] = new Motion(t, value[0], BinaryPrimitives.ReadSingleLittleEndian(value[1..]));
        }

        var cues = new List<Motion>(count + rolls.Count);
        int index = 0;
        for (int r = 0; r < rolls.Count; ++r)
        {
            var roll = rolls[r];
            while (index < count && original[index].Time < roll.Start)
                cues.Add(original[index++]);
            // Do not extend a roll through a charted rest or replace a blast.
            int next = index;
            while (next < count && original[next].Time < roll.End &&
                   original[next].Clip is not (29 or 30 or Idle)) ++next;
            long end = next < count ? Math.Min(roll.End, original[next].Time) : roll.End;
            if (end - roll.Start < MinCue) continue;
            // A cached groove may briefly resume between two generated rolls.
            bool shortGroove = cues.Count >= 2 && cues[^1].Clip <= 18 &&
                cues[^2].Clip is (>= 33 and <= 36) or CrashHit && roll.Start - cues[^2].Time <= BlendTime;
            if (shortGroove || (cues.Count > 0 && roll.Start - cues[^1].Time < MinCue))
            {
                // Drop a short generic lead-in, never a specific strike or rest.
                if (cues[^1].Clip > 18 || (cues.Count > 1 && roll.Start - cues[^2].Time < MinCue)) continue;
                cues.RemoveAt(cues.Count - 1);
            }
            cues.Add(new Motion(roll.Start, roll.Clip, roll.Speed));
            if (roll.Crash >= 0 && roll.Crash < end) cues.Add(new Motion(roll.Crash, CrashHit, 1f));
            index = next;
            long following = Math.Min(r + 1 < rolls.Count ? rolls[r + 1].Start : Duration,
                                      index < count ? original[index].Time : Duration);
            // Consume the pair even if the second hit cannot fit. Resuming the
            // old groove on that same hit would cause the same overlap.
            if (roll.SecondCrash >= 0 && roll.SecondCrash < end &&
                end - roll.Crash > BlendTime && following - roll.SecondCrash >= MinCue)
                cues.Add(new Motion(roll.SecondCrash, CrashHit, 1f));
            if (index > 0 && end < Duration && end - cues[^1].Time >= MinCue &&
                following - end >= MinCue && following - cues[^1].Time > BlendTime)
                cues.Add(original[index - 1] with { Time = end });
        }
        while (index < count) cues.Add(original[index++]);
        cues = RefinePhrases(cues, hands, directions?.DrumHands.Count > 0);
        if (cues.Count > 100_000) return null;
        using var stream = new MemoryStream(track.Length);
        using var writer = new BinaryWriter(stream);
        writer.Write(track[..drumBodyStart]);
        writer.Write(cues.Count);
        long previous = 0;
        for (int i = 0; i < cues.Count; ++i)
        {
            var cue = cues[i];
            long delta = cue.Time - previous;
            if (delta > int.MaxValue || (i > 0 && delta <= 0)) return null;
            writer.Write7BitEncodedInt((int)delta);
            writer.Write(cue.Clip);
            writer.Write(cue.Speed);
            previous = cue.Time;
        }
        writer.Write(track[(track.Length - input.Remaining)..]);
        var bytes = stream.ToArray();
        return track.SequenceEqual(bytes) ? null : bytes;
    }
}
