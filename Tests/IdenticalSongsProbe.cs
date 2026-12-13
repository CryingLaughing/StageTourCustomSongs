// Resolve only discovered package IDs, just like the runtime.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using StageTourCustomSongs;

var charts = Directory.EnumerateDirectories(Path.Combine(args[0], "CustomSongs"))
    .ToDictionary(folder => Path.GetFileName(folder), folder => Path.Combine(folder, "chart.stsg"));
var groups = IdenticalSongs.Read(args[0], id => charts.GetValueOrDefault(id), Console.Error.WriteLine);
Console.WriteLine(JsonSerializer.Serialize(groups));
