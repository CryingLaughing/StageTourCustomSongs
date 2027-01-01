using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP.Hook;
using HarmonyLib;
using Il2CppInterop.Runtime;
using RebirthClient.Campaign.NewTourMenu;
using RebirthClient.Campaign.OverviewMenu;
using RebirthClient.Common;
using RebirthClient.Common.Campaign;
using RebirthClient.Common.Campaign.Serialization;
using RebirthClient.Common.Integration;
using RebirthCommon.Info;
using RebirthCommon.Song;
using NativeReader = Il2CppSystem.Text.Json.Utf8JsonReader;

namespace StageTourCustomSongs;

internal static class TourSongs
{
    private static readonly ManualLogSource Log = BepInEx.Logging.Logger.CreateLogSource("Custom Songs Tour");
    private sealed record Choice(int Slot, CampaignType Type, bool Include);

    private static TourLibraryStore library;
    private static IntPtr setupMenu;
    private static Choice confirmed;
    private static Tour active;
    [ThreadStatic] private static TourRun restoring;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr ReadId(IntPtr converter, IntPtr reader, IntPtr type, IntPtr options, IntPtr method);
    private static readonly ReadId ReadCallback = ReadSong;
    private static INativeDetour readerHook;
    private static ReadId originalRead;
    private static IntPtr getString;

    internal static bool IncludeCustoms { get; set; }
    internal static bool Active => Volatile.Read(ref active) is not null;
    internal static bool PrepareRatings => Active || setupMenu != IntPtr.Zero || confirmed is { Include: true };
    internal static bool Allows(Tour tour)
        => tour is not null && Volatile.Read(ref active)?.Pointer == tour.Pointer;

    internal static void Install(Harmony patches)
    {
        library = new TourLibraryStore(CustomSongs.DataRoot, Log.LogWarning);
        IncludeCustoms = library.LastChoice;
        patches.Patch(AccessTools.DeclaredMethod(typeof(OverviewMenu), nameof(OverviewMenu.ContinueTour)),
            prefix: new HarmonyMethod(typeof(TourSongs), nameof(CanContinue)));
        patches.Patch(AccessTools.DeclaredMethod(typeof(CampaignState), nameof(CampaignState.StartTourActivity)),
            prefix: new HarmonyMethod(typeof(TourSongs), nameof(Started)));
        patches.Patch(AccessTools.DeclaredMethod(typeof(CampaignState), nameof(CampaignState.EndTourActivity)),
            postfix: new HarmonyMethod(typeof(TourSongs), nameof(Ended)));
        patches.Patch(AccessTools.DeclaredMethod(typeof(TourContainer), nameof(TourContainer.Load)),
            prefix: new HarmonyMethod(typeof(TourSongs), nameof(BeginLoad)),
            postfix: new HarmonyMethod(typeof(TourSongs), nameof(Loaded)),
            finalizer: new HarmonyMethod(typeof(TourSongs), nameof(EndLoad)));

        // The game's converter takes an unboxed Utf8JsonReader by reference.
        // Resolve only the current song during an opted-in tour's deserialisation.
        getString = IL2CPP.il2cpp_class_get_method_from_name(Il2CppClassPointerStore<NativeReader>.NativeClassPtr,
            nameof(NativeReader.GetString), 0);
        var read = IL2CPP.il2cpp_class_get_method_from_name(Il2CppClassPointerStore<SongEntryIdConverter>.NativeClassPtr,
            nameof(SongEntryIdConverter.Read), 3);
        if (getString == IntPtr.Zero || read == IntPtr.Zero || Marshal.ReadIntPtr(read) == IntPtr.Zero)
            throw new MissingMethodException("The game's Tour song reader is unavailable.");
        readerHook = INativeDetour.CreateAndApply(Marshal.ReadIntPtr(read), ReadCallback, out originalRead);
    }

    internal static void Uninstall()
    {
        Volatile.Write(ref active, null);
        confirmed = null;
        setupMenu = IntPtr.Zero;
        readerHook?.Dispose();
        readerHook = null;
    }

    private static bool Supported(CampaignType type) => type is CampaignType.Shred or CampaignType.Beats;

    // Enhancement reuses the solo slot numbers but switches the active save
    // paths for both couch and private co-op. Keep solo choices tied to solo saves.
    private static bool UsingCoopFiles(int slot)
    {
        if (!CustomSongs.EnhancementLoaded || CampaignState._tourSavePaths is not { } paths
            || (uint)slot >= paths.Length || paths[slot] is not { } path)
            return false;
        var file = Path.GetFileName(path);
        return file.StartsWith("coop-", StringComparison.OrdinalIgnoreCase)
            || file.StartsWith("couch-", StringComparison.OrdinalIgnoreCase);
    }

    private static TourRun Identify(Tour tour)
        => new((int)tour.CampaignType, tour._startingSeed, (int)tour.Difficulty, tour.Stats.TourSize);

    internal static bool BeginSetup(NewTourMenu menu)
    {
        CancelSetup();
        if (!menu || GlobalVariables.Campaign is not { } campaign || !Supported(campaign.Type)
            || UsingCoopFiles(campaign.SelectedSaveSlot) || CustomSongs.LocalQuickplayCatalog is null)
            return false;
        setupMenu = menu.Pointer;
        IncludeCustoms = library.LastChoice;
        return true;
    }

