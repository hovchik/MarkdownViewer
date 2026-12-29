using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.VisualBasic.FileIO;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;
using MarkdownViewer;
using MarkdownViewer.Services;

namespace MarkdownViewer.Desktop;

public partial class MainWindow : Window
{
    /// <summary>Custom command for "Open Folder…", since WPF has no built-in ApplicationCommand for it.</summary>
    public static readonly RoutedCommand OpenFolderCommand = new("OpenFolder", typeof(MainWindow));

    private readonly string? _filePath;
    private WebApplication? _app;
    private string? _currentRootPath;

    /// <summary>Address of the in-process backend. The WebView may not navigate anywhere else.</summary>
    private Uri? _baseAddress;

    /// <summary>Whether the page has unsaved edits; the page reports every change of this.</summary>
    private bool _dirty;

    /// <summary>Completed when the page reports that it has dropped its edits and their recovery copies.</summary>
    private TaskCompletionSource _discarded = new();

    private bool _closeWithoutAsking;

    private readonly SemaphoreSlim _openLock = new(1, 1);

    public MainWindow(string? filePath)
    {
        InitializeComponent();
        _filePath = filePath;
        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
        Closed += MainWindow_Closed;
        // The page refreshes on focus, which WebView2 may not report when the window is activated.
        Activated += (_, _) => _ = DispatchToPageAsync("new Event('focus')");
        // Windows is shutting down: don't hold it up, the recovery copies bring unsaved text back.
        Application.Current.SessionEnding += (_, _) => _closeWithoutAsking = true;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        await OpenAsync(_filePath);
    }

    /// <summary>
    /// Resolves the given file path to a workspace (the current one if the file is in it, otherwise
    /// its containing folder) and opens it.
    /// Used for the initial launch and whenever the user opens a different file via the
    /// Open dialog, Recent Files, or drag-and-drop.
    /// </summary>
    private Task OpenAsync(string? filePath) => OpenWorkspaceAsync(() => ResolveWorkspace(filePath));

    /// <summary>Opens a folder directly as the workspace root, with no specific file selected.</summary>
    private Task OpenFolderAsync(string folderPath) => OpenWorkspaceAsync(() => (folderPath, null));

    /// <summary>
    /// Points the WebView at a workspace, (re)starting the in-process backend if the root folder
    /// changes, and optionally deep-links straight to a file in it.
    /// </summary>
    private async Task OpenWorkspaceAsync(Func<(string RootPath, string? OpenRelativePath)> resolve)
    {
        // One at a time: two quick drops would otherwise both replace _app and leak a server.
        await _openLock.WaitAsync();
        try
        {
            var (rootPath, openRelativePath) = resolve();
            var sameRoot = string.Equals(rootPath, _currentRootPath, StringComparison.OrdinalIgnoreCase);
            WebApplication? previous = null;

            if (!sameRoot)
            {
                var agreed = _dirty;
                if (!ConfirmDiscard()) return;

                WebView.Visibility = Visibility.Collapsed;
                LoadingPanel.Visibility = Visibility.Visible;

                // Bind to an OS-assigned free port on loopback only -- this window is the only client.
                // Off the UI thread, so it runs alongside the WebView2 startup below.
                var starting = Task.Run(async () =>
                {
                    var app = AppHost.Build(
                        args: ["--AllowedHosts=127.0.0.1"],
                        rootPathOverride: rootPath,
                        urls: "http://127.0.0.1:0",
                        contentRootPath: AppContext.BaseDirectory);
                    await app.StartAsync();
                    return app;
                });

                if (WebView.CoreWebView2 is null) await InitializeWebViewAsync();
                var app = await starting;

                // Only now, so a server that can't start costs no edits.
                if (_dirty)
                {
                    // Edits can still be reported after the question above was skipped.
                    if (!agreed && !ConfirmDiscard())
                    {
                        _ = StopAsync(app);
                        ShowPage();
                        return;
                    }
                    await DiscardAsync();
                }

                previous = _app;
                _app = app;
                _baseAddress = new Uri(_app.Urls.First());
                _currentRootPath = rootPath;
            }

            // For a file in the current workspace only the #hash changes, so the page isn't reloaded.
            if (!sameRoot || openRelativePath is not null)
            {
                var hash = openRelativePath is null ? "" : $"#open={Uri.EscapeDataString(openRelativePath)}";
                WebView.CoreWebView2!.Navigate(new Uri(_baseAddress!, hash).AbsoluteUri);
            }
            if (previous is not null) _ = StopAsync(previous);

            if (openRelativePath is not null && WorkspaceService.IsMarkdownFile(openRelativePath))
                RecentFilesStore.Add(Path.GetFullPath(openRelativePath, rootPath));

            ShowPage();
        }
        catch (WebView2RuntimeNotFoundException)
        {
            ShowError(
                "The WebView2 Runtime isn't installed.\n\n" +
                "Markdown Viewer needs it to display content. Install it from " +
                "https://developer.microsoft.com/microsoft-edge/webview2/ (the \"Evergreen Bootstrapper\") " +
                "and reopen this app.");
        }
        catch (Exception ex)
        {
            ShowError($"Markdown Viewer couldn't open this:\n\n{ex.Message}");
        }
        finally
        {
            _openLock.Release();
        }
    }

