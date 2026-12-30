using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MarkdownViewer.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace MarkdownViewer.Tests;

/// <summary>Runs the real app on a free port against a temporary workspace folder.</summary>
public sealed class ApiTests : IAsyncLifetime
{
    private readonly string _temp = Directory.CreateTempSubdirectory("mdviewer-").FullName;
    private string _root = "";
    private WebApplication _app = null!;
    private HttpClient _http = null!;

    private string DraftFolder => Path.Combine(_temp, "drafts");

    public async Task InitializeAsync()
    {
        _root = Path.Combine(_temp, "ws");
        // Forward slashes and a trailing separator, as a user may write it in appsettings.json.
        _app = AppHost.Build([$"--Drafts:Path={DraftFolder}"], _root.Replace('\\', '/') + "/", "http://127.0.0.1:0", WebProject());
        await _app.StartAsync();
        _http = new HttpClient { BaseAddress = new Uri(_app.Urls.First()) };
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _app.DisposeAsync();
        Directory.Delete(_temp, recursive: true);
    }

    /// <summary>The web project's folder, so tests run with its real appsettings.json and wwwroot.</summary>
    internal static string WebProject([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "") =>
        Path.GetFullPath("../../MarkdownViewer", thisFile);

    private string Write(string name, byte[] bytes)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private string Write(string name, string text) => Write(name, Encoding.UTF8.GetBytes(text));

    private static string FileUrl(string path) => $"/api/file?path={Uri.EscapeDataString(path)}";
    private Task<JsonElement> Get(string url) => _http.GetFromJsonAsync<JsonElement>(url);
    private Task<HttpResponseMessage> Save(string path, object body) => _http.PutAsJsonAsync(FileUrl(path), body);

    [Theory]
    [InlineData("../outside.md")]
    [InlineData("..\\outside.md")]
    [InlineData("a:b.md")]
    [InlineData("a\0.md")]
    public async Task Rejects_unsafe_paths(string path)
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.GetAsync(FileUrl(path))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Save(path, new { content = "x" })).StatusCode);
    }

    [Fact]
    public async Task Does_not_follow_links_out_of_the_workspace_or_in_circles()
    {
        var outside = Directory.CreateDirectory(Path.Combine(_temp, "outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "secret.md"), "secret");
        Write("sub/a.md", "x");
        string[] links = [Path.Combine(_root, "out"), Path.Combine(_root, "sub", "loop")];
        Assert.True(TryLink(links[0], outside) && TryLink(links[1], _root));

        Assert.Equal(HttpStatusCode.BadRequest, (await _http.GetAsync(FileUrl("out/secret.md"))).StatusCode);
        var tree = await Get("/api/tree");
        Assert.Equal("sub", Assert.Single(tree.GetProperty("children").EnumerateArray()).GetProperty("name").GetString());

        foreach (var link in links) Directory.Delete(link); // recursive delete fails on junctions
    }

    // Junctions, unlike symbolic links, need no special rights on Windows.
    private static bool TryLink(string link, string target)
    {
        if (!OperatingSystem.IsWindows()) { Directory.CreateSymbolicLink(link, target); return true; }
        using var cmd = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true })!;
        cmd.WaitForExit();
        return cmd.ExitCode == 0;
    }

    [Fact]
    public async Task Saving_keeps_the_original_encoding()
    {
        var everyByte = Enumerable.Range(1, 255).Select(i => (byte)i).ToArray();
        byte[][] files =
        [
            everyByte, // legacy ANSI
            [.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes("Բարև\r\n")],
            [.. Encoding.Unicode.Preamble, .. Encoding.Unicode.GetBytes("Բարև\r\n")],
            Encoding.UTF8.GetBytes("Բարև 😄\n"),
        ];
        foreach (var bytes in files)
        {
            var path = Write("a.md", bytes);
            var content = (await Get(FileUrl("a.md"))).GetProperty("rawContent").GetString();
            (await Save("a.md", new { content })).EnsureSuccessStatusCode();
            Assert.Equal(bytes, File.ReadAllBytes(path));
        }
        Assert.Single(Directory.GetFiles(_root)); // no temp files left
    }

    [Fact]
    public async Task Save_refuses_to_overwrite_an_external_change()
    {
        var path = Write("a.md", "one");
        var baseModifiedUtc = (await Get(FileUrl("a.md"))).GetProperty("modifiedUtc");

        var saved = await Save("a.md", new { content = "two", baseModifiedUtc });
        saved.EnsureSuccessStatusCode();
        var next = (await saved.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("modifiedUtc");
        (await Save("a.md", new { content = "three", baseModifiedUtc = next })).EnsureSuccessStatusCode();

        File.WriteAllText(path, "external");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
        Assert.Equal(HttpStatusCode.Conflict, (await Save("a.md", new { content = "four", baseModifiedUtc = next })).StatusCode);
        Assert.Equal("external", File.ReadAllText(path));
    }

    [Fact]
    public async Task Save_without_content_does_not_empty_the_file()
    {
        var path = Write("a.md", "keep");
        Assert.Equal(HttpStatusCode.BadRequest, (await Save("a.md", new { })).StatusCode);
        Assert.Equal("keep", File.ReadAllText(path));
    }

    [Fact]
    public async Task Creates_only_markdown_files_and_never_overwrites()
    {
        Task<HttpResponseMessage> Create(string path) => _http.PostAsJsonAsync("/api/entries", new { path });
        Assert.Equal(HttpStatusCode.BadRequest, (await Create("evil.bat")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Create("new/a.md")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Create("new/a.md")).StatusCode);
    }

    [Fact]
    public async Task Other_websites_get_no_access_and_scripts_in_documents_are_blocked()
    {
        var request = new HttpRequestMessage(HttpMethod.Options, "/api/file?path=a.md");
        request.Headers.Add("Origin", "https://evil.example");
        request.Headers.Add("Access-Control-Request-Method", "PUT");
        Assert.False((await _http.SendAsync(request)).Headers.Contains("Access-Control-Allow-Origin"));

        var csp = Assert.Single((await _http.GetAsync("/api/tree")).Headers.GetValues("Content-Security-Policy"));
        Assert.Contains("script-src 'self';", csp);
    }

    [Fact]
    public async Task Answers_only_to_localhost_names()
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/tree");
        request.Headers.Host = "evil.example";
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task Refuses_text_the_old_encoding_of_a_file_cannot_store()
    {
        byte[] bytes = [0x93, (byte)'h', (byte)'i', 0x94]; // Windows-1252 curly quotes
        var path = Write("a.md", bytes);
        Assert.Equal("\u201Chi\u201D", (await Get(FileUrl("a.md"))).GetProperty("rawContent").GetString());

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Save("a.md", new { content = "\u201Chi\u201D 😄" })).StatusCode);
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task Tree_can_start_at_a_subfolder()
    {
        Write("a/b/c.md", "x");
        var child = Assert.Single((await Get("/api/tree?path=a")).GetProperty("children").EnumerateArray());
        Assert.Equal("a/b", child.GetProperty("path").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.GetAsync("/api/tree?path=..")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync("/api/tree?path=none")).StatusCode);
    }

    [Fact]
    public async Task Serves_only_media_as_assets()
    {
        Write("img/a b.png", [1, 2, 3]);
        Write("secret.txt", "x");
        Assert.Equal("image/png", (await _http.GetAsync("/api/asset?path=img%2Fa%20b.png")).Content.Headers.ContentType?.MediaType);
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.GetAsync("/api/asset?path=secret.txt")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync("/api/asset?path=none.png")).StatusCode);
    }

    [Fact]
    public async Task Search_shows_the_match_skips_locked_files_and_is_capped()
    {
        Write("long.md", new string('x', 500) + " needle " + new string('y', 500));
        using var locked = new FileStream(Write("locked.md", "needle"), FileMode.Open, FileAccess.Read, FileShare.None);
        var hit = Assert.Single((await Get("/api/search?q=%20NEEDLE%20")).GetProperty("hits").EnumerateArray());
        Assert.Contains("needle", hit.GetProperty("snippet").GetString());

        for (var i = 0; i < 60; i++) Write($"many/{i}.md", "common\ncommon\ncommon\ncommon");
        Assert.Equal(50, (await Get("/api/search?q=common")).GetProperty("hits").GetArrayLength());
    }

    [Fact]
    public async Task Headings_match_the_rendered_ids()
    {
        Write("a.md", "# Կառուցվածք\n\n## R &amp; D `x` $y$\n\n## Same\n\n## Same\n");
        var file = await Get(FileUrl("a.md"));
        var headings = file.GetProperty("headings").EnumerateArray().ToList();
        Assert.Equal("կառուցվածք", headings[0].GetProperty("id").GetString());
        Assert.Equal("R & D x y", headings[1].GetProperty("text").GetString());
        Assert.Equal(4, headings.Select(h => h.GetProperty("id").GetString()).Distinct().Count());
        foreach (var h in headings)
            Assert.Contains($"id=\"{h.GetProperty("id").GetString()}\"", file.GetProperty("html").GetString());
    }

    [Fact]
    public async Task Survives_deep_folders_and_deeply_nested_markdown()
    {
        Write(string.Join('/', Enumerable.Repeat("d", 50)) + "/a.md", "x");
        Assert.Equal(HttpStatusCode.OK, (await _http.GetAsync("/api/tree")).StatusCode);

        var render = await _http.PostAsJsonAsync("/api/render", new { content = new string('>', 20_000) + " x" });
        Assert.NotEqual(HttpStatusCode.InternalServerError, render.StatusCode);
    }

    private Task<HttpResponseMessage> Move(string path, string newPath) =>
        _http.PostAsJsonAsync("/api/entries/move", new { path, newPath });

    private Task<HttpResponseMessage> Upload(string document, HttpContent body, string? type)
    {
        body.Headers.ContentType = type is null ? null : MediaTypeHeaderValue.Parse(type);
        return _http.PostAsync($"/api/images?path={Uri.EscapeDataString(document)}", body);
    }

    private static string DraftUrl(string path) => $"/api/draft?path={Uri.EscapeDataString(path)}";
    private Task<HttpResponseMessage> SaveDraft(string path, object body) => _http.PutAsJsonAsync(DraftUrl(path), body);
    private async Task<List<JsonElement>> Drafts() => [.. (await Get("/api/drafts")).EnumerateArray()];

    /// <summary>Makes our only draft look as if another process had written it.</summary>
    private string GiveDraftTo(int processId)
    {
        var own = Assert.Single(Directory.GetFiles(DraftFolder, $"*-{Environment.ProcessId}.json"));
        var other = own.Replace($"-{Environment.ProcessId}.json", $"-{processId}.json");
        File.Move(own, other);
        return other;
    }

    private static async Task<string> Text(HttpResponseMessage response, string property) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty(property).GetString()!;

    [Fact]
    public async Task New_routes_follow_the_path_rules()
    {
        Write("a.md", "x");
        Write("b.txt", "x");
        var outside = Directory.CreateDirectory(Path.Combine(_temp, "outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "secret.md"), "secret");
        var link = Path.Combine(_root, "out");
        Assert.True(TryLink(link, outside));

        foreach (var bad in new[] { "../outside/secret.md", "out/secret.md", "a:b.md", "b.txt", "" })
        {
            HttpResponseMessage[] responses =
            [
                await _http.GetAsync($"/api/stat?path={Uri.EscapeDataString(bad)}"),
                await Move(bad, "c.md"),
                await Move("a.md", bad),
                await Upload(bad, new ByteArrayContent([1]), "image/png"),
                await SaveDraft(bad, new { content = "x" }),
                await _http.DeleteAsync(DraftUrl(bad)),
            ];
            Assert.All(responses, r => Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode));
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.PostAsJsonAsync("/api/entries/move", new { path = "a.md" })).StatusCode);

        Directory.Delete(link);
        Assert.Equal(["a.md", "b.txt"], Directory.GetFileSystemEntries(_root).Select(Path.GetFileName).Order());
        Assert.Equal(["secret.md"], Directory.GetFileSystemEntries(outside).Select(Path.GetFileName));
        Assert.False(Directory.Exists(DraftFolder));
    }

    [Fact]
    public async Task Stat_gives_the_same_time_as_opening_the_file()
    {
        Write("a.md", "x");
        Assert.Equal((await Get(FileUrl("a.md"))).GetProperty("modifiedUtc").GetString(),
            (await Get("/api/stat?path=a.md")).GetProperty("modifiedUtc").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync("/api/stat?path=none.md")).StatusCode);
    }

    [Fact]
    public async Task Moves_a_file_and_keeps_its_time()
    {
        var path = Write("a.md", "text");
        File.SetLastWriteTimeUtc(path, new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc));

        Assert.Equal("new/folder/b.md", await Text(await Move("a.md", "new/folder/b.md"), "path"));
        Assert.False(File.Exists(path));
        Assert.Equal("text", File.ReadAllText(Path.Combine(_root, "new/folder/b.md")));
        Assert.Equal(new DateTime(2020, 1, 2, 3, 4, 5), File.GetLastWriteTimeUtc(Path.Combine(_root, "new/folder/b.md")));

        Assert.Equal("new/folder/B.md", await Text(await Move("new/folder/b.md", "new/folder/B.md"), "path"));
        Assert.Equal("B.md", Path.GetFileName(Assert.Single(Directory.GetFiles(Path.Combine(_root, "new/folder")))));
    }

    [Fact]
    public async Task Failed_moves_change_nothing()
    {
        var a = Write("a.md", "one");
        var b = Write("b.md", "two");
        Write("file", "x");

        var exists = await Move("a.md", "b.md");
        Assert.Equal(HttpStatusCode.Conflict, exists.StatusCode);
        Assert.Contains("already exists", await Text(exists, "error"));

        var blocked = await Move("a.md", "file/c.md"); // a file is in the place of the folder
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        Assert.DoesNotContain(Path.GetFileName(_temp), await Text(blocked, "error"));

        Assert.Equal(HttpStatusCode.NotFound, (await Move("none.md", "new/c.md")).StatusCode);
        Assert.False(Directory.Exists(Path.Combine(_root, "new")));
        Assert.Equal(("one", "two"), (File.ReadAllText(a), File.ReadAllText(b)));
    }

    [Fact]
    public async Task Answers_with_the_letter_case_on_disk()
    {
        if (!OperatingSystem.IsWindows()) return; // elsewhere another case is another file
        Write("Notes/b.md", "x");
        Write("a.md", "x");
        Assert.Equal("Notes/a.md", await Text(await Move("A.md", "notes/a.md"), "path"));

        var file = await Get(FileUrl("NOTES/A.MD"));
        Assert.Equal("Notes/a.md", file.GetProperty("path").GetString());
        Assert.Equal("a.md", file.GetProperty("name").GetString());
    }

    [Theory]
    [InlineData("image/png", ".png")]
    [InlineData("image/jpeg", ".jpg")]
    [InlineData("image/gif", ".gif")]
    [InlineData("image/webp", ".webp")]
    public async Task Stores_images_next_to_the_document_without_overwriting(string type, string extension)
    {
        Write("my notes/a (1).md", "x");
        var names = new List<string>();
        for (byte i = 0; i < 3; i++)
        {
            var response = await Upload("my notes/a (1).md", new ByteArrayContent([i]), type);
            response.EnsureSuccessStatusCode();
            names.Add(await Text(response, "name"));
        }

        Assert.Equal(3, names.Distinct().Count());
        for (byte i = 0; i < 3; i++)
        {
            Assert.Matches($@"^a \(1\)-\d{{8}}-\d{{6}}(-\d)?\{extension}$", names[i]);
            Assert.Equal([i], File.ReadAllBytes(Path.Combine(_root, "my notes", names[i])));
        }
        Assert.Equal(type, (await _http.GetAsync($"/api/asset?path={Uri.EscapeDataString("my notes/" + names[0])}")).Content.Headers.ContentType?.MediaType);
    }

    [Theory]
    [InlineData("multipart/form-data; boundary=x")]
    [InlineData("application/x-www-form-urlencoded")]
    [InlineData("text/plain")]
    [InlineData("image/svg+xml")]
    [InlineData(null)]
    public async Task Accepts_only_images_as_uploads(string? type)
    {
        Write("a.md", "x");
        Assert.Equal(HttpStatusCode.BadRequest, (await Upload("a.md", new ByteArrayContent([1]), type)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Upload("none.md", new ByteArrayContent([1]), "image/png")).StatusCode);
        Assert.Single(Directory.GetFiles(_root));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // no Content-Length
    public async Task Empty_images_are_refused_and_leave_no_file(bool chunked)
    {
        Write("a.md", "x");
        _http.DefaultRequestHeaders.TransferEncodingChunked = chunked;
        var response = await Upload("a.md", new ByteArrayContent([]), "image/png");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("empty", await Text(response, "error"));
        Assert.Single(Directory.GetFiles(_root));
    }

    [Fact]
    public async Task Too_large_images_leave_no_file()
    {
        Write("a.md", "x");
        _http.DefaultRequestHeaders.ExpectContinue = true; // so the answer arrives before the body is sent
        var response = await Upload("a.md", new ByteArrayContent(new byte[30_000_001]), "image/png");
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Contains("too large", await Text(response, "error"));

        // Without a length up front, the limit is reached after part of the file was written.
        _http.DefaultRequestHeaders.ExpectContinue = false;
        _http.DefaultRequestHeaders.TransferEncodingChunked = true;
        _app.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value.Limits.MaxRequestBodySize = 10_000;
        response = await Upload("a.md", new ByteArrayContent(new byte[20_000]), "image/png");
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Single(Directory.GetFiles(_root));
    }

    [Fact]
    public async Task Drafts_keep_the_text_exactly_until_deleted()
    {
        Assert.Empty(await Drafts());
        Assert.Equal(HttpStatusCode.OK, (await _http.DeleteAsync(DraftUrl("a.md"))).StatusCode);

        Write("sub/a.md", "disk");
        var baseModifiedUtc = (await Get(FileUrl("sub/a.md"))).GetProperty("modifiedUtc");
        const string content = "Բարև\r\n\"two\" 😄\r\n";
        (await SaveDraft("sub/a.md", new { content = "older", baseModifiedUtc })).EnsureSuccessStatusCode();
        (await SaveDraft("sub/a.md", new { content, baseModifiedUtc })).EnsureSuccessStatusCode();
        (await SaveDraft("missing.md", new { content = "no file" })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.BadRequest, (await SaveDraft("sub/a.md", new { })).StatusCode);

        var drafts = await Drafts();
        Assert.Equal(2, drafts.Count);
        var draft = drafts.Single(d => d.GetProperty("path").GetString() == "sub/a.md");
        Assert.Equal(content, draft.GetProperty("content").GetString());
        Assert.Equal(baseModifiedUtc.GetString(), draft.GetProperty("baseModifiedUtc").GetString());
        Assert.Equal("disk", File.ReadAllText(Path.Combine(_root, "sub/a.md")));

        (await _http.DeleteAsync(DraftUrl("sub/a.md"))).EnsureSuccessStatusCode();
        Assert.Equal("missing.md", Assert.Single(await Drafts()).GetProperty("path").GetString());
        Assert.Single(Directory.GetFiles(DraftFolder)); // no temp files left
    }

    [Fact]
    public async Task Drafts_of_other_workspaces_are_left_alone()
    {
        var other = Path.Combine(_temp, "ws2"); // starts with the same name as this workspace
        await using (var app = AppHost.Build([$"--Drafts:Path={DraftFolder}"], other, "http://127.0.0.1:0", WebProject()))
            await app.Services.GetRequiredService<DraftStore>().WriteAsync(Path.Combine(other, "a.md"), "secret", null);
        var file = GiveDraftTo(int.MaxValue);

        Assert.Empty(await Drafts());
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task Takes_over_drafts_only_from_processes_that_ended()
    {
        (await SaveDraft("a.md", new { content = "x" })).EnsureSuccessStatusCode();
        var file = GiveDraftTo(int.MaxValue);
        var asked = new List<(int, string)>();
        var store = _app.Services.GetRequiredService<DraftStore>();
        var isLiveOwner = store.IsLiveOwner;

        store.IsLiveOwner = (id, name) => { asked.Add((id, name)); return true; };
        Assert.Empty(await Drafts());
        Assert.Equal((int.MaxValue, Process.GetCurrentProcess().ProcessName), Assert.Single(asked));
        (await _http.DeleteAsync(DraftUrl("a.md"))).EnsureSuccessStatusCode();
        Assert.True(File.Exists(file)); // only the owner may delete it

        store.IsLiveOwner = isLiveOwner;
        Assert.Equal("x", Assert.Single(await Drafts()).GetProperty("content").GetString());
        Assert.False(File.Exists(file));
        (await _http.DeleteAsync(DraftUrl("a.md"))).EnsureSuccessStatusCode();
        Assert.Empty(Directory.GetFiles(DraftFolder));
    }

    [Fact]
    public void An_owner_is_live_only_under_its_own_name()
    {
        // Both wait for input until killed.
        using var process = Process.Start(new ProcessStartInfo(OperatingSystem.IsWindows() ? "cmd" : "cat")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true,
        })!;
        var isLiveOwner = _app.Services.GetRequiredService<DraftStore>().IsLiveOwner;
        try
        {
            Assert.True(isLiveOwner(process.Id, process.ProcessName));
            Assert.False(isLiveOwner(process.Id, "MarkdownViewer.Desktop"));
        }
        finally { process.Kill(); }
        process.WaitForExit();
        Assert.False(isLiveOwner(process.Id, OperatingSystem.IsWindows() ? "cmd" : "cat"));
    }

    [Fact]
    public async Task Of_several_drafts_for_one_file_our_own_then_the_newest_is_served()
    {
        async Task<string> Leave(string content, int processId, int minutesAgo)
        {
            (await SaveDraft("a.md", new { content })).EnsureSuccessStatusCode();
            var file = GiveDraftTo(processId);
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-minutesAgo));
            return file;
        }
        var store = _app.Services.GetRequiredService<DraftStore>();
        store.IsLiveOwner = (_, _) => false;

        var old = await Leave("old", 1_000_000_001, 20);
        var recent = await Leave("recent", 1_000_000_002, 10);
        Assert.Equal("recent", Assert.Single(await Drafts()).GetProperty("content").GetString());
        Assert.True(File.Exists(old));
        Assert.False(File.Exists(recent));

        var newer = await Leave("newer", 1_000_000_003, -10);
        (await SaveDraft("a.md", new { content = "own" })).EnsureSuccessStatusCode();
        Assert.Equal("own", Assert.Single(await Drafts()).GetProperty("content").GetString());
        Assert.True(File.Exists(old) && File.Exists(newer));
    }

    [Fact]
    public async Task Removing_a_draft_also_removes_the_older_ones_it_was_served_instead_of()
    {
        var store = _app.Services.GetRequiredService<DraftStore>();
        store.IsLiveOwner = (id, _) => id == 1_000_000_004;
        async Task<string> Leave(int processId, int minutesAgo)
        {
            (await SaveDraft("a.md", new { content = $"{processId}" })).EnsureSuccessStatusCode();
            var file = GiveDraftTo(processId);
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-minutesAgo));
            return file;
        }

        var old = await Leave(1_000_000_001, 30);
        var rewritten = await Leave(1_000_000_002, 20);
        var live = await Leave(1_000_000_004, 40);
        await Leave(1_000_000_003, 10);
        Assert.Equal("1000000003", Assert.Single(await Drafts()).GetProperty("content").GetString());
        Assert.True(File.Exists(old));
        var newer = live.Replace("1000000004", "1000000005"); // its window crashed after ours was served
        File.WriteAllText(newer, File.ReadAllText(live));
        File.SetLastWriteTimeUtc(rewritten, DateTime.UtcNow); // another window got the same process id
        Assert.Equal("1000000003", Assert.Single(await Drafts()).GetProperty("content").GetString());

        (await _http.DeleteAsync(DraftUrl("a.md"))).EnsureSuccessStatusCode();
        Assert.Equal(new[] { live, newer, rewritten }.Order(), Directory.GetFiles(DraftFolder).Order());
    }

    [Fact]
    public async Task Damaged_and_locked_drafts_do_not_hide_the_others()
    {
        (await SaveDraft("a.md", new { content = "good" })).EnsureSuccessStatusCode();
        var damaged = new List<string>();
        foreach (var text in new[] { "", "{\"path\":", "null", "{}", "[]", "{\"path\":\"\",\"content\":\"\",\"owner\":\"\"}", "{\"path\":\"\\u0000\",\"content\":\"\",\"owner\":\"\"}" })
        {
            damaged.Add(Path.Combine(DraftFolder, $"bad{damaged.Count}-{int.MaxValue}.json"));
            File.WriteAllText(damaged[^1], text);
        }
        damaged.Add(Path.Combine(DraftFolder, $"locked-{int.MaxValue}.json"));
        using var locked = new FileStream(damaged[^1], FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);

        Assert.Equal("good", Assert.Single(await Drafts()).GetProperty("content").GetString());
        Assert.All(damaged, f => Assert.True(File.Exists(f)));
    }

    [Fact]
    public async Task Listing_drafts_removes_only_abandoned_temporary_files()
    {
        (await SaveDraft("a.md", new { content = "good" })).EnsureSuccessStatusCode();
        string Temp(string name, int hoursAgo)
        {
            var path = Path.Combine(DraftFolder, name);
            File.WriteAllText(path, "unsaved");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-hoursAgo));
            return path;
        }
        string[] abandoned = [Temp($".{new string('0', 32)}.tmp", 25), Temp($".{new string('f', 32)}.tmp", 25)];
        var recent = Temp($".{new string('1', 32)}.tmp", 23);
        var foreign = Temp("other program.tmp", 25);
        var open = Temp($".{new string('5', 32)}.tmp", 25);
        using var writing = new FileStream(open, FileMode.Open, FileAccess.Write, FileShare.Read);

        Assert.Equal("good", Assert.Single(await Drafts()).GetProperty("content").GetString());
        Assert.All(abandoned, f => Assert.False(File.Exists(f)));
        Assert.True(File.Exists(recent) && File.Exists(foreign));
        if (OperatingSystem.IsWindows()) Assert.True(File.Exists(open)); // other systems allow deleting open files
    }

    [Fact]
    public async Task A_draft_that_cannot_be_written_is_reported_without_its_location()
    {
        File.WriteAllText(DraftFolder, ""); // a file is in the place of the folder
        var response = await SaveDraft("a.md", new { content = "x" });
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.DoesNotContain(Path.GetFileName(_temp), await Text(response, "error"));
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public async Task Search_gives_the_line_of_each_match(string eol)
    {
        Write("a.md", string.Join(eol, "---", "t: 1", "---", "needle", "", "x needle"));
        Write("needle.md", "x");
        var hits = (await Get("/api/search?q=needle")).GetProperty("hits").EnumerateArray()
            .Select(h => (h.GetProperty("path").GetString(), h.GetProperty("line").GetInt32()));
        Assert.Equal([("a.md", 4), ("a.md", 6), ("needle.md", 0)], hits);
    }

    [Fact]
    public async Task Search_by_name_puts_names_before_paths_and_ignores_content()
    {
        Write("a.md", "work notes");
        Write("work/notes.md", "x");
        async Task<(List<string?> Paths, bool Incomplete)> Names(string query)
        {
            var result = await Get($"/api/search?names=true&q={Uri.EscapeDataString(query)}");
            return ([.. result.GetProperty("hits").EnumerateArray().Select(h => h.GetProperty("path").GetString())], result.GetProperty("incomplete").GetBoolean());
        }

        var (paths, incomplete) = await Names("K/NOT");
        Assert.Equal(["work/notes.md"], paths);
        Assert.False(incomplete);

        for (var i = 0; i < 49; i++) Write($"archive-notes/{i}.md", "x");
        (paths, incomplete) = await Names("notes");
        Assert.Equal((50, "work/notes.md", false), (paths.Count, paths[0], incomplete));

        for (var i = 49; i < 60; i++) Write($"archive-notes/{i}.md", "x");
        (paths, incomplete) = await Names("notes");
        Assert.Equal((50, "work/notes.md", true), (paths.Count, paths[0], incomplete));

        for (var i = 0; i < 60; i++) Write($"many/common{i}.md", "x");
        (paths, incomplete) = await Names("common");
        Assert.Equal((50, true), (paths.Count, incomplete));
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public async Task Rendered_blocks_carry_their_source_lines(string eol)
    {
        string[] lines =
        [
            "---", "title: x", "---",      // 1-3
            "# Heading", "",               // 4
            "para", "graph[^1]", "",       // 6-7
            "- one", "- two", "",          // 9-10
            "> quote", "",                 // 12
            "| h1 | h2 |", "|---|---|", "| c1 | c2 |", "", // 14-16
            "```js", "code", "```", "",    // 18-20
            "```mermaid", "graph TD", "```", "", // 22-24
            "$$", "x^2", "$$", "",         // 26-28
            "***", "",                     // 30
            "::: box", "inside", ":::", "", // 32-34
            "[^1]: note", "",              // 36
            "<b>raw</b>", "",
            "[ref]: https://example.com", "",
            "two line", "title", "===", "", // 42-44
            "~~~", "never", "closed",      // 46-48
        ];
        var response = await _http.PostAsJsonAsync("/api/render", new { content = string.Join(eol, lines) });
        var html = await Text(response, "html");

        // The opening tag of each block, with the text right after it.
        void Has(string tag, int line, int end, string text = "") =>
            Assert.Matches($"<{tag}(?= )(?=[^>]* data-line=\"{line}\")(?=[^>]* data-end=\"{end}\")[^>]*>\\s*{Regex.Escape(text)}", html);
        Has("h1", 4, 4, "Heading");
        Has("p", 6, 7, "para");
        Has("ul", 9, 10);
        Has("li", 9, 9, "one");
        Has("li", 10, 10, "two");
        Has("blockquote", 12, 12);
        Has("p", 12, 12, "quote");
        Has("table", 14, 16);
        Has("tr", 14, 14);
        Has("tr", 16, 16);
        Has("th", 14, 14, "h1");
        Has("td", 16, 16, "c2");
        Has("code", 18, 20, "code");
        Has("div", 22, 24, "graph TD");
        Has("div", 26, 28);
        Has("hr", 30, 30);
        Has("div", 32, 34);
        Has("p", 36, 36, "note");
        Has("h1", 42, 44, "two line");
        Has("code", 46, 48, "never");
        Assert.Contains("<b>raw</b>", html);
    }

    [Fact]
    public async Task Documents_cannot_set_their_own_source_lines()
    {
        const string content = """
            # Heading {data-line=99 #id .kept}

            {data-line=99 DATA-END=99}
            text **bold**{Data-Line=99} [link](x){data-line=99} ![image](x.png){data-end=99} `code`{data-line=99}

            {data-line=99}
            - item

            ```js {data-line=99 title=kept}
            code
            ```

            {data-line=99}
            | a |
            |---|
            | b |
            """;
        var html = await Text(await _http.PostAsJsonAsync("/api/render", new { content }), "html");
        Assert.DoesNotContain("99", html);
        Assert.Contains("class=\"kept\"", html);
        Assert.Contains("title=\"kept\"", html);
        Assert.All(Regex.Matches(html, "<[^>]*>"), tag => Assert.True(Regex.Count(tag.Value, "data-line", RegexOptions.IgnoreCase) <= 1, tag.Value));
        Assert.Matches("<h1[^>]* data-line=\"1\"", html);
    }

    [Fact]
    public async Task No_route_deletes_a_document()
    {
        var path = Write("a.md", "x");
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await _http.DeleteAsync(FileUrl("a.md"))).StatusCode);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await _http.DeleteAsync("/api/entries?path=a.md")).StatusCode);
        Assert.True(File.Exists(path));
    }
}
