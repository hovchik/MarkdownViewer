using System.Text;
using System.Text.Json;
using Xunit;

namespace MarkdownViewer.Tests;

/// <summary>Features that meet: unsaved text while files are renamed, deleted, changed outside or can't be written.</summary>
public sealed class InteractionTests : FileActionHarness
{
    private const string Outside = "# Outside\r\n\r\nnew\r\n";

    /// <summary>Types at the very start of the document on screen, which must be in edit mode.</summary>
    private Task Type(string text) => Js($"{Editor}.replaceRange({Json(text)}, {{ line: 0, ch: 0 }})");

    /// <summary>Waits until <paramref name="n"/> more live checks have begun, so the ones before the last are done.</summary>
    private async Task Checks(int n)
    {
        const string count = "window.requests.filter((r) => r.startsWith('GET /api/stat')).length";
        var before = int.Parse(await Js(count));
        await Until($"{count} >= {before + n}");
    }

    /// <summary>Loads the page again from a new server, as after a crash. It finds the drafts that are on disk.</summary>
    private async Task RestartAndOpen(string path)
    {
        await RestartServer();
        await Open(path);
    }

    private string DraftText(string path) => Directory.GetFiles(Drafts, "*.json")
        .Select(f => JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(f)))
        .Single(d => Path.GetRelativePath(Root, d.GetProperty("path").GetString()!).Replace('\\', '/') == path)
        .GetProperty("content").GetString()!;

    // TC1
    [EdgeFact]
    public async Task Renaming_a_hidden_unsaved_tab_keeps_both_texts_apart()
    {
        await Start("a.md");
        await Edit();
        await Type("AAA ");
        await Open("sub/b.md");
        await Edit();
        await Type("BBB ");
        await UntilDrafts("a.md", "sub/b.md");

        await Rename("a.md", "c.md");
        await Until($"({Tabs}) === 'c.md* b.md*!'");
        Assert.Equal("#open=sub%2Fb.md", await Js("location.hash"));
        Assert.Equal("BBB # Bee", await Js($"{Editor}.getLine(0)"));
        await UntilDrafts("c.md", "sub/b.md");

        await Until("!!window.row('c.md')");
        await Js("document.dispatchEvent(new KeyboardEvent('keydown', { key: 'p', ctrlKey: true, bubbles: true, cancelable: true }))");
        await Js("(() => { const i = document.querySelector('#quick-open input'); i.value = 'c.md'; i.dispatchEvent(new Event('input')); })()");
        await Until("!!document.querySelector('#quick-open [role=option][data-path=\"c.md\"]')");
        await Js("document.querySelector('#quick-open [role=option][data-path=\"c.md\"]').click()");
        await Until($"({Tabs}) === 'c.md*! b.md*'");
        Assert.Equal("AAA # One", await Js($"{Editor}.getLine(0)"));

        await RestartAndOpen("c.md");
        await Until("document.querySelectorAll('.tab__unsaved:not([hidden])').length === 2");
        Assert.Equal("2", await Js("document.querySelectorAll('.tab').length"));
        Assert.Equal("AAA # One", await Js($"{Editor}.getLine(0)"));
        await Save();
        await Until("document.querySelectorAll('.tab__unsaved:not([hidden])').length === 1");
        await Open("sub/b.md");
        Assert.Equal("BBB # Bee", await Js($"{Editor}.getLine(0)"));
        await Save();
        await Until("document.querySelectorAll('.tab__unsaved:not([hidden])').length === 0");

        Assert.Equal("undefined", await Js("window.asked"));
        Assert.Equal("AAA # One\r\n\r\ntext\r\n", File.ReadAllText(FilePath("c.md")));
        Assert.Equal("BBB # Bee\n", File.ReadAllText(FilePath("sub/b.md")));
        Assert.False(File.Exists(FilePath("a.md")));
        await UntilDrafts();
    }

    // TC2
    [EdgeFact]
    public async Task A_late_draft_deletion_spares_the_file_that_took_over_the_path()
    {
        Write("b.md", "# Bee\n");
        await Start("a.md");
        await Edit();
        await Type("AAA ");
        await OpenRow("b.md");
        await Edit();
        await Type("BBB ");
        await UntilDrafts("a.md", "b.md");

        await Js("""
            void (window.answerFor = (url, options) => options?.method === 'DELETE' && url.endsWith('/draft?path=a.md')
              ? new Promise((go) => { window.free = go; }).then(() => window.harnessFetch(url, options)).finally(() => { window.freed = true; })
              : undefined)
            """);
        await Rename("a.md", "c.md");
        await Until($"!!window.free && ({Tabs}) === 'c.md* b.md*!'");
        await Until("!!window.row('c.md') && !window.row('a.md')");
        await Rename("b.md", "a.md");
        await Until($"({Tabs}) === 'c.md* a.md*!'");
        await Checks(2); // more than enough for the new draft of a.md, unless that waits for the deletion

        await Js("window.free()");
        await Until("window.freed === true");
        await UntilDrafts("a.md", "c.md");
        Assert.Equal("BBB # Bee\n", DraftText("a.md"));
        Assert.Equal("AAA # One\r\n\r\ntext\r\n", DraftText("c.md"));

        await RestartAndOpen("a.md");
        await Until("document.querySelectorAll('.tab__unsaved:not([hidden])').length === 2");
        Assert.Equal("BBB # Bee", await Js($"{Editor}.getLine(0)"));
        await Open("c.md");
        Assert.Equal("AAA # One", await Js($"{Editor}.getLine(0)"));
    }

    // TC2, when the deletion failed and is made up for later
    [EdgeFact]
    public async Task A_repeated_draft_deletion_spares_the_file_that_took_over_the_path()
    {
        Write("b.md", "# Bee\n");
        await Start("a.md");
        await Edit();
        await Type("AAA ");
        await OpenRow("b.md");
        await Edit();
        await Type("BBB ");
        await UntilDrafts("a.md", "b.md");

        await Js("""
            void (window.answerFor = (url, options) => options?.method === 'DELETE' && url.endsWith('/draft?path=a.md')
              ? Promise.resolve(new Response('{"error":"locked"}', { status: 409 })) : undefined)
            """);
        await Rename("a.md", "c.md");
        await Until("window.toasts.some((t) => t.includes('recovery copy'))");
        await Js("window.answerFor = null");
        await Until("!!window.row('c.md') && !window.row('a.md')");
        await Rename("b.md", "a.md");
        await Until($"({Tabs}) === 'c.md* a.md*!'");
        await UntilDrafts("a.md", "c.md");

        await OpenRow("c.md");
        await Save();
        await Until($"({Tabs}) === 'c.md! a.md*'");
        await Checks(2); // the draft of c.md is removed now
        Assert.Equal("a.md", string.Join(", ", DraftPaths()));
        Assert.Equal("BBB # Bee\n", DraftText("a.md"));
    }

    // TC3
    [EdgeFact]
    public async Task A_reload_that_is_on_its_way_during_a_move_arrives_at_the_new_path()
    {
        await Start("a.md");
        await Edit();
        await MoveDuringReload();
        await Js("window.release()");
        await Until($"{Editor}.getValue() === '# Outside\\n\\nnew\\n'");
        Assert.Equal("a.md!", await Js(Tabs));

        await Type("AAA ");
        await Save();
        await Until("window.toasts.at(-1) === 'Saved'");
        Assert.Equal("undefined", await Js("window.asked"));
        Assert.Equal($"AAA {Outside}", File.ReadAllText(FilePath("moved/a.md")));
        Assert.False(File.Exists(FilePath("a.md")));
        Assert.Equal("false", await Js("window.requests.some((r) => r === 'PUT /api/draft?path=a.md' || r === 'PUT /api/file?path=a.md')"));
        await UntilDrafts();
    }

    // TC3
    [EdgeFact]
    public async Task Unsaved_text_survives_a_move_during_a_reload_and_the_change_is_reported_once()
    {
        await Start("a.md");
        await Edit();
        await Type("AAA ");
        await UntilDrafts("a.md");
        await MoveDuringReload();
        await Js("window.release()");
        const string notice = "\"a.md\" changed on disk. Your unsaved changes are kept.";
        await Until($"window.toasts.includes({Json(notice)})");
        await Checks(3);
        Assert.Equal(notice, await Js("window.toasts.join('|')"));
        Assert.Equal("a.md*!", await Js(Tabs));
        Assert.Equal("AAA # One", await Js($"{Editor}.getLine(0)"));
        await UntilDrafts("moved/a.md");

        await Js("window.answer = false");
        await Save();
        await Until("window.asked === 1");
        await Checks(1);
        Assert.Equal(Outside, File.ReadAllText(FilePath("moved/a.md")));
        Assert.False(File.Exists(FilePath("a.md")));
        Assert.Equal("a.md*!", await Js(Tabs));
        await UntilDrafts("moved/a.md");
    }

    /// <summary>Moves a.md to moved/a.md after a live check has asked for its new text and before it gets the answer.</summary>
    private async Task MoveDuringReload()
    {
        await Js("void (window.hold = (url, options) => url === '/api/file?path=a.md' && !options?.method)");
        Write("a.md", Outside);
        await Until("window.held.length === 1");
        await Js("window.hold = null");
        await Rename("a.md", "moved/a.md");
        await Until("location.hash === '#open=moved%2Fa.md'");
        Assert.Equal("1", await Js("window.held.length"));
    }

    // TC4
    [EdgeFact]
    public async Task Unsaved_text_survives_when_another_program_renames_its_folder()
    {
        await Start("sub/b.md");
        await Edit();
        await Type("BBB ");
        await UntilDrafts("sub/b.md");
        Directory.Move(FilePath("sub"), FilePath("sub2"));
        await Until("window.toasts.length > 0");
        await Checks(3);
        Assert.Equal("\"b.md\" was deleted or renamed outside the app. The text is still here.", await Js("window.toasts.join('|')"));

        await RestartAndOpen("sub/b.md");
        await Until($"({Tabs}) === 'b.md*!'");
        Assert.Equal("Recovered unsaved changes. \"b.md\" is missing or can't be read.", await Js("window.toasts[0]"));
        Assert.Equal("BBB # Bee", await Js($"{Editor}.getLine(0)"));

        await Js("window.answer = false");
        await Save();
        await Until("window.asked === 1");
        await Checks(1);
        Assert.False(Directory.Exists(FilePath("sub")));
        Assert.Equal("b.md*!", await Js(Tabs));
        await UntilDrafts("sub/b.md");

        await Js("window.answer = true");
        await Save();
        await Until($"({Tabs}) === 'b.md!'");
        Assert.Equal("BBB # Bee\n", File.ReadAllText(FilePath("sub/b.md")));
        Assert.Equal("# Bee\n", File.ReadAllText(FilePath("sub2/b.md")));
        await UntilDrafts();
    }

    // TC5
    [EdgeFact]
    public async Task A_recovered_draft_is_saved_in_the_encoding_of_its_file()
    {
        Func<string, byte[]> utf16 = text => [.. Encoding.Unicode.Preamble, .. Encoding.Unicode.GetBytes(text)];
        Func<string, byte[]> ansi = Encoding.Latin1.GetBytes; // the same as Windows-1252 for "é"
        await Start("a.md");
        foreach (var (encode, text) in new[] { (utf16, "# Բարև\r\n\r\ntext\r\n"), (ansi, "# café\r\n\r\ntext\r\n") })
        {
            File.WriteAllBytes(FilePath("a.md"), encode(text));
            await RestartAndOpen("a.md");
            await Edit();
            await Type("AAA ");
            await UntilDrafts("a.md");

            await RestartAndOpen("a.md");
            await Until($"({Tabs}) === 'a.md*!'");
            await Save();
            await Until($"({Tabs}) === 'a.md!'");
            Assert.Equal("undefined", await Js("window.asked"));
            Assert.Equal(encode("AAA " + text), File.ReadAllBytes(FilePath("a.md")));
            await UntilDrafts();
        }
    }

    // TC6
    [EdgeFact]
    public async Task Discarding_by_leaving_edit_mode_removes_the_draft()
    {
        await Start("a.md");
        await Edit();
        await Type("AAA ");
        await UntilDrafts("a.md");

        await Js("window.answer = false, document.querySelector('#edit-toggle-btn').click()");
        await Until("window.asked === 1");
        await Checks(2);
        Assert.Equal("a.md*!", await Js(Tabs));
        Assert.Equal("AAA # One", await Js($"{Editor}.getLine(0)"));
        Assert.Equal("AAA # One\r\n\r\ntext\r\n", DraftText("a.md"));

        await Js("window.answer = true, document.querySelector('#edit-toggle-btn').click()");
        await Until($"!!{Panel}.querySelector('.reader h1')");
        Assert.Equal("One#", await Js($"{Panel}.querySelector('h1').textContent"));
        Assert.Equal("a.md!", await Js(Tabs));
        await UntilDrafts();

        await RestartAndOpen("a.md");
        await Checks(1);
        Assert.Equal("a.md!", await Js(Tabs));
        Assert.Equal("false", await Js($"!!{Panel}.querySelector('.CodeMirror')"));
        Assert.Equal("", await Js("window.toasts.join('|')"));
        Assert.Equal("# One\r\n\r\ntext\r\n", File.ReadAllText(FilePath("a.md")));
    }

    // TC7
    [EdgeFact]
    public async Task Undoing_an_outside_change_does_not_overwrite_it_without_a_question()
    {
        await Start("a.md");
        await Edit();
        await Type("AAA ");
        await Save();
        await Until($"({Tabs}) === 'a.md!' && window.toasts.at(-1) === 'Saved'");
        Write("a.md", Outside);
        await Until($"{Editor}.getValue() === '# Outside\\n\\nnew\\n'");

        await Js($"window.answer = false, {Editor}.undo()");
        await Save();
        await Checks(2);
        // Either undo stops at the loaded version, or saving asks and the answer is no.
        Assert.Equal(Outside, File.ReadAllText(FilePath("a.md")));
    }

    // TC8
    [EdgeFact]
    public async Task Text_kept_after_a_delete_can_be_recovered_and_saved()
    {
        await Start("a.md");
        await Edit();
        await Js("window.answer = true, window.press('a.md', 'Delete')");
        await Until("window.sent.length === 1");
        await Type("late");
        File.Delete(FilePath("a.md"));
        await Js("window.deleteResult('a.md', true)");
        await Until("!window.row('a.md')");
        await UntilDrafts("a.md");

        await RestartAndOpen("a.md");
        await Until($"({Tabs}) === 'a.md*!'");
        Assert.Equal("late# One", await Js($"{Editor}.getLine(0)"));
        Assert.False(File.Exists(FilePath("a.md")));
        await Js("window.answer = true");
        await Save();
        await Until($"({Tabs}) === 'a.md!'");
        Assert.Equal("1", await Js("window.asked"));
        Assert.Equal("late# One\r\n\r\ntext\r\n", File.ReadAllText(FilePath("a.md")));
        await UntilDrafts();
    }

    // TC11
    [EdgeFact]
    public async Task A_save_that_fails_keeps_the_text_and_can_be_repeated()
    {
        var file = FilePath("a.md");
        await Start("a.md");
        await Edit();
        await Type("AAA ");
        await UntilDrafts("a.md");
        File.SetAttributes(file, FileAttributes.ReadOnly);
        try
        {
            await Save();
            await Until("window.toasts.some((t) => t.includes('read-only'))");
            await Checks(2);
            Assert.Equal("a.md*!", await Js(Tabs));
            Assert.Equal("AAA # One", await Js($"{Editor}.getLine(0)"));
            Assert.Equal("true", await Js("window.hostDirty"));
            Assert.Equal("# One\r\n\r\ntext\r\n", File.ReadAllText(file));
            Assert.Empty(Directory.GetFiles(Root, "*.tmp"));
            Assert.Equal("AAA # One\r\n\r\ntext\r\n", DraftText("a.md"));
        }
        finally
        {
            File.SetAttributes(file, FileAttributes.Normal); // or the folder can't be removed
        }

        await Save();
        await Until($"({Tabs}) === 'a.md!'");
        Assert.Equal("false", await Js("window.hostDirty"));
        Assert.Equal("undefined", await Js("window.asked"));
        Assert.Equal("AAA # One\r\n\r\ntext\r\n", File.ReadAllText(file));
        await UntilDrafts();
    }
}
