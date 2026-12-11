using System;
using BepInEx.Logging;
using Gilzoide.FlexUi;
using HarmonyLib;
using Il2CppInterop.Runtime;
using RebirthClient.Common;
using RebirthClient.Common.Localization;
using RebirthClient.Common.Menu;
using RebirthClient.Menu;
using RebirthClient.Menu.MusicLibrary;
using RebirthCommon.Info;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;
using SourceFilter = StageTourCustomSongs.QuickplayCatalog.SourceFilter;
using UnityObject = UnityEngine.Object;

namespace StageTourCustomSongs;

internal static class QuickplayEntry
{
    internal const string CustomFilterName = "Stage Tour Custom Source Filter";
    internal const string OfficialFilterName = "Stage Tour Official Source Filter";
    private static readonly ManualLogSource Log = BepInEx.Logging.Logger.CreateLogSource("Custom Songs Quickplay Filters");
    private static MusicLibrary library;
    private static ToggleField custom;
    private static ToggleField official;
    private static GameObject customRow;
    private static GameObject officialRow;
    private static bool templateFailed;

    internal static void Install(Harmony patches)
    {
        Patch(patches, typeof(MusicLibrary), "OnEnable", nameof(PageEnabled));
        Patch(patches, typeof(MusicLibrary), "OnDisable", nameof(PageDisabled));
        Patch(patches, typeof(MusicLibrary), "OnDestroy", nameof(PageDestroyed));
        Patch(patches, typeof(MusicLibrary), "OnPlayerAddedOrRemoved", nameof(PageChanged));
        Patch(patches, typeof(MenuStateManager), "OnSelfJoinedRoom", nameof(UpdateVisibility));
        Patch(patches, typeof(MenuStateManager), "OnSelfLeftRoom", nameof(UpdateVisibility));
        Patch(patches, typeof(SortingAndFilteringMenu), nameof(SortingAndFilteringMenu.ClearAllFilters), nameof(ResetSourceFilter));
    }

    private static void Patch(Harmony patches, Type owner, string name, string replacement)
    {
        var target = AccessTools.DeclaredMethod(owner, name) ?? throw new MissingMethodException(owner.FullName, name);
        patches.Patch(target, postfix: new HarmonyMethod(typeof(QuickplayEntry), replacement));
    }

    private static void PageEnabled(MusicLibrary __instance)
    {
        if (library != __instance)
        {
            ReleaseRows();
            library = __instance;
            templateFailed = false;
        }
        UpdateVisibility();
    }

    private static void PageChanged(MusicLibrary __instance)
    {
        if (library == __instance)
            UpdateVisibility();
    }

    private static void PageDisabled(MusicLibrary __instance)
    {
        if (library == __instance)
            SetVisible(false);
    }

    private static void PageDestroyed(MusicLibrary __instance)
    {
        if (library != __instance)
            return;
        ReleaseRows();
        library = null;
    }

    private static bool IsSoloQuickplay() => QuickplayCatalog.Ready && library && library.isActiveAndEnabled
        && GlobalVariables.Players?.ActivePlayerCount == 1
        && GlobalVariables.Social?.IsInRoom == false
        && GlobalVariables.Social.GetGameplayType() == GameplayType.Quickplay
        && GlobalVariables.Social.GetGameplayMode() == GameplayMode.Standard;

    private static void UpdateVisibility()
    {
        var visible = IsSoloQuickplay();
        if (visible && !customRow && !templateFailed)
            AddFilters();
        SetVisible(visible);
        if (visible)
            SyncToggles();
    }

    private static void AddFilters()
    {
        GameObject staging = null;
        try
        {
            var menu = library._sortingAndFilteringMenu;
            var parent = menu ? menu._mainMenu?.transform : null;
            var title = parent ? parent.Find("FilteringTitle") : null;
            var template = menu ? menu._filterTogglePrefab : null;
            if (!title || !template || !template._toggleField || !template._text)
                throw new InvalidOperationException("The stock Quickplay filter toggle template is unavailable.");

            // Configure clones before Awake wires their native controller and UGUI input.
            staging = new GameObject("Custom source filter staging");
            staging.SetActive(false);
            custom = CreateToggle(template, staging.transform, CustomFilterName, "Custom songs", SourceFilter.Custom, out customRow);
            official = CreateToggle(template, staging.transform, OfficialFilterName, "Official songs", SourceFilter.Official, out officialRow);
            var index = title.GetSiblingIndex() + 1;
            PlaceRow(customRow, parent, index);
            PlaceRow(officialRow, parent, index + 1);
            Log.LogInfo("Added native Custom songs and Official songs Quickplay filters.");
        }
        catch (Exception error)
        {
            ReleaseRows();
            templateFailed = true;
            Log.LogWarning($"Could not add Quickplay source filters: {error.Message}");
        }
        finally
        {
            if (staging)
                UnityObject.Destroy(staging);
        }
    }