    private void ShowPage()
    {
        WebView.Visibility = Visibility.Visible;
        LoadingPanel.Visibility = Visibility.Collapsed;
    }

    private async Task InitializeWebViewAsync()
    {
        // Keep the WebView2 user data folder somewhere writable regardless of where the
        // exe is installed (e.g. Program Files, which is read-only for normal users).
        var userDataFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MarkdownViewer", "WebView2");
        Directory.CreateDirectory(userDataFolder);

        await WebView.EnsureCoreWebView2Async(await CoreWebView2Environment.CreateAsync(userDataFolder: userDataFolder));
        WebView.CoreWebView2.WebMessageReceived += WebView_WebMessageReceived;
        WebView.CoreWebView2.DocumentTitleChanged += (_, _) => Title = WebView.CoreWebView2.DocumentTitle;

        // WebView2 hosts its own native child HWND with its own OLE drop-target registration, so
        // files dropped on it never reach WPF's Window.Drop. Depending on the drop source it
        // reacts by navigating to the file:// URL or by requesting a popup window for it; both
        // are intercepted and rerouted through the same path as File > Open.
        WebView.CoreWebView2.NavigationStarting += CoreWebView2_NavigationStarting;
        WebView.CoreWebView2.NewWindowRequested += CoreWebView2_NewWindowRequested;
    }

    /// <summary>Asks before throwing away unsaved edits. Returns false if the user wants to keep them.</summary>
    private bool ConfirmDiscard() =>
        !_dirty || MessageBox.Show(this, "You have unsaved changes. Discard them?", "Markdown Viewer",
            MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK;

    /// <summary>Lets the page drop its edits and delete their recovery copies, for which it needs its server.</summary>
    private async Task DiscardAsync()
    {
        _discarded = new TaskCompletionSource();
        try
        {
            await DispatchAndWaitAsync().WaitAsync(TimeSpan.FromSeconds(3));
        }
        catch { /* the page hangs or has crashed; the user has agreed to discard, so go on */ }
        _dirty = false;

        async Task DispatchAndWaitAsync()
        {
            await DispatchToPageAsync("new Event('discard-changes')");
            await _discarded.Task;
        }
    }

    /// <summary>Raises an event, given as a JavaScript expression, on the page's window object.</summary>
    private async Task DispatchToPageAsync(string eventExpression)
    {
        if (WebView.CoreWebView2 is { } page)
            await page.ExecuteScriptAsync($"window.dispatchEvent({eventExpression})");
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_closeWithoutAsking || !_dirty) return;

        // Closing can't wait for the page, so stay open and close again when it is done.
        e.Cancel = true;
        Dispatcher.BeginInvoke(ConfirmCloseAsync);
    }

