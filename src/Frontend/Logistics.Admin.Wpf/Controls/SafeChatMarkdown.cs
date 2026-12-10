using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace Logistics.Admin.Wpf.Controls;

// Deliberately small, read-only Markdown surface. No HTML/XAML parser, navigation or model-created controls.
public sealed class SafeChatMarkdown : ContentControl
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(nameof(Text), typeof(string), typeof(SafeChatMarkdown),
        new PropertyMetadata("", (owner, _) => ((SafeChatMarkdown)owner).Render()));
    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public SafeChatMarkdown() { Focusable = false; HorizontalContentAlignment = HorizontalAlignment.Stretch; }
    private static readonly Regex Separator = new(@"^\s*\|?\s*:?-{3,}:?\s*(\|\s*:?-{3,}:?\s*)+\|?\s*$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly Regex Inline = new(@"(\*\*[^*\n]+\*\*|`[^`\n]+`|\[[^\]\n]+\]\([^\)\n]+\))", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private void Render()
    {
        try { RenderCore(); }
        catch (RegexMatchTimeoutException)
        {
            var text = Text ?? "";
            Content = new TextBlock { Text = text[..Math.Min(text.Length, 16000)], TextWrapping = TextWrapping.Wrap, LineHeight = 22 };
        }
    }
    private void RenderCore()
    {
        var root = new StackPanel();
        var text = Text ?? ""; if (text.Length > 16000) text = text[..16000];
        var lines = text.Replace("\r\n", "\n").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.StartsWith("```", StringComparison.Ordinal))
            {
                var code = new List<string>();
                while (++i < lines.Length && !lines[i].StartsWith("```", StringComparison.Ordinal)) code.Add(lines[i]);
                root.Children.Add(new Border { Background = new SolidColorBrush(Color.FromRgb(244, 246, 250)), CornerRadius = new(6), Padding = new(8), Margin = new(0, 5, 0, 8),
                    Child = new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                        Content = new TextBlock { Text = string.Join("\n", code), FontFamily = new("Consolas"), FontSize = 12 } } });
                continue;
            }
            if (i + 1 < lines.Length && line.Contains('|') && Separator.IsMatch(lines[i + 1]))
            {
                var rows = new List<string[]> { Cells(line) }; i++;
                while (i + 1 < lines.Length && lines[i + 1].Contains('|') && rows.Count < 100) rows.Add(Cells(lines[++i]));
                root.Children.Add(Table(rows)); continue;
            }
            if (string.IsNullOrWhiteSpace(line)) { root.Children.Add(new Border { Height = 7 }); continue; }
            var heading = line.TakeWhile(c => c == '#').Count();
            var bullet = line.TrimStart().StartsWith("- ") || line.TrimStart().StartsWith("* ");
            var block = new TextBlock { TextWrapping = TextWrapping.Wrap, LineHeight = 22, Margin = new(0, 0, 0, 3) };
            if (heading is >= 1 and <= 4 && line.Length > heading && line[heading] == ' ')
            { line = line[(heading + 1)..]; block.FontSize = heading == 1 ? 17 : 15; block.FontWeight = FontWeights.SemiBold; block.Margin = new(0, 7, 0, 5); }
            if (bullet) { line = "• " + line.TrimStart()[2..]; block.Margin = new(6, 0, 0, 3); }
            AddInlines(block, line); root.Children.Add(block);
        }
        Content = root;
    }
    private static string[] Cells(string line) => line.Trim().Trim('|').Split('|').Take(12).Select(s => s.Trim()).ToArray();
    private static void AddInlines(TextBlock block, string text)
    {
        text = text.Replace(@"$\rightarrow$", "→").Replace(@"$\to$", "→")
            .Replace(@"\(\rightarrow\)", "→").Replace(@"\(\to\)", "→");
        foreach (var part in Inline.Split(text))
        {
            if (part.StartsWith("**") && part.EndsWith("**") && part.Length > 4) block.Inlines.Add(new Bold(new Run(part[2..^2])));
            else if (part.StartsWith('`') && part.EndsWith('`') && part.Length > 2)
                block.Inlines.Add(new Run(part[1..^1]) { FontFamily = new("Consolas"), Background = new SolidColorBrush(Color.FromRgb(240, 243, 250)) });
            else if (part.StartsWith('[') && part.Contains("]("))
                block.Inlines.Add(new Run(part[1..part.IndexOf("](", StringComparison.Ordinal)] + " (liên kết dạng văn bản)"));
            else block.Inlines.Add(new Run(part));
        }
    }
    private static ScrollViewer Table(IReadOnlyList<string[]> rows)
    {
        var grid = new Grid { HorizontalAlignment = HorizontalAlignment.Left };
        var columns = rows.Max(r => r.Length);
        for (var c = 0; c < columns; c++) grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        for (var r = 0; r < rows.Count; r++)
        {
            grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            for (var c = 0; c < columns; c++)
            {
                var label = new TextBlock { TextWrapping = TextWrapping.Wrap, MinWidth = 80, MaxWidth = 210, FontSize = 12.5, LineHeight = 19 };
                AddInlines(label, c < rows[r].Length ? rows[r][c] : "");
                if (r == 0) label.FontWeight = FontWeights.SemiBold;
                var cell = new Border { Padding = new(8), BorderThickness = new(0, 0, 1, 1), BorderBrush = new SolidColorBrush(Color.FromRgb(224, 230, 240)),
                    Background = new SolidColorBrush(r == 0 ? Color.FromRgb(239, 243, 252) : Colors.White), Child = label };
                Grid.SetRow(cell, r); Grid.SetColumn(cell, c); grid.Children.Add(cell);
            }
        }
        return new ScrollViewer { Content = grid, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Margin = new(0, 5, 0, 8), CanContentScroll = false };
    }
}
