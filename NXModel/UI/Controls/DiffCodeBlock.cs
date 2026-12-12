using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace NXModel;

public sealed class DiffCodeBlock : TextBlock
{
    public static readonly DependencyProperty LineProperty = DependencyProperty.Register(
        nameof(Line), typeof(TextDiffLine), typeof(DiffCodeBlock), new FrameworkPropertyMetadata(null, Redraw));
    public static readonly DependencyProperty IsBeforeProperty = DependencyProperty.Register(
        nameof(IsBefore), typeof(bool), typeof(DiffCodeBlock), new FrameworkPropertyMetadata(false, Redraw));

    private static readonly Brush RemovedBackground = CreateBrush(0x73, 0x31, 0x38);
    private static readonly Brush RemovedForeground = CreateBrush(0xFF, 0xD5, 0xD7);
    private static readonly Brush AddedBackground = CreateBrush(0x23, 0x58, 0x3D);
    private static readonly Brush AddedForeground = CreateBrush(0xC6, 0xFF, 0xD6);

    public TextDiffLine? Line
    {
        get => (TextDiffLine?)GetValue(LineProperty);
        set => SetValue(LineProperty, value);
    }

    public bool IsBefore
    {
        get => (bool)GetValue(IsBeforeProperty);
        set => SetValue(IsBeforeProperty, value);
    }

    private static void Redraw(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var block = (DiffCodeBlock)sender;
        block.Inlines.Clear();
        if (block.Line is not { } line) return;
        foreach (var span in line.Spans)
        {
            var run = new Run(span.Text);
            if (span.Changed)
            {
                run.Background = block.IsBefore ? RemovedBackground : AddedBackground;
                run.Foreground = block.IsBefore ? RemovedForeground : AddedForeground;
            }
            block.Inlines.Add(run);
        }
    }

    private static Brush CreateBrush(byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
        brush.Freeze();
        return brush;
    }
}
