using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace StageTourCustomSongs;

// A slot can be reused. Only restore the library for the same saved run.
internal sealed record TourRun(int Type, uint Seed, int Difficulty, int Size);

internal sealed class TourLibraryStore
{
    private sealed record Settings(bool LastChoice, Dictionary<int, TourRun> Runs);
    private readonly string path;
    private readonly Action<string> warn;
    private Settings settings = new(false, new());

    internal TourLibraryStore(string directory, Action<string> warn)
    {
        this.warn = warn;
        path = Path.Combine(directory, "Tour Libraries.json");
        try
        {
            if (File.Exists(path) && JsonSerializer.Deserialize<Settings>(File.ReadAllBytes(path))
                is { Runs: not null } saved)
                settings = saved;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            warn($"Could not read Tour library preferences: {error.Message}");
        }
    }

    // LastChoice only preselects the next setup menu. A missing run is base game only.
    internal bool LastChoice => settings.LastChoice;

    internal TourRun Find(int slot, int type)
        => settings.Runs.TryGetValue(slot, out var run) && run?.Type == type ? run : null;

    // The native song converter substitutes a random official song for an
    // unknown ID. Check the selected slot before Continue can load or save it.
    internal sealed record TourStats(int? TourSize);
    internal sealed record Selection(uint? StartingSeed, string CurrentSong, string CurrentInstrument,
        string CampaignType, string Difficulty, TourStats Stats)
    {
        internal bool Matches(TourRun run, string campaign, string difficulty)
            => run != null && StartingSeed == run.Seed
                && (CampaignType == null || CampaignType == campaign)
                && (Difficulty == null || Difficulty == difficulty)
                && (Stats?.TourSize == null || Stats.TourSize == run.Size);
    }

    internal Selection SelectedSong(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        foreach (var file in new[] { path, path + ".bak" })
        {
            if (!File.Exists(file)) continue;
            try
            {
                using var stream = File.OpenRead(file);
                var selected = JsonSerializer.Deserialize<Selection>(stream);
                return selected?.CurrentSong?.StartsWith("custom_", StringComparison.Ordinal) == true ? selected : null;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                warn($"Could not check the selected Tour song: {error.Message}");
            }
        }
        return null;
    }

    internal bool Start(int slot, TourRun run, bool includeCustoms)
    {
        var runs = new Dictionary<int, TourRun>(settings.Runs);
        if (includeCustoms) runs[slot] = run;
        else runs.Remove(slot);
        return Save(new Settings(includeCustoms, runs));
    }

    internal void End(int slot, bool resumable)
    {
        if (resumable || !settings.Runs.ContainsKey(slot)) return;
        var runs = new Dictionary<int, TourRun>(settings.Runs);
        runs.Remove(slot);
        Save(new Settings(LastChoice, runs));
    }

    private bool Save(Settings next)
    {
        var temp = path + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(next));
            File.Move(temp, path, true);
            settings = next;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            warn($"Could not save Tour library preferences: {error.Message}");
            return false;
        }
    }
}
