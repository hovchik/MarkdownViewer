using System.Text.Json;
using Xunit;

namespace MarkdownViewer.Tests;

/// <summary>Jumping to a search match, synced scrolling of editor and preview, and quick open.</summary>
public sealed class NavigationTests : BrowserHarness
{
    private const string Panel = "document.querySelector('.doc:not([hidden])')";
    private const string Reader = Panel + ".querySelector('.reader')";
    private const string Preview = Panel + ".querySelector('.editor-pane__preview')";
    private const string Editor = Panel + ".querySelector('.CodeMirror').CodeMirror";

    private const int Ctrl = 2;

    // match(): the highlighted text. marked(): the block marked instead. visible(x): whether all of a range or element is
    // on screen, not cut off by anything that scrolls. frames(): two drawn frames later.
    private const string Helpers = """
        window.match = () => [...(CSS.highlights.get('search-match') ?? [])].map(String).join('|');
        window.marked = () => [...document.querySelectorAll('.search-match')].map((el) => el.tagName).join('|');
        window.visible = (target) => {
          const at = target.getBoundingClientRect();
          let el = target.startContainer?.parentElement ?? target.parentElement;
          for (; el.closest('.doc'); el = el.parentElement) {
            const box = el.getBoundingClientRect();
            if (getComputedStyle(el).overflowX !== 'visible'
              && (at.left < box.left - 1 || at.right > box.right + 1 || at.top < box.top - 1 || at.bottom > box.bottom + 1)) return false;
          }
          return at.height > 0;
        };
        window.matchVisible = () => { const [range] = CSS.highlights.get('search-match'); return range.startContainer.parentElement.checkVisibility() && window.visible(range); };
        window.frames2 = () => new Promise((done) => requestAnimationFrame(() => requestAnimationFrame(done)));
        window.requests = [];
        const harnessFetch = window.fetch;
        window.fetch = (url, options) => { window.requests.push(url); return harnessFetch(url, options); };
        """;

    private static readonly string Filler = string.Concat(Enumerable.Repeat("filler\n\n", 60));

