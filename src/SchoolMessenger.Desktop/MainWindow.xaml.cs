using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.AspNetCore.SignalR.Client;
using SchoolMessenger.Contracts;

namespace SchoolMessenger.Desktop;
public partial class MainWindow : Window
{
    public Api? Api { get; private set; }
    public string LocalDirectory { get; } = Environment.GetEnvironmentVariable("SCHOOL_UI_LOCALDIR") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),Environment.GetCommandLineArgs().Contains("--server-manager")?"YeoyangMessengerServer/Messenger":"SchoolMessenger");
    public HashSet<string> Favorites { get; set; } = new();
    readonly HashSet<string> selectedPeople = new(), knownIncoming = new();
    readonly HashSet<string> collapsedGroups = new();
    readonly List<(CheckBox Check, string Id)> personChecks = new();
    readonly List<(CheckBox Check, string[] Ids)> groupChecks = new();
    bool syncingRosterChecks;
    readonly HashSet<long> knownTimetables = new();
    Person[] people = [];
    RosterFolder[]? rosterFolders; bool rosterOrdered; RosterDisplay rosterDisplay = RosterDisplay.Both;
    string schoolName="학교";
    bool favoritesOnly, onlineOnly, awayOnly, onlineFirst = true, schoolExpanded = true, refreshing, exiting;
    // Until the teacher picks a sort, a school that set its org chart order shows that order; one that did not shows who is on first.
    bool sortChosen;
    int unreadCount, peopleRefreshVersion;
    HubConnection? hub;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(30) };
    readonly System.Windows.Forms.NotifyIcon tray;
    readonly WindowsStartup startup;
    readonly SavedLogin savedLogin;
    bool startupReady, loginOptionsReady, signingIn;
    ServerManagementWindow? administratorWindow;
    public MainWindow()
    {
        InitializeComponent(); StatusTone.Watch(StatusLabel);
        CertificatePins.UseFolder(LocalDirectory); Ai.Load(LocalDirectory);
        InitializeActivity();
        IsVisibleChanged += (_, _) => { if (IsVisible && rosterStale && WindowState != WindowState.Minimized) RenderTree(); };
        StateChanged += (_, _) => { if (IsVisible && rosterStale && WindowState != WindowState.Minimized) RenderTree(); };
        InitializeNavigation();
        MinHeight = Math.Min(580, SystemParameters.WorkArea.Height - 30);
        Height = Math.Min(820, SystemParameters.WorkArea.Height - 30);
        Directory.CreateDirectory(LocalDirectory);
        savedLogin = new SavedLogin(LocalDirectory);
        startup = new WindowsStartup(Environment.GetCommandLineArgs().Any(a=>a is "--verify-ui" or "--verify-admin" or "--verify-idle")
            ? @"Software\YeoyangSchoolMessenger\StartupTests\" + Path.GetFileName(LocalDirectory.TrimEnd(Path.DirectorySeparatorChar)) + Guid.NewGuid().ToString("N")
            : @"Software\Microsoft\Windows\CurrentVersion\Run",Environment.GetCommandLineArgs().Contains("--server-manager")?"YeoyangMessengerServerManager":"YeoyangSchoolMessenger",Environment.GetCommandLineArgs().Contains("--server-manager")?LocalServerWindow.StartupCommand:null);
        AutoStartCheck.IsChecked = AutoStartMenu.IsChecked = startup.Enabled;
        startupReady = true;
        schoolPick = new SchoolPicker(SchoolSearch); SchoolField.Children.Add(schoolPick.Choice); schoolPick.Changed += SchoolPicked;
        var firstRun = !File.Exists(Path.Combine(LocalDirectory, "preferences.json"));
        try
        {
            var file = Path.Combine(LocalDirectory, "preferences.json");
            if (File.Exists(file) && JsonSerializer.Deserialize<Preferences>(File.ReadAllText(file)) is { } preferences)
            { MutedRooms.UnionWith(preferences.MutedRooms ?? []); schoolPick.Set(preferences.SchoolName, preferences.SchoolAddress); ServerAddress.Text = connectedAddress = preferences.ServerAddress; UsernameBox.Text = preferences.Username; Quiet.IsChecked = preferences.Quiet; DoNotDisturb.IsChecked = preferences.DoNotDisturb; ReadNotices.IsChecked = preferences.ReadNotices; RememberLogin.IsChecked = preferences.AutoLogin; Favorites = preferences.Favorites.ToHashSet(); Appearance.Apply(preferences.ThemeId, preferences.Glass); SetAutomaticAway(preferences.IdleMinutes); CompactRoster = preferences.Layout >= 1 ? preferences.CompactRoster : true; PinnedRooms.Clear(); PinnedRooms.AddRange((preferences.PinnedRooms ?? []).Distinct()); MailboxListWidth = Math.Clamp(preferences.MailboxListWidth, 250, 900); ChatOpacity = Math.Clamp(preferences.ChatOpacity, ChatWindow.LeastOpacity, 1); ChatTopmost = preferences.ChatTopmost; }
        }
        catch (Exception error) when (error is IOException or JsonException) { LoginMessage("설정을 읽지 못했습니다. 서버 주소를 확인하세요."); }
        loginOptionsReady = true;
        // The first start of the teacher program: it starts with Windows and keeps the sign-in on this Windows account,
        // as most teachers want. Both stay one untick away on the sign-in screen.
        if (firstRun && !Environment.GetCommandLineArgs().Any(x => x.StartsWith("--", StringComparison.Ordinal))) ApplyFirstRunDefaults();
        // First run: look for the school server on the LAN so the teacher only picks it and confirms the code.
        if (string.IsNullOrWhiteSpace(ServerAddress.Text) && !Environment.GetCommandLineArgs().Any(x => x.StartsWith("--", StringComparison.Ordinal))) Loaded += async (_, _) => await FindSchoolServer();
        tray = new System.Windows.Forms.NotifyIcon { Icon = Branding.TrayIcon, Text = "교무톡", Visible = true }; Branding.TrayFor(tray);
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("교무톡 열기", null, (_, _) => Dispatcher.Invoke(ShowWindow));
        menu.Items.Add("종료", null, (_, _) => Dispatcher.Invoke(CloseApp)); tray.ContextMenuStrip = menu;
        tray.DoubleClick += (_, _) => Dispatcher.Invoke(ShowWindow);
        timer.Tick += async (_, _) => await Run(async () =>
        {
            if (Workspace.Visibility != Visibility.Visible) { if (RememberLogin.IsChecked == true) await TryAutomaticLogin(); return; }
            if (Api is null || refreshing) return;
            // Everything the server changes arrives over the realtime connection. While it is up, the full check is only
            // a safety net every five minutes; without it the program keeps looking every 30 seconds.
            if (hub?.State == HubConnectionState.Connected && DateTime.UtcNow - lastFullRefresh < TimeSpan.FromMinutes(5))
            {
                // What the server does not announce keeps its 30 seconds: a new 교체 요청 for the timetable staff (one request,
                // and only for them) and an open timetable window, so a timetable being looked at or changed stays current.
                await RemindSwaps();
                foreach (var window in SessionWindows.OfType<TimetableWindow>().ToArray()) await window.Refresh();
                return;
            }
            await Api.RefreshSession();
            if (Api.Session?.User is null) { var why = Api.Ended; await Disconnect(); LoginMessage(Api.EndedText(why)); return; }
            await Refresh();
            if (hub?.State == HubConnectionState.Disconnected) await ConnectNotifications();
        });
        Loaded += async (_, _) =>
        {
            if(Environment.GetCommandLineArgs().Contains("--verify-admin")){await VerifyAdministratorUi();return;}
            if (Environment.GetCommandLineArgs().Contains("--verify-ui")) { await VerifyUi(); return; }
            if (Environment.GetCommandLineArgs().Contains("--verify-idle")) { await VerifyIdle(); return; }
            if (Environment.GetCommandLineArgs().Contains("--verify-send")) { await VerifySend(); return; }
            if (startup.Enabled) { try { startup.SetEnabled(true); } catch (Exception error) { LoginMessage("자동 실행 설정을 갱신하지 못했습니다: " + error.Message); } }
            if (RememberLogin.IsChecked == true) { await TryAutomaticLogin(); if (savedLogin.Exists) timer.Start(); }
        };
    }
    internal void ApplyFirstRunDefaults()
    {
        // A choice made in the installer (자동 실행 unticked there) is kept.
        if (!File.Exists(Path.Combine(LocalDirectory, "startup-chosen.txt")))
        {
            try { startup.SetEnabled(true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException or InvalidOperationException) { LoginMessage("자동 실행 설정 실패: " + error.Message); }
            startupReady = false; AutoStartCheck.IsChecked = AutoStartMenu.IsChecked = startup.Enabled; startupReady = true;
        }
        RememberLogin.IsChecked = true; SavePreferences();
    }
    public void SavePreferences() => File.WriteAllText(Path.Combine(LocalDirectory, "preferences.json"), JsonSerializer.Serialize(new Preferences(ServerAddress.Text, UsernameBox.Text, Quiet.IsChecked, Favorites.ToArray(), DoNotDisturb.IsChecked, RememberLogin.IsChecked == true, Appearance.Selected, Appearance.Glass,AutomaticAwayMinutes,schoolPick.Selected?.Name ?? SchoolSearch.Text.Trim(),schoolPick.Selected?.Address ?? "",MutedRooms.ToArray(),CompactRoster,PinnedRooms.ToArray(),1,MailboxListWidth,ChatOpacity,ChatTopmost,ReadNotices.IsChecked)));
    void NoticeOptionChanged(object sender, RoutedEventArgs e) => SavePreferences();
    // Kept on this PC: the mailbox list width, and how see-through and whether always on top the chat room windows are.
    public double MailboxListWidth { get; set; } = 330;
    public double ChatOpacity { get; set; } = 1;
    public bool ChatTopmost { get; set; }
    // 작게 보기: one short line per person, so a long staff list fits on the screen and folders are found with little scrolling.
    public bool CompactRoster { get; private set; } = true;
    public void SetCompactRoster(bool compact) { CompactRoster = compact; RenderTree(); }
    void OpenAppearance(object sender, RoutedEventArgs e) => new AppearanceWindow(this).ShowDialog();
    void OpenAi(object sender, RoutedEventArgs e) => new AiWindow(this).ShowDialog();
    public void RefreshAppearance()
    {
        void Chip(System.Windows.Controls.Button chip,bool on)
        {
            chip.SetResourceReference(System.Windows.Controls.Button.BackgroundProperty,on?"Blue":"Surface");chip.SetResourceReference(System.Windows.Controls.Button.BorderBrushProperty,on?"Blue":"Line");
            chip.SetResourceReference(System.Windows.Controls.Button.ForegroundProperty,on?"OnAccent":"Muted");
        }
        Chip(AllFilter,!onlineOnly&&!awayOnly);Chip(OnlineFilter,onlineOnly);Chip(AwayFilter,awayOnly);
        RosterTitle.Text=favoritesOnly?"즐겨찾기":"교직원";if(tray is not null){Branding.TrayFor(tray);trayShown=null;ShowBadges();}
        OrganizationButton.Tag=favoritesOnly?null:"selected";FavoritesButton.Tag=favoritesOnly?"selected":null;
        RenderTree();
    }
    void RememberChanged(object sender, RoutedEventArgs e)
    {
        if (!loginOptionsReady) return;
        if (RememberLogin.IsChecked != true) savedLogin.Clear();
        SavePreferences();
    }
    async void RegisterClick(object sender, RoutedEventArgs e)
    {
        try { await RequireServerAddress(); new RegistrationWindow(ServerAddress.Text) { Owner = this }.ShowDialog(); }
        catch (Exception error) { LoginMessage(Api.Explain(error)); }
    }
    void StartupChanged(object sender, RoutedEventArgs e)
    {
        if (!startupReady) return;
        var enabled = sender is MenuItem menu ? menu.IsChecked : AutoStartCheck.IsChecked == true;
        startupReady = false;
        try { startup.SetEnabled(enabled); AutoStartCheck.IsChecked = AutoStartMenu.IsChecked = enabled; }
        catch (Exception error)
        {
            AutoStartCheck.IsChecked = AutoStartMenu.IsChecked = !enabled;
            StatusLabel.Text = "자동 실행 설정 실패: " + error.Message; LoginMessage(StatusLabel.Text);
        }
        finally { startupReady = true; }
    }
    async void LoginClick(object sender, RoutedEventArgs e)
    {
        if (signingIn||findingServer) return; signingIn = true;
        LoginButton.IsEnabled = false; LoginMessage("연결 중…",false);
        try { await SignIn(); } catch (Exception error) { LoginMessage(Api.Explain(error)); }
        finally { LoginButton.IsEnabled = true; signingIn = false; }
    }
    async Task SignIn()
    {
        try { await SignInOnce(); }
        catch (HttpRequestException) when (CertificatePins.Pending(ServerAddress.Text) is { } fingerprint && ConfirmCertificate(fingerprint))
        { await SignInOnce(); }
        catch (Exception e) when (e is ApiRequestException { StatusCode: System.Net.HttpStatusCode.Gone } or HttpRequestException && CertificatePins.Pending(ServerAddress.Text) is null)
        { if (!await FindMovedServer()) throw; await SignInOnce(); }
    }
    bool ConfirmCertificate(string fingerprint)
    {
        var answer = Notice.Show(this, "이 학교 서버에 처음 연결합니다.\n\n연결 확인 코드: " + CertificatePins.Code(fingerprint) + "\n\n서버 PC의 관리자 프로그램(또는 학교 관리자 안내)에 표시된 코드와 똑같을 때만 '예'를 누르세요. 다르면 '아니요'를 누르고 관리자에게 알려 주세요.", "학교 서버 확인", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return false;
        CertificatePins.Trust(ServerAddress.Text, fingerprint); return true;
    }
    async Task SignInOnce()
    {
        await RequireServerAddress();
        if (hub is not null) await hub.DisposeAsync(); Api?.Dispose(); Api = new Api(ServerAddress.Text); await CheckChosenSchool();
        await Api.Login(UsernameBox.Text.Trim(), PasswordBox.Password, RememberLogin.IsChecked == true); PasswordBox.Clear(); UsernameBox.Text=Api.Session!.User!.Username; SavePreferences();
        if(Api.Session!.User!.ActivationRequired)
        {
            // The server ends the first session once the personal password is set; signing in again with it here
            // takes the teacher straight in.
            savedLogin.Clear();var first=new StaffActivationWindow(Api){Owner=this};var finished=first.ShowDialog()==true;var chosen=first.ChosenPassword;first.ChosenPassword=null;
            if(!finished||chosen is null){await Api.RefreshSession();throw new InvalidOperationException("첫 설정을 마쳐야 교무톡을 쓸 수 있습니다. 다시 로그인해 개인 비밀번호를 정하세요.");}
            await Api.Login(UsernameBox.Text.Trim(),chosen,RememberLogin.IsChecked==true);
        }
        if(Api.Session!.User!.PasswordChangeRequired){savedLogin.Clear();ShowPasswordChange(true);throw new InvalidOperationException("개인 비밀번호로 변경한 뒤 다시 로그인하세요.");}
        if (RememberLogin.IsChecked == true) savedLogin.Save(Api); else savedLogin.Clear();
        await EnterWorkspace();
    }
    async Task EnterWorkspace()
    {
        if(Api?.Session?.User is{ActivationRequired:true} starting)
        {
            savedLogin.Clear();var first=new StaffActivationWindow(Api){Owner=this};var finished=first.ShowDialog()==true;var chosen=first.ChosenPassword;first.ChosenPassword=null;
            if(!finished||chosen is null)throw new InvalidOperationException("첫 설정을 마쳐야 교무톡을 쓸 수 있습니다. 다시 로그인해 개인 비밀번호를 정하세요.");
            await Api.Login(starting.Username,chosen,RememberLogin.IsChecked==true);if(RememberLogin.IsChecked==true)savedLogin.Save(Api);
        }
        if(Api?.Session?.User?.PasswordChangeRequired==true){savedLogin.Clear();ShowPasswordChange(true);throw new InvalidOperationException("개인 비밀번호로 변경한 뒤 다시 로그인하세요.");}
        var user = Api!.Session!.User!; IdentityLabel.Text = user.Name + " 선생님"; IdentityDepartment.Text = string.Join(" · ",new[]{user.Department,user.Position}.Where(s=>s.Length>0)); archive=null; ShowOwnPresence(false,false);
        try{schoolName=(await Api.Get<JsonElement>("server-info")).GetProperty("schoolName").GetString() is {Length:>0} name?name:"학교";}catch(Exception error)when(error is HttpRequestException or InvalidOperationException or KeyNotFoundException){schoolName="학교";}Title=schoolName+" · 교무톡";
        AdminButton.Visibility = user.IsAdmin ? Visibility.Visible : Visibility.Collapsed;
        Workspace.Visibility = Visibility.Visible; LoginPanel.Visibility = Visibility.Collapsed;
        knownTimetables.Clear();
        knownIncoming.Clear(); foreach (var message in await Api.Get<MessageItem[]>("api/messages?box=received")) knownIncoming.Add(message.Id);
        await Refresh(); await ConnectNotifications(); await RefreshPeople(); timer.Start(); activityTimer.Start();
        remote = new RemoteClient(this);
        try { await remote.Connect(); } catch { StatusLabel.Text = "원격 지원 연결 대기 중"; }
        ShowUpdates();
        if(user.IsAdmin)OpenAdministrator();
    }
    async Task TryAutomaticLogin()
    {
        if (signingIn || !savedLogin.Exists || RememberLogin.IsChecked != true) return;
        signingIn = true; LoginButton.IsEnabled = false; LoginMessage("자동 로그인 중…",false);
        try
        {
            await RequireServerAddress();
            Api?.Dispose(); Api = new Api(ServerAddress.Text);
            if (!savedLogin.Restore(Api, UsernameBox.Text.Trim())) { LoginMessage("자동 로그인 기간이 끝났습니다. 다시 로그인하세요."); return; }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await Api.RefreshSession(timeout.Token);
            if (Api.Session?.User is null) { savedLogin.Clear(); timer.Stop(); LoginMessage("자동 로그인을 하지 못했습니다. " + Api.EndedText(Api.Ended)); return; }
            await EnterWorkspace(); LoginMessage("",false);
        }
        catch (Exception error) when (error is System.Security.Cryptography.CryptographicException or JsonException)
        { savedLogin.Clear(); timer.Stop(); LoginMessage("저장된 자동 로그인 정보를 읽지 못했습니다. 다시 로그인하세요."); }
        catch (Exception error) { LoginMessage("학교 서버 연결을 기다리는 중입니다. 30초 후 다시 시도합니다. " + Api.Explain(error)); }
        finally { LoginButton.IsEnabled = true; signingIn = false; }
    }
    public MessageArchive Archive=>archive??=new MessageArchive(LocalDirectory,Api!);
    MessageArchive? archive;
    async Task ConnectNotifications()
    {
        if (Api is null) return;
        if (hub is not null) await hub.DisposeAsync();
        hub = new HubConnectionBuilder().WithUrl(new Uri(Api.Address, "hub"), o => { o.Cookies = Api.Cookies; CertificatePins.Apply(o, Api.Address); }).WithAutomaticReconnect().Build();
        hub.On<string>("NewMessage", async id => await Dispatcher.InvokeAsync(() => Run(async () => { var fresh = knownIncoming.Add(id); await RefreshMessages(); if (Archive.Load(id)?.SubmissionRequest == true) RefreshBadges("work"); if (fresh) await NotifyUnread("message", null); })).Task.Unwrap());
        hub.On<string>("MessageRecalled", async id => await Dispatcher.InvokeAsync(() => Run(async()=>{Archive.Remove(id);await RefreshMessages();})).Task.Unwrap());
        // Deleted on this or another of the teacher's PCs: this PC's copy goes too.
        hub.On<string>("MessageDeleted", async id => await Dispatcher.InvokeAsync(() => Run(async()=>{Archive.Remove(id);await RefreshMessages();})).Task.Unwrap());
        // A swap request of this teacher's was turned down; servers before 0.2.1 never send it.
        hub.On<string>("SwapDecided", async _ => await Dispatcher.InvokeAsync(() => Run(() => NotifyRejections(true))).Task.Unwrap());
        hub.On<string>("MessageRead", async resource => await Dispatcher.InvokeAsync(() => Run(() => NotifyRead(resource))).Task.Unwrap());
        // A notice to everyone is read by many people within minutes, and people come and go all day: such changes are
        // gathered for a few seconds and shown at once, instead of reloading for each one.
        hub.On<string>("ReadChanged", _ => { Dispatcher.InvokeAsync(() => Gather("read", RefreshWindows)); return Task.CompletedTask; });
        // A file handed in or taken back: the 할 일 and 제출 현황 windows that are open.
        hub.On<string>("SubmissionChanged", _ => { Dispatcher.InvokeAsync(() => { RefreshBadges("work"); Gather("read", RefreshWindows); }); return Task.CompletedTask; });
        hub.On("PresenceChanged", () => { Dispatcher.InvokeAsync(() => Gather("people", RefreshPeople)); return Task.CompletedTask; });
        // A chat line arrives with its words (ChatEntry) and is added where it shows; the ChatChanged that follows for the same
        // room then only has the line saved, instead of every chat window fetching its room and the room list again.
        hub.On<string, JsonElement>("ChatEntry", (room, entry) => Dispatcher.InvokeAsync(() => ChatArriving(room, entry)).Task);
        hub.On<string>("ChatChanged", id => Dispatcher.InvokeAsync(() => Run(async () =>
        {
            if (chatPushedAt.TryGetValue(id, out var at) && DateTime.UtcNow - at < TimeSpan.FromSeconds(5)) { KeepChatSoon(id); return; }
            ChatChanged?.Invoke(id); if (Feature("chat")) await NotifyChat(id);
        })).Task.Unwrap());
        hub.On<string>("SurveyChanged", id => Dispatcher.InvokeAsync(() => Run(async () => { RefreshBadges("survey"); SurveyChanged?.Invoke(id); if (Feature("survey")) await NotifySurvey(id); })).Task.Unwrap());
        // Signed in on another computer: this one stops at once and says why, instead of finding out minutes later.
        hub.On<string>("SessionEnded", reason => Dispatcher.InvokeAsync(async () => { if (Api is null) return; await Disconnect(); LoginMessage(Api.EndedText(reason)); }).Task.Unwrap());
        hub.On("FeaturesChanged",()=>Dispatcher.InvokeAsync(()=>Run(RefreshFeatures)).Task.Unwrap());
        hub.On<string,long>("TimetableChanged",(date,revision)=>Dispatcher.InvokeAsync(()=>Run(NotifyTimetable)).Task.Unwrap());
        hub.On("TimetableAvailabilityChanged",()=>Dispatcher.InvokeAsync(()=>Run(async()=>{await RefreshTimetableAvailability();})).Task.Unwrap());
        hub.Reconnecting += _ => { Dispatcher.Invoke(() => ConnectionLabel.Text = "재연결 중 · 수신 확인 계속"); return Task.CompletedTask; };
        hub.Reconnected += _ => Dispatcher.InvokeAsync(() => Run(async()=>{sentAway=null;await SynchronizeActivity();await Refresh();})).Task.Unwrap();
        hub.Closed += _ => { Dispatcher.Invoke(() => ConnectionLabel.Text = "알림 연결 끊김 · 재시도 중"); return Task.CompletedTask; };
        try { await hub.StartAsync(); sentAway=null;await SynchronizeActivity();ConnectionLabel.Text = "학교 서버 연결됨"; }
        catch { ConnectionLabel.Text = "실시간 알림 연결 실패 · 수신 확인 30초"; }
    }
    DateTime lastFullRefresh;
    readonly HashSet<string> gathering = [];
    async void Gather(string kind, Func<Task> work)
    {
        if (!gathering.Add(kind)) return;
        await Task.Delay(TimeSpan.FromSeconds(3)); gathering.Remove(kind);
        await Run(work);
    }
    // A new or recalled message: the message lists and counts, not the whole program.
    async Task RefreshMessages()
    {
        if (Api is null) return;
        if (refreshing) { messagesPending = true; return; }
        refreshing = true;
        try
        {
            do
            {
                messagesPending = false;
                await Archive.Synchronize(surveys: false); await UpdateUnread();
                var incoming = await Api.Get<MessageItem[]>("api/messages?box=received");
                foreach (var message in incoming) knownIncoming.Add(message.Id);
                // A message touches the mailbox and the 할 일 list, not the chat, survey or remote windows.
                foreach (var window in SessionWindows.OfType<MailboxWindow>().ToArray()) await window.Reload();
                foreach (var window in SessionWindows.OfType<WorkWindow>().ToArray()) await window.Reload();
            } while (messagesPending);
        }
        finally { refreshing = false; }
    }
    bool messagesPending;
    async Task Refresh()
    {
        if (Api is null || refreshing) return;
        refreshing = true;
        lastFullRefresh = DateTime.UtcNow;
        try
        {
            await Archive.Synchronize();
            await RefreshPeople(); await UpdateUnread();
            var incoming = await Api.Get<MessageItem[]>("api/messages?box=received");
            var arrived = incoming.Any(m => !knownIncoming.Contains(m.Id));
            foreach (var message in incoming) knownIncoming.Add(message.Id);
            await RefreshFeatures();
            if (arrived) await NotifyUnread("message", null);
            await NotifyTimetable();
            await RemindSwaps();
            await NotifyRejections();
            await RefreshWindows();
            ConnectionLabel.Text = hub?.State == HubConnectionState.Connected ? "학교 서버 연결됨" : "학교 서버 연결됨 · 수신 확인 30초";
        }
        finally { refreshing = false; }
    }
    async Task RefreshWindows()
    {
        foreach (var window in SessionWindows.OfType<MailboxWindow>().ToArray()) await window.Reload();
        foreach (var window in SessionWindows.OfType<ChatWindow>().ToArray()) await window.Refresh();
        foreach (var window in SessionWindows.OfType<SurveyWindow>().ToArray()) await window.Reload();
        foreach (var window in SessionWindows.OfType<WorkWindow>().ToArray()) await window.Reload();
        if (remote is not null) { try { await remote.Connect(); } catch { } }
    }
    public async Task UpdateUnread()
    {
        if (Api is null) return;
        var unread = await Api.Get<MessageItem[]>("api/messages?box=unread");
        var shown = unread.Where(m => m.Title.Length > 0 || Archive.Has(m.Id)).ToArray();
        unreadCount = shown.Length; latestUnread = shown.MaxBy(m => m.CreatedAt); UpdateRosterHint();
        var count=$"{unreadCount}{(unreadCount==100?"+":"")}";UnreadCount.Text=count;
        UnreadShortcut.ToolTip=$"안 읽은 메시지 {count}개";ShowBadges();
    }
    async Task RefreshPeople()
    {
        var api = Api; if (api is null) return;
        var version = ++peopleRefreshVersion;
        var peopleTask = api.Get<Person[]>("api/users");
        var foldersTask = ReadRosterFolders();
        await Task.WhenAll(peopleTask, foldersTask);
        if (api != Api || version != peopleRefreshVersion) return;
        var fresh = await peopleTask; var (folders, ordered, display) = await foldersTask;
        var sameFolders = ordered == rosterOrdered && display == rosterDisplay && JsonSerializer.Serialize(folders) == JsonSerializer.Serialize(rosterFolders);
        var same = sameFolders && fresh.SequenceEqual(people);
        // Someone going away or coming back changes only that person's mark (and place, when 접속순), unless the list is filtered by it.
        var presenceOnly = !same && sameFolders && !rosterStale && !onlineOnly && !awayOnly && fresh.Length == people.Length
            && fresh.Zip(people).All(pair => pair.First == pair.Second with { Online = pair.First.Online, Away = pair.First.Away, Mobile = pair.First.Mobile });
        var changed = presenceOnly ? fresh.Where((person, i) => person != people[i]).ToDictionary(person => person.Id) : null;
        people = fresh; (rosterFolders, rosterOrdered, rosterDisplay) = (folders, ordered, display); if (!sortChosen) onlineFirst = !rosterOrdered; SortButton.Content = onlineFirst ? (rosterOrdered ? "지정순 ↕" : "이름순 ↕") : "접속순 ↕";
        selectedPeople.IntersectWith(people.Select(p => p.Id)); UpdateRosterHint();
        if (same && !rosterStale) return;
        if (changed is not null && IsVisible)
        {
            var moved = new HashSet<ItemsControl>();
            foreach (var row in PersonRows(OrganizationTree).ToArray())
                if (changed.TryGetValue(((Person)row.Tag).Id, out var now)) { ShowPresence(row, now); if (ItemsControl.ItemsControlFromItemContainer(row) is { } parent) moved.Add(parent); }
            if (onlineFirst) foreach (var parent in moved) Reorder(parent);
            return;
        }
        // Left in the tray or minimised, the 조직도 is drawn when the window is shown again.
        if (!IsVisible || WindowState == WindowState.Minimized) { rosterStale = true; return; }
        RenderTree();

        async Task<(RosterFolder[]?, bool, RosterDisplay)> ReadRosterFolders()
        {
            try { var read = await api.Get<RosterFolders>("api/roster-folders"); return (read.Folders, read.Ordered, read.Display ?? RosterDisplay.Both); }
            catch (ApiRequestException error) when (error.StatusCode == System.Net.HttpStatusCode.NotFound) { return (null, false, RosterDisplay.Both); }
        }
    }
    void UpdateRosterHint()
    {
        RosterHint.Text = $"온라인 {people.Count(p=>p.Online&&!p.Away)} · 자리비움 {people.Count(p=>p.Online&&p.Away)} · 오프라인 {people.Count(p=>!p.Online&&!p.Mobile)}";
        AllFilter.Content = $"전체 {people.Length}"; OnlineFilter.Content = $"접속 중 {people.Count(p => p.Available)}"; AwayFilter.Content=$"자리비움 {people.Count(p=>p.Online&&p.Away)}";
        OnlineFilter.ToolTip="PC 온라인 또는 교사용 휴대폰 앱 접속 중";AwayFilter.ToolTip="PC에서 입력이 없거나 화면이 잠긴 교직원";
    }
    void UpdateSelectionHint() => SelectionHint.Text = $"{selectedPeople.Count}명 선택";
    void SyncRosterChecks()
    {
        syncingRosterChecks = true;
        try
        {
            foreach (var (check, id) in personChecks) check.IsChecked = selectedPeople.Contains(id);
            foreach (var (check, ids) in groupChecks)
            {
                var count = ids.Count(selectedPeople.Contains);
                check.IsChecked = count == 0 ? false : count == ids.Length ? true : null;
            }
        }
        finally { syncingRosterChecks = false; }
        UpdateSelectionHint();
    }
    bool rosterStale = true;
    void RenderTree()
    {
        treeBuilds++; rosterStale = false;
        if (OrganizationTree is null || PeopleSearch is null) return;
        var selected = (OrganizationTree.SelectedItem as TreeViewItem)?.Tag as Person;
        void Remember(ItemsControl parent) { foreach (var row in parent.Items.OfType<TreeViewItem>()) { if (row.Tag is string key) { if (key == "school") schoolExpanded = row.IsExpanded; else if (row.IsExpanded) collapsedGroups.Remove(key); else collapsedGroups.Add(key); } Remember(row); } }
        Remember(OrganizationTree);
        OrganizationTree.Items.Clear();
        personChecks.Clear(); groupChecks.Clear(); rowOrder.Clear();
        var query = PeopleSearch.Text.Trim();
        var filtered = people.Where(p =>
            (!favoritesOnly || Favorites.Contains(p.Id)) && (!onlineOnly || p.Available) && (!awayOnly || p.Online && p.Away))
            .ToDictionary(person => person.Id);
        var groups = RosterGroup.Build(rosterFolders, filtered.Values.Select(person => (person.Id, person.Label, person.Department)).ToArray(),
            query, favoritesOnly || onlineOnly || awayOnly, rosterOrdered);
        RosterEmpty.Visibility = groups.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        OrganizationTree.Visibility = groups.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (groups.Length == 0)
        {
            var narrowed = query.Length > 0 || onlineOnly || awayOnly;
            RosterEmptyTitle.Text = narrowed ? "일치하는 교직원이 없습니다" : favoritesOnly ? "즐겨찾기가 없습니다" : "표시할 교직원이 없습니다";
            RosterEmptyArt.Content = AdminUi.EmptyArt(narrowed ? "SearchIcon" : favoritesOnly ? "StarIcon" : "TreeIcon");
            RosterEmptyDescription.Text = narrowed ? "검색어나 접속 상태 필터를 바꿔 보세요." : favoritesOnly
                ? "조직도에서 교직원을 우클릭해 즐겨찾기에 추가하세요." : "관리자가 교직원을 등록하면 여기에 표시됩니다.";
            SyncRosterChecks();
            return;
        }
        var school = GroupRow(schoolName, "school", groups.SelectMany(group => group.AllIds()).Distinct().ToArray(), schoolExpanded || query.Length > 0);
        OrganizationTree.Items.Add(school);
        foreach (var group in groups) AddGroup(school, group);
        SyncRosterChecks();

        void AddGroup(TreeViewItem parent, RosterGroup group)
        {
            var row = GroupRow(group.Name, group.Key, group.AllIds(), !collapsedGroups.Contains(group.Key) || query.Length > 0);
            parent.Items.Add(row);
            foreach (var child in group.Children) AddGroup(row, child);
            foreach (var person in group.DirectIds.Select(id => filtered[id]).OrderBy(p => onlineFirst?(p.Online?(p.Away?2:0):p.Mobile?1:3):0).ThenBy(p => rosterOrdered ? Array.IndexOf(group.DirectIds, p.Id) : 0).ThenBy(p => p.Name))
            {
                var check = new CheckBox { Margin = new Thickness(0, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center };
                System.Windows.Automation.AutomationProperties.SetName(check, person.Name + " 선택");
                void ChangePerson(object sender, RoutedEventArgs e)
                {
                    if (syncingRosterChecks) return;
                    if (check.IsChecked == true) selectedPeople.Add(person.Id);
                    else selectedPeople.Remove(person.Id);
                    SyncRosterChecks();
                }
                check.Checked += ChangePerson; check.Unchecked += ChangePerson;
                personChecks.Add((check, person.Id));
                var panel = new Grid { MinHeight = CompactRoster ? 18 : 40, Margin = CompactRoster ? new Thickness(0, -3, 0, -3) : new Thickness() };
                panel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); panel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                panel.ColumnDefinitions.Add(new ColumnDefinition()); panel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                panel.Children.Add(check);
                var role = rosterDisplay.Role(person.Position, person.Department);
                if (CompactRoster)
                {
                    var line = new TextBlock { FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = role.Length > 0 ? person.Name + " · " + role : person.Name };
                    var nameRun = new System.Windows.Documents.Run(person.Name + (Favorites.Contains(person.Id) ? " ★" : "")) { FontWeight = FontWeights.SemiBold }; nameRun.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Ink"); line.Inlines.Add(nameRun);
                    if (Homeroom(person) is { } compactClass) line.Inlines.Add(compactClass);
                    if (role.Length > 0) { var roleRun = new System.Windows.Documents.Run("  " + role) { FontSize = 11 }; roleRun.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Faint"); line.Inlines.Add(roleRun); }
                    Grid.SetColumn(line, 2); panel.Children.Add(line);
                }
                else
                {
                var names = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                var name = new TextBlock { FontSize = 13, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
                name.Inlines.Add(new System.Windows.Documents.Run(person.Name + (Favorites.Contains(person.Id) ? " ★" : ""))); if (Homeroom(person) is { } homeroom) name.Inlines.Add(homeroom);
                name.SetResourceReference(TextBlock.ForegroundProperty, "Ink"); names.Children.Add(name);
                var position = new TextBlock { Text = role, FontSize = 11, Margin = new Thickness(0, 1, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = role, Visibility = role.Length > 0 ? Visibility.Visible : Visibility.Collapsed };
                position.SetResourceReference(TextBlock.ForegroundProperty, "Faint"); names.Children.Add(position);
                Grid.SetColumn(names, 2); panel.Children.Add(names);
                }
                var contact = new TreeViewItem { Header = panel }; ShowPresence(contact, person); rowOrder[contact] = (rosterOrdered ? Array.IndexOf(group.DirectIds, person.Id) : 0, person.Name);
                contact.PreviewMouseRightButtonDown += (_, _) => contact.IsSelected = true; contact.ContextMenuOpening += (_, _) => ((PersonRowMenu)contact.ContextMenu).Build();
                contact.MouseDoubleClick += async (_, e) => { if (e.ChangedButton != MouseButton.Left) return; e.Handled = true; await WriteMessage(person.Id); };
                row.Items.Add(contact); if (selected?.Id == person.Id) contact.IsSelected = true;
            }
        }
    }
    // The parts of a person's row that follow their presence: the mark, the 자리비움 word, the name read aloud and the menu.
    void ShowPresence(TreeViewItem contact, Person person)
    {
        var panel = (Grid)contact.Header;
        foreach (var old in panel.Children.OfType<FrameworkElement>().Where(e => Equals(e.Tag, "presence")).ToArray()) panel.Children.Remove(old);
        FrameworkElement mark;
        if (CompactRoster) { var dot = Avatar.Dot(person.Online, person.Away, person.Mobile); dot.VerticalAlignment = VerticalAlignment.Center; dot.Margin = new Thickness(4, 0, 8, 0); dot.ToolTip = person.Presence; mark = dot; }
        else { var status = Avatar.WithPresence(person.Name, 32, null, person.Online, person.Away, person.Mobile, person.Presence); status.Margin = new Thickness(6, 0, 10, 0); mark = status; }
        mark.Tag = "presence"; Grid.SetColumn(mark, 1); panel.Children.Add(mark);
        if (person.Online && person.Away || !person.Online && person.Mobile)
        {
            var state = new TextBlock { Text = person.Presence, FontSize = 11, FontWeight = FontWeights.SemiBold, Margin = new Thickness(8, 0, 2, 0), VerticalAlignment = VerticalAlignment.Center, Tag = "presence" };
            state.SetResourceReference(TextBlock.ForegroundProperty, person.Away ? "Warning" : "Blue"); Grid.SetColumn(state, 3); panel.Children.Add(state);
        }
        contact.Tag = person; contact.ContextMenu = new PersonRowMenu(menu => PersonMenu(person, menu));
        System.Windows.Automation.AutomationProperties.SetName(contact, person.Label + " · " + person.Presence);
    }
    // 접속순: online first, then 휴대폰, 자리비움, offline; the same order RenderTree uses.
    static int PresenceRank(Person p) => p.Online ? (p.Away ? 2 : 0) : p.Mobile ? 1 : 3;
    readonly Dictionary<TreeViewItem, (int Index, string Name)> rowOrder = new();
    void Reorder(ItemsControl parent)
    {
        var rows = parent.Items.OfType<TreeViewItem>().Where(r => r.Tag is Person && rowOrder.ContainsKey(r)).ToList();
        var sorted = rows.OrderBy(r => PresenceRank((Person)r.Tag)).ThenBy(r => rowOrder[r].Index).ThenBy(r => rowOrder[r].Name).ToList();
        if (rows.SequenceEqual(sorted)) return;
        var selected = rows.FirstOrDefault(r => r.IsSelected);
        foreach (var row in rows) parent.Items.Remove(row);
        foreach (var row in sorted) parent.Items.Add(row);
        if (selected is not null) selected.IsSelected = true;
    }
    static System.Collections.Generic.IEnumerable<TreeViewItem> PersonRows(ItemsControl parent)
    {
        foreach (var row in parent.Items.OfType<TreeViewItem>())
        {
            if (row.Tag is Person) yield return row;
            foreach (var below in PersonRows(row)) yield return below;
        }
    }
    TreeViewItem GroupRow(string label, string key, string[] ids, bool expanded)
    {
        var check = new CheckBox { Content = label + (key == "school" ? "" : $"  {ids.Length}"), FontSize = 12, FontWeight = FontWeights.SemiBold, IsEnabled = ids.Length > 0, Margin = new Thickness(0, 2, 0, 2) };
        void ChangeGroup(object sender, RoutedEventArgs e)
        {
            if (syncingRosterChecks) return;
            if (ids.All(selectedPeople.Contains)) selectedPeople.ExceptWith(ids);
            else selectedPeople.UnionWith(ids);
            SyncRosterChecks();
        }
        check.Checked += ChangeGroup; check.Unchecked += ChangeGroup;
        groupChecks.Add((check, ids));
        var row = new TreeViewItem { Header = check, Tag = key, IsExpanded = expanded };
        if (ids.Length > 0) { row.ContextMenu = new PersonRowMenu(menu => GroupMenu(label, ids, menu)); row.ContextMenuOpening += (_, _) => ((PersonRowMenu)row.ContextMenu).Build(); }
        System.Windows.Automation.AutomationProperties.SetName(row, (string)check.Content); return row;
    }
    // A homeroom teacher's class after the name, small and grey: 김교사 (3-1).
    static System.Windows.Documents.Run? Homeroom(Person person)
    {
        if (person.Homeroom.Length == 0) return null;
        var run = new System.Windows.Documents.Run(" (" + person.Homeroom + ")") { FontSize = 11, FontWeight = FontWeights.Normal };
        run.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Faint"); return run;
    }
    // A group's right-click menu works on everyone in it (as filtered now), whoever is ticked.
    internal ContextMenu GroupMenu(string label, string[] ids, ContextMenu? into = null)
    {
        var menu = into ?? new ContextMenu(); menu.Items.Clear();
        menu.Items.Add(new MenuItem { Header = $"{label} · {ids.Length}명", IsEnabled = false }); menu.Items.Add(new Separator());
        AddCommand(menu, "메시지 보내기", async (_, _) => await WriteMessage(recipients: ids));
        AddCommand(menu, "파일 보내기", async (_, _) => await WriteMessage(filesOnly: true, recipients: ids));
        // A chat with several people always makes a new room, so it is asked first.
        if (Feature("chat")) AddCommand(menu, "채팅하기", (_, _) =>
        {
            var others = ids.Count(id => id != Api?.Session?.User?.Id);
            if (others > 1 && Notice.Show(this, $"{label} {others}명과 새 대화방을 만들까요?", "채팅하기", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
            OpenChat(ids);
        });
        if (Feature("survey")) AddCommand(menu, "설문 보내기", (_, _) => OpenSurvey(ids));
        return menu;
    }
    void AddCommand(ContextMenu menu, string text, RoutedEventHandler action) { var key = text.StartsWith("메시지 보내기") ? "MailIcon" : text.StartsWith("파일") ? "FileIcon" : text.StartsWith("채팅") ? "ChatIcon" : text.StartsWith("설문") ? "SurveyIcon" : text.StartsWith("원격") ? "RemoteIcon" : text.StartsWith("주고받은") ? "HistoryIcon" : text.StartsWith("사용자") ? "UserIcon" : "StarIcon"; var icon = new System.Windows.Shapes.Path { Data = (Geometry)FindResource(key), StrokeThickness = 1.5, Stretch = Stretch.Uniform, Width = 15, Height = 15 }; icon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "Blue"); var item = new MenuItem { Header = text, Icon = icon }; item.Click += action; menu.Items.Add(item); }
    internal ContextMenu PersonMenu(Person person, ContextMenu? into = null)
    {
        var menu = into ?? new ContextMenu(); menu.Items.Clear();
        menu.Items.Add(new MenuItem { Header = person.Presence, IsEnabled = false });
        menu.Items.Add(new Separator());
        void Add(string text, RoutedEventHandler action) => AddCommand(menu, text, action);
        Add("메시지 보내기", async (_, _) =>
        {
            if (selectedPeople.Count == 0) await WriteMessage(person.Id);
            else await WriteMessage(recipients: selectedPeople.ToArray());
        });
        var send = (MenuItem)menu.Items[2];
        void Heading() => send.Header = selectedPeople.Count == 0 ? "메시지 보내기" : $"메시지 보내기 · 선택 {selectedPeople.Count}명";
        Heading(); menu.Opened += (_, _) => Heading();
        Add("파일 보내기", async (_, _) => await WriteMessage(person.Id, filesOnly: true));
        if (Feature("chat")) Add("채팅하기", (_, _) => OpenChat([person.Id]));
        // With people ticked in the 조직도, the survey goes to them (as 메시지 보내기 does); otherwise to this person.
        if (Feature("survey"))
        {
            Add("설문 보내기", (_, _) => OpenSurvey(selectedPeople.Count == 0 ? [person.Id] : selectedPeople.ToArray()));
            var survey = (MenuItem)menu.Items[^1];
            void SurveyHeading() => survey.Header = selectedPeople.Count == 0 ? "설문 보내기" : $"설문 보내기 · 선택 {selectedPeople.Count}명";
            SurveyHeading(); menu.Opened += (_, _) => SurveyHeading();
        }
        if (Feature("remote") && person.Online && person.Id != Api?.Session?.User?.Id)
        {
            Add("원격 지원하기", async (_, _) => await Run(() => RequestRemote(person.Id, false)));
            Add("원격 지원받기", async (_, _) => await Run(() => RequestRemote(person.Id, true)));
        }
        menu.Items.Add(new Separator());
        Add("주고받은 메시지", (_, _) => OpenMailbox("conversation", person));
        Add("사용자 정보", (_, _) => Notice.Show(this, $"이름: {person.Name}\n부서: {person.Department}\n직책: {person.Position}\n" + (person.Homeroom.Length > 0 ? $"담임 학반: {person.Homeroom}\n" : "") + $"상태: {person.Presence}", "사용자 정보", MessageBoxButton.OK, MessageBoxImage.Information));
        menu.Items.Add(new Separator());
        Add(Favorites.Contains(person.Id) ? "즐겨찾기 해제" : "즐겨찾기 추가", (_, _) => { if (!Favorites.Add(person.Id)) Favorites.Remove(person.Id); SavePreferences(); RenderTree(); });
        return menu;
    }
    // A dropped connection says so in plain words and clears itself the next time the server answers,
    // so an old failure is not left under "학교 서버 연결됨".
    internal const string ServerQuiet = "학교 서버에 잠시 연결하지 못했습니다. 저절로 다시 연결하니 기다려 주세요.";
    async Task Run(Func<Task> action)
    {
        try
        {
            await action();
            if (StatusLabel.Text == ServerQuiet) StatusLabel.Text = "";
            if (ConnectionLabel.Text == "학교 서버 응답 없음 · 다시 연결 중") ConnectionLabel.Text = hub?.State == HubConnectionState.Connected ? "학교 서버 연결됨" : "학교 서버 연결됨 · 수신 확인 30초";
        }
        catch (Exception error) when (Api.Network(error)) { StatusLabel.Text = ServerQuiet; ConnectionLabel.Text = "학교 서버 응답 없음 · 다시 연결 중"; }
        catch (Exception error) { StatusLabel.Text = error.Message; }
    }
    void SearchPeople(object sender, TextChangedEventArgs e) => RenderTree();
    void ToggleSort(object sender, RoutedEventArgs e) { sortChosen = true; onlineFirst = !onlineFirst; SortButton.Content = onlineFirst ? (rosterOrdered ? "지정순 ↕" : "이름순 ↕") : "접속순 ↕"; var plain = rosterOrdered ? "관리자가 정한 순서" : "이름순"; SortButton.ToolTip = onlineFirst ? "현재 접속자 우선 · 클릭하면 " + plain : "현재 " + plain + " · 클릭하면 접속자 우선"; RenderTree(); }
    void FilterAll(object sender, RoutedEventArgs e) { onlineOnly = awayOnly = false; UpdateFilters(); }
    void FilterOnline(object sender, RoutedEventArgs e) { onlineOnly = true;awayOnly=false; UpdateFilters(); }
    void FilterAway(object sender,RoutedEventArgs e){awayOnly=true;onlineOnly=false;UpdateFilters();}
    void UpdateFilters() => RefreshAppearance();
    void UpdateNavigation() => RefreshAppearance();
    void ShowOrganization(object sender, RoutedEventArgs e) { favoritesOnly = false; PeopleSearch.Clear(); UpdateNavigation(); }
    void ToggleFavorites(object sender, RoutedEventArgs e) { favoritesOnly = !favoritesOnly; UpdateNavigation(); }
    async void Compose(object sender, RoutedEventArgs e) => await WriteMessage();
    async void SendFilesClick(object sender, RoutedEventArgs e) => await WriteMessage(filesOnly: true);
    public async Task WriteMessage(string? recipient = null, string? title = null, bool filesOnly = false, string? forwardBody = null, string[]? recipients = null, string? body = null, bool requestSubmission = false, SchoolMessenger.Contracts.MessageFormat? forwardFormat = null)
    {
        await Run(async () =>
        {
            if (Api is null) return;
            var selected = recipients ?? (forwardBody is not null ? [] : recipient is null ? selectedPeople.ToArray() : new[] { recipient });
            if (selected.Length == 0 && forwardBody is null && (OrganizationTree.SelectedItem as TreeViewItem)?.Tag is Person person) selected = [person.Id];
            var contacts = await Api.Get<Person[]>("api/users");
            var dialog = new ComposeWindow(this, contacts, recipient, title ?? (filesOnly ? "파일 전달" : null), selected);
            // People ticked in the roster for this message are unticked once it is sent (or saved to send later).
            var ticked = selected.Where(selectedPeople.Contains).ToArray();
            dialog.Closed += (_, _) => { if (!dialog.Sent || ticked.Length == 0 || closingWindows) return; selectedPeople.ExceptWith(ticked); SyncRosterChecks(); };
            if (requestSubmission) dialog.CollectFiles.IsChecked = true;
            if (filesOnly) { dialog.BodyBox.Text = "첨부파일을 전달합니다."; dialog.Loaded += (_, _) => dialog.ChooseFiles(); }
            if ((forwardBody ?? body) is { } text) dialog.BodyBox.Load(text, forwardFormat);
            dialog.Closed += async (_, _) => { if (closingWindows || Api is null) return; SavePreferences(); await Run(Refresh); };
            var open = SessionWindows.OfType<ComposeWindow>().Count(w => w != dialog); dialog.Show();
            // Otherwise a new window lands exactly on the last one and looks like nothing happened.
            if (open > 0) { dialog.Left += open % 6 * 28; dialog.Top += open % 6 * 28; }
        });
    }
    void OpenMailboxClick(object sender, RoutedEventArgs e) => OpenMailbox((string)((System.Windows.Controls.Button)sender).Tag);
    internal MailboxWindow OpenMailbox(string box, Person? person = null)
    { var window = new MailboxWindow(this, box, person); window.Show(); return window; }
    void OpenSettings(object sender, RoutedEventArgs e) { var button = (System.Windows.Controls.Button)sender; button.ContextMenu.PlacementTarget = button; button.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Right; button.ContextMenu.IsOpen = true; }
    void PasswordKeyDown(object sender, System.Windows.Input.KeyEventArgs e) { if (e.Key == Key.Enter) LoginClick(sender, e); }
    void OpenAdmin(object sender, RoutedEventArgs e)=>OpenAdministrator();
    void OpenAdministrator()
    {
        if(Api?.Session?.User?.IsAdmin!=true)return;
        if(administratorWindow is{IsVisible:true}){administratorWindow.Activate();return;}
        administratorWindow=new ServerManagementWindow(this,Api);administratorWindow.Closed+=(_,_)=>administratorWindow=null;administratorWindow.Show();
    }
    void OpenCourseClick(object sender,RoutedEventArgs e){if(Api is not null&&CourseButton.IsVisible)new CourseWindow(this).Show();}
    void OpenOfficeClick(object sender,RoutedEventArgs e){if(Api is not null&&(Feature("calendar")||Feature("rooms")))new OfficeWindow(this).Show();}
    void ChangePassword(object sender, RoutedEventArgs e)=>ShowPasswordChange();
    void ShowPasswordChange(bool required=false)
    {
        if (Api is null) return;
        var old = new System.Windows.Controls.PasswordBox { Margin = new Thickness(0, 5, 0, 14) };
        var next = new System.Windows.Controls.PasswordBox { Margin = new Thickness(0, 5, 0, 14) };
        var panel = new StackPanel { Margin = new Thickness(24) };
        if(required)panel.Children.Add(new TextBlock{Text="관리자에게 받은 초기 비밀번호를 개인 비밀번호로 바꿔야 업무 자료를 열 수 있습니다.",TextWrapping=TextWrapping.Wrap});
        panel.Children.Add(new TextBlock { Text = "현재 비밀번호" }); panel.Children.Add(old);
        panel.Children.Add(new TextBlock { Text = "새 비밀번호 · 8~128자" }); panel.Children.Add(next);
        var confirm=new System.Windows.Controls.PasswordBox{Margin=new Thickness(0,5,0,14)};panel.Children.Add(new TextBlock{Text="새 비밀번호 확인"});panel.Children.Add(confirm);
        var save = new System.Windows.Controls.Button { Content = "변경 후 다시 로그인", Style = (Style)FindResource("PrimaryButton") }; panel.Children.Add(save);
        var dialog = new Window { Title = "비밀번호 변경", Owner = this, Width = 380, SizeToContent = SizeToContent.Height, Content = panel, Resources = Resources, ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner, Style=(Style)Application.Current.FindResource("SchoolWindow") };
        save.Click += async (_, _) => { save.IsEnabled = false; try {if(next.Password!=confirm.Password)throw new InvalidOperationException("새 비밀번호 확인이 일치하지 않습니다.");await Api.Send<JsonElement>(HttpMethod.Post, "api/password", new { currentPassword = old.Password, newPassword = next.Password }); dialog.Close(); await Disconnect(); } catch (Exception error) { Notice.Show(dialog, error.Message); } finally { save.IsEnabled = true; } };
        dialog.Closed+=(_,_)=>{old.Clear();next.Clear();confirm.Clear();};
        dialog.ShowDialog();
    }
    async void Logout(object sender, RoutedEventArgs e)
        => await SignOut();
    async Task SignOut()
    { try { if (Api is not null) await Api.Send<JsonElement>(HttpMethod.Post, "api/logout"); } catch (Exception error) { LoginMessage(error.Message); } finally { RememberLogin.IsChecked = false; await Disconnect(); } }
    bool closingWindows;
    async Task Disconnect()
    {
        schoolName="학교";Title="교무톡";
        savedLogin.Clear();
        if (remote is not null) { await remote.DisposeAsync(); remote = null; }
        timer.Stop(); activityTimer.Stop();sentAway=null; toast?.Close(); chatSeen.Clear(); knownSurveys.Clear(); CloseSessionWindows();
        if (hub is not null) { await hub.DisposeAsync(); hub = null; } Api?.Dispose(); Api = null;
        OrganizationTree.Items.Clear(); people = []; rosterFolders = null; rosterStale = true; selectedPeople.Clear(); Workspace.Visibility = Visibility.Collapsed; LoginPanel.Visibility = Visibility.Visible;
        TimetableButton.Visibility=Visibility.Collapsed;featuresOff=[];ShowFeatures();
    }
    internal void ShowWindow() { Show(); WindowState = WindowState.Normal; Activate(); }
    void WindowClosing(object? sender, CancelEventArgs e)
    { if (!exiting) { e.Cancel = true; Hide(); } else { timer.Stop(); activityTimer.Stop(); CloseSessionWindows(); toast?.Close(); tray.Dispose(); SavePreferences(); } }
    async void CloseApp() { if (remote is not null) { await remote.DisposeAsync(); remote = null; } exiting = true; Close(); System.Windows.Application.Current.Shutdown(); }
    void ExitApp(object sender, RoutedEventArgs e) => CloseApp();
    // Screenshots for the download site set SCHOOL_UI_SCALE=2 so text stays sharp when shown large.
    internal static readonly double CaptureScale = double.TryParse(Environment.GetEnvironmentVariable("SCHOOL_UI_SCALE"), out var scale) && scale is > 0 and <= 4 ? scale : 1;
    // A popup is a window of its own, so it is saved on its own, on the page colour with room for its shadow.
    static void SavePart(FrameworkElement part, string path)
    {
        part.UpdateLayout(); const double room = 12; var width = part.ActualWidth + room * 2; var height = part.ActualHeight + room * 2;
        var visual = new DrawingVisual();
        using (var draw = visual.RenderOpen())
        {
            draw.DrawRectangle((Brush)Application.Current.MainWindow.FindResource("Soft"), null, new Rect(0, 0, width, height));
            draw.DrawRectangle(new VisualBrush(part), null, new Rect(room, room, part.ActualWidth, part.ActualHeight));
        }
        var bitmap = new RenderTargetBitmap((int)(width * CaptureScale), (int)(height * CaptureScale), 96 * CaptureScale, 96 * CaptureScale, PixelFormats.Pbgra32); bitmap.Render(visual);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap)); using var output = File.Create(path); encoder.Save(output);
    }
    static void SavePreview(Window window, string path)
    {
        window.UpdateLayout(); var content = (FrameworkElement)VisualTreeHelper.GetChild(window, 0);
        var width = content.ActualWidth + content.Margin.Left + content.Margin.Right;
        var height = content.ActualHeight + content.Margin.Top + content.Margin.Bottom;
        var visual = new DrawingVisual();
        using (var draw = visual.RenderOpen())
        {
            draw.DrawRectangle(window.Background, null, new Rect(0, 0, width, height));
            draw.DrawRectangle(new VisualBrush(content), null, new Rect(content.Margin.Left, content.Margin.Top, content.ActualWidth, content.ActualHeight));
        }
        var bitmap = new RenderTargetBitmap((int)(width * CaptureScale), (int)(height * CaptureScale), 96 * CaptureScale, 96 * CaptureScale, PixelFormats.Pbgra32); bitmap.Render(visual);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap)); using var output = File.Create(path); encoder.Save(output);
    }
    async Task VerifyUi()
    {
        try
        {
            VerifyUpdateNotice();
            VerifyUpdateOffer();
            // Received files get a plain, free name in the files folder, whatever name the sender gave.
            if (Downloads.CleanName(@"..\..\다른 폴더\CON.txt") != "_CON.txt" || Downloads.CleanName("a<b>.pdf") != "a_b_.pdf" || Downloads.CleanName("  ") != "받은 파일")
                throw new InvalidOperationException("받은 파일 이름 정리 오류");
            var received = Downloads.FreePath("가상 보고서.pdf"); File.WriteAllText(received, "synthetic");
            if (Path.GetDirectoryName(received) != Downloads.Folder || Path.GetFileName(Downloads.FreePath("가상 보고서.pdf")) != "가상 보고서 (2).pdf") throw new InvalidOperationException("받은 파일 폴더·같은 이름 처리 오류");
            File.Delete(received);
            // A ChatGPT sign-in started and not finished leaves ChatGPT chosen; Codex connected afterwards is used for 다듬기.
            var aiBefore = Ai.Current;
            try
            {
                Ai.Save(new Ai.Settings(Ai.ChatGpt, Accounts: new() { [Ai.ChatGpt] = new(ClientId: "synthetic"), [Ai.Codex] = new(Model: Ai.CodexDefault) }));
                if (Ai.InUse != Ai.Codex || !Ai.Ready) throw new InvalidOperationException("연결 안 된 AI가 골라져 있으면 연결된 AI로 다듬지 못함");
            }
            finally { Ai.Save(aiBefore); }
            // Reply titles keep one 답장, and a conversation shares its topic.
            if (SchoolMessenger.Shared.MessageText.ReplyTitle("답장: 답장: 회의 안내") != "답장: 회의 안내" || SchoolMessenger.Shared.MessageText.ForwardTitle("전달: 답장: 회의") != "전달: 회의"
                || SchoolMessenger.Shared.MessageText.Topic("RE: 답장:회의 안내") != "회의 안내" || SchoolMessenger.Shared.MessageText.Tidy("회의 안내") != "회의 안내") throw new InvalidOperationException("답장 제목 정리 오류");
            // Installers of updates already run are removed; one still waiting to run stays.
            var staging=Path.Combine(Path.GetTempPath(),"gyomutalk-staging-check-"+Guid.NewGuid().ToString("N"));var done=Path.Combine(staging,Guid.NewGuid().ToString("N"));var waiting=Path.Combine(staging,Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(done);Directory.CreateDirectory(waiting);File.WriteAllText(Path.Combine(done,"result.txt"),"installed");File.WriteAllText(Path.Combine(done,"update.exe"),"x");File.WriteAllText(Path.Combine(waiting,"update.exe"),"x");
                DesktopUpdater.CleanStaged(staging);
                if(Directory.Exists(done)||!Directory.Exists(waiting))throw new InvalidOperationException("업데이트 설치파일 정리 오류");
            }
            finally{Directory.Delete(staging,true);}
            // A room booked by lesson reads as its lessons only; the evening keeps the clock.
            long At(string time)=>DateTimeOffset.Parse("2026-12-01T"+time+":00+09:00").ToUnixTimeMilliseconds();
            if(SchoolMessenger.Contracts.SchoolDay.BookingText(1,At("09:00"),At("11:50"))!="1~3교시"||SchoolMessenger.Contracts.SchoolDay.BookingText(3,At("12:50"),At("13:40"))!="4교시"
                ||SchoolMessenger.Contracts.SchoolDay.BookingText(1,At("18:00"),At("20:00"))!="18:00–20:00")throw new InvalidOperationException("특별실 예약 교시 표시 오류");
            // 1·3학년 together: 4교시 runs from 1학년's start to 3학년's end, and only the joint booking may take that span.
            if(SchoolMessenger.Contracts.SchoolDay.BookingText([1,3],At("12:00"),At("13:40"))!="4교시"||!SchoolMessenger.Contracts.SchoolDay.RoomRange([1,3],At("12:00"),At("13:40"))
                ||SchoolMessenger.Contracts.SchoolDay.RoomRange([1],At("12:00"),At("13:40"))||SchoolMessenger.Contracts.SchoolDay.GradeText([1,2])!="1·2학년")throw new InvalidOperationException("여러 학년 특별실 예약 오류");
            // A copy of the roster setting from before 작게 became the default reads small; a choice made since stays.
            if (JsonSerializer.Deserialize<Preferences>("{\"ServerAddress\":\"\",\"Username\":\"\",\"Quiet\":false,\"Favorites\":[],\"CompactRoster\":false}")!.Layout != 0) throw new InvalidOperationException("이전 설정 파일 읽기 오류");
            // A first start comes with 자동 실행 and 자동 로그인 ticked.
            ApplyFirstRunDefaults();
            if (!startup.Enabled || AutoStartCheck.IsChecked != true || RememberLogin.IsChecked != true) throw new InvalidOperationException("첫 실행 기본값(자동 실행·자동 로그인) 설정 실패");
            var loginPreview=Path.Combine(Path.GetDirectoryName(Path.GetFullPath(Environment.GetEnvironmentVariable("SCHOOL_UI_OUTPUT")??"artifacts/client-preview.png"))!,"school-login.png");
            Directory.CreateDirectory(Path.GetDirectoryName(loginPreview)!);SavePreview(this,loginPreview);
            try { startup.SetEnabled(true); if (!startup.Enabled || !WindowsStartup.Command.EndsWith(" --startup", StringComparison.Ordinal)) throw new InvalidOperationException("자동 실행 등록 실패"); }
            finally { startup.SetEnabled(false); }
            if (startup.Enabled) throw new InvalidOperationException("자동 실행 해제 실패");
            ServerAddress.Text = Environment.GetEnvironmentVariable("SCHOOL_UI_SERVER") ?? ServerAddress.Text;
            if(!Uri.TryCreate(ServerAddress.Text,UriKind.Absolute,out var verificationAddress)||!verificationAddress.IsLoopback||verificationAddress.Scheme!="http")throw new InvalidOperationException("화면 검사는 로컬 HTTP 가상 서버만 사용합니다.");
            var verificationServer=ServerAddress.Text;
            foreach(var address in new[]{"https://192.0.2.10:5443","https://192.0.2.11:5443"})
            {
                PasswordBox.Password="synthetic-not-a-password";RememberLogin.IsChecked=true;Favorites.Add("synthetic-school-member");File.WriteAllText(savedLogin.FilePath,"synthetic-session-marker");
                ServerAddress.Text=address;
                if(savedLogin.Exists||PasswordBox.Password.Length!=0||RememberLogin.IsChecked==true||Favorites.Count!=0)throw new InvalidOperationException("학교 변경 시 이전 학교 로그인·즐겨찾기 분리 실패");
            }
            ServerAddress.Text=verificationServer;SavePreferences();
            UsernameBox.Text = Environment.GetEnvironmentVariable("SCHOOL_UI_USER") ?? "admin";
            RememberLogin.IsChecked = true;
            PasswordBox.Password = Environment.GetEnvironmentVariable("SCHOOL_UI_PASSWORD") ?? ""; await SignIn();
            if(Environment.GetEnvironmentVariable("YY_SCREEN_TOUR") is{Length:>0} tour)
            {
                // The two windows a signed-in person never sees again are opened so that they are pictured as well.
                new RegistrationWindow(ServerAddress.Text){Owner=this}.Show();new StaffActivationWindow(Api!){Owner=this}.Show();
                await new ScreenTour(tour).Run(this);exiting=true;System.Windows.Application.Current.Shutdown(0);return;
            }
            if(Environment.GetEnvironmentVariable("YY_WINDOW_ORDER_UI_ONLY")=="1")
            {
                await VerifyWindowOrder();return;
            }
            if(Environment.GetEnvironmentVariable("YY_SUBMISSION_UI_ONLY")=="1")
            {
                if(Api?.Session?.User is null)throw new InvalidOperationException("제출 화면 시운행 로그인 실패");
                var submissionOutput=Path.GetDirectoryName(Path.GetFullPath(Environment.GetEnvironmentVariable("SCHOOL_UI_OUTPUT")!))!;
                var work=new WorkWindow(this,Environment.GetEnvironmentVariable("YY_SUBMISSION_PREVIEW_ID"));work.Show();await work.VerifySubmissionLayout(SavePreview,submissionOutput);work.Close();await SignOut();exiting=true;System.Windows.Application.Current.Shutdown(0);return;
            }
            var saved = File.ReadAllBytes(savedLogin.FilePath);
            if (System.Text.Encoding.UTF8.GetString(saved).Contains(Environment.GetEnvironmentVariable("SCHOOL_UI_PASSWORD")!)) throw new InvalidOperationException("비밀번호 저장 금지 검증 실패");
            var originalUser = Api!.Session!.User!.Id;
            await Disconnect(); File.WriteAllBytes(savedLogin.FilePath, saved); await TryAutomaticLogin();
            if (Api?.Session?.User?.Id != originalUser || Workspace.Visibility != Visibility.Visible || PasswordBox.Password.Length != 0) throw new InvalidOperationException("암호화 정보로 자동 로그인 복원 실패");
            var presenceDirectory=Path.GetDirectoryName(Path.GetFullPath(Environment.GetEnvironmentVariable("SCHOOL_UI_OUTPUT")??"artifacts/client-preview.png"))!;
            Directory.CreateDirectory(presenceDirectory);await VerifyPresenceUi(presenceDirectory);
            if (Width > 460 || people.Length == 0) throw new InvalidOperationException("조직도 크기 또는 교직원 목록 오류");
            Person[] VisibleContacts()
            {
                var found = new List<Person>();
                void Visit(ItemsControl parent) { foreach (var row in parent.Items.OfType<TreeViewItem>()) { if (row.Tag is Person contact) found.Add(contact); Visit(row); } }
                Visit(OrganizationTree); return found.ToArray();
            }
            var me = Api!.Session!.User!;
            for (var i = 0; i < 30 && !people.Any(p => p.Id == me.Id && p.Online); i++) { await Task.Delay(50); await RefreshPeople(); }
            PeopleSearch.Text = me.Name;
            if (!VisibleContacts().Any(p => p.Id == me.Id) || VisibleContacts().Any(p => !p.Label.Contains(me.Name, StringComparison.OrdinalIgnoreCase))) throw new InvalidOperationException("조직도 검색 실패");
            PeopleSearch.Clear(); OnlineFilter.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            if (!VisibleContacts().Any() || VisibleContacts().Any(p => !p.Available)) throw new InvalidOperationException("접속 중 필터 실패");
            AllFilter.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            if (VisibleContacts().Length != people.Length) throw new InvalidOperationException("전체 교직원 필터 실패");
            // A new PC starts with the small roster; the checks below look at the large one (photos and presence marks), then switch.
            if(!CompactRoster)throw new InvalidOperationException("새 PC의 조직도 보기가 '작게'가 아님");SetCompactRoster(false);
            foreach(var contact in OrganizationTree.Items.OfType<TreeViewItem>().SelectMany(r=>r.Items.OfType<TreeViewItem>()).SelectMany(r=>r.Items.OfType<TreeViewItem>()))
            {
                if(contact.Tag is not Person person||contact.Header is not Grid panel)continue;
                var mark=panel.Children.OfType<Grid>().Single();
                if(mark.ToolTip?.ToString()!=person.Presence||ToolTipService.GetInitialShowDelay(mark)!=500)throw new InvalidOperationException("접속 상태 마우스 안내 표시 실패");
                var dot=mark.Children.OfType<System.Windows.Shapes.Ellipse>().Single();
                if(dot.Width!=10||!SystemParameters.HighContrast&&!person.Online&&!person.Mobile&&((SolidColorBrush)dot.Fill).Color!=Colors.White)throw new InvalidOperationException("아바타 접속 표시 실패");
            }
            if (OrganizationTree.Items.OfType<TreeViewItem>().SelectMany(r => r.Items.OfType<TreeViewItem>()).Any(r => !r.IsExpanded)) throw new InvalidOperationException("필터 변경 시 부서 펼침 상태 유지 실패");
            if (System.Windows.Shell.WindowChrome.GetWindowChrome(this)?.CaptionHeight != 38) throw new InvalidOperationException("제목줄 적용 실패");
            var output = Environment.GetEnvironmentVariable("SCHOOL_UI_OUTPUT") ?? "artifacts/client-preview.png";
            var directory = Path.GetDirectoryName(Path.GetFullPath(output))!; Directory.CreateDirectory(directory);
            static System.Collections.Generic.IEnumerable<DependencyObject> Descendants(DependencyObject parent)
            {for(var i=0;i<VisualTreeHelper.GetChildrenCount(parent);i++){var child=VisualTreeHelper.GetChild(parent,i);yield return child;foreach(var nested in Descendants(child))yield return nested;}}
            var navigationButtons=Descendants(Workspace).OfType<System.Windows.Controls.Button>().Where(b=>b.Style==(Style)FindResource("RailButton")).ToArray();
            if(Descendants(NavigationRail).OfType<ScrollViewer>().Any()||NavigationItems.Children.OfType<TextBlock>().Any())throw new InvalidOperationException("툴바 스크롤 또는 연락처 분류가 남아 있습니다.");
            foreach(var size in new[]{(Width:450d,Height:820d),(Width:450d,Height:760d),(Width:380d,Height:580d),(Width:450d,Height:820d)})
            {
                Width=size.Width;Height=size.Height;UpdateLayout();UpdateNavigationLayout();UpdateLayout();
                await Dispatcher.InvokeAsync(()=>{},DispatcherPriority.Render);
                foreach(var button in navigationButtons)
                {
                    if(!button.IsVisible)continue;
                    var buttonBounds=button.TransformToAncestor(NavigationLayout).TransformBounds(new Rect(button.RenderSize));
                    if(buttonBounds.Top<-.5||buttonBounds.Bottom>NavigationLayout.ActualHeight+.5)throw new InvalidOperationException($"스크롤 없는 툴바 범위 초과 ({size.Width}×{size.Height})");
                    var icons=Descendants(button).OfType<System.Windows.Shapes.Path>().ToArray();
                    if(icons.Where(i=>i.Width>=22).Any(i=>!i.IsVisible))throw new InvalidOperationException("왼쪽 메뉴 아이콘 표시 실패");
                    foreach(var label in Descendants(button).OfType<TextBlock>().Where(t=>t.IsVisible&&!t.Name.EndsWith("BadgeText",StringComparison.Ordinal)))
                    {
                        var bounds=label.TransformToAncestor(button).TransformBounds(new Rect(label.RenderSize));
                        if(bounds.Left<button.Padding.Left-.5||bounds.Right>button.ActualWidth-button.Padding.Right+.5||bounds.Top<button.Padding.Top-.5||bounds.Bottom>button.ActualHeight-button.Padding.Bottom+.5)
                            throw new InvalidOperationException($"왼쪽 메뉴 글씨 잘림: {label.Text} ({size.Width}×{size.Height})");
                    }
                }
                SavePreview(this,Path.Combine(directory,$"navigation-{size.Width:0}x{size.Height:0}-preview.png"));
            }
            File.WriteAllText(Path.Combine(directory,"navigation-ui-checks.json"),JsonSerializer.Serialize(new{noScroll=true,compactText=true,railIcons=true,retiredAppMenusAbsent=true,windowSizes=new[]{"450x820","450x760","380x580"},realSchoolData=false}));
            SavePreview(this, output);
            // A server that does not answer shows plain words (not Windows' socket text) and the line clears once it answers again.
            using (var nowhere = new Api("https://127.0.0.1:9/"))
            {
                Exception? dropped = null;
                try { await nowhere.Get<JsonElement>("server-info"); } catch (Exception e) { dropped = e; }
                if (dropped is not System.Net.Http.HttpRequestException || dropped.Message != Api.Explain(dropped) || !dropped.Message.StartsWith("학교 서버")) throw new InvalidOperationException("서버 연결 실패 문구 오류: " + dropped?.Message);
                var before = (StatusLabel.Text, ConnectionLabel.Text);
                await Run(() => Task.FromException(dropped));
                if (StatusLabel.Text != ServerQuiet || !StatusTone.IsProblem(StatusLabel.Text) || ConnectionLabel.Text != "학교 서버 응답 없음 · 다시 연결 중") throw new InvalidOperationException("서버 응답 없음 안내 오류");
                UpdateLayout(); SavePreview(this, Path.Combine(directory, "server-quiet-preview.png"));
                await Run(() => Task.CompletedTask);
                if (StatusLabel.Text.Length > 0 || ConnectionLabel.Text.Contains("응답 없음")) throw new InvalidOperationException("서버가 다시 답한 뒤에도 연결 오류 문구가 남음");
                (StatusLabel.Text, ConnectionLabel.Text) = before;
            }
            var originalTheme = Appearance.Selected; var originalGlass = Appearance.Glass;
            var themedInbox = OpenMailbox("received"); await themedInbox.Reload();
            var themeDialog = new AppearanceWindow(this); themeDialog.Show();
            var appearancePanel=(StackPanel)((ScrollViewer)themeDialog.Content).Content;
            var choices = appearancePanel.Children.OfType<ComboBox>().Single(c=>System.Windows.Automation.AutomationProperties.GetName(c)=="메신저 색상 테마");
            var awayChoice=appearancePanel.Children.OfType<ComboBox>().Single(c=>System.Windows.Automation.AutomationProperties.GetName(c)=="자동 자리비움 시간");awayChoice.SelectedIndex=2;
            if(JsonSerializer.Deserialize<Preferences>(File.ReadAllText(Path.Combine(LocalDirectory,"preferences.json")))!.IdleMinutes!=10)throw new InvalidOperationException("자리비움 시간 저장 실패");awayChoice.SelectedIndex=1;
            var rosterSize=appearancePanel.Children.OfType<ComboBox>().Single(c=>System.Windows.Automation.AutomationProperties.GetName(c)=="조직도 보기");
            double PersonRowHeight(){OrganizationTree.UpdateLayout();var heights=new List<double>();void Visit(ItemsControl parent){foreach(var row in parent.Items.OfType<TreeViewItem>()){if(row.Tag is Person&&row.Header is FrameworkElement header&&header.ActualHeight>0)heights.Add(header.ActualHeight+8);Visit(row);}}Visit(OrganizationTree);return heights.Count==0?0:heights.Average();}
            var largeRow=PersonRowHeight();rosterSize.SelectedIndex=1;await Dispatcher.InvokeAsync(()=>{},DispatcherPriority.Render);var smallRow=PersonRowHeight();
            if(!CompactRoster||!JsonSerializer.Deserialize<Preferences>(File.ReadAllText(Path.Combine(LocalDirectory,"preferences.json")))!.CompactRoster)throw new InvalidOperationException("조직도 작게 보기 저장 실패");
            if(largeRow==0||smallRow>largeRow*0.6)throw new InvalidOperationException($"조직도 작게 보기가 충분히 작지 않습니다: {largeRow:0}→{smallRow:0}");
            SavePreview(this,Path.Combine(directory,"organization-compact-preview.png"));
            rosterSize.SelectedIndex=0;await Dispatcher.InvokeAsync(()=>{},DispatcherPriority.Render);
            var glass = appearancePanel.Children.OfType<System.Windows.Controls.CheckBox>().Single();
            foreach (var palette in Appearance.Palettes)
            {
                choices.SelectedIndex = Array.IndexOf(Appearance.Palettes, palette);
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
                var preferences = JsonSerializer.Deserialize<Preferences>(File.ReadAllText(Path.Combine(LocalDirectory, "preferences.json")))!;
                if (preferences.ThemeId != palette.Id || ((SolidColorBrush)FindResource("Blue")).Color != (Color)ColorConverter.ConvertFromString(palette.Accent)) throw new InvalidOperationException("화면 색상 적용·저장 실패");
                if (((SolidColorBrush)themedInbox.ReceivedTab.Foreground).Color != ((SolidColorBrush)FindResource("Blue")).Color) throw new InvalidOperationException("열린 메시지 창의 테마 변경 실패");
                var tile = ((GeometryDrawing)((DrawingGroup)((DrawingImage)FindResource("ProductMark")).Drawing).Children[0]).Brush;
                if (((SolidColorBrush)tile).Color != (Color)ColorConverter.ConvertFromString(palette.Accent) || !ReferenceEquals(Icon, FindResource("AppIcon")) || !ReferenceEquals(themedInbox.Icon, Icon)) throw new InvalidOperationException("마크·창 아이콘이 화면 색상을 따라가지 않음");
                SavePreview(this, Path.Combine(directory, "theme-" + palette.Id + ".png"));
            }
            glass.IsChecked = false;
            if (JsonSerializer.Deserialize<Preferences>(File.ReadAllText(Path.Combine(LocalDirectory, "preferences.json")))!.Glass || ((SolidColorBrush)FindResource("Glass")).Color.A != 255) throw new InvalidOperationException("유리 효과 해제·저장 실패");
            SavePreview(themeDialog, Path.Combine(directory, "appearance-preview.png")); themeDialog.Close(); themedInbox.Close();
            Appearance.Apply("unknown-theme", true);
            if (Appearance.Selected != "blue") throw new InvalidOperationException("잘못된 색상 설정 복구 실패");
            Appearance.Apply(originalTheme, originalGlass); RefreshAppearance(); SavePreferences();
            foreach (var state in new[] { false, true })
            {
                var menu = PersonMenu(people[0] with { Online = state,Away=false,Mobile=false });
                var headers = menu.Items.OfType<MenuItem>().Select(m => m.Header?.ToString()).ToArray();
                if (headers[0] != (state ? "온라인" : "오프라인") || headers.Any(h => h?.Contains("일정") == true || h?.Contains("알림톡") == true)) throw new InvalidOperationException("접속 상태별 메뉴 검증 실패");
                menu.PlacementTarget = OrganizationTree; menu.IsOpen = true;
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
                var border = menu.Items.Count > 0 ? (Visual)menu : menu;
                var menuBitmap = new RenderTargetBitmap((int)menu.ActualWidth, (int)menu.ActualHeight, 96, 96, PixelFormats.Pbgra32); menuBitmap.Render(border);
                var menuEncoder = new PngBitmapEncoder(); menuEncoder.Frames.Add(BitmapFrame.Create(menuBitmap));
                using (var file = File.Create(Path.Combine(directory, state ? "online-menu.png" : "offline-menu.png"))) menuEncoder.Save(file);
                menu.IsOpen = false;
            }
            var inbox = OpenMailbox("received"); await inbox.Reload();
            var messages = await Api!.Get<MessageItem[]>("api/messages?box=received");
            if (messages.Length == 0) throw new InvalidOperationException("메시지 검증 데이터 없음");
            await inbox.ShowMessage(messages[0].Id); SavePreview(inbox, Path.Combine(directory, "mailbox-preview.png"));
            Archive.Verify(Archive.Merge(await Api.Get<Detail>("api/messages/"+messages[0].Id)));
            // A reply sent back twice reads "답장:" once and folds under the message it answers.
            var self = Api.Session!.User!.Id;
            foreach (var subject in new[] { "협의회 안건", "답장: 답장: 협의회 안건" })
                await Api.Send<JsonElement>(HttpMethod.Post, "api/messages", new { clientId = Guid.NewGuid().ToString("N"), title = subject, body = "가상 협의 안건입니다.", recipientIds = new[] { self }, attachmentIds = Array.Empty<string>(), all = false });
            await inbox.Reload();
            var (closedRows, openRows) = inbox.VerifyThread("협의회 안건");
            if (closedRows != 1 || openRows != 2) throw new InvalidOperationException($"답장 대화 펼치기 실패: 접힘 {closedRows}줄, 펼침 {openRows}줄");
            SavePreview(inbox, Path.Combine(directory, "mailbox-thread-preview.png"));
            ((System.Windows.Controls.Button)inbox.Template.FindName("CloseAction", inbox)).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            for (var i = 0; i < 20 && inbox.IsVisible; i++) await Task.Delay(25);
            if (inbox.IsVisible) throw new InvalidOperationException("제목줄 닫기 버튼 실패");
            await WriteMessage(); await WriteMessage(); var composing = SessionWindows.OfType<ComposeWindow>().ToArray();
            if (composing.Length != 2 || !IsEnabled || composing[0].IsEnabled != true || composing[0].Left == composing[1].Left) throw new InvalidOperationException("메시지 창 여러 개 열기 실패");
            foreach (var window in composing) window.CloseUnsaved();
            var compose = new ComposeWindow(this, people, null, "학년 협의회 일정 안내",people.Select(p=>p.Id).Take(2).ToArray()); compose.Show();
            compose.BodyBox.Text = "다음 주 화요일 7교시에 학년 협의회가 있습니다. 협의 안건을 미리 보내 주세요.";compose.VerifyEditor(); SavePreview(compose, Path.Combine(directory, "compose-preview.png"));
            compose.ScheduleSend.IsChecked=true;SavePreview(compose,Path.Combine(directory,"scheduled-compose-preview.png"));compose.ScheduleSend.IsChecked=false;
            compose.SendButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            for (var i = 0; i < 100 && compose.IsVisible; i++) await Task.Delay(100);
            if (compose.IsVisible) throw new InvalidOperationException("작성 창 전송 실패: " + compose.Feedback.Text);
            if (!(await Api.Get<MessageItem[]>("api/messages?box=sent")).Any(m => m.Title == "학년 협의회 일정 안내" || Archive.Load(m.Id)?.Message.Title == "학년 협의회 일정 안내")) throw new InvalidOperationException("전송 기록 없음");
            var recallCheck=OpenMailbox("sent");await recallCheck.VerifyRecallState();recallCheck.Close();
            await VerifyMessageExtras(directory);
            var registration = new RegistrationWindow(ServerAddress.Text) { Owner = this }; registration.Show();
            registration.NameBox.Text = "가입신청교사"; registration.DepartmentBox.Text = "교무기획부";
            registration.PasswordBox.Password = registration.ConfirmBox.Password = Environment.GetEnvironmentVariable("SCHOOL_UI_PASSWORD")!;
            registration.SubmitButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            for (var i = 0; i < 50 && !registration.SubmitButton.Content.ToString()!.StartsWith("신청 완료", StringComparison.Ordinal); i++) await Task.Delay(100);
            if (!registration.SubmitButton.Content.ToString()!.StartsWith("신청 완료", StringComparison.Ordinal)) throw new InvalidOperationException("Windows 계정 신청 실패: " + registration.Feedback.Text);
            SavePreview(registration, Path.Combine(directory, "registration-preview.png")); registration.Close();
            await VerifyFeatureUi(directory);
            await SignOut();
            if (savedLogin.Exists || RememberLogin.IsChecked == true) throw new InvalidOperationException("로그아웃 시 자동 로그인 삭제 실패");
            SavePreview(this, Path.Combine(directory, "login-preview.png"));
            exiting = true; System.Windows.Application.Current.Shutdown(0);
        }
        catch (Exception error) { Directory.CreateDirectory("artifacts"); File.WriteAllText("artifacts/ui-error.txt", error.ToString()); exiting = true; System.Windows.Application.Current.Shutdown(1); }
    }
}
record Preferences(string ServerAddress, string Username, bool Quiet, string[] Favorites, bool DoNotDisturb = false, bool AutoLogin = false, string ThemeId = "blue", bool Glass = true,int IdleMinutes=5,string SchoolName="",string SchoolAddress="",string[]? MutedRooms=null,bool CompactRoster=true,string[]? PinnedRooms=null,int Layout=0,double MailboxListWidth=330,double ChatOpacity=1,bool ChatTopmost=false,bool ReadNotices=true);
// A person's right-click menu in the 조직도, made when it is first opened: built for every row at every redraw, the
// menus cost more than the rows themselves.
sealed class PersonRowMenu(Action<ContextMenu> build) : ContextMenu
{
    bool built;
    public void Build() { if (built) return; built = true; build(this); }
    protected override void OnOpened(RoutedEventArgs e) { Build(); base.OnOpened(e); }
}
