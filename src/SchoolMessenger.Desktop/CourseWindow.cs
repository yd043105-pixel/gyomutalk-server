using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace SchoolMessenger.Desktop;

// 특별활동 신청 for the duty teacher: first come, first served rounds and their seats, the student roster, and the one-time
// Google connection. Students sign up on the school's own Apps Script page; this window only talks to the school server.
public sealed class CourseWindow : Window
{
    public sealed record Round(string Id, string Title, int[] Grades, Dictionary<string, long> Opens, long Closes, int Max, long? PublishedAt, long? PulledAt, int Students, int Signed, int Seats);
    public sealed record Student(string Id, int Grade, int ClassNo, int Number, string Name);
    // Seats maps a grade to its seats, or "0" to seats every grade shares.
    public sealed record Activity(string? Id, string Name, string? Note, Dictionary<string, int> Seats);
    public sealed record Setup(bool Connected, string ScriptUrl, bool ScriptCurrent, GradeCount[] Grades);
    public sealed record GradeCount(int Grade, int Count);
    public sealed record Pick(string Activity, long At);
    public sealed record Answer(string Id, int Grade, int ClassNo, int Number, string Name, bool Linked, Pick[] Picks);
    public sealed record Detail(string Id, string Title, int[] Grades, Dictionary<string, long> Opens, long Closes, int Max, Activity[] Activities, long? PublishedAt, long? PulledAt);
    public sealed record Results(Detail Round, Answer[] Students);
    public sealed record StudentLink(int Grade, int ClassNo, int Number, string Name, string Link);
    public sealed record Row(int Grade, int ClassNo, int Number, string Name);
    public sealed record Read(Row[] Students, int Skipped, string Columns);

