using System;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SchoolMessenger.Contracts;

namespace SchoolMessenger.Desktop;

// 교체하지 않는 과목·시간: subjects (creative activities and the like) and weekly times the timetable manager keeps out of
// teachers' trades. Each change is saved at once, like the swap range beside it.
public sealed partial class TimetableWindow
{
    static readonly string[] FixedWeekdays = ["월", "화", "수", "목", "금"];
    static string FixedLabel(TimetableFixedTime t) => $"{FixedWeekdays[t.Weekday - 1]}요일 {t.Period}교시 · {(t.Grade == 0 ? "모든 학년" : t.Grade + "학년")}";
    // A server before 0.1.18 keeps no subjects and says none.
    string[]? KeptSubjects => setup.TryGetProperty("keptSubjects", out var kept) && kept.ValueKind == JsonValueKind.Array ? kept.EnumerateArray().Select(s => s.GetString() ?? "").ToArray() : null;

    sealed record FixedParts(Window Window, ComboBox Day, ComboBox Period, ComboBox Grade, Button Add, StackPanel List, TextBlock Note, TextBox? Find, WrapPanel? Kept, WrapPanel? Found);

    Task FixedTimesEditor() => KeptEditor(SwapQueue);

    async Task KeptEditor(Func<Task> back)
    {
        (await BuildFixedTimes()).Window.ShowDialog();
        setup = await api.Get<JsonElement>("api/timetable/setup");
        await back();
    }

    async Task<FixedParts> BuildFixedTimes()
    {
        var times = await api.Get<TimetableFixedTime[]>("api/timetable/fixed-times");
        var kept = KeptSubjects;
        var grades = setup.GetProperty("classes").EnumerateArray().Select(c => c.GetProperty("grade").GetInt32()).Where(g => g > 0).Distinct().Order().ToArray();
        var window = new Window { Owner = this, Title = "교체하지 않는 과목·시간", Width = 520, Height = Math.Min(680, SystemParameters.WorkArea.Height - 40), WindowStartupLocation = WindowStartupLocation.CenterOwner, Style = (Style)FindResource("SchoolWindow") };
        window.SetResourceReference(BackgroundProperty, "Soft");
        var page = new DockPanel { Margin = new Thickness(22, 18, 22, 18) }; window.Content = page;
        var top = new StackPanel(); DockPanel.SetDock(top, Dock.Top); page.Children.Add(top);
        top.Children.Add(AdminUi.PageTitle(kept is null ? "교체하지 않는 시간" : "교체하지 않는 과목·시간",
            "여기 넣은 과목과 시간의 수업은 선생님들이 교체 신청으로 옮기거나 그 시간으로 넣을 수 없습니다. 시간표 담당자는 바꿀 수 있습니다."));
        var note = AdminUi.Label("", "Muted", 12); note.TextWrapping = TextWrapping.Wrap; note.Margin = new Thickness(0, 0, 0, 8); top.Children.Add(note);
        var content = new StackPanel();
        page.Children.Add(new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });

