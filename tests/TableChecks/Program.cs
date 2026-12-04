using System.Text.Json;
using SchoolMessenger.Contracts;
using SchoolMessenger.Desktop;

// A file argument prints what the table in it became (used to look at what Excel and Hangul really put on the clipboard).
if (args.Length > 0)
{
    foreach (var (words, found) in TableModel.FromHtml(File.ReadAllText(args[0]), args.Length > 1 ? File.ReadAllText(args[1]) : null) ?? [])
        if (found is null) Console.WriteLine("TEXT " + words);
        else
        {
            Console.WriteLine($"TABLE {found.RowCount}x{found.Widths.Count} widths {string.Join(",", found.Widths.Select(w => Math.Round(w)))}");
            foreach (var c in found.Cells) Console.WriteLine($" ({c.Row},{c.Column}) {c.Rows}x{c.Columns} {c.Align} {c.Fill} [{string.Join("|", c.Pieces.Select(p => p.Text.Replace("\n", "\\n") + (p.Mark.Bold ? "*b" : "") + p.Mark.Color))}]");
            var (body, made) = found.ToMessage(); var ok = MessageFormatRules.Valid(new MessageFormat([new MessageRun(body, Table: made)]), body);
            Console.WriteLine("valid " + ok);
        }
    return;
}
void Check(bool ok, string what) { if (!ok) throw new Exception(what); Console.WriteLine("PASS " + what); }
TableModel One(string html, string? plain = null) => TableModel.FromHtml(html, plain)!.Single(p => p.Table is not null).Table!;
string Shape(TableModel t) => string.Join(" ", t.Cells.Select(c => $"{c.Row},{c.Column}:{c.Rows}x{c.Columns}={c.Text.Replace("\n", "/")}"));
bool Valid(TableModel t) { var (text, table) = t.ToMessage(); return MessageFormatRules.Valid(new MessageFormat([new MessageRun(text, Table: table)]), text); }

// As Excel copies it: looks in a style sheet inside a comment, the fragment inside the table, a narrow column as #####.
const string excel = """
    <html xmlns:x="urn:schemas-microsoft-com:office:excel"><head><style>
    <!--table {mso-displayed-decimal-separator:"\.";}
    td {color:black; font-size:11.0pt;}
    .xl63 {font-weight:700; text-align:center; border:.5pt solid windowtext; background:#FFFFCC;}
    .xl71 {color:red; border:.5pt solid windowtext;}
    --></style></head><body><table border=0 width=288 style='border-collapse:collapse;width:216pt'>
    <!--StartFragment-->
     <col width=72 span=2 style='width:54pt'><col width=120>
     <tr height=22><td colspan=3 class=xl63 width=288>가상 반별
      명단</td></tr>
     <tr><td>1반</td><td class=xl71 align=right>1,234</td><td align=center>#######</td></tr>
     <tr><td>2반<br>
        특별</td><td align=right>010-0000</td><td>&nbsp;</td></tr>
     <tr><td></td><td></td><td></td></tr>
    <!--EndFragment--></table></body></html>
    """;
var sheet = One(excel, "가상 반별 명단\t\t\r\n1반\t1,234\t2026-12-04\r\n\"2반\n특별\"\t010-0000\t\r\n\t\t\r\n");
Check(Shape(sheet) == "0,0:1x3=가상 반별 명단 1,0:1x1=1반 1,1:1x1=1,234 1,2:1x1=2026-12-04 2,0:1x1=2반/특별 2,1:1x1=010-0000 2,2:1x1=", "Excel: merged title, line break in a cell, the hidden number behind #####, empty last row dropped: " + Shape(sheet));
Check(sheet.Cells[0] is { Align: "center", Fill: "#FFFFCC" } title && title.Pieces.All(p => p.Mark.Bold) && sheet.Cells[2] is { Align: "right" } number && number.Pieces[0].Mark.Color == "#FF0000", "Excel: bold, centred, filled title and a red number on the right");
Check(sheet.Widths.SequenceEqual([72, 72, 120]) && Valid(sheet), "Excel: column widths, and the server's rule accepts the table");

