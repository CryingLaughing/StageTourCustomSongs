using System;
using DrumStrike = StageTourCustomSongs.PerformanceDirections.Strike;
using System.Collections.Generic;

namespace StageTourCustomSongs;

internal static partial class SongImporter
{
    // Interpret commands only on the matching track. A lyric, track title,
    // MV VENUE alternate or persistent fog switch is never a burst.
    private static PerformanceDirections ReadDirections(List<MidiTrack> tracks, TempoMap tempo, long duration)
    {
        var result = new PerformanceDirections();
        foreach (var track in tracks)
        {
            string name = track.Name.Trim();
            if (name is ("PART DRUMS" or "PART DRUM") && result.DrumHands.Count == 0)
                ReadDrumHands(track, tempo, duration, result);
            if (name is not ("VENUE" or "EVENTS")) continue;
            bool venue = name == "VENUE";
            if (track.Text.Count > 100000 || track.Keys.Count > 200000) continue;
            if (venue)
            {
                // Early Rock Band charts use simultaneous note 60 and subject
                // flags. The subject notes alone are not camera cuts.
                foreach (var key in track.Keys)
                    if (key.Starts && key.Pitch == 60 && Time(key.Tick, out long at))
                        result.Shot(at, 0);
                foreach (var key in track.Keys)
                    if (key.Starts && key.Pitch is >= 61 and <= 64 && Time(key.Tick, out long at)
                        && result.Shots.ContainsKey(at))
                        result.Shot(at, key.Pitch switch { 61 => 2, 62 => 4, 63 => 1, _ => 8 });
            }

            foreach (var (tick, raw) in track.Text)
            {
                if (raw.Length > 128 || !Time(tick, out long at)) continue;
                string text = raw.Trim();
                if (text.Length < 3 || text[0] != '[' || text[^1] != ']') continue;
                // A few source events repeat the closing bracket.
                string code = text[1..^1].TrimEnd(']').Trim().ToLowerInvariant();
                if (venue && code is ("bonusfx" or "bonusfx_optional"))
                    result.Effects.Add(at);
                else if (venue && CameraRoles(code) is int roles)
                    result.Shot(at, roles);
                else if (Palette(code, venue) is string look)
                    result.Looks[at] = look;
            }
        }
        return result.Empty ? null : result;

        bool Time(int tick, out long at)
        {
            at = tempo.Time(tick);
            return at >= 0 && at < duration;
        }
    }

    // The native hammer-blast clips move both hands together. Use explicit
    // MIDI animation strikes only. Never infer a blast from fast kicks.
    private static void ReadDrumHands(MidiTrack track, TempoMap tempo, long duration, PerformanceDirections result)
    {
        if (track.Keys.Count > 200000) return;
        int tick = -1, hands = 0, previous = -1, last = 0;
        byte cymbals = 0;
        int start = 0, gap = 0, count = 0;
        long fourth = 0;
        foreach (var key in track.Keys)
        {
            if (!key.Starts || key.Pitch is < 26 or > 51 or 33) continue;
            if (key.Tick != tick)
            {
                if (tick >= 0) Strike();
                tick = key.Tick;
                hands = 0;
                cymbals = 0;
            }
            // The cached hand mask merged both crashes and their chokes.
            // Preserve the distinction from the selected MIDI at playback.
            switch (key.Pitch)
            {
                case 40 or 41: cymbals |= DrumStrike.Choke; continue;
                case >= 34 and <= 37: cymbals |= DrumStrike.FirstCrash; break;
                case 38 or 39 or 44 or 45: cymbals |= DrumStrike.SecondCrash; break;
            }
            hands |= MidiHandMask(key.Pitch);
        }
        if (tick >= 0) Strike();

        void Strike()
        {
            long time = tempo.Time(tick);
            if (time >= 0 && time < duration &&
                (result.DrumHands.Count == 0 || result.DrumHands[^1].Start < time))
                result.DrumHands.Add(new DrumStrike(time, tick, (byte)hands, cymbals));
            int delta = tick - previous;
            if (hands != last || delta <= 0 || delta > tempo.Resolution * 0.55 ||
                (count > 1 && Math.Abs(delta - gap) > gap * 0.12))
            {
                start = tick;
                count = 1;
            }
            else if (++count == 2) gap = delta;
            previous = tick;
            last = hands;
            if (count < 4 || (hands != (Snare | Hat) && hands != (Snare | Ride))) return;
            if (count == 4) fourth = tempo.Time(tick);
            long at = tempo.Time(start);
            if (at >= 0)
                result.HammerBlasts[at] = (fourth, tempo.Time((long)tick + delta * 3 / 2),
                    (byte)(hands == (Snare | Hat) ? 29 : 30));
        }
    }

    // A cut gives Stage Tour a preferred performer, never a foreign camera ID.
    private static int? CameraRoles(string code)
    {
        if (code.StartsWith("coop_", StringComparison.Ordinal))
        {
            int end = code.IndexOf('_', 5);
            if (end < 0) return null;
            if (code[(end + 1)..] is not ("near" or "behind" or "far" or "closeup_hand" or "closeup_head" or "closeup")) return null;
            string roles = code[5..end];
            if (roles == "all") return 0;
            if (roles == "front") return 1 | 2 | 8;
            if (roles.Length is < 1 or > 3) return null;
            int mask = 0;
            foreach (char role in roles)
            {
                int flag = role switch { 'g' => 1, 'b' => 2, 'd' => 4, 'v' => 8, 'k' => 0, _ => -1 };
                if (flag == -1) return null;
                mask |= flag;
            }
            return mask;
        }
        const string prefix = "do_directed_cut ";
        if (code.StartsWith(prefix, StringComparison.Ordinal)) code = code[prefix.Length..].Trim();
        if (!code.StartsWith("directed_", StringComparison.Ordinal)) return null;
        return code[9..].Split('_')[0] switch
        {
            "guitar" => 1, "bass" => 2, "drums" => 4, "vocals" => 8,
            "crowd" or "all" or "bre" or "brej" or "duo" or "keys" => 0,
            _ => null
        };
    }

    private static string Palette(string code, bool venue)
    {
        if (code.StartsWith("lighting", StringComparison.Ordinal))
        {
            string arg = code[8..].Trim();
            if (arg.Length < 2 || arg[0] != '(' || arg[^1] != ')') return null;
            code = arg[1..^1].Trim();
        }
        else if (!venue || code is not ("verse" or "chorus")) return null;
        // Only known, non-flashing venue dictionary keys. A flare, strobe,
        // blackout or post-processing call must not start a special effect.
        return code switch
        {
            "verse" => "neutral_Verse",
            "chorus" => "neutral_chorus",
            "manual_warm" or "loop_warm" => "warm_blend",
            "manual_cool" or "loop_cool" or "intro" => "cool_blend",
            "harmony" => "harmonious_1",
            "dischord" => "dissonant_1",
            _ => null
        };
    }
}
