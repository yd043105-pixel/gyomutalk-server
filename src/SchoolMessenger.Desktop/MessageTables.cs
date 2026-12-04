using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using SchoolMessenger.Contracts;

namespace SchoolMessenger.Desktop;

// Tables in the message text: how they are drawn while writing and reading, and how they are copied out.
static class MessageTables
{
    const double TextSize = 14;
    public static Table Draw(TableModel model, bool reading = false)
    {
        model.Fill();
        var table = new Table { CellSpacing = 0, Margin = new Thickness(0, 6, 0, 6), FontFamily = new FontFamily("Malgun Gothic"), FontSize = TextSize, Tag = model.Widths.ToArray(), BorderThickness = new Thickness(1, 1, 0, 0) };
        table.SetResourceReference(Block.BorderBrushProperty, "Faint");
        foreach (var _ in model.Widths) table.Columns.Add(new TableColumn());
        var group = new TableRowGroup(); table.RowGroups.Add(group);
        for (var y = 0; y < model.RowCount; y++)
        {
            var row = new TableRow(); group.Rows.Add(row);
            foreach (var cell in model.Cells.Where(c => c.Row == y))
            {
                var made = new TableCell { ColumnSpan = cell.Columns, RowSpan = cell.Rows, Padding = new Thickness(7, 4, 7, 4), BorderThickness = new Thickness(0, 0, 1, 1) };
                made.SetResourceReference(TableCell.BorderBrushProperty, "Faint");
                if (cell.Fill is not null && !SystemParameters.HighContrast) made.Background = Brush(cell.Fill);
                var paragraph = new Paragraph { Margin = new Thickness(0), TextAlignment = cell.Align switch { "center" => TextAlignment.Center, "right" => TextAlignment.Right, _ => TextAlignment.Left } };
                foreach (var piece in cell.Pieces)
                {
                    var m = piece.Mark;
                    var run = MessageBody.MakeRun(new MessageRun(piece.Text, "Malgun Gothic", m.Size > 0 ? m.Size : TextSize * 72 / 96, m.Bold, m.Italic, m.Underline, m.Strike, m.Color, m.Highlight));
                    if (reading) paragraph.Inlines.AddRange(MessageLinks.Split(run)); else paragraph.Inlines.Add(run);
                }
                made.Blocks.Add(paragraph); row.Cells.Add(made);
            }
        }
        return table;
    }
    static SolidColorBrush Brush(string color) => new((Color)ColorConverter.ConvertFromString(color));
    static string? Hex(Brush? brush) => brush is SolidColorBrush { Color.A: > 0 } b ? $"#{b.Color.R:X2}{b.Color.G:X2}{b.Color.B:X2}" : null;

