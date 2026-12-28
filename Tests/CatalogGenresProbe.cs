using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using StageTourCustomSongs;

// Stand in for the native search keys supplied by the game. Fail if a refresh
// calls the native functions again for every song sharing the same spelling.
var input = JsonNode.Parse(Console.ReadLine());
var manifest = input["manifest"].AsObject();
var seen = new HashSet<string>(StringComparer.Ordinal);
var genres = new CatalogGenres(manifest, name =>
{
    if (!seen.Add(name))
        throw new Exception("Repeated search key calculation: " + name);
    return input["keys"][name]?.GetValue<string>() ?? name.ToLowerInvariant();
});
foreach (var map in input["maps"].AsArray())
    genres.Merge(map.AsObject());
foreach (var song in input["songs"].AsArray())
    genres.Assign(song.AsObject());

Console.WriteLine(input.ToJsonString());
