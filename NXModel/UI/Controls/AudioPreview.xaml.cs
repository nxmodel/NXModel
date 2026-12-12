using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NAudio;
using NAudio.Vorbis;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace NXModel;

public partial class AudioPreview : UserControl
{
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private Func<Task<string?>>? _prepareFile;
    private string? _format;
    private WaveStream? _reader;
    private WaveOutEvent? _output;
    private VolumeSampleProvider? _gain;
    private bool _updatingTimeline;

    public AudioPreview()
    {
        InitializeComponent();
        _clock.Tick += (_, _) => RefreshPosition();
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible && _output?.PlaybackState == PlaybackState.Playing)
                Pause();
        };
    }

    internal void Configure(string format, Func<Task<string?>> prepareFile)
    {
        _format = format;
        _prepareFile = prepareFile;
    }

    internal static WaveStream OpenReader(string path, string format) => format switch
    {
        "wav" => new WaveFileReader(path),
        "mp3" => new Mp3FileReader(path),
        "ogg" => new VorbisWaveReader(path),
        _ => throw new NotSupportedException($"Unsupported audio format: {format}."),
    };

    private async void PlayClicked(object sender, RoutedEventArgs e)
    {
        if (_prepareFile is null) return;
        if (_output?.PlaybackState == PlaybackState.Playing)
        {
            Pause();
            return;
        }

        try
        {
            Message.Text = "";
            if (_output is null)
            {
                PlayButton.IsEnabled = false;
                Message.Text = "Preparing audio…";
                var path = await _prepareFile();
                if (_prepareFile is null) return;
                if (path is null)
                {
                    Message.Text = "Could not prepare audio. See the status bar.";
                    return;
                }

                _reader = OpenReader(path, _format!);
                _gain = new VolumeSampleProvider(_reader.ToSampleProvider()) { Volume = (float)Volume.Value };
                _output = new WaveOutEvent { DesiredLatency = 120 };
                _output.Init(_gain.ToWaveProvider16());
                _output.PlaybackStopped += PlaybackStopped;
                Timeline.Maximum = _reader.TotalTime.TotalSeconds;
                Timeline.IsEnabled = StopButton.IsEnabled = true;
                Message.Text = "";
                RefreshPosition();
            }

            if (!IsVisible) return;
            if (_reader!.Position >= _reader.Length) _reader.Position = 0;
            _output.Play();
            PlayButton.Content = "Pause";
            _clock.Start();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException
                                   or InvalidOperationException or ArgumentException or MmException)
        {
            ReleaseOutput();
            Message.Text = $"Could not play audio. {ex.Message}";
        }
        finally
        {
            PlayButton.IsEnabled = _prepareFile is not null;
        }
    }

    private void Pause()
    {
        _output!.Pause();
        PlaybackPaused();
    }

    private void StopClicked(object sender, RoutedEventArgs e)
    {
        if (_reader is null) return;
        _output?.Stop();
        _reader.Position = 0;
        PlaybackPaused();
    }

    private void PlaybackStopped(object? sender, StoppedEventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => PlaybackStopped(sender, e));
            return;
        }
        if (!ReferenceEquals(sender, _output) || _output?.PlaybackState != PlaybackState.Stopped) return;
        PlaybackPaused();
        if (e.Exception is { } error) Message.Text = $"Playback stopped. {error.Message}";
    }

    private void PlaybackPaused()
    {
        PlayButton.Content = "Play";
        _clock.Stop();
        RefreshPosition();
    }

    private void RefreshPosition()
    {
        if (_reader is null) return;
        var position = _reader.CurrentTime;
        _updatingTimeline = true;
        if (!Timeline.IsMouseCaptureWithin) Timeline.Value = position.TotalSeconds;
        _updatingTimeline = false;
        Time.Text = $"{FormatTime(position)} / {FormatTime(_reader.TotalTime)}";
    }

    private void Seek(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_reader is null || _updatingTimeline) return;
        var lastPosition = Math.Max(0, _reader.TotalTime.TotalSeconds - 0.001);
        _reader.CurrentTime = TimeSpan.FromSeconds(Math.Min(e.NewValue, lastPosition));
        Time.Text = $"{FormatTime(_reader.CurrentTime)} / {FormatTime(_reader.TotalTime)}";
    }

    private void VolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_gain is not null) _gain.Volume = (float)e.NewValue;
    }

    private static string FormatTime(TimeSpan time) => $"{(int)time.TotalMinutes}:{time.Seconds:00}";

    internal void Close()
    {
        _prepareFile = null;
        ReleaseOutput();
    }

    private void ReleaseOutput()
    {
        _clock.Stop();
        if (_output is not null)
        {
            _output.PlaybackStopped -= PlaybackStopped;
            _output.Dispose();
            _output = null;
        }
        _gain = null;
        _reader?.Dispose();
        _reader = null;
        Timeline.IsEnabled = StopButton.IsEnabled = false;
        Timeline.Value = 0;
        Time.Text = "0:00 / –:––";
        PlayButton.Content = "Play";
    }
}
