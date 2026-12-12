using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml;
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Highlighting.Xshd;
using Microsoft.Win32;

namespace NXModel;

public partial class MainWindow : Window
{
    private static readonly HashSet<string> Textures = new(
        "dds png jpg jpeg cbk tga bmp pvr ktx ktx_low astc psd webp gif ico tif tiff".Split(' '));

    private readonly CodecClient _codec = new();
    private readonly Stopwatch _elapsed = new();
    private readonly DispatcherTimer _progressClock = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly DispatcherTimer _filterTimer = new() { Interval = TimeSpan.FromMilliseconds(160) };
    private readonly IHighlightingDefinition _python;
    private readonly IHighlightingDefinition _xml;
    private readonly IHighlightingDefinition _json;
    private readonly IHighlightingDefinition _hlsl;
    private readonly IHighlightingDefinition _pseudocode;
    private readonly IHighlightingDefinition _bytecode;
    private readonly Dictionary<string, ArchiveListing> _mounted = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string Path, int Number), TabItem> _views = new();
    private List<ArchiveFile> _archives = [];
    private BrowserLibrary _library = new(new FolderNode("Archives"));
    private FolderNode? _folder;
    private readonly Stack<string> _folderHistory = new();
    private readonly Stack<(MountedAsset? Asset, FolderNode? Folder)> _forwardStack = new();
    private TabItem? _previousDocument;
    private string? _install;
    private InstallSettings _settings = InstallSettings.Empty;
    private string _gameName = "Archives";
    private ImageSource? _gameIcon;
    private string _stage = "";
    private CancellationTokenSource? _operation;
    private bool _refreshRows;
    private bool _refreshPackages;
    private readonly HashSet<FolderNode> _selectedArchiveFolders = new(ReferenceEqualityComparer.Instance);

    public MainWindow()
    {
        InitializeComponent();
        _python = LoadHighlighting("Python.xshd");
        _xml = LoadHighlighting("Xml.xshd");
        _json = LoadHighlighting("Json.xshd");
        _hlsl = LoadHighlighting("Hlsl.xshd");
        _pseudocode = LoadHighlighting("Pseudocode.xshd");
        _bytecode = LoadHighlighting("Bytecode.xshd");
        _progressClock.Tick += (_, _) => UpdateProgress();
        _filterTimer.Tick += (_, _) =>
        {
            _filterTimer.Stop();
            if (_refreshRows) RefreshRows();
            if (_refreshPackages) RefreshPackages();
            _refreshRows = _refreshPackages = false;
        };
    }

    internal static IHighlightingDefinition LoadHighlighting(string resource)
    {
        using var stream = Application.GetResourceStream(new Uri($"/NXModel;component/Resources/Highlighting/{resource}", UriKind.Relative)).Stream;
        using var xml = XmlReader.Create(stream);
        return HighlightingLoader.Load(xml, HighlightingManager.Instance);
    }

    private void WindowLoaded(object sender, RoutedEventArgs e)
    {
        try { _settings = InstallSettings.Load(InstallSettings.FilePath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Status.Text = $"Could not read settings.json. {ex.Message}";
        }

        RefreshSavedGames();
        var args = Environment.GetCommandLineArgs();
        if (args.Length == 3 && args[1] == "--root" && SetInstall(args[2])) return;
        if (_settings.AvailableInstall() is { } saved && SetInstall(saved,
                remember: !saved.Equals(_settings.ActiveInstall, StringComparison.OrdinalIgnoreCase))) return;

        SetEnabled(true);
        RefreshRows();
        new WelcomeWindow(ChooseInstall) { Owner = this }.ShowDialog();
    }

    private void WindowClosing(object? sender, CancelEventArgs e)
    {
        if (_operation is not null)
        {
            _operation.Cancel();
            e.Cancel = true;
            return;
        }
        foreach (var tab in _views.Values)
            if (tab.Content is AssetView view) view.CloseAudio();
        _codec.Dispose();
    }

    private void HandleKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _operation is not null)
        {
            _operation.Cancel();
            _stage = "Cancelling";
            UpdateProgress();
            e.Handled = true;
        }
        if (Keyboard.Modifiers != ModifierKeys.Control || _operation is not null) return;
        if (e.Key == Key.F)
        {
            var search = Navigation.SelectedItem == PackageTab ? PackageSearch : AssetSearch;
            if (search == AssetSearch) Documents.SelectedItem = BrowseTab;
            search.Focus();
            search.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.W && Documents.SelectedItem is TabItem { Content: AssetView } tab)
        {
            CloseView(tab);
            e.Handled = true;
        }
        else if (e.Key == Key.R && _install is not null)
        {
            SetInstall(_install);
            e.Handled = true;
        }
    }

    private async void HandleMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_operation is not null)
        {
            FlashStatusArea();
            return;
        }

        if (e.ChangedButton == MouseButton.XButton1)
        {
            // An open asset view: close it and return to the previous page instead of walking folders.
            if (Documents.SelectedItem is TabItem { Content: AssetView } assetTab)
            {
                var asset = ((AssetView)assetTab.Content).Asset;
                var restore = _previousDocument is TabItem tab
                    && !ReferenceEquals(tab, assetTab)
                    && Documents.Items.Contains(tab)
                    ? tab
                    : null;
                _forwardStack.Push((asset, null));
                CloseView(assetTab);
                if (restore is not null) Documents.SelectedItem = restore;
                e.Handled = true;
                return;
            }

            while (_folderHistory.TryPop(out var path))
            {
                if (FindBrowserPath(path) is not { Asset: null } target || ReferenceEquals(target.Folder, _folder)) continue;
                if (_folder is not null) _forwardStack.Push((null, _folder));
                BrowseFolder(target.Folder, rememberPrevious: false);
                e.Handled = true;
                return;
            }
            return;
        }

        if (e.ChangedButton == MouseButton.XButton2)
        {
            // Redo the last back press: reopen the closed asset or return to the left folder.
            while (_forwardStack.TryPop(out var entry))
            {
                if (entry.Asset is { } asset)
                {
                    if (!_mounted.ContainsKey(asset.ArchivePath)) continue;
                    e.Handled = true;
                    if (_views.TryGetValue((asset.ArchivePath, asset.Row.Number), out var open))
                        Documents.SelectedItem = open;
                    else
                        await ActivateAsync(asset);
                    return;
                }
                if (entry.Folder is { } folder && !ReferenceEquals(folder, _folder) && BelongsToTree(folder))
                {
                    BrowseFolder(folder, rememberPrevious: true);
                    e.Handled = true;
                    return;
                }
            }
        }
    }

    private bool BelongsToTree(FolderNode folder)
    {
        for (var node = folder; node is not null; node = node.Parent)
            if (node.Parent is null) return ReferenceEquals(node, _library.Root);
        return false;
    }

    private DispatcherTimer? _statusFlash;

    private void FlashStatusArea()
    {
        StatusArea.Background = (SolidColorBrush)FindResource("Alert");
        _statusFlash?.Stop();
        _statusFlash = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
        _statusFlash.Tick += (_, _) => StopStatusFlash();
        _statusFlash.Start();
    }

    private void StopStatusFlash()
    {
        _statusFlash?.Stop();
        _statusFlash = null;
        StatusArea.Background = (SolidColorBrush)FindResource("Panel");
    }

    private void ChooseInstallClicked(object sender, RoutedEventArgs e) => ChooseInstall(this);

    private bool ChooseInstall(Window owner)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Choose game install",
            InitialDirectory = _install ?? "",
        };
        return dialog.ShowDialog(owner) == true && SetInstall(dialog.FolderName, remember: true);
    }

    private void RefreshSavedGames()
    {
        SavedGamesMenu.Items.Clear();
        foreach (var directory in _settings.Installations)
        {
            var item = new MenuItem
            {
                Header = new TextBlock { Text = directory },
                IsCheckable = true,
                IsChecked = directory.Equals(_install, StringComparison.OrdinalIgnoreCase),
            };
            item.Click += (_, _) =>
            {
                if (!directory.Equals(_install, StringComparison.OrdinalIgnoreCase))
                    SetInstall(directory, remember: true);
                else if (!directory.Equals(_settings.ActiveInstall, StringComparison.OrdinalIgnoreCase))
                    RememberInstall(directory);
                item.IsChecked = directory.Equals(_install, StringComparison.OrdinalIgnoreCase);
            };
            SavedGamesMenu.Items.Add(item);
        }
        SavedGamesMenu.IsEnabled = SavedGamesMenu.Items.Count > 0;
    }

    private async void OpenArchiveClicked(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Open NeoX archive",
            Filter = "NeoX archives|*.idx;*.wpk;*.npk;*.expk",
            InitialDirectory = _install ?? "",
        };
        if (dialog.ShowDialog(this) != true) return;
        var relativeArchive = _install is null ? dialog.FileName : Path.GetRelativePath(_install, dialog.FileName);
        if (_mounted.Count == 0 && (Path.IsPathRooted(relativeArchive)
            || relativeArchive.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)))
        {
            var folder = new FileInfo(dialog.FileName).Directory!;
            while (folder.Parent is not null && folder.Name.ToLowerInvariant() is "res" or "res3" or "packages" or "documents" or "bin")
                folder = folder.Parent;
            SetInstall(folder.FullName);
        }
        await MountAsync([dialog.FileName], loadAll: false);
    }

    private bool SetInstall(string root, bool remember = false)
    {
        try
        {
            var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            if (!Directory.Exists(directory)) throw new DirectoryNotFoundException($"Game folder is unavailable. {directory}");
            ApplyInstall(directory, Library.Discover(directory));
            if (remember) RememberInstall(directory);
            RefreshSavedGames();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Status.Text = ex.Message;
            return false;
        }
    }

    private void ApplyInstall(string? directory, List<ArchiveFile> archives)
    {
        _install = directory;
        _gameName = directory is null ? "Archives" : new DirectoryInfo(directory).Name;
        _codec.UseGame(_gameName);
        _gameIcon = directory is null ? null : Library.LoadGameIcon(directory, _gameName);
        Title = directory is null ? "NXModel" : $"NXModel - {_gameName}";
        foreach (var tab in _views.Values.ToArray()) CloseView(tab);
        _mounted.Clear();
        _archives = archives;
        Location.Text = directory is null ? "" : _gameName;
        Location.ToolTip = directory;
        ArchiveSearch.Clear();
        _folderHistory.Clear();
        _forwardStack.Clear();
        _previousDocument = null;
        _folder = null;
        SetLibrary(new(new FolderNode(_gameName)), null);
        Navigation.SelectedItem = ArchiveTab;
        FilterArchives();
        SetEnabled(true);
        Status.ToolTip = null;
        Status.Text = directory is null ? "Choose a game install folder."
            : archives.Count == 0 ? "No supported archives found in this folder."
            : $"{archives.Count:N0} archives found.";
    }

    private void RememberInstall(string directory)
    {
        _settings = _settings.Select(directory);
        try { _settings.Save(InstallSettings.FilePath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status.Text = $"Could not save settings.json. {ex.Message}";
        }
    }

    private string?[] ProtectedExportDirectories(IEnumerable<string?> archiveDirectories) =>
        _settings.Installations.Concat(archiveDirectories).Append(_install).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private void ArchiveSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (IsLoaded) FilterArchives();
    }

    private void FilterArchives()
    {
        var selectedPath = (Archives.SelectedItem as ArchiveRow)?.Path;
        var query = ArchiveSearch.Text.Trim();
        var results = _archives.Where(file => file.Path.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Select(file => new ArchiveRow(Path.GetFileName(file.Path), file.Path,
                file.Size is { } size ? AssetRow.FormatSize(size) : "-",
                _mounted.TryGetValue(file.Path, out var archive) ? $"{archive.Rows.Count:N0} entries" : ""))
            .ToList();
        Archives.ItemsSource = results;
        Archives.SelectedItem = results.Find(file => file.Path.Equals(selectedPath, StringComparison.OrdinalIgnoreCase));
        ArchiveCount.Text = $"{results.Count:N0} / {_archives.Count:N0} archives  ·  {_mounted.Count:N0} loaded";
    }

    private async void LoadAllClicked(object sender, RoutedEventArgs e) =>
        await MountAsync(_archives.Select(file => file.Path).ToArray(), loadAll: true);

    private async void ArchiveActivated(object sender, MouseButtonEventArgs e)
    {
        if (Archives.ContainerFromElement(e.OriginalSource as DependencyObject) is not ListBoxItem { Content: ArchiveRow })
            return;
        await ToggleSelectedArchivesAsync();
    }

    private async void ArchiveKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await ToggleSelectedArchivesAsync();
    }

    private async Task ToggleSelectedArchivesAsync()
    {
        var rows = Archives.SelectedItems.Cast<ArchiveRow>().ToArray();
        if (rows.Length == 0) return;
        var mount = rows.Where(row => !_mounted.ContainsKey(row.Path)).Select(row => row.Path).ToArray();
        foreach (var row in rows.Where(row => _mounted.ContainsKey(row.Path)))
            if (!await UnloadAsync(row.Path))
                return;
        if (mount.Length > 0)
            await MountAsync(mount, loadAll: mount.Length > 1);
    }

    private TreeViewItem? TreeViewItemFromElement(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is TreeViewItem item) return item;
            source = System.Windows.Media.VisualTreeHelper.GetParent(source);
        }
        return null;
    }

    private FolderNode? _anchorArchiveFolder;

    private void ArchiveFolderMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        var modifiers = Keyboard.Modifiers;
        if (modifiers != ModifierKeys.Control && modifiers != ModifierKeys.Shift)
        {
            // Plain click: reset the multi-selection and anchor on the clicked folder.
            if (_selectedArchiveFolders.Count > 0) ClearArchiveFolderSelection();
            var clicked = TreeViewItemFromElement(e.OriginalSource as DependencyObject)?.Header as FolderNode;
            _anchorArchiveFolder = clicked is { IsArchive: true } ? clicked : null;
            return;
        }
        e.Handled = true;
        if (_operation is not null) return;
        if (TreeViewItemFromElement(e.OriginalSource as DependencyObject)?.Header is not FolderNode { IsArchive: true } node)
            return;
        if (modifiers == ModifierKeys.Shift)
        {
            // Select every archive folder between the anchor and the clicked one.
            var anchorCandidate = _anchorArchiveFolder;
            if (anchorCandidate is not { IsArchive: true }
                && Folders.SelectedItem is FolderNode selected && selected.IsArchive)
                anchorCandidate = selected;
            var anchor = anchorCandidate is { IsArchive: true } ? anchorCandidate : node;
            ClearArchiveFolderSelection();
            var visible = VisibleFolderSequence();
            int start = visible.FindIndex(folder => ReferenceEquals(folder, anchor));
            int end = visible.FindIndex(folder => ReferenceEquals(folder, node));
            if (start < 0 || end < 0) return;
            if (start > end) (start, end) = (end, start);
            foreach (var folder in visible.GetRange(start, end - start + 1).Where(folder => folder.IsArchive))
            {
                _selectedArchiveFolders.Add(folder);
                folder.IsMultiSelected = true;
            }
            return;
        }
        // The first, plain-clicked archive folder is the tree's single selection: fold it into the set.
        if (Folders.SelectedItem is FolderNode current && current.IsArchive
            && !ReferenceEquals(current, node) && _selectedArchiveFolders.Add(current))
            current.IsMultiSelected = true;
        _anchorArchiveFolder = node;
        if (_selectedArchiveFolders.Remove(node))
        {
            node.IsMultiSelected = false;
            if (ReferenceEquals(Folders.SelectedItem, node)) node.IsSelected = false;
        }
        else
        {
            _selectedArchiveFolders.Add(node);
            node.IsMultiSelected = true;
        }
    }

    private List<FolderNode> VisibleFolderSequence()
    {
        var sequence = new List<FolderNode>();
        void Walk(FolderNode folder)
        {
            sequence.Add(folder);
            if (folder.IsExpanded)
                foreach (var child in folder.Children)
                    Walk(child);
        }
        Walk(_library.Root);
        return sequence;
    }

    private async void ArchiveFolderKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || _selectedArchiveFolders.Count == 0) return;
        e.Handled = true;
        await UnloadSelectedArchiveFoldersAsync();
    }

    private async Task UnloadSelectedArchiveFoldersAsync()

    {
        var paths = _selectedArchiveFolders.SelectMany(node => node.MountedArchivePaths)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (paths.Length == 0) return;
        foreach (var path in paths)
            if (!await UnloadAsync(path))
                return;
    }

    private void ClearArchiveFolderSelection()
    {
        foreach (var node in _selectedArchiveFolders) node.IsMultiSelected = false;
        _selectedArchiveFolders.Clear();
    }

    private async Task<bool> MountAsync(string[] paths, bool loadAll)
    {
        if (paths.Length == 0) return true;
        if (_operation is not null) return false;
        var failures = new List<string>();
        var archiveName = loadAll ? null : Path.GetFileNameWithoutExtension(paths[0]);
        bool opened = false;
        int previousCount = _mounted.Count;
        var completed = await RunAsync("Loading archives…", async (progress, token) =>
        {
            int fromCache = 0;
            try
            {
                for (int i = 0; i < paths.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var path = paths[i];
                    if (_mounted.ContainsKey(path))
                    {
                        opened = true;
                        continue;
                    }

                    Status.Text = $"Opening {Path.GetFileName(path)}…" + (loadAll ? $" ({i + 1:N0}/{paths.Length:N0})" : "");
                    _stage = "";
                    Progress.IsIndeterminate = true;
                    UpdateProgress();
                    try
                    {
                        var listing = await _codec.OpenAsync(path, progress, token);
                        _mounted[path] = listing;
                        if (listing.Cached) fromCache++;
                        opened = true;
                        if (!_archives.Exists(file => file.Path.Equals(path, StringComparison.OrdinalIgnoreCase)))
                            _archives.Add(new ArchiveFile(Path.GetFileName(path), path));
                    }
                    catch (Exception ex) when (loadAll && ex is (IOException or UnauthorizedAccessException or InvalidDataException))
                    {
                        failures.Add($"{Path.GetFileName(path)} - {ex.Message}");
                    }
                }
            }
            finally
            {
                if (_mounted.Count != previousCount)
                {
                    if (!token.IsCancellationRequested)
                    {
                        _stage = "Organizing folders";
                        Progress.IsIndeterminate = true;
                        UpdateProgress();
                    }
                    var library = await Task.Run(() => BrowserLibrary.Build(_gameName, _mounted.Values));
                    SetLibrary(library, archiveName);
                    FilterArchives();
                }
            }
            token.ThrowIfCancellationRequested();
            if (opened)
            {
                var folder = _library.Root.Find(archiveName ?? "") ?? _library.Root;
                BrowseFolder(folder);
                Navigation.SelectedItem = FolderTab;
            }
            return loadAll ? $"{_mounted.Count:N0} archives loaded"
                    + (fromCache > 0 ? $" · {fromCache:N0} from cache" : "")
                    + (failures.Count > 0 ? $" · {failures.Count:N0} failed" : "")
                : fromCache > 0 ? $"Loaded {_mounted[paths[0]].Rows.Count:N0} entries from cache."
                    : $"Loaded {_mounted[paths[0]].Rows.Count:N0} entries.";
        });
        if (failures.Count > 0)
            Status.ToolTip = string.Join("\n", failures);
        if (!completed && _mounted.Count != previousCount)
            Navigation.SelectedItem = FolderTab;
        return completed;
    }

    private void SetLibrary(BrowserLibrary library, string? archiveName)
    {
        ClearArchiveFolderSelection();
        _anchorArchiveFolder = null;
        library.Root.GameIcon = _gameIcon;
        _library = library;
        FolderTab.IsEnabled = PackageTab.IsEnabled = _mounted.Count > 0;
        Packages.ItemsSource = null;
        PackageCount.Text = "";
        Folders.ItemsSource = new[] { library.Root };
        BrowseFolder(library.Root.Find(archiveName ?? "") ?? library.Root);
    }

    private void NavigationChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded && ReferenceEquals(e.Source, Navigation) && Navigation.SelectedItem == PackageTab)
            RefreshPackages();
    }

    private void FolderSelected(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (_operation is null && e.NewValue is FolderNode folder && !ReferenceEquals(_folder, folder))
            BrowseFolder(folder);
    }

    private void BreadcrumbClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: FolderNode folder })
            BrowseFolder(folder);
    }

    private void BrowseFolder(FolderNode folder, bool rememberPrevious = true)
    {
        var previous = _folder;
        if (rememberPrevious && previous is not null && !ReferenceEquals(previous, folder))
        {
            var previousPath = FolderHistoryPath(previous);
            if (!previousPath.Equals(FolderHistoryPath(folder), StringComparison.OrdinalIgnoreCase))
                _folderHistory.Push(previousPath);
        }
        _folder = folder;
        if (previous is not null && !ReferenceEquals(previous, folder)) previous.IsSelected = false;
        var ancestors = new Stack<FolderNode>();
        for (var node = folder; node is not null; node = node.Parent)
            ancestors.Push(node);
        foreach (var ancestor in ancestors)
            if (!ReferenceEquals(folder, ancestor)) ancestor.IsExpanded = true;
        folder.IsSelected = true;
        Breadcrumb.ItemsSource = ancestors;
        BreadcrumbScroll.ScrollToRightEnd();
        Documents.SelectedItem = BrowseTab;
        AssetSearch.Clear();
        if (Navigation.SelectedItem == PackageTab) RefreshPackages();
        RefreshRows();
    }

    private string FolderHistoryPath(FolderNode folder) =>
        folder.Parent is null ? _library.Root.Name : $"{_library.Root.Name}/{folder.ArchivePath}";

    private void AssetTypeChanged(object sender, SelectionChangedEventArgs e) => ScheduleFilter();
    private void AssetSearchChanged(object sender, TextChangedEventArgs e) => ScheduleFilter();
    private void PackageSearchChanged(object sender, TextChangedEventArgs e) => ScheduleFilter(packages: true);

    private void ScheduleFilter(bool packages = false)
    {
        if (!IsLoaded || _operation is not null) return;
        if (packages) _refreshPackages = true;
        else _refreshRows = true;
        _filterTimer.Stop();
        _filterTimer.Start();
    }

    private static string[] Terms(string query) =>
        query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static bool Contains(string value, string term) => value.Contains(term, StringComparison.OrdinalIgnoreCase);

    private void RefreshRows()
    {
        var folder = _folder ?? _library.Root;
        var terms = Terms(AssetSearch.Text);
        var type = (AssetType.SelectedItem as ComboBoxItem)?.Content?.ToString();
        bool Match(MountedAsset asset) => (type switch
        {
            "Textures" => Textures.Contains(asset.Row.Type),
            "Meshes" => asset.Row.Type == "mesh",
            "Animations" => asset.IsAnimation,
            "Audio" => asset.IsAudio,
            "Scripts" => asset.IsScript,
            "Unknown type" => asset.Row.Type.Length == 0,
            _ => true,
        }) && terms.All(term => Contains(asset.Row.Path, term) || Contains(asset.Row.Hash, term));
        var folders = folder.Children.Where(child => terms.All(term => Contains(child.Name, term))).ToList();
        var assets = folder.Assets.Where(Match).ToList();
        AssetList.ItemsSource = folders.Cast<BrowserItem>().Concat(assets).ToList();
        AssetCount.Text = $"{folders.Count:N0} folders  ·  {assets.Count:N0} assets";
        EmptyBrowser.Text = _mounted.Count == 0 ? "Load an archive to browse its folders and assets."
            : AssetList.Items.Count == 0 ? "No folders or assets match this view." : "";
    }

    private void RefreshPackages()
    {
        var assets = (_folder ?? _library.Root).Assets;
        var terms = Terms(PackageSearch.Text);
        var results = terms.Length == 0 ? assets : assets
            .Where(asset => terms.All(term => Contains(asset.Row.Path, term) || Contains(asset.Row.Hash, term)))
            .ToList();
        Packages.ItemsSource = results;
        PackageCount.Text = $"{results.Count:N0} / {assets.Count:N0} assets";
    }

    private async void BrowserActivated(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || sender is not ListBox list) return;
        if (ReferenceEquals(list, AssetList)
            && (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) != ModifierKeys.None)
            return;
        if (list.ContainerFromElement(e.OriginalSource as DependencyObject) is not ListBoxItem { Content: BrowserItem item })
            return;
        await ActivateAsync(item);
    }

    private async void BrowseListKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not ListBox list) return;
        e.Handled = true;
        var selected = list.SelectedItems.Cast<BrowserItem>().ToArray();
        if (selected.Length == 0) return;
        if (selected.Length == 1)
        {
            await ActivateAsync(selected[0]);
            return;
        }
        // Multi-selection: unload archive folders, open the first non-archive if no archives selected.
        var archives = selected.OfType<FolderNode>().Where(node => node.IsArchive).ToArray();
        if (archives.Length > 0)
        {
            await UnloadSelectedBrowseArchivesAsync();
            return;
        }
        if (selected[0] is BrowserItem first)
            await ActivateAsync(first);
    }

    private async Task UnloadSelectedBrowseArchivesAsync()
    {
        var archives = AssetList.SelectedItems.Cast<BrowserItem>()
            .OfType<FolderNode>()
            .Where(node => node.IsArchive)
            .SelectMany(node => node.MountedArchivePaths)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (archives.Length == 0) return;
        foreach (var path in archives)
            if (!await UnloadAsync(path))
                return;
    }

    private async Task ActivateAsync(BrowserItem item)
    {
        if (_operation is not null) return;
        if (item is FolderNode folder)
        {
            Navigation.SelectedItem = FolderTab;
            BrowseFolder(folder);
            return;
        }
        if (item is not MountedAsset asset) return;
        var key = (asset.ArchivePath, asset.Row.Number);
        if (_views.TryGetValue(key, out var existing))
        {
            Documents.SelectedItem = existing;
            return;
        }
        await RunAsync($"Decoding {asset.Name}…", async (progress, token) =>
        {
            var preview = await _codec.PreviewAsync(asset.ArchivePath, asset.Row.Number, progress, token);
            var (hex, prefix) = await Library.FormatHexAsync(_codec.RawFile, token);
            var pseudocode = BinaryPseudocode.RecognizesHeader(prefix)
                ? await Task.Run(() => BinaryPseudocode.TryRead(_codec.RawFile), token)
                : null;
            token.ThrowIfCancellationRequested();

            var directory = Path.Combine(_codec.ScratchDirectory, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                File.Move(_codec.RawFile, Path.Combine(directory, "asset.bin"));
                if (preview.Conversion is ".png" or ".obj")
                    File.Move(_codec.ConvertedFile, Path.Combine(directory, "converted.bin"));
                var view = new AssetView(asset, preview, directory, hex, pseudocode, _python, _xml, _json, _hlsl, _pseudocode,
                    _settings.ShowSourceLineNumbers, _settings.OpenPseudocodeByDefault);
                view.ExportRequested += ExportRequested;
                view.PrepareAudioRequested += PrepareAudioAsync;
                if (view.IsAnimation)
                {
                    AnimationModelPreview? animation = null;
                    string? error = null;
                    try
                    {
                        animation = await _codec.AnimationAsync(asset.ArchivePath, asset.Row.Number, 0, progress, token);
                    }
                    catch (InvalidDataException ex)
                    {
                        error = ex.Message;
                    }
                    view.SetAnimation(animation, error, index => LoadAnimationModelAsync(asset, index));
                }
                else if (preview.Conversion == ".obj")
                {
                    try
                    {
                        if (await _codec.MeshAsync(asset.ArchivePath, asset.Row.Number, progress, token) is { } model)
                            view.SetTexturedModel(model);
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException)
                    {
                        // Keep the OBJ preview available when the material data cannot be read.
                        Debug.WriteLine(ex.Message);
                    }
                }
                AddView(key, view);
            }
            catch
            {
                DeleteViewFiles(directory);
                throw;
            }
            return "Ready";
        });
    }

    private async Task<AnimationModelPreview?> LoadAnimationModelAsync(MountedAsset asset, int index)
    {
        AnimationModelPreview? result = null;
        await RunAsync("Loading animation model…", async (progress, token) =>
        {
            result = await _codec.AnimationAsync(asset.ArchivePath, asset.Row.Number, index, progress, token);
            return "Animation model ready.";
        });
        return result;
    }

    private void AddView((string Path, int Number) key, AssetView view)
    {
        var name = view.Asset.Name;
        var tab = new TabItem
        {
            Content = view,
            Style = (Style)FindResource("DocumentTabStyle"),
            ToolTip = name,
        };
        tab.PreviewMouseDown += (_, e) =>
        {
            if (e.ChangedButton != MouseButton.Middle) return;
            e.Handled = true;
            CloseView(tab);
        };
        System.Windows.Automation.AutomationProperties.SetName(tab, name);
        var header = new StackPanel { Orientation = Orientation.Horizontal };
        var iconKey = view.IsScript ? "PythonIcon"
            : view.IsXml ? "XmlIcon"
            : view.IsJson ? "JsonIcon"
            : view.IsPicture ? "PictureIcon"
            : view.IsMesh ? "MeshIcon"
            : view.IsAnimation ? "AnimationIcon"
            : view.IsAudio ? "AudioIcon"
            : null;
        if (iconKey is not null)
        {
            header.Children.Add(new Image
            {
                Source = (ImageSource)FindResource(iconKey),
                Width = 16,
                Height = 16,
                Margin = new(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center,
            });
        }
        header.Children.Add(new TextBlock
        {
            Text = name, MaxWidth = 190, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        });
        var close = new Button
        {
            Content = "×",
            BorderThickness = new(0),
            Padding = new(5, 0, 5, 1),
            Margin = new(7, 0, 0, 0),
            ToolTip = "Close view",
        };
        System.Windows.Automation.AutomationProperties.SetName(close, $"Close {name}");
        close.Click += (_, _) => CloseView(tab);
        header.Children.Add(close);
        tab.Header = header;
        _views.Add(key, tab);
        Documents.Items.Add(tab);
        Documents.SelectedItem = tab;
    }

    private void CloseView(TabItem tab)
    {
        if (tab.Content is not AssetView view) return;
        view.CloseAudio();
        if (Documents.SelectedItem == tab) Documents.SelectedItem = BrowseTab;
        Documents.Items.Remove(tab);
        _views.Remove((view.Asset.ArchivePath, view.Asset.Row.Number));
        DeleteViewFiles(view.DirectoryPath);
    }

    private static void DeleteViewFiles(string directory)
    {
        try { Directory.Delete(directory, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private async void ExportRequested(AssetView view, bool converted) => await ExportViewAsync(view, converted);

    private async Task ExportViewAsync(AssetView view, bool converted)
    {
        if (_operation is not null) return;
        var asset = view.Asset;
        var preview = view.Preview;
        await RunAsync("Exporting asset…", async (progress, token) =>
        {
            var export = converted
                ? new AssetExport(Path.ChangeExtension(AssetExport.FileName(asset, preview.Name), preview.Conversion), view.ConvertedFile)
                : AssetExport.FromPreview(asset, preview, view.RawFile);
            var destination = ChooseExportPath(export.Name);
            if (destination is null) return "Export cancelled.";

            if (converted && view.HasAudioConversion)
                await EnsureAudioConversionAsync(view, progress, token);
            await Library.SaveExportAsync(export, destination, overwrite: true, token,
                ProtectedExportDirectories([Path.GetDirectoryName(asset.ArchivePath)]));
            return $"Exported {Path.GetFileName(destination)}";
        }, showProgress: false);
    }

    private async Task<string?> PrepareAudioAsync(AssetView view)
    {
        if (File.Exists(view.ConvertedFile)) return view.ConvertedFile;

        var ready = await RunAsync($"Preparing {view.Asset.Name}…", async (progress, token) =>
        {
            await EnsureAudioConversionAsync(view, progress, token);
            return "Ready";
        });
        return ready ? view.ConvertedFile : null;
    }

    private async Task EnsureAudioConversionAsync(AssetView view, IProgress<CodecProgress> progress, CancellationToken token)
    {
        if (File.Exists(view.ConvertedFile)) return;
        await _codec.PreviewAsync(view.Asset.ArchivePath, view.Asset.Row.Number, progress, token);
        await _codec.ConvertAsync(token);
        token.ThrowIfCancellationRequested();
        File.Move(_codec.ConvertedFile, view.ConvertedFile);
    }

    private string? ChooseExportPath(string name)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Export asset", FileName = name, DefaultExt = Path.GetExtension(name),
            InitialDirectory = _settings.ExportDialogDirectory,
        };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    private void ShowArchivesClicked(object sender, RoutedEventArgs e) => Navigation.SelectedItem = ArchiveTab;

    private void ShowChangeTrackerClicked(object sender, RoutedEventArgs e)
    {
        if (_install is { } install && _operation is null)
            new UpdateTrackerWindow(install, _codec) { Owner = this }.ShowDialog();
    }

    private void ShowPackagesClicked(object sender, RoutedEventArgs e) => Navigation.SelectedItem = PackageTab;

    private async void GoToPathClicked(object sender, RoutedEventArgs e)
    {
        var dialog = new GoToPathWindow(FindBrowserPath) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Destination is not { } target) return;

        Navigation.SelectedItem = FolderTab;
        BrowseFolder(target.Folder);
        if (target.Asset is not null) await ActivateAsync(target.Asset);
    }

    private (FolderNode Folder, MountedAsset? Asset)? FindBrowserPath(string path)
    {
        path = path.Trim();
        if (path.Length == 0) return null;
        var segments = path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        var folder = _library.Root;
        int start = segments.Length > 0 && segments[0].Equals(folder.Name, StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        for (int i = start; i < segments.Length; i++)
        {
            var next = folder.Find(segments[i]);
            if (next is not null)
            {
                folder = next;
                continue;
            }

            if (i != segments.Length - 1) return null;
            var asset = folder.Assets.FirstOrDefault(entry => entry.Name.Equals(segments[i], StringComparison.OrdinalIgnoreCase));
            return asset is null ? null : (folder, asset);
        }
        return (folder, null);
    }
    private void ShowBrowseClicked(object sender, RoutedEventArgs e) => Documents.SelectedItem = BrowseTab;

    private void CloseAssetMenuClicked(object sender, RoutedEventArgs e)
    {
        if (Documents.SelectedItem is TabItem { Content: AssetView } tab)
            CloseView(tab);
    }

    private void AboutClicked(object sender, RoutedEventArgs e)
    {
        new AboutWindow { Owner = this }.ShowDialog();
    }

    private void OpenSettingsClicked(object sender, RoutedEventArgs e) =>
        new SettingsWindow(_settings, SavePreferences, RemoveInstall, _codec.ClearCache) { Owner = this }.ShowDialog();

    private string? SavePreferences(string? exportDirectory, bool showSourceLineNumbers, bool openPseudocodeByDefault)
    {
        var error = SaveSettings(_settings with
        {
            ExportDirectory = exportDirectory,
            ShowSourceLineNumbers = showSourceLineNumbers,
            OpenPseudocodeByDefault = openPseudocodeByDefault,
        });
        if (error is not null) return error;

        foreach (var tab in _views.Values)
            if (tab.Content is AssetView view) view.SetSourceLineNumbers(showSourceLineNumbers);
        return null;
    }

    private string? RemoveInstall(string directory)
    {
        var updated = _settings.Remove(directory);
        var error = SaveSettings(updated);
        if (error is not null) return error;

        if (directory.Equals(_install, StringComparison.OrdinalIgnoreCase)
            && (updated.AvailableInstall() is not { } next || !SetInstall(next)))
            ApplyInstall(null, []);
        RefreshSavedGames();
        return null;
    }

    private string? SaveSettings(InstallSettings updated)
    {
        try { updated.Save(InstallSettings.FilePath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"Could not save settings.json. {ex.Message}";
        }

        _settings = updated;
        return null;
    }

    private async Task<bool> RunAsync(string title, Func<IProgress<CodecProgress>, CancellationToken, Task<string>> work,
        bool showProgress = true)
    {
        if (_operation is not null) return false;
        using var cancellation = new CancellationTokenSource();
        _operation = cancellation;
        SetEnabled(false);
        Status.Text = title;
        Status.ToolTip = null;
        _stage = "";
        Progress.IsIndeterminate = true;
        Progress.Visibility = showProgress ? Visibility.Visible : Visibility.Collapsed;
        _elapsed.Restart();
        if (showProgress)
        {
            UpdateProgress();
            _progressClock.Start();
        }
        var progress = new Progress<CodecProgress>(message =>
        {
            if (_operation != cancellation || cancellation.IsCancellationRequested) return;
            _stage = message.Total > 0 ? $"{message.Stage} ({message.Done:N0}/{message.Total:N0})" : message.Stage;
            Progress.IsIndeterminate = message.Total <= 0;
            if (message.Total > 0)
            {
                Progress.Maximum = message.Total;
                Progress.Value = message.Done;
            }
            UpdateProgress();
        });
        try
        {
            Status.Text = await work(progress, cancellation.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            Status.Text = "Cancelled.";
        }
        catch (Exception ex)
        {
            Status.Text = ex.Message;
        }
        finally
        {
            _operation = null;
            StopStatusFlash();
            _progressClock.Stop();
            _elapsed.Stop();
            Progress.Visibility = Visibility.Collapsed;
            ProgressDetail.Text = "";
            ProgressTime.Text = "";
            SetEnabled(true);
        }
        return false;
    }

    private void UpdateProgress()
    {
        ProgressDetail.Text = _stage.Length > 0 ? _stage + " · " : "";
        var elapsed = _elapsed.Elapsed;
        ProgressTime.Text = $"{(int)elapsed.TotalMinutes}:{elapsed.Seconds:00}";
    }

    private void SetEnabled(bool ready)
    {
        // Navigation stays enabled while an operation runs, but the archive list itself locks:
        // its selection must not change mid-load.
        Navigation.IsEnabled = true;
        Archives.IsEnabled = ready;
        AssetList.IsEnabled = ready;
        Documents.IsEnabled = TopMenu.IsEnabled = ready;
        LoadAllMenuItem.IsEnabled = ready && _archives.Count > 0;
        ChangeTrackerMenuItem.IsEnabled = ready && _install is not null;
    }

    private void Documents_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, Documents)) return;
        if (e.RemovedItems.Count > 0 && e.RemovedItems[0] is TabItem removed
            && (e.AddedItems.Count == 0 || !ReferenceEquals(removed, e.AddedItems[0])))
            _previousDocument = removed;
        if (AssetProperties is null) return;

        var assetView = (Documents.SelectedItem as TabItem)?.Content as AssetView;
        CloseAssetMenuItem.IsEnabled = assetView is not null;
        AssetProperties.ShowAsset(assetView?.Asset, assetView?.Preview);
    }
}
