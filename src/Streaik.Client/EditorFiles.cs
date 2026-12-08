using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using static Streaik.Client.PortableConversations;

namespace Streaik.Client;

internal sealed class EditorFiles(DocumentLibrary library)
{
    private const int MaxFileBytes = 2_000_000;
    private const int MaxView = 64_000;
    private const int MaxPreview = 32_000;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly byte[] Bom = [0xef, 0xbb, 0xbf];
    // Serialize editor transactions, including edits from separate turns sharing the same Files folder.
    private static readonly SemaphoreSlim Transactions = new(1);
    private static readonly Regex TextExtension = new(@"\.(bat|c|cc|cmd|conf|cpp|cs|go|h|hpp|ini|java|jsx?|mjs|log|php|py|rb|rs|scss|sh|sql|text|toml|tsx?|tsv|txt|ya?ml)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal sealed record Result(string Text, EditorMarkdown? Preview = null);

    internal Task<Result> PatchAsync(JsonElement input, CancellationToken token) => InWorkspace(async () =>
    {
        var operation = Value(input, "operation");
        var name = Name(String(operation, "path"));
        switch (String(operation, "type"))
        {
            case "create_file": return await CreateAsync(name, EditorDiff.Apply("", Text(operation, "diff"), create: true), token);
            case "update_file": return await ChangeAsync(name, text => EditorDiff.Apply(text, Text(operation, "diff")), token);
            case "delete_file":
                var path = Find(name);
                await ReadAsync(path, token);
                token.ThrowIfCancellationRequested();
                RejectReparsePoints(path);
                File.Delete(path);
                return new($"Deleted {name}.");
            default: throw new ClientFailure("Expected create_file, update_file, or delete_file.");
        }
    }, token);

    internal Task<Result> EditAsync(JsonElement input, string? canvasCommand, int? maxCharacters, CancellationToken token) => InWorkspace(async () =>
    {
        var command = canvasCommand ?? String(input, "command");
        var canvas = canvasCommand is not null;
        var limit = maxCharacters is > 0 ? Math.Min(maxCharacters.Value, MaxView) : MaxView;
        var path = String(input, "path");
        if (command == "view" && path == "/")
        {
            var names = string.Join('\n', library.List().Select(file => file.Name).Where(name => canvas ? name.EndsWith(".md", StringComparison.OrdinalIgnoreCase) : IsText(name)));
            return new(Truncate(names.Length == 0 ? "No editable files." : names, limit));
        }
        var name = Name(path, allowInitialSlash: true, canvas);
        switch (command)
        {
            case "view":
                var (text, _) = await ReadAsync(Find(name), token);
                var range = Value(input, "view_range");
                var first = Value(input, "start_line");
                var last = Value(input, "end_line");
                var hasRange = canvas ? first.ValueKind != JsonValueKind.Undefined || last.ValueKind != JsonValueKind.Undefined
                    : range.ValueKind != JsonValueKind.Undefined;
                if (!canvas && hasRange)
                {
                    if (range.ValueKind != JsonValueKind.Array || range.GetArrayLength() != 2)
                        throw new ClientFailure("Use view_range: [startLine, endLine], or -1 for the end of the file.");
                    first = range[0]; last = range[1];
                }
                var start = hasRange ? Line(first, canvas ? 1 : null) : 1;
                var end = hasRange ? Line(last, canvas ? -1 : null) : -1;
                if (start < 1 || end != -1 && end < start) throw new ClientFailure("Invalid line range.");
                var lines = SplitLines(text).Skip(start - 1).Take(end == -1 ? int.MaxValue : end - start + 1);
                return new(Numbered(lines, start, limit), Preview(name, hasRange ? string.Join('\n', lines) : text));
            case "create": return await CreateAsync(name, Text(input, "file_text"), token);
            case "str_replace":
                var old = Text(input, "old_str");
                var replacement = !canvas && Value(input, "new_str").ValueKind is (JsonValueKind.Undefined or JsonValueKind.Null) ? "" : Text(input, "new_str");
                if (old.Length == 0) throw new ClientFailure("old_str must not be empty.");
                return await ChangeAsync(name, text =>
                {
                    var at = text.IndexOf(old, StringComparison.Ordinal);
                    if (at < 0) throw new ClientFailure("old_str was not found.");
                    if (text.IndexOf(old, at + 1, StringComparison.Ordinal) >= 0) throw new ClientFailure("old_str must match exactly once.");
                    return string.Concat(text.AsSpan(0, at), replacement, text.AsSpan(at + old.Length));
                }, token);
            case "insert":
                var line = Line(Value(input, "insert_line"));
                var insertion = Text(input, !canvas && Value(input, "insert_text").ValueKind is (JsonValueKind.Undefined or JsonValueKind.Null)
                    ? "new_str" : "insert_text");
                if (line < 0) throw new ClientFailure("insert_line must be nonnegative.");
                return await ChangeAsync(name, text => Insert(text, line, insertion), token);
            default: throw new ClientFailure("Supported commands are view, create, str_replace, and insert.");
        }
    }, token);

    private async Task<Result> InWorkspace(Func<Task<Result>> run, CancellationToken token)
    {
        await Transactions.WaitAsync(token);
        try { RejectReparsePoints(library.Folder); return await run(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { throw new ClientFailure("Windows could not access the editable Files folder or the name is already in use."); }
        catch (DecoderFallbackException) { throw new ClientFailure("Only UTF-8 text files in Files can be edited."); }
        catch (EncoderFallbackException) { throw new ClientFailure("Invalid file text."); }
        finally { Transactions.Release(); }
    }

    private async Task<Result> CreateAsync(string name, string text, CancellationToken token)
    {
        if (!IsText(name)) throw new ClientFailure("Only text files in Files can be edited.");
        await WriteAsync(Path.Combine(library.Folder, name), text, false, false, token);
        return new($"Created {name}.", Preview(name, text));
    }

    private async Task<Result> ChangeAsync(string name, Func<string, string> change, CancellationToken token)
    {
        var path = Find(name);
        var (text, hasBom) = await ReadAsync(path, token);
        var updated = change(text);
        await WriteAsync(path, updated, hasBom, true, token);
        return new($"Updated {name}.", Preview(name, updated));
    }

    private string Find(string name)
    {
        if (!IsText(name)) throw new ClientFailure("Only text files in Files can be edited.");
        // Require an actual listed leaf, not a DOS alias or a case-normalized spelling.
        return library.List().FirstOrDefault(file => file.Name == name)?.LocalPath ?? throw new ClientFailure($"File not found: {name}");
    }

    private static async Task<(string Text, bool HasBom)> ReadAsync(string path, CancellationToken token)
    {
        RejectReparsePoints(path);
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
        if (stream.Length > MaxFileBytes) throw new ClientFailure("File exceeds the editor size limit.");
        var bytes = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(bytes, token);
        var hasBom = bytes.AsSpan().StartsWith(Bom);
        var text = Utf8.GetString(bytes, hasBom ? Bom.Length : 0, bytes.Length - (hasBom ? Bom.Length : 0));
        if (text.Contains('\0')) throw new ClientFailure("Only UTF-8 text files in Files can be edited.");
        return (text, hasBom);
    }

    private async Task WriteAsync(string path, string text, bool hasBom, bool overwrite, CancellationToken token)
    {
        if (text.Contains('\0') || Utf8.GetByteCount(text) + (hasBom ? Bom.Length : 0) > MaxFileBytes)
            throw new ClientFailure("Invalid text or file exceeds the editor size limit.");
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(library.Folder);
        RejectReparsePoints(path);
        var staging = Path.Combine(library.Folder, $"{DocumentLibrary.StagingPrefix}{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                if (hasBom) await stream.WriteAsync(Bom, token);
                await stream.WriteAsync(Utf8.GetBytes(text), token);
            }
            token.ThrowIfCancellationRequested();
            RejectReparsePoints(path);
            if (overwrite) File.Replace(staging, path, null);
            else File.Move(staging, path);
        }
        finally { File.Delete(staging); }
    }

    private static void RejectReparsePoints(string path)
    {
        for (string? current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new ClientFailure("Linked files and folders cannot be opened by the editor.");
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { }
        }
    }

    internal static string Name(string? value, bool allowInitialSlash = false, bool canvas = false)
    {
        if (allowInitialSlash && value?.StartsWith('/') == true) value = value[1..];
        if (value is null or "" or "." or ".." || value.Length > 160 || DocumentLibrary.FileName(value) != value
            || value.StartsWith(DocumentLibrary.StagingPrefix, StringComparison.OrdinalIgnoreCase))
            throw new ClientFailure("Use an exact name in Files, not a directory or a filesystem path.");
        if (canvas && !value.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) value += ".md";
        if (value.Length > 160) throw new ClientFailure("File name is too long.");
        return value;
    }

    private static bool IsMarkdown(string name) => ChatAttachments.MediaTypeForFile(name) == "text/markdown";
    private static bool IsText(string name)
    {
        var media = ChatAttachments.MediaTypeForFile(name);
        return DocumentLibrary.IsDocument(name) && (ChatAttachments.IsTextLike(media) || media is "application/json" or "application/xml"
            || media == "application/octet-stream" && TextExtension.IsMatch(name));
    }

    internal static EditorMarkdown? Preview(string name, string text) => IsMarkdown(name) ? new(name, Truncate(text, MaxPreview)) : null;
    internal static string Truncate(string text, int limit) => text.Length <= limit ? text : limit <= 3 ? text[..limit] : text[..(limit - 3)] + "...";
    internal static string Text(JsonElement input, string field) => String(input, field) is { Length: <= MaxFileBytes } text && !text.Contains('\0')
        ? text : throw new ClientFailure($"Invalid {field}.");

    private static int Line(JsonElement value, int? fallback = null) => value.ValueKind == JsonValueKind.Undefined && fallback is { } missing ? missing
        : value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var line) ? line : throw new ClientFailure("Invalid line number.");

    private static string Numbered(IEnumerable<string> lines, int start, int limit)
    {
        var result = new StringBuilder();
        foreach (var line in lines)
        {
            if (result.Length != 0) result.Append('\n');
            result.Append(start++).Append(": ").Append(line);
            if (result.Length > limit) break;
        }
        return Truncate(result.ToString(), limit);
    }

    internal static string[] SplitLines(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
    internal static string LineEnding(string text)
    {
        var found = false;
        for (var i = 0; i < text.Length; i++)
            if (text[i] == '\n') { if (i == 0 || text[i - 1] != '\r') return "\n"; found = true; }
        return found ? "\r\n" : "\n";
    }

    private static string Insert(string text, int line, string insertion)
    {
        var newline = LineEnding(text);
        var final = text.EndsWith('\n');
        var lines = text.Length == 0 ? [] : SplitLines(text).ToList();
        if (final) lines.RemoveAt(lines.Count - 1);
        if (line > lines.Count) throw new ClientFailure("insert_line is past the end of the file.");
        lines.Insert(line, string.Join(newline, SplitLines(insertion)));
        return string.Join(newline, lines) + (final ? newline : "");
    }
}
