using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace MarkdownViewer.Tests;

/// <summary>Export through the menu, and the export module on its own with a simple render function instead of the one in app.js.</summary>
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
        return await Downloaded();
    }

    private async Task<string> Downloaded()
    {
        for (var i = 0; i < 100; i++)
        {
            var file = Directory.Exists(Downloads) ? Directory.GetFiles(Downloads, "*.html").SingleOrDefault() : null;
            if (file is not null && new FileInfo(file).Length > 0) return file;
            await Task.Delay(50);
        }
        throw new Xunit.Sdk.XunitException($"Nothing was downloaded. {await Js("window.toasts?.join() ?? document.querySelector('#toast').textContent")}");
    }

    /// <summary>Picks "html" or "pdf" in the menu of the app.</summary>
    private async Task ChooseExport(string format)
    {
        await Send("Browser.setDownloadBehavior", new { behavior = "allow", downloadPath = Downloads });
        await Js($"document.querySelector('#export-btn').click(), document.querySelector('[data-format={format}]').click()");
    }

    private async Task Press(string key, int code)
    {
        var text = key == "Enter" ? "\r" : "";
        await Send("Input.dispatchKeyEvent", new { type = "keyDown", key, windowsVirtualKeyCode = code, text });
        await Send("Input.dispatchKeyEvent", new { type = "keyUp", key, windowsVirtualKeyCode = code });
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

    [EdgeFact]
    public async Task The_menu_exports_a_document_as_it_looks_in_the_light_theme()
    {
        File.WriteAllBytes(Path.Combine(Root, "sub", "pic.png"), Png);
        File.WriteAllText(Path.Combine(Root, "sub", "all.md"), """
            # All

            ```js
            const x = "text";
            ```

            Inline $a^2$.

            ```mermaid
            flowchart LR
              A[Start] --> B[End]
            ```

            | a | b |
            |---|---|
            | 1 | 2 |

            ![A picture](pic.png)
            """);
        await Open("sub/all.md");
        await Js("document.querySelector('[data-theme-id=dark]').click()");
        const string fill = "getComputedStyle(document.querySelector('.mermaid .node rect')).fill";
        await Until($"!!document.querySelector('.mermaid .node rect') && {fill} === 'rgb(31, 32, 32)'");

        await ChooseExport("html");
        var file = await Downloaded();
        Assert.Equal("all.html", Path.GetFileName(file));
        Assert.Equal("dark rgb(31, 32, 32) 0", await Js($"document.documentElement.dataset.theme + ' ' + {fill} + ' ' + document.querySelectorAll('.export').length"));

        await Send("Page.navigate", new { url = new Uri(file).AbsoluteUri });
        await Until("location.protocol === 'file:' && document.readyState === 'complete'");
        Assert.Equal("rgb(215, 58, 73)", await Js("getComputedStyle(document.querySelector('.hljs-keyword')).color"));
        Assert.Equal("true", await Js("!!document.querySelector('math msup') && !document.querySelector('.katex-html')"));
        Assert.Equal("rgb(236, 236, 255)", await Js(fill));
        Assert.Equal("StartEnd", await Js("[...document.querySelectorAll('.mermaid .nodeLabel')].map((el) => el.textContent).join('')"));
        Assert.Equal("2", await Js("document.querySelectorAll('tbody td').length"));
        Assert.Equal("data: 1", await Js("document.querySelector('img').src.slice(0, 5) + ' ' + document.querySelector('img').naturalWidth"));
        Assert.Equal("rgb(253, 251, 247)", await Js("getComputedStyle(document.body).backgroundColor"));
    }

    [EdgeFact]
    public async Task A_hostile_document_exported_from_the_menu_runs_nothing()
    {
        File.WriteAllText(Path.Combine(Root, "bad.md"), Hostile + """


            [link](javascript:ran('markdown')) $\href{javascript:ran('math')}{x}$

            ```mermaid
            flowchart LR
              A["<img src=x onerror=ran('label')>"] --> B
              click B href "javascript:ran('diagram')"
              click A call ran("callback")
            ```
            """);
        await Open("bad.md");
        await Until("!!document.querySelector('.mermaid svg') && !!document.querySelector('.katex')");
        await ChooseExport("html");
        var html = File.ReadAllText(await Downloaded());

        Assert.Equal("", await WhatRuns(html));
        Assert.Equal("kept true true", await Js("[document.querySelector('#kept').textContent, !!document.querySelector('.mermaid svg'), !!document.querySelector('.katex')].join(' ')"));
        Assert.Equal("", await WhatRuns(WithoutCsp(html)));
    }

    [EdgeFact]
    public async Task Exporting_unsaved_text_changes_nothing_and_survives_a_tab_switch()
    {
        File.WriteAllText(Path.Combine(Root, "long.md"), "# Long\n\n" + string.Concat(Enumerable.Repeat("text\n\n", 200)));
        await Open("long.md");
        await EditAndType();
        await Until("document.querySelector('.doc:not([hidden]) .prose h1')?.textContent.includes('X')");
        await Js("document.querySelector('.CodeMirror').CodeMirror.scrollTo(null, 1500)");
        await Until("document.querySelector('.editor-pane__preview').scrollTop > 0");
        await Task.Delay(300); // the synced scrolling comes to rest
        const string state = """
            JSON.stringify([document.querySelector('.CodeMirror').CodeMirror.getScrollInfo().top, document.querySelector('.editor-pane__preview').scrollTop,
              document.querySelector('.CodeMirror').CodeMirror.getValue().length, document.documentElement.dataset.theme, window.hostDirty,
              document.querySelector('#save-btn').disabled, document.querySelector('.tab__unsaved').hidden])
            """;
        var before = await Js(state);

        await Js("window.print = () => { window.printed = document.querySelector('.export h1').textContent; }");
        await ChooseExport("pdf");
        await Until("!!window.printed");
        Assert.Equal("LonXg", await Js("window.printed"));
        await Send("Page.printToPDF", new { });
        await Until("!document.querySelector('.export')");
        await Task.Delay(300);
        Assert.Equal(before, await Js(state));

        await Js("window.hold = (url) => url === '/api/render'");
        await ChooseExport("html");
        await Until("window.held.length === 1");
        await Js("location.hash = '#open=sub%2Fb.md'");
        await Until("document.title.startsWith('b.md')");
        await Js("window.hold = null, window.release()");
        var file = await Downloaded();

        Assert.Equal("long.html", Path.GetFileName(file));
        Assert.Contains(">LonXg</h1>", File.ReadAllText(file));
        Assert.StartsWith("# Long\n", File.ReadAllText(Path.Combine(Root, "long.md")));
        await Js("document.querySelector('.tab__select').click()");
        await Until("document.title.startsWith('long.md')");
        await Task.Delay(300);
        Assert.Equal(before, await Js(state));
    }

    [EdgeFact]
    public async Task The_export_menu_works_by_keyboard_and_needs_a_document()
    {
        const string state = "[document.querySelector('#export-menu').hidden, document.querySelector('#export-btn').getAttribute('aria-expanded'), document.activeElement.textContent.trim() || document.activeElement.id].join()";
        await Navigate();
        await Until("document.readyState === 'complete' && !!document.querySelector('.tree-row')");
        Assert.Equal("true", await Js("document.querySelector('#export-btn').disabled"));

        await Open("a.md");
        await Js("window.print = () => { window.printed = true; }, document.querySelector('#export-btn').focus()");
        await Press("Enter", 13);
        Assert.Equal("false,true,HTML file", await Js(state));
        await Press("ArrowDown", 40);
        Assert.Equal("false,true,Print / PDF", await Js(state));
        await Press("ArrowDown", 40);
        Assert.Equal("false,true,HTML file", await Js(state));
        await Press("ArrowUp", 38);
        Assert.Equal("false,true,Print / PDF", await Js(state));
        await Press("Escape", 27);
        Assert.Equal("true,false,export-btn", await Js(state));
        await Press("Enter", 13);
        await Press("Tab", 9);
        Assert.Equal("true,false,theme-toggle-btn", await Js(state));

        await Js("document.querySelector('#export-btn').click(), document.querySelector('#theme-toggle-btn').click()");
        Assert.Equal("true false", await Js("document.querySelector('#export-menu').hidden + ' ' + document.querySelector('#theme-menu').hidden"));
        await Js("document.querySelector('#export-btn').click()");
        Assert.Equal("false true", await Js("document.querySelector('#export-menu').hidden + ' ' + document.querySelector('#theme-menu').hidden"));
        await Press("End", 35);
        await Press("Enter", 13);
        await Until("window.printed === true");

        await Js("document.querySelector('#export-btn').click(), document.dispatchEvent(new KeyboardEvent('keydown', { key: 'w', ctrlKey: true }))");
        await Until("document.querySelector('#export-btn').disabled");
        Assert.Equal("true", await Js("document.querySelector('#export-menu').hidden"));
    }

    [EdgeFact]
    public async Task A_printed_sequence_diagram_keeps_its_arrowheads()
    {
        File.WriteAllText(Path.Combine(Root, "seq.md"), "```mermaid\nsequenceDiagram\n  A->>B: Hi\n```\n");
        await Open("seq.md");
        await Until("!!document.querySelector('.mermaid marker')");
        await Js("""
            window.print = () => {
              const [, id] = document.querySelector(".export .messageLine0").getAttribute("marker-end").match(/#([^)"]+)/);
              window.printed = !!document.getElementById(id).closest(".export");
            }
            """);
        await ChooseExport("pdf");
        await Until("window.printed !== undefined");
        Assert.Equal("true", await Js("window.printed"));
    }
}
