using System;
using System.Linq;
using System.Threading.Tasks;
using System.Collections.Generic;
using Chart = StageTourCustomSongs.LibraryMetadata.Chart;
using Il2CppInterop.Runtime;
using RebirthClient.Common.Localization;
using RebirthClient.Common.Menu;
using RebirthClient.Common.Menu.Dialogs;
using RebirthClient.Common.Players;
using RebirthClient.Menu.MusicLibrary;
using RebirthCommon.Song;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.Events;
using UnityObject = UnityEngine.Object;
namespace StageTourCustomSongs;

internal static partial class NativeCustomSetlists
{
    private static SavedPlaylist[] imports;
    private static Dictionary<string, Chart> charts = new();
    private static Dictionary<string, IntPtr> pointers = new();
    private static string[] folder = Array.Empty<string>();
    private static TMP_Text folderValue, badge;
    private static GameObject folders, games;
    private static TMP_Text gameValue;
    private static string chosenGame;
    internal static string SelectedGame => chosenGame;
    internal static string[] FolderSegments => folder;
    internal static bool PendingSelectors => pendingMetadata != null && pointers.Count != 0;
    internal static IReadOnlyDictionary<string, IntPtr> VisibleCharts => pointers;

    internal static void RestoreSelectors(string game, string[] path)
    {
        chosenGame = game;
        folder = path ?? Array.Empty<string>();
        ValidateSelectors();
        UpdateSelection();
    }

    private static void ValidateSelectors()
    {
        if (PendingSelectors) return;
        if (chosenGame != null && !pointers.Keys.Any(id => GameFor(id) == chosenGame))
            chosenGame = null;
        if (folder.Length != 0 && !pointers.Keys.Any(id => Under(id, folder)))
            folder = Array.Empty<string>();
    }
    internal static string SelectedFolder { get; private set; }
    internal static string SelectedFolderPath => folder.Length == 0 ? null : string.Join(" / ", folder);
    internal static HashSet<IntPtr> Selected { get; private set; }
    internal static string GameFor(string id) => id != null && charts.TryGetValue(id,out var c) ? c.Game : null;
    internal static string FolderFor(string id) => id != null && charts.TryGetValue(id,out var c) ? string.Join(" / ",c.Folder) : null;
    private static Task<Dictionary<string, Chart>> pendingMetadata;
    private static IntPtr metadataCatalog;
    private static bool metadataPublished;
    // Vanilla-only libraries have no merged catalog to publish into.
    private static bool LoadingLibrary => pointers.Count != 0 && !metadataPublished && pendingMetadata != null;

    // Start while the game discovers its packages. Serialize overlapping refreshes
    // so an older scan can never replace a more recent cache on disk.
    internal static void BeginLibraryMetadata(string dataRoot)
    {
        var previous = pendingMetadata;
        pendingMetadata = previous is { IsCompleted: false }
            ? previous.ContinueWith(_ => LyricPlayback.ReadLibrary(dataRoot), TaskScheduler.Default)
            : Task.Run(() => LyricPlayback.ReadLibrary(dataRoot));
    }

    internal static void IndexLibrary(SongContainer catalog, Dictionary<string, IntPtr> visible)
    {
        metadataCatalog = catalog.Pointer;
        pointers = visible;
        PublishMetadata();
    }

    // Keep navigation stable while a dialog holds references to a previous
    // snapshot. A delayed worker only publishes against the same live catalog.
    internal static void PollLibraryMetadata()
    {
        if (pendingMetadata is not { IsCompleted: true } || metadataCatalog == IntPtr.Zero
            || CustomSongs.LocalQuickplayCatalog?.Pointer != metadataCatalog) return;
        try
        {
            var open = library && IsLocalQuickplayPage();
            if (open && (library._pageManager.Transitioning || library._dialogManager.IsDialogOpen || IsBrowsing)) return;
            var hadSelection = chosenGame != null || folder.Length != 0;
            PublishMetadata();
            if (!open) return;
            LabelGame(library._selectedEntry?.Id);
            if (QuickplaySearch.OwnsSearch && (hadSelection || Selected != null || QuickplaySearch.Field == SearchField.Playlist))
                QuickplaySearch.RefreshMatches();
            else if (hadSelection || Selected != null || SongList.Sort == SongAttribute.Playlist)
                QuickplayCatalog.Refresh();
        }
        catch (Exception error)
        {
            Log.LogWarning($"Could not update Quickplay metadata: {error.Message}");
        }
    }

