using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace StageTourCustomSongs;

// This worker only consumes the scanner's existing index and small source tags.
// No Unity objects, chart conversions or song-folder writes are involved.
internal static class LibraryMetadata
{
    internal const string Other = "Other / Custom";
    internal sealed record Chart(string Game, bool Dlc, string[] Folder, string Override, int? Track, string Title,
        int? AlbumTrack, string Album, string Artist);

    private const int Version = 1;
    private sealed record Row(string Source, string Root, string Stamp, long IniTicks, long IniLength, Chart Chart);
    private sealed record Cache(int Version, Dictionary<string, Row> Rows);
    private static readonly StringComparer IgnoreCase = StringComparer.OrdinalIgnoreCase;
    private static readonly Dictionary<string, string> Names = new(IgnoreCase)
    {
        ["gh1"] = "Guitar Hero", ["gh2"] = "Guitar Hero II", ["gh3"] = "Guitar Hero III",
        ["gh5"] = "Guitar Hero 5", ["ghwt"] = "Guitar Hero World Tour",
        ["ghwor"] = "Guitar Hero Warriors of Rock", ["ghsh"] = "Guitar Hero - Smash Hits",
        ["ghot"] = "Guitar Hero On Tour", ["ghotd"] = "Guitar Hero On Tour - Decades",
        ["gh80s"] = "Guitar Hero Encore Rocks the 80s", ["gha"] = "Guitar Hero Aerosmith",
        ["ghm"] = "Guitar Hero Metallica", ["bh"] = "Band Hero", ["rb1"] = "Rock Band 1",
        ["rb2"] = "Rock Band 2", ["rb3"] = "Rock Band 3", ["rb4"] = "Rock Band 4",
        ["tbrb"] = "The Beatles Rock Band", ["gdrb"] = "Green Day Rock Band", ["lrb"] = "Lego Rock Band",
        ["rbacdc"] = "Rock Band ACDC Live Track Pack", ["rbb"] = "Rock Band Blitz", ["rbn"] = "Rock Band Network"
    };
    private static readonly HashSet<string> DlcIcons = new(IgnoreCase)
    {
        "gh2dlc", "gh3dlc", "gh5dlc", "ghwtdlc", "ghwordlc", "rb1dlc",
        "rb2dlc", "rb3dlc", "rb4dlc", "tbrbdlc", "bhdlc"
    };

    private static (string Game, bool Dlc) Identify(string icon, string[] folders)
    {
        if (icon.Length > 0 && icon != "0")
        {
            if (DlcIcons.Contains(icon)) return (Names[icon[..^3]], true);
            // An unrecognised, explicit icon belongs to its own source.
            return (Names.GetValueOrDefault(icon, Other), false);
        }
        if (folders.Length > 0)
        {
            var parent = folders[^1];
            foreach (var game in Names.Values)
            {
                if (IgnoreCase.Equals(parent, game) || IgnoreCase.Equals(parent, game + " (Alternate)")) return (game, false);
                if (IgnoreCase.Equals(parent, game + " DLC")) return (game, true);
            }
        }
        return (Other, false);
    }

    private static string Clean(string text) =>
        Regex.Replace(text, "<[^>]+>", "").Normalize(NormalizationForm.FormKC).Trim();

