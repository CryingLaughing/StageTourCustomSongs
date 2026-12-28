using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using StageTourCustomSongs;

var input = JsonDocument.Parse(Console.ReadLine()).RootElement;
var size = input.GetProperty("count").GetInt32();
var bad = input.GetProperty("bad").Deserialize<HashSet<int>>();
var conflict = input.GetProperty("conflict").Deserialize<int[]>();
var songs = Enumerable.Range(0, size).ToArray();
int calls = 0, rows = 0;

int[] Load(ArraySegment<int> group)
{
    calls++;
    rows += group.Count;
    if (group.Count == 0)
        throw new Exception("Empty custom probe");
    return group.Any(bad.Contains) || (conflict.Length > 0 && conflict.All(group.Contains))
        ? null : group.ToArray();
}

var result = CatalogRecovery.Recover(songs, Load, out var rejected);
if (!songs.SequenceEqual(Enumerable.Range(0, size)))
    throw new Exception("Original library changed");
Console.WriteLine(JsonSerializer.Serialize(new { result, rejected, calls, rows }));
