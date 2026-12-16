using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;

namespace StageTourCustomSongs;

internal static partial class SongImporter
{
    private const int PlusKick = 1, ExpertFlam = 4;
    private const int Snare = 2, High = 4, Mid = 8, Floor = 16, Hat = 32, Ride = 64, Crash = 128;
    private const int Toms = High | Mid | Floor;
    private static readonly string[] DrumPhraseOrder =
        { "power", "solo", "single_roll", "double_roll", "fill", "disco_flip", "player_one", "player_two" };
    private static readonly Regex ChartDrumHit = new(@"\AN\s+(?:[0-5]|32)(?=\s)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex DrumMixEvent = new(@"\Amix[ _]+([0-3])[ _]+drums\d*(dnoflip|d)?\b\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Keep the six source lanes separate until all markers and layout hints are known.
    internal sealed class DrumHit
    {
        internal int Pads, Cymbals, Accents, Ghosts;
        internal bool ExtraKick, Flam;
    }

    internal sealed class DrumSource
    {
        internal readonly Dictionary<string, Dictionary<int, DrumHit>> Tiers =
            Difficulties.ToDictionary(tier => tier, _ => new Dictionary<int, DrumHit>());
        internal readonly List<(int Tick, int Note, bool On)> Animation = new();
        internal bool Pro, FiveLane;
        internal bool HasNotes => Tiers.Values.Any(hits => hits.Count != 0);

        // MIDI phrases shared across difficulties have an empty tier.
        private readonly Dictionary<(string Tier, string Label), List<(long Start, long End)>> phrases = new();

        internal DrumSource(Dictionary<string, string> ini)
        {
            bool Enabled(string key) => ini.GetValueOrDefault(key)?.Trim().ToLowerInvariant() is "true" or "1" or "yes";
            Pro = Enabled("pro_drums");
            FiveLane = Enabled("five_lane_drums");
        }

        internal DrumHit Hit(string tier, int tick)
        {
            var hits = Tiers[tier];
            if (!hits.TryGetValue(tick, out var hit)) hits[tick] = hit = new DrumHit();
            return hit;
        }

        internal List<(long Start, long End)> Phrases(string tier, string label)
        {
            var key = (tier, label);
            if (!phrases.TryGetValue(key, out var ranges)) phrases[key] = ranges = new();
            return ranges;
        }

        internal List<(long Start, long End)> FindPhrases(string tier, string label) =>
            phrases.GetValueOrDefault((tier, label));

        internal void ReadDiscoFlips(IEnumerable<(int Tick, string Text)> text, int lastTick, int tierIndex)
        {
            int? start = null;
            var ranges = Phrases(Difficulties[tierIndex], "disco_flip");
            foreach (var (tick, value) in text.OrderBy(entry => entry.Tick))
            {
                var match = DrumMixEvent.Match(value.Trim('[', ']', ' '));
                if (!match.Success || match.Groups[1].Value[0] - '0' != tierIndex) continue;
                if (match.Groups[2].Value.Equals("d", StringComparison.OrdinalIgnoreCase))
                    start ??= tick;
                else if (start.HasValue)
                {
                    ranges.Add((start.Value, tick));
                    start = null;
                }
            }
            if (start.HasValue) ranges.Add((start.Value, lastTick + 1L));
        }
    }

    internal static bool HasChartDrums(Dictionary<string, List<Row>> sections) =>
        Difficulties.Any(tier => sections.TryGetValue(tier + "drums", out var rows)
            && rows.Any(row => ChartDrumHit.IsMatch(row.Value)));

    internal static DrumSource ReadChartDrums(Dictionary<string, List<Row>> sections, Dictionary<string, string> ini)
    {
        var source = new DrumSource(ini);
        bool explicitPro = source.Pro && !source.FiveLane;
        for (int index = 0; index < Difficulties.Length; ++index)
        {
            string tier = Difficulties[index];
            if (!sections.TryGetValue(tier + "drums", out var rows)) continue;
            var soloMarks = new List<(int Tick, bool Starts)>();
            var mixEvents = new List<(int Tick, string Text)>();
            foreach (var (tick, kind, args, context) in Events(rows))
            {
                if (kind == "E")
                {
                    string name = Literal(args).Trim('[', ']', ' ').ToLowerInvariant();
                    if (name is "solo" or "solo_start" or "soloend" or "solo_end")
                        soloMarks.Add((tick, name is "solo" or "solo_start"));
                    else
                        mixEvents.Add((tick, name));
                    continue;
                }
                var fields = args.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                if (kind is not ("S" or "N") || fields.Length != 2)
                    throw new InvalidDataException($"{context}: unsupported drums event {kind}");
                int code = PositiveOrZero(fields[0], context);
                int duration = PositiveOrZero(fields[1], context);
                if (kind == "S")
                {
                    string label = code switch
                    {
                        2 => "power",
                        64 => "fill",
                        65 => "single_roll",
                        66 => "double_roll",
                        _ => null
                    };
                    if (label != null) source.Phrases(tier, label).Add((tick, tick + (long)duration));
                    continue;
                }
                switch (code)
                {
                    case >= 0 and <= 5:
                        source.Hit(tier, tick).Pads |= 1 << code;
                        source.FiveLane |= code == 5 && !explicitPro;
                        break;
                    case 32: source.Hit(tier, tick).ExtraKick = true; break;
                    case >= 34 and <= 38: source.Hit(tier, tick).Accents |= 1 << (code - 33); break;
                    case >= 40 and <= 44: source.Hit(tier, tick).Ghosts |= 1 << (code - 39); break;
                    case >= 66 and <= 68:
                        source.Hit(tier, tick).Cymbals |= 1 << (code - 64);
                        source.Pro = true;
                        break;
                    case 109: source.Hit(tier, tick).Flam = true; break;
                }
            }
            int? soloStart = null;
            foreach (var (tick, starts) in soloMarks.OrderBy(mark => mark.Tick))
            {
                if (starts) soloStart ??= tick;
                else if (soloStart.HasValue)
                {
                    source.Phrases(tier, "solo").Add((soloStart.Value, tick));
                    soloStart = null;
                }
            }
            var hits = source.Tiers[tier];
            source.ReadDiscoFlips(mixEvents, hits.Count == 0 ? 0 : hits.Keys.Max(), index);
            foreach (var (tick, hit) in hits)
                if (hit.Pads == 0 && !hit.ExtraKick) hits.Remove(tick);
        }
        return source;
    }

    internal static DrumSource ReadMidiDrums(List<MidiTrack> tracks, Dictionary<string, string> ini)
    {
        var drum = tracks.FirstOrDefault(t => t.Name == "PART DRUMS")
            ?? tracks.FirstOrDefault(t => t.Name == "PART DRUM");
        if (drum == null) return null;
        var source = new DrumSource(ini);
        var intervals = new Dictionary<int, List<(int Start, int End)>>();
        List<(int Start, int End)> Ranges(int pitch)
        {
            if (!intervals.TryGetValue(pitch, out var ranges)) intervals[pitch] = ranges = new();
            return ranges;
        }
        var markers = drum.Keys.Where(e => e.Pitch is 103 or 105 or 106 or >= 109 and <= 112
            or 116 or >= 120 and <= 124 or 126 or 127);
        foreach (var (key, ranges) in PairedRanges(markers))
            Ranges(key.Pitch).AddRange(ranges);
        source.Pro |= Ranges(110).Count + Ranges(111).Count + Ranges(112).Count > 0;
        source.FiveLane |= !source.Pro && drum.Keys.Any(e => e.Starts && e.Pitch is 65 or 77 or 89 or 101);
        bool dynamics = drum.Text.Any(e => e.Text.Trim('[', ']', ' ').Equals(
            "enable_chart_dynamics", StringComparison.OrdinalIgnoreCase));
        var toms = new[] { new TickRanges(Ranges(110)), new TickRanges(Ranges(111)), new TickRanges(Ranges(112)) };
        var flams = new TickRanges(Ranges(109));

        // The legacy guitar multiplier_note override never changes drum phrases.
        void AddPhrase(int pitch, string label)
        {
            foreach (var (start, end) in Ranges(pitch)) source.Phrases("", label).Add((start, end));
        }
        AddPhrase(103, "solo");
        AddPhrase(105, "player_one");
        AddPhrase(106, "player_two");
        AddPhrase(116, "power");
        AddPhrase(126, "single_roll");
        AddPhrase(127, "double_roll");
        for (int pitch = 120; pitch <= 124; ++pitch)
            if (Ranges(pitch).Count != 0)
            {
                AddPhrase(pitch, "fill");
                break;
            }

        int lastTick = 0;
        foreach (var (tick, channel, note, starts) in drum.Keys)
        {
            lastTick = Math.Max(lastTick, tick);
            if (note == 25 || (starts && note is >= 26 and <= 51 and not 33))
            {
                source.Animation.Add((tick, note, starts));
                continue;
            }
            if (!starts) continue;
            if (note == 95)
            {
                source.Hit("expert", tick).ExtraKick = true;
                continue;
            }
            if (note is < 60 or > 101 || note % 12 > 5) continue;
            int lane = note % 12;
            var hit = source.Hit(Difficulties[(note - 60) / 12], tick);
            hit.Pads |= 1 << lane;
            if (source.Pro && lane is >= 2 and <= 4 && !toms[lane - 2].Contains(tick))
                hit.Cymbals |= 1 << lane;
            if (dynamics && lane != 0 && drum.DrumVelocity.TryGetValue((tick, channel, note), out int strength))
            {
                if (strength == 127) hit.Accents |= 1 << lane;
                else if (strength == 1) hit.Ghosts |= 1 << lane;
            }
            hit.Flam = flams.Contains(tick);
        }
        for (int i = 0; i < Difficulties.Length; ++i)
            source.ReadDiscoFlips(drum.Text, lastTick, i);
        return source;
    }

    internal readonly record struct DrumGem(long Time, byte Lanes, byte Dynamics, byte Flags);

    internal sealed class DrumTrack
    {
        internal readonly Dictionary<string, List<DrumGem>> Notes = new();
        internal bool Pro;

        internal Dictionary<string, long> PlayableEnds()
        {
            var ends = new Dictionary<string, long>();
            foreach (var (tier, hits) in Notes)
            {
                // A trailing double kick alone is invisible on standard Expert.
                for (int i = hits.Count - 1; i >= 0; --i)
                    if ((hits[i].Flags & PlusKick) == 0 || (hits[i].Lanes & ~1) != 0)
                    {
                        ends[tier] = hits[i].Time + 1;
                        break;
                    }
            }
            if (Notes.TryGetValue("expert", out var expert) && expert.Any(hit => (hit.Flags & PlusKick) != 0))
                ends["expert_plus"] = expert[^1].Time + 1;
            return ends;
        }
    }

    private static (int Lanes, int Dynamics) MapDrumHit(DrumHit hit, bool fiveLane, Action<string> warn)
    {
        int lanes = 0, dynamics = 0;
        for (int lane = 0; lane <= 5; ++lane)
        {
            int bit = 1 << lane;
            if ((hit.Pads & bit) == 0) continue;
            int color = lane, native = lane;
            if (lane == 5)
            {
                // A fifth pad on Pro is a green tom. Shift it to blue on a collision if possible.
                color = native = (hit.Pads & (Mid | Floor)) == Floor ? 3 : 4;
                if (fiveLane && (hit.Pads & (Mid | Floor)) == (Mid | Floor))
                    warn?.Invoke("A five-lane drum chord uses blue, orange and green together. Pro Drums keeps all three as distinct hits.");
            }
            else if (fiveLane ? lane is 2 or 4 : (hit.Cymbals & bit) != 0)
                native += 3;
            lanes |= 1 << native;
            if (color == 0) continue;
            if ((hit.Accents & bit) != 0) dynamics |= 1 << (color - 1);
            else if ((hit.Ghosts & bit) != 0) dynamics |= 1 << (color + 3);
        }
        return (lanes, dynamics);
    }

    private static bool DrumDeltasFit(IEnumerable<long> times)
    {
        long previous = 0;
        foreach (long time in times)
        {
            if (time - previous > int.MaxValue) return false;
            previous = time;
        }
        return true;
    }

    internal static DrumTrack CompileDrums(DrumSource source, TempoMap tempo, Action<string> warn)
    {
        if (source == null || !source.HasNotes) return null;
        if (source.FiveLane) warn("Five-lane drum hits were mapped to the native four-lane Pro layout.");
        var track = new DrumTrack { Pro = source.Pro || source.FiveLane };
        foreach (var (tier, hits) in source.Tiers)
        {
            var gems = new List<DrumGem>(hits.Count);
            foreach (var (tick, hit) in hits.OrderBy(pair => pair.Key))
            {
                long time = tempo.Time(tick);
                if (time < 0)
                    throw new InvalidDataException(FormattableString.Invariant($"Drums chart: note at tick {tick} falls outside the song"));
                if (gems.Count != 0 && time <= gems[^1].Time)
                    throw new InvalidDataException(FormattableString.Invariant($"Drums chart: notes at nearby ticks share a time at tick {tick}"));
                var (lanes, dynamics) = MapDrumHit(hit, source.FiveLane, warn);
                byte flags = 0;
                // A regular kick at the same tick must not cancel the authored double kick.
                if (hit.ExtraKick && tier == "expert")
                {
                    lanes |= 1;
                    flags |= PlusKick;
                }
                if (hit.Flam)
                {
                    if (tier == "expert") flags |= ExpertFlam;
                    else warn("The native chart stores flam markers only on Expert drums.");
                }
                if (lanes != 0) gems.Add(new DrumGem(time, (byte)lanes, (byte)dynamics, flags));
            }
            if (gems.Count != 0) track.Notes[tier] = gems;
        }
        if (track.Notes.Count == 0) return null;
        foreach (var gems in track.Notes.Values)
            if (!DrumDeltasFit(gems.Select(gem => gem.Time)))
                throw new InvalidDataException("A drum-note time gap exceeds the native chart's signed 32-bit delta range.");
        return track;
    }

    private static Dictionary<string, List<(long Time, long Value)>> CompileDrumPhrases(
        DrumTrack track, DrumSource source, TempoMap tempo, long endUs, Action<string> warn,
        Dictionary<string, List<(long Time, long Value)>> variants)
    {
        List<(long Time, long Value)> Map(List<(long Start, long End)> ranges, string label)
        {
            if (ranges == null) return new();
            var spans = new HashSet<(long Time, long Value)>();
            foreach (var (start, end) in ranges)
            {
                long from = Math.Max(0, tempo.Time(start)), to = Math.Min(endUs, tempo.Time(end));
                if (from < to) spans.Add((from, to - from));
            }
            var result = spans.ToList();
            result.Sort();
            if (!DrumDeltasFit(result.Select(pair => pair.Time)) || result.Any(pair => pair.Value > int.MaxValue))
            {
                warn($"Drum {label.Replace('_', ' ')} phrases were omitted because their timing exceeds the native chart range.");
                result.Clear();
            }
            return result;
        }

        var phrases = new Dictionary<string, List<(long Time, long Value)>>();
        foreach (string label in DrumPhraseOrder)
        {
            var raw = Difficulties.Reverse().Where(track.Notes.ContainsKey)
                .Select(tier => source.FindPhrases(tier, label)).FirstOrDefault(ranges => ranges?.Count > 0);
            phrases[label] = Map(raw ?? source.FindPhrases("", label), label);
        }
        if (variants != null && track.Notes.Count > 1)
        {
            foreach (string tier in track.Notes.Keys)
            {
                var own = Map(source.FindPhrases(tier, "power"), "power");
                if (!own.SequenceEqual(phrases["power"]))
                    variants["6." + CultureInfo.InvariantCulture.TextInfo.ToTitleCase(tier)] = own;
            }
        }
        return phrases;
    }

    private readonly record struct HandStrike(int Tick, int Mask, long Time);
    private readonly record struct DrumCue(byte Kind, float Speed);

    private static int MidiHandMask(int note) => note switch
    {
        >= 26 and <= 29 => Snare,
        30 or 31 => Hat,
        32 or 48 or 49 => Mid,
        >= 34 and <= 41 or 44 or 45 => Crash,
        42 or 43 => Ride,
        46 or 47 => High,
        50 or 51 => Floor,
        _ => 0
    };

    private static List<HandStrike> DrumHands(DrumSource source, TempoMap tempo, long endUs,
        Dictionary<int, byte> hats)
    {
        var hands = new Dictionary<int, int>();
        foreach (var (tick, note, on) in source.Animation)
        {
            if (note == 25) hats[tick] = (byte)(on ? 1 : 0);
            else hands[tick] = hands.GetValueOrDefault(tick) | MidiHandMask(note);
        }
        // Fill only passages at least a beat away from authored hand cues.
        // A slightly late playable gem must not trigger another strike.
        var authored = hands.Keys.ToArray();
        Array.Sort(authored);
        foreach (string tier in Difficulties.Reverse())
        {
            var playable = source.Tiers[tier];
            if (!playable.Values.Any(hit => (hit.Pads & ~1) != 0)) continue;
            foreach (var (tick, hit) in playable)
            {
                if (authored.Length != 0)
                {
                    int i = Array.BinarySearch(authored, tick);
                    if (i >= 0) continue;
                    i = ~i;
                    if ((i > 0 && tick - authored[i - 1] < tempo.Resolution)
                        || (i < authored.Length && authored[i] - tick < tempo.Resolution)) continue;
                }
                int mask = MapDrumHit(hit, source.FiveLane, null).Lanes & ~1;
                // The yellow pad usually keeps time in legacy four-pad charts.
                if (!source.Pro && !source.FiveLane && (mask & High) != 0) mask = (mask ^ High) | Hat;
                if (mask != 0) hands[tick] = mask;
            }
            break;
        }
        var strikes = new List<HandStrike>(hands.Count);
        foreach (var (tick, mask) in hands.OrderBy(pair => pair.Key))
        {
            long time = tempo.Time(tick);
            if (time >= 0 && time < endUs) strikes.Add(new HandStrike(tick, mask, time));
        }
        return strikes;
    }

    // Native DrummerBodyAnimationType clip indices.
    private const int TwoBack = 3, TwoFront = 7, FourBack = 11, FourFront = 15;
    private const byte FlamHit = 100, CrashHit = 102, RideHit = 103, SnareRide = 104,
        SnareCrash = 105, TomHit = 106, DrumFill = 111, DrumIdle = 200;
    private static readonly float[] DrumSpeeds = { 0.5f, 0.75f, 1f, 1.5f, 2f };

    private static DrumCue DrumPattern(List<HandStrike> hands, int start, int end, int resolution)
    {
        int first = hands[start].Mask, count = end - start;
        bool snareFirst = (first & Snare) != 0;
        if (count == 1)
        {
            if ((first & Crash) != 0) return new DrumCue(snareFirst ? SnareCrash : CrashHit, 1f);
            if (snareFirst) return new DrumCue((first & Ride) != 0 ? SnareRide : FlamHit, 1f);
            return new DrumCue((first & Toms) != 0 ? TomHit : RideHit, 1f);
        }

        // Median spacing is stable even when a groove has occasional pickups.
        int[] gaps = new int[count - 1];
        Span<int> strikes = stackalloc int[8];
        strikes.Clear();
        int surfaces = 0;
        for (int i = start; i < end; ++i)
        {
            if (i > start) gaps[i - start - 1] = hands[i].Tick - hands[i - 1].Tick;
            int mask = hands[i].Mask;
            surfaces |= mask;
            for (int lane = 1; lane <= 7; ++lane)
                if ((mask & (1 << lane)) != 0) ++strikes[lane];
        }
        Array.Sort(gaps);
        double spacing = (gaps[(gaps.Length - 1) / 2] + (double)gaps[gaps.Length / 2]) / 2;
        double density = resolution / spacing, speed;
        int kind;
        if (BitOperations.IsPow2(surfaces) && ((surfaces & (Snare | Toms)) != 0 || density >= 2.8))
        {
            // Native roll clips 33 through 39 follow the seven hand lanes.
            kind = 32 + BitOperations.Log2((uint)surfaces);
            speed = density / 4;
        }
        else if (strikes[2] + strikes[3] + strikes[4] > count / 2)
            return new DrumCue(DrumFill, 1f);
        else
        {
            // Groove variations are ordered hi-hat, ride, crash, middle tom.
            ReadOnlySpan<int> lanes = stackalloc int[] { 5, 6, 7, 3 };
            int variant = 0;
            for (int i = 1; i < lanes.Length; ++i)
                if (strikes[lanes[i]] > strikes[lanes[variant]]) variant = i;
            if (strikes[1] == 0 && variant < 3)
            {
                kind = variant;
                speed = density;
            }
            else if (density < 1.5)
            {
                kind = (snareFirst ? TwoFront : TwoBack) + variant;
                speed = density;
            }
            else
            {
                kind = (snareFirst ? FourFront : FourBack) + variant;
                speed = density / 2;
            }
        }
        float nearest = DrumSpeeds[0];
        foreach (float candidate in DrumSpeeds)
            if (Math.Abs(candidate - speed) < Math.Abs(nearest - speed)) nearest = candidate;
        return new DrumCue((byte)kind, nearest);
    }

    private static void CompileDrumMotion(DrumSource source, TempoMap tempo, long endUs,
        List<(long Time, DrumCue Value)> body, List<(long Time, byte Value)> changes)
    {
        var hats = new Dictionary<int, byte>();
        var hands = DrumHands(source, tempo, endUs, hats);
        if (hands.Count == 0) return;
        int i = 0;
        while (i < hands.Count)
        {
            var (tick, _, start) = hands[i];
            long period = tempo.PeriodAt(tick);
            long rest = Math.Clamp(period * 3 / 2, 900_000, 1_600_000);
            int j = i + 1;
            while (j < hands.Count && hands[j].Tick - tick < 4L * tempo.Resolution
                && hands[j].Time - hands[j - 1].Time < rest) ++j;
            var cue = DrumPattern(hands, i, j, tempo.Resolution);
            if (body.Count == 0 || (start - body[^1].Time >= 75_000 && (cue != body[^1].Value || cue.Kind >= FlamHit)))
                body.Add((start, cue));
            long last = hands[j - 1].Time;
            if (j == hands.Count || hands[j].Time - last >= rest)
            {
                long idle = Math.Min(last + Math.Min(period, 600_000), endUs - 1);
                if (idle - body[^1].Time >= 75_000) body.Add((idle, new DrumCue(DrumIdle, 1f)));
            }
            i = j;
        }
        // Visual gaps outside the format's range must never reject a playable song.
        if (!DrumDeltasFit(body.Select(cue => cue.Time)))
        {
            body.Clear();
            return;
        }
        foreach (var (tick, mode) in hats.OrderBy(pair => pair.Key))
        {
            long time = Math.Max(0, tempo.Time(tick));
            if (time >= endUs) break;
            if (changes.Count > 0 && changes[^1].Time == time) changes.RemoveAt(changes.Count - 1);
            if (mode != (changes.Count > 0 ? changes[^1].Value : 0)) changes.Add((time, mode));
        }
        if (changes.Count > 0 && changes[^1].Value != 0 && changes[^1].Time < body[^1].Time)
            changes.Add((body[^1].Time, 0));
        if (!DrumDeltasFit(changes.Select(change => change.Time))) changes.Clear();
    }

    private static List<(long Time, byte Value)> ExpertDrumFlags(List<DrumGem> hits)
    {
        var flags = new List<(long Time, byte Value)>();
        if (hits == null) return flags;
        int last = hits.FindLastIndex(hit => hit.Flags != 0);
        long previous = 0;
        for (int i = 0; i <= last; ++i)
        {
            var hit = hits[i];
            if (hit.Time - previous > int.MaxValue)
            {
                // Bridge long gaps with a neutral flag on an existing Expert hit.
                previous = hits[i - 1].Time;
                flags.Add((previous, 0));
            }
            if (hit.Flags == 0) continue;
            flags.Add((hit.Time, hit.Flags));
            previous = hit.Time;
        }
        return flags;
    }

    internal static byte[] EncodeDrums(DrumTrack track, DrumSource source, TempoMap tempo, long endUs,
        Action<string> warn, Dictionary<string, List<(long Time, long Value)>> variants, bool motion)
    {
        if (track == null) return Array.Empty<byte>();
        var phrases = CompileDrumPhrases(track, source, tempo, endUs, warn, variants);
        var body = new List<(long Time, DrumCue Value)>();
        var hats = new List<(long Time, byte Value)>();
        if (motion) CompileDrumMotion(source, tempo, endUs, body, hats);
        return ChartBytes(writer =>
        {
            foreach (string label in DrumPhraseOrder) WriteSeries(writer, phrases[label], WriteVar);
            WriteSeries(writer, body, (w, cue) =>
            {
                w.Write(cue.Kind);
                w.Write(cue.Speed);
            });
            writer.Write(0); // The game builds the pedal timeline from kick notes.
            WriteSeries(writer, hats, (w, mode) => w.Write(mode));
            foreach (string tier in Difficulties)
            {
                if (!track.Notes.TryGetValue(tier, out var hits))
                {
                    writer.Write(0);
                    continue;
                }
                WriteSeries(writer, hits.Select(hit => (hit.Time, hit)), (w, gem) =>
                {
                    w.Write(gem.Lanes);
                    w.Write(gem.Dynamics);
                });
            }
            WriteSeries(writer, ExpertDrumFlags(track.Notes.GetValueOrDefault("expert")), (w, mark) => w.Write(mark));
        });
    }
}
