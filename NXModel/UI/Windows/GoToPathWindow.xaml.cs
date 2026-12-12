using System.Windows;

namespace NXModel;

public partial class GoToPathWindow : Window
{
    private readonly Func<string, (FolderNode Folder, MountedAsset? Asset)?> _resolve;

    internal (FolderNode Folder, MountedAsset? Asset)? Destination { get; private set; }

    internal GoToPathWindow(Func<string, (FolderNode Folder, MountedAsset? Asset)?> resolve)
    {
        _resolve = resolve;
        InitializeComponent();
    }

    private void FocusPath(object sender, RoutedEventArgs e) => PathInput.Focus();

    private void GoClicked(object sender, RoutedEventArgs e)
    {
        Destination = _resolve(PathInput.Text);
        if (Destination is not null)
        {
            DialogResult = true;
            return;
        }

        PathError.Text = "No matching folder or asset in the loaded archives.";
        PathError.Visibility = Visibility.Visible;
        PathInput.Focus();
    }
}
