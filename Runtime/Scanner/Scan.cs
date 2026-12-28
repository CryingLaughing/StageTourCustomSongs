using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace StageTourCustomSongs;

internal static partial class SongImporter
{
    private sealed class Job
    {
        internal SourceFolder Source;
        internal JsonObject Progress;
        internal Stamp Stamp;
        internal string Origin, Backing, CachedId;
        internal Prepared Result;
        internal Intent Intent;
        internal Exception Error;
        internal JsonObject Replace;
    }

    private static string[] BackingOptions(string folder)
    {
        try
        {
            if (SngPackage.IsPackage(folder))
            {
                using var package = SngPackage.Acquire(folder);
                return package.Source.Names.Where(ValidBackingChoice).OrderBy(name => Array.IndexOf(BackingOrder,
                    Path.GetExtension(name).ToLowerInvariant())).ToArray();
            }
            return new DirectoryInfo(folder).EnumerateFiles().Where(f => Plain(f) && ValidBackingChoice(f.Name))
                .Select(f => f.Name).OrderBy(name => Array.IndexOf(BackingOrder, Path.GetExtension(name).ToLowerInvariant()))
                .ThenBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch (Exception error) when (ScanError(error)) { return Array.Empty<string>(); }
    }

    private static JsonArray StringArray(IEnumerable<string> names) =>
        new JsonArray(names.Select(s => (JsonNode)JsonValue.Create(s)).ToArray());

    private static void PrepareJob(Job job, string game, string root, JsonObject record, string priorBacking, bool retry)
    {
        var path = job.Source.Path;
        var current = job.Progress;
        bool packed = SngPackage.IsPackage(path);
        current["retryable"] = !retry || packed || (File.Exists(Path.Combine(path, "song.ini")) &&
            (File.Exists(Path.Combine(path, "notes.mid")) || File.Exists(Path.Combine(path, "notes.chart"))));
        bool cached = Cached(record, root, false);
        if (cached) job.CachedId = RecordIdentifier(record);
        if (job.Backing != null && !ValidBackingChoice(job.Backing))
            throw new InvalidDataException("Choose a supported song audio filename from this folder.");
        var stamp = job.Stamp = job.Source.Stamp ?? (packed
            ? PackageStamp(new FileInfo(path)) : DirectoryStamp(new DirectoryInfo(path).GetFiles()));
        bool savedFlags = packed && !retry && cached && record["quick_stamp"]?.ToString() == stamp.WithBacking(job.Backing)
            && record["sng_numbered"] != null;
        using var archive = packed && !savedFlags ? SngPackage.Acquire(path) : null;
        if (packed)
        {
            // Preserve scan report choices on a warm scan without opening every package.
            if (savedFlags)
                stamp = job.Stamp = stamp with
                {
                    Numbered = record["sng_numbered"].GetValue<int>(),
                    Multiple = record["sng_multiple"]?.GetValue<bool>() == true,
                    BothCharts = record["sng_both"]?.GetValue<bool>() == true
                };
            else
            {
                var names = archive.Source.Names;
                stamp = job.Stamp = stamp with
                {
                    Numbered = names.Count(name => AudioRank(name) >= 0 &&
                        System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileNameWithoutExtension(name).ToLowerInvariant(),
                            @"^vocals_?(?!0*[12]\z)[0-9]+\z")),
                    Multiple = names.Count(ValidBackingChoice) > 1,
                    BothCharts = names.Contains("notes.chart", StringComparer.OrdinalIgnoreCase) &&
                        names.Contains("notes.mid", StringComparer.OrdinalIgnoreCase)
                };
            }
        }
        if (stamp.Numbered > 0)
        {
            current["unsupportedNumberedStems"] = stamp.Numbered;
            current["warning"] = "Only numbered vocal stems 1 and 2 are selected automatically.";
        }
        bool currentReader = cached && (record["chart_reader_version"]?.GetValue<int>() == ChartReaderVersion ||
            (record["chart_reader_version"]?.GetValue<int>() == 10 && record["chart_file"]?.ToString() == "notes.chart"));
        var quick = stamp.WithBacking(job.Backing);
        bool automatic = stamp.Multiple && job.Backing == null;
        if (!retry && job.Origin == null && currentReader && !IgnoredAudio(record) && record["quick_stamp"]?.ToString() == quick &&
            record["drum_reader_version"]?.GetValue<int>() == DrumReaderVersion &&
            record["stem_policy"]?.GetValue<int>() == StemPolicy && (!automatic || record["backing_policy"]?.GetValue<int>() == 1) &&
            record["chart_file"]?.ToString() is "notes.mid" or "notes.chart" && record["chart_md5"]?.ToString() is { Length: 32 } digest)
        {
            job.Result = new Prepared(record["fingerprint"]?.ToString(), null, null, record["chart_file"].ToString(), digest);
        }
        else
        {
            job.Result = PrepareImport(path, job.Backing, record, game,
                !retry && currentReader && job.Origin == null && record["stem_policy"]?.GetValue<int>() == StemPolicy &&
                (!automatic || record["backing_policy"]?.GetValue<int>() == 1), job.Origin, root);
            if (job.Result == null)
            {
                job.Origin = null;
                job.CachedId = null;
                job.Backing = priorBacking;
                job.Result = PrepareImport(path, job.Backing, null, game);
            }
        }
        if (!stamp.Multiple) return;
        var audio = job.Result.Package?.Files["audio.sources.json"] ??
            File.ReadAllBytes(Path.Combine(root, RecordIdentifier(record), "audio.sources.json"));
        var selected = Path.GetFileName(JsonNode.Parse(audio)?["song"]?.ToString());
        var options = BackingOptions(path);
        if (options.Length <= 1 || !options.Contains(selected)) return;
        current["backingChoices"] = StringArray(options.OrderBy(name => name == selected ? 0 : 1));
        current["warning"] = $"Using {selected} for backing audio. Choose another file to switch." +
            (current["warning"] == null ? "" : "\n" + current["warning"]);
    }

