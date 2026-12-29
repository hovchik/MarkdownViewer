using MarkdownViewer.Models;
using MarkdownViewer.Services;
using Microsoft.AspNetCore.StaticFiles;

namespace MarkdownViewer;

/// <summary>
/// Builds the ASP.NET Core app (API + static frontend). Factored out of Program.cs so it can be
/// started two ways: as a standalone `dotnet run` web server, or in-process by the Windows
/// desktop shell (MarkdownViewer.Desktop), which embeds it in a WebView2 window pointed at a
/// single opened file.
/// </summary>
public static class AppHost
{
    /// <summary>
    /// Builds (but does not start) the app.
    /// </summary>
    /// <param name="args">Command-line args, forwarded to <see cref="WebApplication.CreateBuilder(WebApplicationOptions)"/>.</param>
    /// <param name="rootPathOverride">
    /// When set, overrides the "Workspace:RootPath" config value — used by the desktop host to
    /// point the workspace at the folder containing whatever file the user double-clicked.
    /// </param>
    /// <param name="urls">
    /// When set, overrides the URLs Kestrel binds to (e.g. "http://127.0.0.1:0" to get an
    /// OS-assigned free port for the embedded desktop scenario).
    /// </param>
    /// <param name="contentRootPath">
    /// When set, overrides the content root (and therefore where "wwwroot" is resolved from).
    /// The desktop host passes its own base directory here since it isn't launched via `dotnet run`.
    /// </param>
    public static WebApplication Build(string[] args, string? rootPathOverride = null, string? urls = null, string? contentRootPath = null)
    {
        var options = new WebApplicationOptions
        {
            Args = args,
            ContentRootPath = contentRootPath,
        };
        var builder = WebApplication.CreateBuilder(options);

        if (rootPathOverride != null)
            builder.Configuration["Workspace:RootPath"] = rootPathOverride;
        if (urls != null)
            builder.WebHost.UseUrls(urls);

        builder.Services.AddSingleton<MarkdownRenderer>();
        builder.Services.AddSingleton<WorkspaceService>();
        builder.Services.AddSingleton<DraftStore>();

        // The default limit of 64 is reached by a file tree 32 folders deep.
        builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.MaxDepth = 512);

        var app = builder.Build();

        // Markdown may contain raw HTML. Only our own script files may run, so opening an untrusted
        // document can't script the API below (which can overwrite files).
        app.Use((context, next) =>
        {
            context.Response.Headers.ContentSecurityPolicy =
                "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; " +
                "img-src * data: blob:; media-src * data: blob:; font-src 'self' data:; frame-src https:; " +
                "connect-src 'self'; object-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            return next(context);
        });

        app.UseDefaultFiles();
        app.UseStaticFiles();

        MapApi(app);

