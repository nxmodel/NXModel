using System.ComponentModel;
using System.IO;
using System.Windows.Media;


namespace NXModel;

internal abstract record BrowserItem(string Name);
internal sealed record AssetProperty(string Label, string Value, bool Monospaced = false, bool StartsSection = false);

internal sealed record MountedAsset(string ArchivePath, AssetRow Row) : BrowserItem(Row.Name)
{
    public bool IsHashed => Row.Hash.Length > 0
        && (Row.Name.Equals(Row.Hash, StringComparison.OrdinalIgnoreCase)
            || Row.Name.StartsWith(Row.Hash + ".", StringComparison.OrdinalIgnoreCase));
    public bool IsXml => IsXmlType(Row.Type) || Name.EndsWith(".animconfig", StringComparison.OrdinalIgnoreCase);
    public bool IsJson => IsJsonType(Row.Type);
    public bool IsPicture => IsPictureType(Row.Type);
    public bool IsMesh => string.Equals(Row.Type, "mesh", StringComparison.OrdinalIgnoreCase)
        || Name.EndsWith(".mesh", StringComparison.OrdinalIgnoreCase);
    public bool IsAudio => IsAudioType(Row.Type);
    public bool IsAnimation => IsAnimationType(Row.Type) || IsAnimationType(Path.GetExtension(Name));

    internal static bool IsAnimationType(string type) =>
        type.TrimStart('.').ToLowerInvariant() is "animation" or "cpdanimation";

    internal static bool IsAudioType(string type) =>
        type.ToLowerInvariant() is "wem" or "wav" or "ogg" or "opus" or "mp3" or "bnk";

    internal static bool IsJsonType(string type) =>
        string.Equals(type, "json", StringComparison.OrdinalIgnoreCase)
        || string.Equals(type, "ets", StringComparison.OrdinalIgnoreCase)
        || string.Equals(type, "skeleton", StringComparison.OrdinalIgnoreCase);

    internal static bool IsPictureType(string type) =>
        string.Equals(type, "dds", StringComparison.OrdinalIgnoreCase)
        || string.Equals(type, "png", StringComparison.OrdinalIgnoreCase);

    internal static bool IsXmlType(string type) =>
        string.Equals(type, "xml", StringComparison.OrdinalIgnoreCase)
        || string.Equals(type, "plist", StringComparison.OrdinalIgnoreCase)
        || string.Equals(type, "animconfig", StringComparison.OrdinalIgnoreCase)
        || string.Equals(type, "scn", StringComparison.OrdinalIgnoreCase)
        || string.Equals(type, "postprocess", StringComparison.OrdinalIgnoreCase)
        || string.Equals(type, "gim", StringComparison.OrdinalIgnoreCase)
        || string.Equals(type, "mtg", StringComparison.OrdinalIgnoreCase)
        || string.Equals(type, "mtl", StringComparison.OrdinalIgnoreCase);

    public bool IsScript => Row.Script || IsScriptType(Row.Type);

    internal static bool IsScriptType(string type) =>
        type.TrimStart('.').ToLowerInvariant() is "py" or "pyc" or "pyo" or "nxs" or "nxs3";

    internal bool IsScriptPreview(AssetPreview preview) => IsScript || IsScriptType(preview.Extension)
        || IsScriptType(Path.GetExtension(preview.Name)) || preview.Bytecode is not null || preview.Detail == "Script source";

    public IEnumerable<AssetProperty> GetProperties(AssetPreview? preview)
    {
        var type = preview is { Extension.Length: > 0 } ? preview.Extension
            : Row.Type.Length > 0 ? Row.Type : "Unknown";
        yield return new("Archive", Path.GetFileName(ArchivePath));
        yield return new("Path", Row.Path);
        yield return new("Type", type);
        yield return new("Stored size", $"{Row.Size:N0} bytes", StartsSection: true);
        if (preview is not null)
            yield return new("Decoded size", $"{preview.Size:N0} bytes");
        yield return new("Offset", $"0x{Row.Offset:X}", Monospaced: true);
        if (Row.Part != 0)
            yield return new("WPK part", Row.Part.ToString());
        yield return new("Hash", Row.Hash.Length > 0 ? Row.Hash : "Unavailable", Monospaced: Row.Hash.Length > 0);
    }
}

