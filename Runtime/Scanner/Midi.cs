using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using static System.FormattableString;

namespace StageTourCustomSongs;

internal static partial class SongImporter
{
    private const int MaxMidiBytes = 32 * 1024 * 1024;
    private const string LeadVocals = "PART VOCALS";

    internal sealed class MidiTrack
    {
        internal string Name = "";
        internal string Error;
        internal readonly List<(int Tick, string Text)> Text = new(), Lyrics = new();
        internal readonly List<(int Tick, string Kind, string Value)> Sync = new();
        internal readonly List<(int Tick, int Channel, int Pitch, bool Starts)> Keys = new(), PhaseShift = new();
        internal readonly Dictionary<(int Tick, int Channel, int Pitch), int> DrumVelocity = new();
    }

    private static bool IsVocalTrack(string name) => name is LeadVocals or "HARM1" or "HARM2"
        or "HARM3" or "PART HARM1" or "PART HARM2" or "PART HARM3";

    // Give every track its own bounded reader so malformed events cannot consume the next track.
    private ref struct MidiReader
    {
        internal ReadOnlySpan<byte> Remaining;

        internal MidiReader(ReadOnlySpan<byte> data) => Remaining = data;

        internal ReadOnlySpan<byte> Read(int count)
        {
            if ((uint)count > (uint)Remaining.Length)
                throw new InvalidDataException("notes.mid: truncated MIDI header, track, or event");
            var bytes = Remaining[..count];
            Remaining = Remaining[count..];
            return bytes;
        }

        internal int Byte() => Read(1)[0];

        internal int Variable()
        {
            int number = 0;
            for (int i = 0; i < 4; i++)
            {
                int value = Byte();
                number = (number << 7) | (value & 0x7f);
                if (value < 0x80) return number;
            }
            throw new InvalidDataException("notes.mid: invalid MIDI variable-length integer");
        }

        internal ReadOnlySpan<byte> Chunk(out ReadOnlySpan<byte> name)
        {
            name = Read(4);
            return Read(BinaryPrimitives.ReadInt32BigEndian(Read(4)));
        }
    }

    private static readonly UTF8Encoding StrictMidiUtf8 = new(false, true);

    internal static string DecodeMidiText(ReadOnlySpan<byte> data)
    {
        try { return StrictMidiUtf8.GetString(data); }
        catch (DecoderFallbackException)
        {
            // Windows-1252 differs from Latin-1 only for these 32 bytes. Some game
            // runtimes ship without the optional .NET code pages assembly.
            const string high = "€\ufffd‚ƒ„…†‡ˆ‰Š‹Œ\ufffdŽ\ufffd\ufffd‘’“”•–—˜™š›œ\ufffdžŸ";
            var chars = new char[data.Length];
            for (int i = 0; i < data.Length; i++)
                chars[i] = data[i] is >= 0x80 and < 0xa0 ? high[data[i] - 0x80] : (char)data[i];
            return new string(chars);
        }
    }

    private static readonly char[] MidiPadding = "\0 \t\r\n".ToCharArray();
    private static string MidiText(ReadOnlySpan<byte> data) => DecodeMidiText(data).Trim(MidiPadding);

