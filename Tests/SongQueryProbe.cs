using System;
using StageTourCustomSongs;

foreach (var query in args)
{
    var parsed = SongQuery.Parse(query);
    Console.WriteLine($"{parsed.CustomOnly?.ToString() ?? "All"}|{parsed.Text}");
}
