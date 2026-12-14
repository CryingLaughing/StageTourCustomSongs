using System;
using System.Text.Json;
using StageTourCustomSongs;

var songs = JsonSerializer.Deserialize<string[][]>(Console.In.ReadToEnd());
var results = Array.ConvertAll(songs, fields =>
{
    var artist = CustomSongText.Clean(fields[2]);
    return (Id: fields[0], Title: CustomSongText.Clean(fields[1]), Artist: artist,
        Author: ChartCredits.Author(fields[3], artist));
});
Console.WriteLine(JsonSerializer.Serialize(new
{
    authors = Array.ConvertAll(results, song => song.Author),
    rows = ChartCredits.ForRows(results)
}));