    internal static void CancelSetup()
    {
        confirmed = null;
        setupMenu = IntPtr.Zero;
        IncludeCustoms = false;
    }

    internal static void FinishSetup(NewTourMenu menu)
    {
        if (!menu || menu.Pointer != setupMenu || GlobalVariables.Campaign is not { } campaign
            || !Supported(campaign.Type))
            return;
        setupMenu = IntPtr.Zero;
        confirmed = new Choice(campaign.SelectedSaveSlot, campaign.Type, IncludeCustoms);
    }

    private static void Started(Tour __0)
    {
        // The game calls this for both new and resumed runs. A load has
        // already restored its own choice before the current chart loads.
        var choice = confirmed;
        confirmed = null;
        var campaign = GlobalVariables.Campaign;
        if (campaign is not null && UsingCoopFiles(campaign.SelectedSaveSlot))
        {
            Volatile.Write(ref active, null);
            return;
        }
        if (__0 is null || !Supported(__0.CampaignType) || campaign is null
            || choice is null || choice.Slot != campaign.SelectedSaveSlot || choice.Type != __0.CampaignType)
        {
            if (!Allows(__0)) Volatile.Write(ref active, null);
            return;
        }
        Volatile.Write(ref active, null);
        if (library.Start(choice.Slot, Identify(__0), choice.Include) && choice.Include)
            Volatile.Write(ref active, __0);
    }

    private static void Ended(Tour __0, ActivityOutcome __1)
    {
        if (!Allows(__0)) return;
        Volatile.Write(ref active, null);
        // Simply unloading a resumable run also reports Abandoned.
        if (GlobalVariables.Campaign is { } campaign && !UsingCoopFiles(campaign.SelectedSaveSlot))
            library.End(campaign.SelectedSaveSlot, resumable: __1 == ActivityOutcome.Abandoned);
    }

    private static bool CanContinue(OverviewMenu __instance)
    {
        var campaign = GlobalVariables.Campaign;
        if (campaign is null || !Supported(campaign.Type)) return true;
        var slot = campaign.SelectedSaveSlot;
        if (UsingCoopFiles(slot)) return true;
        var run = library.Find(slot, (int)campaign.Type);
        if (CampaignState._tourSavePaths is not { } paths || (uint)slot >= paths.Length
            || library.SelectedSong(paths[slot]) is not { } selected)
            return true;

        var matched = run != null && selected.Matches(run, campaign.Type.ToString(), ((Difficulty)run.Difficulty).ToString());
        var id = selected.CurrentSong;
        if (matched && CustomSongs.IsCustomSong(id) && CustomSongs.LocalQuickplayCatalog?[id] is not null
            && (!Enum.TryParse<Instrument>(selected.CurrentInstrument, out var part)
                || CustomSongs.HasCustomDifficulty(id, part, (Difficulty)run.Difficulty))
            && CustomSongs.TourAudioAvailable(id))
            return true;

        var dialogs = __instance._menuManager?._dialogManager;
        if (dialogs && !dialogs.IsDialogOpen)
            dialogs.SpawnSimpleDialog("Song unavailable", matched
                ? "This Tour is saved. Reconnect the song drive or restore the selected chart and audio to continue."
                : "This Tour is saved. Restore the matching Tour Libraries.json file from your Custom Songs data to continue.");
        return false;
    }

    private static void BeginLoad(TourContainer __instance)
    {
        restoring = null;
        var campaign = GlobalVariables.Campaign;
        if (campaign?._tourContainer?.Pointer != __instance.Pointer) return;
        confirmed = null;
        Volatile.Write(ref active, null);
        if (Supported(campaign.Type) && !UsingCoopFiles(campaign.SelectedSaveSlot))
            restoring = library.Find(campaign.SelectedSaveSlot, (int)campaign.Type);
    }

    private static void Loaded(TourContainer __instance, bool __result)
    {
        if (__result && restoring is not null && __instance.Tour is { Stats: not null } tour
            && Identify(tour) == restoring)
        {
            Volatile.Write(ref active, tour);
            CustomSongs.RestoreTourSong(tour);
        }
    }

    private static Exception EndLoad(Exception __exception)
    {
        restoring = null;
        return __exception;
    }

    private static unsafe IntPtr ReadSong(IntPtr converter, IntPtr reader, IntPtr type, IntPtr options, IntPtr method)
    {
        if (restoring is not null && reader != IntPtr.Zero)
        {
            try
            {
                // GetString reads the current token without advancing the reader.
                var exception = IntPtr.Zero;
                var text = IL2CPP.il2cpp_runtime_invoke(getString, reader, null, ref exception);
                if (exception == IntPtr.Zero && text != IntPtr.Zero)
                {
                    var id = IL2CPP.Il2CppStringToManaged(text);
                    if (CustomSongs.IsCustomSong(id) && CustomSongs.LocalQuickplayCatalog?[id] is { } song)
                        return song.Pointer;
                }
            }
            catch (Exception error) { Log.LogWarning($"Could not restore a custom Tour song: {error.Message}"); }
        }
        return originalRead(converter, reader, type, options, method);
    }
}
