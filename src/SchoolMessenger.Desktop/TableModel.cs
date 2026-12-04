using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using SchoolMessenger.Contracts;

namespace SchoolMessenger.Desktop;

// A table while it is read from the clipboard, edited or written out. Only words and their look are kept: nothing in a
// copied page is run, fetched or shown as it came.
sealed class TableModel
{
    public sealed record Piece(string Text, MessageMark Mark);
    public sealed class Cell
    {
        public int Row, Column, Rows = 1, Columns = 1;
        public string? Align, Fill;
        public List<Piece> Pieces = [];
        public string Text => string.Concat(Pieces.Select(p => p.Text));
        public bool Covers(int row, int column) => row >= Row && row < Row + Rows && column >= Column && column < Column + Columns;
    }
    public List<double> Widths = [];
    public List<Cell> Cells = [];
    public int RowCount;

    public static TableModel Empty(int rows, int columns)
    {
        var table = new TableModel { RowCount = rows, Widths = Enumerable.Repeat(90d, columns).ToList() };
        table.Fill(); return table;
    }
    // Every square gets a cell; squares nobody covers become empty cells.
    public void Fill()
    {
        for (var y = 0; y < RowCount; y++)
            for (var x = 0; x < Widths.Count; x++)
                if (!Cells.Any(c => c.Covers(y, x))) Cells.Add(new Cell { Row = y, Column = x });
        Cells.Sort((a, b) => a.Row != b.Row ? a.Row.CompareTo(b.Row) : a.Column.CompareTo(b.Column));
    }
    public void InsertRow(int at)
    {
        foreach (var c in Cells) if (c.Row >= at) c.Row++; else if (c.Row + c.Rows > at) c.Rows++;
        RowCount++; Fill();
    }
    public void InsertColumn(int at)
    {
        foreach (var c in Cells) if (c.Column >= at) c.Column++; else if (c.Column + c.Columns > at) c.Columns++;
        Widths.Insert(at, Widths[Math.Min(at, Widths.Count - 1)]); Fill();
    }
    public void DeleteRow(int at)
    {
        Cells.RemoveAll(c => c.Row == at && c.Rows == 1);
        foreach (var c in Cells) if (c.Row > at) c.Row--; else if (c.Row + c.Rows > at) c.Rows--;
        RowCount--; Fill();
    }
    public void DeleteColumn(int at)
    {
        Cells.RemoveAll(c => c.Column == at && c.Columns == 1);
        foreach (var c in Cells) if (c.Column > at) c.Column--; else if (c.Column + c.Columns > at) c.Columns--;
        Widths.RemoveAt(at); Fill();
    }

    public (string Text, MessageTable Table) ToMessage()
    {
        Fill();
        var rows = new List<MessageCell[]>(); var lines = new List<string>();
        for (var y = 0; y < RowCount; y++)
        {
            var row = Cells.Where(c => c.Row == y).ToArray();
            lines.Add(string.Join('\t', row.Select(c => c.Text)));
            rows.Add(row.Select(c => new MessageCell(c.Text.Length, c.Columns - 1, c.Rows - 1, c.Align, c.Fill,
                c.Pieces.All(p => p.Mark with { Length = 0 } == new MessageMark(0)) ? null : c.Pieces.Select(p => p.Mark with { Length = p.Text.Length }).ToArray())).ToArray());
        }
        return (string.Join('\n', lines), new MessageTable(Widths.Select(w => (int)Math.Clamp(Math.Round(w), 12, 2000)).ToArray(), rows.ToArray()));
    }
    public static TableModel FromMessage(MessageTable table, string text)
    {
        var model = new TableModel { RowCount = table.Rows.Length, Widths = table.Widths.Select(w => (double)w).ToList() };
        foreach (var (row, column, cell, words) in MessageFormatRules.Cells(table, text))
        {
            var made = new Cell { Row = row, Column = column, Columns = cell.Right + 1, Rows = cell.Down + 1, Align = cell.Align, Fill = cell.Fill }; var at = 0;
            foreach (var mark in cell.Marks ?? [new MessageMark(words.Length)]) { if (mark.Length > 0) made.Pieces.Add(new Piece(words.Substring(at, mark.Length), mark)); at += mark.Length; }
            model.Cells.Add(made);
        }
        return model;
    }
    public bool TooLarge => RowCount > MessageFormatRules.MaxRows || Widths.Count > MessageFormatRules.MaxColumns || Cells.Count > MessageFormatRules.MaxCells;

