using System.Diagnostics;
using System.Text.Json;
using Xunit;

namespace MarkdownViewer.Tests;

/// <summary>Helpers for renaming, deleting, pasting and dropping files.</summary>
public abstract class FileActionHarness : BrowserHarness
{
    // prompt() answers window.newPath. A delete or a dropped file is recorded, and only a test answers it.
    // paste() and drop() raise the events a browser raises, with files made here.
    private const string Helpers = """
        window.prompt = (question, preset) => { window.question = question; window.preset = preset; return window.newPath; };
        window.toasts = [];
        document.addEventListener("DOMContentLoaded", () => {
          new MutationObserver(() => window.toasts.push(document.querySelector("#toast").textContent))
            .observe(document.querySelector("#toast"), { childList: true });
        });
        window.requests = [];
        const harnessFetch = window.harnessFetch = window.fetch;
        window.fetch = (url, options) => {
          window.requests.push(`${options?.method ?? "GET"} ${url}`);
          return window.answerFor?.(url, options) ?? harnessFetch(url, options);
        };
        window.sent = [];
        if (window.chrome?.webview) {
          const post = window.chrome.webview.postMessage;
          window.chrome.webview.postMessage = (m) => { if (m.type === "delete") window.sent.push(m.path); post(m); };
          window.chrome.webview.postMessageWithAdditionalObjects = (m, files) =>
            window.sent.push(`${m.type}: ${[...files].map((f) => f.name).join()}`);
        }
        window.deleteResult = (path, deleted, error = null) =>
          window.dispatchEvent(new CustomEvent("delete-result", { detail: { path, deleted, error } }));

        const pixel = Uint8Array.from(atob("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg=="), (c) => c.charCodeAt(0));
        window.png = (name = "image.png") => new File([pixel], name, { type: "image/png" });
        const transfer = (files, text) => {
          const data = new DataTransfer();
          files.forEach((f) => data.items.add(f));
          if (text) data.setData("text/plain", text);
          return data;
        };
        window.paste = (files, text) => {
          const input = document.querySelector(".doc:not([hidden]) .CodeMirror textarea");
          input.focus();
          input.dispatchEvent(new ClipboardEvent("paste", { clipboardData: transfer(files, text), bubbles: true, cancelable: true }));
        };
        // Returns whether the page has handled the drop, so the browser does not open the file.
        window.drop = (selector, files, x = 0, y = 0) => !document.querySelector(selector).dispatchEvent(
          new DragEvent("drop", { dataTransfer: transfer(files), clientX: x, clientY: y, bubbles: true, cancelable: true }));
        window.row = (path) => document.querySelector(`.tree-row[data-path="${CSS.escape(path)}"]`);
        window.press = (path, key) => { window.row(path).focus(); window.row(path).dispatchEvent(new KeyboardEvent("keydown", { key, bubbles: true, cancelable: true })); };
        """;

    protected const string Panel = "document.querySelector('.doc:not([hidden])')";
    protected const string Editor = Panel + ".querySelector('.CodeMirror').CodeMirror";
    protected const string Focused = "document.activeElement.dataset.path";
    protected const string Tabs = """
        [...document.querySelectorAll('.tab')].map((t) => t.querySelector('.tab__name').textContent
          + (t.querySelector('.tab__unsaved').hidden ? '' : '*') + (t.classList.contains('is-active') ? '!' : '')).join(' ')
        """;

    protected string FilePath(string name) => Path.Combine(Root, name);

