using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Highlighting.Xshd;
using System.Xml;

namespace NXModel;

public partial class AssetView : UserControl
{
    internal MountedAsset Asset { get; }
    internal bool IsScript => Asset.IsScriptPreview(Preview);
    internal bool IsXml => Asset.IsXml || MountedAsset.IsXmlType(Preview.Extension);
    internal bool IsJson => Asset.IsJson || MountedAsset.IsJsonType(Preview.Extension);
    internal bool IsPicture => Asset.IsPicture || MountedAsset.IsPictureType(Preview.Extension);
    internal bool IsMesh => Asset.IsMesh || Preview.Conversion == ".obj";
    internal bool IsAnimation => Asset.IsAnimation || MountedAsset.IsAnimationType(Preview.Extension);
    internal bool IsAudio => Asset.IsAudio || MountedAsset.IsAudioType(Preview.Extension);
    private bool IsHlsl => string.Equals(Asset.Row.Type, "hlsl", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Preview.Extension, "hlsl", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Path.GetExtension(Preview.Name), ".hlsl", StringComparison.OrdinalIgnoreCase);
    internal AssetPreview Preview { get; }
    internal string DirectoryPath { get; }
    internal string RawFile => Path.Combine(DirectoryPath, "asset.bin");
    internal string ConvertedFile => Path.Combine(DirectoryPath, "converted.bin");
    internal bool HasAudioConversion => Preview.Conversion is ".ogg" or ".wav";
    internal event Action<AssetView, bool>? ExportRequested;
    internal event Func<AssetView, Task<string?>>? PrepareAudioRequested;

    internal AssetView(MountedAsset asset, AssetPreview preview, string directory, string hex, string? binaryPseudocode,
        IHighlightingDefinition python, IHighlightingDefinition xml, IHighlightingDefinition json, IHighlightingDefinition hlsl,
        IHighlightingDefinition pseudocodeHighlighting, bool showSourceLineNumbers, bool openPseudocodeByDefault,
        IHighlightingDefinition? snapshotBytecode = null)
    {
        Asset = asset;
        Preview = preview;
        DirectoryPath = directory;
        InitializeComponent();
        var selection = (System.Windows.Media.Brush)FindResource("EditorSelection");
        foreach (var editor in new[] { Source, Hex, Pseudocode })
        {
            editor.TextArea.SelectionBrush = selection;
            editor.TextArea.SelectionBorder = null;
            editor.TextArea.SelectionForeground = null;
        }

        Hex.SyntaxHighlighting = CreateHexHighlighting();
        var row = asset.Row;
        AssetTitle.Text = Library.SafeName(preview.Name);
        AssetPath.Text = row.Path;
        AssetDetail.Text = $"{AssetRow.FormatSize(preview.Size)} decoded"
            + (preview.Detail.Length == 0 ? "" : $"   /   {preview.Detail}");
        var exportExtension = Path.GetExtension(AssetExport.FileName(asset, preview.Name, IsScript));
        if (exportExtension.Length > 0) ExportButton.Content = $"Export {exportExtension}…";
        Hex.Text = hex;
        if (snapshotBytecode is not null)
            ExportActions.Visibility = AssetTitle.Visibility = AssetPath.Visibility = Visibility.Collapsed;
        var sourceText = preview.Text ?? (snapshotBytecode is not null ? preview.Bytecode : null);
        var hasText = !string.IsNullOrWhiteSpace(sourceText);
        bool showBytecode = preview.Text is null && preview.Bytecode is not null;
        if (IsScript && hasText) PreviewTab.Header = showBytecode ? "Bytecode" : "Source";
        if (!IsScript && !string.IsNullOrWhiteSpace(binaryPseudocode))
        {
            Pseudocode.SyntaxHighlighting = pseudocodeHighlighting;
            Pseudocode.Text = binaryPseudocode;
            PseudocodeTab.Visibility = Visibility.Visible;
        }
        if (preview.PreviewError.Length > 0)
            AssetDetail.ToolTip = preview.PreviewError;

        if (preview.Conversion.Length > 0)
        {
            ConvertButton.Content = $"Export {preview.Conversion.TrimStart('.').ToUpperInvariant()}…";
            ConvertButton.Visibility = Visibility.Visible;
        }
        var audioFormat = HasAudioConversion ? preview.Conversion[1..]
            : preview.Extension is "wav" or "mp3" or "ogg" ? preview.Extension
            : row.Type is "wav" or "mp3" or "ogg" ? row.Type : null;
        if (audioFormat is not null)
        {
            PreviewTab.Header = "Audio";
            Player.Configure(audioFormat, () => HasAudioConversion
                ? PrepareAudioRequested?.Invoke(this) ?? Task.FromResult<string?>(null)
                : Task.FromResult<string?>(RawFile));
            Player.Visibility = Visibility.Visible;
        }
        else if (preview.Conversion == ".png")
        {
            using var imageFile = File.OpenRead(ConvertedFile);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = imageFile;
            image.EndInit();
            image.Freeze();
            TexturePreview.Source = image;
            TexturePreview.Visibility = Visibility.Visible;
        }
        else if (preview.Conversion == ".obj")
        {
            Mesh.Open(ConvertedFile);
            ModelPreview.Visibility = Visibility.Visible;
            AssetDetail.Text += "\nDrag to orbit. Scroll to zoom.";
        }
        else if (hasText)
        {
            Source.SyntaxHighlighting = IsScript ? (showBytecode ? snapshotBytecode : python)
                : IsHlsl ? hlsl : IsXml ? xml : IsJson ? json : null;
            SetSourceLineNumbers(showSourceLineNumbers);
            Source.Text = sourceText;
            Source.Visibility = Visibility.Visible;
        }
        else
        {
            PreviewTab.Visibility = Visibility.Collapsed;
        }

        Inspector.SelectedItem = openPseudocodeByDefault && PseudocodeTab.Visibility == Visibility.Visible ? PseudocodeTab
            : PreviewTab.Visibility == Visibility.Visible ? PreviewTab : HexTab;
    }

