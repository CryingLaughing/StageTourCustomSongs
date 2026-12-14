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
    private static Action restoreCredit;

    internal static void Install(Harmony patches)
    {
        patches.Patch(AccessTools.DeclaredMethod(typeof(SongListItem), nameof(SongListItem.Initialize)),
            prefix: new HarmonyMethod(typeof(QuickplayText), nameof(StyleSongRow)));
        patches.Patch(AccessTools.DeclaredMethod(typeof(MusicLibrary), nameof(MusicLibrary.SongEntrySelected)),
            prefix: new HarmonyMethod(typeof(QuickplayText), nameof(StyleSongDetails)));
        foreach (var method in new[] { nameof(MoreInfoPanel.Initialize), nameof(MoreInfoPanel.ShowLeaderboardTab),
                     nameof(MoreInfoPanel.ShowIntensityBreakdownTab) })
            patches.Patch(AccessTools.DeclaredMethod(typeof(MoreInfoPanel), method),
                prefix: new HarmonyMethod(typeof(QuickplayText), nameof(ClearCredit)),
                postfix: new HarmonyMethod(typeof(QuickplayText), nameof(ShowCredit)));
        patches.Patch(AccessTools.DeclaredMethod(typeof(MoreInfoPanel), nameof(MoreInfoPanel.Deinitialize)),
            prefix: new HarmonyMethod(typeof(QuickplayText), nameof(ClearCredit)));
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

    private static void ShowCredit(MoreInfoPanel __instance)
    {
        var label = __instance._artistName;
        if (!label || !label.font) return;
        var entry = __instance._songEntry;
        if (!CustomSongs.IsCustomSong(entry?.Id) || entry.Chart?.Author is not { Length: > 0 } authors) return;
        var name = CustomSongText.Clean(authors[0]);
        if (name.Length == 0) return;

        // Initialize can select a tab itself. Always start from the native
        // artist line, even if the nested tab callback already added credit.
        var original = label.text;
        var artist = CustomSongText.Clean(original);
        var credit = $" · Chart by {name}";
        if (artist.EndsWith(credit, StringComparison.Ordinal)) return;
        ClearCredit();
        // The scanner uses the artist as a fallback when there is no charter.
        if (artist.Length == 0 || name.Equals(artist, StringComparison.OrdinalIgnoreCase)) return;

        // More Info reuses the same two-line header for every song.
        var credited = artist + credit;
        var wrapping = label.textWrappingMode;
        var overflow = label.overflowMode;
        var autosize = label.enableAutoSizing;
        var size = label.fontSize;
        var min = label.fontSizeMin;
        var max = label.fontSizeMax;
        restoreCredit = () =>
        {
            if (!label) return;
            StyleLabel(label, false);
            label.textWrappingMode = wrapping;
            label.overflowMode = overflow;
            label.enableAutoSizing = autosize;
            label.fontSize = size;
            label.fontSizeMin = min;
            label.fontSizeMax = max;
            // A nested tab change can happen after the game has already
            // written the next artist. Never overwrite that new label.
            if (label.text == credited) label.text = original;
        };
        StyleLabel(label, true);
        label.textWrappingMode = TextWrappingModes.NoWrap;
        label.overflowMode = TextOverflowModes.Ellipsis;
        label.fontSizeMax = autosize ? max : size;
        label.fontSizeMin = label.fontSizeMax * 0.75f;
        label.enableAutoSizing = true;
        label.text = credited;
    }

    private static void ClearCredit()
    {
        restoreCredit?.Invoke();
        restoreCredit = null;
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
        ClearCredit();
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
