using System.Collections.Generic;
using System.Globalization;
using System.Linq;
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

    // Web addresses in a message, so readers can open them. Only http(s) and "www." are links; an address ends at a space,
    // at Korean text written straight after it ("…kr에서") and at closing punctuation that ends the sentence.
    static readonly Regex Address = new(@"(?<![\p{L}\p{N}@./])(?:https?://|www\.)[^\s<>""'\p{IsHangulSyllables}\p{IsHangulJamo}\p{IsHangulCompatibilityJamo}]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    public static IEnumerable<(int Start, int Length, System.Uri Target)> Links(string? text)
    {
        foreach (Match match in Address.Matches(text ?? ""))
        {
            var value = match.Value;
            while (value.Length > 0)
            {
                var last = value[^1];
                var open = last switch { ')' => '(', ']' => '[', '}' => '{', _ => '\0' };
                if (".,;:!?…·".Contains(last) || open != '\0' && value.Count(c => c == open) < value.Count(c => c == last)) value = value[..^1];
                else break;
            }
            var address = value.StartsWith("www.", System.StringComparison.OrdinalIgnoreCase) ? "http://" + value : value;
            if (System.Uri.TryCreate(address, System.UriKind.Absolute, out var target) && (target.Scheme == System.Uri.UriSchemeHttp || target.Scheme == System.Uri.UriSchemeHttps)
                && target.Host.Length > 0 && (target.Host.Contains('.') || target.Host == "localhost") && string.IsNullOrEmpty(target.UserInfo))
                yield return (match.Index, value.Length, target);
        }
    }
}
