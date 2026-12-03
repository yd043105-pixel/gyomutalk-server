using System.Text.RegularExpressions;

namespace SchoolMessenger.Contracts;

// Image names an attachment of the same message shown in place of Text. Text is then ImageText, so the plain body, previews,
// notifications and older programs still read "[그림]" there and find the picture among the attachments.
public sealed record MessageRun(string Text, string Font = "Malgun Gothic", double Size = 12, bool Bold = false, bool Italic = false, bool Underline = false, bool Strike = false, string? Color = null, string? Highlight = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Image = null);
public sealed record MessageFormat(MessageRun[] Runs);

public static class MessageFormatRules
{
    public static bool FontAllowed(string? font) => font is { Length: > 0 and <= 100 } && Regex.IsMatch(font, @"\A[\p{L}\p{N} ._()\-]+\z");
    public const string ImageText = "[그림]";
    // While writing, Image holds the picture's file on this PC; the program puts the uploaded attachment id there before sending.
    static bool ImageAllowed(MessageRun r) => r.Image is null || r.Image.Length is > 0 and <= 400 && !r.Image.Any(char.IsControl) && r.Text == ImageText;
    public static string[] Images(MessageFormat? format) => format?.Runs.Where(r => r?.Image is not null).Select(r => r.Image!).ToArray() ?? [];
    static bool ColorAllowed(string? color) => color is null || Regex.IsMatch(color, @"\A#[0-9a-fA-F]{6}\z");
    public static bool Valid(MessageFormat? format, string body) => format is null || format.Runs is { Length: > 0 and <= 1000 } runs &&
        runs.All(r => r is not null && r.Text is { Length: <= 20_000 } && FontAllowed(r.Font) && double.IsFinite(r.Size) && r.Size is >= 6 and <= 72 && ColorAllowed(r.Color) && ColorAllowed(r.Highlight) && ImageAllowed(r)) &&
        string.Concat(runs.Select(r => r.Text)) == body;
}
