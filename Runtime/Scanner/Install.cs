using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace StageTourCustomSongs;

internal static partial class SongImporter
{
    // The coordinator alone swaps directories. A previous import is retired only if
    // all three known files still match. Never recursively delete an unknown tree.
    private static void RemoveFiles(string path)
    {
        if (!Plain(new DirectoryInfo(path))) return;
        foreach (var name in PackageNames) File.Delete(Path.Combine(path, name));
        Directory.Delete(path);
    }

    private static bool Install(string root, Package package, bool replace)
    {
        var target = Path.Combine(root, package.Id);
        if (Directory.Exists(target))
        {
            if (!Plain(new DirectoryInfo(target))) throw new InvalidDataException($"Unexpected package link at {target}.");
            if (package.Files.All(pair => File.Exists(Path.Combine(target, pair.Key)) &&
                pair.Value.AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(target, pair.Key))))) return false;
            if (!replace) throw new InvalidDataException($"A different package exists at {target}. Choose a different song.ini id.");
        }
        var stage = Path.Combine(root, ".import-" + Guid.NewGuid().ToString("N"));
        var pending = Path.Combine(stage, "new");
        var previous = Path.Combine(stage, "old");
        Directory.CreateDirectory(pending);
        try
        {
            foreach (var (name, bytes) in package.Files) File.WriteAllBytes(Path.Combine(pending, name), bytes);
            if (replace && Directory.Exists(target)) Directory.Move(target, previous);
            try { Directory.Move(pending, target); }
            catch
            {
                if (Directory.Exists(previous)) Directory.Move(previous, target);
                throw;
            }
            if (Directory.Exists(previous)) RemoveFiles(previous);
            return true;
        }
        finally
        {
            if (Directory.Exists(pending)) RemoveFiles(pending);
            if (!Directory.Exists(previous)) Directory.Delete(stage);
        }
    }

    private static bool Retire(string root, JsonObject record)
    {
        if (!Owned(record, root)) return false;
        var retired = Path.Combine(root, ".retired-" + Guid.NewGuid().ToString("N"));
        Directory.Move(Path.Combine(root, RecordIdentifier(record)), retired);
        RemoveFiles(retired);
        return true;
    }

    // A quit between the two renames can leave a verified old directory in staging.
    private static void Recover(string root, Dictionary<string, JsonObject> cache)
    {
        var saved = new Dictionary<string, List<string>>();
        var staged = new DirectoryInfo(root).GetDirectories(".import-*").Where(Plain).ToArray();
        if (staged.Length == 0) return;
        var missing = cache.Values.Where(r => RecordIdentifier(r) is string id &&
            r["managed"]?.GetValue<bool>() == true && !Directory.Exists(Path.Combine(root, id)))
            .ToLookup(r => r["hashes"]?["manifest.json"]?.ToString());
        foreach (var folder in staged)
        {
            var old = Path.Combine(folder.FullName, "old");
            var manifest = Path.Combine(old, "manifest.json");
            if (!Plain(new DirectoryInfo(old)) || !Plain(new FileInfo(manifest))) continue;
            foreach (var r in missing[Sha256(File.ReadAllBytes(manifest))])
            {
                if (!Matches(r, old, true)) continue;
                var id = RecordIdentifier(r);
                if (!saved.TryGetValue(id, out var candidates)) saved[id] = candidates = new();
                candidates.Add(old);
            }
        }
        foreach (var (id, candidates) in saved)
            if (candidates.Count == 1) Directory.Move(candidates.Single(), Path.Combine(root, id));
    }

    private sealed record Intent(string key, JsonObject record, string backing, string moved_from);

    private static bool ApplyInstall(Intent item, Dictionary<string, JsonObject> cache, Dictionary<string, string> choices)
    {
        cache[item.key] = item.record;
        bool changed = false;
        var origin = item.moved_from;
        if (origin != null && origin != item.key && Path.IsPathFullyQualified(origin) &&
            (!cache.TryGetValue(origin, out var prior) || RecordIdentifier(prior) == RecordIdentifier(item.record)))
        {
            cache.Remove(origin);
            changed = choices.Remove(origin);
        }
        if (item.backing != null && ValidBackingChoice(item.backing) && choices.GetValueOrDefault(item.key) != item.backing)
        {
            choices[item.key] = item.backing;
            changed = true;
        }
        return changed;
    }

    private static bool Replay(string path, string root, Dictionary<string, JsonObject> cache, Dictionary<string, string> choices)
    {
        if (!File.Exists(path)) return false;
        bool changed = false;
        foreach (var line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                var item = JsonSerializer.Deserialize<Intent>(line);
                if (item?.key != null && Path.IsPathFullyQualified(item.key) && Cached(item.record, root, true))
                    changed |= ApplyInstall(item, cache, choices);
            }
            catch (JsonException) { } // A truncated last entry has no committed swap.
        }
        return changed;
    }

    private static void Journal(string path, List<Job> batch)
    {
        // Publish the complete batch of intents before swapping any package.
        using var log = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        log.WriteByte(10);
        foreach (var job in batch)
        {
            if (job.Intent.record["managed"].GetValue<bool>() || job.Intent.backing != null)
            {
                JsonSerializer.Serialize(log, job.Intent);
                log.WriteByte(10);
            }
        }
        log.Flush(true);
    }
}
