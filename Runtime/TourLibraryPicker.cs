using System;
using System.Collections.Generic;
using BepInEx.Logging;
using Gilzoide.FlexUi;
using Gilzoide.FlexUi.Yoga;
using HarmonyLib;
using Il2CppInterop.Runtime;
using RebirthClient.Campaign.NewTourMenu;
using RebirthClient.Common.Localization;
using RebirthClient.Common.Menu;
using RebirthClient.Common.Players;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace StageTourCustomSongs;

internal static class TourLibraryPicker
{
    private static readonly ManualLogSource Log = BepInEx.Logging.Logger.CreateLogSource("Custom Songs Tour Setup");
    private static NewTourMenu menu;
    private static HierarchicalNavGroup group;
    private static ButtonNavigatable standard, all;
    private static TMP_Text description;
    private static Transform summary;
    private static TMP_Text summaryName, summaryDescription;
    private static Vector2 effectSize;
    private static Action restoreEffectName;
    private static FlexLayout menuFlow;
    private static YGValue originalLeft, originalRight;
    private static readonly List<(FlexLayout Layout, YGValue Width)> original = new();
    private static readonly List<(ScrollingUIText Title, Vector2 Position)> titleOrigins = new();
    private static bool choosing;

    internal static void Install(Harmony patches)
    {
        patches.Patch(AccessTools.DeclaredMethod(typeof(NewTourMenu), nameof(NewTourMenu.BeginConfigFlow)),
            postfix: Hook(nameof(Begin)));
        patches.Patch(AccessTools.DeclaredMethod(typeof(TourSizeStep), nameof(TourSizeStep.Initialize)),
            postfix: Hook(nameof(ShowColumn)));
        patches.Patch(AccessTools.DeclaredMethod(typeof(NewTourMenu), nameof(NewTourMenu.NextStep)),
            prefix: Hook(nameof(Advance)));
        patches.Patch(AccessTools.DeclaredMethod(typeof(NewTourMenu), nameof(NewTourMenu.GoToPreviousStep)),
            prefix: Hook(nameof(Back)));
        patches.Patch(AccessTools.DeclaredMethod(typeof(NewTourMenu), nameof(NewTourMenu.CloseConfirmationMenu)),
            postfix: Hook(nameof(ReturnFromConfirmation)));
        patches.Patch(AccessTools.DeclaredMethod(typeof(NewTourMenu), nameof(NewTourMenu.ConfirmTourStart)),
            prefix: Hook(nameof(Confirm)));
        patches.Patch(AccessTools.DeclaredMethod(typeof(NewTourMenu), nameof(NewTourMenu.CancelConfigFlow)),
            postfix: Hook(nameof(Cancel)));
    }

    private static HarmonyMethod Hook(string name) => new(typeof(TourLibraryPicker), name);

    private static void Begin(NewTourMenu __instance)
    {
        Reset();
        if (!TourSongs.BeginSetup(__instance)) return;
        menu = __instance;
        var staging = new GameObject("Song library staging");
        staging.SetActive(false);
        try
        {
            // Copy a complete native group so its Back action, sound, selection
            // styling and controller navigation match the other three columns.
            var template = menu._difficultyLevelStep;
            var column = Object.Instantiate(template, staging.transform, false);
            column.gameObject.SetActive(false);
            column.enabled = false;
            column.gameObject.name = "SongLibrarySection";
            group = column._navGroup;
            group.SelectOnStart = false;
            SetLabel(column.transform.Find("Title"), "Song Library");
            var buttons = column.GetComponentsInChildren<ButtonNavigatable>(true);
            if (buttons.Length != 4) throw new InvalidOperationException("Unexpected difficulty button layout.");
            standard = Configure(buttons[0], "BaseGameButton", "Base Game Only", false);
            all = Configure(buttons[1], "AllSongsButton", "All Songs", true);
            buttons[2].gameObject.SetActive(false);
            buttons[3].gameObject.SetActive(false);
            description = column._difficultyDescription;
            var layout = description.GetComponent<FlexLayout>();
            // Keep the help text aligned with Tour Size after removing two rows.
            var row = buttons[1].GetComponent<FlexLayout>();
            layout.MarginTop = new YGValue(layout.MarginTop.Value + 2 * (row.Height.Value + row.MarginTop.Value), Unit.Point);
            column.transform.SetParent(template.transform.parent, false);
            // Reserve all four positions before the first step is drawn.
            foreach (var section in new Component[] { template, menu._startingInspirationStep, menu._tourSizeStep, column })
            {
                SetWidth(section, 25);
                foreach (var button in section.GetComponentsInChildren<ButtonNavigatable>(true))
                    SetWidth(button, 90);
            }
            // The stock flow puts its entire inset next to the sidebar.
            // Split it equally without changing the space available to the columns.
            menuFlow = template.transform.parent.GetComponent<FlexLayout>();
            originalLeft = menuFlow.PaddingLeft;
            originalRight = menuFlow.PaddingRight;
            if (originalLeft.Unit == Unit.Point && originalRight.Unit == Unit.Point)
            {
                var inset = new YGValue((originalLeft.Value + originalRight.Value) * 0.5f, Unit.Point);
                menuFlow.PaddingLeft = inset;
                menuFlow.PaddingRight = inset;
            }
            menuFlow.FullRefreshRootLayoutImmediate();
            AddSummary();
        }
        catch (Exception error)
        {
            RemoveColumn();
            TourSongs.IncludeCustoms = false;
            Log.LogWarning($"Using base game songs because the Tour library selector is unavailable: {error.Message}");
        }
        finally { Object.Destroy(staging); }
    }

