using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using RebirthCommon.Info;
using StageTourCustomSongs;

// Keep successive playback requests in one process to exercise the real cache.
internal static class BackingMatchProbe
{
    private record Request(Dictionary<SongStem, string[]> Sources, int CancelAt);

    private static void Main(string[] args)
    {
        if (args.Length != 0) OpusAudio.Configure(args[0]);
        while (Console.ReadLine() is string line)
        {
            var request = JsonSerializer.Deserialize<Request>(line);
            string path = request.Sources[SongStem.BackingTrack][0];
            using var decoder = OpusAudio.TryOpenMp3(path);
            int checks = 0;
            try
            {
                bool match = BackingMatch.Check(request.Sources, decoder, () => ++checks == request.CancelAt);
                if (decoder != null && !decoder.Seek(0)) throw new InvalidDataException("Could not rewind MP3.");
                Console.WriteLine(JsonSerializer.Serialize(new { match, checks }));
            }
            catch (OperationCanceledException) { Console.WriteLine("null"); }
        }
    }
}

namespace RebirthCommon.Info
{
    enum SongStem { BackingTrack, Guitar, Bass, Rhythm, Keys, Drums, Vocals, CountIn }
}

namespace StageTourCustomSongs
{
    internal static class PreviewAudioSource
    {
        internal static bool IsMp3(string path) =>
            string.Equals(Path.GetExtension(path), ".mp3", StringComparison.OrdinalIgnoreCase);
    }
}
