using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using SchoolMessenger.Contracts;

namespace SchoolMessenger.Desktop;

public sealed class MessageEditor : RichTextBox
{
    public int MaxLength { get; set; } = 20_000;
    public event Action<string>? PicturePasted;
    public MessageEditor()
    {
        FontFamily = new FontFamily("Malgun Gothic"); FontSize = 16;
        Document = NewDocument(); AcceptsTab = true; IsDocumentEnabled = false;
        DataObject.AddPastingHandler(this, (_, e) =>
        {
            if (!e.DataObject.GetDataPresent(DataFormats.UnicodeText))
            {
                // Pasting from the right-click menu: a picture goes where Ctrl+V would put it.
                e.CancelCommand();
                if (PicturePasted is not null && ClipboardFiles.Picture(e.DataObject) is { } picture) PicturePasted(picture);
                return;
            }
            var text = (string)e.DataObject.GetData(DataFormats.UnicodeText);
            var available = Math.Max(0, MaxLength - Text.Length + Selection.Text.Length);
            if (text.Length > available) text = text[..available];
            e.DataObject = new DataObject(DataFormats.UnicodeText, text);
            // Pasted addresses are linked once the paste has landed.
            Dispatcher.BeginInvoke(LinkAddresses, System.Windows.Threading.DispatcherPriority.Background);
        });
        PreviewTextInput += (_, e) => { if (Text.Length - Selection.Text.Length + e.Text.Length > MaxLength) e.Handled = true; };
        // A web address becomes a link as soon as a space or a new line ends it, the way mail and word processors do.
        PreviewKeyDown += (_, e) => { if (e.Key is Key.Space or Key.Enter && (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) == 0) { LinkAddresses(); LeaveLink(); } };

        PreviewDrop += (_, e) =>
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            e.Handled = true;
            if (e.Data.GetData(DataFormats.UnicodeText) is string text)
            {
                var available = Math.Max(0, MaxLength - Text.Length + Selection.Text.Length);
                Selection.Text = text.Length <= available ? text : text[..available];
            }
        };
    }
    FlowDocument NewDocument() => new() { PagePadding = new Thickness(0), FontFamily = FontFamily, FontSize = FontSize };
    public string Text { get => string.Concat(Formatting.Runs.Select(r => r.Text)); set => Load(value, null); }
    // Addresses written in the text, linked where they stand. Links are only shown here; readers' programs find the same
    // addresses in the words, so nothing about a link is sent.
    public void LinkAddresses()
    {
        for (var guard = 0; guard < 200; guard++)
        {
            var found = false;
            foreach (var run in Document.Blocks.OfType<Paragraph>().SelectMany(p => Runs(p.Inlines)).ToArray())
            {
                var link = SchoolMessenger.Shared.MessageText.Links(run.Text).FirstOrDefault();
                if (link.Target is null) continue;
                var start = run.ContentStart.GetPositionAtOffset(link.Start); var end = run.ContentStart.GetPositionAtOffset(link.Start + link.Length);
                if (start is null || end is null) continue;
                var caret = CaretPosition.GetOffsetToPosition(Document.ContentEnd);
                _ = new Hyperlink(start, end) { NavigateUri = link.Target, ToolTip = link.Target.AbsoluteUri };
                CaretPosition = Document.ContentEnd.GetPositionAtOffset(-caret) ?? CaretPosition;
                found = true; break;
            }
            if (!found) return;
        }
        static IEnumerable<Run> Runs(InlineCollection inlines)
        {
            foreach (var inline in inlines)
                if (inline is Hyperlink) continue;
                else if (inline is Span span) foreach (var run in Runs(span.Inlines)) yield return run;
                else if (inline is Run run) yield return run;
        }
    }
    // Typing on right after a link must not make the link longer.
    void LeaveLink()
    {
        for (var parent = CaretPosition.Parent; parent is Inline inline; parent = inline.Parent)
            if (inline is Hyperlink link && CaretPosition.GetOffsetToPosition(link.ContentEnd) == 0) { CaretPosition = link.ElementEnd; return; }
    }
    // A picture sits in the text where it was pasted. Its file stays on this PC until sending uploads it as an attachment.
    public void InsertPicture(string path)
    {
        if (Picture(path) is not { } picture) return;
        Selection.Text = "";
        var at = CaretPosition.GetInsertionPosition(LogicalDirection.Forward);
        var holder = new InlineUIContainer(picture, at);
        CaretPosition = holder.ElementEnd; Focus();
    }
    static UIElement? Picture(string path)
    {
        if (MessagePictures.FromFile(path) is not { } image) return null;
        var view = new Image { Source = image, Stretch = Stretch.Uniform, Width = Math.Min(420, image.Width), Tag = path, ToolTip = "붙여 넣은 그림 · 보낼 때 첨부로 함께 올라갑니다" };
        RenderOptions.SetBitmapScalingMode(view, BitmapScalingMode.HighQuality);
        return view;
    }
    public string[] PicturePaths => Document.Blocks.OfType<Paragraph>().SelectMany(p => Containers(p.Inlines)).Select(c => (c.Child as FrameworkElement)?.Tag).OfType<string>().ToArray();
    static IEnumerable<InlineUIContainer> Containers(InlineCollection inlines)
    {
        foreach (var inline in inlines)
            if (inline is Span span) foreach (var container in Containers(span.Inlines)) yield return container;
            else if (inline is InlineUIContainer container) yield return container;
    }
    public void Clear() => Text = "";
    public MessageFormat Formatting
    {
        get
        {
            var rows = new List<MessageRun>(); var first = true;
            foreach (var block in Document.Blocks)
            {
                if (!first) rows.Add(new MessageRun("\n")); first = false;
                if (block is Paragraph paragraph) Add(paragraph.Inlines);
                else rows.Add(new MessageRun(new TextRange(block.ContentStart, block.ContentEnd).Text));
            }
            return new MessageFormat(rows.Count == 0 ? [new MessageRun("")] : rows.ToArray());
            void Add(InlineCollection inlines)
            {
                foreach (var inline in inlines)
                {
                    if (inline is Span span) { Add(span.Inlines); continue; }
                    if (inline is InlineUIContainer { Child: FrameworkElement { Tag: string picture } })
                    { rows.Add(new MessageRun(MessageFormatRules.ImageText, inline.FontFamily.Source, inline.FontSize * 72 / 96, Image: picture)); continue; }
                    var text = inline is Run run ? run.Text : inline is LineBreak ? "\n" : "";
                    if (text.Length == 0) continue;
                    var underline = false; var strike = false;
                    for (DependencyObject? parent = inline; parent is Inline ancestor; parent = ancestor.Parent)
                    {
                        // A link's own blue underline is how this editor shows it, not formatting the teacher chose.
                        if (ancestor is Hyperlink) continue;
                        underline |= ancestor.TextDecorations?.Any(d => d.Location == TextDecorationLocation.Underline) == true;
                        strike |= ancestor.TextDecorations?.Any(d => d.Location == TextDecorationLocation.Strikethrough) == true;
                    }
                    string? Color(Brush brush) => brush is SolidColorBrush b ? $"#{b.Color.R:X2}{b.Color.G:X2}{b.Color.B:X2}" : null;
                    var ink = inline.Foreground;
                    for (DependencyObject? parent = inline; parent is Inline ancestor; parent = ancestor.Parent)
                        if (ancestor is Hyperlink link) { ink = link.Parent is TextElement outer ? outer.Foreground : Document.Foreground; break; }
                    rows.Add(new MessageRun(text, inline.FontFamily.Source, inline.FontSize * 72 / 96, inline.FontWeight.ToOpenTypeWeight() >= 600,
                        inline.FontStyle != FontStyles.Normal, underline, strike, Color(ink), inline.Background is SolidColorBrush background && background.Color.A > 0 ? Color(background) : null));
                }
            }
        }
    }
    public void Load(string text, MessageFormat? format)
    {
        var document = NewDocument(); var paragraph = new Paragraph { Margin = new Thickness(0) };
        if (format is not null && MessageFormatRules.Valid(format, text))
            foreach (var style in format.Runs) paragraph.Inlines.Add(style.Image is { } path && Picture(path) is { } picture ? new InlineUIContainer(picture) : MessageBody.MakeRun(style with { Image = null }));
        else paragraph.Inlines.Add(new Run(text.Replace("\r\n", "\n")));
        document.Blocks.Add(paragraph); Document = document; LinkAddresses();
    }
}

