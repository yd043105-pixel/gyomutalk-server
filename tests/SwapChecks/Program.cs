// Lesson trades on a teacher's PC, at school size: made-up schools of 15 and 30 classes (5 or 10 per grade), 26 to 31 lessons
// a week, and in every grade 3–4 elective subjects of 3 hours that move the whole grade together (이동수업). For each school
// it times the picker (one lesson's trades), 교체 도우미 and 자동으로 정리해 보기, and an independent checker written apart from
// SwapEngine re-checks every answer: no teacher in two classes by the clock, every elective block still together, nothing
// into a marked period or a time kept out, and every trade inside the school's range.
//   dotnet run -c Release                      the measurements and the check
//   dotnet run -c Release -- part <n> [perGrade] [weekly]   one part (1 to 3 together, 4, 5 or 6), so that parts run side by side
//   dotnet run -c Release -- export <file> <perGrade> <weekly>   a school for the server round trip
//   dotnet run -c Release -- plans <swap-data.json> <out.json>    requests from the server's own data, to send back to it
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using SchoolMessenger.Contracts;

var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = false };
if (args.Length > 0 && args[0] == "export") { Export(args[1], int.Parse(args[2]), int.Parse(args[3])); return 0; }
if (args.Length > 0 && args[0] == "plans") { Plans(args[1], args[2]); return 0; }

var part = args.Length > 1 && args[0] == "part" ? int.Parse(args[1]) : 0; var size = part > 0 && args.Length > 2 ? int.Parse(args[2]) : 0; var hours = part > 0 && args.Length > 3 ? int.Parse(args[3]) : 0;
bool Runs(int number, int perGrade = 0) => (part == 0 || part == number) && (size == 0 || perGrade == 0 || size == perGrade);
var monday = new DateOnly(2026, 12, 7);
var clock = new DateTimeOffset(2026, 12, 7, 7, 0, 0, TimeSpan.FromHours(9));
var faults = 0;
Console.WriteLine("학급  주시수  | 고르기(후보 초록/주황, ms 평균/최대) | 도우미(성공, 교체수, 같은날, ms 평균/최대) | 자동정리(성공, 추가교체, ms 평균/최대) | 묶음 고르기(초록/주황) | 검사 위반");
foreach (var perGrade in new[] { 10, 5 }.Where(n => Runs(1, n)))
    foreach (var weekly in new[] { 26, 27, 28, 29, 30, 31 }.Where(w => hours == 0 || w == hours))
    {
        var school = Generate(perGrade, weekly, 1000 + perGrade * 100 + weekly, monday);
        var data = school.Data;
        var random = new Random(perGrade * 1000 + weekly);
        var week0 = data.Slots.Where(s => string.CompareOrdinal(s.Position.Date, monday.AddDays(5).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)) < 0).ToArray();
        var violations = new List<string>();

        // 1. The picker: one lesson's trades over three weeks.
        var engine = new SwapEngine(data with { Manager = true }, clock);
        var pickTimes = new List<double>(); var clean = 0; var tangled = 0;
        foreach (var slot in Sample(week0, 200, random))
        {
            var watch = Stopwatch.StartNew(); var options = engine.Options(slot.Position); pickTimes.Add(watch.Elapsed.TotalMilliseconds);
            clean += options.Count(o => !o.Overlap); tangled += options.Count(o => o.Overlap);
            foreach (var option in options.Where(o => !o.Overlap).Take(3)) Check(data, option.Exchanges, true, violations, "고르기");
        }
        var electiveClean = 0; var electiveTangled = 0; var electives = week0.Where(s => s.Lesson.Subject.StartsWith("선택", StringComparison.Ordinal)).ToArray();
        foreach (var slot in Sample(electives, 40, random))
        {
            var options = engine.Options(slot.Position); electiveClean += options.Count(o => !o.Overlap); electiveTangled += options.Count(o => o.Overlap);
            foreach (var option in options.Where(o => !o.Overlap).Take(3)) Check(data, option.Exchanges, true, violations, "묶음 고르기");
        }

        // 2. 교체 도우미: a teacher empties one period (sometimes two in a row) of this week.
        var helpTimes = new List<double>(); var helped = 0; var helpTrades = new List<int>(); var sameDay = 0; var asked = 0;
        foreach (var slot in Sample(week0.Where(s => !engine.IsFixed(s.Position)).ToArray(), 120, random))
        {
            var teacher = slot.Lesson.TeacherId;
            var vacate = new List<TimetableTime> { new(slot.Position.Date, slot.Position.Period) };
            if (random.NextDouble() < 0.25 && week0.Any(s => s.Lesson.TeacherId == teacher && s.Position.Date == slot.Position.Date && s.Position.Period == slot.Position.Period + 1))
                vacate.Add(new(slot.Position.Date, slot.Position.Period + 1));
            var mine = new SwapEngine(data with { UserId = teacher, Manager = false }, clock);
            var watch = Stopwatch.StartNew(); var result = mine.Suggest(vacate.ToArray()); helpTimes.Add(watch.Elapsed.TotalMilliseconds); asked++;
            if (result.Plans.Length == 0) continue;
            helped++; var best = result.Plans[0];
            helpTrades.Add(best.Exchanges.GroupBy(e => (e.First.Date, e.First.Period, e.Second.Date, e.Second.Period)).Count()); if (best.SameDay) sameDay++;
            foreach (var plan in result.Plans) { Check(data, plan.Exchanges, false, violations, "도우미"); Emptied(data, plan.Exchanges, teacher, vacate, violations); }
        }

        // 3. 자동으로 정리해 보기: an orange trade, then the server's search for what places the lesson left in two places.
        var fixTimes = new List<double>(); var fixedOk = 0; var fixSteps = new List<int>(); var tried = 0;
        foreach (var slot in Sample(week0, 400, random))
        {
            if (tried >= 100) break;
            var orange = engine.Options(slot.Position).Where(o => o.Overlap).ToArray();
            if (orange.Length == 0) continue;
            var first = orange[random.Next(orange.Length)];
            var fresh = new SwapEngine(data with { Manager = true }, clock);
            if (!fresh.Draft(first.Exchanges)) { violations.Add("주황 후보를 다시 적용할 수 없음"); continue; }
            tried++;
            var watch = Stopwatch.StartNew(); var steps = fresh.Untangle(); fixTimes.Add(watch.Elapsed.TotalMilliseconds);
            if (steps.Length == 0) continue;
            fixedOk++; fixSteps.Add(steps.Length);
            Check(data, first.Exchanges.Concat(steps.SelectMany(s => s.Exchanges)).ToArray(), true, violations, "자동정리");
        }

        faults += violations.Count;
        foreach (var v in violations.Distinct().Take(5)) Console.WriteLine("  위반: " + v);
        static string Ms(List<double> t) => t.Count == 0 ? "-" : $"{t.Average():0.0}/{t.Max():0}";
        Console.WriteLine($"{perGrade * 3,3}  {weekly,4}    | {clean / 200.0,5:0.0}/{tangled / 200.0,5:0.0}  {Ms(pickTimes),9} | " +
            $"{helped,3}/{asked} {(helpTrades.Count == 0 ? 0 : helpTrades.Average()),4:0.0} {sameDay,3}  {Ms(helpTimes),10} | {fixedOk,3}/{tried} {(fixSteps.Count == 0 ? 0 : fixSteps.Average()),4:0.0}  {Ms(fixTimes),10} | " +
            $"{electiveClean / 40.0,5:0.0}/{electiveTangled / 40.0,5:0.0} | {violations.Count}");
    }