    // Markup Excel, Hangul and Word read as a table.
    public string ToHtml()
    {
        Fill();
        var html = new StringBuilder("<table border=\"1\" cellspacing=\"0\" style=\"border-collapse:collapse\">");
        foreach (var width in Widths) html.Append(CultureInfo.InvariantCulture, $"<col width=\"{Math.Round(width)}\">");
        for (var y = 0; y < RowCount; y++)
        {
            html.Append("<tr>");
            foreach (var c in Cells.Where(c => c.Row == y))
            {
                html.Append("<td");
                if (c.Columns > 1) html.Append(CultureInfo.InvariantCulture, $" colspan=\"{c.Columns}\"");
                if (c.Rows > 1) html.Append(CultureInfo.InvariantCulture, $" rowspan=\"{c.Rows}\"");
                if (c.Align is not null) html.Append(" align=\"" + c.Align + "\"");
                // Text format keeps 010… and 1-2 as they are instead of becoming numbers and dates; a plain number stays a number.
                var number = Regex.IsMatch(c.Text, @"\A-?(0|[1-9]\d{0,2}(,\d{3})+|[1-9]\d{0,14})(\.\d+)?%?\z");
                html.Append(" style=\"border:.5pt solid #808080;" + (c.Fill is null ? "" : "background:" + c.Fill + ";") + (number || c.Text.Length == 0 ? "" : "mso-number-format:'\\@';") + "\">");
                foreach (var piece in c.Pieces) html.Append(Marked(piece));
                html.Append("</td>");
            }
            html.Append("</tr>");
        }
        return html.Append("</table>").ToString();
    }
    static string Marked(Piece piece)
    {
        var m = piece.Mark; var text = WebUtility.HtmlEncode(piece.Text).Replace("\n", "<br style=\"mso-data-placement:same-cell\">");
        if (m.Bold) text = "<b>" + text + "</b>"; if (m.Italic) text = "<i>" + text + "</i>"; if (m.Underline) text = "<u>" + text + "</u>"; if (m.Strike) text = "<s>" + text + "</s>";
        var style = (m.Color is null ? "" : "color:" + m.Color + ";") + (m.Highlight is null ? "" : "background:" + m.Highlight + ";") + (m.Size > 0 ? string.Create(CultureInfo.InvariantCulture, $"font-size:{m.Size}pt;") : "");
        return style.Length == 0 ? text : "<span style=\"" + style + "\">" + text + "</span>";
    }
    // The header the clipboard wants in front of markup; the numbers are byte positions.
    public static string ClipboardHtml(string fragment)
    {
        const string head = "Version:0.9\r\nStartHTML:{0:D10}\r\nEndHTML:{1:D10}\r\nStartFragment:{2:D10}\r\nEndFragment:{3:D10}\r\n", open = "<html><head><meta charset=\"utf-8\"></head><body><!--StartFragment-->", close = "<!--EndFragment--></body></html>";
        var start = string.Format(CultureInfo.InvariantCulture, head, 0, 0, 0, 0).Length; var first = start + open.Length; var last = first + Encoding.UTF8.GetByteCount(fragment);
        return string.Format(CultureInfo.InvariantCulture, head, start, last + close.Length, first, last) + open + fragment + close;
    }

