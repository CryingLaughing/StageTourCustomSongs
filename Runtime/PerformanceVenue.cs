using System;
using System.Collections.Generic;
using System.Threading;
using HarmonyLib;
using RebirthClient.Venues.Common;
using RebirthCommon.Info;
using RebirthCommon.Parsing.Compiled;
using GameChart = RebirthCommon.Parsing.Chart;

namespace StageTourCustomSongs;

public sealed unsafe partial class CustomSongs
{
    // Bind the extra cues to the exact decoded custom chart across restarts.
    // The game owns that chart. We only own the individual performer views.
    private sealed record LoadedBand(GameChart Source, PerformanceBand Band);
    private static LoadedBand activeBand;
    private static readonly Dictionary<IntPtr, GameChart> venueCharts = new();

    private static void InstallBandAnimations()
    {
        var hooks = new Harmony(HarmonyId + ".band");
        try
        {
            var guitar = typeof(ChartGuitaristAnimationController);
            var drums = typeof(ChartDrummerAnimationController);
            Install(hooks, typeof(GameChart), nameof(GameChart.Dispose), nameof(ForgetBand));
            Install(hooks, guitar, "ChartUninitialize", nameof(ReleaseGuitar), postfix: true);
            Install(hooks, drums, "ChartUninitialize", nameof(ReleaseDrums), postfix: true);
            Install(hooks, guitar, "ChartInitialize", nameof(PrepareGuitar));
            Install(hooks, drums, "ChartInitializeAsync", nameof(PrepareDrums));
        }
        catch (Exception error)
        {
            hooks.UnpatchSelf();
            log.LogWarning($"Extra band animations unavailable: {error.Message}");
        }
    }

    private static void ForgetBand(GameChart __instance)
    {
        var loaded = Volatile.Read(ref activeBand);
        if (loaded?.Source.Pointer == __instance.Pointer)
            Interlocked.CompareExchange(ref activeBand, null, loaded);
    }

    private static void PrepareGuitar(ChartGuitaristAnimationController __instance, ref VenueChartData __0)
        => PreparePerformer(__instance.Pointer, __instance._useRhythmTrack ? 1 : 0, ref __0);

    private static void PrepareDrums(ChartDrummerAnimationController __instance, ref VenueChartData __0)
        => PreparePerformer(__instance.Pointer, 2, ref __0);

    private static void PreparePerformer(IntPtr controller, int part, ref VenueChartData data)
    {
        var loaded = Volatile.Read(ref activeBand);
        if (loaded?.Band.Tracks[part] is not { } bytes || data?.Chart is not { } source
            || source.Pointer != loaded.Source.Pointer || data.GameplayType == GameplayType.Practice)
            return;

        GameChart stage = null;
        try
        {
            if (venueCharts.ContainsKey(controller)) return;
            stage = new GameChart(source.SyncTrack.Resolution);
            stage.SyncTrack.TempoMarkers.CopyFrom(source.SyncTrack.TempoMarkers);
            stage.SyncTrack.TimeSigs.CopyFrom(source.SyncTrack.TimeSigs);
            stage.BeatMap.AllBeats.CopyFrom(source.BeatMap.AllBeats);
            stage.BeatMap.RefreshCaches();
            stage._endTime = source.GetEndTime();
            stage._noteEndTime = source.GetNoteEndTime();
            fixed (byte* pointer = bytes)
            {
                var reader = new CompiledReader(pointer, bytes.Length);
                if (part == 2) stage.FourLaneDrums.LoadFromDat(reader, stage.SyncTrack);
                else (part == 1 ? stage.FiveFretRhythm : stage.FiveFretGuitar).LoadFromDat(reader, stage.SyncTrack);
            }
            // Replace only this controller's argument. Other performers, the
            // camera and all players still receive the original chart.
            var view = new VenueChartData { Chart = stage, GameplayType = data.GameplayType, LipSync = data.LipSync };
            venueCharts.Add(controller, stage);
            data = view;
        }
        catch (Exception error)
        {
            log.LogWarning($"Skipping extra band animation for part {part}: {error.Message}");
            if (stage is not null) DisposeVenueChart(stage);
        }
    }

    private static void ReleaseGuitar(ChartGuitaristAnimationController __instance)
        => ReleasePerformer(__instance.Pointer);

    private static void ReleaseDrums(ChartDrummerAnimationController __instance)
        => ReleasePerformer(__instance.Pointer);

    private static void ReleasePerformer(IntPtr controller)
    {
        if (venueCharts.Remove(controller, out var stage)) DisposeVenueChart(stage);
    }

    private static void DisposeVenueChart(GameChart stage)
    {
        try { stage.Dispose(); }
        catch (Exception error) { log.LogWarning($"Could not release band animation: {error.Message}"); }
    }
}
