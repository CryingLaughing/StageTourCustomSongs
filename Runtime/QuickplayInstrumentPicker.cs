using System;
using System.Runtime.InteropServices;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP.Hook;
using HarmonyLib;
using Il2CppInterop.Runtime;
using RebirthClient.Common.Menu.Pages;
using RebirthClient.Common.Menu.PlayerPanels;
using RebirthClient.Common.Song;
using RebirthClient.Menu.DifficultySelect;
using RebirthClient.Menu.MusicLibrary;
using RebirthCommon.Info;
using UnityEngine.Events;
using DifficultyChoice = RebirthClient.Common.Menu.PlayerPanels.BaseDifficultySelectPanelMenu.__c__DisplayClass26_0;
using ExtraDifficultyChoice = RebirthClient.Common.Menu.PlayerPanels.BaseDifficultySelectPanelMenu.__c__DisplayClass26_1;
using InstrumentChoice = RebirthClient.Common.Menu.PlayerPanels.BaseDifficultySelectPanelMenu.__c__DisplayClass33_0;
using UnityObject = UnityEngine.Object;

namespace StageTourCustomSongs;

internal static class QuickplayInstrumentPicker
{
    private static readonly ManualLogSource Log = BepInEx.Logging.Logger.CreateLogSource("Custom Songs Instrument Picker");
    private static readonly SubmitDifficulty SharedDifficultySubmit = SubmitSharedDifficulty;
    private static INativeDetour sharedDifficultyDetour;
    private static SubmitDifficulty originalSharedDifficultySubmit;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void SubmitDifficulty(IntPtr instance, IntPtr method);

    internal static void Install(Harmony patches)
    {
        var initialize = AccessTools.DeclaredMethod(typeof(PanelOptionConfigurator), nameof(PanelOptionConfigurator.Initialize),
            new[] { typeof(string), typeof(bool), typeof(bool), typeof(UnityAction), typeof(UnityAction) })
            ?? throw new MissingMethodException(typeof(PanelOptionConfigurator).FullName, nameof(PanelOptionConfigurator.Initialize));
        patches.Patch(initialize, postfix: new HarmonyMethod(typeof(QuickplayInstrumentPicker), nameof(LockUnavailableOption)));
        GuardSubmit(patches, typeof(InstrumentChoice), "_SelectInstrument_b__0", nameof(AllowInstrumentSubmit));

        var standard = DifficultySubmitAddress<DifficultyChoice>("<OnInitialize>b__0");
        var extended = DifficultySubmitAddress<ExtraDifficultyChoice>("<OnInitialize>b__1");
        if (standard == extended)
        {
            // The two native closures can share compiled code. A single hook must accept either instance type.
            sharedDifficultyDetour ??= INativeDetour.CreateAndApply(standard, SharedDifficultySubmit, out originalSharedDifficultySubmit);
            return;
        }

        GuardSubmit(patches, typeof(DifficultyChoice), "_OnInitialize_b__0", nameof(AllowDifficultySubmit));
        GuardSubmit(patches, typeof(ExtraDifficultyChoice), "_OnInitialize_b__1", nameof(AllowExtraDifficultySubmit));
    }

    internal static void Uninstall()
    {
        sharedDifficultyDetour?.Dispose();
        sharedDifficultyDetour = null;
        originalSharedDifficultySubmit = null;
    }

    private static IntPtr DifficultySubmitAddress<T>(string name)
    {
        var type = Il2CppClassPointerStore<T>.NativeClassPtr;
        if (type == IntPtr.Zero)
            throw new TypeLoadException(typeof(T).FullName);
        var method = IL2CPP.il2cpp_class_get_method_from_name(type, name, 0);
        var address = method == IntPtr.Zero ? IntPtr.Zero : Marshal.ReadIntPtr(method);
        return address != IntPtr.Zero ? address : throw new MissingMethodException(typeof(T).FullName, name);
    }

    private static void GuardSubmit(Harmony patches, Type choice, string callback, string prefix)
    {
        var submit = AccessTools.DeclaredMethod(choice, callback)
            ?? throw new MissingMethodException(choice.FullName, callback);
        patches.Patch(submit, prefix: new HarmonyMethod(typeof(QuickplayInstrumentPicker), prefix));
    }

