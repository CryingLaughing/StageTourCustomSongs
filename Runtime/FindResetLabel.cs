using Gilzoide.FlexUi;
using RebirthClient.Menu.MusicLibrary;
using TMPro;

namespace StageTourCustomSongs;

internal static class FindResetLabel
{
    internal const string ClearAll = "Clear All Filters";
    private static TMP_Text prompt;
    private static string original;

    internal static void Update(MusicLibrary library)
    {
        var menu = library ? library._sortingAndFilteringMenu : null;
        if (!menu || !menu.isActiveAndEnabled || !menu._mainMenu.activeInHierarchy
            || menu._filterListMenu.activeInHierarchy || !library._page.IsCurrentPage
            || library._pageManager.Transitioning || library._dialogManager.IsDialogOpen
            || !QuickplayCatalog.IsLocalQuickplay(library) || NativeCustomSetlists.IsBrowsing)
        {
            Restore();
            return;
        }

        if (prompt && prompt.isActiveAndEnabled && prompt.text == ClearAll) return;
        Restore();
        var entries = library._pageManager.NavbarManager._spawnedEntries;
        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            // Leave translations, bindings and the game's reset handler intact.
            if (!entry || !entry.isActiveAndEnabled || !entry._text || entry._text.text != "Reset") continue;
            prompt = entry._text;
            original = prompt.text;
            SetText(ClearAll);
            break;
        }
    }

    internal static void Restore()
    {
        // The game reuses its navbar entries. Never overwrite a new action's text.
        if (prompt && prompt.text == ClearAll) SetText(original);
        prompt = null;
    }

    private static void SetText(string value)
    {
        prompt.text = value;
        if (!prompt.isActiveAndEnabled || prompt.GetComponent<FlexLayout>() is not { } layout) return;
        var node = layout.LayoutNode;
        if (node.HasMeasureFunc()) node.SetDirty();
        layout.RefreshRootLayoutImmediate();
    }
}
