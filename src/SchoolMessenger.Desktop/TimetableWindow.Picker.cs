using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SchoolMessenger.Contracts;

namespace SchoolMessenger.Desktop;

// "바꿀 시간 고르기": the lesson picked on the board, its class over every week it may trade with (this week to the week after
// next unless the school chose otherwise), the trades the server allows lit green. Moving a bundle may leave other teachers
// with two lessons at once; those lessons wait in "자리 못 잡은 수업" until each gets a time of its own, picked here by hand or
// found by the server ("자동으로 정리해 보기"). The request can be sent once nothing is left there.
public sealed partial class TimetableWindow
{
    // Every lesson the board or the picker has shown for the request as it stands, to name the trades in the record.
    readonly Dictionary<TimetablePosition, TimetableSlot> knownLessons = [];

    static DateTime MondayOf(DateTime day) => day.AddDays(-(((int)day.DayOfWeek + 6) % 7));

    // The lessons and rules of this week to two weeks after it, sent once by the server; the search for trades runs on this PC
    // (SwapEngine, the same rules the server checks a request against). Kept per set of waiting requests counted as approved,
    // and read again whenever a new request is started. A server too old to send it answers each question itself.
    readonly Dictionary<string, TimetableSwapData> swapData = [];
    bool swapDataMissing;
    async Task<SwapEngine?> LocalEngine(string[] dependencies, TimetableExchange[]? exchanges)
    {
        if (swapDataMissing) return null;
        var key = string.Join(",", dependencies);
        if (!swapData.TryGetValue(key, out var data))
        {
            try { data = swapData[key] = await api.Send<TimetableSwapData>(HttpMethod.Post, "api/timetable/swap-data", new TimetableSwapDataRequest(dependencies)); }
            catch (ApiRequestException error) when (error.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.MethodNotAllowed) { swapDataMissing = true; return null; }
        }
        var engine = new SwapEngine(data);
        if (!engine.Draft(exchanges)) { swapData.Remove(key); throw new InvalidOperationException("그사이 시간표가 바뀌었습니다. ‘모두 되돌리기’를 누른 뒤 다시 고르세요."); }
        foreach (var (position, lesson) in engine.Lessons) knownLessons[position] = lesson;
        return engine;
    }
    Task<SwapEngine?> BoardEngine() => LocalEngine(boardDependencies, BoardExchanges);
    // The days the picked lesson may trade with, within what the PC holds (or worked out here for an older server).
    static string[] EngineDates(SwapEngine engine, TimetablePosition at) => engine.Data.Dates.Where(d => engine.Within(at, at with { Date = d })).ToArray();

