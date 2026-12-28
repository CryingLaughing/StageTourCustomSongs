using System;
using System.Collections.Generic;
using System.Globalization;
using BepInEx.Logging;
using Gilzoide.FlexUi;
using Gilzoide.FlexUi.Yoga;
using HarmonyLib;
using Il2CppInterop.Runtime;
using RebirthClient;
using RebirthClient.Common;
using RebirthClient.Common.Menu;
using RebirthClient.Common.Menu.EnumIcons;
using RebirthClient.Menu.MusicLibrary;
using RebirthCommon.Engine;
using RebirthCommon.Info;
using RebirthCommon.Song;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace StageTourCustomSongs;

internal static class QuickplayPersonalBests
{
    internal const string TableName = "Stage Tour Personal Bests";
    private const string EmptyScore = "—";
    private const float TitleHeight = 34f;
    private const float ColumnHeadingHeight = 31f;
    private const float RowHeight = 30f;
    private const float RowGap = 2f;
    private static readonly ManualLogSource Log = BepInEx.Logging.Logger.CreateLogSource("Custom Songs Personal Bests");
    private static readonly Difficulty[] Tiers =
    {
        Difficulty.Beginner, Difficulty.Easy, Difficulty.Medium, Difficulty.Hard, Difficulty.Expert, Difficulty.ExpertPlus,
    };
    private static readonly Dictionary<IntPtr, BestTable> Tables = new();
    private static readonly HashSet<IntPtr> FailedTables = new();

    internal static void Install(Harmony patches)
    {
        Patch(patches, typeof(MusicLibrary), "UpdateBestRunDisplay", nameof(UpdateMainCard));
        Patch(patches, typeof(SongListItem), nameof(SongListItem.RefreshBestRun), nameof(UpdateSongRow));
        Patch(patches, typeof(MoreInfoPanel), nameof(MoreInfoPanel.Initialize), nameof(UpdateMoreInfo));
        Patch(patches, typeof(MoreInfoPanel), nameof(MoreInfoPanel.ShowIntensityBreakdownTab), nameof(UpdateMoreInfo));
        Patch(patches, typeof(IntensitiesExpandedDisplay), "RefreshDisplay", nameof(UpdateInstrument));
        Patch(patches, typeof(MusicLibrary), "OnDisable", nameof(LibraryDisabled));
        Patch(patches, typeof(MusicLibrary), "OnDestroy", nameof(LibraryDestroyed));
    }

    private static void Patch(Harmony patches, Type type, string method, string hook)
    {
        var target = AccessTools.DeclaredMethod(type, method) ?? throw new MissingMethodException(type.FullName, method);
        patches.Patch(target, postfix: new HarmonyMethod(typeof(QuickplayPersonalBests), hook));
    }

    private static bool TryGetMode(MusicLibrary library, out GameplayMode mode)
    {
        mode = default;
        return QuickplayCatalog.Ready && GlobalVariables.Players?.ActivePlayerCount == 1
            && QuickplayCatalog.TryGetLocalQuickplayMode(library, out mode);
    }

    private static bool TryGetMainCardSelection(MusicLibrary library, out Instrument instrument, out Difficulty? difficulty,
        out GameplayMode mode)
    {
        instrument = default;
        difficulty = default;
        mode = default;
        if (!QuickplayCatalog.Ready || !QuickplayCatalog.TryGetLocalQuickplayMode(library, out mode)
            || library.MenuState is not { } menu)
            return false;
        if (library.IsBand)
        {
            instrument = Instrument.Band;
            return mode == GameplayMode.Standard;
        }
        var players = GlobalVariables.Players.ActivePlayers;
        if (!players.MoveNext() || players.Current.Item1.Profile is not { } profile)
            return false;
        var selection = profile.GetInstrumentSelection(menu.GameplayParameters.GlobalModifiers);
        instrument = library.DisplayedInstrument;
        if (instrument == Instrument.Band)
            instrument = selection.Instrument;
        difficulty = selection.Difficulty;
        return true;
    }

