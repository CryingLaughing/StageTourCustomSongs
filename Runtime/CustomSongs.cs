using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using BepInEx.Unity.IL2CPP.Hook;
using FMOD;
using FMOD.Studio;
using FMODUnity;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using RebirthClient.Common;
using RebirthClient.Common.Achievements;
using RebirthClient.Common.Audio;
using RebirthClient.Common.Cosmetics;
using RebirthClient.Common.Loading;
using RebirthClient.Common.Players;
using RebirthClient.Common.Players.Network;
using RebirthClient.Common.Playlists;
using RebirthClient.Common.Progression;
using RebirthClient.Common.Song;
using RebirthClient.Gameplay;
using RebirthClient.Menu;
using RebirthClient.Menu.DifficultySelect;
using RebirthClient.Venues.Common;
using RebirthCommon.Engine;
using RebirthCommon.Engine.Stats;
using RebirthCommon.Info;
using RebirthCommon.IO.Native;
using RebirthCommon.Song;
using RebirthCommon.Utils;
using UnityEngine;
using UnityEngine.SceneManagement;
using GameCancellation = Il2CppSystem.Threading.CancellationToken;
using GameChart = RebirthCommon.Parsing.Chart;
using VanillaMusicLibrary = RebirthClient.Menu.MusicLibrary.MusicLibrary;

namespace StageTourCustomSongs;

[BepInPlugin("local.stagetour.customsongs", "Stage Tour Custom Songs", "0.6.39")]
[BepInDependency(EnhancementId, BepInDependency.DependencyFlags.SoftDependency)]
[BepInDependency(CustomChartsId, BepInDependency.DependencyFlags.SoftDependency)]
public sealed unsafe partial class CustomSongs : BasePlugin
{
    private const string EnhancementId = "com.stagetour.enhancementmod";
    private const string CustomChartsId = "com.stagetour.customcharts";
    internal static bool EnhancementLoaded { get; private set; }
    private const int MaxManifestBytes = 1024 * 1024;
    private const string HarmonyId = "local.stagetour.customsongs";
    internal static string DataRoot { get; private set; }
    private static readonly Regex SongId = new("^[a-z0-9][a-z0-9_-]{0,63}$", RegexOptions.CultureInvariant);

    // Native callbacks can outlive a menu. Keep one proxy per song ID for this
    // process, without retaining every package generation that opened it.
    private static readonly Dictionary<string, SongNode> SongNodes = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<IntPtr, string> Nodes = new();
    private static readonly ConcurrentDictionary<IntPtr, Package> AudioHandles = new();
    private static readonly ConcurrentDictionary<IntPtr, (Package Song, PerformanceBand Band, LocalSelection Owner)> ChartBuffers = new();
    private const EVENT_CALLBACK_TYPE SongCallbacks = EVENT_CALLBACK_TYPE.CREATE_PROGRAMMER_SOUND
        | EVENT_CALLBACK_TYPE.DESTROY_PROGRAMMER_SOUND | EVENT_CALLBACK_TYPE.DESTROYED;
    private static readonly ConcurrentDictionary<IntPtr, OriginalAudioSession> OriginalEvents = new();
    private static readonly object fmodCallbacksLock = new();
    private static Dictionary<string, Package> discovered = new(StringComparer.Ordinal);
    private static Dictionary<string, Package> published = new(StringComparer.Ordinal);
    private static Dictionary<string, string> rowCredits = new(StringComparer.Ordinal);
    private static RatingSort mergingRatingCatalog;
    private static ManualLogSource log;
    private static PersonalBestStore personalBests;
    private static PersonalBestStore bandBests;
    private static PersonalBestStore judgementsBests;
    private static int mainThread;
    private static SongContainer localCatalog;
    private static LocalSelection selectedLocalSong;
    private static PreviewRequest previewRequest;
    private static VanillaMusicLibrary visibleLibrary;
    private static byte[][] originalManifests;
    [ThreadStatic] private static bool loadingMergedManifest;
    [ThreadStatic] private static bool refreshInProgress;
    [ThreadStatic] private static bool refreshFailed;
    [ThreadStatic] private static Dictionary<string, Package> refreshResult;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr ChartLoader(IntPtr result, IntPtr node, IntPtr cancellationSource, IntPtr method);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr SongChartDecoder(IntPtr id, IntPtr fileData, IntPtr cancellationSource, IntPtr method);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr AudioLoader(IntPtr node, IntPtr cancellationSource, IntPtr method);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte CancellationCheck(IntPtr* source, IntPtr method);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr BankLoader(IntPtr song, float speed, IntPtr cancellationSource, IntPtr excluded, IntPtr method);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr PerformanceStarter(IntPtr result, IntPtr instance, IntPtr players, IntPtr method);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void AnalyticsSubmitter(IntPtr instance, IntPtr players, IntPtr parameters, IntPtr stats, IntPtr method);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr RoomUpdater(IntPtr result, IntPtr instance, IntPtr parameters, IntPtr method);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte OnlinePlaySender(IntPtr instance, IntPtr player, int playerIndex, IntPtr playData, IntPtr method);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate RESULT FmodEventCallback(EVENT_CALLBACK_TYPE type, IntPtr instance, IntPtr parameters);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate RESULT SetFmodEventCallback(IntPtr instance, FmodEventCallback callback, EVENT_CALLBACK_TYPE mask);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate RESULT ReleaseFmodSound(IntPtr sound);

    private static readonly ChartLoader CustomChartLoader = LoadChartBytes;
    private static readonly SongChartDecoder CustomSongChartDecoder = DecodeSongChart;
    private static readonly AudioLoader CustomAudioLoader = LoadAudio;
    private static readonly BankLoader CustomBankLoader = LoadBank;
    private static readonly PerformanceStarter LocalPerformanceStarter = StartPerformanceServer;
    private static readonly AnalyticsSubmitter LocalAnalyticsSubmitter = SubmitAnalytics;
    private static readonly OnlinePlaySender LocalOnlinePlaySender = SendOnlinePlayData;
    private static readonly FmodEventCallback OriginalAudioCallback = HandleOriginalAudioEvent;
    private static INativeDetour chartDetour;
    private static INativeDetour songChartDetour;
    private static INativeDetour audioDetour;
    private static INativeDetour bankDetour;
    private static INativeDetour performanceDetour;
    private static INativeDetour analyticsDetour;
    private static INativeDetour onlinePlayDetour;
    private static readonly List<INativeDetour> RoomDetours = new();
    private static readonly List<RoomUpdater> RoomCallbacks = new();
    private static ChartLoader originalChart;
    private static SongChartDecoder originalSongChart;
    private static AudioLoader originalAudio;
    private static BankLoader originalBank;
    private static PerformanceStarter originalPerformance;
    private static AnalyticsSubmitter originalAnalytics;
    private static OnlinePlaySender originalOnlinePlay;
    private static CancellationCheck cancellationCheck;
    private static IntPtr cancellationMethod;
    private static SetFmodEventCallback setFmodCallback;
    private static ReleaseFmodSound releaseFmodSound;

