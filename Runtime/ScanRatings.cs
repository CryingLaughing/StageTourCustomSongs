using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace StageTourCustomSongs;

internal static partial class QuickplayRatings
{
    internal static Source Describe(string id, JsonObject entry, FileInfo chart, out bool ratedVocals)
    {
        var hash = entry["Chart"]?["ChartHash"] as JsonValue;
        var vocals = entry["Difficulty"]?["Vocals"] as JsonObject;
        ratedVocals = vocals?["Rating"] is JsonValue value
            && value.TryGetValue<double>(out var rating) && double.IsFinite(rating) && rating > 0;
        var length = entry["Song"]?["SongLength"] is JsonValue duration
            && duration.TryGetValue<int>(out var ms) ? ms : 0;
        return new Source(id, chart.FullName, chart.Length, chart.LastWriteTimeUtc.Ticks,
            hash is not null && hash.TryGetValue<string>(out var text) ? text : null,
            AuthoredMask(entry, "LeadGuitar"), AuthoredMask(entry, "RhythmGuitar"),
            AuthoredMask(entry, "Drums"), AuthoredMask(entry, "ProDrums"),
            vocals is { Count: > 0 } && !ratedVocals, length);
    }

    // The scanner owns the chart bytes until commit. Keep a bounded queue of
    // references for the main thread. Overflow, cancellation and unfinished
    // jobs go through the normal menu catch-up path after the catalog refresh.
    internal sealed class ScanBatch : IDisposable
    {
        private const int ByteLimit = 16 * 1024 * 1024;
        private const int JobLimit = 256;
        private readonly ConcurrentQueue<PreparedRating> queue = new();
        private readonly bool drums, vocals;
        private int queuedBytes;
        private volatile bool stopped;
        private RatingJob active;

        internal ScanBatch()
        {
            if (layout is null)
            {
                stopped = true;
                return;
            }
            drums = layout.SupportsDrums;
            vocals = layout.SupportsVocals;
            buildKey ??= Task.Run(OpenIndex);
        }

        // Executed by the scanning worker. Do not touch Unity or wait for it.
        internal void Enqueue(Source source, byte[] bytes)
        {
            if (stopped || queue.Count >= JobLimit)
                return;
            try
            {
                if (bytes.Length > ByteLimit - Volatile.Read(ref queuedBytes))
                    return;
                if (!source.HasGuitar && !(drums && source.DrumMask != 0) && !(vocals && source.EstimateVocals))
                    return;
                var (offset, length) = CustomSongs.ValidateChart(bytes);
                var prepared = PrepareBytes(source, null, drums, vocals, bytes, offset, length);
                if (stopped)
                    return;
                Interlocked.Add(ref queuedBytes, prepared.Bytes?.Length ?? 0);
                queue.Enqueue(prepared);
            }
            catch (Exception error)
            {
                // The package already imported successfully. A rating cannot change that.
                log?.LogDebug($"Could not queue a chart rating during the scan: {error.Message}");
            }
        }

        // The game's calculators require the main thread, including chart disposal.
        internal void Advance()
        {
            if (stopped || layout is null)
                return;
            var start = Stopwatch.GetTimestamp();
            var budget = MenuBudget(4);
            try
            {
                do
                {
                    if (active is null)
                    {
                        if (!queue.TryDequeue(out var item))
                            return;
                        Interlocked.Add(ref queuedBytes, -(item.Bytes?.Length ?? 0));
                        active = new RatingJob(item);
                    }
                    if (!active.Step())
                        continue;
                    var done = active.Prepared;
                    Close();
                    var result = new CompletedRating(done.Source, done.Values);
                    if (ValidSnapshot(result))
                    {
                        Completed[done.Source.Id] = result;
                        Remember(result);
                    }
                } while (Stopwatch.GetTimestamp() - start < budget);
            }
            catch (Exception error)
            {
                Close();
                log?.LogDebug($"Deferring a chart rating until after the scan: {error.Message}");
            }
        }

        private void Close()
        {
            var job = active;
            active = null;
            job?.Dispose();
        }

        public void Dispose()
        {
            stopped = true;
            Close();
            queue.Clear();
        }
    }
}