// 4. 교체 도우미 with a colleague (a trip together) and a subject kept out of trades (creative activities): both teachers'
//    periods empty, plans that move fewer of the others' lessons first, and the kept subject never moves.
if (Runs(4))
{
    var school = Generate(5, 28, 4242, monday);
    var random = new Random(4242);
    var week0 = school.Data.Slots.Where(s => string.CompareOrdinal(s.Position.Date, monday.AddDays(5).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)) < 0).ToArray();
    var keep = week0.Select(s => s.Lesson.Subject).Where(s => !s.StartsWith("선택", StringComparison.Ordinal)).Distinct().Order(StringComparer.Ordinal).First();
    var data = school.Data with { KeptSubjects = [keep] };
    var violations = new List<string>(); var asked = 0; var helped = 0;
    var free = week0.Where(s => s.Lesson.Subject != keep && !s.Lesson.Subject.StartsWith("선택", StringComparison.Ordinal)).ToArray();
    foreach (var slot in Sample(free, 40, random))
    {
        var teacher = slot.Lesson.TeacherId;
        var partner = free.Where(s => s.Position.Date == slot.Position.Date && s.Lesson.TeacherId != teacher).OrderBy(_ => random.Next()).FirstOrDefault();
        if (partner is null) continue;
        var vacate = new List<TimetableTime> { new(slot.Position.Date, slot.Position.Period) };
        if (partner.Position.Period != slot.Position.Period) vacate.Add(new(partner.Position.Date, partner.Position.Period));
        var mine = new SwapEngine(data with { UserId = teacher, Manager = false }, clock);
        var result = mine.Suggest(vacate.ToArray(), also: [partner.Lesson.TeacherId]); asked++;
        if (result.Plans.Length == 0) continue;
        helped++;
        for (var i = 1; i < result.Plans.Length; i++)
            if (result.Plans[i].MovedLessons < result.Plans[i - 1].MovedLessons) violations.Add("도우미: 다른 선생님 수업을 더 많이 옮기는 안이 앞에 옴");
        foreach (var plan in result.Plans)
        {
            Check(data, plan.Exchanges, false, violations, "함께 비우기");
            Emptied(data, plan.Exchanges, teacher, vacate, violations); Emptied(data, plan.Exchanges, partner.Lesson.TeacherId, vacate, violations);
            var lessons = data.Slots.ToDictionary(s => s.Position, s => s.Lesson);
            var others = plan.Exchanges.SelectMany(e => new[] { e.First, e.Second }).Distinct().Count(p => lessons[p].TeacherId != teacher && lessons[p].TeacherId != partner.Lesson.TeacherId);
            if (others != plan.MovedLessons) violations.Add($"도우미: 옮기는 다른 선생님 수업 수가 틀림({plan.MovedLessons}, 실제 {others})");
        }
    }
    var keptLesson = week0.First(s => s.Lesson.Subject == keep);
    if (new SwapEngine(data with { UserId = keptLesson.Lesson.TeacherId, Manager = false }, clock).Options(keptLesson.Position).Length > 0) violations.Add("교체하지 않는 과목에 교체 후보가 나옴");
    if (new SwapEngine(data with { Manager = true }, clock).Options(keptLesson.Position).Length == 0) violations.Add("시간표 담당자도 교체하지 않는 과목을 옮길 수 없음");
    if (!SubjectSearch.Matches("화법과 작문", "ㅎㅂ") || !SubjectSearch.Matches("화법과 작문", "법과작") || !SubjectSearch.Matches("사회·문화", "ㅁㅎ") || SubjectSearch.Matches("화법과 작문", "ㅈㅎ"))
        violations.Add("과목 초성 찾기가 틀림");
    faults += violations.Count;
    foreach (var v in violations.Distinct().Take(5)) Console.WriteLine("  위반: " + v);
    Console.WriteLine($"함께 비우기: {helped}/{asked}개 교체안 찾음, 교체하지 않는 과목 ‘{keep}’ · 위반 {violations.Count}");
}
// 5. 교체 도우미 finds the fewest other teachers' lessons moved: a teacher's whole day (2–3 lessons) emptied. Up to 0.2.2 it showed
//    the best of the first 40 requests found nearest first, which in made-up schools moved 19 more lessons in 10 of 24 such days.
//    The search must never move more than that quick search, its first request must be the fewest of those it shows, and a request
//    it calls the fewest must stay so when it is given three times as long.
foreach (var (perGrade, weekly) in new[] { (5, 28), (10, 29) }.Where(x => Runs(5, x.Item1)))
{
    var school = Generate(perGrade, weekly, 1000 + perGrade * 100 + weekly, monday);
    var data = school.Data; var random = new Random(perGrade * 31 + weekly);
    var week0 = data.Slots.Where(s => string.CompareOrdinal(s.Position.Date, monday.AddDays(5).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)) < 0).ToArray();
    var probe = new SwapEngine(data with { Manager = true }, clock);
    var days = week0.Where(s => !probe.IsFixed(s.Position)).GroupBy(s => (s.Lesson.TeacherId, s.Position.Date))
        .Select(g => (g.Key.TeacherId, g.Key.Date, Periods: g.Select(s => s.Position.Period).Distinct().Order().ToArray()))
        .Where(x => x.Periods.Length is 2 or 3).OrderBy(_ => random.Next()).Take(8).ToArray();
    var violations = new List<string>(); var fewer = new List<int>(); var proven = 0; var times = new List<double>();
    foreach (var (teacher, date, periods) in days)
    {
        var vacate = periods.Select(p => new TimetableTime(date, p)).ToArray();
        SwapEngine Mine() => new(data with { UserId = teacher, Manager = false }, clock);
        var quick = Mine().SuggestQuick(vacate);
        var watch = Stopwatch.StartNew(); var best = Mine().Suggest(vacate); times.Add(watch.Elapsed.TotalMilliseconds);
        foreach (var plan in best.Plans) { Check(data, plan.Exchanges, false, violations, "가장 적게"); Emptied(data, plan.Exchanges, teacher, vacate.ToList(), violations); }
        if (best.Plans.Skip(1).Any(p => p.MovedLessons < best.Plans[0].MovedLessons)) violations.Add("도우미: 첫 교체안보다 적게 옮기는 안이 뒤에 있음");
        if (quick.Plans.Length > 0 && (best.Plans.Length == 0 || best.Plans[0].MovedLessons > quick.Plans.Min(p => p.MovedLessons)))
            violations.Add($"도우미: 예전 방식보다 다른 선생님 수업을 더 많이 옮김({(best.Plans.Length == 0 ? "못 찾음" : best.Plans[0].MovedLessons)} > {quick.Plans.Min(p => p.MovedLessons)})");
        if (quick.Plans.Length > 0 && best.Plans.Length > 0) fewer.Add(quick.Plans.Min(p => p.MovedLessons) - best.Plans[0].MovedLessons);
        if (best.Complete && best.Plans.Length > 0)
        {
            proven++;
            var longer = Mine().Suggest(vacate, SwapEngine.DefaultBudgetMs * 3);
            if (longer.Plans.Length == 0 || longer.Plans[0].MovedLessons != best.Plans[0].MovedLessons) violations.Add("도우미: 가장 적다고 한 교체안보다 적게 옮기는 안이 있음");
        }
    }
    faults += violations.Count;
    foreach (var v in violations.Distinct().Take(5)) Console.WriteLine("  위반: " + v);
    Console.WriteLine($"가장 적게 옮기기 {perGrade * 3}학급: 하루 비우기 {days.Length}건, 가장 적음을 확인 {proven}건, 예전 방식보다 적게 옮김 {fewer.Count(f => f > 0)}건(평균 {fewer.Where(f => f > 0).DefaultIfEmpty().Average():0.0}개), " +
        $"시간 평균 {times.Average() / 1000:0.0}초·최대 {times.Max() / 1000:0.0}초 · 위반 {violations.Count}");
}
// 6. 교체 도우미 looks on the same day first, then 7 and 14 days either side when the teacher asks: no plan leaves its reach or
//    touches a lesson that has begun, a trade within the day is never missed, and "none" is only said when there is none. The
//    clock stands on Wednesday morning in the second period, so days before it are past.
if (Runs(6))
{
    var midweek = new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.FromHours(9)); var now = "10:00"; const string today = "2026-12-09";
    foreach (var (perGrade, weekly, weeks) in new[] { (5, 28, 2), (10, 30, 2), (5, 30, 0), (5, 29, 1) }.Where(x => Runs(6, x.Item1)))
    {
        var school = Generate(perGrade, weekly, 7000 + perGrade * 100 + weekly, monday);
        var data = school.Data with { SwapWeeks = weeks }; var random = new Random(perGrade * 77 + weekly);
        var probe = new SwapEngine(data with { Manager = true }, midweek);
        var last = monday.AddDays(11).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var open = data.Slots.Where(s => string.CompareOrdinal(s.Position.Date, today) > 0 && string.CompareOrdinal(s.Position.Date, last) <= 0 && !probe.IsFixed(s.Position)).ToArray();
        var violations = new List<string>(); var times = new List<double>(); var found = new int[SwapEngine.HelperReach.Length]; var none = 0; var asked = 0; var refilled = 0;
        // One period, then a teacher's whole day: with all seven periods emptied nothing can stay on the day.
        var requests = Sample(open, 25, random).Select(s => (s.Lesson.TeacherId, s.Position.Date, Periods: new[] { s.Position.Period }))
            .Concat(Sample(open, 6, random).Select(s => (s.Lesson.TeacherId, s.Position.Date, Periods: Enumerable.Range(1, 7).ToArray()))).ToArray();
        foreach (var (teacher, date, periods) in requests)
        {
            asked++;
            var vacate = periods.Select(p => new TimetableTime(date, p)).ToArray();
            SwapEngine Mine() => new(data with { UserId = teacher, Manager = false }, midweek);
            int Apart(string d) => Math.Abs(DateOnly.ParseExact(d, "yyyy-MM-dd", CultureInfo.InvariantCulture).DayNumber - DateOnly.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture).DayNumber);
            int? days = 0;
            while (days is { } reach)
            {
                var watch = Stopwatch.StartNew(); var result = Mine().Suggest(vacate, days: reach); if (reach == 0) times.Add(watch.Elapsed.TotalMilliseconds);
                foreach (var plan in result.Plans)
                {
                    Check(data, plan.Exchanges, false, violations, "단계 찾기"); Emptied(data, plan.Exchanges, teacher, vacate.ToList(), violations);
                    foreach (var p in plan.Exchanges.SelectMany(e => new[] { e.First, e.Second }))
                    {
                        if (Apart(p.Date) > reach) violations.Add($"단계 찾기: {SwapEngine.ReachName(reach)} 밖의 날짜와 교체");
                        if (string.CompareOrdinal(p.Date, today) < 0 || p.Date == today && string.CompareOrdinal(Times(data.Grades[p.ClassId], p.Period).Start, now) <= 0) violations.Add("단계 찾기: 이미 지난 수업과 교체");
                    }
                    if (reach == 0 && !plan.SameDay) violations.Add("단계 찾기: 같은 날 단계에서 다른 날과 교체");
                }
                if (reach == 0 && periods.Length == 7 && result.Plans.Length > 0) violations.Add("단계 찾기: 하루를 모두 비우는데 같은 날 교체안이 나옴");
                if (reach == 0 && result.Plans.Length == 0 && periods.Length == 1)
                {
                    var at = data.Slots.First(s => s.Lesson.TeacherId == teacher && s.Position.Date == date && s.Position.Period == periods[0]).Position;
                    // A trade that brings another of the teacher's own lessons into the period (two elective blocks) does not empty it.
                    bool Empties(TimetableSwapOption option) { var left = new List<string>(); Emptied(data, option.Exchanges, teacher, vacate.ToList(), left); return left.Count == 0; }
                    var direct = Mine().Options(at, [date], allowOverlap: false);
                    if (direct.Any(Empties)) violations.Add("단계 찾기: 같은 날 바로 바꿀 수 있는데 없다고 함");
                    else if (direct.Length > 0) refilled++;
                }
                if (result.Plans.Length > 0) { found[Array.IndexOf(SwapEngine.HelperReach, reach)]++; break; }
                days = Mine().WiderReach(date, reach);
                if (days is null) none++;
            }
            if (weeks == 0 && Mine().Reach(date, 14).Any(d => SwapEngine.WeekOf(d) != SwapEngine.WeekOf(date))) violations.Add("단계 찾기: 학교가 정한 교체 범위를 넘음");
        }
        faults += violations.Count;
        foreach (var v in violations.Distinct().Take(5)) Console.WriteLine("  위반: " + v);
        Console.WriteLine($"단계 찾기 {perGrade * 3}학급(교체 범위 {weeks}주): {asked}건 중 같은 날 {found[0]}·7일 {found[1]}·14일 {found[2]}·없음 {none}(바꾸면 자기 수업이 도로 들어오는 경우 {refilled}), 같은 날 찾기 평균 {times.Average():0}ms·최대 {times.Max():0}ms · 위반 {violations.Count}");
    }
}
Console.WriteLine(faults == 0 ? "PASS 모든 교체안이 독립 검사를 통과했습니다." : $"FAIL 위반 {faults}건");
return faults == 0 ? 0 : 1;

