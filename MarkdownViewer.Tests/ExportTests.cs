using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace MarkdownViewer.Tests;

/// <summary>The export module on its own, with a simple render function instead of the one in app.js.</summary>
public sealed class ExportTests : BrowserHarness
{
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

    // Everything here calls ran() if it is allowed to. The refresh waits an hour, or it would act on the app itself.
    private const string Hostile = """
        <div>
        <script>ran('script')</script>
        <img alt="broken" src="data:image/png;base64,AAAA" onerror="ran('onerror')">
        <svg width="10" height="10" onload="ran('svg onload')"><script>ran('svg script')</script></svg>
        <iframe srcdoc="<script>parent.ran('iframe')</script>"></iframe>
        <div><template shadowrootmode="open"><script>ran('shadow root')</script></template></div>
        <a href=" java&#10;script:ran('link')">link</a>
        <svg><a xlink:href="javascript:ran('svg link')"><text>x</text></a></svg>
        <svg><a><set attributeName="href" to="javascript:ran('set')"/></a></svg>
        <form action="javascript:ran('form')"><button>send</button></form>
        <meta http-equiv="refresh" content="3600;url=https://example.invalid/">
        <object data="x"></object><embed src="x"><base href="https://example.invalid/">
        <video src="x"></video><audio src="x"></audio>
        <noscript><p title="</noscript><script>ran('noscript')</script>"></p></noscript>
        <p id="kept" style="position:fixed;inset:0">kept</p>
        </div>
        """;

    private const string Finished = "window.exporting === 0";

    private string Downloads => Path.Combine(Root, "downloads");

    /// <summary>Starts an export in the page. `window.exporting` counts those not finished, `window.toasts` is what the last one reported.</summary>
    private async Task Export(string function, string markdown, string name = "a.md", string render = "(container, html) => { container.innerHTML = html; }")
    {
        if (await Js("location.hash") != "#open=a.md") await Open("a.md");
        await Send("Browser.setDownloadBehavior", new { behavior = "allow", downloadPath = Downloads });
        await Js($$"""
            window.toasts = [], window.exporting = (window.exporting ?? 0) + 1, import("/js/export.js").then((m) => m.{{function}}({
              markdown: {{JsonSerializer.Serialize(markdown)}}, path: "sub/doc.md", name: {{JsonSerializer.Serialize(name)}},
              renderProse: async (container, html, options) => { window.options = options; await ({{render}})(container, html); },
              toast: (message, isError) => window.toasts.push(message),
            })).then(() => window.exporting--)
            """);
    }

    private async Task<string> ExportedFile(string markdown, string name = "a.md")
    {
        await Export("exportHtml", markdown, name);
        await Until(Finished);
        for (var i = 0; i < 100; i++)
        {
            var file = Directory.Exists(Downloads) ? Directory.GetFiles(Downloads, "*.html").SingleOrDefault() : null;
            if (file is not null && new FileInfo(file).Length > 0) return file;
            await Task.Delay(50);
        }
        throw new Xunit.Sdk.XunitException($"Nothing was downloaded. {await Js("window.toasts.join()")}");
    }

    /// <summary>Opens a page from disk, clicks everything in it, and returns what ran.</summary>
    private async Task<string> WhatRuns(string html)
    {
        var file = Path.Combine(Root, $"{Guid.NewGuid():N}.html");
        File.WriteAllText(file, html);
        // Defined from outside the page, or a script the CSP let through would fail unnoticed.
        await Send("Page.addScriptToEvaluateOnNewDocument", new { source = "window.log = []; window.ran = (what) => window.log.push(what);" });
        await Send("Page.navigate", new { url = new Uri(file).AbsoluteUri });
        await Until($"location.href.endsWith('{Path.GetFileName(file)}') && document.readyState === 'complete'");
        await Js("document.querySelectorAll('a, button').forEach((el) => el.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true })))");
        await Task.Delay(500); // give it the chance to run
        Assert.EndsWith(Path.GetFileName(file), await Js("location.href"));
        return await Js("log.sort().join()");
    }

    private static string WithoutCsp(string html)
    {
        var result = Regex.Replace(html, "<meta http-equiv=\"Content-Security-Policy\"[^>]*>", "");
        Assert.NotEqual(html, result);
        return result;
    }

