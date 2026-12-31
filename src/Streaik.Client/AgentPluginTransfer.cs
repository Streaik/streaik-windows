using System.IO.Compression;
using System.IO.Hashing;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Streaik.Client;

public sealed partial class AgentPluginPackage
{
    public static async Task<AgentPluginPackage> ImportZipAsync(Stream stream, CancellationToken ct = default)
    {
        if (!stream.CanSeek || stream.Length is <= 0 or > PackageLimit + 2 * 1024 * 1024)
            throw new ClientFailure("Choose a plugin ZIP up to 34 MiB.");
        try
        {
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            if (zip.Entries.Count > EntryLimit) throw TooMany();
            var paths = zip.Entries.Select(entry => (Entry: entry, Directory: entry.FullName.EndsWith('/')))
                .Select(item => (item.Entry, item.Directory, Path: item.Directory ? item.Entry.FullName[..^1] : item.Entry.FullName)).ToArray();
            // A ZIP may contain the contents directly, or one enclosing package directory.
            CheckTree(paths.Select(item => new AgentPluginFile(item.Path, item.Directory ? null : [])).ToArray(), []);
            var prefix = "";
            if (!paths.Any(item => item.Path == ManifestPath))
            {
                var wrappers = paths.Where(item => !item.Directory && item.Path.EndsWith("/plugin.json", StringComparison.Ordinal)
                    && item.Path.Count(c => c == '/') == 1).ToArray();
                if (wrappers.Length == 1)
                {
                    var folder = wrappers[0].Path.Split('/')[0];
                    if (paths.All(item => (item.Directory && item.Path == folder) || item.Path.StartsWith(folder + "/", StringComparison.Ordinal))
                        && !paths.Any(item => item.Path == folder && IsLinked(item.Entry))) prefix = folder + "/";
                }
            }

            var manifest = paths.FirstOrDefault(item => item.Path == prefix + ManifestPath);
            if (manifest.Entry is null || manifest.Directory || manifest.Entry.IsEncrypted || IsLinked(manifest.Entry))
                throw new ClientFailure("The plugin root must contain a regular plugin.json file.");
            if (manifest.Entry.Length > JsonLimit) throw new ClientFailure("plugin.json exceeds 256 KiB.");
            var manifestBytes = await ReadEntryAsync(manifest.Entry, ct);
            var current = ReadManifest(manifestBytes, []).Schema == ManifestSchema;

            var files = new List<AgentPluginFile>();
            var denied = new List<string>();
            long remaining = PackageLimit;
            foreach (var (entry, directory, fullPath) in paths)
            {
                ct.ThrowIfCancellationRequested();
                if (prefix.Length > 0 && fullPath.Length < prefix.Length) continue;
                var path = fullPath[prefix.Length..];
                var optionalIcon = current && path == IconPath && !directory;
                if (optionalIcon && entry.IsEncrypted) { denied.Add(path); continue; }
                if (entry.IsEncrypted) throw new ClientFailure("Encrypted plugin ZIP entries are not supported.");
                if (IsLinked(entry)) { denied.Add(path); continue; }
                if (entry.Length < 0 || entry.Length > remaining) throw TooLarge();
                if (directory && entry.Length != 0) throw new InvalidDataException();
                remaining -= entry.Length;
                try { files.Add(new(path, directory ? null : entry == manifest.Entry ? manifestBytes : await ReadEntryAsync(entry, ct))); }
                catch (Exception error) when (optionalIcon && error is InvalidDataException or IOException or NotSupportedException)
                { denied.Add(path); }
            }
            return Load(new(Guid.NewGuid(), files.ToArray(), denied.ToArray()));
        }
        catch (Exception error) when (error is InvalidDataException or EndOfStreamException)
        { throw new ClientFailure("The plugin ZIP is corrupt or uses an unsupported format."); }
    }

