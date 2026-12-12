using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace NXModel;

public partial class UpdateTrackerWindow : Window
{
    private const string AllArchives = "All archives";
    private readonly UpdateHistory _history;
    private readonly DispatcherTimer _searchTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private CancellationTokenSource? _work;
    private bool _updatingSnapshots;
    private bool _closeWhenDone;
    private AssetChange[]? _changes;

    internal UpdateTrackerWindow(string install, CodecClient codec)
    {
        _history = new(install, codec);
        InitializeComponent();
        InstallName.Text = new DirectoryInfo(install).Name;
        InstallName.ToolTip = install;
        _searchTimer.Tick += (_, _) =>
        {
            _searchTimer.Stop();
            ApplyFilter();
        };
    }

    private async void WindowLoaded(object sender, RoutedEventArgs e)
    {
        if (await RunAsync("Reading snapshots…", async (_, _) => SetSnapshots(await Task.Run(_history.ReadSnapshots))))
            await CompareAsync();
    }

    private void SetSnapshots(UpdateSnapshot[] snapshots)
    {
        _updatingSnapshots = true;
        From.ItemsSource = To.ItemsSource = snapshots.Select((snapshot, i) =>
            new SnapshotChoice(snapshot, $"#{i + 1}  {snapshot.Label}")).ToArray();
        From.SelectedIndex = snapshots.Length > 1 ? snapshots.Length - 2 : -1;
        To.SelectedIndex = snapshots.Length - 1;
        ComparisonControls.Visibility = snapshots.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        _updatingSnapshots = false;
        ShowEmpty(snapshots.Length switch
        {
            0 => "Capture a snapshot before the game updates. Tracker saves asset versions to compare later.",
            1 => "Capture another snapshot after the game updates to see what changed.",
            _ => null
        });
        Status.Text = snapshots.Length == 1 ? $"Baseline saved · {snapshots[0].Label}" : "";
    }

    private async void CaptureClicked(object sender, RoutedEventArgs e)
    {
        UpdateSnapshot? captured = null;
        var saved = await RunAsync("Capturing asset versions…", async (progress, token) =>
        {
            captured = await Task.Run(() => _history.CaptureAsync(progress, token), token);
            if (captured is not null)
                SetSnapshots(await Task.Run(_history.ReadSnapshots, token));
        });
        if (!saved) return;
        if (captured is null)
            Status.Text = "The installation matches the latest snapshot.";
        else
            await CompareAsync();
    }