    protected void Write(string name, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath(name))!);
        File.WriteAllText(FilePath(name), text);
    }

    protected string[] Images(string folder = "") => [.. Directory.GetFiles(FilePath(folder), "*.png").Select(f => Path.GetFileName(f))];

    protected async Task Start(string path)
    {
        await Send("Page.addScriptToEvaluateOnNewDocument", new { source = Helpers });
        await Open(path);
        await Until("!!document.querySelector('.tree-row')");
    }

    /// <summary>Opens a file from the list, in a second tab.</summary>
    protected async Task OpenRow(string path)
    {
        await Until($"!!window.row({Json(path)})");
        await Js($"window.row({Json(path)}).click()");
        await Until($"document.title.startsWith({Json(Path.GetFileName(path))})");
    }

    protected async Task Edit()
    {
        await Js("document.querySelector('#edit-toggle-btn').click()");
        await Until($"!!{Panel}.querySelector('.CodeMirror')");
    }

    protected Task Save() => Js("document.querySelector('#save-btn').click()");

    protected Task Rename(string path, string newPath) => Js($"window.newPath = {Json(newPath)}, window.press({Json(path)}, 'F2')");

    protected static string Json(string text) => JsonSerializer.Serialize(text);

    protected string[] DraftPaths()
    {
        if (!Directory.Exists(Drafts)) return [];
        return [.. Directory.GetFiles(Drafts, "*.json")
            .Select(f => JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(f)).GetProperty("path").GetString()!)
            .Select(p => Path.GetRelativePath(Root, p).Replace('\\', '/')).Order()];
    }

    protected async Task UntilDrafts(params string[] paths)
    {
        var limit = Stopwatch.StartNew();
        string[] found = [];
        while (true)
        {
            try { if ((found = DraftPaths()).SequenceEqual(paths)) return; }
            catch (IOException) { /* being replaced */ }
            Assert.True(limit.Elapsed < TimeSpan.FromSeconds(10), $"Drafts: {string.Join(", ", found)}");
            await Task.Delay(50);
        }
    }
}

/// <summary>In the desktop window.</summary>
public sealed class FileActionTests : FileActionHarness
{
    // ---- Rename and move ----------------------------------------------------

    [EdgeFact]
    public async Task Renaming_an_unsaved_file_keeps_edits_and_moves_draft_address_and_save()
    {
        await Start("a.md");
        await EditAndType();
        await UntilDrafts("a.md");

        await Rename("a.md", "notes/c & d.md");
        await Until($"({Tabs}) === 'c & d.md*!'");
        Assert.Equal("a.md", await Js("window.preset"));
        Assert.Equal("#open=notes%2Fc%20%26%20d.md", await Js("location.hash"));
        Assert.Equal("notes / c & d.md", await Js("document.querySelector('#topbar-path').textContent"));
        await UntilDrafts("notes/c & d.md");
        await Until($"{Focused} === 'notes/c & d.md'"); // the folder was opened to show it
        Assert.Equal("false", await Js("!!window.row('a.md')"));

        Assert.Equal("# OneX", await Js($"{Editor}.getLine(0)"));
        await Js($"{Editor}.undo()");
        Assert.Equal("c & d.md!", await Js(Tabs));
        await Js($"{Editor}.redo()");
        await Save();
        await Until($"({Tabs}) === 'c & d.md!'");
        Assert.Equal("undefined", await Js("window.asked"));
        Assert.Equal("# OneX\r\n\r\ntext\r\n", File.ReadAllText(FilePath("notes/c & d.md")));
        Assert.False(File.Exists(FilePath("a.md")));
        await UntilDrafts();
    }

    [EdgeFact]
    public async Task Unsaved_text_survives_a_case_only_rename_and_a_restart()
    {
        await Start("a.md");
        await EditAndType();
        await UntilDrafts("a.md");
        await Rename("a.md", "A.md");
        await Until($"({Tabs}) === 'A.md*!'");
        await UntilDrafts("A.md");
        Assert.Contains("A.md", Directory.GetFiles(Root).Select(f => Path.GetFileName(f)));

        await RestartServer();
        await Open("A.md");
        await Until($"({Tabs}) === 'A.md*!'");
        Assert.Equal("# OneX", await Js($"{Editor}.getLine(0)"));
        Assert.Equal("Recovered unsaved changes.", await Js("window.toasts.join('|')"));
        await Save();
        await Until($"({Tabs}) === 'A.md!'");
        Assert.Equal("undefined", await Js("window.asked"));
    }

