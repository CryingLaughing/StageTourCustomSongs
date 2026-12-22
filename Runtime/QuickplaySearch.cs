using System;
using System.Runtime.InteropServices;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using Il2CppInterop.Runtime;
using RebirthClient.Common.Input;
using RebirthClient.Common.Localization;
using RebirthClient.Common.Menu;
using RebirthClient.Common.Players;
using RebirthClient.Menu.MusicLibrary;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.InputSystem;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace StageTourCustomSongs;

internal static class QuickplaySearch
{
    private static readonly ManualLogSource Log = BepInEx.Logging.Logger.CreateLogSource("Custom Songs Search");
    private static MusicLibrary library;
    private static GameObject row;
    private static Keyboard keyboard;
    private static Il2CppSystem.Action<char> listener;
    private static bool editing;
    private static string text = "";
    private static string applied = "";
    private static CanvasGroup title;
    private static GameObject header;
    private static TMP_Text term;
    private static TMP_Text hint;
    private static float due;
    private static int closedFrame = -1;
    private static bool disabled;
    private static bool resume;
    private static string previousQuery;
    private static (RebirthCommon.Info.GameplayType, RebirthCommon.Info.GameplayMode) previousMode;
    private static bool typeAhead;
    private static bool allowSelect;
    private static bool remember;

    internal static void Configure(BepInEx.Configuration.ConfigFile config)
    {
        typeAhead = config.Bind("Search", "StartWithLetter", true, "Open song search when typing an unbound letter.").Value;
        allowSelect = config.Bind("Search", "SelectShortcut", true, "Open song search with the menu Select action.").Value;
        remember = config.Bind("Search", "RememberQuery", true, "Restore your search when returning to the same mode during this session.").Value;
    }

    internal static bool OwnsSearch => (editing || applied.Length != 0) && library;

    internal static void Install(Harmony patches)
    {
        patches.Patch(AccessTools.DeclaredMethod(typeof(MusicLibrary), nameof(MusicLibrary.OnBackButton)),
            prefix: new HarmonyMethod(typeof(QuickplaySearch), nameof(Back)));
    }

    internal static void Attach(MusicLibrary page)
    {
        if (disabled || ReferenceEquals(library, page) || (library && library == page))
            return;
        // Resolve after plugin startup, so the result is independent of loader order.
        if (IL2CPPChainloader.Instance.Plugins.ContainsKey("stagetour.songsearch"))
        {
            disabled = true;
            Log.LogInfo("SongSearch is installed. Leaving search controls to it.");
            return;
        }
        if (library && remember)
        {
            if (library.MenuState?.GameplayParameters is { } old)
            {
                previousMode = (old.Type, old.Mode);
                previousQuery = applied;
            }
        }
        ReleaseInput();
        library = page;
        resume = library && !string.IsNullOrEmpty(previousQuery);
    }

    internal static void AddRow(SortingAndFilteringMenu menu, Transform staging, Transform parent, int index)
    {
        if (!library) return;
        try
        {
            var clone = Object.Instantiate(menu._artistFilterButton, staging, false);
            row = clone.gameObject;
            row.SetActive(false);
            row.name = "Custom Songs Search";
            clone.enabled = false;
            var button = row.GetComponent<ButtonNavigatable>();
            button._onSubmit = new Button.ButtonClickedEvent();
            button._onPlayerSubmit = new UnityEvent<Player>();
            button._onHoldSubmit = new UnityEvent<Player>();
            button._onSelected = new UnityEvent();
            button.AddOnSubmitListener(DelegateSupport.ConvertDelegate<UnityAction>((Action)FromFind));
            foreach (var localized in row.GetComponentsInChildren<LocalizeText>(true))
                localized.enabled = false;
            clone._mainText.text = "Search";
            clone._sideText.text = "Ctrl+F";
            Object.Destroy(clone);
            row.transform.SetParent(parent, false);
            row.transform.SetSiblingIndex(index);
        }
        catch (Exception e)
        {
            if (row) Object.Destroy(row);
            row = null;
            Log.LogWarning($"Could not add Search to Find. Keyboard search remains available. {e.Message}");
        }
    }

    internal static void SetVisible(bool visible)
    {
        if (row) row.SetActive(visible && !NativeCustomSetlists.IsBrowsing);
        if (!visible) Attach(null);
    }

    internal static void Release()
    {
        Attach(null);
        if (row) Object.Destroy(row);
        row = null;
        if (header) Object.Destroy(header);
        if (title) Object.Destroy(title);
        header = null;
        title = null;
        term = hint = null;
    }

