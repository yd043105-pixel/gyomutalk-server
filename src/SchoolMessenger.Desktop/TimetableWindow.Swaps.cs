using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using SchoolMessenger.Contracts;

namespace SchoolMessenger.Desktop;

public sealed partial class TimetableWindow
{
    string[] publishingSwaps = [];
    TimetableDay[] printDays = [];
    string printTitle = "";
    static string NewScheduleId() => Guid.NewGuid().ToString("N");
    bool CanManageSchedule => setup.GetProperty("canManage").GetBoolean();
    string? ScheduleUser => api.Session?.User?.Id;

    void AddScheduleActions(bool hasTimetable)
    {
        var tools = new WrapPanel();
        void Add(string label, Func<Task> action, string? style = "SubtleButton")
        {
            var button = new Button { Content = label, Margin = new Thickness(0, 0, 8, 4) };
            if (style is not null) button.SetResourceReference(StyleProperty, style);
            button.Click += async (_, _) => await Run(action);
            tools.Children.Add(button);
        }
        Add("수업 교체 신청", SwapEditor, hasTimetable ? "PrimaryButton" : null);
        Add("교체 신청 현황", SwapQueue, null);
        if (CanManageSchedule) { Add("기초시간표 · 묶음수업", BaseEditor); Add("시간표 생성기", OpenGenerator); }
        if (printDays.Any(day => day.PublishedAt > 0))
            Add("보고 있는 시간표 인쇄", () => { PrintTimetable(); return Task.CompletedTask; });
        scheduleFooter.Child=tools;
        scheduleFooter.Visibility=Visibility.Visible;
    }

    // guide: the timetable manager's pages carry 사용 방법 beside the title.
    void SchedulePage(string title, bool guide = false)
    {
        ResetBody();
        Action("시간표로 돌아가기", Load);
        var heading = AdminUi.Heading(title, 22); heading.VerticalAlignment = VerticalAlignment.Center;
        var top = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        if (guide && CanManageSchedule)
        {
            var how = new Button { Content = "사용 방법", VerticalAlignment = VerticalAlignment.Center }; how.SetResourceReference(StyleProperty, "SubtleButton");
            how.Click += (_, _) => ScheduleGuide().ShowDialog(); DockPanel.SetDock(how, Dock.Right); top.Children.Add(how);
        }
        top.Children.Add(heading); body.Children.Add(top);
        body.Children.Add(feedback);
        pageScroll.ScrollToTop();
    }

    static string StatusLabel(string status) => status switch
    {
        "pending" => "승인 대기",
        "approved" => "승인·게시 완료",
        "rejected" => "반려",
        "cancelled" => "취소",
        _ => "재검토 필요"
    };

    static string SwapLine(TimetableSwapChange change) =>
        $"{change.Position.Date} · {change.Before.ClassName} {change.Position.Period}교시  " +
        $"{change.Before.Subject} ({change.Before.TeacherName}) → {change.After.Subject} ({change.After.TeacherName})";

    static string SwapSummary(TimetableSwap swap) =>
        $"{swap.OwnerName} · {StatusLabel(swap.Status)} · {SwapLine(swap.Changes[0])}" +
        (swap.Changes.Length > 1 ? $" 외 {swap.Changes.Length - 1}칸" : "");

