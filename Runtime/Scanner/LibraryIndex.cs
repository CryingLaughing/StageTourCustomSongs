using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace StageTourCustomSongs;

internal static partial class SongImporter
{
    private const string CacheFile = "Song Import Cache.json";
    private const string ChoicesFile = "Song Stem Choices.json";
    private const string IdenticalFile = "Identical Songs.json";
    private const int ChartReaderVersion = 11, DrumReaderVersion = 4, StemPolicy = 2;
    private static readonly string[] PackageNames = { "manifest.json", "chart.stsg", "audio.sources.json" };
    private static readonly string[] SourceNames = { "song.ini", "notes.chart", "notes.mid" };

    private static string PathKey(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)).ToLowerInvariant();

    private static bool Within(string path, string folder)
    {
        var relative = Path.GetRelativePath(folder, path);
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static string Sha256(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    // Clone Hero uses raw chart MD5 for duplicate detection only. Verify package ownership separately.
    private static string Md5(string path)
    {
        using var stream = SngPackage.Open(path);
        using var hash = MD5.Create();
        return Convert.ToHexString(hash.ComputeHash(stream)).ToLowerInvariant();
    }

    private static string RecordIdentifier(JsonObject record)
    {
        var id = record?["id"]?.ToString();
        return id != null && Regex.IsMatch(id, @"\Acustom_[a-z0-9][a-z0-9_]{0,55}\z") ? id : null;
    }

    private static bool IgnoredAudio(JsonObject record) =>
        record?["chart_warnings"] is JsonArray warnings && warnings.Any(item => item?.ToString() is string text &&
            (text.StartsWith("Ignored split drum audio:", StringComparison.Ordinal) ||
             text.StartsWith("Ignored unreadable optional ", StringComparison.Ordinal) ||
             text.StartsWith("Skipped unreadable ", StringComparison.Ordinal)));

    private static bool ScanError(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or FormatException
            or JsonException or InvalidOperationException or OverflowException or NotSupportedException or BackingChoiceException;

    private static bool Plain(FileSystemInfo item) => item.Exists && (item.Attributes & FileAttributes.ReparsePoint) == 0;

    private static bool SourceMissing(string origin)
    {
        try { File.GetAttributes(origin); }
        catch (Exception error) when (error is DirectoryNotFoundException or FileNotFoundException)
        {
            return Directory.Exists(Path.GetPathRoot(origin));
        }
        catch (Exception error) when (ScanError(error)) { }
        return false;
    }

    private sealed record Stamp(string Value, int Numbered, bool Multiple, bool BothCharts)
    {
        internal string WithBacking(string name) => name == null ? Value : Sha256(JsonContent(new[] { Value, name }));
    }

    private static Stamp DirectoryStamp(IEnumerable<FileInfo> files, bool markMidiPriority = true)
    {
        int numbered = 0, backings = 0;
        bool priority = false, text = false, midi = false;
        var roles = new HashSet<string>();
        var entries = new List<object[]>();
        foreach (var file in files.OrderBy(f => f.Name, StringComparer.Ordinal))
        {
            var name = file.Name.ToLowerInvariant();
            bool audio = BackingOrder.Contains(Path.GetExtension(name));
            if (!audio && !SourceNames.Contains(name)) continue;
            var info = (file.Attributes & FileAttributes.ReparsePoint) != 0 ? file.ResolveLinkTarget(true) as FileInfo : file;
            if (info == null || !info.Exists) continue;
            entries.Add(new object[] { file.Name, info.Length, checked((info.LastWriteTimeUtc.Ticks - DateTime.UnixEpoch.Ticks) * 100L) });
            if (!audio)
            {
                text |= name == "notes.chart";
                midi |= name == "notes.mid";
                continue;
            }
            var role = Path.GetFileNameWithoutExtension(name);
            if (role == "song") { backings++; continue; }
            var match = Regex.Match(role, @"^(vocals|drums)_?([0-9]+)\z");
            if (match.Success)
            {
                var number = match.Groups[2].Value.TrimStart('0');
                if (match.Groups[1].Value == "vocals")
                {
                    if (number is "1" or "2") priority = true;
                    else numbered++;
                    continue;
                }
                role = "drums_" + number;
            }
            else if (role is not ("guitar" or "bass" or "rhythm" or "keys" or "drums" or "vocals" or "crowd" or "count-in")) continue;
            priority |= !roles.Add(role);
        }
        // Preserve v5 quick stamps, including the marker for ambiguous multi-stem folders.
        var payload = JsonContent(entries);
        if (priority) payload = payload.Concat(Encoding.UTF8.GetBytes("stem-priority-1")).ToArray();
        // Recheck mixed-format folders once, without invalidating single-chart libraries.
        if (text && midi && markMidiPriority) payload = payload.Concat(Encoding.UTF8.GetBytes("midi-first-1")).ToArray();
        return new Stamp(Sha256(payload), numbered, backings > 1, text && midi);
    }

    private static Stamp PackageStamp(FileInfo file) =>
        new($"sng1:{file.Length}:{file.LastWriteTimeUtc.Ticks}", 0, false, false);

    private sealed record SourceFolder(string Path, string Key, Stamp Stamp);

    private static List<SourceFolder> DiscoverSources(string[] roots, string customRoot, Action<JsonObject> emit,
        Func<bool> cancelled, List<(string Path, string Error)> errors)
    {
        var discovered = new List<SourceFolder>();
        var visited = new HashSet<string>();
        foreach (var root in roots)
        {
            if (cancelled()) break;
            if (!Directory.Exists(root)) { errors.Add((root, $"Source folder is unavailable: {root}")); continue; }
            if (Within(root, customRoot)) { errors.Add((root, $"Choose a source folder outside the compiled CustomSongs cache: {root}")); continue; }
            var stack = new Stack<DirectoryInfo>();
            stack.Push(new DirectoryInfo(root));
            while (stack.Count > 0 && !cancelled())
            {
                var folder = stack.Pop();
                var key = PathKey(folder.FullName);
                if (!visited.Add(key) || key == PathKey(customRoot)) continue;
                try
                {
                    var entries = folder.GetFileSystemInfos();
                    foreach (var child in entries.OfType<DirectoryInfo>().Where(Plain).OrderByDescending(d => d.Name, StringComparer.Ordinal))
                        stack.Push(child);
                    var files = entries.OfType<FileInfo>().ToArray();
                    foreach (var package in files)
                    {
                        if (!package.Name.EndsWith(".sng", StringComparison.OrdinalIgnoreCase) || !Plain(package)) continue;
                        discovered.Add(new SourceFolder(package.FullName, PathKey(package.FullName), PackageStamp(package)));
                        if (discovered.Count % 128 == 0)
                            emit(new JsonObject { ["event"] = "discovery", ["found"] = discovered.Count });
                    }
                    if (!files.Any(f => f.Name.Equals("song.ini", StringComparison.OrdinalIgnoreCase)) ||
                        !files.Any(f => f.Name.ToLowerInvariant() is "notes.chart" or "notes.mid")) continue;
                    Stamp stamp = null;
                    try { stamp = DirectoryStamp(files); }
                    catch (Exception error) when (ScanError(error)) { } // Attribute the error to the song on retry.
                    discovered.Add(new SourceFolder(folder.FullName, key, stamp));
                    if (discovered.Count % 128 == 0)
                        emit(new JsonObject { ["event"] = "discovery", ["found"] = discovered.Count });
                }
                catch (Exception error) when (ScanError(error)) { errors.Add((folder.FullName, error.Message)); }
            }
        }
        return discovered;
    }

    private static Dictionary<string, JsonObject> ReadCache(string path, List<JsonObject> superseded)
    {
        var cache = new Dictionary<string, JsonObject>();
        if (!File.Exists(path)) return cache;
        var data = JsonNode.Parse(File.ReadAllBytes(path));
        if (data?["version"]?.GetValue<int>() is not (>= 1 and <= 5) || data["sources"] is not JsonObject records)
            throw new InvalidDataException("Unrecognised song index. Your existing imports have been left in place.");
        foreach (var (key, node) in records)
            if (node is JsonObject record) cache.Add(key, record);
        if (data["superseded"] is JsonArray pending)
            superseded.AddRange(pending.OfType<JsonObject>());
        return cache;
    }

    private static bool Cached(JsonObject record, string root, bool verify)
    {
        var id = RecordIdentifier(record);
        return id != null && Matches(record, Path.Combine(root, id), verify);
    }

    private static bool Owned(JsonObject record, string root) =>
        record?["managed"]?.GetValue<bool>() == true && Cached(record, root, true);

    private static bool Matches(JsonObject record, string directory, bool verify, bool partiallyRemoved = false)
    {
        if (record?["sizes"] is not JsonObject sizes) return false;
        var folder = new DirectoryInfo(directory);
        if (!Plain(folder)) return false;
        var entries = folder.GetFileSystemInfos();
        int expected = partiallyRemoved ? entries.Length : PackageNames.Length;
        if (verify && entries.Length != expected) return false;
        return entries.OfType<FileInfo>().Count(file => PackageNames.Contains(file.Name) && Plain(file) &&
            sizes[file.Name]?.GetValue<long>() == file.Length &&
            (!verify || record["hashes"]?[file.Name]?.ToString() == Sha256(File.ReadAllBytes(file.FullName)))) == expected;
    }

    private static bool IsStale(string key, string[] roots, List<(string Path, string Error)> errors, HashSet<string> found)
    {
        if (found.Contains(key) || !Path.IsPathFullyQualified(key)) return false;
        if (!roots.Any(root => Within(key, root))) return true;
        if (errors.Any(issue => Within(key, issue.Path))) return false;
        if (SourceMissing(key)) return true;
        try { return !new DirectoryInfo(key).EnumerateFileSystemInfos().Any(f => SourceNames.Contains(f.Name.ToLowerInvariant())); }
        catch (Exception error) when (ScanError(error)) { return false; }
    }

    // A move must have exactly one missing origin, one destination and a matching rebased fingerprint.
    private static Dictionary<string, string> FindMoves(Dictionary<string, JsonObject> stale, HashSet<string> owners,
        Dictionary<string, JsonObject> cache, Dictionary<string, string> choices, List<SourceFolder> sources,
        List<(string Path, string Error)> errors, Func<bool> cancelled)
    {
        var origins = new Dictionary<(string, string), List<string>>();
        var names = new HashSet<string>();
        foreach (var (key, record) in stale)
        {
            if (cancelled()) return new();
            if (!owners.Contains(RecordIdentifier(record)) || record["quick_stamp"]?.ToString() is not string stamp ||
                record["fingerprint"] == null || errors.Any(item => Within(key, item.Path)) || !SourceMissing(key)) continue;
            var backing = choices.GetValueOrDefault(key);
            names.Add(backing);
            if (!origins.TryGetValue((stamp, backing), out var matches)) origins[(stamp, backing)] = matches = new();
            matches.Add(key);
        }
        if (origins.Count == 0) return new();
        var moves = new Dictionary<string, string>();
        var counts = new Dictionary<string, int>();
        foreach (var source in sources)
        {
            if (cancelled()) return new();
            if (cache.ContainsKey(source.Key) || source.Stamp == null) continue;
            IEnumerable<string> variants = choices.TryGetValue(source.Key, out var chosen) ? new[] { chosen } : names;
            var candidates = variants.SelectMany(name => origins.TryGetValue((source.Stamp.WithBacking(name), name), out var hits)
                ? hits : Enumerable.Empty<string>()).ToArray();
            foreach (var path in candidates) counts[path] = counts.GetValueOrDefault(path) + 1;
            if (candidates.Length == 1) moves[source.Key] = candidates[0];
        }
        return moves.Where(move => counts[move.Value] == 1).ToDictionary(move => move.Key, move => move.Value);
    }

    private static void WriteAtomic(string path, object data)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(data);
        if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(payload)) return;
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(payload);
                stream.Flush(true);
            }
            File.Move(temporary, path, true);
        }
        finally { File.Delete(temporary); }
    }

    private static void WriteIdentical(string path, Dictionary<string, JsonObject> cache, string root, Func<bool> cancelled)
    {
        var groups = new List<List<object>>();
        var candidates = cache.Where(pair => pair.Value["chart_file"]?.ToString() is "notes.chart" or "notes.mid")
            .GroupBy(pair => pair.Value["chart_md5"]?.ToString());
        foreach (var group in candidates)
        {
            if (cancelled()) return;
            if (group.Key?.Length != 32 || group.Count() < 2) continue;
            var verified = new List<object>();
            var ids = new HashSet<string>();
            foreach (var (key, record) in group)
            {
                if (cancelled()) return;
                try
                {
                    var chart = Path.Combine(key, record["chart_file"].ToString());
                    if (!SngPackage.IsPackage(key) && (!Plain(new DirectoryInfo(key)) || !Plain(new FileInfo(chart)))) continue;
                    if (Md5(chart) != group.Key || !Owned(record, root)) continue;
                    var hashes = record["hashes"];
                    string id = RecordIdentifier(record);
                    if (!ids.Add(id)) { verified.Clear(); break; }
                    verified.Add(new
                    {
                        id,
                        manifest = hashes["manifest.json"].ToString(),
                        chart = hashes["chart.stsg"].ToString(),
                        audio = hashes["audio.sources.json"].ToString()
                    });
                }
                catch (Exception error) when (ScanError(error)) { } // Unverifiable copies remain visible.
            }
            if (verified.Count > 1) groups.Add(verified);
        }
        if (!cancelled()) WriteAtomic(path, new { version = 2, groups });
    }
}
