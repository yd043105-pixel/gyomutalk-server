using System.Text.Json;
using System.Windows.Input;
using System.Windows;
using System.Windows.Threading;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.AspNetCore.SignalR.Client;

namespace SchoolMessenger.Desktop;

public partial class MainWindow
{
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool SetForegroundWindow(nint window);
    RemoteClient? remote;
    Toast? toast;
    public readonly HashSet<string> MutedRooms = [];
    // Chat rooms pinned to the top of the chat list on this PC, the last pinned first.
    public readonly List<string> PinnedRooms = [];
    readonly Dictionary<string, long> chatSeen = [];
    readonly HashSet<string> knownSurveys = [];
    // The newest unread message, for the notice to name its sender and title.
    MessageItem? latestUnread;
    // What the last notice said, for the screen checks.
    internal string? LastToast { get; private set; }
    public event Action<string>? ChatChanged;
    public event Action<string>? SurveyChanged;
    void ShowToast(string title, string text, string target, string? room = null)
    {
        if (DoNotDisturb.IsChecked) return;
        LastToast = title + "|" + text;
        if (toast is null) { toast = new Toast(); toast.Closed += (_, _) => toast = null; }
        toast.Present(title, text, () => OpenNotification(target, room));
        if (!Quiet.IsChecked) System.Media.SystemSounds.Asterisk.Play();
    }
    void NotifyFeature(string text, string target) => ShowToast(text, "눌러서 확인하세요.", target);
    void OpenNotification(string target, string? room)
    {
        if (Api is null) return;
        if (target == "chat" && Feature("chat"))
        {
            if (room is not null) OpenChatRoom(room); else OpenChatList();
        }
        else if (target == "survey" && Feature("survey")) OpenSurvey();
        else if (target == "timetable") { if (TimetableButton.IsVisible) new TimetableWindow(this, room).Show(); }
        else if (target == "swaps") { if (TimetableButton.IsVisible) new TimetableWindow(this, swapQueue: true).Show(); }
        else if (target == "read" && room is not null) _ = Run(() => OpenReadMessage(room));
        else OpenMailbox("unread");
    }
    // Everything unread in one number: mail and chat together, without rooms set to silent or the room being read right now.
    async Task NotifyUnread(string target, string? room, ChatRoom[]? rooms = null)
    {
        if (Api is null) return;
        await UpdateUnread();
        rooms ??= await Archive.LocalRooms(await Api.Get<ChatRoom[]>("api/chats"));
        var chats = CountChats(rooms);
        foreach (var known in rooms) chatSeen[known.Id] = known.LastAt;
        if (unreadCount + chats == 0) return;
        var goal = target == "message" && unreadCount > 0 || chats == 0 ? "message" : "chat";
        var chatRoom = goal == "chat" ? room ?? rooms.FirstOrDefault(r => r.Unread > 0 && !MutedRooms.Contains(r.Id))?.Id : null;
        var total = $"안 읽은 메시지 {unreadCount + chats}{(unreadCount == 100 ? "+" : "")}개";
        // Who sent what comes first, so the teacher sees at a glance whether it can wait: the newest message's sender and
        // title, or the chat room's name. Chat lines themselves stay off the screen, which may be on a classroom projector.
        var heading = goal == "message" && latestUnread is { } newest
            ? newest.SenderName + " · " + (Archive.Load(newest.Id)?.Message.Title is { Length: > 0 } title ? title : newest.Title is { Length: > 0 } listed ? listed : "새 메시지")
            : goal == "chat" && rooms.FirstOrDefault(r => r.Id == chatRoom) is { } chat ? chat.Display + " · 새 채팅" : total;
        heading = SchoolMessenger.Shared.MessageText.Excerpt(SchoolMessenger.Shared.MessageText.Tidy(heading), 70);
        ShowToast(heading, heading == total ? $"업무 메시지 {unreadCount}{(unreadCount == 100 ? "+" : "")} · 채팅 {chats}" : $"{total} · 업무 {unreadCount}{(unreadCount == 100 ? "+" : "")} · 채팅 {chats}", goal, chatRoom);
    }
    internal bool Reading(string room) => SessionWindows.OfType<ChatWindow>().Any(w => w.IsActive && w.RoomId == room);
    public bool Live => hub?.State == HubConnectionState.Connected;
    // Chat lines pushed by the server: gathered for a moment so a burst draws once, then added to the open windows.
    readonly Dictionary<string, DateTime> chatPushedAt = [];
    readonly List<(string Room, ChatEntry Entry)> arriving = [];
    readonly Dictionary<string, DispatcherTimer> keepTimers = [];
    DispatcherTimer? arrivalTimer;
    void ChatArriving(string room, JsonElement raw)
    {
        if (Api is null || raw.Deserialize<ChatEntry>(Api.JsonOptions) is not { } entry) return;
        chatPushedAt[room] = DateTime.UtcNow; arriving.Add((room, entry));
        arrivalTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(120), DispatcherPriority.Normal, (_, _) => { arrivalTimer!.Stop(); FlushArrivals(); }, Dispatcher);
        if (!arrivalTimer.IsEnabled) arrivalTimer.Start();
    }
    void FlushArrivals()
    {
        if (Api is null) { arriving.Clear(); return; }
        var me = Api.Session?.User?.Id;
        foreach (var group in arriving.GroupBy(a => a.Room).ToArray())
        {
            var added = Archive.Append(group.Key, group.Select(a => a.Entry));
            if (added.Length == 0) continue;
            ChatArrived(group.Key, added);
            if (added.Any(e => e.SenderId != me) && Feature("chat") && !MutedRooms.Contains(group.Key) && !Reading(group.Key)) _ = Run(() => NotifyChat(group.Key));
            KeepChatSoon(group.Key);
        }
        arriving.Clear();
    }
    void ChatArrived(string room, ChatEntry[] entries) { foreach (var window in SessionWindows.OfType<ChatWindow>().ToArray()) window.Arrived(room, entries); }
    internal void ChatRead(string room) { foreach (var window in SessionWindows.OfType<ChatWindow>().ToArray()) window.ReadElsewhere(room); RefreshBadges("chat"); }
    // The room is saved on this PC and the server told so at most once every two seconds while people keep talking;
    // anything a push missed turns up here and is shown too.
    void KeepChatSoon(string room)
    {
        if (!keepTimers.TryGetValue(room, out var timer))
            keepTimers[room] = timer = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, async (_, _) =>
            {
                keepTimers[room].Stop(); if (Api is null) return;
                try { var missed = await Archive.KeepRoom(room); if (missed.Length > 0) ChatArrived(room, missed); } catch (Exception error) when (error is ApiRequestException or HttpRequestException or IOException) { }
            }, Dispatcher);
        if (!timer.IsEnabled) timer.Start();
    }
    async Task NotifyChat(string id)
    {
        if (Api is null) return;
        var rooms = await Archive.LocalRooms(await Api.Get<ChatRoom[]>("api/chats")); CountChats(rooms);
        // Someone leaving or a room being made changes nothing to read; only a newer message from someone else does.
        if (rooms.FirstOrDefault(r => r.Id == id) is not { Unread: > 0 } room || room.LastAt <= chatSeen.GetValueOrDefault(id)) { foreach (var known in rooms) chatSeen[known.Id] = known.LastAt; return; }
        if (MutedRooms.Contains(id) || Reading(id)) { chatSeen[id] = room.LastAt; return; }
        await NotifyUnread("chat", id, rooms);
    }
    // Several changed days arrive together when a weekly file goes up, so they share one notice.
    async Task NotifyTimetable()
    {
        var source=Api;
        if (source is null || !await RefreshTimetableAvailability()) return;
        SchoolMessenger.Contracts.TimetableNotice[] notices;
        try { notices=await source.Get<SchoolMessenger.Contracts.TimetableNotice[]>("api/timetable/notices"); }
        catch(ApiRequestException e) when(e.StatusCode==System.Net.HttpStatusCode.Forbidden) { await RefreshTimetableAvailability(); return; }
        if(source!=Api||TimetableButton.Visibility!=Visibility.Visible)return;
        var fresh=notices.Where(n => knownTimetables.Add(n.Revision) && n.ReadAt is null).OrderBy(n => n.Date, StringComparer.Ordinal).ToArray();
        foreach (var window in SessionWindows.OfType<TimetableWindow>().ToArray()) await window.Refresh();
        if (fresh.Length > 0) ShowToast(fresh.Length == 1 ? "시간표가 변경되었습니다" : $"시간표 변경 {fresh.Length}건", fresh[0].Title, "timetable", fresh[0].Date);
    }
    // Menus the school's administrator switched off; an older server has no such list and shows everything.
    HashSet<string> featuresOff = [];
    public bool Feature(string name) => !featuresOff.Contains(name);
    bool courseDuty;
    async Task RefreshFeatures()
    {
        var source=Api;if(source is null)return;
        Dictionary<string,bool>? map=null;
        try { map=await source.Get<Dictionary<string,bool>>("api/features"); }
        catch(ApiRequestException e) when(e.StatusCode==System.Net.HttpStatusCode.NotFound) { }
        if(source!=Api)return;
        featuresOff=map?.Where(f=>!f.Value).Select(f=>f.Key).ToHashSet()??[];
        // 특별활동 신청 shows only for its duty. Servers before it, and servers of the earlier 수강신청, have no such route.
        var courses=false;
        try { courses=(await source.Get<JsonElement>("api/activities/access")).GetProperty("manager").GetBoolean(); }
        catch(ApiRequestException e) when(e.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Forbidden) { }
        if(source!=Api)return;
        courseDuty=courses;
        ShowFeatures(); RefreshBadges();
        foreach(var window in SessionWindows)
        {
            var open=window switch{CourseWindow=>courseDuty,ChatWindow=>Feature("chat"),SurveyWindow=>Feature("survey"),WorkWindow=>Feature("tasks"),OfficeWindow{Administrative:false}=>Feature("calendar")||Feature("rooms"),_=>true};
            if(!open)window.Close();
        }
        await RefreshTimetableAvailability();
    }
    void ShowFeatures()
    {
        Visibility Shown(bool on)=>on?Visibility.Visible:Visibility.Collapsed;
        ChatButton.Visibility=Shown(Feature("chat"));WorkButton.Visibility=Shown(Feature("tasks"));SurveyButton.Visibility=Shown(Feature("survey"));
        OfficeButton.Visibility=Shown(Feature("calendar")||Feature("rooms"));CourseButton.Visibility=Shown(courseDuty&&Feature("courses"));AiMenu.Visibility=Shown(Feature("ai"));
        var office=Feature("calendar")&&Feature("rooms")?"학사일정 · 특별실 예약":Feature("rooms")?"특별실 예약":"학사일정";
        OfficeButton.ToolTip=office;System.Windows.Automation.AutomationProperties.SetName(OfficeButton,office);
    }
    int timetableAvailabilityRequest;
    async Task<bool> RefreshTimetableAvailability()
    {
        var source=Api;if(source is null)return false;
        var request=++timetableAvailabilityRequest;
        var enabled=true; // Older school servers have no toggle and always show the timetable.
        try { enabled=(await source.Get<JsonElement>("api/timetable/status")).GetProperty("enabled").GetBoolean(); }
        catch(ApiRequestException e) when(e.StatusCode==System.Net.HttpStatusCode.NotFound) { }
        if(source!=Api||request!=timetableAvailabilityRequest)return false;
        TimetableButton.Visibility=enabled?Visibility.Visible:Visibility.Collapsed;
        if(!enabled)foreach(var window in SessionWindows.OfType<TimetableWindow>().ToArray())window.Close();
        return enabled;
    }
    async Task NotifySurvey(string id)
    {
        if (Api is null) return;
        var survey = (await Api.Get<SurveyItem[]>("api/surveys")).FirstOrDefault(s => s.Id == id);
        if (survey is { Anonymous: true } && survey.OwnerId == Api.Session!.User!.Id) await Archive.KeepBallots(await Api.Get<SurveyResults>($"api/surveys/{id}/results"), id);
        if (survey is { Target: true, Answered: false, Closed: false } && survey.OwnerId != Api.Session!.User!.Id && knownSurveys.Add(id)) NotifyFeature("새 설문이 도착했습니다.", "survey");
    }
    void OpenChatClick(object sender, RoutedEventArgs e) => OpenChat();
    void OpenSurveyClick(object sender, RoutedEventArgs e) => OpenSurvey();
    void OpenWorkClick(object sender, RoutedEventArgs e) { if (Api is not null && Feature("tasks")) new WorkWindow(this).Show(); }
    void OpenTimetableClick(object sender,RoutedEventArgs e){if(Api is not null&&TimetableButton.IsVisible)new TimetableWindow(this).Show();}
    void OpenChat(string[]? ids = null)
    {
        if (Api is null || !Feature("chat")) return;
        var selected = ids ?? [];
        var valid = selected.Where(id => id != Api.Session!.User!.Id).ToArray();
        if (ids is not null && valid.Length == 0) { StatusLabel.Text = "다른 교직원을 선택하세요."; return; }
        if (valid.Length == 0) { OpenChatList(); return; }
        // Chatting with someone from the roster opens that conversation straight away (the existing one with the same person).
        _ = Run(async () => OpenChatRoom((await Api.Send<JsonElement>(HttpMethod.Post, "api/chats", new { memberIds = valid, name = "" })).GetProperty("id").GetString()!));
    }
    // The chat list is one window: opening it again brings it forward.
    void OpenChatList()
    {
        if (SessionWindows.OfType<ChatWindow>().FirstOrDefault(w => !w.Single) is { } open) { Bring(open); return; }
        new ChatWindow(this, people).Show();
    }
    // Each room has one window; opening a room that is open brings its window forward.
    public void OpenChatRoom(string room)
    {
        if (Api is null || !Feature("chat")) return;
        if (SessionWindows.OfType<ChatWindow>().FirstOrDefault(w => w.Single && w.RoomId == room) is { } open) { Bring(open); return; }
        new ChatWindow(this, people, null, room).Show();
    }
    static void Bring(Window window) { if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal; window.Activate(); }
    // A room read, left or pinned elsewhere shows at once in the other chat windows (lists only, when a room window read it).
    public void RefreshChatWindows(bool lists = false)
    { foreach (var window in SessionWindows.OfType<ChatWindow>().Where(w => !lists || !w.Single).ToArray()) _ = window.Refresh(); }
    void OpenSurvey(string[]? ids = null) { if (Api is not null && Feature("survey")) new SurveyWindow(this, people, ids).Show(); }
    // From a message sent with a survey: that survey, in 보낸 설문 for the one who made it.
    internal void OpenSurveyAt(string id, bool mine) { if (Api is null || !Feature("survey")) return; var survey = new SurveyWindow(this, people); survey.Select(id, mine); survey.Show(); }
    Task RequestRemote(string person, bool shareMine)
    { remote ??= new RemoteClient(this); return remote.Request(person, shareMine); }
    // Esc closes an empty window, asks before losing what was typed, and leaves the roster and an open drop-down's window alone.
    async Task VerifyEscape(ChatWindow chat)
    {
        static void Esc(Window window)
        {
            var source = PresentationSource.FromVisual(window)!;
            foreach (var routed in new[] { Keyboard.PreviewKeyDownEvent, Keyboard.KeyDownEvent })
            { var e = new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, Key.Escape) { RoutedEvent = routed }; window.RaiseEvent(e); if (e.Handled) break; }
        }
        var asked = 0; var answer = false; EscClose.Asking = _ => { asked++; return answer; };
        try
        {
            chat.BodyBox.Text = "쓰던 글"; Esc(chat);
            if (asked != 1 || !chat.IsVisible) throw new InvalidOperationException("채팅을 쓰다가 Esc를 누르면 묻지 않고 닫힘");
            chat.BodyBox.Clear();
            chat.LookPopup.IsOpen = true; Esc(chat);
            if (chat.LookPopup.IsOpen || !chat.IsVisible) throw new InvalidOperationException("Esc가 열린 투명도 칸보다 창을 먼저 닫음");
            var survey = new SurveyWindow(this, people); survey.Show(); survey.NewSurveyForVerification(); survey.UpdateLayout(); survey.TitleBox.Text = "설문 제목"; Esc(survey);
            if (asked != 2 || !survey.IsVisible) throw new InvalidOperationException("설문을 만들다가 Esc를 누르면 묻지 않고 닫힘");
            answer = true; Esc(survey); if (survey.IsVisible) throw new InvalidOperationException("닫겠다고 해도 설문 창이 남음");
            asked = 0;
            foreach (var window in new Window[] { new MailboxWindow(this), new ComposeWindow(this, people, null, null), new SurveyWindow(this, people), new WorkWindow(this), new OfficeWindow(this), new ChatWindow(this, people), new AppearanceWindow(this), new AiWindow(this), new RecipientWindow(this, people, false) })
            {
                window.Show(); await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Background); Esc(window);
                if (window.IsVisible || asked > 0) throw new InvalidOperationException("Esc로 닫히지 않는 창: " + window.GetType().Name);
            }
            Esc(this); if (!IsVisible) throw new InvalidOperationException("조직도 창이 Esc로 닫힘");
            var administration = new OfficeWindow(this, true); if (!EscClose.Excluded(administration)) throw new InvalidOperationException("관리 화면이 Esc로 닫힘"); administration.Close();
        }
        finally { EscClose.Asking = null; }
    }
    async Task VerifyFeatureUi(string directory)
    {
        var other = people.First(p => p.Id != Api!.Session!.User!.Id);
        var work = new WorkWindow(this); work.Show(); await work.Verify(); SavePreview(work, Path.Combine(directory, "tasks-preview.png"));
        var collection = new ComposeWindow(this, people, other.Id, "학급별 체험학습 인솔 명단 제출"); collection.Show(); collection.BodyBox.Text = "학급별 인솔 명단을 제출해 주세요."; collection.CollectFiles.IsChecked = true; collection.SubmissionDate.SelectedDate = DateTime.Today.AddDays(7);
        collection.SendButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        JsonElement[] collectionRequests = [];
        for (var i = 0; i < 100; i++) { collectionRequests = await Api!.Get<JsonElement[]>("api/submission-requests"); if (collectionRequests.Any(r => r.GetProperty("title").GetString() == "학급별 체험학습 인솔 명단 제출")) break; await Task.Delay(50); }
        var collectionId = collectionRequests.FirstOrDefault(r => r.GetProperty("title").GetString() == "학급별 체험학습 인솔 명단 제출");
        if (collectionId.ValueKind == JsonValueKind.Undefined) throw new InvalidOperationException("Windows 쪽지 제출 요청 생성 실패");
        await work.Submission(Environment.GetEnvironmentVariable("YY_SUBMISSION_PREVIEW_ID")??collectionId.GetProperty("id").GetString()!); SavePreview(work, Path.Combine(directory, "submissions-preview.png")); work.Close();
        // The list opens the new room in its own window; the conversation is checked there.
        var chatList = new ChatWindow(this, people); chatList.Show();
        var createdRoom = await chatList.CreateRoom([other.Id], "1학년 담임 협의");
        var chat = SessionWindows.OfType<ChatWindow>().FirstOrDefault(w => w.Single && w.RoomId == createdRoom) ?? throw new InvalidOperationException("채팅 목록에서 만든 대화방이 따로 열리지 않음");
        for (var i = 0; i < 30 && chat.RoomTitle.Text == "대화방을 선택하세요"; i++) await Task.Delay(50);
        await chatList.ShowRoom(createdRoom);
        if (SessionWindows.OfType<ChatWindow>().Count(w => w.Single && w.RoomId == createdRoom) != 1) throw new InvalidOperationException("같은 대화방이 창 두 개로 열림");
        await chatList.SetPinned(createdRoom, true);
        if ((chatList.Rooms.Items[0] as ChatRoom)?.Id != createdRoom || !((ChatRoom)chatList.Rooms.Items[0]).Pinned) throw new InvalidOperationException("고정한 대화방이 목록 맨 위에 오지 않음");
        if (JsonSerializer.Deserialize<Preferences>(File.ReadAllText(Path.Combine(LocalDirectory, "preferences.json")))!.PinnedRooms?.Contains(createdRoom) != true) throw new InvalidOperationException("대화방 고정 저장 실패");
        SavePreview(chatList, Path.Combine(directory, "chat-list-preview.png"));
        await chatList.SetPinned(createdRoom, false);
        // The box stays usable while a line goes out, so the next one can be typed right after Enter.
        var boxDisabled = false; chat.BodyBox.IsEnabledChanged += (_, _) => { if (!chat.BodyBox.IsEnabled) boxDisabled = true; };
        chat.BodyBox.Text = "내일 조회 때 체험학습 안내문을 같이 나눠 주세요."; await chat.SendMessage();
        if (boxDisabled || chat.BodyBox.IsReadOnly || chat.BodyBox.Text.Length != 0) throw new InvalidOperationException("채팅 전송 중 입력 칸이 막혀 다음 글을 바로 쓸 수 없음");
        var capture = new System.Windows.Media.Imaging.WriteableBitmap(40, 30, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null);
        var pasted = new DataObject(); pasted.SetImage(capture);
        if (!await chat.VerifyPaste(pasted)) throw new InvalidOperationException("붙여넣은 사진이 채팅 첨부로 들어가지 않음");
        // The sent line comes back over the realtime connection (ChatEntry) and is added without the room being fetched again.
        for (var i = 0; i < 50 && !Archive.ChatEntries(chat.RoomId!).Any(m => m.Body.Contains("체험학습 안내문")); i++) await Task.Delay(100);
        if (!Archive.ChatEntries(chat.RoomId!).Any(m => m.Body.Contains("체험학습 안내문"))) throw new InvalidOperationException("채팅 UI 전송 실패");
        if (!chat.Shows("체험학습 안내문")) throw new InvalidOperationException("보낸 채팅이 대화 창에 덧붙지 않음");
        // Saved here and confirmed to the server within a few seconds of arriving, a burst at once.
        var unsaved = -1; for (var i = 0; i < 60 && unsaved != 0; i++) { unsaved = (await Api!.Get<ChatEntry[]>($"api/chats/{chat.RoomId}/messages")).Length; if (unsaved != 0) await Task.Delay(100); }
        if (unsaved != 0) throw new InvalidOperationException("이 PC가 저장한 채팅을 서버가 다시 내줌");
        if (!await chat.VerifyPictureLine(SamplePicture())) throw new InvalidOperationException("채팅으로 보낸 사진이 대화 줄에 보이지 않음");
        await chat.VerifyPictureOnly(SamplePicture()); chat.UpdateLayout();
        SavePreview(chat, Path.Combine(directory, "chat-preview.png"));
        var large = await chat.VerifyLargeView(); SavePreview(large, Path.Combine(directory, "chat-picture-large-preview.png")); large.Close();
        var plan = Path.Combine(directory, "체험학습 안내문.txt"); File.WriteAllText(plan, "가상 안내문"); await chat.VerifyFileLine(plan, "안내문 파일도 같이 보냅니다."); File.Delete(plan);
        SavePreview(chat, Path.Combine(directory, "chat-file-preview.png"));
        chat.VerifyLook(); await VerifyEscape(chat);
        await chatList.VerifyDoubleClick(createdRoom); chat = SessionWindows.OfType<ChatWindow>().Single(w => w.Single && w.RoomId == createdRoom);
        for (var i = 0; i < 30 && chat.RoomTitle.Text == "대화방을 선택하세요"; i++) await Task.Delay(50);
        if (Archive.Search("이 문구는 어디에도 없습니다").Any()) throw new InvalidOperationException("메시지 검색 결과 오류");
        var askingFor = (await Api.Send<JsonElement>(HttpMethod.Post, "api/messages", new { clientId = Guid.NewGuid().ToString(), title = "검증", body = "다음 주 수요일까지 명단을 제출해 주세요.", recipientIds = new[] { Api.Session!.User!.Id }, attachmentIds = Array.Empty<string>(), all = false })).GetProperty("id").GetString()!;
        Archive.Save(await Api.Get<Detail>("api/messages/" + askingFor + "?peek=true"));
        if (Archive.Suggestions(askingFor).Length != 0) throw new InvalidOperationException("내가 보낸 메시지를 할 일 후보로 추천");
        var waiting = Path.Combine(directory, "waiting-file.txt"); File.WriteAllText(waiting, "synthetic");
        async Task Gone(string id) { try { await Api.Send<JsonElement>(HttpMethod.Delete, $"api/attachments/{id}"); } catch (ApiRequestException error) when ((int)error.StatusCode == 404) { return; } throw new InvalidOperationException("대기 목록에서 뺀 파일이 서버에 남음"); }
        await Gone(await chat.VerifyTakeBack(waiting));
        var writing = new ComposeWindow(this, people, other.Id, "파일 빼기 확인"); writing.Show(); await Gone(await writing.VerifyTakeBack(waiting)); File.Delete(waiting);
        var named = new ComposeWindow(this, people, null, null); named.Show(); named.VerifyRecipientInput(other); named.UpdateLayout(); await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Render); SavePreview(named, Path.Combine(directory, "compose-recipient-input-preview.png")); named.Close();
        var verifiedRoom = chat.RoomId!;
        await Api.Send<JsonElement>(HttpMethod.Post, $"api/chats/{verifiedRoom}/name", new { name = "내 이름표" }); await chat.ShowRoom(verifiedRoom);
        if (chat.RoomTitle.Text != "내 이름표") throw new InvalidOperationException("대화방 이름 바꾸기 표시 실패");
        await Api.Send<JsonElement>(HttpMethod.Post, $"api/chats/{verifiedRoom}/name", new { name = "" });
        toast?.Close(); var wasQuiet = DoNotDisturb.IsChecked; DoNotDisturb.IsChecked = true; ShowToast("검증", "방해 금지", "chat");
        if (toast is not null) throw new InvalidOperationException("방해 금지 중 알림 표시");
        DoNotDisturb.IsChecked = false; var soundOff = Quiet.IsChecked; Quiet.IsChecked = true; ShowToast("안 읽은 메시지 3개", "업무 메시지 2 · 채팅 1", "chat");
        if (toast is null) throw new InvalidOperationException("우측 하단 알림 표시 실패");
        await Task.Delay(100); SavePreview(toast, Path.Combine(directory, "toast-preview.png")); toast.Close();
        // 반려 asks for an optional reason in the same step.
        var turnDown = TimetableWindow.RejectionDialog(this, "가상교사", out var reasonBox); turnDown.Show(); reasonBox.Text = "그날 학년 행사가 있습니다"; turnDown.UpdateLayout();
        await Task.Delay(100); SavePreview(turnDown, Path.Combine(directory, "swap-reject-preview.png")); turnDown.Close();
        DoNotDisturb.IsChecked = wasQuiet; Quiet.IsChecked = soundOff;
        MutedRooms.Add(verifiedRoom); SavePreferences();
        if (JsonSerializer.Deserialize<Preferences>(File.ReadAllText(Path.Combine(LocalDirectory, "preferences.json")))!.MutedRooms?.Contains(verifiedRoom) != true) throw new InvalidOperationException("방 알림 끄기 저장 실패");
        MutedRooms.Remove(verifiedRoom); SavePreferences();
        chat.Close(); chatList.Close();
        var survey = new SurveyWindow(this, people, [Api.Session!.User!.Id]); survey.Show();
        survey.TitleBox.Text = "교무회의 시간 조사"; survey.DescriptionBox.Text = "회의 시간을 선택해 주세요.";
        survey.QuestionsPanel.Children.Clear(); survey.ResetQuestionsForVerification();
        survey.AddQuestion("가능한 회의 시간", "choice", ["15시", "16시"]); survey.AddQuestion("추가 의견", "text");
        // Choices are a box each (the first question's are checked; the 주관식 one keeps hidden ones): Enter in one starts the next below it, ✕ stays off while only two are left, empty boxes are left out.
        survey.UpdateLayout();
        TextBox[] Choices() => Descendants<TextBox>(survey.QuestionsPanel.Children[0]).Where(box => System.Windows.Automation.AutomationProperties.GetName(box).StartsWith("선택지 ")).ToArray();
        if (Choices().Length != 2 || Descendants<Button>(survey.QuestionsPanel.Children[0]).Any(b => System.Windows.Automation.AutomationProperties.GetName(b).EndsWith("지우기") && b.IsEnabled)) throw new InvalidOperationException("선택지 칸 시작 상태 오류");
        var last = Choices()[1]; last.Focus();
        last.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(last), 0, Key.Enter) { RoutedEvent = Keyboard.PreviewKeyDownEvent }); survey.UpdateLayout();
        if (Choices().Length != 3 || !Choices()[2].IsKeyboardFocused) throw new InvalidOperationException("Enter로 다음 선택지 추가 실패");
        await survey.CreateSurvey();
        var created = (await Api.Get<SurveyItem[]>("api/surveys")).First(s => s.Title == "교무회의 시간 조사");
        if ((await Api.Get<SurveyDetail>($"api/surveys/{created.Id}")).Questions[0].Options.Length != 2) throw new InvalidOperationException("빈 선택지가 설문에 들어감");
        // Sent with a message to the same people; the message's button opens that survey (its results, for the one who made it).
        var announcement = SurveyWindow.Announcement("교무회의 시간 조사");
        var announced = (await Api.Get<MessageItem[]>("api/messages?box=received")).FirstOrDefault(m => m.Title == announcement || Archive.Load(m.Id)?.Message.Title == announcement) ?? throw new InvalidOperationException("설문 알림 메시지가 가지 않음");
        if (!survey.Feedback.Text.Contains("알림 메시지")) throw new InvalidOperationException("설문 알림 안내 문구 오류");
        var letter = new MailboxWindow(this); letter.Show(); await letter.ShowMessage(announced.Id);
        if (letter.SurveyLinkButton.Visibility != Visibility.Visible || letter.SurveyLinkButton.Content as string != "설문 결과 보기") throw new InvalidOperationException("메시지의 설문 버튼 실패");
        await Task.Delay(50); SavePreview(letter, Path.Combine(directory, "survey-message-preview.png")); letter.Close();
        // People ticked in the 조직도 are who a right-clicked 설문 보내기 goes to.
        var ticked = people.First(); selectedPeople.Add(ticked.Id);
        if (!PersonMenu(ticked).Items.OfType<MenuItem>().Any(item => item.Header as string == "설문 보내기 · 선택 1명")) throw new InvalidOperationException("체크한 사람 설문 메뉴 실패");
        selectedPeople.Remove(ticked.Id);
        await survey.ShowSurvey(created.Id); await survey.SubmitAnswers(["15시", "회의 자료를 미리 공유해 주세요."]);
        var result = await Api.Get<SurveyResults>($"api/surveys/{created.Id}/results");
        if (result.Responses.Length != 1 || result.Responses[0].Answers[0] != "15시") throw new InvalidOperationException("설문 UI 응답 실패");
        await Task.Delay(150); await survey.Reload();
        if ((survey.SurveyList.SelectedItem as SurveyItem)?.Id != created.Id) throw new InvalidOperationException("설문 알림 갱신 시 선택 상태 유지 실패");
        var formula = result with { Responses = [result.Responses[0] with { Answers = ["=1+1", "쉼표, 줄바꿈\n검증"] }] };
        if (!SurveyWindow.Csv(formula).Contains("'=1+1")) throw new InvalidOperationException("CSV 수식 차단 실패");
        survey.Tabs.SelectedIndex = 0; await Task.Delay(50); SavePreview(survey, Path.Combine(directory, "survey-preview.png")); survey.Tabs.SelectedIndex = 1; await Task.Delay(50); SavePreview(survey, Path.Combine(directory, "survey-results-preview.png"));
        // Forty people answered: the mouse wheel over a name moves the results down to the end, and each choice and 미응답 shows its own people.
        var restore = (survey.Width, survey.Height); survey.Width = survey.MinWidth; survey.Height = survey.MinHeight;
        var many = result with { Responses = Enumerable.Range(1, 40).Select(n => new SurveyResponse("r" + n, $"가상교사{n:00}", "가상부서", [n % 3 == 0 ? "16시" : "15시", ""], 0)).ToArray() };
        survey.ShowResults(many, [people[0].Id, "x-unknown"]); survey.UpdateLayout();
        DependencyObject up = survey.ResultsPanel; while (up is not ScrollViewer and not null) up = VisualTreeHelper.GetParent(up);
        var scroller = up as ScrollViewer ?? throw new InvalidOperationException("설문 결과 스크롤 없음");
        if (scroller.ScrollableHeight <= 0) throw new InvalidOperationException("설문 결과가 길어도 스크롤되지 않음");
        var aName = Descendants<TextBlock>(survey.ResultsPanel).First(t => t.Text.StartsWith("가상교사05"));
        for (var turn = 0; turn < 60 && scroller.VerticalOffset < scroller.ScrollableHeight; turn++) { aName.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120) { RoutedEvent = UIElement.MouseWheelEvent }); survey.UpdateLayout(); }
        if (scroller.VerticalOffset < scroller.ScrollableHeight) throw new InvalidOperationException("마우스 휠로 설문 결과 끝까지 내려가지 않음");
        Button Chip(string name) => Descendants<Button>(survey.ResultsPanel).FirstOrDefault(b => System.Windows.Automation.AutomationProperties.GetName(b) == name) ?? throw new InvalidOperationException("설문 결과 칸 없음: " + name);
        Chip("16시 13").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); survey.UpdateLayout();
        var shown = Descendants<TextBlock>(survey.ResultsPanel).Where(t => t.Text.StartsWith("가상교사")).ToArray();
        if (shown.Length != 13 || shown.Any(t => t.Text.Contains(':'))) throw new InvalidOperationException("선택지별 응답자 보기 실패");
        Chip("미응답 2").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); survey.UpdateLayout();
        if (!Descendants<TextBlock>(survey.ResultsPanel).Any(t => t.Text == $"{people[0].Name} · {people[0].Department}") || !Descendants<TextBlock>(survey.ResultsPanel).Any(t => t.Text == "목록에 없는 교직원")) throw new InvalidOperationException("미응답자 보기 실패");
        scroller.ScrollToTop(); Chip("16시 13").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); survey.UpdateLayout();
        await Task.Delay(50); SavePreview(survey, Path.Combine(directory, "survey-results-groups-preview.png"));
        survey.Width = restore.Width; survey.Height = restore.Height;
        survey.TitleBox.Text = "익명 만족도 조사"; survey.AnonymousBox.IsChecked = true; survey.ResetQuestionsForVerification(); survey.QuestionsPanel.Children.Clear();
        survey.AddQuestion("만족도", "choice", ["좋음", "보통"]); survey.AddQuestion("의견", "text");
        survey.NewSurveyForVerification(); await Task.Delay(50); SavePreview(survey, Path.Combine(directory, "survey-new-preview.png"));
        await survey.CreateSurvey();
        var nameless = (await Api.Get<SurveyItem[]>("api/surveys")).First(s => s.Title == "익명 만족도 조사");
        if (!nameless.Anonymous || survey.AnonymousBox.IsChecked == true) throw new InvalidOperationException("익명 설문 생성 실패");
        await survey.ShowSurvey(nameless.Id); await survey.SubmitAnswers(["좋음", "익명 의견입니다."]);
        var namelessDetail = await Api.Get<SurveyDetail>($"api/surveys/{nameless.Id}");
        if (namelessDetail.CanAnswer || !namelessDetail.Answered || namelessDetail.Answers is not null) throw new InvalidOperationException("익명 응답 상태 실패");
        var namelessResult = await Archive.KeepBallots(await Api.Get<SurveyResults>($"api/surveys/{nameless.Id}/results"), nameless.Id);
        if ((await Api.Get<SurveyResults>($"api/surveys/{nameless.Id}/results")).Responses.Length != 0) throw new InvalidOperationException("익명 응답이 서버에 남음");
        if (!namelessResult.Anonymous || namelessResult.Responses[0].Name.Length > 0 || SurveyWindow.Csv(namelessResult).Contains("이름") || !SurveyWindow.Csv(namelessResult).Contains("익명 의견입니다.")) throw new InvalidOperationException("익명 결과 또는 CSV 실패");
        survey.Tabs.SelectedIndex = 1; await Task.Delay(50); SavePreview(survey, Path.Combine(directory, "survey-anonymous-preview.png")); survey.Close();
        var frame = RemoteDesktop.Capture(); if (frame.Length > 262144 || !RemoteDesktop.ValidFrame(frame) || RemoteDesktop.InputSize != 40) throw new InvalidOperationException("원격 화면 또는 Windows 입력 구조 검증 실패");
        await VerifyPeerSecurity(frame);
        var preview = new RemoteClient(this);
        var window = new RemoteWindow(this, preview); window.Show(); window.Heading.Text = "원격 지원 화면 캡처 검증"; window.ScreenBorder.Visibility = Visibility.Visible; window.Frame(frame);
        SavePreview(window, Path.Combine(directory, "remote-preview.png")); window.Finish("검증 완료"); await preview.DisposeAsync();
        using var secondApi = new Api(Api.Address.ToString());
        await secondApi.Login("bob", Environment.GetEnvironmentVariable("SCHOOL_UI_PASSWORD")!);
        await using var sharing = new RemoteClient(this, secondApi); await sharing.Connect();
        await remote!.Request(secondApi.Session!.User!.Id, false);
        for (var i = 0; i < 60 && sharing.Offer is null; i++) await Task.Delay(50);
        if (sharing.Offer is null) throw new InvalidOperationException("원격 요청 UI 수신 실패");
        await sharing.Accept(true);
        for (var i = 0; i < 300 && remote.SupportWindow?.ScreenImage.Source is null; i++) await Task.Delay(50);
        if (!remote.DirectConnected || !sharing.DirectConnected || !remote.CanControl || remote.SupportWindow?.ScreenImage.Source is null) throw new InvalidOperationException("원격 화면 PC 직접 연결 실패: " + remote.LastFailure + " / " + sharing.LastFailure + " / " + StatusLabel.Text);
        var physicalInput = Environment.GetEnvironmentVariable("SCHOOL_UI_SKIP_INPUT") != "1";
        var inputBox = new System.Windows.Controls.TextBox { Margin = new Thickness(18), FontSize = 18 };
        var inputWindow = new Window { Title = "원격 입력 검증", Width = 360, Height = 150, Content = inputBox, Topmost = true };
        try
        {
            if (physicalInput)
            {
            inputWindow.Show();
            var inputHandle = new System.Windows.Interop.WindowInteropHelper(inputWindow).Handle;
            for (var attempt = 0; attempt < 20; attempt++)
            {
                inputWindow.Activate(); SetForegroundWindow(inputHandle); inputBox.Focus(); await Task.Delay(100);
                if (inputWindow.IsActive && inputBox.IsKeyboardFocused && GetForegroundWindow() == inputHandle) break;
            }
            if (!inputWindow.IsActive || !inputBox.IsKeyboardFocused || GetForegroundWindow() != new System.Windows.Interop.WindowInteropHelper(inputWindow).Handle) throw new InvalidOperationException("안전한 입력 검증 창에 포커스를 주지 못했습니다.");
            RemoteDesktop.Apply(new RemoteInput("text", Text: "직접"));
            for (var i = 0; i < 60 && inputBox.Text != "직접"; i++) await Task.Delay(50);
            if (inputBox.Text != "직접") throw new InvalidOperationException("Windows 로컬 입력 검증 실패: 길이=" + inputBox.Text.Length + ", 전경=" + (GetForegroundWindow() == new System.Windows.Interop.WindowInteropHelper(inputWindow).Handle) + ", 입력크기=" + RemoteDesktop.InputSize);
            inputBox.Clear();
            await remote.Input(new RemoteInput("text", Text: "원격 입력 검증"));
            for (var i = 0; i < 60 && inputBox.Text != "원격 입력 검증"; i++) await Task.Delay(50);
            if (inputBox.Text != "원격 입력 검증") throw new InvalidOperationException("PC 직접 연결 및 Windows 실제 키보드 입력 실패: 길이=" + inputBox.Text.Length + ", 포커스=" + inputBox.IsKeyboardFocused + ", 제어=" + remote.CanControl + ", 권한=" + sharing.Offer?.Control + ", 번호=" + remote.Offer?.ControlRevision + "/" + sharing.Offer?.ControlRevision + ", 입력수=" + sharing.ReceivedInputCount + ", 적용=" + sharing.LastAppliedInput + ", 오류=" + remote.LastFailure + " / " + sharing.LastFailure);
            }
            await sharing.SetControl(false);
            for (var i = 0; i < 60 && remote.CanControl; i++) await Task.Delay(50);
            if (remote.CanControl) throw new InvalidOperationException("원격 제어 권한 해제 실패");
            await remote.Input(new RemoteInput("text", Text: "차단되어야 함")); await Task.Delay(150);
            if (physicalInput && inputBox.Text != "원격 입력 검증") throw new InvalidOperationException("권한 해제 후 입력 차단 실패");
        }
        finally { await remote.Stop(); inputWindow.Close(); }
        for (var i = 0; i < 60 && sharing.Offer is not null; i++) await Task.Delay(50);
        if (remote.DirectConnected || sharing.DirectConnected || sharing.Offer is not null) throw new InvalidOperationException("직접 연결 종료 실패");
        File.WriteAllText(Path.Combine(directory, "native-input-check.json"), JsonSerializer.Serialize(new { physicalInput }));
    }
    static async Task VerifyPeerSecurity(byte[] frame)
    {
        if (!RemoteClient.SafeInput(new RemoteInput("text", Text: "원격 입력 검증")) || !RemoteClient.SafeInput(new RemoteInput("release"))) throw new InvalidOperationException("정상 원격 입력 거부됨");
        if (RemoteClient.SafeInput(new RemoteInput("key", Value: 9999)) || RemoteClient.SafeInput(new RemoteInput("move", X: 2)) ||
            RemoteClient.SafeInput(new RemoteInput("text", Text: new string('x', 129))) || RemoteClient.SafeInput(new RemoteInput("unknown"))) throw new InvalidOperationException("원격 입력 검증 실패");
        using (var host = new PeerLink("bad-pin"))
        using (var viewer = new PeerLink("bad-pin"))
        using (var timeout = new System.Threading.CancellationTokenSource(5000))
        {
            host.Listen(true); var peer = new RemotePeer("bad-pin", "127.0.0.1", host.Port, host.Pin, viewer.Pin);
            var accepting = host.Connect(peer, true, timeout.Token);
            var rejected = false;
            try { await viewer.Connect(peer with { HostPin = new string('0', 64) }, false, timeout.Token); }
            catch (System.Security.Authentication.AuthenticationException) { rejected = true; }
            finally { timeout.Cancel(); try { await accepting; } catch (OperationCanceledException) { } }
            if (!rejected) throw new InvalidOperationException("다른 인증서 지문 차단 실패");
        }
        using var sender = new PeerLink("protocol"); using var receiver = new PeerLink("protocol");
        using var deadline = new System.Threading.CancellationTokenSource(10000);
        sender.Listen(true); var connection = new RemotePeer("protocol", "127.0.0.1", sender.Port, sender.Pin, receiver.Pin);
        await Task.WhenAll(sender.Connect(connection, true, deadline.Token), receiver.Connect(connection, false, deadline.Token));
        using (var reading = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(deadline.Token))
        {
            byte[]? received = null;
            var read = receiver.Receive(false, (_, data) => { received = data; reading.Cancel(); return Task.CompletedTask; }, reading.Token);
            await sender.Send(1, frame, deadline.Token); await read;
            if (received is null || !received.SequenceEqual(frame)) throw new InvalidOperationException("직접 TLS 화면 전송 검증 실패");
        }
        using (var reading = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(deadline.Token))
        {
            PeerInput? received = null; var input = new PeerInput(7, new RemoteInput("text", Text: "직접 입력 확인"));
            var read = sender.Receive(true, (_, data) => { received = JsonSerializer.Deserialize<PeerInput>(data); reading.Cancel(); return Task.CompletedTask; }, reading.Token);
            await receiver.Send(2, JsonSerializer.SerializeToUtf8Bytes(input), deadline.Token); await read;
            if (received != input || !RemoteClient.SafeInput(received.Input)) throw new InvalidOperationException("직접 TLS 입력 전송 검증 실패");
        }
        var oversized = false;
        try { await receiver.Send(2, new byte[4097], deadline.Token); } catch (InvalidOperationException) { oversized = true; }
        if (!oversized) throw new InvalidOperationException("직접 연결 입력 크기 제한 실패");
        var forbidden = sender.Receive(true, (_, _) => throw new InvalidOperationException("검증 전에 처리됨"), deadline.Token);
        await receiver.Send(1, new byte[5000], deadline.Token);
        var bounded = false;
        try { await forbidden; } catch (InvalidOperationException error) { bounded = error.Message == "원격 데이터 크기가 잘못되었습니다."; }
        if (!bounded) throw new InvalidOperationException("직접 연결 수신 크기 제한 실패");
        sender.Dispose(); var ended = false;
        try { await receiver.Receive(false, (_, _) => Task.CompletedTask, deadline.Token); } catch (IOException) { ended = true; }
        if (!ended) throw new InvalidOperationException("직접 연결 단절 감지 실패");
    }
    // Every element of type T under a panel, for the checks above.
    static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found) yield return found;
            foreach (var deeper in Descendants<T>(child)) yield return deeper;
        }
    }
}