static IEnumerable<T> Sample<T>(T[] items, int count, Random random) => items.Length == 0 ? [] : Enumerable.Range(0, count).Select(_ => items[random.Next(items.Length)]);

// ── The independent check: plain loops over the timetable, nothing shared with SwapEngine but the clock of each period ──
static void Check(TimetableSwapData data, TimetableExchange[] exchanges, bool manager, List<string> faults, string what)
{
    var lessons = data.Slots.ToDictionary(s => s.Position, s => s.Lesson);
    var seen = new HashSet<TimetablePosition>();
    var dates = data.Dates.ToHashSet();
    int Week(string d) => DateOnly.ParseExact(d, "yyyy-MM-dd", CultureInfo.InvariantCulture).DayNumber / 7;
    foreach (var e in exchanges)
    {
        if (e.First.ClassId != e.Second.ClassId) { faults.Add(what + ": 다른 학급끼리 교체"); return; }
        if (!seen.Add(e.First) || !seen.Add(e.Second)) { faults.Add(what + ": 같은 칸을 두 번 옮김"); return; }
        if (!lessons.ContainsKey(e.First) || !lessons.ContainsKey(e.Second)) { faults.Add(what + ": 빈 칸과 교체"); return; }
        if (!dates.Contains(e.First.Date) || !dates.Contains(e.Second.Date)) { faults.Add(what + ": 범위 밖 날짜"); return; }
        if (Math.Abs(Week(e.First.Date) - Week(e.Second.Date)) > data.SwapWeeks) { faults.Add(what + ": 교체 범위를 넘음"); return; }
    }
    var after = new Dictionary<TimetablePosition, TimetableSlot>(lessons);
    foreach (var e in exchanges) { after[e.First] = lessons[e.Second] with { Period = e.First.Period }; after[e.Second] = lessons[e.First] with { Period = e.Second.Period }; }
    // Each elective block: in every class of the grade, at exactly the same periods.
    foreach (var rule in data.Rules)
    {
        var where = rule.Members.Select(m => after.Where(l => l.Key.ClassId == m.ClassId && l.Value.Subject == m.Subject).Select(l => (l.Key.Date, l.Key.Period)).ToHashSet()).ToArray();
        if (where.Any(w => !w.SetEquals(where[0]))) { faults.Add(what + $": 묶음 ‘{rule.Name}’이 갈라짐"); return; }
    }
    // Teachers: no two lessons whose clock times overlap on a day (the lessons of one elective block are one lesson each class).
    foreach (var day in after.GroupBy(l => (l.Value.TeacherId, l.Key.Date)))
    {
        var times = day.Select(l => (l.Key, Time: Times(data.Grades[l.Key.ClassId], l.Key.Period))).ToArray();
        for (var i = 0; i < times.Length; i++)
            for (var j = i + 1; j < times.Length; j++)
                if (string.CompareOrdinal(times[i].Time.Start, times[j].Time.End) < 0 && string.CompareOrdinal(times[j].Time.Start, times[i].Time.End) < 0)
                { faults.Add(what + $": {day.Key.TeacherId} 선생님이 {day.Key.Date}에 두 반에 들어감"); return; }
    }
    var marks = data.Unavailable.Select(u => (u.TeacherId, u.Date, u.Period)).ToHashSet();
    foreach (var p in seen)
    {
        var before = lessons[p]; var now = after[p];
        if (before.Subject == now.Subject && before.TeacherId == now.TeacherId) continue;
        if (marks.Contains((now.TeacherId, p.Date, p.Period))) { faults.Add(what + ": 수업 불가 시간에 수업이 들어감"); return; }
        if (!manager && Fixed(data, p)) { faults.Add(what + ": 교체하지 않는 시간을 바꿈"); return; }
    }
}
static void Emptied(TimetableSwapData data, TimetableExchange[] exchanges, string teacher, List<TimetableTime> vacate, List<string> faults)
{
    var after = data.Slots.ToDictionary(s => s.Position, s => s.Lesson);
    var before = new Dictionary<TimetablePosition, TimetableSlot>(after);
    foreach (var e in exchanges) { after[e.First] = before[e.Second]; after[e.Second] = before[e.First]; }
    if (after.Any(l => l.Value.TeacherId == teacher && vacate.Any(v => v.Date == l.Key.Date && v.Period == l.Key.Period))) faults.Add("도우미: 비울 시간이 비지 않음");
}
static (string Start, string End) Times(int grade, int period) { var p = SchoolDay.Lessons(grade).First(x => x.Number == period); return (p.Start, p.End); }
static bool Fixed(TimetableSwapData data, TimetablePosition p)
{
    var day = DateOnly.ParseExact(p.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    return data.FixedTimes.Any(t => t.Weekday == ((int)day.DayOfWeek + 6) % 7 + 1 && t.Period == p.Period && (t.Grade == 0 || data.Grades[p.ClassId] == t.Grade)) ||
        data.KeptSubjects is { } kept && data.Slots.Any(s => s.Position == p && kept.Contains(s.Lesson.Subject));
}

// ── A made-up school ──
// Lessons per day for a week of this many lessons: five days, seven periods at most.
static int[] Days(int weekly) => weekly switch { 26 => [6, 5, 5, 5, 5], 27 => [6, 6, 5, 5, 5], 28 => [6, 6, 6, 5, 5], 29 => [6, 6, 6, 6, 5], 30 => [6, 6, 6, 6, 6], 31 => [7, 6, 6, 6, 6], _ => throw new ArgumentException("26~31") };
static School Generate(int perGrade, int weekly, int seed, DateOnly monday)
{
    var watch = Stopwatch.StartNew();
    for (var attempt = 0; attempt < 60; attempt++)
        if (TryGenerate(perGrade, weekly, new Random(seed + attempt * 7919), monday) is { } school)
        { Console.Error.WriteLine($"  {perGrade * 3}학급 주 {weekly}시간 시간표: {attempt + 1}번째 시도, {watch.Elapsed.TotalSeconds:0.0}초, 교사 {school.Data.Slots.Select(s => s.Lesson.TeacherId).Distinct().Count()}명"); return school; }
    throw new InvalidOperationException($"{perGrade * 3}학급 주 {weekly}시간 시간표를 만들지 못했습니다.");
}
static School? TryGenerate(int perGrade, int weekly, Random random, DateOnly monday)
{
    var days = Days(weekly);
    var classes = Enumerable.Range(0, perGrade * 3).Select(i => (Id: $"c{i:00}", Name: $"{i / perGrade + 1}학년 {i % perGrade + 1}반", Grade: i / perGrade + 1)).ToArray();
    var slots = Enumerable.Range(0, 5).SelectMany(d => Enumerable.Range(1, days[d]).Select(p => (Day: d, Period: p))).ToArray();
    (string[] Names, int Hours)[] regular = [(["국어"], 4), (["수학"], 4), (["영어"], 4), (["한국사"], 3), (["통합사회"], 3), (["통합과학"], 3), (["체육"], 2), (["음악"], 2), (["미술"], 2), (["정보"], 2), (["진로"], 1), (["기술가정"], 2), (["제2외국어"], 2), (["과학탐구실험"], 1), (["독서"], 2)];
    var shared = new HashSet<string> { "체육", "음악", "미술", "정보" };
    var teachers = new List<string>(); var load = new Dictionary<string, int>();
    string NewTeacher() { var id = $"t{teachers.Count:000}"; teachers.Add(id); load[id] = 0; return id; }
    // Who teaches what to each class: a subject's classes are shared by as few teachers as keeps them under 14 hours; the arts and
    // P.E. teachers work across grades, so their periods are compared by the clock (3학년 has lunch at another time).
    var lessons = new List<(string Class, string Subject, string Teacher)>();
    var electiveHours = new Dictionary<int, int> { [1] = 9, [2] = 12, [3] = 12 };
    var plan = new Dictionary<int, List<(string Subject, int Hours)>>();
    for (var g = 1; g <= 3; g++)
    {
        var left = weekly - electiveHours[g]; var list = new List<(string, int)>();
        foreach (var (subjects, hours) in regular) { if (left <= 0) break; var h = Math.Min(hours, left); list.Add((subjects[0], h)); left -= h; }
        plan[g] = list;
    }
    var pools = new Dictionary<string, List<string>>();
    foreach (var subject in plan.Values.SelectMany(l => l.Select(x => x.Subject)).Distinct())
    {
        var groups = shared.Contains(subject) ? new[] { 0 } : new[] { 1, 2, 3 };
        foreach (var g in groups)
        {
            var rooms = classes.Where(c => (g == 0 || c.Grade == g) && plan[c.Grade].Any(x => x.Subject == subject)).ToArray();
            var key = subject + g; pools[key] = [];
            var current = NewTeacher(); pools[key].Add(current);
            foreach (var room in rooms)
            {
                var hours = plan[room.Grade].First(x => x.Subject == subject).Hours;
                if (load[current] + hours > (int)Math.Round(weekly * 0.55)) { current = NewTeacher(); pools[key].Add(current); }
                load[current] += hours;
                lessons.AddRange(Enumerable.Range(0, hours).Select(_ => (room.Id, subject, current)));
            }
        }
    }
    // Elective blocks: per grade 3 (1학년) or 4 subjects of 3 hours, each class with its own teacher, the whole grade at once.
    var cells = new Dictionary<(string Class, int Day, int Period), (string Subject, string Teacher)>();
    var busy = new Dictionary<(string Teacher, int Day), List<(string Start, string End)>>();
    bool Free(string teacher, int day, int grade, int period)
    { var t = Times(grade, period); return !busy.TryGetValue((teacher, day), out var list) || !list.Any(x => string.CompareOrdinal(t.Start, x.End) < 0 && string.CompareOrdinal(x.Start, t.End) < 0); }
    void Take(string teacher, int day, int grade, int period) { if (!busy.TryGetValue((teacher, day), out var list)) busy[(teacher, day)] = list = []; list.Add(Times(grade, period)); }
    var rules = new List<TimetableBundleRule>();
    var electiveStaff = new Dictionary<int, List<string>>();
    bool times0(string teacher) => false;
    for (var g = 1; g <= 3; g++)
    {
        var blocks = electiveHours[g] / 3; var rooms = classes.Where(c => c.Grade == g).ToArray();
        var open = slots.OrderBy(_ => random.Next()).ToList();
        for (var b = 0; b < blocks; b++)
        {
            var subject = "선택" + (char)('A' + b);
            // Elective teachers: the grade's own, each teaching one class group in two of the blocks (or one), as elective
            // subjects are mostly taught by teachers of those subjects.
            electiveStaff.TryGetValue(g, out var gradeStaff); gradeStaff ??= electiveStaff[g] = [];
            var staff = gradeStaff.Where(s => load[s] + 3 <= 12 && !times0(s)).Take(rooms.Length).ToList();
            while (staff.Count < rooms.Length) { var fresh = NewTeacher(); gradeStaff.Add(fresh); staff.Add(fresh); }
            var times = new List<(int Day, int Period)>();
            foreach (var slot in open.ToArray())
            {
                if (times.Count == 3) break;
                if (times.Any(t => t.Day == slot.Day)) continue;
                if (!staff.All(s => Free(s, slot.Day, g, slot.Period))) continue;
                times.Add(slot); open.Remove(slot);
            }
            if (times.Count < 3) return null;
            for (var i = 0; i < rooms.Length; i++)
            {
                load[staff[i]] += 3;
                foreach (var (day, period) in times) { cells[(rooms[i].Id, day, period)] = (subject, staff[i]); Take(staff[i], day, g, period); }
            }
            rules.Add(new TimetableBundleRule($"r{g}{b}", $"{g}학년 {subject}", rooms.Select(r => new TimetableBundleMember(r.Id, subject)).ToArray()));
        }
    }
    // The rest: every class's lessons dealt into its free periods at random, then repaired: a lesson whose teacher is in two
    // places swaps periods with another lesson of its class whenever that does not make things worse, until nobody is.
    var gradeOf = classes.ToDictionary(c => c.Id, c => c.Grade);
    var placed = new Dictionary<(string Class, int Day, int Period), (string Subject, string Teacher)>();
    foreach (var room in classes)
    {
        var free = slots.Where(s => !cells.ContainsKey((room.Id, s.Day, s.Period))).OrderBy(_ => random.Next()).ToArray();
        var mine = lessons.Where(l => l.Class == room.Id).OrderBy(_ => random.Next()).ToArray();
        if (free.Length != mine.Length) return null;
        for (var i = 0; i < free.Length; i++) placed[(room.Id, free[i].Day, free[i].Period)] = (mine[i].Subject, mine[i].Teacher);
    }
    // A teacher's lessons of a day with their clock times; electives are fixed in place and count too.
    var teacherDay = new Dictionary<(string Teacher, int Day), List<(string Class, int Period)>>();
    void Note(string teacher, int d, string room, int period) { if (!teacherDay.TryGetValue((teacher, d), out var list))teacherDay[(teacher, d)] = list = []; list.Add((room, period)); }
    foreach (var c in cells) Note(c.Value.Teacher, c.Key.Day, c.Key.Class, c.Key.Period);
    foreach (var c in placed) Note(c.Value.Teacher, c.Key.Day, c.Key.Class, c.Key.Period);
    int Clash(string teacher, int d, string room, int period)
    {
        var mine = Times(gradeOf[room], period); var count = 0;
        foreach (var (other, p) in teacherDay.GetValueOrDefault((teacher, d)) ?? [])
        {
            if (other == room && p == period) continue;
            var time = Times(gradeOf[other], p);
            if (string.CompareOrdinal(mine.Start, time.End) < 0 && string.CompareOrdinal(time.Start, mine.End) < 0) count++;
        }
        return count;
    }
    var keys = placed.Keys.ToArray();
    var sameClass = keys.GroupBy(k => k.Class).ToDictionary(g => g.Key, g => g.ToArray());
    for (var round = 0; ; round++)
    {
        var bad = keys.Where(k => Clash(placed[k].Teacher, k.Day, k.Class, k.Period) > 0).ToArray();
        if (bad.Length == 0) break;
        if (round >= 3000) return null;
        for (var inner = 0; inner < 200; inner++)
        {
            var a = bad[random.Next(bad.Length)];
            var partners = sameClass[a.Class];
            var b = partners[random.Next(partners.Length)]; if (b == a) continue;
            var (la, lb) = (placed[a], placed[b]);
            var before = Clash(la.Teacher, a.Day, a.Class, a.Period) + Clash(lb.Teacher, b.Day, b.Class, b.Period);
           teacherDay[(la.Teacher, a.Day)].Remove((a.Class, a.Period));teacherDay[(lb.Teacher, b.Day)].Remove((b.Class, b.Period));
            Note(la.Teacher, b.Day, b.Class, b.Period); Note(lb.Teacher, a.Day, a.Class, a.Period);
            var after = Clash(la.Teacher, b.Day, b.Class, b.Period) + Clash(lb.Teacher, a.Day, a.Class, a.Period);
            if (after <= before || random.NextDouble() < 0.02) { placed[a] = lb; placed[b] = la; }
            else
            {
               teacherDay[(la.Teacher, b.Day)].Remove((b.Class, b.Period));teacherDay[(lb.Teacher, a.Day)].Remove((a.Class, a.Period));
                Note(la.Teacher, a.Day, a.Class, a.Period); Note(lb.Teacher, b.Day, b.Class, b.Period);
            }
        }
    }
    foreach (var c in placed) cells[c.Key] = c.Value;
    // Three weeks of it, a few periods marked impossible, and Friday's last period kept for 창의적 체험활동.
    var dates = Enumerable.Range(0, 3).SelectMany(w => Enumerable.Range(0, 5).Select(d => monday.AddDays(7 * w + d).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))).ToArray();
    var names = classes.ToDictionary(c => c.Id, c => c.Name);
    var planSlots = dates.SelectMany((date, i) => cells.Where(c => c.Key.Day == i % 5).Select(c =>
        new TimetablePlanSlot(new TimetablePosition(date, c.Key.Class, c.Key.Period),
            new TimetableSlot(c.Key.Class, names[c.Key.Class], c.Key.Period, c.Value.Subject, c.Value.Teacher, "가상" + c.Value.Teacher, false, "", "", "base"), false))).ToArray();
    var marks = teachers.Where(_ => random.NextDouble() < 0.1).SelectMany(t => Enumerable.Range(0, 2).Select(_ => new TimetableUnavailable(t, "가상" + t, dates[random.Next(dates.Length)], random.Next(1, 7)))).ToArray();
    var data = new TimetableSwapData(1, 2, dates, planSlots, [], rules.ToArray(), gradeOf, [], [new TimetableFixedTime(5, days[4], 0)], marks, "", null, true);
    return new School(data, cells.Select(c => (c.Key.Class, c.Key.Day, c.Key.Period, c.Value.Subject, c.Value.Teacher)).ToArray(), classes);
}

