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

    private const int Version = 2;
    private sealed record Row(string Source, string Root, string Stamp, long IniTicks, long IniLength, Chart Chart);
    private sealed record Cache(int Version, Dictionary<string, Row> Rows);
    private static readonly StringComparer IgnoreCase = StringComparer.OrdinalIgnoreCase;
    private static readonly Dictionary<string, (string Game, bool Dlc)> Icons = new(IgnoreCase);
    private static readonly Dictionary<string, (string Game, bool Dlc)> Folders = new(IgnoreCase);

    static LibraryMetadata()
    {
        // Match whole tags. Some DLC aliases have no "dlc" suffix.
        void Add(string game, string icons, string dlc = null, string alternateFolder = null)
        {
            foreach (var icon in icons.Split(',')) Icons.Add(icon, (game, false));
            if (dlc != null)
                foreach (var icon in dlc.Split(',')) Icons.Add(icon, (game, true));

            void AddFolder(string name)
            {
                Folders.Add(name, (game, false));
                Folders.Add(name + " (Alternate)", (game, false));
                Folders.Add(name + " DLC", (game, true));
            }
            AddFolder(game);
            if (alternateFolder != null) AddFolder(alternateFolder);
        }

        Add("Guitar Hero", "gh1,gh");
        Add("Guitar Hero II", "gh2", "gh2dlc");
        Add("Guitar Hero III", "gh3", "gh3dlc", "Guitar Hero III - Legends of Rock");
        Add("Guitar Hero 5", "gh5", "gh5dlc");
        Add("Guitar Hero World Tour", "ghwt", "ghwtdlc");
        Add("Guitar Hero Warriors of Rock", "ghwor", "ghwordlc", "Guitar Hero - Warriors of Rock");
        Add("Guitar Hero - Smash Hits", "ghsh", alternateFolder: "Guitar Hero Smash Hits");
        Add("Guitar Hero On Tour", "ghot");
        Add("Guitar Hero On Tour - Decades", "ghotd");
        Add("Guitar Hero On Tour - Modern Hits", "ghotmh");
        Add("Guitar Hero Encore Rocks the 80s", "gh80s");
        Add("Guitar Hero Aerosmith", "gha", alternateFolder: "Guitar Hero - Aerosmith");
        Add("Guitar Hero Metallica", "ghm", "ghmdlc", "Guitar Hero - Metallica");
        Add("Guitar Hero Van Halen", "ghvh", alternateFolder: "Guitar Hero - Van Halen");
        Add("Guitar Hero Live", "ghl");
        Add("Guitar Hero TV", "ghtv");
        Add("Guitar Hero 6 Prototype", "gh6");
        Add("Guitar Hero 6 Prototype - Music Test", "gh6mt");
        Add("Guitar Hero Deluxe", "ghdx,gh1dx");
        Add("Guitar Hero Encore Deluxe", "gh80sdx");
        Add("Guitar Hero II Deluxe", "gh2dx", "gh2dxdlc");
        Add("Guitar Hero II Deluxe Customs", "gh2dxcustoms");
        Add("Band Hero", "bh,bandhero", "bhdlc");
        Add("Band Hero 2", "bh2,bandhero2");
        Add("Band Hero DS", "bhds");
        Add("DJ Hero", "djh,djhero", "djhdlc,djherodlc");
        Add("DJ Hero 2", "djh2,djhero2", "djh2dlc,djhero2dlc");

        Add("Rock Band 1", "rb1", "rb1dlc,rb1_dlc");
        Add("Rock Band 2", "rb2,rb2_real", "rb2dlc,rb2_dlc");
        Add("Rock Band 3", "rb3", "rb3dlc,rb3_dlc");
        Add("Rock Band 4", "rb4", "rb4dlc,rb4_dlc");
        Add("Rock Band Rivals", "rbr,rb4_rivals");
        Add("Rock Band VR", "rbvr");
        Add("The Beatles Rock Band", "tbrb,beatles", "tbrbdlc,beatles_dlc");
        Add("The Beatles Rock Band Custom DLC Project", "tbrbcdlc");
        Add("Green Day Rock Band", "gdrb,greenday", "gdrbdlc,gdrb_plus,gdrbp");
        Add("Lego Rock Band", "lrb,lego", "lrbdlc");
        Add("Pearl Jam Rock Band", "pearljam");
        Add("Rock Band ACDC Live Track Pack", "rbacdc,rbtp_acdc");
        Add("Rock Band Blitz", "rbb,blitz,rb_blitz");
        Add("Rock Band Country Track Pack", "rbtp_country_1");
        Add("Rock Band Country Track Pack 2", "rbtp_country_2");
        Add("Rock Band Metal Track Pack", "rbtp_metal");
        Add("Rock Band Track Pack Vol. 1", "rbtp_vol_1");
        Add("Rock Band Track Pack Vol. 2", "rbtp_vol_2");
        Add("Rock Band Track Pack - Classic Rock", "rbtp_classic_rock");
        Add("Rock Band Network", "rbn");
        Add("Rock Band Network 1.0", "ugc,rbn1,ugc1");
        Add("Rock Band Network 2.0", "rbn2,ugc2,ugc_plus");
        Add("Lost Rock Band Network", "rbn_lost,ugc_lost");
        Add("Lost Rock Band Network 1.0", "rbn1_lost,ugc1_lost");
        Add("Lost Rock Band Network 2.0", "rbn2_lost,ugc2_lost");

        Add("Clone Hero", "ch");
        Add("Encore", "encore");
        Add("Fret Smasher", "fretsmasher,fret smasher");
        Add("Frets on Fire", "fof");
        Add("Frets on Fire X", "fofix");
        Add("GITADORA", "gd");
        Add("Guitar Praise", "praise", "praisedlc");
        Add("Guitar Praise - Expansion Pack 1", "praiseexpansion");
        Add("Guitar Praise - Stryper", "stryper");
        Add("GuitarFreaks", "gf1");
        Add("GuitarFreaks 2ndMIX & DrumMania", "gf2dm1");
        Add("JAMband", "jamband", "jambanddlc");
        Add("Phase Shift", "phaseshift");
        Add("PopStar Guitar", "popstarguitar");
        Add("Power Gig - Rise of the SixString", "pg", "pgdlc", "Power Gig Rise of the SixString");
        Add("Rock Revolution", "rr", "rrdlc");
        Add("Santa Rockstar", "santa,santarockstar,santarockstarhd");
        Add("SingStar Guitar", "singstarguitar");
        Add("YARG", "yarg", "yargdlc");
        Add("YARN", "yarn");
        Icons.Add("eof", ("Editor on Fire", false));
    }

    private static (string Game, bool Dlc) Identify(string icon, string[] folders)
    {
        if (icon.Length > 0 && icon != "0")
            return Icons.GetValueOrDefault(icon, (Other, false));
        return folders.Length > 0 ? Folders.GetValueOrDefault(folders[^1], (Other, false)) : (Other, false);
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

    private static Dictionary<string, Row> LoadCache(string file, out bool dirty)
    {
        dirty = false;
        try
        {
            using var input = File.OpenRead(file);
            if (input.Length <= 64 * 1024 * 1024 &&
                JsonSerializer.Deserialize<Cache>(input) is { Rows: { } rows } cache)
            {
                if (cache.Version == Version) return rows;
                if (cache.Version == 1)
                {
                    dirty = true;
                    // Only previously unknown sources can gain a match. Keep their
                    // metadata and retry on a later launch if the drive is offline.
                    foreach (var (id, row) in rows)
                        if (row?.Chart?.Game == Other) rows[id] = row with { IniTicks = -1 };
                    return rows;
                }
            }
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
            var path = Path.Combine(row.Source, "song.ini");
            bool packed = row.Source.EndsWith(".sng", StringComparison.OrdinalIgnoreCase) && File.Exists(row.Source);
            var ini = new FileInfo(packed ? row.Source : path);
            if (ini.Exists && (packed || ini.Length <= 1024 * 1024) &&
                (row.IniTicks != ini.LastWriteTimeUtc.Ticks || row.IniLength != ini.Length))
            {
                var text = SongImporter.ReadLegacyText(path);
                return row with { IniTicks = ini.LastWriteTimeUtc.Ticks, IniLength = ini.Length,
                    Chart = Parse(row.Chart.Folder, text) };
            }
        }
        catch (Exception e) when (Recoverable(e)) { }
        return row;
    }

    internal static Dictionary<string, Chart> Read(string dataRoot,
        Action<string, string, JsonElement> onSource = null, Action indexReady = null)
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
            var cached = LoadCache(cacheFile, out bool dirty);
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
                    onSource?.Invoke(id, source, entry);
                }
                catch (Exception e) when (Recoverable(e)) { }
            }

            indexReady?.Invoke();
            // Bound outstanding source reads even on machines with many cores.
            // The main thread is free to browse and play throughout the upgrade.
            var rows = new Row[items.Count];
            Parallel.For(0, items.Count, new ParallelOptions { MaxDegreeOfParallelism = 3 },
                i => rows[i] = Refresh(items[i].Row));
            var updated = new Dictionary<string, Row>();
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
