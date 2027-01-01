using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using BepInEx.Logging;
using Il2CppInterop.Runtime.Attributes;
using RebirthClient.Common;
using RebirthClient.Common.Loading;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.SceneManagement;

namespace StageTourCustomSongs;

public sealed class LibraryMenu : MonoBehaviour
{
    private const int FolderLimit = 128;
    private static LibraryMenu current;
    private static ManualLogSource log;
    private static bool openPending;
    private static bool focusSettingsOnOpen;
    private static bool defaultFolderUnavailable;

    private readonly List<string> folders = new();
    private readonly List<Row> rows = new();
    private ScreenKind screen;
    private bool opened;
    private bool renderingFailed;
    private bool activate;
    private int focus;
    private int firstVisible;
    private int selectedFolder = -1;
    private int directoryRequest;
    private string browseLocation;
    private string typedPath = "";
    private string[] browseEntries = Array.Empty<string>();
    private Task<FolderListing> listing;
    private string browseError;
    private string message;
    private string currentSong;
    private SettingsState savedSettings;
    private bool settingsChanged;
    private FolderScan scan;
    private ScanReport report;
    private ScanIssue selectedIssue;
    private string issueFeedback;
    private int issueListFocus;
    private int issueListFirstVisible;
    private string issueGroup;
    private int groupFocus;
    private int groupFirstVisible;
    private CustomSongs.ScanCatalog refreshPending;
    private NativeLibraryView view;
    private bool rowsChanged;
    private ScanProgress displayedProgress;

    public LibraryMenu(IntPtr pointer) : base(pointer) { }

    [HideFromIl2Cpp]
    internal static void Configure(ManualLogSource logger)
    {
        log = logger;
        InitializeDefaultSongFolder();
    }

    internal static bool IsOpen => current is not null && current.opened;
    internal static bool IsSettingsSubpageOpen => IsOpen && current.screen != ScreenKind.Library;
    internal static bool IsScanBlockingSettings => IsOpen && current.scan is not null;
    internal static void Open(bool focus)
    {
        focusSettingsOnOpen = focus || (openPending && focusSettingsOnOpen);
        openPending = true;
    }
    internal static void CloseSettingsPane()
    {
        openPending = false;
        if (IsOpen)
            current.Close();
    }

    internal static void Navigate(int delta)
    {
        var menu = current;
        if (!IsOpen || IsScanBlockingSettings || menu.rows.Count == 0 || menu.view?.HasTextFocus == true)
            return;
        menu.focus = Math.Clamp(menu.focus + delta, 0, menu.rows.Count - 1);
        menu.KeepFocusVisible();
    }

    internal static void Confirm()
    {
        if (IsOpen && current.view?.HasTextFocus != true)
            current.activate = true;
    }

    internal static void Back()
    {
        if (!IsOpen || IsScanBlockingSettings)
            return;
        if (IsSettingsSubpageOpen)
        {
            current.view?.LeaveTextField();
            if (current.screen == ScreenKind.IssueDetail)
            {
                current.ReturnToIssues();
                return;
            }
            if (current.screen == ScreenKind.Issues && current.issueGroup is not null)
            {
                current.ReturnToGroups();
                return;
            }
            if (current.screen == ScreenKind.Browser && current.browseLocation is not null)
            {
                current.BrowseParent();
                return;
            }
            current.ChangeScreen(ScreenKind.Library);
            return;
        }
        if (current.view?.LeaveTextField() == true)
            return;
        SettingsEntry.ReturnToLibraryTab();
    }

    private void Awake()
    {
        current = this;
        log?.LogInfo("Custom Songs menu initialized.");
    }

    private void OnDestroy()
    {
        scan?.Cancel();
        scan?.Ratings.Dispose();
        TearDownView();
        if (ReferenceEquals(current, this))
            current = null;
    }

    private void OnApplicationQuit()
    {
        CustomSongs.StopMenuMusicRequests();
        scan?.Cancel();
        scan?.Ratings.Dispose();
        CustomSongs.FlushPersonalBests();
    }