    private static void ParseMidiTrack(ReadOnlySpan<byte> data, MidiTrack track, List<string> warnings, bool playback)
    {
        var reader = new MidiReader(data);
        int tick = 0, running = -1, invalidReleases = 0;
        while (!reader.Remaining.IsEmpty)
        {
            int delta = reader.Variable();
            if (delta > int.MaxValue - tick)
                throw new InvalidDataException("notes.mid: a track tick exceeds the chart format range");
            tick += delta;
            int marker = reader.Byte(), firstData = -1;
            if (marker < 0x80)
            {
                if (running < 0) throw new InvalidDataException("notes.mid: MIDI data byte without a channel status");
                firstData = marker;
                marker = running;
            }
            if (marker == 0xff)
            {
                int kind = reader.Byte();
                var payload = reader.Read(reader.Variable());
                if (kind == 0x2f)
                {
                    if (!payload.IsEmpty) throw new InvalidDataException("notes.mid: invalid end-of-track event");
                    break;
                }
                if (kind == 3 && track.Name.Length == 0) track.Name = MidiText(payload).ToUpperInvariant();
                else if (kind is 1 or 6 && (!playback || track.Name is "" or "VENUE" or "EVENTS"))
                    track.Text.Add((tick, MidiText(payload)));
                else if (kind == 5 && track.Name is "" or LeadVocals) track.Lyrics.Add((tick, MidiText(payload)));
                else if (kind == 0x51)
                {
                    int period = payload.Length == 3 ? (payload[0] << 16) | (payload[1] << 8) | payload[2] : 0;
                    if (period == 0) throw new InvalidDataException("notes.mid: invalid set-tempo event");
                    track.Sync.Add((tick, "U", period.ToString(CultureInfo.InvariantCulture)));
                }
                else if (kind == 0x58)
                {
                    if (payload.Length != 4 || payload[0] == 0 || payload[1] > 7)
                        throw new InvalidDataException("notes.mid: invalid or unsupported time signature");
                    track.Sync.Add((tick, "TS", Invariant($"{payload[0]} {payload[1]}")));
                }
                continue;
            }
            if (marker is 0xf0 or 0xf7)
            {
                var payload = reader.Read(reader.Variable());
                if (payload.Length == 8 && payload[^1] == 0xf7) payload = payload[..^1];
                // Legacy Phase Shift markers may be followed by a running-status event.
                if (payload.Length == 7 && payload.StartsWith("PS\0\0"u8))
                {
                    if (!playback && payload[4] is <= 3 or 0xff && payload[5] is 1 or 4 && payload[6] <= 1)
                        track.PhaseShift.Add((tick, payload[4], payload[5], payload[6] == 1));
                }
                else running = -1;
                continue;
            }
            if (marker > 0xef)
                throw new InvalidDataException(Invariant($"notes.mid: unsupported MIDI status 0x{marker:x2}"));
            running = marker;
            int command = marker >> 4;
            int pitch = firstData < 0 ? reader.Byte() : firstData;
            int value = command is 0xc or 0xd ? 0 : reader.Byte();
            if (pitch >= 128 || value >= 128)
            {
                // Some RB3 conversions use 255 as the release velocity in keyboard animations.
                if (firstData < 0 && marker == 0x80 && pitch < 128 && value == 0xff
                    && track.Name is "PART KEYS_ANIM_LH" or "PART KEYS_ANIM_RH")
                    invalidReleases++;
                else throw new InvalidDataException("notes.mid: invalid MIDI channel data byte");
            }
            // Playback needs only venue, hand and vocal cues. Still validate every
            // event, preserve running status and collect sync events from every track.
            // Keep events preceding a late track name until its purpose is known.
            if (command is 8 or 9 && (!playback || track.Name is "" or "PART DRUMS" or "PART DRUM" or "VENUE" or "EVENTS" or LeadVocals))
            {
                bool starts = command == 9 && value > 0;
                int channel = marker & 0xf;
                track.Keys.Add((tick, channel, pitch, starts));
                if (!playback && starts && value is 1 or 127) track.DrumVelocity[(tick, channel, pitch)] = value;
            }
        }
        if (invalidReleases > 0)
            warnings.Add(Invariant($"Normalized {invalidReleases} out-of-range note-off velocities in {track.Name} animation."));
    }

    private static (int Resolution, List<MidiTrack> Tracks) ReadMidiTracks(string path, List<string> warnings)
    {
        using var stream = SngPackage.Open(path);
        if (stream.Length > MaxMidiBytes) throw new InvalidDataException("notes.mid: MIDI chart exceeds 32 MiB");
        using var binary = new BinaryReader(stream);
        return ReadMidiTracks(binary.ReadBytes((int)stream.Length), warnings);
    }

    private static (int Resolution, List<MidiTrack> Tracks) ReadMidiTracks(byte[] bytes, List<string> warnings, bool playback = false)
    {
        var reader = new MidiReader(bytes);
        var header = reader.Chunk(out var name);
        if (!name.SequenceEqual("MThd"u8) || header.Length < 6)
            throw new InvalidDataException("notes.mid: missing Standard MIDI header");
        int type = BinaryPrimitives.ReadUInt16BigEndian(header);
        int count = BinaryPrimitives.ReadUInt16BigEndian(header[2..]);
        int resolution = BinaryPrimitives.ReadUInt16BigEndian(header[4..]);
        if (type > 1 || count == 0 || (type == 0 && count != 1))
            throw new InvalidDataException("notes.mid: use a synchronous MIDI format 0 or 1");
        if (resolution is 0 or >= 0x8000)
            throw new InvalidDataException("notes.mid: use ticks per quarter note instead of SMPTE timing");

        var tracks = new List<MidiTrack>();
        while (!reader.Remaining.IsEmpty)
        {
            var prefix = reader.Remaining[..Math.Min(4, reader.Remaining.Length)];
            ReadOnlySpan<byte> data;
            try { data = reader.Chunk(out name); }
            catch (InvalidDataException) when (tracks.Count >= count && !"MTrk"u8.StartsWith(prefix))
            {
                warnings.Add("Ignored non-track bytes after all declared MIDI tracks.");
                break;
            }
            if (!name.SequenceEqual("MTrk"u8)) continue;
            var track = new MidiTrack();
            try { ParseMidiTrack(data, track, warnings, playback); }
            catch (InvalidDataException error) when (IsVocalTrack(track.Name))
            {
                track = new MidiTrack { Name = track.Name, Error = error.Message };
            }
            tracks.Add(track);
        }
        if (tracks.Count < count)
            throw new InvalidDataException("notes.mid: fewer MIDI tracks than declared in the header");
        return (resolution, tracks);
    }