    private void Write(string name, string text)
    {
        var path = Path.Combine(Root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private async Task Start(string path)
    {
        await Send("Page.addScriptToEvaluateOnNewDocument", new { source = Helpers });
        await Open(path);
    }

    /// <summary>Like <see cref="BrowserHarness.Js"/>, but waits for a promise.</summary>
    private async Task<string> Result(string promise)
    {
        await Js($"void (window.result = undefined, {promise}.then((value) => window.result = String(value), (e) => window.result = `failed: ${{e}}`))");
        await Until("window.result !== undefined");
        return await Js("window.result");
    }

    private Task Frames() => Result("window.frames2()");

    private async Task<double> Number(string expression) =>
        double.Parse(await Js(expression), System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Searches with the box in the sidebar and clicks the result for a file.</summary>
    private async Task Search(string term, string file)
    {
        var json = JsonSerializer.Serialize(term);
        await Js("document.querySelector('#search-results-container').replaceChildren()");
        await Js($"document.querySelector('#search-input').value = {json}, document.querySelector('#search-input').dispatchEvent(new Event('input'))");
        var hit = $"[...document.querySelectorAll('.search-hit')].find((el) => el.querySelector('.search-hit__title').textContent === '{file}')";
        await Until($"!!{hit}");
        await Js($"{hit}.click()");
        await Until($"document.title.startsWith('{file}')");
    }

    private async Task Edit()
    {
        await Js("document.querySelector('#edit-toggle-btn').click()");
        await Until($"!!{Panel}.querySelector('.CodeMirror')");
    }

    private async Task Press(string key, int code, int modifiers = 0, string? text = null) =>
        await Send("Input.dispatchKeyEvent", new { type = text is null ? "rawKeyDown" : "keyDown", key, code = key, windowsVirtualKeyCode = code, modifiers, text = text ?? "" });

    // ---- Search jump ------------------------------------------------------

    [EdgeFact]
    public async Task A_search_result_scrolls_to_the_match_and_highlights_it()
    {
        Write("bold.md", Filler + "some **Needle** here\n\n" + Filler);
        Write("code.md", Filler + "```js\nconst x = 1;\nconst " + new string('y', 300) + " = 'thread', z = 1;\n```\n\n" + Filler);
        Write("table.md", Filler + "| a | b | c |\n|---|---|---|\n| 1 | 2 | the button |\n\n" + Filler);
        Write("html.md", "<h1 align=\"center\">Banner</h1>\n\n" + Filler + "<p align=\"center\">a <b>ribbon</b></p>\n\n" + Filler + "note[^1]\n\n[^1]: foot\n");
        Write("details.md", Filler + "<details><summary>More</summary>\n\nfolded lace\n\n</details>\n\n" + Filler);
        await Start("a.md");

        foreach (var (term, file, text) in new[]
        {
            ("needle", "bold.md", "Needle"), ("thread', z = 1", "code.md", "thread', z = 1"), ("button", "table.md", "button"),
            ("ribbon", "html.md", "ribbon"), ("banner", "html.md", "Banner"), ("lace", "details.md", "lace"),
        })
        {
            await Search(term, file);
            await Until($"window.match() === {JsonSerializer.Serialize(text)}");
            Assert.Equal("true", await Js("window.matchVisible()"));
            Assert.Equal("", await Js("window.marked()"));
        }
        Assert.Equal("TD", await Js("(document.querySelector('[id^=doc-panel] td:nth-child(3)')).tagName"));
        // Colouring the code replaces its text, so the match must be looked up after that.
        Assert.Equal("true", await Js("!!document.querySelector('.hljs-string')"));
    }

    [EdgeFact]
    public async Task A_match_in_a_later_column_is_scrolled_into_view_on_a_narrow_screen()
    {
        Write("wide.md", Filler + $"| {new string('a', 60)} | {new string('b', 60)} | c |\n|---|---|---|\n| 1 | 2 | the button |\n\n" + Filler);
        await Send("Emulation.setDeviceMetricsOverride", new { width = 390, height = 800, deviceScaleFactor = 1, mobile = false });
        await Start("a.md");
        await Search("button", "wide.md");
        await Until("window.match() === 'button'");
        Assert.Equal("true", await Js("window.matchVisible()"));
    }

    [EdgeFact]
    public async Task A_match_without_visible_text_marks_its_block()
    {
        Write("link.md", Filler + "see [this](https://example.invalid/needle)\n\n" + Filler);
        Write("cell.md", Filler + "| a | b |\n|---|---|\n| 1 | [this](https://example.invalid/thread) |\n\n" + Filler);
        Write("math.md", Filler + "$$\nzq = \\frac{1}{2}\n$$\n\n" + Filler);
        await Start("a.md");

        await Search("needle", "link.md");
        await Until("window.marked() === 'P'");
        Assert.Equal("true", await Js("window.visible(document.querySelector('.search-match'))"));

        await Search("thread", "cell.md");
        await Until("window.marked() === 'TR'");
        Assert.Equal("true", await Js("window.visible(document.querySelector('.search-match'))"));

        await Search("frac", "math.md"); // the source is in the page for screen readers, but can't be seen
        await Until("window.marked() === 'DIV'");
        Assert.Equal("", await Js("window.match()"));
        Assert.Equal("true", await Js("window.visible(document.querySelector('.search-match'))"));
        await Search("zq", "math.md");
        await Until("window.match() === 'zq' && !document.querySelector('.search-match')");
        Assert.Equal("false", await Js("!![...CSS.highlights.get('search-match')][0].startContainer.parentElement.closest('.katex-mathml')"));
    }

    [EdgeFact]
    public async Task Front_matter_and_file_name_matches_open_at_the_top()
    {
        Write("front.md", "---\ntitle: needle\n---\n\n" + Filler + "a later needle\n");
        Write("thread.md", Filler);
        await Start("front.md");
        await Js($"{Reader}.scrollTo({{ top: 900, behavior: 'instant' }})");
        await Open("thread.md");
        await Js($"{Reader}.scrollTo({{ top: 900, behavior: 'instant' }})");

        await Search("needle", "front.md");
        await Until($"{Reader}.scrollTop === 0");
        await Search("thread", "thread.md");
        await Until($"{Reader}.scrollTop === 0");
        Assert.Equal("", await Js("window.match() + window.marked()"));
    }

    [EdgeFact]
    public async Task A_match_is_selected_in_a_tab_in_edit_mode()
    {
        Write("long.md", Filler + "a Needle\n\n" + Filler + "another needle\n");
        await Start("long.md");
        await Edit();
        await Js($"{Editor}.replaceRange('new\\n\\nlines\\n\\n', {{ line: 0, ch: 0 }})"); // the match is now further down
        await Js("document.querySelector('#search-input').focus()");

        await Search("needle", "long.md");
        await Until($"{Editor}.getSelection() === 'Needle'");
        Assert.Equal("124", await Js($"{Editor}.getCursor().line"));
        Assert.Equal("true", await Js($"(({{ top, clientHeight }}, line) => line > top && line < top + clientHeight)({Editor}.getScrollInfo(), {Editor}.heightAtLine(124, 'local'))"));
        Assert.Equal("true", await Js($"{Editor}.hasFocus()"));
        // The preview follows.
        await Until($"window.visible([...{Panel}.querySelectorAll('.prose p')].find((p) => p.textContent === 'a Needle'))");
        Assert.Equal("undefined", await Js("window.asked"));
    }

    [EdgeFact]
    public async Task A_jump_waits_for_diagrams_and_is_dropped_when_the_user_moves_on()
    {
        Write("two.md", "```mermaid\ngraph TD\n  A --> B --> C --> D --> E --> F --> G\n```\n\n" + Filler + "the needle\n\n" + Filler);
        await Start("a.md");
        await Search("needle", "two.md");
        await Until("window.match() === 'needle'");
        Assert.Equal("true", await Js($"!!{Panel}.querySelector('.mermaid svg') && window.matchVisible()"));

        // Its diagram is drawn again when the tab is shown, which changes the height.
        await Open("a.md");
        await Js("CSS.highlights.clear()");
        await Js("[...document.querySelectorAll('[data-theme-id]')].find((b) => b.dataset.themeId !== document.documentElement.dataset.theme).click()");
        await Search("needle", "two.md");
        await Until("window.match() === 'needle'");
        await Frames();
        Assert.Equal("true", await Js("window.matchVisible()"));

        await Open("a.md");
        await Js("CSS.highlights.clear()");

        // Another tab is chosen while the diagram is drawn.
        await Js("[...document.querySelectorAll('[data-theme-id]')].find((b) => b.dataset.themeId !== document.documentElement.dataset.theme).click()");
        await Js("window.switched = 0, new MutationObserver((_, o) => { if (document.title.startsWith('two.md')) { o.disconnect(); window.switched++; [...document.querySelectorAll('[role=tab]')].find((t) => t.textContent.includes('a.md')).click(); } }).observe(document.querySelector('title'), { childList: true })");
        await Js("document.querySelector('#search-input').value = 'needle', document.querySelector('#search-input').dispatchEvent(new Event('input'))");
        await Until("document.querySelectorAll('.search-hit').length === 1");
        await Js("document.querySelector('.search-hit').click()");
        await Until("window.switched === 1 && document.title.startsWith('a.md')");
        await Result("new Promise((done) => setTimeout(done, 300))"); // nothing may happen, so there is nothing to wait for
        Assert.Equal("", await Js("window.match() + window.marked()"));

        // Another tab is chosen while the file is loaded.
        await Js("window.hold = (url) => url.includes('/file?')");
        Write("three.md", "a needle\n");
        await Js("document.querySelector('#search-input').value = 'needle', document.querySelector('#search-input').dispatchEvent(new Event('input'))");
        const string hit = "[...document.querySelectorAll('.search-hit')].find((el) => el.textContent.includes('three.md'))";
        await Until($"!!{hit}");
        await Js($"{hit}.click()");
        await Until("window.held.length === 1");
        await Js("[...document.querySelectorAll('[role=tab]')].find((t) => t.textContent.includes('two.md')).click()");
        await Js("window.hold = null, window.release()");
        await Frames();
        Assert.StartsWith("two.md", await Js("document.title"));
        Assert.Equal("", await Js("window.match()"));
    }

    [EdgeFact]
    public async Task A_highlight_changes_no_html_and_disappears_when_the_file_is_reloaded()
    {
        Write("long.md", Filler + "some **needle** here\n\n" + Filler);
        await Start("long.md");
        var html = await Js($"{Panel}.querySelector('.prose').innerHTML");
        await Search("needle", "long.md");
        await Until("window.match() === 'needle'");
        Assert.Equal(html, await Js($"{Panel}.querySelector('.prose').innerHTML"));
        var top = await Js($"{Reader}.scrollTop");

        Write("long.md", Filler + "some **needle** here\n\n" + Filler + "New end\n");
        await Until($"{Panel}.querySelector('.prose').textContent.includes('New end')");
        await Frames();
        Assert.Equal("", await Js("window.match() + window.marked()"));
        Assert.Equal(top, await Js($"{Reader}.scrollTop"));
    }

    [EdgeFact]
    public async Task Line_numbers_in_a_documents_own_html_do_not_mislead_the_jump()
    {
        Write("odd.md", "<p data-line=\"x\" data-end=\"9999\">a</p>\n<p data-line=\"1e9\" data-end=\"9999\">b</p>\n<p data-line=\"-5\" data-end=\"9999\">c</p>\n\n"
            + Filler + "see [this](https://example.invalid/needle)\n\n" + Filler);
        await Start("a.md");
        await Search("needle", "odd.md");
        await Until("window.marked() === 'P'");
        Assert.Equal("see this", await Js("document.querySelector('.search-match').textContent"));
    }

    // ---- Synced scrolling -------------------------------------------------

    /// <summary>A document whose source and preview have very different heights, partly known only after drawing.</summary>
    private async Task OpenMixed()
    {
        Write("tall.svg", "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"400\" height=\"900\"><rect width=\"400\" height=\"900\" fill=\"teal\"/></svg>");
        var rows = string.Concat(Enumerable.Range(1, 25).Select(i => $"| {i} | cell |\n"));
        var code = string.Concat(Enumerable.Range(1, 60).Select(i => $"const line{i} = {i};\n"));
        Write("mixed.md", "---\ntitle: x\n---\n\n# Start\n\n" + Filler + "![tall](tall.svg)\n\n## After image\n\n" + Filler
            + "| a | b |\n|---|---|\n" + rows + "\n## After table\n\n```js\n" + code + "```\n\n## After code\n\n"
            + "<p data-line=\"3\">odd</p>\n<p data-line=\"560\">odd</p>\n\n" + Filler
            + "```mermaid\ngraph TD\n  A --> B --> C --> D --> E --> F --> G\n```\n\n## After diagram\n\nword[^1]\n\n[^1]: A note.\n\n" + Filler);
        await Start("mixed.md");
        await Edit();
        await Until($"!!{Panel}.querySelector('.mermaid svg') && {Panel}.querySelector('.prose img')?.naturalHeight === 900");
        await Result("document.fonts.ready");
        await Frames();
    }

    /// <summary>Turns the real mouse wheel over one of the panes.</summary>
    private async Task Wheel(string pane, int deltaY)
    {
        var box = $"{Panel}.querySelector('{pane}').getBoundingClientRect()";
        var x = await Number($"{box}.left + {box}.width / 2");
        var y = await Number($"{box}.top + {box}.height / 2");
        await Send("Input.dispatchMouseEvent", new { type = "mouseWheel", x, y, deltaX = 0, deltaY });
    }

    private const string Positions = "`${" + Editor + ".getScrollInfo().top} ${" + Preview + ".scrollTop}`";

    /// <summary>Waits for the end of smooth scrolling.</summary>
    private Task Settled() => Result($$"""
        (async () => { for (let before; before !== {{Positions}};) { before = {{Positions}}; for (let i = 0; i < 5; i++) await window.frames2(); } })()
        """);

    private const string Blocks = Panel + ".querySelectorAll('.prose > [data-line], .prose > pre > [data-line], .prose tr')";

    [EdgeFact]
    public async Task The_preview_follows_the_editor()
    {
        await OpenMixed();
        await Wheel(".CodeMirror", 100);
        await Until($"{Preview}.scrollTop > 0");

        // Every block at the top of the editor must be visible in the preview.
        Assert.Equal("", await Result($$"""
            (async () => {
              const cm = {{Editor}}, preview = {{Preview}}, wrong = [];
              const max = () => cm.getScrollInfo().height - cm.getScrollInfo().clientHeight;
              for (const block of {{Blocks}}) {
                const line = +block.dataset.line;
                if (block.textContent === 'odd' || line > cm.lineCount()) continue;
                const top = cm.heightAtLine(line - 1, 'local');
                if (top > max()) break;
                cm.scrollTo(null, top);
                await window.frames2();
                const at = block.getBoundingClientRect(), box = preview.getBoundingClientRect();
                if (at.bottom < box.top - 1 || at.top > box.bottom || Math.abs(cm.getScrollInfo().top - top) > 1) wrong.push(`${line}: ${at.top - box.top}`);
              }
              return wrong.join();
            })()
            """));
        await Js($"{Editor}.scrollTo(null, 0)");
        await Until($"{Preview}.scrollTop === 0");
    }

    [EdgeFact]
    public async Task The_editor_follows_the_preview()
    {
        await OpenMixed();
        await Wheel(".editor-pane__preview", 300);
        await Until($"{Editor}.getScrollInfo().top > 0");

        Assert.Equal("", await Result($$"""
            (async () => {
              const cm = {{Editor}}, preview = {{Preview}}, wrong = [];
              for (const block of {{Blocks}}) {
                if (block.textContent === 'odd') continue;
                const line = +block.dataset.line;
                preview.scrollTop += block.getBoundingClientRect().top - preview.getBoundingClientRect().top;
                const { scrollTop } = preview;
                await window.frames2();
                const { top, clientHeight } = cm.getScrollInfo();
                const at = cm.heightAtLine(line - 1, 'local');
                if (at < top - 30 || at > top + clientHeight || preview.scrollTop !== scrollTop) wrong.push(`${line}: ${at - top}`);
              }
              return wrong.join();
            })()
            """));
        await Js($"{Preview}.scrollTop = 0");
        await Until($"{Editor}.getScrollInfo().top === 0");
    }

    [EdgeFact]
    public async Task The_panes_do_not_push_each_other()
    {
        await OpenMixed();
        foreach (var pane in new[] { ".CodeMirror", ".editor-pane__preview", ".CodeMirror" })
        {
            var before = await Js(Positions);
            await Wheel(pane, 700);
            await Until($"{Positions} !== '{before}'");
            // Smooth scrolling ends, and from then on nothing moves any more.
            await Settled();
            var settled = await Js(Positions);
            for (var i = 0; i < 5; i++) await Frames();
            Assert.Equal(settled, await Js(Positions));
        }
    }

    [EdgeFact]
    public async Task Typing_leaves_the_editor_where_it_is_and_the_preview_beside_it()
    {
        await OpenMixed();
        // The user looked around in the preview last: below the image and the diagram, then at the very end, where the
        // preview is too short for a moment while it is drawn again.
        await Wheel(".editor-pane__preview", 100);
        await Until($"{Editor}.getScrollInfo().top > 0");
        await Settled();
        foreach (var target in new[] { $"[...{Panel}.querySelectorAll('h2')].at(-1).getBoundingClientRect().top - {Preview}.getBoundingClientRect().top", "1e6" })
        {
            await Js($"{Preview}.dispatchEvent(new PointerEvent('pointerdown')), {Preview}.scrollTop += {target}");
            await Settled();
            var editorTop = await Js($"{Editor}.getScrollInfo().top");
            var previewTop = await Number($"{Preview}.scrollTop");

            var words = await Js($"{Preview}.querySelector('.prose').textContent.split('xx').length");
            // In front of a word, so the preview ends up exactly as high as before.
            await Js($"{Editor}.focus(), {Editor}.setCursor({{ line: {Editor}.getValue().split('\\n').findIndex((text, i) => i > {Editor}.lineAtHeight({editorTop}, 'local') && /^(filler|word)/.test(text)), ch: 0 }}, null, {{ scroll: false }})");
            await Press("x", 88, 0, "x");
            await Press("x", 88, 0, "x");
            await Until($"{Preview}.querySelector('.prose').textContent.split('xx').length > {words}");
            await Until($"!!{Panel}.querySelector('.mermaid svg') && {Panel}.querySelector('.prose img').complete");
            await Settled();
            Assert.Equal(editorTop, await Js($"{Editor}.getScrollInfo().top"));
            Assert.InRange(await Number($"{Preview}.scrollTop"), previewTop - 60, previewTop + 60);
        }

        // Typing at the end scrolls the editor, and only for the new line.
        await Js($"{Editor}.setCursor({Editor}.lineCount(), 0)");
        await Press("x", 88, 0, "x");
        await Settled();
        Assert.Equal("true", await Js($"(({{ top, height, clientHeight }}) => top + clientHeight >= height - 30)({Editor}.getScrollInfo())"));
    }

    // ---- Quick open -------------------------------------------------------

    private const string Options = "[...document.querySelectorAll('#quick-open [role=option]')].map((o) => o.dataset.path + (o.getAttribute('aria-selected') === 'true' ? '!' : '')).join(' ')";

    private Task Type(string text) => Send("Input.insertText", new { text });

    [EdgeFact]
    public async Task Quick_open_finds_and_opens_files_by_keyboard()
    {
        Write("deep/er/plan-one.md", "# One\n");
        Write("deep/er/plan-two.md", "# Two\n");
        Write("deep/er/x&amp;<i>y.md".Replace("<i>", "#"), "# Odd\n");
        await Start("a.md");
        await Js("window.addEventListener('keydown', (e) => { window.prevented = e.defaultPrevented; })");

        await Press("p", 80, Ctrl);
        Assert.Equal("true", await Js("window.prevented"));
        Assert.Equal("true INPUT", await Js("document.querySelector('#quick-open').open + ' ' + document.activeElement.tagName"));
        await Press("p", 80, Ctrl); // again, while it is open
        Assert.Equal("true", await Js("window.prevented"));

        await Type("plan");
        await Until($"({Options}) === 'deep/er/plan-one.md! deep/er/plan-two.md'");
        Assert.Equal("true true", await Js("""
            ((input) => (document.getElementById(input.getAttribute('aria-activedescendant')).dataset.path === 'deep/er/plan-one.md')
              + ' ' + input.getAttribute('aria-expanded'))(document.activeElement)
            """));
        await Press("ArrowDown", 40);
        Assert.Equal("deep/er/plan-one.md deep/er/plan-two.md!", await Js(Options));
        await Press("ArrowDown", 40); // wraps around
        Assert.Equal("deep/er/plan-one.md! deep/er/plan-two.md", await Js(Options));
        await Press("ArrowUp", 38);
        await Press("Enter", 13);
        await Until("document.title.startsWith('plan-two.md')");
        Assert.Equal("false", await Js("document.querySelector('#quick-open').open"));

        await Press("p", 80, Ctrl);
        Assert.Equal("", await Js("document.activeElement.value"));
        await Type("er\\x&amp;"); // by path, as Windows writes it; the name is shown as it is
        await Until("document.querySelector('#quick-open [role=option] span')?.textContent === 'x&amp;#y.md'");
        await Press("Escape", 27);
        await Until("!document.querySelector('#quick-open').open");
        Assert.StartsWith("plan-two.md", await Js("document.title"));
    }

    [EdgeFact]
    public async Task Quick_open_says_when_there_are_no_or_too_many_files()
    {
        for (var i = 0; i < 60; i++) Write($"many/note-{i}.md", "");
        await Start("a.md");
        await Press("p", 80, Ctrl);
        await Type("note");
        await Until("document.querySelector('#quick-open [role=status]').textContent === 'Not every match is shown. Type more of the name.'");
        Assert.Equal("50", await Js("document.querySelectorAll('#quick-open [role=option]').length"));
        await Type("zzz");
        await Until("document.querySelector('#quick-open [role=status]').textContent === 'No files found.'");
        Assert.Equal("", await Js(Options));
    }

    [EdgeFact]
    public async Task Quick_open_ignores_late_answers_and_waits_for_the_right_one()
    {
        Write("plan-one.md", "");
        Write("plan-two.md", "");
        await Start("a.md");
        await Press("p", 80, Ctrl);
        await Js("window.hold = (url) => url.endsWith('q=plan')");
        await Type("plan");
        await Until("window.held.length === 1");
        await Type("-two");
        await Until($"({Options}) === 'plan-two.md!'");
        await Js("window.release()");
        await Frames();
        Assert.Equal("plan-two.md!", await Js(Options));

        // Enter before the answer opens what was typed, not what is still in the list.
        await Js("document.querySelector('#quick-open input').select()");
        await Type("plan-one");
        await Press("Enter", 13);
        await Until("document.title.startsWith('plan-one.md')");

        // Closed before the answer: nothing opens.
        await Press("p", 80, Ctrl);
        await Js("window.hold = (url) => url.includes('names=true')");
        await Type("plan-two");
        await Press("Enter", 13);
        await Until("window.held.length === 1");
        await Press("Escape", 27);
        await Until("!document.querySelector('#quick-open').open");
        await Js("window.hold = null, window.release()");
        await Frames();
        Assert.StartsWith("plan-one.md", await Js("document.title"));
    }

    [EdgeFact]
    public async Task Quick_open_key_on_other_layouts()
    {
        await Start("a.md");
        const string press = "(init) => { const e = new KeyboardEvent('keydown', { bubbles: true, cancelable: true, ...init }); document.body.dispatchEvent(e); return e.defaultPrevented + ' ' + document.querySelector('#quick-open').open; }";
        Assert.Equal("false false", await Js($"({press})({{ key: 'p', ctrlKey: true, altKey: true }})")); // AltGr
        Assert.Equal("false false", await Js($"({press})({{ key: 'p' }})"));
        Assert.Equal("true true", await Js($"({press})({{ key: 'з', keyCode: 80, ctrlKey: true }})"));

        // Other shortcuts must not reach the document behind the dialog.
        await Js($"({press})({{ key: 'w', ctrlKey: true }})");
        await Frames();
        Assert.Equal("1", await Js("document.querySelectorAll('.tab').length"));
        await Js("document.querySelector('#quick-open').close()");
        Assert.Equal("true true", await Js($"({press})({{ key: 'P', metaKey: true, shiftKey: true }})"));
    }
}