    private static void LockUnavailableOption(PanelOptionConfigurator __instance, UnityAction __3)
    {
        try
        {
            var target = __3?.Target;
            if (target is null || !IsUnavailableOption(target))
                return;

            // Keep the native row rendered at its unavailable opacity. Disabling only the
            // navigatable removes it from the stock focus list and pointer submit handlers.
            __instance.SetIsLocked(true);
            var button = __instance._buttonNavigatable;
            if (button)
                button.enabled = false;
            __instance.SetContentAlpha(0.25f);
        }
        catch (Exception error)
        {
            Log.LogWarning($"Could not display the custom song's menu eligibility: {error.Message}");
        }
    }

    private static bool IsUnavailableOption(Il2CppSystem.Object target)
    {
        // Only these stock callbacks are the instrument and difficulty picker options.
        if (target.TryCast<InstrumentChoice>() is { } instrument)
            return IsUnavailable(instrument.instrument);
        if (target.TryCast<DifficultyChoice>() is { } standard)
            return IsUnavailable(standard.__4__this, standard.difficulty);
        return target.TryCast<ExtraDifficultyChoice>() is { } extended
            && IsUnavailable(extended.__4__this, extended.difficulty);
    }

    private static bool AllowInstrumentSubmit(InstrumentChoice __instance)
    {
        try
        {
            return !IsUnavailable(__instance.instrument);
        }
        catch (Exception error)
        {
            Log.LogWarning($"Could not check the custom song's instrument availability: {error.Message}");
            return true;
        }
    }

    private static bool IsUnavailable(Instrument instrument)
    {
        var songs = CurrentCustomSelection(out var type, out var mode);
        return songs is { } selection && !CustomSongs.HasCustomSelectionChart(selection, instrument, null, type, mode);
    }

    private static bool AllowDifficultySubmit(DifficultyChoice __instance)
        => CanSubmitDifficulty(__instance.__4__this, __instance.difficulty);

    private static bool AllowExtraDifficultySubmit(ExtraDifficultyChoice __instance)
        => CanSubmitDifficulty(__instance.__4__this, __instance.difficulty);

    private static void SubmitSharedDifficulty(IntPtr instance, IntPtr method)
    {
        try
        {
            if (instance != IntPtr.Zero && IsUnavailableOption(new Il2CppSystem.Object(instance)))
                return;
        }
        catch (Exception error)
        {
            Log.LogWarning($"Could not check the custom song's difficulty availability: {error.Message}");
        }

        originalSharedDifficultySubmit(instance, method);
    }

    private static bool CanSubmitDifficulty(BaseDifficultySelectPanelMenu menu, Difficulty difficulty)
    {
        try
        {
            return !IsUnavailable(menu, difficulty);
        }
        catch (Exception error)
        {
            Log.LogWarning($"Could not check the custom song's difficulty availability: {error.Message}");
            return true;
        }
    }

    private static bool IsUnavailable(BaseDifficultySelectPanelMenu menu, Difficulty difficulty)
    {
        var songs = CurrentCustomSelection(out var type, out var mode);
        return songs is { } selection && menu && menu.Player?.Profile is { } profile
            && !CustomSongs.HasCustomSelectionChart(selection, profile.Instrument, difficulty, type, mode);
    }

    private static SongSelection CurrentCustomSelection(out GameplayType type, out GameplayMode mode)
    {
        type = default;
        mode = default;
        var difficulty = UnityObject.FindObjectOfType<DifficultySelect>();
        if (difficulty && difficulty.GetComponent<Page>() is { IsCurrentPage: true }
            && difficulty._menuStateManager is { } menu)
        {
            var parameters = menu.GameplayParameters;
            type = parameters.Type;
            mode = parameters.Mode;
            return CustomSongs.SupportsLocalSongMode(parameters) && CustomSongs.SelectionIncludesCustom(parameters.SongSelection)
                ? parameters.SongSelection : null;
        }

        if (!CustomSongs.IsOnLocalSongLibrary)
            return null;
        var library = UnityObject.FindObjectOfType<MusicLibrary>();
        if (!library || library.GetComponent<Page>() is not { IsCurrentPage: true } || library.MenuState is not { } state)
            return null;
        type = state.GameplayParameters.Type;
        mode = state.GameplayParameters.Mode;
        var row = library._songList?.NavGroup?.SelectedNavigatable?.TryCast<SongListItem>();
        var song = row?._entry;
        return CustomSongs.IsCustomSong(song?.Id) ? new SongSelection(song) : null;
    }
}
