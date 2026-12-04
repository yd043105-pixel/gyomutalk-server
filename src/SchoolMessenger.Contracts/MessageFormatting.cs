using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace SchoolMessenger.Contracts;

// Image names an attachment of the same message shown in place of Text. Text is then ImageText, so the plain body, previews,
// notifications and older programs still read "[그림]" there and find the picture among the attachments.
public sealed record MessageRun(string Text, string Font = "Malgun Gothic", double Size = 12, bool Bold = false, bool Italic = false, bool Underline = false, bool Strike = false, string? Color = null, string? Highlight = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Image = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MessageTable? Table = null);
public sealed record MessageFormat(MessageRun[] Runs);

// A table in the body. The run's Text holds the words of every cell in reading order, cells of a row separated by a tab
// and rows by a new line, so older programs, previews and search read it as plain text. A cell only says how many of
// those characters are its own. A cell may run over the Right columns and Down rows next to it.
public sealed record MessageTable(int[] Widths, MessageCell[][] Rows);
public sealed record MessageCell(int Length,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int Right = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int Down = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Align = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Fill = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MessageMark[]? Marks = null);
// The look of the next Length characters of a cell; a cell without marks is plain. Size 0 is the table's usual size.
public sealed record MessageMark(int Length,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Bold = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Italic = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Underline = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Strike = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Color = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Highlight = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] double Size = 0);

public static class MessageFormatRules
{
    public static bool FontAllowed(string? font) => font is { Length: > 0 and <= 100 } && Regex.IsMatch(font, @"\A[\p{L}\p{N} ._()\-]+\z");
    public const string ImageText = "[그림]";
    // While writing, Image holds the picture's file on this PC; the program puts the uploaded attachment id there before sending.
    static bool ImageAllowed(MessageRun r) => r.Image is null || r.Image.Length is > 0 and <= 400 && !r.Image.Any(char.IsControl) && r.Text == ImageText;
    public static string[] Images(MessageFormat? format) => format?.Runs.Where(r => r?.Image is not null).Select(r => r.Image!).ToArray() ?? [];
    public const int MaxRows = 200, MaxColumns = 20, MaxCells = 500;
    static bool TableAllowed(MessageRun r)
    {
        if (r.Table is not { } table) return true;
        if (r.Image is not null || table.Widths is not { Length: > 0 and <= MaxColumns } widths || widths.Any(w => w is < 1 or > 4000) || table.Rows is not { Length: > 0 and <= MaxRows } rows) return false;
        // Every square of the table belongs to exactly one cell, and the cells use up the text exactly.
        var taken = new bool[rows.Length, widths.Length]; var length = rows.Length - 1;
        for (var y = 0; y < rows.Length; y++)
        {
            if (rows[y] is not { Length: <= MaxColumns } row) return false;
            var x = 0;
            foreach (var cell in row)
            {
                if (cell is null || cell.Length is < 0 or > 20_000 || cell.Right is < 0 or >= MaxColumns || cell.Down is < 0 or >= MaxRows || cell.Align is not (null or "center" or "right") || !ColorAllowed(cell.Fill)) return false;
                if (cell.Marks is { } marks && (marks.Length > 100 || marks.Any(m => m is null || m.Length is < 0 or > 20_000 || !ColorAllowed(m.Color) || !ColorAllowed(m.Highlight) || !(m.Size == 0 || double.IsFinite(m.Size) && m.Size is >= 6 and <= 72)) || marks.Sum(m => m.Length) != cell.Length)) return false;
                while (x < widths.Length && taken[y, x]) x++;
                if (x + cell.Right >= widths.Length || y + cell.Down >= rows.Length) return false;
                for (var dy = 0; dy <= cell.Down; dy++) for (var dx = 0; dx <= cell.Right; dx++) { if (taken[y + dy, x + dx]) return false; taken[y + dy, x + dx] = true; }
                x += cell.Right + 1;
            }
            length += row.Sum(c => c.Length) + Math.Max(0, row.Length - 1);
        }
        foreach (var square in taken) if (!square) return false;
        return length == r.Text.Length;
    }
    // Where each cell stands and its words. Only for a table that Valid accepted.
    public static IEnumerable<(int Row, int Column, MessageCell Cell, string Text)> Cells(MessageTable table, string text)
    {
        var taken = new bool[table.Rows.Length, table.Widths.Length]; var at = 0;
        for (var y = 0; y < table.Rows.Length; y++)
        {
            var x = 0;
            for (var i = 0; i < table.Rows[y].Length; i++)
            {
                var cell = table.Rows[y][i];
                while (taken[y, x]) x++;
                for (var dy = 0; dy <= cell.Down; dy++) for (var dx = 0; dx <= cell.Right; dx++) taken[y + dy, x + dx] = true;
                yield return (y, x, cell, text.Substring(at, cell.Length));
                at += cell.Length + (i < table.Rows[y].Length - 1 ? 1 : 0); x += cell.Right + 1;
            }
            at++;
        }
    }
    static bool ColorAllowed(string? color) => color is null || Regex.IsMatch(color, @"\A#[0-9a-fA-F]{6}\z");
    // The body as it is laid out: stretches of text, and tables between them. The new line on either side of a table is
    // the break around it and is left out.
    public static List<(MessageRun[]? Text, MessageRun? Table)> Layout(MessageFormat format)
    {
        var parts = new List<(MessageRun[]?, MessageRun?)>(); var words = new List<MessageRun>(); var afterTable = false;
        void Flush(bool beforeTable)
        {
            if (afterTable && words.Count > 0 && words[0].Image is null && words[0].Text.StartsWith('\n')) words[0] = words[0] with { Text = words[0].Text[1..] };
            if (beforeTable && words.Count > 0 && words[^1].Image is null && words[^1].Text.EndsWith('\n')) words[^1] = words[^1] with { Text = words[^1].Text[..^1] };
            words.RemoveAll(r => r.Text.Length == 0);
            if (words.Count > 0) parts.Add((words.ToArray(), null));
            words.Clear();
        }
        foreach (var run in format.Runs)
            if (run.Table is null) words.Add(run);
            else { Flush(true); parts.Add((null, run)); afterTable = true; }
        Flush(false);
        return parts;
    }
    public static bool Valid(MessageFormat? format, string body) => format is null || format.Runs is { Length: > 0 and <= 1000 } runs &&
        runs.All(r => r is not null && r.Text is { Length: <= 20_000 } && FontAllowed(r.Font) && double.IsFinite(r.Size) && r.Size is >= 6 and <= 72 && ColorAllowed(r.Color) && ColorAllowed(r.Highlight) && ImageAllowed(r) && TableAllowed(r)) &&
        runs.Count(r => r.Table is not null) <= 20 && runs.Sum(r => r.Table?.Rows.Sum(row => row.Length) ?? 0) <= MaxCells &&
        string.Concat(runs.Select(r => r.Text)) == body;
}
