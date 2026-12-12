// Run the same generator as playback against scanner output, without game assemblies.
using System;
using System.Buffers.Binary;
using StageTourCustomSongs;

int maxBytes = int.Parse(args[0]);
while (Console.ReadLine() is string line)
{
    var song = Convert.FromBase64String(line);
    var original = (byte[])song.Clone();
    int start = checked((int)BinaryPrimitives.ReadInt64LittleEndian(song.AsSpan(24)));
    int length = checked((int)BinaryPrimitives.ReadInt64LittleEndian(song.AsSpan(32)));
    var cues = VocalMouthCues.GenerateForPlayback(song, start, length, maxBytes, out var error);
    if (!song.AsSpan().SequenceEqual(original))
        throw new InvalidOperationException("Playback modified the imported chart.");
    if (error != null && cues != null)
        throw new InvalidOperationException("Failed generation returned partial cues.");
    Console.WriteLine(error != null ? "rejected" : cues == null ? "skipped" : Convert.ToBase64String(cues));
}
