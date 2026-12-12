using System.IO;
using System.Text.Json;

namespace NXModel;

internal sealed record InstallSettings(string[] Installations, string? ActiveInstall)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    internal static readonly InstallSettings Empty = new([], null);
    internal static string FilePath => Path.Combine(AppContext.BaseDirectory, "settings.json");
    public string? ExportDirectory { get; init; }
    public bool ShowSourceLineNumbers { get; init; } = true;
    public bool OpenPseudocodeByDefault { get; init; } = true;
    internal string ExportDialogDirectory => Directory.Exists(ExportDirectory) ? ExportDirectory! : "";

    internal static InstallSettings Load(string path)
    {
        if (!File.Exists(path)) return Empty;

        using var stream = File.OpenRead(path);
        var saved = JsonSerializer.Deserialize<InstallSettings>(stream, JsonOptions) ?? Empty;
        var installations = (saved.Installations ?? [])
            .Select(Normalize).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var active = Normalize(saved.ActiveInstall);
        return saved with
        {
            Installations = installations,
            ActiveInstall = installations.FirstOrDefault(directory => directory.Equals(active, StringComparison.OrdinalIgnoreCase)),
            ExportDirectory = Normalize(saved.ExportDirectory),
        };
    }

    internal string? AvailableInstall() => Directory.Exists(ActiveInstall)
        ? ActiveInstall
        : Installations.FirstOrDefault(Directory.Exists);

    internal InstallSettings Select(string directory) => this with
    {
        Installations = Installations.Contains(directory, StringComparer.OrdinalIgnoreCase) ? Installations : [.. Installations, directory],
        ActiveInstall = directory,
    };

    internal InstallSettings Remove(string directory)
    {
        var updated = this with { Installations = Installations.Where(path =>
            !path.Equals(directory, StringComparison.OrdinalIgnoreCase)).ToArray() };
        return directory.Equals(ActiveInstall, StringComparison.OrdinalIgnoreCase)
            ? updated with { ActiveInstall = updated.Installations.FirstOrDefault(Directory.Exists) }
            : updated;
    }

    internal void Save(string path)
    {
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(stream, this, JsonOptions);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static string? Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return null;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch (ArgumentException) { return null; }
    }
}
