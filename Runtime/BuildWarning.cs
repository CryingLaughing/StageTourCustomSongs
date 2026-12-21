using System;
using BepInEx.Logging;
using HarmonyLib;
using Il2CppInterop.Runtime;
using RebirthClient.Menu.MainMenu;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace StageTourCustomSongs;

// Each mod can run alone. Share one label on the menu when both are untested.
internal static class BuildWarning
{
    private const string Label = "CryingLaughing build warning";
    private const string Mod = "Custom Songs";
    private const string Backdrop = Label + " backdrop";
    private static Texture2D strip;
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
            var background = parent.Find(Backdrop);
            if (background) background.gameObject.SetActive(main);
            if (existing)
            {
                existing.gameObject.SetActive(main);
                var shared = existing.GetComponent<TextMeshProUGUI>();
                if (shared)
                {
                    if (!shared.text.Contains(Mod))
                        shared.text = "Custom Songs and Rebinding are untested on this game version.";
                    if (main) Position(shared, background);
                }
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
            text.text = Mod + " is untested on this game version.";
            Position(text, background);
        }
        catch (Exception error)
        {
            log.LogWarning("Could not display the main menu warning. " + error.Message);
        }
    }

    // Centre the label over the menu frame in the space above its top edge.
    // Apply the same layout when an older companion created the label first.
    private static void Position(TextMeshProUGUI text, Transform background)
    {
        text.enableAutoSizing = true;
        text.fontSizeMin = 20f;
        text.fontSizeMax = 46f;
        var rect = text.rectTransform;
        rect.anchorMin = new Vector2(.055f, .9075f);
        rect.anchorMax = new Vector2(.625f, .9075f);
        rect.pivot = new Vector2(.5f, .5f);
        rect.sizeDelta = new Vector2(0f, 64f);
        rect.anchoredPosition = Vector2.zero;

        if (!background)
        {
            var go = new GameObject(Backdrop, Il2CppType.Of<RectTransform>(), Il2CppType.Of<RawImage>());
            background = go.transform;
            background.SetParent(rect.parent, false);
            background.SetSiblingIndex(rect.GetSiblingIndex());
        }
        var image = background.GetComponent<RawImage>();
        image.raycastTarget = false;
        if (!image.texture)
        {
            if (!strip) strip = CreateStrip();
            image.texture = strip;
        }
        var area = image.rectTransform;
        area.anchorMin = rect.anchorMin;
        area.anchorMax = rect.anchorMax;
        area.pivot = rect.pivot;
        area.anchoredPosition = rect.anchoredPosition;
        area.sizeDelta = new Vector2(0f, 120f);
    }

    // One small in-memory texture, created only for an untested game version.
    private static unsafe Texture2D CreateStrip()
    {
        static float Fade(float edge, float solid, float distance)
        {
            var t = Math.Clamp((edge - distance) / (edge - solid), 0f, 1f);
            return t * t * (3f - 2f * t);
        }

        const int width = 256, height = 120;
        var rgba = new byte[width * height * 4];
        for (var row = 0; row < height; row++)
        {
            var y = row + .5f - height / 2;
            var line = Fade(1.9f, .4f, Math.Abs(y + 33f));
            var shadow = .85f * Fade(39f, 28f, Math.Abs(y));
            for (var col = 0; col < width; col++)
            {
                var x = Math.Abs((2f * col + 1) / width - 1f);
                var alpha = Fade(1f, .852f, x) * Math.Max(shadow, .9f * line * Fade(.976f, .686f, x));
                var offset = (row * width + col) * 4;
                rgba[offset] = (byte)(10 + 220 * line);
                rgba[offset + 1] = (byte)(4 + 43 * line);
                rgba[offset + 2] = (byte)(5 + 42 * line);
                rgba[offset + 3] = (byte)(255 * alpha);
            }
        }
        var texture = new Texture2D(width, height, TextureFormat.RGBA32, false);
        fixed (byte* data = rgba)
            texture.LoadRawTextureData((IntPtr)data, rgba.Length);
        texture.wrapMode = TextureWrapMode.Clamp;
        texture.hideFlags = HideFlags.DontSave;
        texture.Apply(false, true);
        return texture;
    }
}
