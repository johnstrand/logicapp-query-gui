using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

namespace LogicAppQueryGui.Services;

/// <summary>Builds syntax-highlighted FlowDocuments for JSON payloads with search-term highlighting.</summary>
public static class JsonSyntaxHighlighter
{
    private const int MaxColorizedLength = 250_000;
    private const int MaxMatchHighlights = 500;

    private static readonly SolidColorBrush KeyBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x04, 0x51, 0xA5)));
    private static readonly SolidColorBrush StringBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xA3, 0x15, 0x15)));
    private static readonly SolidColorBrush NumberBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x09, 0x86, 0x58)));
    private static readonly SolidColorBrush KeywordBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x00, 0x00, 0xFF)));
    private static readonly SolidColorBrush PunctuationBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x66, 0x66, 0x66)));
    private static readonly SolidColorBrush DefaultBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x1E, 0x1E, 0x1E)));
    public static readonly SolidColorBrush MatchHighlightBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xFF, 0xF5, 0x9D)));
    public static readonly SolidColorBrush ActiveMatchHighlightBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xFF, 0xB7, 0x4D)));

    private static readonly FontFamily MonoFont = new("Consolas");

    private static SolidColorBrush Freeze(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
    }

    public static FlowDocument BuildDocument(
        string? text,
        string? searchTerm,
        bool matchCase,
        bool wrap,
        out List<TextRange> matchRanges)
    {
        matchRanges = [];
        var doc = new FlowDocument
        {
            FontFamily = MonoFont,
            FontSize = 12,
            PagePadding = new Thickness(4),
            PageWidth = wrap ? double.NaN : 10000
        };

        if (string.IsNullOrEmpty(text))
            return doc;

        var paragraph = new Paragraph { Margin = new Thickness(0) };
        var comparison = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var term = string.IsNullOrEmpty(searchTerm) ? null : searchTerm;

        if (text.Length > MaxColorizedLength || !LooksLikeJson(text))
        {
            AppendWithMatches(paragraph.Inlines, text, DefaultBrush, term, comparison, matchRanges);
            doc.Blocks.Add(paragraph);
            return doc;
        }

        ColorizeJson(paragraph.Inlines, text, term, comparison, matchRanges);
        doc.Blocks.Add(paragraph);
        return doc;
    }

    private static bool LooksLikeJson(string text)
    {
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch)) continue;
            return ch is '{' or '[' or '"';
        }
        return false;
    }

    private static void ColorizeJson(
        InlineCollection inlines,
        string text,
        string? term,
        StringComparison comparison,
        List<TextRange> matchRanges)
    {
        var i = 0;
        var len = text.Length;

        while (i < len)
        {
            var ch = text[i];

            if (char.IsWhiteSpace(ch))
            {
                var start = i;
                while (i < len && char.IsWhiteSpace(text[i]))
                    i++;
                inlines.Add(new Run(text[start..i]));
                continue;
            }

            if (ch == '"')
            {
                var start = i;
                i++;
                while (i < len)
                {
                    if (text[i] == '\\' && i + 1 < len)
                    {
                        i += 2;
                        continue;
                    }
                    if (text[i] == '"')
                    {
                        i++;
                        break;
                    }
                    i++;
                }

                // Look ahead past whitespace for ':' to distinguish property keys from string values.
                var look = i;
                while (look < len && (text[look] == ' ' || text[look] == '\t'))
                    look++;
                var isKey = look < len && text[look] == ':';

                AppendWithMatches(inlines, text[start..i], isKey ? KeyBrush : StringBrush, term, comparison, matchRanges);
                continue;
            }

            if (ch is '{' or '}' or '[' or ']' or ':' or ',')
            {
                var start = i;
                i++;
                while (i < len && text[i] is '{' or '}' or '[' or ']' or ':' or ',')
                    i++;
                AppendWithMatches(inlines, text[start..i], PunctuationBrush, term, comparison, matchRanges);
                continue;
            }

            if (ch == '-' || char.IsAsciiDigit(ch))
            {
                var start = i;
                i++;
                while (i < len && (char.IsAsciiDigit(text[i]) || text[i] is '.' or 'e' or 'E' or '+' or '-'))
                    i++;
                AppendWithMatches(inlines, text[start..i], NumberBrush, term, comparison, matchRanges);
                continue;
            }

            if (MatchKeyword(text, i, "true", out var kwLen) ||
                MatchKeyword(text, i, "false", out kwLen) ||
                MatchKeyword(text, i, "null", out kwLen))
            {
                AppendWithMatches(inlines, text.Substring(i, kwLen), KeywordBrush, term, comparison, matchRanges);
                i += kwLen;
                continue;
            }

            {
                var start = i;
                i++;
                while (i < len && !char.IsWhiteSpace(text[i]) && text[i] is not ('"' or '{' or '}' or '[' or ']' or ':' or ','))
                    i++;
                AppendWithMatches(inlines, text[start..i], DefaultBrush, term, comparison, matchRanges);
            }
        }
    }

    private static bool MatchKeyword(string text, int index, string keyword, out int length)
    {
        length = keyword.Length;
        if (index + length > text.Length) return false;
        if (!text.AsSpan(index, length).Equals(keyword, StringComparison.Ordinal)) return false;
        if (index + length < text.Length && char.IsLetterOrDigit(text[index + length])) return false;
        return true;
    }

    private static void AppendWithMatches(
        InlineCollection inlines,
        string slice,
        Brush foreground,
        string? term,
        StringComparison comparison,
        List<TextRange> matchRanges)
    {
        if (term is null || matchRanges.Count >= MaxMatchHighlights)
        {
            inlines.Add(new Run(slice) { Foreground = foreground });
            return;
        }

        var pos = 0;
        while (pos < slice.Length && matchRanges.Count < MaxMatchHighlights)
        {
            var idx = slice.IndexOf(term, pos, comparison);
            if (idx < 0)
                break;

            if (idx > pos)
                inlines.Add(new Run(slice[pos..idx]) { Foreground = foreground });

            var matchRun = new Run(slice.Substring(idx, term.Length))
            {
                Foreground = foreground,
                Background = MatchHighlightBrush
            };
            inlines.Add(matchRun);
            matchRanges.Add(new TextRange(matchRun.ContentStart, matchRun.ContentEnd));

            pos = idx + term.Length;
        }

        if (pos < slice.Length)
            inlines.Add(new Run(slice[pos..]) { Foreground = foreground });
    }
}