    private static void UpdateMainCard(MusicLibrary __instance, SongEntry __0)
    {
        var id = __0?.Id;
        if (!QuickplayCatalog.IsKnownCustom(id)
            || !TryGetMainCardSelection(__instance, out var instrument, out var difficulty, out var mode))
        {
            LibraryDisabled(__instance);
            return;
        }

        var saved = CustomSongs.TryGetPersonalBest(id, instrument, difficulty, mode, out var best);
        if (__instance._playerScoreText)
        {
            var score = saved ? best.Score.ToString("N0", CultureInfo.CurrentCulture) : EmptyScore;
            __instance._playerScoreText.text = difficulty is not { } tier ? score
                : NativeCustomVocals.AllowsSelection(instrument, tier, GameplayType.Quickplay, mode)
                    ? $"<size=72%>{TierName(tier)}</size>  {score}" : EmptyScore;
        }
        if (__instance._fcIcon && __instance._enumIcon)
            __instance._fcIcon.sprite = __instance._enumIcon.IconForFC(saved && best.FullCombo);
        if (mode == GameplayMode.Judgements)
        {
            if (__instance._gradeIcon && __instance._enumIcon)
                __instance._gradeIcon.sprite = GradeSprite(__instance._enumIcon, saved ? best.Accuracy : null);
        }
        else
            __instance.UpdateBestRunStars(saved ? best.Stars : 0f);
    }

    private static void UpdateSongRow(SongListItem __instance)
    {
        var id = __instance._entry?.Id;
        if (!QuickplayCatalog.IsKnownCustom(id)
            || !TryGetMainCardSelection(__instance._musicLibrary, out var instrument, out var difficulty, out var mode))
            return;
        var saved = CustomSongs.TryGetPersonalBest(id, instrument, difficulty, mode, out var best);
        if (mode == GameplayMode.Judgements)
        {
            if (__instance._letterGrade && __instance._enumIcons)
            {
                var accuracy = saved ? best.Accuracy : null;
                __instance._letterGrade.gameObject.SetActive(accuracy.HasValue);
                if (accuracy.HasValue)
                    __instance._letterGrade.sprite = GradeSprite(__instance._enumIcons, accuracy);
            }
        }
        else if (__instance._starsContainer)
        {
            __instance._starsContainer.gameObject.SetActive(saved);
            if (saved)
                __instance._starsContainer.Initialize(best.Stars);
        }
    }

    private static void UpdateMoreInfo(MoreInfoPanel __instance)
    {
        var library = Object.FindObjectOfType<MusicLibrary>();
        if (!library || library._moreInfoPanel?.Pointer != __instance.Pointer)
            return;
        UpdateTable(library, __instance, __instance._songEntry, library._expandedIntensityDisplay);
    }

    private static void UpdateInstrument(IntensitiesExpandedDisplay __instance)
    {
        var entry = __instance._cachedEntry;
        if (!QuickplayCatalog.IsKnownCustom(entry?.Id) && !Tables.ContainsKey(__instance.Pointer))
            return;
        var library = Object.FindObjectOfType<MusicLibrary>();
        if (library && library._expandedIntensityDisplay?.Pointer == __instance.Pointer && library._moreInfoPanel is { } moreInfo)
            UpdateTable(library, moreInfo, moreInfo._songEntry, __instance);
    }

