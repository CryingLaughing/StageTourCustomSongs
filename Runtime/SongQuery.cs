namespace StageTourCustomSongs;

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
