using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using MetadataFields = System.Collections.Generic.Dictionary<string, string>;
using Phrases = System.Collections.Generic.List<(long Time, long Value)>;

namespace StageTourCustomSongs;

internal static partial class SongImporter
{
    internal static readonly string[] Difficulties = { "easy", "medium", "hard", "expert" };
    private static readonly (string Suffix, string Label)[] GrooveTracks =
        { ("doublebass", "Bass"), ("doublerhythm", "Rhythm guitar") };
    private const RegexOptions ChartCase = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly Regex SectionHeader = new(@"\A\[([^\[\]]+)\]\s*(\{)?\z");
    internal static readonly Regex NamedSection = new(@"\A(?:section|prc)[ _]+(.+)\z", ChartCase);
    private static readonly Regex DisplayName = new(@"\A\[(?:section|prc)[ _]+.+?\]\s+""(.+)""\z", ChartCase);
    private static readonly Regex GuitarHit = new(@"\AN\s+\+?0*[0-47]\s+\+?\d+\z", ChartCase);

    internal readonly record struct Row(int Line, string Key, string Value);

    internal static string UnplayableReason(int skipped, bool keys, bool vocals, string error = null)
    {
        string message = "No playable Lead, Groove, Drums or Vocals notes were found.";
        if (!string.IsNullOrEmpty(error)) return message + " " + error;
        if (skipped != 0) return message + " No open notes fall within the audio. Check the audio file, Offset and delay.";
        if (keys) message += " Custom keyboard parts are unsupported.";
        if (vocals) message += " Lead vocals require a playable PART VOCALS track in notes.mid.";
        return message;
    }

    private static string WithoutComment(string line)
    {
        int comment = line.IndexOf("//", StringComparison.Ordinal);
        int pos = 0;
        while (comment >= 0)
        {
            int quote = line.IndexOf('"', pos, comment - pos);
            if (quote < 0) return line[..comment].Trim();
            int end = line.IndexOf('"', quote + 1);
            if (end < 0) return line[..comment].Trim();
            pos = end + 1;
            if (pos > comment) comment = line.IndexOf("//", pos, StringComparison.Ordinal);
        }
        return line.Trim();
    }

    private static Dictionary<string, List<Row>> SplitSections(string text, bool lyricsOnly)
    {
        var sections = new Dictionary<string, List<Row>>();
        string current = null;
        bool opened = false;
        int number = 0;
        using var reader = new StringReader(text);
        while (reader.ReadLine() is string raw)
        {
            number++;
            string line = WithoutComment(raw);
            if (line.Length == 0) continue;
            if (current == null && SectionHeader.Match(line) is { Success: true } header)
            {
                string name = header.Groups[1].Value;
                current = name.Trim().ToLowerInvariant();
                if (!sections.TryAdd(current, new List<Row>()))
                    throw new InvalidDataException($"notes.chart:{number}: repeated section [{name}]");
                opened = header.Groups[2].Success;
            }
            else if (current != null && !opened && line == "{") opened = true;
            else if (current != null && opened && line == "}") current = null;
            else
            {
                int equals = line.IndexOf('=');
                if (current == null || !opened || equals < 0)
                    throw new InvalidDataException($"notes.chart:{number}: expected a section or field inside braces");
                if (!lyricsOnly || current is "song" or "synctrack" or "events")
                    sections[current].Add(new Row(number, line[..equals].Trim(), line[(equals + 1)..].Trim()));
            }
        }
        if (current != null) throw new InvalidDataException($"notes.chart: missing closing brace for [{current}]");
        return sections;
    }

    internal static string Literal(string value) =>
        value.StartsWith('"') && value.EndsWith('"') ? (value.Length == 1 ? "" : value[1..^1]) : value;

    internal static string EventText(string value)
    {
        value = value.Trim();
        var quoted = DisplayName.Match(value);
        if (quoted.Success) return "section " + quoted.Groups[1].Value;
        return value.StartsWith('[') && value.EndsWith(']') ? value[1..^1].Trim() : value;
    }

