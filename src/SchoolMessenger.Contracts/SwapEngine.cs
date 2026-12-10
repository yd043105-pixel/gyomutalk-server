using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;

namespace SchoolMessenger.Contracts;

// What a teacher's PC needs to look for lesson trades itself: the lessons of the days it may trade on (this week to two weeks
// ahead at most, waiting requests counted when asked), the bundles and rules, who teaches what and the times kept out.
// The server sends it once; the search runs on the teacher's PC and the server only checks the request that is sent.
public sealed record TimetableSwapData(
    long Revision, int SwapWeeks, string[] Dates, TimetablePlanSlot[] Slots, TimetableBundle[] Bundles, TimetableBundleRule[] Rules,
    Dictionary<string, int> Grades, Dictionary<string, string> TeacherIds, TimetableFixedTime[] FixedTimes, TimetableUnavailable[] Unavailable,
    string UserId, string? UniqueName, bool Manager, string[]? KeptSubjects = null);
public sealed record TimetableSwapDataRequest(string[]? Dependencies);
// 교체 도우미's answer: whole requests that empty the periods, best first, or why none can be looked for.
public sealed record TimetableSuggestResult(TimetableSuggestion[] Plans, string? Problem = null);

// The rules of a lesson trade and the search for trades, shared by the server, Windows and the Mac so that the board, the
// helper and the server's check never disagree. A trade swaps two lessons of one class; bundled lessons move together; no
// teacher may end up in two classes at once (by the clock, as grades keep different times); nothing moves into or out of a
// period that has begun, a time kept out of trades (except for the timetable manager) or a period a teacher marked impossible.
public sealed class SwapEngine
{
    public const int MostExchanges = 30, MostPerTrade = 12;
    public TimetableSwapData Data { get; }
    readonly Dictionary<TimetablePosition, TimetableSlot> lessons;
    readonly TimetableBundle[] bundles;
    readonly Dictionary<(string Date, int Period), List<TimetablePosition>> atTime = [];
    readonly Dictionary<(string Teacher, string Date), List<TimetablePosition>> taught = [];
    readonly Dictionary<string, List<TimetablePosition>> byClass = [];
    readonly Dictionary<(string ClassId, string Subject), TimetableBundleRule> rules = [];
    readonly Dictionary<(int Grade, int Period), (string Start, string End)> clocks = [];
    readonly HashSet<(string Teacher, string Date, int Period)> marks;
    readonly HashSet<string> dates;
    readonly string today, now;
    readonly List<TimetableExchange> draft = [];
    // Worked out once per date or position: the search asks the same questions many thousand times.
    readonly Dictionary<string, (int Week, int Day)> calendar = [];
    readonly Dictionary<TimetablePosition, bool> past = [], kept = [];
    readonly HashSet<TimetablePosition> drafted = [];

    public IReadOnlyDictionary<TimetablePosition, TimetableSlot> Lessons => lessons;
    public IReadOnlyCollection<TimetablePosition> Drafted => drafted;

