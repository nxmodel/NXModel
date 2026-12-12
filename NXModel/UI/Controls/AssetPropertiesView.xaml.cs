using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;

namespace NXModel;

public partial class AssetPropertiesView : UserControl
{
    public AssetPropertiesView() => InitializeComponent();

    internal void ShowAsset(MountedAsset? asset, AssetPreview? preview)
    {
        FileName.Text = asset is null ? "" : Library.SafeName(preview?.Name ?? asset.Name);
        PropertyRows.ItemsSource = asset?.GetProperties(preview).ToArray();
        Details.Visibility = asset is null ? Visibility.Collapsed : Visibility.Visible;
        EmptyState.Visibility = asset is null ? Visibility.Visible : Visibility.Collapsed;
        PropertyScroll.ScrollToTop();
    }

    private void CopyAllClicked(object sender, RoutedEventArgs e)
    {
        var text = string.Join(Environment.NewLine, PropertyRows.Items.Cast<AssetProperty>()
            .Select(property => $"{property.Label}\t{property.Value}"));
        try { Clipboard.SetText(text); }
        catch (ExternalException)
        {
            MessageBox.Show(Window.GetWindow(this), "The clipboard is busy. Try again.", "Copy properties");
        }
    }
}