    async Task SwapQueue()
    {
        var rows = await api.Get<TimetableSwap[]>("api/timetable/swaps");
        var byId = rows.ToDictionary(s => s.Id);
        // Seeing the requests here is reading them: the five-minute reminder stops for these.
        var waiting = rows.Where(s => s.Status is "pending" or "review").Select(s => s.Id).ToArray();
        main.MarkSwapsSeen(waiting, waiting);
        SchedulePage("교체 신청 현황", guide: true);
        // Page tools sit on one line under the heading instead of stacking full-width rows.
        var tools = new WrapPanel { Margin = new Thickness(0, 8, 0, 4) };
        body.Children.Add(tools);
        Button Tool(string label, Func<Task> action) { var b = AdminUi.Tone(new Button { Content = label, Margin = new Thickness(0, 0, 8, 8) }, label); if (label.Contains("승인")) b.SetResourceReference(StyleProperty, "PrimaryButton"); b.Click += async (_, _) => await Run(action); tools.Children.Add(b); return b; }
        Tool("새로고침", SwapQueue);
        // How far apart traded lessons may be, for the whole school. A server without the setting shows no choice.
        if (CanManageSchedule && setup.TryGetProperty("swapWeeks", out var range) && range.ValueKind == JsonValueKind.Number)
        {
            (int Weeks, string Label)[] choices = [(0, "같은 주만"), (1, "다음 주까지"), (2, "다다음 주까지 · 기본")];
            var label = AdminUi.Label("교체할 수 있는 범위", "Muted", 12); label.VerticalAlignment = VerticalAlignment.Center; label.Margin = new Thickness(8, 0, 6, 8);
            var weeks = new ComboBox { ItemsSource = choices.Select(c => c.Label).ToArray(), Width = 170, Margin = new Thickness(0, 0, 8, 8), VerticalAlignment = VerticalAlignment.Center,
                SelectedIndex = Array.FindIndex(choices, c => c.Weeks == range.GetInt32()), ToolTip = "선생님들이 수업 교체에서 몇 주 떨어진 수업끼리 바꿀 수 있는지 정합니다." };
            System.Windows.Automation.AutomationProperties.SetName(weeks, "교체할 수 있는 범위");
            weeks.SelectionChanged += async (_, _) => await Run(async () =>
            {
                if (weeks.SelectedIndex < 0) return;
                await api.Send<TimetableSwapRange>(HttpMethod.Put, "api/timetable/swap-range", new TimetableSwapRange(choices[weeks.SelectedIndex].Weeks));
                setup = await api.Get<JsonElement>("api/timetable/setup");
                feedback.Text = $"이제 선생님들이 {choices[weeks.SelectedIndex].Label} 수업을 바꿀 수 있습니다.";
            });
            tools.Children.Add(label); tools.Children.Add(weeks);
        }
        // Weekly times (creative activities) that only the timetable manager trades. A server without them shows no button.
        if (CanManageSchedule && setup.TryGetProperty("fixedTimes", out var fixedTimes) && fixedTimes.ValueKind == JsonValueKind.Array)
            Tool(KeptSubjects is null ? (fixedTimes.GetArrayLength() == 0 ? "교체하지 않는 시간 정하기" : $"교체하지 않는 시간 {fixedTimes.GetArrayLength()}개")
                : $"교체하지 않는 과목 {KeptSubjects.Length}개·시간 {fixedTimes.GetArrayLength()}곳", FixedTimesEditor);
        var selectedRequests = new Dictionary<string, CheckBox>();
        if (CanManageSchedule && rows.Any(s => s.Status == "pending"))
        {
            string[] Picked() => selectedRequests.Where(p => p.Value.IsChecked == true).Select(p => p.Key).ToArray() is { Length: > 0 } ids
                ? ids : throw new InvalidOperationException("승인할 신청을 체크하세요.");
            Tool("선택 신청 승인·게시", async () =>
            {
                var ids = Picked();
                if (Notice.Show(this, $"교체 신청 {ids.Length}건을 승인해 시간표에 반영할까요?\n관련 선생님과 담임 선생님께 알림이 갑니다.", "교체 신청 승인", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
                await api.Send<JsonElement>(HttpMethod.Post, "api/timetable/swaps/approve", new TimetableCommit("", NewScheduleId(), ids));
                await SwapQueue();
                feedback.Text = $"교체 신청 {ids.Length}건을 승인해 시간표에 반영했습니다.";
            });
            Tool("나이스 파일과 대조해 게시", async () => await Choose(Picked()));
        }
        foreach (var swap in rows)
        {
            var panel = new StackPanel();
            var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
            if (CanManageSchedule && swap.Status == "pending")
            {
                var pick = new CheckBox { Content = swap.OwnerName, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
                selectedRequests.Add(swap.Id, pick);
                head.Children.Add(pick);
            }
            else head.Children.Add(AdminUi.Label(swap.OwnerName, "Ink", 14, true));
            var badge = AdminUi.Badge(StatusLabel(swap.Status), swap.Status switch { "approved" => "Success", "rejected" => "Danger", "cancelled" => "", _ => "Warning" });
            badge.Margin = new Thickness(10, 0, 0, 0); head.Children.Add(badge);
            // A trade between weeks moves a lesson of one week into another: worth a look before approving.
            if (swap.Changes.Select(c => TimetableDate(c.Position.Date)).Select(d => d.AddDays(-((int)d.DayOfWeek + 6) % 7)).Distinct().Count() > 1)
            { var across = AdminUi.Badge("다른 주와 교체", ""); across.Margin = new Thickness(6, 0, 0, 0); head.Children.Add(across); }
            panel.Children.Add(head);
            var decisions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
            foreach (var change in swap.Changes) panel.Children.Add(Text(SwapLine(change), 12));
            foreach (var dependency in swap.Dependencies)
            {
                var label = byId.TryGetValue(dependency, out var preceding) ? SwapSummary(preceding) : "선행 신청 " + dependency[..8];
                panel.Children.Add(Text("선행 · " + label, 12));
            }
            if (swap.Reason.Length > 0) panel.Children.Add(Text("사유 · " + swap.Reason, 12));
            // The server says why a waiting request can no longer be approved, and what to do instead.
            if (swap.Hold is { Length: > 0 } hold)
            { var held = Text($"승인할 수 없음 · {hold} 반려하거나 신청을 취소한 뒤 다시 신청하세요.", 12); held.SetResourceReference(TextBlock.ForegroundProperty, "Danger"); panel.Children.Add(held); }
            if (swap.ReviewedAt is { } reviewed)
                panel.Children.Add(Text($"{swap.ReviewerName} · {DateTimeOffset.FromUnixTimeMilliseconds(reviewed).ToOffset(SchoolDay.KoreaOffset):yyyy-MM-dd HH:mm}", 12));
            if (swap.ReviewNote is { Length: > 0 } turnedDown) panel.Children.Add(Text("반려 사유 · " + turnedDown, 12));
            if (swap.Status is "pending" or "review")
            {
                if (swap.Owner == ScheduleUser) Decision("신청 취소", "cancelled");
                if (CanManageSchedule) Decision("반려", "rejected");
            }
            void Decision(string label, string status)
            {
                var button = new Button { Content = label, Margin = new Thickness(0, 0, 8, 0) };
                button.SetResourceReference(StyleProperty, "DangerButton");
                button.Click += async (_, _) => await Run(async () =>
                {
                    string? note = null;
                    if (status == "rejected") { note = AskRejection(swap.OwnerName); if (note is null) return; }
                    else if (Notice.Show(this, $"{label}할까요?", "교체 신청", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
                    await api.Send<TimetableSwap>(HttpMethod.Post, $"api/timetable/swaps/{swap.Id}/decision", new TimetableSwapDecision(status, note));
                    await SwapQueue();
                });
                decisions.Children.Add(button);
            }
            if (decisions.Children.Count > 0) panel.Children.Add(decisions);
            var card = AdminUi.Card(panel, 14);
            card.Margin = new Thickness(0, 6, 0, 6);
            body.Children.Add(card);
        }
        if (rows.Length == 0) body.Children.Add(AdminUi.Empty("아직 교체 신청이 없습니다", "수업 교체를 신청하면 승인 상태가 여기에 표시됩니다."));
    }

    void PrintTimetable()
    {
        var days = printDays.Where(d => printDays.Length == 1 || d.Slots.Any(s => s.Subject.Length > 0) ||
            TimetableDate(d.Date).DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)).ToArray();
        var document = new FlowDocument { FontFamily = new FontFamily("Malgun Gothic"), FontSize = 11,
            PagePadding = new Thickness(24), PageWidth = 1040, ColumnWidth = 1040, Foreground = Brushes.Black };
        document.Blocks.Add(new Paragraph(new Run(printTitle)) { FontSize = 20, FontWeight = FontWeights.Bold });
        document.Blocks.Add(new Paragraph(new Run($"{days[0].Date} ~ {days[^1].Date} · 게시 시간표")));
        var table = new Table { CellSpacing = 0 };
        var rows = new TableRowGroup();
        table.RowGroups.Add(rows);
        TableRow Row(IEnumerable<string> values, bool header)
        {
            var row = new TableRow();
            foreach (var value in values) row.Cells.Add(new TableCell(new Paragraph(new Run(value)) { Margin = new Thickness(0) })
            {
                BorderBrush = Brushes.Gray, BorderThickness = new Thickness(0.5), Padding = new Thickness(5),
                Background = header ? Brushes.WhiteSmoke : Brushes.White
            });
            return row;
        }
        table.Columns.Add(new TableColumn { Width = new GridLength(58) });
        foreach (var _ in days) table.Columns.Add(new TableColumn());
        rows.Rows.Add(Row(new[] { "교시" }.Concat(days.Select(d => TimetableDate(d.Date).ToString("M.d (ddd)", Korean))), true));
        var lastPeriod = days.SelectMany(d => d.Slots).Where(s => s.Subject.Length > 0).Select(s => s.Period).DefaultIfEmpty(7).Max();
        for (var period = 1; period <= lastPeriod; period++)
        {
            var number = period;
            rows.Rows.Add(Row(new[] { $"{number}교시" }.Concat(days.Select(day => string.Join("\n", day.Slots
                .Where(s => s.Period == number && s.Subject.Length > 0)
                .Select(s => $"{s.Subject}\n{s.ClassName} · {s.TeacherName}")))), false));
        }
        document.Blocks.Add(table);
        var preview = new Window { Owner = this, Title = "시간표 인쇄 미리보기", Width = 1040, Height = 720,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Style=(Style)Application.Current.FindResource("SchoolWindow") };
        var layout = new DockPanel();
        var print = new Button { Content = "인쇄…", HorizontalAlignment = HorizontalAlignment.Right }; print.SetResourceReference(StyleProperty, "PrimaryButton");
        var footer = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(24, 12, 24, 12), Child = print }; footer.SetResourceReference(Border.BorderBrushProperty, "Line"); footer.SetResourceReference(Border.BackgroundProperty, "Subtle");
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(footer);
        // The page follows the width of the window, so nothing scrolls sideways.
        layout.Children.Add(new FlowDocumentScrollViewer { Document = document, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        print.Click += (_, _) =>
        {
            try
            {
                var dialog = new PrintDialog();
                if (dialog.ShowDialog() != true) return;
                var paginator = ((IDocumentPaginatorSource)document).DocumentPaginator;
                document.PageWidth = dialog.PrintableAreaWidth;
                document.ColumnWidth = dialog.PrintableAreaWidth;
                paginator.PageSize = new Size(dialog.PrintableAreaWidth, dialog.PrintableAreaHeight);
                dialog.PrintDocument(paginator, printTitle);
            }
            catch (Exception error) { Notice.Show(preview, error.Message, "시간표 인쇄"); }
        };
        preview.Content = layout;
        preview.ShowDialog();
    }

    static DateTime TimetableDate(string date) => DateTime.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    // 반려 asks for a reason in the same step: optional, shown to the requester in their notice and request list.
    string? AskRejection(string who)
    {
        var dialog = RejectionDialog(this, who, out var box);
        return dialog.ShowDialog() == true ? box.Text.Trim() : null;
    }
    internal static Window RejectionDialog(Window owner, string who, out TextBox box)
    {
        var dialog = new Window { Owner = owner, Title = "교체 신청 반려", Width = 440, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var stack = new StackPanel { Margin = new Thickness(24) }; AdminUi.Page(dialog, stack);
        stack.Children.Add(AdminUi.Heading(who + " 선생님의 신청을 반려할까요?", 16));
        var hint = AdminUi.Label("반려 사유 · 선택 · 적으면 신청한 선생님께 알림과 신청 목록으로 보입니다.", "Muted", 12); hint.Margin = new Thickness(0, 14, 0, 6); stack.Children.Add(hint);
        var reason = new TextBox { MaxLength = 300 }; System.Windows.Automation.AutomationProperties.SetName(reason, "반려 사유"); stack.Children.Add(reason); box = reason;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        var cancel = new Button { Content = "취소", IsCancel = true, Margin = new Thickness(0, 0, 8, 0) };
        var reject = new Button { Content = "반려", IsDefault = true }; reject.SetResourceReference(StyleProperty, "DangerButton");
        reject.Click += (_, _) => dialog.DialogResult = true; buttons.Children.Add(cancel); buttons.Children.Add(reject); stack.Children.Add(buttons);
        dialog.Loaded += (_, _) => reason.Focus();
        return dialog;
    }
}