    private static JsonObject PackageRecord(Job job, bool managed)
    {
        var package = job.Result.Package;
        var hashes = new JsonObject();
        var sizes = new JsonObject();
        foreach (var (name, bytes) in package.Files)
        {
            hashes[name] = Sha256(bytes);
            sizes[name] = bytes.LongLength;
        }
        var record = new JsonObject
        {
            ["id"] = package.Id,
            ["fingerprint"] = job.Result.Fingerprint,
            ["skipped_open_notes"] = package.Skipped,
            ["managed"] = managed,
            ["hashes"] = hashes,
            ["sizes"] = sizes
        };
        if (job.Result.Warnings?.Count > 0) record["chart_warnings"] = StringArray(job.Result.Warnings);
        return record;
    }

    private static void SetStamp(JsonObject record, Job job)
    {
        record["quick_stamp"] = job.Stamp.WithBacking(job.Backing);
        record["chart_file"] = job.Result.ChartName;
        record["chart_md5"] = job.Result.Checksum;
        if (job.Result.OffsetUs is int offset) record["offset_us"] = offset;
        record["chart_reader_version"] = ChartReaderVersion;
        record["drum_reader_version"] = DrumReaderVersion;
        record["stem_policy"] = StemPolicy;
        if (SngPackage.IsPackage(job.Source.Path))
        {
            record["sng_numbered"] = job.Stamp.Numbered;
            record["sng_multiple"] = job.Stamp.Multiple;
            record["sng_both"] = job.Stamp.BothCharts;
        }
        if (job.Stamp.Multiple && job.Backing == null) record["backing_policy"] = 1;
    }

