using System;
using System.Collections.Generic;
using HarmonyLib;
using RebirthClient.Menu.MusicLibrary;
using RebirthCommon.Song;
using TMPro;
using UnityEngine;

namespace StageTourCustomSongs;

internal static class QuickplayText
{
    private static readonly Dictionary<IntPtr, LabelStyle> Original = new();

    internal static void Install(Harmony patches)
    {
        patches.Patch(AccessTools.DeclaredMethod(typeof(SongListItem), nameof(SongListItem.Initialize)),
            prefix: new HarmonyMethod(typeof(QuickplayText), nameof(StyleSongRow)));
        patches.Patch(AccessTools.DeclaredMethod(typeof(MusicLibrary), nameof(MusicLibrary.SongEntrySelected)),
            prefix: new HarmonyMethod(typeof(QuickplayText), nameof(StyleSongDetails)));
        patches.Patch(AccessTools.DeclaredMethod(typeof(MusicLibrary), "OnDisable"),
            postfix: new HarmonyMethod(typeof(QuickplayText), nameof(RestoreLabels)));
    }

    private static void StyleSongRow(SongListItem __instance, SongEntry __1)
    {
        var custom = CustomSongs.IsCustomSong(__1?.Id);
        StyleLabel(__instance._songNameText, custom);
        StyleLabel(__instance._artistNameText, custom);
    }

    private static void StyleSongDetails(MusicLibrary __instance, SongEntry __0)
    {
        var custom = CustomSongs.IsCustomSong(__0?.Id);
        StyleLabel(__instance._trackNameText, custom);
        StyleLabel(__instance._trackArtistText, custom);
        StyleLabel(__instance._albumText, custom);
    }

    private static void StyleLabel(TMP_Text label, bool custom)
    {
        if (!label)
            return;
        if (!custom)
        {
            if (Original.Remove(label.Pointer, out var original))
                original.Restore();
            return;
        }
        if (!label.font || Original.ContainsKey(label.Pointer))
            return;

        var font = label.font;
        Original.Add(label.Pointer, new LabelStyle(label, font, label.fontSharedMaterial, label.richText));
        label.richText = false;
        label.font = LibraryFonts.ForMenu(font);
    }

    private static void RestoreLabels()
    {
        foreach (var original in Original.Values)
            original.Restore();
        Original.Clear();
    }

    private sealed record LabelStyle(TMP_Text Label, TMP_FontAsset Font, Material Material, bool RichText)
    {
        internal void Restore()
        {
            if (!Label)
                return;
            Label.font = Font;
            Label.fontSharedMaterial = Material;
            Label.richText = RichText;
        }
    }
}