    public override void Load()
    {
        // A new metadata hash alone does not establish incompatibility.
        const string currentMetadata = "E9E01F31CA0AF259D01011807E8199A9AB757457D3EDD4D28BA2226DB2B2C72D";
        const string previousMetadata = "1CB0943B680B5D9E221CDA6E0ED21D92363B72A1001631306C59F1A1F79629C3";
        try
        {
            var path = Path.Combine(Paths.GameRootPath, "StageTour_Data", "il2cpp_data", "Metadata", "global-metadata.dat");
            using var metadata = File.OpenRead(path);
            using var sha = SHA256.Create();
            var actual = Convert.ToHexString(sha.ComputeHash(metadata));
            // Optional dependencies run first. Check the loader's registry, not filenames.
            var plugins = IL2CPPChainloader.Instance.Plugins;
            EnhancementLoaded = plugins.ContainsKey(EnhancementId);
            bool conflict = plugins.ContainsKey(CustomChartsId);
            bool untested = actual != currentMetadata && actual != previousMetadata;
            if (untested)
                Log.LogWarning($"Custom Songs is untested on this STAGE TOUR build ({actual}).");
            if (untested || EnhancementLoaded || conflict)
                BuildWarning.Install(Log, untested, conflict);
            if (conflict)
            {
                Log.LogWarning("Stage Tour Custom Charts detected. Custom Songs has been disabled for this session. Remove Stage Tour Custom Charts and restart the game to use Custom Songs.");
                return;
            }
            reusePreviews = actual == currentMetadata;
            LoadSupportedGame();
        }
        catch (Exception error)
        {
            Log.LogError($"Custom Songs could not start. Check your installation and mod version. {error}");
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void LoadSupportedGame()
    {
        log = Log;
        mainThread = Environment.CurrentManagedThreadId;
        var dataOverride = Environment.GetEnvironmentVariable("STAGETOUR_CUSTOMSONGS_DATA");
        var dataDirectory = Config.Bind("Storage", "DataDirectory", string.Empty,
            "Custom song index and folder settings. Relative paths start in the game directory. Leave blank for per-user storage.").Value;
        customSongXp = Config.Bind("Progression", "CustomSongXP", true,
            "Earn profile XP from custom songs, including in Tour. Does not affect scores or Tour progress.");
        var dataLocation = string.IsNullOrWhiteSpace(dataOverride) ? dataDirectory : dataOverride;
        DataRoot = string.IsNullOrWhiteSpace(dataLocation)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "STAGE TOUR", "Custom Songs")
            : Path.GetFullPath(dataLocation, Paths.GameRootPath);
        QuickplayCatalog.BindPreferences(Config);
        personalBests = new PersonalBestStore(DataRoot, log);
        bandBests = new PersonalBestStore(DataRoot, log, band: true);
        judgementsBests = new PersonalBestStore(DataRoot, log, GameplayMode.Judgements);
        QuickplayRatings.BeginRestore(Paths.GameRootPath, DataRoot);
        NativeCustomSetlists.BeginLibraryMetadata(DataRoot);
        discovered = Discover(Path.Combine(DataRoot, "CustomSongs"));

        var plugins = IL2CPPChainloader.Instance.Plugins;
        var location = plugins.TryGetValue(HarmonyId, out var info) ? info.Location : typeof(CustomSongs).Assembly.Location;
        var directory = string.IsNullOrEmpty(location) ? Paths.PluginPath : Path.GetDirectoryName(location);
        OpusAudio.Configure(directory);
        var patches = new Harmony(HarmonyId);
        try
        {
            Install(patches, typeof(SongContainer), nameof(SongContainer.LoadSongs), nameof(LoadSongs));
            Install(patches, typeof(SongManager), nameof(SongManager.GetSongNode), nameof(GetSongNode));
            Install(patches, typeof(SongNode), "_Dispose", nameof(DisposeNode));
            Install(patches, typeof(AssetLoading), nameof(AssetLoading.FreeAsset), nameof(FreeChart));
            Install(patches, typeof(AssetLoading), nameof(AssetLoading.ReadReencryption), nameof(ReadAudio));
            Install(patches, typeof(AssetLoading), nameof(AssetLoading.CloseReencryption), nameof(CloseAudio));
            Install(patches, typeof(VanillaMusicLibrary), "OnEnable", nameof(LibraryEnabled), postfix: true);
            Install(patches, typeof(VanillaMusicLibrary), "OnDisable", nameof(LibraryDisabled));
            Install(patches, typeof(DifficultySelect), "StartGame", nameof(CanStartGame));
            Install(patches, typeof(GameplayManager), nameof(GameplayManager.GetInstrumentSelection),
                nameof(ApplyPlaylistDifficulty), postfix: true);
            Install(patches, typeof(LoadingRoutineHelpers), nameof(LoadingRoutineHelpers.EnqueueGameplayScene), nameof(BindGameplaySong));
            Install(patches, typeof(LipSyncController), nameof(LipSyncController.ChartUpdate), nameof(UpdateLipSync));
            Install(patches, typeof(GameplayManager), "SaveReplayAndStats", nameof(SaveReplayAndStats));
            Install(patches, typeof(ProgressionTracker), nameof(ProgressionTracker.UpdateSongStats), nameof(UpdateSongStats));
            Install(patches, typeof(CosmeticsManager), nameof(CosmeticsManager.ApplyResultStats), nameof(ApplyResultStats));
            Install(patches, typeof(AchievementManager), nameof(AchievementManager.ApplyResultStats), nameof(ApplyResultStats));
            Install(patches, typeof(SocialManager), nameof(SocialManager.SendFinalResultStats), nameof(SendFinalResultStats));
            Install(patches, typeof(SocialManager), nameof(SocialManager.SetPresence), nameof(SanitizePresence));
            NativeCustomPractice.Install(patches);

            // These IL2CPP methods receive the cancellation struct in a register. Chart loading also
            // returns a 16-byte span via a caller-provided buffer. Use their native ABI directly.
            cancellationMethod = FindNativeMethod<GameCancellation>("get_IsCancellationRequested", 0);
            cancellationCheck = Marshal.GetDelegateForFunctionPointer<CancellationCheck>(Marshal.ReadIntPtr(cancellationMethod));
            chartDetour = INativeDetour.CreateAndApply(NativeAddress<SongNode>("LoadSongDatFile", 1), CustomChartLoader, out originalChart);
            songChartDetour = INativeDetour.CreateAndApply(NativeAddress<SongNode>(nameof(SongNode.LoadChart), 3),
                CustomSongChartDecoder, out originalSongChart);
            audioDetour = INativeDetour.CreateAndApply(NativeAddress<SongNode>("LoadAudioFile", 1), CustomAudioLoader, out originalAudio);
            var bankClass = IL2CPP.GetIl2CppClass("RebirthClient.Common.dll", "RebirthClient.Common.Audio", "BankSongAudio");
            var bankMethod = FindNativeMethod(bankClass, typeof(BankSongAudio).FullName, "Load", 4);
            if (reusePreviews) InstallBankPreviews();
            bankDetour = INativeDetour.CreateAndApply(Marshal.ReadIntPtr(bankMethod), CustomBankLoader, out originalBank);
            // Enhancement uses Harmony on these two methods. Keep both mods' submission
            // checks in the same patch chain instead of detouring its generated code.
            if (EnhancementLoaded)
            {
                Install(patches, typeof(GameplayManager), "StartPerformanceServer", nameof(AllowPerformanceStart));
                Install(patches, typeof(GameplayAnalyticsReporter), "TrySubmit", nameof(AllowAnalytics));
            }
            else
            {
                performanceDetour = INativeDetour.CreateAndApply(NativeAddress<GameplayManager>("StartPerformanceServer", 1),
                    LocalPerformanceStarter, out originalPerformance);
                analyticsDetour = INativeDetour.CreateAndApply(NativeAddress<GameplayAnalyticsReporter>("TrySubmit", 3),
                    LocalAnalyticsSubmitter, out originalAnalytics);
            }
            onlinePlayDetour = INativeDetour.CreateAndApply(NativeAddress<GameplayManager>("SendOnlinePlayData", 3),
                LocalOnlinePlaySender, out originalOnlinePlay);
            BlockCustomRoomUpdate(nameof(SocialManager.SetRoomStateToDifficultySelect));
            BlockCustomRoomUpdate(nameof(SocialManager.SetRoomStateToGameplay));
            BlockCustomRoomUpdate(nameof(SocialManager.SetRoomStateToResults));
            if (!Application.isBatchMode)
                InstallMenus(patches, directory);
        }
        catch
        {
            foreach (var detour in RoomDetours)
                detour.Dispose();
            RoomDetours.Clear();
            RoomCallbacks.Clear();
            onlinePlayDetour?.Dispose();
            analyticsDetour?.Dispose();
            performanceDetour?.Dispose();
            factoryHook?.Dispose();
            bankDetour?.Dispose();
            audioDetour?.Dispose();
            songChartDetour?.Dispose();
            chartDetour?.Dispose();
            patches.UnpatchSelf();
            throw;
        }

        Log.LogInfo($"Found {discovered.Count} custom song package(s).");
    }

    private void InstallMenus(Harmony patches, string directory)
    {
        InstallBandAnimations();
        InstallPerformanceCameras();
        SongImporter.PluginDirectory = directory;
        LibraryMenu.Configure(Log);
        SettingsEntry.Install(patches, LibraryMenu.Open, () => LibraryMenu.IsOpen, LibraryMenu.Navigate,
            LibraryMenu.Confirm, LibraryMenu.Back, LibraryMenu.CloseSettingsPane);
        var quickplayPatches = new Harmony(HarmonyId + ".quickplay");
        try
        {
            QuickplayText.Install(quickplayPatches);
            QuickplayInstruments.Install(quickplayPatches);
            QuickplayInstrumentPicker.Install(quickplayPatches);
            QuickplayArtwork.Install(quickplayPatches);
            QuickplayCatalog.Install(quickplayPatches);
            QuickplaySearch.Configure(Config);
            InstallMenuMusic();
            QuickplayEntry.Install(quickplayPatches);
            AddComponent<LibraryMenu>();
            InstallTour();
            var ratingPatches = new Harmony(HarmonyId + ".ratings");
            try
            {
                QuickplayRatings.Install(ratingPatches, Paths.GameRootPath, DataRoot, Log);
                AddComponent<QuickplayRatingDriver>();
            }
            catch (Exception error)
            {
                QuickplayRatings.Disable();
                ratingPatches.UnpatchSelf();
                Log.LogWarning($"Native custom chart ratings are unavailable: {error.Message}");
            }
            var bestPatches = new Harmony(HarmonyId + ".personal-bests");
            try { QuickplayPersonalBests.Install(bestPatches); }
            catch (Exception error)
            {
                bestPatches.UnpatchSelf();
                Log.LogWarning($"Quickplay personal bests are unavailable: {error.Message}");
            }
            var playlistPatches = new Harmony(HarmonyId + ".playlists");
            try { NativeCustomSetlists.Install(playlistPatches); }
            catch (Exception error)
            {
                NativeCustomSetlists.Uninstall();
                playlistPatches.UnpatchSelf();
                Log.LogWarning($"Local Quickplay playlists are unavailable: {error.Message}");
            }
        }
        catch
        {
            QuickplayCatalog.Uninstall();
            QuickplayArtwork.Uninstall();
            QuickplayInstrumentPicker.Uninstall();
            quickplayPatches.UnpatchSelf();
            throw;
        }
    }

    public static int RefreshLibrary() => ApplyLibrary(null);

    private static int ApplyLibrary(Dictionary<string, Package> prepared, Dictionary<string, Package> comparedWith = null)
    {
        if (Environment.CurrentManagedThreadId != mainThread)
            throw new InvalidOperationException("Refresh the song library on the game's main thread.");
        if (!CanRefreshAtMenu())
            throw new InvalidOperationException("Return to the main menu before refreshing songs.");
        var count = RebuildCatalog(prepared, comparedWith);
        QuickplayCatalog.Refresh();
        return count;
    }

    private static bool CanRefreshAtMenu() => GlobalVariables.Songs?.Cache is not null
        && GlobalVariables.LoadingManager is not null && !GlobalVariables.LoadingManager.IsLoading
        && SceneManager.GetSceneByBuildIndex((int)SceneIndex.Menu).isLoaded
        && !SceneManager.GetSceneByBuildIndex((int)SceneIndex.Gameplay).isLoaded
        && !SceneManager.GetSceneByBuildIndex((int)SceneIndex.Results).isLoaded
        && !SceneManager.GetSceneByBuildIndex((int)SceneIndex.Campaign).isLoaded;

    internal static bool IsOnQuickplayLibrary => CanRefreshAtMenu()
        && QuickplayCatalog.TryGetLocalQuickplayMode(visibleLibrary, out _);

    internal static bool IsOnLocalSongLibrary => CanRefreshAtMenu() && QuickplayCatalog.IsPlayableLibrary(visibleLibrary);

    internal static SongContainer LocalQuickplayCatalog => Volatile.Read(ref localCatalog);

    internal static bool IsCustomSong(string id) => id is not null && Volatile.Read(ref published).ContainsKey(id);

    internal static bool IsHiddenCopy(string id) => IsHiddenCopy(Volatile.Read(ref published), id);

    private static bool IsHiddenCopy(Dictionary<string, Package> songs, string id)
        => songs.TryGetValue(id, out var package) && package.IdenticalIds is { Length: > 0 } ids
            && ids[0] != id && songs.ContainsKey(ids[0]);

    internal static string RowCredit(string id)
        => id != null && Volatile.Read(ref rowCredits).TryGetValue(id, out var name) ? name : null;

    internal static string ChartAuthor(string id)
        => id != null && Volatile.Read(ref published).TryGetValue(id, out var song) ? song.Author : null;

    internal static SearchMetadata? SearchDetails(string id)
    {
        if (id == null || !Volatile.Read(ref published).TryGetValue(id, out var package)) return null;
        var song = package.Entry["Song"];
        return new SearchMetadata(id, song["Name"]?.ToString(), song["Artist"]?.ToString(),
            song["Album"]?.ToString(), package.Author, song["Genre"]?.ToString(), true);
    }

    private static void PublishLibrary(SongContainer catalog, Dictionary<string, Package> songs)
    {
        var credits = ChartCredits.ForRows(songs.Values.Where(p => !IsHiddenCopy(songs, p.Id))
            .Select(p => (p.Id, p.Entry["Song"]["Name"].GetValue<string>(),
                p.Entry["Song"]["Artist"].GetValue<string>(), p.Author)));
        localCatalog = catalog;
        Volatile.Write(ref rowCredits, credits);
        Volatile.Write(ref published, songs);
    }

    internal static bool HasCustomPart(string id, Instrument instrument)
        => id is not null && Volatile.Read(ref published).TryGetValue(id, out var package)
            && GetPartDifficulties(package, instrument) is not null;

    internal static bool HasCustomVocalRating(string id)
        => id is not null && Volatile.Read(ref published).TryGetValue(id, out var package)
            && (package.HasVocalRating || QuickplayRatings.TryGetRating(id, Instrument.Vocals, Difficulty.Expert, out _));

    private static bool HasTier(Package package, Instrument instrument, Difficulty difficulty)
        => GetPartDifficulties(package, instrument) is { } tiers && (instrument == Instrument.Vocals
            ? NativeCustomVocals.IsQuickplayDifficulty(difficulty) : tiers[difficulty.ToString()] is not null);

    internal static bool HasCustomDifficulty(string id, Instrument instrument, Difficulty difficulty)
        => id is not null && Volatile.Read(ref published).TryGetValue(id, out var package)
            && HasTier(package, instrument, difficulty);

    internal static bool TryGetPersonalBest(string id, Instrument instrument, Difficulty? difficulty, GameplayMode mode,
        out PersonalBest result)
    {
        result = default;
        var songs = Volatile.Read(ref published);
        if (mode is not (GameplayMode.Standard or GameplayMode.Judgements)
            || id is null || !songs.TryGetValue(id, out var package)
            || (instrument == Instrument.Band
                ? difficulty is not null || mode != GameplayMode.Standard
                : difficulty is not { } tier || !HasTier(package, instrument, tier))
            || (instrument == Instrument.Vocals && mode != GameplayMode.Standard)
            || package.RevisionFor(instrument) is not { } revision)
            return false;

        // Keep saved runs under their own IDs. A split on a later scan must
        // restore the independent records without copying or rewriting them.
        var store = instrument == Instrument.Band ? bandBests : BestsFor(mode);
        var found = store.TryGet(id, revision, instrument, difficulty, out result);
        foreach (var other in package.IdenticalIds)
        {
            if (other == id || !songs.TryGetValue(other, out var copy) || copy.RevisionFor(instrument) != revision
                || !store.TryGet(other, revision, instrument, difficulty, out var best))
                continue;
            result = found ? result.Merge(best) : best;
            found = true;
        }
        return found;
    }

    private static PersonalBestStore BestsFor(GameplayMode mode)
        => mode == GameplayMode.Judgements ? judgementsBests : personalBests;

    internal static QuickplayRatings.Source GetRatingSource(string id)
        => id is not null && Volatile.Read(ref published).TryGetValue(id, out var package) ? package.RatingSource : null;

    internal static IEnumerable<QuickplayRatings.Source> GetRatingSources()
        => Volatile.Read(ref published).Values.Select(package => package.RatingSource);

    internal static bool IsMergingRatingCatalog => Volatile.Read(ref mergingRatingCatalog) is not null;

    internal static QuickplayRatings.Source GetSortingSource(IntPtr entry)
        => Volatile.Read(ref mergingRatingCatalog)?.Lookup(entry);

    // SortByInstruments reads several parts of the same entry. Resolve the
    // native string only once, and never retain entry pointers across catalogs.
    private sealed class RatingSort
    {
        private readonly Dictionary<string, Package> songs;
        private readonly ConcurrentDictionary<IntPtr, QuickplayRatings.Source> byPointer = new();

        internal RatingSort(Dictionary<string, Package> songs) => this.songs = songs;

        internal QuickplayRatings.Source Lookup(IntPtr entry)
        {
            if (byPointer.TryGetValue(entry, out var source))
                return source;
            if (new SongEntry(entry).Id is not { } id || !songs.TryGetValue(id, out var song))
                return null;
            return byPointer.GetOrAdd(entry, song.RatingSource);
        }
    }

    internal static string SelectedCustomSongId => Volatile.Read(ref selectedLocalSong)?.Package.Id;

    internal static IEnumerable<string> GetCustomAudioPaths(string id)
        => id is not null && Volatile.Read(ref published).TryGetValue(id, out var package) && package.OriginalAudio is not null
            ? package.OriginalAudio.Values.SelectMany(paths => paths) : Array.Empty<string>();

    private static int LocalPlayerCount => GlobalVariables.Social?.IsInRoom == false
        ? GlobalVariables.Players?.ActivePlayerCount ?? 0 : 0;

    private static bool IsSoloSession => LocalPlayerCount == 1;

    internal static bool SupportsLocalSongMode(GameplayParameters parameters) => (parameters.Type, parameters.Mode) switch
    {
        (GameplayType.Quickplay, GameplayMode.Standard) => LocalPlayerCount > 0,
        (GameplayType.Quickplay, GameplayMode.Judgements) or (GameplayType.Practice, GameplayMode.Standard)
            or (GameplayType.Karaoke, GameplayMode.Standard) => IsSoloSession,
        _ => false,
    };

    private static void LibraryEnabled(VanillaMusicLibrary __instance)
    {
        visibleLibrary = __instance;
        if (factoryHook is null) return;
        var player = IsOnQuickplayLibrary ? __instance.MenuState._musicPlayer : null;
        if (player)
            Volatile.Write(ref menuMusic, player.GetComponent<RebirthClient.Menu.MusicPlayer>());
        else if (menuMusic is not null)
            EndPreviewSession(false);
    }
    private static void LibraryDisabled()
    {
        visibleLibrary = null;
        EndPreviewSession(menuMusic is not null);
        Volatile.Write(ref previewRequest, null);
    }

    internal static bool PrepareQuickplayPreview(string id, IntPtr cancellationSource)
    {
        Volatile.Write(ref previewRequest, null);
        Volatile.Write(ref pendingBank, null);
        if (!QuickplayCatalog.IsKnownCustom(id))
        {
            if (factoryHook is not null && !string.IsNullOrEmpty(id) && cancellationSource != IntPtr.Zero && IsOnQuickplayLibrary)
                Volatile.Write(ref pendingBank, new BankPreview { Source = cancellationSource, Id = id, Epoch = previewEpoch });
            return true;
        }
        if (cancellationSource == IntPtr.Zero || !IsOnLocalSongLibrary
            || !Volatile.Read(ref published).TryGetValue(id, out var package) || WasCanceled(cancellationSource))
            return false;
        Volatile.Write(ref previewRequest, new PreviewRequest(package, cancellationSource,
            reusePreviews && IsOnQuickplayLibrary ? previewEpoch : null));
        return true;
    }

    private static bool IsCurrentPreview(PreviewRequest request)
        => request is not null && ReferenceEquals(Volatile.Read(ref previewRequest), request)
            && !WasCanceled(request.CancellationSource);

    internal static IEnumerable<string> LocalSongIds => Volatile.Read(ref published).Keys;

    internal static bool SupportsKaraoke(string id)
        => Volatile.Read(ref published).TryGetValue(id, out var package)
            && GetPartDifficulties(package, Instrument.Vocals) is not null
            && package.OriginalAudio is { } stems && stems.ContainsKey(SongStem.Vocals)
            && stems.Keys.Any(stem => stem is not (SongStem.Vocals or SongStem.CountIn));

    internal static bool HasInstrumentalPart(string id)
        => Volatile.Read(ref published).TryGetValue(id, out var package)
            && (GetPartDifficulties(package, Instrument.FiveFretGuitar) is not null
                || GetPartDifficulties(package, Instrument.FiveFretRhythm) is not null
                || GetPartDifficulties(package, Instrument.FourLaneDrums) is not null
                || GetPartDifficulties(package, Instrument.ProDrums) is not null);

    internal static void PlayLocalSong(string id, VanillaMusicLibrary library)
    {
        if (localCatalog?[id] is not { } song || !IsCustomSong(id))
            throw new InvalidOperationException("This custom song is no longer in the library.");
        OpenLocalSongSelection(library, new SongSelection(song));
    }

    internal static void OpenLocalSongSelection(VanillaMusicLibrary library, SongSelection selection)
    {
        if (Environment.CurrentManagedThreadId != mainThread || !CanRefreshAtMenu() || !QuickplayCatalog.IsPlayableLibrary(library))
            throw new InvalidOperationException("Choose a song in local Quickplay, solo Karaoke, Judgements or Practice.");
        var menu = library.MenuState;
        if (!menu || !menu._pageManager || !menu._difficultySelect)
            throw new InvalidOperationException("The difficulty selection page is unavailable.");
        var priorSelection = Volatile.Read(ref selectedLocalSong);
        var priorParameters = menu.GameplayParameters;
        var practice = NativeCustomPractice.IsPracticeLibrary(library);
        try
        {
            PrepareLocalSongSelection(selection, priorParameters.Type,
                practice || priorParameters.Mode == GameplayMode.Judgements);
            if (!practice)
                menu.SetGameType(priorParameters.Type, priorParameters.Mode);
            var parameters = menu.GameplayParameters;
            parameters.SongSelection = selection;
            menu.GameplayParameters = parameters;
            library.PlayCurrentSongSelection();
        }
        catch
        {
            menu.GameplayParameters = priorParameters;
            Volatile.Write(ref selectedLocalSong, priorSelection);
            throw;
        }
    }

    private static void PrepareLocalSongSelection(SongSelection selection, GameplayType type, bool instrumentalOnly)
    {
        var karaoke = type == GameplayType.Karaoke;
        if (selection.Song?.Id is null)
            throw new InvalidOperationException("Choose a song to play.");
        foreach (var song in SongSelectionEntries(selection))
        {
            if (!QuickplayCatalog.IsKnownCustom(song?.Id))
                continue;
            if (!Volatile.Read(ref published).TryGetValue(song.Id, out var package))
                throw new InvalidOperationException($"'{song.Song.Name.Original}' is no longer in the custom song library.");
            if (karaoke && !SupportsKaraoke(song.Id))
                throw new InvalidOperationException("Karaoke requires a vocal chart, separate vocals and backing audio.");
            if (instrumentalOnly && !HasInstrumentalPart(song.Id))
                throw new InvalidOperationException("Choose a song with a playable instrumental part.");
            if (MissingRequiredAudio(package, karaoke) is { } missingAudio)
                throw new InvalidOperationException($"The original audio file '{Path.GetFileName(missingAudio)}' is unavailable. Reconnect its drive or restore the file, then try again.");
        }
        BindSelection(selection.Song.Id, type);
    }

    private static string MissingRequiredAudio(Package package, bool karaoke)
    {
        if (package.OriginalAudio is null) return null;
        using var files = new SngPackage.FileChecks();
        string missingOptional = null;
        var playable = false;
        foreach (var (stem, paths) in package.OriginalAudio)
        {
            if (stem == SongStem.CountIn) continue;
            var optional = (stem == SongStem.Drums && paths.Length > 1)
                || (stem == SongStem.BackingTrack && package.HasBackingVocals && paths.Length == 1);
            if (optional && playable) continue;
            // In a two-file backing mix only the main recording is required.
            var required = stem == SongStem.BackingTrack ? paths.Take(1) : paths;
            var missing = required.FirstOrDefault(path => !files.Exists(path));
            if (missing is null)
                playable |= !karaoke || stem != SongStem.Vocals;
            else if (optional)
                missingOptional ??= missing;
            else
                return missing;
        }
        return playable ? null : missingOptional;
    }

    private static void BindGameplaySong(GameplayParameters __1)
    {
        lastXpResult = null;
        if (__1.Type == GameplayType.Campaign)
        {
            BindTourGameplay(__1);
            return;
        }
        BindSelection(SupportsLocalSongMode(__1) ? __1.Song?.Id : null, __1.Type, __1);
    }

    private static int PowerTrack(Instrument instrument) => instrument switch
    {
        Instrument.FiveFretGuitar => 4,
        Instrument.FiveFretRhythm => 5,
        Instrument.FourLaneDrums or Instrument.ProDrums => 6,
        _ => -1
    };

    private static int PowerTier(Difficulty difficulty) => difficulty switch
    {
        Difficulty.Easy => 0,
        Difficulty.Medium => 1,
        Difficulty.Hard => 2,
        Difficulty.Expert or Difficulty.ExpertPlus => 3,
        _ => -1
    };

    private static void BindSelection(string id, GameplayType type, GameplayParameters parameters = default)
    {
        Package package = null;
        if (id is not null)
            Volatile.Read(ref published).TryGetValue(id, out package);
        byte[][] powers = null;
        int drumTier = -1;
        if (package is not null && parameters is { SongSelection: not null }
            && (package.Power != null || GetPartDifficulties(package, Instrument.FourLaneDrums) != null
                || GetPartDifficulties(package, Instrument.ProDrums) != null))
        {
            // Snapshot player choices on the game thread, before asynchronous loading.
            try
            {
                var parts = new List<(int, int)>();
                var players = GlobalVariables.Players.ActivePlayers;
                bool lower = parameters.SongSelection is { IsPlaylist: true, PlaylistIndex: > 0 };
                while (players.MoveNext())
                {
                    var selection = players.Current.Item1.Profile.GetInstrumentSelection(parameters.GlobalModifiers);
                    var track = PowerTrack(selection.Instrument);
                    if (track >= 4
                        && GetPartDifficulties(package, selection.Instrument) is { } tiers
                        && ResolveDifficulty(tiers, selection.Difficulty, lower) is { } tier)
                    {
                        int level = PowerTier(tier);
                        parts.Add((track, level));
                        if (track == 6) drumTier = Math.Max(drumTier, level);
                    }
                }
                powers = package.Power?.Select(parts);
            }
            catch (Exception error)
            {
                log.LogWarning($"Using shared power phrases for {id}: {error.Message}");
            }
        }
        Volatile.Write(ref selectedLocalSong, package is null ? null : new LocalSelection(package, type, powers, DrumTier: drumTier));
    }

    private static IEnumerable<SongEntry> SongSelectionEntries(SongSelection selection)
    {
        if (selection is null)
            yield break;
        if (selection.IsPlaylist)
        {
            var playlist = selection.Playlist;
            for (var index = selection.PlaylistIndex; index < playlist.Count; index++)
                yield return playlist[index];
        }
        else if (selection.Song is { } song)
            yield return song;
    }

    internal static bool SelectionIncludesCustom(SongSelection selection)
        => SongSelectionEntries(selection).Any(song => QuickplayCatalog.IsKnownCustom(song?.Id));

    internal static bool HasCustomSelectionChart(SongSelection selection, Instrument instrument, Difficulty? difficulty,
        GameplayType type = GameplayType.Quickplay, GameplayMode mode = GameplayMode.Standard)
    {
        var packages = Volatile.Read(ref published);
        bool playlist = type == GameplayType.Quickplay && mode == GameplayMode.Standard && selection?.IsPlaylist == true;
        bool first = true;
        foreach (var song in SongSelectionEntries(selection))
        {
            bool allowLower = playlist && !first;
            first = false;
            if (!QuickplayCatalog.IsKnownCustom(song?.Id))
                continue;
            if (!NativeCustomVocals.AllowsSelection(instrument, difficulty, type, mode)
                || (type == GameplayType.Karaoke && !SupportsKaraoke(song.Id))
                || !packages.TryGetValue(song.Id, out var package) || GetPartDifficulties(package, instrument) is not { } tiers
                || (difficulty.HasValue && instrument is not (Instrument.Vocals or Instrument.Harmony)
                    && ResolveDifficulty(tiers, difficulty.Value, allowLower) is null))
                return false;
        }
        return true;
    }

    // The first song requires an exact choice. Each subsequent song starts at
    // that same ceiling, even if the preceding chart used a lower difficulty.
    private static Difficulty? ResolveDifficulty(JsonObject tiers, Difficulty chosen, bool allowLower)
    {
        Difficulty? tier = chosen;
        while (tier.HasValue)
        {
            if (tiers[tier.Value.ToString()] is not null) return tier;
            if (!allowLower) break;
            tier = tier switch
            {
                Difficulty.ExpertPlus => Difficulty.Expert,
                Difficulty.Expert => Difficulty.Hard,
                Difficulty.Hard => Difficulty.Medium,
                Difficulty.Medium => Difficulty.Easy,
                _ => null
            };
        }
        return null;
    }

    private static void ApplyPlaylistDifficulty(GameplayManager __instance, Player __0, ref InstrumentSelection __result)
    {
        // Adjust the controller's value copy only. Never edit the saved player
        // profile or carry a fallback across songs, players or instruments.
        if (__instance._gameplayParameters is not { Type: GameplayType.Quickplay, Mode: GameplayMode.Standard,
                SongSelection: { IsPlaylist: true, PlaylistIndex: > 0 } } parameters
            || parameters.Song?.Id is not { } id || id != SelectedCustomSongId
            || __result.Instrument is Instrument.Vocals or Instrument.Harmony
            || __0?.TryCast<LocalPlayer>() is null || !SupportsLocalSongMode(parameters)
            || !Volatile.Read(ref published).TryGetValue(id, out var package)
            || GetPartDifficulties(package, __result.Instrument) is not { } tiers)
            return;
        if (ResolveDifficulty(tiers, __result.Difficulty, true) is { } difficulty)
            __result.Difficulty = difficulty;
    }

    internal static void RebuildRatingCatalog()
    {
        if (Environment.CurrentManagedThreadId != mainThread || !IsOnLocalSongLibrary)
            throw new InvalidOperationException("Refresh chart ratings from the local song library.");
        var sorting = new RatingSort(Volatile.Read(ref published));
        Volatile.Write(ref mergingRatingCatalog, sorting);
        try { QuickplayCatalog.RefreshInstrumentIndex(LocalQuickplayCatalog); }
        finally { Interlocked.CompareExchange(ref mergingRatingCatalog, null, sorting); }
    }

    private static bool ReuseUnchanged(Dictionary<string, Package> previous, Dictionary<string, Package> next)
    {
        var unchanged = previous.Count == next.Count;
        foreach (var (key, existing) in previous)
        {
            if (next.TryGetValue(key, out var candidate) && existing.HasSameInput(candidate))
                next[key] = existing;
            else
                unchanged = false;
        }
        return unchanged;
    }

    private static int RebuildCatalog(Dictionary<string, Package> prepared, Dictionary<string, Package> comparedWith)
    {
        var source = Volatile.Read(ref originalManifests)
            ?? throw new InvalidOperationException("The original song catalog is unavailable.");

        var previous = discovered;
        NativeCustomSetlists.BeginLibraryMetadata(DataRoot);
        var next = prepared ?? Discover(Path.Combine(DataRoot, "CustomSongs"));
        // If the catalog changed during the scan, compare against the new snapshot
        // before publishing. Never write into a previously published dictionary.
        var unchanged = ReferenceEquals(previous, next);
        if (!unchanged && !ReferenceEquals(previous, comparedWith))
        {
            if (ReferenceEquals(next, comparedWith))
                next = new Dictionary<string, Package>(next, StringComparer.Ordinal);
            unchanged = ReuseUnchanged(previous, next);
        }
        if (unchanged && prepared is not null && localCatalog is not null)
            return Volatile.Read(ref published).Count;

        var nativeBuffers = new NativeArray<byte>[source.Length];
        try
        {
            var input = new Il2CppReferenceArray<NativeArray<byte>>(source.Length);
            for (var index = 0; index < source.Length; index++)
            {
                if (source[index] is null)
                    continue;
                var bytes = source[index];
                var buffer = NativeArray<byte>.Alloc(bytes.Length);
                nativeBuffers[index] = buffer;
                Marshal.Copy(bytes, 0, (IntPtr)buffer.Ptr, bytes.Length);
                input[index] = buffer;
            }

            refreshInProgress = true;
            refreshFailed = false;
            refreshResult = new Dictionary<string, Package>(StringComparer.Ordinal);
            Volatile.Write(ref discovered, next);
            var catalog = SongContainer.LoadSongs(input);
            if (catalog is null || refreshFailed)
                throw new InvalidDataException("The game rejected the refreshed song catalog.");

            PublishLibrary(catalog, refreshResult);
            return refreshResult.Count;
        }
        catch
        {
            Volatile.Write(ref discovered, previous);
            throw;
        }
        finally
        {
            refreshInProgress = false;
            refreshFailed = false;
            refreshResult = null;
            foreach (var buffer in nativeBuffers)
                buffer?.Dispose();
        }
    }

    private static IntPtr FindNativeMethod<T>(string name, int argumentCount)
        => FindNativeMethod(Il2CppClassPointerStore<T>.NativeClassPtr, typeof(T).FullName, name, argumentCount);

    private static IntPtr FindNativeMethod(IntPtr nativeClass, string className, string name, int argumentCount)
    {
        if (nativeClass == IntPtr.Zero)
            throw new TypeLoadException(className);
        var method = IL2CPP.il2cpp_class_get_method_from_name(nativeClass, name, argumentCount);
        if (method == IntPtr.Zero || Marshal.ReadIntPtr(method) == IntPtr.Zero)
            throw new MissingMethodException(className, name);
        return method;
    }

    private static IntPtr NativeAddress<T>(string name, int argumentCount) => Marshal.ReadIntPtr(FindNativeMethod<T>(name, argumentCount));

    private static bool WasCanceled(IntPtr cancellationSource) => cancellationSource != IntPtr.Zero
        && cancellationCheck(&cancellationSource, cancellationMethod) != 0;

    private static void Install(Harmony patches, Type owner, string originalName, string patchName, bool postfix = false)
    {
        var original = AccessTools.DeclaredMethod(owner, originalName) ?? throw new MissingMethodException(owner.FullName, originalName);
        var patch = typeof(CustomSongs).GetMethod(patchName, BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new MissingMethodException(typeof(CustomSongs).FullName, patchName);
        var method = new HarmonyMethod(patch);
        if (postfix)
            patches.Patch(original, postfix: method);
        else
            patches.Patch(original, prefix: method);
    }

    // Capture metadata from committed output on the scan worker, while its bytes
    // are still available. Never publish a partial directory list or call Unity here.
    private sealed record StagedPackage(Package Song, SongMetadataIndex.Entry Metadata);

    internal sealed class ScanCatalog
    {
        private readonly string folder = Path.Combine(DataRoot, "CustomSongs");
        private readonly Dictionary<string, StagedPackage> staged = new(StringComparer.Ordinal);
        private Dictionary<string, Package> prepared;
        private Dictionary<string, Package> comparedWith;

        internal QuickplayRatings.Source Capture(SongImporter.Package imported)
        {
            try
            {
                var path = Path.Combine(folder, imported.Id);
                var package = ReadPackage(path, imported.Id, imported.Files, out _, fresh: true);
                // Retain only the two small metadata buffers. Release chart.stsg after rating it.
                var row = new SongMetadataIndex.Entry(package.Id,
                    File.GetLastWriteTimeUtc(Path.Combine(path, "manifest.json")).Ticks,
                    File.GetLastWriteTimeUtc(Path.Combine(path, "audio.sources.json")).Ticks,
                    imported.Files["manifest.json"], imported.Files["audio.sources.json"]);
                staged[package.Id] = new StagedPackage(package, row);
                return package.RatingSource;
            }
            catch (Exception error)
            {
                staged.Remove(imported.Id);
                log.LogDebug($"Will load an imported package from disk: {error.Message}");
                return null;
            }
        }

        internal void Prepare()
        {
            try
            {
                var next = Discover(folder, staged);
                comparedWith = Volatile.Read(ref discovered);
                prepared = ReuseUnchanged(comparedWith, next) ? comparedWith : next;
            }
            catch (Exception error)
            {
                // Preserve a successful scan report if a removable drive disappears.
                log.LogDebug($"Could not prepare the song list during the scan: {error.Message}");
            }
            finally { staged.Clear(); }
        }

        internal JsonObject ImportedParts(string id) =>
            prepared != null && prepared.TryGetValue(id, out var package)
                ? package.Entry["Difficulty"] as JsonObject : null;

        internal int Publish() => ApplyLibrary(prepared, comparedWith);
    }

    // Upgrade only the recording timeline. Explicit gameplay ends, compiled notes,
    // offsets, song IDs and the original import files must remain unchanged.
    private static SongMetadataIndex.AudioTiming RestoreMp3Timing(Dictionary<SongStem, string[]> sources,
        bool backingVocals, int originalMs, SongMetadataIndex.AudioTiming previous)
    {
        if (!sources.Values.Any(group => Array.Exists(group, PreviewAudioSource.IsMp3))) return null;
        var paths = new List<string>();
        foreach (var (stem, group) in sources)
        {
            if (stem == SongStem.CountIn) continue;
            if (stem == SongStem.BackingTrack && backingVocals)
            {
                if (group.Length > 1) paths.Add(group[0]);
            }
            else paths.AddRange(group);
        }
        if (paths.Count == 0 && backingVocals) paths.Add(sources[SongStem.BackingTrack][0]);
        if (!paths.Exists(PreviewAudioSource.IsMp3)) return null;
        try
        {
            var stamps = new long[paths.Count * 2];
            for (int i = 0; i < paths.Count; i++)
            {
                var file = new FileInfo(SngPackage.Container(paths[i]) ?? paths[i]);
                stamps[i * 2] = file.Length;
                stamps[i * 2 + 1] = file.LastWriteTimeUtc.Ticks;
            }
            if (previous is { LengthMs: > 0, Stamps: not null } && previous.Stamps.SequenceEqual(stamps))
                return previous;
            long legacy = 0, current = 0;
            using var archive = SngPackage.Hold(paths[0]);
            foreach (var source in paths)
            {
                if (PreviewAudioSource.IsMp3(source))
                {
                    var times = SongImporter.Mp3MigrationDurationsUs(source);
                    legacy = Math.Max(legacy, times.Legacy);
                    current = Math.Max(current, times.Current);
                }
                else
                {
                    long length = SongImporter.ManagedDurationUs(source);
                    if (length <= 0) return null;
                    legacy = Math.Max(legacy, length);
                    current = Math.Max(current, length);
                }
            }
            // Leave user-edited lengths and replaced recordings alone.
            int lengthMs = checked((int)Math.Round(current / 1000.0));
            if (lengthMs <= 0 || (originalMs != Math.Round(legacy / 1000.0) && originalMs != lengthMs))
                return null;
            return new(stamps, lengthMs);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
            or OverflowException or ArgumentException or NotSupportedException)
        {
            // An offline drive or damaged source must not hide an existing library entry.
            return null;
        }
    }

    private static Package ReadPackage(string path, string id, Dictionary<string, byte[]> files,
        out SongMetadataIndex.AudioTiming timing, SongMetadataIndex.AudioTiming previous = null, bool fresh = false)
    {
        byte[] Input(string file)
        {
            if (files is null)
                return ReadSmallFile(file, MaxManifestBytes);
            var bytes = files[Path.GetFileName(file)];
            return bytes.Length is > 0 and <= MaxManifestBytes
                ? bytes : throw new InvalidDataException($"{Path.GetFileName(file)} has an unsupported size.");
        }

        if (!SongId.IsMatch(id))
            throw new InvalidDataException("Use 1 to 64 lowercase letters, digits, underscores or hyphens for the song ID.");

        var manifestPath = Path.Combine(path, "manifest.json");
        var chartPath = Path.Combine(path, "chart.stsg");
        var audioPath = Path.Combine(path, "audio.fsb");
        var originalAudio = Path.Combine(path, "audio.sources.json");
        var manifestBytes = Input(manifestPath);
        var manifest = JsonNode.Parse(manifestBytes) as JsonObject
            ?? throw new InvalidDataException("manifest.json should contain a JSON object.");
        var songs = manifest["Songs"] as JsonObject;
        var song = songs?[id] as JsonObject;
        if (manifest["Source"]?.GetValue<string>() != "Base" || songs?.Count != 1 || song is null)
            throw new InvalidDataException("The manifest needs Source Base and exactly one song keyed by the folder name.");
        if (song["Song"] is not JsonObject songInfo || songInfo["Name"]?.GetValue<string>() is null
            || songInfo["Artist"]?.GetValue<string>() is null
            || song["Chart"] is not JsonObject || song["Difficulty"] is not JsonObject)
            throw new InvalidDataException("The entry needs Song, Chart and Difficulty objects, including the song name and artist.");
        if (manifest["Genres"] is not null && manifest["Genres"] is not JsonObject)
            throw new InvalidDataException("Genres should contain a JSON object.");
        if (manifest["Genres"] is JsonObject genreMap && genreMap.Any(genre => genre.Value is not JsonArray))
            throw new InvalidDataException("Each Genres entry should contain an array of subgenres.");

        songInfo["Name"] = CustomSongText.Clean(songInfo["Name"].GetValue<string>(), id);
        songInfo["Artist"] = CustomSongText.Clean(songInfo["Artist"].GetValue<string>(), "Unknown Artist");
        if (songInfo["Album"] is JsonValue album && album.TryGetValue<string>(out var albumName))
            songInfo["Album"] = CustomSongText.Clean(albumName);

        var chartFile = new FileInfo(chartPath);
        if (chartFile.Length is < 56 or > MaxChartBytes)
            throw new InvalidDataException("chart.stsg has an unsupported size.");
        var hasBackingVocals = false;
        var sourceFiles = files is not null || File.Exists(originalAudio)
            ? LoadOriginalAudio(Input(originalAudio), out hasBackingVocals) : null;
        timing = null;
        if (sourceFiles is not null && songInfo["SongLength"] is JsonValue length && length.TryGetValue<int>(out int ms))
        {
            if (!fresh) timing = RestoreMp3Timing(sourceFiles, hasBackingVocals, ms, previous);
            if (timing != null && timing.LengthMs != ms)
            {
                ms = timing.LengthMs;
                songInfo["SongLength"] = ms;
            }
            SongImporter.NormalizePreview(song, ms);
        }
        var audioLength = sourceFiles is null ? ValidateAudio(audioPath) : 0;
        return new Package(id, song, manifest, SHA256.HashData(manifestBytes), chartFile, audioPath, audioLength,
            sourceFiles, hasBackingVocals);
    }

    private static Dictionary<string, Package> Discover(string folder, Dictionary<string, StagedPackage> staged = null)
    {
        var packages = new Dictionary<string, Package>(StringComparer.Ordinal);
        if (!Directory.Exists(folder))
            return packages;

        var paths = Directory.GetDirectories(folder);
        Array.Sort(paths, StringComparer.Ordinal);
        var metadata = paths.Length >= SongMetadataIndex.MinimumSongs
            ? new SongMetadataIndex(DataRoot, message => log.LogDebug(message)) : null;
        var rows = new SongMetadataIndex.Entry[paths.Length];
        var loaded = new Package[paths.Length];
        var errors = new string[paths.Length];
        // Only file reads and managed parsing run on workers. Publish in stable order
        // on the caller's thread so one bad package cannot hide the rest of the list.
        var options = new ParallelOptions { MaxDegreeOfParallelism = paths.Length < 64 ? 1 : 4 };
        Parallel.For(0, paths.Length, options, index =>
        {
            var path = paths[index];
            var id = Path.GetFileName(path);
            try
            {
                if (staged is not null && staged.TryGetValue(id, out var captured))
                {
                    loaded[index] = captured.Song;
                    rows[index] = captured.Metadata;
                }
                else
                {
                    var row = metadata?.Read(path, id, file => ReadSmallFile(file, MaxManifestBytes));
                    loaded[index] = ReadPackage(path, id, row?.Files(), out var timing, row?.Timing);
                    rows[index] = row is null || ReferenceEquals(row.Timing, timing) ? row : row with { Timing = timing };
                }
            }
            catch (Exception error)
            {
                errors[index] = $"Skipped custom song '{id}': {error.Message}";
            }
        });
        for (var index = 0; index < paths.Length; index++)
        {
            if (loaded[index] is { } package)
                packages.Add(package.Id, package);
            else
                log.LogWarning(errors[index]);
        }
        metadata?.Save(rows);
        foreach (var ids in IdenticalSongs.Read(DataRoot,
            id => packages.TryGetValue(id, out var match) && match.OriginalAudio is not null ? match.ChartPath : null,
            message => log.LogWarning(message)))
            foreach (var id in ids)
                packages[id].IdenticalIds = ids;
        return packages;
    }

    private static Dictionary<SongStem, string[]> LoadOriginalAudio(byte[] sourceMap, out bool hasBackingVocals)
    {
        var root = JsonNode.Parse(sourceMap) as JsonObject
            ?? throw new InvalidDataException("audio.sources.json needs an object mapping stem names to absolute file paths.");
        var files = new Dictionary<SongStem, string[]>();
        string backingVocals = null;
        foreach (var source in root)
        {
            // The stock song event handles its own crowd ambience separately.
            if (source.Key == "crowd")
                continue;
            if (source.Key == "backing-vocals")
            {
                backingVocals = ReadOriginalAudioPath(source.Value, source.Key);
                continue;
            }
            var stem = source.Key switch
            {
                "song" => SongStem.BackingTrack,
                "guitar" => SongStem.Guitar,
                "bass" => SongStem.Bass,
                "rhythm" => SongStem.Rhythm,
                "keys" => SongStem.Keys,
                "drums" => SongStem.Drums,
                "vocals" => SongStem.Vocals,
                "count-in" => SongStem.CountIn,
                _ => throw new InvalidDataException($"Unknown audio stem '{source.Key}'."),
            };
            if (source.Value is JsonArray group)
            {
                if (stem != SongStem.Drums || group.Count is < 1 or > StemMixer.MaxSources)
                    throw new InvalidDataException("Only the drums stem supports groups of up to eight original files.");
                var paths = group.Select(item => ReadOriginalAudioPath(item, source.Key)).ToArray();
                if (paths.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).Count() != paths.Length)
                    throw new InvalidDataException("A split drums source list has a duplicate file.");
                files.Add(stem, paths);
            }
            else
            {
                files.Add(stem, new[] { ReadOriginalAudioPath(source.Value, source.Key) });
            }
        }
        // Karaoke mutes the lead channel. A secondary vocal belongs with
        // the accompaniment, including when there is no separate song file.
        if (backingVocals is not null)
        {
            var path = Path.GetFullPath(backingVocals);
            if (files.Values.SelectMany(group => group).Any(other =>
                string.Equals(path, Path.GetFullPath(other), StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("The backing vocal file already supplies another audio stem.");
            files[SongStem.BackingTrack] = files.TryGetValue(SongStem.BackingTrack, out var backing)
                ? new[] { backing[0], backingVocals } : new[] { backingVocals };
        }
        if (files.Count == 0)
            throw new InvalidDataException("The package does not reference any original audio files.");
        hasBackingVocals = backingVocals is not null;
        return files;
    }

    private static string ReadOriginalAudioPath(JsonNode value, string stem)
    {
        if (value is not JsonValue item || !item.TryGetValue<string>(out var path)
            || string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new InvalidDataException($"The original audio path for '{stem}' needs to be absolute.");
        return path;
    }

    private static byte[] ReadSmallFile(string path, int limit)
    {
        using var file = File.OpenRead(path);
        if (file.Length <= 0 || file.Length > limit)
            throw new InvalidDataException($"{Path.GetFileName(path)} has an unsupported size.");
        var bytes = new byte[(int)file.Length];
        ReadExactly(file, bytes);
        return bytes;
    }

    private static int ValidateAudio(string path)
    {
        using var file = File.OpenRead(path);
        Span<byte> header = stackalloc byte[60];
        if (file.Length <= header.Length || file.Length > int.MaxValue)
            throw new InvalidDataException("audio.fsb has an unsupported size.");
        ReadExactly(file, header);
        var streams = BinaryPrimitives.ReadUInt32LittleEndian(header[8..]);
        var streamHeaders = BinaryPrimitives.ReadUInt32LittleEndian(header[12..]);
        var names = BinaryPrimitives.ReadUInt32LittleEndian(header[16..]);
        var audioBytes = BinaryPrimitives.ReadUInt32LittleEndian(header[20..]);
        if (!header[..4].SequenceEqual("FSB5"u8) || BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) != 1
            || streams is < 1 or > 9 || streamHeaders < 8 * streams || names < 4 * streams
            || audioBytes == 0 || 60L + streamHeaders + names + audioBytes != file.Length)
            throw new InvalidDataException("audio.fsb needs a complete FSB5 v1 stream with named stems.");
        return (int)file.Length;
    }

    private static bool LoadSongs(Il2CppReferenceArray<NativeArray<byte>> __0, ref SongContainer __result)
    {
        if (loadingMergedManifest || __0 is null)
            return true;

        try
        {
            if (!refreshInProgress && Volatile.Read(ref originalManifests) is null)
                KeepOriginalManifests(__0);
            if (discovered.Count == 0)
                return true;
            var index = FindBaseManifest(__0, out var manifest, out var stockIds);
            if (index < 0)
                return true;

            var catalog = MergeCatalog(__0, index, manifest, stockIds, discovered.Values, out var added);
            if (catalog is null)
            {
                if (added?.Count == 0)
                    return true;
                catalog = RecoverCatalog(__0, index, stockIds, out added);
                if (catalog is null)
                    throw new InvalidDataException("The game rejected the merged song catalog.");
            }

            QuickplayRatings.ApplyRestoredRatings(catalog, added.Values.Select(package => package.RatingSource));
            if (refreshInProgress)
            {
                refreshResult = added;
                __result = catalog;
            }
            else
            {
                PublishLibrary(catalog, added);
            }
            log.LogInfo($"Loaded {added.Count} song(s) in the custom Quickplay library.");
            return !refreshInProgress;
        }
        catch (Exception error)
        {
            if (refreshInProgress)
                refreshFailed = true;
            log.LogError($"The custom-song catalog could not load. Loading the built-in catalog: {error}");
            return true;
        }
    }

    private static SongContainer MergeCatalog(Il2CppReferenceArray<NativeArray<byte>> original, int index,
        JsonObject manifest, HashSet<string> stockIds, IEnumerable<Package> packages, out Dictionary<string, Package> added)
    {
        NativeArray<byte> ownedManifest = null;
        try
        {
            added = new Dictionary<string, Package>(StringComparer.Ordinal);
            var entries = (JsonObject)manifest["Songs"];
            var genres = new CatalogGenres(manifest, name =>
                StringTransformations.RemoveUnwantedWhitespace(StringTransformations.RemoveDiacritics(name)));
            foreach (var package in packages)
            {
                if (stockIds.Contains(package.Id))
                {
                    log.LogWarning($"Custom song '{package.Id}' conflicts with a built-in song ID and was skipped.");
                    continue;
                }

                var entry = (JsonObject)CloneJson(package.Entry);
                // The native details panel, sort and length filter share this catalog value.
                // Keep the recording length and preview range on the original package.
                if (package.OriginalAudio is not null && package.GameplayEndMs is > 0)
                    entry["Song"]["SongLength"] = package.GameplayEndMs.Value;
                QuickplayRatings.ApplyCachedManifest(package.RatingSource, entry);
                entries[package.Id] = entry;
                if (package.Genres is not null)
                    genres.Merge(package.Genres);
                added.Add(package.Id, package);
            }
            if (added.Count == 0)
                return null;

            // Resolve song labels after all packages have supplied their genre maps.
            foreach (var id in added.Keys)
                genres.Assign((JsonObject)entries[id]["Song"]);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest);
            ownedManifest = NativeArray<byte>.Alloc(bytes.Length);
            Marshal.Copy(bytes, 0, (IntPtr)ownedManifest.Ptr, bytes.Length);
            var input = new Il2CppReferenceArray<NativeArray<byte>>(original.Length);
            for (var i = 0; i < original.Length; i++)
                input[i] = i == index ? ownedManifest : original[i];

            loadingMergedManifest = true;
            SongContainer catalog;
            var sorting = new RatingSort(added);
            Volatile.Write(ref mergingRatingCatalog, sorting);
            try { catalog = SongContainer.LoadSongs(input); }
            finally { Interlocked.CompareExchange(ref mergingRatingCatalog, null, sorting); }
            return catalog;
        }
        catch (Exception error) when (ownedManifest is null && error is
            JsonException or ArgumentException or InvalidOperationException or FormatException)
        {
            // Some JSON values are decoded lazily, after package discovery.
            // Never use a partially built dictionary as the recovery input.
            log.LogDebug($"Could not prepare custom catalog: {error.Message}");
            added = null;
            return null;
        }
        finally
        {
            loadingMergedManifest = false;
            ownedManifest?.Dispose();
        }
    }

    // Only a failed merge reaches this path. Rebuild each trial from the
    // untouched base so a discarded package cannot leave its genre map behind.
    private static SongContainer RecoverCatalog(Il2CppReferenceArray<NativeArray<byte>> original, int index,
        HashSet<string> stockIds, out Dictionary<string, Package> added)
    {
        added = null;
        var candidates = discovered.Values.Where(song => !stockIds.Contains(song.Id)).ToArray();
        if (candidates.Length < 2)
            return null;
        log.LogWarning("The custom catalog could not load. Checking for invalid songs.");
        loadingMergedManifest = true;
        try
        {
            if (SongContainer.LoadSongs(original) is null)
                return null;
        }
        finally { loadingMergedManifest = false; }

        Dictionary<string, Package> trial = null;
        SongContainer TryLoad(ArraySegment<Package> group)
        {
            var buffer = original[index];
            var manifest = JsonNode.Parse(new ReadOnlySpan<byte>(buffer.Ptr, buffer.Length)).AsObject();
            return MergeCatalog(original, index, manifest, stockIds, group, out trial);
        }

        var result = CatalogRecovery.Recover(candidates, TryLoad, out var rejected);
        if (result is null)
            return null;
        added = trial;
        foreach (var package in rejected)
            log.LogWarning($"Skipped custom song '{package.Id}' because its catalog entry failed to load.");
        return result;
    }

    private static void KeepOriginalManifests(Il2CppReferenceArray<NativeArray<byte>> arrays)
    {
        var copies = new byte[arrays.Length][];
        for (var index = 0; index < arrays.Length; index++)
        {
            var buffer = arrays[index];
            if (buffer is null || buffer.Ptr == null || buffer.Length <= 0)
                continue;
            var bytes = new byte[buffer.Length];
            Marshal.Copy((IntPtr)buffer.Ptr, bytes, 0, bytes.Length);
            copies[index] = bytes;
        }
        Interlocked.CompareExchange(ref originalManifests, copies, null);
    }

    private static int FindBaseManifest(Il2CppReferenceArray<NativeArray<byte>> arrays, out JsonObject manifest,
        out HashSet<string> stockIds)
    {
        manifest = null;
        stockIds = new HashSet<string>(StringComparer.Ordinal);
        var baseIndex = -1;
        for (var index = 0; index < arrays.Length; index++)
        {
            var buffer = arrays[index];
            if (buffer is null || buffer.Ptr == null || buffer.Length <= 0)
                continue;
            var json = JsonNode.Parse(new ReadOnlySpan<byte>(buffer.Ptr, buffer.Length)) as JsonObject;
            if (json?["Songs"] is not JsonObject songs)
                continue;
            foreach (var song in songs)
                stockIds.Add(song.Key);
            if (baseIndex < 0 && json["Source"]?.GetValue<string>() == "Base")
            {
                manifest = json;
                baseIndex = index;
            }
        }
        return baseIndex;
    }

    private static JsonNode CloneJson(JsonNode node) => node is null ? null : JsonNode.Parse(node.ToJsonString());

    private static bool CanLoadSelectedSong(Package package) => ReferenceEquals(Volatile.Read(ref selectedLocalSong)?.Package, package)
        && LocalPlayerCount > 0;

    internal static void FlushPersonalBests()
    {
        personalBests?.Flush();
        judgementsBests?.Flush();
        bandBests?.Flush();
    }

    private static bool SaveReplayAndStats(GameplayManager __instance, ResultStats __0)
    {
        var id = __instance.Song?.Id;
        if (!QuickplayCatalog.IsKnownCustom(id))
            return true;
        var package = Volatile.Read(ref selectedLocalSong)?.Package;
        if (package?.Id != id)
            return false;

        try
        {
            // The game also calls this method after a fail-out. Check its natural finish condition.
            if (__instance.GameplayType != GameplayType.Quickplay
                || __0 is not { BandMode: GameplayMode.Standard or GameplayMode.Judgements,
                    SaveAllowance: StatSaveAllowance.Allowed, Failed: false, SongSpeedPercentage: 100 }
                || __instance.EndTime.Value <= 0 || __instance._songPlayer is not { } songPlayer
                || songPlayer.SongTime.Value < __instance.EndTime.Value
                || __0.Players is not { Length: >= 1 and <= 4 } players || players.Length != LocalPlayerCount)
                return false;

            if (players.Length > 1)
            {
                // Native Quickplay shares one band record across all lineups and difficulties.
                if (__0.BandMode != GameplayMode.Standard || package.RevisionFor(Instrument.Band) is not { } bandRevision)
                    return false;
                foreach (var player in players)
                    if (player is not { Failed: false, Modifiers: NoteModifier.None, TotalNotes: > 0 }
                        || !HasTier(package, player.Instrument, player.Difficulty))
                        return false;
                bandBests.Record(package.Id, bandRevision, Instrument.Band, null,
                    new PersonalBest(__0.BandScore, __0.BandStars, __0.BandFullCombo));
            }
            else if (players[0] is { Failed: false, Modifiers: NoteModifier.None, TotalNotes: > 0 } run
                && HasTier(package, run.Instrument, run.Difficulty)
                && (run.Instrument != Instrument.Vocals || __0.BandMode == GameplayMode.Standard)
                && package.RevisionFor(run.Instrument) is { } revision)
            {
                var mode = __0.BandMode;
                var best = mode == GameplayMode.Judgements
                    ? new PersonalBest(run.Score, 0f, run.FullCombo, run.Accuracy)
                    : new PersonalBest(run.Score, run.Stars, run.FullCombo);
                BestsFor(mode).Record(package.Id, revision, run.Instrument, run.Difficulty, best);
            }
        }
        catch (Exception error)
        {
            log.LogWarning($"Could not record a local personal best for '{package.Id}': {error.Message}");
        }
        return false;
    }

    private static bool UpdateLipSync(LipSyncController __instance)
        => !QuickplayCatalog.IsKnownCustom(__instance.VenueController?.GameplayManager?.Song?.Id)
            || __instance._data?.Visemes?.Count > 0;

    private static bool SendFinalResultStats()
        => !QuickplayCatalog.IsKnownCustom(UnityEngine.Object.FindObjectOfType<GameplayManager>()?.Song?.Id);

    private static void SanitizePresence(RichPresenceType __0, ref Il2CppStringArray __1)
    {
        if (__0 == RichPresenceType.RP_PLAYING_SONG
            && QuickplayCatalog.IsKnownCustom(UnityEngine.Object.FindObjectOfType<GameplayManager>()?.Song?.Id))
            __1 = new Il2CppStringArray(new[] { "Custom Song" });
    }

    private static byte SendOnlinePlayData(IntPtr instance, IntPtr player, int playerIndex, IntPtr playData, IntPtr method)
    {
        if (instance != IntPtr.Zero && QuickplayCatalog.IsKnownCustom(new GameplayManager(instance).Song?.Id))
            return 0; // UniTaskVoid is an empty one-byte Win64 value.
        return originalOnlinePlay(instance, player, playerIndex, playData, method);
    }

    private static bool CanStartGame(DifficultySelect __instance)
    {
        if (!__instance._menuStateManager || !SelectionIncludesCustom(__instance._menuStateManager.GameplayParameters.SongSelection))
            return true;

        var parameters = __instance._menuStateManager.GameplayParameters;
        var players = GlobalVariables.Players.ActivePlayers;
        var supportsMode = SupportsLocalSongMode(parameters);
        var readyToStart = supportsMode;
        while (players.MoveNext())
        {
            var player = players.Current.Item1;
            if (supportsMode && player.TryCast<LocalPlayer>() is not null)
            {
                var selection = player.Profile.GetInstrumentSelection(parameters.GlobalModifiers);
                if (HasCustomSelectionChart(parameters.SongSelection, selection.Instrument, selection.Difficulty, parameters.Type, parameters.Mode))
                    continue;
            }
            // DifficultySelect retries while everybody is ready. Return only the players who
            // need another part to their selectors so the valid choices stay ready.
            if (player.Ready)
                player.SetReadyInternal(false);
            readyToStart = false;
        }
        return readyToStart;
    }

    private static JsonObject GetPartDifficulties(Package package, Instrument instrument)
    {
        var part = instrument switch
        {
            Instrument.FiveFretGuitar => "LeadGuitar",
            Instrument.FiveFretRhythm => "RhythmGuitar",
            Instrument.FourLaneDrums => "Drums",
            Instrument.ProDrums => "ProDrums",
            Instrument.FourLanePad => "FourLanePad",
            Instrument.FiveLanePad => "FiveLanePad",
            Instrument.Vocals => "Vocals",
            Instrument.Harmony => "Harmony",
            _ => null,
        };
        return part is not null && package.Entry["Difficulty"] is JsonObject parts
            && parts[part] is JsonObject { Count: > 0 } difficulties
            ? difficulties : null;
    }

    private static bool ApplyResultStats(SongEntry __0) => !QuickplayCatalog.IsKnownCustom(__0?.Id);

    private static ConfigEntry<bool> customSongXp;
    internal static bool CustomSongXp
    {
        get => customSongXp.Value;
        set => customSongXp.Value = value;
    }

    private static ResultStats lastXpResult;

    private static bool UpdateSongStats(ProgressionTracker __instance, SongEntry __0, ResultStats __1,
        GameplayType __2, ref bool __result)
    {
        if (!QuickplayCatalog.IsKnownCustom(__0?.Id))
            return true;

        // Keep custom IDs out of official song stats and quests. Tour awards its own XP in FinishSong.
        __result = false;
        try
        {
            if (!CustomSongXp || __2 is not (GameplayType.Quickplay or GameplayType.Karaoke) || LocalPlayerCount == 0
                || __1 is null || __1.SaveAllowance == StatSaveAllowance.CompletelyDisabled
                || lastXpResult?.Pointer == __1.Pointer)
                return false;

            var xp = SongXp(__1);
            if (xp > 0)
            {
                lastXpResult = __1;
                __instance.AddXp(xp);
                __instance.Save();
                __result = true;
            }
        }
        catch (Exception error)
        {
            log.LogWarning($"Could not award XP for '{__0.Id}': {error.Message}");
        }
        return false;
    }

    // UpdateSongStats calculates these weights inline. Round once for the entire band, as the game does.
    private static uint SongXp(ResultStats stats)
    {
        var players = stats.Players;
        if (players is null || players.Length is < 1 or > 4)
            return 0;
        double total = 0;
        foreach (var run in players)
        {
            if (run is null)
                return 0;
            var notes = run.AllNotes;
            if (run.Instrument is Instrument.Vocals or Instrument.Harmony)
            {
                var weight = run.Difficulty switch
                {
                    Difficulty.Beginner or Difficulty.Easy => 0.5,
                    Difficulty.Medium => 0.75,
                    Difficulty.Hard => 0.9,
                    Difficulty.Expert or Difficulty.ExpertPlus => 1.0,
                    _ => 0.0
                };
                total += run.FullCombo
                    ? run.TotalNotes * weight * 12.5
                    : (3.75 * notes.Great + 5.0 * notes.Perfect + 2.5 * notes.Good + 1.25 * notes.Okay)
                        * (run.Accuracy * weight);
            }
            else
            {
                var weight = run.Difficulty switch
                {
                    Difficulty.Beginner or Difficulty.Easy => 0.375,
                    Difficulty.Medium => 0.3125,
                    Difficulty.Hard => 0.275,
                    Difficulty.Expert or Difficulty.ExpertPlus => 0.25,
                    _ => 0.0
                };
                total += notes.Hit * (run.Accuracy * weight * (run.FullCombo ? 1.25 : 1.0));
            }
        }
        var bandWeight = players.Length switch { 1 => 1.0, 2 => 0.6, 3 => 0.45, _ => 0.4 };
        // Build 27266962 rounds inline and lacks the newer RoundXp helper.
        var award = Math.Round(total * bandWeight, MidpointRounding.ToEven);
        return award > 0 ? (uint)Math.Min(award, uint.MaxValue) : 0;
    }

    private static bool AllowPerformanceStart(GameplayManager __instance, ref Cysharp.Threading.Tasks.UniTask __result)
    {
        if (!QuickplayCatalog.IsKnownCustom(__instance.Song?.Id))
            return true;
        __result = Cysharp.Threading.Tasks.UniTask.CompletedTask;
        return false;
    }

    private static bool AllowAnalytics(GameplayParameters __1)
    {
        var selection = __1?.SongSelection;
        var song = selection?._singleSong;
        if (song is null && selection?.Playlist is { } playlist && (uint)selection.PlaylistIndex < (uint)playlist.Count)
            song = playlist[selection.PlaylistIndex];
        return !QuickplayCatalog.IsKnownCustom(song?.Id);
    }

    private static IntPtr StartPerformanceServer(IntPtr result, IntPtr instance, IntPtr players, IntPtr method)
    {
        if (instance == IntPtr.Zero || !QuickplayCatalog.IsKnownCustom(new GameplayManager(instance).Song?.Id))
            return originalPerformance(result, instance, players, method);

        // A default UniTask is already complete. The Win64 caller provides its 16-byte return buffer.
        Marshal.WriteInt64(result, 0, 0);
        Marshal.WriteInt64(result, 8, 0);
        return result;
    }

    private static void SubmitAnalytics(IntPtr instance, IntPtr players, IntPtr parameters, IntPtr stats, IntPtr method)
    {
        if (!ParametersSelectCustomSong(parameters))
            originalAnalytics(instance, players, parameters, stats, method);
    }

    private static bool ParametersSelectCustomSong(IntPtr parameters, bool includeRemainingPlaylist = false)
    {
        if (parameters == IntPtr.Zero)
            return false;

        // The Win64 argument points to GameplayParameters, whose SongSelection holds an entry or a playlist at +8.
        var song = Marshal.ReadIntPtr(parameters, 8);
        if (song != IntPtr.Zero)
            return QuickplayCatalog.IsKnownCustom(new SongEntry(song).Id);

        var list = Marshal.ReadIntPtr(parameters, 16);
        if (list == IntPtr.Zero)
            return false;
        var playlist = new Playlist(list);
        var index = Marshal.ReadInt32(parameters, 24);
        if ((uint)index >= (uint)playlist.Count)
            return false;
        return includeRemainingPlaylist ? SelectionIncludesCustom(new SongSelection(playlist, index))
            : QuickplayCatalog.IsKnownCustom(playlist[index]?.Id);
    }

    private static void BlockCustomRoomUpdate(string name)
    {
        RoomUpdater original = null;
        RoomUpdater guarded = (result, instance, parameters, method) =>
        {
            if (!ParametersSelectCustomSong(parameters, includeRemainingPlaylist: true))
                return original(result, instance, parameters, method);
            // default(UniTask<bool>) completes synchronously with false.
            Marshal.WriteInt64(result, 0, 0);
            Marshal.WriteInt64(result, 8, 0);
            return result;
        };
        RoomDetours.Add(INativeDetour.CreateAndApply(NativeAddress<SocialManager>(name, 1), guarded, out original));
        RoomCallbacks.Add(guarded);
    }

    private static bool GetSongNode(string __0, ref SongNode __result)
    {
        var selected = Volatile.Read(ref selectedLocalSong)?.Package;
        if (__0 is null || (selected?.Id != __0 && !QuickplayCatalog.IsKnownCustom(__0)))
            return true;
        var package = selected?.Id == __0 && CanLoadSelectedSong(selected) ? selected : null;
        if (package is null && CanReadTourChart(__0))
            Volatile.Read(ref published).TryGetValue(__0, out package);
        var preview = Volatile.Read(ref previewRequest);
        if (package is null && preview?.Package.Id == __0 && preview.Package.OriginalAudio is null && IsCurrentPreview(preview))
            package = preview.Package;
        // Legacy audio.fsb files also need a node. LoadAudio checks the request token before reading it.
        var menu = Volatile.Read(ref menuLoad);
        if (package is null && menu?.Song.Id == __0 && menu.Song.OriginalAudio is null && !WasCanceled(menu.Source.Pointer))
            package = menu.Song;
        if (package is null)
        {
            __result = null;
            return false;
        }

        try
        {
            lock (SongNodes)
            {
                if (!SongNodes.TryGetValue(package.Id, out var node))
                {
                    var address = IL2CPP.il2cpp_object_new(Il2CppClassPointerStore<SongNode>.NativeClassPtr);
                    if (address == IntPtr.Zero)
                        throw new InvalidOperationException("Could not create a song node.");
                    node = new SongNode(address) { _Id_k__BackingField = package.Id };
                    if (!Nodes.TryAdd(address, package.Id))
                        throw new InvalidOperationException("The song node address is already registered.");
                    SongNodes.Add(package.Id, node);
                }
                __result = node;
            }
        }
        catch (Exception error)
        {
            log.LogError($"Could not open custom song '{package.Id}': {error.Message}");
        }
        return false;
    }

    private static bool DisposeNode(SongNode __instance) => !Nodes.ContainsKey(__instance.Pointer);

    private sealed record PreparedChart(byte[] Bytes, byte[] Cues, PerformanceBand Band)
    {
        // Keep at most one small managed copy between chart and lip-sync loads.
        internal bool FitsCache()
        {
            long size = Bytes.Length + (Cues?.Length ?? 0);
            if (Band != null)
                foreach (var part in Band.Tracks) size += part?.Length ?? 0;
            return size <= 1024 * 1024;
        }
    }

    private static PreparedChart PrepareChart(Package package, LocalSelection selected)
    {
        // The game requests the chart again for lip sync. Consume the result once,
        // only within this exact selection, difficulty, mode and power assignment.
        bool performanceRequested = selected?.LoadingGameplay == true;
        if (performanceRequested && Interlocked.Exchange(ref selected.Prepared, null) is { } ready)
            return ready;

        var bytes = ReadSmallFile(package.ChartPath, MaxChartBytes);
        var (offset, length) = ValidateChart(bytes);
        PerformanceBand band = null;
        var original = bytes;
        if (selected?.Powers is { } powers)
        {
            try
            {
                var adjusted = PowerPhrases.ForPlayback(bytes, powers, MaxChartBytes);
                (offset, length) = ValidateChart(adjusted);
                bytes = adjusted;
            }
            catch (Exception error)
            {
                log.LogWarning($"Using shared power phrases for {package.Id}: {error.Message}");
            }
        }
        if (selected is { LoadingGameplay: true, DrumTier: >= 0 })
        {
            try
            {
                var adjusted = DrumActivations.ForPlayback(bytes, selected.DrumTier, MaxChartBytes);
                if (!ReferenceEquals(adjusted, bytes))
                {
                    (offset, length) = ValidateChart(adjusted);
                    bytes = adjusted;
                }
            }
            catch (Exception error)
            {
                log.LogWarning($"Using imported drum activations for {package.Id}: {error.Message}");
            }
        }
        if (selected?.Type == GameplayType.Practice)
        {
            try
            {
                var practice = PracticeSections.ForPlayback(bytes);
                if (!ReferenceEquals(practice, bytes) && practice.Length <= MaxChartBytes)
                {
                    (offset, length) = ValidateChart(practice);
                    bytes = practice;
                }
            }
            catch (Exception error)
            {
                log.LogWarning($"Using the imported Practice sections for {package.Id}: {error.Message}");
            }
        }
        // Tour requests charts just to count notes on the selection cards.
        // A late card read must never replace the playing song's performance.
        var sourceReady = selected?.SourceTrack == null || selected.SourceTrack.IsCompletedSuccessfully;
        var sourceTrack = performanceRequested
            ? LyricPlayback.MatchingTrack(selected.SourceTrack, original, Environment.CurrentManagedThreadId != mainThread)
            : null;
        if (performanceRequested && selected.Type != GameplayType.Practice)
        {
            try
            {
                var performance = PerformanceCues.ForPlayback(bytes, offset, length, MaxChartBytes,
                    out band, sourceTrack?.Activity, package.Entry["Song"]?["Genre"]?.ToString(), sourceTrack?.Stage);
                if (!ReferenceEquals(performance, bytes))
                {
                    (offset, length) = ValidateChart(performance);
                    bytes = performance;
                }
            }
            catch (Exception error)
            {
                band = null;
                log.LogWarning($"Skipping stage directions for {package.Id}: {error.Message}");
            }
        }
        byte[] cues = null;
        if (performanceRequested)
        {
            cues = VocalMouthCues.GenerateForPlayback(bytes, offset, length, MaxChartBytes, out var cueError, sourceTrack?.Cues);
            if (cueError is not null)
                log.LogWarning($"Skipping mouth cues for {package.Id}: {cueError.Message}");
        }
        // Both the normal chart and the optional drummer view go to native
        // readers. Do this after our own readers and before caching either copy.
        try
        {
            var native = NativePhrases.ForPlayback(bytes, MaxChartBytes);
            if (!ReferenceEquals(bytes, native)) ValidateChart(native);
            bytes = native;
            if (band?.Tracks[2] is { } drums)
                band.Tracks[2] = NativePhrases.DrumView(drums);
        }
        catch (Exception error)
        {
            log.LogWarning($"Could not translate phrase timing for {package.Id}: {error.Message}");
        }
        var chart = new PreparedChart(bytes, cues, band);
        // Let the second read pick up a source track that was still loading on the first.
        if (performanceRequested && (sourceReady || sourceTrack != null) && chart.FitsCache())
            Interlocked.CompareExchange(ref selected.Prepared, chart, null);
        return chart;
    }

    private static IntPtr LoadChartBytes(IntPtr result, IntPtr node, IntPtr cancellationSource, IntPtr method)
    {
        if (!Nodes.TryGetValue(node, out var id))
            return originalChart(result, node, cancellationSource, method);

        Marshal.WriteIntPtr(result, 0, IntPtr.Zero);
        Marshal.WriteInt64(result, 8, 0);
        if (WasCanceled(cancellationSource)) return result;
        var selected = Volatile.Read(ref selectedLocalSong);
        var playback = selected?.Package.Id == id && LocalPlayerCount > 0;
        var package = selected?.Package;
        if (!playback && (!CanReadTourChart(id) || !Volatile.Read(ref published).TryGetValue(id, out package)))
            return result;

        var allocation = IntPtr.Zero;
        try
        {
            var (bytes, cues, band) = PrepareChart(package, playback ? selected : null);
            if (WasCanceled(cancellationSource) || (playback
                ? !ReferenceEquals(selected, Volatile.Read(ref selectedLocalSong)) || LocalPlayerCount == 0
                : !CanReadTourChart(package.Id)))
                return result;

            // Append only to the game's playback copy. The import and the chart
            // hash used by personal bests stay unchanged.
            var bufferSize = bytes.Length + (cues?.Length ?? 0);
            allocation = Marshal.AllocHGlobal(bufferSize);
            Marshal.Copy(bytes, 0, allocation, bytes.Length);
            if (cues is not null)
            {
                Marshal.Copy(cues, 0, allocation + bytes.Length, cues.Length);
                Marshal.WriteInt64(allocation, VocalMouthCues.OffsetField, bytes.Length);
                Marshal.WriteInt64(allocation, VocalMouthCues.LengthField, cues.Length);
            }
            var owner = playback && selected.LoadingGameplay ? selected : null;
            if (!ChartBuffers.TryAdd(allocation, (package, band, owner)))
                throw new InvalidOperationException("The chart buffer address is already registered.");
            Marshal.WriteIntPtr(result, 0, allocation);
            Marshal.WriteInt32(result, 8, bufferSize);
            allocation = IntPtr.Zero;
        }
        catch (Exception error)
        {
            log.LogError($"Could not load the chart for '{package.Id}': {error.Message}");
        }
        finally
        {
            if (allocation != IntPtr.Zero)
                Marshal.FreeHGlobal(allocation);
        }
        return result;
    }

    private static IntPtr DecodeSongChart(IntPtr id, IntPtr fileData, IntPtr cancellationSource, IntPtr method)
    {
        // Win64 passes the 16-byte NativeSpan by address. Its first word is the buffer
        // registered by LoadChartBytes; official charts never enter that registry.
        (Package Song, PerformanceBand Band, LocalSelection Owner) loaded = default;
        if (fileData != IntPtr.Zero)
            ChartBuffers.TryGetValue(Marshal.ReadIntPtr(fileData), out loaded);
        var result = originalSongChart(id, fileData, cancellationSource, method);
        var package = loaded.Song;
        if (result == IntPtr.Zero || package is null)
            return result;

        if (loaded.Owner != null && ReferenceEquals(loaded.Owner, Volatile.Read(ref selectedLocalSong)) && LocalPlayerCount > 0)
            Volatile.Write(ref activeBand, loaded.Band is null ? null : new LoadedBand(new GameChart(result), loaded.Band));
        var pro = GetPartDifficulties(package, Instrument.ProDrums) is not null;
        if (!pro && GetPartDifficulties(package, Instrument.FourLaneDrums) is null)
            return result;

        var chart = new GameChart(result);
        try
        {
            var track = chart.FourLaneDrums;
            if (track is null || track.IsEmpty())
                throw new InvalidDataException("The package advertises drums but its drum track has no notes.");

            // The compiled drum block contains pad/cymbal lanes but no Legacy field.
            track._Legacy_k__BackingField = !pro;
            return result;
        }
        catch (Exception error)
        {
            log.LogError($"Could not load the drum track for '{package.Id}': {error.Message}");
            try { chart.Dispose(); }
            catch (Exception cleanupError) { log.LogWarning($"Could not release the rejected chart: {cleanupError.Message}"); }
            return IntPtr.Zero;
        }
    }

    private static bool FreeChart(void* __0)
    {
        if (!ChartBuffers.TryRemove((IntPtr)__0, out _))
            return true;
        Marshal.FreeHGlobal((IntPtr)__0);
        return false;
    }

    private static IntPtr LoadBank(IntPtr song, float speed, IntPtr cancellationSource, IntPtr excluded, IntPtr method)
    {
        var selected = Volatile.Read(ref selectedLocalSong);
        var preview = Volatile.Read(ref previewRequest);
        if (preview?.CancellationSource != cancellationSource)
            preview = null;
        var menu = MenuRequest(cancellationSource);
        if (song == IntPtr.Zero || (selected?.Package.OriginalAudio is null && preview is null && menu is null))
            return LoadGameBank(song, speed, cancellationSource, excluded, method);

        var entry = new SongEntry(song);
        if (preview?.Package.Id != entry.Id)
            preview = null;
        var package = menu?.Song ?? preview?.Package ?? selected?.Package;
        if (package is null || entry.Id != package.Id)
            return LoadGameBank(song, speed, cancellationSource, excluded, method);

        if (preview is not null ? !IsCurrentPreview(preview)
            : WasCanceled(cancellationSource) || (menu is null && !CanLoadSelectedSong(package)))
            return IntPtr.Zero;
        if (package.OriginalAudio is null)
            return LoadGameBank(song, speed, cancellationSource, excluded, method);

        try
        {
            var excludedStems = excluded == IntPtr.Zero ? null : new Il2CppStructArray<SongStem>(excluded);
            var karaoke = menu is null && preview is null && selected?.Type == GameplayType.Karaoke;
            return OpenOriginalAudio(entry, package, speed, excludedStems, cancellationSource, preview, karaoke, menu != null).Pointer;
        }
        catch (OperationCanceledException) when (preview is not null || WasCanceled(cancellationSource))
        {
            return IntPtr.Zero;
        }
        catch (Exception error)
        {
            if (menu != null)
                log.LogDebug($"Menu audio open failed for '{package.Id}': {error.Message}");
            else if (preview is null)
                log.LogError($"Could not open the original audio for '{package.Id}': {error.Message}");
            else if (IsCurrentPreview(preview))
                log.LogWarning($"Could not preview '{package.Id}': {error.Message}");
            return IntPtr.Zero;
        }
    }

    private static void EnsureAudioCallbacks()
    {
        lock (fmodCallbacksLock)
        {
            if (setFmodCallback is null)
            {
                var library = NativeLibrary.Load(Path.Combine(Paths.GameRootPath, "StageTour_Data", "Plugins", "x86_64", "fmodstudio.dll"));
                releaseFmodSound = Marshal.GetDelegateForFunctionPointer<ReleaseFmodSound>(NativeLibrary.GetExport(library, "FMOD_Sound_Release"));
                setFmodCallback = Marshal.GetDelegateForFunctionPointer<SetFmodEventCallback>(NativeLibrary.GetExport(library, "FMOD_Studio_EventInstance_SetCallback"));
            }
        }
    }

    private static SongAudio OpenOriginalAudio(SongEntry entry, Package package, float speed, Il2CppStructArray<SongStem> excluded,
        IntPtr cancellationSource, PreviewRequest preview, bool karaoke, bool menu)
    {
        EnsureAudioCallbacks();

        bool Cancelled() => preview is not null ? !IsCurrentPreview(preview) : WasCanceled(cancellationSource);
        var session = new OriginalAudioSession();
        EventInstance instance = default;
        var registered = false;
        var released = false;
        try
        {
            var core = RuntimeManager.CoreSystem;
            uint duration = 0;
            Exception backingError = null;
            bool doubledMix = false;
            foreach (var file in package.OriginalAudio)
            {
                if ((file.Key == SongStem.Drums && file.Value.Length > 1) || (excluded is not null && excluded.Contains(file.Key)))
                    continue;
                StemMixer.CheckCancellation(Cancelled);
                if (file.Key == SongStem.BackingTrack && file.Value.Length == 2)
                {
                    try
                    {
                        var mixed = OpenMixedStem(core, package, file.Key, file.Value, session, preview is not null, Cancelled);
                        if (mixed.HasValue)
                        {
                            duration = Math.Max(duration, mixed.Value);
                            continue;
                        }
                    }
                    catch (Exception error) when (RecoverableMixError(error) && !Cancelled())
                    {
                        // Never drop the main recording because an optional layer is missing.
                        backingError = error;
                    }
                }
                try
                {
                    Sound sound;
                    IDisposable lifetime = null;
                    var audioPath = file.Value[0];
                    using var archive = SngPackage.Hold(audioPath);
                    bool checkMix = file.Key == SongStem.BackingTrack && file.Value.Length == 1
                        && !karaoke && package.OriginalAudio.Count > 1;
                    if (checkMix && audioPath.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
                        doubledMix = BackingMix.MatchesWave(package.OriginalAudio, Cancelled);
                    if (checkMix && PreviewAudioSource.IsMp3(audioPath))
                        sound = BackingMix.Open(core, audioPath, package.OriginalAudio, Cancelled, out lifetime, out doubledMix);
                    else if (preview is not null || PreviewAudioSource.IsMp3(audioPath))
                        sound = PreviewAudioSource.Open(core, audioPath, out lifetime);
                    else if (OpusAudio.IsOpus(audioPath))
                        sound = PreviewAudioSource.OpenOpus(core, audioPath, out lifetime);
                    else if (SngPackage.Container(audioPath) != null)
                        sound = PreviewAudioSource.OpenPackage(core, audioPath,
                            MODE.CREATESTREAM | PreviewAudioSource.TimingMode(audioPath), out lifetime);
                    else
                    {
                        var extra = new CREATESOUNDEXINFO { cbsize = sizeof(CREATESOUNDEXINFO), ignoresetfilesystem = 1 };
                        var result = core.createStream(audioPath, PreviewAudioSource.TimingMode(audioPath), ref extra, out sound);
                        CheckFmod(result, $"opening {Path.GetFileName(audioPath)}");
                    }
                    var length = AddOriginalSound(session, file.Key, sound, lifetime);
                    // The game can mute a loaded lead stem. It cannot supply accompaniment.
                    if (!karaoke || file.Key != SongStem.Vocals)
                        duration = Math.Max(duration, length);
                }
                catch (Exception error) when (file.Key == SongStem.BackingTrack && package.HasBackingVocals
                    && file.Value.Length == 1 && RecoverableMixError(error) && !Cancelled())
                {
                    // Split drums may still supply accompaniment. Check after they open.
                    backingError = error;
                }
                catch (Exception error) when (file.Key == SongStem.CountIn && !Cancelled()
                    && error is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
                {
                    log.LogWarning($"Skipped optional count-in audio for '{package.Id}': {error.Message}");
                }
            }
            if (package.OriginalAudio.TryGetValue(SongStem.Drums, out var drums) && drums.Length > 1
                && (excluded is null || !excluded.Contains(SongStem.Drums)))
            {
                try
                {
                    var drumDuration = OpenMixedStem(core, package, SongStem.Drums, drums, session, preview is not null, Cancelled);
                    duration = Math.Max(duration, drumDuration.GetValueOrDefault());
                }
                catch (Exception error) when (duration > 0 && RecoverableMixError(error) && !Cancelled())
                {
                    if (package.TryReportSplitDrumsFailure())
                        log.LogWarning($"Playing '{package.Id}' without its split drum audio: {error.Message}");
                }
            }
            StemMixer.CheckCancellation(Cancelled);
            if (duration == 0)
            {
                if (backingError is not null)
                    throw new InvalidDataException($"No accompaniment could be loaded. {backingError.Message}", backingError);
                throw new InvalidDataException("The song has no playable original audio stems.");
            }
            if (backingError is not null && package.TryReportBackingFailure())
                log.LogWarning($"Playing '{package.Id}' without its backing vocals: {backingError.Message}");

            if (SongAudio._songEvent.IsNull)
                SongAudio._songEvent = RuntimeManager.PathToEventReference("event:/Music/SongInstance");
            if (SongAudio._stagePowerSnapshotEvent.IsNull)
                SongAudio._stagePowerSnapshotEvent = RuntimeManager.PathToEventReference("snapshot:/StagePower");
            bool fullBacking = doubledMix && session.Sounds.Count == package.OriginalAudio.Count;
            var mix = preview?.Epoch is null ? PreviewMix.None : fullBacking ? PreviewMix.FullBacking : PreviewMix.Standard;
            int epoch = preview?.Epoch ?? 0;
            instance = TakePreview(mix, epoch);
            if (instance.handle == IntPtr.Zero)
                instance = RuntimeManager.CreateInstance(SongAudio._songEvent);
            if (instance.handle == IntPtr.Zero || !OriginalEvents.TryAdd(instance.handle, session))
                throw new InvalidOperationException("The FMOD song event could not be registered.");
            registered = true;
            CheckFmod(setFmodCallback(instance.handle, OriginalAudioCallback, SongCallbacks), "attaching original streams");
            CheckFmod(instance.setPaused(true), "pausing the song event");
            CheckFmod(instance.start(), "starting the song event");
            if (mix == PreviewMix.None)
            {
                CheckFmod(instance.release(), "releasing the song event to the engine");
                released = true;
            }
            CheckFmod(RuntimeManager.StudioSystem.flushCommands(), "loading the song event");
            StemMixer.CheckCancellation(Cancelled);

            if (fullBacking)
            {
                try
                {
                    if (BackingMix.Apply(instance))
                        log.LogDebug($"Matched full backing mix to instrument tracks for '{package.Id}'.");
                }
                catch (Exception error) { log.LogDebug($"Could not adjust the backing mix: {error.Message}"); }
            }

            // Previews and menu music use the recording length, independent of the gameplay timeline.
            var gameLength = !menu && preview is null && package.GameplayEndMs is > 0
                ? package.GameplayEndMs.Value
                : OriginalSongLength(duration, package.RecordingLengthMs, package.HasBackingVocals);
            var audio = new SongAudio(instance, entry.Song.Name.Original, checked((int)gameLength), speed);
            if (!released && !KeepPreview(mix, epoch, instance, audio))
                CheckFmod(instance.release(), "releasing the preview to the engine");
            return audio;
        }
        catch
        {
            if (instance.handle != IntPtr.Zero)
            {
                instance.stop(FMOD.Studio.STOP_MODE.IMMEDIATE);
                if (!released)
                    instance.release();
                RuntimeManager.StudioSystem.flushCommands();
            }
            if (!registered || OriginalEvents.TryRemove(instance.handle, out _))
                session.Close();
            throw;
        }
    }

    // The scanner excludes optional backing vocals from the timeline when other music is present.
    // A longer secondary recording must not extend gameplay beyond that timeline.
    private static long OriginalSongLength(uint duration, long songLength, bool hasBackingVocals)
        => hasBackingVocals && songLength > 0 ? songLength : Math.Max(duration, songLength);

    private static uint AddOriginalSound(OriginalAudioSession session, SongStem stem, Sound sound, IDisposable lifetime = null)
    {
        try
        {
            session.Sounds.Add(stem, sound.handle);
            if (lifetime is not null)
            {
                try { session.StreamLifetimes.Add(sound.handle, lifetime); }
                catch { session.Sounds.Remove(stem); throw; }
            }
        }
        catch
        {
            ReleaseOriginalSound(sound.handle, lifetime);
            throw;
        }
        return stem != SongStem.CountIn && sound.getLength(out var length, TIMEUNIT.MS) == RESULT.OK ? length : 0;
    }

    private static void ReleaseOriginalSound(IntPtr sound, IDisposable lifetime)
    {
        var result = releaseFmodSound(sound);
        if (lifetime is null)
            return;
        if (result is RESULT.OK or RESULT.ERR_INVALID_HANDLE)
            lifetime.Dispose();
        else
            log.LogWarning($"FMOD could not release an audio stream: {result}.");
    }

    private static bool RecoverableMixError(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException
            or OutOfMemoryException;

    private static uint? OpenMixedStem(FMOD.System core, Package package, SongStem stem, string[] sources,
        OriginalAudioSession session, bool preview, Func<bool> cancelled)
    {
        using var archive = SngPackage.Hold(sources[0]);
        if (preview)
        {
            var chart = package.Entry["Chart"];
            if (chart?["PreviewStart"] is JsonValue startValue && startValue.TryGetValue<int>(out var start)
                && chart["PreviewEnd"] is JsonValue endValue && endValue.TryGetValue<int>(out var end)
                && start >= 0 && end > start && end - start <= PreviewStemMixer.MaxLengthMs)
            {
                var stream = PreviewStemMixer.Open(core, sources, start, end, cancelled, out var lifetime,
                    splitDrums: stem == SongStem.Drums);
                return AddOriginalSound(session, stem, stream, lifetime);
            }
            // A malformed legacy manifest must never trigger a full-song preview mix.
            return null;
        }
        string outputWave = null;
        try
        {
            if (!StemMixer.TryCreateInMemory(core, sources, cancelled, out var sound, out var rate, out var mixLifetime,
                splitDrums: stem == SongStem.Drums))
                outputWave = LongStemMixer.Render(sources, rate, cancelled, splitDrums: stem == SongStem.Drums);

            if (outputWave is not null)
            {
                StemMixer.CheckCancellation(cancelled);
                var extra = new CREATESOUNDEXINFO { cbsize = sizeof(CREATESOUNDEXINFO), ignoresetfilesystem = 1 };
                CheckFmod(core.createStream(outputWave, MODE.DEFAULT, ref extra, out sound), "opening the mixed audio stream");
                try { session.TemporaryAudio.Add(outputWave); }
                catch
                {
                    sound.release();
                    throw;
                }
                outputWave = null;
            }
            return AddOriginalSound(session, stem, sound, mixLifetime);
        }
        finally
        {
            if (outputWave is not null)
                LongStemMixer.Delete(outputWave);
        }
    }

    internal static void CheckFmod(RESULT result, string operation)
    {
        if (result != RESULT.OK)
            throw new InvalidOperationException($"FMOD returned {result} while {operation}.");
    }

    internal static bool HasMultipleStreams(IntPtr instance) =>
        OriginalEvents.TryGetValue(instance, out var session) && session.Sounds.Count > 1;

    private static RESULT HandleOriginalAudioEvent(EVENT_CALLBACK_TYPE type, IntPtr instance, IntPtr parameters)
    {
        if (!OriginalEvents.TryGetValue(instance, out var session))
            return RESULT.OK;

        try
        {
            if (type == EVENT_CALLBACK_TYPE.DESTROYED)
            {
                if (OriginalEvents.TryRemove(instance, out _))
                    session.Close();
                return RESULT.OK;
            }

            if (type != EVENT_CALLBACK_TYPE.CREATE_PROGRAMMER_SOUND || parameters == IntPtr.Zero)
                return RESULT.OK;
            var name = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(parameters));
            var stem = name switch
            {
                "BackingTrack" => SongStem.BackingTrack,
                "Guitar" => SongStem.Guitar,
                "Bass" => SongStem.Bass,
                "Rhythm" => SongStem.Rhythm,
                "Keys" => SongStem.Keys,
                "Drums" => SongStem.Drums,
                "Vocals" => SongStem.Vocals,
                "CountIn" => SongStem.CountIn,
                _ => SongStem.Max,
            };
            if (session.Sounds.TryGetValue(stem, out var sound))
            {
                Marshal.WriteIntPtr(parameters, 8, sound);
                Marshal.WriteInt32(parameters, 16, -1);
                Interlocked.Increment(ref session.Bindings);
            }
            return RESULT.OK;
        }
        catch (Exception error)
        {
            log.LogError($"The FMOD programmer sound callback failed: {error.Message}");
            return RESULT.ERR_INTERNAL;
        }
    }

    private static IntPtr LoadAudio(IntPtr node, IntPtr cancellationSource, IntPtr method)
    {
        if (!Nodes.TryGetValue(node, out var id))
            return originalAudio(node, cancellationSource, method);

        if (WasCanceled(cancellationSource)) return IntPtr.Zero;
        var preview = Volatile.Read(ref previewRequest);
        var previewAllowed = preview?.CancellationSource == cancellationSource
            && preview.Package.Id == id && IsCurrentPreview(preview);
        var menu = MenuRequest(cancellationSource);
        var package = previewAllowed ? preview.Package : menu?.Song ?? Volatile.Read(ref selectedLocalSong)?.Package;
        if (package?.Id != id || package.OriginalAudio != null || !previewAllowed && menu is null && !CanLoadSelectedSong(package))
            return IntPtr.Zero;

        try
        {
            lock (package)
            {
                if (package.AudioHandle == IntPtr.Zero)
                {
                    var handle = (IntPtr)NativeMemory.AllocZeroed(16);
                    Marshal.WriteInt32(handle, 8, package.AudioLength);
                    if (!AudioHandles.TryAdd(handle, package))
                    {
                        NativeMemory.Free((void*)handle);
                        throw new InvalidOperationException("The audio stream address is already registered.");
                    }
                    // Keep this fixed header for the session. FMOD callbacks may refer to it after closing the file.
                    package.AudioHandle = handle;
                }
                if (package.AudioFile is null)
                {
                    var file = File.OpenRead(package.AudioPath);
                    if (file.Length != package.AudioLength)
                    {
                        file.Dispose();
                        throw new InvalidDataException("The audio file changed after scanning the song. Restart to reload it.");
                    }
                    package.AudioFile = file;
                }
                package.AudioUsers++;
                return package.AudioHandle;
            }
        }
        catch (Exception error)
        {
            log.LogError($"Could not open audio for '{package.Id}': {error.Message}");
        }
        return IntPtr.Zero;
    }

    private static bool ReadAudio(void* __0, int* __1, byte* __2, int __3, ref int __result)
    {
        if (!AudioHandles.TryGetValue((IntPtr)__0, out var package))
            return true;

        __result = -1;
        if (__1 == null || __2 == null || __3 < 0 || *__1 < 0)
            return false;

        lock (package)
        {
            if (package.AudioFile is null)
                return false;

            var position = *__1;
            var count = Math.Min(__3, Math.Max(0, package.AudioLength - position));
            if (count == 0)
            {
                __result = 0;
                return false;
            }

            try
            {
                var read = 0;
                var destination = new Span<byte>(__2, count);
                while (read < count)
                {
                    var next = RandomAccess.Read(package.AudioFile.SafeFileHandle, destination[read..], (long)position + read);
                    if (next == 0)
                        break;
                    read += next;
                }
                *__1 = position + read;
                __result = read;
            }
            catch (IOException error)
            {
                log.LogError($"Audio read failed for '{package.Id}': {error.Message}");
            }
        }
        return false;
    }

    private static bool CloseAudio(void* __0)
    {
        if (!AudioHandles.TryGetValue((IntPtr)__0, out var package))
            return true;

        lock (package)
        {
            if (package.AudioUsers > 0 && --package.AudioUsers == 0)
            {
                package.AudioFile?.Dispose();
                package.AudioFile = null;
            }
        }
        return false;
    }

    private sealed class Package
    {
        private readonly Lazy<string> legacyChartRevision;
        private readonly byte[] manifestDigest;

        internal Package(string id, JsonObject entry, JsonObject manifest, byte[] manifestDigest, FileInfo chart,
            string audioPath, int audioLength, Dictionary<SongStem, string[]> originalAudio, bool hasBackingVocals)
        {
            Id = id;
            this.manifestDigest = manifestDigest;
            if (manifest["PowerByDifficulty"] is JsonObject variants)
            {
                try { Power = new PowerPhrases(variants); }
                catch (Exception error)
                {
                    log.LogWarning($"Ignoring invalid difficulty power data for {id}: {error.Message}");
                }
            }
            InstrumentalChartHash = manifest["InstrumentalChartHash"]?.GetValue<string>();
            BandChartHash = manifest["BandChartHash"]?.GetValue<string>();
            NonLeadInstrumentalChartHash = manifest["NonLeadInstrumentalChartHash"]?.GetValue<string>();
            VocalChartHash = manifest["VocalChartHash"]?.GetValue<string>();
            GameplayEndMs = manifest["GameplayEndMs"]?.GetValue<int>();
            Entry = entry;
            var author = entry["Chart"]?["Author"];
            if (author is JsonArray names) author = names.Count > 0 ? names[0] : null;
            if (author is JsonValue credit && credit.TryGetValue<string>(out var text))
                Author = ChartCredits.Author(text, entry["Song"]["Artist"].GetValue<string>());
            Genres = manifest["Genres"] as JsonObject;
            ChartPath = chart.FullName;
            RatingSource = QuickplayRatings.Describe(id, entry, chart, out var ratedVocals);
            HasVocalRating = ratedVocals;
            RecordingLengthMs = RatingSource.SongLengthMs;
            if (string.IsNullOrWhiteSpace(RatingSource.ManifestHash))
                legacyChartRevision = new Lazy<string>(ReadLegacyChartRevision);
            AudioPath = audioPath;
            AudioLength = audioLength;
            if (originalAudio is not null)
                StemRouting.Apply(originalAudio, GetPartDifficulties(this, Instrument.FiveFretRhythm) is not null);
            OriginalAudio = originalAudio;
            HasBackingVocals = hasBackingVocals;
        }

        internal string Id { get; }
        internal string Author { get; }
        internal string[] IdenticalIds { get; set; } = Array.Empty<string>();
        internal JsonObject Entry { get; }
        internal JsonObject Genres { get; }
        internal string ChartPath { get; }
        private string InstrumentalChartHash { get; }
        private string BandChartHash { get; }
        private string NonLeadInstrumentalChartHash { get; }
        private string VocalChartHash { get; }
        internal PowerPhrases Power { get; }
        internal string RevisionFor(Instrument instrument)
            => instrument switch
            {
                Instrument.Band => BandChartHash ?? ChartRevision,
                Instrument.Vocals => VocalChartHash ?? ChartRevision,
                Instrument.FiveFretGuitar => InstrumentalChartHash ?? ChartRevision,
                _ => NonLeadInstrumentalChartHash ?? InstrumentalChartHash ?? ChartRevision,
            };
        internal string ChartRevision => legacyChartRevision is null ? RatingSource.ManifestHash : legacyChartRevision.Value;
        internal QuickplayRatings.Source RatingSource { get; }
        internal bool HasVocalRating { get; }
        internal string AudioPath { get; }
        internal int AudioLength { get; }
        internal Dictionary<SongStem, string[]> OriginalAudio { get; }
        internal bool HasBackingVocals { get; }
        internal int RecordingLengthMs { get; }
        internal int? GameplayEndMs { get; }
        internal IntPtr AudioHandle { get; set; }
        internal FileStream AudioFile { get; set; }
        internal int AudioUsers { get; set; }
        private int splitDrumsFailureReported;
        private int backingFailureReported;

        internal bool TryReportSplitDrumsFailure() => Interlocked.Exchange(ref splitDrumsFailureReported, 1) == 0;
        internal bool TryReportBackingFailure() => Interlocked.Exchange(ref backingFailureReported, 1) == 0;

        private string ReadLegacyChartRevision()
        {
            try
            {
                using var file = File.OpenRead(ChartPath);
                using var hash = SHA256.Create();
                return Convert.ToHexString(hash.ComputeHash(file));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                log.LogWarning($"Could not identify the chart revision for '{Id}': {error.Message}");
                return null;
            }
        }

        internal bool HasSameInput(Package next)
        {
            // The scan worker already read the entire manifest, including genres and power overrides.
            // Check derived timing, chart identity, duplicate groups and routed audio separately.
            if (!manifestDigest.AsSpan().SequenceEqual(next.manifestDigest) || RatingSource != next.RatingSource
                || !IdenticalIds.AsSpan().SequenceEqual(next.IdenticalIds)
                || AudioPath != next.AudioPath || AudioLength != next.AudioLength || HasBackingVocals != next.HasBackingVocals)
                return false;
            if (OriginalAudio is null || next.OriginalAudio is null)
                return OriginalAudio is null && next.OriginalAudio is null;
            if (OriginalAudio.Count != next.OriginalAudio.Count)
                return false;
            foreach (var (stem, sources) in OriginalAudio)
                if (!next.OriginalAudio.TryGetValue(stem, out var paths) || !sources.AsSpan().SequenceEqual(paths))
                    return false;
            return true;
        }
    }

    private sealed record LocalSelection(Package Package, GameplayType Type, byte[][] Powers, bool LoadingGameplay = true, int DrumTier = -1)
    {
        internal PreparedChart Prepared;
        internal Task<LyricPlayback.Track> SourceTrack { get; } = LyricPlayback.Prepare(
            Package.Id, Package.GameplayEndMs ?? Package.RecordingLengthMs,
            lyrics: Package.Entry["Difficulty"]?["Vocals"] == null, stage: Type != GameplayType.Practice);
    }
    private sealed record PreviewRequest(Package Package, IntPtr CancellationSource, int? Epoch = null);

    private sealed class OriginalAudioSession
    {
        internal Dictionary<SongStem, IntPtr> Sounds { get; } = new();
        internal Dictionary<IntPtr, IDisposable> StreamLifetimes { get; } = new();
        internal List<string> TemporaryAudio { get; } = new();
        internal int Bindings;
        private int closed;

        internal void Close()
        {
            if (Interlocked.Exchange(ref closed, 1) != 0)
                return;
            foreach (var sound in Sounds.Values)
            {
                StreamLifetimes.TryGetValue(sound, out var lifetime);
                ReleaseOriginalSound(sound, lifetime);
            }
            foreach (var path in TemporaryAudio)
            {
                try
                {
                    File.Delete(path);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    log?.LogDebug($"Could not remove a temporary mix: {error.Message}");
                }
            }
        }
    }
}
