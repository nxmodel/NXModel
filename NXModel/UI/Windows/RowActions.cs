using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace NXModel;

public partial class MainWindow
{
    private void RowContextMenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu menu) return;
        menu.Items.Clear();
        if (_operation is not null)
        {
            menu.IsOpen = false;
            return;
        }

        var row = menu.PlacementTarget switch
        {
            ListBoxItem listItem => listItem.Content,
            TreeViewItem treeItem => treeItem.Header,
            _ => null,
        };
        switch (row)
        {
            case MountedAsset asset:
                AddMenuItem(menu, "View", async (_, _) => await ActivateAsync(asset));
                if (asset.IsScript || FindAssetView(asset) is { IsScript: true })
                    AddMenuItem(menu, "View Bytecode", async (_, _) => await ShowBytecodeAsync(asset));
                AddMenuItem(menu, "Copy Name", (_, _) => CopyAssetText(asset.Name));
                AddMenuItem(menu, "Copy Path", (_, _) => CopyAssetText(asset.Row.Path));
                menu.Items.Add(new Separator { Style = (Style)FindResource("AssetContextDivider") });
                AddMenuItem(menu, "Export", async (_, _) => await ExportFromMenuAsync(asset));
                AddMenuItem(menu, "Properties", (_, _) => ShowAssetProperties(asset));
                break;
            case ArchiveRow archive:
                var selected = Archives.SelectedItems.Cast<ArchiveRow>().ToArray();
                if (selected.Length > 1 && selected.Any(row => row.Path.Equals(archive.Path, StringComparison.OrdinalIgnoreCase)))
                    AddSelectedArchiveMenuItems(menu, selected);
                else
                    AddArchiveMenuItem(menu, archive.Path);
                break;
            case FolderNode { IsArchive: true } archiveFolder:
                // Check Browse multi-select first (no manual tracking like Folders tree).
                if (menu.PlacementTarget == AssetList)
                {
                    var selectedBrowse = AssetList.SelectedItems.Cast<BrowserItem>().OfType<FolderNode>()
                        .Where(node => node.IsArchive).ToArray();
                    if (selectedBrowse.Length > 1 && selectedBrowse.Contains(archiveFolder))
                    {
                        var browsePaths = selectedBrowse.SelectMany(node => node.MountedArchivePaths)
                            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                        AddMenuItem(menu, $"Unload Selected ({browsePaths.Length})",
                            async (_, _) => { foreach (var path in browsePaths) if (!await UnloadAsync(path)) return; });
                        break;
                    }
                }
                // Folders tree multi-select (manual tracking).
                var selectedFolders = _selectedArchiveFolders.ToArray();
                if (selectedFolders.Length > 1 && selectedFolders.Contains(archiveFolder))
                {
                    var paths = selectedFolders.SelectMany(node => node.MountedArchivePaths)
                        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    AddMenuItem(menu, $"Unload Selected ({paths.Length})",
                        async (_, _) => { foreach (var path in paths) if (!await UnloadAsync(path)) return; });
                    break;
                }
                foreach (var path in archiveFolder.MountedArchivePaths.Order(StringComparer.OrdinalIgnoreCase))
                    AddArchiveMenuItem(menu, path, showName: archiveFolder.MountedArchivePaths.Count > 1);
                break;
            case FolderNode folder:
                AddMenuItem(menu, "Open", async (_, _) => await ActivateAsync(folder));
                AddMenuItem(menu, "Copy Path", (_, _) => CopyAssetText(folder.Parent is null ? "/" : folder.ArchivePath));
                AddMenuItem(menu, "Export All", async (_, _) => await ExportFolderClickedAsync(folder));
                break;
            default:
                menu.IsOpen = false;
                break;
        }
    }

    private void AddArchiveMenuItem(ContextMenu menu, string path, bool showName = false)
    {
        if (_mounted.ContainsKey(path))
            AddMenuItem(menu, "Unload", async (_, _) => await UnloadAsync(path), showName ? Path.GetFileName(path) : null);
        else
            AddMenuItem(menu, "Load", async (_, _) => await MountAsync([path], loadAll: false), showName ? Path.GetFileName(path) : null);
    }

    private void AddSelectedArchiveMenuItems(ContextMenu menu, ArchiveRow[] rows)
    {
        var mounted = rows.Where(row => _mounted.ContainsKey(row.Path)).ToArray();
        var unmounted = rows.Where(row => !_mounted.ContainsKey(row.Path)).ToArray();
        if (unmounted.Length > 0)
            AddMenuItem(menu, $"Load Selected ({unmounted.Length})",
                async (_, _) => await MountAsync(unmounted.Select(row => row.Path).ToArray(), loadAll: true));
        if (mounted.Length > 0)
            AddMenuItem(menu, $"Unload Selected ({mounted.Length})",
                async (_, _) => { foreach (var row in mounted) if (!await UnloadAsync(row.Path)) return; });
    }
    private void AddMenuItem(ContextMenu menu, string label, RoutedEventHandler click, string? targetName = null)
    {
        var geometry = label.Split('(')[0].Trim() switch
        {
            "View" or "Open" => "M2,8 H12 M8,4 L12,8 8,12 M2,5 V11",
            "Copy Name" or "Copy Path" => "M5,5 H13 V14 H5 Z M3,11 H2 V2 H10 V3",
            "Export" or "Export All" => "M2,9 V14 H14 V9 M8,2 V10 M5,7 L8,10 11,7",
            "View Bytecode" => "M5,4 L1,8 5,12 M11,4 L15,8 11,12 M9.5,2 L6.5,14",
            "Properties" => "M8,1 A7,7 0 1 1 8,15 A7,7 0 1 1 8,1 M8,7 V11 M8,4 V5",
            "Load" or "Load Selected" => "M2,5 H14 V14 H2 Z M1,2 H15 V5 H1 M6,9 H10 M8,7 V11",
            _ => "M2,5 H14 V14 H2 Z M1,2 H15 V5 H1 M6,9 H10",
        };
        var item = new MenuItem
        {
            Header = targetName is null ? label : $"{label} {targetName}",
            Style = (Style)FindResource("AssetContextItem"),
            Icon = new System.Windows.Shapes.Path
            {
                Data = System.Windows.Media.Geometry.Parse(geometry),
                Stroke = (System.Windows.Media.Brush)FindResource("Foreground"),
                StrokeThickness = 1.25,
                StrokeLineJoin = System.Windows.Media.PenLineJoin.Round,
                Width = 14,
                Height = 14,
                Stretch = System.Windows.Media.Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Left,
            },
        };
        item.Click += click;
        menu.Items.Add(item);
    }

    private void CopyAssetText(string text)
    {
        try { Clipboard.SetText(text); }
        catch (ExternalException) { Status.Text = "The clipboard is busy. Try again."; }
    }

    private AssetView? FindAssetView(MountedAsset asset) =>
        _views.GetValueOrDefault((asset.ArchivePath, asset.Row.Number))?.Content as AssetView;

    private void ShowAssetProperties(MountedAsset asset)
    {
        new AssetPropertiesWindow(asset, FindAssetView(asset)?.Preview) { Owner = this }.ShowDialog();
    }

    private async Task ShowBytecodeAsync(MountedAsset asset)
    {
        var preview = FindAssetView(asset)?.Preview;
        if (preview is null)
        {
            var loaded = await RunAsync($"Reading bytecode for {asset.Name}…", async (progress, token) =>
            {
                preview = await _codec.PreviewAsync(asset.ArchivePath, asset.Row.Number, progress, token);
                token.ThrowIfCancellationRequested();
                return "Ready";
            });
            if (!loaded || preview is null) return;
        }

        new BytecodeWindow(preview, _bytecode) { Owner = this }.Show();
    }
    private async Task<bool> UnloadAsync(string path)
    {
        if (!_mounted.ContainsKey(path)) return false;
        var name = Path.GetFileName(path);
        return await RunAsync($"Unloading {name}…", async (_, token) =>
        {
            var retained = _mounted.Where(pair => !pair.Key.Equals(path, StringComparison.OrdinalIgnoreCase))
                .Select(pair => pair.Value).ToArray();
            var library = await Task.Run(() => BrowserLibrary.Build(_gameName, retained), token);
            token.ThrowIfCancellationRequested();

            _codec.Stop();
            _mounted.Remove(path);
            var active = Documents.SelectedItem;
            foreach (var match in _views.Where(pair => pair.Key.Path.Equals(path, StringComparison.OrdinalIgnoreCase)).ToArray())
                CloseView(match.Value);

            SetLibrary(library, null);
            if (_mounted.Count == 0) Navigation.SelectedItem = ArchiveTab;
            if (active is not null && Documents.Items.Contains(active))
                Documents.SelectedItem = active;
            FilterArchives();
            return $"Unloaded {name}.";
        });
    }

    private async Task ExportFromMenuAsync(MountedAsset asset)
    {
        if (_operation is not null) return;
        if (_views.TryGetValue((asset.ArchivePath, asset.Row.Number), out var tab) && tab.Content is AssetView view)
        {
            await ExportViewAsync(view, converted: false);
            return;
        }

        await RunAsync($"Exporting {asset.Name}…", async (progress, token) =>
        {
            var export = await PrepareExportAsync(asset, progress, token);
            token.ThrowIfCancellationRequested();
            var destination = ChooseExportPath(export.Name);
            if (destination is null) return "Export cancelled.";
            await Library.SaveExportAsync(export, destination, overwrite: true, token,
                ProtectedExportDirectories([Path.GetDirectoryName(asset.ArchivePath)]));
            return $"Exported {Path.GetFileName(destination)}";
        }, showProgress: false);
    }

    private async Task<AssetExport> PrepareExportAsync(MountedAsset asset, IProgress<CodecProgress> progress, CancellationToken token)
    {
        if (FindAssetView(asset) is { } view)
            return AssetExport.FromPreview(asset, view.Preview, view.RawFile);

        if (!asset.IsScript)
        {
            var name = await _codec.ExtractAsync(asset.ArchivePath, asset.Row.Number, token);
            if (!MountedAsset.IsScriptType(Path.GetExtension(name)))
                return new(AssetExport.FileName(asset, name), _codec.RawFile);
        }

        var preview = await _codec.PreviewAsync(asset.ArchivePath, asset.Row.Number, progress, token);
        return AssetExport.FromPreview(asset, preview, _codec.RawFile);
    }

    private async Task ExportFolderClickedAsync(FolderNode folder)
    {
        if (_operation is not null) return;
        var dialog = new OpenFolderDialog
        {
            Title = $"Choose where to export {folder.Name}", InitialDirectory = _settings.ExportDialogDirectory,
        };
        if (dialog.ShowDialog(this) == true)
            await ExportFolderAsync(folder, dialog.FolderName);
    }

    private async Task ExportFolderAsync(FolderNode folder, string destination)
    {
        await RunAsync($"Exporting {folder.Name}…", async (progress, token) =>
        {
            var entries = await Task.Run(() => folder.ExportEntries()
                .OrderBy(entry => entry.Asset.ArchivePath, StringComparer.OrdinalIgnoreCase).ToArray(), token);
            token.ThrowIfCancellationRequested();
            if (entries.Length == 0) return "There are no assets to export.";

            var protectedDirectories = ProtectedExportDirectories(entries.Select(entry => Path.GetDirectoryName(entry.Asset.ArchivePath)));
            var parent = Library.ValidateExportDirectory(destination, protectedDirectories);
            var root = Library.UnusedExportPath(Path.Combine(parent, Library.SafeName(folder.Name)), isDirectory: true);
            int exported = 0;
            int failed = 0;
            var failures = new List<string>();
            for (int i = 0; i < entries.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var (asset, relativeDirectory) = entries[i];
                progress.Report(new CodecProgress("Exporting assets", i, entries.Length));
                try
                {
                    var export = await PrepareExportAsync(asset, progress, token);
                    var directory = Directory.CreateDirectory(Path.Combine(root, relativeDirectory)).FullName;
                    await Library.SaveExportAsync(export, Path.Combine(directory, export.Name), overwrite: false, token,
                        protectedDirectories);
                    exported++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    failed++;
                    if (failures.Count < 10)
                        failures.Add($"{asset.Row.Path} - {ex.Message}");
                }
            }

            Status.ToolTip = string.Join("\n", new[] { root }.Concat(failures));
            return $"Exported {exported:N0} of {entries.Length:N0} assets to {Path.GetFileName(root)}"
                + (failed > 0 ? $" · {failed:N0} failed" : "");
        });
    }
}