    internal static Dictionary<(int Channel, int Pitch), List<(int Start, int End)>> PairedRanges(
        IEnumerable<(int Tick, int Channel, int Pitch, bool Starts)> events)
    {
        // Clone Hero closes the newest matching note or Phase Shift marker first.
        var active = new Dictionary<(int, int), Stack<int>>();
        var pairs = new Dictionary<(int, int), List<(int, int)>>();
        foreach (var (tick, channel, pitch, starts) in events)
        {
            var key = (channel, pitch);
            if (!active.TryGetValue(key, out var stack)) active[key] = stack = new();
            if (starts) stack.Push(tick);
            else if (stack.TryPop(out int start))
            {
                if (!pairs.TryGetValue(key, out var list)) pairs[key] = list = new();
                list.Add((start, tick));
            }
        }
        return pairs;
    }

    internal sealed class TickRanges
    {
        private readonly List<(int Start, long End)> merged = new();

        internal TickRanges(IEnumerable<(int Start, int End)> ranges)
        {
            foreach (var (start, stop) in ranges.OrderBy(r => r.Start))
            {
                long end = Math.Max((long)start + 1, stop);
                if (merged.Count > 0 && start <= merged[^1].End)
                    merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, end));
                else merged.Add((start, end));
            }
        }

        internal bool Contains(int tick)
        {
            int left = 0, right = merged.Count;
            while (left < right)
            {
                int mid = left + (right - left) / 2;
                if (merged[mid].Start <= tick) left = mid + 1;
                else right = mid;
            }
            return left > 0 && tick < merged[left - 1].End;
        }
    }

    private static Row MidiRow(int tick, string value) => new(tick, tick.ToString(CultureInfo.InvariantCulture), value);

    private static List<Row> MidiHands(Dictionary<(int Channel, int Pitch), List<(int Start, int End)>> paired,
        bool enhanced = false)
    {
        // Enhanced opens reserve pitch 59 for the playable Easy open gem.
        var rows = new List<Row>();
        foreach (var (key, ranges) in paired)
            if (key.Pitch >= 40 && key.Pitch <= (enhanced ? 58 : 59))
                foreach (var (start, end) in ranges)
                    if (end > start) rows.Add(MidiRow(start, Invariant($"H {key.Pitch - 40} {end - start}")));
        return rows;
    }

    private static (Dictionary<string, List<Row>> Sections, int Opens) MidiFiveFret(
        MidiTrack track, int resolution, Dictionary<string, string> ini, string suffix, Action<string> warn)
    {
        var paired = PairedRanges(track.Keys);
        var ranges = paired.SelectMany(p => p.Value.Select(range => (p.Key.Pitch, Range: range)))
            .ToLookup(item => item.Pitch, item => item.Range);
        var phase = PairedRanges(track.PhaseShift);
        IEnumerable<(int Start, int End)> Markers(int tier, int code) =>
            phase.GetValueOrDefault((tier, code)) ?? Enumerable.Empty<(int, int)>();

        bool enhanced = track.Text.Any(item => item.Text.Trim('[', ']').Equals("ENHANCED_OPENS", StringComparison.OrdinalIgnoreCase));
        int authoredHopo = GuitarHopoThreshold(resolution, ini, resolution / 3 + 1);
        int compilerHopo = resolution * 65 / 192;
        int cutoff = GuitarSustainCutoff(ini, resolution / 3 + 1);
        string setting = string.IsNullOrWhiteSpace(ini.GetValueOrDefault("star_power_note"))
            ? "multiplier_note" : "star_power_note";
        int powerKey = IniInt(ini, setting, 0);
        if (powerKey is not (-1 or 0 or 103 or 116))
            throw new InvalidDataException("song.ini star_power_note or multiplier_note must be 103 or 116");
        if (powerKey <= 0) powerKey = track.Name == "T1 GEMS" && !ranges.Contains(116) ? 103 : 116;

        var shared = new List<Row>();
        foreach (var (start, end) in ranges[powerKey].Distinct().OrderBy(r => r))
            if (end > start) shared.Add(MidiRow(start, Invariant($"S 2 {end - start}")));
        if (powerKey != 103)
        {
            foreach (var (start, end) in ranges[103].Distinct().OrderBy(r => r))
            {
                if (end <= start) continue;
                shared.Add(MidiRow(start, "E \"solo\""));
                shared.Add(MidiRow(end, "E \"soloend\""));
            }
        }

        const int open = 7;
        var sections = new Dictionary<string, List<Row>>();
        int skipped = 0;
        for (int tier = 0; tier < Difficulties.Length; tier++)
        {
            int key = 60 + tier * 12;
            var opens = new TickRanges(Markers(tier, 1).Concat(Markers(0xff, 1)));
            var taps = new TickRanges(Markers(tier, 4).Concat(Markers(0xff, 4)).Concat(ranges[104]));
            var forcedHopo = new TickRanges(ranges[key + 5]);
            var forcedStrum = new TickRanges(ranges[key + 6]);
            var notes = new Dictionary<int, Dictionary<int, int>>();
            for (int offset = enhanced ? -1 : 0; offset < 5; offset++)
            {
                foreach (var (start, end) in ranges[key + offset])
                {
                    // A Phase Shift open marker covers the entire chord.
                    int lane = offset < 0 || opens.Contains(start) ? open : offset;
                    int duration = end - start > cutoff ? end - start : 0;
                    if (!notes.TryGetValue(start, out var chord)) notes[start] = chord = new();
                    chord[lane] = Math.Max(chord.GetValueOrDefault(lane), duration);
                }
            }
            if (notes.Count == 0) continue;

            var rows = new List<Row>(shared);
            int previousTick = 0, previousMask = 0;
            foreach (var (tick, chord) in notes.OrderBy(item => item.Key))
            {
                if (chord.Count > 1 && chord.Remove(open))
                {
                    skipped++;
                    warn("Ignored MIDI open notes that coincide with fretted notes.");
                }
                int mask = 0;
                for (int lane = 0; lane <= open; lane++)
                {
                    if (!chord.TryGetValue(lane, out int duration)) continue;
                    mask |= 1 << lane;
                    rows.Add(MidiRow(tick, Invariant($"N {lane} {duration}")));
                }
                if (taps.Contains(tick)) rows.Add(MidiRow(tick, "N 6 0"));
                else
                {
                    // MIDI requires a strum on a fret repeated from the preceding chord.
                    bool canHopo = previousMask != 0 && chord.Count == 1 && mask != previousMask;
                    bool natural = canHopo && (mask & previousMask) == 0 && tick - previousTick <= authoredHopo;
                    bool hopo = forcedHopo.Contains(tick), strum = forcedStrum.Contains(tick);
                    if (hopo && strum)
                        warn("Used forced HOPO where MIDI HOPO and strum markers overlap, matching Clone Hero.");
                    if ((hopo || (!strum && natural)) != (canHopo && tick - previousTick <= compilerHopo))
                        rows.Add(MidiRow(tick, "N 5 0"));
                }
                previousTick = tick;
                previousMask = mask;
            }
            sections[Difficulties[tier] + suffix] = rows;
        }
        if (sections.Count > 0)
        {
            var hands = MidiHands(paired, enhanced);
            if (hands.Count > 0) sections[suffix + "positions"] = hands;
        }
        return (sections, skipped);
    }

    private static List<Row> MidiSync(List<MidiTrack> tracks, Action<string> warn)
    {
        var points = new Dictionary<(int Tick, string Kind), string>();
        for (int index = 0; index < tracks.Count; index++)
        {
            foreach (var (tick, kind, value) in tracks[index].Sync)
            {
                var key = (tick, kind);
                if (points.TryGetValue(key, out var previous) && previous != value)
                {
                    if (index > 0)
                        throw new InvalidDataException(Invariant($"notes.mid: conflicting {kind} events at tick {tick}"));
                    warn("Used the last MIDI conductor event at ticks with conflicting tempo or time signature changes.");
                }
                points[key] = value;
            }
        }
        return points.OrderBy(item => item.Key.Tick).ThenBy(item => item.Key.Kind, StringComparer.Ordinal)
            .Select(item => MidiRow(item.Key.Tick, item.Key.Kind + " " + item.Value)).ToList();
    }

    private static List<Row> MidiGlobalEvents(List<MidiTrack> tracks)
    {
        var rows = new List<Row>();
        foreach (var track in tracks)
        {
            if (track.Name != "EVENTS") continue;
            foreach (var (tick, text) in track.Text)
            {
                string value = EventText(text);
                // Some older exports double the final bracket. Preserve balanced labels such as [1/3].
                if (value.EndsWith(']') && !value.Contains('[')) value = value.TrimEnd(']').TrimEnd();
                if (value.Equals("end", StringComparison.OrdinalIgnoreCase) || NamedSection.IsMatch(value))
                    rows.Add(MidiRow(tick, $"E \"{value}\""));
            }
        }
        // Practice uses the last marker at coincident ticks, so keep file order for ties.
        return rows.OrderBy(row => row.Line).ToList();
    }

    internal static SourceChart ReadMidi(string path, Dictionary<string, string> ini)
    {
        var source = new SourceChart { IsMidi = true };
        var (resolution, tracks) = ReadMidiTracks(path, source.Warnings);
        source.Sections["song"] = new();
        source.Metadata["resolution"] = resolution.ToString(CultureInfo.InvariantCulture);
        ini ??= new();
        try { source.VocalsMidi = ReadMidiVocals(tracks); }
        catch (InvalidDataException error) { source.Warn("Vocals chart skipped: " + error.Message); }
        try { source.DrumsMidi = ReadMidiDrums(tracks, ini); }
        catch (InvalidDataException error) { source.Warn("Drums chart skipped: " + error.Message); }

        bool playable = false;
        foreach (string name in new[] { "PART GUITAR", "T1 GEMS" })
        {
            var track = tracks.FirstOrDefault(t => t.Name == name);
            if (track == null) continue;
            try
            {
                var (sections, opens) = MidiFiveFret(track, resolution, ini, "single", source.Warn);
                source.SkippedOpens += opens;
                if (sections.Count == 0) continue;
                foreach (var (key, rows) in sections) source.Sections[key] = rows;
                // Guitar Hero 1 kept hand positions in a separate animation track.
                if (name == "T1 GEMS" && !sections.ContainsKey("singlepositions")
                    && tracks.FirstOrDefault(t => t.Name == "ANIM") is MidiTrack animation)
                    source.Sections["singlepositions"] = MidiHands(PairedRanges(animation.Keys));
                playable = true;
                break;
            }
            catch (InvalidDataException error) when (source.HasDrums || source.VocalsMidi != null)
            {
                source.Warn("Lead chart skipped: " + error.Message);
            }
        }
        foreach (var (name, suffix) in new[] { ("PART BASS", "doublebass"), ("PART RHYTHM", "doublerhythm") })
        {
            var track = tracks.FirstOrDefault(t => t.Name == name);
            if (track == null) continue;
            try
            {
                var (sections, opens) = MidiFiveFret(track, resolution, ini, suffix, source.Warn);
                source.GrooveMidi[suffix] = (opens, null);
                foreach (var (key, rows) in sections) source.Sections[key] = rows;
                playable |= sections.Count > 0;
            }
            catch (InvalidDataException error) { source.GrooveMidi[suffix] = (0, error.Message); }
        }
        if (!playable && !source.HasDrums && source.VocalsMidi == null)
        {
            int skipped = source.SkippedOpens + source.GrooveMidi.Values.Sum(item => item.Opens);
            string error = source.GrooveMidi.Values.FirstOrDefault(item => item.Error != null).Error
                ?? source.Warnings.FirstOrDefault(w => w.Contains("chart skipped:"));
            bool keys = tracks.Any(t => t.Name == "PART KEYS" || t.Name.StartsWith("PART REAL_KEYS", StringComparison.Ordinal));
            string reason = UnplayableReason(skipped, keys, tracks.Any(t => IsVocalTrack(t.Name)), error);
            throw new InvalidDataException("notes.mid: " + reason);
        }
        source.Sections["synctrack"] = MidiSync(tracks, source.Warn);
        source.Sections["events"] = MidiGlobalEvents(tracks);
        return source;
    }

    internal sealed class VocalSource
    {
        internal List<(int Start, int End, int Pitch, string Lyric)> Notes;
        internal List<(int Start, int End)> Phrases, Powers;
        internal int[] Percussion;
    }

    private const int SplineOn = 0x80, ClapPitch = 1;
    private const byte PoweredPhrase = 1, PercussionPhrase = 2;
    private static readonly char[] LyricControls = "-=#^%/$".ToCharArray();

    private static (string Word, bool Join, bool Talkie) LyricParts(string raw)
    {
        // Controls can be stacked in either order. A sharp inside a word is literal.
        string word = raw.TrimEnd(LyricControls);
        var suffix = raw.AsSpan(word.Length);
        return (word, suffix.IndexOfAny('-', '=') >= 0, suffix.IndexOfAny('#', '^') >= 0);
    }

    private static Dictionary<int, string> VocalWords(MidiTrack track, HashSet<int> ticks)
    {
        var words = new Dictionary<int, string>();
        foreach (var events in new[] { track.Lyrics, track.Text })
        {
            foreach (var (tick, lyric) in events)
            {
                if (lyric.Length == 0 || (lyric[0] == '[' && lyric[^1] == ']') || !ticks.Contains(tick)) continue;
                if (words.TryAdd(tick, lyric) || events == track.Text || words[tick] == lyric) continue;
                // Prefer a real word to a coincident slide. With two slides keep the syllable join.
                var old = LyricParts(words[tick]);
                var next = LyricParts(lyric);
                if (old.Word == "+")
                {
                    if (next.Word != "+" || (next.Join && !old.Join)) words[tick] = lyric;
                }
                else if (next.Word != "+")
                    throw new InvalidDataException(Invariant($"conflicting lyrics at MIDI tick {tick}"));
            }
        }
        return words;
    }

    private static List<(int Start, int End)> VocalIntervals(IEnumerable<(int Start, int End)> intervals)
    {
        var merged = new List<(int Start, int End)>();
        foreach (var (start, end) in intervals.OrderBy(r => r))
        {
            if (end <= start) continue;
            // Overlapping phrases merge, but adjacent phrases are independent.
            if (merged.Count > 0 && start < merged[^1].End)
                merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, end));
            else merged.Add((start, end));
        }
        return merged;
    }

    private static VocalSource ReadMidiVocals(List<MidiTrack> tracks)
    {
        var candidates = tracks.Where(t => t.Name == LeadVocals).ToList();
        if (candidates.Count == 0) return null;
        if (candidates.Count != 1) throw new InvalidDataException("more than one PART VOCALS track");
        var track = candidates[0];
        if (track.Error != null) throw new InvalidDataException(track.Error);

        var notes = new HashSet<(int Start, int End, int Pitch)>();
        var phrases = new List<(int, int)>();
        var powers = new List<(int, int)>();
        var percussion = new HashSet<int>();
        foreach (var (key, ranges) in PairedRanges(track.Keys))
        {
            if (key.Pitch is 105 or 106) phrases.AddRange(ranges);
            else if (key.Pitch == 116) powers.AddRange(ranges);
            else if (key.Pitch == 96) // 97 is sound-only.
            {
                foreach (var (start, end) in ranges)
                    if (end > start) percussion.Add(start);
            }
            else if (key.Pitch is >= 36 and <= 84)
            {
                foreach (var (start, end) in ranges)
                    if (end > start) notes.Add((start, end, key.Pitch));
            }
        }
        var intervals = VocalIntervals(phrases);
        var words = VocalWords(track, notes.Select(n => n.Start).ToHashSet());
        if (notes.Count == 0 || intervals.Count == 0 || words.Count == 0)
            throw new InvalidDataException("PART VOCALS requires paired notes, timed lyrics and authored phrases");
        return new VocalSource
        {
            Notes = notes.OrderBy(n => n).Select(n => (n.Start, n.End, n.Pitch, words.GetValueOrDefault(n.Start, ""))).ToList(),
            Phrases = intervals,
            Powers = VocalIntervals(powers),
            Percussion = percussion.OrderBy(t => t).ToArray()
        };
    }

    private static List<(long Start, long End)> TimedVocalPhrases(List<(int Start, int End)> phrases,
        TempoMap tempo, long limit)
    {
        var result = new List<(long, long)>();
        foreach (var (start, end) in phrases)
        {
            long left = Math.Max(0, tempo.Time(start)), right = Math.Min(limit, tempo.Time(end));
            if (left < right) result.Add((left, right));
        }
        return result;
    }

    private static int VocalPhraseAt(List<(long Start, long End)> phrases, long time)
    {
        int left = 0, right = phrases.Count;
        while (left < right)
        {
            int mid = left + (right - left) / 2;
            if (phrases[mid].Start <= time) left = mid + 1;
            else right = mid;
        }
        return left > 0 && time < phrases[left - 1].End ? left - 1 : -1;
    }

    private static void WriteVocalPhrases(BinaryWriter writer, List<(long Start, long End, byte Kind)> phrases, bool typed)
    {
        writer.Write(phrases.Count);
        long previousEnd = 0;
        foreach (var (start, end, kind) in phrases)
        {
            WriteVar(writer, start - previousEnd);
            WriteVar(writer, end - start);
            if (typed) writer.Write(kind);
            previousEnd = end;
        }
    }

    private static byte[] EncodeVocals(List<(long Start, long End, byte Kind)> phrases,
        List<(long Time, string Word)> lyrics, List<(long Time, int Pitch)> spline, List<long> taps)
    {
        var windows = new List<(long, long, byte)>();
        var powers = new List<(long, long, byte)>();
        for (int i = 0; i < phrases.Count; i++)
        {
            var phrase = phrases[i];
            if (phrase.Kind == PoweredPhrase) powers.Add(phrase);
            if (powers.Count > 0 && i + 1 < phrases.Count && phrase.End < phrases[i + 1].Start)
                windows.Add((phrase.End, phrases[i + 1].Start, 0));
        }
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output, Encoding.UTF8);
        WriteVocalPhrases(writer, phrases, true);
        writer.Write(new byte[12]); // Secondary phrases, range shifts and lyric shifts.
        WriteVocalPhrases(writer, windows, false);
        WriteVocalPhrases(writer, powers, false);
        writer.Write(0); // Concert tuning.
        WriteSeries(writer, lyrics, (w, word) => w.Write(word));
        WriteSeries(writer, spline, (w, pitch) => w.Write((byte)pitch));
        WriteSeries(writer, taps.Select(time => (time, 0)), (_, _) => { });
        writer.Write(new byte[8]); // Percussion sounds and key signatures.
        return output.ToArray();
    }

    private static void AddVocalPercussion(int[] ticks, TempoMap tempo, List<(long Start, long End)> phrases,
        Dictionary<int, (long First, long Last)> singing, List<(long Time, string Word)> lyrics,
        List<(long Time, int Pitch)> spline, List<long> taps, HashSet<int> tapPhrases)
    {
        // Playable claps require both a percussion event and an active pitch spline segment.
        // Keep sung phrases intact, even when they contain authored percussion.
        var attacks = new List<(long Time, int Phrase)>();
        foreach (int tick in ticks)
        {
            long start = tempo.Time(tick);
            int phrase = VocalPhraseAt(phrases, start);
            if (phrase < 0 || singing.ContainsKey(phrase) || (attacks.Count != 0 && attacks[^1].Time == start)) continue;
            attacks.Add((start, phrase));
        }

        int pos = 0;
        var points = new List<(long, int)>();
        for (int i = 0; i < attacks.Count; i++)
        {
            var (start, phrase) = attacks[i];
            long end = Math.Min(start + 80_000, phrases[phrase].End);
            if (i + 1 < attacks.Count) end = Math.Min(end, attacks[i + 1].Time - 1);
            // Leave room for adjacent singing onsets and releases at a phrase boundary.
            while (pos < spline.Count && spline[pos].Time < start) pos++;
            if (pos < spline.Count) end = Math.Min(end, spline[pos].Time - 1);
            if (end <= start) continue;
            if (start - (taps.Count > 0 ? taps[^1] : 0) > int.MaxValue || taps.Count + lyrics.Count >= 100_000) break;
            taps.Add(start);
            tapPhrases.Add(phrase);
            points.Add((start, ClapPitch | SplineOn));
            points.Add((end, ClapPitch));
        }
        if (taps.Count == 0) return;
        foreach (long time in taps) lyrics.Add((time, ""));
        lyrics.Sort((a, b) => a.Time.CompareTo(b.Time));
        spline.AddRange(points);
        spline.Sort();
    }

    internal static (byte[] Data, long End) CompileVocals(VocalSource source, TempoMap tempo, long audioUs,
        Action<string> warn, Func<long, long> songEnd, bool percussion = true)
        => CompileVocalTrack(source, tempo, audioUs, warn, songEnd, percussion, false);

    private static (byte[] Data, long End) CompileVocalTrack(VocalSource source, TempoMap tempo, long audioUs,
        Action<string> warn, Func<long, long> songEnd, bool percussion, bool bounded)
    {
        long limit = bounded ? audioUs : long.MaxValue;
        var phrases = TimedVocalPhrases(source.Phrases, tempo, limit);
        var powers = TimedVocalPhrases(source.Powers, tempo, limit);
        var singing = new Dictionary<int, (long First, long Last)>();
        var lyrics = new List<(long Time, string Word)>();
        var spline = new List<(long Time, int Pitch)>();
        int skipped = 0, trimmed = 0, previousPitch = 0, previousPhrase = -1, syllable = -1;
        long previousEnd = -1;
        foreach (var (startTick, endTick, authoredPitch, authored) in source.Notes)
        {
            long start = tempo.Time(startTick), end = tempo.Time(endTick);
            int phrase = VocalPhraseAt(phrases, start);
            if (phrase < 0 || end <= start)
            {
                skipped++;
                continue;
            }
            if (start < previousEnd)
            {
                // An overlapping malformed tail beyond the audio must not invalidate earlier vocals.
                if (!bounded && start >= audioUs)
                    return CompileVocalTrack(source, tempo, audioUs, warn, songEnd, percussion, true);
                throw new InvalidDataException(Invariant($"overlapping solo vocal notes at MIDI tick {startTick}"));
            }
            if (end > phrases[phrase].End)
            {
                end = phrases[phrase].End;
                trimmed++;
            }

            var (lyric, join, talkie) = LyricParts(authored);
            int pitch = talkie ? 0 : authoredPitch;
            bool slide = lyric == "+";
            if (previousPhrase != phrase) syllable = -1;
            if (slide)
            {
                lyric = "";
                if (join && syllable >= 0 && !lyrics[syllable].Word.EndsWith('-'))
                    lyrics[syllable] = (lyrics[syllable].Time, lyrics[syllable].Word + "-");
            }
            else
            {
                syllable = lyric.Length == 0 ? -1 : lyrics.Count;
                if (join && lyric.Length != 0) lyric += "-";
            }

            // Distinct spline timestamps preserve the second attack. Slides keep the prior
            // segment active, even if an authored gap separates the two notes.
            if (start == previousEnd)
            {
                if (start - 1 <= spline[^2].Time)
                    throw new InvalidDataException(Invariant($"adjacent vocal notes are too short at MIDI tick {startTick}"));
                spline[^1] = (start - 1, previousPitch);
            }
            if (slide && previousPitch != 0 && pitch != 0 && previousPhrase == phrase)
                spline[^1] = (spline[^1].Time, previousPitch | SplineOn);
            lyrics.Add((start, lyric));
            spline.Add((start, pitch | SplineOn));
            spline.Add((end, pitch));
            singing[phrase] = (singing.TryGetValue(phrase, out var prior) ? prior.First : start, end);
            previousPhrase = phrase;
            previousEnd = end;
            previousPitch = pitch;
        }
        if (!lyrics.Any(entry => entry.Word.Length != 0))
            throw new InvalidDataException("no vocal notes with timed lyrics were found within the audio and authored phrases");

        var taps = new List<long>();
        var tapPhrases = new HashSet<int>();
        if (percussion && source.Percussion.Length > 0)
            AddVocalPercussion(source.Percussion, tempo, phrases, singing, lyrics, spline, taps, tapPhrases);
        long noteEnd = spline[^1].Time, endUs = songEnd(noteEnd);
        var compiled = new List<(long, long, byte)>();
        for (int i = 0; i < phrases.Count; i++)
        {
            var (start, end) = phrases[i];
            end = Math.Min(end, endUs);
            if (tapPhrases.Contains(i)) compiled.Add((start, end, PercussionPhrase));
            else if (singing.TryGetValue(i, out var sung))
            {
                // A power marker must cover the singing, not any surrounding silent padding.
                int power = VocalPhraseAt(powers, sung.First);
                bool powered = power >= 0 && sung.Last <= powers[power].End;
                compiled.Add((start, end, powered ? PoweredPhrase : (byte)0));
            }
        }
        byte[] data;
        try { data = EncodeVocals(compiled, lyrics, spline, taps); }
        catch (InvalidDataException) when (taps.Count > 0)
        {
            // Sparse percussion may exceed a native delta limit. Preserve the singing.
            return CompileVocalTrack(source, tempo, audioUs, warn, songEnd, false, bounded);
        }
        if (skipped > 0)
            warn(Invariant($"Ignored {skipped} vocal {(skipped == 1 ? "note" : "notes")} outside the audio or authored phrases, or too short to play."));
        if (trimmed > 0)
            warn(Invariant($"Trimmed {trimmed} vocal {(trimmed == 1 ? "note" : "notes")} at an authored phrase or audio boundary."));
        return (data, noteEnd);
    }
}