    [EdgeFact]
    public async Task A_refused_rename_changes_nothing()
    {
        Write("c.md", "# Sea\n");
        await Start("a.md");
        await EditAndType();
        await UntilDrafts("a.md");
        foreach (var (newPath, error) in new[] { ("c.md", "already exists"), ("a.txt", "Only .md"), ("../a.md", "traversal") })
        {
            await Js("window.toasts.length = 0");
            await Rename("a.md", newPath);
            await Until($"window.toasts.some((t) => t.includes('{error}'))");
            Assert.Equal("a.md*! #open=a.md", await Js($"{Tabs} + ' ' + location.hash"));
        }
        await UntilDrafts("a.md");
        Assert.Equal("# Sea\n", File.ReadAllText(FilePath("c.md")));
        await Save();
        await Until($"({Tabs}) === 'a.md!'");
        Assert.StartsWith("# OneX", File.ReadAllText(FilePath("a.md")));

        await Js("window.requests.length = 0, window.newPath = null, window.press('a.md', 'F2')"); // cancelled
        Assert.Equal("false", await Js("window.requests.some((r) => r.includes('/entries/move'))"));
    }

    [EdgeFact]
    public async Task A_rename_whose_answer_is_lost_loses_no_text()
    {
        await Start("a.md");
        await EditAndType();
        await Js("""
            void (window.answerFor = (url, options) => url.includes('/entries/move')
              ? window.harnessFetch(url, options).then(() => { throw new Error('connection lost'); }) : undefined)
            """);
        await Rename("a.md", "c.md");
        await Until("window.toasts.includes('connection lost')");
        await Until("!!window.row('c.md') && !window.row('a.md')"); // the list tells what happened
        Assert.Equal("a.md*!", await Js(Tabs));
        await UntilDrafts("a.md");

        await Js("window.answer = false");
        await Save(); // asks, because the file is not there any more
        await Until("window.asked === 1");
        Assert.Equal("a.md*!", await Js(Tabs));
        Assert.Equal("# OneX", await Js($"{Editor}.getLine(0)"));
        Assert.Equal("# One\r\n\r\ntext\r\n", File.ReadAllText(FilePath("c.md")));
    }

    [EdgeFact]
    public async Task A_draft_that_could_only_be_moved_half_way_is_cleaned_up_later()
    {
        await Start("a.md");
        await EditAndType();
        await UntilDrafts("a.md");
        await Js("""
            void (window.answerFor = (url, options) => url.includes('/draft?') && options.method === 'DELETE'
              ? Promise.resolve(new Response('{"error":"locked"}', { status: 409 })) : undefined)
            """);
        await Rename("a.md", "c.md");
        await UntilDrafts("a.md", "c.md"); // rather twice than not at all
        await Until("window.toasts.some((t) => t.includes('recovery copy'))");
        await Js("window.answerFor = null");
        await Save();
        await Until($"({Tabs}) === 'c.md!'");
        await UntilDrafts();
        Assert.Equal("undefined", await Js("window.asked"));
    }

    [EdgeFact]
    public async Task A_rename_waits_for_a_save_and_the_next_save_uses_the_new_path()
    {
        await Start("a.md");
        await EditAndType();
        await Js("window.hold = (url, options) => options?.method === 'PUT' && url.includes('/file?')");
        await Save();
        await Until("window.held.length === 1");
        await Rename("a.md", "c.md");
        await Js($"{Editor}.replaceRange('Y', {{ line: 0, ch: 0 }})");
        await Save(); // waits for the rename
        Assert.Equal("false", await Js("window.requests.some((r) => r.includes('/entries/move'))"));
        await Js("window.hold = null, window.release()");
        await Until($"({Tabs}) === 'c.md!'");
        Assert.Equal("undefined", await Js("window.asked"));
        Assert.StartsWith("Y# OneX", File.ReadAllText(FilePath("c.md")));
        Assert.False(File.Exists(FilePath("a.md")));
    }

