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
    private static GameObject row, randomRow;
    private static Keyboard keyboard;
    private static Il2CppSystem.Action<char> listener;
    private enum SearchFocus { Songs, Box, Typing }
    private static SearchFocus focus;
    private static bool Editing => focus == SearchFocus.Typing;
    private static bool OnBox => focus != SearchFocus.Songs;
    private static int lastTypingFrame = -1;
    private static string text = "";
    private static string applied = "";
    private static CanvasGroup[] titles;
    private static CanvasGroup details;
    private static CanvasGroup leaderboards;
    private static GameObject header;
    private static TMP_Text caption;
    private const string DefaultPrompt = "Change Search Filter";
    private static string filterPrompt = DefaultPrompt;
    private static TMP_Text findPrompt;
    private static string originalFindText;
    private static NavbarEntry bluePrompt, orangePrompt, setlistPrompt;
    private static string originalBlueText;
    private static bool blueHidden, orangeHidden;
    private static bool HasPreview => library._selectedEntry != null
        && (ActiveQuery ? library._songList._searching?.Count > 0 : library._songList.NavGroup.ElementCount > 0);
    private static TMP_Text term;
    private static TMP_Text emptyCaret;
    private static TMP_Text matches;
    private static Image background;
    private static Image underline;
    private static Sprite idle;
    private static Sprite selection;
    private static Navigatable previewRow;
    private static float due;
    private static float lastEdit;
    private static int closedFrame = -1;
    private static int navigationFrame = -1;
    private static bool disabled;
    private static bool resume;
    private static string previousQuery;
    private static string[] searchScope = Array.Empty<string>();
    private static TMP_Text emptyHint;
    private static bool ActiveQuery => applied.Length != 0;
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

    internal static bool OwnsSearch => (OnBox || ActiveQuery) && library;
    internal static bool HasQuery(MusicLibrary page) => ActiveQuery && library == page;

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
    private static bool AllowMenuInput(InputControl __1, MenuAction __3, MenuInputState __4)
    {
        if (OwnsSearch && __3 == MenuAction.Red && __4 == MenuInputState.Press
            && NativeCustomSetlists.CancelSearchPicker(library)) return false;
        return !TypingKeyboard || __1?.device?.Pointer != keyboard.Pointer;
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
        if (library && ActiveQuery && library._selectedEntry != null)
            RememberResult(library.Pointer, library._selectedEntry.Id);
        ReleaseInput();
        library = page;
        resume = library && previousQuery != null;
    }

    internal static void RememberResult(IntPtr page, string id)
    {
        if (!remember || !ActiveQuery || !library || library.Pointer != page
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
            row = MakeRow("Search", FromFind, index);
            randomRow = MakeRow("Pick Random Song", () => QuickplayNavigation.Pick(library), index + 1);
        }
        catch (Exception e)
        {
            if (row) Object.Destroy(row);
            row = null;
            Log.LogWarning($"Could not add Search to Find. {e.Message}");
        }

        GameObject MakeRow(string title, Action action, int position)
        {
            var clone = Object.Instantiate(menu._artistFilterButton, staging, false);
            var row = clone.gameObject;
            row.SetActive(false);
            row.name = "Custom Songs " + title;
            clone.enabled = false;
            var button = row.GetComponent<ButtonNavigatable>();
            button._onSubmit = new Button.ButtonClickedEvent();
            button._onPlayerSubmit = new UnityEvent<Player>();
            button._onHoldSubmit = new UnityEvent<Player>();
            button._onSelected = new UnityEvent();
            button.AddOnSubmitListener(DelegateSupport.ConvertDelegate<UnityAction>(action));
            foreach (var localized in row.GetComponentsInChildren<LocalizeText>(true))
                localized.enabled = false;
            clone._mainText.text = title;
            clone._sideText.text = "";
            Object.Destroy(clone);
            row.transform.SetParent(parent, false);
            row.transform.SetSiblingIndex(position);
            return row;
        }
    }

    internal static void SetVisible(bool visible)
    {
        if (row) row.SetActive(visible && !NativeCustomSetlists.IsBrowsing);
        if (randomRow) randomRow.SetActive(visible && library && QuickplayNavigation.CanPick(library));
        if (!visible) Attach(null);
    }

    internal static void Release()
    {
        Attach(null);
        if (row) Object.Destroy(row);
        row = null;
        if (randomRow) Object.Destroy(randomRow);
        randomRow = null;
        emptyHint = null;
        if (header) Object.Destroy(header);
        if (titles != null) foreach (var part in titles) if (part) Object.Destroy(part);
        if (details) Object.Destroy(details);
        if (leaderboards) Object.Destroy(leaderboards);
        details = leaderboards = null;
        header = null;
        titles = null;
        background = underline = null;
        idle = selection = null;
        caption = term = matches = emptyCaret = null;
    }

    private static void ReleaseInput()
    {
        QuickplayNavigation.Reset();
        if (keyboard != null) keyboard.remove_onTextInput(listener);
        keyboard = null;
        focus = SearchFocus.Songs;
        due = 0;
        text = applied = "";
        searchScope = Array.Empty<string>();
        Field = SearchField.Any;
        RestoreTitle();
        filterPrompt = DefaultPrompt;
    }

    private static bool CanType() => library && library._page.IsCurrentPage && !library._pageManager.Transitioning
        && !library._dialogManager.IsDialogOpen && !NativeCustomSetlists.IsBrowsing
        && library._songList.NavGroup.Focused && !library._sortingAndFilteringMenu.isActiveAndEnabled;

    private static void FromFind()
    {
        if (!library || library._dialogManager.IsDialogOpen || NativeCustomSetlists.IsBrowsing) return;
        if (library._sortingAndFilteringMenu.isActiveAndEnabled)
            library.ShowSortingAndFiltering(false);
        RefreshSearchScope();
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

    // The search editor takes priority over song-row shortcuts.
    internal static bool HandleInput(IntPtr page, IntPtr input)
    {
        if (!library || library._page.Pointer != page) return false;
        var action = (MenuAction)Marshal.ReadByte(input, 0x10);
        if (!OnBox && closedFrame != Time.frameCount && QuickplayNavigation.Handle(library, action, input)) return true;
        var direction = action is MenuAction.Up or MenuAction.Down;
        if (!OnBox && closedFrame != Time.frameCount
            && !(ActiveQuery && (direction || action == MenuAction.Yellow))) return false;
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
            if (pressed) ChooseField();
            return true;
        }
        if (OnBox)
        {
            // The preview can change instruments, but it is not a selected song to queue.
            if (action == MenuAction.Orange)
                return !HasPreview || (state == MenuInputState.Hold && CustomSongs.EnhancementLoaded);
            if (pressed)
            {
                if (direction) Browse(action == MenuAction.Down);
                else if (action == MenuAction.Blue) ClearBoxFilters();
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
        if (!ActiveQuery || !(list._searching?.Count > 0)) { SelectBox(); return; }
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
        Apply(true);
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
        // Keep the original pause for isolated or slower keystrokes. A burst
        // (including pasted text) can settle sooner without searching every prefix.
        const float fastPause = .15f;
        var now = Time.unscaledTime;
        due = now + (due != 0 && now - lastEdit < fastPause ? fastPause : .25f);
        lastEdit = now;
        Render();
    }

    private static bool NavbarClick(NavbarManager __instance, MenuAction __0)
    {
        if (!OwnsSearch || !CanType() || __instance != library._pageManager.NavbarManager) return true;
        if (__0 == MenuAction.Yellow) ChooseField();
        else if (OnBox && __0 == MenuAction.Blue) ClearBoxFilters();
        else return !OnBox || __0 != MenuAction.Orange || HasPreview;
        return false;
    }

    private static void ClearBoxFilters()
    {
        if (closedFrame == Time.frameCount || searchScope.Length == 0) return;
        closedFrame = Time.frameCount;
        if (due != 0) Apply();
        // Find's reset exits Search. Clear the same options as View active filters,
        // releasing native toggles before restoring sources can rebuild the list.
        var filters = QuickplayCatalog.ActiveFilters(library, false);
        for (int i = filters.Count - 1; i >= 0; i--) filters[i].Remove();
        QuickplayCatalog.FiltersCleared(library);
        RefreshMatches();
        if (!ActiveQuery) library.RefreshSongList();
    }

    // Count the same choices the player can inspect under Yellow. Keep the
    // prompt on the native navbar when the search row scrolls out of view.
    private static void RefreshSearchScope()
    {
        searchScope = QuickplayCatalog.SearchScope(library);
        var prompt = searchScope.Length == 0 ? DefaultPrompt : $"Search & Filters ({searchScope.Length:N0})";
        if (filterPrompt == prompt) return;
        RestoreFindPrompt();
        filterPrompt = prompt;
    }

    private static void ShowFilterPrompt()
    {
        UpdateBoxPrompts();
        // Keep the game's own icon and click target, including device-specific glyphs.
        if (findPrompt && findPrompt.isActiveAndEnabled && findPrompt.text == filterPrompt) return;
        RestoreYellow();
        var entries = library._pageManager.NavbarManager._spawnedEntries;
        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (!entry || !entry.isActiveAndEnabled || !entry._text || entry._actions is not { Length: 1 } actions
                || actions[0]?.action?.name != nameof(MenuAction.Yellow)) continue;
            findPrompt = entry._text;
            originalFindText = findPrompt.text;
            SetPromptText(findPrompt, filterPrompt);
            break;
        }
    }

    internal static void SetPromptText(TMP_Text prompt, string label)
    {
        // Recalculate in both directions. A reused Find button otherwise wraps
        // the longer label to the width of the previous, shorter one.
        prompt.text = label;
        if (!prompt.isActiveAndEnabled || prompt.GetComponent<FlexLayout>() is not { } layout) return;
        var node = layout.LayoutNode;
        if (node.HasMeasureFunc()) node.SetDirty();
        layout.RefreshRootLayoutImmediate();
    }

    private static void RestoreFindPrompt()
    {
        RestoreYellow();
        RestoreBoxPrompts();
    }

    private static void RestoreYellow()
    {
        if (findPrompt && findPrompt.text == filterPrompt) SetPromptText(findPrompt, originalFindText);
        findPrompt = null;
    }

    private static void RestoreBoxPrompts()
    {
        if (bluePrompt)
        {
            if (blueHidden) bluePrompt.gameObject.SetActive(true);
            if (bluePrompt._text && bluePrompt._text.text == FindResetLabel.ClearAll)
                SetPromptText(bluePrompt._text, originalBlueText);
        }
        if (orangePrompt && orangeHidden) orangePrompt.gameObject.SetActive(true);
        if (setlistPrompt) setlistPrompt.gameObject.SetActive(true);
        bluePrompt = orangePrompt = setlistPrompt = null;
        blueHidden = orangeHidden = false;
    }

    private static void UpdateBoxPrompts()
    {
        if (!OnBox)
        {
            if (bluePrompt || orangePrompt || setlistPrompt) RestoreBoxPrompts();
            return;
        }
        bool hideBlue = searchScope.Length == 0, hideOrange = !HasPreview;
        if (bluePrompt && orangePrompt && blueHidden == hideBlue && orangeHidden == hideOrange
            && (hideBlue ? !bluePrompt.gameObject.activeSelf : bluePrompt.isActiveAndEnabled
                && bluePrompt._text.text == FindResetLabel.ClearAll)
            && orangePrompt.gameObject.activeSelf != hideOrange) return;

        RestoreBoxPrompts();
        var entries = library._pageManager.NavbarManager._spawnedEntries;
        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (!entry || !entry.isActiveAndEnabled || !entry._text || entry._actions is not { Length: 1 } actions) continue;
            switch (actions[0]?.action?.name)
            {
                case nameof(MenuAction.Blue):
                    bluePrompt = entry;
                    originalBlueText = entry._text.text;
                    blueHidden = hideBlue;
                    if (hideBlue) entry.gameObject.SetActive(false);
                    else SetPromptText(entry._text, FindResetLabel.ClearAll);
                    break;
                case nameof(MenuAction.Orange):
                    if (CustomSongs.EnhancementLoaded && entry.name == "EnhancementMod Orange")
                    {
                        setlistPrompt = entry;
                        entry.gameObject.SetActive(false);
                        break;
                    }
                    orangePrompt = entry;
                    orangeHidden = hideOrange;
                    if (hideOrange) entry.gameObject.SetActive(false);
                    break;
            }
        }
    }

    internal static string FieldName(SearchField field) => field == SearchField.Any ? "Title or Artist" : field.ToString();

    private static void ChooseField()
    {
        if (!OwnsSearch || !CanType() || closedFrame == Time.frameCount) return;
        if (due != 0) Apply();
        var page = library;
        void ReturnToSearch(SearchField next)
        {
            if (!page || library != page || !OwnsSearch) return;
            closedFrame = Time.frameCount;
            if (next == Field) return;
            Field = next;
            Apply(true);
            if (!OnBox && library._songList._searching?.Count > 0)
                Browse();
        }
        NativeCustomSetlists.ShowSearchFields(page, Field, ReturnToSearch, () => ReturnToSearch(Field));
    }

    internal static void RemoveFilter(MusicLibrary page, QuickplayCatalog.ActiveFilter filter)
    {
        if (!page || page != library || !OwnsSearch || !page._page.IsCurrentPage
            || !QuickplayCatalog.IsPlayableLibrary(page) || NativeCustomSetlists.IsBrowsing) return;
        closedFrame = Time.frameCount;
        filter.Remove();
        QuickplayCatalog.ScheduleSave(library);
        // Use the same query and field, including an empty box or a zero-result search.
        RefreshMatches();
        if (!ActiveQuery) page.RefreshSongList();
        else if (!OnBox && page._songList._searching?.Count > 0) Browse();
    }

    private static void Apply(bool fieldChanged = false)
    {
        due = 0;
        var query = text.Trim();
        if (query != applied || fieldChanged)
        {
            applied = query;
            RestoreSongSelection();
            RunQuery();
        }
        Render();
    }

    internal static void RefreshMatches()
    {
        if (!OwnsSearch || NativeCustomSetlists.IsBrowsing) return;
        RefreshSearchScope();
        RestoreSongSelection();
        RunQuery();
        Render();
    }

    private static void RunQuery()
    {
        if (!ActiveQuery) previousQuery = previousSong = null;
        library.Search(applied);
        if (!ActiveQuery || library._songList._searching?.Count > 0) return;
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
        NativeCustomSetlists.ShowSelectors(QuickplayCatalog.IsLocalQuickplay(library));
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
        var parts = new System.Collections.Generic.List<CanvasGroup>();
        foreach (var label in container.GetComponentsInChildren<TMP_Text>(true))
            if (label != library._filterFoundSongsText) parts.Add(label.gameObject.AddComponent<CanvasGroup>());
        titles = parts.ToArray();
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
        caption = MakeLabel(panel, sort, "Caption", 0, .59f, .66f, .98f, 23);
        caption.color = blue;
        caption.gameObject.AddComponent<Button>().onClick.AddListener(
            DelegateSupport.ConvertDelegate<UnityAction>((Action)ChooseField));
        matches = MakeLabel(panel, sort, "Matches", .66f, .59f, 1, .98f, 23, TextAlignmentOptions.Right);
        matches.color = blue;
        emptyHint = MakeLabel(panel, sort, "Search help", 0, -1.6f, 1, -.1f, 23);
        emptyHint.enableWordWrapping = true;
        emptyHint.alignment = TextAlignmentOptions.TopLeft;
        emptyHint.color = new Color(.82f, .88f, .96f);
        term = MakeLabel(panel, sort, "Query", 0, .03f, 1, .69f, 40);
        // Keep the caret in the left inset so activating Search never moves the hint.
        emptyCaret = MakeLabel(panel, sort, "Empty caret", 0, .03f, 0, .69f, 34, TextAlignmentOptions.Right);
        emptyCaret.rectTransform.offsetMin = Vector2.zero;
        emptyCaret.rectTransform.offsetMax = new Vector2(18, 0);
        emptyCaret.text = "|";
        emptyCaret.color = blue;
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
        if (!selected || !selected.Selected) return;
        previewRow = selected;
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
        foreach (var part in titles) if (part) part.alpha = 0;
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
        background.color = OnBox ? new Color(1f, 1f, 1f, .75f) : Color.white;
        underline.enabled = Editing;
        var count = library._songList._searching?.Count ?? 0;
        ShowSongPanels(!ActiveQuery || count > 0);
        var total = count == 0 ? "No matches" : count == 1 ? "1 match" : $"{count:N0} matches";
        if (!OnBox) RestoreSongSelection();
        var field = FieldName(Field);
        caption.raycastTarget = true;
        caption.text = $"Search by {field}";
        var source = QuickplayCatalog.CurrentSourceFilter;
        emptyHint.text = source == QuickplayCatalog.SourceFilter.None
            ? "Both sources are off. Enable Custom songs or Official songs in Find."
            : source == QuickplayCatalog.SourceFilter.Official && NativeCustomSetlists.Selected != null && QuickplayCatalog.IsLocalQuickplay(library)
            ? "Game and folder filters require Custom songs. Enable them in Find or clear the filters."
            : QuickplayCatalog.NoPlayableCustomSongs && (source == QuickplayCatalog.SourceFilter.Custom
                || NativeCustomSetlists.Selected != null || (source == QuickplayCatalog.SourceFilter.All && ActiveQuery && count == 0))
            ? "No custom songs support these instruments. Turn off Hide Unplayable Songs in Custom Song Options to see all charts."
            : !ActiveQuery || count != 0 ? ""
            : QuickplayCatalog.HiddenMatches ? "Matches exist outside your filters. Use Clear All Filters."
            : "No songs match this search. Try a different name or search field.";
        ShowFilterPrompt();
        matches.text = !ActiveQuery ? "" : total;
        // Use live input so the hint disappears before the search results refresh.
        emptyCaret.enabled = Editing && text.Length == 0;
        var hint = Editing && text.Length == 0 ? "Type to search…"
            : focus == SearchFocus.Box && !ActiveQuery ? "Press to type…" : null;
        term.fontSize = hint != null ? 34 : 40;
        term.text = hint ?? (Editing ? QueryWithCaret() : applied);
        term.color = hint != null ? new Color32(173, 186, 203, 255) : Color.white;
    }

    private static void RestoreTitle()
    {
        ShowSongPanels(true);
        RestoreFindPrompt();
        RestoreSongSelection();
        if (titles != null) foreach (var part in titles) if (part) part.alpha = 1;
        if (library && header) library._filterFoundSongsText.enabled = true;
        if (header) header.SetActive(false);
    }

    internal static void Update()
    {
        if (!library) return;
        try
        {
            FindResetLabel.Update(library);
            QuickplayNavigation.Update(library);
            if (randomRow && library._sortingAndFilteringMenu.isActiveAndEnabled)
            {
                bool show = QuickplayNavigation.CanPick(library);
                if (randomRow.activeSelf != show) randomRow.SetActive(show);
            }
            if (resume && CanType())
            {
                resume = false;
                var p = library.MenuState.GameplayParameters;
                if (previousMode == (p.Type, p.Mode))
                {
                    text = previousQuery;
                    Field = previousField;
                    RefreshSearchScope();
                    Apply(true);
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
                if (!CanType()) { RestoreFindPrompt(); RestoreSongSelection(); return; }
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
                // Find restores the native selection when its closing transition finishes.
                // Apply the preview style only once the song list owns input again.
                if (OnBox && header && header.activeSelf && closedFrame != Time.frameCount) FocusEditor();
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
