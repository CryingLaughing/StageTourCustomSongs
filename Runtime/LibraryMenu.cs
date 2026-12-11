using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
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
    private static string packageRoot;
    private static ManualLogSource log;
    private static ScreenKind? openPending;
    private static bool focusSettingsOnOpen;

    private readonly List<string> folders = new();
    private readonly List<Row> rows = new();
    private ScreenKind screen;
    private bool opened;
    private bool fromQuickplay;
    private bool renderingFailed;
    private bool activate;
    private int focus;
    private int firstVisible;
    private int selectedFolder = -1;
    private int directoryRequest;
    private string browseLocation;
    private string typedPath = "";
    private string searchText = "";
    private string songError;
    private IReadOnlyList<LocalSong> listedSongs = Array.Empty<LocalSong>();
    private string[] browseEntries = Array.Empty<string>();
    private Task<FolderListing> listing;
    private string browseError;
    private string message = "Add your songs to a library folder, then select Scan Songs.";
    private string currentSong;
    private SettingsState savedSettings;
    private bool settingsChanged;
    private FolderScan scan;
    private ScanReport report;
    private bool refreshPending;
    private NativeLibraryView view;
    private bool rowsChanged;
    private ScanProgress displayedProgress;

    public LibraryMenu(IntPtr pointer) : base(pointer) { }

    [HideFromIl2Cpp]
    internal static void Configure(string directory, ManualLogSource logger)
    {
        packageRoot = directory;
        log = logger;
        InitializeGameSongFolder();
    }

    internal static bool IsOpen => current is not null && current.opened;
    internal static bool IsSettingsSubpageOpen => IsOpen && !current.fromQuickplay && current.screen is ScreenKind.Browser or ScreenKind.Issues;
    internal static bool IsScanBlockingSettings => IsOpen && !current.fromQuickplay && current.scan is not null;
    internal static void Open(bool focus)
    {
        focusSettingsOnOpen = focus || (openPending == ScreenKind.Library && focusSettingsOnOpen);
        openPending = ScreenKind.Library;
    }
    internal static void OpenQuickplay() => openPending = ScreenKind.Songs;
    internal static void CloseSettingsPane()
    {
        if (openPending == ScreenKind.Library)
            openPending = null;
        if (IsOpen && !current.fromQuickplay)
            current.Close();
    }

    internal static void Navigate(int delta)
    {
        var menu = current;
        if (!IsOpen || menu.rows.Count == 0 || menu.view?.HasTextFocus == true)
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
        if (current.fromQuickplay)
            current.Close();
        else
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
        TearDownView();
        if (ReferenceEquals(current, this))
            current = null;
    }

    private void OnApplicationQuit() => scan?.Cancel();

    private void Update()
    {
        if (current is null)
            current = this;
        var available = IsMenuScene();
        if (opened && (!available || (fromQuickplay ? !CustomSongs.IsOnSoloQuickplayLibrary : !SettingsEntry.IsSettingsScreenOpen)))
            Close();
        if (openPending is { } requested)
        {
            openPending = null;
            if (available && requested == ScreenKind.Songs && CustomSongs.IsOnSoloQuickplayLibrary)
                OpenSongs(quickplay: true);
            if (available && requested == ScreenKind.Library && SettingsEntry.IsSettingsScreenOpen)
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
        if (scan?.Completion is { IsCompleted: true } done)
        {
            report = done.GetAwaiter().GetResult();
            scan = null;
            SettingsEntry.SetScanLock(false);
            currentSong = null;
            message = report.Status;
            rowsChanged = true;
            if (report.Completed)
            {
                if (!report.Cancelled)
                    settingsChanged = false;
                refreshPending = true;
                SaveReport(report);
            }
        }
        if (refreshPending && available)
        {
            refreshPending = false;
            try
            {
                CustomSongs.RefreshLibrary();
                if (opened && screen == ScreenKind.Songs)
                    LoadSongRows();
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

    private static bool IsMenuScene() => GlobalVariables.LoadingManager?.IsLoading == false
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

    private static void InitializeGameSongFolder()
    {
        try
        {
            Directory.CreateDirectory(GameSongFolder);
            if (!File.Exists(SettingsPath))
                SaveJson(SettingsPath, new[] { GameSongFolder });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            log?.LogDebug($"Default song folder unavailable: {error.Message}");
        }
    }

    private void Close()
    {
        if (opened && !fromQuickplay)
        {
            var selected = selectedFolder >= 0 && selectedFolder < folders.Count ? folders[selectedFolder] : null;
            savedSettings = new SettingsState(screen, selected, focus, firstVisible);
        }
        opened = false;
        TearDownView();
        fromQuickplay = false;
        activate = false;
        rows.Clear();
    }

    private void OpenSongs(bool quickplay = false)
    {
        if (renderingFailed || opened)
            return;
        fromQuickplay = quickplay;
        songError = null;
        searchText = "";
        LoadSongRows();
        ChangeScreen(ScreenKind.Songs);
        opened = true;
    }

    private void LoadSongRows()
    {
        try
        {
            listedSongs = CustomSongs.GetLocalQuickplaySongs()
                .OrderBy(song => song.Title, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(song => song.Artist, StringComparer.CurrentCultureIgnoreCase).ToArray();
            rowsChanged = true;
        }
        catch (Exception error)
        {
            listedSongs = Array.Empty<LocalSong>();
            songError = "Couldn't open the custom song list. Try scanning your folders again.";
            log?.LogWarning($"Custom song selection: {error.Message}");
        }
    }

    private void PlaySong(string id)
    {
        try
        {
            CustomSongs.PlayLocalQuickplay(id);
            Close();
        }
        catch (Exception error)
        {
            songError = error is InvalidOperationException ? error.Message : "Couldn't start this song.";
            log?.LogWarning($"Custom song launch: {error.Message}");
        }
    }

    private void ChangeScreen(ScreenKind next)
    {
        if (screen != next)
            view?.LeaveTextField();
        screen = next;
        focus = 0;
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

    private static void SaveJson<T>(string path, T data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(data));
            File.Move(temporary, path, overwrite: true);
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
        var executable = Path.Combine(packageRoot, "Scanner", "StageTourSongTool.exe");
        if (!File.Exists(executable))
        {
            message = "The song scanner is missing. Reinstall the complete Custom Songs mod.";
            rowsChanged = true;
            return;
        }
        report = null;
        message = "Looking for song folders…";
        scan = new FolderScan(executable, BepInEx.Paths.GameRootPath, CustomSongs.DataRoot);
        focus = 1;
        firstVisible = 0;
        SettingsEntry.SetScanLock(true);
        rowsChanged = true;
    }

    private void CancelScan()
    {
        if (scan is null)
            return;
        if (scan.Cancel())
            message = "Stopping after the current song…";
        else
            message = "Couldn't cancel the scan. It is still running.";
        rowsChanged = true;
    }

    private void TearDownView()
    {
        if (view is null)
            return;
        if (!fromQuickplay)
        {
            SettingsEntry.SetScanLock(false);
            SettingsEntry.HideLibraryPane(view.Root);
        }
        view.Dispose();
        view = null;
    }

    private void UpdateView()
    {
        if (view is null)
        {
            view = new NativeLibraryView(fromQuickplay, ExecuteVisibleRow, ScrollTo, AddTypedFolder, TextChanged);
            if (fromQuickplay)
                view.Root.SetActive(true);
            else
            {
                SettingsEntry.ShowLibraryPane(view.Root, focusSettingsOnOpen);
                SettingsEntry.SetScanLock(scan is not null);
            }
            rowsChanged = true;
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

    private void TextChanged(string value)
    {
        if (screen == ScreenKind.Browser)
        {
            typedPath = value;
            return;
        }
        if (screen == ScreenKind.Songs)
        {
            searchText = value;
            firstVisible = focus = 0;
            rowsChanged = true;
        }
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
            case ScreenKind.Browser:
                BuildFolderRows();
                break;
            case ScreenKind.Issues:
                var issues = report?.Issues ?? Array.Empty<string>();
                view.SetPage(NativeLibraryView.Page.Issues, "SCAN ISSUES", $"{issues.Length:N0} song files need attention.");
                foreach (var issue in issues)
                    rows.Add(new Row(issue, null));
                break;
            case ScreenKind.Songs:
                BuildSongRows();
                break;
        }

        focus = Math.Clamp(focus, 0, Math.Max(0, rows.Count - 1));
        ScrollTo(firstVisible);
    }

    private void BuildLibraryRows()
    {
        const string description = "Manage the song folders available in Quickplay.";
        view.SetPage(NativeLibraryView.Page.Library, "CUSTOM SONGS", description);
        UpdateLibraryStatus();
        rows.Add(new Row("Add Song Folder", scan is null ? () => OpenBrowser(null) : null));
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
            var detail = string.Equals(path, GameSongFolder, StringComparison.OrdinalIgnoreCase) ? "Game folder → Custom Songs" : path;
            rows.Add(new Row(string.IsNullOrEmpty(name) ? path : name, scan is not null ? null : () =>
            {
                selectedFolder = folderIndex;
                rowsChanged = true;
            }, detail, index == selectedFolder));
        }
        if (report?.Issues?.Length > 0)
            rows.Add(new Row($"View Scan Issues ({report.Issues.Length:N0})", () => ChangeScreen(ScreenKind.Issues)));
    }

    private void UpdateLibraryStatus()
    {
        var status = scan is not null && !scan.CancellationRequested && displayedProgress is not null
            ? displayedProgress.Message : message;
        var detail = currentSong ?? (settingsChanged ? "Scan Songs to apply your folder changes." : "");
        view.SetFeedback(status, detail);
    }

    private void BuildFolderRows()
    {
        var status = browseError ?? (listing is not null ? "Reading folders…" : browseLocation ?? "Drives and shortcuts");
        view.SetPage(NativeLibraryView.Page.Browser, "ADD SONG FOLDER",
            "Choose a folder containing compatible songs.", status, typedPath);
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

    private void BuildSongRows()
    {
        var search = searchText.Trim();
        foreach (var song in listedSongs)
        {
            if (search.Length == 0 || song.Title.Contains(search, StringComparison.CurrentCultureIgnoreCase)
                                   || song.Artist.Contains(search, StringComparison.CurrentCultureIgnoreCase))
                rows.Add(new Row(song.Title, () => PlaySong(song.Id), song.Artist));
        }
        var status = songError ?? (rows.Count == 0
            ? listedSongs.Count == 0 ? "Add a folder and scan it in Settings → Custom Songs." : "No songs match your search."
            : $"{rows.Count:N0} {(rows.Count == 1 ? "song" : "songs")}");
        view.SetPage(NativeLibraryView.Page.Songs, "CUSTOM SONGS", "QUICKPLAY", status, searchText);
    }

    private enum ScreenKind { Library, Browser, Issues, Songs }

    internal sealed record Row(string Label, Action Action, string Detail = null, bool Checked = false);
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

        public ScanReport(string status, bool completed, string[] issues, bool cancelled = false) =>
            (Status, Completed, Issues, Cancelled) = (status, completed, issues, cancelled);
    }

    private sealed class ScanProgress
    {
        internal readonly string Message;
        internal readonly string CurrentSong;

        internal ScanProgress(string message, string currentSong) => (Message, CurrentSong) = (message, currentSong);
    }

    private sealed class FolderScan
    {
        private readonly string sentinel;
        private volatile ScanProgress progress;
        internal Task<ScanReport> Completion { get; }
        internal ScanProgress Progress => progress;
        internal bool CancellationRequested { get; private set; }

        internal FolderScan(string scanner, string game, string directory)
        {
            sentinel = Path.Combine(directory, ".cancel-" + Guid.NewGuid().ToString("N"));
            Completion = Task.Run(() => Run(scanner, game, directory));
        }

        internal bool Cancel()
        {
            if (Completion.IsCompleted || CancellationRequested)
                return true;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(sentinel));
                using (File.Create(sentinel)) { }
                CancellationRequested = true;
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                log?.LogWarning($"Could not cancel song scan: {error.Message}");
                return false;
            }
        }

        private async Task<ScanReport> Run(string scanner, string game, string directory)
        {
            var issues = new List<string>();
            try
            {
                var info = new ProcessStartInfo(scanner)
                {
                    WorkingDirectory = game,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                };
                foreach (var argument in new[] { "scan", "--game", game, "--data", directory, "--progress-json", "--cancel-file", sentinel })
                    info.ArgumentList.Add(argument);
                using var child = Process.Start(info) ?? throw new IOException("Could not start the song scanner.");
                var errors = child.StandardError.ReadToEndAsync();
                ScanReport result = null;
                string line;
                while ((line = await child.StandardOutput.ReadLineAsync().ConfigureAwait(false)) is not null)
                {
                    using var packet = JsonDocument.Parse(line);
                    var value = packet.RootElement;
                    switch (ReadString(value, "event"))
                    {
                        case "start":
                            progress = new ScanProgress($"Checking {ReadCount(value, "total"):N0} song folders…", null);
                            break;
                        case "song":
                            var error = ReadString(value, "error") ?? ReadString(value, "warning");
                            var path = ReadString(value, "path");
                            if (!string.IsNullOrWhiteSpace(error))
                                issues.Add(string.IsNullOrEmpty(path) ? error : $"{path}\n{error}");
                            progress = new ScanProgress(
                                $"Checking songs   {ReadCount(value, "index"):N0} / {ReadCount(value, "total"):N0}",
                                path is null ? null : Path.GetFileName(path));
                            break;
                        case "complete":
                            var cancelled = value.TryGetProperty("cancelled", out var flag) && flag.ValueKind == JsonValueKind.True;
                            var status = $"{(cancelled ? "Scan stopped" : "Scan complete")}. "
                                + $"{ReadCount(value, "imported"):N0} added or updated, {ReadCount(value, "unchanged"):N0} unchanged, "
                                + $"{ReadCount(value, "removed"):N0} removed, {ReadCount(value, "failed"):N0} failed. "
                                + $"{ReadCount(value, "skippedOpenNotes"):N0} open notes skipped.";
                            var partialMixes = ReadCount(value, "foldersWithUnsupportedNumberedStems");
                            if (partialMixes > 0)
                                status += $" {partialMixes:N0} songs have additional audio parts.";
                            result = new ScanReport(status, true, issues.ToArray(), cancelled);
                            break;
                    }
                }
                await child.WaitForExitAsync().ConfigureAwait(false);
                var stderr = (await errors.ConfigureAwait(false)).Trim();
                if (result is not null)
                    return result;
                if (stderr.Length > 0)
                    issues.Add(stderr.Length > 1200 ? stderr[..1200] : stderr);
                return new ScanReport($"The scan did not finish (code {child.ExitCode}).", false, issues.ToArray());
            }
            catch (Exception error)
            {
                log?.LogWarning($"Song folder scan: {error.Message}");
                issues.Add(error.Message);
                return new ScanReport("The scan could not finish. Check Scan Issues and try again.", false, issues.ToArray());
            }
            finally
            {
                try { File.Delete(sentinel); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        private static string ReadString(JsonElement packet, string name) =>
            packet.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        private static int ReadCount(JsonElement packet, string name) =>
            packet.TryGetProperty(name, out var value) && value.TryGetInt32(out var number) ? number : 0;
    }
}