    private static int? Number(string value) => value.Length <= 6
        && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int n)
        && n is > 0 and < 16000 ? n : null;

    private static Chart Parse(string[] folder, string ini)
    {
        var tags = new Dictionary<string, string>(IgnoreCase);
        using var reader = new StringReader(ini);
        while (reader.ReadLine() is string line)
        {
            var split = line.IndexOf('=');
            if (split <= 0) continue;
            var key = line[..split].Trim().ToLowerInvariant();
            if (key is "icon" or "playlist" or "playlist_track" or "name" or "album_track" or "track" or "album" or "artist")
                tags[key] = Clean(line[(split + 1)..].Trim().Trim('"'));
        }
        string Tag(string name) => tags.GetValueOrDefault(name, "");
        var (game, dlc) = Identify(Tag("icon"), folder);
        return new(game, dlc, folder, Tag("playlist").Replace('_', ' '), Number(Tag("playlist_track")),
            Tag("name"), Number(Tag("album_track")) ?? Number(Tag("track")), Tag("album"), Tag("artist"));
    }

    private static bool Recoverable(Exception e) => e is IOException or InvalidDataException or JsonException
        or ArgumentException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException;

    // Scanner keys are case-folded. Resolve the display name of each ancestor
    // at most once per parent directory, without scanning for more charts.
    private static string[] FolderNames(string root, string source,
        Dictionary<string, Dictionary<string, string>> children)
    {
        var relative = Path.GetRelativePath(root, source);
        if (relative == ".") return Array.Empty<string>();
        var parts = relative.Split(Path.DirectorySeparatorChar);
        var parent = root;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            if (!children.TryGetValue(parent, out var names))
            {
                children[parent] = names = new(IgnoreCase);
                try
                {
                    foreach (var child in Directory.EnumerateDirectories(parent))
                    {
                        var name = Path.GetFileName(child);
                        names[name] = name;
                    }
                }
                catch (Exception e) when (Recoverable(e)) { }
            }
            var original = names.GetValueOrDefault(parts[i], parts[i]);
            parent = Path.Combine(parent, original);
            parts[i] = Clean(original);
        }
        return parts[..^1];
    }

    private static bool Under(string root, string source)
    {
        string relative = Path.GetRelativePath(root, source);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static Dictionary<string, Row> LoadCache(string file)
    {
        try
        {
            using var input = File.OpenRead(file);
            if (input.Length <= 64 * 1024 * 1024 &&
                JsonSerializer.Deserialize<Cache>(input) is { Version: Version, Rows: { } rows }) return rows;
        }
        catch (Exception e) when (Recoverable(e)) { }
        return new();
    }

    private static void SaveCache(string file, Dictionary<string, Row> rows)
    {
        string temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(output, new Cache(Version, rows));
            File.Move(temp, file, true);
        }
        catch (Exception e) when (Recoverable(e))
        {
            // A read-only profile can still use the in-memory index.
            try { File.Delete(temp); } catch (Exception clean) when (Recoverable(clean)) { }
        }
    }

    private static bool Valid(Row row) =>
        row?.Chart is { Game: { Length: > 0 }, Folder: { } parts, Override: not null,
            Title: not null, Album: not null, Artist: not null } && Array.TrueForAll(parts, p => p != null);

    private static string[] ReadRoots(string path)
    {
        var roots = new HashSet<string>(IgnoreCase);
        using var file = File.OpenRead(path);
        using var doc = JsonDocument.Parse(file);
        foreach (var root in doc.RootElement.EnumerateArray())
        {
            try
            {
                if (root.GetString() is string p && Path.IsPathFullyQualified(p))
                    roots.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)));
            }
            catch (Exception e) when (Recoverable(e)) { }
        }
        return roots.OrderByDescending(p => p.Length).ToArray();
    }

    private static JsonDocument ReadIndex(string path)
    {
        // Release the scanner's file before doing any source-drive IO.
        using var file = File.OpenRead(path);
        return JsonDocument.Parse(file);
    }

    private static Row Refresh(Row row)
    {
        try
        {
            var ini = new FileInfo(Path.Combine(row.Source, "song.ini"));
            if (ini.Exists && ini.Length <= 1024 * 1024 &&
                (row.IniTicks != ini.LastWriteTimeUtc.Ticks || row.IniLength != ini.Length))
            {
                var text = SongImporter.ReadLegacyText(ini.FullName);
                return row with { IniTicks = ini.LastWriteTimeUtc.Ticks, IniLength = ini.Length,
                    Chart = Parse(row.Chart.Folder, text) };
            }
        }
        catch (Exception e) when (Recoverable(e)) { }
        return row;
    }

    internal static Dictionary<string, Chart> Read(string dataRoot)
    {
        var charts = new Dictionary<string, Chart>(StringComparer.Ordinal);
        try
        {
            var roots = ReadRoots(Path.Combine(dataRoot, "Song Folders.json"));
            if (roots.Length == 0) return charts;
            using var index = ReadIndex(Path.Combine(dataRoot, "Song Import Cache.json"));
            if (!index.RootElement.TryGetProperty("sources", out var sources) || sources.ValueKind != JsonValueKind.Object)
                return charts;
            var cacheFile = Path.Combine(dataRoot, "Quickplay Library Cache.json");
            var cached = LoadCache(cacheFile);
            var children = new Dictionary<string, Dictionary<string, string>>(IgnoreCase);
            var items = new List<(string Id, Row Row)>();
            foreach (var property in sources.EnumerateObject())
            {
                try
                {
                    var entry = property.Value;
                    if (!entry.TryGetProperty("id", out var key) || key.GetString() is not { Length: > 0 } id
                        || !Path.IsPathFullyQualified(property.Name)) continue;
                    var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(property.Name));
                    var root = Array.Find(roots, r => Under(r, source));
                    if (root == null) continue;
                    var stamp = entry.TryGetProperty("quick_stamp", out var token) ? token.ToString() : "";
                    var row = cached.GetValueOrDefault(id);
                    if (!Valid(row) || !IgnoreCase.Equals(row.Root, root) || !IgnoreCase.Equals(row.Source, source)
                        || row.Stamp != stamp)
                    {
                        var folder = FolderNames(root, source, children);
                        row = new(source, root, stamp, -1, -1, Parse(folder, ""));
                    }
                    items.Add((id, row));
                }
                catch (Exception e) when (Recoverable(e)) { }
            }

            // Bound outstanding source reads even on machines with many cores.
            // The main thread is free to browse and play throughout the upgrade.
            var rows = new Row[items.Count];
            Parallel.For(0, items.Count, new ParallelOptions { MaxDegreeOfParallelism = 3 },
                i => rows[i] = Refresh(items[i].Row));
            var updated = new Dictionary<string, Row>();
            bool dirty = false;
            for (int i = 0; i < items.Count; i++)
            {
                var id = items[i].Id;
                var row = rows[i];
                charts[id] = row.Chart;
                if (row.IniLength < 0) continue; // Never persist a missing source as an empty song.
                updated[id] = row;
                dirty |= !ReferenceEquals(row, cached.GetValueOrDefault(id));
            }
            if (dirty || updated.Count != cached.Count) SaveCache(cacheFile, updated);
        }
        catch (Exception e) when (Recoverable(e)) { }
        return charts;
    }
}