    private static void ReleaseInput()
    {
        if (keyboard != null) keyboard.remove_onTextInput(listener);
        keyboard = null;
        editing = false;
        due = 0;
        text = applied = "";
        RestoreTitle();
    }

    private static bool CanType() => library && library._page.IsCurrentPage && !library._pageManager.Transitioning
        && !library._dialogManager.IsDialogOpen && !NativeCustomSetlists.IsBrowsing
        && library._songList.NavGroup.Focused && !library._sortingAndFilteringMenu.isActiveAndEnabled;

    private static void FromFind()
    {
        if (!library || library._dialogManager.IsDialogOpen || NativeCustomSetlists.IsBrowsing) return;
        if (library._sortingAndFilteringMenu.isActiveAndEnabled)
            library.ShowSortingAndFiltering(false);
        Begin(applied);
    }

    private static void Begin(string value)
    {
        if (editing) return;
        resume = false;
        editing = true;
        text = value;
        Render();
    }

    // The page hook already routes MenuInput by reference. Use the game's
    // mapped Select action, including custom controller bindings.
    internal static bool HandleInput(IntPtr page, IntPtr input)
    {
        if (!library || library._page.Pointer != page) return false;
        var action = (MenuAction)Marshal.ReadByte(input, 0x10);
        if (!editing && (!allowSelect || action != MenuAction.Select) && closedFrame != Time.frameCount) return false;
        if (!CanType()) return false;
        if (closedFrame == Time.frameCount) return true;
        var pressed = (MenuInputState)Marshal.ReadInt32(input, 0x14) == MenuInputState.Press;
        if (!editing)
        {
            if (pressed) Begin(applied);
            return true;
        }
        if (pressed && action is MenuAction.Green or MenuAction.Red or MenuAction.Select)
        {
            // Keyboard frets (especially 1 and 2) are text during entry.
            var control = Marshal.ReadIntPtr(input);
            if (control == IntPtr.Zero || new InputControl(control).device?.Pointer != keyboard?.Pointer)
                End(action == MenuAction.Red);
        }
        return true;
    }

    private static bool Back(MusicLibrary __instance)
    {
        if (__instance != library || !OwnsSearch || !CanType()) return true;
        Clear();
        return false;
    }

    internal static void Clear()
    {
        if (OwnsSearch) End(true);
    }

    private static void End(bool clear)
    {
        closedFrame = Time.frameCount;
        editing = false;
        if (clear) text = "";
        Apply();
    }

    private static bool Bound(char letter)
    {
        var key = keyboard.FindKeyOnCurrentKeyboardLayout(letter.ToString());
        if (key == null) return false;
        var actions = InputSystem.ListEnabledActions();
        for (int i = 0; i < actions.Count; i++)
        {
            var controls = actions[i].controls;
            for (int j = 0; j < controls.Count; j++)
                if (controls[j].Pointer == key.Pointer) return true;
        }
        return false;
    }

    private static void OnText(char c)
    {
        try
        {
            if (char.IsControl(c) || closedFrame == Time.frameCount || keyboard == null
                || keyboard.ctrlKey.isPressed || keyboard.altKey.isPressed || !CanType()) return;
            if (!editing)
            {
                if (!typeAhead || !char.IsLetter(c) || Bound(c)) return;
                Begin("");
            }
            if (text.Length >= 80) return;
            text += c;
            Changed();
        }
        catch (Exception e) { Disable(e); }
    }

    private static void Changed()
    {
        due = Time.unscaledTime + 0.1f;
        Render();
    }

    private static void Apply()
    {
        due = 0;
        var query = text.Trim();
        if (query != applied)
        {
            applied = query;
            library.Search(query);
        }
        Render();
    }

    internal static void RefreshMatches()
    {
        if (!OwnsSearch || NativeCustomSetlists.IsBrowsing || applied.Length == 0) return;
        library.Search(applied);
        Render();
    }

    internal static void PlaylistVisibility()
    {
        if (!library) return;
        SetVisible(true);
        if (OwnsSearch) Render();
    }

