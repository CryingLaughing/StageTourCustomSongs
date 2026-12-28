using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;

namespace StageTourCustomSongs;

// Keep the two small JSON files together for sequential reads on a cold disk.
// The package directory is authoritative. Always enumerate it, stat both files
// and load the actual chart separately, even when every entry is cached.
internal sealed class SongMetadataIndex
{
    internal const int MinimumSongs = 128;
    private const int Version = 1;
    private const int MaxRowBytes = 3 * 1024 * 1024;
    private const int MaxBytes = 96 * 1024 * 1024;
    private readonly string path;
    private readonly Dictionary<string, Entry> previous = new(StringComparer.Ordinal);
    private readonly Action<string> warning;

    internal sealed record AudioTiming(long[] Stamps, int LengthMs);

    internal sealed record Entry(string Id, long ManifestTime, long AudioTime, byte[] Manifest, byte[] Audio,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        AudioTiming Timing = null)
    {
        internal Dictionary<string, byte[]> Files() => new()
        {
            ["manifest.json"] = Manifest,
            ["audio.sources.json"] = Audio
        };
    }

    internal SongMetadataIndex(string root, Action<string> warning)
    {
        path = Path.Combine(root, "Song Metadata Cache.gz");
        this.warning = warning;
        if (!File.Exists(path)) return;
        try
        {
            using var file = File.OpenRead(path);
            using var compressed = new GZipStream(file, CompressionMode.Decompress);
            using var reader = new BinaryReader(compressed);
            if (reader.ReadInt32() != Version) return;
            int remaining = MaxBytes;
            while (true)
            {
                int size = reader.ReadInt32();
                if (size == 0) break;
                if (size is < 1 or > MaxRowBytes || size > remaining)
                    throw new InvalidDataException("Invalid metadata size.");
                remaining -= size;
                var entry = JsonSerializer.Deserialize<Entry>(reader.ReadBytes(size));
                if (entry?.Id is not { Length: > 0 and <= 64 } || entry.Manifest is not { Length: > 0 }
                    || entry.Audio is not { Length: > 0 })
                    throw new InvalidDataException("Incomplete song metadata.");
                previous[entry.Id] = entry;
            }
            // Read through the trailer so a failed integrity check discards the cache.
            if (compressed.ReadByte() != -1) throw new InvalidDataException("Unexpected metadata.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            previous.Clear();
            warning($"Could not restore song metadata. Reading the package folders instead. {error.Message}");
        }
    }

    internal Entry Read(string folder, string id, Func<string, byte[]> read)
    {
        var audio = new FileInfo(Path.Combine(folder, "audio.sources.json"));
        if (!audio.Exists) return null; // Standalone packages can contain their own audio.
        var manifest = new FileInfo(Path.Combine(folder, "manifest.json"));
        var manifestTime = manifest.LastWriteTimeUtc.Ticks;
        var audioTime = audio.LastWriteTimeUtc.Ticks;
        if (previous.TryGetValue(id, out var cached)
            && cached.ManifestTime == manifestTime && cached.AudioTime == audioTime
            && cached.Manifest.Length == manifest.Length && cached.Audio.Length == audio.Length)
            return cached;

        return new Entry(id, manifestTime, audioTime, read(manifest.FullName), read(audio.FullName));
    }

    internal void Save(Entry[] rows)
    {
        if (previous.Count == rows.Count(row => row != null)
            && rows.All(row => row == null || previous.TryGetValue(row.Id, out var match) && ReferenceEquals(row, match)))
            return;

        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var compressed = new GZipStream(file, CompressionLevel.Fastest))
            using (var writer = new BinaryWriter(compressed))
            {
                writer.Write(Version);
                int remaining = MaxBytes;
                foreach (var row in rows)
                {
                    if (row == null) continue;
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(row);
                    if (bytes.Length > MaxRowBytes || bytes.Length > remaining) continue;
                    remaining -= bytes.Length;
                    writer.Write(bytes.Length);
                    writer.Write(bytes);
                }
                writer.Write(0);
            }
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            warning($"Could not save song metadata. The imported songs are still available. {error.Message}");
        }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
