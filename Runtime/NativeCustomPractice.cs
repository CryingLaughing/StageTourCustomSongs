using System;
using System.Runtime.InteropServices;
using BepInEx.Logging;
using HarmonyLib;
using RebirthClient.Common;
using RebirthClient.Common.Progression;
using RebirthClient.Gameplay;
using RebirthClient.Gameplay.Menu;
using RebirthClient.Menu.MusicLibrary;
using RebirthCommon.Info;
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
        patches.Patch(onSongLooped, prefix: new HarmonyMethod(typeof(NativeCustomPractice), nameof(CountCustomLoop)));
        patches.Patch(updateSectionStats, prefix: new HarmonyMethod(typeof(NativeCustomPractice), nameof(SaveStockSectionStats)));
        patches.Patch(selectSection, prefix: new HarmonyMethod(typeof(NativeCustomPractice), nameof(IncludeCoincidentSections)));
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