    private static void SetWidth(Component item, float percent)
    {
        var layout = item.GetComponent<FlexLayout>();
        original.Add((layout, layout.Width));
        layout.Width = YGValue.Percent(percent);
    }

    private static void AddSummary()
    {
        // Use the confirmation screen's own heading, divider and help text,
        // with the music-note sprite from the Tour heading.
        var icon = menu._confirmationMenu.transform.parent.Find("MenuPanel/TitleSection/Icon")?.GetComponent<Image>();
        if (!icon || !icon.sprite) return;
        var effect = menu._effectPedalName.transform.parent;
        effectSize = menu._effectPedalDescription.rectTransform.sizeDelta;
        summary = Object.Instantiate(effect, effect.parent, false);
        summary.name = "SongLibrarySummary";
        var divider = summary.Find("Divider").GetComponent<RectTransform>();
        divider.anchorMin = Vector2.zero;
        divider.anchorMax = Vector2.up;
        var image = summary.Find("Icon").GetComponent<Image>();
        image.sprite = icon.sprite;
        image.preserveAspect = true;
        image.rectTransform.sizeDelta = new Vector2(180, 180);
        summaryName = summary.Find("SignatureEffectText").GetComponent<TMP_Text>();
        summaryDescription = summary.Find("PedalEffectText").GetComponent<TMP_Text>();
        var name = menu._effectPedalName;
        var margin = name.margin;
        var size = name.fontSize;
        var minimum = name.fontSizeMin;
        var maximum = name.fontSizeMax;
        var autosize = name.enableAutoSizing;
        restoreEffectName = () =>
        {
            if (!name) return;
            name.margin = margin;
            name.enableAutoSizing = autosize;
            name.fontSize = size;
            name.fontSizeMin = minimum;
            name.fontSizeMax = maximum;
        };
        name.margin = new Vector4(32, margin.y, 32, margin.w);
        name.fontSizeMax = autosize ? maximum : size;
        name.fontSizeMin = name.fontSizeMax * 0.6f;
        name.enableAutoSizing = true;
        // The stock description uses a fixed width wider than a quarter screen.
        menu._effectPedalDescription.rectTransform.sizeDelta = summaryDescription.rectTransform.sizeDelta =
            new Vector2(420, effectSize.y);
        foreach (var section in new[] { menu._difficultyText.transform.parent, effect, menu._tourSize.transform.parent, summary })
            SetWidth(section, 25);
    }

    private static void SetLabel(Transform label, string value)
    {
        var localize = label.GetComponent<LocalizeText>();
        if (localize) localize.enabled = false;
        label.GetComponent<TMP_Text>().text = value;
    }

    private static ButtonNavigatable Configure(ButtonNavigatable button, string name, string label, bool include)
    {
        button.gameObject.name = name;
        // The first TourSize.Initialize runs while the collection page still
        // hides this page. Set the serialized flag before Awake creates stylers.
        button.Locked = true;
        SetLabel(button.transform.Find("Text"), label);
        button._onSubmit = new Button.ButtonClickedEvent();
        button._onPlayerSubmit = new UnityEvent<Player>();
        button._onHoldSubmit = new UnityEvent<Player>();
        button._onSelected = new UnityEvent();
        button.AddOnSelectedListener(DelegateSupport.ConvertDelegate<UnityAction>((Action)(() => Describe(include))));
        button.AddOnSubmitListener(DelegateSupport.ConvertDelegate<UnityAction>((Action)(() => Choose(include))));
        return button;
    }