// As Hangul copies it: words around the table, a large comment of its own data, paragraphs inside cells, merged rows.
const string hangul = """
    <html><body><!--StartFragment--><p class="0"><span>앞 글</span></p><p class="0"><table style="border-collapse:collapse"><tr><td colspan="3" style="width:57.75pt;background:#ffffcc;" valign="middle"><p class="0" style="text-align:center;"><span style="font-weight:bold;">가상 반별 명단</span></p></td></tr>
    <tr><td rowspan="2" style="width:24.75pt;"><p class="0"><span lang="EN-US">1</span><span>학년</span></p></td><td style="width:22.50pt;"><p><span>1반</span></p></td><td style="width:10.50pt;"><p style="text-align:right;"><span>30</span></p></td></tr>
    <tr><td style="width:22.50pt;"><p><span>2반</span><br> <span>특별</span></p></td><td><p style="text-align:right;"><span>28</span></p></td></tr></table></p><p class="0"><span>뒤 글</span></p>
    <div><!--[data-hwpjson]{"x":"<table><tr><td>이것은 나오면 안 됨</td></tr></table>"}--></div><!--EndFragment--></body></html>
    """;
var parts = TableModel.FromHtml(hangul)!;
Check(parts.Count == 3 && parts[0].Text == "앞 글" && parts[2].Text == "뒤 글", "Hangul: the words before and after the table stay in order");
Check(Shape(parts[1].Table!) == "0,0:1x3=가상 반별 명단 1,0:2x1=1학년 1,1:1x1=1반 1,2:1x1=30 2,1:1x1=2반/특별 2,2:1x1=28" && parts[1].Table!.Cells[0] is { Align: "center", Fill: "#FFFFCC" } && parts[1].Table!.Cells[3].Align == "right" && Valid(parts[1].Table!), "Hangul: merged rows and columns, fill and alignment: " + Shape(parts[1].Table!));

Check(TableModel.FromHtml(hangul.TrimEnd()[..^1]) is { Count: 3 } cut && cut[2].Text == "뒤 글", "Hangul: the half tag at the end is not shown as words");
Check(TableModel.FromHtml("<html><body><p>표 없는 글</p></body></html>") is null, "copied words without a table are left to ordinary pasting");
Check(Shape(One("<table><tr><td>바깥<table><tr><td>안1</td><td>안2</td></tr></table></td><td onclick='x()'><script>alert(1)</script><img src=http://x/y>글</td></tr></table>")) == "0,0:1x1=바깥/안1 안2 0,1:1x1=글", "a table inside a cell becomes words; scripts and pictures are dropped");
Check(Valid(One("<table><tr><td rowspan=9>가</td><td colspan=2>나</td></tr><tr><td>다</td><td>라</td><td>마</td></tr><tr></tr></table>")), "uneven markup becomes a whole table");
Check(One("<table>" + string.Concat(Enumerable.Repeat("<tr><td>가</td></tr>", 201)) + "</table>").TooLarge && One("<table><tr>" + string.Concat(Enumerable.Repeat("<td>가</td>", 21)) + "</tr></table>").TooLarge && !One("<table>" + string.Concat(Enumerable.Repeat("<tr><td>가</td></tr>", 200)) + "</table>").TooLarge, "201 rows or 21 columns are too large, 200 rows are not");
Check(One("<table>" + string.Concat(Enumerable.Repeat("<tr>" + string.Concat(Enumerable.Repeat("<td>가</td>", 10)) + "</tr>", 51)) + "</table>").TooLarge && !One("<table>" + string.Concat(Enumerable.Repeat("<tr>" + string.Concat(Enumerable.Repeat("<td>가</td>", 10)) + "</tr>", 50)) + "</table>").TooLarge, "more than 500 cells are too large, 50 rows of 10 are not");
var clock = System.Diagnostics.Stopwatch.StartNew(); Check(One("<table>" + string.Concat(Enumerable.Repeat("<tr>" + string.Concat(Enumerable.Repeat("<td>가</td>", 26)) + "</tr>", 5000)) + "</table>").TooLarge && clock.ElapsedMilliseconds < 5000, $"a whole sheet is refused quickly");

