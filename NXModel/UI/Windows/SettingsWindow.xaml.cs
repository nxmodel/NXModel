using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace NXModel;

public partial class SettingsWindow : Window
{
    private readonly Func<string, string?> _removeInstall;
    private readonly Action _clearCache;
    private readonly Func<string?, bool, bool, string?> _savePreferences;
    private string? _exportDirectory;
    private bool _showLineNumbers;
    private bool _openPseudocode;

    internal SettingsWindow(InstallSettings settings, Func<string?, bool, bool, string?> savePreferences,
        Func<string, string?> removeInstall, Action clearCache)
    {
        _removeInstall = removeInstall;
        _clearCache = clearCache;
        _savePreferences = savePreferences;
        _exportDirectory = settings.ExportDirectory;
        _showLineNumbers = settings.ShowSourceLineNumbers;
        _openPseudocode = settings.OpenPseudocodeByDefault;
        InitializeComponent();
        foreach (var directory in settings.Installations) Installations.Items.Add(directory);
        RefreshPreferences();
        RefreshState();
    }

    private void RefreshPreferences()
    {
        ExportFolder.Text = _exportDirectory ?? "System default";
        ResetExportButton.IsEnabled = _exportDirectory is not null;
        SourceLineNumbers.IsChecked = _showLineNumbers;
        OpenPseudocode.IsChecked = _openPseudocode;
    }

    private void BrowseExportFolderClicked(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog
        {
            Title = "Choose the default export folder",
            InitialDirectory = Directory.Exists(_exportDirectory) ? _exportDirectory : "",
        };
        if (picker.ShowDialog(this) == true)
            UpdatePreferences(picker.FolderName, _showLineNumbers, _openPseudocode);
    }

    private void ResetExportFolderClicked(object sender, RoutedEventArgs e) =>
        UpdatePreferences(null, _showLineNumbers, _openPseudocode);

    private void PreviewOptionsClicked(object sender, RoutedEventArgs e) =>
        UpdatePreferences(_exportDirectory, SourceLineNumbers.IsChecked == true, OpenPseudocode.IsChecked == true);

    private void UpdatePreferences(string? exportDirectory, bool showLineNumbers, bool openPseudocode)
    {
        var error = _savePreferences(exportDirectory, showLineNumbers, openPseudocode);
        ShowError(error);
        if (error is null)
        {
            _exportDirectory = exportDirectory;
            _showLineNumbers = showLineNumbers;
            _openPseudocode = openPseudocode;
        }
        RefreshPreferences();
    }

    private void ShowError(string? error)
    {
        ErrorText.Text = error ?? "";
        ErrorText.Visibility = error is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshState();

    private void RefreshState()
    {
        RemoveButton.IsEnabled = Installations.SelectedItem is string;
        EmptyState.Visibility = Installations.HasItems ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RemoveClicked(object sender, RoutedEventArgs e)
    {
        if (Installations.SelectedItem is not string directory) return;

        var error = _removeInstall(directory);
        ShowError(error);
        if (error is not null) return;

        var index = Installations.SelectedIndex;
        Installations.Items.RemoveAt(index);
        Installations.SelectedIndex = Math.Min(index, Installations.Items.Count - 1);
        RefreshState();
    }

    private void ClearCacheClicked(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "Delete all saved NXModel archive caches for every game? The next archive open will rebuild its index.",
                "Clear cache?", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        try
        {
            _clearCache();
            CacheStatus.Text = "Cache cleared.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, ex.Message, "Cache could not be cleared", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
