using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;

namespace SchoolMessenger.Desktop;

// How many are waiting, at the lower right of the rail icons (받은함·채팅·할 일·설문) and on the taskbar button,
// in the colour the teacher chose. Chat leaves out rooms set to silent and the room being read.
public partial class MainWindow
{
    int chatUnread, workWaiting, surveyWaiting;
    readonly HashSet<string> badgeKinds = [];
    DispatcherTimer? badgeTimer;

    // Counted again a moment after a change; changes within that moment (a busy chat, a notice read by many) are counted once.
    internal void RefreshBadges(params string[] kinds)
    {
        foreach (var kind in kinds.Length == 0 ? ["chat", "work", "survey"] : kinds) badgeKinds.Add(kind);
        badgeTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(1500), DispatcherPriority.Background, async (_, _) =>
        {
            badgeTimer!.Stop(); var now = badgeKinds.ToArray(); badgeKinds.Clear(); await CountBadges(now);
        }, Dispatcher);
        if (!badgeTimer.IsEnabled) badgeTimer.Start();
    }

    internal async Task CountBadges(params string[] kinds)
    {
        var api = Api; if (api is null) return;
        // A count that cannot be read now keeps its last number; it is no reason to bother the teacher.
        async Task<int?> Quietly(Func<Task<int>> count)
        {
            try { return await count(); }
            catch (Exception error) when (error is ApiRequestException or HttpRequestException or TaskCanceledException or JsonException or IOException) { return null; }
        }
        if (kinds.Contains("chat")) chatUnread = !Feature("chat") ? 0 : await Quietly(async () => Chats(await Archive.LocalRooms(await api.Get<ChatRoom[]>("api/chats")))) ?? chatUnread;
        if (kinds.Contains("work")) workWaiting = !Feature("tasks") ? 0 : await Quietly(async () =>
            (await api.Get<JsonElement[]>("api/submission-requests")).Count(r => Waiting(r, api.Session?.User?.Id))) ?? workWaiting;
        if (kinds.Contains("survey")) surveyWaiting = !Feature("survey") ? 0 : await Quietly(async () =>
            (await api.Get<SurveyItem[]>("api/surveys")).Count(s => s.Target && !s.Answered && !s.Closed)) ?? surveyWaiting;
        if (api == Api) ShowBadges();
    }

    int Chats(ChatRoom[] rooms) => Feature("chat") ? rooms.Where(r => !MutedRooms.Contains(r.Id) && !Reading(r.Id)).Sum(r => r.Unread) : 0;
    // Rooms already fetched for a notice give the chat count too, without asking the server again.
    internal int CountChats(ChatRoom[] rooms) { chatUnread = Chats(rooms); ShowBadges(); return chatUnread; }

    // A file this teacher was asked for and has not handed in, while the request is still open.
    static bool Waiting(JsonElement request, string? me)
    {
        bool Flag(string name) => request.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
        return request.TryGetProperty("ownerId", out var owner) && owner.GetString() != me && !Flag("submitted") && !Flag("exempt") && !Flag("closed");
    }

    internal void ShowBadges()
    {
        Badge(ReceivedButton, ReceivedBadge, ReceivedBadgeText, "받은함", unreadCount, "안 읽은 메시지");
        Badge(ChatButton, ChatBadge, ChatBadgeText, "채팅", chatUnread, "안 읽은 채팅");
        Badge(WorkButton, WorkBadge, WorkBadgeText, "할 일 · 파일 제출", workWaiting, "아직 내지 않은 제출");
        Badge(SurveyButton, SurveyBadge, SurveyBadgeText, "설문", surveyWaiting, "아직 답하지 않은 설문");
        ShowTaskbarBadge(unreadCount + chatUnread);
    }

    internal static string BadgeText(int count) => count > 99 ? "99+" : count.ToString();

    static void Badge(Button button, Border badge, TextBlock text, string name, int count, string what)
    {
        text.Text = BadgeText(count); badge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        var said = count > 0 ? $"{name} · {what} {BadgeText(count)}개" : name;
        button.ToolTip = said; System.Windows.Automation.AutomationProperties.SetName(button, said);
    }

    // The taskbar button shows what has arrived (messages and chat), so it is seen while the window is down; Windows puts
    // it at the button's upper right. Closed to the tray there is no button, so the tray mark carries the same number.
    // Both are drawn again only when the number or the colour changes.
    string? trayShown;
    void ShowTaskbarBadge(int count)
    {
        var said = count > 0 ? $"교무톡 · 안 읽은 {BadgeText(count)}개" : "교무톡";
        var fill = TryFindResource("Blue") as Brush ?? Brushes.SteelBlue;
        var key = $"{BadgeText(count)}|{fill}";
        if (key == trayShown) return;
        trayShown = key;
        TaskbarItemInfo ??= new TaskbarItemInfo();
        TaskbarItemInfo.Description = said;
        TaskbarItemInfo.Overlay = count > 0 ? BadgeImage(BadgeText(count)) : null;
        if (tray is not null) { Branding.TrayFor(tray, count, fill); tray.Text = said; }
    }
    internal string TrayCountForVerification => tray?.Text ?? "";
    internal System.Drawing.Icon TrayIconForVerification => tray.Icon!;

    ImageSource BadgeImage(string text)
    {
        const int size = 32;
        var fill = TryFindResource("Blue") as Brush ?? Brushes.SteelBlue; var ink = TryFindResource("OnAccent") as Brush ?? Brushes.White;
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.DrawEllipse(fill, new Pen(Brushes.White, 2), new Point(size / 2.0, size / 2.0), size / 2.0 - 1, size / 2.0 - 1);
            var label = new FormattedText(text, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal), text.Length > 2 ? 12 : text.Length > 1 ? 16 : 19, ink, 1);
            context.DrawText(label, new Point((size - label.Width) / 2, (size - label.Height) / 2));
        }
        var image = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32); image.Render(visual); image.Freeze();
        return image;
    }
}