// ── The server round trip ──
void Export(string file, int perGrade, int weekly)
{
    var school = Generate(perGrade, weekly, 77 + perGrade + weekly, new DateOnly(2026, 12, 7));
    File.WriteAllText(file, JsonSerializer.Serialize(new
    {
        classes = school.Classes.Select(c => new { id = c.Id, name = c.Name, grade = c.Grade }),
        cells = school.Cells.Select(c => new { classId = c.Class, day = c.Day + 1, period = c.Period, subject = c.Subject, teacher = "가상" + c.Teacher }),
        rules = school.Data.Rules.Select(r => new { name = r.Name, members = r.Members.Select(m => new { classId = m.ClassId, subject = m.Subject }) }),
        fixedTimes = school.Data.FixedTimes,
    }, json));
}
void Plans(string input, string output)
{
    var data = JsonSerializer.Deserialize<TimetableSwapData>(File.ReadAllText(input), json)!;
    var random = new Random(5);
    var engine = new SwapEngine(data);
    var requests = new List<object>();
    var slots = data.Slots.Where(s => !engine.Past(s.Position)).ToArray();
    // Plain trades from the picker, bundles included.
    foreach (var slot in Sample(slots, 400, random))
    {
        if (requests.Count >= 40) break;
        var options = engine.Options(slot.Position).Where(o => !o.Overlap).ToArray();
        if (options.Length > 0) requests.Add(new { kind = "고르기", exchanges = options[random.Next(options.Length)].Exchanges });
    }
    // An orange trade and the trades that untangle it.
    var untangled = 0;
    foreach (var slot in Sample(slots, 800, random))
    {
        if (untangled >= 30) break;
        var orange = engine.Options(slot.Position).Where(o => o.Overlap).ToArray(); if (orange.Length == 0) continue;
        var first = orange[random.Next(orange.Length)];
        var fresh = new SwapEngine(data); if (!fresh.Draft(first.Exchanges)) continue;
        var steps = fresh.Untangle(); if (steps.Length == 0) continue;
        requests.Add(new { kind = "자동정리", exchanges = first.Exchanges.Concat(steps.SelectMany(s => s.Exchanges)).ToArray() }); untangled++;
    }
    // 교체 도우미 for teachers known by name in the file (the server's account sends them).
    var helped = 0;
    foreach (var slot in Sample(slots.Where(s => !engine.IsFixed(s.Position)).ToArray(), 300, random))
    {
        if (helped >= 30) break;
        var mine = new SwapEngine(data with { UserId = "-", UniqueName = slot.Lesson.TeacherName, Manager = false });
        var result = mine.Suggest([new(slot.Position.Date, slot.Position.Period)]);
        if (result.Plans.Length == 0) continue;
        requests.Add(new { kind = "도우미", exchanges = result.Plans[0].Exchanges }); helped++;
    }
    File.WriteAllText(output, JsonSerializer.Serialize(new { revision = data.Revision, requests }, json));
    Console.WriteLine($"요청 {requests.Count}건 (고르기·묶음, 자동정리 {untangled}, 도우미 {helped})");
}

record School(TimetableSwapData Data, (string Class, int Day, int Period, string Subject, string Teacher)[] Cells, (string Id, string Name, int Grade)[] Classes);
