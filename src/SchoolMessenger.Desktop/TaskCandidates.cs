using System.Globalization;
using System.Text.RegularExpressions;

namespace SchoolMessenger.Desktop;

public sealed record TaskCandidate(string Title, string Evidence, string? DueDate, string? DueTime = null);
// Runs on the PC that holds the message, so the wording of a suggestion never reaches the server.
public static class TaskCandidates
{
    const string Verbs = "제출|작성|회신|준비|신청|참석|송부|입력|기재|등록|업로드|확인|검토|수합|취합|점검|참여|보내|열어|올려";
    // A request is a known action with a polite ending, or anything asked for by a date ("금요일까지 알려 주세요").
    static readonly Regex Request = new($@"({Verbs}).*(주세요|바랍니다|부탁|하세요|해요|하기|요청)|까지.*(주세요|바랍니다|부탁)", RegexOptions.NonBacktracking);
    // "혹시 이상이 있는 경우 연락 부탁드립니다", "궁금한 점은 문의해 주세요": asked only if something comes up, so not a task.
    static readonly Regex Conditional = new(@"혹시|문의|궁금|경우|있으면|있으시면|있을\s*(?:시|때)|없으면|없으시면|필요하시면|필요한\s*경우", RegexOptions.NonBacktracking);
    static readonly Regex Ended = new(@"취소|철회|제출\s*완료|제출했|제출하셨|제출하지\s*마|참석하지\s*마|참고\s*(하시기|바랍|해\s*주)|양해", RegexOptions.NonBacktracking);
    static readonly Regex Dates = new(@"(?:(\d{4})\s*년\s*)?(\d{1,2})\s*월\s*(\d{1,2})\s*일|\d{4}-\d{2}-\d{2}|오늘|내일|모레|(?:다음|이번)\s*주(?:\s*[월화수목금토일]요일)?|[월화수목금토일]요일", RegexOptions.NonBacktracking);
    // The date goes together with its weekday, time and particle, wherever it sits ("11월 7일(금) 오후 3시까지 제출" -> "제출").
    static readonly Regex DateWithSuffix = new($@"(?:{Dates})(?:\s*\([월화수목금토일]\))?(?:\s*(?:오전|오후)?\s*\d{{1,2}}\s*시(?:\s*\d{{1,2}}\s*분|\s*반)?)?\s*(?:까지|에|으로|로)?\s*", RegexOptions.NonBacktracking);
    // The hour a request is due by. "오전까지" means by noon and "퇴근 전" by the end of the school day at 17:00.
    const string TimePattern = @"(?<ap>오전|오후)\s*(?<h>\d{1,2})\s*시(?:\s*(?<m>\d{1,2})\s*분|\s*(?<half>반))?|(?<h>\d{1,2})\s*시(?:\s*(?<m>\d{1,2})\s*분|\s*(?<half>반))?\s*(?:까지|에)|(?<noon>정오)|(?<part>오전|오후)\s*(?:중|까지)|(?<end>퇴근\s*(?:시간\s*)?전)";
    static readonly Regex Times = new(TimePattern, RegexOptions.None, TimeSpan.FromSeconds(1));
    static readonly Regex TimeWords = new($@"(?:{TimePattern})\s*(?:으로|까지|에)?\s*", RegexOptions.None, TimeSpan.FromSeconds(1));
    // "담임 선생님께서는 …" names who should act; the task already belongs to that person.
    static readonly Regex Addressee = new(@"^.{0,30}?(께서는|께서|께선|에서는|선생님들?은)\s+", RegexOptions.NonBacktracking);
    static readonly Regex ObjectAction = new($@"(을|를)\s*({Verbs})", RegexOptions.NonBacktracking);
    static readonly Regex RequestEnding = new(@"(해\s*주세요|해\s*주시기\s*바랍니다|하시기\s*바랍니다|하세요|\s*주세요|\s*주시기\s*바랍니다|\s*바랍니다|\s*부탁드립니다)[.\s]*$", RegexOptions.NonBacktracking);
    static readonly Dictionary<string, string> Plain = new() { ["보내"] = "보내기", ["열어"] = "열기", ["올려"] = "올리기", ["알려"] = "알리기", ["가져와"] = "가져오기", ["챙겨"] = "챙기기" };
    static readonly Regex PlainVerb = new(@"(보내|열어|올려|알려|가져와|챙겨)$", RegexOptions.NonBacktracking);
    static readonly Regex Sentences = new(@"(?<=[.!?;])\s+|\n");
    // A suggestion saved before the deadline rule stays only if it would still be suggested: it has a deadline and is not asked "if".
    public static bool StillSuggested(string? dueDate, string evidence) => dueDate is not null && !Conditional.IsMatch(evidence);
    public static DateOnly KoreanDate(long instant) => DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(instant).ToOffset(TimeSpan.FromHours(9)).DateTime);
    static DateOnly? Parse(Match m, DateOnly today)
    {
        var text = m.Value;
        if (text == "오늘") return today;
        if (text is "내일" or "모레") return today.AddDays(text == "내일" ? 1 : 2);
        if (text.Contains('주'))
        {
            // School weeks run Monday to Friday, so "다음 주까지" means next week's Friday.
            var monday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
            var weekday = text.EndsWith("요일") ? "월화수목금토일".IndexOf(text[^3]) : 4;
            return monday.AddDays((text.StartsWith("다음") ? 7 : 0) + weekday);
        }
        if (text.EndsWith("요일")) { var day = "일월화수목금토".IndexOf(text[0]); return today.AddDays((day - (int)today.DayOfWeek + 7) % 7); }
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var iso)) return iso;
        if (int.TryParse(m.Groups[2].Value, out var month) && int.TryParse(m.Groups[3].Value, out var date))
        {
            var named = int.TryParse(m.Groups[1].Value, out var parsedYear);
            var year = named ? parsedYear : today.Year;
            // "1월 5일까지" written in December means next January: without a year, a day more than half a year back is next year's.
            if (!named && (month, date).CompareTo((today.AddMonths(-6).Month, today.AddMonths(-6).Day)) < 0 && today.Month > 6) year++;
            if (year is >= 1 and <= 9999 && month is >= 1 and <= 12 && date >= 1 && date <= DateTime.DaysInMonth(year, month)) return new DateOnly(year, month, date);
        }
        return null;
    }
    static string? TimeOf(string sentence)
    {
        var t = Times.Match(sentence);
        if (!t.Success) return null;
        if (t.Groups["noon"].Success) return "12:00";
        if (t.Groups["end"].Success) return "17:00";
        if (t.Groups["part"].Success) return t.Groups["part"].Value == "오전" ? "12:00" : "17:00";
        var hour = int.Parse(t.Groups["h"].Value, CultureInfo.InvariantCulture);
        var minute = t.Groups["half"].Success ? 30 : t.Groups["m"].Success ? int.Parse(t.Groups["m"].Value, CultureInfo.InvariantCulture) : 0;
        // A school request names afternoon hours without "오후": "4시까지" is 16:00, "10시까지" is 10:00.
        if (t.Groups["ap"].Value == "오후" ? hour < 12 : t.Groups["ap"].Value == "" && hour is >= 1 and <= 6) hour += 12;
        return hour <= 23 && minute <= 59 ? $"{hour:00}:{minute:00}" : null;
    }
    public static List<TaskCandidate> Candidates(string body, long sentAt)
    {
        var today = KoreanDate(sentAt);
        var result = new List<TaskCandidate>();
        DateOnly? announced = null;
        string? announcedTime = null;
        // ponytail: explicit request rules; a locally hosted language model can replace this if school hardware and policy permit.
        foreach (var line in Sentences.Split(body[..Math.Min(20_000, body.Length)]))
        {
            var sentence = line.Trim();
            if (sentence.Length == 0) continue;
            var matches = Dates.Matches(sentence);
            var due = matches.Count == 1 ? Parse(matches[0], today) : null;
            var time = TimeOf(sentence);
            // "내일 오후 3시 회의가 있습니다. 자료를 준비해 주세요." A request without a date takes the upcoming date and time announced before it.
            if (matches.Count == 0) { due = announced; time ??= announcedTime; }
            else if (due >= today) { announced = due; announcedTime = time; }
            // A time is only a deadline on a known day.
            if (due is null) time = null;
            // Only a request with a deadline is suggested; "확인 부탁드립니다" with no date is a courtesy, and the teacher adds an undated task by hand.
            if (due is null || !Request.IsMatch(sentence) || Ended.IsMatch(sentence) || Conditional.IsMatch(sentence)) continue;
            var title = RequestEnding.Replace(ObjectAction.Replace(TimeWords.Replace(DateWithSuffix.Replace(Addressee.Replace(sentence, ""), ""), ""), " $2"), "").Trim(' ', '.', ',');
            title = PlainVerb.Replace(title, v => Plain[v.Value]);
            if (title.Length == 0) title = sentence;
            if (title.Length > 120) title = title[..120];
            result.Add(new(title, sentence[..Math.Min(sentence.Length, 2000)], due?.ToString("yyyy-MM-dd"), time));
            if (result.Count == 10) break;
        }
        return result.DistinctBy(c => c.Evidence).ToList();
    }
}
