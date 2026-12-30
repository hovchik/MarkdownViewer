using System.Net;
using Microsoft.AspNetCore.Builder;
using Xunit;

namespace MarkdownViewer.Tests;

/// <summary>QA plan, group B: one tab per file, the leave warning, and exports that meet a theme or an outside change.</summary>
public sealed class HardeningTests : FileActionHarness
{
    private string Downloads => Path.Combine(Root, "downloads");

    private async Task ChooseExport(string format)
    {
        await Send("Browser.setDownloadBehavior", new { behavior = "allow", downloadPath = Downloads });
        await Js($"document.querySelector('#export-btn').click(), document.querySelector('[data-format={format}]').click()");
    }

    [EdgeFact]
    public async Task TC9_Another_letter_case_in_the_address_opens_no_second_tab()
    {
        if (!OperatingSystem.IsWindows()) return; // elsewhere A.MD is another file
        await Start("a.md");
        await EditAndType();

        await Js("location.hash = '#open=A.MD'");
        await Until("window.requests.some((r) => r.includes('path=A.MD'))"); // it was looked up, not ignored
        await Until("location.hash === '#open=a.md'");
        Assert.Equal("a.md*!", await Js(Tabs));
        Assert.Equal("# OneX", await Js($"{Editor}.getLine(0)"));
        Assert.Equal("undefined", await Js("window.asked"));
    }

    [EdgeFact]
    public async Task TC9_A_folder_can_be_neither_renamed_nor_deleted()
    {
        await Start("a.md");
        await Until("!!window.row('sub')");
        const string buttons = ".closest('li').querySelectorAll(':scope > .tree-file__actions button, :scope > .tree-row button').length";
        Assert.Equal("2 0", await Js($"window.row('a.md'){buttons} + ' ' + window.row('sub'){buttons}"));

        // The same keys on a file do ask, so silence on the folder means something.
        await Js("window.newPath = null, window.answer = false, window.press('a.md', 'F2'), window.press('a.md', 'Delete')");
        await Until("window.preset === 'a.md' && window.asked === 1");

        await Js("window.preset = null, window.asked = 0, window.answer = true, window.newPath = 'other', window.requests.length = 0");
        await Js("window.press('sub', 'F2'), window.press('sub', 'Delete')");
        await Task.Delay(500); // give it the chance to act
        Assert.Equal("null 0 0 false", await Js("window.preset + ' ' + window.asked + ' ' + window.sent.length + ' ' + window.requests.some((r) => r.includes('/entries'))"));
        Assert.True(File.Exists(FilePath("sub/b.md")));
    }

    [EdgeFact]
    public async Task TC10_Leaving_warns_until_the_last_unsaved_tab_is_gone()
    {
        const string state = "!window.dispatchEvent(new Event('beforeunload', { cancelable: true })) + ' ' + window.hostDirty";
        await Start("a.md");
        await EditAndType();
        await Js("location.hash = '#open=sub%2Fb.md'");
        await Until($"({Tabs}) === 'a.md* b.md!'");
        await EditAndType();
        Assert.Equal("a.md* b.md*!", await Js(Tabs));
        Assert.Equal("true true", await Js(state));

        await Save();
        await Until($"({Tabs}) === 'a.md* b.md!'");
        Assert.Equal("true true", await Js(state)); // a hidden tab counts

        await Js("window.answer = true, document.querySelector('.tab__close').click()");
        await Until($"({Tabs}) === 'b.md!'");
        Assert.Equal("1", await Js("window.asked"));
        Assert.Equal("false false", await Js(state));
    }