    private async void SnapshotChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_updatingSnapshots && IsLoaded) await CompareAsync();
    }

    private async Task CompareAsync()
    {
        if (_work is not null || From.SelectedItem is not SnapshotChoice from || To.SelectedItem is not SnapshotChoice to)
            return;
        _changes = null;
        Changes.ItemsSource = null;
        ShowEmpty(null);
        ResultsToolbar.Visibility = Visibility.Collapsed;
        if (ReferenceEquals(from, to))
        {
            ShowEmpty("Choose different snapshots to compare.");
            Status.Text = "";
            return;
        }
        if (await RunAsync("Comparing archive snapshots…", async (_, token) =>
            _changes = await Task.Run(() => _history.Compare(from.Snapshot, to.Snapshot, token), token)))
        {
            RefreshArchives();
            ApplyFilter();
        }
    }

    private void RefreshArchives()
    {
        var selected = ArchiveFilter.SelectedItem as string;
        var archives = _changes!.Select(change => change.Archive)
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .Prepend(AllArchives).ToArray();
        ArchiveFilter.ItemsSource = archives;
        ArchiveFilter.SelectedItem = archives.FirstOrDefault(name => name.Equals(selected, StringComparison.OrdinalIgnoreCase))
            ?? AllArchives;
        _searchTimer.Stop();
    }

    private void SearchChanged(object sender, TextChangedEventArgs e) => ScheduleFilter();

    private void FilterChanged(object sender, SelectionChangedEventArgs e) => ScheduleFilter();

    private void ScheduleFilter()
    {
        if (!IsLoaded) return;
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    private void ClearFiltersClicked(object sender, RoutedEventArgs e)
    {
        Search.Clear();
        ArchiveFilter.SelectedIndex = 0;
        Kind.SelectedIndex = 0;
        _searchTimer.Stop();
        ApplyFilter();
        Search.Focus();
    }

    private void ApplyFilter()
    {
        if (_work is not null || _changes is null) return;
        var query = Search.Text.Trim();
        var kind = (Kind.SelectedItem as ComboBoxItem)?.Content?.ToString();
        var archive = ArchiveFilter.SelectedItem as string;
        var filtered = _changes.Where(change =>
            (kind == "All changes" || change.Kind.ToString() == kind) &&
            (archive == AllArchives || change.Archive.Equals(archive, StringComparison.OrdinalIgnoreCase)) &&
            (change.Path.Contains(query, StringComparison.OrdinalIgnoreCase)
             || change.Archive.Contains(query, StringComparison.OrdinalIgnoreCase)
             || change.Before?.Digest?.Contains(query, StringComparison.OrdinalIgnoreCase) == true
             || change.After?.Digest?.Contains(query, StringComparison.OrdinalIgnoreCase) == true)).ToArray();
        var selected = Changes.SelectedItem as AssetChange;
        Changes.ItemsSource = filtered;
        Changes.SelectedItem = selected is not null && filtered.Contains(selected) ? selected : filtered.FirstOrDefault();
        ResultsToolbar.Visibility = _changes.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearFilters.IsEnabled = query.Length > 0 || Kind.SelectedIndex > 0 || ArchiveFilter.SelectedIndex > 0;
        ShowEmpty(_changes.Length == 0 ? "No asset changes between these snapshots."
            : filtered.Length == 0 ? "No changes match your filters." : null);
        var counts = _changes.GroupBy(change => change.Kind).OrderBy(group => group.Key)
            .Select(group => $"{group.Count():N0} {group.Key.ToString().ToLowerInvariant()}");
        Status.Text = string.Join(" · ", counts);
        if (ClearFilters.IsEnabled)
            Status.Text += $"    |    {filtered.Length:N0} shown";
    }

    private void ShowEmpty(string? message)
    {
        EmptyMessage.Text = message;
        EmptyMessage.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ChangeSelected(object sender, SelectionChangedEventArgs e)
    {
        ViewDiff.IsEnabled = _work is null && Changes.SelectedItem is AssetChange;
        if (Changes.SelectedItem is AssetChange change)
        {
            Details.Text = $"{change.Path}\nBefore  {change.Before?.Digest ?? "—"}\nAfter   {change.After?.Digest ?? "—"}";
            DetailsPanel.Visibility = Visibility.Visible;
        }
        else
        {
            DetailsPanel.Visibility = Visibility.Collapsed;
        }
    }

    private void ViewDiffClicked(object sender, RoutedEventArgs e) => OpenDiff();

    private void ChangeActivated(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left
            && Changes.ContainerFromElement(e.OriginalSource as DependencyObject) is DataGridRow)
            OpenDiff();
    }

    private void OpenDiff()
    {
        if (_work is null && Changes.SelectedItem is AssetChange change)
            new AssetDiffWindow(_history, change) { Owner = this }.ShowDialog();
    }

    private async Task<bool> RunAsync(string title, Func<IProgress<CodecProgress>, CancellationToken, Task> work)
    {
        if (_work is not null) return false;
        using var token = new CancellationTokenSource();
        _work = token;
        Capture.IsEnabled = ComparisonControls.IsEnabled = Search.IsEnabled = Kind.IsEnabled = ArchiveFilter.IsEnabled = false;
        ClearFilters.IsEnabled = false;
        ViewDiff.IsEnabled = false;
        CancelWork.IsEnabled = true;
        CancelWork.Visibility = Progress.Visibility = Visibility.Visible;
        Progress.IsIndeterminate = true;
        Status.Text = title;
        var progress = new Progress<CodecProgress>(update =>
        {
            if (_work != token || token.IsCancellationRequested) return;
            Status.Text = update.Total > 0 ? $"{update.Stage} · {update.Done:N0}/{update.Total:N0}" : update.Stage;
            Progress.IsIndeterminate = update.Total <= 0;
            if (update.Total > 0)
            {
                Progress.Maximum = update.Total;
                Progress.Value = update.Done;
            }
        });
        try
        {
            await work(progress, token.Token);
            return !_closeWhenDone;
        }
        catch (OperationCanceledException)
        {
            Status.Text = "Cancelled.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or InvalidOperationException or System.Text.Json.JsonException or ArgumentException)
        {
            Status.Text = ex.Message;
        }
        finally
        {
            _work = null;
            Capture.IsEnabled = ComparisonControls.IsEnabled = Search.IsEnabled = Kind.IsEnabled = ArchiveFilter.IsEnabled = true;
            ClearFilters.IsEnabled = Search.Text.Trim().Length > 0 || Kind.SelectedIndex > 0 || ArchiveFilter.SelectedIndex > 0;
            ViewDiff.IsEnabled = Changes.SelectedItem is AssetChange;
            CancelWork.Visibility = Progress.Visibility = Visibility.Collapsed;
            if (_closeWhenDone) Close();
        }
        return false;
    }

    private void CancelClicked(object sender, RoutedEventArgs e) => Cancel();

    private void Cancel()
    {
        _work?.Cancel();
        CancelWork.IsEnabled = false;
        Status.Text = "Cancelling…";
    }

    private void KeyPressed(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control &&
            ResultsToolbar.IsVisible && Search.IsEnabled)
        {
            Search.Focus();
            Search.SelectAll();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Enter && Changes.IsKeyboardFocusWithin && ViewDiff.IsEnabled)
        {
            e.Handled = true;
            OpenDiff();
            return;
        }
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        if (_work is null) Close();
        else Cancel();
    }

    private void WindowClosing(object? sender, CancelEventArgs e)
    {
        if (_work is null)
        {
            _searchTimer.Stop();
            return;
        }
        _closeWhenDone = true;
        e.Cancel = true;
        Cancel();
    }

    private sealed record SnapshotChoice(UpdateSnapshot Snapshot, string Label);
}
