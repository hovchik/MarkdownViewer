using System.Diagnostics;
using System.Text.Json;
using Xunit;

namespace MarkdownViewer.Tests;

/// <summary>Recovery of unsaved text, and changes made by other programs while the app is open.</summary>
public sealed class DraftAndReloadTests : BrowserHarness
{
    // Records messages and requests. A request that window.delay() picks is not sent until window.send() is called;
    // window.hold() in the harness delays the answer instead.
    private const string Spy = """
        window.toasts = [];
        document.addEventListener("DOMContentLoaded", () => {
          new MutationObserver(() => window.toasts.push(document.querySelector("#toast").textContent))
            .observe(document.querySelector("#toast"), { childList: true });
        });
        window.requests = [];
        window.delayed = [];
        window.send = () => window.delayed.splice(0).forEach((go) => go());
        const harnessFetch = window.fetch;
        window.fetch = async (url, options) => {
          window.requests.push(`${options?.method ?? "GET"} ${url}`);
          if (window.delay?.(url, options)) await new Promise((go) => window.delayed.push(go));
          return window.answerFor?.(url, options) ?? harnessFetch(url, options);
        };
        window.count = (start) => window.requests.filter((r) => r.startsWith(start)).length;
        """;

    private const string Panel = "document.querySelector('.doc:not([hidden])')";
    private const string Editor = Panel + ".querySelector('.CodeMirror').CodeMirror";
    private const string Tabs = """
        [...document.querySelectorAll('.tab')].map((t) => t.querySelector('.tab__name').textContent
          + (t.querySelector('.tab__unsaved').hidden ? '' : '*') + (t.classList.contains('is-active') ? '!' : '')).join(' ')
        """;
    private const string Rows = "[...document.querySelectorAll('.tree-row')].map((r) => r.dataset.path).join(' ')";

    private Task UseSpy() => Send("Page.addScriptToEvaluateOnNewDocument", new { source = Spy });

    private string FilePath(string name) => Path.Combine(Root, name);

    private async Task Edit()
    {
        await Js("document.querySelector('#edit-toggle-btn').click()");
        await Until($"!!{Panel}.querySelector('.CodeMirror')");
    }

    private Task Save() => Js("document.querySelector('#save-btn').click()");

    /// <summary>Waits until <paramref name="n"/> more live checks have begun, so the ones before the last are done.</summary>
    private async Task Checks(int n)
    {
        var before = int.Parse(await Js("window.count('GET /api/stat')"));
        await Until($"window.count('GET /api/stat') >= {before + n}");
    }

    private string[] DraftFiles() => Directory.Exists(Drafts) ? Directory.GetFiles(Drafts, "*.json") : [];

    private readonly Dictionary<string, (DateTime Written, JsonElement Draft)> _read = [];

    /// <summary>
    /// Reads each version of a draft only once. Windows refuses to replace or delete a file while it is open, so
    /// reading it again and again would sometimes make the app's own request fail.
    /// </summary>
    private JsonElement ReadDraft(string file)
    {
        var written = File.GetLastWriteTimeUtc(file);
        if (_read.TryGetValue(file, out var known) && known.Written == written) return known.Draft;
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var draft = JsonSerializer.Deserialize<JsonElement>(stream);
        _read[file] = (written, draft);
        return draft;
    }

    private async Task UntilDrafts(int count, Func<JsonElement[], bool>? condition = null)
    {
        var limit = Stopwatch.StartNew();
        while (true)
        {
            var files = DraftFiles();
            try
            {
                if (files.Length == count && condition?.Invoke([.. files.Select(ReadDraft)]) != false) return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* being replaced or removed */ }
            if (limit.Elapsed > TimeSpan.FromSeconds(10))
                Assert.Fail($"Timed out with {files.Length} drafts. Messages: {await Js("window.toasts?.join('|')")}");
            await Task.Delay(50);
        }
    }

    private Task UntilDraft(string text) =>
        UntilDrafts(1, drafts => drafts[0].GetProperty("content").GetString()!.Contains(text));

