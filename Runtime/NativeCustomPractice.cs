using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using BepInEx.Logging;
using HarmonyLib;
using RebirthClient.Common;
using RebirthClient.Common.Audio;
using RebirthClient.Common.Menu;
using RebirthClient.Common.Playback;
using RebirthClient.Common.Progression;
using RebirthClient.Gameplay;
using RebirthClient.Gameplay.Menu;
using RebirthClient.Menu.MusicLibrary;
using RebirthCommon.Info;
using RebirthCommon.Parsing;
using RebirthCommon.Song;

namespace StageTourCustomSongs;

internal static class NativeCustomPractice
{
    private const int ListBufferOffset = 0x10;
    private const int ArrayLengthOffset = 0x18;
    private const int ArrayDataOffset = 0x20;
    private const int SectionSize = 16;
    private static readonly ManualLogSource Log = BepInEx.Logging.Logger.CreateLogSource("Custom Songs Practice");

    internal static bool IsPracticeLibrary(MusicLibrary library)
        => library && library.isActiveAndEnabled
            && library.MenuState is { } menu
            && menu.GameplayParameters is { Type: GameplayType.Practice, Mode: GameplayMode.Standard }
            && GlobalVariables.Social?.IsInRoom == false
            && GlobalVariables.Players?.ActivePlayerCount == 1;

    internal static bool IsActiveCustomPractice(GameplayManager gameplay)
        => gameplay && gameplay.GameplayType == GameplayType.Practice
            && gameplay.Song?.Id is { } id
            && id == CustomSongs.SelectedCustomSongId;

    internal static void Install(Harmony patches)
    {
        var onSongLooped = AccessTools.DeclaredMethod(typeof(PracticeManager), "OnSongLooped")
            ?? throw new MissingMethodException(typeof(PracticeManager).FullName, "OnSongLooped");
        var updateSectionStats = AccessTools.DeclaredMethod(typeof(ProgressionTracker), nameof(ProgressionTracker.UpdateSectionStats))
            ?? throw new MissingMethodException(typeof(ProgressionTracker).FullName, nameof(ProgressionTracker.UpdateSectionStats));
        var selectSection = AccessTools.DeclaredMethod(typeof(PracticeSectionSelect), nameof(PracticeSectionSelect.SelectSectionIndex))
            ?? throw new MissingMethodException(typeof(PracticeSectionSelect).FullName, nameof(PracticeSectionSelect.SelectSectionIndex));
        const string bindRow = "RebirthClient_Common_Menu_IDynamicNavProvider_InitializeListItemAt";
        var initializeItem = AccessTools.DeclaredMethod(typeof(PracticeSectionSelect), bindRow)
            ?? throw new MissingMethodException(typeof(PracticeSectionSelect).FullName, bindRow);
        patches.Patch(onSongLooped, prefix: new HarmonyMethod(typeof(NativeCustomPractice), nameof(CountCustomLoop)));
        patches.Patch(updateSectionStats, prefix: new HarmonyMethod(typeof(NativeCustomPractice), nameof(SaveStockSectionStats)));
        patches.Patch(selectSection, prefix: new HarmonyMethod(typeof(NativeCustomPractice), nameof(BeginSection)),
            finalizer: new HarmonyMethod(typeof(NativeCustomPractice), nameof(EndSection)));
        patches.Patch(AccessTools.DeclaredMethod(typeof(SongPlayer), nameof(SongPlayer.DoResume)),
            postfix: new HarmonyMethod(typeof(NativeCustomPractice), nameof(ResumeSection)));
        patches.Patch(initializeItem, postfix: new HarmonyMethod(typeof(NativeCustomPractice), nameof(ShowChartLabel)));
    }

    private static void ShowChartLabel(PracticeSectionSelect __instance, DynamicNavItem __0, int __1)
    {
        // The selector has already localized the name passed to Initialize.
        // Read the chart's own label to keep custom names and percentages intact.
        var gameplay = __instance.GameplayManager;
        if (!IsActiveCustomPractice(gameplay) || __0?.TryCast<PracticeSectionItem>()?._sectionText is not { } text
            || gameplay.PracticeManager?.Sections is not { } sections || (uint)__1 >= (uint)sections.Count
            || __1 >= (int.MaxValue - ArrayDataOffset) / SectionSize)
            return;
        var buffer = Marshal.ReadIntPtr(sections.Pointer, ListBufferOffset);
        if (buffer == IntPtr.Zero || Marshal.ReadInt64(buffer, ArrayLengthOffset) < sections.Count) return;
        var name = Marshal.ReadIntPtr(buffer, ArrayDataOffset + __1 * SectionSize + sizeof(long));
        if (name != IntPtr.Zero)
        {
            text.richText = false;
            text.text = Il2CppInterop.Runtime.IL2CPP.Il2CppStringToManaged(name);
        }
    }

    private static bool CountCustomLoop(PracticeManager __instance)
    {
        if (!IsActiveCustomPractice(__instance.GameplayManager))
            return true;

        // Stock OnSongLooped only counts repeats and awards a progression achievement on the fifth.
        __instance._sectionRepeatCount++;
        return false;
    }

