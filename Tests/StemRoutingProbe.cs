using System;
using System.Collections.Generic;
using System.Linq;
using RebirthCommon.Info;
using StageTourCustomSongs;

// Use the source names as paths to detect both duplication and lost recordings.
var files = args.Skip(1).ToDictionary(name => Enum.Parse<SongStem>(name), name => new[] { name });
StemRouting.Apply(files, bool.Parse(args[0]));
foreach (var pair in files)
    Console.WriteLine($"{pair.Key}={pair.Value.Single()}");

// Only the stem names are needed to run this probe without the game assemblies.
namespace RebirthCommon.Info
{
    enum SongStem { BackingTrack, Guitar, Bass, Rhythm, Keys, Drums, Vocals, CountIn }
}