    private static void Describe(bool include)
    {
        description.text = Help(include);
    }

    private static string Help(bool include) => include
        ? "Mix official songs with custom charts for this difficulty."
        : "Play only the songs included with Stage Tour.";

    private static void ShowColumn(NewTourMenu __0)
    {
        if (!group || __0 != menu) return;
        group.gameObject.SetActive(true);
        group.SetHierarchyDirty();
        SetChoosing(false);
        group.transform.parent.GetComponent<FlexLayout>()?.FullRefreshRootLayoutImmediate();
    }

    private static void SetChoosing(bool active)
    {
        choosing = active;
        if (standard.Locked == active) standard.SetLocked(!active);
        if (all.Locked == active) all.SetLocked(!active);
        if (active)
        {
            // On focus, each native scroller restores the position memorised
            // at Awake. Save the new positions only once all four are visible.
            if (titleOrigins.Count == 0)
            {
                foreach (var title in group.transform.parent.GetComponentsInChildren<ScrollingUIText>())
                {
                    if (title.name != "Title") continue;
                    titleOrigins.Add((title, title._originalAnchoredPosition));
                    title._originalAnchoredPosition = title.GetComponent<RectTransform>().anchoredPosition;
                }
            }
            group.SelectNavigatable(TourSongs.IncludeCustoms ? all : standard, true, SelectionOrigin.Programmatically);
        }
        Describe(TourSongs.IncludeCustoms);
    }

    // Hold the native step at TourSize until a source is chosen. Earlier
    // buttons can still be revisited with the mouse or the normal Back action.
    private static bool Advance(NewTourMenu __instance, TourSetupStep __0)
    {
        if (!group || __instance != menu || menu._step != TourSetupStep.TourSize || __0 != TourSetupStep.TourSize)
            return true;
        SetChoosing(true);
        return false;
    }

    private static void Choose(bool include)
    {
        if (!choosing || !menu || menu._confirmationMenu.activeSelf) return;
        TourSongs.IncludeCustoms = include;
        if (summary)
        {
            summaryName.text = include ? "All Songs" : "Base Game Only";
            summaryDescription.text = Help(include);
        }
        menu.OpenConfirmationMenu();
    }

    private static void ReturnFromConfirmation(NewTourMenu __instance)
    {
        if (group && __instance == menu) SetChoosing(true);
    }

    private static bool Back(NewTourMenu __instance)
    {
        if (!group || __instance != menu || !group.gameObject.activeSelf) return true;
        if (choosing)
        {
            SetChoosing(false);
            menu._tourSizeStep._navGroup.Focus();
            return false;
        }
        group.gameObject.SetActive(false);
        return true;
    }

    private static void Confirm(NewTourMenu __instance)
    {
        if (__instance != menu) return;
        TourSongs.FinishSetup(menu);
        // Confirm starts an asynchronous transition. Keep the layout intact
        // through the fade, then reset it when starting the next setup.
        choosing = false;
    }

    private static void Cancel(NewTourMenu __instance)
    {
        if (__instance != menu) return;
        TourSongs.CancelSetup();
        Reset();
    }

    private static void Reset()
    {
        RemoveColumn();
        menu = null;
    }

    private static void RemoveColumn()
    {
        if (group)
        {
            group.gameObject.SetActive(false);
            Object.Destroy(group.gameObject);
        }
        if (summary)
        {
            menu._effectPedalDescription.rectTransform.sizeDelta = effectSize;
            summary.gameObject.SetActive(false);
            Object.Destroy(summary.gameObject);
        }
        summary = null;
        summaryName = summaryDescription = null;
        restoreEffectName?.Invoke();
        restoreEffectName = null;
        foreach (var (title, position) in titleOrigins)
            if (title) title._originalAnchoredPosition = position;
        titleOrigins.Clear();
        foreach (var (control, width) in original)
            if (control) control.Width = width;
        original.Clear();
        if (menuFlow)
        {
            menuFlow.PaddingLeft = originalLeft;
            menuFlow.PaddingRight = originalRight;
        }
        menuFlow = null;
        group = null;
        standard = all = null;
        description = null;
        choosing = false;
    }
}
