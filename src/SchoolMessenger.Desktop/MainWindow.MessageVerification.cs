using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using SchoolMessenger.Contracts;
using SchoolMessenger.Shared;

namespace SchoolMessenger.Desktop;

// Links and pictures in messages, and the roster ticks that go away once a message is sent. Synthetic data only.
public partial class MainWindow
{
    async Task VerifyMessageExtras(string directory)
    {
        void Check(bool ok, string what) { if (!ok) throw new InvalidOperationException(what); }
        var self = Api!.Session!.User!.Id;

        // Addresses: where they start and end in Korean sentences.
        var found = MessageText.Links("자료는 https://school.example.kr/plan?id=3 에서 보세요. (www.example.com) 참고, https://a.example.kr에서 신청. mail@www.no.kr 과 ftp://x.kr 은 아님").Select(l => l.Target.AbsoluteUri).ToArray();
        Check(found.SequenceEqual(["https://school.example.kr/plan?id=3", "http://www.example.com/", "https://a.example.kr/"]), "링크 찾기 결과가 다름: " + string.Join(" | ", found));
        var block = new TextBlock(); LinkText.SetText(block, "회의 자료 https://school.example.kr/plan 확인");
        Check(block.Inlines.OfType<Hyperlink>().Count() == 1 && new TextRange(block.ContentStart, block.ContentEnd).Text == "회의 자료 https://school.example.kr/plan 확인", "채팅 글의 주소가 링크가 되지 않음");

        // Roster ticks for a message are cleared once it is sent.
        var other = people.First(p => p.Id != self);
        selectedPeople.Clear(); selectedPeople.Add(self); selectedPeople.Add(other.Id); SyncRosterChecks();
        Check(personChecks.Any(c => c.Id == other.Id && c.Check.IsChecked == true), "조직도 체크 표시 실패");
        await WriteMessage();
        var compose = SessionWindows.OfType<ComposeWindow>().Last();
        compose.TitleBox.Text = "그림과 링크 확인";
        compose.BodyBox.Text = "협의 자료는 https://school.example.kr/plan 에 있습니다";
        compose.BodyBox.LinkAddresses();
        Check(compose.BodyBox.Document.Blocks.OfType<Paragraph>().SelectMany(p => p.Inlines).OfType<Hyperlink>().Count() == 1, "쓰는 창에서 주소가 링크가 되지 않음");
        Check(compose.BodyBox.Formatting.Runs.All(r => !r.Underline && r.Color != "#0066CC"), "링크 모양이 서식으로 저장됨");
        // A capture pasted into the text: a synthetic picture.
        var pasted = SamplePicture();
        compose.BodyBox.CaretPosition = compose.BodyBox.Document.ContentEnd;
        await compose.VerifyPicture(pasted);
        Check(compose.BodyBox.PicturePaths.Length == 1 && compose.BodyBox.Text.EndsWith(MessageFormatRules.ImageText, StringComparison.Ordinal), "붙여 넣은 그림이 본문에 들어가지 않음");
        Check(compose.FilesList.Items.Count == 0, "본문 그림이 첨부 칸에도 보임");
        compose.UpdateLayout(); SavePreview(compose, Path.Combine(directory, "compose-picture-preview.png"));
        compose.SendButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        for (var i = 0; i < 100 && compose.IsVisible; i++) await Task.Delay(100);
        Check(!compose.IsVisible, "그림 넣은 메시지 전송 실패: " + compose.Feedback.Text);
        Check(!selectedPeople.Contains(other.Id) && !selectedPeople.Contains(self) && personChecks.All(c => c.Check.IsChecked != true), "보낸 뒤 조직도 체크가 풀리지 않음");

        // What arrived: the picture names one of the message's own attachments, and the reader shows it in place.
        // Once both PCs saved it the server keeps only receipts; the words are in this PC's copy.
        var sent = (await Api.Get<MessageItem[]>("api/messages?box=received")).First(m => m.Title == "그림과 링크 확인" || Archive.Load(m.Id)?.Message.Title == "그림과 링크 확인");
        var detail = Archive.Merge(await Api.Get<Detail>("api/messages/" + sent.Id));
        var images = MessageFormatRules.Images(detail.Message.Format);
        Check(images.Length == 1 && detail.Attachments.Any(a => a.Id == images[0]) && detail.Message.Body.Contains(MessageFormatRules.ImageText), "본문 그림이 첨부와 연결되지 않음");
        var inbox = OpenMailbox("received"); await inbox.Reload(); await inbox.ShowMessage(sent.Id);
        Image? shown = null;
        for (var i = 0; i < 100 && shown is null; i++) { shown = Pictures(inbox.DetailBody.Document).FirstOrDefault(); if (shown is null) await Task.Delay(100); }
        Check(shown is not null, "받은 메시지에 그림이 보이지 않음");
        Check(inbox.DetailBody.Document.Blocks.OfType<Paragraph>().SelectMany(p => p.Inlines).OfType<Hyperlink>().Any(l => l.NavigateUri?.AbsoluteUri == "https://school.example.kr/plan"), "받은 메시지의 주소가 링크가 되지 않음");
        inbox.UpdateLayout(); SavePreview(inbox, Path.Combine(directory, "mailbox-picture-preview.png")); inbox.Close();

        // The sender hears who read it: another teacher opens the message on their own PC.
        var readerAccount = (await Api.Get<UserInfo[]>("api/admin/users")).First(u => u.Active && u.Id != self);
        using (var reader = new Api(Api.Address.AbsoluteUri))
        {
            await reader.Login(readerAccount.Username, Environment.GetEnvironmentVariable("SCHOOL_UI_PASSWORD")!);
            var told = await Api.Send<JsonElement>(HttpMethod.Post, "api/messages", new { clientId = Guid.NewGuid().ToString(), title = "읽음 알림 확인", body = "가상 읽음 알림 검사", recipientIds = new[] { readerAccount.Id }, attachmentIds = Array.Empty<string>(), all = false });
            LastReadNotice = null; await reader.Get<Detail>("api/messages/" + told.GetProperty("id").GetString());
            for (var i = 0; i < 100 && LastReadNotice is null; i++) await Task.Delay(100);
            Check(LastReadNotice == $"{readerAccount.Name} 님이 메시지를 읽었습니다|읽음 알림 확인", "읽음 알림이 오지 않음: " + LastReadNotice);
            // Clicking the notice opens that message in the sent box, with the list there too.
            var before = SessionWindows.OfType<MailboxWindow>().ToHashSet();
            await OpenReadMessage(told.GetProperty("id").GetString()!);
            var opened = SessionWindows.OfType<MailboxWindow>().Single(w => !before.Contains(w));
            Check(opened.DetailTitle.Text == "읽음 알림 확인" && opened.MessageList.Items.OfType<MessageItem>().Any(m => m.Title == "읽음 알림 확인"), "읽음 알림을 눌러도 그 메시지가 열리지 않음");
            opened.Close();
            if (toast is not null) { toast.UpdateLayout(); SavePreview(toast, Path.Combine(directory, "read-notice-preview.png")); toast.Close(); }

            // Deleting takes it out of this teacher's mailbox and this PC's copy only; the other recipient keeps it, unread.
            var doomed = (await Api.Send<JsonElement>(HttpMethod.Post, "api/messages", new { clientId = Guid.NewGuid().ToString(), title = "삭제 확인", body = "가상 삭제 검사", recipientIds = new[] { self, readerAccount.Id }, attachmentIds = Array.Empty<string>(), all = false })).GetProperty("id").GetString()!;
            var box = OpenMailbox("received"); await box.Listed; await box.ShowMessage(doomed);
            Check(box.MessageList.Items.OfType<MessageItem>().Any(m => m.Id == doomed), "지울 메시지가 목록에 없음");
            Check(box.DeleteButton.IsEnabled, "메시지를 열었는데 삭제 버튼이 꺼져 있음");
            box.UpdateLayout(); SavePreview(box, Path.Combine(directory, "mailbox-delete-preview.png"));
            await box.Delete(doomed, false);
            Check(!box.MessageList.Items.OfType<MessageItem>().Any(m => m.Id == doomed) && box.EmptyHint.IsVisible, "삭제한 메시지가 목록에 남음");
            foreach (var kind in new[] { "received", "sent", "unread" }) Check(!(await Api.Get<MessageItem[]>("api/messages?box=" + kind)).Any(m => m.Id == doomed), "삭제한 메시지가 서버 목록에 남음: " + kind);
            Check(Archive.Load(doomed) is null, "삭제한 메시지 사본이 이 PC에 남음");
            Check((await reader.Get<MessageItem[]>("api/messages?box=received")).Any(m => m.Id == doomed && m.ReadAt is null), "다른 받는 사람의 메시지함에서도 지워짐");
            // Deleted from the list without opening it: the sender still sees it as unread.
            using (var sender = new Api(Api.Address.AbsoluteUri))
            {
                await sender.Login(readerAccount.Username, Environment.GetEnvironmentVariable("SCHOOL_UI_PASSWORD")!);
                // The other teacher sends this one, so this teacher is only a recipient here.
                var theirs = (await sender.Send<JsonElement>(HttpMethod.Post, "api/messages", new { clientId = Guid.NewGuid().ToString(), title = "받은 채 삭제", body = "가상 삭제 검사", recipientIds = new[] { self }, attachmentIds = Array.Empty<string>(), all = false })).GetProperty("id").GetString()!;
                await box.Reload();
                Check(box.MessageList.Items.OfType<MessageItem>().Any(m => m.Id == theirs && m.ReadAt is null), "새로 받은 메시지가 목록에 미확인으로 없음");
                await box.Delete(theirs, false);
                var receipt = (await sender.Get<Detail>("api/messages/" + theirs)).Recipients.Single(r => r.Id == self);
                Check(receipt.ReadAt is null && !(await Api.Get<MessageItem[]>("api/messages?box=received")).Any(m => m.Id == theirs), "안 열고 지운 메시지가 보낸 사람에게 확인으로 보이거나 목록에 남음");

                // Three dated requests and one asked "if", read in a short window: the card counts three, shows three,
                // and its buttons stay in sight even when the window cuts the card.
                var soon = TaskCandidates.KoreanDate(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                string On(int days) => soon.AddDays(days).ToString("M월 d일", System.Globalization.CultureInfo.InvariantCulture);
                var asked = (await sender.Send<JsonElement>(HttpMethod.Post, "api/messages", new { clientId = Guid.NewGuid().ToString(), title = "할 일 카드 확인", body = $"{On(9)}까지 반별 출석부를 제출해 주세요.\n{On(3)}까지 상담 기록을 입력해 주세요.\n{On(5)}까지 회신해 주세요.\n혹시 이상이 있는 경우 {On(4)}까지 연락 부탁드립니다.", recipientIds = new[] { self }, attachmentIds = Array.Empty<string>(), all = false })).GetProperty("id").GetString()!;
                box.Height = 480; await box.Reload(); await box.ShowMessage(asked); box.UpdateLayout();
                await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Render);
                Check(box.TaskCandidateList.Children.Count == 3 && box.TaskPromptTitle.Text.StartsWith("할 일 3개", StringComparison.Ordinal), "할 일 카드의 개수와 보이는 항목이 다름: " + box.TaskPromptTitle.Text + " / " + box.TaskCandidateList.Children.Count);
                var buttons = box.TaskPromptActions.TransformToAncestor(box.DetailPanel).Transform(new Point(0, 0));
                Check(buttons.Y >= 0 && buttons.Y + box.TaskPromptActions.ActualHeight <= box.DetailPanel.ViewportHeight, "짧은 창에서 할 일 추가 버튼이 화면 밖에 있음");
                SavePreview(box, Path.Combine(directory, "mailbox-task-card-preview.png"));
                // In 나의 할 일 the suggestions sit among the teacher's own tasks by D-Day.
                var own = (await Api.Send<JsonElement>(HttpMethod.Post, "api/todos", new { title = "가상 학급 회의록 정리", dueDate = soon.AddDays(4).ToString("yyyy-MM-dd"), dueTime = (string?)null, status = "open", revision = 0 })).GetProperty("id").GetString()!;
                var work = new WorkWindow(this); work.Show();
                for (var i = 0; i < 50 && !work.ShownTitles().Contains("가상 학급 회의록 정리"); i++) await Task.Delay(100);
                var order = work.ShownTitles().Where(t => t is "상담 기록 입력" or "가상 학급 회의록 정리" or "회신" or "반별 출석부 제출").ToArray();
                Check(string.Join("/", order) == "상담 기록 입력/가상 학급 회의록 정리/회신/반별 출석부 제출", "할 일이 D-Day순으로 섞이지 않음: " + string.Join("/", work.ShownTitles()));
                work.UpdateLayout(); SavePreview(work, Path.Combine(directory, "tasks-by-deadline-preview.png")); work.Close();
                await Api.Send<JsonElement>(HttpMethod.Patch, "api/todos/" + own, new { title = "가상 학급 회의록 정리", dueDate = soon.AddDays(4).ToString("yyyy-MM-dd"), dueTime = (string?)null, status = "dismissed", revision = 1 });
                foreach (var idea in Archive.Suggestions(asked)) Archive.Decide(asked, idea.Id);
            }
            box.Close();
        }

        // The border between list and message: kept for next time, and never narrower than the list's 250 or the message's 340.
        var split = OpenMailbox("received"); await split.Listed; split.UpdateLayout();
        var widthBefore = MailboxListWidth;
        split.ListColumn.Width = new GridLength(430); split.UpdateLayout(); split.KeepListWidth(); split.Close();
        Check(JsonSerializer.Deserialize<Preferences>(File.ReadAllText(Path.Combine(LocalDirectory, "preferences.json")))!.MailboxListWidth == 430, "메시지함 목록 너비가 저장되지 않음");
        split = OpenMailbox("received"); await split.Listed; split.UpdateLayout();
        Check(Math.Abs(split.ListColumn.ActualWidth - 430) < 1, "메시지함을 다시 열었을 때 목록 너비가 돌아감");
        SavePreview(split, Path.Combine(directory, "mailbox-split-preview.png"));
        split.ListColumn.Width = new GridLength(120); split.UpdateLayout();
        Check(split.ListColumn.ActualWidth >= 250, "메시지함 목록이 최소 너비보다 좁아짐");
        split.ListColumn.Width = new GridLength(widthBefore); split.UpdateLayout(); split.KeepListWidth(); split.Close();

        // 교직원·권한 (the same page the administrator program shows): the selected teacher's panel stays in view while the list scrolls.
        if (Api.Session.User.IsAdmin)
        {
            var office = new OfficeWindow(this, Api, true, "staff") { Width = 1000, Height = 520 }; office.Show();
            var kept = await office.VerifyStaffPanel();
            Check(kept is null || kept.Value.Top > 0 && kept.Value.Bottom <= kept.Value.Window - 8, $"교직원 목록을 내리면 오른쪽 설정과 저장 버튼이 화면 밖으로 나감: {kept}");
            SavePreview(office, Path.Combine(directory, "staff-panel-scrolled-preview.png")); office.Close();
        }

        // The server takes a picture only from the message's own attachments.
        try
        {
            await Api.Send<JsonElement>(HttpMethod.Post, "api/messages", new { clientId = Guid.NewGuid().ToString(), title = "그림 검사", body = MessageFormatRules.ImageText, recipientIds = new[] { self }, attachmentIds = Array.Empty<string>(), all = false,
                format = new MessageFormat([new MessageRun(MessageFormatRules.ImageText, Image: Guid.NewGuid().ToString("N"))]) });
            throw new InvalidOperationException("첨부가 아닌 그림을 서버가 받음");
        }
        catch (ApiRequestException error) when ((int)error.StatusCode == 400) { }
    }
    // A synthetic capture (a pale card with two grey lines), visible on white and on the blue chat bubble alike.
    internal static DataObject SamplePicture()
    {
        var capture = new System.Windows.Media.Imaging.RenderTargetBitmap(240, 135, 96, 96, PixelFormats.Pbgra32);
        var drawing = new DrawingVisual();
        using (var context = drawing.RenderOpen())
        {
            context.DrawRectangle(new SolidColorBrush(Color.FromRgb(0xEA, 0xF0, 0xFC)), new Pen(new SolidColorBrush(Color.FromRgb(0xB8, 0xC7, 0xE0)), 2), new Rect(1, 1, 238, 133));
            context.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x24, 0x5B, 0xC6)), null, new Rect(20, 24, 120, 14));
            context.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x8A, 0x97, 0xA8)), null, new Rect(20, 56, 190, 10));
            context.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x8A, 0x97, 0xA8)), null, new Rect(20, 78, 150, 10));
        }
        capture.Render(drawing);
        var data = new DataObject(); data.SetImage(capture); return data;
    }
    static IEnumerable<Image> Pictures(FlowDocument document)
    {
        foreach (var container in document.Blocks.OfType<Paragraph>().SelectMany(p => p.Inlines).OfType<InlineUIContainer>())
            if (container.Child is Border { Child: Image image }) yield return image;
    }
}
