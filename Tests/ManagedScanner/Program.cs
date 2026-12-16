using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using StageTourCustomSongs;

// A test-only host for the same importer compiled into CustomSongs.dll.
// verify_incremental.py drives scan/retry against disposable fixture directories.
// compare reads an existing index and compiles the original songs entirely in memory.
internal static class Program
{
    private static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        string Option(string key)
        {
            int i = Array.IndexOf(args, key);
            return i < 0 ? null : args[i + 1];
        }

        string game = Option("--game"), data = Option("--data");
        if (args.Length == 0 || game == null || data == null)
            throw new ArgumentException("Expected scan, retry <folder> or compare [--sample N] [--id ID] with --game PATH and --data PATH");
        if (args[0] == "compare")
            return Compare(game, data, int.Parse(Option("--sample") ?? "0"), Option("--id"));
        if (args[0] != "scan" && args[0] != "retry")
            throw new ArgumentException("Unknown command");

        string cancel = Option("--cancel-file");
        JsonObject final = null;
        SongImporter.Scan(game, data, packet =>
        {
            Console.WriteLine(packet.ToJsonString());
            if (packet["event"]?.ToString() == "complete")
                final = packet;
        }, () => File.Exists(cancel), args[0] == "retry" ? args[1] : null, Option("--backing"));

        if (final == null)
            throw new InvalidOperationException("The scanner did not report completion.");
        return final["cancelled"].GetValue<bool>() ? 2 : final["failed"].ToString() == "0" ? 0 : 1;
    }

    private static int Compare(string game, string data, int sample, string identifier)
    {
        var timer = Stopwatch.StartNew();
        var cache = JsonNode.Parse(File.ReadAllBytes(Path.Combine(data, "Song Import Cache.json")));
        string choiceFile = Path.Combine(data, "Song Stem Choices.json");
        var choices = File.Exists(choiceFile) ? JsonNode.Parse(File.ReadAllBytes(choiceFile)) : null;
        var entries = cache["sources"].AsObject()
            .Where(pair => identifier == null || pair.Value["id"].ToString() == identifier)
            .Select(pair => (Key: pair.Key, Record: pair.Value.AsObject(), Backing: choices?[pair.Key]?.ToString()))
            .ToArray();
        if (entries.Length == 0 || sample < 0)
            throw new ArgumentException("No matching songs or invalid sample size.");
        if (sample > 0 && sample < entries.Length)
            entries = Enumerable.Range(0, sample).Select(i => entries[(int)((long)i * entries.Length / sample)]).ToArray();

        int failed = 0, mismatches = 0, midi = 0, charts = 0;
        Parallel.ForEach(entries, new ParallelOptions { MaxDegreeOfParallelism = 4 }, entry =>
        {
            string id = entry.Record["id"].ToString();
            try
            {
                if (!id.StartsWith("custom_", StringComparison.Ordinal) || Path.GetFileName(id) != id)
                    throw new InvalidDataException("Invalid package ID");
                string target = Path.Combine(data, "CustomSongs", id);
                byte[] map = File.ReadAllBytes(Path.Combine(target, "audio.sources.json"));
                // Keys in the index are case-folded. Preserve path casing for audio hashes.
                var first = JsonNode.Parse(map).AsObject().First().Value;
                string source = Path.GetDirectoryName((first is JsonArray split ? split[0] : first).GetValue<string>());
                if (!string.Equals(source, entry.Key, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Audio folder does not match the indexed source.");

                var prepared = SongImporter.PrepareImport(source, entry.Backing, entry.Record, game, reuse: false);
                if (prepared.ChartName == "notes.mid")
                    Interlocked.Increment(ref midi);
                else
                    Interlocked.Increment(ref charts);
                var differences = new List<string>();
                if (prepared.Package.Id != id)
                    differences.Add("ID");
                if (prepared.ChartName != entry.Record["chart_file"]?.ToString() ||
                    prepared.Checksum != entry.Record["chart_md5"]?.ToString())
                    differences.Add("source chart");
                if (prepared.Fingerprint != entry.Record["fingerprint"]?.ToString())
                    differences.Add("source fingerprint");
                var files = prepared.Package.Files;
                if (!map.AsSpan().SequenceEqual(files["audio.sources.json"]))
                    differences.Add("audio selections");
                byte[] chart = File.ReadAllBytes(Path.Combine(target, "chart.stsg"));
                if (!chart.AsSpan().SequenceEqual(files["chart.stsg"]))
                    differences.Add("STSG " + ChangedTracks(chart, files["chart.stsg"]));

                // Earlier scans may retain old score revision keys outside the Songs object.
                var previous = JsonNode.Parse(File.ReadAllBytes(Path.Combine(target, "manifest.json")));
                var current = JsonNode.Parse(files["manifest.json"]);
                var oldSong = previous["Songs"][id];
                var newSong = current["Songs"][prepared.Package.Id];
                foreach (string group in new[] { "Song", "Chart", "Difficulty" })
                {
                    var oldFields = oldSong[group].AsObject();
                    var newFields = newSong[group].AsObject();
                    foreach (string field in oldFields.Concat(newFields).Select(p => p.Key).Distinct())
                        if (oldFields[field]?.ToJsonString() != newFields[field]?.ToJsonString())
                            differences.Add($"{group}.{field}");
                }
                foreach (string field in new[] { "GameplayEndMs", "PowerByDifficulty" })
                    if (previous[field]?.ToJsonString() != current[field]?.ToJsonString())
                        differences.Add(field);

                if (differences.Count > 0)
                {
                    Interlocked.Increment(ref mismatches);
                    Console.WriteLine($"{id} ({prepared.ChartName}) differs in {string.Join(", ", differences)}");
                }
            }
            catch (Exception error)
            {
                Interlocked.Increment(ref failed);
                Console.WriteLine($"{id} failed: {error.Message}");
            }
        });
        Console.WriteLine($"{entries.Length} checked in {timer.Elapsed.TotalSeconds:F2}s, {charts} charts, {midi} MIDI, {mismatches} differing, {failed} failed");
        return mismatches == 0 && failed == 0 ? 0 : 1;
    }

    private static string ChangedTracks(byte[] previous, byte[] current)
    {
        const int header = 56 + 20;
        string[] names = { "sync", "beats", "sections", "track3", "lead", "groove", "drums", "vocals", "track8", "track9" };
        int left = header, right = header;
        var changes = new List<string>();
        if (!previous.AsSpan(56, 20).SequenceEqual(current.AsSpan(56, 20)))
            changes.Add("chart header");
        foreach (string name in names)
        {
            int oldSize = BitConverter.ToInt32(previous, left + 4) + 8;
            int newSize = BitConverter.ToInt32(current, right + 4) + 8;
            if (!previous.AsSpan(left, oldSize).SequenceEqual(current.AsSpan(right, newSize)))
            {
                int offset = 8;
                while (offset < Math.Min(oldSize, newSize) && previous[left + offset] == current[right + offset])
                    ++offset;
                changes.Add($"{name}+{offset - 8} ({oldSize} to {newSize})");
            }
            left += oldSize;
            right += newSize;
        }
        return changes.Count == 0 ? "file header or trailing bytes" : string.Join(", ", changes);
    }
}
