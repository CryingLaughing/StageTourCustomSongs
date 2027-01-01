using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using BepInEx.Configuration;
using Cysharp.Threading.Tasks;
using HarmonyLib;
using RebirthClient.Common.Audio;
using RebirthClient.Common.Helpers;
using RebirthClient.Menu;
using RebirthCommon.Song;
using GameCancellationSource = Il2CppSystem.Threading.CancellationTokenSource;

namespace StageTourCustomSongs;

public sealed unsafe partial class CustomSongs
{
    private static ConfigEntry<bool> customMenuMusic;
    private static MusicPlayer currentPlayer;
    private static bool switchMusic;
    private static bool closingMenuMusic;
    private static MenuLoad menuLoad;
    private static readonly List<MenuLoad> menuTasks = new();
    private static readonly MenuShuffle rotation = new();
    private static Dictionary<string, Package> rotationLibrary;

    private sealed record MenuLoad(MusicPlayer Player, GameCancellationSource Source, SongEntry Entry, Package Song)
    {
        internal UniTask<SongAudio> Task;
    }

    internal static bool CustomMenuMusic => customMenuMusic?.Value == true;
    internal static bool MenuMusicAvailable => customMenuMusic != null;

    private void InstallMenuMusic()
    {
        var hooks = new Harmony(HarmonyId + ".menu-music");
        try
        {
            Install(hooks, typeof(MusicPlayer), "NextSong", nameof(ChooseMenuSong));
            Install(hooks, typeof(MusicPlayer), "OnDisable", nameof(LeaveMenuPlayer), postfix: true);
            customMenuMusic = Config.Bind("Music", "CustomMenuMusic", true,
                "Play shuffled custom songs instead of the default main menu music.");
        }
        catch (Exception error)
        {
            hooks.UnpatchSelf();
            Log.LogWarning($"Using default menu music: {error.Message}");
        }
    }

    internal static void ToggleMenuMusic()
    {
        customMenuMusic.Value = !customMenuMusic.Value;
        rotationLibrary = null;
        switchMusic = true;
    }

    // Dismissing the library during shutdown can ask the main menu to play a
    // new song after the audio system has already started releasing resources.
    internal static void StopMenuMusicRequests()
    {
        closingMenuMusic = true;
        try { menuLoad?.Source.Cancel(); }
        catch (Exception error) { log.LogDebug($"Menu music cancellation: {error.Message}"); }
    }

    private static void LeaveMenuPlayer(MusicPlayer __instance)
    {
        if (currentPlayer?.Pointer != __instance.Pointer) return;
        currentPlayer = null;
        if (menuLoad?.Player.Pointer == __instance.Pointer)
        {
            // OnDisable has already cancelled the load and released the current song.
            Volatile.Write(ref menuLoad, null);
            __instance._pickingSong = false;
        }
    }

    // Let MusicPlayer own the playing song, menu volume and end-of-track detection.
    // Keep the game's official queue and song container intact even during custom playback.
    private static bool ChooseMenuSong(MusicPlayer __instance)
    {
        if (closingMenuMusic) return false;
        currentPlayer = __instance;
        switchMusic = false;
        if (!CustomMenuMusic) return true;
        if (menuLoad != null) return false;
        var songs = Volatile.Read(ref published);
        if (!ReferenceEquals(rotationLibrary, songs))
        {
            rotation.Reset(songs.Keys.Where(id => !IsHiddenCopy(songs, id)));
            rotationLibrary = songs;
        }
        if (!rotation.TryPick(out var id)) return true;
        try
        {
            var entry = LocalQuickplayCatalog?[id];
            if (entry == null) throw new InvalidOperationException("No song entry.");
            __instance._cancellation?.Cancel();
            __instance._cancellation?.Dispose();
            __instance._song?.Dispose();
            __instance._song = null;
            __instance._pickingSong = true;
            var source = new GameCancellationSource();
            __instance._cancellation = source;
            var load = new MenuLoad(__instance, source, entry, songs[id]);
            Volatile.Write(ref menuLoad, load);
            load.Task = SongEntryExtensions.LoadAudio(entry, 1f, source.Token, MusicPlayer._songPlayerExcludedStems);
            menuTasks.Add(load);
        }
        catch (Exception error)
        {
            Volatile.Write(ref menuLoad, null);
            __instance._pickingSong = false;
            SkipMenuSong(id, error);
        }
        return false;
    }

    private static void SkipMenuSong(string id, Exception error)
    {
        rotation.Reject();
        log.LogWarning($"Skipping menu song '{id}': {error.Message}");
    }

    internal static void UpdateMenuMusic()
    {
        if (closingMenuMusic) return;
        for (int i = menuTasks.Count - 1; i >= 0; i--)
        {
            var load = menuTasks[i];
            SongAudio audio = null;
            try
            {
                if (load.Task.Status == UniTaskStatus.Pending) continue;
                audio = load.Task.GetAwaiter().GetResult();
                if (menuLoad == load && !switchMusic)
                {
                    if (audio == null || audio.LengthMS <= 0) throw new InvalidOperationException("No playable audio.");
                    var start = load.Entry.Chart.AudioStart;
                    audio.SetVolume(.5f);
                    audio.SetPosition(start.HasValue ? Math.Max(0d, start.Value / 1000d - 1d) : 0d);
                    audio.SetPlaying(true);
                    load.Player._previouslyPlayedSong = load.Entry;
                    load.Player._song = audio;
                    rotation.Played(load.Song.Id);
                    audio = null;
                }
            }
            catch (Exception error)
            {
                if (menuLoad == load && !switchMusic) SkipMenuSong(load.Song.Id, error);
            }
            menuTasks.RemoveAt(i);
            if (menuLoad == load)
            {
                Volatile.Write(ref menuLoad, null);
                load.Player._pickingSong = false;
            }
            audio?.Dispose();
        }

        if (!switchMusic && (!CustomMenuMusic || ReferenceEquals(rotationLibrary, Volatile.Read(ref published)))) return;
        if (currentPlayer && currentPlayer.isActiveAndEnabled && !currentPlayer._pickingSong)
            currentPlayer.NextSong(10);
    }

    private static MenuLoad MenuRequest(IntPtr source)
    {
        var load = Volatile.Read(ref menuLoad);
        return load != null && load.Source.Pointer == source ? load : null;
    }
}

