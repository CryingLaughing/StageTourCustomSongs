using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace StageTourCustomSongs;

internal sealed record SavedPlaylist(string Name, string[] Songs);

internal static class PlaylistStore
{
    private sealed record PlaylistFile(int Version, SavedPlaylist[] Playlists);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    internal static SavedPlaylist[] Read(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var content = JsonSerializer.Deserialize<PlaylistFile>(file, Json);
            if (content?.Version != 1 || content.Playlists is null || content.Playlists.Any(playlist => playlist is null
                    || string.IsNullOrWhiteSpace(playlist.Name) || playlist.Songs is null
                    || playlist.Songs.Any(string.IsNullOrWhiteSpace))
                || content.Playlists.Select(playlist => playlist.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != content.Playlists.Length)
                throw new InvalidDataException("The local playlist file has an unsupported format.");
            return content.Playlists;
        }
        catch (FileNotFoundException) { return Array.Empty<SavedPlaylist>(); }
        catch (DirectoryNotFoundException) { return Array.Empty<SavedPlaylist>(); }
    }

    // A menu can remain open while another instance edits the same file. Apply only
    // the requested change to the latest snapshot, preserving order and repetitions.
    internal static SavedPlaylist[] Edit(string path, SavedPlaylist original, SavedPlaylist replacement)
    {
        var key = SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToUpperInvariant()));
        using var writer = new Mutex(false, $"StageTourCustomSongs.Playlists.{Convert.ToHexString(key)}");
        try
        {
            if (!writer.WaitOne(100))
                throw new InvalidOperationException("Another copy is saving playlists. Try again in a moment.");
        }
        catch (AbandonedMutexException) { /* Read the last complete file below. */ }

        try
        {
            var lists = Read(path).ToList();
            var index = original == null ? -1 : lists.FindIndex(p => p.Name == original.Name);
            if (original != null && (index < 0 || !lists[index].Songs.SequenceEqual(original.Songs)))
                throw new InvalidOperationException("This playlist changed. Reopen it before editing.");
            if (replacement == null)
                lists.RemoveAt(index);
            else
            {
                var match = lists.FindIndex(p => string.Equals(p.Name, replacement.Name, StringComparison.OrdinalIgnoreCase));
                if (match >= 0 && match != index)
                    throw new InvalidOperationException("A playlist with that name already exists.");
                if (original == null) lists.Add(replacement);
                else lists[index] = replacement;
            }

            var next = lists.ToArray();
            Write(path, next);
            return next;
        }
        finally { writer.ReleaseMutex(); }
    }

    private static void Write(string path, SavedPlaylist[] next)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, new PlaylistFile(1, next), Json);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
