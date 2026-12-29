using System.Globalization;
using System.Text;
using MarkdownViewer.Models;

namespace MarkdownViewer.Services;

/// <summary>Thrown when a requested path escapes the configured workspace root or is otherwise invalid.</summary>
public class InvalidWorkspacePathException(string message) : Exception(message);

/// <summary>Thrown when a file changed on disk after the client loaded it, so saving would lose those changes.</summary>
public class FileChangedException() : IOException("This file was changed or deleted outside the editor since you opened it.");

/// <summary>
/// All filesystem access for the markdown workspace goes through here. Incoming relative paths are
/// resolved and validated against the configured root by <see cref="ResolveSafePath"/> so a caller
/// can never read or write outside the workspace folder (no "..", no absolute paths, no links).
/// </summary>
public class WorkspaceService
{
    private readonly string _rootPath;
    private static readonly string[] AllowedExtensions = [".md", ".markdown", ".mdx"];
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    // Strict, so a character the old encoding can't store fails the save instead of turning into "?".
    private static readonly Encoding Ansi = CodePagesEncodingProvider.Instance.GetEncoding(
        1252, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)!;

    private static readonly TimeSpan TreeScanTime = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan SearchTime = TimeSpan.FromSeconds(10);
    private const int MaxHits = 50;

    public static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    // The defaults skip hidden/system entries and folders we have no permission to read.
    private static readonly EnumerationOptions Enumeration = new();

    public WorkspaceService(IConfiguration config, IWebHostEnvironment env)
    {
        var configured = config["Workspace:RootPath"] ?? "SampleDocs";

        // GetFullPath also normalizes "C:/notes" to "C:\notes", which the prefix checks below rely on.
        _rootPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(configured, env.ContentRootPath));

