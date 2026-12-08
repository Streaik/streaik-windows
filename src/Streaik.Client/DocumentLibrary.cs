namespace Streaik.Client;

public enum DocumentSource { Upload, Input, Output }

public sealed record LibraryDocument(string Name, string MediaType, DocumentSource Source, string? ConversationTitle = null,
    string? LocalPath = null, Uri? Link = null, Func<Stream, CancellationToken, Task>? WriteContent = null, string? SaveName = null);

/// <summary>Standalone user documents. Conversation contents are never written here by the Files view.</summary>
public sealed class DocumentLibrary(string folder)
{
    internal const string StagingPrefix = ".streaik-import-";
    private static readonly char[] InvalidNameCharacters = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];
    private static readonly HashSet<string> MediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".jfif", ".gif", ".webp", ".avif", ".svg", ".svgz", ".bmp", ".tif", ".tiff", ".ico", ".heic", ".heif", ".jxl",
        ".mp4", ".m4v", ".mov", ".webm", ".avi", ".mkv", ".mpeg", ".mpg", ".wmv", ".3gp", ".ogv",
        ".mp3", ".m4a", ".wav", ".aac", ".flac", ".ogg", ".oga", ".opus", ".wma", ".aif", ".aiff", ".mid", ".midi"
    };

    public string Folder { get; } = folder;

    public IReadOnlyList<LibraryDocument> List() => !Directory.Exists(Folder) ? [] : new DirectoryInfo(Folder)
        .EnumerateFiles("*", new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint })
        .Where(file => !file.Name.StartsWith(StagingPrefix, StringComparison.OrdinalIgnoreCase) && IsDocument(file.Name))
        .OrderByDescending(file => file.LastWriteTimeUtc).ThenBy(file => file.Name, StringComparer.OrdinalIgnoreCase)
        .Select(file => new LibraryDocument(file.Name, ChatAttachments.MediaTypeForFile(file.Name), DocumentSource.Upload, LocalPath: file.FullName)).ToArray();

    public async Task<string> SaveAsync(string name, string? mediaType, Stream content, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        name = FileName(name) ?? "file.bin";
        if (!IsDocument(name, mediaType)) throw new ClientFailure("Use Files for documents, not images, videos, or audio.");
        if (name.StartsWith(StagingPrefix, StringComparison.OrdinalIgnoreCase)) name = "file-" + name;
        Directory.CreateDirectory(Folder);
        var staging = Path.Combine(Folder, $"{StagingPrefix}{Guid.NewGuid():N}.tmp");
        var extension = Path.GetExtension(name);
        var stem = Path.GetFileNameWithoutExtension(name);
        try
        {
            await using (var target = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
                await content.CopyToAsync(target, token).ConfigureAwait(false);
            for (var suffix = 1; ; suffix++)
            {
                token.ThrowIfCancellationRequested();
                var target = Path.Combine(Folder, suffix == 1 ? name : $"{stem} ({suffix}){extension}");
                try { File.Move(staging, target); return target; }
                catch (IOException) when (File.Exists(target) || Directory.Exists(target)) { }
            }
        }
        finally { File.Delete(staging); }
    }

    internal static bool IsDocument(string name, string? mediaType = null) =>
        !MediaExtensions.Contains(Path.GetExtension(name)) && !IsMedia(ChatAttachments.NormalizeMediaType(mediaType));

    private static bool IsMedia(string? type) => type is not null && (type.StartsWith("image/", StringComparison.Ordinal) ||
        type.StartsWith("video/", StringComparison.Ordinal) || type.StartsWith("audio/", StringComparison.Ordinal));

    internal static string? FileName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var leaf = value[(value.LastIndexOfAny(['/', '\\']) + 1)..].Trim().TrimEnd('.');
        if (leaf.Length == 0) return null;
        if (leaf.Length > 180)
        {
            var extension = Path.GetExtension(leaf);
            if (extension.Length > 20) extension = "";
            leaf = leaf[..(180 - extension.Length)] + extension;
        }
        leaf = string.Concat(leaf.Select(ch => char.IsControl(ch) || InvalidNameCharacters.Contains(ch) ? '_' : ch)).TrimEnd(' ', '.');
        var prefix = leaf.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        if (prefix is "CON" or "PRN" or "AUX" or "NUL" || prefix.Length == 4 &&
            (prefix.StartsWith("COM", StringComparison.Ordinal) || prefix.StartsWith("LPT", StringComparison.Ordinal)) &&
            (char.IsAsciiDigit(prefix[3]) || prefix[3] is '¹' or '²' or '³')) leaf = "_" + leaf;
        return leaf.Length == 0 ? null : leaf;
    }
}