    [EdgeFact]
    public async Task Moving_a_document_resolves_images_and_links_from_its_new_folder()
    {
        var pixel = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");
        File.WriteAllBytes(FilePath("sub/pic.png"), pixel);
        var text = "# Doc\n\n![](pic.png) [bee](b.md)\n\n" + string.Concat(Enumerable.Repeat("filler\n\n", 100));
        Write("view.md", text);
        Write("edit.md", text);
        Write("hidden.md", text);
        const string loaded = Panel + ".querySelector('img')?.naturalWidth > 0";
        const string scroller = Panel + ".querySelector('.reader')";

        await Start("view.md");
        Assert.Equal("false", await Js(loaded));
        await Js($"{scroller}.scrollTo({{ top: 900, behavior: 'instant' }})");
        await Rename("view.md", "sub/view.md");
        await Until(loaded);
        Assert.InRange(double.Parse(await Js($"{scroller}.scrollTop"), System.Globalization.CultureInfo.InvariantCulture), 850, 950);

        await OpenRow("edit.md");
        await Edit();
        await Rename("edit.md", "sub/edit.md");
        await Until(loaded);

        await OpenRow("hidden.md");
        await Js($"{scroller}.scrollTo({{ top: 900, behavior: 'instant' }})");
        await OpenRow("a.md");
        await Rename("hidden.md", "sub/hidden.md");
        await Until("[...document.querySelectorAll('.tab__select')].some((t) => t.title === 'sub/hidden.md')");
        await Until("[...document.querySelectorAll('.doc[hidden] .reader img')].filter((i) => i.src.includes('sub%2Fpic.png')).length === 2"); // rendered while hidden
        Assert.Equal("#open=a.md", await Js("location.hash"));
        await Js("[...document.querySelectorAll('.tab__select')].find((t) => t.title === 'sub/hidden.md').click()");
        await Until(loaded);
        await Until($"Math.abs({scroller}.scrollTop - 900) < 50");

        await Js($"{Panel}.querySelector('a[href=\"b.md\"]').click()");
        await Until("location.hash === '#open=sub%2Fb.md'");
    }

    [EdgeFact]
    public async Task A_file_cannot_take_the_path_of_another_open_tab()
    {
        await Start("a.md");
        await OpenRow("hostile.md");
        await Until("!!window.row('hostile.md')");
        File.Delete(FilePath("a.md")); // the server alone would allow it now
        await Rename("hostile.md", ".\\A.md");
        await Until("window.toasts.some((t) => t.includes('open in another tab'))");
        Assert.True(File.Exists(FilePath("hostile.md")));
        Assert.Equal("a.md hostile.md!", await Js(Tabs));
    }

    [EdgeFact]
    public async Task The_list_keeps_folders_position_and_focus()
    {
        for (var i = 10; i < 80; i++) Write($"file {i}.md", "x");
        Write("&lt;b&gt;.md", "x"); // must not be shown as "<b>.md"

        await Start("a.md");
        await Js("window.row('sub').click()");
        await Until("!!window.row('sub/b.md')");
        await Js("window.row('file 50.md').scrollIntoView({ block: 'center' })");
        var top = await Js("Math.round(window.row('file 48.md').getBoundingClientRect().top)");

        await Rename("file 50.md", "file 50b.md");
        await Until($"{Focused} === 'file 50b.md'");
        Assert.Equal(top, await Js("Math.round(window.row('file 48.md').getBoundingClientRect().top)"));

        await Js("window.answer = true, window.press('file 50b.md', 'Delete')");
        await Until("window.sent.length === 1");
        File.Delete(FilePath("file 50b.md"));
        await Js("window.deleteResult('file 50b.md', true)");
        await Until($"{Focused} === 'file 51.md'"); // the next row
        Assert.Equal(top, await Js("Math.round(window.row('file 48.md').getBoundingClientRect().top)"));
        Assert.Equal("true", await Js("!!window.row('sub/b.md')"));

        var actions = "[...window.row('&lt;b&gt;.md').parentElement.querySelectorAll('button')]";
        Assert.Equal("Rename or move &lt;b&gt;.md|Delete &lt;b&gt;.md", await Js($"{actions}.map((b) => b.getAttribute('aria-label')).join('|')"));
        await Js($"window.newPath = 'z.md', {actions}[0].focus(), {actions}[0].click()"); // by mouse
        await Until($"{Focused} === 'z.md'");
        Assert.Equal("a.md!", await Js(Tabs)); // renaming opens nothing
    }