// A received message as it was written. It is a read-only text box rather than a label so the teacher can select
// part of it and copy (Ctrl+C or the right-click menu).
public sealed class MessageBody : RichTextBox
{
    public MessageBody()
    {
        IsReadOnly = true; IsReadOnlyCaretVisible = false; IsDocumentEnabled = true; IsUndoEnabled = false;
        BorderThickness = new Thickness(0); Background = Brushes.Transparent; Padding = new Thickness(0);
        // The text box keeps a few pixels inside its edge; pulling it back lines the body up with the title above.
        Margin = new Thickness(-5, 0, -5, 0);
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled; HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        FocusVisualStyle = null; SetResourceReference(ForegroundProperty, "Ink"); SetResourceReference(SelectionBrushProperty, "Blue");
        ContextMenu = new ContextMenu { Items = { new MenuItem { Header = "복사", Command = ApplicationCommands.Copy, InputGestureText = "Ctrl+C" }, new MenuItem { Header = "모두 선택", Command = ApplicationCommands.SelectAll, InputGestureText = "Ctrl+A" } } };
        Text = "";
    }
    public string Text { get => new TextRange(Document.ContentStart, Document.ContentEnd).Text.TrimEnd('\r', '\n'); set => Show(new Run(value.Replace("\r\n", "\n"))); }
    // picture: how to fetch a picture the message carries; null for a picture this message does not carry, which then
    // reads "[그림]" as in older programs.
    public void SetFormattedText(string text, MessageFormat? format, Func<string, Func<Task<System.Windows.Media.Imaging.BitmapSource?>>?>? picture = null)
    {
        if (format is not null && MessageFormatRules.Valid(format, text))
            Show(format.Runs.Select(style => style.Image is { } id && picture?.Invoke(id) is { } load ? new InlineUIContainer(MessagePictures.View(load)) : (Inline)MakeRun(style with { Image = null })).ToArray());
        else Text = text;
    }
    void Show(params Inline[] inlines)
    {
        var paragraph = new Paragraph { Margin = new Thickness(0) }; paragraph.Inlines.AddRange(inlines.SelectMany(i => i is Run run ? MessageLinks.Split(run) : [i]));
        Document = new FlowDocument(paragraph) { PagePadding = new Thickness(0), FontFamily = FontFamily, FontSize = FontSize };
    }
    internal static Run MakeRun(MessageRun style)
    {
        var run = new Run(style.Text) { FontFamily = new FontFamily(style.Font), FontSize = style.Size * 96 / 72,
            FontWeight = style.Bold ? FontWeights.Bold : FontWeights.Normal, FontStyle = style.Italic ? FontStyles.Italic : FontStyles.Normal };
        var decorations = new TextDecorationCollection();
        if (style.Underline) decorations.Add(System.Windows.TextDecorations.Underline[0]);
        if (style.Strike) decorations.Add(System.Windows.TextDecorations.Strikethrough[0]);
        run.TextDecorations = decorations;
        if (!SystemParameters.HighContrast)
        {
            if (style.Color is not null) run.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(style.Color));
            if (style.Highlight is not null) run.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(style.Highlight));
        }
        return run;
    }
}
