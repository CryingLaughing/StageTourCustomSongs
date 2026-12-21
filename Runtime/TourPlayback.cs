using System;
using System.Collections.Concurrent;
using System.Threading;
using HarmonyLib;
using RebirthClient.Campaign.TourTimeline.SongSelection;
using RebirthClient.Common;
using RebirthClient.Common.Campaign;
using RebirthClient.Common.Loading;
using RebirthCommon.Engine.Desires;
using RebirthCommon.Info;
using RebirthCommon.Song;

namespace StageTourCustomSongs;

public sealed unsafe partial class CustomSongs
{
    // Tour reads multiple charts asynchronously to populate the note counts.
    // Only the chosen song may load the gameplay bank.
    private static readonly ConcurrentDictionary<string, byte> tourCards = new(StringComparer.Ordinal);

    private void InstallTour()
    {
        var patches = new Harmony(HarmonyId + ".tour");
        try
        {
            TourSongs.Install(patches);
            TourCandidates.Install(patches);
            TourLibraryPicker.Install(patches);
            Install(patches, typeof(SongSelectionSubMenu), nameof(SongSelectionSubMenu.ShowSongsList), nameof(ResetTourCards));
            Install(patches, typeof(SongSelectionItem), nameof(SongSelectionItem.Initialize), nameof(PrepareTourCard));
            Install(patches, typeof(SongSelectionSubMenu), nameof(SongSelectionSubMenu.OnInstrumentClicked), nameof(ChooseTourInstrument));
            Install(patches, typeof(DesireMaximumCrowd), nameof(DesireMaximumCrowd.IsValid), nameof(CheckCrowdDuration), postfix: true);
            Install(patches, typeof(SongSelectionSubMenu), nameof(SongSelectionSubMenu.UpdateSongPreview), nameof(PreviewTourSong), postfix: true);
            Install(patches, typeof(SongSelectionSubMenu), nameof(SongSelectionSubMenu.StopSongPreview), nameof(StopTourPreview));
            Install(patches, typeof(CampaignState), nameof(CampaignState.UnloadActiveTour), nameof(ResetTourCards));
        }
        catch (Exception error)
        {
            patches.UnpatchSelf();
            TourCandidates.Uninstall();
            TourSongs.Uninstall();
            Log.LogWarning($"Custom Tour songs are unavailable: {error.Message}");
        }
    }

    private static void ResetTourCards()
    {
        tourCards.Clear();
        if (Volatile.Read(ref selectedLocalSong)?.Type == GameplayType.Campaign)
            Volatile.Write(ref selectedLocalSong, null);
        StopTourPreview();
        QuickplayArtwork.ClearTourCovers();
    }

    private static void PrepareTourCard(SongEntry __0)
    {
        if (TourSongs.Allows(GlobalVariables.Tour) && IsSoloSession && IsCustomSong(__0?.Id))
            tourCards.TryAdd(__0.Id, 0);
    }

    private static bool CanReadTourChart(string id) => TourSongs.Active && tourCards.ContainsKey(id);

    private static void StopTourPreview() => Volatile.Write(ref previewRequest, null);

    private static void PreviewTourSong(SongSelectionSubMenu __instance, SongEntry __0)
    {
        if (__0?.Id is not { } id || !TourSongs.Allows(GlobalVariables.Tour) || !IsSoloSession
            || !Volatile.Read(ref published).TryGetValue(id, out var package))
            return;
        var source = __instance._songPreviewCancellation?.Pointer ?? IntPtr.Zero;
        if (source != IntPtr.Zero && !WasCanceled(source))
            Volatile.Write(ref previewRequest, new PreviewRequest(package, source));
    }

    private static void ChooseTourInstrument(SongSelectionSubMenu __instance, Instrument __0)
    {
        var tour = GlobalVariables.Tour;
        if (TourSongs.Allows(tour))
            SetTourSelection(__instance._selectedSong?.Id, __0, tour.Difficulty);
    }

    // The native goal can require more time at full energy than the song
    // contains. Let the game choose another goal, including on a reroll.
    private static void CheckCrowdDuration(DesireMaximumCrowd __instance, ref bool __result)
    {
        if (!__result || !TourSongs.Active ||
            Volatile.Read(ref selectedLocalSong) is not { Type: GameplayType.Campaign, Package: var package })
            return;
        var length = package.GameplayEndMs is > 0 ? package.GameplayEndMs.Value : package.RecordingLengthMs;
        if (length > 0 && __instance.Threshold.Value > length * 1000L)
            __result = false;
    }

    private static void BindTourGameplay(GameplayParameters parameters)
    {
        Volatile.Write(ref selectedLocalSong, null);
        var tour = GlobalVariables.Tour;
        if (!TourSongs.Allows(tour) || parameters.Song is { } song && song.Id != tour.CurrentSong?.Id)
            return;
        RestoreTourSong(tour);
    }

    internal static void RestoreTourSong(Tour tour)
    {
        if (tour.CurrentSong?.Id is not { } id || !IsCustomSong(id)) return;
        var choice = tour.GetInstrumentSelection();
        SetTourSelection(id, choice.Instrument, choice.Difficulty);
    }

    private static void SetTourSelection(string id, Instrument instrument, Difficulty difficulty)
    {
        LocalSelection selection = null;
        if (id is not null && IsSoloSession && Volatile.Read(ref published).TryGetValue(id, out var package)
            && HasTier(package, instrument, difficulty))
        {
            var powers = package.Power?.Select(new[] { (PowerTrack(instrument), PowerTier(difficulty)) });
            selection = new LocalSelection(package, GameplayType.Campaign, powers);
        }
        Volatile.Write(ref selectedLocalSong, selection);
    }
}