    // ---- Delete -------------------------------------------------------------

    [EdgeFact]
    public async Task Deleting_asks_about_unsaved_edits_and_holds_back_saves()
    {
        await Start("sub/b.md");
        await OpenRow("a.md");
        await EditAndType();
        await UntilDrafts("a.md");

        await Js("window.answer = false, window.press('a.md', 'Delete')");
        await Until("window.asked === 1");
        Assert.Contains("a.md", await Js("window.question"));
        Assert.Contains("unsaved", await Js("window.question"));
        Assert.Equal("0", await Js("window.sent.length"));

        // Refused by the window, then cancelled in Windows' own question: the document stays usable.
        await Js("window.answer = true, window.press('a.md', 'Delete')");
        await Until("window.sent.length === 1");
        await Js("window.deleteResult('a.md', false, 'This drive may have no Recycle Bin.')");
        await Until("window.toasts.join('|') === 'This drive may have no Recycle Bin.'");
        await Js("window.press('a.md', 'Delete')");
        await Until("window.sent.length === 2");
        await Js("window.deleteResult('a.md', false)");

        await Js("window.press('a.md', 'Delete')");
        await Until("window.sent.length === 3");
        Assert.Equal("1", await Js("window.toasts.length"));
        await Save();
        await Js("window.deleteResult('sub/b.md', true)"); // the answer for another file
        await Task.Delay(300);
        Assert.Equal("b.md a.md*!", await Js(Tabs));
        Assert.Equal("false", await Js("window.requests.some((r) => r.startsWith('PUT /api/file'))"));

        File.Delete(FilePath("a.md"));
        await Js("window.deleteResult('a.md', true)");
        await Until($"({Tabs}) === 'b.md!'");
        await UntilDrafts();
        await Until("!window.row('a.md')");
        Assert.Equal("#open=sub%2Fb.md", await Js("location.hash"));
        Assert.False(File.Exists(FilePath("a.md")));
        Assert.Equal("false", await Js("window.requests.some((r) => r.startsWith('PUT /api/file'))"));
    }

    [EdgeFact]
    public async Task Deleting_a_file_without_a_tab_leaves_the_open_document_alone()
    {
        Write("c.md", "# Sea\n");
        await Start("a.md");
        await Js("window.answer = true, window.row('c.md').parentElement.querySelectorAll('button')[1].click()");
        await Until("window.sent.join() === 'c.md'");
        Assert.DoesNotContain("unsaved", await Js("window.question"));
        File.Delete(FilePath("c.md"));
        await Js("window.deleteResult('c.md', true)");
        await Until("!window.row('c.md')");
        Assert.Equal("a.md!", await Js(Tabs));
    }

    [EdgeFact]
    public async Task Text_typed_after_agreeing_to_delete_is_kept()
    {
        await Start("a.md");
        await Edit();
        await Js("window.answer = true, window.press('a.md', 'Delete')");
        await Until("window.sent.length === 1");
        await Js($"{Editor}.replaceRange('late', {{ line: 0, ch: 0 }})");
        File.Delete(FilePath("a.md"));
        await Js("window.deleteResult('a.md', true)");
        await Until("!window.row('a.md')");
        Assert.Equal("a.md*!", await Js(Tabs));
        Assert.Equal("late# One", await Js($"{Editor}.getLine(0)"));
    }

    // ---- Images -------------------------------------------------------------

