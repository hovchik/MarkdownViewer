# Markdown Viewer — Windows Desktop App

A native Windows shell around the same Markdown Viewer web app: a WPF window with an embedded
[WebView2](https://developer.microsoft.com/microsoft-edge/webview2/) control, hosting the
ASP.NET Core backend (`AppHost.Build(...)` from the `MarkdownViewer` project) in-process on a
random localhost port. There's no separate server to start — running the .exe starts everything.

## Requirements (on the machine that *builds* it)

- **Windows**, with the **.NET desktop development** workload for the .NET 10 SDK (WPF isn't
  available on Linux/macOS, so this project can only be built and run on Windows — the rest of
  the solution, `MarkdownViewer`, is cross-platform).
- The [WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/) — this comes
  preinstalled on Windows 11 and current Windows 10 machines. If it's missing, the app shows an
  in-window message with a download link instead of crashing.

## Building & running

From the solution root:

```powershell
dotnet build MarkdownViewer.Desktop
dotnet run --project MarkdownViewer.Desktop
```

Or open `MarkdownViewer.sln` in Visual Studio, set `MarkdownViewer.Desktop` as the startup
project, and press F5.

## Opening a file

After [installing](#publishing-and-the-installer), right-click a `.md`, `.markdown` or `.mdx` file
in Windows Explorer → **Open with** → **Markdown Viewer**. Without the installer, use **Choose
another app** and browse to `MarkdownViewer.Desktop.exe` (in `bin\Debug\net10.0-windows\` after
building). Windows passes the file's path as a command-line argument; the app makes that file's
**folder** the workspace (so you'll see its sibling files in the sidebar too) and opens the file.

In a running window you can also open a file with the **Open** button, the **File** menu (which also
has **Open Folder** and **Recent Files**) or by dropping it on the window. A file inside the current
workspace, subfolders included, opens in a new tab and the workspace stays. A file elsewhere makes
its folder the new workspace and replaces the open tabs, after asking if any has unsaved changes.

Launching the .exe directly with no file (e.g. from the Start menu) opens a default
`Documents\Markdown Viewer Notes` folder instead, seeded with a short welcome note on first run.

## What the desktop app adds

The features of the web app are described in [its README](../MarkdownViewer/README.md). In addition:

- **Delete**: the button on a file in the list, or the `Delete` key. After a confirmation the file
  goes to the Recycle Bin. This works only on fixed local drives: on a network or removable drive,
  or when the workspace is opened through a link, the app refuses; delete in File Explorer instead.
- **Closing the window** with unsaved changes asks before discarding them. When Windows shuts down
  there is no question, and the changes come back from their recovery copies.
- **Drafts** (recovery copies of unsaved text) are stored unencrypted in
  `%LOCALAPPDATA%\MarkdownViewer\drafts` until saved or discarded. They come back when a folder that
  contains the file is open again. The environment variable `Drafts__Path` moves them.

`Ctrl+P` (quick open) has not been tried with a real keyboard in the desktop window.

## How it's wired up

- `MarkdownViewer.Desktop.csproj` references the `MarkdownViewer` project directly
  (`ProjectReference`) and links its `wwwroot` folder in as content, so the same frontend
  (including the vendored highlight.js/KaTeX/Mermaid/CodeMirror and fonts — no internet needed)
  ships with the .exe.
- `MainWindow.xaml.cs` calls `AppHost.Build(...)` with `urls: "http://127.0.0.1:0"` to bind an
  OS-assigned free port, starts it, then points the `WebView2` control at
  `http://127.0.0.1:<port>/#open=<file>`.
- Closing the window stops the in-process web host.

## Publishing and the installer

The installer needs [Inno Setup 6](https://jrsoftware.org/isinfo.php); the last command expects it
installed for the current user. From the solution root, in PowerShell:

```powershell
dotnet restore MarkdownViewer.Desktop -r win-x64
dotnet clean MarkdownViewer.Desktop -c Release -r win-x64
$publish = "MarkdownViewer.Desktop\bin\Release\net10.0-windows\win-x64\publish"
if (Test-Path $publish) { Remove-Item -Recurse -Force $publish }
dotnet publish MarkdownViewer.Desktop -c Release -r win-x64 --self-contained true -p:DebugType=none
& "$publish\MarkdownViewer.Desktop.exe"   # check that it starts, then close it
& "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe" installer\MarkdownViewer.iss
```

The publish folder holds the app with the .NET runtime, so the target PC needs no .NET (the WebView2
Runtime is still required, as noted above). `-p:DebugType=none`, after the clean and the delete,
keeps local paths of the build machine out of the files. The installer is written to
`installer\Output\MarkdownViewerSetup.exe`. Its version is `<Version>` in the project file.

What the installer does:

- Installs for the current user only, without administrator rights, to
  `%LOCALAPPDATA%\Programs\Markdown Viewer` or another folder you choose on the first install, with a
  Start menu entry and, if you tick it, a desktop icon. 64-bit x86 Windows only.
- Offers **Markdown Viewer** under "Open with" for `.md`, `.markdown` and `.mdx`.
- Is not signed, so Windows may warn before running it.
- With **Open .md, .markdown and .mdx files with Markdown Viewer** ticked, takes over the file types
  that have no program yet. Windows lets only you replace a program you have chosen before, so the last
  page offers to open Windows Settings, where you pick Markdown Viewer for each file type. On older
  versions of Windows, search for the app or the file type there first.
- Without that tick it changes no default you have chosen. But where a file type has no chosen or
  default program, Windows uses the only registered one and asks when there are several.
- Uninstalling (Windows Settings) is meant to remove the program and its registration and to leave
  your documents and drafts.

Uninstalling has not been tested.
