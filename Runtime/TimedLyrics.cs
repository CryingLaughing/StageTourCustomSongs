using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Syllable = StageTourCustomSongs.VocalMouthCues.Syllable;

namespace StageTourCustomSongs;

internal static partial class SongImporter
{
    // Check and parse the same bytes from the format selected by the importer.
    internal static byte[] PlaybackSource(string folder, string file, string checksum, long duration,
        bool readLyrics, bool readStage, int? importedOffset, string legacyStamp,
        out List<PerformanceReader.Note> activity, out PerformanceDirections stage, out bool verified)
    {
        verified = false;
        activity = null;
        stage = null;
        if (file is not ("notes.chart" or "notes.mid") || duration <= 0) return null;
        string path = Path.Combine(folder, file);
        using var input = SngPackage.Open(path);
        if (input.Length > (file == "notes.mid" ? MaxMidiBytes : 64L * 1024 * 1024)) return null;
        using var reader = new BinaryReader(input);
        byte[] bytes = reader.ReadBytes((int)input.Length);
        if (!Convert.ToHexString(MD5.HashData(bytes)).Equals(checksum, StringComparison.OrdinalIgnoreCase))
            return null;
        verified = true;

        var words = new List<(int Tick, string Text)>();
        var ends = new List<int>();
        TempoMap tempo;
        var warnings = new List<string>();
        if (file == "notes.mid")
        {
            var (resolution, tracks) = ReadMidiTracks(bytes, warnings, playback: true);
            var lead = readLyrics ? tracks.FirstOrDefault(t => t.Name == LeadVocals && t.Lyrics.Count != 0) : null;
            if (lead == null && !readStage) return null;
            tempo = new TempoMap(resolution, Offset(new SourceChart()), MidiSync(tracks, warnings.Add));
            if (readStage) stage = ReadDirections(tracks, tempo, duration);
            if (lead == null) return null;
            words.AddRange(lead.Lyrics);
            foreach (var key in lead.Keys)
                if (!key.Starts && key.Pitch is 105 or 106) ends.Add(key.Tick);
        }
        else
        {
            var source = SourceChart.FromText(DecodeLegacyText(bytes, path), lyricsOnly: true);
            if (!source.Sections.TryGetValue("events", out var events)) return null;
            foreach (var row in events)
            {
                string value = row.Value;
                if (value.Length < 3 || value[0] is not ('E' or 'e') || !char.IsWhiteSpace(value[1])) continue;
                string text = Literal(value[2..].Trim()).Trim();
                if (text.Length > 6 && text.StartsWith("lyric", StringComparison.OrdinalIgnoreCase)
                    && char.IsWhiteSpace(text[5]))
                    words.Add((PositiveOrZero(row.Key, "lyric tick"), text[6..]));
                else if (text.Equals("phrase_end", StringComparison.OrdinalIgnoreCase))
                    ends.Add(PositiveOrZero(row.Key, "phrase end"));
            }
            if (words.Count == 0) return null;
            int resolution = PositiveOrZero(source.Metadata["resolution"], "[Song] Resolution");
            tempo = new TempoMap(resolution, Offset(source), source.Sections["synctrack"]);
        }
        return RenderLyrics(words, ends, tempo, duration, out activity);

        int Offset(SourceChart chart)
        {
            // The import already combined the chart offset and the signed INI delay.
            if (importedOffset.HasValue) return importedOffset.Value;
            var ini = ReadSongIni(Path.Combine(folder, "song.ini"), warnings);
            if (!string.IsNullOrEmpty(legacyStamp) && !MatchesLegacyStamp(folder, legacyStamp))
                throw new InvalidDataException("Source timing may have changed since import.");
            return chart.OffsetUs(ini);
        }
    }

    // Older caches have only the original quick stamp. Check just the selected
    // source on the worker, including a manually selected backing file.
    private static bool MatchesLegacyStamp(string folder, string expected)
    {
        if (SngPackage.IsPackage(folder))
        {
            var stamp = PackageStamp(new FileInfo(folder));
            if (stamp.Value == expected) return true;
            using var package = SngPackage.Acquire(folder);
            return package.Source.Names.Any(name => ValidBackingChoice(name) && stamp.WithBacking(name) == expected);
        }
        var files = new DirectoryInfo(folder).GetFiles();
        bool Matches(Stamp stamp) => stamp.Value == expected ||
            files.Any(f => ValidBackingChoice(f.Name) && stamp.WithBacking(f.Name) == expected);
        var current = DirectoryStamp(files);
        // Before v0.6.23 a mixed MIDI/text folder used the same file list without the
        // MIDI preference marker. Check that exact stamp, keeping the imported format.
        return Matches(current) || current.BothCharts && Matches(DirectoryStamp(files, markMidiPriority: false));
    }

    private static readonly Regex Styling = new(@"</?(?:[a-zA-Z#][^<>]{0,128})>");

    private static byte[] RenderLyrics(List<(int Tick, string Text)> words, List<int> ends,
        TempoMap tempo, long duration, out List<PerformanceReader.Note> activity)
    {
        activity = null;
        if (words.Count > 100000 || ends.Count > 100000) return null;
        var boundaries = ends.OrderBy(t => t).Select(t => tempo.Time(t)).ToArray();
        var parts = new List<Syllable>();
        var token = new StringBuilder();
        int phrase = 0;
        foreach (var (tick, raw) in words.OrderBy(w => w.Tick))
        {
            long start = tempo.Time(tick);
            if (start >= duration) break;
            if (start < 0 || raw.Length > 4096 || (parts.Count > 0 && parts[^1].Start == start)) continue;
            string text = (raw.Contains('<') ? Styling.Replace(raw, "") : raw).Trim();
            if (text.StartsWith('[')) continue;
            var (word, join, _) = LyricParts(text);
            string spoken = VocalMouthCues.SpokenText(word, token);
            if (spoken == null) continue;
            while (phrase < boundaries.Length && boundaries[phrase] <= start) ++phrase;
            parts.Add(new Syllable { Start = start, Phrase = phrase, Join = join, Text = spoken });
        }
        // A phrase boundary is a stronger indication of a held final sound
        // than the next syllable. Never carry it across the following onset.
        for (int i = 0; i < parts.Count; ++i)
        {
            var part = parts[i];
            long next = i + 1 == parts.Count ? duration : parts[i + 1].Start;
            long gap = next - part.Start;
            long length = part.Phrase < boundaries.Length && boundaries[part.Phrase] <= next
                ? Math.Min(900000, boundaries[part.Phrase] - part.Start)
                : Math.Min(650000, Math.Max((gap + 1) / 2, gap - 100000));
            part.End = part.Start + length;
        }
        var cues = VocalMouthCues.Render(parts);
        // Share the exact singing windows with the camera, without creating
        // a playable vocal part or retaining lyric text in the cache.
        if (cues != null)
            activity = parts.ConvertAll(part => new PerformanceReader.Note(part.Start, part.End, 1));
        return cues;
    }
}
