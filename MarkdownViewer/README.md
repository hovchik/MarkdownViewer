# Markdown Viewer

A modern, self-contained Markdown workspace: an ASP.NET Core backend (minimal APIs + Markdig)
serving a fast vanilla-JS frontend — file tree, full-text search, live-rendered Mermaid diagrams,
KaTeX math, syntax-highlighted code, an auto-generated table of contents, four color themes, tabs,
and a split-pane editor that keeps a recovery copy of unsaved text.

> Looking for the Windows desktop app (opens `.md` files directly from Explorer's "Open with")?
> See [`../MarkdownViewer.Desktop/README.md`](../MarkdownViewer.Desktop/README.md) — it embeds
> this same backend, via `AppHost.cs` below.

## Requirements

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)

No Node.js, no build step for the frontend — everything the browser needs (highlight.js, KaTeX,
Mermaid, CodeMirror, and the IBM Plex Sans / JetBrains Mono fonts) is vendored under
`wwwroot/vendor` and `wwwroot/css/fonts.css`, so the app also runs with **no internet access**
once it's built.

## Running it

```bash
cd MarkdownViewer
dotnet run
```

Then open the URL printed in the console (typically `http://localhost:5270`, or check the
`applicationUrl` in `Properties/launchSettings.json`). The app ships with a small sample
workspace under `SampleDocs/` so there's something to explore immediately — start with
`welcome.md`, then look at `features/formatting-showcase.md` for a full feature tour.

## Pointing it at your own notes

Edit `appsettings.json`:

```json
{
  "Workspace": {
    "RootPath": "SampleDocs"
  }
}
```

Set `RootPath` to any folder — relative paths resolve against the project's content root,
absolute paths (`C:/Users/you/Notes` or `/home/you/notes`) work too. Only `.md`, `.markdown`,
and `.mdx` files are shown and editable; every path from the client is re-validated against this
root before touching disk, so the app can't read or write documents or images outside the
configured folder (recovery copies of unsaved text are stored elsewhere, see below). Symbolic
links, junctions, and hidden folders inside the workspace are skipped.

The app has no login, so it only answers requests addressed to `localhost`. To reach it under another
host name, add that name to `AllowedHosts` in `appsettings.json`.

## Features

- **File tree** with nested folders, collapsible directories, and a live search box that matches
  file names and content (`Ctrl/Cmd+K`). Choosing a result opens the file, scrolls to the match and
  highlights it (in edit mode, selects it in the editor).
- **Rendering**: GitHub-flavored Markdown (tables, task lists, footnotes, strikethrough,
  definition lists, YAML front matter), syntax-highlighted code blocks, Mermaid diagrams,
  inline/display KaTeX math, and emoji shortcodes — all via a single Markdig pipeline in
  `Services/MarkdownRenderer.cs`.
- **Table of contents** generated from headings, sticky, with scroll-spy highlighting.
- **Quick open**: `Ctrl/Cmd+P`, type part of a file name or path, pick with the arrow keys and
  `Enter`, or close with `Escape`. At most 50 files are listed; name matches come first.
- **Tabs**: each open document keeps its own edits, undo history, mode and scroll position. A dot
  marks a tab with unsaved changes, and closing it asks first. Close with the tab's button or a
  middle click; on a focused tab, `Left`/`Right`/`Home`/`End` switch and `Delete` closes.
- **Editing**: a CodeMirror-powered split-pane editor with a debounced live preview
  (`Ctrl/Cmd+E` to toggle, `Ctrl/Cmd+S` to save). Scrolling the editor or the preview moves the
  other to the matching text.
- **Images**: paste or drop a PNG, JPEG, GIF or WebP image (up to 30 MB) into the editor. It is
  saved next to the document as `<document>-<date>-<time>` and a link is inserted. If the clipboard
  also holds text, the text is pasted.
- **Changes by other programs**: the open document is checked every 2 seconds while the page is
  visible, other tabs when you switch to them. Without unsaved changes it updates in place, and undo
  does not go back past the update; with them your text stays, a notice appears and saving asks
  before overwriting. The file list refreshes when you return to the app.
- **Rename and move**: the button on a file in the list, or `F2`. Edit the path to move the file.
  An existing file is never overwritten, and links that point to or from the file are not updated.
  Deleting files is possible only in the Windows desktop app.
- **Export**: the Export button offers **HTML file** and **Print / PDF**. In edit mode both use the
  text on screen, unsaved changes included.
  - The HTML file is a single file with the images from the workspace inside it. It runs no
    scripts. Images from the web stay links, video and audio are left out, and relative links to
    other documents work only when the file sits next to them.
  - PDF is made through the system print dialog: choose "Save as PDF" there.
