using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace NXModel;

public partial class AnimationPreview : UserControl
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly Stopwatch _clock = new();
    private Func<int, Task<AnimationModelPreview?>>? _loadModel;
    private AnimatedMesh? _mesh;
    private bool _playing;
    private bool _updatingTimeline;
    private double _startSeconds;
    private int _model;

    public AnimationPreview()
    {
        InitializeComponent();
        _timer.Tick += (_, _) => Advance();
    }

    internal void ShowUnavailable(string message) => Message.Text = message;

    internal void Open(AnimationModelPreview preview, Func<int, Task<AnimationModelPreview?>> loadModel)
    {
        _mesh = preview.Mesh;
        Mesh.Open(preview.Mesh);
        TexturePicker.Open(preview.Materials, Mesh);
        var choices = preview.Models.Select(path => new ModelChoice(Path.GetFileName(path), path)).ToArray();
        var duplicates = choices.GroupBy(choice => choice.Name, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Models.ItemsSource = choices.Select(choice => duplicates.Contains(choice.Name) ? choice with { Name = choice.Path } : choice);
        Models.SelectedIndex = 0;
        Models.Visibility = choices.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        SingleModel.Visibility = choices.Length == 1 ? Visibility.Visible : Visibility.Collapsed;
        SingleModel.Text = choices[0].Name;
        SingleModel.ToolTip = choices[0].Path;
        _loadModel = loadModel;
        Timeline.Maximum = preview.Mesh.Duration;
        Timeline.IsEnabled = PlayPause.IsEnabled = preview.Mesh.Duration > 0;
        Playback.Visibility = Visibility.Visible;
        Message.Visibility = Visibility.Collapsed;
        Seek(0);
        SetPlaying(preview.Mesh.Duration > 0);
    }

    private async void ModelChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadModel is null || Models.SelectedIndex < 0 || Models.SelectedIndex == _model) return;
        int next = Models.SelectedIndex;
        bool resume = _playing;
        SetPlaying(false);
        Models.IsEnabled = false;
        try
        {
            if (await _loadModel(next) is { } model)
            {
                _model = next;
                _mesh = model.Mesh;
                Mesh.Open(model.Mesh);
                TexturePicker.Open(model.Materials, Mesh);
                Timeline.Maximum = model.Mesh.Duration;
                Seek(Math.Min(Timeline.Value, model.Mesh.Duration));
            }
            else
            {
                Models.SelectedIndex = _model;
            }
        }
        finally
        {
            Models.IsEnabled = true;
            SetPlaying(resume);
        }
    }

    private void VisibilityChanged(object sender, DependencyPropertyChangedEventArgs e) => UpdateTimer();

    private void TogglePlayback(object sender, RoutedEventArgs e) => SetPlaying(!_playing);

    private void ResetPlayback(object sender, RoutedEventArgs e)
    {
        SetPlaying(false);
        Mesh.ResetCamera();
        Seek(0);
    }

    private void SetPlaying(bool playing)
    {
        _playing = playing;
        PlayPause.Content = playing ? "Pause" : "Play";
        UpdateTimer();
    }

    private void UpdateTimer()
    {
        if (_playing && IsVisible)
        {
            if (_timer.IsEnabled) return;
            _startSeconds = Timeline.Value;
            _clock.Restart();
            _timer.Start();
        }
        else
        {
            _timer.Stop();
            _clock.Stop();
        }
    }

    private void TimelineChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingTimeline || _mesh is null) return;
        _startSeconds = e.NewValue;
        if (_timer.IsEnabled) _clock.Restart();
        Seek(e.NewValue);
    }

    private void Advance()
    {
        if (_mesh is { Duration: > 0 } mesh)
            Seek((_startSeconds + _clock.Elapsed.TotalSeconds) % mesh.Duration);
    }

    private void Seek(double seconds)
    {
        _updatingTimeline = true;
        Timeline.Value = seconds;
        _updatingTimeline = false;
        Mesh.Seek(seconds);
        Time.Text = $"{seconds:0.00} / {Timeline.Maximum:0.00} s";
    }

    private sealed record ModelChoice(string Name, string Path);
}