    internal void SetSourceLineNumbers(bool show) => Source.ShowLineNumbers = show && (IsScript || IsHlsl);
    internal void CloseAudio() => Player.Close();

    internal void SetTexturedModel(StaticModelPreview preview)
    {
        Mesh.Open(preview.Mesh);
        MeshTextures.Open(preview.Materials, Mesh);
    }

    internal void SetAnimation(AnimationModelPreview? preview, string? error, Func<int, Task<AnimationModelPreview?>> loadModel)
    {
        AnimationTab.Visibility = Visibility.Visible;
        PreviewTab.Visibility = Visibility.Collapsed;
        if (preview is not null)
            AnimationPlayer.Open(preview, loadModel);
        else
            AnimationPlayer.ShowUnavailable(error ?? "No compatible model is available for this clip.");
        Inspector.SelectedItem = AnimationTab;
    }

    private IHighlightingDefinition CreateHexHighlighting()
    {
        var xshd = """
            <SyntaxDefinition name="Hex" xmlns="http://icsharpcode.net/sharpdevelop/syntaxdefinition/2008">
                <Color name="Offset" foreground="#858889" />
                <Color name="HexBytes" foreground="#9CDCFE" />
                <Color name="Ascii" foreground="#CE9178" />
                <RuleSet>
                    <Rule color="Offset">^[0-9A-F]{8}</Rule>
                    <Rule color="HexBytes">(?&lt;=  )[0-9A-F ]{47}</Rule>
                    <Rule color="Ascii">(?&lt;=  [0-9A-F ]{47}  ).+$</Rule>
                </RuleSet>
            </SyntaxDefinition>
            """;
        using var reader = XmlReader.Create(new StringReader(xshd));
        return HighlightingLoader.Load(reader, HighlightingManager.Instance);
    }

    private void ExportClicked(object sender, RoutedEventArgs e) => ExportRequested?.Invoke(this, false);
    private void ConvertClicked(object sender, RoutedEventArgs e) => ExportRequested?.Invoke(this, true);
}