    private static void UpdateTable(MusicLibrary library, MoreInfoPanel moreInfo, SongEntry entry, IntensitiesExpandedDisplay expanded)
    {
        if (!expanded)
            return;
        var key = expanded.Pointer;
        Tables.TryGetValue(key, out var table);
        var id = entry?.Id;
        if (!TryGetMode(library, out var mode) || !QuickplayCatalog.IsKnownCustom(id))
        {
            table?.Hide();
            return;
        }
        if (!moreInfo._intensityBreakdownTab || !moreInfo._intensityBreakdownTab.activeInHierarchy || FailedTables.Contains(key))
            return;
        try
        {
            if (table is null)
            {
                table = new BestTable(library, expanded.transform);
                Tables.Add(key, table);
            }
            table.Show(id, expanded._currentInstrument, mode);
        }
        catch (Exception error)
        {
            table?.Hide();
            FailedTables.Add(key);
            Log.LogWarning($"Could not display the local Quickplay personal bests: {error.Message}");
        }
    }

    private static void LibraryDisabled(MusicLibrary __instance)
    {
        if (__instance._expandedIntensityDisplay is { } expanded && Tables.TryGetValue(expanded.Pointer, out var table))
            table.Hide();
    }

    private static void LibraryDestroyed(MusicLibrary __instance)
    {
        if (__instance._expandedIntensityDisplay is not { } expanded)
            return;
        FailedTables.Remove(expanded.Pointer);
        if (Tables.Remove(expanded.Pointer, out var table))
            table.Destroy();
    }

    private static string TierName(Difficulty tier) => tier == Difficulty.ExpertPlus ? "Expert+" : tier.ToString();

    private static Sprite GradeSprite(EnumIconConfig icons, float? accuracy) => accuracy.HasValue
        ? icons.IconFor(LetterGradeHelper.FromJudgementsAccuracy(accuracy.Value))
        : icons.IconForNoLetterGrade();

    private static string PartName(Instrument instrument) => instrument switch
    {
        Instrument.FiveFretGuitar => "Lead",
        Instrument.FiveFretRhythm => "Groove",
        Instrument.FourLaneDrums => "Drums",
        Instrument.ProDrums => "Pro Drums",
        Instrument.FourLanePad => "4-Lane",
        Instrument.FiveLanePad => "5-Lane",
        _ => instrument.ToString(),
    };

    private sealed class BestTable
    {
        private readonly GameObject root;
        private readonly FlexLayout chart;
        private readonly YGValue stockChartHeight;
        private readonly Vector3 stockChartScale;
        private readonly RectTransform panel;
        private readonly RectTransform columns;
        private readonly BestColumn first;
        private readonly BestColumn second;
        private readonly TextMeshProUGUI empty;
        private string shownSong;
        private Instrument shownInstrument;
        private GameplayMode shownMode;
        private bool resizedChart;

        internal BestTable(MusicLibrary library, Transform parent)
        {
            var template = library._playerScoreText;
            if (!template || !library._enumIcon)
                throw new InvalidOperationException("The native score row template was not found.");
            var scoreRow = template.transform.parent.gameObject;
            var parentLayout = parent.GetComponent<FlexLayout>();
            chart = parent.Find("Chart")?.GetComponent<FlexLayout>();
            panel = parent.GetComponent<RectTransform>();
            if (!parentLayout || !panel || !chart)
                throw new InvalidOperationException("The native radar layout was not found.");
            stockChartHeight = chart.Height;
            stockChartScale = chart.transform.localScale;
            var layout = MakeLayout(TableName, parent, FlexDirection.Column);
            root = layout.gameObject;
            root.SetActive(false);
            try
            {
                layout.Configuration = parentLayout.Configuration;
                layout.Width = YGValue.Percent(100);
                layout.MarginTop = 10f;
                layout.FlexShrink = 0f;
                var heading = MakeLabel(template, layout.transform, "Header", 22f);
                heading.text = "Personal bests";
                heading.fontStyle = FontStyles.Bold;
                Place(heading.rectTransform, 0f, 1f, 0f, TitleHeight, 12f, 12f);
                columns = MakeRect("Instruments", layout.transform);
                first = new BestColumn(columns, scoreRow, template, library);
                second = new BestColumn(columns, scoreRow, template, library);
                empty = MakeLabel(template, layout.transform, "No chart", 20f);
                empty.text = "No chart for this instrument";
                Place(empty.rectTransform, 0f, 1f, TitleHeight + RowGap, RowHeight, 12f, 12f);
            }
            catch
            {
                Object.Destroy(root);
                throw;
            }
        }