        // 과목: the names as the base timetable writes them, found by letters or first consonants.
        TextBox? find = null; WrapPanel? chips = null, found = null;
        if (kept is not null)
        {
            var subjects = (await api.Get<TimetableBaseLesson[]>("api/timetable/base-lessons")).Select(l => l.Subject).Distinct().Order(StringComparer.CurrentCulture).ToArray();
            content.Children.Add(AdminUi.Group("과목"));
            var box = new StackPanel();
            chips = new WrapPanel(); box.Children.Add(chips);
            var hint = AdminUi.Label("과목 이름이나 초성으로 찾아 넣기 (예: ㄷㅇ)", "Faint", 12); hint.Margin = new Thickness(10, 9, 0, 0); hint.IsHitTestVisible = false; hint.VerticalAlignment = VerticalAlignment.Top;
            find = new TextBox { MaxLength = 40, Margin = new Thickness(0, 4, 0, 0) }; AutomationProperties.SetName(find, "교체하지 않을 과목 찾기");
            var field = new Grid(); field.Children.Add(find); field.Children.Add(hint); box.Children.Add(field);
            found = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) }; box.Children.Add(found);
            content.Children.Add(AdminUi.Card(box, 14));

            async Task SaveKept(string[] next, string done)
            {
                try { kept = await api.Send<string[]>(HttpMethod.Put, "api/timetable/kept-subjects", next); find.Text = ""; Chips(); note.Text = done; }
                catch (Exception error) when (error is InvalidOperationException or HttpRequestException or TaskCanceledException or JsonException) { note.Text = error.Message; }
            }
            Button Chip(string text, string name, string? style)
            {
                var chip = new Button { Content = text, FontSize = 12, FontWeight = FontWeights.Normal, MinHeight = 26, Padding = new Thickness(9, 2, 9, 2), Margin = new Thickness(0, 0, 6, 6) };
                if (style is not null) chip.SetResourceReference(StyleProperty, style);
                AutomationProperties.SetName(chip, name); return chip;
            }
            void Chips()
            {
                chips.Children.Clear();
                if (kept.Length == 0) chips.Children.Add(AdminUi.Label("교체하지 않는 과목이 없습니다.", "Faint", 12));
                foreach (var subject in kept)
                {
                    var chip = Chip(subject + "  ×", subject + " 빼기", null); chip.ToolTip = "누르면 교체하지 않는 과목에서 뺍니다.";
                    chip.Click += async (_, _) => await SaveKept(kept.Where(s => s != subject).ToArray(), $"‘{subject}’{Josa.Eul(subject)} 뺐습니다. 이제 선생님들이 이 과목 수업을 바꿀 수 있습니다.");
                    chips.Children.Add(chip);
                }
            }
            // Only the list under the box changes as letters are typed: the box keeps what the Korean input method is composing.
            find.TextChanged += (_, _) =>
            {
                hint.Visibility = find.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                found.Children.Clear();
                var typed = find.Text.Trim();
                if (typed.Length == 0) return;
                var matches = subjects.Where(s => !kept.Contains(s) && SubjectSearch.Matches(s, typed)).Take(12).ToArray();
                var offers = matches.Length > 0 || kept.Contains(typed) ? matches : [typed];
                foreach (var subject in offers)
                {
                    var add = Chip("+ " + subject, subject + " 넣기", "SubtleButton");
                    add.Click += async (_, _) => await SaveKept([.. kept, subject], $"‘{subject}’{Josa.Eul(subject)} 넣었습니다. 이 과목 수업은 시간표 담당자만 바꿀 수 있습니다.");
                    found.Children.Add(add);
                }
                if (matches.Length == 0 && offers.Length > 0) found.Children.Insert(0, AdminUi.Label("기초시간표에 없는 이름입니다. 그대로 넣으려면 누르세요.", "Faint", 12));
            };
            Chips();
            var timeGroup = AdminUi.Group("시간"); timeGroup.Margin = new Thickness(0, 16, 0, 8); content.Children.Add(timeGroup);
        }

        var form = new WrapPanel();
        ComboBox Pick(string name, string[] items, double width)
        {
            var box = new ComboBox { ItemsSource = items, SelectedIndex = 0, Width = width, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(box, name); form.Children.Add(box); return box;
        }
        var day = Pick("요일", FixedWeekdays.Select(d => d + "요일").ToArray(), 84);
        var period = Pick("교시", Enumerable.Range(1, 9).Select(p => p + "교시").ToArray(), 76);
        var grade = Pick("학년", ["모든 학년", .. grades.Select(g => g + "학년")], 104);
        var add = new Button { Content = "추가", MinWidth = 70, VerticalAlignment = VerticalAlignment.Center };
        add.SetResourceReference(StyleProperty, "PrimaryButton"); form.Children.Add(add);
        content.Children.Add(AdminUi.Card(form, 14));
        var list = new StackPanel { Margin = new Thickness(0, 8, 0, 0) }; content.Children.Add(list);

        async Task Save(TimetableFixedTime[] next, string done)
        {
            try { times = await api.Send<TimetableFixedTime[]>(HttpMethod.Put, "api/timetable/fixed-times", next); Draw(); note.Text = done; }
            catch (Exception error) when (error is InvalidOperationException or HttpRequestException or TaskCanceledException or JsonException) { note.Text = error.Message; }
        }
        void Draw()
        {
            list.Children.Clear();
            if (times.Length == 0) { list.Children.Add(AdminUi.Empty("등록한 시간이 없습니다", "위에서 요일·교시·학년을 고르고 ‘추가’를 누르세요. 기초시간표를 올리면 학년 전체가 위 과목인 시간은 저절로 들어옵니다.")); return; }
            foreach (var time in times)
            {
                var row = new DockPanel();
                var remove = new Button { Content = "삭제", Padding = new Thickness(12, 3, 12, 3) }; remove.SetResourceReference(StyleProperty, "DangerButton");
                AutomationProperties.SetName(remove, FixedLabel(time) + " 삭제");
                DockPanel.SetDock(remove, Dock.Right); row.Children.Add(remove);
                var label = AdminUi.Label(FixedLabel(time), "Ink", 13); label.VerticalAlignment = VerticalAlignment.Center; row.Children.Add(label);
                remove.Click += async (_, _) => await Save(times.Where(t => t != time).ToArray(), FixedLabel(time) + Josa.Eul(FixedLabel(time)) + " 지웠습니다. 이제 선생님들이 이 시간 수업을 바꿀 수 있습니다.");
                var card = AdminUi.Card(row, 10); card.Margin = new Thickness(0, 0, 0, 6); list.Children.Add(card);
            }
        }
        add.Click += async (_, _) =>
        {
            var time = new TimetableFixedTime(day.SelectedIndex + 1, period.SelectedIndex + 1, grade.SelectedIndex == 0 ? 0 : grades[grade.SelectedIndex - 1]);
            if (times.Contains(time)) { note.Text = FixedLabel(time) + Josa.Eun(FixedLabel(time)) + " 이미 있습니다."; return; }
            await Save([.. times, time], FixedLabel(time) + Josa.Eul(FixedLabel(time)) + " 추가했습니다. 매주 이 시간 수업은 시간표 담당자만 바꿀 수 있습니다.");
        };
        Draw();
        return new(window, day, period, grade, add, list, note, find, chips, found);
    }

    // The manager adds a weekly time, the board shades it, and taking it away again frees it; then the same with a subject,
    // found by its first consonants.
    async Task VerifyFixedTimes(TimetablePlanSlot lesson, Action<string> capture, Action<Window, string> captureWindow)
    {
        var date = TimetableDate(lesson.Position.Date);
        var parts = await BuildFixedTimes(); parts.Window.Show();
        parts.Day.SelectedIndex = ((int)date.DayOfWeek + 6) % 7; parts.Period.SelectedIndex = lesson.Position.Period - 1;
        parts.Add.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        for (var i = 0; i < 50 && parts.Note.Text.Length == 0; i++) await Task.Delay(100);
        parts.Window.UpdateLayout();
        if (!parts.Note.Text.Contains("추가했습니다")) throw new InvalidOperationException("교체하지 않는 시간을 추가하지 못했습니다: " + parts.Note.Text);
        captureWindow(parts.Window, "timetable-fixed-times");
        parts.Window.Close();
        boardWeek = date.AddDays(-(((int)date.DayOfWeek + 6) % 7)); await Board(); UpdateLayout();
        if (!boardCells.TryGetValue(lesson.Position, out var cell) || (string)cell.Tag != "fixed") throw new InvalidOperationException("교체하지 않는 시간이 교체 표에 표시되지 않았습니다.");
        capture("timetable-board-fixed");
        await api.Send<TimetableFixedTime[]>(HttpMethod.Put, "api/timetable/fixed-times", Array.Empty<TimetableFixedTime>());
        await Board();
        if (boardPlan!.Slots.Any(s => s.Fixed)) throw new InvalidOperationException("교체하지 않는 시간을 지웠는데 표에 남아 있습니다.");
        if (KeptSubjects is not { } before) return;

        const string Initials = "ㄱㄲㄴㄷㄸㄹㅁㅂㅃㅅㅆㅇㅈㅉㅊㅋㅌㅍㅎ";
        var subject = lesson.Lesson.Subject;
        var typed = string.Concat(subject.Replace(" ", "").Select(c => c is >= '가' and <= '힣' ? Initials[(c - '가') / 588] : c));
        parts = await BuildFixedTimes(); parts.Window.Show();
        parts.Find!.Text = typed; parts.Window.UpdateLayout();
        var offer = parts.Found!.Children.OfType<Button>().FirstOrDefault(b => AutomationProperties.GetName(b) == subject + " 넣기")
            ?? throw new InvalidOperationException($"‘{typed}’로 찾은 과목에 {subject}이 없습니다.");
        captureWindow(parts.Window, "timetable-kept-search");
        offer.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        for (var i = 0; i < 50 && !parts.Note.Text.Contains("넣었습니다"); i++) await Task.Delay(100);
        parts.Window.UpdateLayout();
        if (!parts.Kept!.Children.OfType<Button>().Any(b => AutomationProperties.GetName(b) == subject + " 빼기")) throw new InvalidOperationException("찾은 과목을 교체하지 않는 과목에 넣지 못했습니다: " + parts.Note.Text);
        captureWindow(parts.Window, "timetable-kept-subjects");
        parts.Window.Close();
        await Board(); UpdateLayout();
        if (!boardCells.TryGetValue(lesson.Position, out cell) || (string)cell.Tag != "fixed") throw new InvalidOperationException("교체하지 않는 과목이 교체 표에 표시되지 않았습니다.");
        await api.Send<string[]>(HttpMethod.Put, "api/timetable/kept-subjects", before);
        setup = await api.Get<JsonElement>("api/timetable/setup");
        await Board();
        if (boardPlan!.Slots.Any(s => s.Position == lesson.Position && s.Fixed)) throw new InvalidOperationException("교체하지 않는 과목을 뺐는데 표에 남아 있습니다.");
    }
}