    [EdgeFact]
    public async Task A_pasted_image_is_stored_and_linked_at_the_cursor()
    {
        Write("a (b)/my (100%) notes.md", "onetwo\n");
        await Start("a (b)/my (100%) notes.md");
        await Edit();
        await Js($"{Editor}.setCursor(0, 3)");
        await Js("window.paste([window.png()])");
        await Until($"{Editor}.getValue().includes('![]')");
        var name = Assert.Single(Images("a (b)"));
        Assert.StartsWith("my (100%) notes-", name);
        var link = $"![]({name.Replace("%", "%25").Replace(" ", "%20").Replace("(", "%28").Replace(")", "%29")})";
        Assert.Equal($"one{link}two", await Js($"{Editor}.getLine(0)"));
        Assert.Equal((3 + link.Length).ToString(), await Js($"{Editor}.getCursor().ch"));
        await Until($"{Panel}.querySelector('.prose img')?.naturalWidth === 1");
    }

    [EdgeFact]
    public async Task Text_on_the_clipboard_wins_over_an_image()
    {
        await Start("a.md");
        await Edit();
        await Js("window.paste([window.png()], 'cells ')");
        Assert.Equal("cells # One", await Js($"{Editor}.getLine(0)"));
        Assert.Equal("false", await Js("window.requests.some((r) => r.includes('/images'))"));
        Assert.Empty(Images());
    }

    [EdgeFact]
    public async Task An_image_goes_where_it_was_pasted_after_typing_and_a_tab_switch()
    {
        await Start("sub/b.md");
        await Edit();
        await OpenRow("a.md");
        await Edit();
        await Js($"{Editor}.setCursor(0, 2)");
        await Js("window.hold = (url) => url.includes('/images')");
        await Js("window.paste([window.png()])");
        await Until("window.held.length === 1");
        await Js($"{Editor}.replaceRange('new line\\n', {{ line: 0, ch: 0 }})");
        await Js($"{Editor}.replaceSelection('typed')");
        await OpenRow("sub/b.md");
        await Js("window.hold = null, window.release()");
        await Until($"({Tabs}) === 'b.md! a.md*'");
        Assert.Equal("# Bee\n", await Js($"{Editor}.getValue()"));
        await OpenRow("a.md");
        Assert.Equal($"# ![]({Assert.Single(Images())})typedOne", await Js($"{Editor}.getLine(1)"));
    }

    [EdgeFact]
    public async Task Closing_or_discarding_during_an_upload_puts_the_image_nowhere_else()
    {
        await Start("sub/b.md");
        await OpenRow("a.md");
        await EditAndType();
        await Js("window.hold = (url) => url.includes('/images')");
        await Js("window.paste([window.png()])");
        await Until("window.held.length === 1");
        await Js("window.dispatchEvent(new Event('discard-changes'))");
        await Js("window.release()");
        await Until("window.toasts.length === 1");
        Assert.Contains(Assert.Single(Images()), await Js("window.toasts[0]"));
        await Until($"{Panel}.querySelector('.reader .prose')?.textContent.includes('One')");
        Assert.Equal("b.md a.md!", await Js(Tabs));

        await Edit();
        await Js("window.paste([window.png()])");
        await Until("window.held.length === 1");
        await Js("window.answer = true, document.querySelector('.tab.is-active .tab__close').click()");
        await Js("window.release()");
        await Until($"({Tabs}) === 'b.md!'");
        Assert.Equal("1", await Js("window.asked")); // the link was an unsaved change
        Assert.Equal("# One\r\n\r\ntext\r\n", File.ReadAllText(FilePath("a.md")));
        Assert.Equal("# Bee\n", File.ReadAllText(FilePath("sub/b.md")));
    }

    [EdgeFact]
    public async Task A_refused_image_shows_why_and_leaves_the_text_alone()
    {
        await Start("a.md");
        await Edit();
        await Js("window.paste([new File(['<svg/>'], 'x.svg', { type: 'image/svg+xml' })])");
        await Until("window.toasts.at(-1) === 'Only PNG, JPEG, GIF and WebP images can be added.'");
        await Js("window.requests.length = 0, window.paste([new File([new Uint8Array(30000001)], 'x.png', { type: 'image/png' })])");
        await Until("window.toasts.at(-1) === 'The file is too large. The limit is 30 MB.'");
        Assert.Equal("false", await Js("window.requests.some((r) => r.includes('/images'))"));
        Assert.Equal("# One\n\ntext\n", await Js($"{Editor}.getValue()"));
        Assert.Equal("a.md!", await Js(Tabs));
        Assert.Empty(Images());
    }

