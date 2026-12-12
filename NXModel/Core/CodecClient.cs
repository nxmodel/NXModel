using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Media.Imaging;

namespace NXModel;

internal sealed record AssetRow(int Number, string Path, string Type, long Size, string Hash,
    long Offset, int Part, bool Script)
{
    public string Name => System.IO.Path.GetFileName(Path);

    public static string FormatSize(long size) => size switch
    {
        < 1024 => $"{size:N0} B",
        < 1048576 => $"{size / 1024d:N1} KiB",
        _ => $"{size / 1048576d:N1} MiB",
    };
}

internal sealed record ArchiveListing(string Path, bool Cached, List<AssetRow> Rows);
internal sealed record CodecProgress(string Stage, int Done, int Total);
internal sealed record AssetPreview(string Name, string Extension, long Size, string Detail, string? Text,
    string? Bytecode, string PreviewError, string Conversion);
internal sealed record ModelTexture(string Path, int[] Slots, BitmapSource Image);
internal sealed record ModelMaterials(ModelTexture[] Textures, Dictionary<int, string> Defaults);
internal sealed record AnimationModelPreview(AnimatedMesh Mesh, string[] Models, ModelMaterials Materials);
internal sealed record StaticModelPreview(MeshSurface Mesh, ModelMaterials Materials);

