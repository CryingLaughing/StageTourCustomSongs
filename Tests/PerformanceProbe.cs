using System;
using System.IO;
using StageTourCustomSongs;

int limit = int.Parse(args[0]);
while (Console.ReadLine() is { } line)
{
    var input = Convert.FromBase64String(line);
    try
    {
        var result = PerformanceCues.ForPlayback(input, 56, input.Length - 56, limit, out var band,
            genre: args.Length > 2 ? args[2] : null);
        if (Convert.ToBase64String(input) != line) throw new Exception("Changed original chart.");
        if (args.Length > 1 && args[1] == "band")
        {
            for (int part = 0; part < 3; ++part)
                Console.WriteLine(band?.Tracks[part] is { } track ? Convert.ToBase64String(track) : "-");
        }
        else Console.WriteLine(Convert.ToBase64String(result));
    }
    catch (InvalidDataException)
    {
        Console.WriteLine("invalid");
    }
}
