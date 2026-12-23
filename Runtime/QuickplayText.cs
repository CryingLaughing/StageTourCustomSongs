using System;
using System.Collections.Generic;
using HarmonyLib;
using Il2CppInterop.Runtime;
using RebirthClient.Common.Menu;
using RebirthClient.Menu.MusicLibrary;
using RebirthCommon.Song;
using TMPro;
using UnityEngine;

namespace StageTourCustomSongs;

internal static class QuickplayText
{
    private static readonly Dictionary<IntPtr, LabelStyle> Original = new();
    private static readonly Dictionary<IntPtr, RowLabel> Rows = new();
    private static readonly HashSet<RowLabel> Pending = new();
    private static Action restoreCredit;

    internal static void Install(Harmony patches)
    {
        patches.Patch(AccessTools.DeclaredMethod(typeof(SongListItem), nameof(SongListItem.Initialize)),
            prefix: new HarmonyMethod(typeof(QuickplayText), nameof(StyleSongRow)),
            postfix: new HarmonyMethod(typeof(QuickplayText), nameof(ShowRowCredit)));
        patches.Patch(AccessTools.DeclaredMethod(typeof(SongListItem), nameof(SongListItem.RefreshBestRun)),
            postfix: new HarmonyMethod(typeof(QuickplayText), nameof(RefreshBadge)));
        patches.Patch(AccessTools.DeclaredMethod(typeof(NavScroller), "LateUpdate"),
            postfix: new HarmonyMethod(typeof(QuickplayText), nameof(LayoutCredits)));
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
        // The same native row can next represent another chart or an official song.
        if (Rows.TryGetValue(__instance.Pointer, out var row)) row.Clear();
        var custom = CustomSongs.IsCustomSong(__1?.Id);
        StyleLabel(__instance._songNameText, custom);
        StyleLabel(__instance._artistNameText, custom);
    }

    private static void ShowRowCredit(SongListItem __instance)
    {
        var author = CustomSongs.RowCredit(__instance._entry?.Id);
        if (author is null || !__instance._artistNameText || !__instance._songNameText) return;
        if (!Rows.TryGetValue(__instance.Pointer, out var row) || !row.Label)
            Rows[__instance.Pointer] = row = new RowLabel(__instance);
        row.Show(author);
        Pending.Add(row);
    }

    private static void RefreshBadge(SongListItem __instance)
    {
        if (Rows.TryGetValue(__instance.Pointer, out var row) && row.Visible) Pending.Add(row);
    }

    // Wait for the native layout and personal bests to finish updating the row.
    private static void LayoutCredits()
    {
        if (Pending.Count == 0) return;
        foreach (var row in Pending)
            if (row.Label && row.Visible) row.Layout();
        Pending.Clear();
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
        var name = CustomSongs.ChartAuthor(__instance._songEntry?.Id);
        if (name is null) return;

        // Initialize can select a tab itself. Always start from the native
        // artist line, even if the nested tab callback already added credit.
        var original = label.text;
        var artist = CustomSongText.Clean(original);
        var folder = NativeCustomSetlists.FolderFor(__instance._songEntry?.Id);
        var credit = $" · Chart by {name}" + (string.IsNullOrEmpty(folder) ? "" : " · " + folder);
        if (artist.EndsWith(credit, StringComparison.Ordinal)) return;
        ClearCredit();
        if (artist.Length == 0) return;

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
        Pending.Clear();
        foreach (var row in Rows.Values)
        {
            row.Clear();
            if (row.Label) UnityEngine.Object.Destroy(row.Label.gameObject);
        }
        Rows.Clear();
        foreach (var original in Original.Values)
            original.Restore();
        Original.Clear();
    }

    private sealed class RowLabel
    {
        private readonly SongListItem item;
        private readonly TMP_Text title, artist;
        private Vector4 titleMargin, artistMargin;
        internal readonly TextMeshProUGUI Label;
        internal bool Visible { get; private set; }

        internal RowLabel(SongListItem item)
        {
            this.item = item;
            title = item._songNameText;
            artist = item._artistNameText;
            var go = new GameObject("Chart author", Il2CppType.Of<RectTransform>(), Il2CppType.Of<TextMeshProUGUI>());
            go.SetActive(false);
            Label = go.GetComponent<TextMeshProUGUI>();
            var rect = Label.rectTransform;
            rect.SetParent(artist.transform, false);
            rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(1f, 0.5f);
            Label.raycastTarget = false;
            Label.richText = true;
            Label.font = artist.font;
            Label.fontSharedMaterial = artist.fontSharedMaterial;
            Label.fontSizeMax = artist.fontSize * 0.9f;
            Label.fontSizeMin = artist.fontSize * 0.7f;
            Label.enableAutoSizing = true;
            Label.textWrappingMode = TextWrappingModes.NoWrap;
            Label.overflowMode = TextOverflowModes.Ellipsis;
            Label.alignment = TextAlignmentOptions.MidlineRight;
            Label.color = new Color32(142, 207, 255, 255);
            Label.parseCtrlCharacters = false;
        }

        internal void Show(string author)
        {
            titleMargin = title.margin;
            artistMargin = artist.margin;
            Label.text = $"<color=#ADBACB>Chart by</color> <noparse>{author}</noparse>";
            Visible = true;
        }

        internal void Clear()
        {
            if (!Visible) return;
            Visible = false;
            if (Label) Label.gameObject.SetActive(false);
            if (title) title.margin = titleMargin;
            if (artist) artist.margin = artistMargin;
        }

        internal void Layout()
        {
            var row = item.GetComponent<RectTransform>();
            var parent = artist.rectTransform;
            var left = Edge(row, parent, false);
            var right = row.rect.xMax - (left - row.rect.xMin);
            // The native grade and star widgets share the trailing edge.
            if (item._letterGrade && item._letterGrade.gameObject.activeInHierarchy)
                right = Math.Min(right, Edge(row, item._letterGrade.rectTransform, false) - 10f);
            if (item._starsContainer && item._starsContainer.gameObject.activeInHierarchy)
                right = Math.Min(right, Edge(row, item._starsContainer.GetComponent<RectTransform>(), false) - 10f);
            var width = (right - left) * 0.46f;
            Label.gameObject.SetActive(width > 0);
            if (width <= 0) return;
            var rect = Label.rectTransform;
            rect.sizeDelta = new Vector2(width, 32f);
            var mid = parent.InverseTransformPoint(title.rectTransform.TransformPoint(title.rectTransform.rect.center));
            rect.anchoredPosition = new Vector2(right - Edge(row, parent, true), (mid.y - parent.rect.center.y) * 0.5f);
            var end = right - Math.Min(width, Label.preferredWidth) - 12f;
            Reserve(title, titleMargin, row, end);
            Reserve(artist, artistMargin, row, end);
        }

        private static float Edge(RectTransform row, RectTransform child, bool right)
            => row.InverseTransformPoint(child.TransformPoint(new Vector3(right ? child.rect.xMax : child.rect.xMin, 0f, 0f))).x;

        private static void Reserve(TMP_Text text, Vector4 margin, RectTransform row, float end)
        {
            margin.z = Math.Max(margin.z, Edge(row, text.rectTransform, true) - end);
            text.margin = margin;
        }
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