    private async Task ConfirmCloseAsync()
    {
        await _openLock.WaitAsync();
        try
        {
            if (!ConfirmDiscard()) return;
            if (_dirty) await DiscardAsync();
            _closeWithoutAsking = true;
        }
        finally
        {
            _openLock.Release();
        }
        Close();
    }

    private static async Task StopAsync(WebApplication app)
    {
        try
        {
            await app.StopAsync(TimeSpan.FromSeconds(2));
            await app.DisposeAsync();
        }
        catch { /* best-effort shutdown */ }
    }

    private void OpenCommand_Executed(object sender, ExecutedRoutedEventArgs e) => ShowOpenFileDialog();

    private void OpenFolderCommand_Executed(object sender, ExecutedRoutedEventArgs e) => ShowOpenFolderDialog();

    /// <summary>
    /// Keeps the WebView on our own pages: dropped markdown files open through the normal path,
    /// web links open in the default browser, everything else is blocked.
    /// </summary>
    private void CoreWebView2_NavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri)
            || IsOwnAddress(uri))
            return;

        e.Cancel = true;
        OpenExternal(uri);
    }

    private bool IsOwnAddress(Uri uri) =>
        uri.GetLeftPart(UriPartial.Authority) == _baseAddress?.GetLeftPart(UriPartial.Authority);

    private void CoreWebView2_NewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri)) OpenExternal(uri);
    }

    private void OpenExternal(Uri uri)
    {
        if (uri.IsFile)
        {
            // Deferred: showing a dialog inside a WebView2 event handler can deadlock it.
            if (IsExistingMarkdownFile(uri.LocalPath))
                Dispatcher.BeginInvoke(() => OpenAsync(uri.LocalPath));
        }
        else if (uri.Scheme is "http" or "https" or "mailto") // other schemes could launch arbitrary programs
        {
            try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true })?.Dispose(); }
            catch (System.ComponentModel.Win32Exception) { /* no program registered for it */ }
        }
    }

    private void RecentFileMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string path })
            _ = OpenAsync(path);
    }

    private bool _webViewVisibleBeforeMenu;

    /// <summary>
    /// WebView2 renders in its own child HWND, which sits in a different "airspace" than WPF's
    /// own rendering surface. That breaks hit-testing/visuals for WPF popups (menu flyouts,
    /// submenus, tooltips) drawn on top of it -- clicks pass straight through to the page below.
    /// Hiding the WebView for the duration the menu is open is the standard workaround.
    /// </summary>
    private void FileMenu_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        // SubmenuOpened/Closed bubble up from nested submenus (e.g. Recent Files) too; only react
        // to the top-level File menu itself opening/closing.
        if (!ReferenceEquals(e.OriginalSource, sender)) return;

        _webViewVisibleBeforeMenu = WebView.Visibility == Visibility.Visible;
        WebView.Visibility = Visibility.Hidden;
    }

    private void FileMenu_SubmenuClosed(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, sender)) return;

        if (_webViewVisibleBeforeMenu)
            WebView.Visibility = Visibility.Visible;
    }

    private void RecentFilesMenu_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem menu) return;

        menu.Items.Clear();
        var recent = RecentFilesStore.Load();
        if (recent.Count == 0)
        {
            menu.Items.Add(new MenuItem { Header = "No recent files", IsEnabled = false });
            return;
        }

        foreach (var path in recent)
        {
            // A single "_" would be swallowed as the marker for a keyboard access key.
            var item = new MenuItem { Header = path.Replace("_", "__"), Tag = path };
            item.Click += RecentFileMenuItem_Click;
            menu.Items.Add(item);
        }
    }

    private void Exit_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>
    /// Handles messages posted from the web frontend (window.chrome.webview.postMessage), e.g.
    /// the in-page "Open" button, since the frontend itself has no filesystem access.
    /// </summary>
    private void WebView_WebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            // A late message from the previous workspace's page must not act on the current one.
            if (!IsOwnAddress(new Uri(e.Source))) return;

            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            switch (doc.RootElement.GetProperty("type").GetString())
            {
                case "open-file":
                    // Deferred: showing a dialog inside a WebView2 event handler can deadlock it.
                    Dispatcher.BeginInvoke(ShowOpenFileDialog);
                    break;
                case "dirty":
                    _dirty = doc.RootElement.GetProperty("value").GetBoolean();
                    break;
                case "discarded":
                    _discarded.TrySetResult();
                    break;
                case "delete":
                    // The page waits for an answer to every delete, so a missing path is refused there too.
                    var path = doc.RootElement.TryGetProperty("path", out var value) && value.ValueKind == JsonValueKind.String
                        ? value.GetString()
                        : null;
                    Dispatcher.BeginInvoke(() => DeleteAsync(path));
                    break;
                case "open-dropped":
                    // The page can't see real paths, and is not trusted to name one.
                    var dropped = e.AdditionalObjects.OfType<CoreWebView2File>().Select(f => f.Path).FirstOrDefault(IsExistingMarkdownFile);
                    if (dropped is not null) Dispatcher.BeginInvoke(() => OpenAsync(dropped));
                    break;
            }
        }
        catch { /* ignore malformed messages */ }
    }

    /// <summary>Moves a file of the workspace to the Recycle Bin and always tells the page how that went.</summary>
    private async Task DeleteAsync(string? path)
    {
        var deleted = false;
        string? error = null;
        try
        {
            var workspace = _app!.Services.GetRequiredService<WorkspaceService>();
            var fullPath = workspace.ResolveSafePath(path);
            error = !WorkspaceService.IsMarkdownFile(fullPath) ? "Only .md, .markdown, or .mdx files can be deleted."
                : !File.Exists(fullPath) ? "File not found."
                : WhyNoRecycleBin(workspace.RootPath);
            if (error is null)
            {
                // AllDialogs, so Windows asks before it deletes a file for good that doesn't fit in the Recycle Bin.
                FileSystem.DeleteFile(fullPath, UIOption.AllDialogs, RecycleOption.SendToRecycleBin, UICancelOption.ThrowException);
                deleted = !File.Exists(fullPath);
            }
        }
        catch (OperationCanceledException) { /* the user chose to keep the file */ }
        catch (Exception ex) { error = ex.Message; }

        var detail = JsonSerializer.Serialize(new { path, deleted, error });
        await DispatchToPageAsync($"new CustomEvent('delete-result', {{ detail: {detail} }})");
    }

    /// <summary>Returns why files in the folder might be deleted for good, or null on a fixed local drive.</summary>
    private static string? WhyNoRecycleBin(string folder)
    {
        // A link can lead to a network drive. Below the workspace root, ResolveSafePath refuses links.
        for (var d = new DirectoryInfo(folder); d is not null; d = d.Parent)
        {
            if (d.LinkTarget is not null)
                return "This workspace is opened through a link, so it may have no Recycle Bin. Delete the file in File Explorer.";
        }

        try
        {
            if (new DriveInfo(Path.GetPathRoot(folder)!).DriveType == DriveType.Fixed) return null;
        }
        catch (ArgumentException) { /* a network path has no drive letter */ }
        return "This drive may have no Recycle Bin. Delete the file in File Explorer.";
    }

    private void ShowOpenFileDialog()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Open Markdown File",
            Filter = "Markdown files (*.md;*.markdown;*.mdx)|*.md;*.markdown;*.mdx|All files (*.*)|*.*",
            CheckFileExists = true,
            InitialDirectory = _currentRootPath is not null && Directory.Exists(_currentRootPath)
                ? _currentRootPath
                : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
        };

        if (dialog.ShowDialog(this) == true)
        {
            _ = OpenAsync(dialog.FileName);
        }
    }

    private void ShowOpenFolderDialog()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Open Workspace Folder",
            InitialDirectory = _currentRootPath is not null && Directory.Exists(_currentRootPath)
                ? _currentRootPath
                : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
        };

        if (dialog.ShowDialog(this) == true)
        {
            _ = OpenFolderAsync(dialog.FolderName);
        }
    }

    private void Window_PreviewDragOver(object sender, DragEventArgs e)
    {
        e.Effects = TryGetDroppedMarkdownFile(e, out _) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (TryGetDroppedMarkdownFile(e, out var path))
        {
            _ = OpenAsync(path);
        }
        e.Handled = true;
    }

    private static bool TryGetDroppedMarkdownFile(DragEventArgs e, out string? path)
    {
        path = null;
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
            return false;

        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0)
            return false;

        var candidate = files.FirstOrDefault(IsExistingMarkdownFile);
        if (candidate is null)
            return false;

        path = candidate;
        return true;
    }

    private static bool IsExistingMarkdownFile(string path) => File.Exists(path) && WorkspaceService.IsMarkdownFile(path);

    private void ShowError(string message)
    {
        // Once a workspace is open, keep showing it and report the problem in a dialog instead.
        if (_app is not null)
        {
            ShowPage();
            MessageBox.Show(this, message, "Markdown Viewer", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        LoadingText.Text = message;
        LoadingText.Foreground = System.Windows.Media.Brushes.IndianRed;
    }

    /// <summary>
    /// Decides the workspace root and, if a specific file was opened, its path relative to
    /// that root (so the frontend can deep-link straight to it via #open=...).
    /// </summary>
    private (string RootPath, string? OpenRelativePath) ResolveWorkspace(string? filePath)
    {
        if (!string.IsNullOrWhiteSpace(filePath) && File.Exists(filePath))
        {
            var fullPath = Path.GetFullPath(filePath);
            if (ToWorkspacePath(fullPath) is { } relativePath) return (_currentRootPath!, relativePath);

            var folder = Path.GetDirectoryName(fullPath)!;
            return (folder, Path.GetFileName(fullPath));
        }

        if (!string.IsNullOrWhiteSpace(filePath) && Directory.Exists(filePath))
            return (Path.GetFullPath(filePath), null);

        // No file was passed in (e.g. launched from a shortcut/Start menu) -- fall back to a
        // per-user notes folder so the app is still immediately useful.
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var notesFolder = Path.Combine(documents, "Markdown Viewer Notes");
        Directory.CreateDirectory(notesFolder);

        if (!Directory.EnumerateFileSystemEntries(notesFolder).Any())
        {
            File.WriteAllText(Path.Combine(notesFolder, "Welcome.md"),
                "# Welcome to Markdown Viewer\n\n" +
                "This folder (`Documents\\Markdown Viewer Notes`) is where this app looks for " +
                "files when it isn't opened directly on one.\n\n" +
                "Right-click any `.md` file in Windows Explorer and choose **Open with → " +
                "Markdown Viewer** to open it here instead — its folder becomes the workspace, " +
                "so you'll see its sibling files in the sidebar too.\n");
        }

        return (notesFolder, null);
    }

    /// <summary>The path relative to the open workspace, or null if the file is not in it.</summary>
    private string? ToWorkspacePath(string fullPath)
    {
        if (_app is null) return null;

        var workspace = _app.Services.GetRequiredService<WorkspaceService>();
        var relativePath = workspace.ToRelative(fullPath);
        try
        {
            // Compared because ResolveSafePath reads "\\server\share\a.md" as a path below the root.
            return string.Equals(workspace.ResolveSafePath(relativePath), fullPath, StringComparison.OrdinalIgnoreCase)
                ? relativePath
                : null;
        }
        catch (InvalidWorkspacePathException) { return null; }
    }

    private async void MainWindow_Closed(object? sender, EventArgs e)
    {
        if (_app is not null) await StopAsync(_app);
    }
}
