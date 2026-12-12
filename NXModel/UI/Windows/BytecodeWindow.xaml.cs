using System.Windows;
using ICSharpCode.AvalonEdit.Highlighting;

namespace NXModel;

public partial class BytecodeWindow : Window
{
    internal BytecodeWindow(AssetPreview preview, IHighlightingDefinition highlighting)
    {
        InitializeComponent();
        Title = $"Bytecode - {Library.SafeName(preview.Name)}";
        if (!string.IsNullOrWhiteSpace(preview.Bytecode))
            Listing.SyntaxHighlighting = highlighting;
        else
            Listing.ShowLineNumbers = false;
        Listing.Text = preview.Bytecode ?? (preview.Text is not null
            ? "This file contains Python source and has no stored bytecode."
            : preview.PreviewError.Length > 0 ? preview.PreviewError : "No bytecode listing is available for this asset.");
    }

    private void CloseClicked(object sender, RoutedEventArgs e) => Close();
}
