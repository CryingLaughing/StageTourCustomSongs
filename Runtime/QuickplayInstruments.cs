using System;
using System.Collections.Generic;
using HarmonyLib;
using RebirthClient;
using RebirthClient.Menu.MusicLibrary;
using RebirthCommon.Info;
using RebirthCommon.Song;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace StageTourCustomSongs;

internal static class QuickplayInstruments
{
    private const string MissingValue = "—";
    private const string MissingLabel = "No chart";
    private const string UnratedValue = "…";
    private const string UnratedLabel = "Unrated";
    private static readonly Dictionary<IntPtr, DisplayChanges> Changes = new();

    internal static void Install(Harmony patches)
    {
        patches.Patch(AccessTools.DeclaredMethod(typeof(IntensitiesCondensedDisplay),
                nameof(IntensitiesCondensedDisplay.SetIntensityValues)),
            prefix: Hook(nameof(RestoreCondensed)), postfix: Hook(nameof(ShowCondensedAvailability)));
        patches.Patch(AccessTools.DeclaredMethod(typeof(IntensitiesExpandedDisplay), "RefreshDisplay"),
            prefix: Hook(nameof(RestoreExpanded)), postfix: Hook(nameof(ShowExpandedAvailability)));
        patches.Patch(AccessTools.DeclaredMethod(typeof(MusicLibrary), "ResetSongDependentInformation"),
            prefix: Hook(nameof(RestoreLibrary)));
        patches.Patch(AccessTools.DeclaredMethod(typeof(MusicLibrary), "OnDisable"),
            prefix: Hook(nameof(RestoreLibrary)));
    }

    private static HarmonyMethod Hook(string name) => new(typeof(QuickplayInstruments), name);

    private static void RestoreCondensed(IntensitiesCondensedDisplay __instance) => Restore(__instance);

    private static void RestoreExpanded(IntensitiesExpandedDisplay __instance) => Restore(__instance);

    private static void RestoreLibrary(MusicLibrary __instance)
    {
        Restore(__instance._condensedIntensitiesDisplay);
        Restore(__instance._expandedIntensityDisplay);
    }

    private static void Restore(Component panel)
    {
        if (panel is not null && Changes.Remove(panel.Pointer, out var changes))
            changes.Restore();
    }

    internal static void RepaintRatings(MusicLibrary library, SongEntry entry)
    {
        if (library._condensedIntensitiesDisplay is { } condensed && condensed)
            condensed.SetIntensityValues(entry, library.DisplayedInstrument);
        if (library._expandedIntensityDisplay is { } expanded && expanded && expanded._cachedEntry?.Pointer == entry.Pointer)
            expanded.RefreshDisplay();
    }

    private static void ShowCondensedAvailability(IntensitiesCondensedDisplay __instance,
        SongEntry __0, Instrument __1)
    {
        var id = __0?.Id;
        var rows = __instance._collections;
        if (!QuickplayCatalog.IsKnownCustom(id) || rows is null)
            return;

        DisplayChanges changes = null;
        var missing = false;
        var unrated = false;
        foreach (var row in rows)
        {
            if (row is null)
                continue;
            // The stock display shares one row between drums and Pro Drums.
            var instrument = row.Instrument;
            if (instrument == Instrument.ProDrums && (__1 == Instrument.FourLaneDrums
                || (__1 != Instrument.ProDrums && !CustomSongs.HasCustomPart(id, Instrument.ProDrums))))
                instrument = Instrument.FourLaneDrums;
            if (!CustomSongs.HasCustomPart(id, instrument))
            {
                missing = true;
                changes ??= new DisplayChanges();
                changes.SetText(row.ValueText, MissingValue);
                changes.ClearFill(row.FillImage);
                continue;
            }
            if (IsRatedInstrument(instrument))
            {
                var tier = QuickplayRatings.GetDisplayDifficulty(id, instrument);
                if (tier is { } difficulty && QuickplayRatings.TryGetRating(id, instrument, difficulty, out var rating))
                {
                    if (difficulty != Difficulty.Expert || (instrument != row.Instrument && __1 != instrument))
                        __instance.SetRatingVisuals(row, rating);
                    continue;
                }
            }
            else if (instrument != Instrument.Vocals || CustomSongs.HasCustomVocalRating(id))
                continue;

            unrated = true;
            changes ??= new DisplayChanges();
            changes.SetText(row.ValueText, UnratedValue);
            changes.ClearFill(row.FillImage);
        }

        if (changes is not null)
        {
            var title = __instance.transform.Find("TitleGroup/TitleText");
            var label = title ? title.GetComponent<TextMeshProUGUI>() : null;
            if (label)
            {
                var legend = missing && unrated ? $"{MissingValue} {MissingLabel}  ·  {UnratedValue} {UnratedLabel}"
                    : missing ? $"{MissingValue} {MissingLabel}" : $"{UnratedValue} {UnratedLabel}";
                changes.SetText(label, $"{label.text}  ·  {legend}");
            }
            Changes[__instance.Pointer] = changes;
        }
    }