internal sealed class CodecClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Process? _process;
    private volatile string? _lastError;

    private string CacheRoot { get; }
    public string CacheDirectory { get; private set; }
    public string ScratchDirectory { get; } = Path.Combine(Path.GetTempPath(), "NXModel", Guid.NewGuid().ToString("N"));
    public string RawFile => Path.Combine(ScratchDirectory, "asset.bin");
    public string ConvertedFile => Path.Combine(ScratchDirectory, "converted.bin");

    public CodecClient(string? cacheDirectory = null)
    {
        CacheRoot = cacheDirectory ?? Path.Combine(AppContext.BaseDirectory, "cache");
        CacheDirectory = Path.Combine(CacheRoot, "Archives");
    }

    public void UseGame(string gameName)
    {
        Stop();
        CacheDirectory = Path.Combine(CacheRoot, Library.SafeName(gameName));
    }

    private void ReuseLegacyIndexes(string path)
    {
        if (!Directory.Exists(CacheRoot)) return;

        try
        {
            var archive = new FileInfo(path);
            var resolved = archive.ResolveLinkTarget(true)?.FullName
                ?? Path.Combine(Library.ResolveDirectory(archive.DirectoryName!), archive.Name);
            var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(resolved.ToLowerInvariant())));
            foreach (var name in new[] { $"archive-index-{key}.json.gz", $"script-index-{key}.json", $"script-index-{key}.sqlite3" })
            {
                var oldPath = Path.Combine(CacheRoot, name);
                var newPath = Path.Combine(CacheDirectory, name);
                if (!File.Exists(oldPath) || File.Exists(newPath)) continue;
                Directory.CreateDirectory(CacheDirectory);
                File.Move(oldPath, newPath);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private Process Start()
    {
        if (_process is { HasExited: false } running)
            return running;

        _process?.Dispose();
        Directory.CreateDirectory(ScratchDirectory);
        var executable = Path.Combine(AppContext.BaseDirectory, "codec", "NeoXCodec.exe");
        if (!File.Exists(executable))
            throw new FileNotFoundException("The bundled NeoX codec is missing.", executable);

        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = ScratchDirectory,
        };
        info.ArgumentList.Add("--cache");
        info.ArgumentList.Add(CacheDirectory);
        info.ArgumentList.Add("--scratch");
        info.ArgumentList.Add(ScratchDirectory);
        info.Environment["PYTHONUTF8"] = "1";
        _lastError = null;
        _process = Process.Start(info) ?? throw new IOException("Could not start the NeoX codec.");
        _process.ErrorDataReceived += (_, args) =>
        {
            if (!string.IsNullOrWhiteSpace(args.Data))
                _lastError = args.Data;
        };
        _process.BeginErrorReadLine();
        return _process;
    }

    private async Task<JsonDocument> RequestAsync(object request, IProgress<CodecProgress>? progress,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var process = Start();
            var json = JsonSerializer.Serialize(request, JsonOptions);
            await process.StandardInput.WriteLineAsync(json.AsMemory(), cancellationToken).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
            while (true)
            {
                var response = await process.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (response is null)
                    throw new IOException(_lastError ?? "The NeoX codec closed unexpectedly.");

                var document = JsonDocument.Parse(response);
                var root = document.RootElement;
                var kind = root.GetProperty("kind").GetString();
                if (kind == "progress")
                {
                    progress?.Report(root.Deserialize<CodecProgress>(JsonOptions)!);
                    document.Dispose();
                }
                else if (kind == "error")
                {
                    var message = root.GetProperty("message").GetString();
                    document.Dispose();
                    throw new InvalidDataException(message);
                }
                else
                {
                    return document;
                }
            }
        }
        catch (OperationCanceledException)
        {
            Stop();
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ArchiveListing> OpenAsync(string path, IProgress<CodecProgress> progress, CancellationToken token)
    {
        ReuseLegacyIndexes(path);
        using var document = await RequestAsync(new { command = "open", path }, progress, token).ConfigureAwait(false);
        var root = document.RootElement;
        var entries = root.GetProperty("rows");
        var rows = new List<AssetRow>(entries.GetArrayLength());
        foreach (var row in entries.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            rows.Add(new AssetRow(rows.Count, row[0].GetString()!, row[1].GetString()!, row[2].GetInt64(),
                row[3].GetString()!, row[4].GetInt64(), row[5].GetInt32(), row[6].GetBoolean()));
        }
        return new ArchiveListing(root.GetProperty("path").GetString()!,
            root.GetProperty("cached").GetBoolean(), rows);
    }

    public async Task<string> GetTrackingStampAsync(string path, CancellationToken token)
    {
        using var document = await RequestAsync(new { command = "tracker_stamp", path }, null, token).ConfigureAwait(false);
        return document.RootElement.GetProperty("stamp").GetString()!;
    }

    public async Task<string> TrackArchiveAsync(string path, string stamp, string contents, IProgress<CodecProgress> progress,
        CancellationToken token)
    {
        ReuseLegacyIndexes(path);
        using var document = await RequestAsync(new { command = "tracker_scan", path, stamp, contents }, progress, token)
            .ConfigureAwait(false);
        if (document.RootElement.GetProperty("stamp").GetString() != stamp)
            throw new InvalidDataException("Archive changed during capture.");
        return Path.Combine(ScratchDirectory, "tracking-index.json.gz");
    }

    public async Task<AssetVersions> ReadAssetVersionsAsync(string contents, TrackedAsset? before, TrackedAsset? after,
        SavedAsset? beforeSaved, SavedAsset? afterSaved, bool includeText, CancellationToken token)
    {
        using var document = await RequestAsync(new
        {
            command = "tracker_diff", contents, before = before?.Digest, after = after?.Digest,
            beforeText = before?.TextDigest, afterText = after?.TextDigest, beforeSaved, afterSaved, includeText
        }, null, token).ConfigureAwait(false);
        return document.RootElement.Deserialize<AssetVersions>(JsonOptions)!;
    }

    private Task<JsonDocument> RequestSavedAsync(string command, SavedAsset asset, string directory, int model,
        IProgress<CodecProgress>? progress, CancellationToken token) =>
        RequestAsync(new { command, asset.Manifest, asset.Contents, asset.Archive, asset.Key, asset.OpcodeManifest, directory, model },
            progress, token);

    public async Task<AssetPreview> PreviewSavedAsync(SavedAsset asset, string directory, CancellationToken token)
    {
        using var document = await RequestSavedAsync("tracker_preview", asset, directory, 0, null, token);
        return document.RootElement.Deserialize<AssetPreview>(JsonOptions)!;
    }

    public async Task<AnimationModelPreview> AnimateSavedAsync(SavedAsset asset, string directory, int model,
        IProgress<CodecProgress> progress, CancellationToken token)
    {
        using var document = await RequestSavedAsync("tracker_animation", asset, directory, model, progress, token);
        return new(AnimatedMesh.Read(Path.Combine(directory, "animation.bin")),
            document.RootElement.GetProperty("models").Deserialize<string[]>(JsonOptions)!,
            ReadMaterials(document.RootElement, token));
    }

    public async Task<StaticModelPreview?> MeshSavedAsync(SavedAsset asset, string directory, CancellationToken token)
    {
        using var document = await RequestSavedAsync("tracker_mesh", asset, directory, 0, null, token);
        var materials = ReadMaterials(document.RootElement, token);
        return materials.Textures.Length == 0 ? null : new(MeshSurface.Read(Path.Combine(directory, "mesh.bin")), materials);
    }

    public async Task ConvertSavedAudioAsync(string directory, string format, CancellationToken token)
    {
        using var document = await RequestAsync(new { command = "tracker_audio", directory, format }, null, token);
    }

    public async Task<AssetPreview> PreviewAsync(string path, int row, IProgress<CodecProgress> progress, CancellationToken token)
    {
        using var document = await RequestAsync(new { command = "preview", path, row }, progress, token).ConfigureAwait(false);
        return document.RootElement.Deserialize<AssetPreview>(JsonOptions)!;
    }

    public async Task<AnimationModelPreview> AnimationAsync(string path, int row, int model,
        IProgress<CodecProgress> progress, CancellationToken token)
    {
        using var document = await RequestAsync(new { command = "animation", path, row, model }, progress, token);
        token.ThrowIfCancellationRequested();
        var models = document.RootElement.GetProperty("models").Deserialize<string[]>(JsonOptions)!;
        var mesh = AnimatedMesh.Read(Path.Combine(ScratchDirectory, "animation.bin"));
        return new(mesh, models, ReadMaterials(document.RootElement, token));
    }

    public async Task<StaticModelPreview?> MeshAsync(string path, int row, IProgress<CodecProgress> progress, CancellationToken token)
    {
        using var document = await RequestAsync(new { command = "mesh", path, row }, progress, token);
        token.ThrowIfCancellationRequested();
        var materials = ReadMaterials(document.RootElement, token);
        if (materials.Textures.Length == 0) return null;
        return new(MeshSurface.Read(Path.Combine(ScratchDirectory, "mesh.bin")), materials);
    }

    private static ModelMaterials ReadMaterials(JsonElement response, CancellationToken token)
    {
        var defaults = response.GetProperty("defaults").Deserialize<Dictionary<int, string>>(JsonOptions)!;
        var textures = new List<ModelTexture>();
        foreach (var texture in response.GetProperty("textures").EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var stream = File.OpenRead(texture.GetProperty("file").GetString()!);
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.StreamSource = stream;
                image.EndInit();
                image.Freeze();
                textures.Add(new(texture.GetProperty("path").GetString()!,
                    texture.GetProperty("slots").Deserialize<int[]>(JsonOptions)!, image));
            }
            catch (Exception ex) when (ex is IOException or NotSupportedException or FormatException or UnauthorizedAccessException)
            {
                // A missing texture must leave animation playback and model inspection available.
            }
        }
        return new(textures.ToArray(), defaults);
    }

    public async Task<string> ExtractAsync(string path, int row, CancellationToken token)
    {
        using var document = await RequestAsync(new { command = "extract", path, row }, null, token).ConfigureAwait(false);
        return document.RootElement.GetProperty("name").GetString()!;
    }
    public async Task ConvertAsync(CancellationToken token)
    {
        using var document = await RequestAsync(new { command = "convert" }, null, token).ConfigureAwait(false);
    }

    public void ClearCache()
    {
        Stop();
        if (!Directory.Exists(CacheRoot))
            return;

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        foreach (var pattern in new[] { "archive-index-*", "script-index-*", "animation-cache-*" })
            foreach (var path in Directory.EnumerateFiles(CacheRoot, pattern, options))
                File.Delete(path);
    }

    public void Stop()
    {
        if (_process is not { } process)
            return;
        _process = null;
        using (process)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(3000);
                }
            }
            catch (InvalidOperationException) { }
        }
    }

    public void Dispose()
    {
        Stop();
        if (Directory.Exists(ScratchDirectory))
        {
            try { Directory.Delete(ScratchDirectory, recursive: true); }
            catch (IOException) { }
        }
    }
}
