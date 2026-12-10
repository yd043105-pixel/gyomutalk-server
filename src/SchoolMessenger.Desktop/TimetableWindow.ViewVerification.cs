using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SchoolMessenger.Desktop;

// A class's week looks like 내 수업 (two lines a lesson, the same height), and a lesson changed from the base timetable
// stands out with its bar and says so.
public partial class TimetableWindow
{
    static IEnumerable<DependencyObject> Under(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++) { var child = VisualTreeHelper.GetChild(parent, i); yield return child; foreach (var nested in Under(child)) yield return nested; }
    }
    internal async Task VerifyClassWeek(Action<string> capture)
    {
        Border[] Lessons() { UpdateLayout(); return view is null ? [] : Under(view).OfType<Border>().Where(b => b.Tag is "lesson" or "changed-lesson" && b.IsVisible).ToArray(); }
        async Task Until(Func<bool> done) { for (var i = 0; i < 100 && !done(); i++) await Task.Delay(50); UpdateLayout(); }
        var choices = ((IEnumerable<Choice>)scope.ItemsSource).ToArray();
        await Until(() => Lessons().Length > 0);
        var own = Lessons(); if (own.Length == 0) throw new InvalidOperationException("내 수업 한 주에 수업이 보이지 않음");
        var ownHeight = own.Max(b => b.ActualHeight);
        scope.SelectedItem = choices.First(c => c.Name.EndsWith("1학년 1반", StringComparison.Ordinal));
        await Until(() => Lessons().Any(b => b.Tag is "changed-lesson"));
        var lessons = Lessons();
        if (lessons.Any(b => b.Child is not StackPanel { Children.Count: 2 }))
            throw new InvalidOperationException("학반 한 주 시간표 칸이 두 줄(과목·선생님)이 아님");
        if (lessons.Min(b => b.ActualHeight) < ownHeight - 1)
            throw new InvalidOperationException($"학반 한 주 시간표 칸이 내 수업보다 낮음: {lessons.Min(b => b.ActualHeight):0.#} < {ownHeight:0.#}");
        var changed = lessons.Where(b => b.Tag is "changed-lesson").ToArray();
        if (changed.Length == 0 || changed.Any(b => b.BorderThickness.Left < 3 || b.ToolTip is not string tip || !tip.StartsWith("변경 전: ", StringComparison.Ordinal)
            || ((StackPanel)b.Child).Children[1] is not TextBlock { Text: var note } || !note.EndsWith("변경", StringComparison.Ordinal)))
            throw new InvalidOperationException("기초시간표에서 바뀐 수업이 표시되지 않음");
        capture("timetable-class-week");
        scope.SelectedItem = choices[0];
        await Until(() => Lessons().Length > 0 && Lessons().All(b => b.Tag is "lesson"));
    }

    // A NEIS file taken before an approved swap was entered there: the check page says which swaps go back and that days
    // already gone stay as they were. The NEIS help opens by itself from the button beside 시간표 올리기.
    internal async Task VerifyNeisNotes(Action<string> capture, Action<Window, string> captureWindow)
    {
        var value = JsonSerializer.SerializeToElement(new
        {
            candidateId = "verify", changedCount = 1, pastDays = 9,
            changes = new[] { new { date = "2030-03-05", className = "1학년 1반", period = 3, beforeSubject = "국어", beforeTeacher = "가상교사 01", subject = "춘당제", teacher = "" } },
            undone = new[] { new { date = "2030-03-04", className = "1학년 1반", period = 2, subject = "음악", teacher = "가상교사 02", fileSubject = "수학", fileTeacher = "가상교사 03" } }
        });
        ShowPreview(value); UpdateLayout();
        var texts = Under(body).OfType<TextBlock>().Select(t => t.Text).ToArray();
        if (!Under(body).OfType<Border>().Any(b => b.Tag is "undone-swaps") || !texts.Any(t => t.StartsWith("교무톡에서 승인한 교체 1건")) || !texts.Any(t => t.Contains("음악(가상교사 02) → 수학(가상교사 03)")))
            throw new InvalidOperationException("나이스 파일이 되돌리는 승인 교체가 게시 전 확인에 보이지 않습니다.");
        if (!texts.Any(t => t.StartsWith("파일의 지난 날짜 9일")) || !texts.Any(t => t == "국어(가상교사 01) → 춘당제"))
            throw new InvalidOperationException("지난 날짜 안내나 행사 칸 표시가 맞지 않습니다.");
        capture("timetable-upload-undone");
        var guide = ScheduleGuide(1); guide.Show(); guide.UpdateLayout();
        if (guide.Title != "나이스에서 바뀐 날짜별 시간표 반영하기" || !Under(guide).OfType<TextBlock>().Any(t => t.Text.Contains("강의실별조회")))
            throw new InvalidOperationException("나이스 파일 받는 방법 창이 맞지 않습니다.");
        captureWindow(guide, "timetable-neis-guide"); guide.Close();
        candidate = null; await Load();
    }
}
