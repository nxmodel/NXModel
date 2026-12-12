using System.Windows;

namespace NXModel;

public partial class AssetPropertiesWindow : Window
{
    internal AssetPropertiesWindow(MountedAsset asset, AssetPreview? preview)
    {
        InitializeComponent();
        PropertiesView.ShowAsset(asset, preview);
    }
}
