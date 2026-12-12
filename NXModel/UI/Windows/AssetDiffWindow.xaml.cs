using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Xml;
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Highlighting.Xshd;

namespace NXModel;

public partial class AssetDiffWindow : Window
{
    private readonly UpdateHistory _history;
    private readonly AssetChange _change;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly string _previewDirectory;
    private readonly Dictionary<string, IHighlightingDefinition> _highlighting = new();
    private AssetVersions? _versions;
    private bool _textLoaded;
    private ByteDiffPage? _page;
    private bool _busy;
    private bool _loadedPreviews;

    internal AssetDiffWindow(UpdateHistory history, AssetChange change)
    {
        _history = history;
        _change = change;
        _previewDirectory = Path.Combine(history.PreviewCodec.ScratchDirectory, Guid.NewGuid().ToString("N"));
        InitializeComponent();
        AssetPath.Text = change.Path;
        AssetPath.ToolTip = change.Path;
        using var stream = Application.GetResourceStream(new Uri(
            "/NXModel;component/Resources/Highlighting/AssetDiff.xshd", UriKind.Relative)).Stream;
        using var reader = XmlReader.Create(stream);
        Listing.SyntaxHighlighting = HighlightingLoader.Load(reader, null);
    }

    private async void WindowLoaded(object sender, RoutedEventArgs e) => await ShowPreviewsAsync();

    private async Task ShowPreviewsAsync()
    {
        VersionsBody.Visibility = Visibility.Visible;
        TextRows.Visibility = DiffBody.Visibility = Navigation.Visibility = Visibility.Collapsed;
        Status.Text = "";
        if (_loadedPreviews) return;
        _loadedPreviews = true;
        await Task.WhenAll(LoadPreviewAsync(Before, _change.BeforeArchive, _change.Before, _change.BeforeLibrary, "before"),
            LoadPreviewAsync(After, _change.AfterArchive, _change.After, _change.AfterLibrary, "after"));
    }

    private IHighlightingDefinition Highlight(string syntax)
    {
        if (!_highlighting.TryGetValue(syntax, out var value))
            _highlighting[syntax] = value = MainWindow.LoadHighlighting(syntax + ".xshd");
        return value;
    }

