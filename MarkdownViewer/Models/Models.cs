namespace MarkdownViewer.Models;

/// <summary>A single node (file or directory) in the workspace file tree.</summary>
public class FileNode
{
    public string Name { get; set; } = "";
    /// <summary>Path relative to the workspace root, using forward slashes.</summary>
    public string Path { get; set; } = "";
    public string Type { get; set; } = "file"; // "file" | "dir"
    /// <summary>Null for files, and for folders too deep in a large workspace to have been scanned yet.</summary>
    public List<FileNode>? Children { get; set; }
}

/// <summary>A heading extracted from rendered markdown, used to build the table of contents.</summary>
public record Heading(string Id, string Text, int Level);

/// <summary>Full payload returned when opening a file: raw source + rendered HTML + TOC.</summary>
public record FileContent(string Path, string Name, string RawContent, string Html, List<Heading> Headings, DateTime ModifiedUtc, int WordCount);

/// <summary>Request body for rendering arbitrary markdown text (used for live preview while editing).</summary>
public record RenderRequest(string? Content);

public record RenderResponse(string Html, List<Heading> Headings, int WordCount);

/// <summary>
/// Request body for saving edited content back to a file. BaseModifiedUtc is the ModifiedUtc the edit
/// started from; when set, the save is refused if the file has changed on disk since.
/// </summary>
public record SaveRequest(string? Content, DateTime? BaseModifiedUtc = null);

/// <summary>Request body for creating a new file.</summary>
public record CreateRequest(string Path);

/// <summary>Request body for renaming or moving a file.</summary>
public record MoveRequest(string Path, string NewPath);

/// <summary>Unsaved text recovered from an earlier run. Path is relative to the workspace.</summary>
public record Draft(string Path, string Content, DateTime? BaseModifiedUtc);

/// <summary>Line is 1-based, or 0 when the match is in the file's name or path.</summary>
public record SearchHit(string Path, string Name, string Snippet, int Line);

/// <summary>
/// Incomplete is true when the search ran out of time before reading every file, and for a search
/// by name also when there were more matches than returned.
/// </summary>
public record SearchResult(List<SearchHit> Hits, bool Incomplete);
