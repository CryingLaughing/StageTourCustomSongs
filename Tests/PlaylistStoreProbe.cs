using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using StageTourCustomSongs;

string path = Path.Combine(args[0], "Local Playlists.json");
var original = new SavedPlaylist("A", new[] { "1", "1", "2" });
PlaylistStore.Edit(path, null, original);
var stale = PlaylistStore.Read(path)[0];
var other = new SavedPlaylist("B", new[] { "3" });
PlaylistStore.Edit(path, null, other);
var current = original with { Songs = original.Songs.Append("4").ToArray() };
var merged = PlaylistStore.Edit(path, stale, current);
if (merged.Length != 2 || !merged[0].Songs.SequenceEqual(current.Songs) || !merged[1].Songs.SequenceEqual(other.Songs))
    throw new Exception("Lost order, repetitions or a separate edit.");
void Reject(SavedPlaylist before, SavedPlaylist after)
{
    var bytes = File.ReadAllBytes(path);
    try { PlaylistStore.Edit(path, before, after); throw new Exception("Expected conflict."); }
    catch (InvalidOperationException) { }
    if (!bytes.SequenceEqual(File.ReadAllBytes(path))) throw new Exception("Conflict changed the file.");
}
Reject(stale, null);
Reject(stale, stale with { Name = "Old" });
Reject(current, current with { Name = "b" });
Reject(null, other);
var renamed = current with { Name = "a" };
PlaylistStore.Edit(path, current, renamed);
Reject(current, null);
PlaylistStore.Edit(path, renamed, null);
Reject(renamed, current);
if (PlaylistStore.Read(path).Single().Name != "B") throw new Exception("Wrong playlist removed.");
File.WriteAllText(path, "corrupt");
try { PlaylistStore.Edit(path, null, original); throw new Exception("Accepted corrupt file."); }
catch (JsonException) { }
if (File.ReadAllText(path) != "corrupt") throw new Exception("Overwrote corrupt file.");