    private static void ShowMessage(ContentControl pane, string message) =>
        pane.Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(10) };

    private async Task LoadPreviewAsync(ContentControl pane, TrackedArchive? archive, TrackedAsset? entry,
        TrackedArchive? library, string side)
    {
        if (archive is null || entry is null)
        {
            ShowMessage(pane, "This asset is absent from this snapshot.");
            return;
        }
        if (entry.Digest is null)
        {
            ShowMessage(pane, "The asset bytes were unavailable when this snapshot was captured.");
            return;
        }

        ShowMessage(pane, "Opening saved preview…");
        var codec = _history.PreviewCodec;
        var asset = _history.SavedVersion(archive, entry, library);
        var directory = Path.Combine(_previewDirectory, side);
        var token = _lifetime.Token;
        var progress = new Progress<CodecProgress>(update =>
        {
            if (!token.IsCancellationRequested && pane.Content is TextBlock message)
                message.Text = update.Total > 0 ? $"{update.Stage} · {update.Done:N0}/{update.Total:N0}" : update.Stage;
        });
        try
        {
            Directory.CreateDirectory(directory);
            var preview = await codec.PreviewSavedAsync(asset, directory, token);
            var raw = Path.Combine(directory, "asset.bin");
            var (hex, prefix) = await Library.FormatHexAsync(raw, token);
            var pseudocode = BinaryPseudocode.RecognizesHeader(prefix)
                ? await Task.Run(() => BinaryPseudocode.TryRead(raw), token) : null;
            token.ThrowIfCancellationRequested();
            var type = Path.GetExtension(entry.Path).TrimStart('.');
            var mounted = new MountedAsset(archive.Name, new AssetRow(0, entry.Path, type, entry.Size, entry.Key, 0, 0, false));
            var view = new AssetView(mounted, preview, directory, hex, pseudocode, Highlight("Python"), Highlight("Xml"),
                Highlight("Json"), Highlight("Hlsl"), Highlight("Pseudocode"), true, false, Highlight("Bytecode"));
            view.PrepareAudioRequested += async _ =>
            {
                try
                {
                    await codec.ConvertSavedAudioAsync(directory, preview.Conversion, token);
                    return view.ConvertedFile;
                }
                catch (OperationCanceledException) { return null; }
            };
            if (view.IsAnimation)
            {
                AnimationModelPreview? animation = null;
                string? error = null;
                try { animation = await codec.AnimateSavedAsync(asset, directory, 0, progress, token); }
                catch (Exception ex) when (ex is IOException or InvalidDataException) { error = ex.Message; }
                token.ThrowIfCancellationRequested();
                view.SetAnimation(animation, error, async index =>
                {
                    try { return await codec.AnimateSavedAsync(asset, directory, index, progress, token); }
                    catch (OperationCanceledException) { return null; }
                    catch (Exception ex) when (ex is IOException or InvalidDataException)
                    {
                        if (VersionsMode.IsChecked == true) Status.Text = ex.Message;
                        return null;
                    }
                });
            }
            else if (preview.Conversion == ".obj")
            {
                try
                {
                    if (await codec.MeshSavedAsync(asset, directory, token) is { } model)
                        view.SetTexturedModel(model);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException)
                {
                    System.Diagnostics.Debug.WriteLine(ex.Message);
                }
            }
            token.ThrowIfCancellationRequested();
            pane.Content = view;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            ShowMessage(pane, ex.Message);
        }
    }

    private void ShowText()
    {
        TextMode.IsChecked = true;
        Navigation.Visibility = Visibility.Collapsed;
        var rows = _versions?.Text;
        TextRows.ItemsSource = rows;
        Status.Text = rows is null ? "Text diff is unavailable for this asset. Open Versions to inspect each preview."
            : rows.Length == 0 ? (_versions?.Decompiled == true ? "No changes in the decompiled Python."
                : "No decoded text changes. Inspect the stored bytes for binary differences.")
            : (_versions?.Decompiled == true ? "Decompiled Python. " : "")
                + "Red marks removed text. Green marks added text.";
    }

    private async Task ShowBytesAsync()
    {
        ByteMode.IsChecked = true;
        Navigation.Visibility = Visibility.Visible;
        _page = null;
        Listing.Clear();
        await FindBytesAsync(forward: true);
    }

    private async Task FindBytesAsync(bool forward)
    {
        if (_busy || _versions is not { } versions) return;
        _busy = true;
        Modes.IsEnabled = Previous.IsEnabled = Next.IsEnabled = false;
        Status.Text = "Finding changed bytes…";
        try
        {
            var token = _lifetime.Token;
            var from = _page?.Offset;
            var result = await Task.Run(() => AssetByteDiff.Find(versions, from, forward, token), token);
            if (token.IsCancellationRequested) return;
            if (result is null)
            {
                Status.Text = from is null ? "The stored bytes match."
                    : forward ? "No later changed bytes." : "No earlier changed bytes.";
                Previous.IsEnabled = forward && from > 0;
                Next.IsEnabled = !forward && _page is { } current && current.Offset + current.Length < current.TotalLength;
                return;
            }
            _page = result;
            Listing.Text = result.Text;
            Listing.ScrollToHome();
            Status.Text = $"Offsets {result.Offset:X8}–{result.Offset + result.Length - 1:X8} · .. unchanged · -- absent";
            Previous.IsEnabled = result.Offset > 0;
            Next.IsEnabled = result.Offset + result.Length < result.TotalLength;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status.Text = ex.Message;
        }
        finally
        {
            _busy = false;
            Modes.IsEnabled = true;
        }
    }

    private async void ModeChanged(object sender, RoutedEventArgs e)
    {
        if (VersionsMode.IsChecked == true)
        {
            await ShowPreviewsAsync();
            return;
        }
        bool showText = TextMode.IsChecked == true;
        VersionsBody.Visibility = Visibility.Collapsed;
        TextRows.Visibility = showText ? Visibility.Visible : Visibility.Collapsed;
        DiffBody.Visibility = showText ? Visibility.Collapsed : Visibility.Visible;
        Navigation.Visibility = Visibility.Collapsed;
        Listing.Clear();
        try
        {
            Modes.IsEnabled = false;
            Status.Text = showText ? "Comparing saved text…" : "Opening saved asset versions…";
            if (_versions is null || (showText && !_textLoaded))
            {
                _versions = await _history.ReadVersionsAsync(_change, showText, _lifetime.Token);
                _textLoaded = showText;
            }
            if (_lifetime.IsCancellationRequested) return;
            if (showText) ShowText();
            else await ShowBytesAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Status.Text = ex.Message;
        }
        finally { Modes.IsEnabled = true; }
    }

    private async void PreviousClicked(object sender, RoutedEventArgs e) => await FindBytesAsync(forward: false);
    private async void NextClicked(object sender, RoutedEventArgs e) => await FindBytesAsync(forward: true);

    private void WindowClosing(object? sender, CancelEventArgs e)
    {
        _lifetime.Cancel();
        (Before.Content as AssetView)?.CloseAudio();
        (After.Content as AssetView)?.CloseAudio();
        try { Directory.Delete(_previewDirectory, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