    // ---- Drafts -----------------------------------------------------------

    [EdgeFact]
    public async Task Unsaved_text_returns_after_a_crash_until_it_is_saved_or_discarded()
    {
        await UseSpy();
        await Open("a.md");
        await EditAndType();
        await UntilDraft("# OneX\r\n\r\ntext\r\n");
        await RestartServer();

        await Open("sub/b.md"); // the file in the address is shown, not the recovered one
        await Until($"({Tabs}) === 'a.md* b.md!'");
        Assert.Contains("Recovered unsaved changes.", await Js("window.toasts.join('|')"));
        Assert.Equal("true", await Js("window.hostDirty"));
        await Open("a.md");
        Assert.Equal("# OneX", await Js($"{Editor}.getLine(0)"));
        await Js($"{Editor}.undo()"); // no way back to a clean state
        Assert.Equal("a.md*! b.md", await Js(Tabs));

        await Save();
        await Until($"({Tabs}) === 'a.md! b.md'");
        Assert.Equal("undefined", await Js("window.asked")); // the file had not changed
        Assert.Equal("# OneX\r\n\r\ntext\r\n", File.ReadAllText(FilePath("a.md")));
        await UntilDrafts(0);

        await Js($"{Editor}.replaceRange('Y', {{ line: 0, ch: 0 }})");
        await UntilDraft("Y# OneX");
        await Js("window.dispatchEvent(new Event('discard-changes'))");
        await Until("window.hostMessages.at(-1) === 'discarded'");
        Assert.Empty(DraftFiles());

        await RestartServer();
        await Open("a.md");
        Assert.Equal("a.md!", await Js(Tabs));
        Assert.Equal("false", await Js("!!document.querySelector('.CodeMirror')"));
    }

    [EdgeFact]
    public async Task Several_drafts_open_in_their_own_tabs()
    {
        File.WriteAllText(FilePath("c.md"), "# Sea\n");
        await Open("a.md");
        await EditAndType();
        await Open("sub/b.md");
        await EditAndType();
        await Open("c.md");
        await EditAndType();
        await UntilDrafts(3);
        File.WriteAllText(FilePath("c.md"), "# SeaX\n"); // killed between saving and removing the draft
        await RestartServer();

        await UseSpy();
        await Open("a.md");
        await Until($"({Tabs}).includes('a.md*!') && ({Tabs}).includes('b.md*')");
        Assert.Equal("2", await Js("document.querySelectorAll('.tab').length"));
        await UntilDrafts(2);

        // An address without a file, or with one that is gone, shows a recovered document.
        foreach (var hash in new[] { "", "#open=missing.md" })
        {
            await RestartServer();
            await Navigate(hash);
            await Until("document.readyState === 'complete' && document.querySelectorAll('.tab.is-active .tab__unsaved:not([hidden])').length === 1");
            Assert.Equal("2", await Js("document.querySelectorAll('.tab').length"));
            Assert.Equal("true", await Js("location.hash === '#open=a.md' || location.hash === '#open=sub%2Fb.md'"));
        }
    }

    [EdgeFact]
    public async Task A_file_clicked_during_recovery_shows_its_draft()
    {
        await UseSpy();
        await Open("a.md");
        await EditAndType();
        await UntilDraft("OneX");
        await RestartServer();
        await Send("Page.addScriptToEvaluateOnNewDocument", new { source = "window.hold = (url) => url === '/api/drafts';" });
        await Navigate("#open=sub%2Fb.md");
        await Until("window.held?.length === 1 && !!document.querySelector('.tree-row[data-path=\"a.md\"]')");
        await Js("document.querySelector('.tree-row[data-path=\"a.md\"]').click()");
        await Js("window.release()");
        await Until($"({Tabs}) === 'a.md*!'");
        Assert.Equal("# OneX", await Js($"{Editor}.getLine(0)"));
    }

