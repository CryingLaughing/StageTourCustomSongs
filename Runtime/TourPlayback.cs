using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using RebirthClient.Common.Progression;
using HarmonyLib;
using RebirthClient.Campaign.TourTimeline.SongSelection;
using RebirthClient.Common;
using RebirthClient.Common.Campaign;
using RebirthClient.Common.Loading;
using RebirthClient.Common.Menu.Dialogs;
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
            Install(patches, typeof(ProgressionTracker), nameof(ProgressionTracker.AddTourSongXp), nameof(AllowTourSongXp));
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

    // FinishSong applies campaign rewards separately. Only skip its profile XP award.
    private static bool AllowTourSongXp()
    {
        if (CustomSongXp || !TourSongs.Active) return true;
        var tour = GlobalVariables.Tour;
        return !TourSongs.Allows(tour) || !QuickplayCatalog.IsKnownCustom(tour.CurrentSong?.Id);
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

    // Only check files for the player's choice, never for the entire candidate pool.
    internal static bool TourAudioAvailable(string id)
    {
        if (!Volatile.Read(ref published).TryGetValue(id, out var package) || !File.Exists(package.ChartPath))
            return false;
        try
        {
            return package.OriginalAudio is null ? File.Exists(package.AudioPath) : MissingRequiredAudio(package, false) is null;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            log.LogWarning($"Could not check the audio for '{id}': {error.Message}");
            return false;
        }
    }

    private static bool ChooseTourInstrument(SongSelectionSubMenu __instance, Instrument __0)
    {
        var tour = GlobalVariables.Tour;
        var id = __instance._selectedSong?.Id;
        if (IsCustomSong(id))
        {
            if (!TourSongs.Allows(tour) || !HasCustomDifficulty(id, __0, tour.Difficulty))
                return false;
            if (!TourAudioAvailable(id))
            {
                var dialogs = UnityEngine.Object.FindObjectOfType<DialogManager>();
                if (dialogs && !dialogs.IsDialogOpen)
                    dialogs.SpawnSimpleDialog("Song unavailable", "Reconnect the song drive or restore the chart and audio, then try again.");
                return false;
            }
        }
        if (TourSongs.Allows(tour))
            SetTourSelection(id, __0, tour.Difficulty);
        return true;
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
        RestoreTourSong(tour, loadingGameplay: true);
    }

    internal static void RestoreTourSong(Tour tour, bool loadingGameplay = false)
    {
        if (tour.CurrentSong?.Id is not { } id || !IsCustomSong(id)) return;
        var choice = tour.GetInstrumentSelection();
        SetTourSelection(id, choice.Instrument, choice.Difficulty, loadingGameplay);
    }

    private static void SetTourSelection(string id, Instrument instrument, Difficulty difficulty, bool loadingGameplay = false)
    {
        LocalSelection selection = null;
        if (id is not null && IsSoloSession && Volatile.Read(ref published).TryGetValue(id, out var package)
            && HasTier(package, instrument, difficulty))
        {
            var powers = package.Power?.Select(new[] { (PowerTrack(instrument), PowerTier(difficulty)) });
            selection = new LocalSelection(package, GameplayType.Campaign, powers, loadingGameplay,
                PowerTrack(instrument) == 6 ? PowerTier(difficulty) : -1);
        }
        Volatile.Write(ref selectedLocalSong, selection);
    }
}