        internal void Show(string id, Instrument instrument, GameplayMode mode)
        {
            if (root.activeSelf && shownSong == id && shownInstrument == instrument && shownMode == mode)
                return;
            shownSong = id;
            shownInstrument = instrument;
            shownMode = mode;
            var firstInstrument = instrument;
            if (instrument is Instrument.FourLaneDrums or Instrument.ProDrums)
                firstInstrument = CustomSongs.HasCustomPart(id, Instrument.FourLaneDrums) ? Instrument.FourLaneDrums : Instrument.ProDrums;
            var firstRows = first.Show(id, firstInstrument, mode);
            var secondRows = firstInstrument == Instrument.FourLaneDrums ? second.Show(id, Instrument.ProDrums, mode) : 0;
            if (secondRows == 0)
                second.Hide();
            var rowCount = Math.Max(firstRows, secondRows);
            columns.gameObject.SetActive(rowCount > 0);
            empty.text = instrument == Instrument.Vocals && mode == GameplayMode.Judgements && CustomSongs.HasCustomPart(id, instrument)
                ? "Vocals are unavailable in Judgements" : "No chart for this instrument";
            empty.gameObject.SetActive(rowCount == 0);
            var columnHeight = ColumnHeadingHeight + RowGap + rowCount * (RowHeight + RowGap);
            var tableHeight = TitleHeight + RowGap + (rowCount == 0 ? RowHeight : columnHeight);
            Place(columns, 0f, 1f, TitleHeight + RowGap, columnHeight);
            first.PlaceColumn(0f, secondRows == 0 ? 1f : 0.5f, columnHeight);
            if (secondRows > 0)
                second.PlaceColumn(0.5f, 1f, columnHeight);
            var height = panel.rect.height > 0f ? panel.rect.height : 760f;
            var stockHeight = stockChartHeight.Unit == Unit.Percent ? height * stockChartHeight.Value / 100f : height * 0.9f;
            // The stock radar wraps its chart (90%) and bar (10%) into two full-width rows.
            // The chart's centered axis labels have fixed offsets, so scale its visuals to fit the reserved height.
            var availableHeight = Math.Max(0f, stockHeight - tableHeight - 14f);
            chart.Height = availableHeight;
            var scale = stockHeight > 0f ? availableHeight / stockHeight : 1f;
            chart.transform.localScale = new Vector3(stockChartScale.x * scale, stockChartScale.y * scale, stockChartScale.z);
            resizedChart = true;
            var layout = root.GetComponent<FlexLayout>();
            layout.Height = tableHeight;
            root.SetActive(true);
            layout.FullRefreshRootLayoutImmediate();
        }

        internal void Hide()
        {
            if (root && root.activeSelf)
                root.SetActive(false);
            if (resizedChart && chart)
            {
                chart.Height = stockChartHeight;
                chart.transform.localScale = stockChartScale;
            }
            resizedChart = false;
        }

        internal void Destroy()
        {
            Hide();
            Object.Destroy(root);
        }
    }

    private sealed class BestColumn
    {
        private readonly RectTransform root;
        private readonly TextMeshProUGUI heading;
        private readonly ResultRow[] rows = new ResultRow[Tiers.Length];

        internal BestColumn(Transform parent, GameObject scoreTemplate, TextMeshProUGUI labelTemplate, MusicLibrary library)
        {
            root = MakeRect("Part", parent);
            heading = MakeLabel(labelTemplate, root, "Instrument", 20f);
            heading.fontStyle = FontStyles.Bold;
            Place(heading.rectTransform, 0f, 1f, 0f, ColumnHeadingHeight);
            for (var index = 0; index < Tiers.Length; index++)
                rows[index] = new ResultRow(root, scoreTemplate, labelTemplate, library, Tiers[index]);
        }