- **Themes**: light, dark, sepia and slate. The first load follows the system's light/dark
  preference; your choice is remembered.
- **New files**: create a new markdown file from the sidebar and start writing immediately.

## Unsaved text (drafts)

While a document has unsaved changes, a recovery copy is written about a second after you start
typing and kept up to date. After a crash, a killed process or a restart, it comes back as an
unsaved tab the next time a folder that contains the file is open. If the file changed meanwhile,
saving asks first.

- **Where**: `%LOCALAPPDATA%\MarkdownViewer\drafts` on Windows,
  `~/.local/share/MarkdownViewer/drafts` on Linux,
  `~/Library/Application Support/MarkdownViewer/drafts` on macOS. Never in the workspace.
- **Not encrypted**: the files hold your text and the document's full path as plain JSON.
- **Removed** when you save, undo back to the saved text (not for recovered text), or discard the
  changes (close the tab or leave edit mode and confirm). Drafts for files outside the open folder
  stay until their folder is opened again. If several windows crashed with unsaved text for the same
  file, only the newest is recovered; the older ones are removed together with it.
- **Known limits**: if another program blocks the removal twice in a row, discarded text can come back
  once at the next start. On Linux, when two unsaved files differ only in letter case (`a.md` and
  `A.md`), saving or discarding one can leave its recovery copy behind.
- **Another location**: set `Drafts:Path`, in `appsettings.json`, with the environment variable
  `Drafts__Path`, or as `dotnet run -- --Drafts:Path=<folder>`.

Limits of the web app:

- Two browser tabs on the same server share drafts. Saving or discarding in one removes the draft of
  the other until its next change, and if both edit the same file, the last draft written wins. If
  the browser crashes then, those edits are lost.
- Leaving through the browser's "Leave site?" question looks like a crash, so the draft comes back.
- If the server is restarted while the page stays open, an old draft can come back once as
  "recovered", also after you saved.

## Project layout

```
Program.cs                    Standalone entry point — just calls AppHost.Build(args).Run()
AppHost.cs                    Builds the app: pipeline, DI, and all API endpoints. Also called
                               in-process by MarkdownViewer.Desktop (the Windows app), which is
                               why this is factored out of Program.cs.
Services/DraftStore.cs        Recovery copies of unsaved text
Services/WorkspaceService.cs  Safe filesystem access — every path is validated against the root
Services/MarkdownRenderer.cs  Markdig pipeline configuration + heading/TOC extraction
Models/Models.cs              DTOs shared between the API and the frontend
wwwroot/                      Static frontend — index.html, css/, js/ (app.js, export.js,
                               quick-open.js, scroll-sync.js, theme.js), vendor/ (3rd-party
                               libraries and fonts)
SampleDocs/                   Bundled example workspace
```

## API

| Method | Route | Purpose |
|---|---|---|
| GET | `/api/tree?path=` | File tree of the workspace or one folder; `children` is null where a large folder was not scanned yet |
| GET | `/api/file?path=` | Raw markdown + rendered HTML + headings for one file |
| GET | `/api/stat?path=` | A document's modification time, to notice outside changes |
| PUT | `/api/file?path=` | Save edited content; 409 if the file changed since `baseModifiedUtc` |
| GET | `/api/asset?path=` | Image, video or audio file referenced by a document |
| POST | `/api/render` | Render arbitrary markdown text (used for live preview) |
| POST | `/api/entries` | Create a new file |
| POST | `/api/entries/move` | Rename or move a file (`path`, `newPath`); 409 if the target exists |
| POST | `/api/images?path=` | Store an image next to a document; the body is the raw PNG, JPEG, GIF or WebP |
| GET | `/api/drafts` | Recovery copies for files of this workspace |
| PUT | `/api/draft?path=` | Write the recovery copy of a document |
| DELETE | `/api/draft?path=` | Remove it |
| GET | `/api/search?q=&names=` | Search file names and content, with line numbers; `names=true` matches only paths. Stops after 10 seconds |

No route deletes a document.

## A note on the vendored packages

`Markdig` is included as a small local NuGet feed (`LocalPackages/Markdig.0.37.0.nupkg`), which is
the only source in `NuGet.Config`, so the project builds even with no network access. If you'd
rather pull it from nuget.org as usual, delete the `LocalPackages` folder and `NuGet.Config`.