    [EdgeFact]
    public async Task An_exported_file_shows_the_document_without_the_app()
    {
        File.WriteAllBytes(Path.Combine(Root, "pic.png"), Png);
        await Open("a.md");
        await Js("document.documentElement.dataset.theme = 'dark'");
        var file = await ExportedFile("""
            # Title

            | a | b |
            |---|---|
            | 1 | 2 |

            <picture><source srcset="dark.png"><img id="here" src="/api/asset?path=pic.png" srcset="big.png 2x"></picture>
            <img id="gone" src="/api/asset?path=missing.png" alt="A missing picture">
            <img id="text" src="/api/file?path=a.md" alt="Not a picture">
            <img id="web" src="https://example.invalid/x.png">
            <a class="heading-anchor" href="#title">#</a>
            """, "My notes.v2.md");

        Assert.Equal("My notes.v2.html", Path.GetFileName(file));
        Assert.Equal("""{"basePath":"sub/doc.md","theme":"light","mathOutput":"mathml"}""", await Js("JSON.stringify(window.options)"));
        Assert.Equal("Exported without 2 images that could not be read.", await Js("window.toasts.join()"));
        Assert.Equal("0", await Js("document.querySelectorAll('.export').length"));
        Assert.Equal("dark", await Js("document.documentElement.dataset.theme"));
        Assert.StartsWith(
            "<!doctype html>\n<html><head><meta charset=\"utf-8\"><meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; " +
            "img-src data: https: http:; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'\">", File.ReadAllText(file));

        await Send("Page.navigate", new { url = new Uri(file).AbsoluteUri });
        await Until("location.protocol === 'file:' && document.readyState === 'complete'");
        Assert.Equal("My notes.v2", await Js("document.title"));
        Assert.Equal("Title", await Js("document.querySelector('h1').textContent"));
        Assert.Equal("1", await Js("document.querySelector('#here').naturalWidth"));
        Assert.Equal("false false", await Js("document.querySelector('#gone').hasAttribute('src') + ' ' + document.querySelector('#text').hasAttribute('src')"));
        Assert.Equal("https://example.invalid/x.png", await Js("document.querySelector('#web').src"));
        Assert.Equal("collapse", await Js("getComputedStyle(document.querySelector('table')).borderCollapse"));
        Assert.Equal("rgb(253, 251, 247)", await Js("getComputedStyle(document.body).backgroundColor"));
        Assert.Equal("0", await Js("document.querySelectorAll('.heading-anchor, [inert]').length"));
        Assert.Equal("true", await Js("document.querySelector('.export').getBoundingClientRect().left >= 0"));
    }

    [EdgeFact]
    public async Task The_csp_of_an_exported_file_stops_scripts_without_the_removal()
    {
        var html = File.ReadAllText(await ExportedFile("text"));
        // The same file as if nothing had been removed.
        html = html.Replace("</body>", Hostile + "</body>");

        Assert.Equal("form,iframe,link,noscript,onerror,script,set,shadow root,svg link,svg onload,svg script", await WhatRuns(WithoutCsp(html)));
        Assert.Equal("", await WhatRuns(html));
    }

    [EdgeFact]
    public async Task The_removal_stops_scripts_without_the_csp()
    {
        var html = File.ReadAllText(await ExportedFile(Hostile, "x</title><script>ran('title')</script>.md"));

        Assert.Equal("", await WhatRuns(WithoutCsp(html)));
        Assert.Equal("kept", await Js("document.querySelector('#kept').textContent"));
        Assert.Equal("0", await Js("document.querySelectorAll('.export :is(script, iframe, object, embed, base, form, meta, video, audio, template, noscript, set), [onerror], [onload]').length"));
        Assert.Equal("", await WhatRuns(html));
    }