        internal int Show(string id, Instrument instrument, GameplayMode mode)
        {
            var title = PartName(instrument);
            root.gameObject.name = title;
            heading.text = title;
            var visible = 0;
            foreach (var row in rows)
                if (row.Show(id, instrument, mode))
                {
                    row.PlaceRow(ColumnHeadingHeight + RowGap + visible * (RowHeight + RowGap));
                    visible++;
                }
            root.gameObject.SetActive(visible > 0);
            return visible;
        }

        internal void PlaceColumn(float left, float right, float height) => Place(root, left, right, 0f, height, 12f, 12f);

        internal void Hide() => root.gameObject.SetActive(false);
    }

    private sealed class ResultRow
    {
        private readonly GameObject root;
        private readonly RectTransform rect;
        private readonly TextMeshProUGUI score;
        private readonly TextMeshProUGUI accuracy;
        private readonly Image fc;
        private readonly Image grade;
        private readonly GameObject starGroup;
        private readonly Star[] stars;
        private readonly MusicLibrary library;
        private readonly Difficulty tier;

        internal ResultRow(Transform parent, GameObject scoreTemplate, TextMeshProUGUI labelTemplate, MusicLibrary library,
            Difficulty tier)
        {
            this.library = library;
            this.tier = tier;
            rect = MakeRect(tier.ToString(), parent);
            root = rect.gameObject;
            var difficulty = MakeLabel(labelTemplate, rect, "Difficulty", 19f);
            difficulty.text = TierName(tier);
            Place(difficulty.rectTransform, 0f, 0.29f, 0f, RowHeight, 0f, 5f);
            score = MakeLabel(labelTemplate, rect, "Score Text", 19f);
            score.alignment = TextAlignmentOptions.MidlineRight;
            Place(score.rectTransform, 0.29f, 1f, 0f, RowHeight, 0f, 130f);
            var emblems = CloneDecoration(scoreTemplate.transform.Find("Emblem Container"), rect);
            grade = emblems.Find("Grade").GetComponent<Image>();
            grade.transform.SetParent(rect, false);
            grade.preserveAspect = true;
            Place(grade.rectTransform, 1f, 1f, (RowHeight - 18f) / 2f, 18f, -96f, 76f);
            fc = emblems.Find("FC").GetComponent<Image>();
            Place(emblems.GetComponent<RectTransform>(), 1f, 1f, (RowHeight - 18f) / 2f, 18f, -118f, 100f);
            Place(fc.rectTransform, 0f, 1f, 0f, 18f);
            accuracy = MakeLabel(labelTemplate, rect, "Accuracy", 17f);
            accuracy.alignment = TextAlignmentOptions.MidlineRight;
            Place(accuracy.rectTransform, 1f, 1f, 0f, RowHeight, -72f, 0f);
            var starLayout = CloneDecoration(scoreTemplate.transform.Find("StarContainer"), rect);
            starGroup = starLayout.gameObject;
            Place(starLayout.GetComponent<RectTransform>(), 1f, 1f, (RowHeight - 18f) / 2f, 18f, -96f, 0f);
            stars = starGroup.GetComponentsInChildren<Star>(true);
            for (var index = 0; index < stars.Length; index++)
            {
                var left = index * 19f;
                Place(stars[index].GetComponent<RectTransform>(), 0f, 0f, 0f, 18f, left, -left - 18f);
            }
        }

        internal void PlaceRow(float top) => Place(rect, 0f, 1f, top, RowHeight);