    readonly Api api;
    readonly StackPanel body = new() { Margin = new Thickness(24, 16, 24, 24) };
    readonly ScrollViewer page = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(24, 8, 24, 12), FontSize = 12 };
    // Save and cancel of a long form stay at the bottom of the window instead of scrolling away under the activities.
    readonly Border footer = new() { Visibility = Visibility.Collapsed, BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(24, 10, 24, 0) };
    bool busy; string tab = "rounds"; int rosterGrade; int rosterClass;
    static readonly CultureInfo Korean = CultureInfo.GetCultureInfo("ko-KR");
    static readonly TimeSpan Korea = TimeSpan.FromHours(9);
    string resultView = "counts"; string search = ""; int pickGrade; int pickClass; bool waitingOnly;
    // Students ticked under 미신청 학생만, to go into one activity together.
    readonly HashSet<string> chosen = [];

    public CourseWindow(MainWindow main)
    {
        api = main.Api!; main.RegisterWorkWindow(this); Resources = main.Resources;
        Title = "교무톡 · 특별활동 신청"; Width = 960; Height = 760; MinWidth = 700; MinHeight = 500; FontSize = 13;
        Style = (Style)FindResource("SchoolWindow"); WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var dock = new DockPanel(); DockPanel.SetDock(status, Dock.Bottom); dock.Children.Add(status);
        footer.SetResourceReference(Border.BorderBrushProperty, "Line"); DockPanel.SetDock(footer, Dock.Bottom); dock.Children.Add(footer);
        page.Content = body; dock.Children.Add(page);
        dock.SetResourceReference(BackgroundProperty, "Surface");
        var root = new Grid(); root.Children.Add(dock); lockLayer.Child = LockCard(); lockLayer.SetResourceReference(Border.BackgroundProperty, "Surface"); root.Children.Add(lockLayer); Content = root;
        var idle = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        idle.Tick += (_, _) => { if (opened && lockLayer.Visibility != Visibility.Visible && DateTime.UtcNow - lastInput > IdleLimit) { _ = Release(); Lock("10분 동안 쓰지 않아 잠갔습니다.", false); } };
        PreviewMouseDown += (_, _) => Touch(); PreviewKeyDown += (_, _) => Touch();
        Loaded += (_, _) => { Lock("", false); idle.Start(); };
        Closed += (_, _) =>
        {
            idle.Stop(); _ = Release();
            try { if (Directory.Exists(PrintFolder)) Directory.Delete(PrintFolder, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        };
    }

    // ── Lock: the teacher's own 교무톡 password opens the window and is asked again after ten idle minutes, so a teacher PC
    // left signed in cannot be used by someone passing by. The server keeps the same rule, so nothing answers while locked. ──
    readonly Border lockLayer = new() { Visibility = Visibility.Collapsed };
    readonly PasswordBox lockBox = new() { MaxLength = 128 };
    readonly TextBlock lockNote = new() { TextWrapping = TextWrapping.Wrap, FontSize = 13, Margin = new Thickness(0, 8, 0, 0) };
    bool opened, unlocking, interrupted; DateTime lastInput = DateTime.UtcNow, lastTouch = DateTime.UtcNow;
    static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(10);
    Border LockCard()
    {
        var stack = new StackPanel();
        stack.Children.Add(AdminUi.Heading("특별활동 신청 잠금", 18));
        var why = AdminUi.Label("자리를 비운 사이 다른 사람이 바꾸지 못하게, 교무톡에 로그인할 때 쓰는 비밀번호를 한 번 더 넣으세요.", "Muted", 13); why.Margin = new Thickness(0, 6, 0, 14); stack.Children.Add(why);
        AutomationProperties.SetName(lockBox, "교무톡 비밀번호"); stack.Children.Add(lockBox);
        lockNote.SetResourceReference(TextBlock.ForegroundProperty, "Danger"); lockNote.Visibility = Visibility.Collapsed; stack.Children.Add(lockNote);
        var open = new Button { Content = "열기", Margin = new Thickness(0, 14, 0, 0) }; open.SetResourceReference(StyleProperty, "PrimaryButton");
        open.Click += async (_, _) => await UnlockAsync(); lockBox.KeyDown += async (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) await UnlockAsync(); };
        stack.Children.Add(open);
        var help = AdminUi.Label("비밀번호를 잊었으면 관리자에게 ‘계정 초기화’를 요청하세요. 10분 동안 쓰지 않으면 다시 잠깁니다.", "Faint", 12); help.Margin = new Thickness(0, 12, 0, 0); stack.Children.Add(help);
        var card = AdminUi.Card(stack, 24); card.Width = 380; card.HorizontalAlignment = HorizontalAlignment.Center; card.VerticalAlignment = VerticalAlignment.Center; return card;
    }
    void Lock(string why, bool midAction)
    {
        interrupted |= midAction; lockNote.Text = why; lockNote.Visibility = why.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        lockBox.Clear(); lockLayer.Visibility = Visibility.Visible;
        // The screen tour signs in with a throwaway password and fills it here, so it can go on past the lock.
        if (Environment.GetEnvironmentVariable("YY_SCREEN_TOUR") is { Length: > 0 } && Environment.GetEnvironmentVariable("SCHOOL_UI_PASSWORD") is { Length: > 0 } test) lockBox.Password = test;
        Dispatcher.InvokeAsync(() => lockBox.Focus(), DispatcherPriority.Input);
    }
    async Task UnlockAsync()
    {
        if (unlocking) return; unlocking = true;
        try
        {
            await api.Send<System.Text.Json.JsonElement>(HttpMethod.Post, "api/activities/unlock", new { password = lockBox.Password });
            lockBox.Clear(); lockLayer.Visibility = Visibility.Collapsed; lastInput = lastTouch = DateTime.UtcNow;
            if (!opened) { opened = true; await Run(Open); }
            else if (interrupted) Say("잠금을 풀었습니다. 방금 누른 것을 한 번 더 누르세요.", false);
            interrupted = false;
        }
        catch (Exception e) when (e is InvalidOperationException or HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        { lockNote.Text = e.Message; lockNote.Visibility = Visibility.Visible; lockBox.Clear(); lockBox.Focus(); }
        finally { unlocking = false; }
    }
    // Using the window keeps the server side open too, so a long form typed without a click to the server is not refused on save.
    void Touch()
    {
        if (lockLayer.Visibility == Visibility.Visible) return;
        lastInput = DateTime.UtcNow;
        if (opened && lastInput - lastTouch > TimeSpan.FromMinutes(4)) { lastTouch = lastInput; _ = Quietly(() => api.Get<Setup>("api/activities/setup")); }
    }
    Task Release() => Quietly(() => api.Send<System.Text.Json.JsonElement>(HttpMethod.Post, "api/activities/lock"));
    static async Task Quietly<T>(Func<Task<T>> call)
    {
        try { await call(); } catch (Exception e) when (e is InvalidOperationException or HttpRequestException or TaskCanceledException or System.Text.Json.JsonException) { }
    }

    // One action at a time; a slow one says what it is doing, and a failure stays on screen with what to do next.
    async Task Run(Func<Task> action, string? doing = null)
    {
        if (busy) return; busy = true; body.IsEnabled = footer.IsEnabled = false; lastTouch = DateTime.UtcNow;
        Say(doing ?? "", false);
        try { await action(); if (doing is not null && status.Text == doing) Say("", false); }
        catch (ApiRequestException e) when ((int)e.StatusCode == 423) { Say("", false); Lock(e.Message, true); }
        catch (Exception e) when (e is InvalidOperationException or HttpRequestException or IOException or TaskCanceledException or System.Text.Json.JsonException) { Say(e.Message, true); }
        finally { busy = false; body.IsEnabled = footer.IsEnabled = true; }
    }
    void Say(string text, bool problem) { status.Text = text; status.SetResourceReference(TextBlock.ForegroundProperty, problem ? "Danger" : "Muted"); }
    Task Open() => tab switch { "roster" => Roster(), "connect" => Connect(), _ => Rounds() };

    void Header(string? actionLabel = null, Func<Task>? action = null)
    {
        // Every new page starts at its top, not where the last page was scrolled to.
        body.Children.Clear(); page.ScrollToTop(); footer.Child = null; footer.Visibility = Visibility.Collapsed;
        var head = new DockPanel();
        if (actionLabel is not null)
        {
            var primary = new Button { Content = actionLabel, VerticalAlignment = VerticalAlignment.Center }; primary.SetResourceReference(StyleProperty, "PrimaryButton");
            primary.Click += async (_, _) => await Run(action!); DockPanel.SetDock(primary, Dock.Right); head.Children.Add(primary);
        }
        head.Children.Add(AdminUi.Heading("특별활동 신청", 22)); body.Children.Add(head);
        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(-4, 6, 0, 0) };
        foreach (var (key, label) in new[] { ("rounds", "신청 · 결과"), ("roster", "학생 명단"), ("connect", "구글 연결") })
        {
            var button = new Button { Content = label, Tag = key == tab ? "selected" : null }; button.SetResourceReference(StyleProperty, "TabButton");
            button.Click += async (_, _) => { tab = key; await Run(Open); }; tabs.Children.Add(button);
        }
        body.Children.Add(tabs);
        var rule = new Border { Height = 1, Margin = new Thickness(-24, 0, -24, 18) }; rule.SetResourceReference(Border.BackgroundProperty, "Line"); body.Children.Add(rule);
    }
    static Button Plain(string label, Func<Task> action, CourseWindow owner)
    {
        var button = new Button { Content = label, Margin = new Thickness(0, 0, 8, 8) };
        button.Click += async (_, _) => await owner.Run(action); return button;
    }
    static DateTimeOffset Local(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).ToOffset(Korea);
    static string When(long ms) => Local(ms).ToString("M월 d일(ddd) HH:mm", Korean);
    static string Short(long ms) => Local(ms).ToString("M/d HH:mm:ss", Korean);
    static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    static string Grades(int[] grades) => string.Join("·", grades) + "학년";
    // "12월 20일(금) 09:00 시작" when every grade opens together, otherwise one line per grade.
    static string Opening(IReadOnlyDictionary<string, long> opens) =>
        opens.Values.Distinct().Count() == 1 ? When(opens.Values.First()) + " 시작" : string.Join(" · ", opens.OrderBy(o => o.Key).Select(o => $"{o.Key}학년 {When(o.Value)}")) + " 시작";
    static (string Text, string Tone) State(long? published, IReadOnlyDictionary<string, long> opens, long closes) =>
        published is null ? ("링크 보내기 전", "Neutral") : Now >= closes ? ("마감", "Neutral") : Now < opens.Values.Min() ? ("시작 전", "Warning") : ("신청 받는 중", "Success");
    static int Seats(Activity a, int grade) => a.Seats.TryGetValue("0", out var shared) ? shared : a.Seats.GetValueOrDefault(grade.ToString(CultureInfo.InvariantCulture));
    static bool Split(Activity a) => !a.Seats.ContainsKey("0");
    static IEnumerable<Answer> In(Results r, Activity a) => r.Students.Where(s => s.Picks.Any(p => p.Activity == a.Id)).OrderBy(s => s.Picks.First(p => p.Activity == a.Id).At);
    // "12 / 20명", or "1학년 3/5 · 2학년 2/5" when each grade has its own seats.
    static string Filled(Results r, Activity a)
    {
        var taken = In(r, a).ToArray();
        if (!Split(a)) return $"{taken.Length} / {a.Seats["0"]}명";
        return string.Join(" · ", r.Round.Grades.Where(g => Seats(a, g) > 0).Select(g => $"{g}학년 {taken.Count(s => s.Grade == g)}/{Seats(a, g)}"));
    }
    static int SeatsLeft(Results r, Activity a, int grade) => Seats(a, grade) - In(r, a).Count(s => !Split(a) || s.Grade == grade);
    static string ActivityName(Detail round, string id) => round.Activities.FirstOrDefault(a => a.Id == id)?.Name ?? "(폐강한 활동)";

    // ── Rounds ──
    async Task Rounds()
    {
        var setup = await api.Get<Setup>("api/activities/setup"); var rounds = await api.Get<Round[]>("api/activities/rounds");
        Header(setup.Connected ? "새 신청 만들기" : null, () => Editor(null));
        if (setup.Connected && !setup.ScriptCurrent) body.Children.Add(Warning("교무톡이 업데이트되어 구글 스크립트를 새로 붙여넣어야 합니다. ‘구글 연결’에서 코드를 다시 복사해 새 버전으로 배포하세요."));
        if (!setup.Connected)
        {
            var go = new Button { Content = "구글 연결하기" }; go.SetResourceReference(StyleProperty, "PrimaryButton"); go.Click += async (_, _) => { tab = "connect"; await Run(Open); };
            body.Children.Add(AdminUi.EmptyCard("먼저 구글을 연결하세요", "학생 신청 화면은 학교 구글 계정의 앱스스크립트에서 열립니다. 처음 한 번만 연결하면 됩니다.", go)); return;
        }
        if (rounds.Length == 0)
        {
            var add = new Button { Content = "새 신청 만들기" }; add.SetResourceReference(StyleProperty, "PrimaryButton"); add.Click += async (_, _) => await Run(() => Editor(null));
            body.Children.Add(AdminUi.EmptyCard("아직 만든 신청이 없습니다", setup.Grades.Length == 0 ? "‘학생 명단’에 나이스 명단을 먼저 올린 뒤, 활동과 정원을 넣어 신청을 만드세요." : "활동과 정원, 시작 시각을 넣어 신청을 만들고 학생 링크를 보내세요.", add)); return;
        }
        foreach (var round in rounds)
        {
            var row = new Grid(); row.ColumnDefinitions.Add(new ColumnDefinition()); row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var words = new StackPanel(); var title = AdminUi.Heading(round.Title, 15); title.TextTrimming = TextTrimming.CharacterEllipsis; title.TextWrapping = TextWrapping.NoWrap; words.Children.Add(title);
            var meta = AdminUi.Label($"{Grades(round.Grades)} · {Opening(round.Opens)} · {When(round.Closes)} 마감", "Muted", 12); meta.Margin = new Thickness(0, 4, 0, 0); meta.TextTrimming = TextTrimming.CharacterEllipsis; meta.TextWrapping = TextWrapping.NoWrap; words.Children.Add(meta); row.Children.Add(words);
            var side = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center }; Grid.SetColumn(side, 1);
            var (text, tone) = State(round.PublishedAt, round.Opens, round.Closes);
            side.Children.Add(AdminUi.Badge(text, tone));
            var count = AdminUi.Label(round.PublishedAt is null ? "" : $"신청 {round.Signed} / {round.Students}명", "Ink", 13, true); count.Margin = new Thickness(14, 0, 4, 0); count.VerticalAlignment = VerticalAlignment.Center; side.Children.Add(count);
            row.Children.Add(side);
            var open = new Button { Content = row, HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(18, 14, 18, 14), Margin = new Thickness(0, 0, 0, 10), Background = Brushes.Transparent };
            AutomationProperties.SetName(open, round.Title + " 결과 보기"); open.Click += async (_, _) => await Run(() => ShowRound(round.Id, round.PublishedAt is not null), round.PublishedAt is not null ? "구글에서 신청 내용을 가져오는 중…" : null);
            body.Children.Add(open);
        }
    }
    Border Warning(string text)
    {
        var note = new Border { Child = AdminUi.Label(text, "Warning", 13), Padding = new Thickness(14, 10, 14, 10), CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 0, 0, 14) };
        note.SetResourceReference(Border.BackgroundProperty, "WarningTint"); return note;
    }

    // ── One round: seats per activity, who is in each, and each student's seats ──
    async Task ShowRound(string id, bool pull)
    {
        Results results;
        if (pull)
        {
            try { results = await api.Send<Results>(HttpMethod.Post, $"api/activities/rounds/{id}/refresh"); }
            catch (InvalidOperationException e) { results = await api.Get<Results>($"api/activities/rounds/{id}/results"); Draw(results); Say(e.Message + " 마지막으로 가져온 내용을 보여 줍니다.", true); return; }
        }
        else results = await api.Get<Results>($"api/activities/rounds/{id}/results");
        Draw(results);
    }
    void Draw(Results results, bool keepPlace = false)
    {
        var round = results.Round; var signed = results.Students.Count(s => s.Picks.Length > 0); var total = results.Students.Length; var offset = page.VerticalOffset;
        Header();
        // A seat put in or taken out redraws the page where the teacher was, not at its top.
        if (keepPlace) Dispatcher.InvokeAsync(() => page.ScrollToVerticalOffset(offset), DispatcherPriority.Loaded);
        var back = new Button { Content = "‹  신청 목록으로", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 10) }; back.SetResourceReference(StyleProperty, "SubtleButton");
        back.Click += async (_, _) => await Run(Rounds); body.Children.Add(back);
        var titleLine = new WrapPanel(); var heading = AdminUi.Heading(round.Title, 20); heading.Margin = new Thickness(0, 0, 10, 0); titleLine.Children.Add(heading);
        var (state, tone) = State(round.PublishedAt, round.Opens, round.Closes); var badge = AdminUi.Badge(state, tone); badge.VerticalAlignment = VerticalAlignment.Center; titleLine.Children.Add(badge); body.Children.Add(titleLine);
        var meta = AdminUi.Label($"{Grades(round.Grades)} · {Opening(round.Opens)} · {When(round.Closes)} 마감 · 한 사람 {round.Max}개까지" + (round.PulledAt is { } at ? $" · {Local(at):HH:mm}에 가져옴" : ""), "Muted", 13); meta.Margin = new Thickness(0, 4, 0, 12); body.Children.Add(meta);
        var tools = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        var send = new Button { Content = round.PublishedAt is null ? "학생 링크 만들기" : "링크 다시 보내기", Margin = new Thickness(0, 0, 8, 8), ToolTip = "명단에 새로 들어온 학생에게도 링크를 만들고, 바뀐 내용을 학생 화면에 반영합니다. 이미 나눠 준 링크와 받은 자리는 그대로입니다." };
        if (round.PublishedAt is null) send.SetResourceReference(StyleProperty, "PrimaryButton");
        send.Click += async (_, _) => await Run(async () =>
        {
            var sent = await api.Send<System.Text.Json.JsonElement>(HttpMethod.Post, $"api/activities/rounds/{round.Id}/publish");
            await ShowRound(round.Id, false); Say($"학생 {sent.GetProperty("students").GetInt32()}명의 링크를 구글에 올렸습니다. ‘링크 목록 저장’으로 담임 선생님께 나눠 주세요. 학생은 시작 시각 전에 링크를 열어 두면 시간이 되었을 때 버튼이 켜집니다.", false);
        }, "구글에 신청 내용을 올리는 중…");
        tools.Children.Add(send);
        if (round.PublishedAt is not null)
        {
            tools.Children.Add(Plain("결과 새로고침", () => ShowRound(round.Id, true), this));
            tools.Children.Add(Plain("링크 목록 저장", () => SaveLinks(round), this));
            tools.Children.Add(Plain("결과 저장", () => SaveResults(results), this));
        }
        tools.Children.Add(Plain("수정", () => Editor(round), this));
        var remove = new Button { Content = "삭제", Margin = new Thickness(0, 0, 8, 8) }; remove.SetResourceReference(StyleProperty, "DangerButton");
        remove.Click += async (_, _) => await Run(async () =>
        {
            if (Notice.Show(this, $"‘{round.Title}’ 신청을 지울까요?\n\n학생 링크가 더 이상 열리지 않고, 받은 자리도 함께 지워집니다. 되돌릴 수 없으니 필요하면 먼저 ‘결과 저장’을 누르세요.", "신청 삭제", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
            await api.Send<System.Text.Json.JsonElement>(HttpMethod.Post, $"api/activities/rounds/{round.Id}/delete"); await Rounds(); Say("신청을 지웠습니다.", false);
        }, "구글에서 신청을 내리는 중…");
        tools.Children.Add(remove); body.Children.Add(tools);
        if (round.PublishedAt is null)
        {
            body.Children.Add(AdminUi.EmptyCard("아직 학생 링크를 만들지 않았습니다", $"‘학생 링크 만들기’를 누르면 {Grades(round.Grades)} 학생마다 링크가 만들어져 구글에 올라갑니다. 시작 시각 전까지는 학생이 링크를 열어도 신청 버튼이 꺼져 있습니다.")); return;
        }
        // One view at a time, so the table someone came for is on screen without scrolling past the others.
        // Only the part below the view buttons is redrawn, so the page does not jump back to the top.
        var views = new WrapPanel { Margin = new Thickness(0, 4, 0, 10) }; var content = new StackPanel();
        void Paint(Button chip, bool on)
        {
            if (on) { chip.SetResourceReference(BackgroundProperty, "Pale"); chip.SetResourceReference(ForegroundProperty, "Blue"); chip.SetResourceReference(BorderBrushProperty, "Blue"); }
            else { chip.ClearValue(BackgroundProperty); chip.ClearValue(ForegroundProperty); chip.ClearValue(BorderBrushProperty); }
        }
        var choices = new[] { ("counts", $"활동별 인원 · 신청 {signed} / {total}명"), ("members", "활동별 명단"), ("students", $"학생별 넣기·빼기 · 미신청 {total - signed}명"), ("print", "인쇄") };
        foreach (var (key, label) in choices)
        {
            var chip = new Button { Content = label, Margin = new Thickness(0, 0, 6, 6), Tag = key }; chip.SetResourceReference(StyleProperty, "FilterButton"); Paint(chip, key == resultView);
            chip.Click += (_, _) => { resultView = key; foreach (var other in views.Children.OfType<Button>()) Paint(other, (string)other.Tag == key); Fill(); }; views.Children.Add(chip);
        }
        body.Children.Add(views); body.Children.Add(content); Fill();
        void Fill()
        {
            content.Children.Clear();
            if (resultView == "members") { content.Children.Add(Members(results)); return; }
            if (resultView == "students") { var box = new StackPanel(); People(results, box); content.Children.Add(AdminUi.Card(box, 18)); return; }
            if (resultView == "print") { var box = new StackPanel(); Prints(results, box); content.Children.Add(AdminUi.Card(box, 18)); return; }
            content.Children.Add(Counts(results));
        }
    }

    // Bars are out of the activity's seats, so a full bar is a full activity.
    Border Counts(Results results)
    {
        var round = results.Round; var stack = new StackPanel();
        foreach (var act in round.Activities)
        {
            var line = new Grid { Margin = new Thickness(0, 5, 0, 5) };
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(200) }); line.ColumnDefinitions.Add(new ColumnDefinition()); line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) }); line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });
            var label = AdminUi.Label(act.Name, "Ink", 13); label.TextTrimming = TextTrimming.CharacterEllipsis; label.TextWrapping = TextWrapping.NoWrap; label.ToolTip = act.Note is { Length: > 0 } note ? $"{act.Name} · {note}" : act.Name; label.VerticalAlignment = VerticalAlignment.Center; line.Children.Add(label);
            var taken = In(results, act).Count(); var seats = round.Grades.Sum(g => Split(act) ? Seats(act, g) : 0) is var sum and > 0 ? sum : Seats(act, round.Grades[0]);
            var track = new Grid { Height = 10, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 8, 0) }; Grid.SetColumn(track, 1);
            track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Min(taken, seats), GridUnitType.Star) }); track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0, seats - taken), GridUnitType.Star) });
            var back = new Border { CornerRadius = new CornerRadius(5) }; back.SetResourceReference(Border.BackgroundProperty, "Subtle"); Grid.SetColumnSpan(back, 2); track.Children.Add(back);
            var fill = new Border { CornerRadius = new CornerRadius(5) }; fill.SetResourceReference(Border.BackgroundProperty, taken >= seats ? "Success" : "Blue"); if (taken > 0) track.Children.Add(fill);
            line.Children.Add(track);
            var count = AdminUi.Label(Filled(results, act), "Ink", 13, true); count.TextAlignment = TextAlignment.Right; count.VerticalAlignment = VerticalAlignment.Center; count.TextTrimming = TextTrimming.CharacterEllipsis; count.TextWrapping = TextWrapping.NoWrap; Grid.SetColumn(count, 2); line.Children.Add(count);
            var cancel = new Button { Content = "폐강", HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Padding = new Thickness(8, 2, 8, 2) };
            cancel.SetResourceReference(StyleProperty, "SubtleButton"); cancel.SetResourceReference(ForegroundProperty, "Muted"); AutomationProperties.SetName(cancel, "폐강 " + act.Name); Grid.SetColumn(cancel, 3); line.Children.Add(cancel);
            cancel.Click += async (_, _) => await Run(async () =>
            {
                var people = In(results, act).ToArray();
                if (Notice.Show(this, $"‘{act.Name}’{Josa.Eul(act.Name)} 폐강할까요?\n\n" + (people.Length == 0 ? "신청한 학생은 없습니다. " : $"신청한 학생 {people.Length}명의 자리가 지워지고, 이 학생들은 마감 전까지 다른 활동을 신청할 수 있습니다. 누가 있었는지는 ‘결과 저장’으로 먼저 받아 두세요.\n\n") + "학생 화면에서 바로 사라지고 되돌릴 수 없습니다.", "폐강", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
                var after = await api.Send<Results>(HttpMethod.Post, $"api/activities/rounds/{round.Id}/cancel", new { activity = act.Id });
                Draw(after, true); Say($"‘{act.Name}’{Josa.Eul(act.Name)} 폐강했습니다." + (people.Length > 0 ? $" 자리를 잃은 학생 {people.Length}명에게 다른 활동을 신청하라고 알려 주세요: {string.Join(", ", people.Select(p => $"{p.Grade}-{p.ClassNo} {p.Name}"))}" : ""), false);
            }, "학생 화면에 반영하는 중…");
            stack.Children.Add(line);
        }
        return AdminUi.Card(stack, 18);
    }
    // Each activity's students in the order they got their seat, for the teacher who runs it.
    StackPanel Members(Results results)
    {
        var list = new StackPanel();
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var save = Plain("명단 저장(엑셀)", () => SaveMembers(results), this); save.Margin = new Thickness(8, 0, 0, 0); DockPanel.SetDock(save, Dock.Right); head.Children.Add(save);
        var hint = AdminUi.Label("신청한 순서대로입니다. 학생을 넣거나 빼려면 ‘학생별 넣기·빼기’를 누르세요.", "Muted", 12); hint.VerticalAlignment = VerticalAlignment.Center; head.Children.Add(hint); list.Children.Add(head);
        foreach (var act in results.Round.Activities)
        {
            var stack = new StackPanel(); stack.Children.Add(AdminUi.Heading($"{act.Name} · {Filled(results, act)}", 15));
            if (act.Note is { Length: > 0 } note) { var n = AdminUi.Label(note, "Muted", 12); n.Margin = new Thickness(0, 2, 0, 0); stack.Children.Add(n); }
            var people = In(results, act).ToArray();
            if (people.Length == 0) { var none = AdminUi.Label("아직 신청한 학생이 없습니다.", "Faint", 13); none.Margin = new Thickness(0, 8, 0, 0); stack.Children.Add(none); }
            var names = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
            foreach (var (s, i) in people.Select((s, i) => (s, i)))
            {
                var name = AdminUi.Label($"{i + 1}. {s.Grade}-{s.ClassNo}-{s.Number} {s.Name}", "Ink", 13); name.Margin = new Thickness(0, 4, 18, 0); name.Width = 170; name.TextTrimming = TextTrimming.CharacterEllipsis;
                name.ToolTip = $"{s.Grade}학년 {s.ClassNo}반 {s.Number}번 {s.Name} · {Short(s.Picks.First(p => p.Activity == act.Id).At)} 신청"; names.Children.Add(name);
            }
            stack.Children.Add(names);
            var card = AdminUi.Card(stack, 18); card.Margin = new Thickness(0, 0, 0, 12); list.Children.Add(card);
        }
        return list;
    }

    // ── Students one by one: the duty puts a student in (a returning member, a student who could not get online) or takes one out ──
    void People(Results results, StackPanel box)
    {
        box.Children.Clear();
        var grades = results.Students.Select(s => s.Grade).Distinct().Order().ToArray(); if (grades.Length == 0) { box.Children.Add(AdminUi.Label("이 신청에 들어간 학생이 없습니다.", "Faint", 13)); return; }
        if (!grades.Contains(pickGrade)) { pickGrade = grades[0]; pickClass = 0; }
        var classes = results.Students.Where(s => s.Grade == pickGrade).Select(s => s.ClassNo).Distinct().Order().ToArray(); if (!classes.Contains(pickClass)) pickClass = classes[0];
        var find = new TextBox { Width = 220, Margin = new Thickness(0, 0, 10, 8), ToolTip = "이름이나 초성(예: ㄱㅅㅇ)으로 찾기" };
        var top = new WrapPanel(); top.Children.Add(AdminUi.SearchField(find, "이름·초성 검색")); find.Text = search;
        var only = new CheckBox { Content = "미신청 학생만", IsChecked = waitingOnly, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 0, 8) }; top.Children.Add(only); box.Children.Add(top);
        var chips = new StackPanel(); box.Children.Add(chips);
        var bulk = new WrapPanel { Margin = new Thickness(0, 2, 0, 6) }; box.Children.Add(bulk);
        var list = new StackPanel(); box.Children.Add(list);
        WrapPanel Chips(IEnumerable<(string Label, bool On, Action Pick)> items)
        {
            var row = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
            foreach (var (label, on, pick) in items)
            {
                var chip = new Button { Content = label, Margin = new Thickness(0, 0, 6, 6) }; chip.SetResourceReference(StyleProperty, "FilterButton");
                if (on) { chip.SetResourceReference(BackgroundProperty, "Pale"); chip.SetResourceReference(ForegroundProperty, "Blue"); chip.SetResourceReference(BorderBrushProperty, "Blue"); }
                chip.Click += (_, _) => { pick(); People(results, box); }; row.Children.Add(chip);
            }
            return row;
        }
        // Typing filters the list only; the box keeps what was typed so Korean input is never broken up.
        void List()
        {
            list.Children.Clear(); chips.Children.Clear();
            var searching = search.Trim().Length > 0;
            if (!searching)
            {
                chips.Children.Add(Chips(grades.Select(g => ($"{g}학년", g == pickGrade, (Action)(() => { pickGrade = g; pickClass = 0; })))));
                chips.Children.Add(Chips(classes.Select(c => { var room = results.Students.Where(s => s.Grade == pickGrade && s.ClassNo == c).ToArray(); return ($"{c}반 {room.Count(s => s.Picks.Length > 0)}/{room.Length}", c == pickClass, (Action)(() => pickClass = c)); })));
            }
            var shown = results.Students.Where(s => searching ? Matches(s.Name, search.Trim()) : s.Grade == pickGrade && s.ClassNo == pickClass).Where(s => !waitingOnly || s.Picks.Length == 0).Take(200).ToArray();
            bulk.Children.Clear(); chosen.IntersectWith(results.Students.Where(s => s.Picks.Length == 0 && s.Linked).Select(s => s.Id));
            if (shown.Length == 0) { var none = AdminUi.Label(searching ? "찾는 학생이 없습니다." : "이 반에는 미신청 학생이 없습니다.", "Faint", 13); none.Margin = new Thickness(0, 8, 0, 0); list.Children.Add(none); return; }
            var ticking = waitingOnly ? shown.Where(s => s.Picks.Length == 0 && s.Linked).ToArray() : [];
            if (ticking.Length > 0) Bulk(ticking);
            foreach (var s in shown)
            {
                var row = Person(results, s);
                if (!ticking.Contains(s)) { list.Children.Add(row); continue; }
                var tick = new CheckBox { IsChecked = chosen.Contains(s.Id), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 6, 0) }; AutomationProperties.SetName(tick, s.Name + " 고르기");
                tick.Click += (_, _) => { if (tick.IsChecked == true) chosen.Add(s.Id); else chosen.Remove(s.Id); bulk.Children.Clear(); Bulk(ticking); };
                var line = new Grid(); line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); line.ColumnDefinitions.Add(new ColumnDefinition());
                line.Children.Add(tick); Grid.SetColumn(row, 1); line.Children.Add(row); list.Children.Add(line);
            }
        }
        // Ticked students go into one activity in one step; only activities with room for all of them can be picked.
        void Bulk(Answer[] ticking)
        {
            var all = new CheckBox { Content = $"보이는 {ticking.Length}명 모두 고르기", IsChecked = ticking.All(s => chosen.Contains(s.Id)), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 14, 0) };
            all.Click += (_, _) => { if (all.IsChecked == true) chosen.UnionWith(ticking.Select(s => s.Id)); else chosen.ExceptWith(ticking.Select(s => s.Id)); List(); };
            var put = new Button { Content = $"고른 {chosen.Count}명 넣기 ▾", IsEnabled = chosen.Count > 0 }; put.SetResourceReference(StyleProperty, "PrimaryButton");
            put.Click += (_, _) =>
            {
                var round = results.Round; var picked = results.Students.Where(s => chosen.Contains(s.Id)).ToArray(); var byGrade = picked.GroupBy(s => s.Grade).ToArray();
                var menu = new ContextMenu { PlacementTarget = put, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
                foreach (var act in round.Activities.Where(a => byGrade.All(g => Seats(a, g.Key) > 0)))
                {
                    var fits = Split(act) ? byGrade.All(g => SeatsLeft(results, act, g.Key) >= g.Count()) : SeatsLeft(results, act, byGrade[0].Key) >= picked.Length;
                    var left = Split(act) && byGrade.Length > 1 ? string.Join(" · ", byGrade.Select(g => $"{g.Key}학년 {SeatsLeft(results, act, g.Key)}")) : SeatsLeft(results, act, byGrade[0].Key).ToString(CultureInfo.InvariantCulture);
                    var item = new MenuItem { Header = fits ? $"{act.Name} · 남은 {left}자리" : $"{act.Name} · 자리 모자람(남은 {left})", IsEnabled = fits };
                    item.Click += async (_, _) => await Run(async () =>
                    {
                        Draw(await api.Send<Results>(HttpMethod.Post, $"api/activities/rounds/{round.Id}/add-many", new { studentIds = picked.Select(s => s.Id).ToArray(), activity = act.Id }), true);
                        chosen.Clear(); Say($"{picked.Length}명을 ‘{act.Name}’에 넣었습니다. 정원에 함께 셉니다.", false);
                    }, "구글에 반영하는 중…");
                    menu.Items.Add(item);
                }
                if (menu.Items.Count == 0) menu.Items.Add(new MenuItem { Header = "고른 학생 모두에게 열린 활동이 없습니다", IsEnabled = false });
                menu.IsOpen = true;
            };
            bulk.Children.Add(all); bulk.Children.Add(put);
        }
        find.TextChanged += (_, _) => { search = find.Text; List(); };
        only.Click += (_, _) => { waitingOnly = only.IsChecked == true; List(); };
        List();
    }
    Border Person(Results results, Answer s)
    {
        var round = results.Round;
        var line = new Grid(); line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) }); line.ColumnDefinitions.Add(new ColumnDefinition()); line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var who = AdminUi.Label($"{s.Grade}-{s.ClassNo}-{s.Number} {s.Name}", "Ink", 13, true); who.VerticalAlignment = VerticalAlignment.Center; who.TextTrimming = TextTrimming.CharacterEllipsis; who.TextWrapping = TextWrapping.NoWrap; who.ToolTip = s.Linked ? null : "아직 링크가 없습니다. ‘링크 다시 보내기’를 누르세요."; line.Children.Add(who);
        var seats = new WrapPanel { VerticalAlignment = VerticalAlignment.Center }; Grid.SetColumn(seats, 1); line.Children.Add(seats);
        if (s.Picks.Length == 0) seats.Children.Add(AdminUi.Label("미신청", "Faint", 13));
        foreach (var pick in s.Picks.OrderBy(p => p.At))
        {
            var name = ActivityName(round, pick.Activity);
            var chip = new Button { Content = name + "  ✕", Margin = new Thickness(0, 2, 6, 2), Padding = new Thickness(10, 3, 10, 3), ToolTip = $"{Short(pick.At)} 신청 · 눌러서 빼기" };
            chip.SetResourceReference(StyleProperty, "FilterButton"); chip.SetResourceReference(BackgroundProperty, "Pale"); chip.SetResourceReference(ForegroundProperty, "Blue"); chip.SetResourceReference(BorderBrushProperty, "Blue");
            AutomationProperties.SetName(chip, $"{s.Name} {name}에서 빼기");
            chip.Click += async (_, _) => await Run(async () =>
            {
                if (Notice.Show(this, $"{s.Grade}학년 {s.ClassNo}반 {s.Number}번 {s.Name} 학생을 ‘{name}’에서 뺄까요?\n\n빈 자리는 바로 다른 학생이 신청할 수 있습니다.", "학생 빼기", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
                Draw(await api.Send<Results>(HttpMethod.Post, $"api/activities/rounds/{round.Id}/drop", new { studentId = s.Id, activity = pick.Activity }), true);
                Say($"{s.Name} 학생을 ‘{name}’에서 뺐습니다.", false);
            }, "구글에 반영하는 중…");
            seats.Children.Add(chip);
        }
        var add = new Button { Content = "넣기 ▾", Padding = new Thickness(10, 3, 10, 3), VerticalAlignment = VerticalAlignment.Center, IsEnabled = s.Linked }; Grid.SetColumn(add, 2); line.Children.Add(add);
        AutomationProperties.SetName(add, s.Name + " 활동에 넣기");
        var menu = new ContextMenu { PlacementTarget = add, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var act in round.Activities.Where(a => Seats(a, s.Grade) > 0 && s.Picks.All(p => p.Activity != a.Id)))
        {
            var left = SeatsLeft(results, act, s.Grade);
            var item = new MenuItem { Header = left > 0 ? $"{act.Name} · 남은 {left}자리" : $"{act.Name} · 자리 없음", IsEnabled = left > 0 };
            item.Click += async (_, _) => await Run(async () =>
            {
                if (s.Picks.Length >= round.Max && Notice.Show(this, $"{s.Name} 학생은 이미 {s.Picks.Length}개를 신청했습니다(한 사람 {round.Max}개까지).\n담당 선생님이 넣는 것이니 개수를 넘겨도 넣을 수 있습니다. 넣을까요?", "학생 넣기", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
                Draw(await api.Send<Results>(HttpMethod.Post, $"api/activities/rounds/{round.Id}/add", new { studentId = s.Id, activity = act.Id }), true);
                Say($"{s.Name} 학생을 ‘{act.Name}’에 넣었습니다. 정원에 함께 셉니다.", false);
            }, "구글에 반영하는 중…");
            menu.Items.Add(item);
        }
        if (menu.Items.Count == 0) menu.Items.Add(new MenuItem { Header = "더 넣을 수 있는 활동이 없습니다", IsEnabled = false });
        add.Click += (_, _) => menu.IsOpen = true;
        var cell = new Border { Child = line, Padding = new Thickness(4, 8, 4, 8), BorderThickness = new Thickness(0, 0, 0, 1) }; cell.SetResourceReference(Border.BorderBrushProperty, "Line"); return cell;
    }
    // A name matches the letters typed anywhere in it, or its initial sounds (ㄱㅅㅇ for 가상일).
    const string Initials = "ㄱㄲㄴㄷㄸㄹㅁㅂㅃㅅㅆㅇㅈㅉㅊㅋㅌㅍㅎ";
    static bool Matches(string name, string typed)
    {
        if (name.Contains(typed, StringComparison.OrdinalIgnoreCase)) return true;
        if (!typed.All(c => Initials.Contains(c))) return false;
        var sounds = new string(name.Select(c => c is >= '가' and <= '힣' ? Initials[(c - '가') / 588] : c).ToArray());
        return sounds.Contains(typed, StringComparison.Ordinal);
    }

    async Task SaveLinks(Detail round)
    {
        var links = await api.Get<StudentLink[]>($"api/activities/rounds/{round.Id}/links");
        Save($"{round.Title} 학생 링크.csv", "학년,반,번호,이름,링크", links.Select(l => new object[] { l.Grade, l.ClassNo, l.Number, l.Name, l.Link }),
            "링크 목록을 저장했습니다. 학생 한 명마다 자기 링크만 받도록 나눠 주세요.");
    }
    Task SaveResults(Results results)
    {
        var round = results.Round;
        Save($"{round.Title} 결과.csv", "학년,반,번호,이름,신청한 활동,신청 시각",
            results.Students.Select(s => new object[] { s.Grade, s.ClassNo, s.Number, s.Name, s.Picks.Length == 0 ? "미신청" : string.Join(", ", s.Picks.OrderBy(p => p.At).Select(p => ActivityName(round, p.Activity))), string.Join(", ", s.Picks.OrderBy(p => p.At).Select(p => Short(p.At))) }), "결과를 저장했습니다.");
        return Task.CompletedTask;
    }
    Task SaveMembers(Results results)
    {
        Save($"{results.Round.Title} 활동별 명단.csv", "활동,순서,학년,반,번호,이름,신청 시각",
            results.Round.Activities.SelectMany(a => In(results, a).Select((s, i) => new object[] { a.Name, i + 1, s.Grade, s.ClassNo, s.Number, s.Name, Short(s.Picks.First(p => p.Activity == a.Id).At) })), "활동별 명단을 저장했습니다.");
        return Task.CompletedTask;
    }
    static string Cell(object value) { var text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""; return text.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + text.Replace("\"", "\"\"") + "\"" : text; }
    void Save(string name, string header, IEnumerable<object[]> rows, string done)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog { FileName = string.Concat(name.Split(Path.GetInvalidFileNameChars())), Filter = "엑셀에서 여는 CSV (*.csv)|*.csv" };
        if (dialog.ShowDialog(this) != true) return;
        // The byte order mark lets Excel read Korean correctly.
        File.WriteAllText(dialog.FileName, header + "\r\n" + string.Join("\r\n", rows.Select(r => string.Join(",", r.Select(Cell)))) + "\r\n", new UTF8Encoding(true));
        Say(done, false);
    }

    // ── Printing: a member list per activity for the teacher who runs it, and a confirmation slip per student ──
    static readonly string PrintFolder = Path.Combine(Path.GetTempPath(), "gyomutalk-print");
    void Prints(Results results, StackPanel box)
    {
        box.Children.Add(AdminUi.Heading("활동별 명단", 15));
        var hint = AdminUi.Label("활동 하나에 A4 한 장입니다. 신청한 순서대로 반·번호·이름과 비고 칸이 있습니다. 누르면 브라우저에 열리니 ‘인쇄하기’를 누르세요(PDF로 저장도 됩니다).", "Muted", 12);
        hint.Margin = new Thickness(0, 4, 0, 10); box.Children.Add(hint);
        var lists = new WrapPanel();
        var all = new Button { Content = "모든 활동", Margin = new Thickness(0, 0, 8, 8) }; all.SetResourceReference(StyleProperty, "PrimaryButton");
        all.Click += async (_, _) => await Run(() => OpenPrint(results, MemberPages(results, results.Round.Activities), "활동별 명단", "모든 활동", results.Round.Activities.Length), "명단을 만드는 중…"); lists.Children.Add(all);
        foreach (var act in results.Round.Activities)
        {
            var one = new Button { Content = $"{act.Name} · {In(results, act).Count()}명", Margin = new Thickness(0, 0, 8, 8) };
            one.Click += async (_, _) => await Run(() => OpenPrint(results, MemberPages(results, [act]), "활동별 명단", act.Name, 1), "명단을 만드는 중…"); lists.Children.Add(one);
        }
        box.Children.Add(lists);
        var slips = AdminUi.Heading("학생 확인서", 15); slips.Margin = new Thickness(0, 14, 0, 0); box.Children.Add(slips);
        var slipHint = AdminUi.Label("신청한 학생 한 명에 A4 한 장입니다. 학생·학부모 서명 칸이 있습니다. 반을 고르세요.", "Muted", 12); slipHint.Margin = new Thickness(0, 4, 0, 10); box.Children.Add(slipHint);
        var rooms = new WrapPanel();
        foreach (var room in results.Students.Where(s => s.Picks.Length > 0).GroupBy(s => (s.Grade, s.ClassNo)).OrderBy(r => r.Key))
        {
            var students = room.OrderBy(s => s.Number).ToArray(); var label = $"{room.Key.Grade}학년 {room.Key.ClassNo}반";
            var open = new Button { Content = $"{label} · {students.Length}명", Margin = new Thickness(0, 0, 8, 8) };
            open.Click += async (_, _) => await Run(() => OpenPrint(results, SlipPages(results, students), "확인서", label, students.Length), "확인서를 만드는 중…"); rooms.Children.Add(open);
        }
        if (rooms.Children.Count == 0) rooms.Children.Add(AdminUi.Label("신청한 학생이 생기면 반별 버튼이 나옵니다.", "Faint", 13));
        box.Children.Add(rooms);
        var note = AdminUi.Label("인쇄용 파일은 이 PC의 임시 폴더에만 잠깐 만들어지고, 다음 인쇄나 이 창을 닫을 때 지워집니다.", "Faint", 12); note.Margin = new Thickness(0, 6, 0, 0); box.Children.Add(note);
    }
    static string H(string text) => System.Net.WebUtility.HtmlEncode(text);
    static string MemberPages(Results results, IEnumerable<Activity> acts) => string.Concat(acts.Select(act =>
    {
        var people = In(results, act).ToArray();
        var rows = string.Concat(people.Select((s, i) => $"<tr><td>{i + 1}</td><td>{s.Grade}</td><td>{s.ClassNo}</td><td>{s.Number}</td><td class=\"name\">{H(s.Name)}</td><td></td></tr>"));
        if (people.Length == 0) rows = "<tr><td colspan=\"6\" class=\"empty\">신청한 학생이 없습니다.</td></tr>";
        return $@"<section class=""page""><h1 class=""list"">{H(act.Name)}</h1><p class=""round"">{H(results.Round.Title)} · {H(Filled(results, act))}{(act.Note is { Length: > 0 } n ? " · " + H(n) : "")}</p>
<table class=""members""><tr><th>순서</th><th>학년</th><th>반</th><th>번호</th><th>이름</th><th>비고</th></tr>{rows}</table></section>";
    }));
    static string SlipPages(Results results, Answer[] students) => string.Concat(students.Select(s =>
    {
        var round = results.Round;
        var rows = string.Concat(s.Picks.OrderBy(p => p.At).Select(p => { var a = round.Activities.FirstOrDefault(x => x.Id == p.Activity); return $"<tr><th>{H(a?.Name ?? "(폐강한 활동)")}</th><td>{H(a?.Note ?? "")}</td><td class=\"term\">{Local(p.At):M/d HH:mm}</td></tr>"; }));
        return $@"<section class=""page""><h1>특별활동 신청 확인서</h1><p class=""round"">{H(round.Title)}</p>
<table class=""who""><tr><th>학년</th><td>{s.Grade}</td><th>반</th><td>{s.ClassNo}</td><th>번호</th><td>{s.Number}</td><th>이름</th><td class=""name"">{H(s.Name)}</td></tr></table>
<table class=""picks""><tr><th>활동</th><th>설명</th><th class=""term"">신청 시각</th></tr>{rows}</table>
<p class=""vow"">위와 같이 특별활동을 신청하였음을 확인합니다.</p>
<p class=""date"">&emsp;&emsp;&emsp;&emsp;년&emsp;&emsp;&emsp;월&emsp;&emsp;&emsp;일</p>
<div class=""sign""><span>학생 :</span><b>{H(s.Name)}</b><span>(인)</span><span>학부모(보호자) :</span><b></b><span>(인)</span></div>
<p class=""to"">{{SCHOOL}}장 귀하</p></section>";
    }));
    async Task OpenPrint(Results results, string pages, string kind, string label, int count)
    {
        var school = "학교";
        try { school = (await api.Get<System.Text.Json.JsonElement>("server-info")).GetProperty("schoolName").GetString() is { Length: > 0 } name ? name : school; } catch (Exception e) when (e is InvalidOperationException or HttpRequestException or TaskCanceledException or KeyNotFoundException) { }
        var html = $@"<!doctype html><html lang=""ko""><head><meta charset=""utf-8""><title>{H(results.Round.Title)} {H(kind)} {H(label)}</title><style>
@page{{size:A4;margin:15mm}}
body{{margin:0;background:#E9EDF3;color:#111;font-family:""Malgun Gothic"",""Apple SD Gothic Neo"",sans-serif}}
.bar{{position:sticky;top:0;z-index:1;display:flex;gap:14px;align-items:center;background:#fff;border-bottom:1px solid #DDE3EA;padding:10px 18px;font-size:14px;color:#5B6B80}}
.bar b{{color:#17233A}}.bar button{{font:inherit;font-weight:700;background:#2463EB;color:#fff;border:0;border-radius:8px;padding:8px 18px;cursor:pointer}}
.page{{box-sizing:border-box;width:210mm;min-height:297mm;margin:16px auto;padding:18mm 17mm;background:#fff;box-shadow:0 1px 4px rgba(0,0,0,.12);display:flex;flex-direction:column;page-break-after:always;break-after:page}}
h1{{margin:0;text-align:center;font-size:24pt;letter-spacing:.3em}}h1.list{{letter-spacing:0}}.round{{margin:3mm 0 9mm;text-align:center;font-size:12pt;color:#333}}
table{{width:100%;border-collapse:collapse;font-size:11.5pt}}th,td{{border:1px solid #444;padding:3mm}}th{{background:#F1F3F6;font-weight:600;white-space:nowrap}}
.who td,.who th{{text-align:center}}.who .name{{font-weight:700;min-width:28mm}}.picks{{margin-top:6mm}}.picks th{{width:30%}}.picks .term{{width:20%;text-align:center}}
.members td{{text-align:center;padding:2.2mm}}.members td.name{{font-weight:600}}.members td:last-child{{width:32%}}.members .empty{{color:#666;padding:8mm}}
.vow{{margin:14mm 0 7mm;text-align:center;font-size:12.5pt}}.date{{margin:0 0 11mm;text-align:center;font-size:12.5pt}}
.sign{{display:grid;grid-template-columns:auto 42mm auto;column-gap:4mm;row-gap:9mm;align-items:end;margin:4mm 0 0 auto;font-size:12.5pt}}.sign span:nth-child(3n+1){{text-align:right}}.sign b{{font-weight:600;text-align:center}}.sign span:nth-child(3n){{color:#555}}.to{{margin:auto 0 0;padding-top:10mm;text-align:center;font-size:16pt;font-weight:700}}
@media print{{body{{background:#fff}}.bar{{display:none}}.page{{margin:0;width:auto;min-height:266mm;padding:0;box-shadow:none}}}}
</style></head><body><div class=""bar""><button onclick=""print()"">인쇄하기</button><span><b>{H(label)} · {count}장</b> · PDF로 저장하려면 인쇄 창에서 ‘PDF로 저장’을 고르세요.</span></div>
{pages.Replace("{SCHOOL}", H(school))}</body></html>";
        // Only the latest printout is kept, and only until this window closes, since it holds students' names.
        Directory.CreateDirectory(PrintFolder); foreach (var old in Directory.GetFiles(PrintFolder, "*.html")) { try { File.Delete(old); } catch (IOException) { } }
        var file = Path.Combine(PrintFolder, $"{kind} {Guid.NewGuid():N}.html"); File.WriteAllText(file, html, new UTF8Encoding(false));
        // The screen tour keeps the page with its pictures instead of opening a browser on the test machine.
        if (Environment.GetEnvironmentVariable("YY_SCREEN_TOUR") is { Length: > 0 } tour) { File.Copy(file, Path.Combine(tour, $"{kind} {label}.html"), true); Say($"{label} {kind} {count}장을 만들었습니다.", false); return; }
        try { Process.Start(new ProcessStartInfo(file) { UseShellExecute = true }); } catch (System.ComponentModel.Win32Exception) { throw new InvalidOperationException("브라우저를 열지 못했습니다. 기본 브라우저가 정해져 있는지 확인하세요."); }
        Say($"{label} {kind} {count}장을 브라우저에 열었습니다. ‘인쇄하기’를 누르세요.", false);
    }

    // ── New or changed round ──
    // A minute in Korea time: a date, an hour and a minute in steps of five.
    sealed class Moment : StackPanel
    {
        readonly DatePicker date = new() { Width = 130 };
        readonly ComboBox hour = new() { Width = 72, Margin = new Thickness(6, 0, 0, 0), ItemsSource = Enumerable.Range(0, 24).Select(h => $"{h:00}시").ToArray() };
        readonly ComboBox minute = new() { Width = 72, Margin = new Thickness(4, 0, 0, 0), ItemsSource = Enumerable.Range(0, 12).Select(m => $"{m * 5:00}분").ToArray() };
        public Moment(string name, DateTime value)
        {
            Orientation = Orientation.Horizontal; Children.Add(date); Children.Add(hour); Children.Add(minute);
            AutomationProperties.SetName(date, name + " 날짜"); AutomationProperties.SetName(hour, name + " 시"); AutomationProperties.SetName(minute, name + " 분");
            Value = value;
        }
        public DateTime Value
        {
            get => (date.SelectedDate ?? DateTime.Today).Date.AddHours(Math.Max(0, hour.SelectedIndex)).AddMinutes(Math.Max(0, minute.SelectedIndex) * 5);
            set { date.SelectedDate = value.Date; hour.SelectedIndex = value.Hour; minute.SelectedIndex = value.Minute / 5; }
        }
        public bool Chosen => date.SelectedDate is not null;
        public string Text => Value.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    }
    async Task Editor(Detail? round)
    {
        var setup = await api.Get<Setup>("api/activities/setup");
        Header();
        body.Children.Add(AdminUi.Heading(round is null ? "새 신청 만들기" : "신청 수정", 20));
        var form = new StackPanel { MaxWidth = 720, HorizontalAlignment = HorizontalAlignment.Left, Width = 720 };
        body.Children.Add(form);
        TextBlock Caption(string text) { var c = AdminUi.Label(text, "Muted", 13); c.Margin = new Thickness(0, 16, 0, 6); return c; }
        form.Children.Add(Caption("신청 이름"));
        var title = new TextBox { Text = round?.Title ?? $"{DateTime.Today.Year + (DateTime.Today.Month >= 11 ? 1 : 0)}학년도 동아리 신청", MaxLength = 80 }; AutomationProperties.SetName(title, "신청 이름"); form.Children.Add(title);

        form.Children.Add(Caption("신청하는 학년"));
        var gradeLine = new WrapPanel(); form.Children.Add(gradeLine);
        var chosen = round?.Grades ?? setup.Grades.Select(g => g.Grade).DefaultIfEmpty(1).ToArray();
        var gradeBoxes = new[] { 1, 2, 3 }.Select(g => new CheckBox { Content = $"{g}학년 ({setup.Grades.FirstOrDefault(c => c.Grade == g)?.Count ?? 0}명)", IsChecked = chosen.Contains(g), Margin = new Thickness(0, 0, 18, 0), Tag = g }).ToArray();
        foreach (var box in gradeBoxes) gradeLine.Children.Add(box);
        int[] Picked() => gradeBoxes.Where(b => b.IsChecked == true).Select(b => (int)b.Tag).ToArray();

        // One opening minute for the whole round unless the school lets grades start apart (3학년 first, say).
        var tomorrow = DateTime.Today.AddDays(1);
        DateTime At(long ms) => Local(ms).DateTime;
        var apart = new CheckBox { Content = "학년마다 시작 시각 다르게", IsChecked = round is not null && round.Opens.Values.Distinct().Count() > 1, Margin = new Thickness(0, 16, 0, 0) };
        form.Children.Add(apart);
        var opens = new StackPanel(); form.Children.Add(opens);
        var openAt = new Dictionary<int, Moment>();
        Moment StartAt(int key) => openAt.TryGetValue(key, out var m) ? m : openAt[key] = new Moment(key == 0 ? "시작" : $"{key}학년 시작",
            round?.Opens.GetValueOrDefault(key == 0 ? round.Opens.Keys.Min()! : key.ToString(CultureInfo.InvariantCulture)) is { } ms and > 0 ? At(ms) : openAt.GetValueOrDefault(0)?.Value ?? tomorrow.AddHours(9));
        void Openings()
        {
            opens.Children.Clear();
            foreach (var key in apart.IsChecked == true ? Picked() : [0])
            {
                var line = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
                var label = AdminUi.Label(key == 0 ? "시작" : $"{key}학년 시작", "Ink", 13); label.Width = 90; label.VerticalAlignment = VerticalAlignment.Center; line.Children.Add(label);
                var moment = StartAt(key); (moment.Parent as Panel)?.Children.Remove(moment); line.Children.Add(moment); opens.Children.Add(line);
            }
        }
        apart.Click += (_, _) => Openings();
        var closeLine = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        var closeLabel = AdminUi.Label("마감", "Ink", 13); closeLabel.Width = 90; closeLabel.VerticalAlignment = VerticalAlignment.Center; closeLine.Children.Add(closeLabel);
        var closes = new Moment("마감", round is null ? tomorrow.AddDays(2).AddHours(17) : At(round.Closes)); closeLine.Children.Add(closes);
        var max = new ComboBox { ItemsSource = Enumerable.Range(1, 10).Select(n => $"한 사람 {n}개까지").ToArray(), SelectedIndex = (round?.Max ?? 1) - 1, Width = 140, Margin = new Thickness(24, 0, 0, 0), ToolTip = "학생 한 명이 신청할 수 있는 활동 수" };
        AutomationProperties.SetName(max, "한 사람이 신청할 수 있는 개수"); closeLine.Children.Add(max); form.Children.Add(closeLine);

        form.Children.Add(Caption("활동 · 정원"));
        var split = new CheckBox { Content = "정원을 학년마다 나누기", IsChecked = round?.Activities.Any(Split) == true, Margin = new Thickness(0, 0, 0, 8), ToolTip = "켜면 활동마다 학년별 정원을 따로 적습니다. 그 학년이 신청하지 않는 활동은 0으로 둡니다." };
        form.Children.Add(split);
        var head = new Grid { Margin = new Thickness(0, 0, 0, 4) }; form.Children.Add(head);
        var rows = new StackPanel(); form.Children.Add(rows);
        // Each line keeps the activity's id so its seats stay with it when names or order change.
        Grid Line(Activity? a)
        {
            var line = new Grid { Margin = new Thickness(0, 0, 0, 6), Tag = a?.Id };
            var name = new TextBox { Text = a?.Name ?? "", MaxLength = 40 }; AutomationProperties.SetName(name, "활동 이름"); line.Children.Add(name);
            var note = new TextBox { Text = a?.Note ?? "", MaxLength = 60, ToolTip = "장소·담당 선생님 등 학생이 보는 한 줄 설명(비워도 됩니다)" }; AutomationProperties.SetName(note, "설명"); line.Children.Add(note);
            foreach (var g in new[] { 0, 1, 2, 3 })
            {
                var seats = new TextBox { Text = a is null ? "" : Split(a) == (g != 0) ? a.Seats.GetValueOrDefault(g.ToString(CultureInfo.InvariantCulture)).ToString(CultureInfo.InvariantCulture) : "", Tag = g, TextAlignment = TextAlignment.Right };
                AutomationProperties.SetName(seats, g == 0 ? "정원" : $"{g}학년 정원"); line.Children.Add(seats);
            }
            var drop = new Button { Content = "빼기", Padding = new Thickness(10, 3, 10, 3) }; AutomationProperties.SetName(drop, "활동 빼기"); line.Children.Add(drop);
            drop.Click += (_, _) => rows.Children.Remove(line);
            Arrange(line); return line;
        }
        // The seat boxes shown follow the grades of the round and whether seats are split.
        void Arrange(Grid line)
        {
            var grades = split.IsChecked == true ? Picked() : [];
            line.ColumnDefinitions.Clear();
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) }); line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });
            var column = 3;
            foreach (var child in line.Children.OfType<FrameworkElement>())
            {
                if (child is TextBox { Tag: int g })
                {
                    var on = grades.Length == 0 ? g == 0 : grades.Contains(g);
                    child.Visibility = on ? Visibility.Visible : Visibility.Collapsed; if (!on) continue;
                    line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) }); line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });
                    column += 2; Grid.SetColumn(child, column - 1);
                }
                else if (child is TextBox note && line.Children.IndexOf(note) == 1) Grid.SetColumn(note, 2);
            }
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) }); line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(line.Children.OfType<Button>().First(), column + 1);
        }
        void Columns()
        {
            foreach (var line in rows.Children.OfType<Grid>()) Arrange(line);
            head.Children.Clear(); head.ColumnDefinitions.Clear();
            var sample = Line(null);
            foreach (var c in sample.ColumnDefinitions) head.ColumnDefinitions.Add(new ColumnDefinition { Width = c.Width });
            var grades = split.IsChecked == true ? Picked() : [];
            var words = new List<(string, int)> { ("활동 이름", 0), ("설명 (학생에게 보임)", 2) };
            var col = 3; foreach (var g in grades.Length == 0 ? [0] : grades) { col += 2; words.Add((g == 0 ? "정원" : $"{g}학년", col - 1)); }
            foreach (var (text, at) in words) { var c = AdminUi.Label(text, "Faint", 12); Grid.SetColumn(c, at); head.Children.Add(c); }
        }
        split.Click += (_, _) => Columns();
        foreach (var box in gradeBoxes) box.Click += (_, _) => { Openings(); Columns(); };
        foreach (var a in round?.Activities ?? []) rows.Children.Add(Line(a));
        if (rows.Children.Count == 0) { rows.Children.Add(Line(null)); rows.Children.Add(Line(null)); }
        Columns();
        var more = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        var add = new Button { Content = "+ 활동 추가", Margin = new Thickness(0, 0, 8, 0) }; add.Click += (_, _) => { var line = Line(null); rows.Children.Add(line); ((TextBox)line.Children[0]).Focus(); }; more.Children.Add(add);
        var pasteOpen = new Button { Content = "엑셀에서 붙여넣기" }; more.Children.Add(pasteOpen); form.Children.Add(more);
        var paste = new TextBox { AcceptsReturn = true, AcceptsTab = true, MinHeight = 80, MaxHeight = 200, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 8, 0, 4) };
        AutomationProperties.SetName(paste, "붙여넣을 활동 목록");
        var pasteHint = AdminUi.Label("엑셀에서 ‘활동 이름 · 정원 · 설명’ 순서의 칸을 복사해 붙여넣으세요. 학년마다 나눌 때는 ‘활동 이름 · 학년별 정원… · 설명’ 순서입니다.", "Faint", 12); pasteHint.Visibility = Visibility.Collapsed;
        var pasteRead = new Button { Content = "붙여넣은 목록 넣기", HorizontalAlignment = HorizontalAlignment.Left, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 4, 0, 0) }; pasteRead.SetResourceReference(StyleProperty, "PrimaryButton");
        form.Children.Add(pasteHint); form.Children.Add(paste); form.Children.Add(pasteRead);
        pasteOpen.Click += (_, _) => { paste.Visibility = pasteHint.Visibility = pasteRead.Visibility = Visibility.Visible; paste.Focus(); };
        pasteRead.Click += (_, _) =>
        {
            var grades = split.IsChecked == true ? Picked() : [0]; var added = 0;
            // Blank lines from the end of the copy, and lines whose seat cells are not numbers (a header row), are left out.
            foreach (var cells in paste.Text.Split('\n').Select(l => l.TrimEnd('\r').Split('\t').Select(c => c.Trim()).ToArray()).Where(c => c[0].Length > 0))
            {
                var numbers = cells.Skip(1).Take(grades.Length).Select(c => int.TryParse(c.Replace("명", ""), out var n) ? n : -1).ToArray();
                if (numbers.Length < grades.Length || numbers.Any(n => n < 0)) continue;
                var seats = grades.Select((g, i) => (g, n: numbers[i])).ToDictionary(x => x.g.ToString(CultureInfo.InvariantCulture), x => x.n);
                // An empty first line from "+ 활동 추가" is filled before new lines are made.
                var blank = rows.Children.OfType<Grid>().FirstOrDefault(l => ((TextBox)l.Children[0]).Text.Length == 0 && l.Tag is null);
                if (blank is not null) rows.Children.Remove(blank);
                rows.Children.Add(Line(new Activity(null, cells[0], cells.Length > grades.Length + 1 ? cells[grades.Length + 1] : null, seats))); added++;
            }
            Say(added > 0 ? $"활동 {added}개를 넣었습니다. 확인한 뒤 ‘저장’을 누르세요." : "읽을 수 있는 줄이 없습니다. 활동 이름 다음 칸에 정원 숫자가 있어야 합니다.", added == 0);
            if (added > 0) { paste.Text = ""; paste.Visibility = pasteHint.Visibility = pasteRead.Visibility = Visibility.Collapsed; }
        };
        if (round?.PublishedAt is not null) { var note = AdminUi.Label("저장하면 바뀐 내용이 학생 화면에 바로 반영됩니다. 이미 신청한 학생이 있는 활동은 뺄 수 없고(‘폐강’을 쓰세요), 정원을 신청한 학생 수보다 줄일 수 없습니다.", "Muted", 12); note.Margin = new Thickness(0, 14, 0, 0); form.Children.Add(note); }
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        var save = new Button { Content = "저장" }; save.SetResourceReference(StyleProperty, "PrimaryButton");
        var cancel = new Button { Content = "취소", Margin = new Thickness(8, 0, 0, 0) };
        actions.Children.Add(save); actions.Children.Add(cancel); footer.Child = actions; footer.Visibility = Visibility.Visible;
        Openings();
        cancel.Click += async (_, _) => await Run(() => round is null ? Rounds() : ShowRound(round.Id, false));
        save.Click += async (_, _) => await Run(async () =>
        {
            var grades = Picked();
            if (grades.Length == 0) throw new InvalidOperationException("신청하는 학년을 고르세요.");
            var activities = rows.Children.OfType<Grid>().Where(l => ((TextBox)l.Children[0]).Text.Trim().Length > 0 || l.Tag is not null).Select(l =>
            {
                var name = ((TextBox)l.Children[0]).Text.Trim(); var note = ((TextBox)l.Children[1]).Text.Trim();
                int Number(int g) { var text = l.Children.OfType<TextBox>().First(t => t.Tag is int x && x == g).Text.Trim(); return text.Length == 0 ? 0 : int.TryParse(text, out var n) ? n : throw new InvalidOperationException($"{name}: 정원은 숫자로 적으세요."); }
                var seats = split.IsChecked == true ? grades.ToDictionary(g => g.ToString(CultureInfo.InvariantCulture), Number) : new Dictionary<string, int> { ["0"] = Number(0) };
                return new { id = l.Tag as string, name, note, seats };
            }).ToArray();
            var request = new { title = title.Text, grades, opens = grades.ToDictionary(g => g.ToString(CultureInfo.InvariantCulture), g => StartAt(apart.IsChecked == true ? g : 0).Text), closes = closes.Text, max = max.SelectedIndex + 1, activities };
            var saved = await api.Send<System.Text.Json.JsonElement>(HttpMethod.Post, round is null ? "api/activities/rounds" : $"api/activities/rounds/{round.Id}", request);
            await ShowRound(saved.GetProperty("id").GetString()!, false); Say(round?.PublishedAt is null ? "저장했습니다. ‘학생 링크 만들기’를 누르면 학생 링크가 만들어집니다." : "저장하고 학생 화면에 반영했습니다.", false);
        }, round?.PublishedAt is null ? null : "학생 화면에 반영하는 중…");
    }

    // ── Roster ──
    async Task Roster()
    {
        var students = await api.Get<Student[]>("api/activities/students");
        Header("나이스 명단 올리기", Upload);
        var intro = AdminUi.Label("나이스에서 받은 학생 명단(.xlsx, .csv)을 올리거나, 엑셀에서 머리글(학년·반·번호·성명)까지 복사해 붙여넣으세요. 올린 학년의 명단만 바뀝니다.", "Muted", 13); intro.Margin = new Thickness(0, 0, 0, 12); body.Children.Add(intro);
        var paste = new TextBox { AcceptsReturn = true, AcceptsTab = true, MinHeight = 90, MaxHeight = 200, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 8) };
        AutomationProperties.SetName(paste, "붙여넣을 명단");
        var read = new Button { Content = "붙여넣은 명단 읽기", Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 12) }; read.SetResourceReference(StyleProperty, "PrimaryButton");
        var open = new Button { Content = "붙여넣기로 넣기", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 12) };
        open.Click += (_, _) => { paste.Visibility = read.Visibility = Visibility.Visible; open.Visibility = Visibility.Collapsed; paste.Focus(); };
        read.Click += async (_, _) => await Run(async () => await Confirm(await api.Send<Read>(HttpMethod.Post, "api/activities/students/read", new { text = paste.Text })), "명단을 읽는 중…");
        body.Children.Add(open); body.Children.Add(paste); body.Children.Add(read);
        if (students.Length == 0) { body.Children.Add(AdminUi.EmptyCard("학생 명단이 비어 있습니다", "나이스 명단을 올리면 학년·반·번호·이름이 들어갑니다.")); AddForm(); return; }
        var grades = students.Select(s => s.Grade).Distinct().Order().ToArray(); if (!grades.Contains(rosterGrade)) rosterGrade = grades[0];
        var classes = students.Where(s => s.Grade == rosterGrade).Select(s => s.ClassNo).Distinct().Order().ToArray(); if (!classes.Contains(rosterClass)) rosterClass = classes[0];
        WrapPanel Chips(IEnumerable<(string Label, bool On, Action Pick)> items)
        {
            var row = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
            foreach (var (label, on, pick) in items)
            {
                var chip = new Button { Content = label, Margin = new Thickness(0, 0, 6, 6) }; chip.SetResourceReference(StyleProperty, "FilterButton");
                if (on) { chip.SetResourceReference(BackgroundProperty, "Pale"); chip.SetResourceReference(ForegroundProperty, "Blue"); chip.SetResourceReference(BorderBrushProperty, "Blue"); }
                chip.Click += async (_, _) => { pick(); await Run(Roster); }; row.Children.Add(chip);
            }
            return row;
        }
        body.Children.Add(Chips(grades.Select(g => ($"{g}학년 {students.Count(s => s.Grade == g)}명", g == rosterGrade, (Action)(() => { rosterGrade = g; rosterClass = 0; })))));
        body.Children.Add(Chips(classes.Select(c => ($"{c}반 {students.Count(s => s.Grade == rosterGrade && s.ClassNo == c)}", c == rosterClass, (Action)(() => rosterClass = c)))));
        var table = new StackPanel();
        foreach (var s in students.Where(s => s.Grade == rosterGrade && s.ClassNo == rosterClass))
        {
            var line = new Grid { Margin = new Thickness(0, 0, 0, 0) }; line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) }); line.ColumnDefinitions.Add(new ColumnDefinition()); line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var place = AdminUi.Label($"{s.Number}번", "Muted", 13); place.VerticalAlignment = VerticalAlignment.Center; line.Children.Add(place);
            var name = AdminUi.Label(s.Name, "Ink", 13, true); name.VerticalAlignment = VerticalAlignment.Center; Grid.SetColumn(name, 1); line.Children.Add(name);
            var actions = new StackPanel { Orientation = Orientation.Horizontal }; Grid.SetColumn(actions, 2); line.Children.Add(actions);
            var edit = new Button { Content = "고치기", Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(0, 0, 6, 0) }; AutomationProperties.SetName(edit, s.Name + " 정보 고치기"); actions.Children.Add(edit);
            var drop = new Button { Content = "빼기", Padding = new Thickness(10, 3, 10, 3) }; AutomationProperties.SetName(drop, s.Name + " 명단에서 빼기"); actions.Children.Add(drop);
            drop.Click += async (_, _) => await Run(async () =>
            {
                if (Notice.Show(this, $"{s.Grade}학년 {s.ClassNo}반 {s.Number}번 {s.Name} 학생을 명단에서 뺄까요?\n\n받은 링크가 더 이상 열리지 않고, 받은 자리도 비워집니다.", "학생 빼기", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
                await api.Send<System.Text.Json.JsonElement>(HttpMethod.Post, $"api/activities/students/{s.Id}/delete"); await Roster(); Say(s.Name + " 학생을 뺐습니다. 이미 보낸 신청에서도 이 학생 링크를 지우고 자리를 비웠습니다.", false);
            });
            var cell = new Border { Child = line, Padding = new Thickness(16, 8, 12, 8), BorderThickness = new Thickness(0, 0, 0, 1) }; cell.SetResourceReference(Border.BorderBrushProperty, "Line"); table.Children.Add(cell);
            edit.Click += (_, _) => cell.Child = Editor(s, () => cell.Child = line);
        }
        var tableCard = AdminUi.Card(table, 0); tableCard.Margin = new Thickness(0, 4, 0, 12); body.Children.Add(tableCard);
        AddForm();
    }
    // One student's grade, class, number and name. Only a new grade reaches Google: it empties the seats the student took.
    UIElement Editor(Student s, Action cancel)
    {
        var line = new WrapPanel();
        TextBox Box(string label, double width, string text) { var box = new TextBox { Width = width, Text = text, Margin = new Thickness(0, 0, 8, 6), ToolTip = label }; AutomationProperties.SetName(box, label); return box; }
        var grade = Box("학년", 52, s.Grade.ToString(CultureInfo.InvariantCulture)); var room = Box("반", 52, s.ClassNo.ToString(CultureInfo.InvariantCulture)); var number = Box("번호", 52, s.Number.ToString(CultureInfo.InvariantCulture)); var name = Box("이름", 140, s.Name);
        foreach (var (box, unit) in new[] { (grade, "학년"), (room, "반"), (number, "번"), (name, "") }) { line.Children.Add(box); if (unit.Length > 0) { var u = AdminUi.Label(unit, "Muted", 13); u.Margin = new Thickness(-4, 6, 10, 0); line.Children.Add(u); } }
        var save = new Button { Content = "저장", Margin = new Thickness(0, 0, 6, 6) }; save.SetResourceReference(StyleProperty, "PrimaryButton");
        var back = new Button { Content = "취소", Margin = new Thickness(0, 0, 0, 6) }; back.Click += (_, _) => cancel();
        save.Click += async (_, _) => await Run(async () =>
        {
            int Number(TextBox box) => int.TryParse(box.Text.Trim(), out var n) ? n : 0;
            var to = Number(grade);
            if (to != s.Grade && to is >= 1 and <= 3 && Notice.Show(this, $"{s.Name} 학생을 {s.Grade}학년에서 {to}학년으로 옮길까요?\n\n이미 받은 특별활동 자리는 모두 비워집니다. 새 학년 신청에 들어가면 ‘신청 · 결과’의 ‘링크 목록 저장’으로 새 링크를 받아 전해 주세요.", "학년 바꾸기", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
            var answer = await api.Send<System.Text.Json.JsonElement>(HttpMethod.Post, $"api/activities/students/{s.Id}", new { grade = to, classNo = Number(room), number = Number(number), name = name.Text });
            rosterGrade = to; rosterClass = Number(room); await Roster();
            Say(answer.GetProperty("gradeChanged").GetBoolean()
                ? $"{name.Text.Trim()} 학생을 {to}학년으로 옮기고 받은 자리를 비웠습니다. 새 링크는 ‘링크 목록 저장’으로 받아 전해 주세요."
                : $"{name.Text.Trim()} 학생 정보를 고쳤습니다. 구글에는 이름·반·번호를 보내지 않아 따로 할 일이 없고, 이미 보낸 링크도 그대로 열립니다.", false);
        }, "고치는 중…");
        line.Children.Add(save); line.Children.Add(back);
        return line;
    }
    void AddForm()
    {
        var line = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        TextBox Box(string label, double width, string text = "") { var box = new TextBox { Width = width, Text = text, Margin = new Thickness(0, 0, 8, 8), ToolTip = label }; AutomationProperties.SetName(box, label); return box; }
        line.Children.Add(AdminUi.Label("한 명 더하기", "Muted", 13, true)); ((TextBlock)line.Children[0]).Margin = new Thickness(0, 6, 12, 0);
        var grade = Box("학년", 52, rosterGrade > 0 ? rosterGrade.ToString(CultureInfo.InvariantCulture) : ""); var room = Box("반", 52, rosterClass > 0 ? rosterClass.ToString(CultureInfo.InvariantCulture) : ""); var number = Box("번호", 52); var name = Box("이름", 140);
        foreach (var (box, unit) in new[] { (grade, "학년"), (room, "반"), (number, "번"), (name, "") }) { line.Children.Add(box); if (unit.Length > 0) { var u = AdminUi.Label(unit, "Muted", 13); u.Margin = new Thickness(-4, 6, 10, 0); line.Children.Add(u); } }
        var add = new Button { Content = "더하기", Margin = new Thickness(0, 0, 0, 8) };
        add.Click += async (_, _) => await Run(async () =>
        {
            int Number(TextBox box) => int.TryParse(box.Text.Trim(), out var n) ? n : 0;
            await api.Send<System.Text.Json.JsonElement>(HttpMethod.Post, "api/activities/students", new { grade = Number(grade), classNo = Number(room), number = Number(number), name = name.Text });
            rosterGrade = Number(grade); rosterClass = Number(room); await Roster(); Say(name.Text.Trim() + " 학생을 더했습니다. 이미 링크를 보낸 신청이 있으면 이 학생 링크도 만들었으니 ‘링크 목록 저장’으로 받아 전해 주세요.", false);
        });
        line.Children.Add(add); body.Children.Add(line);
    }
    async Task Upload()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "나이스에서 받은 학생 명단 선택", Filter = "학생 명단 (*.xlsx;*.csv)|*.xlsx;*.csv|옛 엑셀 (*.xls)|*.xls" };
        if (dialog.ShowDialog(this) != true) return;
        Say("명단을 읽는 중…", false);
        using var form = new MultipartFormDataContent();
        await using var stream = File.OpenRead(dialog.FileName);
        form.Add(new StreamContent(stream), "file", Path.GetFileName(dialog.FileName));
        await Confirm(await api.Send<Read>(HttpMethod.Post, "api/activities/students/read", content: form));
    }
    async Task Confirm(Read read)
    {
        var byGrade = read.Students.GroupBy(s => s.Grade).Select(g => $"{g.Key}학년 {g.Count()}명({g.Min(s => s.ClassNo)}~{g.Max(s => s.ClassNo)}반)");
        var grades = read.Students.Select(s => s.Grade).Distinct().Order().ToArray();
        var text = $"읽은 명단: {string.Join(", ", byGrade)}\n읽은 칸: {read.Columns}" + (read.Skipped > 0 ? $"\n학생으로 읽지 않은 줄: {read.Skipped}줄(합계·빈칸 등)" : "") +
                   $"\n첫 학생: {read.Students[0].Grade}학년 {read.Students[0].ClassNo}반 {read.Students[0].Number}번 {read.Students[0].Name}" +
                   $"\n\n{string.Join("·", grades)}학년 명단을 이 내용으로 바꿀까요?\n반·번호·이름이 그대로인 학생은 받은 링크와 자리가 그대로 남고, 여기에 없는 학생은 명단에서 빠집니다.";
        Say("", false);
        if (Notice.Show(this, text, "명단 넣기", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        var done = await api.Send<System.Text.Json.JsonElement>(HttpMethod.Post, "api/activities/students/import", new { grades, students = read.Students });
        rosterGrade = grades[0]; rosterClass = 0; await Roster();
        Say($"명단을 넣었습니다. 새로 들어온 학생 {done.GetProperty("added").GetInt32()}명, 빠진 학생 {done.GetProperty("removed").GetInt32()}명. 이미 보낸 신청에도 바로 반영했습니다.", false);
    }

    // The step-by-step Google guide (with pictures) ships inside the program and opens in the browser beside the script editor.
    static void OpenGuide()
    {
        var dir = Path.Combine(Path.GetTempPath(), "gyomutalk-guide"); Directory.CreateDirectory(dir);
        var assembly = typeof(CourseWindow).Assembly;
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith("Guide/", StringComparison.Ordinal)))
        {
            using var from = assembly.GetManifestResourceStream(name)!; using var to = File.Create(Path.Combine(dir, name["Guide/".Length..])); from.CopyTo(to);
        }
        Process.Start(new ProcessStartInfo(Path.Combine(dir, "course-google.html")) { UseShellExecute = true });
    }

    // ── Google connection: paste the generated script once, deploy it, paste its address back ──
    async Task Connect()
    {
        var setup = await api.Get<Setup>("api/activities/setup");
        Header();
        var state = setup.Connected ? setup.ScriptCurrent ? AdminUi.Badge("연결됨", "Success") : AdminUi.Badge("스크립트 다시 붙여넣기 필요", "Warning") : AdminUi.Badge("아직 연결 안 됨", "Neutral");
        var top = new WrapPanel { Margin = new Thickness(0, 0, 0, 14) }; state.VerticalAlignment = VerticalAlignment.Center; top.Children.Add(state);
        var guide = new Button { Content = "그림으로 보는 자세한 안내", Margin = new Thickness(12, 0, 0, 0) }; guide.SetResourceReference(StyleProperty, "SubtleButton");
        guide.Click += (_, _) => { try { OpenGuide(); Say("브라우저에 안내를 열었습니다. 안내를 보면서 한 단계씩 따라 하세요.", false); } catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { Say("안내를 열지 못했습니다. 다시 눌러 보고, 그래도 안 되면 기본 브라우저가 정해져 있는지 확인하세요.", true); } };
        top.Children.Add(guide); body.Children.Add(top);
        var steps = new StackPanel { MaxWidth = 720, HorizontalAlignment = HorizontalAlignment.Left };
        body.Children.Add(steps);
        StackPanel Step(int number, string title, string detail)
        {
            var grid = new Grid(); grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) }); grid.ColumnDefinitions.Add(new ColumnDefinition());
            var dot = new Border { Width = 26, Height = 26, CornerRadius = new CornerRadius(13), VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Left, Child = new TextBlock { Text = number.ToString(CultureInfo.InvariantCulture), FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
            dot.SetResourceReference(Border.BackgroundProperty, "Pale"); ((TextBlock)dot.Child).SetResourceReference(TextBlock.ForegroundProperty, "Blue"); grid.Children.Add(dot);
            var text = new StackPanel(); Grid.SetColumn(text, 1); text.Children.Add(AdminUi.Heading(title, 15)); var d = AdminUi.Label(detail, "Muted", 13); d.Margin = new Thickness(0, 4, 0, 0); text.Children.Add(d); grid.Children.Add(text);
            var card = AdminUi.Card(grid, 18); card.Margin = new Thickness(0, 0, 0, 10); steps.Children.Add(card); return text;
        }
        Step(1, "신청용 구글 계정으로 로그인", "학교 도메인 계정은 ‘모든 사용자’ 공개가 막혀 있는 경우가 많아, 학교 이름으로 개인 구글 계정을 하나 만들어 쓰는 것을 권합니다. 이 계정의 비밀번호는 담당 선생님끼리 인계하세요.");
        var second = Step(2, "새 스크립트에 코드 붙여넣기", "브라우저에서 script.google.com의 새 프로젝트를 열고, 원래 있던 코드를 모두 지운 뒤 아래 ‘코드 복사’로 복사한 코드를 붙여넣고 저장(Ctrl+S)합니다.");
        var buttons = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        var copy = new Button { Content = "코드 복사", Margin = new Thickness(0, 0, 8, 0) }; copy.SetResourceReference(StyleProperty, "PrimaryButton");
        copy.Click += async (_, _) => await Run(async () =>
        {
            var script = await api.Get<System.Text.Json.JsonElement>("api/activities/script");
            try { Clipboard.SetText(script.GetProperty("code").GetString()!); } catch (System.Runtime.InteropServices.ExternalException) { throw new InvalidOperationException("클립보드를 쓰지 못했습니다. 다시 눌러 주세요."); }
            Say("코드를 복사했습니다. 이 코드에는 학교 서버와 구글을 잇는 열쇠가 들어 있으니 다른 곳에 붙여넣지 마세요.", false);
        });
        var browse = new Button { Content = "브라우저에서 새 스크립트 열기" }; AutomationProperties.SetName(browse, "브라우저에서 새 스크립트 열기");
        browse.Click += (_, _) => { try { Process.Start(new ProcessStartInfo("https://script.google.com/home/projects/create") { UseShellExecute = true }); } catch (System.ComponentModel.Win32Exception) { Say("브라우저를 열지 못했습니다. 주소창에 script.google.com 을 직접 입력하세요.", true); } };
        buttons.Children.Add(copy); buttons.Children.Add(browse); second.Children.Add(buttons);
        Step(3, "웹 앱으로 배포", "오른쪽 위 ‘배포 → 새 배포’에서 톱니바퀴를 눌러 ‘웹 앱’을 고릅니다. ‘다음 사용자 인증 정보로 실행’은 ‘나’, ‘액세스 권한이 있는 사용자’는 ‘모든 사용자’로 바꾸고 배포합니다. 이 코드는 구글 드라이브나 시트를 쓰지 않아 보통 권한을 묻지 않습니다(묻는 창이 나오면 계정을 고르고 허용).");
        var fourth = Step(4, "웹 앱 URL 붙여넣기", "배포가 끝나면 나오는 ‘웹 앱 URL’(…/exec로 끝남)을 복사해 아래에 붙여넣고 ‘연결 확인’을 누릅니다.");
        var line = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        var check = new Button { Content = "연결 확인", Margin = new Thickness(8, 0, 0, 0) }; check.SetResourceReference(StyleProperty, "PrimaryButton"); DockPanel.SetDock(check, Dock.Right); line.Children.Add(check);
        var url = new TextBox { Text = setup.ScriptUrl }; AutomationProperties.SetName(url, "웹 앱 URL"); line.Children.Add(url); fourth.Children.Add(line);
        check.Click += async (_, _) => await Run(async () =>
        {
            var result = await api.Send<System.Text.Json.JsonElement>(HttpMethod.Post, "api/activities/connect", new { url = url.Text });
            await Connect(); Say(result.GetProperty("scriptCurrent").GetBoolean() ? "연결되었습니다. 이제 ‘신청 · 결과’에서 신청을 만들 수 있습니다." : "연결은 되었지만 붙여넣은 코드가 옛 버전입니다. 코드를 다시 복사해 붙여넣고 ‘배포 → 배포 관리 → 새 버전’으로 다시 배포하세요.", !result.GetProperty("scriptCurrent").GetBoolean());
        }, "구글 스크립트에 연결하는 중…");
        if (setup.Connected)
        {
            var key = Step(5, "열쇠 바꾸기 · 필요할 때만", "복사해 둔 코드나 신청용 구글 계정이 다른 사람 손에 들어갔다고 의심되면 열쇠를 바꾸세요. 바꾸면 2번처럼 새 코드를 붙여넣고 ‘배포 → 배포 관리 → 수정 → 새 버전’으로 배포한 뒤 4번 ‘연결 확인’을 누를 때까지 결과 가져오기·넣기·빼기가 멈춥니다. 학생 신청 화면은 그대로 열립니다.");
            var rotate = new Button { Content = "열쇠 바꾸기", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0) }; rotate.SetResourceReference(StyleProperty, "DangerButton");
            rotate.Click += async (_, _) => await Run(async () =>
            {
                if (Notice.Show(this, "구글 연결 열쇠를 바꿀까요?\n\n바꾼 뒤에는 ‘코드 복사’로 새 코드를 구글 스크립트에 붙여넣고 새 버전으로 배포한 다음 ‘연결 확인’을 눌러야 다시 연결됩니다. 그 전까지 학생은 신청할 수 있지만 교무톡에서 결과를 가져오거나 학생을 넣고 뺄 수 없습니다.", "열쇠 바꾸기", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
                await api.Send<System.Text.Json.JsonElement>(HttpMethod.Post, "api/activities/secret");
                await Connect(); Say("열쇠를 바꿨습니다. 2번 ‘코드 복사’로 새 코드를 붙여넣고 새 버전으로 배포한 뒤 4번 ‘연결 확인’을 누르세요.", false);
            });
            key.Children.Add(rotate);
        }
        var after = AdminUi.Label("교무톡이 업데이트되어 코드가 바뀌면 ‘스크립트 다시 붙여넣기 필요’가 표시됩니다. 그때는 2번처럼 코드를 다시 붙여넣고 ‘배포 → 배포 관리 → 수정 → 새 버전’으로 배포하면 주소는 그대로입니다.", "Faint", 12);
        after.Margin = new Thickness(0, 6, 0, 0); steps.Children.Add(after);
    }
}