    [EdgeFact]
    public async Task TC16_A_pdf_from_a_dark_theme_has_the_colours_of_the_light_one()
    {
        Write("all.md", "# All\n\n```js\nconst x = 1;\n```\n\n```mermaid\nflowchart LR\n  A[Start] --> B[End]\n```\n");
        await Start("all.md");
        await Js("""
            window.colours = (root) => [[".mermaid .node rect", "fill"], [".hljs-keyword", "color"], ["h1", "color"]]
              .map(([selector, property]) => getComputedStyle(document.querySelector(`${root} ${selector}`))[property]).join(" "),
            window.print = () => { window.printed = `${document.documentElement.dataset.theme} ${window.colours(".export")}`; }
            """);

        foreach (var theme in new[] { "dark", "slate" })
        {
            await Js($"document.querySelector('[data-theme-id={theme}]').click()");
            await Until("document.querySelector('.doc .mermaid .node rect') !== null && document.querySelector('.doc .hljs-keyword') !== null"
                + " && getComputedStyle(document.querySelector('.doc .mermaid .node rect')).fill === 'rgb(31, 32, 32)'");
            await Task.Delay(500); // the colours of the text fade to the new theme
            var before = await Js("window.colours('.doc')");

            await Js("window.printed = null");
            await ChooseExport("pdf");
            await Until("window.printed !== null");
            // Mermaid's default theme, github.min.css, and --fg of the light theme.
            Assert.Equal("light rgb(236, 236, 255) rgb(215, 58, 73) rgb(28, 26, 21)", await Js("window.printed"));

            await Js("window.dispatchEvent(new Event('afterprint'))");
            await Task.Delay(500);
            Assert.Equal($"{theme} 0", await Js("document.documentElement.dataset.theme + ' ' + document.querySelectorAll('.export').length"));
            Assert.Equal(before, await Js("window.colours('.doc')"));
        }
    }

    [EdgeFact]
    public async Task TC17_An_export_keeps_the_text_that_was_on_screen_when_it_was_chosen()
    {
        await Start("a.md");
        await Js("window.hold = (url) => url === '/api/render'");
        await ChooseExport("html");
        await Until("window.held.length === 1");

        Write("a.md", "# Two\r\n\r\nnew text\r\n");
        await Until($"{Panel}.querySelector('.prose h1').textContent.includes('Two')");
        await Js("window.hold = null, window.release()");

        string[] files = [];
        for (var i = 0; i < 100 && files.Length == 0; i++)
        {
            await Task.Delay(50);
            if (Directory.Exists(Downloads)) files = [.. Directory.GetFiles(Downloads, "*.html").Where(f => new FileInfo(f).Length > 0)];
        }
        var html = File.ReadAllText(Assert.Single(files));
        Assert.Contains(">One</h1>", html);
        Assert.DoesNotContain("new text", html);
        Assert.Contains("Two", await Js($"{Panel}.querySelector('.prose h1').textContent"));
        Assert.Equal("0", await Js("document.querySelectorAll('.export').length"));
    }
}

/// <summary>QA plan TC12: what protects the API from other websites is as it was before the ten features (commit 48c4b62).</summary>
public sealed class HeaderTests : IAsyncLifetime
{
    private const string Csp =
        "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src * data: blob:; media-src * data: blob:; " +
        "font-src 'self' data:; frame-src https:; connect-src 'self'; object-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

    private readonly string _temp = Directory.CreateTempSubdirectory("mdviewer-head-").FullName;
    private WebApplication _app = null!;
    private HttpClient _http = null!;

    public async Task InitializeAsync()
    {
        _app = AppHost.Build([$"--Drafts:Path={Path.Combine(_temp, "drafts")}"], Path.Combine(_temp, "ws"), "http://127.0.0.1:0", ApiTests.WebProject());
        await _app.StartAsync();
        _http = new HttpClient { BaseAddress = new Uri(_app.Urls.First()) };
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _app.DisposeAsync();
        Directory.Delete(_temp, recursive: true);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/api/tree")]
    [InlineData("/api/drafts")]
    [InlineData("/js/app.js")]
    public async Task TC12_Every_answer_has_the_security_headers(string url)
    {
        var response = await _http.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(Csp, Assert.Single(response.Headers.GetValues("Content-Security-Policy")));
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
    }

    [Theory]
    [InlineData("/api/draft?path=a.md", "PUT")]
    [InlineData("/api/entries/move", "POST")]
    public async Task TC12_Other_websites_may_not_call_the_new_routes(string url, string method)
    {
        var request = new HttpRequestMessage(HttpMethod.Options, url);
        request.Headers.Add("Origin", "https://evil.example");
        request.Headers.Add("Access-Control-Request-Method", method);
        request.Headers.Add("Access-Control-Request-Headers", "content-type");
        Assert.DoesNotContain((await _http.SendAsync(request)).Headers, h => h.Key.StartsWith("Access-Control-", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task TC12_Drafts_are_not_given_to_a_foreign_host_name()
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/drafts");
        request.Headers.Host = "evil.example";
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.SendAsync(request)).StatusCode);
    }
}
