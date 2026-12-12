using System.IO;
using System.Text;

namespace NXModel;

internal sealed record AssetSlice(string Path, long Offset, long Length)
{
    public FileStream Open() => new(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
}

internal sealed record AssetVersions(AssetSlice? Before, AssetSlice? After, TextDiffRow[]? Text, bool Decompiled = false);
internal sealed record ByteDiffPage(long Offset, long Length, long TotalLength, string Text);

internal static class AssetByteDiff
{
    private const int PageSize = 1024;
    private const int BlockSize = 64 * 1024;

    public static ByteDiffPage? Find(AssetVersions versions, long? from, bool forward, CancellationToken token)
    {
        using var before = versions.Before?.Open();
        using var after = versions.After?.Open();
        var length = Math.Max(versions.Before?.Length ?? 0, versions.After?.Length ?? 0);
        var oldBytes = new byte[BlockSize];
        var newBytes = new byte[BlockSize];
        var cursor = from is { } offset ? forward ? offset + PageSize : offset : 0;
        while (forward ? cursor < length : cursor > 0)
        {
            token.ThrowIfCancellationRequested();
            var start = forward ? cursor : Math.Max(0, cursor - BlockSize);
            int count = (int)(forward ? Math.Min(length - start, BlockSize) : cursor - start);
            int oldCount = Read(before, versions.Before, start, oldBytes.AsSpan(0, count));
            int newCount = Read(after, versions.After, start, newBytes.AsSpan(0, count));
            if (!oldBytes.AsSpan(0, oldCount).SequenceEqual(newBytes.AsSpan(0, newCount)))
            {
                for (int i = forward ? 0 : count - 1; forward ? i < count : i >= 0; i += forward ? 1 : -1)
                    if (Value(oldBytes, oldCount, i) != Value(newBytes, newCount, i))
                    {
                        long page = (start + i) / PageSize * PageSize;
                        return Render(versions, before, after, page, length);
                    }
            }
            cursor = forward ? start + count : start;
        }
        return null;
    }

    private static ByteDiffPage Render(AssetVersions versions, Stream? before, Stream? after, long offset, long total)
    {
        var oldBytes = new byte[PageSize];
        var newBytes = new byte[PageSize];
        int oldCount = Read(before, versions.Before, offset, oldBytes);
        int newCount = Read(after, versions.After, offset, newBytes);
        var output = new StringBuilder();
        for (int start = 0; start < Math.Max(oldCount, newCount); start += 16)
        {
            bool changed = false;
            var oldLine = new StringBuilder();
            var newLine = new StringBuilder();
            for (int i = start; i < Math.Min(start + 16, Math.Max(oldCount, newCount)); i++)
            {
                int oldValue = Value(oldBytes, oldCount, i), newValue = Value(newBytes, newCount, i);
                changed |= oldValue != newValue;
                oldLine.Append(' ').Append(oldValue == newValue ? ".." : FormatByte(oldValue));
                newLine.Append(' ').Append(oldValue == newValue ? ".." : FormatByte(newValue));
            }
            if (!changed) continue;
            var address = (offset + start).ToString("X8");
            output.Append('-').Append(address).Append("  ").AppendLine(oldLine.ToString());
            output.Append('+').Append(address).Append("  ").AppendLine(newLine.ToString());
        }
        return new(offset, Math.Min(PageSize, total - offset), total, output.ToString());
    }

    private static int Read(Stream? stream, AssetSlice? slice, long offset, Span<byte> data)
    {
        if (stream is null || slice is null || offset >= slice.Length) return 0;
        int count = (int)Math.Min(data.Length, slice.Length - offset);
        stream.Position = slice.Offset + offset;
        stream.ReadExactly(data[..count]);
        return count;
    }

    private static int Value(byte[] data, int length, int offset) => offset < length ? data[offset] : -1;
    private static string FormatByte(int value) => value < 0 ? "--" : value.ToString("X2");
}
