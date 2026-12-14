using System;
using System.IO;
using StageTourCustomSongs;

int limit = int.Parse(args[0]);
while (Console.ReadLine() is { } line)
{
    var input = Convert.FromBase64String(line);
    try
    {
        var result = PerformanceCues.ForPlayback(input, 56, input.Length - 56, limit);
        if (Convert.ToBase64String(input) != line) throw new Exception("Changed original chart.");
        Console.WriteLine(Convert.ToBase64String(result));
    }
    catch (InvalidDataException)
    {
        Console.WriteLine("invalid");
    }
}