    public static async Task<AgentPluginPackage> ImportFolderAsync(string folder, CancellationToken ct = default)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint))
            throw new ClientFailure("Choose a plugin directory, not a link.");
        using var rootHandle = OpenDirectory(root);
        var resolvedRoot = rootHandle is null ? root : FinalPath(rootHandle);
        var rootPrefix = Path.EndsInDirectorySeparator(resolvedRoot) ? resolvedRoot : resolvedRoot + Path.DirectorySeparatorChar;
        var files = new List<AgentPluginFile>();
        var denied = new List<string>();
        long remaining = PackageLimit;
        var manifestPath = Directory.EnumerateFileSystemEntries(root, ManifestPath)
            .FirstOrDefault(path => Path.GetFileName(path) == ManifestPath);
        if (manifestPath is null || (File.GetAttributes(manifestPath) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new ClientFailure("The plugin root must contain a regular plugin.json file.");
        var manifest = await ReadFileAsync(manifestPath, ManifestPath, JsonLimit);
        var current = ReadManifest(manifest, []).Schema == ManifestSchema;
        remaining -= manifest.Length;
        await WalkAsync(root, "");
        return Load(new(Guid.NewGuid(), files.ToArray(), denied.ToArray()));

        async Task WalkAsync(string directory, string prefix)
        {
            foreach (var child in Directory.EnumerateFileSystemEntries(directory))
            {
                ct.ThrowIfCancellationRequested();
                if (files.Count + denied.Count >= EntryLimit) throw TooMany();
                var name = Path.GetFileName(child);
                var relative = prefix + name;
                if (relative.Length > 512 || !ValidSegment(name)) throw new ClientFailure("Plugin package contains an unsafe path.");
                try
                {
                    var attributes = File.GetAttributes(child);
                    if (relative == ManifestPath) { files.Add(new(relative, manifest)); continue; }
                    if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0) { denied.Add(relative); continue; }
                    if (attributes.HasFlag(FileAttributes.Directory))
                    {
                        // Hold the directory open without delete sharing while walking it. DLLs,
                        // scripts and other package content are treated only as inert bytes.
                        using var handle = OpenDirectory(child);
                        if (handle is not null && !IsExpectedPath(handle, relative)) { denied.Add(relative); continue; }
                        files.Add(new(relative, null));
                        await WalkAsync(child, relative + "/");
                    }
                    else
                    {
                        var bytes = await ReadFileAsync(child, relative, remaining);
                        remaining -= bytes.Length;
                        files.Add(new(relative, bytes));
                    }
                }
                catch (OutsidePluginException) { denied.Add(relative); }
                catch (Exception error) when (current && relative == IconPath && error is IOException or UnauthorizedAccessException or InvalidDataException)
                { denied.Add(relative); }
            }
        }

        async Task<byte[]> ReadFileAsync(string path, string relative, long budget)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
            // Validate the opened handle, not only the name checked before opening.
            if (OperatingSystem.IsWindows() && !IsExpectedPath(stream.SafeFileHandle, relative))
            {
                if (relative == ManifestPath) throw new ClientFailure("plugin.json must stay within the plugin root.");
                throw new OutsidePluginException();
            }
            var length = stream.Length;
            if (length > budget) throw relative == ManifestPath ? new ClientFailure("plugin.json exceeds 256 KiB.") : TooLarge();
            return await ReadBytesAsync(stream, (int)length, ct);
        }

        bool IsExpectedPath(SafeFileHandle handle, string relative) =>
            FinalPath(handle).Equals(rootPrefix + relative.Replace('/', Path.DirectorySeparatorChar), StringComparison.Ordinal);
    }

    public async Task ExportZipAsync(Stream destination, CancellationToken ct = default)
    {
        using var zip = new ZipArchive(destination, ZipArchiveMode.Create, leaveOpen: true);
        await WriteEntriesAsync(zip, "", ct);
    }

    internal async Task WriteEntriesAsync(ZipArchive zip, string prefix, CancellationToken ct)
    {
        foreach (var file in Data.Files.OrderBy(file => file.Path, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            var entry = zip.CreateEntry(prefix + file.Path + (file.Data is null ? "/" : ""));
            if (file.Data is not null)
            {
                using var target = entry.Open();
                var bytes = prefix.Length > 0 && file.Path is ManifestPath or McpPath or "hooks.json"
                    ? CatalogExport.PortableConfig(file.Data) : file.Data;
                await target.WriteAsync(bytes, ct);
            }
        }
    }

    private static bool IsLinked(ZipArchiveEntry entry)
    {
        var kind = (entry.ExternalAttributes >> 16) & 0xf000;
        return kind is not (0 or 0x4000 or 0x8000) || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0;
    }

    private static async Task<byte[]> ReadEntryAsync(ZipArchiveEntry entry, CancellationToken ct)
    {
        if (entry.Length < 0 || entry.Length > PackageLimit) throw TooLarge();
        using var stream = entry.Open();
        var bytes = await ReadBytesAsync(stream, (int)entry.Length, ct);
        if (Crc32.HashToUInt32(bytes) != entry.Crc32) throw new InvalidDataException("ZIP checksum mismatch.");
        return bytes;
    }

    private static async Task<byte[]> ReadBytesAsync(Stream stream, int length, CancellationToken ct)
    {
        var bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes.AsMemory(), ct);
        if (await stream.ReadAsync(new byte[1].AsMemory(), ct) != 0) throw new InvalidDataException("Unexpected file length.");
        return bytes;
    }

    private static SafeFileHandle? OpenDirectory(string path)
    {
        if (!OperatingSystem.IsWindows()) return null;
        const uint backupSemantics = 0x02000000;
        var handle = CreateFile(path, 0, (uint)(FileShare.Read | FileShare.Write), IntPtr.Zero, (uint)FileMode.Open, backupSemantics, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        handle.Dispose();
        throw new IOException("Windows could not open the plugin folder.");
    }

    private static string FinalPath(SafeFileHandle handle)
    {
        var result = new StringBuilder(512);
        var length = GetFinalPathNameByHandle(handle, result, (uint)result.Capacity, 0);
        if (length >= result.Capacity && length <= 32768)
        {
            result.EnsureCapacity((int)length + 1);
            length = GetFinalPathNameByHandle(handle, result, (uint)result.Capacity, 0);
        }
        return length == 0 || length >= result.Capacity ? throw new IOException("Windows could not resolve a plugin path.") : result.ToString();
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint capacity, uint flags);

    private sealed class OutsidePluginException : IOException;
}
