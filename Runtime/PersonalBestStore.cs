using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using BepInEx.Logging;
using RebirthCommon.Info;

namespace StageTourCustomSongs;

internal readonly record struct PersonalBest(ulong Score, float Stars, bool FullCombo, float? Accuracy = null)
{
    internal PersonalBest Merge(PersonalBest run)
    {
        var highScore = run.Score > Score ? run : this;
        return highScore with
        {
            FullCombo = FullCombo || run.FullCombo,
            Accuracy = Accuracy is { } prior && run.Accuracy is { } current ? Math.Max(prior, current) : highScore.Accuracy,
        };
    }

    internal bool IsValidFor(GameplayMode mode) => mode == GameplayMode.Judgements
        ? Accuracy is >= 0f and <= 1f
        : Accuracy is null && float.IsFinite(Stars) && Stars >= 0;
}

internal sealed class PersonalBestStore
{
    private const int FormatVersion = 1;
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) },
    };

    private readonly record struct Key(string SongId, string ChartRevision, Instrument Instrument, Difficulty? Difficulty);
    private sealed record StoredBest(ulong? Score, float? Stars, bool? FullCombo,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] float? Accuracy = null);
    private sealed record Entry(string SongId, string ChartRevision, Instrument? Instrument, Difficulty? Difficulty, StoredBest Best);
    private sealed record Snapshot(int Version, Entry[] Records);

    private readonly object gate = new();
    private readonly string path;
    private readonly string writerName;
    private readonly GameplayMode mode;
    private readonly bool band;
    private readonly ManualLogSource log;
    private Dictionary<Key, PersonalBest> records = new();
    private readonly Dictionary<Key, PersonalBest> pending = new();
    private Timer retry;
    private int retryCount;

    internal PersonalBestStore(string directory, ManualLogSource log, GameplayMode mode = GameplayMode.Standard, bool band = false)
    {
        this.mode = mode;
        this.band = band;
        var file = band ? "Local Band Bests.json"
            : mode == GameplayMode.Judgements ? "Local Judgements Bests.json" : "Local Personal Bests.json";
        path = Path.GetFullPath(Path.Combine(directory, file));
        var pathHash = SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant()));
        writerName = $"StageTourCustomSongs.PersonalBests.{Convert.ToHexString(pathHash)}";
        this.log = log;
        try { records = Read(); }
        catch (Exception error) when (IsStorageError(error))
        {
            log.LogWarning($"Could not load local personal bests: {error.Message}");
        }
    }

    internal bool TryGet(string songId, string chartRevision, Instrument instrument, Difficulty? difficulty, out PersonalBest result)
    {
        lock (gate)
            return records.TryGetValue(new Key(songId, chartRevision, instrument, difficulty), out result);
    }

    private bool ValidPart(Instrument instrument, Difficulty? difficulty) => band
        ? instrument == Instrument.Band && difficulty is null
        : instrument != Instrument.Band && difficulty is { } tier && Enum.IsDefined(typeof(Difficulty), tier);

    internal void Record(string songId, string chartRevision, Instrument instrument, Difficulty? difficulty, PersonalBest run)
    {
        if (!ValidPart(instrument, difficulty) || !run.IsValidFor(mode))
            return;

        lock (gate)
        {
            var key = new Key(songId, chartRevision, instrument, difficulty);
            var hasPrevious = records.TryGetValue(key, out var previous);
            var best = hasPrevious ? previous.Merge(run) : run;
            if (!hasPrevious || best != previous)
                records[key] = pending[key] = best;
            if (pending.Count == 0 || retry != null) return;
            retryCount = 0;
            TrySave(false);
        }
    }

    internal void Flush()
    {
        lock (gate)
        {
            retry?.Dispose();
            retry = null;
            if (pending.Count != 0) TrySave(true);
        }
    }

    // Only schedule work after a failed write. Keep all improvements pending until
    // the atomic replacement succeeds, including scores recorded between retries.
    private void TrySave(bool exiting)
    {
        try
        {
            SavePending(exiting ? 1000 : 0);
            retry?.Dispose();
            retry = null;
        }
        catch (Exception error) when (IsStorageError(error))
        {
            if (!exiting && retryCount < 4)
            {
                if (retryCount == 0)
                    log.LogWarning($"Could not save {Path.GetFileName(path)}. Retrying. {error.Message}");
                retry ??= new Timer(_ =>
                {
                    lock (gate)
                        if (retry != null && pending.Count != 0) TrySave(false);
                });
                retry.Change(250 << (2 * retryCount++), Timeout.Infinite);
                return;
            }
            retry?.Dispose();
            retry = null;
            log.LogWarning($"{pending.Count} unsaved result(s) for {Path.GetFileName(path)}. {error.Message}");
        }
    }

    private Dictionary<Key, PersonalBest> Read()
    {
        var loaded = new Dictionary<Key, PersonalBest>();
        Snapshot saved;
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            saved = JsonSerializer.Deserialize<Snapshot>(file, Json);
        }
        catch (FileNotFoundException) { return loaded; }
        catch (DirectoryNotFoundException) { return loaded; }

        if (saved?.Version != FormatVersion || saved.Records is null)
            throw new InvalidDataException("The personal bests file has an unsupported format.");
        foreach (var entry in saved.Records)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.SongId) || string.IsNullOrWhiteSpace(entry.ChartRevision)
                || entry.Instrument is not { } instrument || !Enum.IsDefined(typeof(Instrument), instrument)
                || !ValidPart(instrument, entry.Difficulty)
                || entry.Best is not { Score: { } score, Stars: { } stars, FullCombo: { } fullCombo })
                throw new InvalidDataException("The personal bests file contains an invalid record.");
            var best = new PersonalBest(score, stars, fullCombo, entry.Best.Accuracy);
            if (!best.IsValidFor(mode))
                throw new InvalidDataException("The personal bests file contains an invalid rating or accuracy.");
            Merge(loaded, new Key(entry.SongId, entry.ChartRevision, instrument, entry.Difficulty), best);
        }
        return loaded;
    }

    private void SavePending(int waitMs)
    {
        using var writer = new Mutex(false, writerName);
        try
        {
            if (!writer.WaitOne(waitMs))
                throw new IOException("The personal bests file is busy.");
        }
        catch (AbandonedMutexException) { /* An interrupted writer left either complete snapshot available. */ }

        try
        {
            var updated = Read();
            foreach (var entry in pending)
                Merge(updated, entry.Key, entry.Value);
            Write(updated);
            records = updated;
            pending.Clear();
        }
        finally { writer.ReleaseMutex(); }
    }

    private void Write(Dictionary<Key, PersonalBest> updated)
    {
        var snapshot = new Snapshot(FormatVersion, updated.Select(pair => new Entry(pair.Key.SongId, pair.Key.ChartRevision,
            pair.Key.Instrument, pair.Key.Difficulty, new StoredBest(pair.Value.Score, pair.Value.Stars, pair.Value.FullCombo,
                pair.Value.Accuracy))).ToArray());
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, snapshot, Json);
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

    private static void Merge(Dictionary<Key, PersonalBest> into, Key key, PersonalBest best)
        => into[key] = into.TryGetValue(key, out var previous) ? previous.Merge(best) : best;

    private static bool IsStorageError(Exception error) => error is IOException or UnauthorizedAccessException
        or InvalidDataException or JsonException;
}
