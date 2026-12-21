using System;
using System.Text.Json;
using StageTourCustomSongs;

var library = new TourLibraryStore(args[0], Console.Error.WriteLine);
var slot = int.Parse(args[2]);
var run = new TourRun(int.Parse(args[3]), uint.Parse(args[4]), int.Parse(args[5]), int.Parse(args[6]));
switch (args[1])
{
    case "all":
    case "base":
        library.Start(slot, run, args[1] == "all");
        break;
    case "unload":
    case "complete":
        library.End(slot, resumable: args[1] == "unload");
        break;
    case "resume":
        break;
    case "song":
        var selected = library.SelectedSong(System.IO.Path.Combine(args[0], "tour.json"), library.Find(slot, run.Type));
        Console.WriteLine(JsonSerializer.Serialize(new { Id = selected?.Id, Instrument = selected?.Instrument }));
        return;
    default:
        throw new ArgumentException(args[1]);
}
Console.WriteLine(JsonSerializer.Serialize(new
{
    library.LastChoice,
    Included = library.Find(slot, run.Type) == run
}));
