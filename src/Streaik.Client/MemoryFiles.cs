using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using static Streaik.Client.PortableConversations;

namespace Streaik.Client;

internal sealed class MemoryFiles(string root)
{
    private const string VirtualRoot = "/memories";
    private const int TextLimit = 256 * 1024, ImageLimit = 2 * 1024 * 1024, OutputLimit = 16_000;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly SemaphoreSlim Gate = new(1);
    private static readonly Regex Break = new("\\r\\n|\\n|\\r", RegexOptions.CultureInvariant);
    private static readonly Regex Device = new(@"^(con|prn|aux|nul|com[0-9¹²³]|lpt[0-9¹²³])(?:\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Dictionary<string, string[]> Fields = new(StringComparer.Ordinal)
    {
        ["view"] = ["path", "view_range"], ["create"] = ["path", "file_text"], ["str_replace"] = ["path", "old_str", "new_str"],
        ["insert"] = ["path", "insert_line", "insert_text"], ["delete"] = ["path"], ["rename"] = ["old_path", "new_path"]
    };

    internal async ValueTask<object> RunAsync(JsonElement input, string? fixedCommand, bool images, CancellationToken token)
    {
        var command = fixedCommand ?? String(input, "command");
        if (command is null || !Fields.TryGetValue(command, out var fields)) throw new ClientFailure("Unknown memory command.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in input.EnumerateObject())
            if (!seen.Add(field.Name) || !fields.Contains(field.Name) && (fixedCommand is not null || field.Name != "command"))
                throw new ClientFailure("Unknown or duplicate memory argument.");
        var path = Validate(String(input, command == "rename" ? "old_path" : "path"));
        var destination = command == "rename" ? Validate(String(input, "new_path")) : null;
        if ((path == VirtualRoot && command != "view") || destination == VirtualRoot)
            throw new ClientFailure("The /memories root cannot be changed.");

        await Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            EnsureDirectory(root);
            var full = Resolve(path);
            var attrs = Check(full);
            var directory = attrs is { } attributes && attributes.HasFlag(FileAttributes.Directory);
            if (command == "create")
            {
                if (attrs is not null) throw new ClientFailure($"File {path} already exists");
                if (ImageType(path) is not null) throw new ClientFailure("Memory create supports text files only.");
                var content = Text(input, "file_text");
                await SaveAsync(full, content, replace: false, token).ConfigureAwait(false);
                return $"File created successfully at: {path}";
            }
            if (attrs is null || directory && (command is "str_replace" or "insert"))
                throw new ClientFailure($"The path {path} does not exist. Please provide a valid path.");
            if (command == "view" && directory) return Listing(full, path, token);
            if (command == "delete")
            {
                if (directory) CheckTree(full, token);
                token.ThrowIfCancellationRequested();
                if (directory) Directory.Delete(full, recursive: true); else File.Delete(full);
                return $"Successfully deleted {path}";
            }
            if (command == "rename")
            {
                var target = Resolve(destination!);
                if (Check(target) is not null) throw new ClientFailure($"The destination {destination} already exists");
                if (target.StartsWith(full + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new ClientFailure("Cannot move a directory into itself.");
                if (!directory && ImageType(path) != ImageType(destination!))
                    throw new ClientFailure("Memory cannot change the image format or rename a text file as an image.");
                if (directory) CheckTree(full, token, destination!.Length - path.Length);
                token.ThrowIfCancellationRequested();
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                Resolve(destination!);
                if (directory) Directory.Move(full, target); else File.Move(full, target);
                return $"Successfully renamed {path} to {destination}";
            }
            if (ImageType(path) is { } mime)
            {
                if (command != "view") throw new ClientFailure("Images cannot be edited by Memory.");
                if (!images) throw new ClientFailure("This route does not support image tool results.");
                if (Value(input, "view_range").ValueKind != JsonValueKind.Undefined) throw new ClientFailure("view_range is only supported for text.");
                var bytes = await ReadAsync(full, ImageLimit, token).ConfigureAwait(false);
                if (!IsImage(bytes, mime)) throw new ClientFailure("The file is not a supported PNG or JPEG image.");
                return new { content = new[] { new { type = "image", mimeType = mime, data = Convert.ToBase64String(bytes) } } };
            }
            var data = await ReadAsync(full, TextLimit, token).ConfigureAwait(false);
            var text = Utf8.GetString(data.AsSpan(data.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) ? 3 : 0));
            if (text.Contains('\0')) throw new ClientFailure("Memory expected a UTF-8 text file.");
            var lines = Lines(text);
            if (command == "view")
            {
                var range = Value(input, "view_range");
                int start = 1, end = lines.Length;
                if (range.ValueKind != JsonValueKind.Undefined)
                {
                    if (range.ValueKind != JsonValueKind.Array || range.GetArrayLength() != 2 || !Integer(range[0], out start)
                        || !Integer(range[1], out end) || start < 1 || start > lines.Length || end != -1 && end < start)
                        throw new ClientFailure("Invalid view_range.");
                    end = end == -1 ? lines.Length : Math.Min(end, lines.Length);
                }
                return Numbered(lines, start, end, $"Here's the content of {path} with line numbers:");
            }
            if (command == "str_replace")
            {
                var old = Text(input, "old_str");
                var replacement = Text(input, "new_str", true);
                if (old.Length == 0) throw new ClientFailure("old_str must not be empty.");
                var index = text.IndexOf(old, StringComparison.Ordinal);
                if (index < 0) throw new ClientFailure($"No replacement was performed; old_str did not appear verbatim in {path}.");
                var line = Break.Count(text[..index]) + 1;
                var next = text.IndexOf(old, index + 1, StringComparison.Ordinal);
                if (next >= 0)
                {
                    var occurrences = new List<int> { line };
                    for (; next >= 0 && occurrences.Count < 12; next = text.IndexOf(old, next + 1, StringComparison.Ordinal))
                        occurrences.Add(Break.Count(text[..next]) + 1);
                    throw new ClientFailure($"No replacement was performed. Multiple occurrences of old_str in lines: {string.Join(", ", occurrences)}{(next >= 0 ? ", …" : "")}. Please ensure it is unique.");
                }
                text = text[..index] + replacement + text[(index + old.Length)..];
                await SaveAsync(full, text, replace: true, token).ConfigureAwait(false);
                lines = Lines(text);
                return Numbered(lines, Math.Max(1, line - 2), Math.Min(lines.Length, line + 2), "The memory file has been edited.");
            }
            if (!Integer(Value(input, "insert_line"), out var after) || after < 0 || after > lines.Length)
                throw new ClientFailure($"Invalid insert_line. Use a line in [0, {lines.Length}].");
            var insert = Text(input, "insert_text");
            if (insert.Length > 0)
            {
                var matches = Break.Matches(text);
                var offset = after == 0 ? 0 : after <= matches.Count ? matches[after - 1].Index + matches[after - 1].Length : text.Length;
                var newline = matches.Count == 0 ? "\n" : matches[0].Value;
                var before = text[..offset];
                var rest = text[offset..];
                await SaveAsync(full, before + (before.Length > 0 && !EndsLine(before) ? newline : "") + insert
                    + (rest.Length > 0 && !EndsLine(insert) ? newline : "") + rest, replace: true, token).ConfigureAwait(false);
            }
            return $"The file {path} has been edited.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or EncoderFallbackException or DecoderFallbackException)
        { throw new ClientFailure("Could not access the local memory file. Check its format and permissions."); }
        finally { Gate.Release(); }
    }

    private static string Validate(string? path)
    {
        if (path == VirtualRoot) return path;
        if (path is not { Length: <= 240 } || !path.StartsWith(VirtualRoot + '/', StringComparison.Ordinal) || path[(VirtualRoot.Length + 1)..]
            .Split('/').Any(part => part.Length is 0 or > 80 || part.EndsWith('.') || part.Trim() != part || Device.IsMatch(part)
                || part.StartsWith(".streaik-memory-", StringComparison.OrdinalIgnoreCase)
                || part.Any(c => c < 32 || c == 127 || "\\%:<>\"|?*~".Contains(c))))
            throw new ClientFailure("Invalid memory path. Use a path inside /memories.");
        return path;
    }

    private string Resolve(string path)
    {
        var current = root;
        Check(current);
        if (path == VirtualRoot) return current;
        foreach (var part in path[(VirtualRoot.Length + 1)..].Split('/'))
        {
            current = Path.Combine(current, part);
            Check(current);
        }
        return current;
    }

    internal static string EnsureDirectory(string folder)
    {
        // Check the trusted app-data path before creating a profile's Memory folder.
        CheckDirectoryPath(folder);
        Directory.CreateDirectory(folder);
        Check(folder);
        return folder;
    }

    private static void CheckDirectoryPath(string folder)
    {
        var chain = new Stack<string>();
        for (var dir = new DirectoryInfo(Path.GetFullPath(folder)); dir.Parent is not null; dir = dir.Parent) chain.Push(dir.FullName);
        foreach (var dir in chain) Check(dir);
    }

    internal async Task<IReadOnlyList<string>> ListPathsAsync(CancellationToken token)
    {
        await Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            CheckDirectoryPath(root);
            if (Check(root) is null) return [];
            var files = new List<string>();
            var pending = new Stack<(string Folder, string Path)>();
            pending.Push((root, VirtualRoot));
            while (pending.TryPop(out var dir))
            {
                token.ThrowIfCancellationRequested();
                if (Check(dir.Folder)?.HasFlag(FileAttributes.Directory) != true) continue;
                foreach (var entry in new DirectoryInfo(dir.Folder).EnumerateFileSystemInfos())
                {
                    token.ThrowIfCancellationRequested();
                    if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                    var path = dir.Path + '/' + entry.Name;
                    try { Validate(path); } catch (ClientFailure) { continue; }
                    if (entry.Attributes.HasFlag(FileAttributes.Directory)) pending.Push((entry.FullName, path));
                    else files.Add(path);
                }
            }
            files.Sort(StringComparer.Ordinal);
            return files;
        }
        finally { Gate.Release(); }
    }

    private static FileAttributes? Check(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            if (attrs.HasFlag(FileAttributes.ReparsePoint)) throw new ClientFailure("Memory does not follow symbolic links or junctions.");
            return attrs;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private void CheckTree(string dir, CancellationToken token, int growth = 0)
    {
        var pending = new Stack<string>();
        pending.Push(dir);
        var count = 0;
        while (pending.TryPop(out var folder))
        foreach (var child in Directory.EnumerateFileSystemEntries(folder))
        {
            token.ThrowIfCancellationRequested();
            if (++count > 2048 || VirtualRoot.Length + child.Length - root.Length + growth > 240)
                throw new ClientFailure("The directory exceeds memory operation limits.");
            if (Check(child)?.HasFlag(FileAttributes.Directory) == true) pending.Push(child);
        }
    }

    private static string Listing(string full, string path, CancellationToken token)
    {
        var listing = new StringBuilder($"Here're the files and directories up to 2 levels deep in {path}, excluding hidden items and node_modules:\n0B\t{path}");
        var examined = 0;
        bool Add(string folder, string relative, int depth)
        {
            var entries = new List<string>();
            foreach (var item in Directory.EnumerateFileSystemEntries(folder))
            {
                token.ThrowIfCancellationRequested();
                if (++examined > 2048) return false;
                entries.Add(item);
            }
            foreach (var item in entries.Order(StringComparer.Ordinal))
            {
                var name = Path.GetFileName(item);
                if (name.StartsWith('.') || name.Equals("node_modules", StringComparison.OrdinalIgnoreCase)) continue;
                var attributes = File.GetAttributes(item);
                if ((attributes & (FileAttributes.Hidden | FileAttributes.ReparsePoint)) != 0) continue;
                var isDirectory = attributes.HasFlag(FileAttributes.Directory);
                var fullName = relative + '/' + name;
                try { Validate(fullName); } catch (ClientFailure) { continue; }
                if (listing.Length + fullName.Length + 64 > OutputLimit) return false;
                listing.Append('\n').Append(Size(isDirectory ? 0 : new FileInfo(item).Length)).Append('\t').Append(fullName);
                if (depth == 1 && isDirectory && !Add(item, fullName, 2)) return false;
            }
            return true;
        }
        if (!Add(full, path, 1)) listing.Append("\n[Listing truncated.]");
        return listing.ToString();
    }

    private static string Size(long bytes) => bytes >= 1024 * 1024 ? (bytes / (1024d * 1024)).ToString("0.0", CultureInfo.InvariantCulture) + "M"
        : bytes >= 1024 ? (bytes / 1024d).ToString("0.0", CultureInfo.InvariantCulture) + "K" : bytes + "B";

    private async Task<byte[]> ReadAsync(string path, int limit, CancellationToken token)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 8192, FileOptions.Asynchronous);
        if (OperatingSystem.IsWindows())
        {
            var actual = new StringBuilder(1024);
            var count = GetFinalPathNameByHandle(stream.SafeFileHandle, actual, actual.Capacity, 0);
            var expected = @"\\?\" + Path.GetFullPath(root) + Path.DirectorySeparatorChar;
            if (count == 0 || count >= actual.Capacity || !actual.ToString().StartsWith(expected, StringComparison.OrdinalIgnoreCase)
                || !GetFileInformationByHandle(stream.SafeFileHandle, out var info) || info.Links != 1)
                throw new ClientFailure("Memory can only read regular files inside its folder.");
        }
        if (stream.Length > limit) throw new ClientFailure("The memory file exceeds the supported size.");
        var bytes = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        return bytes;
    }

    private async Task SaveAsync(string path, string value, bool replace, CancellationToken token)
    {
        var byteCount = Utf8.GetByteCount(value);
        if (byteCount > TextLimit) throw new ClientFailure("Memory files are limited to 256 KiB.");
        CheckQuota(path, byteCount, replace, token);
        var parent = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(parent);
        Resolve(VirtualRoot + '/' + Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/'));
        var staged = Path.Combine(parent, ".streaik-memory-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using (var stream = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, FileOptions.Asynchronous))
                await stream.WriteAsync(Utf8.GetBytes(value), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            Check(path);
            File.Move(staged, path, replace);
        }
        finally { File.Delete(staged); }
    }

    private void CheckQuota(string path, int bytes, bool replace, CancellationToken token)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        var count = replace ? 0 : 1;
        for (var folder = Path.GetDirectoryName(path); folder is not null && folder.Length > root.Length; folder = Path.GetDirectoryName(folder))
            if (!Directory.Exists(folder)) count++;
        long total = bytes;
        while (pending.TryPop(out var dir))
        foreach (var child in Directory.EnumerateFileSystemEntries(dir))
        {
            token.ThrowIfCancellationRequested();
            var attr = File.GetAttributes(child);
            if (attr.HasFlag(FileAttributes.ReparsePoint)) continue;
            if (attr.HasFlag(FileAttributes.Directory)) pending.Push(child);
            else if (!path.Equals(child, StringComparison.OrdinalIgnoreCase) && ImageType(child) is null) total += new FileInfo(child).Length;
            if (++count > 512 || total > 4 * 1024 * 1024) throw new ClientFailure("Memory is limited to 512 entries and 4 MiB of text.");
        }
    }

    private static bool Integer(JsonElement value, out int n) { n = 0; return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out n); }
    private static bool EndsLine(string text) => text.EndsWith('\r') || text.EndsWith('\n');
    private static string[] Lines(string text) => EndsLine(text) || text.Length == 0 ? Break.Split(text)[..^1] : Break.Split(text);
    private static string Text(JsonElement input, string key, bool optional = false)
    {
        var field = Value(input, key);
        if (optional && field.ValueKind == JsonValueKind.Undefined) return "";
        if (field.ValueKind != JsonValueKind.String || field.GetString() is not { Length: <= TextLimit } text || text.Contains('\0') || Utf8.GetByteCount(text) > TextLimit)
            throw new ClientFailure($"Invalid {key}. Expected text within the memory file size limit.");
        return text;
    }

    private static string Numbered(string[] lines, int start, int end, string header)
    {
        var output = new StringBuilder(header);
        for (var i = start; i <= end; i++)
        {
            var prefix = $"\n{i,6}\t";
            var line = lines[i - 1];
            var budget = OutputLimit - output.Length - prefix.Length - 96;
            if (line.Length > budget)
            {
                if (i == start && budget > 0) output.Append(prefix).Append(line.AsSpan(0, char.IsHighSurrogate(line[budget - 1]) ? budget - 1 : budget));
                return output.Append($"\n[View truncated at line {i}. Use view_range to read a later range.]").ToString();
            }
            output.Append(prefix).Append(line);
        }
        return output.ToString();
    }

    private static string? ImageType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    { ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", _ => null };
    private static bool IsImage(ReadOnlySpan<byte> bytes, string mime) => mime == "image/png"
        ? bytes.Length >= 33 && bytes.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) && bytes[12..16].SequenceEqual("IHDR"u8)
        : bytes.Length >= 4 && bytes.StartsWith(new byte[] { 255, 216, 255 }) && bytes.EndsWith(new byte[] { 255, 217 });

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfoByHandle
    {
        public uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh,
            Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, int length, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInfoByHandle info);
}
