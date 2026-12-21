using System;
using BepInEx.Logging;
using HarmonyLib;
using Il2CppInterop.Runtime;
using RebirthClient.Menu.MainMenu;
using TMPro;
using UnityEngine;

namespace StageTourCustomSongs;

// Each mod can run alone. Share one label on the menu when both are untested.
internal static class BuildWarning
{
    private const string Label = "CryingLaughing build warning";
    private const string Mod = "Custom Songs";
    private static ManualLogSource log;

    internal static void Install(ManualLogSource logger)
    {
        log = logger;
        try
        {
            var patches = new Harmony("local.stagetour.customsongs.warning");
            var show = new HarmonyMethod(typeof(BuildWarning), nameof(Refresh));
            foreach (var method in new[] { "OnEnable", "SetActiveSubMenu" })
                patches.Patch(AccessTools.DeclaredMethod(typeof(MainMenu), method), postfix: show);
        }
        catch (Exception error)
        {
            log.LogWarning("Could not install the main menu warning. " + error.Message);
        }
    }

    private static void Refresh(MainMenu __instance)
    {
        try
        {
            var parent = __instance.transform;
            var existing = parent.Find(Label);
            var main = MainMenu._currentSubMenu == MainMenu.SubMenu.Main;
            if (existing)
            {
                existing.gameObject.SetActive(main);
                var shared = existing.GetComponent<TextMeshProUGUI>();
                if (shared && !shared.text.Contains(Mod))
                    shared.text = "Custom Songs and Rebinding are untested on this game version.";
                return;
            }
            if (!main) return;
            var template = __instance.GetComponentInChildren<TextMeshProUGUI>(true);
            if (!template) return;
            var go = new GameObject(Label, Il2CppType.Of<RectTransform>(), Il2CppType.Of<TextMeshProUGUI>());
            go.transform.SetParent(parent, false);
            var text = go.GetComponent<TextMeshProUGUI>();
            text.font = template.font;
            text.fontSharedMaterial = template.fontSharedMaterial;
            text.raycastTarget = false;
            text.alignment = TextAlignmentOptions.Center;
            text.color = new Color(1f, .25f, .25f, 1f);
            text.outlineColor = new Color32(30, 4, 4, 255);
            text.outlineWidth = .16f;
            text.enableAutoSizing = true;
            text.fontSizeMin = 14f;
            text.fontSizeMax = 30f;
            var rect = text.rectTransform;
            rect.anchorMin = new Vector2(.045f, 1f);
            rect.anchorMax = new Vector2(.615f, 1f);
            rect.pivot = new Vector2(.5f, 1f);
            rect.sizeDelta = new Vector2(0f, 40f);
            rect.anchoredPosition = new Vector2(0f, -48f);
            text.text = Mod + " is untested on this game version.";
        }
        catch (Exception error)
        {
            log.LogWarning("Could not display the main menu warning. " + error.Message);
        }
    }
}