    private void Update()
    {
        CustomSongs.UpdateMenuMusic();
        QuickplayArtwork.Update();
        NativeCustomSetlists.PollLibraryMetadata();
        QuickplayCatalog.UpdatePreferences();
        QuickplaySearch.Update();
        if (current is null)
            current = this;
        var available = IsMenuScene();
        CustomSongs.RetirePreviews(available);
        if (opened && (!available || !SettingsEntry.IsSettingsScreenOpen))
            Close();
        if (openPending)
        {
            openPending = false;
            if (available && SettingsEntry.IsSettingsScreenOpen)
                Show();
        }
        if (listing is { IsCompleted: true })
        {
            var result = listing.GetAwaiter().GetResult();
            listing = null;
            if (result.Request == directoryRequest)
            {
                browseEntries = result.Paths;
                browseError = result.Error;
                rowsChanged = true;
            }
        }
        if (available && scan is { CancellationRequested: false, Completion.IsCompleted: false })
            scan.Ratings.Advance();
        if (scan?.Completion is { IsCompleted: true } done)
        {
            var outcome = done.GetAwaiter().GetResult();
            activate = false; // A queued stop cannot trigger a fresh scan after completion.
            var retry = scan.Retry;
            var catalog = scan.Catalog;
            scan.Ratings.Dispose();
            scan = null;
            SettingsEntry.SetScanLock(false);
            currentSong = null;
            rowsChanged = true;
            if (retry is not null)
                FinishRetry(retry, outcome, catalog);
            else
            {
                report = outcome.Report;
                message = report.Status;
                if (report.Completed)
                {
                    if (!report.Cancelled)
                        settingsChanged = false;
                    refreshPending = catalog;
                    SaveReport(report);
                }
            }
        }
        if (refreshPending is { } ready && available)
        {
            refreshPending = null;
            try
            {
                ready.Publish();
            }
            catch (InvalidOperationException error)
            {
                log?.LogDebug(error.Message);
            }
            catch (Exception error)
            {
                message = "Scan saved. Reopen the song list to load the updated library.";
                log?.LogWarning($"Custom song catalog refresh: {error.Message}");
            }
        }
        if (!opened)
            return;
        try
        {
            UpdateView();
        }
        catch (Exception error)
        {
            renderingFailed = true;
            Close();
            log?.LogError($"Couldn't display the Custom Songs menu: {error}");
            return;
        }
        if (SettingsEntry.HandlesCurrentPageInput)
            return;
        var keys = Keyboard.current;
        var pad = Gamepad.current;
        if (keys?.escapeKey.wasPressedThisFrame == true || pad?.buttonEast.wasPressedThisFrame == true) Back();
        if (keys?.upArrowKey.wasPressedThisFrame == true || pad?.dpad.up.wasPressedThisFrame == true) Navigate(-1);
        if (keys?.downArrowKey.wasPressedThisFrame == true || pad?.dpad.down.wasPressedThisFrame == true) Navigate(1);
        if (keys?.enterKey.wasPressedThisFrame == true || pad?.buttonSouth.wasPressedThisFrame == true) Confirm();
    }

    internal static bool IsMenuScene() => GlobalVariables.LoadingManager?.IsLoading == false
        && SceneManager.GetSceneByBuildIndex((int)SceneIndex.Menu).isLoaded
        && !SceneManager.GetSceneByBuildIndex((int)SceneIndex.Gameplay).isLoaded
        && !SceneManager.GetSceneByBuildIndex((int)SceneIndex.Results).isLoaded
        && !SceneManager.GetSceneByBuildIndex((int)SceneIndex.Campaign).isLoaded
        && GlobalVariables.Social?.IsInRoom != true;

    private static string SettingsPath => Path.Combine(CustomSongs.DataRoot, "Song Folders.json");
    private static string ReportPath => Path.Combine(CustomSongs.DataRoot, "Last Scan.json");
    private static string GameSongFolder => Path.Combine(BepInEx.Paths.GameRootPath, "Custom Songs");

    private void Show()
    {
        if (opened || renderingFailed)
            return;
        try
        {
            var path = SettingsPath;
            var loaded = File.Exists(path) ? JsonSerializer.Deserialize<string[]>(File.ReadAllText(path)) : null;
            folders.Clear();
            if (loaded is not null)
                folders.AddRange(loaded.Where(p => !string.IsNullOrWhiteSpace(p) && Path.IsPathFullyQualified(p))
                    .Distinct(StringComparer.OrdinalIgnoreCase).Take(FolderLimit));
            if (scan is null && report is null && File.Exists(ReportPath))
            {
                report = JsonSerializer.Deserialize<ScanReport>(File.ReadAllText(ReportPath));
                if (report is not null)
                    message = report.Status;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            message = $"Couldn't read the saved song library settings. {error.Message}";
        }
        var state = savedSettings;
        ChangeScreen(state?.Screen ?? ScreenKind.Library);
        if (state is not null)
        {
            selectedFolder = folders.FindIndex(folder => string.Equals(folder, state.SelectedFolder, StringComparison.OrdinalIgnoreCase));
            focus = state.Focus;
            firstVisible = state.FirstVisible;
        }
        opened = true;
    }

    private static void InitializeDefaultSongFolder()
    {
        if (File.Exists(SettingsPath) || File.Exists(Path.Combine(CustomSongs.DataRoot, "Song Import Cache.json"))
            || File.Exists(Path.Combine(CustomSongs.DataRoot, "Song Import Journal.jsonl")))
            return;

        var folder = TryCreateSongFolder(GameSongFolder)
            ?? TryCreateSongFolder(Path.Combine(CustomSongs.DataRoot, "Songs"));
        if (folder is null)
        {
            defaultFolderUnavailable = !File.Exists(SettingsPath);
            return;
        }

        try
        {
            SaveJson(SettingsPath, new[] { folder }, overwrite: false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            defaultFolderUnavailable = !File.Exists(SettingsPath);
            if (defaultFolderUnavailable)
                log?.LogWarning($"Couldn't save the default song folder: {error.Message}");
        }
    }

    private static string TryCreateSongFolder(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            // The directory may already exist even when Windows denies writes to it.
            var probe = Path.Combine(folder, $".stage-tour-{Guid.NewGuid():N}.tmp");
            using var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1,
                FileOptions.DeleteOnClose);
            return folder;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            log?.LogDebug($"Default song folder unavailable: {error.Message}");
            return null;
        }
    }

