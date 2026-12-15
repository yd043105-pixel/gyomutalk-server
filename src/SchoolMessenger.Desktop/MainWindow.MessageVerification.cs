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
    // A table as Excel and Hangul copy it: pasted, edited, sent, read, copied out, forwarded and kept as a draft.
    async Task VerifyTables(string directory, Action<bool, string> check)
    {
        static DataObject Html(string table, string plain = "") { var data = new DataObject(); data.SetData(DataFormats.Html, TableModel.ClipboardHtml(table)); data.SetData(DataFormats.UnicodeText, plain); return data; }
        const string sheet = "<p>협의회 준비 자료입니다.</p><table><col width=110><col width=90><col width=150><col width=170>"
            + "<tr><td colspan=4 align=center bgcolor=#DDEBF7><b>2학기 학년 협의회 준비</b></td></tr>"
            + "<tr><th>학년</th><th>인원</th><th>준비물</th><th>담당</th></tr>"
            + "<tr><td rowspan=2 align=center>1학년</td><td align=right>128</td><td>안내문<br>명렬표</td><td>가상교사 하나</td></tr>"
            + "<tr><td align=right style='color:red'>32</td><td>활동지</td><td>가상교사 둘</td></tr>"
            + "<tr><td align=center>2학년</td><td align=right>#####</td><td>https://school.example.kr/plan</td><td>가상교사 셋</td></tr></table>";
        await WriteMessage(Api!.Session!.User!.Id);
        var compose = SessionWindows.OfType<ComposeWindow>().Last(); compose.TitleBox.Text = "표 확인";
        var box = compose.BodyBox; box.Text = "아래 표를 보고 준비해 주세요."; box.CaretPosition = box.Document.ContentEnd;
        var parts = MessageEditor.Copied(Html(sheet)); check(parts is { Count: 2 } && box.Insert(parts), "복사한 표가 본문에 들어가지 않음");
        box.CaretPosition = box.Document.ContentEnd; box.CaretPosition.InsertTextInRun("늦어도 금요일까지 부탁드립니다.");
        check(box.HasTable && box.Document.Blocks.OfType<Table>().Single().RowGroups[0].Rows.Count == 5, "본문의 표 줄 수가 다름");
        check(MessageFormatRules.Valid(box.Formatting, box.Text) && box.Text.Contains("\n학년\t인원\t준비물\t담당\n"), "예전 프로그램에 보일 글자가 다름: " + box.Text.Replace("\t", "<T>").Replace("\n", "<N>"));
        // Typing in a cell, then a row more and a row less.
        var table = box.Document.Blocks.OfType<Table>().Single(); table.RowGroups[0].Rows[4].Cells[3].Blocks.OfType<Paragraph>().Single().Inlines.Add(new Run(" (부장)"));
        box.Change(table, m => m.InsertRow(5)); table = box.Document.Blocks.OfType<Table>().Single(); check(table.RowGroups[0].Rows.Count == 6, "줄 추가 실패");
        box.Change(table, m => m.DeleteRow(5)); table = box.Document.Blocks.OfType<Table>().Single();
        check(table.RowGroups[0].Rows.Count == 5 && box.Text.Contains("가상교사 셋 (부장)"), "줄 삭제 뒤 칸의 글이 사라짐");
        compose.UpdateLayout(); MessageTables.Fit(box); compose.UpdateLayout(); SavePreview(compose, Path.Combine(directory, "compose-table-preview.png"));
        // The size chooser of an empty table, and what right-click offers inside a table.
        box.CaretPosition = table.RowGroups[0].Rows[1].Cells[0].ContentStart; var menu = box.Menu();
        check(new[] { "위에 줄 추가", "표 삭제" }.All(h => menu.Items.OfType<MenuItem>().Any(i => Equals(i.Header, h))), "표 안 오른쪽 클릭 메뉴가 없음: " + string.Join(", ", menu.Items.OfType<MenuItem>().Select(i => i.Header)));
        menu.PlacementTarget = box; menu.IsOpen = true; await Task.Delay(400); SaveElement(menu, Path.Combine(directory, "table-menu-preview.png")); menu.IsOpen = false;
        var picker = MessageTables.Picker(compose.FormattingToolbar.TableButton, (_, _) => { }); picker.IsOpen = true; await Task.Delay(400); SaveElement((FrameworkElement)picker.Child, Path.Combine(directory, "table-picker-preview.png")); picker.IsOpen = false;
        // Speed: tables from a usual size to the largest a message takes are pasted, typed after and opened as received.
        var speeds = new List<string>(); var slow = "";
        foreach (var (height, across) in new[] { (8, 4), (30, 6), (50, 10) })
        {
            var rows = string.Concat(Enumerable.Range(0, height).Select(r => "<tr>" + string.Concat(Enumerable.Range(0, across).Select(c => $"<td>{r + 1}번 가상{c}</td>")) + "</tr>"));
            var big = new MessageEditor { Width = 700, Height = 400 }; var host = new Window { Content = big, Width = 760, Height = 460, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -4000, Top = -4000 }; host.Show();
            var clock = System.Diagnostics.Stopwatch.StartNew(); check(big.Insert(MessageEditor.Copied(Html("<table>" + rows + "</table>"))!), "표가 들어가지 않음"); host.UpdateLayout(); var pasted = clock.ElapsedMilliseconds;
            big.CaretPosition = big.Document.ContentEnd; clock.Restart();
            for (var i = 0; i < 10; i++) { big.CaretPosition.InsertTextInRun("가"); host.UpdateLayout(); }
            var typed = clock.ElapsedMilliseconds / 10.0;
            var cell = big.Document.Blocks.OfType<Table>().Single().RowGroups[0].Rows[0].Cells[0].ContentEnd.GetInsertionPosition(LogicalDirection.Backward); clock.Restart();
            for (var i = 0; i < 10; i++) { cell.InsertTextInRun("가"); host.UpdateLayout(); }
            var inCell = clock.ElapsedMilliseconds / 10.0; clock.Restart();
            var receiver = new MessageBody(); host.Content = receiver; receiver.SetFormattedText(big.Text, big.Formatting); host.UpdateLayout(); var opened = clock.ElapsedMilliseconds; host.Close();
            if (height * across <= 180 && Math.Max(typed, inCell) > 100) slow += $" {height}x{across} {Math.Max(typed, inCell):0}ms";
            speeds.Add($"{height}x{across}: paste {pasted} ms, key after {typed:0} ms, key in cell {inCell:0} ms, open {opened} ms");
        }
        File.WriteAllLines(Path.Combine(directory, "table-speed.txt"), speeds);
        check(slow.Length == 0, "보통 크기 표에서 글자 하나 치는 데 0.1초가 넘음:" + slow);
        { var full = new MessageEditor(); full.InsertTable(10, 10); var five = full.Text; check(!full.Insert(MessageEditor.Copied(Html("<table>" + string.Concat(Enumerable.Repeat("<tr>" + string.Concat(Enumerable.Repeat("<td>가</td>", 10)) + "</tr>", 41)) + "</table>"))!) && full.Text == five, "표를 합쳐 500칸이 넘어도 들어감"); }
        // Too large: nothing goes in and the window says what to do instead.
        var before = box.Text; var huge = MessageEditor.Copied(Html("<table>" + string.Concat(Enumerable.Repeat("<tr><td>가</td><td>나</td></tr>", 300)) + "</table>"))!;
        check(!box.Insert(huge) && box.Text == before, "너무 큰 표가 일부만 들어감");
        // Kept as a draft and opened again.
        var kept = new MessageEditor(); kept.Load(box.Text, box.Formatting); check(kept.Formatting.Runs.Single(r => r.Table is not null).Text == box.Formatting.Runs.Single(r => r.Table is not null).Text, "임시저장을 다시 열면 표가 달라짐");
        // An empty table from the toolbar, removed again.
        var blank = new MessageEditor(); blank.InsertTable(3, 4); check(blank.Document.Blocks.OfType<Table>().Single().RowGroups[0].Rows.All(r => r.Cells.Count == 4) && MessageTables.At(blank.CaretPosition) is not null, "빈 표가 들어가지 않거나 커서가 첫 칸에 없음");
        blank.Change(blank.Document.Blocks.OfType<Table>().Single(), m => m.RowCount = 0); check(!blank.HasTable && blank.Text.Trim().Length == 0, "표 삭제 실패");
        blank.InsertTable(2, 2); check(!blank.Insert(MessageEditor.Copied(Html("<table>" + string.Concat(Enumerable.Repeat("<tr><td>" + new string('가', 300) + "</td></tr>", 100)) + "</table>"))!), "20,000자를 넘는 표가 들어감");
        compose.SendButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); for (var i = 0; i < 100 && compose.IsVisible; i++) await Task.Delay(100);
        check(!compose.IsVisible, "표 넣은 메시지 전송 실패: " + compose.Feedback.Text);

        var sent = (await Api.Get<MessageItem[]>("api/messages?box=received")).First(m => m.Title == "표 확인" || Archive.Load(m.Id)?.Message.Title == "표 확인");
        var inbox = OpenMailbox("received"); await inbox.Reload(); await inbox.ShowMessage(sent.Id);
        var shown = inbox.DetailBody.Document.Blocks.OfType<Table>().SingleOrDefault(); check(shown is not null && shown.RowGroups[0].Rows.Count == 5, "받은 메시지에 표가 보이지 않음");
        var read = MessageTables.Read(shown!); var title = read.Cells[0];
        check(title is { Columns: 4, Align: "center", Fill: "#DDEBF7" } && title.Pieces.All(p => p.Mark.Bold) && read.Cells.Single(c => c.Text == "1학년").Rows == 2 && read.Cells.Single(c => c.Text == "32").Pieces[0].Mark.Color == "#FF0000", "합친 칸·배경·굵기·글자 색이 다름");
        check(shown!.RowGroups[0].Rows[4].Cells[2].Blocks.OfType<Paragraph>().Single().Inlines.OfType<Hyperlink>().Any(), "표 안의 주소가 링크가 되지 않음");
        inbox.UpdateLayout(); MessageTables.Fit(inbox.DetailBody); inbox.UpdateLayout(); SavePreview(inbox, Path.Combine(directory, "mailbox-table-preview.png"));
        var narrow = inbox.Width; inbox.Width = inbox.MinWidth > 0 ? inbox.MinWidth : 700; inbox.UpdateLayout(); await Task.Delay(200); MessageTables.Fit(inbox.DetailBody); inbox.UpdateLayout(); SavePreview(inbox, Path.Combine(directory, "mailbox-table-narrow-preview.png")); inbox.Width = narrow;
        var copied = TableModel.FromHtml(TableModel.ClipboardHtml(read.ToHtml()))!.Single().Table!; check(copied.Cells.Count == read.Cells.Count && copied.Cells.Zip(read.Cells).All(p => p.First.Text == p.Second.Text), "받은 표를 복사하면 내용이 달라짐");

        // Forwarding keeps the table; the look of the rest goes along.
        var had = SessionWindows.OfType<ComposeWindow>().ToHashSet(); inbox.ForwardButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        ComposeWindow? forward = null; for (var i = 0; i < 50 && forward is null; i++) { await Task.Delay(100); forward = SessionWindows.OfType<ComposeWindow>().FirstOrDefault(w => !had.Contains(w)); }
        check(forward is not null && forward.BodyBox.HasTable && forward.BodyBox.Text.Contains("전달한 메시지") && forward.BodyBox.Text.Contains("가상교사 셋 (부장)"), "전달하면 표가 사라짐");
        forward!.UpdateLayout(); MessageTables.Fit(forward.BodyBox); forward.UpdateLayout(); SavePreview(forward, Path.Combine(directory, "forward-table-preview.png"));
        forward.BodyBox.Clear(); forward.TitleBox.Text = ""; forward.Close();
        // A table with many narrow columns gets a sideways scroll bar instead of one letter per line.
        inbox.DetailBody.SetFormattedText(Wide().Text, new MessageFormat([new MessageRun(Wide().Text, Table: Wide().Table)])); inbox.UpdateLayout(); MessageTables.Fit(inbox.DetailBody); inbox.UpdateLayout();
        check(inbox.DetailBody.Document.PageWidth > inbox.DetailBody.ViewportWidth && inbox.DetailBody.HorizontalScrollBarVisibility == ScrollBarVisibility.Auto, "칸이 많은 표에 가로 스크롤이 없음");
        SavePreview(inbox, Path.Combine(directory, "mailbox-table-wide-preview.png")); inbox.Close();
        static void SaveElement(FrameworkElement element, string path)
        {
            var image = new System.Windows.Media.Imaging.RenderTargetBitmap((int)Math.Ceiling(element.ActualWidth * 2), (int)Math.Ceiling(element.ActualHeight * 2), 192, 192, PixelFormats.Pbgra32); image.Render(element);
            var png = new System.Windows.Media.Imaging.PngBitmapEncoder(); png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(image)); using var file = File.Create(path); png.Save(file);
        }
        static (string Text, MessageTable Table) Wide() { var m = TableModel.Empty(4, 20); foreach (var c in m.Cells) c.Pieces.Add(new TableModel.Piece(c.Row == 0 ? c.Column + 1 + "번" : "가상" + c.Column, new MessageMark(0))); return m.ToMessage(); }
    }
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
        inbox.UpdateLayout(); SavePreview(inbox, Path.Combine(directory, "mailbox-picture-preview.png"));
        Check(inbox.AttachmentStrip.IsVisible && inbox.FileList.Items.Count == 1 && !inbox.AttachmentStrip.IsDescendantOf(inbox.DetailPanel), "첨부파일이 본문 아래 고정 칸에 없음");
        Check(inbox.ReceiveAllButton.Visibility != Visibility.Visible && inbox.AttachmentHeader.Text.StartsWith("첨부파일 1개 · ", StringComparison.Ordinal), "첨부 1개에 모두 받기가 보이거나 받을 기한이 없음: " + inbox.AttachmentHeader.Text);
        var card = (FrameworkElement)inbox.FileList.ItemContainerGenerator.ContainerFromIndex(0);
        Check(card.ActualHeight <= 44, $"첨부파일 칸이 한 줄이 아님: {card.ActualHeight:0}");
        inbox.DetailBody.Text = string.Join("\n", Enumerable.Range(1, 80).Select(i => $"가상 안내 {i}줄")); inbox.UpdateLayout();
        var strip = inbox.AttachmentStrip.TranslatePoint(new Point(0, inbox.AttachmentStrip.ActualHeight), inbox);
        Check(inbox.DetailPanel.ScrollableHeight > 0 && strip.Y <= inbox.ActualHeight, "본문이 길면 첨부파일이 화면 밖으로 밀림");
        SavePreview(inbox, Path.Combine(directory, "mailbox-attachment-fixed-preview.png"));
        // Several files sit side by side, and 모두 받기 counts only those that can still be received.
        var later = DateTimeOffset.Now.AddDays(30).ToUnixTimeMilliseconds();
        inbox.FileList.ItemsSource = new[] { new Attachment("v1", "가상 수행평가 계획서.hwpx", 52_000, later), new Attachment("v2", "가상 학년 협의회 자료 모음 최종본 수정.pdf", 1_400_000, later), new Attachment("v3", "가상 명렬표.xlsx", 18_000, later), new Attachment("v4", "가상 지난 자료.zip", 900_000, 0, true) };
        inbox.ShowAttachments(); inbox.UpdateLayout();
        Check(inbox.ReceiveAllButton.IsVisible && (string)inbox.ReceiveAllButton.Content == "모두 받기 (3)" && inbox.AttachmentHeader.Text.StartsWith("첨부파일 4개 · ", StringComparison.Ordinal), "첨부 여러 개의 모두 받기·머리글이 다름: " + inbox.AttachmentHeader.Text);
        Check(inbox.FileScroll.ActualHeight <= 90, $"첨부파일 칸이 너무 높음: {inbox.FileScroll.ActualHeight:0}");
        SavePreview(inbox, Path.Combine(directory, "mailbox-attachments-many-preview.png")); inbox.Close();

        await VerifyTables(directory, Check);

        // The sender hears who read it: another teacher opens the message on their own PC.
        var readerAccount = (await Api.Get<UserInfo[]>("api/admin/users")).First(u => u.Active && u.Id != self);
        using (var reader = new Api(Api.Address.AbsoluteUri))
        {
            await reader.Login(readerAccount.Username, Environment.GetEnvironmentVariable("SCHOOL_UI_PASSWORD")!);
            var told = await Api.Send<JsonElement>(HttpMethod.Post, "api/messages", new { clientId = Guid.NewGuid().ToString(), title = "읽음 알림 확인", body = "가상 읽음 알림 검사", recipientIds = new[] { readerAccount.Id }, attachmentIds = Array.Empty<string>(), all = false });
            LastReadNotice = null; await reader.Get<Detail>("api/messages/" + told.GetProperty("id").GetString());
            for (var i = 0; i < 100 && LastReadNotice is null; i++) await Task.Delay(100);
            Check(LastReadNotice == $"{readerAccount.Name} 님이 메시지를 읽었습니다|읽음 알림 확인", "읽음 알림이 오지 않음: " + LastReadNotice);
            // 읽음 알림 받기 off in the settings menu: the next reader raises nothing, and the choice is kept on this PC.
            ReadNotices.IsChecked = false; NoticeOptionChanged(ReadNotices, new RoutedEventArgs());
            Check(JsonSerializer.Deserialize<Preferences>(File.ReadAllText(Path.Combine(LocalDirectory, "preferences.json")))!.ReadNotices == false, "읽음 알림 끄기가 저장되지 않음");
            var quiet = await Api.Send<JsonElement>(HttpMethod.Post, "api/messages", new { clientId = Guid.NewGuid().ToString(), title = "읽음 알림 끈 뒤", body = "가상 읽음 알림 끔 검사", recipientIds = new[] { readerAccount.Id }, attachmentIds = Array.Empty<string>(), all = false });
            LastReadNotice = null; await reader.Get<Detail>("api/messages/" + quiet.GetProperty("id").GetString()); await Task.Delay(2500);
            Check(LastReadNotice is null, "읽음 알림을 껐는데 알림이 뜸: " + LastReadNotice);
            ReadNotices.IsChecked = true; SavePreferences();
            // A new message names its sender and title in the notice, so the teacher sees at once whether it can wait.
            LastToast = null;
            var arriving = await reader.Send<JsonElement>(HttpMethod.Post, "api/messages", new { clientId = Guid.NewGuid().ToString(), title = "알림 제목 확인", body = "가상 새 메시지 알림 검사", recipientIds = new[] { self }, attachmentIds = Array.Empty<string>(), all = false });
            for (var i = 0; i < 100 && LastToast?.StartsWith(readerAccount.Name + " · ", StringComparison.Ordinal) != true; i++) await Task.Delay(100);
            Check(LastToast?.StartsWith($"{readerAccount.Name} · 알림 제목 확인|안 읽은 메시지 ", StringComparison.Ordinal) == true, "새 메시지 알림에 보낸 사람·제목이 없음: " + LastToast);
            if (toast is not null) { await Task.Delay(100); SavePreview(toast, Path.Combine(directory, "toast-message-preview.png")); toast.Close(); }
            await Api.Get<Detail>("api/messages/" + arriving.GetProperty("id").GetString()); await UpdateUnread();
            // Clicking the notice opens that message in the sent box, with the list there too.
            var before = SessionWindows.OfType<MailboxWindow>().ToHashSet();
            await OpenReadMessage(told.GetProperty("id").GetString()!);
            var opened = SessionWindows.OfType<MailboxWindow>().Single(w => !before.Contains(w));
            Check(opened.DetailTitle.Text == "읽음 알림 확인" && opened.MessageList.Items.OfType<MessageItem>().Any(m => m.Title == "읽음 알림 확인"), "읽음 알림을 눌러도 그 메시지가 열리지 않음");
            for (var i = 0; i < 50 && !opened.DetailPanel.IsVisible; i++) await Task.Delay(100);
            Check(opened.ReceiptPill.Visibility == Visibility.Visible && opened.RecipientsButton.Visibility != Visibility.Visible, "보낸 사람에게 확인 수가 보이지 않음");
            opened.ReceiptPill.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await Task.Delay(300); opened.ReceiptPanel.UpdateLayout();
            var readRow = opened.ReceiptList.Items.OfType<MailboxWindow.ReceiptRow>().SingleOrDefault();
            Check(opened.ReceiptPopup.IsOpen && opened.ReceiptHeader.Text == "수신자 확인 현황" && opened.ReceiptFilters.IsVisible && (string)opened.ReceiptReadTab.Content == "확인 1" && (string)opened.ReceiptUnreadTab.Content == "미확인 0"
                && readRow is { Read: true } && readRow.Name == readerAccount.Name && readRow.State.EndsWith(" 확인", StringComparison.Ordinal), "보낸 사람 확인 현황 창이 다름");
            SavePart(opened.ReceiptPanel, Path.Combine(directory, "receipts-popup-preview.png"));
            opened.FilterReceipts(opened.ReceiptUnreadTab, new RoutedEventArgs());
            Check(opened.ReceiptList.Items.Count == 0 && opened.ReceiptEmpty.IsVisible && opened.ReceiptEmpty.Text == "모두 확인했습니다." && (string)opened.ReceiptUnreadTab.Tag == "selected", "미확인만 보기가 동작하지 않음");
            opened.ReceiptPopup.IsOpen = false;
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
                // Only the sender sees who has read it: the others see the names, and 전체 회신 goes to all of them with the original below.
                var third = (await Api.Get<UserInfo[]>("api/admin/users")).FirstOrDefault(u => u.Active && !u.IsAdmin && u.Id != self && u.Id != readerAccount.Id);
                var group = new[] { self, readerAccount.Id }.Concat(third is null ? [] : [third.Id]).ToArray();
                var shared = (await sender.Send<JsonElement>(HttpMethod.Post, "api/messages", new { clientId = Guid.NewGuid().ToString(), title = "함께 받은 메시지", body = "가상 전체 회신 검사", recipientIds = group, attachmentIds = Array.Empty<string>(), all = false })).GetProperty("id").GetString()!;
                await sender.Send<JsonElement>(HttpMethod.Post, $"api/messages/{shared}/read");
                Check((await Api.Get<Detail>("api/messages/" + shared + "?peek=true")).Recipients.All(r => r.ReadAt is null) && (await sender.Get<Detail>("api/messages/" + shared)).Recipients.Any(r => r.Id == readerAccount.Id && r.ReadAt is not null)
                    && (await Api.Get<MessageItem[]>("api/messages?box=received")).Single(m => m.Id == shared).ReadCount == 0, "받은 사람에게 다른 사람의 확인 여부가 감");
                await box.Reload(); await box.ShowMessage(shared); box.UpdateLayout();
                Check(box.ReceiptPill.Visibility != Visibility.Visible && box.RecipientsButton.Visibility == Visibility.Visible && (string)box.RecipientsButton.Content == $"수신 {group.Length}명", "받은 사람에게 확인 수가 보이거나 '수신 N명'이 없음");
                // A person clicks in the window they are looking at; a popup closes when its window is not the active one.
                box.Activate(); box.RecipientsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await Task.Delay(300); box.ReceiptPanel.UpdateLayout();
                Check(box.ReceiptPopup.IsOpen && box.ReceiptHeader.Text == $"받은 사람 {group.Length}명" && box.ReceiptFilters.Visibility != Visibility.Visible && box.ReceiptList.Items.Count == group.Length
                    && box.ReceiptList.Items.OfType<MailboxWindow.ReceiptRow>().All(r => r.State == "" && !r.Read), $"받은 사람 창에 확인 여부가 보이거나 이름이 빠짐: open={box.ReceiptPopup.IsOpen} header={box.ReceiptHeader.Text} rows={box.ReceiptList.Items.Count}/{group.Length} " + string.Join(",", box.ReceiptList.Items.OfType<MailboxWindow.ReceiptRow>().Select(r => r.State + "/" + r.Read)));
                SavePreview(box, Path.Combine(directory, "mailbox-received-recipients-preview.png")); SavePart(box.ReceiptPanel, Path.Combine(directory, "recipients-popup-preview.png"));
                // A live refresh of the same message (someone read it) leaves the window open.
                await box.Reload(); await Task.Delay(300);
                Check(box.ReceiptPopup.IsOpen && box.ReceiptList.Items.Count == group.Length, "목록이 새로 고쳐지면 받은 사람 창이 닫힘");
                box.ReceiptCloseButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(!box.ReceiptPopup.IsOpen && box.IsVisible, "✕를 눌러도 받은 사람 창이 닫히지 않음");
                async Task<ComposeWindow?> Opened(Button button)
                {
                    var had = SessionWindows.OfType<ComposeWindow>().ToHashSet(); button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    ComposeWindow? opened = null; for (var i = 0; i < 50 && opened is null; i++) { await Task.Delay(100); opened = SessionWindows.OfType<ComposeWindow>().FirstOrDefault(w => !had.Contains(w)); }
                    return opened;
                }
                bool Quotes(ComposeWindow? w) => w is not null && w.TitleBox.Text == "답장: 함께 받은 메시지" && w.BodyBox.Text.Contains("원래 메시지") && w.BodyBox.Text.Contains("보낸 사람: " + readerAccount.Name) && w.BodyBox.Text.Contains("가상 전체 회신 검사");
                var everyone = await Opened(box.ReplyAllButton);
                Check(Quotes(everyone) && everyone!.Chosen.Order().SequenceEqual(group.Where(id => id != self).Order()), "전체 회신의 받는 사람이나 원문이 다름: " + string.Join(",", everyone?.Chosen ?? []));
                everyone!.UpdateLayout(); SavePreview(everyone, Path.Combine(directory, "reply-all-preview.png")); everyone.CloseUnsaved();
                var answer = await Opened(box.ReplyButton);
                Check(Quotes(answer) && answer!.Chosen.SequenceEqual([readerAccount.Id]), "답장에 원문과 보낸 사람이 보이지 않음");
                // How many are waiting, at the lower right of the rail icons: a chat line, a file asked for and a survey from the
                // other teacher. A room set to silent is not counted; the taskbar button carries what has arrived.
                {
                    var room = (await sender.Send<JsonElement>(HttpMethod.Post, "api/chats", new { memberIds = new[] { self }, name = "" })).GetProperty("id").GetString()!;
                    await sender.Send<JsonElement>(HttpMethod.Post, $"api/chats/{room}/messages", new { clientId = Guid.NewGuid().ToString("N"), body = "가상 채팅 숫자 확인", attachmentIds = Array.Empty<string>() });
                    await sender.Send<JsonElement>(HttpMethod.Post, "api/messages", new { clientId = Guid.NewGuid().ToString(), title = "가상 제출 요청", body = "가상 파일을 내 주세요.", recipientIds = new[] { self }, attachmentIds = Array.Empty<string>(), all = false, submissionDeadline = DateTimeOffset.UtcNow.AddDays(3).ToUnixTimeMilliseconds() });
                    await sender.Send<JsonElement>(HttpMethod.Post, "api/surveys", new { title = "가상 숫자 설문", description = "", deadline = DateTimeOffset.UtcNow.AddDays(3).ToUnixTimeMilliseconds(), questions = new[] { new { text = "참석", kind = "choice", required = true, options = new[] { "예", "아니요" } } }, targetIds = new[] { self }, all = false });
                    await UpdateUnread(); await CountBadges("chat", "work", "survey"); UpdateLayout();
                    Check(chatUnread >= 1 && workWaiting >= 1 && surveyWaiting >= 1 && new[] { ChatBadge, WorkBadge, SurveyBadge }.All(b => b.Visibility == Visibility.Visible)
                        && ChatBadgeText.Text == BadgeText(chatUnread) && (ReceivedBadge.Visibility == Visibility.Visible) == (unreadCount > 0), $"아이콘 숫자가 다름: 채팅 {chatUnread} 할 일 {workWaiting} 설문 {surveyWaiting}");
                    var icon = (FrameworkElement)((Grid)ChatBadge.Parent).Children[0]; var iconMiddle = icon.TranslatePoint(new Point(icon.ActualWidth / 2, icon.ActualHeight / 2), ChatButton);
                    var badgeMiddle = ChatBadge.TranslatePoint(new Point(ChatBadge.ActualWidth / 2, ChatBadge.ActualHeight / 2), ChatButton);
                    Check(badgeMiddle.X > iconMiddle.X && badgeMiddle.Y > iconMiddle.Y && badgeMiddle.X < ChatButton.ActualWidth, "아이콘 숫자가 오른쪽 아래에 있지 않음");
                    // The count does not move the icon: it stays in the middle above its label, where an icon without a count is.
                    foreach (var (button, badge) in new[] { (ReceivedButton, ReceivedBadge), (ChatButton, ChatBadge), (WorkButton, WorkBadge), (SurveyButton, SurveyBadge) })
                    {
                        var picture = (FrameworkElement)((Grid)badge.Parent).Children[0]; var label = (TextBlock)((StackPanel)((Grid)badge.Parent).Parent).Children[1];
                        var pictureMiddle = picture.TranslatePoint(new Point(picture.ActualWidth / 2, 0), button).X; var labelMiddle = label.TranslatePoint(new Point(label.ActualWidth / 2, 0), button).X;
                        Check(Math.Abs(pictureMiddle - labelMiddle) <= 1 && Math.Abs(pictureMiddle - button.ActualWidth / 2) <= 1.5, $"숫자가 붙은 아이콘이 가운데에서 밀림: {pictureMiddle:0.#} / {labelMiddle:0.#}");
                    }
                    Check(TaskbarItemInfo?.Overlay is not null && BadgeText(150) == "99+" && BadgeText(7) == "7", "작업표시줄 숫자나 99+ 표시가 다름");
                    SavePart(NavigationRail, Path.Combine(directory, "navigation-badges-preview.png"));
                    // Closed to the tray, the tray mark carries the same number as the taskbar button.
                    Check(TrayCountForVerification == $"교무톡 · 안 읽은 {BadgeText(unreadCount + chatUnread)}개", "트레이 아이콘 숫자 안내가 다름: " + TrayCountForVerification);
                    using (var trayPicture = TrayIconForVerification.ToBitmap()) trayPicture.Save(Path.Combine(directory, "tray-badge-preview.png"));
                    var counted = chatUnread; MutedRooms.Add(room); await CountBadges("chat");
                    Check(chatUnread == counted - 1, "알림 끈 대화방이 채팅 숫자에 들어감"); MutedRooms.Remove(room); await CountBadges("chat");
                }
                answer!.CloseUnsaved();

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
