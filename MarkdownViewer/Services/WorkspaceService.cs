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

    public FileNode BuildTree() => BuildNode(new DirectoryInfo(_rootPath), "");

    private static FileNode BuildNode(DirectoryInfo dir, string relativePath)
    {
        var dirs = new List<FileNode>();
        var files = new List<FileNode>();

        // One enumeration per folder; Windows returns size and timestamps with it, so no extra stat per file.
        foreach (var info in dir.EnumerateFileSystemInfos("*", Enumeration))
        {
            var path = relativePath.Length == 0 ? info.Name : $"{relativePath}/{info.Name}";

            if (info is DirectoryInfo sub)
            {
                if (sub.Name.StartsWith('.') || IsLink(sub)) continue;
                try
                {
                    var child = BuildNode(sub, path);
                    if (child.Children!.Count > 0) dirs.Add(child);
                }
                catch (IOException) { /* folder vanished or went offline mid-scan; show the rest */ }
            }
            else if (IsMarkdownFile(info.Name) && !IsLink(info))
            {
                files.Add(new FileNode
                {
                    Name = info.Name,
                    Path = path,
                    Type = "file",
                    SizeBytes = ((FileInfo)info).Length,
                    ModifiedUtc = info.LastWriteTimeUtc
                });
            }
        }

        static int ByName(FileNode a, FileNode b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
        dirs.Sort(ByName);
        files.Sort(ByName);

        return new FileNode { Name = dir.Name, Path = relativePath, Type = "dir", Children = [.. dirs, .. files] };
    }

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
        if (encoding == Encoding.Latin1 && content.Any(c => c > 0xFF)) encoding = StrictUtf8;

        // Write a sibling file and swap it in, so a crash or full disk can't leave a half-written document.
        var directory = Path.GetDirectoryName(absolutePath)!;
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllTextAsync(temp, content, encoding);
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

        // Latin1 maps every byte to a character and back, so saving a legacy ANSI file can't corrupt it.
        return System.Text.Unicode.Utf8.IsValid(bytes) ? StrictUtf8 : Encoding.Latin1;
    }

    public void CreateEntry(string absolutePath, string type)
    {
        if (type == "dir")
        {
            Directory.CreateDirectory(absolutePath);
            return;
        }

        if (Path.Exists(absolutePath)) throw new IOException("A file or folder with that name already exists.");
        Directory.CreateDirectory(Path.GetDirectoryName(absolutePath)!);
        using var writer = new StreamWriter(new FileStream(absolutePath, FileMode.CreateNew));
        writer.Write($"# {Path.GetFileNameWithoutExtension(absolutePath)}\n\n");
    }

    public void Delete(string absolutePath)
    {
        if (Directory.Exists(absolutePath)) Directory.Delete(absolutePath, recursive: true);
        else if (File.Exists(absolutePath)) File.Delete(absolutePath);
        else throw new FileNotFoundException("Not found.", absolutePath);
    }

    /// <summary>Finds lines and file names containing <paramref name="query"/>, over the same files the tree shows.</summary>
    public List<SearchHit> Search(string query, CancellationToken cancel)
    {
        const int maxHits = 50;
        return Files(BuildTree())
            .AsParallel().AsOrdered().WithCancellation(cancel)
            .SelectMany(file => SearchFile(file, query))
            .Take(maxHits)
            .ToList();
    }

    private static IEnumerable<FileNode> Files(FileNode node) =>
        node.Children is null ? [node] : node.Children.SelectMany(Files);

    private List<SearchHit> SearchFile(FileNode file, string query)
    {
        const int maxHitsPerFile = 3;
        var inTitle = file.Name.Contains(query, StringComparison.OrdinalIgnoreCase);
        var hits = new List<SearchHit>();
        try
        {
            var lineNumber = 0;
            foreach (var line in File.ReadLines(Path.Combine(_rootPath, file.Path)))
            {
                lineNumber++;
                var at = line.IndexOf(query, StringComparison.OrdinalIgnoreCase);
                if (at < 0) continue;

                hits.Add(new SearchHit(file.Path, file.Name, Snippet(line, at), lineNumber, inTitle));
                if (hits.Count == maxHitsPerFile) break;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* locked or deleted: skip it */ }

        if (inTitle && hits.Count == 0) hits.Add(new SearchHit(file.Path, file.Name, "", 0, true));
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
