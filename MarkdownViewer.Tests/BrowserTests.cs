using Xunit;

namespace MarkdownViewer.Tests;

public sealed class BrowserTests : BrowserHarness
{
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

        // Nothing brings the discarded edits back, not even opening something that fails.
        await EditAndType();
        await Js("window.dispatchEvent(new Event('discard-changes')), location.hash = '#open=missing.md'");
        await Until("document.querySelector('#toast').textContent.includes('not found')");
        await Until("document.querySelector('.prose h1')?.textContent.startsWith('One#')");
        Assert.Equal("false", await Js("window.hostDirty"));
        Assert.Equal("0", await Js("document.querySelectorAll('.CodeMirror').length"));
        Assert.Equal("#open=a.md", await Js("location.hash"));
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

    // The panel, editor and tab of the document on screen, and the names of all tabs with "*" for unsaved.
    private const string Panel = "document.querySelector('.doc:not([hidden])')";
    private const string Editor = Panel + ".querySelector('.CodeMirror').CodeMirror";
    private const string Tabs = """
        [...document.querySelectorAll('.tab')].map((t) => t.querySelector('.tab__name').textContent
          + (t.querySelector('.tab__unsaved').hidden ? '' : '*') + (t.classList.contains('is-active') ? '!' : '')).join(' ')
        """;

    private Task Press(string key, int code, int modifiers = 0) =>
        Send("Input.dispatchKeyEvent", new { type = "rawKeyDown", key, code = key, windowsVirtualKeyCode = code, modifiers });

    private async Task ClickTab(string name) =>
        await Js($"[...document.querySelectorAll('[role=tab]')].find((t) => t.textContent.includes('{name}')).click()");

    private void WriteLong(string name, string heading) => File.WriteAllText(Path.Combine(Root, name),
        string.Concat(Enumerable.Range(1, 12).Select(i => $"## {heading} {i}\n\n{string.Concat(Enumerable.Repeat("text\n\n", 20))}")));

    [EdgeFact]
    public async Task Switching_tabs_keeps_edits_undo_mode_and_scroll()
    {
        WriteLong("long.md", "Part");
        WriteLong("view.md", "Part");
        await Open("long.md");
        await EditAndType();
        await Js($"{Editor}.scrollTo(null, 700)");
        await Until($"{Panel}.querySelectorAll('.prose h2').length === 12");
        await Js($"{Panel}.querySelector('.editor-pane__preview').scrollTop = 300");
        // A font that arrives late changes the line heights, and the browser then moves the scroll position itself.
        await Js("document.fonts.ready.then(() => new Promise((done) => requestAnimationFrame(() => requestAnimationFrame(done))))");
        var editorTop = await Js($"{Editor}.getScrollInfo().top");
        Assert.NotEqual("0", editorTop);

        await Open("view.md");
        await Js($"{Panel}.querySelector('.reader').scrollTo({{ top: 900, behavior: 'instant' }})");
        Assert.Equal("long.md* view.md!", await Js(Tabs));
        Assert.Equal("false", await Js("!!document.querySelector('.doc:not([hidden]) .CodeMirror') || document.querySelector('#save-btn').hidden === false"));

        await ClickTab("long.md");
        Assert.Equal("long.md*! view.md", await Js(Tabs));
        Assert.Equal(editorTop, await Js($"{Editor}.getScrollInfo().top"));
        Assert.Equal("300", await Js($"{Panel}.querySelector('.editor-pane__preview').scrollTop"));
        Assert.Equal("false", await Js("document.querySelector('#save-btn').disabled"));
        await Js($"{Editor}.undo()");
        Assert.Equal("## Part 1", await Js($"{Editor}.getLine(0)"));
        Assert.Equal("false", await Js("window.hostDirty"));

        await Open("view.md"); // already open: activates its tab
        Assert.Equal("long.md view.md!", await Js(Tabs));
        Assert.Equal("900", await Js($"{Panel}.querySelector('.reader').scrollTop"));
        Assert.Equal("undefined", await Js("window.asked"));
    }