    public SwapEngine(TimetableSwapData data, DateTimeOffset? clock = null)
    {
        Data = data;
        var korea = (clock ?? DateTimeOffset.UtcNow).ToOffset(SchoolDay.KoreaOffset);
        today = korea.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture); now = korea.ToString("HH:mm", CultureInfo.InvariantCulture);
        lessons = data.Slots.Where(s => s.Lesson.Subject.Length > 0).ToDictionary(s => s.Position, s => s.Lesson);
        bundles = [.. data.Bundles];
        dates = [.. data.Dates];
        foreach (var rule in data.Rules) foreach (var member in rule.Members) rules.TryAdd((member.ClassId, member.Subject), rule);
        for (var grade = 1; grade <= 3; grade++) foreach (var period in SchoolDay.Lessons(grade)) clocks[(grade, period.Number)] = (period.Start, period.End);
        foreach (var (position, lesson) in lessons)
        {
            Add(atTime, (position.Date, position.Period), position);
            Add(byClass, position.ClassId, position);
            Add(taught, (TeacherOf(lesson), position.Date), position);
        }
        foreach (var list in byClass.Values) list.Sort((a, b) => string.CompareOrdinal(a.Date, b.Date) is var d and not 0 ? d : a.Period.CompareTo(b.Period));
        marks = data.Unavailable.Select(u => (u.TeacherId, u.Date, u.Period)).ToHashSet();
    }
    static void Add<TKey>(Dictionary<TKey, List<TimetablePosition>> map, TKey key, TimetablePosition position) where TKey : notnull
    { if (!map.TryGetValue(key, out var list)) map[key] = list = []; list.Add(position); }

    // ── Who and when ──
    public string TeacherOf(TimetableSlot lesson) => lesson.TeacherId.Length > 0 ? lesson.TeacherId : Data.TeacherIds.GetValueOrDefault(lesson.TeacherName, lesson.TeacherName);
    public bool Owns(TimetableSlot lesson) => lesson.TeacherId == Data.UserId || lesson.TeacherId.Length == 0 && lesson.TeacherName == Data.UniqueName;
    public static bool SameLesson(TimetableSlot a, TimetableSlot b) => a.Subject == b.Subject &&
        (a.TeacherId.Length > 0 && b.TeacherId.Length > 0 ? a.TeacherId == b.TeacherId : a.TeacherName == b.TeacherName);
    (string Start, string End)? Clock(TimetablePosition position) =>
        Data.Grades.TryGetValue(position.ClassId, out var grade) && clocks.TryGetValue((grade, position.Period), out var time) ? time : null;
    public bool Past(TimetablePosition position)
    {
        if (past.TryGetValue(position, out var known)) return known;
        var order = string.CompareOrdinal(position.Date, today);
        return past[position] = order != 0 ? order < 0 : Clock(position) is { } time && string.CompareOrdinal(time.Start, now) <= 0;
    }
    (int Week, int Day) Calendar(string date)
    {
        if (calendar.TryGetValue(date, out var known)) return known;
        var day = DateOnly.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture).DayNumber;
        return calendar[date] = (day / 7, day);
    }
    // A time kept out of trades: shown to everyone, binding on everyone but the timetable manager.
    // Kept out of trades: a subject the manager keeps (creative activities) or a weekly time they keep, and a day off,
    // school event or exam from a NEIS day file, which names no teacher.
    public bool IsFixed(TimetablePosition position) =>
        lessons.TryGetValue(position, out var named) && named.TeacherName.Length == 0 ||
        Data.KeptSubjects is { Length: > 0 } kept && lessons.TryGetValue(position, out var lesson) && kept.Contains(lesson.Subject) ||
        Data.FixedTimes.Length > 0 && DateOnly.TryParseExact(position.Date, "yyyy-MM-dd", out var day) && Data.FixedTimes.Any(t =>
            t.Weekday == ((int)day.DayOfWeek + 6) % 7 + 1 && t.Period == position.Period && (t.Grade == 0 || Data.Grades.GetValueOrDefault(position.ClassId) == t.Grade));
    bool Kept(TimetablePosition position) => !Data.Manager && (kept.TryGetValue(position, out var known) ? known : kept[position] = IsFixed(position));
    // Weeks run Monday to Sunday; 0001-01-01 was a Monday, so the day number divided by seven names the week.
    public static int? WeekOf(string? date) => DateOnly.TryParseExact(date, "yyyy-MM-dd", out var day) ? day.DayNumber / 7 : null;
    public bool Within(TimetablePosition first, TimetablePosition second) => Math.Abs(Calendar(first.Date).Week - Calendar(second.Date).Week) <= Data.SwapWeeks;
    static int Day(string date) => DateOnly.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture).DayNumber;

    // ── Bundles ──
    TimetableBundleRule? RuleOf(string room, TimetableSlot lesson) => lesson.Subject.Length == 0 ? null : rules.GetValueOrDefault((room, lesson.Subject));
    public string? BundleName(TimetablePosition position) =>
        bundles.FirstOrDefault(b => b.Slots.Contains(position))?.Name ?? (lessons.TryGetValue(position, out var lesson) ? RuleOf(position.ClassId, lesson)?.Name : null);
    // The lessons of one rule bundle that run in the same period as this one, itself included.
    public TimetablePosition[] Group(TimetablePosition at)
    {
        if (!lessons.TryGetValue(at, out var lesson) || RuleOf(at.ClassId, lesson) is not { } rule) return [at];
        return (atTime.GetValueOrDefault((at.Date, at.Period)) ?? []).Where(p => lessons.TryGetValue(p, out var other) &&
            rule.Members.Any(m => m.ClassId == p.ClassId && m.Subject == other.Subject)).ToArray();
    }
    // Trading two periods of one class drags along every class bundled with either lesson, and whatever those are bundled with.
    public TimetableExchange[] Closure(TimetablePosition first, TimetablePosition second)
    {
        var rooms = new List<string> { first.ClassId };
        for (var i = 0; i < rooms.Count; i++)
            foreach (var at in new[] { first with { ClassId = rooms[i] }, second with { ClassId = rooms[i] } })
                foreach (var member in Group(at))
                    if (!rooms.Contains(member.ClassId)) rooms.Add(member.ClassId);
        return rooms.Select(room => new TimetableExchange(first with { ClassId = room }, second with { ClassId = room })).ToArray();
    }
    bool BundleKeeps(TimetableBundle bundle)
    {
        var first = bundle.Slots[0];
        if (!bundle.Slots.All(p => p.Date == first.Date)) return false;
        return bundle.Kind == "consecutive"
            ? bundle.Slots.Select((p, i) => p.ClassId == first.ClassId && p.Period == first.Period + i).All(ok => ok)
            : bundle.Slots.All(p => p.Period == first.Period && Clock(p) == Clock(first));
    }

    // ── Teachers in two places ──
    // Other lessons its teacher has at the same time (a shared or bundled lesson is one lesson, not two).
    public TimetablePosition[] Clashes(TimetablePosition position)
    {
        if (!lessons.TryGetValue(position, out var lesson)) return [];
        var same = taught.GetValueOrDefault((TeacherOf(lesson), position.Date));
        if (same is null || same.Count < 2) return [];
        var clock = Clock(position);
        List<TimetablePosition>? found = null;
        foreach (var other in same)
        {
            if (other == position) continue;
            var overlaps = Clock(other) is { } time && clock is { } mine
                ? string.CompareOrdinal(mine.Start, time.End) < 0 && string.CompareOrdinal(time.Start, mine.End) < 0
                : other.Period == position.Period;
            if (!overlaps) continue;
            if (bundles.Any(b => b.Kind == "simultaneous" && b.Slots.Contains(position) && b.Slots.Contains(other))) continue;
            if (Group(position).Contains(other)) continue;
            (found ??= []).Add(other);
        }
        return found?.ToArray() ?? [];
    }

    // ── Applying trades (and taking them back) ──
    public sealed class Step
    {
        internal readonly List<(TimetablePosition Position, TimetableSlot Before)> Lessons = [];
        internal readonly List<(int Index, TimetableBundle Before)> Bundles = [];
        public readonly List<TimetableSwapChange> Changes = [];
    }
    void Put(TimetablePosition position, TimetableSlot lesson)
    {
        var old = lessons[position];
        taught[(TeacherOf(old), position.Date)].Remove(position);
        lessons[position] = lesson;
        Add(taught, (TeacherOf(lesson), position.Date), position);
    }
    // Applies the trades when they keep every bundle together; with teachers, also when nobody ends up in two places.
    public Step? Try(TimetableExchange[] exchanges, bool teachers)
    {
        var step = new Step();
        var ends = new HashSet<TimetablePosition>();
        foreach (var e in exchanges)
        {
            if (e.First.ClassId != e.Second.ClassId || !ends.Add(e.First) || !ends.Add(e.Second)) return null;
            if (!lessons.TryGetValue(e.First, out var first) || !lessons.TryGetValue(e.Second, out var second)) return null;
            step.Changes.Add(new(e.First, first, second)); step.Changes.Add(new(e.Second, second, first));
        }
        var moves = exchanges.SelectMany(e => new[] { (e.First, e.Second), (e.Second, e.First) }).ToDictionary(m => m.Item1, m => m.Item2);
        foreach (var (position, target) in moves)
        {
            var group = Group(position);
            if (group.Length > 1 && group.Any(p => !moves.TryGetValue(p, out var to) || to.Date != target.Date || to.Period != target.Period)) return null;
        }
        for (var i = 0; i < bundles.Length; i++)
        {
            var bundle = bundles[i];
            if (!bundle.Slots.Any(moves.ContainsKey)) continue;
            if (!bundle.Slots.All(moves.ContainsKey)) { Undo(step); return null; }
            var moved = bundle with { Slots = bundle.Slots.Select(p => moves[p]).ToArray() };
            if (!BundleKeeps(moved)) { Undo(step); return null; }
            step.Bundles.Add((i, bundle)); bundles[i] = moved;
        }
        foreach (var change in step.Changes) { step.Lessons.Add((change.Position, lessons[change.Position])); Put(change.Position, change.After with { Period = change.Position.Period }); }
        if (teachers && step.Changes.Any(c => Clashes(c.Position).Length > 0)) { Undo(step); return null; }
        return step;
    }
    public void Undo(Step step)
    {
        for (var i = step.Lessons.Count - 1; i >= 0; i--) Put(step.Lessons[i].Position, step.Lessons[i].Before);
        foreach (var (index, before) in step.Bundles) bundles[index] = before;
        step.Lessons.Clear(); step.Bundles.Clear();
    }
    // The teacher a change would put into a period they marked, or null.
    public string? Blocked(IEnumerable<TimetableSwapChange> changes) =>
        changes.Where(c => !SameLesson(c.Before, c.After) && marks.Contains((TeacherOf(c.After), c.Position.Date, c.Position.Period)))
            .Select(c => c.After.TeacherName).FirstOrDefault();

    // The request being drafted, applied as it stands; false when the timetable has moved under it.
    public bool Draft(TimetableExchange[]? exchanges)
    {
        if (exchanges is not { Length: > 0 }) return true;
        if (Try(exchanges, teachers: false) is null) return false;
        draft.AddRange(exchanges); foreach (var e in exchanges) { drafted.Add(e.First); drafted.Add(e.Second); }
        return true;
    }
    // Lessons the draft leaves at the same time as another lesson of their teacher, both sides.
    public TimetablePosition[] Overlaps() => drafted.SelectMany(p => Clashes(p) is { Length: > 0 } other ? other.Append(p) : []).Distinct().ToArray();
    // Whether the signed-in teacher may move this lesson: their own, one bundled with theirs, one the draft left in two
    // places (to untangle it), or anything for the timetable manager.
    public bool MayMove(TimetablePosition position) =>
        Data.Manager || Group(position).Any(p => lessons.TryGetValue(p, out var lesson) && Owns(lesson)) ||
        !drafted.Contains(position) && drafted.Any(p => Clashes(p).Contains(position));

    // ── Trades for one picked lesson ──
    // Every lesson of the same class the picked one can trade places with (on the given days, or all), without a class losing
    // a lesson, a bundle being split or a teacher put into a marked period. Overlap: the trade leaves a teacher in two places
    // for now, to be untangled by another trade; offered only with allowOverlap, and never when two moved lessons would clash.
    public TimetableSwapOption[] Options(TimetablePosition pick, IEnumerable<string>? on = null, bool allowOverlap = true)
    {
        var options = new List<TimetableSwapOption>();
        if (!lessons.ContainsKey(pick) || Past(pick) || Kept(pick)) return [];
        var shown = on?.ToHashSet();
        foreach (var target in Partners(pick, drafted))
        {
            if (shown is not null && !shown.Contains(target.Date)) continue;
            if (Trade(pick, target, drafted, draft.Count) is not { } trade) continue;
            try
            {
                var all = drafted.Concat(trade.Ends).ToHashSet();
                var clashes = all.SelectMany(Clashes).ToArray();
                if (clashes.Length > 0 && (!allowOverlap || clashes.Any(all.Contains))) continue;
                options.Add(new(target, trade.Exchanges, clashes.Length > 0));
            }
            finally { Undo(trade.Step); }
        }
        return options.ToArray();
    }
    // The lessons of the same class a lesson may trade with: in range, not begun, not the same lesson, not already moved.
    IEnumerable<TimetablePosition> Partners(TimetablePosition at, IReadOnlySet<TimetablePosition> used)
    {
        var lesson = lessons[at];
        return byClass[at.ClassId].Where(p => p != at && dates.Contains(p.Date) && !used.Contains(p) && Within(at, p) &&
            !Past(p) && !SameLesson(lessons[p], lesson));
    }
    sealed record Made(TimetableExchange[] Exchanges, TimetablePosition[] Ends, Step Step);
    // One trade applied on the board: null when it breaks a rule other than a teacher's overlap.
    Made? Trade(TimetablePosition at, TimetablePosition target, IReadOnlySet<TimetablePosition> used, int count)
    {
        var exchanges = Closure(at, target);
        if (exchanges.Length > MostPerTrade || count + exchanges.Length > MostExchanges) return null;
        var ends = exchanges.SelectMany(e => new[] { e.First, e.Second }).ToArray();
        if (ends.Any(p => used.Contains(p) || Past(p) || Kept(p))) return null;
        if (Try(exchanges, teachers: false) is not { } step) return null;
        if (Blocked(step.Changes) is not null) { Undo(step); return null; }
        return new(exchanges, ends, step);
    }

    // ── The search ──
    // The fewest further trades after which nothing is left to place, three at most: every trade moves a lesson that still has to
    // move (one of the teacher's lessons in a period to empty, or one left in two places). Among requests of the same length,
    // the one that stays on the same day, then in the same week, then nearest, comes first.
    sealed class Search(SwapEngine engine, Func<HashSet<TimetablePosition>, (List<TimetablePosition> Todo, bool Dead)> problems,
        Func<TimetablePosition, TimetablePosition, bool> allowed, int want, long budgetMs)
    {
        public readonly List<TimetableExchange[][]> Found = [];
        readonly HashSet<string> seen = [];
        readonly Stopwatch watch = Stopwatch.StartNew();
        public bool OutOfTime => watch.ElapsedMilliseconds > budgetMs;
        public void Run(HashSet<TimetablePosition> used, int count, int deepest)
        {
            for (var depth = 1; depth <= deepest && Found.Count < want && !OutOfTime; depth++)
                Walk(used, count, [], depth);
        }
        void Walk(HashSet<TimetablePosition> used, int count, List<TimetableExchange[]> made, int depth)
        {
            if (OutOfTime || Found.Count >= want) return;
            var (todo, dead) = problems(used);
            if (dead) return;
            if (todo.Count == 0)
            {
                if (made.Count == 0) return;
                var key = string.Join("|", made.SelectMany(m => m).Select(e => $"{e.First.Date}{e.First.ClassId}{e.First.Period}-{e.Second.Date}{e.Second.Period}").Order(StringComparer.Ordinal));
                if (seen.Add(key)) Found.Add([.. made]);
                return;
            }
            if (made.Count >= depth) return;
            // The lesson with the fewest places to go first: every one of them has to move, so the narrowest choice prunes most.
            var at = todo.Select(p => (Position: p, Room: engine.Partners(p, used).Count(t => allowed(p, t)))).OrderBy(x => x.Room).First().Position;
            foreach (var target in engine.Partners(at, used).Where(t => allowed(at, t))
                         .OrderBy(t => t.Date == at.Date ? 0 : engine.Calendar(t.Date).Week == engine.Calendar(at.Date).Week ? 1 : 2)
                         .ThenBy(t => Math.Abs(engine.Calendar(t.Date).Day - engine.Calendar(at.Date).Day)).ThenBy(t => t.Period).ToArray())
            {
                if (OutOfTime || Found.Count >= want) return;
                if (engine.Trade(at, target, used, count) is not { } trade) continue;
                foreach (var p in trade.Ends) used.Add(p);
                made.Add(trade.Exchanges);
                Walk(used, count + trade.Exchanges.Length, made, depth);
                made.RemoveAt(made.Count - 1);
                foreach (var p in trade.Ends) used.Remove(p);
                engine.Undo(trade.Step);
            }
        }
    }
    // The lessons the trades so far left at the same time as a moved one; dead when two moved lessons clash (a lesson is moved once).
    (List<TimetablePosition> Todo, bool Dead) Tangle(HashSet<TimetablePosition> used)
    {
        var todo = new List<TimetablePosition>();
        foreach (var p in used)
            foreach (var other in Clashes(p))
            {
                if (used.Contains(other)) return ([], true);
                if (!todo.Contains(other)) todo.Add(other);
            }
        return (todo, false);
    }
    static int Cost(TimetableExchange[][] made)
    {
        var all = made.SelectMany(m => m).ToArray();
        return (all.All(e => e.First.Date == e.Second.Date) ? 0 : all.All(e => WeekOf(e.First.Date) == WeekOf(e.Second.Date)) ? 1000 : 2000) +
               made.Length * 10 + made.Sum(m => Math.Abs(Day(m[0].First.Date) - Day(m[0].Second.Date)));
    }

    // "자동으로 정리해 보기": the fewest further trades that leave nobody in two places, as moves for the record, or none.
    public TimetableSwapOption[] Untangle(long budgetMs = 3000)
    {
        var search = new Search(this, Tangle, (_, _) => true, 12, budgetMs);
        var used = drafted.ToHashSet();
        if (Tangle(used).Dead || Tangle(used).Todo.Count == 0) return [];
        search.Run(used, draft.Count, 3);
        var best = search.Found.OrderBy(m => m.Length).ThenBy(Cost).FirstOrDefault();
        return best?.Select(m => new TimetableSwapOption(m[0].Second, m)).ToArray() ?? [];
    }

    // 교체 도우미: whole requests that empty the signed-in teacher's lessons in these periods (and those of the teachers named in
    // also, by TeacherOf), keep every rule and leave nobody in two places. Fewest lessons of other teachers moved first, then
    // fewest of them disturbed, then same-day before same-week before another week.
    public TimetableSuggestResult Suggest(TimetableTime[] vacate, long budgetMs = 3000, string[]? also = null)
    {
        var empty = vacate.Select(t => (t.Date, t.Period)).ToHashSet();
        var others = (also ?? []).ToHashSet();
        bool Owns(TimetableSlot lesson) => this.Owns(lesson) || others.Contains(TeacherOf(lesson));
        var mine = lessons.Where(l => empty.Contains((l.Key.Date, l.Key.Period)) && Owns(l.Value)).Select(l => l.Key).ToArray();
        if (mine.Length == 0) return new([], others.Count > 0 ? "비울 시간에 고른 선생님들의 수업이 없습니다." : "비울 시간에 선생님의 수업이 없습니다.");
        if (mine.Any(Past)) return new([], "이미 시작했거나 지난 수업은 옮길 수 없습니다.");
        if (mine.Any(Kept)) return new([], "‘교체하지 않는 시간’(창의적 체험활동 등)의 수업은 시간표 담당자만 바꿀 수 있습니다.");
        (List<TimetablePosition>, bool) Problems(HashSet<TimetablePosition> used)
        {
            var (todo, dead) = Tangle(used);
            if (dead) return (todo, true);
            foreach (var (date, period) in empty)
                foreach (var p in atTime.GetValueOrDefault((date, period)) ?? [])
                    if (lessons.TryGetValue(p, out var lesson) && Owns(lesson))
                    {
                        if (used.Contains(p)) return (todo, true);
                        if (!todo.Contains(p)) todo.Add(p);
                    }
            return (todo, false);
        }
        // The teacher's own lesson never lands in another period that is to be emptied.
        bool Allowed(TimetablePosition at, TimetablePosition target) => !(empty.Contains((target.Date, target.Period)) && Owns(lessons[at]));
        var search = new Search(this, Problems, Allowed, 40, budgetMs);
        // Every emptied lesson takes a trade of its own, so more of them need a deeper look.
        search.Run(drafted.ToHashSet(), draft.Count, Math.Clamp(mine.Length + 1, 3, 6));
        TimetableSlot[] Moved(TimetableExchange[] all) => all.SelectMany(e => new[] { e.First, e.Second }).Distinct()
            .Select(p => lessons.GetValueOrDefault(p)).OfType<TimetableSlot>().Where(l => !Owns(l)).ToArray();
        var plans = search.Found.Select(m => m.SelectMany(x => x).ToArray()).Zip(search.Found, (all, m) => (All: all, Made: m, Moved: Moved(all)))
            .OrderBy(p => p.Moved.Length).ThenBy(p => p.Moved.Select(TeacherOf).Distinct().Count()).ThenBy(p => Cost(p.Made)).Take(5)
            .Select(p => new TimetableSuggestion(p.All, p.All.All(e => e.First.Date == e.Second.Date), p.Moved.Length, p.Moved.Select(TeacherOf).Distinct().Count())).ToArray();
        return new(plans);
    }

    // The board's view of the lessons as the draft leaves them, for the given classes (or all) on the given days (or all).
    public TimetablePlanSlot[] Slots(IEnumerable<string>? classes = null, IEnumerable<string>? on = null)
    {
        var rooms = classes?.ToHashSet(); var days = on?.ToHashSet();
        return lessons.Where(l => (rooms is null || rooms.Contains(l.Key.ClassId)) && (days is null || days.Contains(l.Key.Date)))
            .OrderBy(l => l.Key.Date, StringComparer.Ordinal).ThenBy(l => l.Value.ClassName, StringComparer.Ordinal).ThenBy(l => l.Key.Period)
            .Select(l => new TimetablePlanSlot(l.Key, l.Value, Owns(l.Value), BundleName(l.Key), IsFixed(l.Key))).ToArray();
    }
}