    // What the table on screen says now, after the teacher typed in it.
    public static TableModel Read(Table table)
    {
        var rows = table.RowGroups.SelectMany(g => g.Rows).ToArray();
        var model = new TableModel { RowCount = rows.Length };
        for (var y = 0; y < rows.Length; y++)
        {
            var x = 0;
            foreach (var cell in rows[y].Cells)
            {
                while (model.Cells.Any(c => c.Covers(y, x))) x++;
                var made = new TableModel.Cell { Row = y, Column = x, Columns = cell.ColumnSpan, Rows = Math.Min(cell.RowSpan, rows.Length - y), Fill = Hex(cell.Background) };
                var paragraphs = cell.Blocks.OfType<Paragraph>().ToArray();
                for (var i = 0; i < paragraphs.Length; i++)
                {
                    if (i > 0) Put("\n", new MessageMark(0)); else made.Align = paragraphs[0].TextAlignment switch { TextAlignment.Center => "center", TextAlignment.Right => "right", _ => null };
                    Walk(paragraphs[i].Inlines, false, false);
                }
                model.Cells.Add(made); x += cell.ColumnSpan;
                void Walk(InlineCollection inlines, bool underline, bool strike)
                {
                    foreach (var inline in inlines)
                    {
                        var u = underline || Has(inline, TextDecorationLocation.Underline); var s = strike || Has(inline, TextDecorationLocation.Strikethrough);
                        if (inline is Span span) { Walk(span.Inlines, inline is Hyperlink ? underline : u, s); continue; }
                        var text = inline is Run run ? run.Text : inline is LineBreak ? "\n" : "";
                        if (text.Length == 0) continue;
                        var ink = inline.Parent is Hyperlink ? null : Hex(inline.Foreground); var ordinary = Hex(table.Foreground);
                        Put(text.Replace("\r", "").Replace('\t', ' '), new MessageMark(0, inline.FontWeight.ToOpenTypeWeight() >= 600, inline.FontStyle != FontStyles.Normal, u, s, ink == ordinary ? null : ink,
                            inline.Background is null ? null : Hex(inline.Background), Math.Abs(inline.FontSize - TextSize) < 0.1 ? 0 : Math.Clamp(Math.Round(inline.FontSize * 72 / 96, 1), 6, 72)));
                    }
                }
                void Put(string text, MessageMark mark)
                { if (made.Pieces.Count > 0 && made.Pieces[^1].Mark == mark) made.Pieces[^1] = made.Pieces[^1] with { Text = made.Pieces[^1].Text + text }; else made.Pieces.Add(new(text, mark)); }
            }
        }
        var columns = model.Cells.Count == 0 ? 0 : model.Cells.Max(c => c.Column + c.Columns);
        var known = table.Tag as double[] ?? [];
        model.Widths = Enumerable.Range(0, columns).Select(i => i < known.Length ? known[i] : 90).ToList();
        model.Fill(); return model;
        static bool Has(Inline inline, TextDecorationLocation where) => inline.TextDecorations?.Any(d => d.Location == where) == true;
    }
    // Columns keep the width they had where they fit; a wider table shrinks to the window, and only when its columns would
    // become unreadably narrow does the text get a sideways scroll bar.
    public static void Fit(RichTextBox box)
    {
        var tables = box.Document.Blocks.OfType<Table>().ToArray(); var view = box.ViewportWidth > 0 ? box.ViewportWidth : box.ActualWidth;
        if (view <= 0) return;
        var inside = box.Document.PagePadding.Left + box.Document.PagePadding.Right + 12; var room = Math.Max(120, view - inside);
        var page = room;
        foreach (var table in tables)
        {
            if (table.Tag is not double[] widths || widths.Length < table.Columns.Count) widths = Enumerable.Repeat(90d, table.Columns.Count).ToArray();
            widths = widths.Take(table.Columns.Count).ToArray();
            var least = widths.Select(w => Math.Min(w, 46)).ToArray(); var whole = widths.Sum();
            double[] shown;
            if (whole <= room) shown = widths;
            else if (least.Sum() >= room) shown = least;
            else { var give = (room - least.Sum()) / Math.Max(1, whole - least.Sum()); shown = widths.Select((w, i) => least[i] + (w - least[i]) * give).ToArray(); }
            for (var i = 0; i < shown.Length; i++) { var width = new GridLength(shown[i]); if (table.Columns[i].Width != width) table.Columns[i].Width = width; }
            page = Math.Max(page, shown.Sum());
        }
        var wide = page > room + 1;
        box.HorizontalScrollBarVisibility = wide ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        box.Document.PageWidth = wide ? page + inside : double.NaN;
        foreach (var paragraph in box.Document.Blocks.OfType<Paragraph>())
        {
            var margin = new Thickness(0, 0, wide ? page - room : 0, 0);
            if (paragraph.Margin != margin && (wide || paragraph.Margin.Right > 0)) paragraph.Margin = margin;
        }
    }
    public static Table? At(TextPointer? position)
    {
        for (var parent = position?.Parent; parent is TextElement element; parent = element.Parent) if (element is Table table) return table;
        return null;
    }
    public static (int Row, int Column)? CellAt(TextPointer? position)
    {
        for (var parent = position?.Parent; parent is TextElement element; parent = element.Parent)
            if (element is TableCell cell && At(position) is { } table)
            {
                var rows = table.RowGroups.SelectMany(g => g.Rows).ToList(); var row = rows.IndexOf((TableRow)cell.Parent); var order = rows[row].Cells.IndexOf(cell);
                return Read(table).Cells.Where(c => c.Row == row).ElementAtOrDefault(order) is { } found ? (found.Row, found.Column) : null;
            }
        return null;
    }
    public static bool Copy(Table table)
    {
        var model = Read(table); var data = new DataObject();
        data.SetData(DataFormats.Html, TableModel.ClipboardHtml(model.ToHtml())); data.SetData(DataFormats.UnicodeText, Plain(model));
        try { Clipboard.SetDataObject(data, true); return true; } catch (System.Runtime.InteropServices.ExternalException) { return false; }
    }
    // Squares under a merged cell stay empty so the columns line up where the copy is pasted.
    static string Plain(TableModel model) => string.Join("\r\n", Enumerable.Range(0, model.RowCount).Select(y => string.Join('\t', Enumerable.Range(0, model.Widths.Count).Select(x => model.Cells.FirstOrDefault(c => c.Row == y && c.Column == x)?.Text.Replace('\n', ' ') ?? ""))));
    // Ctrl+C over words and whole tables: the tables go along as tables. Part of one table is left to the text box.
    public static void CopySelection(RichTextBox box, DataObjectCopyingEventArgs e)
    {
        var blocks = box.Document.Blocks.Where(b => box.Selection.Start.CompareTo(b.ContentEnd) < 0 && box.Selection.End.CompareTo(b.ContentStart) > 0).ToArray();
        if (!blocks.OfType<Table>().Any() || blocks.OfType<Table>().Any(t => box.Selection.Start.CompareTo(t.ContentStart) > 0 && At(box.Selection.Start) == t && !First(t) || box.Selection.End.CompareTo(t.ContentEnd) < 0 && At(box.Selection.End) == t && !Last(t))) return;
        var html = string.Concat(blocks.Select(b => b is Table table ? Read(table).ToHtml() : "<p>" + System.Net.WebUtility.HtmlEncode(new TextRange(Later(box.Selection.Start, b.ContentStart), Earlier(box.Selection.End, b.ContentEnd)).Text.TrimEnd('\r', '\n')).Replace("\r\n", "<br>").Replace("\n", "<br>") + "</p>"));
        e.DataObject.SetData(DataFormats.Html, TableModel.ClipboardHtml(html));
        bool First(Table t) => box.Selection.Start.CompareTo(t.RowGroups[0].Rows[0].Cells[0].ContentStart.GetInsertionPosition(LogicalDirection.Forward)) <= 0;
        bool Last(Table t) => box.Selection.End.CompareTo(t.RowGroups[^1].Rows[^1].Cells[^1].ContentEnd.GetInsertionPosition(LogicalDirection.Backward)) >= 0;
        static TextPointer Later(TextPointer a, TextPointer b) => a.CompareTo(b) > 0 ? a : b;
        static TextPointer Earlier(TextPointer a, TextPointer b) => a.CompareTo(b) < 0 ? a : b;
    }
    // 빈 표: hover to choose how many rows and columns, as in a word processor. The arrow keys and Enter work too.
    public static Popup Picker(UIElement target, Action<int, int> chosen)
    {
        const int rows = 10, columns = 8;
        var popup = new Popup { PlacementTarget = target, Placement = PlacementMode.Bottom, StaysOpen = false, AllowsTransparency = true, VerticalOffset = 4 };
        var label = new TextBlock { Text = "줄 × 칸", FontSize = 12, Margin = new Thickness(2, 0, 0, 8) }; label.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        var squares = new UniformGrid { Rows = rows, Columns = columns, Focusable = true, FocusVisualStyle = null, Background = Brushes.Transparent }; AutomationProperties.SetName(squares, "표 크기 고르기");
        var at = (Row: 0, Column: 0);
        for (var i = 0; i < rows * columns; i++)
        {
            var (row, column) = (i / columns, i % columns);
            var square = new Border { Width = 20, Height = 20, Margin = new Thickness(1), CornerRadius = new CornerRadius(3), BorderThickness = new Thickness(1) };
            square.MouseEnter += (_, _) => Show(row, column);
            square.MouseLeftButtonUp += (_, e) => { e.Handled = true; Show(row, column); Choose(); };
            squares.Children.Add(square);
        }
        squares.KeyDown += (_, e) =>
        {
            var next = e.Key switch { System.Windows.Input.Key.Left => (at.Row, at.Column - 1), System.Windows.Input.Key.Right => (at.Row, at.Column + 1), System.Windows.Input.Key.Up => (at.Row - 1, at.Column), System.Windows.Input.Key.Down => (at.Row + 1, at.Column), _ => (-9, 0) };
            if (e.Key == System.Windows.Input.Key.Enter) Choose(); else if (e.Key == System.Windows.Input.Key.Escape) popup.IsOpen = false; else if (next.Item1 == -9) return; else Show(Math.Clamp(next.Item1, 0, rows - 1), Math.Clamp(next.Item2, 0, columns - 1));
            e.Handled = true;
        };
        var body = new StackPanel(); body.Children.Add(label); body.Children.Add(squares);
        var card = new Border { Child = body, Padding = new Thickness(12), CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1) };
        card.SetResourceReference(Border.BackgroundProperty, "Surface"); card.SetResourceReference(Border.BorderBrushProperty, "Line");
        popup.Child = card; popup.Opened += (_, _) => { Show(1, 1); squares.Focus(); };
        return popup;
        void Choose() { popup.IsOpen = false; chosen(at.Row + 1, at.Column + 1); }
        void Show(int row, int column)
        {
            at = (row, column); label.Text = $"{row + 1}줄 × {column + 1}칸";
            for (var i = 0; i < squares.Children.Count; i++)
            { var on = i / columns <= row && i % columns <= column; ((Border)squares.Children[i]).SetResourceReference(Border.BackgroundProperty, on ? "Pale" : "Surface"); ((Border)squares.Children[i]).SetResourceReference(Border.BorderBrushProperty, on ? "Blue" : "Line"); }
        }
    }
}