    private static void PublishMetadata()
    {
        var loaded = charts;
        if (pendingMetadata is { IsCompleted: true } task)
        {
            pendingMetadata = null;
            metadataPublished = true;
            if (task.IsCompletedSuccessfully) loaded = task.Result;
            else Log.LogWarning($"Could not load Quickplay metadata: {task.Exception?.GetBaseException().Message}");
        }
        var next = new Dictionary<string, Chart>(pointers.Count, StringComparer.Ordinal);
        int fallback = 0;
        foreach (var id in CustomSongs.LocalSongIds)
        {
            // An imported package is playable even if there is no longer a
            // scanner record or the original source drive is disconnected.
            if (!loaded.TryGetValue(id, out var info))
            {
                fallback++;
                info = new Chart(LibraryMetadata.Other, false, Array.Empty<string>(), "", null, "", null, "", "");
            }
            if (info.Title.Length == 0 && CustomSongs.SearchDetails(id) is { } song)
                info = info with { Title = song.Song ?? "", Album = song.Album ?? "", Artist = song.Artist ?? "" };
            next[id] = info;
        }
        charts = next;
        imports = null;
        ClearFilteredPlaylists();
        ValidateSelectors();
        UpdateSelection();
        if (pendingMetadata == null)
            Log.LogInfo($"Library metadata ready: {charts.Count} indexed, {pointers.Count} visible, {fallback} package fallbacks.");
    }

    private static bool Under(string id,string[] path) => charts[id].Folder.Take(path.Length).SequenceEqual(path);
    private static void UpdateSelection()
    {
        // On the first load, the temporary metadata has no folders or game tags.
        // Wait for the real index before narrowing the list to a saved selection.
        Selected = LoadingLibrary || (folder.Length == 0 && chosenGame == null) ? null : pointers.Keys
            .Where(id => (chosenGame==null || GameFor(id)==chosenGame) && Under(id,folder)).Select(id=>pointers[id]).ToHashSet();
        var unfiltered = LoadingLibrary ? "Loading..." : "All";
        if (gameValue) gameValue.text = LoadingLibrary ? unfiltered : chosenGame ?? unfiltered;
        SelectedFolder = LoadingLibrary ? null : FolderSelectionLabel();
        if (folderValue) folderValue.text = SelectedFolder == null ? unfiltered : FitFolderValue(folderValue, SelectedFolder);
    }
    internal static void ClearGameFilter()
    {
        chosenGame = null;
        UpdateSelection();
    }

    internal static void ClearFolderFilter()
    {
        folder = Array.Empty<string>();
        UpdateSelection();
    }

