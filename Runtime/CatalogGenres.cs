using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;

namespace StageTourCustomSongs;

// One instance per merged catalogue. Match SongContainer.SortByGenre's search keys
// before the game inserts them into its dictionary, without changing the saved charts.
internal sealed class CatalogGenres
{
    private readonly JsonObject genres;
    private readonly Func<string, string> searchKey;
    private readonly Dictionary<string, string> keys = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Label, JsonArray Children)> labels = new(StringComparer.Ordinal);

    internal CatalogGenres(JsonObject manifest, Func<string, string> searchKey)
    {
        this.searchKey = searchKey;
        genres = manifest["Genres"] as JsonObject;
        if (genres is null)
            manifest["Genres"] = genres = new JsonObject();

        // Keep the game's spelling and grouping ahead of any custom aliases.
        foreach (var genre in genres)
            if (genre.Value is JsonArray children)
                labels.TryAdd(Key(genre.Key), (genre.Key, children));
        foreach (var genre in genres)
            if (genre.Value is JsonArray children)
                foreach (var child in children)
                    if (child is JsonValue value && value.TryGetValue<string>(out var name))
                        labels.TryAdd(Key(name), (name, children));
    }

    private string Key(string name)
    {
        // Cross the managed/native boundary only once per distinct spelling.
        if (!keys.TryGetValue(name, out var key))
            keys[name] = key = searchKey(name) ?? string.Empty;
        return key;
    }

    private (string Label, JsonArray Children) Register(string name, JsonArray parent = null)
    {
        name = name.Trim();
        if (name.Length == 0)
            return default;
        var key = Key(name);
        if (key.Length == 0)
            return default;
        if (labels.TryGetValue(key, out var existing))
            return existing;

        if (parent is null)
            genres[name] = parent = new JsonArray();
        else
            parent.Add(name);
        return labels[key] = (name, parent);
    }

    internal void Merge(JsonObject additions)
    {
        foreach (var genre in additions)
        {
            var children = Register(genre.Key).Children;
            if (children is null || genre.Value is not JsonArray subgenres)
                continue;
            foreach (var child in subgenres)
                if (child is JsonValue value && value.TryGetValue<string>(out var name))
                    Register(name, children);
        }
    }

    internal void Assign(JsonObject song)
    {
        var registered = new JsonArray();
        void Add(JsonNode node)
        {
            if (node is not JsonValue value || !value.TryGetValue<string>(out var name))
                return;
            var label = Register(name).Label;
            if (label is null)
                return;
            foreach (var prior in registered)
                if (prior.GetValue<string>() == label)
                    return;
            registered.Add(label);
        }

        if (song["Genre"] is JsonArray names)
            foreach (var name in names)
                Add(name);
        else
            Add(song["Genre"]);
        if (registered.Count == 0)
            registered.Add(Register("Other").Label);
        song["Genre"] = registered;
    }
}