    [EdgeFact]
    public async Task A_save_that_finishes_after_a_switch_marks_its_own_tab()
    {
        await Open("a.md");
        await EditAndType();
        await Js("window.hold = (url, options) => options?.method === 'PUT', document.querySelector('#save-btn').click()");
        await Until("window.held.length === 1");
        await Js($"{Editor}.replaceRange('Y', {{ line: 0, ch: 6 }})"); // typed during the save

        await Open("sub/b.md");
        await EditAndType();
        Assert.Equal("a.md* b.md*!", await Js(Tabs));

        // Closing waits for the save. Then only the text typed during it is unsaved.
        await Js("window.answer = false, document.querySelector('.tab__close').click()");
        Assert.Equal("undefined", await Js("window.asked"));
        await Js("window.release()");
        await Until("window.asked === 1");
        Assert.Equal("a.md* b.md*!", await Js(Tabs));
        Assert.Equal("# OneX\r\n\r\ntext\r\n", File.ReadAllText(Path.Combine(Root, "a.md")));
        Assert.Equal("# Bee\n", File.ReadAllText(Path.Combine(Root, "sub", "b.md")));

        await ClickTab("a.md");
        await Js($"window.hold = null, {Editor}.undo()"); // back to what was saved
        Assert.Equal("a.md! b.md*", await Js(Tabs));
        Assert.Equal("true", await Js("window.hostDirty"));

        await Js($"{Editor}.redo(), document.querySelector('#save-btn').click()");
        await Until($"({Tabs}) === 'a.md! b.md*'");
        Assert.Equal("1", await Js("window.asked")); // no false conflict
        Assert.Equal("# OneXY\r\n\r\ntext\r\n", File.ReadAllText(Path.Combine(Root, "a.md")));
    }

    [EdgeFact]
    public async Task A_conflict_found_after_a_switch_names_its_file()
    {
        await Open("a.md");
        await EditAndType();
        File.WriteAllText(Path.Combine(Root, "a.md"), "outside");
        File.SetLastWriteTimeUtc(Path.Combine(Root, "a.md"), DateTime.UtcNow.AddMinutes(1));
        await Js("window.answer = false, window.hold = (url, options) => options?.method === 'PUT', document.querySelector('#save-btn').click()");
        await Until("window.held.length === 1");
        await Open("sub/b.md");
        await Js("window.release()");
        await Until("window.asked === 1");
        Assert.StartsWith("a.md:", await Js("window.question"));
        Assert.Equal("a.md* b.md!", await Js(Tabs));
        Assert.Equal("outside", File.ReadAllText(Path.Combine(Root, "a.md")));
    }

    [EdgeFact]
    public async Task Closing_asks_only_about_that_tab()
    {
        await Open("a.md");
        await EditAndType();
        await Open("sub/b.md");
        await Js("document.querySelectorAll('.tab__close')[1].click()"); // clean: closes at once
        await Until($"({Tabs}) === 'a.md*!'");
        Assert.Equal("undefined", await Js("window.asked"));
        Assert.Equal("#open=a.md", await Js("location.hash"));

        await Js("window.answer = false, document.querySelector('.tab__close').click()");
        await Until("window.asked === 1");
        Assert.Contains("a.md", await Js("window.question"));
        Assert.Equal("a.md*!", await Js(Tabs));

        await Js("window.answer = true, document.querySelector('.tab__close').click()");
        await Until("document.querySelector('#tabs').hidden");
        Assert.Equal("false", await Js("window.hostDirty"));
        Assert.Equal("false", await Js("document.querySelector('#empty-reader').hidden"));
        Assert.Equal("", await Js("location.hash"));
        Assert.Equal("Markdown Viewer", await Js("document.title"));
        Assert.Equal("true", await Js("document.querySelector('#edit-toggle-btn').disabled"));
        Assert.Equal("# One\r\n\r\ntext\r\n", File.ReadAllText(Path.Combine(Root, "a.md")));
    }

    [EdgeFact]
    public async Task Back_forward_and_links_activate_the_right_tab()
    {
        await Open("a.md");
        await EditAndType();
        await Open("sub/b.md");
        await Js("history.back()");
        await Until($"({Tabs}) === 'a.md*! b.md'");
        Assert.Equal("# OneX", await Js($"{Editor}.getLine(0)"));
        await Js("history.forward()");
        await Until($"({Tabs}) === 'a.md* b.md!'");
        Assert.Equal("#open=sub%2Fb.md", await Js("location.hash"));
        Assert.Equal("undefined", await Js("window.asked"));

        // A link to a missing file leaves the open document and its address alone.
        await Js("location.hash = '#open=missing.md'");
        await Until("location.hash === '#open=sub%2Fb.md'");
        Assert.Equal("a.md* b.md!", await Js(Tabs));

        // Back to a document whose tab was closed opens it again.
        await Js("document.querySelectorAll('.tab__close')[1].click()");
        await Until($"({Tabs}) === 'a.md*!'");
        await Js("location.hash = '#open=sub%2Fb.md'");
        await Until($"({Tabs}) === 'a.md* b.md!'");
    }