    private static void ShowExpandedAvailability(IntensitiesExpandedDisplay __instance)
    {
        var id = __instance._cachedEntry?.Id;
        if (!QuickplayCatalog.IsKnownCustom(id))
            return;
        var instrument = ResolveDisplayedDrums(id, __instance._currentInstrument);
        var difficulty = __instance._currentDifficulty;
        var ratedInstrument = IsRatedInstrument(instrument);
        var missing = ratedInstrument ? !CustomSongs.HasCustomDifficulty(id, instrument, difficulty)
            : !CustomSongs.HasCustomPart(id, instrument);
        var unrated = !missing && (instrument == Instrument.Vocals
            ? !CustomSongs.HasCustomVocalRating(id)
            : ratedInstrument && QuickplayRatings.GetState(id, instrument, difficulty) != QuickplayRatings.RatingState.Calculated);
        if (!missing && !unrated)
            return;

        var changes = new DisplayChanges();
        changes.SetText(__instance._intensityValueText, missing ? MissingValue : UnratedValue);
        changes.ClearFill(__instance._intensityBarFill);
        var chart = __instance._chartController;
        if (chart)
            changes.Hide(chart.gameObject);
        changes.SetText(__instance._metricTextOne, missing ? MissingLabel : UnratedLabel);
        changes.SetText(__instance._metricTextTwo, string.Empty);
        changes.SetText(__instance._metricTextThree, string.Empty);
        changes.SetText(__instance._metricTextFour, string.Empty);
        changes.SetText(__instance._metricTextFive, string.Empty);
        Changes[__instance.Pointer] = changes;
    }

    private static bool IsRatedInstrument(Instrument instrument)
        => instrument is Instrument.FiveFretGuitar or Instrument.FiveFretRhythm or Instrument.FourLaneDrums or Instrument.ProDrums;

    internal static Instrument ResolveDisplayedDrums(string id, Instrument instrument)
        => instrument == Instrument.ProDrums && !CustomSongs.HasCustomPart(id, Instrument.ProDrums)
            && CustomSongs.HasCustomPart(id, Instrument.FourLaneDrums) ? Instrument.FourLaneDrums : instrument;

    private sealed class DisplayChanges
    {
        private readonly List<Action> restore = new();

        internal void SetText(TMP_Text label, string text)
        {
            if (!label || label.text == text)
                return;
            var original = label.text;
            label.text = text;
            restore.Add(() =>
            {
                if (label && label.text == text)
                    label.text = original;
            });
        }

        internal void ClearFill(Image image)
        {
            if (!image || image.fillAmount == 0f)
                return;
            var original = image.fillAmount;
            image.fillAmount = 0f;
            restore.Add(() =>
            {
                if (image && image.fillAmount == 0f)
                    image.fillAmount = original;
            });
        }

        internal void Hide(GameObject gameObject)
        {
            if (!gameObject || !gameObject.activeSelf)
                return;
            gameObject.SetActive(false);
            restore.Add(() =>
            {
                if (gameObject)
                    gameObject.SetActive(true);
            });
        }

        internal void Restore()
        {
            for (var index = restore.Count - 1; index >= 0; index--)
                restore[index]();
        }
    }
}
