// Exercise the Quickplay estimator on scanner-generated chart blocks.
using System;
using System.Text.Json;
using StageTourCustomSongs;

int songLengthMs = int.Parse(args[0]);
while (Console.ReadLine() is string line)
{
    var chart = Convert.FromBase64String(line);
    var rating = VocalIntensity.Calculate(chart, songLengthMs);
    Console.WriteLine(JsonSerializer.Serialize(rating));
}
