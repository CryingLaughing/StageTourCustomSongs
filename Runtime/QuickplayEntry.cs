using System;
using BepInEx.Logging;
using Gilzoide.FlexUi;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using RebirthClient.Common;
using RebirthClient.Common.Localization;
using RebirthClient.Common.Menu;
using RebirthClient.Common.Players;
using RebirthClient.Menu;
using RebirthClient.Menu.MusicLibrary;
using RebirthCommon.Info;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;
using UnityObject = UnityEngine.Object;

namespace StageTourCustomSongs;

internal static class QuickplayEntry
{
    internal const string EntryName = "Stage Tour Custom Songs Quickplay Entry";
    private const string AnchorPath = "ScreenSafeZone/TitleContainer";
    private const string TemplatePath = "ScreenSafeZone/Columns/FilterColumn/NavScroller/Viewport/Content/Filter List/FilterReset";
    private static readonly ManualLogSource Log = BepInEx.Logging.Logger.CreateLogSource("Custom Songs Quickplay");
    private static MusicLibrary library;
    private static GameObject container;
    private static HierarchicalNavGroup entryGroup;
    private static ButtonNavigatable entryButton;
    private static UnityAction submit;
    private static bool templateFailed;

    internal static void Install(Harmony patches)
    {
        AddPatch(patches, typeof(MusicLibrary), "OnEnable", nameof(PageEnabled));
        AddPatch(patches, typeof(MusicLibrary), "OnDisable", nameof(PageDisabled));
        AddPatch(patches, typeof(MusicLibrary), "OnDestroy", nameof(PageDestroyed));
        AddPatch(patches, typeof(MusicLibrary), "OnPlayerAddedOrRemoved", nameof(PageChanged));
        AddPatch(patches, typeof(MenuStateManager), "OnSelfJoinedRoom", nameof(UpdateVisibility));
        AddPatch(patches, typeof(MenuStateManager), "OnSelfLeftRoom", nameof(UpdateVisibility));
        AddPatch(patches, typeof(NavGroup), nameof(NavGroup.Jump), nameof(RouteEntryFocus), prefix: true);
    }

    private static void AddPatch(Harmony patches, Type owner, string name, string replacement, bool prefix = false)
    {
        var target = AccessTools.DeclaredMethod(owner, name) ?? throw new MissingMethodException(owner.FullName, name);
        var hook = new HarmonyMethod(typeof(QuickplayEntry), replacement);
        if (prefix)
            patches.Patch(target, prefix: hook);
        else
            patches.Patch(target, postfix: hook);
    }

    private static void PageEnabled(MusicLibrary __instance)
    {
        if (library != __instance)
        {
            Reset();
            library = __instance;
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
        if (library == __instance && container)
            container.SetActive(false);
    }

    private static void PageDestroyed(MusicLibrary __instance)
    {
        if (library == __instance)
            Reset();
    }

    private static bool IsSoloQuickplay() => library && library.isActiveAndEnabled
        && GlobalVariables.Players?.ActivePlayerCount == 1
        && GlobalVariables.Social?.IsInRoom == false
        && GlobalVariables.Social.GetGameplayType() == GameplayType.Quickplay
        && GlobalVariables.Social.GetGameplayMode() == GameplayMode.Standard;

    private static void UpdateVisibility()
    {
        var visible = IsSoloQuickplay();
        if (visible && !container && !templateFailed)
            AddButton();
        if (container && container.activeSelf != visible)
        {
            if (!visible && entryGroup && entryGroup.Focused)
                library?._songList?.NavGroup?.Focus();
            container.SetActive(visible);
        }
    }

    private static void AddButton()
    {
        GameObject host = null;
        try
        {
            var anchor = library.transform.Find(AnchorPath);
            var template = library.transform.Find(TemplatePath);
            if (!anchor || !template || !template.GetComponent<ButtonNavigatable>())
                throw new InvalidOperationException("The stock Quickplay title or button template is unavailable.");

            host = new GameObject("Custom Songs Quickplay Navigation",
                new Il2CppReferenceArray<Il2CppSystem.Type>(new[] { Il2CppType.Of<RectTransform>() }));
            host.SetActive(false);
            var hostRect = host.GetComponent<RectTransform>();
            hostRect.SetParent(anchor, false);
            hostRect.anchorMin = hostRect.anchorMax = new Vector2(0, 0.5f);
            hostRect.pivot = new Vector2(0, 0.5f);
            hostRect.anchoredPosition = new Vector2(355f, 0);
            hostRect.sizeDelta = new Vector2(215f, 43f);
            var group = host.AddComponent<HierarchicalNavGroup>();
            group.SelectOnStart = false;

            var entry = UnityObject.Instantiate(template.gameObject, hostRect, false);
            entry.name = EntryName;
            var button = entry.GetComponent<ButtonNavigatable>();
            button._onSubmit = new Button.ButtonClickedEvent();
            button._onPlayerSubmit = new UnityEvent<Player>();
            button._onHoldSubmit = new UnityEvent<Player>();
            button._onSelected = new UnityEvent();
            submit ??= DelegateSupport.ConvertDelegate<UnityAction>(new Action(Open));
            button.AddOnSubmitListener(submit);

            var label = entry.transform.Find("Text");
            var text = label ? label.GetComponent<TextMeshProUGUI>() : null;
            if (!text)
                throw new InvalidOperationException("The stock Quickplay button label is unavailable.");
            var localize = label.GetComponent<LocalizeText>();
            if (localize)
                localize.enabled = false;
            text.text = "Custom Songs";

            var rect = entry.GetComponent<RectTransform>();
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = Vector2.zero;
            rect.offsetMax = Vector2.zero;
            container = host;
            entryGroup = group;
            entryButton = button;
            host.SetActive(true);
            group.SetHierarchyDirty();
            entry.GetComponent<FlexLayout>()?.FullRefreshRootLayoutImmediate();
            Log.LogInfo("Added the native Custom Songs entry to solo Quickplay.");
        }
        catch (Exception error)
        {
            if (host)
            {
                host.SetActive(false);
                UnityObject.Destroy(host);
            }
            container = null;
            entryGroup = null;
            entryButton = null;
            templateFailed = true;
            Log.LogWarning($"Could not add the native Quickplay entry: {error.Message}");
        }
    }

    private static bool RouteEntryFocus(NavGroup __instance, int __0, SelectionOrigin __2, ref bool __result)
    {
        if (!entryButton || !entryButton.isActiveAndEnabled || !CustomSongs.IsOnSoloQuickplayLibrary || LibraryMenu.IsOpen)
            return true;
        var songs = library._songList?.NavGroup;
        if (!songs || (!songs.Focused && !entryGroup.Focused))
            return true;

        if (__instance == songs && __0 == -1 && songs.SelectedElement == 0)
        {
            entryGroup.SelectNavigatable(entryButton, true, __2);
            if (!entryGroup.Focused)
                return true;
        }
        else if (__instance == entryGroup && __0 == 1)
        {
            songs.Focus();
            if (!songs.Focused)
                return true;
        }
        else
        {
            return true;
        }
        __result = true;
        return false;
    }

    private static void Open()
    {
        if (entryButton && entryButton.isActiveAndEnabled && CustomSongs.IsOnSoloQuickplayLibrary)
            LibraryMenu.OpenQuickplay();
    }

    private static void Reset()
    {
        if (container)
        {
            container.SetActive(false);
            UnityObject.Destroy(container);
        }
        library = null;
        container = null;
        entryGroup = null;
        entryButton = null;
        templateFailed = false;
    }
}
