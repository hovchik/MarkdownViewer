using System.Diagnostics;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Xunit;

namespace MarkdownViewer.Tests;

/// <summary>Skips a test on machines without Microsoft Edge, which drives the browser tests.</summary>
public sealed class EdgeFactAttribute : FactAttribute
{
    public static readonly string Edge = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", "msedge.exe");

    public EdgeFactAttribute()
    {
        if (!File.Exists(Edge)) Skip = "Microsoft Edge is not installed.";
    }
}

/// <summary>Runs the real page in headless Edge, controlled through its DevTools protocol.</summary>
public sealed class BrowserTests : IAsyncLifetime
{
    // Stands in for the desktop window (which reads "dirty") and for the user answering confirm().
    private const string Setup = """
        window.chrome ??= {};
        window.chrome.webview = { postMessage: (m) => { if (m.type === "dirty") window.hostDirty = m.value; } };
        window.confirm = () => { window.asked = (window.asked ?? 0) + 1; return window.answer; };
        """;

    private readonly string _temp = Directory.CreateTempSubdirectory("mdviewer-ui-").FullName;
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(60));
    private readonly ClientWebSocket _socket = new();
    private WebApplication _app = null!;
    private Process? _edge;
    private int _lastId;

    private string Root => Path.Combine(_temp, "ws");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Path.Combine(Root, "sub"));
        File.WriteAllText(Path.Combine(Root, "a.md"), "# One\r\n\r\ntext\r\n");
        File.WriteAllText(Path.Combine(Root, "sub", "b.md"), "# Bee\n");
        File.WriteAllText(Path.Combine(Root, "hostile.md"),
            "# Hostile\n\n<meta http-equiv=\"refresh\" content=\"0;url=/gone\">\n\n<style>.sidebar{display:none}</style>\n\n" +
            "<div id=\"cover\" style=\"position:fixed;inset:0;z-index:999\"></div>\n");

        _app = AppHost.Build([], Root, "http://127.0.0.1:0", ApiTests.WebProject());
        await _app.StartAsync();

        var profile = Path.Combine(_temp, "edge");
        _edge = Process.Start(EdgeFactAttribute.Edge,
            ["--headless=new", "--remote-debugging-port=0", "--no-first-run", "--disable-gpu", $"--user-data-dir={profile}", "about:blank"]);

        var portFile = Path.Combine(profile, "DevToolsActivePort");
        string[] lines = [];
        while (lines.Length < 2)
        {
            await Task.Delay(100, _timeout.Token);
            try { lines = File.ReadAllLines(portFile); } catch (IOException) { /* not written yet */ }
        }

        using var http = new HttpClient();
        var pages = await http.GetFromJsonAsync<JsonElement>($"http://127.0.0.1:{lines[0]}/json");
        var page = pages.EnumerateArray().First(p => p.GetProperty("type").GetString() == "page");
        await _socket.ConnectAsync(new Uri(page.GetProperty("webSocketDebuggerUrl").GetString()!), _timeout.Token);

        await Send("Page.enable", new { });
        await Send("Page.addScriptToEvaluateOnNewDocument", new { source = Setup });
    }

    public async Task DisposeAsync()
    {
        _socket.Dispose();
        if (_edge is not null)
        {
            _edge.Kill(entireProcessTree: true);
            await _edge.WaitForExitAsync();
            _edge.Dispose();
        }
        await _app.DisposeAsync();
        for (var attempt = 0; ; attempt++)
        {
            try { Directory.Delete(_temp, recursive: true); return; }
            catch (Exception e) when (attempt < 20 && e is IOException or UnauthorizedAccessException) { await Task.Delay(100); }
        }
    }

    private async Task<JsonElement> Send(string method, object @params)
    {
        var id = ++_lastId;
        await _socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { id, method, @params }), WebSocketMessageType.Text, true, _timeout.Token);
        while (true)
        {
            using var message = new MemoryStream();
            var buffer = new byte[16384];
            WebSocketReceiveResult part;
            do
            {
                part = await _socket.ReceiveAsync(buffer, _timeout.Token);
                message.Write(buffer, 0, part.Count);
            } while (!part.EndOfMessage);

            var json = JsonSerializer.Deserialize<JsonElement>(message.ToArray());
            if (json.TryGetProperty("id", out var replyTo) && replyTo.GetInt32() == id) return json.GetProperty("result");
        }
    }

    private async Task<string> Js(string expression)
    {
        var reply = await Send("Runtime.evaluate", new { expression = $"String({expression})", awaitPromise = true });
        Assert.False(reply.TryGetProperty("exceptionDetails", out var error), error.ToString());
        return reply.GetProperty("result").GetProperty("value").GetString()!;
    }

    private async Task Until(string condition)
    {
        var limit = Stopwatch.StartNew();
        while (await Js(condition) != "true")
        {
            Assert.True(limit.Elapsed < TimeSpan.FromSeconds(10), $"Timed out waiting for: {condition}");
            await Task.Delay(50);
        }
    }

    private async Task Open(string path)
    {
        await Send("Page.navigate", new { url = $"{_app.Urls.First()}/#open={Uri.EscapeDataString(path)}" });
        await Until($"document.title.startsWith('{Path.GetFileName(path)}')");
    }

    private async Task EditAndType()
    {
        await Js("document.querySelector('#edit-toggle-btn').click()");
        await Until("!!document.querySelector('.CodeMirror')");
        await Js("document.querySelector('.CodeMirror').CodeMirror.replaceRange('X', { line: 0, ch: 5 })");
        Assert.Equal("true", await Js("window.hostDirty"));
    }

    [EdgeFact]
    public async Task Edits_survive_cancel_and_save_keeps_line_endings()
    {
        await Open("a.md");
        await EditAndType();

        await Js("window.answer = false");
        await Js("document.querySelector('#edit-toggle-btn').click()");
        Assert.Equal("1", await Js("window.asked"));
        Assert.Equal("# OneX", await Js("document.querySelector('.CodeMirror').CodeMirror.getLine(0)"));

        await Js("document.querySelector('#save-btn').click()");
        await Until("window.hostDirty === false");
        Assert.Equal("# OneX\r\n\r\ntext\r\n", File.ReadAllText(Path.Combine(Root, "a.md")));
    }

    [EdgeFact]
    public async Task Discarding_from_the_window_removes_the_edits_from_the_screen()
    {
        await Open("a.md");
        await EditAndType();

        // What MainWindow does when the file being edited is opened again.
        await Js("window.dispatchEvent(new Event('discard-changes'))");
        await Until("!document.querySelector('.CodeMirror')");
        Assert.Equal("false", await Js("window.hostDirty"));

        // Opening something that fails keeps the editor, so its edits must count as unsaved again.
        await EditAndType();
        await Js("window.dispatchEvent(new Event('discard-changes')), location.hash = '#open=missing.md'");
        await Until("document.querySelector('#toast').textContent.includes('not found')");
        Assert.Equal("true", await Js("window.hostDirty"));
    }

    [EdgeFact]
    public async Task A_document_cannot_navigate_or_cover_the_app()
    {
        await Open("hostile.md");
        await Task.Delay(500); // give a refresh the chance to happen
        Assert.StartsWith("#open=hostile.md", await Js("location.hash"));
        Assert.Equal("flex", await Js("getComputedStyle(document.querySelector('.sidebar')).display"));
        Assert.Equal("false", await Js("!!document.elementFromPoint(20, 20).closest('#cover')"));
    }

    [EdgeFact]
    public async Task Folders_that_were_not_scanned_load_when_opened()
    {
        // The state a very large workspace starts in.
        await Send("Page.addScriptToEvaluateOnNewDocument", new { source = """
            const realFetch = window.fetch;
            window.fetch = async (url, options) => url !== "/api/tree" ? realFetch(url, options)
              : new Response(JSON.stringify({ name: "ws", path: "", type: "dir", children: [{ name: "sub", path: "sub", type: "dir", children: null }] }));
            """ });
        await Open("sub/b.md");
        await Until("document.querySelector('.tree-row.is-active')?.dataset.path === 'sub/b.md'");

        await Js("document.querySelector('.tree-row').click()");
        await Until("document.querySelectorAll('.tree-row').length === 1");
        await Js("document.querySelector('.tree-row').click()");
        await Until("document.querySelectorAll('.tree-row').length === 2");
    }
}