internal sealed record FolderNode(string FolderName, FolderNode? Parent = null)
    : BrowserItem(FolderName), INotifyPropertyChanged
{
    private bool _isExpanded;
    private bool _isSelected;
    private bool _isMultiSelected;
    private readonly Dictionary<string, FolderNode> _children = new(StringComparer.OrdinalIgnoreCase);

    public FolderNode[] Children { get; private set; } = [];
    public List<string> MountedArchivePaths { get; } = [];
    public bool IsArchive => MountedArchivePaths.Count > 0;
    public ImageSource? GameIcon { get; set; }
    public List<MountedAsset> Assets { get; } = [];

    public string FullPath => Parent is null ? Name : $"{Parent.FullPath} / {Name}";
    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded == value) return;
            _isExpanded = value;
            PropertyChanged?.Invoke(this, new(nameof(IsExpanded)));
        }
    }
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            PropertyChanged?.Invoke(this, new(nameof(IsSelected)));
        }
    }

    public bool IsMultiSelected
    {
        get => _isMultiSelected;
        set
        {
            if (_isMultiSelected == value) return;
            _isMultiSelected = value;
            PropertyChanged?.Invoke(this, new(nameof(IsMultiSelected)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public FolderNode GetOrAdd(string name)
    {
        if (!_children.TryGetValue(name, out var child))
        {
            child = new FolderNode(name, this);
            _children.Add(name, child);
        }
        return child;
    }

    public FolderNode? Find(string name) => _children.GetValueOrDefault(name);

    public string ArchivePath => Parent is null || Parent.Parent is null ? Name : $"{Parent.ArchivePath}/{Name}";

    public IEnumerable<(MountedAsset Asset, string Directory)> ExportEntries(string relativeDirectory = "")
    {
        foreach (var asset in Assets)
            yield return (asset, relativeDirectory);
        foreach (var child in Children)
            foreach (var entry in child.ExportEntries(Path.Combine(relativeDirectory, Library.SafeName(child.Name))))
                yield return entry;
    }
    public bool ContainsArchive(string archivePath) =>
        Assets.Any(asset => asset.ArchivePath.Equals(archivePath, StringComparison.OrdinalIgnoreCase))
        || Children.Any(child => child.ContainsArchive(archivePath));
    public void Sort()
    {
        Children = _children.Values.OrderBy(child => child.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        Assets.Sort((left, right) =>
        {
            int hashed = left.IsHashed.CompareTo(right.IsHashed);
            return hashed != 0 ? hashed : StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name);
        });
        foreach (var child in Children) child.Sort();
    }
}

internal sealed record BrowserLibrary(FolderNode Root)
{
    public static BrowserLibrary Build(string gameName, IEnumerable<ArchiveListing> archives)
    {
        var root = new FolderNode(gameName) { IsExpanded = true };
        var paths = new Dictionary<string, FolderNode>(StringComparer.OrdinalIgnoreCase);
        var mounted = archives.ToArray();

        foreach (var archive in mounted)
        {
            var archiveName = Path.GetFileName(archive.Path);
            foreach (var row in archive.Rows)
            {
                var asset = new MountedAsset(archive.Path, row);
                int separator = row.Path.LastIndexOfAny(['/', '\\']);
                var prefix = separator >= 0 ? row.Path[..separator].Replace('\\', '/') : "";
                if (prefix.Length == 0 && asset.IsHashed)
                    prefix = archiveName;

                if (!paths.TryGetValue(prefix, out var folder))
                {
                    folder = root;
                    foreach (var segment in prefix.Split('/', StringSplitOptions.RemoveEmptyEntries))
                        folder = folder.GetOrAdd(segment);
                    paths.Add(prefix, folder);
                }
                folder.Assets.Add(asset);
            }
        }

        root.Sort();
        foreach (var archive in mounted)
        {
            foreach (var name in new[] { Path.GetFileName(archive.Path), Path.GetFileNameWithoutExtension(archive.Path) })
                if (root.Find(name) is { } folder && folder.ContainsArchive(archive.Path)
                    && !folder.MountedArchivePaths.Contains(archive.Path, StringComparer.OrdinalIgnoreCase))
                    folder.MountedArchivePaths.Add(archive.Path);
        }
        return new(root);
    }
}

internal sealed record ArchiveRow(string Name, string Path, string Size, string EntryCount);