    [EdgeFact]
    public async Task Saving_a_recovered_draft_asks_when_its_file_changed()
    {
        await UseSpy();
        await Open("a.md");
        await EditAndType();
        await UntilDraft("OneX");
        File.WriteAllText(FilePath("a.md"), "outside");
        await RestartServer();

        await Open("a.md");
        await Until($"({Tabs}) === 'a.md*!'");
        await Checks(3);
        Assert.Equal("Recovered unsaved changes. \"a.md\" changed on disk meanwhile.", await Js("window.toasts.join('|')"));
        await Js("window.answer = false");
        await Save();
        await Until("window.asked === 1");
        Assert.Equal("outside", File.ReadAllText(FilePath("a.md")));
        Assert.Equal("a.md*!", await Js(Tabs));
        Assert.Single(DraftFiles());

        await Js("window.answer = true");
        await Save();
        await Until($"({Tabs}) === 'a.md!'");
        Assert.Equal("# OneX\r\n\r\ntext\r\n", File.ReadAllText(FilePath("a.md")));
        await UntilDrafts(0);
    }

    [EdgeFact]
    public async Task A_draft_whose_file_is_gone_keeps_its_line_endings()
    {
        await UseSpy();
        await Open("a.md");
        await EditAndType();
        await UntilDraft("OneX");
        File.Delete(FilePath("a.md"));
        await RestartServer();

        await Open("a.md");
        await Until($"({Tabs}) === 'a.md*!'");
        await Until("window.toasts.some((t) => t.includes('deleted or renamed'))");
        await Js("window.answer = true");
        await Save();
        await Until($"({Tabs}) === 'a.md!'");
        Assert.Equal("1", await Js("window.asked"));
        Assert.Equal("# OneX\r\n\r\ntext\r\n", File.ReadAllText(FilePath("a.md")));
    }

    [EdgeFact]
    public async Task A_draft_still_being_written_does_not_return_after_a_save()
    {
        await UseSpy();
        await Open("a.md");
        await Js("window.delay = (url, options) => url.includes('/draft?') && options.method === 'PUT'");
        await EditAndType();
        await Until("window.delayed.length === 1");
        await Save();
        await Until($"({Tabs}) === 'a.md!'");
        await Js("window.delay = null, window.send()");
        await Until("window.count('DELETE /api/draft') === 1");
        await UntilDrafts(0);
        await Until("window.requests.at(-1).startsWith('GET')"); // a later live check: nothing follows the deletion
        Assert.Empty(DraftFiles());

        // Text typed during a save gets a draft that is based on the saved version.
        await Js($"window.delay = (url, options) => url.includes('/file?') && options?.method === 'PUT', {Editor}.replaceRange('Y', {{ line: 0, ch: 0 }})");
        await Save();
        await Until("window.delayed.length === 1");
        await Js($"{Editor}.replaceRange('Z', {{ line: 0, ch: 0 }}), window.delay = null, window.send()");
        await Until("window.toasts.at(-1) === 'Saved'");
        await UntilDrafts(1, drafts => drafts[0].GetProperty("content").GetString()!.StartsWith("ZY")
            && drafts[0].GetProperty("baseModifiedUtc").GetDateTime() == File.GetLastWriteTimeUtc(FilePath("a.md")));
    }

    [EdgeFact]
    public async Task The_window_hears_of_a_discard_once_the_drafts_are_gone()
    {
        await UseSpy();
        await Open("a.md");
        await EditAndType();
        await Open("sub/b.md");
        await EditAndType();
        await UntilDrafts(2);

        // A save that never ends must not hold up the answer.
        await Js("window.delay = (url, options) => options?.method === 'DELETE' || options?.method === 'PUT', document.querySelector('#save-btn').click()");
        await Until("window.delayed.length === 1");
        await Js("window.dispatchEvent(new Event('discard-changes'))");
        await Until("window.delayed.length === 3");
        Assert.Equal("false", await Js("window.hostMessages.includes('discarded')"));
        await Js("window.delay = null, window.delayed.splice(1).forEach((go) => go())");
        await Until("window.hostMessages.includes('discarded')");
        Assert.Empty(DraftFiles());
        Assert.Equal("1", await Js("window.delayed.length"));
    }

