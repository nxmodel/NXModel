namespace NXModel;

public sealed record TextDiffSpan(string Text, bool Changed);

public sealed record TextDiffLine(int Number, TextDiffSpan[] Spans, bool Changed)
{
    public string Text => string.Concat(Spans.Select(span => span.Text));
}

public sealed record TextDiffRow(TextDiffLine? Before, TextDiffLine? After, int Skipped = 0)
{
    public string? Gap => Skipped > 0 ? $"… {Skipped:N0} unchanged {(Skipped == 1 ? "line" : "lines")} …" : null;
}
