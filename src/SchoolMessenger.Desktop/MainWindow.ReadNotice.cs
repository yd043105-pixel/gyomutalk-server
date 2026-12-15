using System.Windows;

namespace SchoolMessenger.Desktop;

// When someone opens a message this teacher sent, a notice says who and which message. Clicking it opens that message
// in the sent box. Quiet and 방해 금지 apply as to every other notice; 읽음 알림 받기 in the settings menu turns these off alone.
public partial class MainWindow
{
    internal string? LastReadNotice { get; private set; }
    async Task NotifyRead(string resource)
    {
        if (Api is null || !ReadNotices.IsChecked || resource.Split(':') is not [var id, var reader] || reader == Api.Session?.User?.Id) return;
        var name = people.FirstOrDefault(p => p.Id == reader)?.Name;
        var title = Archive.Load(id)?.Message.Title;
        if (name is null || string.IsNullOrWhiteSpace(title))
        {
            // Not in this PC's copy (sent from another PC) or a teacher not in the list yet: the server still has the receipt.
            var opened = await Api.Get<Detail>($"api/messages/{id}?peek=true");
            name ??= opened.Recipients.FirstOrDefault(r => r.Id == reader)?.Name;
            if (string.IsNullOrWhiteSpace(title)) title = opened.Message.Title;
        }
        if (name is null) return;
        var subject = SchoolMessenger.Shared.MessageText.Excerpt(SchoolMessenger.Shared.MessageText.Tidy(string.IsNullOrWhiteSpace(title) ? "제목 없는 메시지" : title), 60);
        LastReadNotice = $"{name} 님이 메시지를 읽었습니다|{subject}";
        ShowToast($"{name} 님이 메시지를 읽었습니다", subject, "read", id);
    }
    async Task OpenReadMessage(string id)
    {
        var box = OpenMailbox("sent");
        await box.Listed; await box.ShowMessage(id);
    }
}