    [EdgeFact]
    public async Task The_last_file_clicked_wins_and_a_file_never_gets_two_tabs()
    {
        await Open("a.md");
        await Js("window.hold = (url) => url.includes('/file?')");
        await Js("location.hash = '#open=hostile.md'");
        await Until("window.held.length === 1");
        await Js("location.hash = '#open=sub%2Fb.md'");
        await Until("window.held.length === 2");
        await Js("window.held.reverse(), window.release()");
        await Until($"({Tabs}) === 'a.md b.md!'");

        await Js("location.hash = '#open=hostile.md'");
        await Until("window.held.length === 1");
        await ClickTab("a.md");
        await Js("window.release()");
        await Until("location.hash === '#open=a.md'");
        Assert.Equal("a.md! b.md", await Js(Tabs));
    }

    [EdgeFact]
    public async Task Tabs_work_by_keyboard_and_for_screen_readers()
    {
        await Open("a.md");
        await EditAndType();
        await Open("sub/b.md");
        await Open("hostile.md");
        Assert.Equal("-1 -1 0", await Js("[...document.querySelectorAll('[role=tab]')].map((t) => t.tabIndex).join(' ')"));

        await Js("document.querySelectorAll('[role=tab]')[2].focus()");
        await Press("ArrowRight", 39); // wraps around
        await Until("document.activeElement.textContent.includes('a.md')");
        Assert.Equal("a.md*! b.md hostile.md", await Js(Tabs));
        Assert.Contains("(unsaved)", await Js("document.activeElement.innerText"));
        Assert.Equal("true", await Js("document.activeElement.getAttribute('aria-selected')"));
        Assert.Equal(await Js($"{Panel}.id"), await Js("document.activeElement.getAttribute('aria-controls')"));

        await Press("End", 35);
        await Until($"({Tabs}) === 'a.md* b.md hostile.md!'");
        await Press("ArrowLeft", 37);
        await Until($"({Tabs}) === 'a.md* b.md! hostile.md'");
        await Press("Delete", 46);
        await Until($"({Tabs}) === 'a.md* hostile.md!'");
        Assert.Contains("hostile.md", await Js("document.activeElement.textContent"));
        await Press("Home", 36);
        await Until($"({Tabs}) === 'a.md*! hostile.md'");

        await Js($"{Editor}.focus()");
        await Press("Tab", 9, modifiers: 2); // Ctrl+Tab
        await Until($"({Tabs}) === 'a.md* hostile.md!'");
        await Press("Tab", 9, modifiers: 10); // Ctrl+Shift+Tab
        await Until($"({Tabs}) === 'a.md*! hostile.md'");
        await Press("w", 87, modifiers: 3); // Ctrl+Alt is AltGr, which types a character on some keyboards
        await ClickTab("hostile.md");
        await Press("w", 87, modifiers: 3);
        Assert.Equal("a.md* hostile.md!", await Js(Tabs));
        await ClickTab("a.md");
        Assert.Equal("undefined", await Js("window.asked"));
        await Press("w", 87, modifiers: 2);
        await Until("window.asked === 1");
    }

    [EdgeFact]
    public async Task Table_of_contents_still_follows_after_switching_back()
    {
        WriteLong("one.md", "Part"); // both have the same heading ids
        WriteLong("two.md", "Part");
        const string current = Panel + ".querySelector('.toc a.is-active')?.textContent";
        await Open("one.md");
        await Open("two.md");
        await ClickTab("one.md");
        await Js($"{Panel}.querySelectorAll('.prose h2')[6].scrollIntoView({{ behavior: 'instant' }})");
        await Until($"{current} === 'Part 7'");
        await Js($"{Panel}.querySelectorAll('.toc a')[2].click()");
        await Until($"{current} === 'Part 3'");
        await ClickTab("two.md");
        Assert.Equal("0", await Js($"{Panel}.querySelector('.reader').scrollTop"));
    }