    [EdgeFact]
    public async Task Closing_a_tab_removes_its_draft_but_not_that_of_the_file_opened_again()
    {
        await UseSpy();
        await Open("a.md");
        await EditAndType();
        await UntilDraft("OneX");
        await Js("window.delay = (url, options) => options?.method === 'DELETE', window.answer = true, document.querySelector('.tab__close').click()");
        await Until("window.delayed.length === 1 && document.querySelectorAll('.tab').length === 0");

        await Open("a.md");
        await Edit();
        await Js($"{Editor}.replaceRange('SECOND', {{ line: 0, ch: 0 }})");
        await Checks(2); // 2 s apart, so its draft is due by now
        await Js("window.delay = null, window.send()");
        await UntilDraft("SECOND");
        await Checks(2);
        Assert.Single(DraftFiles());

        await Js($"{Editor}.undo()"); // clean again
        await UntilDrafts(0);
    }

    [EdgeFact]
    public async Task A_draft_request_that_fails_once_is_tried_again()
    {
        const string failOnce = """
            window.answerFor = (url) => {
              if (!url.includes('/draft?')) return undefined;
              window.answerFor = null;
              return Promise.reject(new TypeError('Failed to fetch'));
            }
            """;
        await UseSpy();
        await Open("a.md");
        await Js(failOnce);
        await EditAndType();
        await UntilDraft("OneX"); // without another change

        // The window closes after the answer, so the draft must be gone by then.
        await Js(failOnce);
        await Js("window.dispatchEvent(new Event('discard-changes'))");
        await Until("window.hostMessages.includes('discarded')");
        Assert.Empty(DraftFiles());
        Assert.Equal("null", await Js("window.answerFor"));
        Assert.Equal("", await Js("window.toasts.join('|')"));
    }

    [EdgeFact]
    public async Task A_draft_that_cannot_be_written_is_reported_once_and_editing_goes_on()
    {
        await UseSpy();
        await Open("a.md");
        await Js("window.answerFor = (url, options) => url.includes('/draft?') ? new Response('{}', { status: 409 }) : undefined");
        await EditAndType();
        await Until("window.count('PUT /api/draft') === 2"); // each write is tried twice
        await Js($"{Editor}.replaceRange('Y', {{ line: 0, ch: 0 }})");
        await Until("window.count('PUT /api/draft') === 4");
        await Js($"window.answerFor = null, {Editor}.replaceRange('Z', {{ line: 0, ch: 0 }})");
        await UntilDraft("ZY# OneX");
        Assert.Equal("Could not save a recovery copy of your unsaved changes.", await Js("window.toasts.join('|')"));
    }

    // ---- Changes made by other programs -----------------------------------

