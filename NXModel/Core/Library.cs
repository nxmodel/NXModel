using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace NXModel;

internal sealed record ArchiveFile(string Name, string Path)
{
    public long? Size { get; } = ReadSize(Path);

    private static long? ReadSize(string path)
    {
        try { return new FileInfo(path).Length; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }
}
internal static class Library
{
    private static readonly string[] Priority = ["ui", "chr_player", "chr_boss", "tex_critical", "wwise"];

    public static List<ArchiveFile> Discover(string root)
    {
        var archives = new Dictionary<string, ArchiveFile>(StringComparer.OrdinalIgnoreCase);
        var recursive = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
        foreach (var folder in new[] { "res", "res3", Path.Combine("Documents", "res") })
        {
            var directory = Path.Combine(root, folder);
            if (!Directory.Exists(directory)) continue;
            foreach (var file in Directory.EnumerateFiles(directory, "*.idx", recursive))
                archives.TryAdd(Path.GetRelativePath(directory, file), new(Path.GetFileNameWithoutExtension(file), file));
        }

        foreach (var pattern in new[] { "*.npk", "*.expk" })
        {
            var paths = Directory.EnumerateFiles(root, pattern);
            var packages = Path.Combine(root, "packages");
            if (Directory.Exists(packages))
                paths = paths.Concat(Directory.EnumerateFiles(packages, pattern, recursive));
            foreach (var file in paths)
                archives[Path.GetRelativePath(root, file)] = new(Path.GetFileName(file), file);
        }

        return archives.Values.OrderBy(file =>
        {
            int rank = Array.IndexOf(Priority, file.Name);
            return rank < 0 ? Priority.Length : rank;
        }).ThenBy(file => file.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static BitmapSource? LoadGameIcon(string install, string gameName)
    {
        try
        {
            var icons = Directory.EnumerateFiles(install, "*.ico")
                .OrderBy(path => Path.GetFileNameWithoutExtension(path).Equals(gameName, StringComparison.OrdinalIgnoreCase) ? 0
                    : Path.GetFileName(path).Equals("icon.ico", StringComparison.OrdinalIgnoreCase) ? 1 : 2);
            foreach (var path in icons)
            {
                using var stream = File.OpenRead(path);
                var frame = new IconBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad)
                    .Frames.OrderBy(frame => Math.Abs(frame.PixelWidth - 32)).FirstOrDefault();
                if (frame is null) continue;
                if (frame.CanFreeze) frame.Freeze();
                return frame;
            }

            foreach (var name in new[] { $"{gameName}.exe", "Client.exe", "Game.exe" })
            {
                var executable = Path.Combine(install, name);
                if (!File.Exists(executable)) continue;
                using var icon = System.Drawing.Icon.ExtractAssociatedIcon(executable);
                if (icon is null) continue;
                var bitmap = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty,
                    BitmapSizeOptions.FromWidthAndHeight(32, 32));
                bitmap.Freeze();
                return bitmap;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or FileFormatException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            // Game artwork is optional. Archive discovery can continue without an icon.
        }
        return null;
    }
    public static async Task<(string Text, byte[] Prefix)> FormatHexAsync(string path, CancellationToken token)
    {
        await using var file = File.OpenRead(path);
        var bytes = new byte[(int)Math.Min(file.Length, 4096)];
        await file.ReadExactlyAsync(bytes, token);
        var output = new StringBuilder();
        for (int offset = 0; offset < bytes.Length; offset += 16)
        {
            var line = bytes.Skip(offset).Take(16).ToArray();
            output.Append(offset.ToString("X8")).Append("  ")
                .Append(string.Join(' ', line.Select(value => value.ToString("X2"))).PadRight(47)).Append("  ")
                .AppendJoin("", line.Select(value => value is >= 32 and < 127 ? (char)value : '.')).AppendLine();
        }
        if (file.Length > bytes.Length)
            output.AppendLine().Append("[Preview limited to 4 KiB]");
        return (output.Length == 0 ? "Empty asset" : output.ToString(), bytes);
    }

    public static string SafeName(string name)
    {
        var basename = Path.GetFileName(name.Replace('/', Path.DirectorySeparatorChar));
        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string(basename.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim(' ', '.');
        return safe.Length == 0 ? "asset" : safe;
    }

    internal static string ResolveDirectory(string path)
    {
        var directory = new DirectoryInfo(Path.GetFullPath(path));
        if (directory.Parent is null) return directory.FullName;
        var parent = ResolveDirectory(directory.Parent.FullName);
        var actual = new DirectoryInfo(Path.Combine(parent, directory.Name));
        return actual.ResolveLinkTarget(true)?.FullName ?? actual.FullName;
    }

    public static string ValidateExportDirectory(string destination, params string?[] protectedDirectories)
    {
        var directory = ResolveDirectory(destination);
        foreach (var candidate in protectedDirectories.Where(path => path is not null && Directory.Exists(path)))
        {
            var root = Path.TrimEndingDirectorySeparator(ResolveDirectory(candidate!));
            if (directory.Equals(root, StringComparison.OrdinalIgnoreCase)
                || directory.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase))
                throw new IOException("Choose an export location outside the game and archive folders.");
        }
        return directory;
    }

    public static string UnusedExportPath(string path, bool isDirectory = false)
    {
        var directory = Path.GetDirectoryName(path)!;
        var name = isDirectory ? Path.GetFileName(path) : Path.GetFileNameWithoutExtension(path);
        var extension = isDirectory ? "" : Path.GetExtension(path);
        var candidate = path;
        for (int suffix = 2; Path.Exists(candidate); suffix++)
            candidate = Path.Combine(directory, $"{name} ({suffix}){extension}");
        return candidate;
    }

    public static async Task SaveExportAsync(AssetExport asset, string destination, bool overwrite,
        CancellationToken token, params string?[] protectedDirectories)
    {
        var directory = ValidateExportDirectory(Path.GetDirectoryName(Path.GetFullPath(destination))!, protectedDirectories);
        var filename = Path.Combine(directory, Path.GetFileName(destination));
        if (!overwrite) filename = UnusedExportPath(filename);
        var temporary = Path.Combine(directory, $".nxmodel-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (asset.SourceText is { } source)
                {
                    await using var writer = new StreamWriter(output, leaveOpen: true);
                    await writer.WriteAsync(source.AsMemory(), token);
                }
                else
                {
                    await using var input = File.OpenRead(asset.RawFile);
                    await input.CopyToAsync(output, token);
                }
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, filename, overwrite);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