    private static ToggleField CreateToggle(FilterToggle template, Transform staging, string name, string label,
        SourceFilter source, out GameObject row)
    {
        var stockToggle = UnityObject.Instantiate(template, staging, false);
        row = stockToggle.gameObject;
        row.SetActive(false);
        row.name = name;
        stockToggle.enabled = false;

        var field = stockToggle._toggleField;
        field._onValueChanged = new UnityEvent<bool>();
        if (field._toggle)
        {
            field._toggle.group = null;
            field._toggle.onValueChanged = new Toggle.ToggleEvent();
        }
        var text = stockToggle._text;
        var localize = text.GetComponent<LocalizeText>();
        if (localize)
            localize.enabled = false;
        text.text = label;
        field.Initialize(Includes(QuickplayCatalog.CurrentSourceFilter, source),
            DelegateSupport.ConvertDelegate<UnityAction<bool>>((Action<bool>)(value => SelectSource(source, value))));
        UnityObject.Destroy(stockToggle);
        return field;
    }

    private static void PlaceRow(GameObject row, Transform parent, int index)
    {
        row.transform.SetParent(parent, false);
        row.transform.SetSiblingIndex(index);
    }

    private static void SetVisible(bool visible)
    {
        if (!customRow || !officialRow || customRow.activeSelf == visible && officialRow.activeSelf == visible)
            return;

        var menu = library?._sortingAndFilteringMenu;
        var group = menu ? menu._navGroup : null;
        if (!visible && group && group.Focused)
        {
            var selected = group.SelectedNavigatable;
            if (selected && (selected.Pointer == custom.Pointer || selected.Pointer == official.Pointer))
            {
                var fallback = menu._artistFilterButton?.GetComponent<ButtonNavigatable>();
                if (fallback && fallback.isActiveAndEnabled)
                    group.SelectNavigatable(fallback, true, SelectionOrigin.Programmatically);
            }
        }
        customRow.SetActive(visible);
        officialRow.SetActive(visible);
        group?.TryCast<HierarchicalNavGroup>()?.SetHierarchyDirty();
        customRow.transform.parent.GetComponent<FlexLayout>()?.FullRefreshRootLayoutImmediate();
    }

    private static void SelectSource(SourceFilter filter, bool selected)
    {
        var current = QuickplayCatalog.CurrentSourceFilter;
        var includeCustom = filter == SourceFilter.Custom ? selected : Includes(current, SourceFilter.Custom);
        var includeOfficial = filter == SourceFilter.Official ? selected : Includes(current, SourceFilter.Official);
        ApplySourceFilter((includeCustom, includeOfficial) switch
        {
            (true, true) => SourceFilter.All,
            (true, false) => SourceFilter.Custom,
            (false, true) => SourceFilter.Official,
            _ => SourceFilter.None
        });
    }

    private static void ApplySourceFilter(SourceFilter filter)
    {
        try
        {
            if (IsSoloQuickplay())
                QuickplayCatalog.SetSourceFilter(filter);
        }
        catch (Exception error)
        {
            Log.LogWarning($"Could not change the Quickplay song source: {error.Message}");
        }
        finally
        {
            SyncToggles();
        }
    }

    private static void ResetSourceFilter(SortingAndFilteringMenu __instance)
    {
        if (library && library._sortingAndFilteringMenu == __instance)
            ApplySourceFilter(SourceFilter.All);
    }

    private static bool Includes(SourceFilter filter, SourceFilter source) => filter == SourceFilter.All || filter == source;

    private static void SyncToggles()
    {
        var source = QuickplayCatalog.CurrentSourceFilter;
        if (custom)
            custom.SetValueWithoutNotify(Includes(source, SourceFilter.Custom));
        if (official)
            official.SetValueWithoutNotify(Includes(source, SourceFilter.Official));
    }

    private static void ReleaseRows()
    {
        if (customRow)
            UnityObject.Destroy(customRow);
        if (officialRow)
            UnityObject.Destroy(officialRow);
        custom = official = null;
        customRow = officialRow = null;
    }
}