    // What was copied, in order: words (with line breaks) and tables. Null when it holds no table.
    public static List<(string? Text, TableModel? Table)>? FromHtml(string html, string? plain = null)
    {
        if (html.Length > 8_000_000 || !html.Contains("<table", StringComparison.OrdinalIgnoreCase) && !html.Contains("<td", StringComparison.OrdinalIgnoreCase)) return null;
        // Windows hands over what Hangul copied without its last character, which leaves half a tag at the end.
        if (html.LastIndexOf('<') is var open && open > html.LastIndexOf('>')) html = html[..open];
        var parts = new Reader(html).Read();
        var tables = parts.Where(p => p.Table is not null).ToArray();
        if (tables.Length == 0) return null;
        if (tables.Length == 1 && plain is not null) tables[0].Table!.Widen(plain);
        foreach (var (_, table) in tables) table!.Trim();
        parts.RemoveAll(p => p.Table is { RowCount: 0 });
        return parts.Any(p => p.Table is not null) ? parts : null;
    }
    // Excel writes ##### for a number in a narrow column; its plain copy has the number itself.
    void Widen(string plain)
    {
        if (!Cells.Any(c => Hidden(c.Text))) return;
        var rows = Separated(plain);
        if (rows.Count != RowCount) return;
        foreach (var c in Cells.Where(c => Hidden(c.Text)))
            if (c.Column < rows[c.Row].Count && rows[c.Row][c.Column] is { Length: > 0 } value) c.Pieces = [new Piece(value, c.Pieces[0].Mark)];
        static bool Hidden(string text) => text.Length > 1 && text.All(ch => ch == '#');
    }
    internal static List<List<string>> Separated(string plain)
    {
        var rows = new List<List<string>>(); var row = new List<string>(); var cell = new StringBuilder(); var quoted = false;
        for (var i = 0; i < plain.Length; i++)
        {
            var ch = plain[i];
            if (quoted) { if (ch != '"') cell.Append(ch); else if (i + 1 < plain.Length && plain[i + 1] == '"') { cell.Append('"'); i++; } else quoted = false; }
            else if (ch == '"' && cell.Length == 0) quoted = true;
            else if (ch == '\t') { row.Add(cell.ToString()); cell.Clear(); }
            else if (ch == '\n') { row.Add(cell.ToString()); cell.Clear(); rows.Add(row); row = []; }
            else if (ch != '\r') cell.Append(ch);
        }
        if (cell.Length > 0 || row.Count > 0) { row.Add(cell.ToString()); rows.Add(row); }
        return rows;
    }
    // Empty rows below and empty columns to the right (a whole column was copied) are left out.
    void Trim()
    {
        if (Cells.Count > 4000 || RowCount > 1000) return; // Too large for a message anyway.
        bool Used(Cell c) => c.Text.Trim().Length > 0 || c.Fill is not null;
        while (RowCount > 1 && !Cells.Any(c => c.Row + c.Rows >= RowCount && Used(c)) && Cells.Any(Used)) DeleteRow(RowCount - 1);
        while (Widths.Count > 1 && !Cells.Any(c => c.Column + c.Columns >= Widths.Count && Used(c)) && Cells.Any(Used)) DeleteColumn(Widths.Count - 1);
    }

    sealed class Reader(string html)
    {
        sealed record Look(bool Bold = false, bool Italic = false, bool Underline = false, bool Strike = false, string? Color = null, string? Highlight = null, string? Align = null);
        static readonly Regex Token = new(@"<(?<close>/?)(?<name>[a-zA-Z][a-zA-Z0-9:]*)(?<rest>(?:[^>""']|""[^""]*""|'[^']*')*)>|(?<text>[^<]+|<)", RegexOptions.Compiled);
        static readonly Regex Attribute = new(@"(?<name>[a-zA-Z\-]+)\s*=\s*(?:""(?<v>[^""]*)""|'(?<v>[^']*)'|(?<v>[^\s>]+))", RegexOptions.Compiled);
        static readonly HashSet<string> Void = ["br", "img", "col", "hr", "meta", "link", "input", "wbr"], Lines = ["p", "div", "li", "h1", "h2", "h3", "h4", "h5", "h6", "ul", "ol"], Skipped = ["script", "style", "title", "head", "rt", "rp"];
        readonly Dictionary<string, string> styles = new(StringComparer.OrdinalIgnoreCase);
        readonly List<(string? Text, TableModel? Table)> parts = [];
        readonly Stack<(string Name, Look Look)> open = new();
        readonly StringBuilder words = new();
        Look look = new();
        TableModel? table; Cell? cell; int depth, row = -1, column, skipping; bool blank = true, hiddenRow; double?[] widths = new double?[200]; int columnsRead;