    [EdgeFact]
    public async Task Discarding_reaches_every_unsaved_tab()
    {
        await Open("a.md");
        await EditAndType();
        await Open("hostile.md");
        await Js("document.querySelector('#edit-toggle-btn').click()"); // clean: stays in edit mode
        await Until($"!!{Panel}.querySelector('.CodeMirror')");
        await Open("sub/b.md");
        await EditAndType();
        File.WriteAllText(Path.Combine(Root, "a.md"), "# Changed\n");

        // The answer to the window waits for the drafts to be removed, but not for the reload, whose answer is held back.
        await Js("window.hold = (url) => url.includes('/file?'), window.dispatchEvent(new Event('discard-changes'))");
        await Until("window.hostMessages.join() === 'dirty,dirty,discarded'");
        Assert.Equal("false", await Js("window.hostDirty"));
        Assert.Equal("a.md hostile.md b.md!", await Js(Tabs));
        Assert.Equal("1", await Js("document.querySelectorAll('.CodeMirror').length"));
        Assert.Equal("false", await Js("document.querySelector('#main').textContent.includes('BeeX') || document.querySelector('#main').textContent.includes('OneX')"));
        await Until("window.held.length === 1");
        await Js("window.hold = null, window.release()");
        await Until($"{Panel}.querySelector('h1')?.textContent === 'Bee#'");

        await ClickTab("a.md");
        await Until($"{Panel}.querySelector('h1')?.textContent === 'Changed#'");
        Assert.Equal("undefined", await Js("window.asked"));
    }

    [EdgeFact]
    public async Task A_discarded_tab_whose_file_is_gone_closes()
    {
        await Open("a.md");
        await EditAndType();
        await Open("sub/b.md");
        await Js("window.dispatchEvent(new Event('discard-changes'))");
        File.Delete(Path.Combine(Root, "a.md"));
        await ClickTab("a.md");
        await Until($"({Tabs}) === 'b.md!'");
        Assert.Contains("not found", await Js("document.querySelector('#toast').textContent"));
        Assert.Equal("#open=sub%2Fb.md", await Js("location.hash"));
    }

    [EdgeFact]
    public async Task Text_typed_while_leaving_edit_mode_is_kept()
    {
        await Open("a.md");
        await Js("document.querySelector('#edit-toggle-btn').click()");
        await Until("!!document.querySelector('.CodeMirror')");
        await Js("window.hold = (url) => url.includes('/file?'), document.querySelector('#edit-toggle-btn').click()");
        await Until("window.held.length === 1");
        await Js($"{Editor}.replaceRange('X', {{ line: 0, ch: 5 }})");
        await Js("window.hold = null, document.querySelector('#save-btn').click(), window.release()"); // the save waits until leaving has ended
        await Until($"({Tabs}) === 'a.md!'");
        Assert.Equal("# OneX", await Js($"{Editor}.getLine(0)"));
        Assert.Equal("# OneX\r\n\r\ntext\r\n", File.ReadAllText(Path.Combine(Root, "a.md")));
    }

    [EdgeFact]
    public async Task Diagrams_rendered_in_a_hidden_tab_are_drawn_when_it_is_shown()
    {
        File.WriteAllText(Path.Combine(Root, "diagram.md"), "# D\n\n```mermaid\ngraph TD\n  A[Start here] --> B[End]\n```\n");
        const string diagram = Panel + ".querySelector('.mermaid svg')";
        await Open("diagram.md");
        await Until($"!!{diagram}");
        var width = await Js($"Math.round({diagram}.getBoundingClientRect().width)");
        await Js("window.hold = (url) => url.includes('/render'), document.querySelector('#edit-toggle-btn').click()");
        await Until("window.held.length === 1");

        await Open("a.md");
        await Js("window.release(), document.querySelector('[data-theme-id=dark]').click()");
        await Until("!!document.querySelector('.doc[hidden] .mermaid')");
        await Js("new Promise((done) => setTimeout(done, 300))"); // give a wrong drawing the chance to happen
        Assert.Equal("false", await Js("!!document.querySelector('.doc[hidden] .mermaid svg')"));

        await ClickTab("diagram.md");
        await Until($"!!{diagram}");
        await Js("document.querySelector('#edit-toggle-btn').click()");
        await Until($"!!{Panel}.querySelector('.reader .mermaid svg')");
        Assert.Equal(width, await Js($"Math.round({diagram}.getBoundingClientRect().width)"));
    }

