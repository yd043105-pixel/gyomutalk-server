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
    // Why something could not be pasted, for the window to say.
    public event Action<string>? Refused;
    public const string TooLargeTable = "표가 너무 큽니다(메시지 하나에 칸 500개까지, 예: 50줄×10칸). 엑셀이나 한글 파일로 첨부해 주세요.";
    public MessageEditor()
    {
        FontFamily = new FontFamily("Malgun Gothic"); FontSize = 16;
        Document = NewDocument(); AcceptsTab = true; IsDocumentEnabled = false;
        SizeChanged += (_, _) => MessageTables.Fit(this);
        TextChanged += (_, _) => { if (HasTable) Dispatcher.BeginInvoke(() => MessageTables.Fit(this), System.Windows.Threading.DispatcherPriority.Background); };
        ContextMenuOpening += (_, e) => ContextMenu = Menu();
        ContextMenu = Menu();
        DataObject.AddCopyingHandler(this, (_, e) => MessageTables.CopySelection(this, e));
        DataObject.AddPastingHandler(this, (_, e) =>
        {
            // A table copied in Excel, Hangul or Word. Inside a cell only its words are pasted.
            if (MessageTables.At(CaretPosition) is null && Copied(e.DataObject) is { } parts)
            {
                e.CancelCommand();
                if (!Insert(parts)) Refused?.Invoke(TooLargeTable);
                return;
            }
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
    public bool HasTable => Document.Blocks.OfType<Table>().Any();
    public bool TableSelected => Document.Blocks.OfType<Table>().Any(t => Selection.Start.CompareTo(t.ContentEnd) < 0 && Selection.End.CompareTo(t.ContentStart) > 0) && (MessageTables.At(Selection.Start) is null || MessageTables.CellAt(Selection.Start) != MessageTables.CellAt(Selection.End));
    internal static List<(string? Text, TableModel? Table)>? Copied(IDataObject data)
    {
        try { return data.GetDataPresent(DataFormats.Html) && data.GetData(DataFormats.Html) is string html ? TableModel.FromHtml(html, data.GetData(DataFormats.UnicodeText) as string) : null; }
        catch (Exception error) when (error is System.Runtime.InteropServices.ExternalException or OutOfMemoryException or ArgumentException) { return null; }
    }
    // Puts words and tables where the cursor stands. Nothing is put in when a table is too large to be sent whole.
    internal bool Insert(List<(string? Text, TableModel? Table)> parts)
    {
        long bytes = 0; var length = Text.Length - Selection.Text.Length;
        // Bigger tables make typing stall, so a message holds 500 cells in all.
        var cells = Formatting.Runs.Sum(r => r.Table?.Rows.Sum(row => row.Length) ?? 0) + parts.Sum(p => p.Table?.Cells.Count ?? 0);
        if (cells > MessageFormatRules.MaxCells) return false;
        foreach (var (words, model) in parts)
        {
            if (model is null) { length += words!.Length + 1; continue; }
            if (model.TooLarge) return false;
            var (text, table) = model.ToMessage(); length += text.Length + 2;
            var format = new MessageFormat([new MessageRun(text, Table: table)]);
            if (!MessageFormatRules.Valid(format, text)) return false;
            bytes += System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(format).Length;
        }
        if (length > MaxLength || bytes > 70_000) return false;
        BeginChange();
        try
        {
            Selection.Text = "";
            foreach (var (words, model) in parts)
                if (model is null) { var at = CaretPosition.GetInsertionPosition(LogicalDirection.Forward); var run = new Run(words, at); CaretPosition = run.ElementEnd; }
                else
                {
                    // The text after the cursor moves below the table, so there is always a line to write on under it.
                    var below = CaretPosition.InsertParagraphBreak().Paragraph;
                    var above = below.PreviousBlock as Paragraph;
                    Document.Blocks.InsertBefore(below, MessageTables.Draw(model));
                    // An empty line above is kept only at the top of the message, where one may want to write before the table.
                    if (above is { Inlines.Count: 0 } or { Inlines.FirstInline: Run { Text.Length: 0, NextInline: null } } && above.PreviousBlock is Paragraph) Document.Blocks.Remove(above);
                    CaretPosition = below.ContentStart;
                }
        }
        finally { EndChange(); }
        MessageTables.Fit(this); Focus(); LinkAddresses(); return true;
    }
    public void InsertTable(int rows, int columns)
    {
        if (MessageTables.At(CaretPosition) is { } inside) CaretPosition = inside.NextBlock is { } next ? next.ContentStart : Document.ContentEnd;
        if (!Insert([(null, TableModel.Empty(rows, columns))])) { Refused?.Invoke(TooLargeTable); return; }
        if (CaretPosition.Paragraph?.PreviousBlock is Table made) CaretPosition = made.RowGroups[0].Rows[0].Cells[0].ContentStart.GetInsertionPosition(LogicalDirection.Forward);
    }
    internal ContextMenu Menu()
    {
        var menu = new ContextMenu { Items = { new MenuItem { Header = "잘라내기", Command = ApplicationCommands.Cut, InputGestureText = "Ctrl+X" }, new MenuItem { Header = "복사", Command = ApplicationCommands.Copy, InputGestureText = "Ctrl+C" }, new MenuItem { Header = "붙여넣기", Command = ApplicationCommands.Paste, InputGestureText = "Ctrl+V" } } };
        var under = Mouse.DirectlyOver is not null && IsMouseOver ? GetPositionFromPoint(Mouse.GetPosition(this), true) : CaretPosition;
        if (MessageTables.At(under) is null) under = CaretPosition;
        if (!IsEnabled || MessageTables.At(under) is not { } table || MessageTables.CellAt(under) is not { } cell) return menu;
        menu.Items.Add(new Separator());
        void Add(string label, Action<TableModel> change)
        {
            var item = new MenuItem { Header = label };
            item.Click += (_, _) => Change(table, change);
            menu.Items.Add(item);
        }
        Add("위에 줄 추가", m => m.InsertRow(cell.Row)); Add("아래에 줄 추가", m => m.InsertRow(cell.Row + Span(m).Rows));
        Add("왼쪽에 칸 추가", m => m.InsertColumn(cell.Column)); Add("오른쪽에 칸 추가", m => m.InsertColumn(cell.Column + Span(m).Columns));
        menu.Items.Add(new Separator());
        Add("이 줄 삭제", m => m.DeleteRow(cell.Row)); Add("이 칸 삭제", m => m.DeleteColumn(cell.Column)); Add("표 삭제", m => { m.RowCount = 0; });
        return menu;
        TableModel.Cell Span(TableModel m) => m.Cells.First(c => c.Covers(cell.Row, cell.Column));
    }
    internal void Change(Table table, Action<TableModel> change)
    {
        var model = MessageTables.Read(table); change(model);
        if (model.TooLarge) { Refused?.Invoke(TooLargeTable); return; }
        BeginChange();
        try
        {
            if (model.RowCount > 0 && model.Widths.Count > 0) Document.Blocks.InsertBefore(table, MessageTables.Draw(model));
            else if (table.NextBlock is { } next) CaretPosition = next.ContentStart;
            Document.Blocks.Remove(table);
            if (Document.Blocks.Count == 0) Document.Blocks.Add(new Paragraph { Margin = new Thickness(0) });
        }
        finally { EndChange(); }
        MessageTables.Fit(this); Focus();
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
                else if (block is Table table) { var (words, made) = MessageTables.Read(table).ToMessage(); rows.Add(new MessageRun(words, Table: made)); }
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
        var document = NewDocument();
        if (format is not null && MessageFormatRules.Valid(format, text))
            foreach (var (words, table) in MessageFormatRules.Layout(format))
            {
                // A line above a table at the top and below one at the end, to write on.
                if (table is not null) { if (document.Blocks.LastBlock is not Paragraph) document.Blocks.Add(new Paragraph { Margin = new Thickness(0) }); document.Blocks.Add(MessageTables.Draw(TableModel.FromMessage(table.Table!, table.Text))); continue; }
                var paragraph = new Paragraph { Margin = new Thickness(0) };
                foreach (var style in words!) paragraph.Inlines.Add(style.Image is { } path && Picture(path) is { } picture ? new InlineUIContainer(picture) : MessageBody.MakeRun(style with { Image = null }));
                document.Blocks.Add(paragraph);
            }
        else document.Blocks.Add(new Paragraph(new Run(text.Replace("\r\n", "\n"))) { Margin = new Thickness(0) });
        if (document.Blocks.LastBlock is not Paragraph) document.Blocks.Add(new Paragraph { Margin = new Thickness(0) });
        Document = document; LinkAddresses(); MessageTables.Fit(this);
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
        SizeChanged += (_, _) => MessageTables.Fit(this);
        DataObject.AddCopyingHandler(this, (_, e) => MessageTables.CopySelection(this, e));
        ContextMenuOpening += (_, _) =>
        {
            while (ContextMenu!.Items.Count > 2) ContextMenu.Items.RemoveAt(2);
            if (MessageTables.At(GetPositionFromPoint(Mouse.GetPosition(this), true)) is not { } table) return;
            var copy = new MenuItem { Header = "표 복사", ToolTip = "엑셀이나 한글에 표로 붙여 넣을 수 있습니다" }; copy.Click += (_, _) => MessageTables.Copy(table);
            ContextMenu.Items.Add(new Separator()); ContextMenu.Items.Add(copy);
        };
        Text = "";
    }
    public string Text { get => new TextRange(Document.ContentStart, Document.ContentEnd).Text.TrimEnd('\r', '\n'); set => Show(new Run(value.Replace("\r\n", "\n"))); }
    // picture: how to fetch a picture the message carries; null for a picture this message does not carry, which then
    // reads "[그림]" as in older programs.
    public void SetFormattedText(string text, MessageFormat? format, Func<string, Func<Task<System.Windows.Media.Imaging.BitmapSource?>>?>? picture = null)
    {
        if (format is not null && MessageFormatRules.Valid(format, text))
        {
            var document = new FlowDocument { PagePadding = new Thickness(0), FontFamily = FontFamily, FontSize = FontSize };
            foreach (var (words, table) in MessageFormatRules.Layout(format))
                document.Blocks.Add(table is not null ? MessageTables.Draw(TableModel.FromMessage(table.Table!, table.Text), true)
                    : Lines(words!.Select(style => style.Image is { } id && picture?.Invoke(id) is { } load ? new InlineUIContainer(MessagePictures.View(load)) : (Inline)MakeRun(style with { Image = null }))));
            Document = document; MessageTables.Fit(this);
        }
        else Text = text;
    }
    static Paragraph Lines(IEnumerable<Inline> inlines)
    { var paragraph = new Paragraph { Margin = new Thickness(0) }; paragraph.Inlines.AddRange(inlines.SelectMany(i => i is Run run ? MessageLinks.Split(run) : [i])); return paragraph; }
    void Show(params Inline[] inlines)
    { Document = new FlowDocument(Lines(inlines)) { PagePadding = new Thickness(0), FontFamily = FontFamily, FontSize = FontSize }; MessageTables.Fit(this); }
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