    private static bool SaveStockSectionStats(SongEntry __0, ref bool __result)
    {
        if (__0?.Id is not { } id || id != CustomSongs.SelectedCustomSongId)
            return true;

        __result = false;
        return false;
    }

    // A paused seek at a modified speed can start each stream as it finishes buffering.
    // Position all stems at the normal rate, then restore the selected speed before playback.
    private readonly record struct PracticeSeek(SongPlayer Player, SongAudio Audio, float Speed, long Start);

    private static void BeginSection(PracticeSectionSelect __instance, ref int __0, out PracticeSeek __state)
    {
        __state = default;
        pendingResume = default;
        IncludeCoincidentSections(__instance, ref __0);
        try
        {
            if (__instance._startIndex < 0)
                return;
            var gameplay = __instance.GameplayManager;
            if (!IsActiveCustomPractice(gameplay) || gameplay.SongSpeedPercentage == 100
                || gameplay._songPlayer?._audio is not { } audio)
                return;
            var instance = audio._eventInstance;
            if (!CustomSongs.HasMultipleStreams(instance.handle)
                || instance.getPaused(out var paused) != FMOD.RESULT.OK || !paused)
                return;

            __state = new PracticeSeek(gameplay._songPlayer, audio, gameplay.SongSpeedPercentage / 100f, Stopwatch.GetTimestamp());
            audio.SetSpeed(1f);
            CustomSongs.CheckFmod(FMODUnity.RuntimeManager.StudioSystem.flushCommands(), "preparing the Practice seek");
        }
        catch (Exception error)
        {
            Log.LogWarning($"Could not prepare Practice audio: {error.Message}");
        }
    }

    private static void EndSection(PracticeSeek __state, Exception __exception)
    {
        if (__state.Audio is null)
            return;
        try
        {
            // The native section selection queues the seek. Finish it while still paused.
            try
            {
                CustomSongs.CheckFmod(FMODUnity.RuntimeManager.StudioSystem.flushCommands(), "positioning Practice audio");
            }
            finally
            {
                __state.Audio.SetSpeed(__state.Speed);
            }

            var player = __state.Player;
            if (__exception == null && player.Paused && player._seeked)
            {
                long elapsedUs = (long)((Stopwatch.GetTimestamp() - __state.Start) * (1_000_000d / Stopwatch.Frequency));
                pendingResume = new ResumeOffset(player.Pointer, player._inputTimeBase.Value, elapsedUs,
                    (long)Math.Ceiling(1d / __state.Speed));
            }
        }
        catch (Exception error)
        {
            Log.LogWarning($"Could not finish Practice audio positioning: {error.Message}");
        }
    }

    private readonly record struct ResumeOffset(IntPtr Player, long InputBase, long WaitUs, long RoundingUs);
    private static ResumeOffset pendingResume;

    private static void ResumeSection(SongPlayer __instance)
    {
        var pending = pendingResume;
        if (pending.Player == IntPtr.Zero || pending.Player != __instance.Pointer)
            return;
        pendingResume = default;
        // Resume rebuilds the input clock using this frame's timestamp. Converting
        // one song microsecond back to wall time can round by up to 1 / speed.
        // A later resume already has a fresh timestamp and needs no adjustment.
        var current = __instance._inputTimeBase.Value;
        if (__instance._seeked && Math.Abs(current - pending.InputBase) <= pending.RoundingUs)
            __instance._inputTimeBase = Microseconds.FromMicroseconds(checked(current + pending.WaitUs));
    }

    private static void IncludeCoincidentSections(PracticeSectionSelect __instance, ref int __0)
    {
        try
        {
            var gameplay = __instance.GameplayManager;
            var first = __instance._startIndex;
            if (first < 0 || !IsActiveCustomPractice(gameplay) || gameplay.PracticeManager?.Sections is not { } sections)
                return;

            var start = Math.Min(first, __0);
            var end = Math.Max(first, __0);
            var count = sections.Count;
            if (start < 0 || end >= count - 1 || count > (int.MaxValue - ArrayDataOffset) / SectionSize)
                return;

            // The stock ref-return accessor uses this rooted backing array. Each section starts
            // with its Int64 timestamp, followed by the native string reference.
            var buffer = Marshal.ReadIntPtr(sections.Pointer, ListBufferOffset);
            if (buffer == IntPtr.Zero || Marshal.ReadInt64(buffer, ArrayLengthOffset) < count)
                return;
            var position = Marshal.ReadInt64(buffer, ArrayDataOffset + end * SectionSize);
            var lastCoincident = end;
            while (lastCoincident + 1 < count
                && Marshal.ReadInt64(buffer, ArrayDataOffset + (lastCoincident + 1) * SectionSize) == position)
                lastCoincident++;
            if (lastCoincident == end)
                return;

            __instance._startIndex = start;
            __0 = lastCoincident;
        }
        catch (Exception error)
        {
            Log.LogDebug($"Could not inspect coincident Practice sections: {error.Message}");
        }
    }
}
