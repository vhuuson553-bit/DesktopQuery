using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;

namespace DesktopSearch;

public sealed class MatchTitle : TextBlock
{
    public static readonly DependencyProperty MatchProperty = DependencyProperty.Register(
        nameof(Match), typeof(MatchText), typeof(MatchTitle),
        new PropertyMetadata(null, (target, args) => ((MatchTitle)target).Render(args.NewValue as MatchText)));

    internal MatchText? Match
    {
        get => (MatchText?)GetValue(MatchProperty);
        set => SetValue(MatchProperty, value);
    }

    private void Render(MatchText? match)
    {
        Inlines.Clear();
        if (match is null)
            return;

        var offset = 0;
        foreach (var span in match.Spans)
        {
            if (offset < span.Start)
                Inlines.Add(new Run(match.Text[offset..span.Start]));

            var highlight = new Run(match.Text.Substring(span.Start, span.Length));
            highlight.SetResourceReference(TextElement.BackgroundProperty, "AccentSoft");
            highlight.SetResourceReference(TextElement.ForegroundProperty, "Accent");
            Inlines.Add(highlight);
            offset = span.Start + span.Length;
        }

        if (offset < match.Text.Length)
            Inlines.Add(new Run(match.Text[offset..]));
    }
}