        internal bool Show(string id, Instrument instrument, GameplayMode mode)
        {
            var hasChart = NativeCustomVocals.AllowsSelection(instrument, tier, GameplayType.Quickplay, mode)
                && CustomSongs.HasCustomDifficulty(id, instrument, tier);
            root.SetActive(hasChart);
            if (!hasChart)
                return false;
            var saved = CustomSongs.TryGetPersonalBest(id, instrument, tier, mode, out var best);
            score.text = saved ? best.Score.ToString("N0", CultureInfo.CurrentCulture) : EmptyScore;
            fc.sprite = library._enumIcon.IconForFC(saved && best.FullCombo);
            var judgements = mode == GameplayMode.Judgements;
            starGroup.SetActive(!judgements);
            accuracy.gameObject.SetActive(judgements);
            grade.gameObject.SetActive(judgements);
            if (judgements)
            {
                var bestAccuracy = saved ? best.Accuracy : null;
                accuracy.text = bestAccuracy?.ToString("P2", CultureInfo.CurrentCulture) ?? EmptyScore;
                grade.sprite = GradeSprite(library._enumIcon, bestAccuracy);
                return true;
            }
            for (var index = 0; index < stars.Length; index++)
            {
                if (saved && best.Stars >= 6f)
                    stars[index].SetGold();
                else
                    stars[index].SetEarned(saved && best.Stars >= index + 1);
            }
            return true;
        }
    }

    private static FlexLayout MakeLayout(string name, Transform parent, FlexDirection direction)
    {
        var gameObject = new GameObject(name, Il2CppType.Of<RectTransform>(), Il2CppType.Of<FlexLayout>());
        gameObject.transform.SetParent(parent, false);
        var layout = gameObject.GetComponent<FlexLayout>();
        layout.FlexDirection = direction;
        layout.AlignItems = Align.Stretch;
        layout.Configuration = parent.GetComponent<FlexLayout>()?.Configuration;
        return layout;
    }

    private static RectTransform MakeRect(string name, Transform parent)
    {
        var gameObject = new GameObject(name, Il2CppType.Of<RectTransform>());
        gameObject.transform.SetParent(parent, false);
        return gameObject.GetComponent<RectTransform>();
    }

    private static void Place(RectTransform rect, float left, float right, float top, float height,
        float leftInset = 0f, float rightInset = 0f)
    {
        rect.anchorMin = new Vector2(left, 1f);
        rect.anchorMax = new Vector2(right, 1f);
        rect.offsetMin = new Vector2(leftInset, -top - height);
        rect.offsetMax = new Vector2(-rightInset, -top);
        rect.localScale = Vector3.one;
    }

    private static TextMeshProUGUI MakeLabel(TextMeshProUGUI template, Transform parent, string name, float fontSize)
    {
        var gameObject = new GameObject(name, Il2CppType.Of<RectTransform>(), Il2CppType.Of<TextMeshProUGUI>());
        gameObject.transform.SetParent(parent, false);
        var text = gameObject.GetComponent<TextMeshProUGUI>();
        text.font = template.font;
        text.fontSharedMaterial = template.fontSharedMaterial;
        text.color = template.color;
        ConfigureLabel(text, fontSize);
        return text;
    }

    private static Transform CloneDecoration(Transform template, Transform parent)
    {
        var gameObject = Object.Instantiate(template.gameObject, parent, false);
        gameObject.name = template.name;
        foreach (var layout in gameObject.GetComponentsInChildren<FlexLayout>(true))
            layout.enabled = false;
        foreach (var graphic in gameObject.GetComponentsInChildren<Graphic>(true))
            graphic.raycastTarget = false;
        return gameObject.transform;
    }

    private static void ConfigureLabel(TextMeshProUGUI text, float fontSize)
    {
        text.enableAutoSizing = false;
        text.enableWordWrapping = false;
        text.fontSize = fontSize;
        text.margin = Vector4.zero;
        text.lineSpacing = 0f;
        text.alignment = TextAlignmentOptions.MidlineLeft;
        text.overflowMode = TextOverflowModes.Ellipsis;
        text.raycastTarget = false;
    }
}