    private void Close()
    {
        scan?.Cancel(); // A forced scene change must not leave a detached scan running.
        if (opened)
        {
            var selected = selectedFolder >= 0 && selectedFolder < folders.Count ? folders[selectedFolder] : null;
            savedSettings = new SettingsState(screen, selected, focus, firstVisible);
        }
        opened = false;
        TearDownView();
        activate = false;
        rows.Clear();
    }

    private void ChangeScreen(ScreenKind next)
    {
        if (screen != next)
            view?.LeaveTextField();
        // Add Song Folder follows Custom Song Options.
        focus = next == ScreenKind.Library && screen == ScreenKind.Browser ? 1 : 0;
        screen = next;
        firstVisible = 0;
        rowsChanged = true;
        activate = false;
    }

    private void OpenBrowser(string path)
    {
        ChangeScreen(ScreenKind.Browser);
        typedPath = "";
        Browse(path);
    }

    private void BrowseParent() => Browse(Directory.GetParent(browseLocation)?.FullName);

    private void Browse(string requested)
    {
        browseLocation = requested;
        browseEntries = Array.Empty<string>();
        browseError = null;
        focus = 0;
        firstVisible = 0;
        rowsChanged = true;
        var request = ++directoryRequest;
        listing = Task.Run(() =>
        {
            try
            {
                var paths = requested is null
                    ? Directory.GetLogicalDrives()
                    : Directory.GetDirectories(requested);
                Array.Sort(paths, StringComparer.CurrentCultureIgnoreCase);
                return new FolderListing(request, paths, null);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return new FolderListing(request, Array.Empty<string>(), error.Message);
            }
        });
    }

