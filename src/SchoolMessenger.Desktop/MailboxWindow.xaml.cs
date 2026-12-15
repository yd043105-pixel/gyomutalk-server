using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Text.Json;
namespace SchoolMessenger.Desktop;
public partial class MailboxWindow : Window
{
    readonly MainWindow main;
    Api? Api => main.Api;
    readonly string? personId;
    readonly ObservableCollection<MessageItem> messages = new();
    // Every fetched message, newest first; the list shows them with replies folded into one row per conversation.
    readonly List<MessageItem> all = [];
    readonly HashSet<string> openThreads = [];
    string box;
    Detail? detail;
    bool refreshing, rendering;
    // A background refresh (a push from the server) must not wipe a notice the teacher just caused.
    DateTime noticeUntil;
    void Notify(string text) { StatusLabel.Text = text; noticeUntil = DateTime.UtcNow.AddSeconds(10); }
    int detailsOpening;
    public MailboxWindow(MainWindow main, string box = "received", Person? person = null)
    {
        // Unread messages are no box of their own any more: they lead 받은 메시지, so opening one does not take it off the list.
        this.main = main; this.box = person is not null ? "conversation" : box == "unread" ? "received" : box; personId = person?.Id;
        main.RegisterWorkWindow(this); Resources = main.Resources; InitializeComponent(); StatusTone.Watch(StatusLabel);
        System.ComponentModel.DependencyPropertyDescriptor.FromProperty(VisibilityProperty, typeof(ScrollViewer)).AddValueChanged(DetailPanel, (_, _) => ShowAttachments());
        MessageList.ItemsSource = messages;
        Title = person is null ? "교무톡 · 메시지함" : person.Name + " · 주고받은 메시지";
        BoxTitle.Text = person is null ? "메시지함" : person.Name + " 관련 메시지"; UpdateTabs(); UpdateMailboxLayout(false);
        // The list width the teacher dragged to last time; a narrower window gives the message its 340 first.
        ListColumn.Width = new GridLength(Math.Max(ListColumn.MinWidth, main.MailboxListWidth));
        SizeChanged += (_, _) => FitList();
        Loaded += async (_, _) => { await Reload(); listed.TrySetResult(); };
        Closed += (_, _) => ResetTaskPrompt();
    }
    public Task Reload() => Run(() => Refresh());
    // Done once the list first came in: a message opened from a notice waits for it, or the list would stay empty.
    readonly TaskCompletionSource listed = new();
    public Task Listed => listed.Task;
    public Task ShowMessage(string id) => Run(() => OpenDetail(id));
    async Task Refresh(bool more = false)
    {
        if (Api is null || refreshing || detailsOpening>0) return;
        refreshing = true;
        try
        {
            var selected = detail?.Message.Id;
            var selectionVersion=taskPromptVersion;
            var path = $"api/messages?box={box}&q={Uri.EscapeDataString(SearchBox.Text)}&offset={(more ? fetched : 0)}";
            if (FromDate.SelectedDate is { } from) path += $"&from={new DateTimeOffset(from).ToUnixTimeMilliseconds()}";
            if (ToDate.SelectedDate is { } to) path += $"&to={new DateTimeOffset(to.AddDays(1)).ToUnixTimeMilliseconds() - 1}";
            if (personId is not null) path += "&person=" + Uri.EscapeDataString(personId);
            var answer = await Api.Get<MessageItem[]>(path); fetched = (more ? fetched : 0) + answer.Length;
            var rows = answer.Select(Local).Where(r => r.Title.Length > 0).ToList();
            // Every unread message leads the list, also one older than the first hundred.
            if (box == "received" && !more) rows.AddRange((await Api.Get<MessageItem[]>(path.Replace("box=received", "box=unread"))).Select(Local).Where(r => r.Title.Length > 0 && rows.All(x => x.Id != r.Id)));
            if (!more && SearchBox.Text.Trim() is { Length: > 0 } query) rows.AddRange(LocalMatches(query).Where(m => rows.All(r => r.Id != m.Id)));
            // A list refresh started earlier must not clear or replace a message the user just opened.
            if(detailsOpening>0||selectionVersion!=taskPromptVersion||detail?.Message.Id!=selected)return;
            if (!more) all.Clear();
            foreach (var row in rows) if (!all.Any(m => m.Id == row.Id)) all.Add(row with { IsSent = row.SenderId == Api.Session!.User!.Id });
            all.Sort((x, y) => y.CreatedAt.CompareTo(x.CreatedAt));
            foreach (var row in all) if (row.IsUnread) pinned.Add(row.Id);
            Render(selected);
            ListHint.Text = $"{all.Count}개 표시 · 한 번에 100개 조회";
            UpdateMailboxLayout(all.Count == 0);
            MoreMessages.Visibility = answer.Length == 100 ? Visibility.Visible : Visibility.Collapsed;
            if (selected is not null && all.Any(m=>m.Id==selected)) await OpenDetail(selected, markRead: false);
            else if(!more){detail=null;ResetTaskPrompt();DetailBody.Text="";DetailTitle.Text="";FileList.ItemsSource=null;ReceiptList.ItemsSource=null;ReceiptPopup.IsOpen=false;DetailPanel.Visibility=Visibility.Collapsed;EmptyHint.Visibility=Visibility.Visible;}
            ConnectionLabel.Text = "이 PC에 저장된 메시지만 보입니다 · 첨부파일은 업로드 후 30일간 보관됩니다.";
            if (DateTime.UtcNow > noticeUntil) StatusLabel.Text = "";
        }
        finally { refreshing = false; rendering = false; }
    }
    // Once this PC saved a message the server gives only its receipts, so title, preview and search come from the copy here.
    int fetched;
    static string Topic(MessageItem m) => SchoolMessenger.Shared.MessageText.Topic(string.IsNullOrWhiteSpace(m.Title) ? m.Preview : m.Title);
    // Messages that share a topic are one conversation when at least one of them is a reply. The newest is the row;
    // opened, the older ones follow it, indented. A selected message inside a closed conversation opens it.
    // Unread when the list came in: these stay on top, oldest first, until the list is opened again, so a message being
    // read does not jump away under the reader.
    readonly HashSet<string> pinned = [];
    void Render(string? selected)
    {
        var threads = all.GroupBy(Topic).Where(g => g.Count() > 1 && g.Any(m => SchoolMessenger.Shared.MessageText.IsReply(m.Title))).ToDictionary(g => g.Key, g => g.ToList());
        if (selected is not null && all.FirstOrDefault(m => m.Id == selected) is { } chosen && threads.TryGetValue(Topic(chosen), out var holding) && holding[0].Id != selected) openThreads.Add(Topic(chosen));
        rendering = true;
        messages.Clear();
        var shown = new HashSet<string>();
        var ordered = box == "received" ? all.Where(m => pinned.Contains(m.Id)).OrderBy(m => m.CreatedAt).Concat(all.Where(m => !pinned.Contains(m.Id))) : all;
        foreach (var m in ordered)
        {
            var topic = Topic(m);
            if (!threads.TryGetValue(topic, out var thread)) { messages.Add(m); continue; }
            if (!shown.Add(topic)) continue;
            var open = openThreads.Contains(topic);
            messages.Add(thread[0] with { ThreadCount = thread.Count, ThreadOpen = open, ThreadUnread = thread.Any(t => t.IsUnread) });
            if (open) foreach (var older in thread.Skip(1)) messages.Add(older with { InThread = true });
        }
        MessageList.SelectedItem = messages.FirstOrDefault(m => m.Id == selected);
        rendering = false;
    }
    // The check: a message and its reply are one row titled once with "답장:", and opening it shows both.
    internal (int Closed, int Open) VerifyThread(string topic)
    {
        int Rows() => messages.Count(m => Topic(m) == topic);
        var row = messages.First(m => Topic(m) == topic);
        if (row.ThreadCount != 2 || row.DisplayTitle != "답장: " + topic) throw new InvalidOperationException("답장 대화 묶기 표시 실패: " + row.DisplayTitle);
        var closed = Rows(); ToggleThread(new Button { Tag = row }, new RoutedEventArgs(Button.ClickEvent));
        return (closed, Rows());
    }
    async void ToggleThread(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (((FrameworkElement)sender).Tag is not MessageItem row) return;
        var topic = Topic(row);
        if (openThreads.Add(topic)) { Render(detail?.Message.Id); return; }
        openThreads.Remove(topic);
        // Closing the conversation while one of its older messages is open moves the reader to the newest one.
        var inside = detail?.Message.Id is { } open && messages.FirstOrDefault(m => m.Id == open) is { InThread: true };
        Render(inside ? row.Id : detail?.Message.Id);
        if (inside) await Run(() => OpenDetail(row.Id, markRead: false));
    }
    MessageItem Local(MessageItem row) => row.Title.Length == 0 && main.Archive.Load(row.Id) is { } copy ? row with { Title = copy.Message.Title, Preview = SchoolMessenger.Shared.MessageText.Excerpt(copy.Message.Body) } : row;
    IEnumerable<MessageItem> LocalMatches(string query)
    {
        var me = Api!.Session!.User!.Id;
        long from = FromDate.SelectedDate is { } a ? new DateTimeOffset(a).ToUnixTimeMilliseconds() : 0, to = ToDate.SelectedDate is { } b ? new DateTimeOffset(b.AddDays(1)).ToUnixTimeMilliseconds() - 1 : long.MaxValue;
        foreach (var copy in main.Archive.Search(query))
        {
            var m = copy.Message; var mine = copy.Recipients.FirstOrDefault(r => r.Id == me);
            var fits = box switch { "sent" => m.SenderId == me, "conversation" => m.SenderId == personId || copy.Recipients.Any(r => r.Id == personId), "unread" => mine is { ReadAt: null }, _ => mine is not null };
            if (fits && m.CreatedAt >= from && m.CreatedAt <= to)
                yield return new MessageItem(m.Id, m.Title, SchoolMessenger.Shared.MessageText.Excerpt(m.Body), m.CreatedAt, m.SenderName, mine?.ReadAt, copy.Recipients.Length, copy.Recipients.Count(r => r.ReadAt is not null), copy.Attachments.Length, m.SenderId);
        }
    }
    async Task OpenDetail(string id, bool markRead = true)
    {
        if (Api is null) return;
        detailsOpening++;
        try
        {
        ResetTaskPrompt();
        var version = taskPromptVersion;
        var opened = await Api.Get<Detail>($"api/messages/{id}");
        if (version != taskPromptVersion) return;
        if (markRead && opened.Recipients.Any(r => r.Id == Api.Session!.User!.Id && r.ReadAt is null))
        {
            await Api.Send<JsonElement>(HttpMethod.Post, $"api/messages/{id}/read");
            opened = await Api.Get<Detail>($"api/messages/{id}");
        }
        if (version != taskPromptVersion) return;
        // A live refresh of the message already open keeps its 확인 현황 open and brings it up to date; another message closes it.
        var keepReceipts = ReceiptPopup.IsOpen && detail?.Message.Id == id;
        try { detail = main.Archive.Merge(opened); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException) { detail = opened; StatusLabel.Text = "이 PC에 메시지를 저장하지 못했습니다. 디스크 공간과 권한을 확인하세요."; }
        if (detail.Message.Purged) detail = detail with { Message = detail.Message with { Title = "이 PC에 없는 메시지", Body = "메시지는 받은 PC에만 저장됩니다. 이 PC에는 사본이 없어 내용을 볼 수 없습니다." } };
        DetailTitle.Text = SchoolMessenger.Shared.MessageText.Excerpt(SchoolMessenger.Shared.MessageText.Tidy(detail.Message.Title), 200);
        DetailTitle.Visibility = detail.Message.Title == SchoolMessenger.Shared.MessageText.Excerpt(detail.Message.Body, 80) ? Visibility.Collapsed : Visibility.Visible;
        if (!keepReceipts) ReceiptPopup.IsOpen = false;
        DetailMeta.Text = $"{detail.Message.SenderName}   ·   {DateTimeOffset.FromUnixTimeMilliseconds(detail.Message.CreatedAt).ToLocalTime():yyyy.MM.dd HH:mm}";
        DetailAvatar.Content = Avatar.Create(detail.Message.SenderName, 32);
        ReceiptPillText.Text = $"{detail.Recipients.Count(r => r.ReadAt is not null)}/{detail.Recipients.Length}명 확인";
        // Only the sender sees who has read it; the others see who else it went to.
        var mineToTrack = detail.Message.SenderId == Api.Session!.User!.Id;
        ReceiptPill.Visibility = mineToTrack ? Visibility.Visible : Visibility.Collapsed;
        RecipientsButton.Content = $"수신 {detail.Recipients.Length}명"; RecipientsButton.Visibility = mineToTrack ? Visibility.Collapsed : Visibility.Visible;
        if (keepReceipts) ShowReceipts();
        var carried = detail.Attachments.Select(a => a.Id).ToHashSet();
        DetailBody.SetFormattedText(detail.Message.Body, detail.Message.Format, image => carried.Contains(image) ? () => MessagePictures.Load(main, image) : null);
        RecallButton.Visibility=detail.Message.SenderId==Api.Session!.User!.Id?Visibility.Visible:Visibility.Collapsed;
        RecallButton.IsEnabled=detail.Recipients.Any(r=>r.ReadAt is null);
        RecallButton.ToolTip="안 읽은 수신자가 한 명 이상 남아 있으면 회수할 수 있습니다.";
        SubmissionButton.Visibility = detail.SubmissionRequest && main.Feature("tasks") ? Visibility.Visible : Visibility.Collapsed;
        await ShowSurveyLink(detail);
        var index = all.FindIndex(m => m.Id == id);
        if (index >= 0)
        {
            all[index] = all[index] with { ReadAt = detail.Recipients.FirstOrDefault(r => r.Id == Api.Session!.User!.Id)?.ReadAt, ReadCount = detail.Recipients.Count(r => r.ReadAt is not null) };
            Render(id);
        }
        await main.UpdateUnread();
        if (version != taskPromptVersion) return;
        FileList.ItemsSource = detail.Attachments; ShowAttachments();
        EmptyHint.Visibility = Visibility.Collapsed; DetailPanel.Visibility = Visibility.Visible;
        LoadTaskPrompt(id);
        }
        finally{detailsOpening--;}
    }
    // The attachments sit in their own strip under the text, shown while a message with files is open.
    internal void ShowAttachments()
    {
        AttachmentStrip.Visibility = DetailPanel.Visibility == Visibility.Visible && FileList.Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        // When they can be received is said once, for the earliest; 모두 받기 is there from two files that can still be received.
        var files = FileList.ItemsSource as Attachment[] ?? []; var open = files.Where(f => f.Available).ToArray();
        var until = open.Where(f => f.ExpiresAt > 0).Select(f => f.ExpiresAt).DefaultIfEmpty().Min();
        AttachmentHeader.Text = $"첨부파일 {files.Length}개" + (open.Length == 0 && files.Length > 0 ? " · 보관 기간 만료" : until > 0 ? $" · {DateTimeOffset.FromUnixTimeMilliseconds(until).ToLocalTime():yyyy.MM.dd HH:mm}까지 다운로드" : "");
        ReceiveAllButton.Visibility = open.Length >= 2 ? Visibility.Visible : Visibility.Collapsed; ReceiveAllButton.Content = $"모두 받기 ({open.Length})";
        if (DetailPanel.Visibility != Visibility.Visible) ReceiptPopup.IsOpen = false;
    }
    // Who read it: the sender opens it from the read count and sees who read it when, by 전체·확인·미확인; the others
    // open it from "수신 N명" and see the names only. A second click, ✕, Esc or a click outside closes it.
    internal sealed record ReceiptRow(string Name, string Dept, string State, bool Read) { public string Who => Name + " ·" + Dept; }
    string receiptFilter = "all";
    internal void ToggleReceipts(object sender, RoutedEventArgs e)
    {
        if (detail is null) return;
        ReceiptPopup.PlacementTarget = (UIElement)sender; receiptFilter = "all"; ShowReceipts(); ReceiptPopup.IsOpen = true;
    }
    // While it is open the button cannot be hit, so the click that closes it does not open it again.
    void ReceiptsOpened(object? sender, EventArgs e) { ReceiptPill.IsHitTestVisible = RecipientsButton.IsHitTestVisible = false; ReceiptCloseButton.Focus(); }
    void ReceiptsClosed(object? sender, EventArgs e) => ReceiptPill.IsHitTestVisible = RecipientsButton.IsHitTestVisible = true;
    void CloseReceipts(object sender, RoutedEventArgs e) => ReceiptPopup.IsOpen = false;
    internal void FilterReceipts(object sender, RoutedEventArgs e) { receiptFilter = ((FrameworkElement)sender).Uid; ShowReceipts(); }
    void ShowReceipts()
    {
        if (detail is null) return;
        var mine = detail.Message.SenderId == Api!.Session!.User!.Id; var everyone = detail.Recipients; var read = everyone.Count(r => r.ReadAt is not null);
        ReceiptHeader.Text = mine ? "수신자 확인 현황" : $"받은 사람 {everyone.Length}명";
        System.Windows.Automation.AutomationProperties.SetName(ReceiptPanel, ReceiptHeader.Text);
        ReceiptFilters.Visibility = mine ? Visibility.Visible : Visibility.Collapsed;
        ReceiptAllTab.Content = $"전체 {everyone.Length}"; ReceiptReadTab.Content = $"확인 {read}"; ReceiptUnreadTab.Content = $"미확인 {everyone.Length - read}";
        foreach (var tab in new[] { ReceiptAllTab, ReceiptReadTab, ReceiptUnreadTab }) tab.Tag = tab.Uid == receiptFilter ? "selected" : null;
        // Not yet read first, then in the order they read it.
        var shown = mine
            ? everyone.Where(r => receiptFilter switch { "read" => r.ReadAt is not null, "unread" => r.ReadAt is null, _ => true }).OrderBy(r => r.ReadAt is not null).ThenBy(r => r.ReadAt).ThenBy(r => r.Name, StringComparer.CurrentCulture)
            : everyone.OrderBy(r => r.Name, StringComparer.CurrentCulture);
        var rows = shown.Select(r => new ReceiptRow(r.Name, "  " + r.Department, !mine ? "" : r.ReadAt is { } at ? DateTimeOffset.FromUnixTimeMilliseconds(at).ToLocalTime().ToString("MM.dd HH:mm") + " 확인" : "미확인", mine && r.ReadAt is not null)).ToArray();
        ReceiptList.ItemsSource = rows;
        ReceiptEmpty.Text = receiptFilter == "read" ? "아직 아무도 확인하지 않았습니다." : "모두 확인했습니다.";
        ReceiptEmpty.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }
    async Task Run(Func<Task> action)
    {
        try { await action(); }
        catch (Exception error) { StatusLabel.Text = error.Message; }
    }
    async void SelectMessage(object sender, SelectionChangedEventArgs e)
    { if (!rendering && MessageList.SelectedItem is MessageItem item) await Run(() => OpenDetail(item.Id)); }
    async void ChangeBox(object sender, RoutedEventArgs e)
    {
        box = ((System.Windows.Controls.Button)sender).Uid; UpdateTabs(); pinned.Clear();
        BoxTitle.Text = "메시지함";
        detail = null; ResetTaskPrompt(); DetailPanel.Visibility = Visibility.Collapsed; EmptyHint.Visibility = Visibility.Visible;
        await Run(() => Refresh());
    }
    void UpdateTabs()
    {
        foreach (var tab in new[] { ReceivedTab, SentTab })
        {
            tab.Tag = tab.Uid == box ? "selected" : null;
        }
    }
    void UpdateMailboxLayout(bool empty)
    {
        ListRow.Height = empty ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        EmptyRow.Height = empty ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        Grid.SetColumnSpan(ListPane, empty ? 2 : 1);
        ListPane.BorderThickness = empty ? new Thickness(0,0,0,1) : new Thickness(0,0,1,0);
        SearchTools.MaxWidth = empty ? 440 : double.PositiveInfinity;
        SearchTools.HorizontalAlignment = empty ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
        if (empty) SearchTools.Width = 390; else SearchTools.ClearValue(WidthProperty);
        MessageList.Visibility = ListFooter.Visibility = ListSplitter.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        Grid.SetRow(ReaderPane, empty ? 1 : 0);
        Grid.SetColumn(ReaderPane, empty ? 0 : 1);
        Grid.SetColumnSpan(ReaderPane, empty ? 2 : 1);
        var filtered = !string.IsNullOrWhiteSpace(SearchBox.Text) || FromDate.SelectedDate is not null || ToDate.SelectedDate is not null;
        EmptyArt.Content = AdminUi.EmptyArt("MailIcon");
        MailboxEmptyTitle.Text = !empty ? "메시지를 선택하세요" : filtered ? "검색 결과가 없습니다" : box switch
        {
            "sent" => "보낸 메시지가 없습니다",
            "conversation" => "주고받은 메시지가 없습니다",
            _ => "받은 메시지가 없습니다"
        };
        MailboxEmptyDescription.Text = !empty ? "본문과 첨부파일을 확인할 수 있습니다." : filtered
            ? "검색어나 날짜 범위를 바꿔 보세요." : "메시지가 생기면 여기에서 확인할 수 있습니다.";
    }
    void FitList()
    {
        var room = ActualWidth - 340 - 24;
        if (room > ListColumn.MinWidth && ListColumn.ActualWidth > room) ListColumn.Width = new GridLength(room);
    }
    void ListResized(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e) => KeepListWidth();
    internal void KeepListWidth()
    {
        main.MailboxListWidth = Math.Round(ListColumn.ActualWidth);
        try { main.SavePreferences(); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
    async void NewMessage(object sender, RoutedEventArgs e) => await main.WriteMessage();
    async void RefreshClick(object sender, RoutedEventArgs e) => await Run(() => Refresh());
    async void LoadMore(object sender, RoutedEventArgs e) => await Run(() => Refresh(true));
    async void SearchKeyDown(object sender, System.Windows.Input.KeyEventArgs e) { if (e.Key == Key.Enter) await Run(() => Refresh()); }

    // A reply opens with the message it answers below, under who sent it, so everyone can see what it is about.
    async void Reply(object sender, RoutedEventArgs e)
    {
        if (detail is null) return; var (body, look) = Answered();
        await main.WriteMessage(detail.Message.SenderId, SchoolMessenger.Shared.MessageText.ReplyTitle(detail.Message.Title), body: body, forwardFormat: look);
    }
    // A message sent along with a survey (titled "[설문] 제목") leads to that survey: the newest of the sender's surveys with
    // that title that this teacher can see. Nothing is added to the message, so older programs just show the words.
    SurveyItem? linkedSurvey; string? linkedMessage;
    async Task ShowSurveyLink(Detail shown)
    {
        // A live refresh of the same message keeps the button where it is until the new answer comes; another message clears it.
        if (linkedMessage != shown.Message.Id) { linkedSurvey = null; SurveyLinkButton.Visibility = Visibility.Collapsed; }
        linkedMessage = shown.Message.Id;
        if (Api is not { } api || !main.Feature("survey") || !shown.Message.Title.StartsWith(SurveyWindow.AnnouncementPrefix, StringComparison.Ordinal)) return;
        try
        {
            var found = (await api.Get<SurveyItem[]>("api/surveys")).FirstOrDefault(s => s.OwnerId == shown.Message.SenderId && SurveyWindow.Announcement(s.Title) == shown.Message.Title);
            if (detail?.Message.Id != shown.Message.Id) return;
            if (found is null) { linkedSurvey = null; SurveyLinkButton.Visibility = Visibility.Collapsed; return; }
            var mine = found.OwnerId == api.Session!.User!.Id;
            linkedSurvey = found;
            SurveyLinkButton.Content = mine ? "설문 결과 보기" : found.Closed ? "설문 보기 · 마감" : found.Answered ? "내 응답 보기" : "설문 응답하기";
            SurveyLinkButton.Visibility = Visibility.Visible;
        }
        catch (Exception error) when (error is ApiRequestException or System.Net.Http.HttpRequestException or TaskCanceledException or JsonException) { }
    }
    void OpenLinkedSurvey(object sender, RoutedEventArgs e)
    { if (linkedSurvey is { } survey && Api?.Session?.User is { } me) main.OpenSurveyAt(survey.Id, survey.OwnerId == me.Id); }
    // 전체 회신 goes to the sender and everyone it went to, this teacher left out; a long list is confirmed first.
    async void ReplyAll(object sender, RoutedEventArgs e)
    {
        if (detail is null) return; var me = Api!.Session!.User!.Id;
        var everyone = detail.Recipients.Select(r => r.Id).Prepend(detail.Message.SenderId).Where(id => id != me).Distinct().ToArray();
        if (everyone.Length == 0) { Notify("함께 받은 사람이 없습니다. ‘답장’을 쓰세요."); return; }
        if (everyone.Length > ReplyAllAsk && Notice.Show(this, $"전체 회신은 {everyone.Length}명에게 갑니다. 계속할까요?", "전체 회신", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        var (body, look) = Answered();
        // Staff who have since left are not offered by the server, so the window leaves them out.
        await main.WriteMessage(title: SchoolMessenger.Shared.MessageText.ReplyTitle(detail.Message.Title), recipients: everyone, body: body, forwardFormat: look);
    }
    internal const int ReplyAllAsk = 10;
    (string? Body, SchoolMessenger.Contracts.MessageFormat? Look) Answered()
    {
        var m = detail!.Message; if (m.Purged) return (null, null);
        return Quoted("원래 메시지", "보낸 사람: " + m.SenderName, "보낸 시각: " + DateTimeOffset.FromUnixTimeMilliseconds(m.CreatedAt).ToLocalTime().ToString("yyyy.MM.dd HH:mm"), "제목: " + m.Title);
    }
    // Forwarding starts a new message with the original text; attachments stay with the original and are not re-sent.
    async void Forward(object sender, RoutedEventArgs e)
    {
        if (detail is null) return; var m = detail.Message;
        var (body, look) = Quoted("전달한 메시지", "보낸 사람: " + m.SenderName, "제목: " + m.Title);
        await main.WriteMessage(title: SchoolMessenger.Shared.MessageText.ForwardTitle(m.Title), forwardBody: body, forwardFormat: look);
    }
    (string Body, SchoolMessenger.Contracts.MessageFormat? Look) Quoted(string heading, params string[] lines)
    {
        var m = detail!.Message;
        var head = string.Join('\n', new[] { "", "", $"---------- {heading} ----------" }.Concat(lines).Concat(["", ""]));
        // Tables and the look of the text go along; a picture stays with the original like the other attachments.
        var look = m.Format is not null && SchoolMessenger.Contracts.MessageFormatRules.Valid(m.Format, m.Body) ? new SchoolMessenger.Contracts.MessageFormat([new(head), .. m.Format.Runs.Select(r => r with { Image = null })]) : null;
        return (head + m.Body, look);
    }
    async void Recall(object sender,RoutedEventArgs e)
    {
        if(Api is null||detail is null)return;
        var id=detail.Message.Id;
        var prompt="메시지를 회수할까요? 읽은 사람을 포함한 전체 수신자의 메시지함과 첨부 접근에서 제거됩니다. 이미 저장한 사본은 회수할 수 없습니다.";
        if(detail.SubmissionRequest)prompt+="\n연결된 파일 제출 요청도 종료됩니다.";
        if(Notice.Show(this,prompt,"메시지 회수",MessageBoxButton.YesNo)!=MessageBoxResult.Yes)return;
        await Run(async()=>{await Api.Send<JsonElement>(HttpMethod.Post,$"api/messages/{id}/recall");main.Archive.Remove(id);detail=null;DetailBody.Text="";DetailPanel.Visibility=Visibility.Collapsed;EmptyHint.Visibility=Visibility.Visible;await Refresh();Notify("메시지를 회수했습니다.");});
    }
    // Deleting takes the message out of this teacher's mailbox on every PC, with this PC's copy and its pictures.
    // The sender and the other recipients keep theirs; an unread message stays unread for the sender.
    async void DeleteMessage(object sender, RoutedEventArgs e) { if (detail is not null) await Run(() => Delete(detail.Message.Id, true)); }
    async void ListKeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Delete && MessageList.SelectedItem is MessageItem row) { e.Handled = true; await Run(() => Delete(row.Id, true)); } }
    MessageItem? menuRow;
    void KeepSelection(object sender, MouseButtonEventArgs e) => e.Handled = true;
    void RowMenu(object sender, ContextMenuEventArgs e)
    {
        menuRow = (ItemsControl.ContainerFromElement(MessageList, (DependencyObject)e.OriginalSource) as ListBoxItem)?.DataContext as MessageItem;
        if (menuRow is null) e.Handled = true;
    }
    async void DeleteFromMenu(object sender, RoutedEventArgs e) { if (menuRow is { } row) await Run(() => Delete(row.Id, true)); }
    internal async Task Delete(string id, bool ask)
    {
        if (Api is null) return;
        var mine = all.FirstOrDefault(m => m.Id == id)?.SenderId == Api.Session!.User!.Id;
        var prompt = "이 메시지를 내 메시지함에서 삭제할까요?\n\n이 PC와 내 다른 PC에서 모두 지워지고 되돌릴 수 없습니다. " + (mine ? "받은 사람들의 메시지함에서는 지워지지 않습니다. 받은 사람에게서도 없애려면 ‘메시지 회수’를 쓰세요." : "보낸 사람과 다른 받는 사람의 메시지함은 그대로입니다.");
        if (ask && Notice.Show(this, prompt, "메시지 삭제", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        await Api.Send<JsonElement>(HttpMethod.Post, $"api/messages/{id}/delete");
        main.Archive.Remove(id); all.RemoveAll(m => m.Id == id);
        if (detail?.Message.Id == id) { detail = null; ResetTaskPrompt(); DetailBody.Text = ""; DetailPanel.Visibility = Visibility.Collapsed; EmptyHint.Visibility = Visibility.Visible; }
        Render(detail?.Message.Id); UpdateMailboxLayout(all.Count == 0); ListHint.Text = $"{all.Count}개 표시 · 한 번에 100개 조회";
        await main.UpdateUnread();
        Notify("메시지를 삭제했습니다.");
    }
    internal async Task VerifyRecallState()
    {
        var me=Api!.Session!.User!.Id;
        var other=(await Api.Get<UserInfo[]>("api/admin/users")).First(u=>u.Active&&u.Id!=me);
        var saved=await Api.Send<JsonElement>(HttpMethod.Post,"api/messages",new{clientId=Guid.NewGuid().ToString(),title="회수 버튼 상태 검증",body="가상 읽음 상태 검사",recipientIds=new[]{me,other.Id},attachmentIds=Array.Empty<string>(),all=false});
        var id=saved.GetProperty("id").GetString()!;
        await OpenDetail(id);
        if(!RecallButton.IsEnabled||detail!.Recipients.Count(r=>r.ReadAt is not null)!=1)throw new InvalidOperationException("일부 읽음 상태에서 회수 버튼이 활성화되지 않았습니다.");
        using var reader=new Api(Api.Address.AbsoluteUri);await reader.Login(other.Username,Environment.GetEnvironmentVariable("SCHOOL_UI_PASSWORD")!);
        await reader.Get<Detail>("api/messages/"+id);await OpenDetail(id);
        if(RecallButton.IsEnabled)throw new InvalidOperationException("모두 읽은 상태에서 회수 버튼이 활성화되었습니다.");
    }
    void OpenSubmission(object sender, RoutedEventArgs e) { if (detail is not null) new WorkWindow(main, detail.SubmissionRequestId ?? detail.Message.Id).Show(); }
    async void ReceiveAll(object sender, RoutedEventArgs e) { if (detail is not null) await Downloads.ReceiveAll(this, Api, detail.Attachments, Run, Notify); }
    void ShowFolder(object sender, RoutedEventArgs e) => Downloads.ShowFile(((FrameworkElement)sender).Tag as Attachment);
    async void Download(object sender, RoutedEventArgs e)
    {
        var button = (System.Windows.Controls.Button)sender;
        await Downloads.Receive(this, Api, () => button.Tag as Attachment, Run, Notify);
    }
    void DownloadLoaded(object sender, RoutedEventArgs e)
    {
        var button = (System.Windows.Controls.Button)sender;
        Downloads.Wire(button, this, () => Api, () => button.Tag as Attachment, Run, Notify);
    }

}