    // ---- Dropped files ------------------------------------------------------

    [EdgeFact]
    public async Task Dropped_images_are_added_at_the_drop_position()
    {
        await Start("a.md");
        await Edit();
        var at = await Js($"(() => {{ const p = {Editor}.charCoords({{ line: 2, ch: 2 }}, 'window'); return `${{p.left + 1}}, ${{(p.top + p.bottom) / 2}}`; }})()");
        Assert.Equal("true", await Js($"window.drop('.CodeMirror-scroll', [window.png(), window.png()], {at})"));
        await Until($"{Editor}.getValue().includes('![]')");
        var images = Images().OrderBy(n => n.Length).ToArray(); // the second one ends in "-2" if the clock did not move on
        Assert.Equal(2, images.Length);
        var text = await Js($"{Editor}.getValue()");
        Assert.StartsWith("# One\n\nte![](", text);
        Assert.EndsWith(")xt\n", text);
        Assert.All(images, name => Assert.Contains($"![]({name})", text));
        Assert.Equal("0", await Js("window.sent.length"));
    }

    [EdgeFact]
    public async Task A_dropped_document_goes_to_the_window_also_over_the_editor()
    {
        const string file = "new File(['dropped text'], 'x.md')";
        await Start("a.md");
        Assert.Equal("true", await Js($"window.drop('.reader', [{file}])"));
        Assert.Equal("open-dropped: x.md", await Js("window.sent.join('|')"));
        Assert.Equal("true", await Js("window.drop('.reader', [window.png()])")); // ignored, not opened by the browser
        await Edit();
        Assert.Equal("true", await Js($"window.drop('.CodeMirror-scroll', [{file}], 400, 200)"));
        await Task.Delay(300);
        Assert.Equal("open-dropped: x.md|open-dropped: x.md", await Js("window.sent.join('|')")); // once each
        Assert.Equal("# One\n\ntext\n", await Js($"{Editor}.getValue()"));
    }

    // ---- Recovery message ---------------------------------------------------

    [EdgeFact]
    public async Task The_recovery_message_names_a_file_that_is_missing_or_counts_several()
    {
        await Start("a.md");
        await EditAndType();
        await UntilDrafts("a.md");
        File.Delete(FilePath("a.md"));
        await RestartServer();
        await Open("a.md");
        await Until("window.toasts[0] === 'Recovered unsaved changes. \"a.md\" is missing or can\\'t be read.'");

        await Open("sub/b.md");
        await EditAndType();
        await UntilDrafts("a.md", "sub/b.md");
        Write("sub/b.md", "outside");
        await RestartServer();
        await Open("sub/b.md");
        await Until("window.toasts[0] === 'Recovered unsaved changes. 2 files changed on disk meanwhile or are missing.'");
    }
}

/// <summary>In a browser, without the desktop window.</summary>
public sealed class WebFileActionTests : FileActionHarness
{
    protected override bool HasDesktopHost => false;

    [EdgeFact]
    public async Task Files_can_be_renamed_but_not_deleted()
    {
        await Start("a.md");
        Assert.Equal("Rename or move a.md", await Js("[...window.row('a.md').parentElement.querySelectorAll('button')].map((b) => b.getAttribute('aria-label')).join('|')"));
        await Js("window.answer = true, window.press('a.md', 'Delete')");
        await Rename("a.md", "c.md");
        await Until($"({Tabs}) === 'c.md!'");
        Assert.Equal("undefined", await Js("window.asked"));
        Assert.True(File.Exists(FilePath("c.md")));
        Assert.Equal("false", await Js("window.drop('.reader', [new File(['x'], 'x.md')])")); // left to the browser
    }
}