    internal static void ResetSelectors(){chosenGame=null;folder=Array.Empty<string>();UpdateSelection();}
    internal static void ShowSelectors(bool visible)
    {
        if(games) games.SetActive(visible && !IsBrowsing);
        if(folders) folders.SetActive(visible && !IsBrowsing);
    }
    internal static void ReleaseSelectors()
    {
        if(games) UnityObject.Destroy(games);
        games=null; gameValue=null;
        if(folders) UnityObject.Destroy(folders);
        if(badge) UnityObject.Destroy(badge.transform.parent.gameObject);
        folders=null; badge=folderValue=null;
    }
    internal static void AddSelectors(SortingAndFilteringMenu menu,Transform staging, Transform parent,int index)
    {
        GameObject Build(string title, Action action, out TMP_Text value)
        {
            var clone=UnityObject.Instantiate(menu._artistFilterButton,staging,false);
            var row=clone.gameObject;
            row.name=title;
            row.SetActive(false);
            clone.enabled=false;
            var control=row.GetComponent<ButtonNavigatable>();
            control._onSubmit=new Button.ButtonClickedEvent();
            control._onPlayerSubmit=new UnityEvent<Player>();
            control._onHoldSubmit=new UnityEvent<Player>();
            control._onSelected=new UnityEvent();
            control.AddOnSubmitListener(DelegateSupport.ConvertDelegate<UnityAction>((Action)(() => Run(() => {
                if(!IsLocalQuickplayPage() || library._dialogManager.IsDialogOpen) return;
                if (QuickplayCatalog.CurrentSourceFilter is QuickplayCatalog.SourceFilter.All or QuickplayCatalog.SourceFilter.Custom)
                    library.ShowSortingAndFiltering(false);
                action();
            }))));
            foreach(var l in row.GetComponentsInChildren<LocalizeText>(true)) l.enabled=false;
            clone._mainText.text=title;
            value=clone._sideText;
            value.richText=false;
            value.enableWordWrapping=false;
            value.overflowMode=TextOverflowModes.Ellipsis;
            UnityObject.Destroy(clone);
            row.transform.SetParent(parent,false);
            row.transform.SetSiblingIndex(index++);
            return row;
        }
        games=Build("Filter Games", PickGame, out gameValue);
        folders=Build("Filter Folders",()=>PickFolder(folder,false),out folderValue);
        folderValue.fontSizeMax = folderValue.fontSize;
        folderValue.fontSizeMin = folderValue.fontSizeMax * .80f;
        folderValue.enableAutoSizing = true;
        UpdateSelection();
    }
    private static void LabelGame(string id)
    {
        if(!library._albumCover) return;
        if(!badge)
        {
            var bg=NativeLibraryView.NewPanel("Original game",library._albumCover.transform);
            bg.anchorMin=bg.anchorMax=bg.pivot=new Vector2(0,0);
            bg.anchoredPosition=new Vector2(9,9);
            var img=bg.gameObject.AddComponent<Image>();
            img.raycastTarget=false;
            img.color=new Color(.025f,.06f,.115f,.94f);
            var rt=AddLabel(library._albumText,bg,"Game",string.Empty,21,TextAlignmentOptions.Center);
            rt.anchorMin=Vector2.zero; rt.anchorMax=Vector2.one;
            rt.offsetMin=new Vector2(6,0);rt.offsetMax=new Vector2(-6,0);
            badge=rt.GetComponent<TMP_Text>();
        }
        charts.TryGetValue(id??"",out var c);
        var show=c!=null && c.Game!="Other / Custom";
        var panel=badge.transform.parent.GetComponent<RectTransform>();
        panel.gameObject.SetActive(show);
        if(!show)return;
        badge.text=c.Game+(c.Dlc?" · DLC":"");
        panel.sizeDelta=new Vector2(Math.Min(450,badge.GetPreferredValues(badge.text).x+28),38);
    }
    private static void ApplyPick()
    {
        EndBrowse(false);
        CloseMoreInfo();
        UpdateSelection();
        QuickplayCatalog.ScheduleSave(library);
        if (QuickplaySearch.OwnsSearch) QuickplaySearch.RefreshMatches();
        else QuickplayCatalog.Refresh();
        if (SongList.Sort != SongAttribute.Playlist || QuickplaySearch.HasQuery(library)) SelectTrack();
    }
    private static SavedPlaylist imported;
    internal static bool SelectImported(IntPtr list,int index)
    {
        if(imported==null || !IsBrowsing || library._songList.Pointer!=list || index<2 ||
           index>=imported.Songs.Length+2 || library._songList.NavGroup.ElementCount!=imported.Songs.Length+2)return false;
        var song=Resolve(imported.Songs[index-2]);
        if(song==null)return false;
        library.SongEntrySelected(song,true);
        return true;
    }
    private static void SelectTrack()
    {
        if(library._selectedEntry!=null)return;
        LabelGame(null);
        var nav=library._songList.NavGroup;
        if(nav.ElementCount>2)nav.SelectElement(2,true,SelectionOrigin.Programmatically);
    }
    private static void Reopen()
    {
        if (!library._sortingAndFilteringMenu.isActiveAndEnabled) library.ShowSortingAndFiltering(true);
    }