    private void AddFolder(string raw)
    {
        if (scan is not null)
            return;
        try
        {
            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw.Trim().Trim('"')));
            if (!Directory.Exists(path))
                throw new DirectoryNotFoundException("Choose a folder that is currently available.");
            if (folders.Contains(path, StringComparer.OrdinalIgnoreCase))
                throw new IOException("That folder is already in your library.");
            if (folders.Count >= FolderLimit)
                throw new IOException($"The library already contains {FolderLimit} folder locations.");
            var next = folders.Append(path).ToArray();
            SaveJson(SettingsPath, next);
            folders.Add(path);
            selectedFolder = folders.Count - 1;
            settingsChanged = true;
            message = "Folder added. Select Scan Songs to update Quickplay.";
            ChangeScreen(ScreenKind.Library);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException)
        {
            browseError = error.Message;
            rowsChanged = true;
        }
    }

    private void RemoveFolder()
    {
        if (scan is not null || selectedFolder < 0 || selectedFolder >= folders.Count)
            return;
        try
        {
            var next = folders.Where((_, index) => index != selectedFolder).ToArray();
            SaveJson(SettingsPath, next);
            folders.RemoveAt(selectedFolder);
            selectedFolder = -1;
            settingsChanged = true;
            message = "Folder removed. Select Scan Songs to update Quickplay.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            message = $"Couldn't save song folders. {error.Message}";
        }
        rowsChanged = true;
    }

    internal static void SaveJson<T>(string path, T data, bool overwrite = true)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(data));
            File.Move(temporary, path, overwrite);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static void SaveReport(ScanReport results)
    {
        try { SaveJson(ReportPath, results); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            log?.LogWarning($"Couldn't save the scan report: {error.Message}");
        }
    }

    private void StartScan()
    {
        if (scan is not null)
            return;
        report = null;
        issueFeedback = null;
        message = "Looking for song folders…";
        scan = new FolderScan(BepInEx.Paths.GameRootPath, CustomSongs.DataRoot);
        // ExecuteRow already focused Scan Songs, which becomes Cancel Scan in place.
        firstVisible = 0;
        SettingsEntry.SetScanLock(true);
        rowsChanged = true;
    }

    [HideFromIl2Cpp]
    private void OpenIssue(ScanIssue issue)
    {
        selectedIssue = issue;
        issueFeedback = null;
        issueListFocus = focus;
        issueListFirstVisible = firstVisible;
        ChangeScreen(ScreenKind.IssueDetail);
    }

    private void ReturnToIssues()
    {
        selectedIssue = null;
        ChangeScreen(ScreenKind.Issues);
        focus = issueListFocus;
        firstVisible = issueListFirstVisible;
    }

    private void ReturnToGroups()
    {
        issueGroup = null;
        ChangeScreen(ScreenKind.Issues);
        focus = groupFocus;
        firstVisible = groupFirstVisible;
    }

    [HideFromIl2Cpp]
    private bool CanRetry(ScanIssue issue)
    {
        var path = issue?.Path;
        if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path) || issue.Retryable == false)
            return false;
        try
        {
            var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (!folders.Any(folder =>
            {
                var relative = Path.GetRelativePath(folder, source);
                return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
            }))
                return false;
            return SngPackage.IsPackage(source) && File.Exists(source) || File.Exists(Path.Combine(source, "song.ini"))
                && (File.Exists(Path.Combine(source, "notes.chart")) || File.Exists(Path.Combine(source, "notes.mid")));
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
    }

    private void RetrySong(string backing = null)
    {
        var issue = selectedIssue;
        if (scan is not null)
            return;
        if (!CanRetry(issue))
        {
            rowsChanged = true;
            return;
        }
        issueFeedback = "Retrying this song…";
        scan = new FolderScan(BepInEx.Paths.GameRootPath, CustomSongs.DataRoot, issue, backing);
        focus = 0;
        SettingsEntry.SetScanLock(true);
        rowsChanged = true;
    }

    [HideFromIl2Cpp]
    private void FinishRetry(ScanIssue original, ScanOutcome outcome, CustomSongs.ScanCatalog catalog)
    {
        issueFeedback = outcome.Report.Status;
        if (!outcome.Report.Completed || outcome.Report.Cancelled || report is null)
            return;
        var retryIssue = outcome.Report.IssueEntries.FirstOrDefault(issue =>
            string.Equals(issue.Path, original.Path, StringComparison.OrdinalIgnoreCase))?.KeepRetrySource(original);
        if (retryIssue is not null || outcome.RetrySucceeded)
        {
            var revised = report.IssueEntries.ToList();
            var index = revised.FindIndex(issue => issue == original);
            if (index >= 0)
            {
                if (retryIssue is null)
                    revised.RemoveAt(index);
                else
                    revised[index] = retryIssue;
                report = report.WithIssues(revised.ToArray());
                SaveReport(report);
            }
        }
        if (outcome.RetrySucceeded)
        {
            refreshPending = catalog;
            ReturnToIssues();
        }
        else if (retryIssue is not null)
        {
            selectedIssue = retryIssue;
            issueFeedback = null;
            focus = 0;
            firstVisible = 0;
        }
    }

    private void CancelScan()
    {
        if (scan is null)
            return;
        scan.Cancel();
        const string status = "Stopping scan…";
        if (scan.Retry is null)
            message = status;
        else
            issueFeedback = status;
        rowsChanged = true;
    }

    private void TearDownView()
    {
        if (view is null)
            return;
        SettingsEntry.SetScanLock(false);
        SettingsEntry.HideLibraryPane(view.Root);
        view.Dispose();
        view = null;
    }

    private float nextRatingStatus;
    private string lastRatingStatus;

    private void UpdateView()
    {
        if (view is null)
        {
            view = new NativeLibraryView(ExecuteVisibleRow, ScrollTo, AddTypedFolder, value => typedPath = value);
            SettingsEntry.ShowLibraryPane(view.Root, focusSettingsOnOpen);
            SettingsEntry.SetScanLock(scan is not null);
            rowsChanged = true;
        }

        if (screen == ScreenKind.Library && !rowsChanged && scan is null && !settingsChanged
            && UnityEngine.Time.realtimeSinceStartup >= nextRatingStatus)
        {
            nextRatingStatus = UnityEngine.Time.realtimeSinceStartup + 0.3f;
            if (lastRatingStatus != QuickplayRatings.ProgressText)
                UpdateLibraryStatus();
        }
        var progress = scan?.Progress;
        if (!ReferenceEquals(displayedProgress, progress))
        {
            displayedProgress = progress;
            currentSong = progress?.CurrentSong;
            if (screen == ScreenKind.Library && !rowsChanged)
                UpdateLibraryStatus();
        }
        if (rowsChanged)
            RebuildRows();

        if (activate)
        {
            activate = false;
            if (focus >= 0 && focus < rows.Count)
                ExecuteRow(focus);
            if (!opened)
                return;
            if (rowsChanged)
                RebuildRows();
        }
        view.UpdateRows(rows, focus, firstVisible);
    }

    private void ExecuteVisibleRow(int visibleIndex) => ExecuteRow(firstVisible + visibleIndex);

    private void ExecuteRow(int index)
    {
        if ((uint)index >= (uint)rows.Count)
            return;
        if (scan is not null)
        {
            // A pointer callback can arrive before the previous rows have been rebuilt.
            if (!rowsChanged && !scan.CancellationRequested && rows[index].Action == CancelScan)
                CancelScan();
            return;
        }
        focus = index;
        rows[index].Action?.Invoke();
    }

    private void ScrollTo(int first)
    {
        if (IsScanBlockingSettings)
            first = 0;
        firstVisible = Math.Clamp(first, 0, Math.Max(0, rows.Count - view.Capacity));
        if (rows.Count != 0)
            focus = Math.Clamp(focus, firstVisible, Math.Min(rows.Count - 1, firstVisible + view.Capacity - 1));
    }

    private void KeepFocusVisible()
    {
        if (view is null)
            return;
        if (focus < firstVisible)
            firstVisible = focus;
        else if (focus >= firstVisible + view.Capacity)
            firstVisible = focus - view.Capacity + 1;
    }

    private void RebuildRows()
    {
        rowsChanged = false;
        rows.Clear();
        switch (screen)
        {
            case ScreenKind.Library:
                BuildLibraryRows();
                break;
            case ScreenKind.Options:
                BuildOptionRows();
                break;
            case ScreenKind.Browser:
                BuildFolderRows();
                break;
            case ScreenKind.Issues:
                BuildIssueRows();
                break;
            case ScreenKind.IssueDetail:
                BuildIssueDetail();
                break;
        }

        focus = Math.Clamp(focus, 0, Math.Max(0, rows.Count - 1));
        ScrollTo(firstVisible);
    }

    private void BuildOptionRows()
    {
        view.SetPage(NativeLibraryView.Page.Options, "CUSTOM SONG OPTIONS", "Changes are saved automatically.");
        if (CustomSongs.MenuMusicAvailable)
            rows.Add(new Row("Custom Menu Music", () =>
            {
                CustomSongs.ToggleMenuMusic();
                rowsChanged = true;
            }, "Play random custom songs on the main menu", Value: CustomSongs.CustomMenuMusic ? "On" : "Off"));
        rows.Add(new Row("Custom Song XP", () =>
        {
            CustomSongs.CustomSongXp = !CustomSongs.CustomSongXp;
            rowsChanged = true;
        }, "Earn profile XP from custom songs, including in Tour", Value: CustomSongs.CustomSongXp ? "On" : "Off"));
        rows.Add(new Row("Remember Quickplay Filters", () =>
        {
            QuickplayCatalog.RememberFilters = !QuickplayCatalog.RememberFilters;
            rowsChanged = true;
        }, "Keep your Quickplay filters between sessions", Value: QuickplayCatalog.RememberFilters ? "On" : "Off"));
        rows.Add(new Row("Hide Unplayable Songs", () =>
        {
            QuickplayCatalog.HideUnplayable = !QuickplayCatalog.HideUnplayable;
            rowsChanged = true;
        }, "Match each player’s part in Quickplay. Arcade shows Lead or Groove", Value: QuickplayCatalog.HideUnplayable ? "On" : "Off"));
    }

    private void BuildLibraryRows()
    {
        view.SetPage(NativeLibraryView.Page.Library, "CUSTOM SONGS", "Manage your song folders and preferences.");
        UpdateLibraryStatus();
        rows.Add(new Row("Custom Song Options", scan is null ? () => ChangeScreen(ScreenKind.Options) : null,
            Value: ">"));
        rows.Add(new Row("Add Song Folder", scan is null ? () => OpenBrowser(null) : null,
            "Browse or enter a folder path"));
        rows.Add(scan is null
            ? new Row("Scan Songs", StartScan)
            : new Row(scan.CancellationRequested ? "Stopping scan…" : "Cancel Scan",
                scan.CancellationRequested ? null : CancelScan));
        rows.Add(new Row("Remove Selected Folder", scan is null && selectedFolder >= 0 ? RemoveFolder : null));
        for (var index = 0; index < folders.Count; index++)
        {
            var folderIndex = index;
            var path = folders[index];
            var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
            rows.Add(new Row(string.IsNullOrEmpty(name) ? path : name, scan is not null ? null : () =>
            {
                selectedFolder = folderIndex;
                rowsChanged = true;
            }, path, index == selectedFolder));
        }
        if (report?.Issues?.Length > 0)
            rows.Add(new Row("View Scan Report", () =>
            {
                issueFeedback = null;
                issueGroup = null;
                ChangeScreen(ScreenKind.Issues);
            }));
    }

    private void BuildIssueRows()
    {
        var issues = report?.IssueEntries ?? Array.Empty<ScanIssue>();
        var groups = issues.GroupBy(issue => issue.Category)
            .OrderBy(group => group.Key.Kind)
            .ThenBy(group => group.Key.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        if (issueGroup is { } groupLabel)
        {
            var selected = groups.FirstOrDefault(group => group.Key.Label == groupLabel);
            if (selected is not null)
            {
                view.SetPage(NativeLibraryView.Page.Issues, "SCAN REPORT",
                    $"{issueGroup} ({selected.Count():N0})", issueFeedback ?? "");
                foreach (var issue in selected.OrderBy(item => item.Label, StringComparer.CurrentCultureIgnoreCase)
                             .ThenBy(item => item.Path, StringComparer.OrdinalIgnoreCase))
                    rows.Add(new Row(issue.Label, () => OpenIssue(issue), issue.Text));
                rows.Add(new Row("Back to Scan Report", ReturnToGroups));
                return;
            }
            // A successful retry may have removed the last song in this group.
            ReturnToGroups();
        }
        var caption = issues.Length == 0 ? "No entries to review." :
            string.Join("   ·   ", groups.GroupBy(group => group.Key.Kind)
                .Select(bucket => $"{bucket.Key}  {bucket.Sum(group => group.Count()):N0}"));
        view.SetPage(NativeLibraryView.Page.Issues, "SCAN REPORT", caption, issueFeedback ?? "");
        foreach (var group in groups)
        {
            rows.Add(new Row($"{group.Key.Label} ({group.Count():N0})", () =>
            {
                groupFocus = focus;
                groupFirstVisible = firstVisible;
                issueGroup = group.Key.Label;
                issueFeedback = null;
                ChangeScreen(ScreenKind.Issues);
            }));
        }
        rows.Add(new Row("Back to Custom Songs", () => ChangeScreen(ScreenKind.Library)));
    }

    private void BuildIssueDetail()
    {
        var issue = selectedIssue;
        if (issue is null)
        {
            BuildIssueRows();
            return;
        }
        var retryable = CanRetry(issue);
        var choices = retryable ? issue.BackingChoices ?? Array.Empty<string>() : Array.Empty<string>();
        var running = scan is not null;
        var heading = !running && choices.Length > 0 ? "CHOOSE BACKING AUDIO" : "SCAN DETAILS";
        var feedback = running ? issueFeedback : issueFeedback is null ? issue.Text : $"{issueFeedback}\n{issue.Text}";
        view.SetPage(NativeLibraryView.Page.Issues, heading, issue.Label, feedback, detail: issue.Path ?? "",
            chart: running ? null : issue.Chart);
        if (running)
        {
            rows.Add(new Row(scan.CancellationRequested ? "Stopping…" : "Cancel Retry",
                scan.CancellationRequested ? null : CancelScan));
            return;
        }
        foreach (var choice in choices)
            rows.Add(new Row(choice, () => RetrySong(choice), "Use as backing audio"));
        if (retryable)
            rows.Add(new Row("Retry Song", () => RetrySong()));
        rows.Add(new Row("Back to Song List", ReturnToIssues));
    }

    private void UpdateLibraryStatus()
    {
        var status = scan is not null && !scan.CancellationRequested && displayedProgress is not null
            ? displayedProgress.Message : message;
        if (string.IsNullOrEmpty(status))
        {
            status = "Put each song in its own subfolder under a location shown below, then select Scan Songs.";
            if (folders.Count == 0)
                status = defaultFolderUnavailable
                    ? "Couldn't set up a default song folder. Select Add Song Folder to choose one."
                    : "Select Add Song Folder to choose where your songs are stored, then select Scan Songs.";
        }
        lastRatingStatus = scan is null ? QuickplayRatings.ProgressText : "";
        var detail = currentSong ?? (settingsChanged ? "Scan Songs to apply your folder changes." : lastRatingStatus);
        view.SetFeedback(status, detail);
    }

    private void BuildFolderRows()
    {
        var status = browseError ?? (listing is not null ? "Reading folders…" : browseLocation ?? "Drives and shortcuts");
        view.SetPage(NativeLibraryView.Page.Browser, "ADD SONG FOLDER",
            "Browse for a folder or enter its full path.", status, typedPath);
        if (browseLocation is not null)
        {
            rows.Add(new Row("Add This Folder", () => AddFolder(browseLocation)));
            rows.Add(new Row("Parent Folder", BrowseParent));
        }
        else
        {
            if (!folders.Contains(GameSongFolder, StringComparer.OrdinalIgnoreCase))
                rows.Add(new Row("Use Game Song Folder", AddGameSongFolder));
            var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            if (!string.IsNullOrEmpty(documents))
                rows.Add(new Row("Browse Documents", () => Browse(documents)));
        }
        foreach (var path in browseEntries)
        {
            var label = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
            rows.Add(new Row(string.IsNullOrEmpty(label) ? path : label, () => Browse(path)));
        }
    }

    private void AddTypedFolder()
    {
        if (screen == ScreenKind.Browser && !string.IsNullOrWhiteSpace(typedPath))
            AddFolder(typedPath);
    }

    private void AddGameSongFolder()
    {
        try
        {
            Directory.CreateDirectory(GameSongFolder);
            AddFolder(GameSongFolder);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            browseError = $"Couldn't create a song folder in the game directory. {error.Message}";
            rowsChanged = true;
        }
    }

    private enum ScreenKind { Library, Browser, Issues, IssueDetail, Options }

    internal sealed record Row(string Label, Action Action, string Detail = null, bool Checked = false, string Value = null);
    private sealed record SettingsState(ScreenKind Screen, string SelectedFolder, int Focus, int FirstVisible);
    private sealed class FolderListing
    {
        internal readonly int Request;
        internal readonly string[] Paths;
        internal readonly string Error;

        internal FolderListing(int request, string[] paths, string error) =>
            (Request, Paths, Error) = (request, paths, error);
    }

    internal sealed class ScanReport
    {
        public string Status { get; }
        public bool Completed { get; }
        public string[] Issues { get; }
        public bool Cancelled { get; }
        public ScanIssue[] Details { get; }

        public ScanReport(string status, bool completed, string[] issues, bool cancelled = false, ScanIssue[] details = null) =>
            (Status, Completed, Issues, Cancelled, Details) = (status, completed, issues, cancelled, details);

        internal ScanIssue[] IssueEntries => Details ?? (Issues ?? Array.Empty<string>()).Select(ScanIssue.FromLegacy).ToArray();

        internal ScanReport WithIssues(ScanIssue[] issues) => FromIssues(Status, Completed, issues, Cancelled);

        internal static ScanReport FromIssues(string status, bool complete, ScanIssue[] issues, bool cancelled = false) =>
            new(status, complete, issues.Select(issue => issue.LegacyText).ToArray(), cancelled, issues);
    }

    internal enum IssueKind { Failed, Warning, Info }
    internal sealed record IssueCategory(IssueKind Kind, string Name)
    {
        internal string Label => $"{Kind} · {Name}";
    }

    internal sealed record ScanIssue(string Path, string Text, bool? Retryable = null, string[] BackingChoices = null,
        string Title = null, bool? Failed = null, string Chart = null, string Information = null)
    {
        // Older saved reports contain only the message. Keep each song in one
        // group and leave all of its messages available in the detail view.
        internal IssueCategory Category
        {
            get
            {
                var text = Text ?? "";
                bool Has(string part) => text.Contains(part, StringComparison.OrdinalIgnoreCase);
                if (BackingChoices is { Length: > 0 })
                    return new(Failed == false ? IssueKind.Info : IssueKind.Failed, "Backing audio");
                if (Information != null && Failed == false)
                    return new(IssueKind.Info, Information);
                if (text == "Five-lane drum hits were mapped to the native four-lane Pro layout.")
                    return new(IssueKind.Info, "Five-lane drum conversions");
                if (Failed != false && Has("No open notes fall within the audio"))
                    return new(IssueKind.Failed, "Notes outside the audio");
                if (Failed != false && Has("No playable Lead"))
                    return new(IssueKind.Failed, Has("open-only") ? "Open-only charts" : "No supported instrument");
                if (Has("falls outside the song") && (Failed ?? text.StartsWith("Note at tick ", StringComparison.Ordinal)))
                    return new(IssueKind.Failed, "Notes outside the audio");
                var kind = Failed == true ? IssueKind.Failed : IssueKind.Warning;
                var name = text switch
                {
                    _ when Has("open note") => "Open notes",
                    _ when Has("Using notes.chart") => "Text chart fallback",
                    _ when Has("Using notes.mid") => "MIDI fallback",
                    _ when Has("chart skipped") => "Skipped instruments",
                    _ when Has("falls outside the song") => "Skipped difficulties",
                    _ when Has("vocal stems") => "Numbered vocal stems",
                    _ when Has("Chart extends") => "Chart and audio length",
                    _ when Has("audio") => "Audio files",
                    _ when Has("HOPO") => "HOPO and strum markers",
                    _ when Has("end marker") => "Chart end markers",
                    _ when Has("power phrases") => "Power phrases",
                    _ when Has("solo phrase") => "Solo phrases",
                    _ when Has("drum") => "Drum chart details",
                    _ when Has("MIDI") || Has("note-off") => "MIDI events",
                    _ when Has("song.ini") => "Song metadata",
                    _ => "Other issues"
                };
                return new(kind, name);
            }
        }

        internal string Label
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(Title))
                    return Title;
                if (string.IsNullOrEmpty(Path))
                    return "Scan warning";
                var name = System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(Path));
                return string.IsNullOrEmpty(name) ? Path : name;
            }
        }

        internal string LegacyText => string.IsNullOrEmpty(Path) ? Text : $"{Path}\n{Text}";

        internal ScanIssue KeepRetrySource(ScanIssue original) => Retryable == false && original.Retryable != false
            ? this with { Retryable = true, BackingChoices = BackingChoices ?? original.BackingChoices }
            : this;

        internal static ScanIssue FromLegacy(string text)
        {
            text ??= "Scan warning";
            var separator = text.IndexOf('\n');
            var path = separator > 0 ? text[..separator].TrimEnd('\r') : null;
            return path is not null && System.IO.Path.IsPathFullyQualified(path)
                ? new ScanIssue(path, text[(separator + 1)..]) : new ScanIssue(null, text, false);
        }
    }

    private sealed record ScanOutcome(ScanReport Report, bool RetrySucceeded = false);

    private sealed class ScanProgress
    {
        internal readonly string Message;
        internal readonly string CurrentSong;

        internal ScanProgress(string message, string currentSong) => (Message, CurrentSong) = (message, currentSong);
    }

    private sealed class FolderScan
    {
        private volatile bool cancelled;
        private volatile ScanProgress progress;
        internal Task<ScanOutcome> Completion { get; }
        internal QuickplayRatings.ScanBatch Ratings { get; } = new();
        internal CustomSongs.ScanCatalog Catalog { get; } = new();
        internal ScanProgress Progress => progress;
        internal bool CancellationRequested => cancelled;
        internal ScanIssue Retry { get; }

        internal FolderScan(string game, string directory, ScanIssue retry = null, string backing = null)
        {
            Retry = retry;
            Completion = Task.Run(() => Run(game, directory, backing));
        }

        internal void Cancel() => cancelled = true;

        private ScanOutcome Run(string game, string directory, string backing)
        {
            var issues = new List<ScanIssue>();
            var imports = new List<(string Id, string Path, string File, bool Both, int Issue)>();
            try
            {
                ScanOutcome result = null;
                var retrySucceeded = false;
                var timer = Stopwatch.StartNew();
                long lastFeedback = 0;
                SongImporter.Scan(game, directory, value =>
                {
                    switch (ReadString(value, "event"))
                    {
                        case "discovery":
                            progress = new ScanProgress($"Finding songs…   {ReadCount(value, "found"):N0} song sources found", null);
                            break;
                        case "start":
                            progress = new ScanProgress($"Checking {ReadCount(value, "total"):N0} song folders…", null);
                            break;
                        case "song":
                            var path = ReadString(value, "path");
                            var issue = ReadIssue(value);
                            if (issue is not null)
                                issues.Add(issue);
                            if (ReadString(value, "status") is "imported" or "unchanged" &&
                                ReadString(value, "id") is string id && ReadString(value, "chartFile") is string file)
                                imports.Add((id, path, file, value["bothCharts"]?.GetValue<bool>() == true,
                                    issue is null ? -1 : issues.Count - 1));
                            if (Retry is not null)
                                retrySucceeded = ReadString(value, "status") is "imported" or "unchanged";
                            // Folder errors and removals have no song index. Keep the
                            // last count and coalesce fast batches without dropping issues.
                            var index = ReadCount(value, "index");
                            var total = ReadCount(value, "total");
                            if (index > 0 && (index == total || timer.ElapsedMilliseconds - lastFeedback >= 100))
                            {
                                progress = new ScanProgress($"Checking songs   {index:N0} / {total:N0}",
                                    path is null ? null : Path.GetFileName(path));
                                lastFeedback = timer.ElapsedMilliseconds;
                            }
                            break;
                        case "complete":
                            var stopped = value["cancelled"]?.GetValue<bool>() == true;
                            if (Retry is not null)
                            {
                                var retryStatus = stopped ? "Retry stopped." : retrySucceeded
                                    ? $"{Retry.Label} is available in Quickplay." : "This song still needs attention.";
                                result = new ScanOutcome(ScanReport.FromIssues(retryStatus, true, issues.ToArray(), stopped), retrySucceeded);
                                break;
                            }
                            var status = $"{(stopped ? "Scan stopped" : "Scan complete")}. "
                                + $"{ReadCount(value, "imported"):N0} added or updated, {ReadCount(value, "unchanged"):N0} unchanged, "
                                + $"{ReadCount(value, "removed"):N0} removed, {ReadCount(value, "failed"):N0} failed. "
                                + $"{ReadCount(value, "skippedOpenNotes"):N0} open notes skipped.";
                            var partialMixes = ReadCount(value, "foldersWithUnsupportedNumberedStems");
                            if (partialMixes > 0)
                                status += $" Unsupported vocal stem numbers in {partialMixes:N0} song(s).";
                            log?.LogInfo($"{status} Elapsed time {timer.Elapsed:hh\\:mm\\:ss}.");
                            result = new ScanOutcome(ScanReport.FromIssues(status, true, issues.ToArray(), stopped));
                            break;
                    }
                }, () => cancelled, Retry?.Path, backing, package =>
                {
                    if (Catalog.Capture(package) is { } source)
                        Ratings.Enqueue(source, package.Files["chart.stsg"]);
                });
                if (result?.Report.Completed == true && (Retry is null || result.RetrySucceeded))
                {
                    progress = new ScanProgress("Loading the song list…", null);
                    Catalog.Prepare();
                    // Use the final catalog, including unchanged songs. No second pass over source files.
                    foreach (var song in imports)
                    {
                        var parts = Catalog.ImportedParts(song.Id);
                        if (parts is null) continue;
                        bool drumsOnly = parts["Drums"] != null && parts["LeadGuitar"] == null &&
                            parts["RhythmGuitar"] == null && parts["Vocals"] == null;
                        if (song.Issue < 0 && !song.Both && !drumsOnly) continue;
                        var names = new List<string>();
                        if (parts["LeadGuitar"] != null) names.Add("Lead");
                        if (parts["RhythmGuitar"] != null) names.Add("Groove");
                        if (parts["Drums"] != null) names.Add("Drums");
                        if (parts["ProDrums"] != null) names.Add("Pro Drums");
                        if (parts["Vocals"] != null) names.Add("Vocals");
                        var chart = song.File + (song.Both ? " (both files found)" : "") + "   ·   " + string.Join(", ", names);
                        if (song.Issue >= 0)
                            issues[song.Issue] = issues[song.Issue] with { Chart = chart };
                        else
                            issues.Add(new ScanIssue(song.Path, song.Both
                                ? "This folder has both notes.mid and notes.chart. Only one chart is used."
                                : "Only drums are playable in this chart. Check the chart version if you expected other instruments.",
                                true, Failed: false, Chart: chart, Information: song.Both ? "Multiple chart files" : "Drums only"));
                    }
                    result = result with { Report = result.Report.WithIssues(issues.ToArray()) };
                }
                return result ?? throw new InvalidDataException("Missing scan results.");
            }
            catch (Exception error)
            {
                log?.LogWarning($"Song folder scan: {error.Message}");
                issues.Add(new ScanIssue(null, error.Message, false));
                return new ScanOutcome(ScanReport.FromIssues(Retry is null ? "The scan could not finish. Check the scan report and try again."
                    : "The retry could not finish. Try again.", false, issues.ToArray()));
            }
        }

        private static string ReadString(JsonObject packet, string name) => packet[name]?.GetValue<string>();
        private static int ReadCount(JsonObject packet, string name) => packet[name]?.GetValue<int>() ?? 0;

        private static ScanIssue ReadIssue(JsonObject packet)
        {
            var error = ReadString(packet, "error") ?? ReadString(packet, "warning");
            var skipped = ReadCount(packet, "skippedOpenNotes");
            if (skipped > 0)
            {
                var count = skipped == 1 ? "1 open note skipped." : $"{skipped:N0} open notes skipped.";
                error = string.IsNullOrWhiteSpace(error) ? count : $"{count}\n{error}";
            }
            if (string.IsNullOrWhiteSpace(error))
                return null;
            var previous = ReadString(packet, "cachedId");
            if (!string.IsNullOrEmpty(previous))
                error += "\nThe previous import is still listed in Quickplay.";
            var retryable = packet["retryable"]?.GetValue<bool>() == true;
            var choices = packet["backingChoices"] is JsonArray entries
                ? entries.Select(entry => entry?.GetValue<string>())
                    .Where(name => !string.IsNullOrWhiteSpace(name) && Path.GetFileName(name) == name)
                    .Distinct(StringComparer.Ordinal).ToArray()
                : null;
            return new ScanIssue(ReadString(packet, "path"), error, retryable, choices,
                ReadString(packet, "title"), ReadString(packet, "status") == "failed");
        }
    }
}
