using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace StageTourCustomSongs;

// Reuse the library worker's index walk. Only a selected song can start
// reading lyrics and venue directions. A new scan replaces the entire source snapshot.
internal static class LyricPlayback
{
    private sealed record Source(string Folder, string File, string Checksum, string PackageHash);
    private static Dictionary<string, Source> sources = new();

    internal static Dictionary<string, LibraryMetadata.Chart> ReadLibrary(string root)
    {
        var next = new Dictionary<string, Source>(StringComparer.Ordinal);
        Volatile.Write(ref sources, new Dictionary<string, Source>());
        return LibraryMetadata.Read(root, (id, folder, entry) =>
        {
            if (entry.TryGetProperty("chart_file", out var file) && file.GetString() is "notes.chart" or "notes.mid"
                && entry.TryGetProperty("chart_md5", out var md5) && md5.GetString() is { Length: 32 } checksum
                && entry.TryGetProperty("hashes", out var hashes) && hashes.ValueKind == JsonValueKind.Object
                && hashes.TryGetProperty("chart.stsg", out var hash) && hash.GetString() is { Length: 64 } packageHash)
                next[id] = new Source(folder, file.GetString(), checksum, packageHash);
        }, () => Volatile.Write(ref sources, next));
    }

    internal sealed record Track(string PackageHash, byte[] Cues, List<PerformanceReader.Note> Activity,
        PerformanceDirections Stage);

    private static readonly object Gate = new();
    private static (Source Source, int Length, bool Lyrics, bool Stage, Task<Track> Task) last;

    internal static Task<Track> Prepare(string id, int lengthMs, bool lyrics = true, bool stage = true)
    {
        if (!Volatile.Read(ref sources).TryGetValue(id, out var source)) return null;
        stage &= source.File == "notes.mid";
        if (!lyrics && !stage) return null;
        lock (Gate)
        {
            // A second bind and immediate retries can reuse the same selection.
            if (ReferenceEquals(last.Source, source) && last.Length == lengthMs &&
                last.Lyrics == lyrics && last.Stage == stage &&
                (last.Task.IsCompletedSuccessfully && last.Task.Result != null || !last.Task.IsCompleted))
                return last.Task;
            last = (source, lengthMs, lyrics, stage, Read(source, lengthMs, lyrics, stage));
            return last.Task;
        }
    }

    private static Task<Track> Read(Source source, int lengthMs, bool lyrics, bool stage)
    {
        return Task.Run(() =>
        {
            try
            {
                // The manifest rounds the duration to ms. Stay inside the compiled track.
                var cues = SongImporter.PlaybackSource(source.Folder, source.File, source.Checksum,
                    (lengthMs - 1L) * 1000, lyrics, stage, out var activity, out var directions);
                return cues == null && directions == null ? null : new Track(source.PackageHash, cues, activity, directions);
            }
            catch (Exception) { return null; } // Missing or unreadable sources must not block an imported song.
        });
    }

    internal static Track MatchingTrack(Task<Track> task, byte[] original, bool background)
    {
        if (task == null) return null;
        // Never wait on a frame or hold up loading for a disconnected drive.
        if (!task.IsCompletedSuccessfully && (!background || !task.Wait(250))) return null;
        return task.Result is { } track &&
            Convert.ToHexString(SHA256.HashData(original)).Equals(track.PackageHash, StringComparison.OrdinalIgnoreCase)
            ? track : null;
    }
}
