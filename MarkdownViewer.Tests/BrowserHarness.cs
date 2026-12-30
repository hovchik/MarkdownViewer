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
public abstract class BrowserHarness : IAsyncLifetime
{
    // Stands in for the user answering confirm(), and for a slow server: the page gets no response
    // to a request that window.hold() picks until window.release() is called.
    private const string Setup = """
        window.confirm = (question) => { window.asked = (window.asked ?? 0) + 1; window.question = question; return window.answer; };
        window.held = [];
        window.release = () => window.held.splice(0).forEach((go) => go());
        const serverFetch = window.fetch;
        window.fetch = async (url, options) => {
          const wait = window.hold?.(url, options);
          const response = await serverFetch(url, options);
          if (wait) await new Promise((go) => window.held.push(go));
          return response;
        };
        """;

    // Stands in for the desktop window, which reads "dirty".
    private const string DesktopHost = """
        window.chrome ??= {};
        window.hostMessages = [];
        window.chrome.webview = { postMessage: (m) => { window.hostMessages.push(m.type); if (m.type === "dirty") window.hostDirty = m.value; } };
        """;

    /// <summary>Whether the page believes it runs inside the desktop window.</summary>
    protected virtual bool HasDesktopHost => true;

    private readonly string _temp = Directory.CreateTempSubdirectory("mdviewer-ui-").FullName;
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(60));
    private readonly ClientWebSocket _socket = new();
    private WebApplication _app = null!;
    private Process? _edge;
    private int _lastId;

    protected string Root => Path.Combine(_temp, "ws");
    protected string Drafts => Path.Combine(_temp, "drafts");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Path.Combine(Root, "sub"));
        File.WriteAllText(Path.Combine(Root, "a.md"), "# One\r\n\r\ntext\r\n");
        File.WriteAllText(Path.Combine(Root, "sub", "b.md"), "# Bee\n");
        File.WriteAllText(Path.Combine(Root, "hostile.md"),
            "# Hostile\n\n<meta http-equiv=\"refresh\" content=\"0;url=/gone\">\n\n<style>.sidebar{display:none}</style>\n\n" +
            "<div id=\"cover\" style=\"position:fixed;inset:0;z-index:999\"></div>\n");

        await StartServer();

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
        if (HasDesktopHost) await Send("Page.addScriptToEvaluateOnNewDocument", new { source = DesktopHost });
    }

    private async Task StartServer()
    {
        _app = AppHost.Build([$"--Drafts:Path={Drafts}"], Root, "http://127.0.0.1:0", ApiTests.WebProject());
        await _app.StartAsync();
    }

    /// <summary>Replaces the server while the page stays open. The next <see cref="Open"/> loads the page again, from the new one.</summary>
    protected async Task RestartServer()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        await StartServer();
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
        for (var attempt = 0; ; attempt++) // up to 30 s: on a busy computer Edge can hold its profile for a while
        {
            try { Directory.Delete(_temp, recursive: true); return; }
            catch (Exception e) when (attempt < 300 && e is IOException or UnauthorizedAccessException) { await Task.Delay(100); }
        }
    }

    protected async Task<JsonElement> Send(string method, object @params)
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

    protected async Task<string> Js(string expression)
    {
        var reply = await Send("Runtime.evaluate", new { expression = $"String({expression})", awaitPromise = true });
        Assert.False(reply.TryGetProperty("exceptionDetails", out var error), error.ToString());
        return reply.GetProperty("result").GetProperty("value").GetString()!;
    }

    protected async Task Until(string condition) =>
        Assert.True(await IsMet(condition, seconds: 10), $"Timed out waiting for: {condition}");

    private async Task<bool> IsMet(string condition, int seconds)
    {
        var limit = Stopwatch.StartNew();
        while (await Js(condition) != "true")
        {
            if (limit.Elapsed >= TimeSpan.FromSeconds(seconds)) return false;
            await Task.Delay(50);
        }
        return true;
    }

    protected Task Navigate(string hash = "") => Send("Page.navigate", new { url = $"{_app.Urls.First()}/{hash}" });

    protected async Task Open(string path)
    {
        await Navigate($"#open={Uri.EscapeDataString(path)}");
        // Before the page has loaded, a new address replaces the history entry instead of adding one.
        var loaded = $"document.readyState === 'complete' && document.title.startsWith('{Path.GetFileName(path)}')";
        if (await IsMet(loaded, seconds: 30)) return; // the first load can be slow on a busy computer
        Assert.Fail($"{path} did not open. The page shows: " + await Js(
            "JSON.stringify({ readyState: document.readyState, title: document.title, address: location.href, lastToast: document.querySelector('#toast')?.textContent })"));
    }

    protected async Task EditAndType()
    {
        await Js("document.querySelector('#edit-toggle-btn').click()");
        await Until("!!document.querySelector('.doc:not([hidden]) .CodeMirror')");
        await Js("document.querySelector('.doc:not([hidden]) .CodeMirror').CodeMirror.replaceRange('X', { line: 0, ch: 5 })");
        Assert.Equal("true", await Js("window.hostDirty"));
    }
}
