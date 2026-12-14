using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace StageTourCustomSongs;

// Adapt only the section track in a Practice playback copy. The scanner's
// original song, chart revision and Quickplay ratings remain unchanged.
internal static class PracticeSections
{
    private const int Header = 56;
    private readonly record struct Marker(long Time, string Name);
    private readonly record struct Tempo(long Tick, long ScaledTime, int Period);
    private readonly record struct Track(int Start, int Size)
    {
        internal BinaryReader Open(byte[] song) =>
            new(new MemoryStream(song, Start, Size, false), Encoding.UTF8);
    }

    internal static byte[] ForPlayback(byte[] song)
    {
        var bytes = song.AsSpan();
        if (bytes.Length < Header + 20 || !bytes[..4].SequenceEqual("STSG"u8)
            || BinaryPrimitives.ReadInt32LittleEndian(bytes[4..]) != 26071401
            || BinaryPrimitives.ReadInt64LittleEndian(bytes[24..]) != Header
            || BinaryPrimitives.ReadInt64LittleEndian(bytes[32..]) != bytes.Length - Header
            || !bytes.Slice(Header, 4).SequenceEqual("STct"u8)
            || BinaryPrimitives.ReadInt32LittleEndian(bytes[(Header + 4)..]) != 26110701)
            return song;
        int resolution = BinaryPrimitives.ReadInt32LittleEndian(bytes[(Header + 8)..]);
        long duration = BinaryPrimitives.ReadInt64LittleEndian(bytes[(Header + 12)..]);
        if (resolution <= 0 || duration <= 0) return song;

        var tracks = new Track[10];
        int cursor = Header + 20;
        for (int i = 0; i < tracks.Length; ++i)
        {
            if (bytes.Length - cursor < 8 || !bytes.Slice(cursor, 4).SequenceEqual("STtk"u8)) return song;
            int size = BinaryPrimitives.ReadInt32LittleEndian(bytes[(cursor + 4)..]);
            cursor += 8;
            if ((uint)size > (uint)(bytes.Length - cursor)) return song;
            tracks[i] = new Track(cursor, size);
            cursor += size;
        }
        if (cursor != bytes.Length) return song;

        var sections = tracks[2];
        var markers = new List<Marker>();
        if (sections.Size > 0)
        {
            using var reader = sections.Open(song);
            long time = 0;
            for (int left = Count(reader); left > 0; --left)
            {
                time += Delta(reader);
                string label = reader.ReadString();
                if (label.TrimStart('_') is "ENDOFSONG" or "ENDOFSONG_CAREER") continue;
                label = DisplayName(label);
                if (string.IsNullOrWhiteSpace(label) || time >= duration) continue;
                var marker = new Marker(time, label);
                if (markers.Count > 0 && markers[^1].Time == time) markers[^1] = marker;
                else markers.Add(marker);
            }
        }
        // Older scans use a single Start at zero for charts without sections.
        if (markers.Count == 0 || (markers.Count == 1 && markers[0] == new Marker(0, "Start")))
            markers = Percentages(song, tracks, resolution, duration);
        if (markers.Count == 0) return song;

        using var block = new MemoryStream();
        using var writer = new BinaryWriter(block);
        writer.Write(markers.Count);
        long last = 0;
        foreach (var marker in markers)
        {
            writer.Write7BitEncodedInt(checked((int)(marker.Time - last)));
            writer.Write(marker.Name);
            last = marker.Time;
        }
        var payload = block.GetBuffer().AsSpan(0, (int)block.Length);
        if (bytes.Slice(sections.Start, sections.Size).SequenceEqual(payload)) return song;
        var copy = new byte[checked(bytes.Length - sections.Size + payload.Length)];
        bytes[..sections.Start].CopyTo(copy);
        payload.CopyTo(copy.AsSpan(sections.Start));
        bytes[(sections.Start + sections.Size)..].CopyTo(copy.AsSpan(sections.Start + payload.Length));
        BinaryPrimitives.WriteInt32LittleEndian(copy.AsSpan(sections.Start - 4), payload.Length);
        BinaryPrimitives.WriteInt64LittleEndian(copy.AsSpan(32), copy.Length - Header);
        return copy;
    }