    private static TMP_Text MakeLabel(Transform parent, TMP_Text template, string name, float left, float right, int size)
    {
        var rect = NativeLibraryView.NewPanel(name, parent);
        rect.anchorMin = new Vector2(left, 0);
        rect.anchorMax = new Vector2(right, 1);
        rect.offsetMin = new Vector2(10, 0);
        rect.offsetMax = new Vector2(-10, 0);
        var label = rect.gameObject.AddComponent<TextMeshProUGUI>();
        label.font = template.font;
        label.fontSize = size;
        label.richText = false;
        label.enableWordWrapping = false;
        label.overflowMode = TextOverflowModes.Ellipsis;
        label.alignment = TextAlignmentOptions.Left;
        label.raycastTarget = false;
        return label;
    }

    private static void MakeHeader()
    {
        var sort = library._sortingAndFilteringMenu._sortTypeText.GetComponent<TMP_Text>();
        var container = sort.transform.parent;
        title = container.gameObject.AddComponent<CanvasGroup>();
        var panel = NativeLibraryView.NewPanel("Song search", container.parent);
        header = panel.gameObject;
        panel.anchorMin = Vector2.zero;
        panel.anchorMax = Vector2.one;
        // The tail of Quickplay's Q extends into the native sort row.
        panel.offsetMin = new Vector2(0, 5);
        panel.offsetMax = new Vector2(0, -10);
        var background = header.AddComponent<Image>();
        background.color = new Color(.08f, .13f, .25f, .97f);
        var button = header.AddComponent<Button>();
        button.onClick.AddListener(DelegateSupport.ConvertDelegate<UnityAction>((Action)FromFind));
        var caption = MakeLabel(panel, sort, "Caption", 0, .156f, 22);
        caption.text = "Search";
        caption.color = new Color(.5f, .8f, 1f);
        term = MakeLabel(panel, sort, "Query", .14f, .68f, 22);
        hint = MakeLabel(panel, sort, "Status", .67f, 1, 18);
        hint.alignment = TextAlignmentOptions.Right;
        hint.color = caption.color;
    }

    private static void Render()
    {
        if (!OwnsSearch || NativeCustomSetlists.IsBrowsing) { RestoreTitle(); return; }
        if (!header) MakeHeader();
        title.alpha = 0;
        library._filterFoundSongsText.enabled = false;
        header.SetActive(true);
        var value = editing ? text : applied;
        if (editing && value.Length > 22)
        {
            int offset = value.Length - 21;
            if (char.IsLowSurrogate(value[offset])) offset++;
            value = "…" + value[offset..];
        }
        term.text = editing ? value + "|" : value;
        var count = library._songList._searching?.Count ?? 0;
        hint.text = editing ? "Enter keep  /  Esc clear" : count == 0 ? "No matches" : count == 1 ? "1 match" : $"{count:N0} matches";
    }

    private static void RestoreTitle()
    {
        if (title) title.alpha = 1;
        if (library && header && header.activeSelf) library._filterFoundSongsText.enabled = true;
        if (header) header.SetActive(false);
    }

    internal static void Update()
    {
        if (!library) return;
        try
        {
            if (resume && CanType())
            {
                resume = false;
                var p = library.MenuState.GameplayParameters;
                if (previousMode == (p.Type, p.Mode))
                {
                    text = previousQuery;
                    Apply();
                }
                previousQuery = null;
            }
            var current = Keyboard.current;
            if (current?.Pointer != keyboard?.Pointer)
            {
                if (keyboard != null) keyboard.remove_onTextInput(listener);
                keyboard = current;
                listener ??= DelegateSupport.ConvertDelegate<Il2CppSystem.Action<char>>((Action<char>)OnText);
                keyboard?.add_onTextInput(listener);
            }
            if (!editing)
            {
                if (current != null && (current.f3Key.wasPressedThisFrame ||
                    current.ctrlKey.isPressed && current.fKey.wasPressedThisFrame) && CanType())
                    Begin(applied);
                return;
            }
            if (current != null)
            {
                if (current.escapeKey.wasPressedThisFrame) { End(true); return; }
                if (current.enterKey.wasPressedThisFrame || current.numpadEnterKey.wasPressedThisFrame)
                { End(false); return; }
                if (current.backspaceKey.wasPressedThisFrame && text.Length > 0)
                {
                    int count = text.Length >= 2 && char.IsSurrogatePair(text, text.Length - 2) ? 2 : 1;
                    text = current.ctrlKey.isPressed ? "" : text[..^count];
                    Changed();
                }
            }
            if (due != 0 && Time.unscaledTime >= due) Apply();
        }
        catch (Exception e) { Disable(e); }
    }

    private static void Disable(Exception e)
    {
        Log.LogWarning($"Could not operate song search. {e}");
        Release();
        disabled = true;
    }
}
