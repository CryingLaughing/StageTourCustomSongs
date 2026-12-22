using System;
using System.Runtime.InteropServices;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using Gilzoide.FlexUi;
using HarmonyLib;
using Il2CppInterop.Runtime;
using RebirthClient.Common;
using RebirthClient.Common.Input;
using RebirthClient.Common.Localization;
using RebirthClient.Common.Menu;
using RebirthClient.Common.Menu.NavIcons;
using RebirthClient.Common.Players;
using RebirthClient.Menu.MusicLibrary;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.InputSystem;
using UnityEngine.UI;
using GameInput = RebirthClient.Common.Input.InputManager;
using Object = UnityEngine.Object;

namespace StageTourCustomSongs;

internal static class QuickplaySearch
{
    private static readonly ManualLogSource Log = BepInEx.Logging.Logger.CreateLogSource("Custom Songs Search");
    private static MusicLibrary library;
    private static GameObject row;
    private static Keyboard keyboard;
    private static Il2CppSystem.Action<char> listener;
    private enum SearchFocus { Songs, Box, Typing }
    private static SearchFocus focus;
    private static bool Editing => focus == SearchFocus.Typing;
    private static bool OnBox => focus != SearchFocus.Songs;
    private static int lastTypingFrame = -1;
    private static string text = "";
    private static string applied = "";
    private static CanvasGroup title;
    private static CanvasGroup details;
    private static CanvasGroup leaderboards;
    private static GameObject header;
    private static TMP_Text caption;
    private const string FilterPrompt = "Change Search Filter";
    private static TMP_Text findPrompt;
    private static string originalFindText;
    private static TMP_Text term;
    private static TMP_Text matches;
    private static Image background;
    private static Image underline;
    private static Sprite idle;
    private static Sprite selection;
    private static Navigatable previewRow;
    private static float due;
    private static int closedFrame = -1;
    private static int navigationFrame = -1;
    private static bool disabled;
    private static bool resume;
    private static string previousQuery;
    private static SearchField previousField;
    private static string previousSong;
    private static int previousRow;
    internal static SearchField Field { get; private set; }
    private static (RebirthCommon.Info.GameplayType, RebirthCommon.Info.GameplayMode) previousMode;
    private static bool remember;

    internal static void Configure(BepInEx.Configuration.ConfigFile config)
    {
        remember = config.Bind("Search", "RememberQuery", true, "Restore your search when returning to the same mode during this session.").Value;
    }

    internal static bool OwnsSearch => (OnBox || applied.Length != 0) && library;
    internal static bool HasQuery(MusicLibrary page) => applied.Length != 0 && library == page;

    internal static void Install(Harmony patches)
    {
        patches.Patch(AccessTools.DeclaredMethod(typeof(MusicLibrary), nameof(MusicLibrary.OnBackButton)),
            prefix: new HarmonyMethod(typeof(QuickplaySearch), nameof(Back)));
        patches.Patch(AccessTools.DeclaredMethod(typeof(NavScroller), nameof(NavScroller.UnityEngine_EventSystems_IScrollHandler_OnScroll)),
            prefix: new HarmonyMethod(typeof(QuickplaySearch), nameof(Scroll)));
        patches.Patch(AccessTools.DeclaredMethod(typeof(NavbarManager), nameof(NavbarManager.OnEntryClick)),
            prefix: new HarmonyMethod(typeof(QuickplaySearch), nameof(NavbarClick)));
        patches.Patch(AccessTools.DeclaredMethod(typeof(GameInput), nameof(GameInput.JoinPlayer)),
            prefix: new HarmonyMethod(typeof(QuickplaySearch), nameof(AllowDeviceJoin)));
        patches.Patch(AccessTools.DeclaredMethod(typeof(GameInput), nameof(GameInput.SendMenuInput)),
            prefix: new HarmonyMethod(typeof(QuickplaySearch), nameof(AllowMenuInput)));
    }

    // Only the typing keyboard belongs to the editor. Leave other devices and menu navigation alone.
    private static bool TypingKeyboard => keyboard != null && (Editing || lastTypingFrame == Time.frameCount) && CanType();