    // The school days the picked lesson may trade with: its own week and as many weeks around it as the school allows,
    // from this week on (four weeks either side at most), today included and the days before it left out.
    string[] PickerDates(TimetablePosition at)
    {
        var weeks = Math.Clamp(boardPlan?.SwapWeeks ?? 2, 0, 4);
        var today = DateTime.UtcNow.AddHours(9).Date;
        var pickMonday = MondayOf(TimetableDate(at.Date));
        var first = pickMonday.AddDays(-7 * weeks); if (first < MondayOf(today)) first = MondayOf(today);
        var dates = new List<string>();
        for (var monday = first; monday <= pickMonday.AddDays(7 * weeks); monday = monday.AddDays(7))
            for (var d = 0; d < 5; d++)
                if (monday.AddDays(d) >= today) dates.Add(monday.AddDays(d).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        return dates.Take(25).ToArray();
    }

    // Why this lesson cannot be moved by the signed-in teacher, or null. Another teacher's lesson may be moved only while the
    // request leaves it at the same time as another lesson of its teacher (it is in "자리 못 잡은 수업").
    string? PickRefusal(TimetablePlanSlot slot, string what)
    {
        var moved = (BoardExchanges ?? []).Any(e => e.First == slot.Position || e.Second == slot.Position);
        var untangling = !moved && (boardPlan?.Overlaps ?? []).Contains(slot.Position);
        if (!slot.Mine && !CanManageSchedule && slot.BundleName is null && !untangling) return "내 수업만 옮길 수 있습니다. 내 수업은 파란색으로 표시됩니다.";
        if (slot.Fixed && !CanManageSchedule)
            return what + ": 시간표 담당자가 정한 ‘교체하지 않는 시간’(창의적 체험활동 등)이라 바꿀 수 없습니다. 꼭 바꿔야 하면 시간표 담당자에게 요청하세요.";
        return null;
    }

    static string LessonName(TimetablePosition at, TimetableSlot lesson) =>
        $"{DayLabel(at.Date)} {ShortClass(lesson.ClassName)} {at.Period}교시 {lesson.Subject}" + (lesson.TeacherName.Length > 0 ? $" · {lesson.TeacherName}" : "");

    // The lessons the request left at the same time as another lesson of their teacher and that can still be moved, and
    // whether two lessons it moved now clash with each other (then only undoing a trade helps).
    async Task<(TimetablePlanSlot[] Lessons, bool Stuck)> Unplaced()
    {
        var overlaps = boardPlan?.Overlaps ?? [];
        if (overlaps.Length == 0) return ([], false);
        var changed = (BoardExchanges ?? []).SelectMany(e => new[] { e.First, e.Second }).ToHashSet();
        var movable = overlaps.Where(p => !changed.Contains(p)).Distinct().ToArray();
        if (movable.Length == 0) return ([], true);
        if (await BoardEngine() is { } engine)
            return (engine.Slots(movable.Select(p => p.ClassId).Distinct()).Where(s => movable.Contains(s.Position))
                .OrderBy(s => s.Position.Date, StringComparer.Ordinal).ThenBy(s => s.Position.Period).ToArray(), false);
        var plan = await api.Send<TimetableSwapPlan>(HttpMethod.Post, "api/timetable/swap-plan", new TimetableSwapPlanRequest(
            movable.Select(p => p.Date).Distinct().Order(StringComparer.Ordinal).Take(25).ToArray(), boardDependencies, BoardExchanges,
            movable.Select(p => p.ClassId).Distinct().ToArray()));
        foreach (var slot in plan.Slots) knownLessons[slot.Position] = slot.Lesson;
        return (plan.Slots.Where(s => movable.Contains(s.Position)).OrderBy(s => s.Position.Date, StringComparer.Ordinal).ThenBy(s => s.Position.Period).ToArray(), false);
    }

    async Task SwapPicker(TimetablePlanSlot slot)
    {
        var what = LessonName(slot.Position, slot.Lesson);
        if (PickRefusal(slot, what) is { } refusal) { feedback.Text = refusal; return; }
        string[] dates; Dictionary<TimetablePosition, TimetableSwapOption> options; TimetableSwapPlan plan;
        if (await BoardEngine() is { } engine)
        {
            dates = EngineDates(engine, slot.Position);
            options = engine.Options(slot.Position, dates).ToDictionary(o => o.Target);
            plan = new TimetableSwapPlan(engine.Data.Revision, engine.Slots([slot.Position.ClassId], dates), null, null, engine.Data.SwapWeeks);
        }
        else
        {
            dates = PickerDates(slot.Position);
            var optionsTask = api.Send<TimetableSwapOption[]>(HttpMethod.Post, "api/timetable/swap-options",
                new TimetableSwapOptionsRequest(dates, boardDependencies, BoardExchanges, slot.Position, true));
            var planTask = api.Send<TimetableSwapPlan>(HttpMethod.Post, "api/timetable/swap-plan",
                new TimetableSwapPlanRequest(dates, boardDependencies, BoardExchanges, [slot.Position.ClassId]));
            await Task.WhenAll(optionsTask, planTask);
            options = (await optionsTask).ToDictionary(o => o.Target);
            plan = await planTask;
        }
        foreach (var lesson in plan.Slots) knownLessons[lesson.Position] = lesson.Lesson;
        var unplaced = await Unplaced();
        var changed = (BoardExchanges ?? []).SelectMany(e => new[] { e.First, e.Second }).ToHashSet();

        ResetBody(board: true);
        var page = new DockPanel { Margin = new Thickness(16, 10, 16, 12) };
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var back = new Button { Content = "‹  전체 시간표로", Margin = new Thickness(-8, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        back.SetResourceReference(StyleProperty, "SubtleButton"); back.Click += async (_, _) => await Run(Board);
        head.Children.Add(back);
        var title = AdminUi.Heading("바꿀 시간 고르기", 17); title.VerticalAlignment = VerticalAlignment.Center; head.Children.Add(title);
        DockPanel.SetDock(head, Dock.Top); page.Children.Add(head);

        // What is being moved, and what moves with it.
        var picked = new StackPanel();
        picked.Children.Add(AdminUi.Label("옮길 수업", "Blue", 12, true));
        var name = AdminUi.Label(what, "Ink", 15, true); name.Margin = new Thickness(0, 2, 0, 0); picked.Children.Add(name);
        var together = options.Values.Select(o => o.Exchanges.Length).DefaultIfEmpty(1).Max();
        if (slot.BundleName is { } bundle)
        { var note = AdminUi.Label($"묶음수업 ‘{bundle}’" + (together > 1 ? $" · {together}개 반이 함께 옮겨집니다" : " · 묶인 반이 함께 옮겨집니다"), "Muted", 12); note.Margin = new Thickness(0, 3, 0, 0); picked.Children.Add(note); }
        var card = new Border { Child = picked, Padding = new Thickness(14, 10, 14, 10), CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 0, 0, 8) };
        card.SetResourceReference(Border.BackgroundProperty, "Pale");
        DockPanel.SetDock(card, Dock.Top); page.Children.Add(card);

        var clean = options.Values.Count(o => !o.Overlap); var tangled = options.Count - clean;
        var weeks = boardPlan?.SwapWeeks ?? 2;
        feedback.Text = options.Count == 0
            ? "바꿀 수 있는 시간이 없습니다. 지난 수업이거나, 수업 불가로 표시된 시간이거나, 묶인 반 선생님들의 시간이 맞지 않습니다. ‘교체 도우미’를 써 보거나 시간표 담당자에게 문의하세요."
            : (clean > 0 ? $"초록 칸 {clean}곳은 누르면 바로 맞바뀝니다." : "바로 바꿀 수 있는 칸은 없습니다.") +
              (tangled > 0 ? $" 주황 테두리 {tangled}곳은 바꾸면 다른 선생님 수업이 같은 시간에 겹쳐, 그 수업의 자리를 한 번 더 정해야 합니다." : "") +
              (weeks > 0 ? $" {(weeks == 2 ? "다다음 주" : weeks == 1 ? "다음 주" : weeks + "주 뒤")}까지 보여 줍니다." : " 이 학교는 같은 주 안에서만 바꿉니다.");
        feedback.Margin = new Thickness(0, 0, 0, 6); DockPanel.SetDock(feedback, Dock.Top); page.Children.Add(feedback);

        var legend = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        void Key(string label, string fill, string edge)
        {
            var chip = new Border { Width = 13, Height = 13, CornerRadius = new CornerRadius(3), BorderThickness = new Thickness(2), VerticalAlignment = VerticalAlignment.Center };
            chip.SetResourceReference(Border.BackgroundProperty, fill); chip.SetResourceReference(Border.BorderBrushProperty, edge);
            var text = AdminUi.Label(label, "Muted", 12); text.Margin = new Thickness(5, 0, 14, 0);
            legend.Children.Add(chip); legend.Children.Add(text);
        }
        Key("옮길 수업", "Pale", "Blue"); Key("바로 바꿀 수 있음", "SuccessTint", "Success"); Key("바꾸면 겹침 생김", "Surface", "Warning");
        Key("이번 신청으로 바뀐 칸", "ChangeTint", "Line"); Key("교체하지 않는 시간", "FixedTint", "Line");
        DockPanel.SetDock(legend, Dock.Top); page.Children.Add(legend);

        // Under the weeks: the lessons still waiting for a time, and the way back.
        var foot = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        if (unplaced.Lessons.Length > 0 || unplaced.Stuck) foot.Children.Add(UnplacedTray(unplaced, slot.Position));
        if (boardMoves.Count > 0)
        {
            var edits = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
            var undo = new Button { Content = "마지막 변경 되돌리기" }; undo.SetResourceReference(StyleProperty, "SubtleButton");
            undo.Click += async (_, _) => await Run(async () => { boardMoves.RemoveAt(boardMoves.Count - 1); boardRequestId = null; await Board(); });
            var restart = new Button { Content = "처음으로", Margin = new Thickness(8, 0, 0, 0) }; restart.SetResourceReference(StyleProperty, "SubtleButton");
            restart.Click += async (_, _) => await Run(async () => { boardMoves.Clear(); boardRequestId = null; await Board(); });
            edits.Children.Add(undo); edits.Children.Add(restart); foot.Children.Add(edits);
        }
        DockPanel.SetDock(foot, Dock.Bottom); page.Children.Add(foot);

        // One card per week, side by side while the window is wide enough.
        var today = DateTime.UtcNow.AddHours(9).Date;
        var lessons = plan.Slots.ToDictionary(s => s.Position);
        var periods = Math.Max(7, plan.Slots.Select(s => s.Position.Period).DefaultIfEmpty(7).Max());
        var cards = new WrapPanel();
        foreach (var monday in dates.Select(d => MondayOf(TimetableDate(d))).Distinct())
        {
            var weekCard = new StackPanel();
            var ahead = (monday - MondayOf(today)).Days / 7;
            weekCard.Children.Add(AdminUi.Label((ahead switch { 0 => "이번 주", 1 => "다음 주", 2 => "다다음 주", _ => ahead + "주 뒤" }) + $" · {monday:M.d} ~ {monday.AddDays(4):M.d}", "Ink", 13, true));
            var grid = new Grid { Margin = new Thickness(0, 6, 0, 0) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
            for (var d = 0; d < 5; d++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(78) });
            for (var r = 0; r <= periods; r++) grid.RowDefinitions.Add(new RowDefinition { Height = r == 0 ? GridLength.Auto : new GridLength(46) });
            for (var d = 0; d < 5; d++)
            {
                var day = monday.AddDays(d);
                var label = AdminUi.Label(day.ToString("ddd M.d", Korean), day == today ? "Blue" : "Muted", 11.5, day == today);
                label.HorizontalAlignment = HorizontalAlignment.Center; label.Margin = new Thickness(0, 0, 0, 3);
                Grid.SetColumn(label, d + 1); grid.Children.Add(label);
            }
            for (var p = 1; p <= periods; p++)
            {
                var number = AdminUi.Label(p.ToString(), "Faint", 11); number.HorizontalAlignment = HorizontalAlignment.Center; number.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetRow(number, p); grid.Children.Add(number);
                for (var d = 0; d < 5; d++)
                {
                    var date = monday.AddDays(d).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    var at = new TimetablePosition(date, slot.Position.ClassId, p);
                    var cell = PickerCell(at, lessons.GetValueOrDefault(at), at == slot.Position, options.GetValueOrDefault(at), changed.Contains(at), monday.AddDays(d) < today);
                    Grid.SetRow(cell, p); Grid.SetColumn(cell, d + 1); grid.Children.Add(cell);
                }
            }
            weekCard.Children.Add(grid);
            var frame = new Border { Child = weekCard, Padding = new Thickness(12, 10, 12, 12), Margin = new Thickness(0, 0, 12, 12), CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1) };
            frame.SetResourceReference(Border.BackgroundProperty, "Surface"); frame.SetResourceReference(Border.BorderBrushProperty, "Line");
            cards.Children.Add(frame);
        }
        page.Children.Add(new ScrollViewer { Content = cards, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        fixedPage.Child = page; fixedPage.Visibility = Visibility.Visible; pageScroll.Visibility = Visibility.Collapsed;
    }

    // One period of the picked lesson's class: the lesson there and whether the picked one can trade places with it.
    FrameworkElement PickerCell(TimetablePosition at, TimetablePlanSlot? here, bool isPick, TimetableSwapOption? option, bool changed, bool past)
    {
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var subject = AdminUi.Label(here?.Lesson.Subject is { Length: > 0 } s ? s : past ? "" : "–", "Ink", 12, true);
        subject.HorizontalAlignment = HorizontalAlignment.Center; subject.TextTrimming = TextTrimming.CharacterEllipsis; subject.TextWrapping = TextWrapping.NoWrap; text.Children.Add(subject);
        if (here?.Lesson.TeacherName is { Length: > 0 } teacher)
        { var who = AdminUi.Label(teacher, "Muted", 10.5); who.HorizontalAlignment = HorizontalAlignment.Center; who.TextTrimming = TextTrimming.CharacterEllipsis; who.TextWrapping = TextWrapping.NoWrap; text.Children.Add(who); }
        var cell = new Border { Child = text, Margin = new Thickness(2), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), Padding = new Thickness(3, 2, 3, 2) };
        var state = isPick ? "옮길 수업" : option is null ? "" : option.Overlap ? "바꾸면 겹침" : "바꾸기";
        cell.SetResourceReference(Border.BackgroundProperty, isPick ? "Pale" : option is { Overlap: false } ? "SuccessTint" : changed ? "ChangeTint" : here?.Fixed == true ? "FixedTint" : "Surface");
        cell.SetResourceReference(Border.BorderBrushProperty, isPick ? "Blue" : option is null ? "Line" : option.Overlap ? "Warning" : "Success");
        if (isPick || option is not null) cell.BorderThickness = new Thickness(2);
        if (past || here is null && option is null) cell.Opacity = past ? 0.4 : 0.7;
        cell.ToolTip = here is null ? (past ? "지난 날짜" : null)
            : LessonName(at, here.Lesson) + (here.BundleName is null ? "" : " · 묶음 " + here.BundleName) + (changed ? "\n이번 신청으로 바뀐 칸" : "") +
              (option is null ? "" : option.Overlap ? "\n바꾸면 다른 선생님 수업이 같은 시간에 겹칩니다. 바꾼 뒤 그 수업의 자리를 한 번 더 정합니다." : "\n누르면 맞바꿉니다." +
              (option.Exchanges.Length > 1 ? $" 묶인 {option.Exchanges.Length}개 반이 함께 옮겨집니다." : ""));
        if (option is not null)
        {
            cell.Cursor = Cursors.Hand;
            var button = new Button { Content = cell, Template = PlainButton, Cursor = Cursors.Hand, ToolTip = cell.ToolTip, Focusable = true };
            cell.ToolTip = null;
            System.Windows.Automation.AutomationProperties.SetName(button, $"{DayLabel(at.Date)} {at.Period}교시 {here?.Lesson.Subject} {state}");
            button.Click += async (_, _) => await Run(() => BoardApply(option, picker: true));
            return button;
        }
        if (here is not null) System.Windows.Automation.AutomationProperties.SetName(cell, $"{DayLabel(at.Date)} {at.Period}교시 {here.Lesson.Subject}" + (state.Length > 0 ? " " + state : ""));
        return cell;
    }
    // Everything a page holds, for the screen checks.
    static IEnumerable<DependencyObject> ViewTree(DependencyObject root)
    {
        yield return root;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            foreach (var below in ViewTree(child)) yield return below;
    }
    static readonly ControlTemplate PlainButton = new(typeof(Button)) { VisualTree = new FrameworkElementFactory(typeof(ContentPresenter)) };

    // "자리 못 잡은 수업": the lessons to give a time of their own before the request can be sent.
    FrameworkElement UnplacedTray((TimetablePlanSlot[] Lessons, bool Stuck) unplaced, TimetablePosition? showing)
    {
        var stack = new StackPanel();
        if (unplaced.Stuck)
        {
            stack.Children.Add(AdminUi.Label("바꾼 수업끼리 같은 시간에 겹쳤습니다", "Ink", 13, true));
            var note = AdminUi.Label("한 번 옮긴 수업은 다시 옮기지 않습니다. ‘마지막 변경 되돌리기’로 되돌린 뒤 다른 시간을 고르세요.", "Muted", 12); note.TextWrapping = TextWrapping.Wrap; note.Margin = new Thickness(0, 3, 0, 0);
            stack.Children.Add(note);
        }
        else
        {
            var top = new DockPanel();
            var auto = new Button { Content = "자동으로 정리해 보기", Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "남은 수업들을 규칙에 맞게 옮기는 방법을 찾아 변경 기록에 더합니다. 마음에 들지 않으면 되돌릴 수 있습니다." };
            auto.SetResourceReference(StyleProperty, "PrimaryButton"); auto.Click += async (_, _) => await Run(AutoUntangle);
            DockPanel.SetDock(auto, Dock.Right); top.Children.Add(auto);
            var heading = new StackPanel();
            heading.Children.Add(AdminUi.Label($"자리 못 잡은 수업 {unplaced.Lessons.Length}개", "Ink", 13, true));
            var note = AdminUi.Label("방금 바꾼 수업과 같은 시간에 겹친 선생님의 수업입니다. 하나씩 눌러 옮길 시간을 고르세요. 모두 자리를 잡아야 신청할 수 있습니다.", "Muted", 12);
            note.TextWrapping = TextWrapping.Wrap; note.Margin = new Thickness(0, 3, 0, 0); heading.Children.Add(note);
            top.Children.Add(heading); stack.Children.Add(top);
            var chips = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
            foreach (var lesson in unplaced.Lessons)
            {
                var chip = new Button { Content = LessonName(lesson.Position, lesson.Lesson) + (lesson.Position == showing ? "  · 지금 고르는 중" : "  ›"), Margin = new Thickness(0, 0, 8, 6), IsEnabled = lesson.Position != showing };
                chip.SetResourceReference(StyleProperty, "SubtleButton");
                System.Windows.Automation.AutomationProperties.SetName(chip, "자리 정하기 · " + LessonName(lesson.Position, lesson.Lesson));
                var target = lesson; chip.Click += async (_, _) => await Run(() => SwapPicker(target));
                chips.Children.Add(chip);
            }
            stack.Children.Add(chips);
        }
        var tray = new Border { Child = stack, Padding = new Thickness(14, 10, 14, 10), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1) };
        tray.SetResourceReference(Border.BackgroundProperty, "WarningTint"); tray.SetResourceReference(Border.BorderBrushProperty, "Warning");
        return tray;
    }

    // The server looks for the fewest further trades that give every waiting lesson a time; they join the record one by one.
    async Task AutoUntangle()
    {
        var (lessons, stuck) = await Unplaced();
        if (stuck || lessons.Length == 0) { feedback.Text = stuck ? "바꾼 수업끼리 겹쳐 자동으로 정리할 수 없습니다. 마지막 변경을 되돌리세요." : "자리 못 잡은 수업이 없습니다."; return; }
        TimetableSwapOption[] steps;
        if (await BoardEngine() is { } engine)
        {
            feedback.Text = "정리할 방법을 찾는 중…";
            steps = await Task.Run(() => engine.Untangle());
            // Each trade is named from the timetable as the trades before it leave it.
            var named = await BoardEngine();
            foreach (var step in steps)
            {
                foreach (var (position, lesson) in named!.Lessons) knownLessons[position] = lesson;
                boardMoves.Add(new(step, "자동 정리 · " + MoveLabel(step)));
                named.Try(step.Exchanges, teachers: false);
            }
            if (steps.Length > 0) { boardRequestId = null; boardCarry = null; await Board(); feedback.Text = BoardTangle() is { } left ? $"{steps.Length}번 더 바꿨지만 아직 겹친 수업이 있습니다. " + left : $"자동으로 {steps.Length}번 더 바꿔 모든 수업이 자리를 잡았습니다. 아래 변경 기록을 확인한 뒤 신청하세요."; return; }
        }
        else
        {
            var dates = lessons.SelectMany(l => PickerDates(l.Position)).Distinct().Order(StringComparer.Ordinal).Take(25).ToArray();
            steps = await api.Send<TimetableSwapOption[]>(HttpMethod.Post, "api/timetable/swap-untangle", new TimetableUntangleRequest(dates, boardDependencies, BoardExchanges!));
        }
        if (steps.Length == 0)
        { feedback.Text = "자동으로 정리할 방법을 찾지 못했습니다. 자리 못 잡은 수업을 하나씩 눌러 직접 고르거나, 마지막 변경을 되돌려 다른 시간을 고르세요."; return; }
        foreach (var step in steps)
        {
            // Each trade is named from the timetable as the trades before it leave it.
            var ends = step.Exchanges.SelectMany(e => new[] { e.First, e.Second }).ToArray();
            var plan = await api.Send<TimetableSwapPlan>(HttpMethod.Post, "api/timetable/swap-plan", new TimetableSwapPlanRequest(
                ends.Select(p => p.Date).Distinct().ToArray(), boardDependencies, BoardExchanges, ends.Select(p => p.ClassId).Distinct().ToArray()));
            foreach (var slot in plan.Slots) knownLessons[slot.Position] = slot.Lesson;
            boardMoves.Add(new(step, "자동 정리 · " + MoveLabel(step)));
        }
        boardRequestId = null; boardCarry = null;
        await Board();
        feedback.Text = BoardTangle() is { } tangle ? $"{steps.Length}번 더 바꿨지만 아직 겹친 수업이 있습니다. " + tangle
            : $"자동으로 {steps.Length}번 더 바꿔 모든 수업이 자리를 잡았습니다. 아래 변경 기록을 확인한 뒤 신청하세요.";
    }

    // One trade in the record: the class and both lessons, and the classes of a bundle that moved with it.
    string MoveLabel(TimetableSwapOption option)
    {
        var slots = new Dictionary<TimetablePosition, TimetableSlot>(knownLessons);
        foreach (var s in boardPlan?.Slots ?? []) slots[s.Position] = s.Lesson;
        if (boardPick is { } picked) slots.TryAdd(picked.Position, picked.Lesson);
        string Lesson(TimetablePosition p) => slots.TryGetValue(p, out var l) ? $"{p.Period}교시 {l.Subject}({l.TeacherName})" : p.Period + "교시";
        string Line(TimetableExchange e) => $"{DayLabel(e.First.Date)} {(slots.TryGetValue(e.First, out var l) ? l.ClassName : "")} {Lesson(e.First)}  ↔  " +
            (e.Second.Date == e.First.Date ? "" : DayLabel(e.Second.Date) + " ") + Lesson(e.Second);
        return string.Join("\n", option.Exchanges.Select((e, i) => (i == 0 ? "" : "함께 이동(묶음) · ") + Line(e)));
    }
}
