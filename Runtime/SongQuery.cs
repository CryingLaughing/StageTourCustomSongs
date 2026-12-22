using System.Globalization;

namespace StageTourCustomSongs;

internal enum SearchField { Any, Song, Artist, Album, Charter, Playlist, Genre, Source }

internal readonly record struct SearchMetadata(string Id, string Song, string Artist, string Album,
    string Charter, string Genre, bool Custom)
{
    internal bool Matches(SearchField field, string query)
    {
        var value = field switch
        {
            SearchField.Song => Song,
            SearchField.Artist => Artist,
            SearchField.Album => Album,
            SearchField.Charter => Charter,
            SearchField.Genre => Genre,
            SearchField.Source => Custom ? "Custom" : "Official",
            _ => null
        };
        return Contains(value, query);
    }

    internal static bool Contains(string value, string query) => !string.IsNullOrEmpty(value)
        && CultureInfo.InvariantCulture.CompareInfo.IndexOf(value, query,
            CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0;
}

// The native matcher receives the normalised title/artist text. A source word
// narrows the existing filter without modifying the player's Find checkboxes.
internal readonly record struct SongQuery(string Text, bool? CustomOnly)
{
    internal static SongQuery Parse(string query)
    {
        var separator = query.IndexOf(' ');
        var first = separator < 0 ? query : query[..separator];
        if (first is "custom" or "official")
            return new(separator < 0 ? "" : query[(separator + 1)..].TrimStart(), first == "custom");
        // Allow a literal search for a song whose name starts with a reserved word.
        return new(query.Length > 2 && query[0] == '"' && query[^1] == '"' ? query[1..^1] : query, null);
    }
}