    // Convert common practice codes, leaving the author's own wording intact.
    // A quoted subtitle sometimes follows the bracketed code in older imports.
    private static readonly Regex Code = new(
        @"^(?<name>[a-z]+(?:_[a-z]{2,})*)(?<part>_(?:[0-9]+[a-z]?|[a-z]))?$", RegexOptions.CultureInvariant);

    private static bool IsMusicCode(string word) => word is
        "intro" or "outro" or "verse" or "chorus" or "bridge" or "solo" or "alt" or "breakdown" or "break"
        or "ending" or "interlude" or "vamp" or "jam" or "hook" or "melody" or "riff" or "lead" or "lick"
        or "line" or "fill" or "fills" or "roll" or "enters" or "enter" or "build" or "up" or "fade" or "in"
        or "out" or "band" or "gtr" or "bass" or "drum" or "drums" or "piano" or "organ" or "keyboard"
        or "synth" or "vocal" or "sax" or "strings" or "horn" or "harmonica" or "flute" or "violin"
        or "part" or "main" or "quiet" or "loud" or "heavy" or "fast" or "slow" or "big" or "bigger"
        or "odd" or "spacey" or "space" or "trippy" or "chunky" or "chant" or "spoken" or "word"
        or "noise" or "soundscape" or "crescendo" or "tension" or "release" or "swing" or "slide"
        or "hvy" or "high" or "picking" or "ostinato" or "speed" or "end" or "orch" or "scratch"
        or "prayer" or "very";

    private static string DisplayName(string value)
    {
        int subtitle = value.IndexOf("] \"", StringComparison.Ordinal);
        if (subtitle >= 0 && value.EndsWith('"') && value.Length > subtitle + 4)
            value = value[(subtitle + 3)..^1];
        var label = CustomSongText.Clean(value);
        if (label.StartsWith("ugc_section_", StringComparison.Ordinal)
            && label.Split('_') is [_, _, var width, var index] && int.TryParse(width, out int step)
            && step is 5 or 10 or 20 && int.TryParse(index, out int start)
            && start >= 0 && start <= 100 - step && start % step == 0)
            return $"{start}% - {start + step}%";
        if (label.Length is 1 or 2 && label[0] is >= 'a' and <= 'k'
            && (label.Length == 1 || label[1] is >= '1' and <= '9'))
            return char.ToUpperInvariant(label[0]) + " section" + (label.Length == 1 ? "" : " " + label[1]);

        var match = Code.Match(label);
        var key = match.Groups["name"].Value;
        var title = key switch
        {
            "prechorus" => "Pre-chorus",
            "postchorus" => "Post-chorus",
            "preverse" => "Pre-verse",
            "postverse" => "Post-verse",
            "presolo" => "Pre-Solo",
            "bre" or "big_rock_ending" => "Big Rock Ending!",
            "buildup" => "Build up",
            "speedup" => "Speed up",
            "practice_outro" => "Outro",
            "gtr_mel" => "Melody",
            "hi_melody" => "High melody",
            "lo_melody" => "Low melody",
            "keyb_enters" => "Keyboard enters",
            "syth_enters" => "Synth enters",
            "rhy_enters" => "Gtr2 enters",
            "big_end" => "Big ending",
            "slow_hvy" => "Slow part",
            "soft" => "Soft part",
            "speed_picking" => "Fast picking",
            "middle_eight" => "Middle Eight",
            "slide_solo" => "Slide Solo",
            "sitar_solo" => "Sitar Solo",
            "sitar_break" => "Sitar Break",
            "noise_intro" when key == label => "Noise Intro",
            "noise_build" when key == label => "Noise Build",
            "oohs" => "Oohs and Ahs",
            "spacey" => "Spacey part",
            "intro_gtr" => "Guitar Intro",
            "aco_gtr_intro" => "Acoustic Guitar Intro",
            "perc_solo" => "Percussion solo",
            "perc_break" => "Percussion break",
            "dj_solo" => "DJ solo",
            "dj_break" => "DJ break",
            _ when match.Success && Array.TrueForAll(key.Split('_'), IsMusicCode)
                => char.ToUpperInvariant(key[0]) + key[1..].Replace('_', ' '),
            _ => null
        };
        return title is null ? CustomSongText.Clean(label.Replace('_', ' '))
            : title + match.Groups["part"].Value.Replace('_', ' ');
    }

