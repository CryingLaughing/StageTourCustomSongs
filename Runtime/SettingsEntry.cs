using System;
using System.Runtime.InteropServices;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP.Hook;
using Gilzoide.FlexUi;
using HarmonyLib;
using Il2CppInterop.Runtime;
using RebirthClient.Common.Input;
using RebirthClient.Common.Localization;
using RebirthClient.Common.Menu;
using RebirthClient.Common.Menu.Pages;
using RebirthClient.Common.Players;
using RebirthClient.Menu.SettingsMenu;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;
using UnityObject = UnityEngine.Object;

namespace StageTourCustomSongs;

internal static class SettingsEntry
{
    private const string EntryName = "Stage Tour Custom Songs Settings Entry";
    private static readonly ManualLogSource Log = BepInEx.Logging.Logger.CreateLogSource("Custom Songs Settings");
    private static Action openLibrary;
    private static Func<bool> libraryIsOpen;
    private static Action<int> navigate;
    private static Action confirm;
    private static Action back;
    private static Page settingsPage;
    private static UnityAction submit;
    private static INativeDetour inputDetour;
    private static PageInput originalInput;
    private static readonly PageInput RoutedInput = HandleSettingsInput;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void PageInput(IntPtr page, int player, IntPtr input, IntPtr method);

    internal static bool HandlesCurrentPageInput => inputDetour is not null &&
        ((settingsPage && settingsPage.IsCurrentPage) || CustomSongs.IsOnSoloQuickplayLibrary);

    internal static void Install(Harmony patches, Action open, Func<bool> isOpen, Action<int> move,
        Action accept, Action cancel)
    {
        openLibrary = open ?? throw new ArgumentNullException(nameof(open));
        libraryIsOpen = isOpen ?? throw new ArgumentNullException(nameof(isOpen));
        navigate = move ?? throw new ArgumentNullException(nameof(move));
        confirm = accept ?? throw new ArgumentNullException(nameof(accept));
        back = cancel ?? throw new ArgumentNullException(nameof(cancel));
        try
        {
            var start = AccessTools.DeclaredMethod(typeof(SettingsMenu), "Start");
            if (start == null)
                throw new MissingMethodException(typeof(SettingsMenu).FullName, "Start");
            patches.Patch(start, postfix: new HarmonyMethod(typeof(SettingsEntry), nameof(AddGeneralSettingsEntry)));
        }
        catch (Exception error)
        {
            Log.LogWarning($"Could not add Custom Songs to Settings: {error.Message}");
        }

        try
        {
            var pageClass = Il2CppClassPointerStore<Page>.NativeClassPtr;
            var handleInput = IL2CPP.il2cpp_class_get_method_from_name(pageClass, nameof(Page.HandleMenuAction), 2);
            if (handleInput == IntPtr.Zero || Marshal.ReadIntPtr(handleInput) == IntPtr.Zero)
                throw new MissingMethodException(typeof(Page).FullName, nameof(Page.HandleMenuAction));
            inputDetour = INativeDetour.CreateAndApply(Marshal.ReadIntPtr(handleInput), RoutedInput, out originalInput);
        }
        catch (Exception error)
        {
            Log.LogWarning($"Could not connect native navigation to Custom Songs: {error.Message}");
        }
    }

    private static void AddGeneralSettingsEntry(SettingsMenu __instance)
    {
        GameObject staging = null;
        GameObject entry = null;
        try
        {
            settingsPage = __instance._page;
            var general = __instance._generalSettingsTab;
            var content = general ? general.transform.Find("Viewport/Content") : null;
            if (!content)
                throw new InvalidOperationException("General Settings content was missing.");
            if (content.Find(EntryName))
                return;

            var template = content.Find("CalibrateButton");
            var language = content.Find("Language");
            if (!template || !template.GetComponent<ButtonNavigatable>() || !language)
                throw new InvalidOperationException("General Settings button template was missing.");

            // Prepare an inactive clone so the native button never registers its stock listeners.
            staging = new GameObject("Custom Songs Settings Staging");
            staging.SetActive(false);
            entry = UnityObject.Instantiate(template.gameObject, staging.transform, false);
            entry.SetActive(false);
            entry.name = EntryName;

            var button = entry.GetComponent<ButtonNavigatable>();
            button._onSubmit = new Button.ButtonClickedEvent();
            button._onPlayerSubmit = new UnityEvent<Player>();
            button._onHoldSubmit = new UnityEvent<Player>();
            button._onSelected = new UnityEvent();
            submit ??= DelegateSupport.ConvertDelegate<UnityAction>(new Action(OpenLibrary));
            button.AddOnSubmitListener(submit);

            var label = entry.transform.Find("Text");
            var text = label ? label.GetComponent<TextMeshProUGUI>() : null;
            if (!text)
                throw new InvalidOperationException("General Settings button label was missing.");
            var localize = label.GetComponent<LocalizeText>();
            if (localize)
                localize.enabled = false;
            text.text = "Custom Songs";

            entry.transform.SetParent(content, false);
            entry.transform.SetSiblingIndex(language.GetSiblingIndex() + 1);
            entry.SetActive(true);
            content.GetComponent<HierarchicalNavGroup>()?.SetHierarchyDirty();
            content.GetComponent<FlexLayout>()?.FullRefreshRootLayoutImmediate();
            entry = null;
        }
        catch (Exception error)
        {
            if (entry)
            {
                entry.SetActive(false);
                UnityObject.Destroy(entry);
            }
            Log.LogWarning($"Could not add Custom Songs to General Settings: {error.Message}");
        }
        finally
        {
            if (staging)
                UnityObject.Destroy(staging);
        }
    }

    private static void HandleSettingsInput(IntPtr page, int player, IntPtr input, IntPtr method)
    {
        var captured = false;
        try
        {
            captured = page != IntPtr.Zero && input != IntPtr.Zero && libraryIsOpen() &&
                ((settingsPage && settingsPage.Pointer == page) ||
                 (CustomSongs.IsOnSoloQuickplayLibrary && new Page(page).IsCurrentPage));
            if (!captured)
                return;

            // MenuInput contains an IL2CPP object reference. The game passes the
            // unboxed value by reference, so read its action and state from the native struct.
            var action = (MenuAction)Marshal.ReadByte(input, 0x10);
            var state = (MenuInputState)Marshal.ReadInt32(input, 0x14);
            switch (action)
            {
                case MenuAction.Up when state is MenuInputState.Press or MenuInputState.Repeat:
                    navigate(-1);
                    break;
                case MenuAction.Down when state is MenuInputState.Press or MenuInputState.Repeat:
                    navigate(1);
                    break;
                case MenuAction.Green when state == MenuInputState.Press:
                    confirm();
                    break;
                case MenuAction.Red when state == MenuInputState.Press:
                    back();
                    break;
            }
        }
        catch (Exception error)
        {
            Log.LogWarning($"Could not process custom-song menu input: {error.Message}");
        }
        finally
        {
            if (!captured)
                originalInput(page, player, input, method);
        }
    }

    private static void OpenLibrary()
    {
        try
        {
            openLibrary();
        }
        catch (Exception error)
        {
            Log.LogWarning($"Could not open the custom-song library: {error.Message}");
        }
    }
}
