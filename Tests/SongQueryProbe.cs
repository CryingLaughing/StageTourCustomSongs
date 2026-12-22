using System;
using StageTourCustomSongs;

if (args.Length > 0 && args[0] == "--fields")
{
    var song = new SearchMetadata("id", "Official Anthem", "Café", "Summer", "Sky", "Rock", true);
    for (var index = 1; index < args.Length; index += 2)
        Console.WriteLine(song.Matches(Enum.Parse<SearchField>(args[index]), args[index + 1]));
    return;
}

foreach (var query in args)
{
    var parsed = SongQuery.Parse(query);
    Console.WriteLine($"{parsed.CustomOnly?.ToString() ?? "All"}|{parsed.Text}");
}
