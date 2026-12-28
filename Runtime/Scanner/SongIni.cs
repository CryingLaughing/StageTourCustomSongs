using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Fields = System.Collections.Generic.Dictionary<string, string>;

namespace StageTourCustomSongs;

internal static partial class SongImporter
{
    private static Fields ParseSongIni(string text, string path)
    {
        var sections = new Dictionary<string, Fields>(StringComparer.Ordinal);
        Fields current = null;
        string key = null;
        int indent = 0, blank = 0, number = 0;
        using var reader = new StringReader(text);
        while (reader.ReadLine() is string raw)
        {
            number++;
            string line = raw.Trim();
            if (line.Length == 0) { blank++; continue; }
            if (line[0] is '#' or ';' || line.StartsWith("//", StringComparison.Ordinal)) continue;
            int depth = raw.Length - raw.TrimStart().Length;
            if (key != null && depth > indent)
            {
                current[key] += new string('\n', blank + 1) + line;
                blank = 0;
                continue;
            }
            indent = depth;
            blank = 0;
            int end = line.LastIndexOf(']');
            if (line[0] == '[' && end > 1)
            {
                string name = line[1..end];
                if (!sections.TryGetValue(name, out current)) sections[name] = current = new Fields();
                key = null;
                continue;
            }
            int sep = line.IndexOfAny(new[] { '=', ':' });
            if (current == null || sep < 1)
                throw new InvalidDataException(FormattableString.Invariant($"{path}, line {number}: invalid song.ini entry {line}"));
            key = line[..sep].TrimEnd().ToLowerInvariant();
            current[key] = line[(sep + 1)..].Trim();
        }
        var songs = sections.Where(pair => pair.Key.Equals("song", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (songs.Length != 1) throw new InvalidDataException("song.ini must contain one [song] section");
        var result = sections.GetValueOrDefault("DEFAULT") ?? new Fields();
        foreach (var pair in songs[0].Value) result[pair.Key] = pair.Value;
        return result.ToDictionary(pair => pair.Key, pair => pair.Value.Trim().Trim('"'));
    }

    internal static Fields SongTags(string text, string path, List<string> warnings = null)
    {
        try { return ParseSongIni(text, path); }
        catch (InvalidDataException)
        {
            var lines = Regex.Split(text.TrimEnd(), @"\r\n?|\n");
            string warning;
            if (lines[0].Trim().Equals("[song", StringComparison.OrdinalIgnoreCase))
            {
                lines[0] = "[song]";
                warning = "Read an incomplete [song] header in song.ini.";
            }
            else
            {
                string previous = lines.SkipLast(1).LastOrDefault(line => !string.IsNullOrWhiteSpace(line)) ?? "";
                if (!Regex.IsMatch(previous, @"^\s*loading_phrase\s*=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
                    || !Regex.IsMatch(lines[^1].Trim(), @"^(?:\\|[^\[\]=:]+[.!?])\z")) throw;
                lines = lines[..^1];
                warning = "Ignored a trailing line of loading_phrase text in song.ini.";
            }
            var result = ParseSongIni(string.Join("\n", lines), path);
            warnings?.Add(warning);
            return result;
        }
    }
}