    [EdgeFact]
    public async Task A_document_being_read_updates_and_keeps_its_place()
    {
        File.WriteAllBytes(FilePath("p.png"), Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg=="));
        const string start = "# Top\n\n<img src=\"p.png\" style=\"width:300px;height:auto\">\n\n```mermaid\ngraph TD\n  A --> B --> C --> D\n```\n\n";
        var text = string.Concat(Enumerable.Range(1, 60).Select(i => $"Paragraph {i}\n\n"));
        File.WriteAllText(FilePath("long.md"), start + text);
        await UseSpy();
        await Open("long.md");
        await Until($"!!{Panel}.querySelector('.mermaid svg') && {Panel}.querySelector('img').complete");
        const string place = "Math.round([..." + Panel + ".querySelectorAll('.prose p')].find((p) => p.textContent === 'Paragraph 30').getBoundingClientRect().top)";
        await Js($"{Panel}.querySelector('.reader').scrollTo({{ top: 1500, behavior: 'instant' }})");
        await Until("document.fonts.status === 'loaded'");
        var before = await Js(place);

        File.WriteAllText(FilePath("long.md"), start + text + "New last line\n\n## New heading\n");
        await Until($"{Panel}.textContent.includes('New last line') && !!{Panel}.querySelector('.mermaid svg')");
        await Until($"{Panel}.querySelector('.toc')?.textContent.includes('New heading')");
        await Checks(2);
        Assert.Equal(before, await Js(place));
        Assert.Equal("1", await Js("window.count('GET /api/file?path=long.md') - 1"));
        Assert.Equal("", await Js("window.toasts.join('|')"));

        // Near the end, where the text is too short for this position until its diagram is drawn.
        await Js($"{Panel}.querySelector('.reader').scrollTo({{ top: {Panel}.querySelector('.reader').scrollHeight - {Panel}.querySelector('.reader').clientHeight - 100, behavior: 'instant' }})");
        before = await Js(place);
        File.WriteAllText(FilePath("long.md"), start + text + "Other last line\n\n## New heading\n");
        await Until($"{Panel}.textContent.includes('Other last line') && !!{Panel}.querySelector('.mermaid svg')");
        await Checks(2);
        Assert.Equal(before, await Js(place));

        // A tab in the background is checked when it is shown.
        await Open("a.md");
        File.WriteAllText(FilePath("long.md"), "# Short\n");
        await Open("long.md");
        await Until($"{Panel}.querySelector('h1').textContent === 'Short#'");
    }

    [EdgeFact]
    public async Task An_editor_without_unsaved_edits_updates_in_place()
    {
        var text = string.Concat(Enumerable.Range(1, 200).Select(i => $"Line {i}\r\n"));
        File.WriteAllText(FilePath("long.md"), text);
        await UseSpy();
        await Open("long.md");
        await Edit();
        await Until("document.fonts.status === 'loaded'");
        await Js($"window.editor = {Editor}, window.editor.setCursor({{ line: 120, ch: 3 }}), window.editor.scrollTo(null, 1000)");

        File.WriteAllText(FilePath("long.md"), "Changed 1\n" + text.Replace("\r\n", "\n")[7..] + "New last line\n");
        await Until("window.editor.getValue().startsWith('Changed 1')");
        await Until($"{Panel}.querySelector('.prose').textContent.includes('New last line')");
        Assert.Equal("true", await Js($"window.editor === {Editor}"));
        Assert.Equal("120:3 1000", await Js("`${window.editor.getCursor().line}:${window.editor.getCursor().ch} ${window.editor.getScrollInfo().top}`"));
        Assert.Equal("long.md!", await Js(Tabs));
        Assert.Equal("", await Js("window.hostMessages.join() + window.toasts.join()")); // never counted as unsaved

        await Js("window.editor.replaceRange('X', { line: 0, ch: 0 })");
        await Save();
        await Until("window.toasts.at(-1) === 'Saved'");
        Assert.Equal("undefined", await Js("window.asked"));
        Assert.StartsWith("XChanged 1\nLine 2\n", File.ReadAllText(FilePath("long.md"))); // the new line endings
    }

    [EdgeFact]
    public async Task Unsaved_text_stays_and_each_outside_change_is_reported_once()
    {
        await UseSpy();
        await Open("a.md");
        await EditAndType();
        const string notice = "\"a.md\" changed on disk. Your unsaved changes are kept.";
        File.WriteAllText(FilePath("a.md"), "outside 1");
        await Until("window.toasts.length === 1");
        await Checks(3);
        Assert.Equal(notice, await Js("window.toasts.join('|')"));
        Assert.Equal("2", await Js("window.count('GET /api/file?')")); // opening it, and one look at the change
        File.WriteAllText(FilePath("a.md"), "outside 2");
        await Until("window.toasts.length === 2");
        Assert.Equal("# OneX", await Js($"{Editor}.getLine(0)"));

        await Js("window.answer = false");
        await Save();
        await Until("window.asked === 1");
        Assert.Equal("outside 2", File.ReadAllText(FilePath("a.md")));

        await Js($"{Editor}.undo()"); // nothing left to protect
        await Until($"{Editor}.getValue() === 'outside 2'");
        Assert.Equal("a.md!", await Js(Tabs));
    }

    [EdgeFact]
    public async Task A_file_rewritten_with_the_same_text_causes_no_conflict()
    {
        await UseSpy();
        await Open("a.md");
        await EditAndType();
        await UntilDraft("OneX");
        File.WriteAllText(FilePath("a.md"), "# One\r\n\r\ntext\r\n");
        // The draft learns the new time as well, or it would be recovered as a conflict.
        await UntilDrafts(1, drafts =>
            drafts[0].GetProperty("baseModifiedUtc").GetDateTime() == File.GetLastWriteTimeUtc(FilePath("a.md")));
        Assert.Equal("", await Js("window.toasts.join('|')"));
        await Save();
        await Until($"({Tabs}) === 'a.md!'");
        Assert.Equal("undefined", await Js("window.asked"));
    }

    [EdgeFact]
    public async Task Answers_that_come_late_do_not_touch_newer_text()
    {
        await UseSpy();
        await Open("a.md");
        await EditAndType();

        // A save that starts and ends during a check.
        await Js("window.hold = (url) => url.includes('/stat?')");
        await Until("window.held.length === 1");
        await Save();
        await Until($"({Tabs}) === 'a.md!'");
        await Js("window.hold = null, window.release()");
        await Checks(2);
        // A check during a save that is not finished, though the file is already written.
        await Js($"{Editor}.replaceRange('Y', {{ line: 0, ch: 0 }}), window.hold = (url, options) => url.includes('/file?') && options?.method === 'PUT'");
        await Save();
        await Until("window.held.length === 1");
        await Task.Delay(2500); // gives a wrong check the chance to happen
        await Js("window.hold = null, window.release()");
        await Until($"({Tabs}) === 'a.md!'");
        await Checks(2);
        Assert.Equal("Saved|Saved", await Js("window.toasts.join('|')"));

        // Text typed while the new version is on its way.
        await Js("window.hold = (url, options) => url.includes('/file?') && !options?.method");
        File.WriteAllText(FilePath("a.md"), "outside");
        await Until("window.held.length === 1");
        await Js($"{Editor}.replaceRange('Z', {{ line: 0, ch: 0 }}), window.hold = null, window.release()");
        await Until("window.toasts.length === 3");
        Assert.Contains("kept", await Js("window.toasts[2]"));
        Assert.Equal("ZY# OneX", await Js($"{Editor}.getLine(0)"));

        // An outside change that was overwritten while it was on its way.
        await Js("window.answer = true, window.hold = (url, options) => url.includes('/file?') && !options?.method");
        File.WriteAllText(FilePath("a.md"), "outside again");
        await Until("window.held.length === 1");
        await Save();
        await Until($"({Tabs}) === 'a.md!'");
        await Js($"{Editor}.on('change', () => {{ window.replaced = true; }}), window.hold = null, window.release()");
        await Checks(2);
        Assert.Equal("undefined", await Js("window.replaced")); // not even until the next check
        Assert.Equal("ZY# OneX", await Js($"{Editor}.getLine(0)"));
        Assert.Equal("Saved", await Js("window.toasts.slice(3).join('|')"));
        Assert.Equal("ZY# OneX\r\n\r\ntext\r\n", File.ReadAllText(FilePath("a.md")));
    }

    [EdgeFact]
    public async Task A_file_counts_as_deleted_only_after_two_misses()
    {
        await UseSpy();
        await Open("a.md");
        // Missing for a moment, as when a program replaces it.
        await Js("window.answerFor = (url) => url.includes('/stat?') ? (window.answerFor = null, new Response('{}', { status: 404 })) : undefined");
        await Until("window.answerFor === null");
        await Checks(2);
        Assert.Equal("", await Js("window.toasts.join('|')"));

        File.Delete(FilePath("a.md"));
        await Until("window.toasts.length === 1");
        await Checks(2);
        Assert.Equal("\"a.md\" was deleted or renamed outside the app. The text is still here.", await Js("window.toasts.join('|')"));
        Assert.Contains("One", await Js($"{Panel}.querySelector('.prose').textContent"));

        File.WriteAllText(FilePath("a.md"), "# Back\n");
        await Until($"{Panel}.querySelector('h1').textContent === 'Back#'");
    }

    // ---- File list --------------------------------------------------------

    [EdgeFact]
    public async Task The_file_list_follows_the_disk_and_keeps_its_place()
    {
        await Send("Emulation.setDeviceMetricsOverride", new { width = 1200, height = 500, deviceScaleFactor = 1, mobile = false });
        foreach (var i in Enumerable.Range(10, 40)) File.WriteAllText(FilePath($"n{i}.md"), "");
        foreach (var folder in new[] { "deep/er", "empty" }) Directory.CreateDirectory(FilePath(folder));
        File.WriteAllText(FilePath("deep/er/x.md"), "");
        await UseSpy();
        // A very large workspace, where the scan reaches no folder in time.
        await Send("Page.addScriptToEvaluateOnNewDocument", new { source = """
            const spiedFetch = window.fetch;
            window.fetch = async (url, options) => {
              const response = await spiedFetch(url, options);
              if (!url.startsWith("/api/tree")) return response;
              const tree = await response.json();
              if (url === "/api/tree" && !tree.children.some((c) => c.path === "empty")) tree.children.unshift({ name: "empty", path: "empty", type: "dir" });
              tree.children?.forEach((child) => { if (child.type === "dir") child.children = null; });
              return new Response(JSON.stringify(tree), { status: response.status });
            };
            """ });
        await Open("a.md");
        await Until("document.querySelectorAll('.tree-row').length > 40");
        foreach (var path in new[] { "deep", "deep/er", "empty" })
        {
            await Until($"!!document.querySelector('.tree-row[data-path=\"{path}\"]')");
            await Js($"document.querySelector('.tree-row[data-path=\"{path}\"]').click()");
        }
        await Until($"({Rows}).startsWith('empty deep deep/er deep/er/x.md')");
        const string scroller = "document.querySelector('.sidebar__scroll')";
        const string row = "document.querySelector('.tree-row[data-path=\"n30.md\"]')";
        const string place = "Math.round(" + row + ".getBoundingClientRect().top)";
        await Js($"{row}.focus(), {scroller}.scrollTop = 500");
        var before = await Js(place);

        // Nothing changed: not redrawn. And both events together cause one refresh.
        await Js($"window.row = {row}, window.requests.length = 0, window.dispatchEvent(new Event('focus')), window.dispatchEvent(new Event('focus'))");
        await Until("window.count('GET /api/tree?path=') === 3");
        await Checks(2);
        Assert.Equal("1", await Js("window.requests.filter((r) => r === 'GET /api/tree').length")); // none while idle either
        Assert.Equal("true", await Js($"window.row === {row}"));

        File.WriteAllText(FilePath("empty/new.md"), "");
        File.WriteAllText(FilePath("n09.md"), "");
        File.Delete(FilePath("n11.md"));
        File.WriteAllText(FilePath("deep/er/y.md"), "");
        await Js("window.dispatchEvent(new Event('focus'))");
        await Until($"({Rows}).includes('n09.md')");
        Assert.StartsWith("deep deep/er deep/er/x.md deep/er/y.md empty empty/new.md", await Js(Rows));
        Assert.DoesNotContain("n11.md", await Js(Rows));
        Assert.Equal("n30.md", await Js("document.activeElement.dataset.path"));
        Assert.Equal(before, await Js(place));

        // An open folder that was removed disappears without an error.
        Directory.Delete(FilePath("deep"), recursive: true);
        await Js("window.dispatchEvent(new Event('focus'))");
        await Until($"!({Rows}).includes('deep')");
        await Checks(2);
        Assert.Equal("", await Js("window.toasts.join('|')"));
    }
}