        public List<(string? Text, TableModel? Table)> Read()
        {
            foreach (Match style in Regex.Matches(html, @"<style[^>]*>(?<css>.*?)</style>", RegexOptions.Singleline | RegexOptions.IgnoreCase))
                foreach (Match rule in Regex.Matches(style.Groups["css"].Value, @"(?<sel>[^{}]+)\{(?<body>[^}]*)\}"))
                    foreach (var name in rule.Groups["sel"].Value.Replace("<!--", "").Split(',')) if (name.Trim() is { Length: > 1 } selector && Regex.IsMatch(selector, @"\A\.[\w\-]+\z")) styles[selector[1..]] = rule.Groups["body"].Value;
            var text = Regex.Replace(html, @"<!--.*?-->", "", RegexOptions.Singleline);
            text = Regex.Replace(text, @"<!\[[^\]]*\]>|<\?[^>]*>|<![^>]*>", "");
            text = Regex.Replace(text, @"<(script|style|head|title)\b[^>]*>.*?</\1>", "", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            var body = Regex.Match(text, @"<(body|table)\b", RegexOptions.IgnoreCase); if (body.Success) text = text[body.Index..];
            foreach (Match token in Token.Matches(text))
                if (token.Groups["text"].Success) Words(WebUtility.HtmlDecode(token.Value));
                else if (token.Groups["close"].Length > 0) Close(token.Groups["name"].Value.ToLowerInvariant());
                else Open(token.Groups["name"].Value.ToLowerInvariant(), token.Groups["rest"].Value);
            EndTable(); EndWords();
            return parts;
        }
        void Words(string value)
        {
            if (skipping > 0 || table is not null && cell is null) return;
            value = Regex.Replace(value.Replace(' ', ' '), @"\s+", " ");
            if (blank) value = value.TrimStart(' ');
            if (value.Length == 0) return;
            blank = value.EndsWith(' '); Put(value);
        }
        void Put(string value)
        {
            if (cell is null) { words.Append(value); return; }
            var mark = new MessageMark(0, look.Bold, look.Italic, look.Underline, look.Strike, look.Color, look.Highlight);
            if (cell.Pieces.Count > 0 && cell.Pieces[^1].Mark == mark) cell.Pieces[^1] = cell.Pieces[^1] with { Text = cell.Pieces[^1].Text + value };
            else cell.Pieces.Add(new Piece(value, mark));
        }
        // A paragraph inside a cell or the text starts on a line of its own, once there is something before it.
        void Line()
        {
            blank = true;
            if (cell is not null) { if (cell.Pieces.Count > 0 && !cell.Text.EndsWith('\n')) Put("\n"); }
            else if (table is null && words.Length > 0 && words[^1] != '\n') words.Append('\n');
        }
        void Open(string name, string rest)
        {
            if (Skipped.Contains(name)) { skipping++; return; }
            var attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match a in Attribute.Matches(rest)) attributes.TryAdd(a.Groups["name"].Value, WebUtility.HtmlDecode(a.Groups["v"].Value));
            var css = Css(attributes);
            switch (name)
            {
                case "br": if (skipping == 0 && (table is null || cell is not null)) { Put("\n"); blank = true; } return;
                case "table": if (table is not null) { depth++; Line(); return; } StartTable(); return;
                case "col":
                    if (table is not null && depth == 1)
                        for (var n = Math.Clamp(Number(attributes.GetValueOrDefault("span"), 1), 1, 100); n > 0 && columnsRead < widths.Length; n--) widths[columnsRead++] = Width(attributes, css);
                    return;
            }
            // Excel's copy starts inside the table, but the table tag itself is there too; a bare row still makes a table.
            if (name is "tr" or "td" or "th" && table is null) StartTable();
            if (name == "tr" && depth == 1) { EndCell(); hiddenRow = css.GetValueOrDefault("display") == "none"; if (!hiddenRow) { row++; column = 0; } return; }
            if (name is "td" or "th" && depth == 1) { StartCell(name, attributes, css); return; }
            if (name is "td" or "th" or "tr") { if (name != "tr" && cell is { Pieces.Count: > 0 } && !cell.Text.EndsWith('\n')) Put(" "); else if (name == "tr") Line(); return; }
            if (Lines.Contains(name)) Line();
            if (Void.Contains(name) || rest.TrimEnd().EndsWith('/')) return;
            open.Push((name, look));
            look = Styled(look, name, css, attributes);
            if (cell is not null && Lines.Contains(name) && look.Align is not null && cell.Text.Trim().Length == 0) cell.Align = look.Align == "left" ? null : look.Align;
        }
        void Close(string name)
        {
            if (Skipped.Contains(name)) { if (skipping > 0) skipping--; return; }
            if (name == "table") { if (depth > 1) { depth--; Line(); } else EndTable(); return; }
            if (name is "td" or "th" && depth == 1) { EndCell(); return; }
            if (name == "tr" && depth == 1) { EndCell(); return; }
            if (open.Any(o => o.Name == name)) while (open.Count > 0) { var (top, before) = open.Pop(); look = before; if (top == name) break; }
            if (Lines.Contains(name)) Line();
        }
        void StartTable()
        {
            EndWords(); table = new TableModel(); depth = 1; row = -1; column = 0; columnsRead = 0; widths = new double?[200]; hiddenRow = false; open.Clear(); look = new();
        }
        void StartCell(string name, Dictionary<string, string> attributes, Dictionary<string, string> css)
        {
            EndCell(); if (row < 0) row = 0;
            if (hiddenRow || css.GetValueOrDefault("display") == "none" || table!.Cells.Count > 4000) return;
            while (table.Cells.Any(c => c.Row + c.Rows > row && c.Covers(row, column))) column++;
            cell = new Cell { Row = row, Column = column, Columns = Math.Clamp(Number(attributes.GetValueOrDefault("colspan"), 1), 1, 100), Rows = Math.Clamp(Number(attributes.GetValueOrDefault("rowspan"), 1), 1, 1000) };
            for (var x = cell.Column + 1; x < cell.Column + cell.Columns; x++) if (table.Cells.Any(c => c.Covers(row, x))) { cell.Columns = x - cell.Column; break; }
            look = Styled(new Look(Bold: name == "th", Align: name == "th" ? "center" : null), name, css, attributes) with { Highlight = null };
            cell.Align = look.Align == "left" ? null : look.Align;
            cell.Fill = Color(css.GetValueOrDefault("background-color")) ?? Color(css.GetValueOrDefault("background")) ?? Color(attributes.GetValueOrDefault("bgcolor"));
            if (cell.Fill == "#FFFFFF") cell.Fill = null;
            if (cell.Columns == 1 && column < widths.Length) widths[column] ??= Width(attributes, css);
            table.Cells.Add(cell); column += cell.Columns; blank = true; open.Clear();
        }
        void EndCell()
        {
            if (cell is null) return;
            // Spaces and line ends at either edge come from the markup, not from the teacher.
            while (cell.Pieces.Count > 0 && cell.Pieces[^1].Text.TrimEnd(' ', '\n') is var end && end.Length < cell.Pieces[^1].Text.Length) if (end.Length == 0) cell.Pieces.RemoveAt(cell.Pieces.Count - 1); else cell.Pieces[^1] = cell.Pieces[^1] with { Text = end };
            cell.Pieces = cell.Pieces.Select(p => p with { Text = Regex.Replace(p.Text.Replace('\t', ' '), @" ?\n ?", "\n") }).ToList();
            cell = null; open.Clear(); look = new(); blank = true;
        }
        void EndTable()
        {
            EndCell(); if (table is null) return;
            table.RowCount = row + 1;
            foreach (var c in table.Cells) c.Rows = Math.Min(c.Rows, table.RowCount - c.Row);
            var count = table.Cells.Count == 0 ? 0 : table.Cells.Max(c => c.Column + c.Columns);
            table.Widths = Enumerable.Range(0, count).Select(i => Math.Clamp((i < widths.Length ? widths[i] : null) ?? 80, 16, 1000)).ToList();
            // A square two cells claim (broken markup) is given to the first.
            if (count > 0 && table.RowCount > 0 && count <= MessageFormatRules.MaxColumns && table.RowCount <= MessageFormatRules.MaxRows) table.Settle();
            if (count == 0) table.RowCount = 0;
            parts.Add((null, table)); table = null; depth = 0; open.Clear(); look = new(); blank = true;
        }
        void EndWords()
        {
            var text = words.ToString().Trim(' ', '\n'); words.Clear(); blank = true;
            if (text.Length > 0) parts.Add((text, null));
        }
        Dictionary<string, string> Css(Dictionary<string, string> attributes)
        {
            var css = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            void Add(string source) { foreach (var part in source.Split(';')) if (part.IndexOf(':') is > 0 and var colon) css[part[..colon].Trim()] = part[(colon + 1)..].Trim().ToLowerInvariant(); }
            if (attributes.TryGetValue("class", out var names)) foreach (var name in names.Split(' ', StringSplitOptions.RemoveEmptyEntries)) if (styles.TryGetValue(name, out var rule)) Add(rule);
            if (attributes.TryGetValue("style", out var own)) Add(own);
            return css;
        }
        static Look Styled(Look look, string name, Dictionary<string, string> css, Dictionary<string, string> attributes)
        {
            if (name is "b" or "strong") look = look with { Bold = true };
            if (name is "i" or "em") look = look with { Italic = true };
            if (name is "u" or "ins") look = look with { Underline = true };
            if (name is "s" or "strike" or "del") look = look with { Strike = true };
            if (css.TryGetValue("font-weight", out var weight)) look = look with { Bold = weight.StartsWith("bold", StringComparison.Ordinal) || int.TryParse(weight, out var n) && n >= 600 };
            if (css.TryGetValue("font-style", out var slant)) look = look with { Italic = slant is "italic" or "oblique" };
            if ((css.GetValueOrDefault("text-decoration") ?? css.GetValueOrDefault("text-decoration-line")) is { } line) look = look with { Underline = look.Underline || line.Contains("underline"), Strike = look.Strike || line.Contains("line-through") };
            if (Color(css.GetValueOrDefault("color") ?? attributes.GetValueOrDefault("color")) is { } ink) look = look with { Color = ink == "#000000" ? null : ink };
            if (name is "span" or "mark" or "font" && Color(css.GetValueOrDefault("background-color") ?? css.GetValueOrDefault("background")) is { } behind) look = look with { Highlight = behind == "#FFFFFF" ? null : behind };
            if ((attributes.GetValueOrDefault("align") ?? css.GetValueOrDefault("text-align"))?.ToLowerInvariant() is { } align && align is ("left" or "center" or "right" or "justify" or "start")) look = look with { Align = align is "center" or "right" ? align : "left" };
            return look;
        }
        static int Number(string? text, int otherwise) => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : otherwise;
        static double? Width(Dictionary<string, string> attributes, Dictionary<string, string> css)
        {
            var match = Regex.Match(css.GetValueOrDefault("width") ?? attributes.GetValueOrDefault("width") ?? "", @"\A\s*(\d+(?:\.\d+)?)\s*(pt|px|cm|mm|in)?\s*\z");
            if (!match.Success) return null;
            var size = double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) * match.Groups[2].Value switch { "pt" => 96 / 72d, "cm" => 96 / 2.54, "mm" => 96 / 25.4, "in" => 96, _ => 1 };
            return size > 0 ? size : null;
        }
        static readonly Dictionary<string, string> Names = new() { ["red"] = "#FF0000", ["blue"] = "#0000FF", ["green"] = "#008000", ["yellow"] = "#FFFF00", ["white"] = "#FFFFFF", ["gray"] = "#808080", ["grey"] = "#808080", ["silver"] = "#C0C0C0", ["lime"] = "#00FF00", ["aqua"] = "#00FFFF", ["cyan"] = "#00FFFF", ["fuchsia"] = "#FF00FF", ["magenta"] = "#FF00FF", ["purple"] = "#800080", ["navy"] = "#000080", ["teal"] = "#008080", ["olive"] = "#808000", ["maroon"] = "#800000", ["orange"] = "#FFA500", ["black"] = "#000000", ["lightgray"] = "#D3D3D3", ["lightgrey"] = "#D3D3D3", ["lightblue"] = "#ADD8E6", ["lightyellow"] = "#FFFFE0", ["lightgreen"] = "#90EE90", ["pink"] = "#FFC0CB" };
        static string? Color(string? value)
        {
            if (value is null) return null;
            value = value.Trim().ToLowerInvariant();
            if (Regex.Match(value, @"\A#([0-9a-f]{6})\b") is { Success: true } six) return "#" + six.Groups[1].Value.ToUpperInvariant();
            if (Regex.Match(value, @"\A#([0-9a-f])([0-9a-f])([0-9a-f])(?![0-9a-f])") is { Success: true } three) return "#" + string.Concat(three.Groups.Values.Skip(1).Select(g => g.Value + g.Value)).ToUpperInvariant();
            if (Regex.Match(value, @"\Argba?\(\s*(\d{1,3})\s*,\s*(\d{1,3})\s*,\s*(\d{1,3})\s*(?:,\s*([\d.]+)\s*)?\)") is { Success: true } rgb)
                return rgb.Groups[4].Success && rgb.Groups[4].Value.Trim('0', '.').Length == 0 ? null : "#" + string.Concat(rgb.Groups.Values.Skip(1).Take(3).Select(g => Math.Min(255, int.Parse(g.Value, CultureInfo.InvariantCulture)).ToString("X2", CultureInfo.InvariantCulture)));
            return Names.GetValueOrDefault(value.Split(' ')[0]);
        }
    }
    void Settle()
    {
        var taken = new bool[RowCount, Widths.Count];
        foreach (var c in Cells.OrderBy(c => c.Row).ThenBy(c => c.Column).ToArray())
        {
            if (taken[c.Row, c.Column]) { Cells.Remove(c); continue; }
            for (var y = c.Row; y < c.Row + c.Rows; y++) for (var x = c.Column; x < c.Column + c.Columns; x++)
                if (taken[y, x]) { if (y > c.Row) c.Rows = y - c.Row; else c.Columns = x - c.Column; }
            for (var y = c.Row; y < c.Row + c.Rows; y++) for (var x = c.Column; x < c.Column + c.Columns; x++) taken[y, x] = true;
        }
        Fill();
    }
}
