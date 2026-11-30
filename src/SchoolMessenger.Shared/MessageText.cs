using System.Globalization;
using System.Text.RegularExpressions;

namespace SchoolMessenger.Shared;

public static class MessageText
{
    public static string Excerpt(string? text, int length = 120)
    {
        var value = Regex.Replace(text ?? "", @"\s+", " ").Trim();
        if (value.Length <= length) return value;
        var characters = StringInfo.ParseCombiningCharacters(value);
        var end = System.Array.FindLast(characters, index => index <= length);
        return value[..end] + "…";
    }

    // A reply keeps one "답장:" however many times it goes back and forth; "RE:" from older mail counts as a reply too.
    static readonly Regex ReplyMark = new(@"^\s*((답장|re)\s*:\s*)+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex ForwardMark = new(@"^\s*((전달|답장|re|fwd?)\s*:\s*)+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    public static bool IsReply(string? title) => ReplyMark.IsMatch(title ?? "");
    // What a conversation is about: the title without its "답장:" marks. Replies and the message they answer share it.
    public static string Topic(string? title) => ReplyMark.Replace(title ?? "", "").Trim();
    public static string ReplyTitle(string? title) => "답장: " + Topic(title);
    public static string ForwardTitle(string? title) => "전달: " + ForwardMark.Replace(title ?? "", "").Trim();
    // A title as shown: "답장: 답장: 회의" saved by an older program reads "답장: 회의".
    public static string Tidy(string? title) => IsReply(title) ? ReplyTitle(title) : (title ?? "");
}
