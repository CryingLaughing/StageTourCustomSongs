using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace StageTourCustomSongs;

internal static class ChartCredits
{
    // Preserve ordinary accents. Long stacks of decorative marks can draw
    // outside a single-line row even when the text fits horizontally.
    private static readonly Regex StackedMarks = new(@"\p{Mn}{5,}", RegexOptions.CultureInvariant);
    private static readonly Regex BrokenTag = new(@"</?(?:color|size|font|cspace|mark|b|i|u|s)(?:[=\s][^<>]*)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static string Author(string raw, string artist)
    {
        var name = StackedMarks.Replace(CustomSongText.Clean(raw), string.Empty).Trim();
        if (name.Length == 0 || name.Equals(artist, StringComparison.OrdinalIgnoreCase)
            || name.Equals("Unknown", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Unknown Author", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Unknown Charter", StringComparison.OrdinalIgnoreCase)
            || name.Equals("RBN Unknown Author", StringComparison.OrdinalIgnoreCase)
            || name.Contains("</noparse", StringComparison.OrdinalIgnoreCase) || BrokenTag.IsMatch(name))
            return null;
        return name;
    }

    // The caller supplies visible, cleaned custom songs. A chart without a
    // credit still counts as another version of the same song.
    internal static Dictionary<string, string> ForRows(
        IEnumerable<(string Id, string Title, string Artist, string Author)> songs)
    {
        var first = new Dictionary<string, (string Id, string Author)>(StringComparer.OrdinalIgnoreCase);
        var rows = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var song in songs)
        {
            var key = song.Artist + "\0" + song.Title;
            if (first.TryAdd(key, (song.Id, song.Author))) continue;
            var other = first[key];
            if (other.Author != null) rows.TryAdd(other.Id, other.Author);
            if (song.Author != null) rows.Add(song.Id, song.Author);
        }
        return rows;
    }
}
