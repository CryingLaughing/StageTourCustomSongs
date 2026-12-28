using System;
using StageTourCustomSongs;

int length = args.Length > 1 ? int.Parse(args[1]) : 2000;
LyricPlayback.ReadLibrary(args[0]);
bool lyrics = args.Length < 3 || args[2] != "stage";
bool stage = args.Length < 3 || args[2] != "practice";
var task = LyricPlayback.Prepare("sample", length, lyrics, stage);
task?.Wait();
var song = Convert.FromBase64String(Console.ReadLine());
var original = (byte[])song.Clone();
var fallback = LyricPlayback.MatchingTrack(task, song, false);
if (task?.Result != null && !ReferenceEquals(task, LyricPlayback.Prepare("sample", length, lyrics, stage)))
    throw new Exception("Repeated selection re-read the chart.");
if (args.Length > 1)
{
    var result = PerformanceCues.ForPlayback(song, (int)BitConverter.ToInt64(song, 24),
        (int)BitConverter.ToInt64(song, 32), 16000000, out var band, fallback?.Activity, directions: fallback?.Stage);
    if (!song.AsSpan().SequenceEqual(original)) throw new Exception("Changed chart");
    if (args.Length > 2 && args[2] == "drums") result = band?.Tracks[2] ?? Array.Empty<byte>();
    Console.WriteLine(Convert.ToBase64String(result));
    return;
}
var cues = VocalMouthCues.GenerateForPlayback(song, (int)BitConverter.ToInt64(song, 24),
    (int)BitConverter.ToInt64(song, 32), 16000000, out var error, fallback?.Cues);
if (error != null) throw error;
if (!song.AsSpan().SequenceEqual(original)) throw new Exception("Changed chart");
Console.WriteLine(cues == null ? "skipped" : Convert.ToBase64String(cues));