// Out and back again, and by way of the markup put on the clipboard.
foreach (var (name, table) in new[] { ("Excel", sheet), ("Hangul", parts[1].Table!) })
{
    var (text, made) = table.ToMessage();
    Check(Shape(TableModel.FromMessage(made, text)) == Shape(table), name + ": the same after saving and opening");
    var json = JsonSerializer.Serialize(new MessageFormat([new MessageRun(text, Table: made)]), new JsonSerializerOptions(JsonSerializerDefaults.Web));
    var back = JsonSerializer.Deserialize<MessageFormat>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    Check(MessageFormatRules.Valid(back, text) && Shape(TableModel.FromMessage(back.Runs[0].Table!, text)) == Shape(table) && !json.Contains("\"align\":null"), name + ": the same after being sent");
    var copied = TableModel.ClipboardHtml(table.ToHtml());
    Check(Shape(One(copied)) == Shape(table) && One(copied).Cells[0] is { Align: "center", Fill: "#FFFFCC" }, name + ": the same after being copied out of the message");
}
var edited = TableModel.FromMessage(parts[1].Table!.ToMessage().Table, parts[1].Table!.ToMessage().Text);
edited.InsertRow(2); Check(Shape(edited) == "0,0:1x3=가상 반별 명단 1,0:3x1=1학년 1,1:1x1=1반 1,2:1x1=30 2,1:1x1= 2,2:1x1= 3,1:1x1=2반/특별 3,2:1x1=28" && Valid(edited), "a row added inside a merged cell makes it taller");
edited.DeleteRow(2); edited.InsertColumn(3); edited.DeleteColumn(3); Check(Shape(edited) == Shape(parts[1].Table!) && Valid(edited), "rows and columns added and taken away again");
edited.DeleteRow(0); Check(Shape(edited).StartsWith("0,0:2x1=1학년") && Valid(edited), "the title row can be deleted");

// What a message may not carry.
var (good, kept) = sheet.ToMessage();
bool Accept(string text, MessageTable table, string? image = null) => MessageFormatRules.Valid(new MessageFormat([new MessageRun(text, Image: image, Table: table)]), text);
Check(Accept(good, kept) && !Accept(good + "x", kept) && !Accept(good, kept with { Widths = [10, 10] }) && !Accept(good, kept with { Rows = [.. kept.Rows, []] }) && !Accept(good, kept with { Rows = kept.Rows.Select((r, i) => i == 0 ? [r[0] with { Right = 5 }] : r).ToArray() })
    && !Accept(good, kept with { Rows = kept.Rows.Select((r, i) => i == 0 ? [r[0] with { Fill = "url(x)" }] : r).ToArray() }) && !Accept(good, kept with { Rows = kept.Rows.Select((r, i) => i == 0 ? [r[0] with { Marks = [new MessageMark(1)] }] : r).ToArray() }), "a table whose cells, text or colours do not fit is refused");
Check(MessageFormatRules.Valid(JsonSerializer.Deserialize<MessageFormat>("""{"Runs":[{"Text":"표 이전 메시지","Font":"Malgun Gothic","Size":12}]}""")!, "표 이전 메시지"), "messages from before tables still read");
var layout = MessageFormatRules.Layout(new MessageFormat([new MessageRun("앞"), new MessageRun("\n"), new MessageRun(good, Table: kept), new MessageRun("\n"), new MessageRun("뒤")]));
Check(layout.Count == 3 && layout[0].Text![0].Text == "앞" && layout[2].Text![0].Text == "뒤", "the breaks around a table are not shown as empty lines");
Console.WriteLine("ok");