    private static bool AllowDeviceJoin(InputDevice __0) => !TypingKeyboard || __0?.Pointer != keyboard.Pointer;

    // Start/Menu is handled before page input. Escape must not open player settings on the way out.
    private static bool AllowMenuInput(InputControl __1) => !TypingKeyboard || __1?.device?.Pointer != keyboard.Pointer;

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
        if (library && applied.Length != 0 && library._selectedEntry != null)
            RememberResult(library.Pointer, library._selectedEntry.Id);
        ReleaseInput();
        library = page;
        resume = library && !string.IsNullOrEmpty(previousQuery);
    }

    internal static void RememberResult(IntPtr page, string id)
    {
        if (!remember || applied.Length == 0 || !library || library.Pointer != page
            || library.MenuState?.GameplayParameters is not { } mode) return;
        previousMode = (mode.Type, mode.Mode);
        previousQuery = applied;
        previousField = Field;
        previousSong = id;
        previousRow = library._songList.NavGroup.SelectedElement;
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
            clone._sideText.text = "";
            Object.Destroy(clone);
            row.transform.SetParent(parent, false);
            row.transform.SetSiblingIndex(index);
        }
        catch (Exception e)
        {
            if (row) Object.Destroy(row);
            row = null;
            Log.LogWarning($"Could not add Search to Find. {e.Message}");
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
        if (details) Object.Destroy(details);
        if (leaderboards) Object.Destroy(leaderboards);
        details = leaderboards = null;
        header = null;
        title = null;
        background = underline = null;
        idle = selection = null;
        caption = term = matches = null;
    }

    private static void ReleaseInput()
    {
        if (keyboard != null) keyboard.remove_onTextInput(listener);
        keyboard = null;
        focus = SearchFocus.Songs;
        due = 0;
        text = applied = "";
        Field = SearchField.Any;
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
        SelectBox();
    }

    private static void SelectBox()
    {
        if (Editing) lastTypingFrame = Time.frameCount;
        if (due != 0) Apply();
        resume = false;
        focus = SearchFocus.Box;
        closedFrame = Time.frameCount;
        Render();
    }

    private static void Begin()
    {
        if (Editing) return;
        resume = false;
        focus = SearchFocus.Typing;
        closedFrame = Time.frameCount;
        text = applied;
        Render();
    }

    // Outside Search the game owns every menu action.
    internal static bool HandleInput(IntPtr page, IntPtr input)
    {
        if (!library || library._page.Pointer != page) return false;
        var action = (MenuAction)Marshal.ReadByte(input, 0x10);
        var direction = action is MenuAction.Up or MenuAction.Down;
        if (!OnBox && closedFrame != Time.frameCount
            && !(applied.Length != 0 && (direction || action == MenuAction.Yellow))) return false;
        if (!CanType()) return false;
        if (closedFrame == Time.frameCount) return true;
        var state = (MenuInputState)Marshal.ReadInt32(input, 0x14);
        var pressed = state == MenuInputState.Press;
        var control = Marshal.ReadIntPtr(input);
        var fromKeyboard = control != IntPtr.Zero && new InputControl(control).device?.Pointer == keyboard?.Pointer;
        // Text input takes priority over printable keys bound to menu actions, including navigation.
        // The keyboard's editing keys are handled once in Update.
        if (Editing && fromKeyboard) return true;
        if (action == MenuAction.Yellow)
        {
            if (pressed) CycleField();
            return true;
        }
        if (OnBox)
        {
            if (pressed)
            {
                if (direction) Browse(action == MenuAction.Down);
                else if (action == MenuAction.Red) ClearOrLeave();
                else if (action == MenuAction.Green)
                {
                    if (Editing) Browse();
                    else Begin();
                }
            }
            return true;
        }
        if (direction && fromKeyboard)
        {
            if (state is MenuInputState.Press or MenuInputState.Repeat)
                NavigateKeyboard(action == MenuAction.Down);
            return true;
        }
        if (action != MenuAction.Up || library._songList.NavGroup.SelectedElement > 1) return false;
        if (state is MenuInputState.Press or MenuInputState.Repeat) SelectBox();
        return true;
    }

    private static void NavigateKeyboard(bool down)
    {
        // The game can also forward the same key through its menu input handler.
        if (navigationFrame == Time.frameCount || closedFrame == Time.frameCount) return;
        navigationFrame = Time.frameCount;
        if (OnBox)
        {
            Browse(down);
            return;
        }
        var nav = library._songList.NavGroup;
        var index = nav.SelectedElement + (down ? 1 : -1);
        if (index <= 0) SelectBox();
        else if (index < nav.ElementCount) nav.SelectElement(index, true, SelectionOrigin.Navigation);
    }

    private static bool Scroll(NavScroller __instance, UnityEngine.EventSystems.PointerEventData __0)
    {
        if (!OnBox || !CanType() || __instance != library._songList.NavGroup.NavScroller) return true;
        if (__0.scrollDelta.y != 0) Browse(__0.scrollDelta.y < 0);
        return false;
    }

    private static void Browse(bool down = true)
    {
        // Flush pending typing before navigation. Always let the player stop typing.
        if (due != 0) Apply();
        var list = library._songList;
        if (applied.Length == 0 || !(list._searching?.Count > 0)) { SelectBox(); return; }
        if (Editing) lastTypingFrame = Time.frameCount;
        RestoreSongSelection();
        var index = down ? 1 : list._searching.Count;
        if (list.NavGroup.SelectedElement != index)
            list.NavGroup.SelectElement(index, true, SelectionOrigin.Navigation);
        closedFrame = Time.frameCount;
        focus = SearchFocus.Songs;
        Render();
    }

    private static bool Back(MusicLibrary __instance)
    {
        if (__instance != library || !OwnsSearch || !CanType()) return true;
        ClearOrLeave();
        return false;
    }

    private static void ClearOrLeave()
    {
        if (closedFrame == Time.frameCount) return;
        if (Editing) SelectBox();
        else Clear();
    }

    internal static void Clear()
    {
        if (!OwnsSearch) return;
        closedFrame = Time.frameCount;
        focus = SearchFocus.Songs;
        text = "";
        Field = SearchField.Any;
        Apply();
    }

    private static void OnText(char c)
    {
        try
        {
            if (!Editing || char.IsControl(c) || closedFrame == Time.frameCount || keyboard == null
                || keyboard.ctrlKey.isPressed || keyboard.altKey.isPressed || !CanType()) return;
            if (text.Length >= 80) return;
            text += c;
            Changed();
        }
        catch (Exception e) { Disable(e); }
    }

    private static void Changed()
    {
        due = Time.unscaledTime + 0.25f;
        Render();
    }

    private static bool NavbarClick(NavbarManager __instance, MenuAction __0)
    {
        if (__0 != MenuAction.Yellow || !OwnsSearch || !CanType() || __instance != library._pageManager.NavbarManager)
            return true;
        CycleField();
        return false;
    }

    private static void ShowFilterPrompt()
    {
        // Keep the game's own icon and click target, including device-specific glyphs.
        if (findPrompt && findPrompt.isActiveAndEnabled && findPrompt.text == FilterPrompt) return;
        RestoreFindPrompt();
        var entries = library._pageManager.NavbarManager._spawnedEntries;
        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (!entry || !entry.isActiveAndEnabled || !entry._text || entry._actions is not { Length: 1 } actions
                || actions[0]?.action?.name != nameof(MenuAction.Yellow)) continue;
            findPrompt = entry._text;
            originalFindText = findPrompt.text;
            SetPromptText(FilterPrompt);
            break;
        }
    }

    private static void SetPromptText(string label)
    {
        // Recalculate in both directions. A reused Find button otherwise wraps
        // the longer label to the width of the previous, shorter one.
        findPrompt.text = label;
        if (!findPrompt.isActiveAndEnabled || findPrompt.GetComponent<FlexLayout>() is not { } layout) return;
        var node = layout.LayoutNode;
        if (node.HasMeasureFunc()) node.SetDirty();
        layout.RefreshRootLayoutImmediate();
    }

    private static void RestoreFindPrompt()
    {
        if (findPrompt && findPrompt.text == FilterPrompt) SetPromptText(originalFindText);
        findPrompt = null;
    }

    private static void CycleField()
    {
        if (!OwnsSearch || !CanType()) return;
        Field = Field == SearchField.Source ? SearchField.Any : Field + 1;
        Apply(true);
    }

    private static void Apply(bool fieldChanged = false)
    {
        due = 0;
        var query = text.Trim();
        if (query != applied || fieldChanged && query.Length != 0)
        {
            applied = query;
            RestoreSongSelection();
            RunQuery();
        }
        Render();
    }

    internal static void RefreshMatches()
    {
        if (!OwnsSearch || NativeCustomSetlists.IsBrowsing || applied.Length == 0) return;
        RestoreSongSelection();
        RunQuery();
        Render();
    }

    private static void RunQuery()
    {
        if (applied.Length == 0) previousQuery = previousSong = null;
        library.Search(applied);
        if (applied.Length == 0 || library._songList._searching?.Count > 0) return;
        if (!Editing) focus = SearchFocus.Box;
        library.ResetSongDependentInformation();
    }

    // The native reset leaves the last duration, ratings and leaderboard visible.
    // Keep the columns in the layout so an empty result never shifts the list.
    private static void ShowSongPanels(bool visible)
    {
        if (details)
        {
            details.alpha = visible ? 1 : 0;
            details.blocksRaycasts = visible;
        }
        if (leaderboards)
        {
            leaderboards.alpha = visible ? 1 : 0;
            leaderboards.blocksRaycasts = visible;
        }
    }

    private static void RestoreResult()
    {
        var list = library._songList;
        if (previousSong == null || list._searching is not { Count: > 0 } results) return;
        // The native header occupies row zero. Prefer the original row, but
        // follow the chart ID if a library refresh changed the result order.
        var index = previousRow - 1;
        if (index < 0 || index >= results.Count || results[index]?.Id != previousSong)
        {
            for (index = 0; index < results.Count; index++)
                if (results[index]?.Id == previousSong) break;
            if (index == results.Count) return;
        }
        list.NavGroup.SelectElement(index + 1, true, SelectionOrigin.Programmatically);
        Render();
    }

    internal static void PlaylistVisibility()
    {
        if (!library) return;
        SetVisible(true);
        if (OwnsSearch) Render();
    }

    private static TMP_Text MakeLabel(RectTransform parent, TMP_Text template, string name, float left,
        float bottom, float right, float top, int size, TextAlignmentOptions alignment = TextAlignmentOptions.Left)
    {
        var rect = NativeLibraryView.NewPanel(name, parent);
        rect.anchorMin = new Vector2(left, bottom);
        rect.anchorMax = new Vector2(right, top);
        rect.offsetMin = new Vector2(20, 0);
        rect.offsetMax = new Vector2(-20, 0);
        var label = rect.gameObject.AddComponent<TextMeshProUGUI>();
        label.font = template.font;
        label.fontSize = size;
        label.richText = false;
        label.enableWordWrapping = false;
        label.overflowMode = TextOverflowModes.Ellipsis;
        label.alignment = alignment;
        label.raycastTarget = false;
        return label;
    }

    private static void MakeHeader()
    {
        var list = library._songList;
        var sort = library._sortingAndFilteringMenu._sortTypeText.GetComponent<TMP_Text>();
        var container = sort.transform.parent;
        title = container.gameObject.AddComponent<CanvasGroup>();
        if (library._sidebarLayout && library._sidebarLayout.transform.parent is { } column
            && !library._songList.transform.IsChildOf(column))
            details = column.gameObject.AddComponent<CanvasGroup>();
        if (library._leaderboardAndIntensitiesPanel)
            leaderboards = library._leaderboardAndIntensitiesPanel.AddComponent<CanvasGroup>();
        var blue = new Color(.5f, .79f, .98f);

        // Keep the editor independent of virtualised rows, which are recycled on every search.
        var viewport = list.NavGroup.NavScroller._viewport;
        var panel = NativeLibraryView.NewPanel("Song search", viewport);
        header = panel.gameObject;
        header.SetActive(false);
        panel.anchorMin = new Vector2(0, 1);
        panel.anchorMax = Vector2.one;
        panel.pivot = new Vector2(0, 1);
        panel.anchoredPosition = Vector2.zero;
        var prefab = list._headerPrefab.GetComponent<RectTransform>();
        panel.sizeDelta = new Vector2(-10, prefab.rect.height);

        // The game's selection gradient is translucent. Cover the heading underneath it.
        var backing = NativeLibraryView.NewPanel("Backing", panel);
        backing.anchorMin = Vector2.zero;
        backing.anchorMax = Vector2.one;
        backing.offsetMin = new Vector2(2, 2);
        backing.offsetMax = new Vector2(-2, -2);
        backing.gameObject.AddComponent<Image>().color = new Color(.035f, .035f, .045f);
        backing.gameObject.AddComponent<Button>().onClick.AddListener(
            DelegateSupport.ConvertDelegate<UnityAction>((Action)Begin));

        // Match the alphabetical section headers without adding another navigation target.
        var section = list._sectionPrefab;
        var template = section.transform.Find("Background").GetComponent<Image>();
        var layer = NativeLibraryView.NewPanel("Section background", panel);
        layer.anchorMin = Vector2.zero;
        layer.anchorMax = Vector2.one;
        layer.offsetMin = layer.offsetMax = Vector2.zero;
        background = layer.gameObject.AddComponent<Image>();
        background.raycastTarget = false;
        background.type = template.type;
        background.pixelsPerUnitMultiplier = template.pixelsPerUnitMultiplier;
        idle = selection = template.sprite;
        foreach (var styler in section.GetComponentsInChildren<SpriteStyler>(true))
        {
            foreach (var state in styler._states)
                if (state.StateCondition.State == StylerConditionState.Selected
                    && state.StateCondition.Focus != StylerConditionFocus.Unfocused)
                    selection = state.SpriteWhenConditionMet;
        }
        caption = MakeLabel(panel, sort, "Caption", 0, .59f, .72f, .98f, 23);
        caption.color = blue;
        caption.gameObject.AddComponent<Button>().onClick.AddListener(
            DelegateSupport.ConvertDelegate<UnityAction>((Action)CycleField));
        matches = MakeLabel(panel, sort, "Matches", .66f, .59f, 1, .98f, 23, TextAlignmentOptions.Right);
        matches.color = blue;
        term = MakeLabel(panel, sort, "Query", 0, .03f, 1, .69f, 40);
        var line = NativeLibraryView.NewPanel("Typing underline", panel);
        line.anchorMin = Vector2.zero;
        line.anchorMax = Vector2.right;
        // Leave a little clearance for descenders below the text baseline.
        line.offsetMin = new Vector2(20, 9);
        line.offsetMax = new Vector2(-20, 12);
        underline = line.gameObject.AddComponent<Image>();
        underline.color = blue;
        underline.raycastTarget = false;
    }

    private static string QueryWithCaret()
    {
        var value = text + "|";
        var width = term.rectTransform.rect.width;
        if (width <= 0 || term.GetPreferredValues(value).x <= width) return value;

        // Keep the newest characters visible, even with wide glyphs.
        int low = 1, high = text.Length;
        while (low < high)
        {
            var mid = (low + high) / 2;
            var start = char.IsLowSurrogate(value[mid]) ? mid + 1 : mid;
            if (term.GetPreferredValues("…" + value[start..]).x <= width) high = mid;
            else low = mid + 1;
        }
        if (char.IsLowSurrogate(value[low])) low++;
        return "…" + value[low..];
    }

    private static void RestoreSongSelection()
    {
        if (previewRow) previewRow.RefreshStyle();
        previewRow = null;
    }

    private static void FocusEditor()
    {
        // A live preview may select a different pooled row after the query has settled.
        var selected = library._songList.NavGroup.SelectedNavigatable;
        if (selected == previewRow) return;
        RestoreSongSelection();
        previewRow = selected;
        if (!selected || !selected.Selected) return;
        // Ask the native stylers for the idle appearance without dispatching a
        // deselection event or changing the song that supplies art and audio.
        try
        {
            selected.Selected = false;
            selected.RefreshStyle();
        }
        finally { selected.Selected = true; }
    }

    private static void Render()
    {
        if (!OwnsSearch || NativeCustomSetlists.IsBrowsing) { RestoreTitle(); return; }
        if (!header) MakeHeader();
        title.alpha = 0;
        library._filterFoundSongsText.enabled = false;
        // While browsing, let the box scroll away with the game's own header.
        // During text entry keep it visible even when editing from deep in the list.
        var nav = library._songList.NavGroup;
        var row = OnBox ? null : nav.GetNavigatableAtElementIndex(0);
        var panel = header.GetComponent<RectTransform>();
        var inList = row && row.GetComponent<HeaderListItem>();
        panel.SetParent(inList ? row.transform : nav.NavScroller._viewport, false);
        panel.anchoredPosition = Vector2.zero;
        panel.sizeDelta = new Vector2(inList ? 0 : -10, panel.sizeDelta.y);
        header.SetActive(OnBox || inList);
        background.sprite = OnBox ? selection : idle;
        underline.enabled = Editing;
        var count = library._songList._searching?.Count ?? 0;
        ShowSongPanels(applied.Length == 0 || count > 0);
        var total = count == 0 ? "No matches" : count == 1 ? "1 match" : $"{count:N0} matches";
        if (OnBox) FocusEditor();
        else RestoreSongSelection();
        var field = Field == SearchField.Any ? "Title or Artist" : Field.ToString();
        caption.raycastTarget = true;
        caption.text = $"Search by {field}";
        ShowFilterPrompt();
        matches.text = applied.Length == 0 ? "" : total;
        term.text = Editing ? QueryWithCaret() : applied.Length == 0 ? "Search" : applied;
        term.color = text.Length == 0 ? new Color(.75f, .78f, .85f) : Color.white;
    }

    private static void RestoreTitle()
    {
        ShowSongPanels(true);
        RestoreFindPrompt();
        RestoreSongSelection();
        if (title) title.alpha = 1;
        if (library && header) library._filterFoundSongsText.enabled = true;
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
                    Field = previousField;
                    Apply();
                    RestoreResult();
                }
                else previousQuery = previousSong = null;
            }
            var current = Keyboard.current;
            if (current?.Pointer != keyboard?.Pointer)
            {
                if (keyboard != null) keyboard.remove_onTextInput(listener);
                keyboard = current;
                listener ??= DelegateSupport.ConvertDelegate<Il2CppSystem.Action<char>>((Action<char>)OnText);
                keyboard?.add_onTextInput(listener);
            }
            if (OwnsSearch)
            {
                if (!CanType()) { RestoreFindPrompt(); return; }
                ShowFilterPrompt();
                if (current != null && OnBox && closedFrame != Time.frameCount)
                {
                    if (Editing && current.escapeKey.wasPressedThisFrame) { SelectBox(); return; }
                    if (current.enterKey.wasPressedThisFrame || current.numpadEnterKey.wasPressedThisFrame)
                    {
                        if (Editing) Browse();
                        else Begin();
                        return;
                    }
                }
                // An unjoined keyboard can type alongside a guitar without receiving menu actions.
                if (current != null && (current.downArrowKey.wasPressedThisFrame || current.upArrowKey.wasPressedThisFrame)
                    && (Editing || !GlobalVariables.Input.IsDeviceTaken(current)))
                    NavigateKeyboard(current.downArrowKey.wasPressedThisFrame);
                if (OnBox && header && header.activeSelf) FocusEditor();
            }
            if (!Editing) return;
            if (current != null)
            {
                if (current.backspaceKey.wasPressedThisFrame && text.Length > 0)
                {
                    int count = text.Length >= 2 && char.IsSurrogatePair(text, text.Length - 2) ? 2 : 1;
                    text = text[..^count];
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