    // The stock list creates one toggle per artist up front. Keep its real
    // filter values but only construct rows for the selected initial.
    private static bool OpenArtists(FilterButton __instance)
    {
        if (!IsLocalQuickplayPage() || IsBrowsing || pointers.Count == 0 ||
            library._sortingAndFilteringMenu._artistFilterButton?.Pointer != __instance.Pointer ||
            __instance.Group is not { } group || library._dialogManager.IsDialogOpen)
            return true;
        var filters = group._filters;
        var artists = Enumerable.Range(0, filters.Count)
            .Select(i => (Index: i, Name: filters[i].Name ?? ""))
            .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .GroupBy(a => a.Name.Length == 0 ? "#" : char.IsDigit(a.Name[0]) ? "0-9"
                : char.IsLetter(a.Name[0]) ? char.ToUpperInvariant(a.Name[0]).ToString() : "#")
            .OrderBy(g => g.Key).ToArray();
        if (artists.Length == 0) return true;
        void Finish()
        {
            library._sortingAndFilteringMenu.Refresh();
            QuickplaySearch.RefreshMatches();
        }
        void Index(int focus)
        {
            ShowDialog("Filter Artists", $"{filters.Count:N0} artists   ·   {group.ToggleCount} selected", d =>
            {
                for (int i = 0; i < artists.Length; i++)
                {
                    var n = i;
                    var items = artists[n];
                    var count = items.Count(a => filters[a.Index].Toggle);
                    var label = items.Key + "     ·     " + items.Count().ToString("N0") + (items.Count() == 1 ? " artist" : " artists");
                    if (count > 0) label += $"    ({count} selected)";
                    AddButton(d, label, () => Letter(n));
                }
                if (group.ToggleCount > 0)
                    AddAction(d, "Clear artists", () =>
                    {
                        for (int i = 0; i < filters.Count; i++)
                            if (filters[i].Toggle) filters[i].Toggle = false;
                        Finish();
                    });
                AddAction(d, "Done", Finish);
            }, focus: focus, onBack: Finish);
        }
        void Letter(int index)
        {
            var items = artists[index];
            var first = Array.FindIndex(items.ToArray(), a => filters[a.Index].Toggle);
            ShowDialog($"Filter Artists   ·   {items.Key}", "Select artists, then choose Done.", d =>
            {
                foreach (var artist in items)
                {
                    var option = filters[artist.Index];
                    TMP_Text marker = null;
                    d.SpawnListButton(artist.Name, DelegateSupport.ConvertDelegate<UnityAction>((Action)(() =>
                    {
                        option.Toggle = !option.Toggle;
                        marker.text = option.Toggle ? "Selected" : "";
                    })));
                    var row = d._listContainer.GetChild(d._listContainer.childCount - 1);
                    var name = StyleListRow(row);
                    name.margin = new Vector4(14, 0, 120, 0);
                    var mark = AddLabel(name, name.transform.parent, "Selection",
                        option.Toggle ? "Selected" : "", 19, TextAlignmentOptions.MidlineRight);
                    mark.anchorMin = mark.anchorMax;
                    mark.offsetMin = new Vector2(-135, -21);
                    mark.offsetMax = new Vector2(-25, 21);
                    marker = mark.GetComponent<TMP_Text>();
                }
                AddAction(d, "Done", Finish);
            }, focus: Math.Max(0, first), onBack: () => Index(index));
        }
        Index(0);
        return false;
    }

    private static string[] PickerSongs(bool choosingGame)
    {
        // Evaluate native settings once per open. A picker replaces its own restriction.
        var eligible = QuickplayCatalog.EligibleEntries(library);
        var native = QuickplayCatalog.HasNativeFilters;
        return pointers.Where(pair => (eligible == null || eligible.Contains(pair.Value))
                && (choosingGame ? Under(pair.Key, folder) : chosenGame == null || GameFor(pair.Key) == chosenGame)
                && (!native || QuickplayCatalog.PassesNativeFilters(pair.Value)))
            .Select(pair => pair.Key).ToArray();
    }

