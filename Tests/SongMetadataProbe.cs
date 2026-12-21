using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using StageTourCustomSongs;

var root = args[0];
var reads = 0;
var warnings = 0;
var index = new SongMetadataIndex(root, message => warnings++);
var rows = Directory.GetDirectories(Path.Combine(root, "CustomSongs")).OrderBy(path => path)
    .Select(path => index.Read(path, Path.GetFileName(path), file =>
    {
        reads++;
        return File.ReadAllBytes(file);
    })).ToArray();
index.Save(rows);
Console.WriteLine(JsonSerializer.Serialize(new
{
    reads, warnings,
    items = rows.Where(x => x != null).ToDictionary(row => row.Id, row =>
        row.Files().ToDictionary(pair => pair.Key, pair => Encoding.UTF8.GetString(pair.Value)))
}));