    [EdgeFact]
    public async Task Printing_waits_for_lazy_images_and_restores_the_page()
    {
        var gate = new TaskCompletionSource();
        await using var slow = WebApplication.Create();
        slow.Urls.Add("http://127.0.0.1:0");
        slow.MapGet("/slow.png", async () => { await gate.Task; return Results.Bytes(Png, "image/png"); });
        await slow.StartAsync();

        await Open("a.md");
        await Js("""
            document.documentElement.dataset.theme = "dark", window.prints = [], window.print = () => {
              const box = document.querySelector(".export");
              window.prints.push([...box.querySelectorAll("img")].map((img) => img.complete && img.naturalWidth).join() +
                ` ${document.documentElement.dataset.theme} ${document.fonts.status} ${box.inert}`);
            }
            """);
        var url = $"{slow.Urls.First()}/slow.png";
        await Export("exportPdf",
            $"<p style=\"height:9000px\">x</p>\n\n<img loading=\"lazy\" src=\"{url}\"> <img src=\"/api/asset?path=missing.png\"> <p style=\"position:fixed;inset:0;z-index:999\" id=\"cover\">x</p>");
        await Until("document.querySelectorAll('.export img').length === 2");
        await Task.Delay(500);
        Assert.Equal("0", await Js("window.prints.length"));
        Assert.Equal("false", await Js("!!document.elementFromPoint(20, 20).closest('.export')"));
        Assert.Equal("dark", await Js("document.documentElement.dataset.theme"));

        gate.SetResult();
        await Until(Finished);
        Assert.Equal("1,0 light loaded false", await Js("window.prints.join()"));
        Assert.Equal("{\"basePath\":\"sub/doc.md\",\"theme\":\"light\"}", await Js("JSON.stringify(window.options)"));

        // Cancelled or finished; a second event changes nothing.
        const string state = "document.documentElement.dataset.theme + document.querySelectorAll('.export').length + document.querySelectorAll('head > style').length";
        Assert.Equal("light11", await Js(state));
        await Js("window.dispatchEvent(new Event('afterprint'))");
        Assert.Equal("dark00", await Js(state));
        await Js("document.documentElement.dataset.theme = 'sepia', window.dispatchEvent(new Event('afterprint')), document.body.click()");
        Assert.Equal("sepia00", await Js(state));

        // A browser that reports nothing.
        await Export("exportPdf", "text");
        await Until(Finished);
        Assert.Equal("light11", await Js(state));
        await Js("document.body.dispatchEvent(new KeyboardEvent('keydown', { key: 'a', bubbles: true }))");
        Assert.Equal("sepia00", await Js(state));

        await Js("window.print = () => { throw new Error('no printer'); }");
        await Export("exportPdf", "text");
        await Until(Finished);
        Assert.Equal("sepia00", await Js(state));
        Assert.Equal("Could not export: no printer", await Js("window.toasts.join()"));
    }

    [EdgeFact]
    public async Task Printing_stops_waiting_after_ten_seconds()
    {
        await using var never = WebApplication.Create();
        never.Urls.Add("http://127.0.0.1:0");
        never.MapGet("/never.png", (HttpContext context) => Task.Delay(Timeout.Infinite, context.RequestAborted));
        await never.StartAsync();

        await Open("a.md");
        await Js("""
            window.prints = 0, window.print = () => window.prints++, window.realTimeout = window.setTimeout,
            window.setTimeout = (fn, ms, ...args) => window.realTimeout(fn, ms === 10000 ? 100 : ms, ...args)
            """);
        await Export("exportPdf", $"<img src=\"{never.Urls.First()}/never.png\">");
        await Until(Finished);
        Assert.Equal("1 Some images may be missing.", await Js("window.prints + ' ' + window.toasts.join()"));
    }

    [EdgeFact]
    public async Task Failures_are_reported_and_leave_nothing_behind()
    {
        await Export("exportHtml", "text", render: "() => { throw new Error('broken'); }");
        await Until(Finished);
        Assert.Equal("Could not export: broken", await Js("window.toasts.join()"));
        Assert.Equal("0", await Js("document.querySelectorAll('.export').length"));

        await Js("window.print = () => {}");
        await Export("exportPdf", "text", render: "() => new Promise((go) => { window.finish = go; })");
        await Until("!!window.finish");
        await Export("exportHtml", "text");
        await Until("window.exporting === 1");
        Assert.Equal("Another export is still running.", await Js("window.toasts.join()"));
        await Js("window.finish()");
        await Until(Finished);
    }

    [EdgeFact]
    public async Task A_long_document_prints_on_as_many_pages_as_it_needs()
    {
        await Open("a.md");
        await Js("document.documentElement.dataset.theme = 'dark', window.print = () => {}");
        var parts = string.Concat(Enumerable.Range(1, 60).Select(i => $"## Part {i}\n\n{string.Concat(Enumerable.Repeat("Some text to fill the page. ", 40))}\n\n"));
        var code = "```\n" + string.Concat(Enumerable.Range(1, 150).Select(i => $"line {i}\n")) + "```\n";
        await Export("exportPdf", parts + code);
        await Until(Finished);

        await Send("Emulation.setEmulatedMedia", new { media = "print" });
        Assert.Equal("none", await Js("getComputedStyle(document.querySelector('.app')).display"));
        Assert.Equal("rgb(28, 26, 21)", await Js("getComputedStyle(document.querySelector('.export h2')).color"));
        Assert.Equal("rgb(255, 255, 255)", await Js("getComputedStyle(document.body).backgroundColor"));
        await Send("Emulation.setEmulatedMedia", new { media = "" });

        var reply = await Send("Page.printToPDF", new { generateDocumentOutline = true });
        var pdf = Convert.FromBase64String(reply.GetProperty("data").GetString()!);
        var text = Encoding.Latin1.GetString(pdf);
        var pages = Regex.Count(text, @"/Type\s*/Page\b");
        Assert.InRange(pages, 12, 30);
        Assert.Contains("(Part 60)", text); // in the outline
        Assert.Equal("0", await Js("document.querySelectorAll('.export').length")); // the browser itself reported the end
    }
}
