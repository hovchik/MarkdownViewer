using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using MarkdownViewer.Models;

namespace MarkdownViewer.Services;

/// <summary>
/// Keeps unsaved text outside the workspace, so it survives a crash. Each document has one file per
/// server process: a second window must not take over or remove the drafts of one that still runs.
/// </summary>
public class DraftStore(IConfiguration config, IWebHostEnvironment env, WorkspaceService workspace)
{
    private record StoredDraft(string? Path, string? Content, DateTime? BaseModifiedUtc, string? Owner);

    // Relaxed escaping keeps non-Latin text readable in the file.
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly string ProcessName = Process.GetCurrentProcess().ProcessName;

    // Older drafts that were passed over for a newer one of the same document: file, what was served, time written.
    private readonly ConcurrentDictionary<string, (string Served, DateTime Written)> _superseded = new();

    /// <summary>Tells whether the process with this id and name still runs. Replaceable for tests.</summary>
    public Func<int, string, bool> IsLiveOwner { get; set; } = (id, name) =>
    {
        try
        {
            using var process = Process.GetProcessById(id);
            return process.ProcessName == name;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return false; } // not running
    };

    /// <summary>The drafts for files in this workspace. Those left by processes that ended become ours.</summary>
    public List<Draft> List()
    {
        var drafts = new Dictionary<string, (Draft Draft, DateTime Written)>();
        try
        {
            var folder = Folder();
            if (!Directory.Exists(folder)) return [];
            DeleteAbandonedTempFiles(folder);

            // Our own first, then the newest, as only one draft per document is returned.
            var files = new DirectoryInfo(folder).GetFiles("*.json")
                .OrderByDescending(f => OwnerId(f) == Environment.ProcessId).ThenByDescending(f => f.LastWriteTimeUtc);
            foreach (var file in files)
            {
                try
                {
                    var stored = JsonSerializer.Deserialize<StoredDraft>(File.ReadAllBytes(file.FullName), Json);
                    if (stored is not { Path: { } path, Content: { } content, Owner: { } owner }) continue;

                    var resolved = workspace.ResolveSafePath(workspace.ToRelative(path));
                    if (!resolved.Equals(path, WorkspaceService.PathComparison)) continue;

                    var own = OwnFile(folder, path);
                    var foreign = OwnerId(file) != Environment.ProcessId;
                    if (foreign && IsLiveOwner(OwnerId(file), owner)) continue;
                    if (drafts.TryGetValue(own, out var served))
                    {
                        if (file.LastWriteTimeUtc < served.Written) _superseded[file.FullName] = (own, file.LastWriteTimeUtc);
                        continue;
                    }
                    if (foreign) File.Move(file.FullName, own); // fails if we have one, which must not be overwritten
                    drafts.Add(own, (new Draft(workspace.ToRelativeOnDisk(path), content, stored.BaseModifiedUtc), file.LastWriteTimeUtc));
                }
                // Damaged, locked, taken by another window, or outside this workspace: leave it alone, show the rest.
                catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException
                    or ArgumentException or InvalidWorkspacePathException) { }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new IOException("The recovery copies could not be read.", e);
        }
        return [.. drafts.Values.Select(d => d.Draft)];
    }

    /// <summary>Removes unsaved text left by a process that was killed while writing a draft.</summary>
    private static void DeleteAbandonedTempFiles(string folder)
    {
        foreach (var file in new DirectoryInfo(folder).GetFiles(".*.tmp"))
        {
            // Writing takes seconds, so a day-old file is no longer in use. The name check spares other programs' files.
            if (file.LastWriteTimeUtc > DateTime.UtcNow.AddDays(-1)
                || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(file.Name)[1..], "N", out _)) continue;
            try { file.Delete(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* in use: try again next time */ }
        }
    }

    public async Task WriteAsync(string absolutePath, string content, DateTime? baseModifiedUtc)
    {
        try
        {
            var folder = Folder();
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(folder);
            else Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var temp = Path.Combine(folder, $".{Guid.NewGuid():N}.tmp");
            try
            {
                await File.WriteAllBytesAsync(temp, JsonSerializer.SerializeToUtf8Bytes(
                    new StoredDraft(absolutePath, content, baseModifiedUtc, ProcessName), Json));
                File.Move(temp, OwnFile(folder, absolutePath), overwrite: true);
            }
            finally
            {
                File.Delete(temp);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new IOException("The recovery copy could not be saved.", e);
        }
    }

    /// <summary>Removes our draft and the older ones it was served instead of, which would otherwise come back later.</summary>
    public void Delete(string absolutePath)
    {
        try
        {
            var file = OwnFile(Folder(), absolutePath);
            if (File.Exists(file)) File.Delete(file);
            foreach (var (older, (served, written)) in _superseded)
            {
                if (served != file) continue;
                // Written since: a new process got the same id, and this is its text.
                if (File.Exists(older) && File.GetLastWriteTimeUtc(older) == written) File.Delete(older);
                _superseded.TryRemove(older, out _);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new IOException("The recovery copy could not be removed.", e);
        }
    }

    private string Folder()
    {
        if (config["Drafts:Path"] is { Length: > 0 } configured) return Path.GetFullPath(configured, env.ContentRootPath);

        // Empty when the system has no such folder. A relative path could then end up in the workspace.
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create);
        if (appData.Length == 0) throw new IOException("This system has no folder for local app data.");
        return Path.Combine(appData, "MarkdownViewer", "drafts");
    }

    private static string OwnFile(string folder, string absolutePath)
    {
        var key = OperatingSystem.IsWindows() ? absolutePath.ToUpperInvariant() : absolutePath;
        return Path.Combine(folder, $"{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))}-{Environment.ProcessId}.json");
    }

    /// <summary>The process id in a draft's file name, or -1 when it has none.</summary>
    private static int OwnerId(FileInfo file) =>
        int.TryParse(Path.GetFileNameWithoutExtension(file.Name).Split('-')[^1], out var id) ? id : -1;
}