    // Shows the tab again after a theme change, so its diagram is drawn once more, and waits for that.
    private async Task RedrawDiagram(string name, string show)
    {
        await Js("document.querySelectorAll('.mermaid svg').forEach((svg) => { svg.dataset.old = '1'; })");
        await Open("a.md");
        await Js("[...document.querySelectorAll('[data-theme-id]')].find((b) => b.dataset.themeId !== document.documentElement.dataset.theme).click()");
        await Js(show);
        await Until($"document.title.startsWith('{name}') && !!{Panel}.querySelector('.mermaid svg:not([data-old])')");
        await Js("new Promise((done) => requestAnimationFrame(() => requestAnimationFrame(done)))");
    }

    [EdgeFact]
    public async Task A_jump_to_a_heading_is_not_undone_when_diagrams_are_drawn()
    {
        WriteLong("two.md", "Part");
        File.AppendAllText(Path.Combine(Root, "two.md"), "```mermaid\ngraph TD\n  A --> B\n```\n");
        File.WriteAllText(Path.Combine(Root, "a.md"), "[go](two.md#part-9)");
        await Open("two.md");
        await Until($"!!{Panel}.querySelector('.mermaid svg')");

        await RedrawDiagram("two.md", $"{Panel}.querySelector('.prose a').click()");
        var top = double.Parse(await Js($"{Panel}.querySelector('#part-9').getBoundingClientRect().top - {Panel}.getBoundingClientRect().top"),
            System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(top, 0, 100);
    }

    [EdgeFact]
    public async Task Redrawing_a_diagram_keeps_the_scroll_position()
    {
        WriteLong("two.md", "Part");
        File.AppendAllText(Path.Combine(Root, "two.md"), "```mermaid\ngraph TD\n  A --> B --> C --> D --> E --> F\n```\n");
        await Open("two.md");
        await Until($"!!{Panel}.querySelector('.mermaid svg')");
        await Js($"{Panel}.querySelector('.reader').scrollTo({{ top: 1e6, behavior: 'instant' }})");
        var top = await Js($"{Panel}.querySelector('.reader').scrollTop");

        await RedrawDiagram("two.md", "[...document.querySelectorAll('[role=tab]')].find((t) => t.textContent.includes('two.md')).click()");
        Assert.Equal(top, await Js($"{Panel}.querySelector('.reader').scrollTop"));
    }

    [EdgeFact]
    public async Task Going_back_cancels_a_file_that_is_still_loading()
    {
        await Open("a.md");
        await Js("window.hold = (url) => url.includes('/file?'), location.hash = '#open=sub%2Fb.md'");
        await Until("window.held.length === 1");
        await Js("history.back()");
        await Until("location.hash === '#open=a.md'");
        await Js("new Promise((done) => setTimeout(done))"); // hashchange follows the new address
        await Js("window.hold = null, window.release()");
        await Open("hostile.md"); // by then the late answer has been handled
        Assert.Equal("a.md hostile.md!", await Js(Tabs));
    }

    [EdgeFact]
    public async Task An_edit_toggle_waiting_during_a_discard_opens_no_editor()
    {
        await Open("a.md");
        await EditAndType();
        await Js("window.hold = (url) => url.includes('/file?'), document.querySelector('#save-btn').click()");
        await Until("window.held.length === 1");
        await Js("document.querySelector('#edit-toggle-btn').click(), window.dispatchEvent(new Event('discard-changes')), window.release()");
        await Until("window.held.length === 1"); // the reload
        Assert.Equal("0", await Js("document.querySelectorAll('.CodeMirror').length"));
        await Js("window.hold = null, window.release()");
        await Until($"{Panel}.querySelector('h1')?.textContent === 'OneX#'"); // the save had already reached the disk
    }

    [EdgeFact]
    public async Task Closing_with_the_button_keeps_the_keyboard_focus()
    {
        await Send("Emulation.setDeviceMetricsOverride", new { width = 1200, height = 800, deviceScaleFactor = 1, mobile = false });
        await Open("a.md");
        await Open("sub/b.md");
        const string close = "(() => { const button = document.querySelector('.tab__close'); button.focus(); button.click(); })()";
        await Js(close);
        await Until($"({Tabs}) === 'b.md!'");
        Assert.Contains("b.md", await Js("document.activeElement.closest('[role=tab]')?.textContent"));
        await Js(close);
        await Until("document.querySelector('#tabs').hidden");
        Assert.Equal("search-input", await Js("document.activeElement.id"));
    }
}
