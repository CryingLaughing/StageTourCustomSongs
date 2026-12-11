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
    private const int IssuesPerPage = 25;
    private const int SongsPerPage = 100;
    private const int RowHeight = 30;
    private const string PathControl = "CustomSongFolderPath";
    private const string SearchControl = "CustomSongSearch";
    private static LibraryMenu current;
    private static string packageRoot;
    private static ManualLogSource log;
    private static int openPending;

    private readonly List<string> folders = new();
    private readonly List<Row> rows = new();
    private ScreenKind screen;
    private bool opened;
    private bool fromQuickplay;
    private bool renderingFailed;
    private bool activate;
    private bool followFocus;
    private int focus;
    private int selectedFolder = -1;
    private int issuePage;
    private int songPage;
    private int directoryRequest;
    private Vector2 scroll;
    private string browseLocation;
    private string typedPath = "";
    private string searchText = "";
    private string songError;
    private string lastSearch;
    private IReadOnlyList<LocalSong> listedSongs = Array.Empty<LocalSong>();
    private LocalSong[] matchingSongs = Array.Empty<LocalSong>();
    private string[] browseEntries = Array.Empty<string>();
    private Task<FolderListing> listing;
    private string browseError;
    private string message = "Add a Clone Hero song folder, then select Scan Songs.";
    private string currentSong;
    private bool settingsChanged;
    private FolderScan scan;
    private ScanReport report;
    private bool refreshPending;
    private GUIStyle body;
    private GUIStyle detail;
    private GUIStyle title;
    private GUIStyle entry;

    public LibraryMenu(IntPtr pointer) : base(pointer) { }

    [HideFromIl2Cpp]
    internal static void Configure(string directory, ManualLogSource logger)
    {
        packageRoot = directory;
        log = logger;
    }

    internal static bool IsOpen => current is not null && current.opened;
    internal static void Open() => openPending = 1;
    internal static void Navigate(int delta)
    {
        var menu = current;
        if (!IsOpen || menu.rows.Count == 0)
            return;
        menu.focus = Math.Clamp(menu.focus + delta, 0, menu.rows.Count - 1);
        menu.followFocus = true;
    }

    internal static void Confirm()
    {
        if (IsOpen)
            current.activate = true;
    }

    internal static void Back()
    {
        if (!IsOpen)
            return;
        if (current.screen == ScreenKind.Library || current.fromQuickplay)
            current.Close();
        else
            current.ChangeScreen(ScreenKind.Library);
    }

    private void Awake()
    {
        current = this;
        log?.LogInfo("Custom Songs menu initialized.");
    }

    private void OnDestroy()
    {
        scan?.Cancel();
        if (ReferenceEquals(current, this))
            current = null;
    }

    private void OnApplicationQuit() => scan?.Cancel();

    private void Update()
    {
        if (current is null)
            current = this;
        var available = IsMenuScene();
        if (!available && opened)
            Close();
        if (openPending != 0)
        {
            openPending = 0;
            if (available)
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
            }
        }
        if (scan?.Completion is { IsCompleted: true } done)
        {
            report = done.GetAwaiter().GetResult();
            scan = null;
            currentSong = null;
            message = report.Status;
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
        if (!available)
            return;
        var keys = Keyboard.current;
        if (keys?.f8Key.wasPressedThisFrame == true)
        {
            if (opened)
                Close();
            else if (CustomSongs.IsOnSoloQuickplayLibrary)
                OpenSongs(quickplay: true);
            else
                Show();
            return;
        }
        if (!opened || SettingsEntry.HandlesCurrentPageInput)
            return;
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
        selectedFolder = -1;
        ChangeScreen(ScreenKind.Library);
        opened = true;
    }

    private void Close()
    {
        opened = false;
        fromQuickplay = false;
        activate = false;
        rows.Clear();
    }

    private void OpenSongs(bool quickplay = false)
    {
        if (renderingFailed)
            return;
        fromQuickplay = quickplay;
        songError = null;
        searchText = "";
        songPage = 0;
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
            lastSearch = null;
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
        screen = next;
        focus = 0;
        scroll = Vector2.zero;
        activate = false;
    }

    private void OpenBrowser(string path)
    {
        ChangeScreen(ScreenKind.Browser);
        Browse(path);
    }

    private void Browse(string requested)
    {
        browseLocation = requested;
        browseEntries = Array.Empty<string>();
        browseError = null;
        focus = 0;
        scroll = Vector2.zero;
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
            return;
        }
        report = null;
        message = "Looking for song folders…";
        scan = new FolderScan(executable, BepInEx.Paths.GameRootPath, CustomSongs.DataRoot);
    }

    private void CancelScan()
    {
        if (scan is null)
            return;
        if (scan.Cancel())
            message = "Stopping after the current song…";
        else
            message = "Couldn't cancel the scan. It is still running.";
    }

    private void OnGUI()
    {
        if (renderingFailed || (!opened && !CustomSongs.IsOnSoloQuickplayLibrary))
            return;
        var previousMatrix = GUI.matrix;
        var previousColor = GUI.color;
        var previousDepth = GUI.depth;
        var scale = Math.Clamp(Screen.height / 900f, 1f, 1.6f);
        GUI.matrix = Matrix4x4.Scale(new Vector3(scale, scale, 1));
        GUI.depth = -100;
        try
        {
            if (opened)
                DrawMenu(Screen.width / scale, Screen.height / scale);
            else if (GUI.Button(new Rect(18, 18, 170, 30), "Custom Songs   F8"))
                OpenSongs(quickplay: true);
        }
        catch (Exception error)
        {
            renderingFailed = true;
            Close();
            log?.LogError($"Custom Songs could not render its menu: {error}");
        }
        finally
        {
            GUI.matrix = previousMatrix;
            GUI.color = previousColor;
            GUI.depth = previousDepth;
        }
    }

    private void DrawMenu(float screenWidth, float screenHeight)
    {
        if (body is null)
        {
            body = new GUIStyle(GUI.skin.label) { fontSize = 16, wordWrap = true };
            detail = new GUIStyle(GUI.skin.label) { fontSize = 13, wordWrap = true };
            title = new GUIStyle(GUI.skin.label) { fontSize = 25, fontStyle = FontStyle.Bold };
            entry = new GUIStyle(GUI.skin.button) { fontSize = 14, alignment = TextAnchor.MiddleLeft };
        }
        var width = Math.Min(830, screenWidth - 24);
        var height = Math.Min(630, screenHeight - 24);
        if (width < 270 || height < 230)
            return;
        var panel = new Rect((screenWidth - width) / 2f, (screenHeight - height) / 2f, width, height);
        var previous = GUI.color;
        GUI.color = new Color(0.02f, 0.025f, 0.04f, 0.85f);
        GUI.DrawTexture(new Rect(0, 0, screenWidth, screenHeight), Texture2D.whiteTexture);
        GUI.color = new Color(0.09f, 0.11f, 0.16f, 1);
        GUI.DrawTexture(panel, Texture2D.whiteTexture);
        GUI.color = previous;

        float left = panel.x + 18, innerWidth = width - 36, top = panel.y + 10;
        GUI.Label(new Rect(left, top, innerWidth, 36), screen switch
        {
            ScreenKind.Browser => "Add Song Folder",
            ScreenKind.Issues => "Scan Issues",
            ScreenKind.Songs => "Custom Songs · Quickplay",
            _ => "Custom Songs",
        }, title);
        if (GUI.Button(new Rect(panel.xMax - 92, top + 5, 74, 26), screen == ScreenKind.Library ? "Close" : "Back"))
        {
            Back();
            return;
        }
        var listTop = top + 117;
        rows.Clear();
        switch (screen)
        {
            case ScreenKind.Browser:
                DrawBrowser(left, top, innerWidth, ref listTop);
                break;
            case ScreenKind.Issues:
                DrawIssues(left, top, innerWidth, ref listTop);
                break;
            case ScreenKind.Songs:
                DrawSongs(left, top, innerWidth, ref listTop);
                break;
            default:
                DrawLibrary(left, top, innerWidth);
                break;
        }
        var viewport = new Rect(left, listTop, innerWidth, Math.Max(30, panel.yMax - 34 - listTop));
        DrawRows(viewport);
        GUI.Label(new Rect(left, panel.yMax - 29, innerWidth, 22),
            "Up / Down to move  •  Confirm to select  •  Back to return", detail);
    }

    private void DrawLibrary(float left, float top, float width)
    {
        var update = scan?.Progress;
        if (update is not null)
            currentSong = update.CurrentSong;
        var status = scan is not null && !scan.CancellationRequested && update is not null
            ? update.Message : message;
        GUI.Label(new Rect(left, top + 39, width, 46), status, body);
        var detailText = currentSong ?? (settingsChanged
            ? "Folder changes are applied the next time you scan."
            : "Play compatible five-fret guitar songs in solo Quickplay.");
        GUI.Label(new Rect(left, top + 86, width, 30), detailText, detail);
        if (scan is not null)
            rows.Add(new Row(scan.CancellationRequested ? "Stopping scan…" : "Cancel Scan",
                scan.CancellationRequested ? null : CancelScan));
        else
        {
            rows.Add(new Row("Play Custom Songs", () => OpenSongs()));
            rows.Add(new Row("Add Folder", () => OpenBrowser(null)));
            rows.Add(new Row("Scan Songs", StartScan));
            if (selectedFolder >= 0)
                rows.Add(new Row("Remove Selected Folder", RemoveFolder));
        }
        if (report?.Issues?.Length > 0)
            rows.Add(new Row($"View Scan Issues ({report.Issues.Length:N0})", () =>
            {
                issuePage = 0;
                ChangeScreen(ScreenKind.Issues);
            }));
        for (var index = 0; index < folders.Count; index++)
        {
            var folderIndex = index;
            rows.Add(new Row((index == selectedFolder ? "Selected  " : "") + folders[index], () => selectedFolder = folderIndex));
        }
    }

    private void DrawBrowser(float left, float top, float width, ref float listTop)
    {
        GUI.Label(new Rect(left, top + 41, width, 29), browseLocation ?? "Choose a drive or enter a folder path.", body);
        GUI.SetNextControlName(PathControl);
        typedPath = GUI.TextField(new Rect(left, top + 71, width - 85, 27), typedPath);
        if (typedPath.Length > 4096)
            typedPath = typedPath[..4096];
        if (GUI.Button(new Rect(left + width - 80, top + 71, 80, 27), "Add Path") && !string.IsNullOrWhiteSpace(typedPath))
        {
            AddFolder(typedPath);
            return;
        }
        GUI.Label(new Rect(left, top + 100, width, 38),
            browseError ?? (listing is not null ? "Reading folders…" : ""), detail);
        listTop = top + 139;
        if (browseLocation is not null)
        {
            rows.Add(new Row("Add This Folder", () => AddFolder(browseLocation)));
            rows.Add(new Row("Parent Folder", () => Browse(Directory.GetParent(browseLocation)?.FullName)));
        }
        else
        {
            var example = Path.Combine(packageRoot, "Examples", "First Light");
            if (Directory.Exists(example))
                rows.Add(new Row("Add Example Song Folder", () => AddFolder(example)));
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

    private void DrawIssues(float left, float top, float width, ref float listTop)
    {
        var issues = report?.Issues ?? Array.Empty<string>();
        var first = issuePage * IssuesPerPage;
        var end = Math.Min(first + IssuesPerPage, issues.Length);
        GUI.Label(new Rect(left, top + 41, width, 36),
            $"Showing {first + 1:N0}–{end:N0} of {issues.Length:N0} issues.", detail);
        listTop = top + 80;
        if (first > 0)
            rows.Add(new Row("Previous Page", () => ShowIssuePage(issuePage - 1)));
        if (end < issues.Length)
            rows.Add(new Row("Next Page", () => ShowIssuePage(issuePage + 1)));
        for (var index = first; index < end; index++)
        {
            var issue = issues[index];
            var rowHeight = (int)Math.Ceiling(detail.CalcHeight(new GUIContent(issue), width - 22)) + 8;
            rows.Add(new Row(issue, null, Math.Max(RowHeight, rowHeight)));
        }
    }

    private void ShowIssuePage(int page)
    {
        issuePage = page;
        focus = 0;
        scroll = Vector2.zero;
    }

    private void DrawSongs(float left, float top, float width, ref float listTop)
    {
        GUI.Label(new Rect(left, top + 45, 56, 27), "Search", body);
        GUI.SetNextControlName(SearchControl);
        searchText = GUI.TextField(new Rect(left + 61, top + 43, width - 61, 28), searchText);
        if (searchText.Length > 200)
            searchText = searchText[..200];
        if (!string.Equals(lastSearch, searchText, StringComparison.Ordinal))
        {
            lastSearch = searchText;
            var search = searchText.Trim();
            matchingSongs = listedSongs.Where(song => search.Length == 0 ||
                song.Title.Contains(search, StringComparison.CurrentCultureIgnoreCase) ||
                song.Artist.Contains(search, StringComparison.CurrentCultureIgnoreCase)).ToArray();
            songPage = 0;
            focus = 0;
            scroll = Vector2.zero;
        }

        var first = songPage * SongsPerPage;
        var end = Math.Min(first + SongsPerPage, matchingSongs.Length);
        var summary = songError ?? (matchingSongs.Length == 0
            ? listedSongs.Count == 0 ? "No custom songs yet. Add a folder and scan it in Custom Songs settings."
                : "No songs match this search."
            : $"{first + 1:N0}–{end:N0} of {matchingSongs.Length:N0} songs");
        GUI.Label(new Rect(left, top + 80, width, 42), summary, detail);
        listTop = top + 120;
        if (first > 0)
            rows.Add(new Row("Previous Page", () => ShowSongPage(songPage - 1)));
        if (end < matchingSongs.Length)
            rows.Add(new Row("Next Page", () => ShowSongPage(songPage + 1)));
        for (var index = first; index < end; index++)
        {
            var song = matchingSongs[index];
            rows.Add(new Row($"{song.Title}   /   {song.Artist}", () => PlaySong(song.Id)));
        }
    }

    private void ShowSongPage(int page)
    {
        songPage = page;
        focus = 0;
        scroll = Vector2.zero;
    }

    private void DrawRows(Rect view)
    {
        if (rows.Count == 0)
            return;
        focus = Math.Clamp(focus, 0, rows.Count - 1);
        var itemHeight = rows.Sum(row => row.Height);
        var maximum = Math.Max(0, itemHeight - view.height);
        var rowWidth = view.width;
        if (followFocus)
        {
            var target = rows.Take(focus).Sum(row => row.Height);
            var margin = Math.Min(8, view.height / 4);
            if (target < scroll.y)
                scroll.y = Math.Max(0, target - margin);
            else if (target + rows[focus].Height > scroll.y + view.height)
                scroll.y = target + rows[focus].Height - view.height + margin;
            followFocus = false;
        }
        if (maximum > 0)
        {
            rowWidth -= 36;
            var rail = view.xMax - 30;
            var step = Math.Max(RowHeight, view.height * 0.72f);
            if (GUI.Button(new Rect(rail, view.y, 30, 27), "▲"))
                scroll.y -= step;
            if (GUI.Button(new Rect(rail, view.yMax - 27, 30, 27), "▼"))
                scroll.y += step;
            var input = Event.current;
            if (input is not null && input.type == EventType.ScrollWheel && view.Contains(input.mousePosition))
            {
                scroll.y += input.delta.y * RowHeight;
                input.Use();
            }
            var track = Math.Max(0, view.height - 60);
            if (track > 0)
            {
                var thumb = Math.Max(12, track * (view.height / itemHeight));
                var offset = Math.Clamp(scroll.y / maximum, 0, 1) * Math.Max(0, track - thumb);
                GUI.Box(new Rect(rail + 10, view.y + 30 + offset, 10, thumb), "");
            }
        }
        scroll.y = Math.Clamp(scroll.y, 0, maximum);
        Action run = null;
        var y = 0;
        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            var rect = new Rect(view.x, view.y + y - scroll.y, rowWidth, row.Height - 3);
            y += row.Height;
            if (rect.y < view.y || rect.y >= view.yMax)
                continue;
            if (rect.yMax > view.yMax)
            {
                if (row.Action is not null)
                    continue;
                rect.height = view.yMax - rect.y;
            }
            if (row.Action is null)
            {
                GUI.Label(rect, row.Label, detail);
            }
            else if (GUI.Button(rect, GUIContent.Temp((index == focus ? "  ▶  " : "        ") + row.Label), entry))
            {
                focus = index;
                run = row.Action;
            }
        }
        var focusedField = GUI.GetNameOfFocusedControl();
        if (activate && focusedField != PathControl && focusedField != SearchControl)
            run ??= rows[focus].Action;
        activate = false;
        run?.Invoke();
    }

    private enum ScreenKind { Library, Browser, Issues, Songs }
    private sealed class Row
    {
        internal readonly string Label;
        internal readonly Action Action;
        internal readonly int Height;

        internal Row(string label, Action action, int height = RowHeight) =>
            (Label, Action, Height) = (label, action, height);
    }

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