    private static bool CanPick(string title, Action back, Action clear)
    {
        if (LoadingLibrary)
        {
            ShowDialog(title, "Loading song information. You can keep playing.", d =>
                AddButton(d, "Back", back), focus: 0, onBack: back);
            return false;
        }
        if (QuickplayCatalog.CurrentSourceFilter is QuickplayCatalog.SourceFilter.All or QuickplayCatalog.SourceFilter.Custom)
            return true;
        ShowDialog(title, "Turn on Custom songs in Find to use this filter.", d =>
        {
            AddButton(d, "Return to Find", Reopen);
            if (clear != null) AddButton(d, "Clear this filter", clear);
        }, focus: 0, onBack: back);
        return false;
    }

    private static void PickGame()
    {
        void Pick(string game) { chosenGame = game; ApplyPick(); }
        if (!CanPick("Filter Games", Reopen, chosenGame == null ? null : () => Pick(null))) return;
        var groups = PickerSongs(true).GroupBy(GameFor).OrderBy(g => g.Key == "Other / Custom")
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase).ToArray();
        var message = groups.Length == 0 ? "No custom songs match the other filters." : SelectedFolderPath ?? "";
        ShowDialog("Filter Games", message, dialog =>
        {
            AddButton(dialog, "All games", () => Pick(null));
            CompactRow(dialog);
            foreach (var group in groups)
            {
                AddPlaylist(dialog, group.Key, group.Count(), () => Pick(group.Key));
                CompactRow(dialog);
            }
        }, focus: Array.FindIndex(groups, g => g.Key == chosenGame) + 1, onBack: Reopen,
            folderPath: groups.Length == 0 ? null : folder);
    }

    private static void PickFolder(string[] initial, bool browse)
    {
        void Pick(string[] path) { folder = path; ApplyPick(); }
        void ClearFolder() => Pick(Array.Empty<string>());
        void Back() { if (browse) ShowLibrary(); else Reopen(); }
        var title = browse ? "Song folders" : "Filter Folders";
        if (!CanPick(title, Back, folder.Length == 0 ? null : ClearFolder)) return;
        var candidates = PickerSongs(false);
        void Open(string[] path)
        {
            var ids = candidates.Where(id => Under(id, path)).ToArray();
            var children = ids.Where(id => charts[id].Folder.Length > path.Length)
                .GroupBy(id => charts[id].Folder[path.Length]).OrderBy(g => g.Key).ToArray();
            var message = ids.Length == 0 ? "No custom songs match the other filters."
                : path.Length == 0 ? chosenGame ?? "Choose a folder to browse its songs." : string.Join(" / ", path);
            ShowDialog(title, message, d =>
            {
                if (path.Length == 0) AddButton(d, "All folders", ClearFolder);
                else AddPlaylist(d, "Entire folder (includes subfolders)", ids.Length, () => Pick(path), folderRow: true);
                foreach (var group in children)
                {
                    var next = path.Append(group.Key).ToArray();
                    var more = group.Any(id => charts[id].Folder.Length > next.Length);
                    AddPlaylist(d, more ? group.Key + "  ›" : group.Key, group.Count(),
                        () => { if (more) Open(next); else Pick(next); }, folderRow: true);
                }
                if (folder.Length > 0 && path.Length > 0) AddAction(d, "Clear folder filter", ClearFolder);
            }, focus: 0, onBack: () => { if (path.Length > 0) Open(path[..^1]); else Back(); },
                folderPath: ids.Length == 0 ? null : path);
        }
        Open(initial.Length == 0 || candidates.Any(id => Under(id, initial)) ? initial : Array.Empty<string>());
    }

    private static SavedPlaylist[] ImportedLists()
    {
        if (imports != null) return imports;
        // Keep the relative path for identity. Named chart playlists override folder grouping.
        var comparer = StringComparer.OrdinalIgnoreCase;
        var groups = pointers.Keys.GroupBy(id =>
        {
            var c = charts[id];
            return c.Override.Length > 0 ? "name:" + c.Override : "path:" + string.Join("/", c.Folder);
        }, comparer).Select(g =>
        {
            var c = charts[g.First()];
            var name = c.Override.Length > 0 ? c.Override : c.Folder.LastOrDefault() ?? "Song root";
            var albumOrder = c.Album.Length > 0 && c.Artist.Length > 0
                && g.All(id => charts[id].Track == null && comparer.Equals(charts[id].Album, c.Album)
                    && comparer.Equals(charts[id].Artist, c.Artist));
            var ids = g.OrderBy(id => (albumOrder ? charts[id].AlbumTrack : charts[id].Track) ?? int.MaxValue)
                .ThenBy(id => charts[id].Title, comparer).ThenBy(id => charts[id].Artist, comparer)
                .ThenBy(id => id, StringComparer.Ordinal).ToArray();
            return new { Name = name, Path = c.Folder, Named = c.Override.Length > 0, Songs = ids };
        }).ToArray();
        var lists = new List<SavedPlaylist>();
        foreach (var same in groups.GroupBy(g => g.Name, comparer))
        {
            var repeated = same.Count() > 1;
            foreach (var group in same)
            {
                var label = group.Name;
                if (repeated)
                {
                    var parent = group.Named ? "Playlist" : "Song root";
                    for (int depth = 1; !group.Named && depth < group.Path.Length; depth++)
                    {
                        parent = string.Join(" / ", group.Path.SkipLast(1).TakeLast(depth));
                        if (!same.Any(other => other != group && !other.Named &&
                            comparer.Equals(parent, string.Join(" / ", other.Path.SkipLast(1).TakeLast(depth))))) break;
                    }
                    label += " · " + parent;
                }
                lists.Add(new SavedPlaylist(label, group.Songs));
            }
        }
        imports = lists.OrderBy(p => p.Name, comparer).ToArray();
        Log.LogInfo($"Imported {imports.Length} groups covering {imports.Sum(p => p.Songs.Length)} visible charts");
        return imports;
    }

    private static void Imports(string root)
    {
        // The native Sort By carousel can omit Playlist entirely. Apply the
        // same restrictions when opening an imported list through Playlists.
        var groups = ImportedLists();
        var custom = QuickplayCatalog.CurrentSourceFilter is QuickplayCatalog.SourceFilter.All or QuickplayCatalog.SourceFilter.Custom;
        if (!custom) groups = Array.Empty<SavedPlaylist>();
        else if (Selected != null || QuickplayCatalog.HasNativeFilters)
        {
            var allowed = PickerSongs(true).Where(id => chosenGame == null || GameFor(id) == chosenGame)
                .ToHashSet(StringComparer.Ordinal);
            groups = groups.Select(g => g with { Songs = g.Songs.Where(allowed.Contains).ToArray() })
                .Where(g => g.Songs.Length > 0).ToArray();
        }
        if (groups.Length == 0)
        {
            ShowDialog("Imported playlists", custom ? "No playlists match the active filters."
                : "Turn on Custom songs in Find to browse imported playlists.",
                d => AddButton(d, "Return to Playlists", ShowLibrary), onBack: ShowLibrary);
            return;
        }
        var sets = groups.GroupBy(g => g.Name.Length > 0 && char.IsLetterOrDigit(g.Name[0])
            ? char.ToUpperInvariant(g.Name[0]).ToString() : "#").OrderBy(g => g.Key).ToArray();
        if(root=="")
        {
            var summary = groups.Length == 1 ? "1 playlist" : $"{groups.Length} playlists";
            summary += groups == imports ? " from your song folders" : " matching your filters";
            ShowDialog("Imported playlists",summary,d=>{
                foreach (var set in sets)
                {
                    var count = set.Count();
                    AddButton(d, set.Key + "     ·     " + count + (count == 1 ? " playlist" : " playlists"), () => Imports(set.Key));
                }
            },onBack:ShowLibrary);
            return;
        }
        ShowDialog("Imported playlists",root+"    /    Choose a playlist to browse in Quickplay.",d=>{
            foreach(var g in sets.First(s=>s.Key==root))
            {
                AddPlaylist(d, g.Name, g.Songs.Length, () => Browse(g), folderRow: true);
            }
        },onBack:()=>Imports(""));
    }
}
