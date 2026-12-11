using System;
using System.Collections.Generic;
using System.IO;
using BepInEx.Logging;
using TMPro;
using UnityEngine;
using UnityEngine.TextCore.LowLevel;

namespace StageTourCustomSongs;

internal static class LibraryFonts
{
    private static readonly ManualLogSource Log = BepInEx.Logging.Logger.CreateLogSource("Custom Songs Fonts");
    private static readonly Dictionary<int, TMP_FontAsset> MenuFonts = new();
    private static TMP_FontAsset[] systemFallbacks;

    internal static TMP_FontAsset ForMenu(TMP_FontAsset original)
    {
        var id = original.GetInstanceID();
        if (MenuFonts.TryGetValue(id, out var existing) && existing)
            return existing;
        systemFallbacks ??= LoadSystemFonts();
        if (systemFallbacks.Length == 0)
            return original;

        var localFont = UnityEngine.Object.Instantiate(original);
        localFont.name = $"{original.name} (Custom Songs)";
        localFont.hideFlags = HideFlags.DontSave;
        var fallbacks = new Il2CppSystem.Collections.Generic.List<TMP_FontAsset>();
        if (original.fallbackFontAssetTable is { } builtIn)
        {
            foreach (var fallback in builtIn)
                fallbacks.Add(fallback);
        }
        foreach (var fallback in systemFallbacks)
            fallbacks.Add(fallback);
        localFont.fallbackFontAssetTable = fallbacks;
        MenuFonts[id] = localFont;
        return localFont;
    }

    private static TMP_FontAsset[] LoadSystemFonts()
    {
        var directory = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        if (string.IsNullOrEmpty(directory))
            return Array.Empty<TMP_FontAsset>();

        var fallbacks = new List<TMP_FontAsset>();
        foreach (var filename in new[] { "segoeui.ttf", "seguisym.ttf", "seguiemj.ttf", "meiryo.ttc", "msgothic.ttc",
                     "msyh.ttc", "msjh.ttc", "malgun.ttf", "Nirmala.ttc", "LeelawUI.ttf" })
        {
            var path = Path.Combine(directory, filename);
            if (!File.Exists(path))
                continue;
            try
            {
                var asset = TMP_FontAsset.CreateFontAsset(path, 0, 72, 6, GlyphRenderMode.SDFAA, 512, 512);
                if (asset)
                {
                    asset.hideFlags = HideFlags.DontSave;
                    fallbacks.Add(asset);
                }
            }
            catch (Exception error)
            {
                Log.LogDebug($"Couldn't load Windows font {filename}: {error.Message}");
            }
        }
        return fallbacks.ToArray();
    }
}