    internal static void Scan(string game, string data, Action<JsonObject> emit, Func<bool> cancelled,
        string retryFolder = null, string backingChoice = null, Action<Package> onInstalled = null)
    {
        Directory.CreateDirectory(data);
        using var guard = new FileStream(Path.Combine(data, ".Song Import.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var root = Path.Combine(data, "CustomSongs");
        Directory.CreateDirectory(root);
        if (!Plain(new DirectoryInfo(root))) throw new InvalidDataException("The compiled CustomSongs cache cannot be a link.");
        string foldersPath = Path.Combine(data, "Song Folders.json"), choicesPath = Path.Combine(data, ChoicesFile),
            cachePath = Path.Combine(data, CacheFile), index = Path.Combine(data, IdenticalFile),
            journal = Path.Combine(data, "Song Import Journal.jsonl");
        bool retry = retryFolder != null;
        bool hasFolders = !retry && File.Exists(foldersPath);
        if (!retry && !hasFolders && (File.Exists(cachePath) || File.Exists(journal)))
            throw new InvalidDataException("Song Folders.json is missing. Restore the folder list or add your folders before scanning. Existing imports have been kept.");
        var folders = hasFolders ? JsonSerializer.Deserialize<string[]>(File.ReadAllText(foldersPath)) : Array.Empty<string>();
        if (folders == null || folders.Any(folder => string.IsNullOrEmpty(folder) || !Path.IsPathFullyQualified(folder)))
            throw new InvalidDataException("Song Folders.json must contain a list of absolute folder paths.");
        var choices = File.Exists(choicesPath) ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(choicesPath)) : new();
        if (choices == null || choices.Any(c => !Path.IsPathFullyQualified(c.Key) || c.Value == null || !ValidBackingChoice(c.Value)))
            throw new InvalidDataException("Invalid song backing choices. Check Song Stem Choices.json.");
        var superseded = new List<JsonObject>();
        var cache = ReadCache(cachePath, superseded);
        Recover(root, cache);
        bool choicesChanged = Replay(journal, root, cache, choices, superseded);
        // Unverified duplicates must remain visible after a cancelled or interrupted scan.
        if (!retry && !cancelled()) File.Delete(index);
        else if (retry && !cancelled() && RecordIdentifier(cache.GetValueOrDefault(PathKey(retryFolder))) is string idToRetry && File.Exists(index))
        {
            // A failed or cancelled retry must not expose unrelated duplicates.
            try
            {
                var existing = JsonNode.Parse(File.ReadAllBytes(index));
                if (existing?["version"]?.GetValue<int>() == 2 && existing["groups"] is JsonArray groups)
                {
                    int count = groups.Count;
                    for (int i = count - 1; i >= 0; i--)
                        if (groups[i].AsArray().Any(item => item?["id"]?.ToString() == idToRetry)) groups.RemoveAt(i);
                    if (count != groups.Count) WriteAtomic(index, existing);
                }
                else File.Delete(index);
            }
            catch (Exception error) when (ScanError(error)) { File.Delete(index); }
        }
        var warnings = new List<(string Path, string Error)>();
        var sources = retry ? new List<SourceFolder> { new(Path.GetFullPath(retryFolder), PathKey(retryFolder), null) }
            : DiscoverSources(folders, root, emit, cancelled, warnings);
        var found = sources.Select(item => item.Key).ToHashSet();
        var stale = cache.Where(c => !retry && !cancelled() && IsStale(c.Key, folders, warnings, found))
            .ToDictionary(c => c.Key, c => c.Value);
        var owners = new Dictionary<string, JsonObject>();
        foreach (var (key, record) in stale)
        {
            if (cancelled()) break;
            try
            {
                if (Owned(record, root)) owners[RecordIdentifier(record)] = record;
            }
            catch (Exception error) when (ScanError(error))
            {
                // Exclude this entry from moves and retirement. Keep its ownership
                // record so a later scan can verify it when the file becomes available.
                warnings.Add((key, error.Message));
                stale.Remove(key);
            }
        }
        var moves = FindMoves(stale, owners.Keys.ToHashSet(), cache, choices, sources, warnings, cancelled);
        var reserved = moves.Values.ToHashSet();
        int imported = 0, unchanged = 0, failed = 0, removed = 0, skipped = 0, numbered = 0, unsupported = 0;
        var completed = new Dictionary<string, JsonObject>();
        var pending = new List<Job>();

        void Failure(Job job, Exception error)
        {
            var current = job.Progress;
            if (error is BackingChoiceException choice)
            {
                current["issueCode"] = choice.Code;
                current["backingChoices"] = StringArray(choice.Choices);
            }
            else if (job.Backing != null && ValidBackingChoice(job.Backing) && BackingOptions(job.Source.Path) is { Length: > 1 } options)
            {
                current["issueCode"] = "backing_retry_failed";
                current["backingChoices"] = StringArray(options);
            }
            if (job.CachedId != null) current["cachedId"] = job.CachedId;
            current["status"] = "failed";
            current["error"] = error.Message;
            failed++;
            emit(current);
        }

        void Success(Job job, JsonObject record, bool changed)
        {
            completed[job.Source.Key] = record;
            var current = job.Progress;
            if (record["chart_warnings"] is JsonArray issues && issues.Count > 0)
                current["warning"] = (current["warning"] == null ? "" : current["warning"] + "\n") +
                    string.Join("\n", issues.Select(issue => issue?.ToString()));
            int opens = record["skipped_open_notes"]?.GetValue<int>() ?? 0;
            skipped += opens;
            if (changed) imported++; else unchanged++;
            current["id"] = RecordIdentifier(record);
            current["chartFile"] = job.Result.ChartName;
            if (job.Stamp.BothCharts) current["bothCharts"] = true;
            current["skippedOpenNotes"] = opens;
            current["status"] = changed ? "imported" : "unchanged";
            emit(current);
        }

        void Flush()
        {
            if (pending.Count == 0 || cancelled()) return;
            Journal(journal, pending);
            foreach (var job in pending)
            {
                if (cancelled()) break;
                bool changed;
                try { changed = Install(root, job.Result.Package, job.Replace); }
                catch (Exception error) when (ScanError(error)) { Failure(job, error); continue; }
                choicesChanged |= ApplyInstall(job.Intent, cache, choices, superseded);
                owners.Remove(job.Result.Package.Id);
                if (job.Origin != null)
                {
                    job.Progress["movedFrom"] = job.Origin;
                    stale.Remove(job.Origin);
                }
                Success(job, job.Intent.record, changed);
                // Only committed, changed packages are candidates for precomputation.
                if (changed) onInstalled?.Invoke(job.Result.Package);
            }
            pending.Clear();
        }

        void Commit(Job job)
        {
            var key = job.Source.Key;
            if (job.Stamp?.Numbered > 0) { numbered++; unsupported += job.Stamp.Numbered; }
            if (job.Error != null) { Flush(); Failure(job, job.Error); return; }
            if (job.Origin == null && moves.TryGetValue(key, out var origin)) reserved.Remove(origin);
            var record = cache.GetValueOrDefault(job.Origin ?? key);
            var package = job.Result.Package;
            if (package == null)
            {
                Flush();
                SetStamp(record, job);
                Success(job, record, false);
                return;
            }
            if (pending.Any(p => p.Result.Package.Id == package.Id)) Flush();
            bool verified = RecordIdentifier(record) == package.Id && Owned(record, root);
            job.Replace = verified ? record : owners.GetValueOrDefault(package.Id);
            var target = Path.Combine(root, package.Id);
            if (verified && record["chart_file"]?.ToString() == job.Result.ChartName)
                PreserveScoreRevisions(target, package.Id, package.Files);
            var next = PackageRecord(job, job.Replace != null || !Directory.Exists(target));
            SetStamp(next, job);
            var choice = job.Origin != null ? job.Backing : backingChoice != choices.GetValueOrDefault(key) ? backingChoice : null;
            if (verified && job.Origin == null && choice == null &&
                PackageNames.All(name => next["hashes"][name].ToString() == record["hashes"][name].ToString()))
            {
                Flush();
                cache[key] = next;
                Success(job, next, false);
                return;
            }
            job.Intent = new Intent(key, next, choice, job.Origin);
            pending.Add(job);
        }

        emit(new JsonObject { ["event"] = "start", ["total"] = sources.Count, ["folders"] = retry ? 1 : folders.Length });
        foreach (var (folder, error) in warnings)
        {
            emit(new JsonObject
            {
                ["event"] = "song",
                ["total"] = sources.Count,
                ["path"] = folder,
                ["status"] = "failed",
                ["error"] = error
            });
            failed++;
        }
        // Parallel workers only read the library. Keep at most eight prepared charts
        // alive and commit in discovery order, including when two folders claim the same ID.
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount - 1, 1, 4) };
        for (int offset = 0; offset < sources.Count && !cancelled(); offset += 8)
        {
            var jobs = new Job[Math.Min(8, sources.Count - offset)];
            Parallel.For(0, jobs.Length, parallel, i =>
            {
                if (cancelled()) return;
                int indexInList = offset + i;
                var source = sources[indexInList];
                var origin = moves.GetValueOrDefault(source.Key);
                var backing = backingChoice ?? choices.GetValueOrDefault(source.Key);
                var job = jobs[i] = new Job
                {
                    Source = source,
                    Origin = origin,
                    Backing = origin != null ? choices.GetValueOrDefault(origin) : backing,
                    Progress = new JsonObject
                    {
                        ["event"] = "song",
                        ["index"] = indexInList + 1,
                        ["total"] = sources.Count,
                        ["path"] = source.Path
                    }
                };
                try { PrepareJob(job, game, root, cache.GetValueOrDefault(origin ?? source.Key), backing, retry); }
                catch (Exception error) when (error is not OutOfMemoryException) { job.Error = error; }
            });
            foreach (var job in jobs)
            {
                if (cancelled() || job == null) break;
                try { Commit(job); }
                catch (Exception error) when (ScanError(error)) { Flush(); Failure(job, error); }
            }
            Flush();
        }

