using System;
using StageTourCustomSongs;

LyricPlayback.ReadLibrary(args[0]);
var task = LyricPlayback.Prepare("sample", 2000);
task?.Wait();
var song = Convert.FromBase64String(Console.ReadLine());
var original = (byte[])song.Clone();
var fallback = LyricPlayback.MatchingTrack(task, song, false);
if (fallback != null && !ReferenceEquals(task, LyricPlayback.Prepare("sample", 2000)))
    throw new Exception("Repeated selection re-read the chart.");
var cues = VocalMouthCues.GenerateForPlayback(song, (int)BitConverter.ToInt64(song, 24),
    (int)BitConverter.ToInt64(song, 32), 16000000, out var error, fallback);
if (error != null) throw error;
if (!song.AsSpan().SequenceEqual(original)) throw new Exception("Changed chart");
Console.WriteLine(cues == null ? "skipped" : Convert.ToBase64String(cues));