    // Clone Hero divides the chart in ticks through the last release plus one
    // quarter note. Equal wall-clock slices would drift across tempo changes.
    private static List<Marker> Percentages(byte[] song, Track[] tracks, int resolution, long duration)
    {
        long end = 0;
        for (int i = 4; i <= 6; ++i)
        {
            if (tracks[i].Size == 0) continue;
            using var notes = tracks[i].Open(song);
            bool drums = i == 6;
            for (int series = drums ? 8 : 6; series > 0; --series)
                for (int left = Count(notes); left > 0; --left)
                {
                    Delta(notes);
                    Delta(notes);
                }
            if (drums)
            {
                // Visual cues have no effect on the last playable note.
                for (int series = 0; series < 3; ++series)
                    for (int left = Count(notes); left > 0; --left)
                    {
                        Delta(notes);
                        notes.ReadByte();
                        if (series == 0) notes.ReadSingle();
                    }
            }
            for (int tier = 0; tier < 4; ++tier)
            {
                long time = 0;
                for (int left = Count(notes); left > 0; --left)
                {
                    time += Delta(notes);
                    notes.ReadByte();
                    if (drums) notes.ReadByte();
                    end = Math.Max(end, time + (drums ? 0 : Delta(notes)));
                }
            }
        }
        var vocals = new ImportedVocalReader(song.AsSpan(Header));
        while (vocals.MoveNext()) end = Math.Max(end, vocals.Current.End);
        end = Math.Max(end, vocals.LastPercussionEnd);

        using var sync = tracks[0].Open(song);
        var tempos = new List<Tempo>();
        var previous = new Tempo();
        for (int left = Count(sync); left > 0; --left)
        {
            long delta = Delta(sync);
            int period = sync.ReadInt32();
            if (period <= 0 || (tempos.Count == 0 && delta != 0))
                throw new InvalidDataException("Invalid Practice tempo.");
            previous = new Tempo(previous.Tick + delta, checked(previous.ScaledTime + delta * previous.Period), period);
            tempos.Add(previous);
        }
        var result = new List<Marker>(10);
        if (tempos.Count == 0) return result;
        long scaled = checked(end * resolution);
        var final = tempos.FindLast(t => t.ScaledTime <= scaled);
        long ticks = checked(final.Tick + (scaled - final.ScaledTime + final.Period / 2) / final.Period + resolution);
        // The extra beat can reach past the playback boundary of very short clips.
        long limit = checked(duration * resolution);
        var cap = tempos.FindLast(t => t.ScaledTime <= limit);
        long lastStart = checked(ticks * 9) / 10;
        if (lastStart >= cap.Tick && checked((lastStart - cap.Tick) * cap.Period) >= limit - cap.ScaledTime)
            ticks = cap.Tick + (limit - cap.ScaledTime) / cap.Period;
        int index = 0;
        for (int i = 0; i < 10; ++i)
        {
            long tick = checked(ticks * i) / 10;
            while (index + 1 < tempos.Count && tempos[index + 1].Tick <= tick) ++index;
            var tempo = tempos[index];
            long position = checked(tempo.ScaledTime + (tick - tempo.Tick) * tempo.Period);
            long time = (long)Math.Round((double)position / resolution);
            if (time >= duration) break;
            if (result.Count == 0 || time > result[^1].Time)
                result.Add(new Marker(time, $"{10 * i}% - {10 * i + 10}%"));
        }
        return result;
    }

    private static int Count(BinaryReader reader)
    {
        int count = reader.ReadInt32();
        if ((uint)count > 500000 || count > reader.BaseStream.Length - reader.BaseStream.Position)
            throw new InvalidDataException("Invalid Practice entry count.");
        return count;
    }

    private static int Delta(BinaryReader reader)
    {
        int delta = reader.Read7BitEncodedInt();
        return delta >= 0 ? delta : throw new InvalidDataException("Invalid Practice time delta.");
    }
}
