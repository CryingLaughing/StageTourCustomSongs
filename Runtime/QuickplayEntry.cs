using System;
using BepInEx.Logging;
using Gilzoide.FlexUi;
using HarmonyLib;
using Il2CppInterop.Runtime;
using RebirthClient.Common;
using RebirthClient.Common.Localization;
using RebirthClient.Common.Menu;
using RebirthClient.Common.Players;
using RebirthClient.Menu;
using RebirthClient.Menu.MusicLibrary;
using RebirthCommon.Song;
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
        Patch(patches, typeof(MusicLibrary), nameof(MusicLibrary.RefreshSongList), nameof(UpdateSourceCount));
        Patch(patches, typeof(MusicLibrary), nameof(MusicLibrary.ShowSortingAndFiltering), nameof(FilterPanelChanged));
        QuickplaySearch.Install(patches);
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

    private static bool IsLocalSongLibrary() => QuickplayCatalog.Ready && QuickplayCatalog.IsPlayableLibrary(library);

    private static void UpdateVisibility()
    {
        var visible = IsLocalSongLibrary();
        QuickplaySearch.Attach(visible ? library : null);
        QuickplayNavigation.Attach(visible ? library : null);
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
            QuickplaySearch.AddRow(menu, staging.transform, parent, index);
            NativeCustomSetlists.AddSelectors(menu, staging.transform, parent, index + 4);
            QuickplayNavigation.AddRow(menu, staging.transform, parent, index + 1);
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

    internal static GameObject AddFindCommand(SortingAndFilteringMenu menu, Transform staging, Transform parent,
        int index, string label, Action onSubmit)
    {
        var clone = UnityObject.Instantiate(menu._artistFilterButton, staging, false);
        var command = clone.gameObject;
        command.SetActive(false);
        command.name = $"Custom Songs {label}";
        clone.enabled = false;
        var button = command.GetComponent<ButtonNavigatable>();
        button._onSubmit = new Button.ButtonClickedEvent();
        button._onPlayerSubmit = new UnityEvent<Player>();
        button._onHoldSubmit = new UnityEvent<Player>();
        button._onSelected = new UnityEvent();
        button.AddOnSubmitListener(DelegateSupport.ConvertDelegate<UnityAction>(onSubmit));
        foreach (var localized in command.GetComponentsInChildren<LocalizeText>(true))
            localized.enabled = false;
        clone._mainText.text = label;
        clone._sideText.text = "";
        UnityObject.Destroy(clone);
        PlaceRow(command, parent, index);
        return command;
    }

    private static void SetVisible(bool visible)
    {
        if (!visible) FindResetLabel.Restore();
        QuickplaySearch.SetVisible(visible);
        QuickplayNavigation.SetVisible(visible);
        NativeCustomSetlists.ShowSelectors(visible && QuickplayCatalog.IsLocalQuickplay(library));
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

    internal static void RestoreAllSources() => ApplySourceFilter(SourceFilter.All);

    private static void ApplySourceFilter(SourceFilter filter)
    {
        try
        {
            if (IsLocalSongLibrary())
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
        if (library && library._sortingAndFilteringMenu == __instance
            && __instance._mainMenu.activeSelf && !__instance._filterListMenu.activeSelf)
        {
            var refreshSelection = NativeCustomSetlists.Selected != null
                && QuickplayCatalog.CurrentSourceFilter == SourceFilter.All;
            NativeCustomSetlists.ResetSelectors();
            QuickplaySearch.Clear();
            ApplySourceFilter(SourceFilter.All);
            // The native reset ran with the previous Game/Folder selection.
            // A source change already refreshes Find. Otherwise rebuild its
            // category totals together with the song list.
            if (refreshSelection)
            {
                if (__instance.isActiveAndEnabled) __instance.Refresh();
                else QuickplayCatalog.Refresh();
            }

            // A wider total can inherit the measured width of the filtered
            // count until Find is reopened. Remeasure once on reset.
            var counter = library._filterFoundSongsText;
            if (counter && counter.isActiveAndEnabled && counter.GetComponent<FlexLayout>() is { } layout)
            {
                var node = layout.LayoutNode;
                if (node.HasMeasureFunc()) node.SetDirty();
                layout.RefreshRootLayoutImmediate();
            }
        }
    }

    private static void FilterPanelChanged(MusicLibrary __instance)
    {
        if (__instance == library && !library._sortingAndFilteringMenu.isActiveAndEnabled)
            QuickplaySearch.RefreshMatches();
    }

    private static void UpdateSourceCount(MusicLibrary __instance)
    {
        if (!QuickplayCatalog.Ready || !QuickplayCatalog.IsPlayableLibrary(__instance)
            || __instance._filterFoundSongsText is not { } counter || !counter || !counter.gameObject.activeInHierarchy
            || string.IsNullOrEmpty(__instance._foundSongsLocalizationKey) || GlobalVariables.Songs?.Cache is not { } stock)
            return;

        try
        {
            if (SongList.Sort == SongAttribute.Playlist && !QuickplaySearch.HasQuery(__instance))
            {
                if (NativeCustomSetlists.FilteredSongCount is { } count)
                    counter.text = Localize.KeyTemplate(__instance._foundSongsLocalizationKey,
                        CountArgument("showing", count), CountArgument("total", NativeCustomSetlists.VisibleCustomCount));
                return;
            }
            var officialCount = stock.Count;
            var customCount = QuickplayCatalog.ScopedCustomCount;
            var total = QuickplayCatalog.CurrentSourceFilter switch
            {
                SourceFilter.Custom => customCount,
                SourceFilter.Official => officialCount,
                SourceFilter.None => 0,
                _ => officialCount + customCount,
            };
            if (total < 0 || QuickplayCatalog.CurrentSourceFilter == SourceFilter.Official)
                return;

            // The catalog's RefreshSongList finalizer clears the scoped source and attribute filters after postfixes.
            var showing = QuickplayCatalog.RefreshedSongCount(stock);
            if (showing >= 0 && showing <= total)
                counter.text = Localize.KeyTemplate(__instance._foundSongsLocalizationKey,
                    CountArgument("showing", showing), CountArgument("total", total));
        }
        catch (Exception error)
        {
            Log.LogWarning($"Could not update the Quickplay song count: {error.Message}");
        }
    }

    private static unsafe Il2CppSystem.ValueTuple<string, Il2CppSystem.Object> CountArgument(string name, int count)
        => new(name, new Il2CppSystem.Object(IL2CPP.il2cpp_value_box(Il2CppClassPointerStore<int>.NativeClassPtr, (IntPtr)(&count))));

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
        FindResetLabel.Restore();
        NativeCustomSetlists.ReleaseSelectors();
        QuickplaySearch.Release();
        QuickplayNavigation.Release();
        if (customRow)
            UnityObject.Destroy(customRow);
        if (officialRow)
            UnityObject.Destroy(officialRow);
        custom = official = null;
        customRow = officialRow = null;
    }
}