        var retained = cache.Where(c => !stale.ContainsKey(c.Key)).Select(c => RecordIdentifier(c.Value)).ToHashSet();
        foreach (var (key, record) in stale)
        {
            if (cancelled()) break;
            if (reserved.Contains(key)) continue;
            var id = RecordIdentifier(record);
            try
            {
                if (!retained.Contains(id) && Retire(root, record))
                {
                    removed++;
                    emit(new JsonObject { ["event"] = "song", ["total"] = sources.Count, ["path"] = key, ["status"] = "removed", ["id"] = id });
                }
                cache.Remove(key);
            }
            catch (Exception error) when (ScanError(error))
            {
                failed++;
                emit(new JsonObject { ["event"] = "song", ["total"] = sources.Count, ["path"] = key, ["status"] = "failed", ["error"] = error.Message });
            }
        }
        if (!retry && !cancelled())
        {
            foreach (var (key, record) in cache)
                if (completed.TryAdd(key, record)) record.Remove("chart_md5");
            cache = completed;
        }
        if (superseded.Count != 0)
        {
            var inUse = cache.Values.Select(RecordIdentifier).ToHashSet();
            superseded.RemoveAll(record =>
            {
                var id = RecordIdentifier(record);
                if (id == null || inUse.Contains(id)) return true;
                if (cancelled()) return false;
                try
                {
                    if (Retire(root, record)) removed++;
                    return true;
                }
                catch (Exception error) when (ScanError(error))
                {
                    failed++;
                    emit(new JsonObject { ["event"] = "song", ["total"] = sources.Count, ["path"] = Path.Combine(root, id),
                        ["status"] = "failed", ["error"] = error.Message });
                    return false;
                }
            });
        }
        WriteAtomic(cachePath, superseded.Count == 0 ? new { version = 5, sources = cache }
            : new { version = 5, sources = cache, superseded });
        if (choicesChanged) WriteAtomic(choicesPath, choices);
        File.Delete(journal);
        bool committedRetry = retry && completed.Count != 0;
        if (!cancelled() && (!retry || committedRetry))
        {
            try { WriteIdentical(index, cache, root, cancelled); }
            catch (Exception error) when (ScanError(error)) { } // Optional index. Leave all songs visible.
        }
        bool stopped = cancelled() && !committedRetry;
        emit(new JsonObject
        {
            ["event"] = "complete",
            ["imported"] = imported,
            ["unchanged"] = unchanged,
            ["removed"] = removed,
            ["failed"] = failed,
            ["cancelled"] = stopped,
            ["skippedOpenNotes"] = skipped,
            ["foldersWithUnsupportedNumberedStems"] = numbered,
            ["unsupportedNumberedStems"] = unsupported
        });
    }
}
