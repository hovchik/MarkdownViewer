using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Xunit;

namespace MarkdownViewer.Tests;

/// <summary>Runs the real app on a free port against a temporary workspace folder.</summary>
public sealed class ApiTests : IAsyncLifetime
{
    private readonly string _temp = Directory.CreateTempSubdirectory("mdviewer-").FullName;
    private string _root = "";
    private WebApplication _app = null!;
    private HttpClient _http = null!;

    public async Task InitializeAsync()
    {
        _root = Path.Combine(_temp, "ws");
        // Forward slashes and a trailing separator, as a user may write it in appsettings.json.
        _app = AppHost.Build([], _root.Replace('\\', '/') + "/", "http://127.0.0.1:0", WebProject());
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
}
