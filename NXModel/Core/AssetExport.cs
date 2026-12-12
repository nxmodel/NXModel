using System.IO;

namespace NXModel;

internal sealed record AssetExport(string Name, string RawFile, string? SourceText = null)
{
    public static string FileName(MountedAsset asset, string decodedName, bool python = false)
    {
        var original = Library.SafeName(asset.Name);
        var name = Path.HasExtension(original) ? original : Library.SafeName(decodedName);
        return python ? Path.ChangeExtension(name, ".py") : name;
    }

    public static AssetExport FromPreview(MountedAsset asset, AssetPreview preview, string rawFile)
    {
        var python = asset.IsScriptPreview(preview);
        var name = FileName(asset, preview.Name, python);
        if (!python || preview.Detail == "Script source" ||
            (preview.Bytecode is null && (preview.Text is not null || preview.Size == 0)))
            return new(name, rawFile);

        if (string.IsNullOrWhiteSpace(preview.Text))
            throw new InvalidDataException($"Python source is unavailable for {asset.Name}.");

        return new(name, rawFile, preview.Text);
    }
}
