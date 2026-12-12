using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NXModel;

internal sealed record TrackedArchive(string Name, string Stamp, bool HasContents = false, bool HasPreviewMetadata = false);
internal sealed record UpdateSnapshot(int Schema, DateTimeOffset CapturedAt, TrackedArchive[] Archives)
{
    [JsonIgnore]
    public string Label => CapturedAt.ToLocalTime().ToString("G");
}

internal sealed record TrackedAsset(string Key, string Path, long Size, string? Digest, string? TextDigest = null);

internal enum ChangeKind { Added, Removed, Modified, Available, Unavailable }

internal sealed record AssetChange(ChangeKind Kind, string Archive, TrackedAsset? Before, TrackedAsset? After,
    TrackedArchive? BeforeArchive, TrackedArchive? AfterArchive,
    TrackedArchive? BeforeLibrary, TrackedArchive? AfterLibrary)
{
    public string Path => (After ?? Before)!.Path;
    public string PreviousSize => Before is { Digest: not null } before ? AssetRow.FormatSize(before.Size) : "—";
    public string CurrentSize => After is { Digest: not null } after ? AssetRow.FormatSize(after.Size) : "—";
}

internal sealed class UpdateHistory(string install, CodecClient codec, string? historyRoot = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string _directory = Path.Combine(historyRoot ?? Path.Combine(AppContext.BaseDirectory, "history"),
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Library.ResolveDirectory(install).ToUpperInvariant()))));

    private string Snapshots => Path.Combine(_directory, "snapshots");
    private string Blobs => Path.Combine(_directory, "archives");
    private string Contents => Path.Combine(_directory, "contents");

    public UpdateSnapshot[] ReadSnapshots()
    {
        if (!Directory.Exists(Snapshots)) return [];
        return Directory.EnumerateFiles(Snapshots, "*.json").Select(ReadSnapshot)
            .OrderBy(snapshot => snapshot.CapturedAt).ToArray();
    }

    private static UpdateSnapshot ReadSnapshot(string path)
    {
        using var stream = File.OpenRead(path);
        var snapshot = JsonSerializer.Deserialize<UpdateSnapshot>(stream, JsonOptions);
        if (snapshot is not { Schema: 1, Archives: not null }
            || snapshot.Archives.Any(archive => archive is null || string.IsNullOrEmpty(archive.Name) || !ValidStamp(archive.Stamp)))
            throw new InvalidDataException($"Invalid Tracker snapshot: {Path.GetFileName(path)}.");
        return snapshot;
    }

    public async Task<UpdateSnapshot?> CaptureAsync(IProgress<CodecProgress> progress, CancellationToken token)
    {
        Directory.CreateDirectory(Blobs);
        Directory.CreateDirectory(Snapshots);
        // A second NXModel window must not publish a competing capture for this installation.
        using var capture = new FileStream(Path.Combine(_directory, "capture.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        var archives = CurrentArchives();
        if (archives.Length == 0) throw new InvalidOperationException("This installation has no supported archives.");
        var recorded = new TrackedArchive[archives.Length];
        for (int i = 0; i < archives.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var (name, path) = archives[i];
            progress.Report(new($"Capturing {name} ({i + 1:N0}/{archives.Length:N0} archives)", i, archives.Length));
            var stamp = await codec.GetTrackingStampAsync(path, token).ConfigureAwait(false);
            if (!ValidStamp(stamp)) throw new InvalidDataException($"Invalid fingerprint for {name}.");
            recorded[i] = new(name, stamp, HasContents: true, HasPreviewMetadata: true);
            var blob = Blob(recorded[i]);
            if (!File.Exists(blob))
            {
                var scratch = await codec.TrackArchiveAsync(path, stamp, Contents, progress, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                WriteAtomic(blob, temporary => File.Copy(scratch, temporary), token);
            }
        }

        progress.Report(new("Checking the installation for changes during capture", 0, 0));
        if (!archives.SequenceEqual(CurrentArchives()))
            throw new IOException("The archive list changed during capture. Capture again after the update.");
        for (int i = 0; i < archives.Length; i++)
            if (await codec.GetTrackingStampAsync(archives[i].Path, token).ConfigureAwait(false) != recorded[i].Stamp)
                throw new IOException($"{recorded[i].Name} changed during capture. Capture again after the update.");

        if (ReadSnapshots().LastOrDefault() is { } latest && latest.Archives.SequenceEqual(recorded))
            return null;
        var result = new UpdateSnapshot(1, DateTimeOffset.UtcNow, recorded);
        WriteAtomic(Path.Combine(Snapshots, $"{Guid.NewGuid():N}.json"), temporary =>
        {
            using var stream = File.Create(temporary);
            JsonSerializer.Serialize(stream, result, JsonOptions);
        }, token);
        return result;
    }

    public AssetChange[] Compare(UpdateSnapshot from, UpdateSnapshot to, CancellationToken token)
    {
        var before = from.Archives.ToDictionary(item => item.Name, StringComparer.OrdinalIgnoreCase);
        var after = to.Archives.ToDictionary(item => item.Name, StringComparer.OrdinalIgnoreCase);
        var oldLibrary = OpcodeLibrary(from);
        var newLibrary = OpcodeLibrary(to);
        var changes = new List<AssetChange>();
        foreach (var name in before.Keys.Union(after.Keys, StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            before.TryGetValue(name, out var oldArchive);
            after.TryGetValue(name, out var newArchive);
            if (oldArchive?.Stamp == newArchive?.Stamp) continue;
            var oldAssets = ReadAssets(oldArchive);
            var unmatched = new List<TrackedAsset>();

            void ComparePair(TrackedAsset? old, TrackedAsset? current)
            {
                var kind = old is null ? ChangeKind.Added : current is null ? ChangeKind.Removed
                    : old.Digest is null ? ChangeKind.Available
                    : current.Digest is null ? ChangeKind.Unavailable : ChangeKind.Modified;
                if (old is null || current is null || old.Digest != current.Digest)
                    changes.Add(new(kind, name, old, current, oldArchive, newArchive, oldLibrary, newLibrary));
            }

            foreach (var current in ReadAssets(newArchive).Values)
            {
                token.ThrowIfCancellationRequested();
                if (oldAssets.Remove(current.Key, out var old))
                    ComparePair(old, current);
                else
                    unmatched.Add(current);
            }
            if (unmatched.Count > 0)
            {
                var oldPaths = oldAssets.Values.ToLookup(asset => asset.Path.Replace('\\', '/'), StringComparer.OrdinalIgnoreCase);
                foreach (var group in unmatched.ToLookup(asset => asset.Path.Replace('\\', '/'), StringComparer.OrdinalIgnoreCase))
                {
                    token.ThrowIfCancellationRequested();
                    var candidates = oldPaths[group.Key];
                    if (group.Key.Length > 0 && group.Count() == 1 && candidates.Count() == 1)
                    {
                        var old = candidates.Single();
                        oldAssets.Remove(old.Key);
                        ComparePair(old, group.Single());
                    }
                    else
                    {
                        foreach (var current in group)
                            ComparePair(null, current);
                    }
                }
            }
            foreach (var removed in oldAssets.Values)
            {
                token.ThrowIfCancellationRequested();
                ComparePair(removed, null);
            }
        }
        return changes.OrderBy(change => change.Archive, StringComparer.OrdinalIgnoreCase)
            .ThenBy(change => change.Path, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private Dictionary<string, TrackedAsset> ReadAssets(TrackedArchive? archive)
    {
        if (archive is null) return [];
        using var file = File.OpenRead(Blob(archive));
        using var stream = new GZipStream(file, CompressionMode.Decompress);
        var rows = JsonSerializer.Deserialize<TrackedAsset[]>(stream, JsonOptions)
            ?? throw new InvalidDataException($"Missing Tracker entries for {archive.Name}.");
        return rows.ToDictionary(asset => asset.Key, StringComparer.Ordinal);
    }

    private (string Name, string Path)[] CurrentArchives() => Library.Discover(install)
        .Select(file => (Name: ArchiveName(file.Path), file.Path))
        .OrderBy(file => file.Name, StringComparer.OrdinalIgnoreCase).ToArray();

    private string ArchiveName(string path)
    {
        var relative = Path.GetRelativePath(install, path).Replace('\\', '/');
        if (path.EndsWith(".idx", StringComparison.OrdinalIgnoreCase))
            foreach (var prefix in new[] { "res/", "res3/", "Documents/res/" })
                if (relative.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return relative[prefix.Length..];
        return relative;
    }

    private static TrackedArchive? OpcodeLibrary(UpdateSnapshot snapshot) =>
        snapshot.Archives.FirstOrDefault(archive => archive.Name.Equals("packages/python3/Lib.npk", StringComparison.OrdinalIgnoreCase))
        ?? snapshot.Archives.FirstOrDefault(archive =>
            archive.Name.StartsWith("packages/python", StringComparison.OrdinalIgnoreCase)
            && Path.GetFileName(archive.Name).Equals("Lib.npk", StringComparison.OrdinalIgnoreCase));

    private string Blob(TrackedArchive archive)
    {
        var suffix = archive.HasPreviewMetadata ? ".preview" : archive.HasContents ? ".full" : "";
        return Path.Combine(Blobs, $"{archive.Stamp}{suffix}.json.gz");
    }

    public SavedAsset SavedVersion(TrackedArchive archive, TrackedAsset asset, TrackedArchive? library) =>
        new(Blob(archive), Contents, archive.Name, asset.Key, library is null ? null : Blob(library));

    public CodecClient PreviewCodec => codec;

    public Task<AssetVersions> ReadVersionsAsync(AssetChange change, bool includeText, CancellationToken token)
    {
        if (change.Before is { Digest: null })
            throw new FileNotFoundException("Before bytes were unavailable at capture.");
        if (change.After is { Digest: null })
            throw new FileNotFoundException("After bytes were unavailable at capture.");
        var before = includeText && change.Before is { } old && change.BeforeArchive is { } oldArchive
            ? SavedVersion(oldArchive, old, change.BeforeLibrary) : null;
        var after = includeText && change.After is { } current && change.AfterArchive is { } newArchive
            ? SavedVersion(newArchive, current, change.AfterLibrary) : null;
        return codec.ReadAssetVersionsAsync(Contents, change.Before, change.After, before, after, includeText, token);
    }

    private static bool ValidStamp(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static void WriteAtomic(string path, Action<string> write, CancellationToken token)
    {
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            write(temporary);
            token.ThrowIfCancellationRequested();
            File.Move(temporary, path);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}

internal sealed record SavedAsset(string Manifest, string Contents, string Archive, string Key, string? OpcodeManifest);