        return app;
    }

    /// <summary>Turns the exceptions file access can throw into JSON errors the frontend shows as a toast.</summary>
    private static async ValueTask<object?> HandleErrors(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try
        {
            return await next(context);
        }
        catch (InvalidWorkspacePathException ex) { return Error(400, ex.Message); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return Error(404, "File or folder not found."); }
        catch (FileChangedException ex) { return Results.Json(new { error = ex.Message, changedOnDisk = true }, statusCode: 409); }
        catch (UnauthorizedAccessException) { return Error(403, "Access denied. The file may be read-only."); }
        catch (InvalidDataException ex) { return Error(422, ex.Message); }
        catch (BadHttpRequestException ex) // an IOException, so it must come before that
        {
            return Error(ex.StatusCode, ex.StatusCode == 413 ? "The file is too large. The limit is 30 MB." : ex.Message);
        }
        catch (IOException ex) { return Error(409, ex.Message); }
        catch (ArgumentException ex) { return Error(400, ex.Message); } // Markdig: nesting too deep
    }

    private static IResult Error(int status, string message) => Results.Json(new { error = message }, statusCode: status);

    private static void MapApi(WebApplication app)
    {
        var api = app.MapGroup("/api");
        api.AddEndpointFilter(HandleErrors);

        // --- Workspace tree -------------------------------------------------------
        api.MapGet("/tree", (string? path, WorkspaceService ws) => Results.Ok(ws.BuildTree(ws.ResolveSafePath(path))));

        // --- Open a file: raw content + rendered HTML + TOC -----------------------
        api.MapGet("/file", async (string path, WorkspaceService ws, MarkdownRenderer md) =>
        {
            var abs = ws.ResolveSafePath(path);
            if (!WorkspaceService.IsMarkdownFile(abs))
                return Error(400, "Only .md/.markdown/.mdx files can be opened.");

            // Before reading: if the file changes in between, the next save reports a conflict.
            var modified = File.GetLastWriteTimeUtc(abs);
            var raw = await ws.ReadFileAsync(abs);
            var (html, headings, wordCount) = md.Render(raw);
            var relative = ws.ToRelativeOnDisk(abs);

            return Results.Ok(new FileContent(
                Path: relative,
                Name: Path.GetFileName(relative),
                RawContent: raw,
                Html: html,
                Headings: headings,
                ModifiedUtc: modified,
                WordCount: wordCount));
        });

        // --- Has an open file changed on disk? ---------------------------------------
        api.MapGet("/stat", (string path, WorkspaceService ws) =>
        {
            var abs = ws.ResolveSafePath(path);
            if (!WorkspaceService.IsMarkdownFile(abs))
                return Error(400, "Only .md/.markdown/.mdx files can be opened.");

            var info = new FileInfo(abs);
            return info.Exists
                ? Results.Ok(new { modifiedUtc = info.LastWriteTimeUtc })
                : Error(404, "File or folder not found.");
        });

        // --- Images and other media referenced by a document ------------------------
        api.MapGet("/asset", (string path, WorkspaceService ws) =>
        {
            var abs = ws.ResolveSafePath(path);
            if (!new FileExtensionContentTypeProvider().TryGetContentType(abs, out var type)
                || !(type.StartsWith("image/") || type.StartsWith("video/") || type.StartsWith("audio/")))
                return Error(400, "Only images, video and audio can be loaded.");
            if (!File.Exists(abs)) return Error(404, "File or folder not found.");

            return Results.File(abs, type, lastModified: File.GetLastWriteTimeUtc(abs), enableRangeProcessing: true);
        });

        // --- Save edits to a file ---------------------------------------------------
        api.MapPut("/file", async (string path, SaveRequest body, WorkspaceService ws) =>
        {
            var abs = ws.ResolveSafePath(path);
            if (!WorkspaceService.IsMarkdownFile(abs))
                return Error(400, "Only .md/.markdown/.mdx files can be saved.");
            if (body.Content is null)
                return Error(400, "Content is required.");

            return Results.Ok(new { modifiedUtc = await ws.WriteFileAsync(abs, body.Content, body.BaseModifiedUtc) });
        });

        // --- Render arbitrary markdown (used for live preview while typing) --------
        api.MapPost("/render", (RenderRequest body, MarkdownRenderer md) =>
        {
            var (html, headings, wordCount) = md.Render(body.Content ?? "");
            return Results.Ok(new RenderResponse(html, headings, wordCount));
        });

        // --- Create a new file -----------------------------------------------------
        api.MapPost("/entries", (CreateRequest body, WorkspaceService ws) =>
        {
            var abs = ws.ResolveSafePath(body.Path);
            if (!WorkspaceService.IsMarkdownFile(abs))
                return Error(400, "New files must end in .md, .markdown, or .mdx.");

            ws.CreateFile(abs);
            return Results.Ok(new { path = ws.ToRelative(abs) });
        });

        // --- Rename or move a file ---------------------------------------------------
        api.MapPost("/entries/move", (MoveRequest body, WorkspaceService ws) =>
        {
            var from = ws.ResolveSafePath(body.Path);
            var to = ws.ResolveSafePath(body.NewPath);
            if (!WorkspaceService.IsMarkdownFile(from) || !WorkspaceService.IsMarkdownFile(to))
                return Error(400, "Only .md, .markdown, or .mdx files can be moved, and they must keep such an ending.");

            ws.MoveFile(from, to);
            return Results.Ok(new { path = ws.ToRelativeOnDisk(to) });
        });

        // --- Store a pasted or dropped image next to a document -----------------------
        // Never accept a form here: other websites can post one without the browser asking us first.
        api.MapPost("/images", async (string path, HttpRequest request, WorkspaceService ws, CancellationToken cancel) =>
        {
            var abs = ws.ResolveSafePath(path);
            if (!WorkspaceService.IsMarkdownFile(abs))
                return Error(400, "Images can only be added to .md/.markdown/.mdx files.");

            var extension = request.ContentType switch
            {
                "image/png" => ".png",
                "image/jpeg" => ".jpg",
                "image/gif" => ".gif",
                "image/webp" => ".webp",
                _ => null,
            };
            if (extension is null) return Error(400, "Only PNG, JPEG, GIF and WebP images can be added.");

            return Results.Ok(new { name = await ws.SaveImageAsync(abs, extension, request.Body, cancel) });
        });

        // --- Recovery copies of unsaved text -------------------------------------------
        api.MapGet("/drafts", (DraftStore drafts) => Results.Ok(drafts.List()));

        api.MapPut("/draft", async (string path, SaveRequest body, WorkspaceService ws, DraftStore drafts) =>
        {
            var abs = ws.ResolveSafePath(path);
            if (!WorkspaceService.IsMarkdownFile(abs))
                return Error(400, "Only .md/.markdown/.mdx files can be saved.");
            if (body.Content is null)
                return Error(400, "Content is required.");

            await drafts.WriteAsync(abs, body.Content, body.BaseModifiedUtc);
            return Results.Ok(new { });
        });

        api.MapDelete("/draft", (string path, WorkspaceService ws, DraftStore drafts) =>
        {
            var abs = ws.ResolveSafePath(path);
            if (!WorkspaceService.IsMarkdownFile(abs))
                return Error(400, "Only .md/.markdown/.mdx files have recovery copies.");

            drafts.Delete(abs);
            return Results.Ok(new { });
        });

        // --- Search across the workspace: file contents, or only names and paths --------
        api.MapGet("/search", (string q, bool? names, WorkspaceService ws, CancellationToken cancel) =>
            string.IsNullOrWhiteSpace(q) ? new SearchResult([], false)
            : names == true ? ws.SearchNames(q.Trim(), cancel)
            : ws.Search(q.Trim(), cancel));
    }
}
