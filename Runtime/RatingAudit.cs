using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace StageTourCustomSongs;

internal static partial class QuickplayRatings
{
    private static int auditTotal, auditDone, auditFailed, auditCalculated, skipped;
    private static bool auditFinished, repaired;
    private static long auditStartTicks, lastWorkTicks;
    private static Source[] expected = Array.Empty<Source>();
    private static readonly Dictionary<string, int> Attempts = new(StringComparer.Ordinal);
    private static readonly Queue<Source> Retry = new();
    private static Task<List<CompletedRating>> verifying;

    internal static string ProgressText => layout is null || auditTotal == 0 ? ""
        : !auditFinished ? auditDone + auditFailed == auditTotal ? "Checking saved intensity ratings…"
            : $"Intensity ratings   {auditDone:N0} / {auditTotal:N0}   ({100 * auditDone / auditTotal}%)"
        : auditFailed != 0 ? $"Intensity ratings   {auditFailed:N0} unavailable or unsaved. See the log for details."
        : $"Intensity ratings complete   {auditTotal:N0} songs" + (skipped > 0 ? $"   ({skipped:N0} unsupported)" : "");

    // Reduce work after slow frames. Each native operation must finish once started.
    private static long MenuBudget(int units)
    {
        var dt = UnityEngine.Time.unscaledDeltaTime;
        return SelectionBudgetTicks * (dt > 0.025f ? 1 : dt > 0.018f ? Math.Min(2, units) : units);
    }

    private static void BeginAudit()
    {
        auditStartTicks = Stopwatch.GetTimestamp();
        auditFinished = repaired = false;
        verifying = null;
        auditDone = auditCalculated = auditFailed = skipped = 0;
        Failed.Clear();
        Retry.Clear();
        Attempts.Clear();
        CatchUp.Clear();
        var eligible = new List<Source>();
        foreach (var source in CustomSongs.GetRatingSources())
        {
            if (!HasSupportedPart(source)) { skipped++; continue; }
            eligible.Add(source);
            if (NeedsRating(source)) CatchUp.Enqueue(source);
            else auditDone++;
        }
        expected = eligible.ToArray();
        auditTotal = expected.Length;
        if (auditTotal == 0) auditFinished = true;
        else buildKey ??= Task.Run(OpenIndex);
        log.LogInfo($"Intensity ratings: {auditDone}/{auditTotal} ready, {CatchUp.Count} pending, {skipped} unsupported.");
    }

    private static void Defer(Source source, string reason)
    {
        if (!NeedsRating(source)) return;
        Failed[source.Id] = source;
        Attempts.TryGetValue(source.Id, out var count);
        Attempts[source.Id] = ++count;
        if (count < 3) Retry.Enqueue(source);
        else
        {
            auditFailed++;
            log.LogWarning($"Intensity rating unavailable for {source.Id} after {count} attempts: {reason}");
        }
    }

    private static void CheckAudit()
    {
        if (Retry.Count > 0)
        {
            while (Retry.TryDequeue(out var source))
            {
                Failed.TryRemove(source.Id, out _);
                if (NeedsRating(source)) CatchUp.Enqueue(source);
            }
            return;
        }
        if (verifying is null)
        {
            if (!buildKey.IsCompleted) return;
            lock (PendingWrites)
                if (writing || PendingWrites.Count > 0) return;
            var sources = expected;
            var version = buildKey;
            verifying = Task.Run(() => VerifyIndex(sources, version.GetAwaiter().GetResult()));
            return;
        }
        if (!verifying.IsCompleted) return;
        if (verifying.IsFaulted)
        {
            log.LogWarning($"Intensity index verification failed: {verifying.Exception.GetBaseException().Message}");
            auditFailed = auditTotal;
        }
        else
        {
            var missing = verifying.Result;
            if (missing.Count != 0 && !repaired)
            {
                repaired = true;
                verifying = null;
                foreach (var rating in missing) Remember(rating, true);
                return;
            }
            auditFailed = auditTotal - auditDone + missing.Count;
            if (missing.Count > 0)
                log.LogWarning($"Could not persist {missing.Count} intensity records including {missing[0].Source.Id}.");
        }
        auditFinished = true;
        verifying = null;
        var elapsed = (Stopwatch.GetTimestamp() - auditStartTicks) / (double)Stopwatch.Frequency;
        log.LogInfo($"Intensity audit: {auditTotal - auditFailed}/{auditTotal} verified, {auditCalculated} calculated, {Attempts.Count} retried, {auditFailed} failed in {elapsed:F2}s.");
    }

    private static List<CompletedRating> VerifyIndex(Source[] sources, string build)
    {
        var saved = ReadIndex(build);
        var missing = new List<CompletedRating>();
        foreach (var source in sources)
        {
            if (!Completed.TryGetValue(source.Id, out var row) || row.Source != source) continue;
            if (!saved.TryGetValue(source.Id, out var disk) || disk.Source != (source with { ChartPath = null })
                || !row.Values.Zip(disk.Values, (a, b) => a is null ? b is null : b is not null && a.SequenceEqual(b)).All(match => match))
                missing.Add(row);
        }
        return missing;
    }
}
