using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Hosting;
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

    private readonly SemaphoreSlim _openLock = new(1, 1);

    public MainWindow(string? filePath)
    {
        InitializeComponent();
        _filePath = filePath;
        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
        Closed += MainWindow_Closed;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        await OpenAsync(_filePath);
    }

    /// <summary>
    /// Resolves the given file path to a workspace (its containing folder) and opens it.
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
            if (!await ConfirmDiscardAsync()) return;

            var (rootPath, openRelativePath) = resolve();
            var sameRoot = string.Equals(rootPath, _currentRootPath, StringComparison.OrdinalIgnoreCase);

            if (!sameRoot)
            {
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

                var previous = _app;
                _app = await starting;
                _baseAddress = new Uri(_app.Urls.First());
                _currentRootPath = rootPath;
                if (previous is not null) _ = StopAsync(previous);
            }

            // For a file in the current workspace only the #hash changes, so the page isn't reloaded.
            if (!sameRoot || openRelativePath is not null)
            {
                var hash = openRelativePath is null ? "" : $"#open={Uri.EscapeDataString(openRelativePath)}";
                WebView.CoreWebView2!.Navigate(new Uri(_baseAddress!, hash).AbsoluteUri);
            }

            if (openRelativePath is not null && WorkspaceService.IsMarkdownFile(openRelativePath))
                RecentFilesStore.Add(Path.Combine(rootPath, openRelativePath));

            WebView.Visibility = Visibility.Visible;
            LoadingPanel.Visibility = Visibility.Collapsed;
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

    private async Task<bool> ConfirmDiscardAsync()
    {
        if (!ConfirmDiscard()) return false;
        if (_dirty)
        {
            await WebView.CoreWebView2.ExecuteScriptAsync("window.dispatchEvent(new Event('discard-changes'))");
            _dirty = false;
        }
        return true;
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e) =>
        e.Cancel = !ConfirmDiscard();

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
            || uri.GetLeftPart(UriPartial.Authority) == _baseAddress?.GetLeftPart(UriPartial.Authority))
            return;

        e.Cancel = true;
        OpenExternal(uri);
    }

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
            if (File.Exists(uri.LocalPath) && WorkspaceService.IsMarkdownFile(uri.LocalPath))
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
            }
        }
        catch { /* ignore malformed messages */ }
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

        var candidate = files.FirstOrDefault(f => File.Exists(f) && WorkspaceService.IsMarkdownFile(f));
        if (candidate is null)
            return false;

        path = candidate;
        return true;
    }

    private void ShowError(string message)
    {
        // Once a workspace is open, keep showing it and report the problem in a dialog instead.
        if (_app is not null)
        {
            WebView.Visibility = Visibility.Visible;
            LoadingPanel.Visibility = Visibility.Collapsed;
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
    private static (string RootPath, string? OpenRelativePath) ResolveWorkspace(string? filePath)
    {
        if (!string.IsNullOrWhiteSpace(filePath) && File.Exists(filePath))
        {
            var fullPath = Path.GetFullPath(filePath);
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

    private async void MainWindow_Closed(object? sender, EventArgs e)
    {
        if (_app is not null) await StopAsync(_app);
    }
}