    // Keep syntactically valid oversized values distinct from malformed fields.
    // The largest possible note length and distance between ticks both fit Int32.
    private static bool ChartInteger(string value, out long number)
    {
        if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out number)) return true;
        if (value == null) return false;
        value = value.Trim();
        if (value.Contains('_'))
        {
            if (!Regex.IsMatch(value, @"\A[+-]?[0-9](?:_?[0-9])*\z")) return false;
            value = value.Replace("_", "");
            if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out number)) return true;
        }
        if (!Regex.IsMatch(value, @"\A[+-]?[0-9]+\z")) return false;
        number = value.StartsWith('-') ? long.MinValue : long.MaxValue;
        return true;
    }

    internal static int PositiveOrZero(string value, string context)
    {
        if (value == null) throw new InvalidDataException($"{context}: missing whole number");
        if (!ChartInteger(value, out long result))
        {
            string shown = value.Replace("\\", "\\\\").Replace("'", "\\'");
            throw new InvalidDataException($"{context}: expected a whole number, got '{shown}'");
        }
        if (result is >= 0 and <= int.MaxValue) return (int)result;
        throw new InvalidDataException($"{context}: expected a non-negative 32-bit value");
    }

    internal static int IniInt(MetadataFields ini, string key, int fallback)
    {
        string value = ini.GetValueOrDefault(key, "").Trim();
        if (value.Length == 0) return fallback;
        if (ChartInteger(value, out long result)) return (int)Math.Clamp(result, int.MinValue, int.MaxValue);
        throw new InvalidDataException($"song.ini {key} must be a whole number");
    }

    internal static int GuitarHopoThreshold(int resolution, MetadataFields ini, int fallback)
    {
        int value = IniInt(ini, "hopo_frequency", 0);
        if (value > 0) return value;
        return ini.GetValueOrDefault("eighthnote_hopo", "").Trim().ToLowerInvariant() is "1" or "true"
            ? resolution / 2 + 1 : fallback;
    }

    internal static int GuitarSustainCutoff(MetadataFields ini, int fallback)
    {
        int value = IniInt(ini, "sustain_cutoff_threshold", fallback);
        return value < 0 ? fallback : value;
    }

    internal static IEnumerable<(int Tick, string Code, string Args, string Context)> Events(IEnumerable<Row> rows)
    {
        foreach (var (line, key, value) in rows)
        {
            string context = $"notes.chart:{line}";
            var parts = value.Split((char[])null, 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2) throw new InvalidDataException($"{context}: incomplete chart event");
            yield return (PositiveOrZero(key, context), parts[0].ToUpperInvariant(), parts[1], context);
        }
    }

    // Division with ties to even, including negative offsets before the audio starts.
    private static BigInteger ChartRound(BigInteger value, BigInteger divisor)
    {
        var whole = BigInteger.DivRem(value, divisor, out var remainder);
        int compare = (BigInteger.Abs(remainder) * 2).CompareTo(divisor);
        return compare > 0 || (compare == 0 && !whole.IsEven) ? whole + value.Sign : whole;
    }

    private readonly record struct ChartFraction(BigInteger Value, BigInteger Denominator)
    {
        internal BigInteger Round() => ChartRound(Value, Denominator);
        internal long RelativeTick(int tick) => (long)ChartRound(tick * Denominator - Value, Denominator);
    }

    private readonly record struct Signature(int Tick, byte Numerator, byte Exponent);
    private readonly record struct Period(long Value, int Divisor)
    {
        internal int Native => (int)ChartRound(Value, Divisor);
    }

    internal sealed class TempoMap
    {
        internal readonly int Resolution;
        private readonly int[] ticks, periods;
        private readonly long[] wholePeriodStarts;
        private readonly BigInteger[] starts, steps;
        private readonly BigInteger units;
        private readonly Signature[] signatures;
        internal double Bpm { get; }

        internal TempoMap(int resolution, int offsetUs, IEnumerable<Row> rows)
        {
            Resolution = resolution;
            var tempos = new Dictionary<int, Period>();
            var meters = new Dictionary<int, Signature>();
            foreach (var (tick, code, args, context) in Events(rows))
            {
                string[] fields = args.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                if (code is "U" or "B" && fields.Length == 1)
                {
                    int value = PositiveOrZero(fields[0], context);
                    if (value == 0 || tempos.ContainsKey(tick))
                        throw new InvalidDataException($"{context}: tempo must be positive and occur once at each tick");
                    var p = code == "U" ? new Period(value, 1) : new Period(60_000_000_000, value);
                    var native = ChartRound(p.Value, p.Divisor);
                    if (native <= 0 || native > int.MaxValue)
                        throw new InvalidDataException($"{context}: tempo exceeds the native chart's range");
                    tempos[tick] = p;
                }
                else if (code == "TS" && fields.Length is 1 or 2)
                {
                    int number = PositiveOrZero(fields[0], context);
                    int exponent = fields.Length == 1 ? 2 : PositiveOrZero(fields[1], context);
                    if (number is < 1 or > 255 || exponent > 7 || meters.ContainsKey(tick))
                        throw new InvalidDataException($"{context}: time signature has an unsupported numerator, denominator, or duplicate tick");
                    meters[tick] = new Signature(tick, (byte)number, (byte)exponent);
                }
                else if (code == "A" && fields.Length == 1) PositiveOrZero(fields[0], context);
                else throw new InvalidDataException($"{context}: use B for tempo, TS for time signature, or A for a tempo anchor");
            }

            tempos.TryAdd(0, new Period(500_000, 1));
            meters.TryAdd(0, new Signature(0, 4, 2));
            signatures = meters.Values.OrderBy(s => s.Tick).ToArray();
            ticks = tempos.Keys.OrderBy(t => t).ToArray();
            var first = tempos[0];
            double bpm = 60_000_000d / ((double)first.Value / first.Divisor);
            Bpm = double.Parse(bpm.ToString("F3", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

            // Share a denominator across tempo changes. Cap unrelated fractional
            // BPMs at 48 bits per quarter, just as in existing score revisions.
            BigInteger scale = 1;
            foreach (var p in tempos.Values)
            {
                var denominator = p.Divisor / BigInteger.GreatestCommonDivisor(p.Value, p.Divisor);
                scale *= denominator / BigInteger.GreatestCommonDivisor(scale, denominator);
                if (scale > 1L << 48)
                {
                    scale = 1L << 48;
                    break;
                }
            }
            units = resolution * scale;
            starts = new BigInteger[ticks.Length];
            steps = new BigInteger[ticks.Length];
            periods = new int[ticks.Length];
            if (scale.IsOne) wholePeriodStarts = new long[ticks.Length];
            for (int i = 0; i < ticks.Length; i++)
            {
                var p = tempos[ticks[i]];
                periods[i] = p.Native;
                steps[i] = ChartRound(p.Value * scale, p.Divisor);
                starts[i] = i == 0 ? offsetUs * units : starts[i - 1] + (ticks[i] - ticks[i - 1]) * steps[i - 1];
                if (wholePeriodStarts != null) wholePeriodStarts[i] = (long)starts[i];
            }
        }

        private int Index(long tick)
        {
            if (tick >= ticks[^1]) return ticks.Length - 1;
            if (tick <= 0) return 0;
            int i = Array.BinarySearch(ticks, (int)tick);
            return i < 0 ? ~i - 1 : i;
        }

        internal int PeriodAt(long tick) => periods[Index(tick)];

        internal long Time(long tick)
        {
            int i = Index(tick);
            // MIDI and integer-period charts need no large-number allocations
            // for normal note lookups. Two signed 32-bit products fit in Int64.
            if (wholePeriodStarts != null && tick is >= 0 and <= int.MaxValue)
            {
                long scaled = wholePeriodStarts[i] + (tick - ticks[i]) * periods[i];
                long whole = Math.DivRem(scaled, Resolution, out long remainder);
                long twice = Math.Abs(remainder) * 2;
                return twice > Resolution || (twice == Resolution && (whole & 1) != 0)
                    ? whole + Math.Sign(remainder) : whole;
            }
            return (long)ChartRound(starts[i] + (tick - ticks[i]) * steps[i], units);
        }

        private int IndexAt(BigInteger scaled)
        {
            int i = Array.BinarySearch(starts, scaled);
            return i < 0 ? Math.Max(0, ~i - 1) : i;
        }

        private ChartFraction TickAt(long time)
        {
            var scaled = time * units;
            int i = IndexAt(scaled);
            return new ChartFraction(ticks[i] * steps[i] + scaled - starts[i], steps[i]);
        }

        internal bool ValidMarker(int tick, long latest) => tick >= TickAt(latest).Round() + Resolution;

        internal byte[] Sync()
        {
            var origin = TickAt(0);
            int first = IndexAt(0);
            var changes = new Dictionary<long, int> { [0] = periods[first] };
            for (int i = first + 1; i < ticks.Length; i++)
                changes[origin.RelativeTick(ticks[i])] = periods[i];
            var meters = new Dictionary<long, Signature> { [0] = signatures[0] };
            foreach (var meter in signatures.Skip(1))
                meters[Math.Max(0, origin.RelativeTick(meter.Tick))] = meter;
            return ChartBytes(writer =>
            {
                WriteSeries(writer, changes.OrderBy(k => k.Key).Select(k => (k.Key, k.Value)), (w, p) => w.Write(p));
                WriteSeries(writer, meters.OrderBy(k => k.Key).Select(k => (k.Key, k.Value)), (w, s) =>
                {
                    w.Write(s.Numerator);
                    w.Write(s.Exponent);
                });
            });
        }

        internal List<(long Time, byte Value)> Beats(long durationUs)
        {
            var beats = new List<(long Time, byte Value)>();
            var origin = TickAt(0);
            var last = TickAt(durationUs);
            int remaining = 1_000_000;
            // Each signature has a power-of-two denominator. Iterate in its
            // own units so a fractional beat cannot accumulate rounding drift.
            for (int i = 0; i < signatures.Length; ++i)
            {
                var (start, number, exponent) = signatures[i];
                if (start * last.Denominator >= last.Value) break;
                int denominator = 1 << exponent;
                long length = 4L * Resolution;
                var beat = BigInteger.Max(0, (origin.Value - start * origin.Denominator) * denominator
                    / (length * origin.Denominator));
                var tick = (long)start * denominator + beat * length;
                var stop = last;
                if (i + 1 < signatures.Length && signatures[i + 1].Tick * last.Denominator < last.Value)
                    stop = new ChartFraction(signatures[i + 1].Tick, 1);
                var limit = stop.Value * denominator;
                if ((tick + (long)remaining * length) * stop.Denominator < limit)
                    throw new InvalidDataException("The chart exceeds the beat limit. Check the tempo and final note.");
                for (; tick * stop.Denominator < limit; tick += length, beat++, remaining--)
                {
                    int j = tick >= (long)ticks[^1] * denominator ? ticks.Length - 1 : Index((long)(tick / denominator));
                    long time = (long)ChartRound(starts[j] * denominator
                        + (tick - (long)ticks[j] * denominator) * steps[j], units * denominator);
                    if (time < 0 || time >= durationUs) continue;
                    byte kind = (byte)(beat % number == 0 ? 0 : 1);
                    if (beats.Count > 0 && time == beats[^1].Time)
                    {
                        if (kind == 0) beats[^1] = (time, kind);
                    }
                    else beats.Add((time, kind));
                }
            }
            return beats;
        }
    }

    private sealed class GuitarTier
    {
        internal readonly List<(long Time, (byte Mask, long Length) Value)> Hits = new();
        internal readonly Phrases Powers = new(), Solos = new();
        internal long End;
        internal int Skipped;
    }

    private sealed class GuitarPart
    {
        internal readonly Dictionary<string, GuitarTier> Tiers = new();
        internal readonly Dictionary<string, long> Ends = new();
        internal int Skipped;
        internal Phrases Powers, Solos;
        internal bool Playable => Tiers.Count != 0;

        internal void Finish(long endUs, string part, Action<string> warn,
            Dictionary<string, Phrases> variants, int index)
        {
            Phrases Trim(Phrases entries, string kind)
            {
                var result = new Phrases();
                if (entries == null) return result;
                long previous = 0;
                int count = 0;
                foreach (var (time, length) in entries)
                {
                    if (time >= endUs) break;
                    count++;
                    long clipped = Math.Min(length, endUs - time);
                    if (time - previous > int.MaxValue || clipped > int.MaxValue) continue;
                    result.Add((time, clipped));
                    previous = time;
                }
                int omitted = count - result.Count;
                if (omitted > 0)
                {
                    string noun = omitted == 1 ? "phrase" : "phrases";
                    warn($"Omitted {omitted} {part} {kind} {noun} because the timing exceeds the native chart range.");
                }
                return result;
            }

            bool InRange(Phrases entries) => entries.Count != 0 && entries[0].Time < endUs;
            Powers = Trim(Tiers.Values.Select(t => t.Powers).LastOrDefault(InRange), "power");
            if (variants != null && Tiers.Count > 1)
                foreach (var (difficulty, tier) in Tiers)
                {
                    var own = Trim(tier.Powers, "power");
                    if (!own.SequenceEqual(Powers)) variants[$"{index}.{TierName(difficulty)}"] = own;
                }
            Solos = Trim(Tiers.Values.Select(t => t.Solos).LastOrDefault(InRange), "solo");
        }

        internal byte[] Encode(Phrases positions, bool keepSolos = true)
        {
            if (!Playable) return Array.Empty<byte>();
            return ChartBytes(writer =>
            {
                WriteSeries(writer, Powers, WriteVar);
                if (keepSolos) WriteSeries(writer, Solos, WriteVar);
                else writer.Write(0);
                writer.Write(0L); // Two empty face-off lists.
                WriteSeries(writer, positions, (w, v) => w.Write((byte)v));
                writer.Write(0); // Active stem changes.
                foreach (string difficulty in Difficulties)
                {
                    if (!Tiers.TryGetValue(difficulty, out var tier)) writer.Write(0);
                    else WriteSeries(writer, tier.Hits, (w, hit) =>
                    {
                        w.Write(hit.Mask);
                        WriteVar(w, hit.Length);
                    });
                }
            });
        }
    }

    private static string TierName(string difficulty) => char.ToUpperInvariant(difficulty[0]) + difficulty[1..];

    private static GuitarTier ParseGuitar(IEnumerable<Row> rows, TempoMap tempo, long audioUs,
        int hopoTicks, int cutoff, bool strict)
    {
        const int open = 7, force = 5, tap = 6;
        var tier = new GuitarTier();
        var gems = new Dictionary<int, Dictionary<int, int>>();
        var modifiers = new HashSet<(int Tick, int Kind)>();
        var opens = new Dictionary<int, int>();
        var powers = new Dictionary<int, int>();
        var markers = new List<(int Tick, bool Starts)>();
        foreach (var (tick, code, args, context) in Events(rows))
        {
            if (code == "E")
            {
                string marker = Literal(args).Trim().Trim('[', ']').ToLowerInvariant();
                if (marker is "solo" or "solo_start") markers.Add((tick, true));
                if (marker is "soloend" or "solo_end") markers.Add((tick, false));
                continue;
            }
            var fields = args.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (code is not ("N" or "S") || fields.Length != 2)
                throw new InvalidDataException($"{context}: unsupported five-fret guitar event {code}");
            int kind = PositiveOrZero(fields[0], context);
            int length = PositiveOrZero(fields[1], context);
            if (code == "S")
            {
                if (kind == 2) powers[tick] = Math.Max(length, powers.GetValueOrDefault(tick));
            }
            else if (kind <= 4)
            {
                if (!gems.TryGetValue(tick, out var lanes)) gems[tick] = lanes = new();
                if (!lanes.TryAdd(kind, length))
                    throw new InvalidDataException($"{context}: the same fret is charted more than once at tick {tick}");
            }
            else if (kind == open)
            {
                if (opens.ContainsKey(tick)) tier.Skipped++;
                opens[tick] = Math.Max(length, opens.GetValueOrDefault(tick));
            }
            else if (kind is force or tap)
            {
                if (!modifiers.Add((tick, kind)))
                    throw new InvalidDataException($"{context}: duplicate note modifier at tick {tick}");
            }
            else throw new InvalidDataException($"{context}: unsupported five-fret note type {kind}");
        }
        int orphan = modifiers.Select(m => m.Tick).Where(t => !gems.ContainsKey(t) && !opens.ContainsKey(t))
            .DefaultIfEmpty(-1).Min();
        if (orphan >= 0) throw new InvalidDataException($"notes.chart: modifier at tick {orphan} has no playable note");
        if (opens.Count > 0)
        {
            var occupied = gems.Keys.Select(t => tempo.Time(t)).ToHashSet();
            foreach (var (tick, length) in opens.OrderBy(p => p.Key))
            {
                long time = tempo.Time(tick);
                if (time < 0 || !occupied.Add(time)) tier.Skipped++;
                else gems[tick] = new() { [open] = length };
            }
        }

        // Split held frets at every repeat while preserving the authored release.
        var ticks = gems.Keys.OrderBy(t => t).ToArray();
        var held = new Dictionary<int, int>();
        foreach (int tick in ticks)
        {
            foreach (var (lane, rawLength) in gems[tick])
            {
                int length = rawLength <= cutoff ? 0 : rawLength;
                if (held.Remove(lane, out int previous))
                {
                    int remaining = gems[previous][lane] - (tick - previous);
                    if (remaining > 0)
                    {
                        gems[previous][lane] = tick - previous;
                        length = Math.Max(length, remaining);
                    }
                }
                if (length > 0) held[lane] = tick;
                gems[tick][lane] = length;
            }
        }

        int previousTick = -1, previousMask = 0;
        long previousTime = 0;
        var bySustain = new Dictionary<long, int>();
        foreach (int tick in ticks)
        {
            var lanes = gems[tick];
            long time = tempo.Time(tick);
            if (time < 0 || (strict && time >= audioUs && !lanes.ContainsKey(open)))
                throw new InvalidDataException(FormattableString.Invariant(
                    $"Note at tick {tick} ({time / 1_000_000d:F3} s) falls outside the song ({audioUs / 1_000_000d:F3} s). Check the audio file, Offset and delay."));
            if (time - previousTime > int.MaxValue)
                throw new InvalidDataException($"Note gap at tick {tick} exceeds the native chart's signed 32-bit delta range.");
            if (previousTick >= 0 && previousTime >= time)
                throw new InvalidDataException($"notes.chart: notes at nearby ticks collapse to the same microsecond at tick {tick}");

            int mask = 0;
            bySustain.Clear();
            foreach (var (lane, length) in lanes)
            {
                long finish = length == 0 ? time : tempo.Time((long)tick + length);
                if (finish - time > int.MaxValue)
                    throw new InvalidDataException($"Sustain at tick {tick} exceeds the native chart's signed 32-bit length range.");
                tier.End = Math.Max(tier.End, Math.Max(time + 1, finish));
                int bit = lane == open ? 1 : 2 << lane;
                mask |= bit;
                bySustain[finish - time] = bySustain.GetValueOrDefault(finish - time) | bit;
            }
            bool hopo = previousTick >= 0 && tick - previousTick <= hopoTicks && lanes.Count == 1 && mask != previousMask;
            if (modifiers.Contains((tick, force))) hopo = !hopo;
            int style = modifiers.Contains((tick, tap)) ? 128 : hopo ? 64 : 0;
            if (bySustain.Count == 1)
                tier.Hits.Add((time, ((byte)(style | mask), bySustain.First().Key)));
            else
                foreach (var (duration, bits) in bySustain.OrderBy(p => p.Key))
                    tier.Hits.Add((time, ((byte)(style | bits), duration)));
            previousTick = tick;
            previousTime = time;
            previousMask = mask;
        }
        foreach (var (tick, length) in powers.OrderBy(p => p.Key))
        {
            long start = Math.Max(0, tempo.Time(tick)), end = tempo.Time((long)tick + length);
            if (start < end) tier.Powers.Add((start, end - start));
        }
        long solo = -1;
        foreach (var (tick, begins) in markers.OrderBy(m => m.Tick))
        {
            long time = tempo.Time(tick);
            if (begins)
            {
                if (solo < 0 && time >= 0) solo = time;
            }
            else if (solo >= 0 && time > solo)
            {
                tier.Solos.Add((solo, time - solo));
                solo = -1;
            }
        }
        return tier;
    }

    // H markers describe twenty source frets. Conflicts at one instant are ambiguous.
    private static bool HandMarker(Row row) => row.Value.Length > 0 && row.Value[0] is 'H' or 'h'
        && (row.Value.Length == 1 || char.IsWhiteSpace(row.Value[1]));

    private static Phrases HandPositions(IEnumerable<Row> rows, TempoMap tempo, long endUs)
    {
        var positions = new Dictionary<long, int>();
        var changes = new Phrases();
        if (rows == null) return changes;
        foreach (var row in rows.Where(HandMarker))
        {
            var fields = row.Value.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length is not (2 or 3)) continue;
            long length = 0;
            if (!ChartInteger(row.Key, out long tick) || tick is < 0 or > int.MaxValue ||
                !ChartInteger(fields[1], out long position) || position is < 0 or >= 20 ||
                (fields.Length == 3 && (!ChartInteger(fields[2], out length) || length is < 0 or > int.MaxValue))) continue;
            long time = tempo.Time(tick);
            if (time >= endUs || (time < 0 && tempo.Time(tick + length) <= 0)) continue;
            time = Math.Max(0, time);
            if (!positions.TryAdd(time, (int)position) && positions[time] != position) positions[time] = -1;
        }
        foreach (var (time, position) in positions.OrderBy(p => p.Key))
        {
            if (position < 0) continue;
            int value = (int)Math.Round(position * 11d / 19);
            if (changes.Count > 0 && changes[^1].Value == value) continue;
            if (time - (changes.Count > 0 ? changes[^1].Time : 0) > int.MaxValue) break;
            changes.Add((time, value));
        }
        return changes;
    }

    internal sealed class SourceChart
    {
        internal Dictionary<string, List<Row>> Sections = new();
        internal MetadataFields Metadata = new();
        internal int SkippedOpens;
        internal List<string> Warnings = new();
        internal Dictionary<string, (int Opens, string Error)> GrooveMidi = new();
        internal DrumSource DrumsMidi;
        internal bool IsMidi;
        internal VocalSource VocalsMidi;
        internal long GameplayEndUs;
        internal Dictionary<string, Phrases> PowerVariants = new();
        internal byte[] PreSoloChart, PrePercussionChart, PrePercussionSoloChart;

        internal bool HasDrums => DrumsMidi?.HasNotes == true || HasChartDrums(Sections);
        internal bool HasGroove => GrooveMidi.Count > 0 ||
            GrooveTracks.Any(pair => Difficulties.Any(tier => Sections.ContainsKey(tier + pair.Suffix)));

        internal void Warn(string message)
        {
            if (!Warnings.Contains(message)) Warnings.Add(message);
        }

        internal static SourceChart FromText(string text, bool lyricsOnly = false)
        {
            var source = new SourceChart { Sections = SplitSections(text, lyricsOnly) };
            if (!source.Sections.TryGetValue("song", out var fields) || !source.Sections.ContainsKey("synctrack"))
                throw new InvalidDataException("notes.chart requires [Song] and [SyncTrack] sections");
            foreach (var (line, raw, value) in fields)
            {
                string key = raw.ToLowerInvariant();
                if (!source.Metadata.TryAdd(key, Literal(value)))
                    throw new InvalidDataException($"notes.chart:{line}: duplicate [Song] field {key}");
            }
            return source;
        }

        internal int OffsetUs(MetadataFields ini)
        {
            const string invalid = "Chart Offset and song.ini delay must have a finite combined offset within 35 minutes";
            string delay = ini.GetValueOrDefault("delay", "").Trim();
            decimal ParseOffset(string raw, string field)
            {
                string value = raw.Replace("_", "").Trim();
                if (decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var result))
                    return result;
                if (value.TrimStart('+', '-').ToLowerInvariant() is "nan" or "inf" or "infinity"
                    || double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                    throw new InvalidDataException(invalid);
                throw new InvalidDataException($"{field} must be a number. Use a decimal point for fractions.");
            }

            try
            {
                decimal offset = ParseOffset(Metadata.GetValueOrDefault("offset", "0"), "[Song] Offset") * 1_000_000m +
                    (delay.Length == 0 ? 0 : ParseOffset(delay, "song.ini delay") * 1_000m);
                if (Math.Abs(offset) > int.MaxValue) throw new InvalidDataException(invalid);
                return (int)decimal.Round(offset, MidpointRounding.ToEven);
            }
            catch (OverflowException) { throw new InvalidDataException(invalid); }
        }

        private (int Hopo, int Cutoff) GuitarThresholds(int resolution, MetadataFields ini)
        {
            int hopo = (int)(resolution * 65L / 192);
            if (IsMidi) return (hopo, 0); // MIDI already supplied the force markers and applied its cutoff.
            try
            {
                bool Automatic(string key) => ini.GetValueOrDefault(key, "").Trim() is "" or "0" or "-1";
                if (!Automatic("hopofreq") && Automatic("hopo_frequency"))
                    throw new InvalidDataException("song.ini legacy hopofreq is unsupported; use hopo_frequency in chart ticks");
                hopo = GuitarHopoThreshold(resolution, ini, hopo);
            }
            catch (InvalidDataException)
            {
                foreach (string suffix in new[] { "single", "doublebass", "doublerhythm" })
                    foreach (string tier in Difficulties)
                        if (Sections.TryGetValue(tier + suffix, out var rows) && rows.Any(r => GuitarHit.IsMatch(r.Value)))
                            throw;
            }
            int cutoff = 0;
            try { cutoff = GuitarSustainCutoff(ini, 0); }
            catch (InvalidDataException error) { Warn($"Ignored an invalid text-chart sustain cutoff: {error.Message}."); }
            return (hopo, cutoff);
        }

        internal (byte[] Data, Dictionary<string, string[]> Parts, double Bpm, int Skipped)
            Compile(long audioUs, MetadataFields ini, bool allowPartialLead = true)
            => CompileCore(audioUs, ini, allowPartialLead, false);

        private (byte[] Data, Dictionary<string, string[]> Parts, double Bpm, int Skipped)
            CompileCore(long audioUs, MetadataFields ini, bool allowPartialLead, bool legacy)
        {
            GameplayEndUs = 0;
            int resolution = PositiveOrZero(Metadata.GetValueOrDefault("resolution"), "[Song] Resolution");
            if (resolution == 0) throw new InvalidDataException("notes.chart: Resolution must be positive");
            var tempo = new TempoMap(resolution, OffsetUs(ini), Sections["synctrack"]);
            var practice = new List<(long Time, string Name)>();
            int? endMarker = null;
            var globalRows = Sections.GetValueOrDefault("events") ?? new List<Row>();
            var leadMarkers = IsMidi ? Sections.GetValueOrDefault("singlepositions") : globalRows;
            foreach (var (tick, code, args, _) in Events(IsMidi ? globalRows : globalRows.Where(r => !HandMarker(r))))
            {
                if (code != "E") continue;
                string content = EventText(Literal(args));
                var match = NamedSection.Match(content);
                if (match.Success) practice.Add((tempo.Time(tick), match.Groups[1].Value.Trim()));
                else if (content.Equals("end", StringComparison.OrdinalIgnoreCase)) endMarker ??= tick;
            }

            var (hopoTicks, cutoff) = GuitarThresholds(resolution, ini);
            GuitarPart ReadGuitar(string suffix, string name, bool strict = false)
            {
                var part = new GuitarPart();
                foreach (string difficulty in Difficulties)
                {
                    if (!Sections.TryGetValue(difficulty + suffix, out var rows)) continue;
                    var tier = ParseGuitar(rows, tempo, audioUs, hopoTicks, cutoff, strict);
                    part.Skipped += tier.Skipped;
                    if (tier.Hits.Count > 0)
                    {
                        part.Tiers[difficulty] = tier;
                        part.Ends[difficulty] = tier.End;
                    }
                    else if (tier.Powers.Count > 0 && tier.Skipped == 0)
                        Warn($"Ignored power phrases in the empty {TierName(difficulty)} {name} chart.");
                }
                return part;
            }

            var ends = new Dictionary<string, Dictionary<string, long>>();
            InvalidDataException leadError = null;
            GuitarPart lead;
            try
            {
                lead = ReadGuitar("single", "Lead", !allowPartialLead);
                if (lead.Playable) ends["LeadGuitar"] = lead.Ends;
            }
            catch (InvalidDataException error) when (HasDrums || VocalsMidi != null)
            {
                leadError = error;
                lead = new GuitarPart();
            }
            int skipped = SkippedOpens + lead.Skipped;
            GuitarPart groove = null;
            string grooveLabel = null;
            List<Row> grooveMarkers = null;
            foreach (var (suffix, label) in GrooveTracks)
            {
                var (opens, midiError) = GrooveMidi.GetValueOrDefault(suffix);
                skipped += opens;
                if (midiError != null)
                {
                    Warn($"{label} chart skipped: {midiError}");
                    continue;
                }
                try
                {
                    var candidate = ReadGuitar(suffix, label);
                    skipped += candidate.Skipped;
                    if (!candidate.Playable) continue;
                    groove = candidate;
                    grooveLabel = label;
                    if (IsMidi) grooveMarkers = Sections.GetValueOrDefault(suffix + "positions");
                    ends["RhythmGuitar"] = candidate.Ends;
                    break;
                }
                catch (InvalidDataException error) { Warn($"{label} chart skipped: {error.Message}"); }
            }

            DrumSource drumSource = null;
            DrumTrack drums = null;
            if (HasDrums)
            {
                try
                {
                    drumSource = DrumsMidi ?? ReadChartDrums(Sections, ini);
                    drums = CompileDrums(drumSource, tempo, Warn);
                    if (drums != null)
                    {
                        ends["Drums"] = drums.PlayableEnds();
                        if (drums.Pro) ends["ProDrums"] = ends["Drums"];
                    }
                }
                catch (InvalidDataException error) { Warn($"Drums chart skipped: {error.Message}"); }
            }

            // A single playable timeline covers all instruments and difficulties.
            long lastInstrument = ends.Values.SelectMany(tiers => tiers.Values).DefaultIfEmpty().Max();
            bool ValidMarker(long latest) => endMarker.HasValue && tempo.ValidMarker(endMarker.Value, latest);
            long SongEnd(long vocalEnd)
            {
                long latest = Math.Max(lastInstrument, vocalEnd);
                long full = Math.Max(audioUs, latest);
                return ValidMarker(latest) ? Math.Min(tempo.Time(endMarker.Value), full) : full;
            }

            byte[] vocals = Array.Empty<byte>();
            long vocalNoteEnd = 0;
            if (VocalsMidi != null)
            {
                try
                {
                    (vocals, vocalNoteEnd) = CompileVocals(VocalsMidi, tempo, audioUs, Warn, SongEnd, !legacy);
                    ends["Vocals"] = new() { ["expert"] = vocalNoteEnd };
                }
                catch (InvalidDataException error) { Warn($"Vocals chart skipped: {error.Message}"); }
            }
            if (leadError != null)
            {
                if (drums == null && vocals.Length == 0) throw leadError;
                Warn($"Lead chart skipped: {leadError.Message}");
            }
            if (!lead.Playable && groove == null && drums == null && vocals.Length == 0)
                throw new InvalidDataException(UnplayableReason(skipped,
                    Sections.Keys.Any(s => s.EndsWith("keyboard", StringComparison.Ordinal)),
                    Sections.Keys.Any(s => s.EndsWith("vocals", StringComparison.Ordinal)),
                    Warnings.FirstOrDefault(w => w.Contains("chart skipped:", StringComparison.Ordinal))));

            long endUs = SongEnd(vocalNoteEnd);
            if (endUs > int.MaxValue * 1000L)
                throw new InvalidDataException("Chart duration is outside the game's signed 32-bit millisecond range.");
            if (endMarker.HasValue && !ValidMarker(Math.Max(lastInstrument, vocalNoteEnd)))
                Warn("Ignored a premature chart end marker less than one beat after the last note or sustain.");
            practice.RemoveAll(s => s.Time < 0 || s.Time >= endUs || s.Name.Length == 0);
            if (practice.Count == 0) practice.Add((0, "Start"));

            PowerVariants = new();
            var variants = IsMidi ? null : PowerVariants;
            lead.Finish(endUs, "Lead", Warn, variants, 4);
            groove?.Finish(endUs, grooveLabel, Warn, variants, 5);
            byte[] drumData = drums == null ? Array.Empty<byte>() :
                EncodeDrums(drums, drumSource, tempo, endUs, Warn, variants, !legacy);
            var leadPositions = legacy || !lead.Playable ? new Phrases() : HandPositions(leadMarkers, tempo, endUs);
            var groovePositions = legacy ? new Phrases() : HandPositions(grooveMarkers, tempo, endUs);
            byte[] compiled = MakeStsg(tempo, endUs, practice, lead.Encode(leadPositions),
                groove?.Encode(groovePositions) ?? Array.Empty<byte>(), drumData, vocals);

            // Keep prior scoring identities for parts unaffected by a new Lead solo
            // or vocal percussion. A late clap can even change the playable timeline.
            PreSoloChart = PrePercussionChart = PrePercussionSoloChart = null;
            if (IsMidi && lead.Solos.Count > 0 && ends.Count > 1)
                PreSoloChart = ReplaceTrack(WithoutAnimation(compiled), 4, lead.Encode(new Phrases(), false));
            if (!legacy && vocals.Length > 0 && VocalsMidi.Percussion.Length > 0)
            {
                var (previous, oldEnd) = CompileVocals(VocalsMidi, tempo, audioUs, Warn, SongEnd, false);
                if (!previous.AsSpan().SequenceEqual(vocals))
                {
                    if (SongEnd(oldEnd) == endUs)
                    {
                        PrePercussionChart = ReplaceTrack(WithoutAnimation(compiled), 7, previous);
                        if (PreSoloChart != null) PrePercussionSoloChart = ReplaceTrack(PreSoloChart, 7, previous);
                    }
                    else
                    {
                        var prior = (SourceChart)MemberwiseClone();
                        prior.Warnings = new();
                        PrePercussionChart = prior.CompileCore(audioUs, ini, allowPartialLead, true).Data;
                        PrePercussionSoloChart = prior.PreSoloChart;
                    }
                }
            }
            GameplayEndUs = endUs;
            return (compiled, ends.ToDictionary(pair => pair.Key, pair => pair.Value.Keys.ToArray()), tempo.Bpm, skipped);
        }
    }

    private const int SongHeaderSize = 56;

    private static byte[] ChartBytes(Action<BinaryWriter> write)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        write(writer);
        return stream.ToArray();
    }

    internal static void WriteVar(BinaryWriter writer, long value)
    {
        if (value < 0 || value > int.MaxValue)
            throw new InvalidDataException($"{value} is outside the native chart's 7-bit integer range");
        writer.Write7BitEncodedInt((int)value);
    }

    internal static void WriteSeries<T>(BinaryWriter writer, IEnumerable<(long Time, T Value)> entries,
        Action<BinaryWriter, T> write)
    {
        // Write each list once, including lazily expanded chord and drum entries.
        long countAt = writer.BaseStream.Position;
        writer.Write(0);
        int count = 0;
        long previous = 0;
        foreach (var (time, value) in entries)
        {
            WriteVar(writer, time - previous);
            write(writer, value);
            previous = time;
            count++;
        }
        if (count == 0) return;
        long end = writer.BaseStream.Position;
        writer.BaseStream.Position = countAt;
        writer.Write(count);
        writer.BaseStream.Position = end;
    }

    internal static byte[] DeltaSeries(IEnumerable<(long Time, long Value)> entries)
        => ChartBytes(w => WriteSeries(w, entries, WriteVar));

    private static byte[] MakeStsg(TempoMap tempo, long durationUs, List<(long Time, string Name)> sections,
        byte[] lead, byte[] groove, byte[] drums, byte[] vocals)
    {
        var beats = tempo.Beats(durationUs);
        byte[] empty = Array.Empty<byte>();
        byte[][] tracks =
        {
            tempo.Sync(),
            ChartBytes(w => WriteSeries(w, beats, (writer, kind) => writer.Write(kind))),
            ChartBytes(w => WriteSeries(w, sections.OrderBy(s => s.Time), (writer, name) =>
            {
                byte[] text = Encoding.UTF8.GetBytes(name);
                WriteVar(writer, text.Length);
                writer.Write(text);
            })),
            empty, lead, groove, drums, vocals, empty, empty
        };
        return ChartBytes(writer =>
        {
            writer.Write("STSG"u8);
            writer.Write(26071401);
            writer.Write(-1L);
            writer.Write(0L);
            writer.Write((long)SongHeaderSize);
            writer.Write(20L + tracks.Sum(track => 8L + track.Length));
            writer.Write(-1L);
            writer.Write(0L);
            writer.Write("STct"u8);
            writer.Write(26110701);
            writer.Write(tempo.Resolution);
            writer.Write(durationUs);
            foreach (var payload in tracks)
            {
                writer.Write("STtk"u8);
                writer.Write(payload.Length);
                writer.Write(payload);
            }
        });
    }

    // These edits only receive freshly encoded tracks. Reuse the original bytes
    // for all other lists, preserving their exact score identities.
    private static (int Start, int End) PayloadBounds(byte[] song, int index)
    {
        int offset = SongHeaderSize + 20;
        for (int i = 0; ; i++)
        {
            int size = BinaryPrimitives.ReadInt32LittleEndian(song.AsSpan(offset + 4));
            offset += 8;
            if (i == index) return (offset, offset + size);
            offset += size;
        }
    }

    private static byte[] ReplaceTrack(byte[] song, int index, byte[] payload)
    {
        var (start, end) = PayloadBounds(song, index);
        var result = new byte[checked(song.Length - (end - start) + payload.Length)];
        song.AsSpan(0, start).CopyTo(result);
        BinaryPrimitives.WriteInt64LittleEndian(result.AsSpan(32), result.Length - SongHeaderSize);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(start - 4), payload.Length);
        payload.AsSpan().CopyTo(result.AsSpan(start));
        song.AsSpan(end).CopyTo(result.AsSpan(start + payload.Length));
        return result;
    }

    internal static byte[] WithoutVocals(byte[] song) => ReplaceTrack(song, 7, Array.Empty<byte>());

    private static byte[] RemoveMotion(byte[] song, int index, int phrases, params int[] widths)
    {
        var (start, end) = PayloadBounds(song, index);
        if (start == end) return song;
        int Skip(int offset, int width)
        {
            int count = BinaryPrimitives.ReadInt32LittleEndian(song.AsSpan(offset));
            offset += 4;
            for (int i = 0; i < count; i++)
            {
                // Phrase lengths are varints like their start deltas.
                while ((song[offset++] & 128) != 0) { }
                if (width == 0)
                {
                    while ((song[offset++] & 128) != 0) { }
                }
                else offset += width;
            }
            return offset;
        }
        int left = start;
        for (int i = 0; i < phrases; i++) left = Skip(left, 0);
        int right = left;
        foreach (int width in widths) right = Skip(right, width);
        int blank = widths.Length * 4;
        if (right - left == blank) return song;
        byte[] replacement = new byte[left - start + blank + end - right];
        song.AsSpan(start, left - start).CopyTo(replacement);
        song.AsSpan(right, end - right).CopyTo(replacement.AsSpan(left - start + blank));
        return ReplaceTrack(song, index, replacement);
    }

    internal static byte[] WithoutAnimation(byte[] song)
    {
        song = RemoveMotion(song, 4, 4, 1);
        song = RemoveMotion(song, 5, 4, 1);
        return RemoveMotion(song, 6, 8, 5, 1, 1);
    }
}