        Directory.CreateDirectory(_rootPath);
    }

    public string RootPath => _rootPath;

    /// <summary>Resolves a client-supplied relative path to an absolute path, guaranteed to live under the root.</summary>
    public string ResolveSafePath(string? relativePath)
    {
        relativePath = (relativePath ?? "").Replace('\\', '/').TrimStart('/');

        var segments = relativePath.Split('/');
        if (segments.Contains(".."))
            throw new InvalidWorkspacePathException("Path traversal is not allowed.");

        // Besides being invalid, ':' would address an NTFS alternate data stream ("a:b.md").
        if (segments.Any(s => s.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            throw new InvalidWorkspacePathException("The path contains characters that are not allowed.");

        var combined = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(_rootPath, relativePath)));
        if (combined == _rootPath) return combined;

        // A drive root ("C:\") keeps its trailing separator even after trimming.
        var prefix = Path.EndsInDirectorySeparator(_rootPath) ? _rootPath : _rootPath + Path.DirectorySeparatorChar;
        if (!combined.StartsWith(prefix, StringComparison.Ordinal))
            throw new InvalidWorkspacePathException("Resolved path escapes the workspace root.");

        for (var p = combined; p.Length > _rootPath.Length; p = Path.GetDirectoryName(p)!)
        {
            if (IsLink(new FileInfo(p)))
                throw new InvalidWorkspacePathException("Symbolic links and junctions are not followed.");
        }

        return combined;
    }

    // Checks LinkTarget too because cloud placeholders (OneDrive) are reparse points but not links.
    private static bool IsLink(FileSystemInfo info) =>
        (info.Exists || Directory.Exists(info.FullName))
        && info.Attributes.HasFlag(FileAttributes.ReparsePoint)
        && info.LinkTarget is not null;

    public static bool IsMarkdownFile(string path) =>
        AllowedExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    public string ToRelative(string absolutePath)
    {
        var rel = Path.GetRelativePath(_rootPath, absolutePath).Replace('\\', '/');
        return rel == "." ? "" : rel;
    }

    /// <summary>
    /// Like <see cref="ToRelative"/>, but in the letter case stored on disk, so one file has one path
    /// however it was typed. Parts that are missing or can't be listed stay as given.
    /// </summary>
    public string ToRelativeOnDisk(string absolutePath)
    {
        var relative = ToRelative(absolutePath);
        if (!OperatingSystem.IsWindows()) return relative;

        var segments = relative.Split('/');
        var folder = _rootPath;
        for (var i = 0; i < segments.Length; i++)
        {
            segments[i] = NameOnDisk(folder, segments[i]);
            folder = Path.Combine(folder, segments[i]);
        }
        return string.Join('/', segments);
    }

    private static string NameOnDisk(string folder, string name)
    {
        try
        {
            var matches = new DirectoryInfo(folder).EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0 })
                .Select(i => i.Name).Where(n => n.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
            // Windows folders can be made case-sensitive, so prefer the exact name.
            return matches.Contains(name) ? name : matches.FirstOrDefault() ?? name;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return name; }
    }

    /// <summary>
    /// Builds the tree below a folder. When that takes too long (a home folder, a whole drive), the
    /// folders not reached yet get null children, and the client asks for them when they are opened.
    /// </summary>
    public FileNode BuildTree(string absolutePath) =>
        BuildNode(new DirectoryInfo(absolutePath), ToRelative(absolutePath), DateTime.UtcNow + TreeScanTime);

    private static FileNode BuildNode(DirectoryInfo dir, string relativePath, DateTime deadline)
    {
        var children = new List<FileNode>();
        foreach (var (info, path) in List(dir, relativePath))
        {
            if (info is not DirectoryInfo sub)
                children.Add(new FileNode { Name = info.Name, Path = path });
            else if (DateTime.UtcNow > deadline)
                children.Add(new FileNode { Name = info.Name, Path = path, Type = "dir" });
            else
            {
                try
                {
                    var child = BuildNode(sub, path, deadline);
                    if (child.Children!.Count > 0) children.Add(child);
                }
                catch (IOException) { /* folder vanished or went offline mid-scan; show the rest */ }
            }
        }

        return new FileNode { Name = dir.Name, Path = relativePath, Type = "dir", Children = children };
    }

    /// <summary>The subfolders, then the markdown files, that the app shows for one folder.</summary>
    private static IEnumerable<(FileSystemInfo Info, string RelativePath)> List(DirectoryInfo dir, string relativePath) =>
        dir.EnumerateFileSystemInfos("*", Enumeration)
            .Where(i => (i is DirectoryInfo ? !i.Name.StartsWith('.') : IsMarkdownFile(i.Name)) && !IsLink(i))
            .OrderBy(i => i is not DirectoryInfo)
            .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .Select(i => (i, relativePath.Length == 0 ? i.Name : $"{relativePath}/{i.Name}"));

    public async Task<string> ReadFileAsync(string absolutePath)
    {
        var bytes = await File.ReadAllBytesAsync(absolutePath);
        using var reader = new StreamReader(new MemoryStream(bytes), DetectEncoding(bytes));
        return await reader.ReadToEndAsync();
    }

    /// <summary>
    /// Saves <paramref name="content"/>, keeping the file's existing encoding.
    /// Throws <see cref="FileChangedException"/> when <paramref name="baseModifiedUtc"/> is given and
    /// no longer matches the file on disk. Returns the new modification time.
    /// </summary>
    public async Task<DateTime> WriteFileAsync(string absolutePath, string content, DateTime? baseModifiedUtc = null)
    {
        // For a missing file GetLastWriteTimeUtc returns 1601, which never matches either.
        if (baseModifiedUtc is { } expected && File.GetLastWriteTimeUtc(absolutePath) != expected.ToUniversalTime())
            throw new FileChangedException();

        var exists = File.Exists(absolutePath);
        var encoding = exists ? DetectEncoding(await File.ReadAllBytesAsync(absolutePath)) : StrictUtf8;
        byte[] bytes;
        try { bytes = [.. encoding.Preamble, .. encoding.GetBytes(content)]; }
        catch (EncoderFallbackException e)
        {
            // Converting the file instead could store wrongly decoded text for good.
            var character = e.CharUnknown != 0 ? e.CharUnknown.ToString() : $"{e.CharUnknownHigh}{e.CharUnknownLow}";
            throw new InvalidDataException(
                $"Not saved: this file uses an old text format that can't store \"{character}\". " +
                "Remove that character, or copy the text into a new file.");
        }

        // Write a sibling file and swap it in, so a crash or full disk can't leave a half-written document.
        var directory = Path.GetDirectoryName(absolutePath)!;
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllBytesAsync(temp, bytes);
            if (exists) File.Replace(temp, absolutePath, null);
            else File.Move(temp, absolutePath);
        }
        finally
        {
            File.Delete(temp);
        }

        return File.GetLastWriteTimeUtc(absolutePath);
    }

    private static Encoding DetectEncoding(byte[] bytes)
    {
        if (bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble)) return Encoding.UTF8;
        if (bytes.AsSpan().StartsWith(Encoding.Unicode.Preamble)) return Encoding.Unicode;
        if (bytes.AsSpan().StartsWith(Encoding.BigEndianUnicode.Preamble)) return Encoding.BigEndianUnicode;

        // 1252 maps every byte to a character and back, so even a wrong guess here saves unedited text unchanged.
        return System.Text.Unicode.Utf8.IsValid(bytes) ? StrictUtf8 : Ansi;
    }

    public void CreateFile(string absolutePath)
    {
        if (Path.Exists(absolutePath)) throw new IOException("A file or folder with that name already exists.");
        Directory.CreateDirectory(Path.GetDirectoryName(absolutePath)!);
        using var writer = new StreamWriter(new FileStream(absolutePath, FileMode.CreateNew));
        writer.Write($"# {Path.GetFileNameWithoutExtension(absolutePath)}\n\n");
    }

    /// <summary>Renames or moves a file. An existing target is never overwritten.</summary>
    public void MoveFile(string from, string to)
    {
        // Checked before creating the target folder, so a failed move doesn't leave an empty one.
        if (!File.Exists(from)) throw new FileNotFoundException();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Move(from, to);
        }
        catch (IOException e) when (e is not (FileNotFoundException or DirectoryNotFoundException))
        {
            // The system's own messages can contain absolute paths.
            throw new IOException(Path.Exists(to) && !to.Equals(from, PathComparison)
                ? "A file or folder with that name already exists."
                : "The file could not be moved. It may be in use by another program.", e);
        }
    }

    /// <summary>Stores an image next to a document under a new name, which is returned.</summary>
    public async Task<string> SaveImageAsync(string documentPath, string extension, Stream image, CancellationToken cancel)
    {
        if (!File.Exists(documentPath)) throw new FileNotFoundException();

        const string failed = "The image could not be saved.";
        var time = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var name = $"{Path.GetFileNameWithoutExtension(documentPath)}-{time}";
        for (var n = 1; ; n++)
        {
            var path = Path.Combine(Path.GetDirectoryName(documentPath)!, (n == 1 ? name : $"{name}-{n}") + extension);
            FileStream file;
            try { file = new FileStream(path, FileMode.CreateNew); }
            catch (IOException) when (Path.Exists(path)) { continue; }
            catch (IOException e) { throw new IOException(failed, e); }

            try
            {
                await using (file)
                {
                    await image.CopyToAsync(file, cancel);
                    if (file.Length == 0) throw new BadHttpRequestException("The image is empty.");
                }
                return Path.GetFileName(path);
            }
            catch (Exception e)
            {
                File.Delete(path);
                if (e is IOException and not BadHttpRequestException) throw new IOException(failed, e);
                throw;
            }
        }
    }

    /// <summary>Finds lines and file names containing <paramref name="query"/>, over the same files the tree shows.</summary>
    public SearchResult Search(string query, CancellationToken cancel)
    {
        const int filesPerBatch = 256;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(SearchTime);

        var hits = new List<SearchHit>();
        try
        {
            foreach (var batch in MarkdownFiles(new DirectoryInfo(_rootPath), "", timeout.Token).Chunk(filesPerBatch))
            {
                hits.AddRange(batch.AsParallel().AsOrdered().WithCancellation(timeout.Token)
                    .SelectMany(file => SearchFile(file.Info, file.RelativePath, query)));
                if (hits.Count >= MaxHits) break;
            }
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            return new SearchResult([.. hits.Take(MaxHits)], Incomplete: true);
        }
        return new SearchResult([.. hits.Take(MaxHits)], Incomplete: false);
    }

    /// <summary>Finds files by name or path without reading them. Matches in the name come first.</summary>
    public SearchResult SearchNames(string query, CancellationToken cancel)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(SearchTime);

        List<SearchHit> byName = [], byPath = [];
        var incomplete = false;
        try
        {
            foreach (var (info, path) in MarkdownFiles(new DirectoryInfo(_rootPath), "", timeout.Token))
            {
                if (!path.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;

                var hits = info.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ? byName : byPath;
                if (hits.Count < MaxHits) hits.Add(new SearchHit(path, info.Name, "", 0));
                else
                {
                    incomplete = true;
                    if (hits == byName) break;
                }
            }
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { incomplete = true; }

        return new SearchResult([.. byName.Concat(byPath).Take(MaxHits)], incomplete || byName.Count + byPath.Count > MaxHits);
    }

    private static IEnumerable<(FileSystemInfo Info, string RelativePath)> MarkdownFiles(
        DirectoryInfo dir, string relativePath, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();

        List<(FileSystemInfo Info, string RelativePath)> entries;
        try { entries = List(dir, relativePath).ToList(); }
        catch (IOException) { yield break; } // folder vanished or went offline; search the rest

        foreach (var entry in entries)
        {
            if (entry.Info is not DirectoryInfo sub) yield return entry;
            else foreach (var file in MarkdownFiles(sub, entry.RelativePath, cancel)) yield return file;
        }
    }

    private static List<SearchHit> SearchFile(FileSystemInfo file, string relativePath, string query)
    {
        const int maxHitsPerFile = 3;
        var hits = new List<SearchHit>();
        try
        {
            foreach (var (index, line) in File.ReadLines(file.FullName).Index())
            {
                var at = line.IndexOf(query, StringComparison.OrdinalIgnoreCase);
                if (at < 0) continue;

                hits.Add(new SearchHit(relativePath, file.Name, Snippet(line, at), index + 1));
                if (hits.Count == maxHitsPerFile) break;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* locked or deleted: skip it */ }

        if (hits.Count == 0 && file.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
            hits.Add(new SearchHit(relativePath, file.Name, "", 0));
        return hits;
    }

    /// <summary>Cuts a long line down to a window that still contains the match.</summary>
    private static string Snippet(string line, int matchIndex)
    {
        const int maxLength = 160, leadIn = 40;
        var start = line.Length <= maxLength ? 0 : Math.Max(0, matchIndex - leadIn);
        var end = Math.Min(line.Length, start + maxLength);
        return (start > 0 ? "…" : "") + line[start..end].Trim() + (end < line.Length ? "…" : "");
    }
}
