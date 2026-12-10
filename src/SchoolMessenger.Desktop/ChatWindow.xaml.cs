using System.Collections.ObjectModel;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SchoolMessenger.Contracts;

namespace SchoolMessenger.Desktop;

public partial class ChatWindow : Window, IUnsaved
{
    readonly MainWindow main;
    readonly Person[] people;
    readonly ObservableCollection<SourceFile> files = [];
    // The talk on screen: new lines are added to the end instead of the whole conversation being drawn again.
    readonly ObservableCollection<ChatEntry> lines = [];
    long readUpTo;
    bool sendAgain;
    System.Windows.Threading.DispatcherTimer? readTimer;
    ChatRoom? menuRoom;
    int shown = 100;
    ChatPending? pending;
    bool busy, refreshing, suppressSelection;
    int selectionVersion;
    // Two kinds of chat window: the list of rooms, and one window per room (several can be open). A room opened from the
    // list, the roster or a notice gets its own window; the list only lists, pins and opens.
    readonly bool single;
    string? only;
    public bool Single => single;
    public string? RoomId => single ? only : null;
    // A line that went out but was not confirmed is kept on this PC; words and files still waiting are not.
    public bool Unsaved => single && pending is null && (files.Count > 0 || !string.IsNullOrWhiteSpace(BodyBox.Text));
    string DraftPath(string room) => Path.Combine(main.LocalDirectory, $"chat-{main.Api!.Session!.User!.Id}-{room}.json");
    public ChatWindow(MainWindow main, Person[] people, string[]? selected = null, string? room = null)
    {
        this.main = main; this.people = people; main.RegisterWorkWindow(this); InitializeComponent(); FilesList.ItemsSource = files; MessagesList.ItemsSource = lines; StatusTone.Watch(Feedback); ChatEntry.Me = main.Api?.Session?.User?.Id;
        single = room is not null || selected is { Length: > 0 }; only = room;
        if (single) { ListColumn.Width = new GridLength(0); ListPane.Visibility = Visibility.Collapsed; Width = 560; MinWidth = 420; }
        else { ListColumn.Width = new GridLength(1, GridUnitType.Star); RoomColumn.Width = new GridLength(0); ListPane.BorderThickness = new Thickness(0); ChatPane.Visibility = Visibility.Collapsed; Grid.SetColumn(EmptyHost, 0); EmptyHost.Margin = new Thickness(0, 64, 0, 0); Width = 340; MinWidth = 300; Title = "교무톡 · 채팅 목록"; }
        main.ChatChanged += Changed;
        SourceInitialized += (_, _) => ApplyLook();
        Closed += (_, _) => { main.ChatChanged -= Changed; DiscardFiles(); };
        // Someone reading another window has not read the new message yet; coming back here does.
        Loaded += async (_, _) => { await Run(async () => { if (selected is { Length: > 0 }) await CreateRoom(selected, ""); else await ReloadRooms(room); }); Activated += async (_, _) => await Run(Refresh); };
        PreviewKeyDown += async (_, e) => { if (!ClipboardFiles.IsPaste(e)) return; var paths = ClipboardFiles.Take(); if (paths.Length == 0) return; e.Handled = true; await Run(() => AddPaths(paths)); };
        AllowDrop = true;
        PreviewDragOver += (_, e) => { if (e.Data.GetDataPresent(DataFormats.FileDrop)) { e.Effects = RoomId is not null && !busy && pending is null ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; } };
        PreviewDrop += async (_, e) => { if (e.Data.GetData(DataFormats.FileDrop) is string[] paths) { e.Handled = true; await Run(() => AddPaths(paths)); } };
    }
    async Task Run(Func<Task> action) { try { await action(); } catch (Exception error) { Feedback.Text = error.Message; } }
    async void Changed(string _) => await Run(Refresh);
    // A new room (or the existing one with the same person) opens in its own window; a room window being created becomes it.
    public async Task<string> CreateRoom(string[] ids, string name)
    {
        var id = (await main.Api!.Send<JsonElement>(HttpMethod.Post, "api/chats", new { memberIds = ids, name })).GetProperty("id").GetString()!;
        if (single && only is null) { only = id; await ReloadRooms(id); }
        else { await ReloadRooms(); main.OpenChatRoom(id); }
        return id;
    }
    public async Task ShowRoom(string room) { if (single && room == only) await ReloadRooms(room); else main.OpenChatRoom(room); }
    // Pinned rooms first, the last pinned on top; the rest keep the server's order (newest talk first).
    ChatRoom[] Order(IEnumerable<ChatRoom> rooms) => rooms.OrderBy(r => main.PinnedRooms.IndexOf(r.Id) is var at and >= 0 ? at : int.MaxValue).ToArray();
    async void NewRoom(object sender, RoutedEventArgs e)
    { var picker = new RecipientWindow(main, people.Where(p => p.Id != main.Api!.Session!.User!.Id).ToArray(), true); if (picker.ShowDialog() == true) await Run(() => CreateRoom(picker.SelectedIds, picker.RoomName)); }
    async Task ReloadRooms(string? select = null)
    {
        if (busy || pending is not null) return;
        var result = Order((await main.Archive.LocalRooms(await main.Api!.Get<ChatRoom[]>("api/chats"))).Select(r => r with { SelfId = main.Api!.Session!.User!.Id, Muted = main.MutedRooms.Contains(r.Id), Pinned = main.PinnedRooms.Contains(r.Id) }));
        var chosen = (Rooms.SelectedItem as ChatRoom)?.Id;
        suppressSelection = true; Rooms.ItemsSource = result; Rooms.SelectedItem = result.FirstOrDefault(r => r.Id == (single ? only : chosen)); suppressSelection = false;
        // A room window whose room is gone (left, or removed from the list) closes.
        if (single && only is not null && Rooms.SelectedItem is null) { Close(); return; }
        UpdateHead();
        if (single && select is not null) SelectRoom(this, null!);
    }
    void UpdateHead()
    {
        var hasRooms = Rooms.Items.Count > 0;
        if (single) ChatPane.Visibility = Visibility.Visible; EmptyHost.Visibility = hasRooms || single ? Visibility.Collapsed : Visibility.Visible;
        if (!hasRooms && EmptyHost.Content is null) { var start = new Button { Content = "새 대화방" }; start.SetResourceReference(StyleProperty, "PrimaryButton"); start.Click += NewRoom; EmptyHost.Content = AdminUi.Empty("아직 대화방이 없습니다", "동료를 골라 대화를 시작하세요.", start); }
        if (!single || Rooms.SelectedItem is not ChatRoom room) return;
        RoomTitle.Text = room.Display; MembersLabel.Text = room.Participants; Title = "교무톡 · " + room.Display;
        BellIcon.Data = (Geometry)FindResource(room.Muted ? "BellOff" : "BellOn"); BellButton.ToolTip = room.Muted ? "이 방 알림 켜기" : "이 방 알림 끄기";
        System.Windows.Automation.AutomationProperties.SetName(BellButton, (string)BellButton.ToolTip);
    }
    // Opening the menu on another room leaves the chosen room as it was.
    void KeepSelection(object sender, MouseButtonEventArgs e) => e.Handled = true;
    void RoomMenu(object sender, ContextMenuEventArgs e)
    {
        menuRoom = (ItemsControl.ContainerFromElement(Rooms, (DependencyObject)e.OriginalSource) as ListBoxItem)?.DataContext as ChatRoom;
        if (menuRoom is null) { e.Handled = true; return; }
        MuteItem.Header = menuRoom.Muted ? "이 방 알림 켜기" : "이 방 알림 끄기"; MuteGlyph.Data = (Geometry)FindResource(menuRoom.Muted ? "BellOn" : "BellOff"); LeaveItem.Header = menuRoom.Direct ? "목록에서 지우기" : "대화방 나가기"; PinItem.Header = menuRoom.Pinned ? "고정 해제" : "위에 고정";
    }
    async void RenameRoom(object sender, RoutedEventArgs e)
    {
        if (menuRoom is not { } room) return;
        var box = new TextBox { Text = room.Display, MaxLength = 100, Margin = new Thickness(0, 12, 0, 0) };
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(AdminUi.Heading("대화방 이름 바꾸기")); panel.Children.Add(box);
        var note = AdminUi.Label("내 화면에서만 바뀝니다. 비워 두면 원래 이름으로 돌아갑니다.", "Muted", 12); note.Margin = new Thickness(0, 8, 0, 16); panel.Children.Add(note);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right }; panel.Children.Add(buttons);
        var cancel = new Button { Content = "취소", IsCancel = true, Margin = new Thickness(0, 0, 8, 0) }; cancel.SetResourceReference(StyleProperty, "SubtleButton"); buttons.Children.Add(cancel);
        var save = new Button { Content = "저장", IsDefault = true }; save.SetResourceReference(StyleProperty, "PrimaryButton"); buttons.Children.Add(save);
        var host = new Border { Child = panel }; host.SetResourceReference(Border.BackgroundProperty, "Surface");
        var dialog = new Window { Title = "교무톡 · 채팅", Owner = this, Width = 380, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = host, Style = (Style)FindResource("SchoolWindow") };
        save.Click += (_, _) => dialog.DialogResult = true;
        dialog.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        if (dialog.ShowDialog() != true) return;
        await Run(async () => { await main.Api!.Send<JsonElement>(HttpMethod.Post, $"api/chats/{room.Id}/name", new { name = box.Text }); await ReloadRooms(); });
    }
    async void PinRoom(object sender, RoutedEventArgs e) { if (menuRoom is { } room) await Run(() => SetPinned(room.Id, !room.Pinned)); }
    public async Task SetPinned(string room, bool pinned)
    {
        main.PinnedRooms.Remove(room); if (pinned) main.PinnedRooms.Insert(0, room);
        main.SavePreferences(); await ReloadRooms();
    }
    async void MuteRoom(object sender, RoutedEventArgs e) { if (menuRoom is { } room) await Run(() => SetMuted(room)); }
    async void ToggleMute(object sender, RoutedEventArgs e) { if (Rooms.SelectedItem is ChatRoom room) await Run(() => SetMuted(room)); }
    async Task SetMuted(ChatRoom room)
    {
        if (!main.MutedRooms.Add(room.Id)) main.MutedRooms.Remove(room.Id);
        main.SavePreferences(); await ReloadRooms(); main.RefreshBadges("chat");
    }
    async void LeaveRoom(object sender, RoutedEventArgs e)
    {
        if (menuRoom is not { } room) return;
        var warning = room.Direct ? $"{room.Display} 대화를 내 목록에서 지울까요?\n상대방의 대화는 그대로이고, 상대방이 새 메시지를 보내면 다시 나타납니다." : $"{room.Display} 대화방에서 나갈까요?\n나간 뒤에는 이 대화방을 다시 볼 수 없습니다.";
        if (Notice.Show(this, warning, room.Direct ? "목록에서 지우기" : "대화방 나가기", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        await Run(async () => { await main.Api!.Send<JsonElement>(HttpMethod.Post, $"api/chats/{room.Id}/leave"); if (!room.Direct) main.Archive.DropRoom(room.Id); main.MutedRooms.Remove(room.Id); main.PinnedRooms.Remove(room.Id); main.SavePreferences(); await ReloadRooms(); main.RefreshChatWindows(); });
    }
    void OpenRoom(object sender, MouseButtonEventArgs e)
    {
        if (single || e.ChangedButton != MouseButton.Left) return;
        // The empty part of the list is no room.
        if (ItemsControl.ContainerFromElement(Rooms, (DependencyObject)e.OriginalSource) is ListBoxItem { DataContext: ChatRoom room }) main.OpenChatRoom(room.Id);
    }
    void RoomKey(object sender, KeyEventArgs e)
    {
        if (single || e.Key != Key.Enter || Rooms.SelectedItem is not ChatRoom room) return;
        e.Handled = true; main.OpenChatRoom(room.Id);
    }
    async void SelectRoom(object sender, SelectionChangedEventArgs e)
    {
        if (suppressSelection) return;
        // In the list a click only chooses the room; a double click (or Enter) opens it in its own window.
        if (!single || RoomId is null || Rooms.SelectedItem is not ChatRoom) return;
        var room = (ChatRoom)Rooms.SelectedItem; selectionVersion++; shown = 100; DiscardFiles(); pending = null; lines.Clear(); readUpTo = 0;
        UpdateHead(); BodyBox.Clear(); Feedback.Text = "";
        try
        {
            var path = DraftPath(room.Id);
            if (File.Exists(path))
            {
                var draft = JsonSerializer.Deserialize<ChatPending>(File.ReadAllText(path));
                if (draft?.Server == main.Api!.Address.ToString() && draft.RoomId == room.Id) { pending = draft; BodyBox.Text = draft.Body; Freeze(true); Feedback.Text = "전송 결과 미확인. 보내기를 눌러 같은 대화를 재시도하세요."; }
            }
            await LoadMessages(false);
        }
        catch (Exception error) { Feedback.Text = error.Message; }
    }
    public async Task Refresh()
    { if (refreshing || busy || main.Api is null) return; refreshing = true; try { await LoadMessages(false); if (pending is null) await ReloadRooms(); } finally { refreshing = false; } }
    async Task LoadMessages(bool older)
    {
        var room = RoomId; var version = selectionVersion; if (room is null || main.Api is null) return;
        await main.Archive.KeepRoom(room);
        if (room != RoomId || version != selectionVersion) return;
        var all = main.Archive.ChatEntries(room); if (older) shown += 100;
        var tail = all.TakeLast(shown).ToArray();
        // Only what is new is added; the rest stays drawn. Earlier lines (더 보기) or another room draw the list again.
        if (!older && lines.Count > 0 && tail.Any(e => e.Sequence == lines[^1].Sequence)) { foreach (var entry in tail.Where(e => e.Sequence > lines[^1].Sequence)) lines.Add(entry); }
        else { lines.Clear(); foreach (var entry in tail) lines.Add(entry); }
        OlderButton.Visibility = all.Length > shown ? Visibility.Visible : Visibility.Collapsed;
        LocalNote.Visibility = all.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!older) { MessagesScroll.ScrollToBottom(); if (all.Length > 0 && IsActive) await MarkRead(room, all[^1].Sequence); }
    }
    async Task MarkRead(string room, long sequence)
    {
        if (main.Api is null || sequence <= Math.Max(readUpTo, ((ChatRoom?)Rooms.SelectedItem)?.LastRead ?? 0)) return;
        await main.Api.Send<JsonElement>(HttpMethod.Post, $"api/chats/{room}/read", new { sequence }); readUpTo = sequence; main.ChatRead(room);
    }
    // A line pushed by the server: the room window adds it (and, while looked at, marks it read a second later, once for a
    // burst); the list moves the room up with its newest words and count, without asking the server.
    public void Arrived(string room, ChatEntry[] entries)
    {
        if (single)
        {
            if (room != only || pending is not null && busy) { if (room == only) _ = Run(() => LoadMessages(false)); return; }
            var last = lines.Count > 0 ? lines[^1].Sequence : 0;
            var near = MessagesScroll.VerticalOffset >= MessagesScroll.ScrollableHeight - 40;
            foreach (var entry in entries.Where(e => e.Sequence > last)) lines.Add(entry);
            LocalNote.Visibility = lines.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (near || entries.Any(e => e.Mine)) MessagesScroll.ScrollToBottom();
            if (IsActive)
            {
                readTimer ??= new System.Windows.Threading.DispatcherTimer(TimeSpan.FromSeconds(1), System.Windows.Threading.DispatcherPriority.Background, async (_, _) => { readTimer!.Stop(); if (only is { } here && lines.Count > 0) await Run(() => MarkRead(here, lines[^1].Sequence)); }, Dispatcher);
                if (!readTimer.IsEnabled) readTimer.Start();
            }
            return;
        }
        if (Rooms.ItemsSource is not ChatRoom[] list || list.All(r => r.Id != room)) { _ = Run(() => ReloadRooms()); return; }
        var newest = entries[^1]; var me = main.Api?.Session?.User?.Id; var others = main.Reading(room) ? 0 : entries.Count(e => e.SenderId != me);
        var changed = list.Select(r => r.Id != room ? r : r with { Preview = SchoolMessenger.Shared.MessageText.Excerpt(newest.Body, 80), LastAt = Math.Max(r.LastAt, newest.CreatedAt), Unread = r.Unread + others }).OrderByDescending(r => r.LastAt);
        Relist(Order(changed)); UpdateHead();
    }
    internal bool Shows(string words) => lines.Any(e => e.Body.Contains(words));
    // Read in a room window: the list clears that room's number without asking the server.
    public void ReadElsewhere(string room)
    {
        if (single || Rooms.ItemsSource is not ChatRoom[] list || list.All(r => r.Id != room || r.Unread == 0)) return;
        Relist(list.Select(r => r.Id == room ? r with { Unread = 0 } : r).ToArray());
    }
    // The list drawn again keeps the chosen room chosen.
    void Relist(ChatRoom[] rooms)
    {
        var chosen = (Rooms.SelectedItem as ChatRoom)?.Id;
        suppressSelection = true; Rooms.ItemsSource = rooms; Rooms.SelectedItem = rooms.FirstOrDefault(r => r.Id == chosen); suppressSelection = false;
    }
    async void Older(object sender, RoutedEventArgs e) => await Run(() => LoadMessages(true));
    async void Attach(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Filter = "업무 자료|*.hwp;*.hwpx;*.pdf;*.doc;*.docx;*.xls;*.xlsx;*.ppt;*.pptx;*.txt;*.csv;*.png;*.jpg;*.jpeg;*.zip" };
        if (dialog.ShowDialog(this) != true) return;
        await Run(() => AddPaths(dialog.FileNames));
    }
    // Chosen, dropped or pasted (Ctrl+V of a capture or copied files) files wait under the box until sent.
    async Task AddPaths(string[] paths)
    {
        var room=RoomId;var api=main.Api;
        if(api is null||room is null)return;
        {
            await api.RefreshAttachmentLimit();if(busy||pending is not null||api!=main.Api||room!=RoomId)return;
            var added=paths.Where(File.Exists).Where(p=>files.All(f=>f.Path!=p)).Select(p=>new SourceFile(p)).ToArray();
            var sizes=files.Concat(added).Select(f=>f.Uploaded?.Size??f.KnownSize).ToArray();
            if(sizes.Length>10||sizes.Any(n=>n<=0)||sizes.Sum()>api.AttachmentLimit)throw new IOException($"첨부 합계는 {AttachmentLimits.Label(api.AttachmentLimit)}, 최대 10개입니다.");
            foreach(var file in added)files.Add(file);
        }
    }
    async void RemoveFile(object sender, RoutedEventArgs e)
    {
        if (pending is not null || busy || ((Button)sender).Tag is not SourceFile file) return;
        await Run(() => TakeBack(file));
    }
    async Task TakeBack(SourceFile file)
    {
        files.Remove(file); if (file.Uploaded is { } sent) await main.Api!.Send<JsonElement>(HttpMethod.Delete, $"api/attachments/{sent.Id}");
    }
    // A pasted capture waits under the box like a chosen file; the check takes it back off again.
    internal async Task<bool> VerifyPaste(IDataObject data)
    {
        var paths = ClipboardFiles.From(data); if (paths.Length != 1) return false;
        await AddPaths(paths); var added = files.Where(f => f.Path == paths[0]).ToArray();
        foreach (var file in added) files.Remove(file);
        return added.Length == 1 && Path.GetFileName(paths[0]).StartsWith("붙여넣은 사진", StringComparison.Ordinal) && new FileInfo(paths[0]).Length > 0;
    }
    // A pasted capture sent in the chat shows as a picture in its line.
    internal async Task<bool> VerifyPictureLine(IDataObject data)
    {
        await AddPaths(ClipboardFiles.From(data)); BodyBox.Text = "협의 자료 사진입니다"; await SendMessage();
        for (var i = 0; i < 100; i++) { UpdateLayout(); if (Below<Image>(MessagesList).Any()) return true; await Task.Delay(100); }
        return false;
        static IEnumerable<T> Below<T>(DependencyObject parent) where T : DependencyObject
        {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is T found) yield return found;
                foreach (var deeper in Below<T>(child)) yield return deeper;
            }
        }
    }
    // In the list one click chooses a room and a double click opens it; a click on the empty part opens nothing.
    internal async Task VerifyDoubleClick(string room)
    {
        var rooms = () => main.SessionWindows.OfType<ChatWindow>().Count(w => w.Single && w.RoomId == room);
        foreach (var open in main.SessionWindows.OfType<ChatWindow>().Where(w => w.Single).ToArray()) open.Close();
        Rooms.SelectedItem = Rooms.Items.OfType<ChatRoom>().Single(r => r.Id == room); UpdateLayout(); await Task.Delay(100);
        if (rooms() != 0) throw new InvalidOperationException("채팅 목록을 한 번 눌렀는데 대화방이 열림");
        await ReloadRooms(); UpdateLayout();
        if ((Rooms.SelectedItem as ChatRoom)?.Id != room) throw new InvalidOperationException("채팅 목록을 다시 그리면 고른 방이 풀림");
        void Twice(object source) => Rooms.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = MouseDoubleClickEvent, Source = source });
        Twice(Rooms); if (rooms() != 0) throw new InvalidOperationException("채팅 목록의 빈 곳을 두 번 눌렀는데 대화방이 열림");
        Twice((ListBoxItem)Rooms.ItemContainerGenerator.ContainerFromItem(Rooms.SelectedItem));
        for (var i = 0; i < 30 && rooms() != 1; i++) await Task.Delay(50);
        if (rooms() != 1) throw new InvalidOperationException("채팅 목록을 두 번 눌러도 대화방이 열리지 않음");
    }
    // A sent picture is only the picture: no file name, no date, no stand-in word; its menu saves and copies it.
    internal async Task VerifyPictureOnly(IDataObject data)
    {
        await AddPaths(ClipboardFiles.From(data)); BodyBox.Clear(); await SendMessage();
        Image? image = null;
        for (var i = 0; i < 100 && (image = EscClose.Below<Image>(MessagesList).LastOrDefault(p => lines[^1].OnlyPictures && p.DataContext is Attachment sent && lines[^1].Attachments.Contains(sent))) is null; i++) { UpdateLayout(); await Task.Delay(100); }
        if (image is null) throw new InvalidOperationException("글 없이 보낸 사진이 대화 줄에 보이지 않음");
        var line = (FrameworkElement)MessagesList.ItemContainerGenerator.ContainerFromItem(lines[^1]);
        if (EscClose.Below<Button>(line).Any(b => b.IsVisible) || EscClose.Below<TextBlock>(line).Any(t => t.IsVisible && t.FontSize < 12 && t.Text.Contains("다운로드")) || EscClose.Below<TextBlock>(line).Any(t => t.IsVisible && LinkText.GetText(t) == "첨부파일"))
            throw new InvalidOperationException("사진 아래에 파일 이름·기한·첨부파일 글자가 남음");
        if (!new[] { "사진 복사", "다른 이름으로 저장…" }.All(name => image.ContextMenu.Items.OfType<MenuItem>().Any(m => Equals(m.Header, name)))) throw new InvalidOperationException("사진 오른쪽 클릭에 저장·복사가 없음");
        // Saved from the copy on this PC, so it works after the server's 30 days too.
        var picture = new PictureFile(lines[^1].Attachments[0] with { Expired = true }, main);
        if (await picture.Save(this, false) is not { } path || new FileInfo(path).Length == 0) throw new InvalidOperationException("사진 저장 실패");
        File.Delete(path);
    }
    // A click on the last picture opens the large view with its download button; the picture itself has no such look.
    internal async Task<Window> VerifyLargeView()
    {
        var image = EscClose.Below<Image>(MessagesList).Last(p => p.DataContext is Attachment sent && lines[^1].Attachments.Contains(sent));
        image.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = MouseLeftButtonUpEvent });
        await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Background);
        var large = OwnedWindows.OfType<Window>().Single(w => w.Title == "교무톡 · 그림"); large.UpdateLayout();
        if (!new[] { "다운로드", "복사" }.All(name => EscClose.Below<Button>(large).Any(b => b.IsVisible && Equals(b.Content, name)))) throw new InvalidOperationException("크게 보기 창에 다운로드·복사 버튼이 없음");
        return large;
    }
    internal async Task VerifyFileLine(string path, string words)
    {
        await AddPaths([path]); BodyBox.Text = words; await SendMessage();
        for (var i = 0; i < 100 && !(lines.Count > 0 && lines[^1].Body == words); i++) await Task.Delay(100);
        if (lines[^1].Body != words || lines[^1].Attachments.Length != 1) throw new InvalidOperationException("글과 함께 보낸 파일이 대화 줄에 없음");
        await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Background); UpdateLayout();
    }
    internal async Task<string> VerifyTakeBack(string path)
    {
        var file = new SourceFile(path) { Uploaded = await main.Api!.Upload(path) }; files.Add(file);
        await TakeBack(file); return file.Uploaded.Id;
    }
    // Files already on the server for a message that will never be sent go away with the wait list.
    void DiscardFiles()
    {
        foreach (var sent in files.Select(f => f.Uploaded).OfType<Attachment>().ToArray()) _ = Run(() => main.Api!.Send<JsonElement>(HttpMethod.Delete, $"api/attachments/{sent.Id}"));
        files.Clear();
    }
    // The box only turns read-only while a message goes out: a disabled box loses the keyboard, so the next line could not
    // be typed after Enter until the box was clicked again.
    void Freeze(bool frozen) { BodyBox.IsReadOnly = frozen; AttachButton.IsEnabled = FilesList.IsEnabled = Rooms.IsEnabled = !frozen; }
    async void SendClick(object sender, RoutedEventArgs e) => await Run(SendMessage);
    // Words without files leave the box at once, so the next line can be typed while this one goes out; the line shows when
    // the server hands it back (ChatEntry). A line pressed while another is going out follows it. Files still wait for the upload.
    public async Task SendMessage()
    {
        var room = RoomId;
        if (room is null || main.Api is not { } api) return;
        if (busy) { if (!string.IsNullOrWhiteSpace(BodyBox.Text)) sendAgain = true; return; }
        if (pending is null && string.IsNullOrWhiteSpace(BodyBox.Text) && files.Count == 0) return;
        busy = true; SendButton.IsEnabled = false; var withFiles = files.Count > 0; string? typed = null;
        if (withFiles) Freeze(true);
        try
        {
            if (pending is null)
            {
                if (withFiles)
                {
                    await api.RefreshAttachmentLimit();
                    var ready=await api.StagedAttachments(files.Select(f=>f.Uploaded).OfType<Attachment>().Select(f=>f.Id).ToArray());
                    foreach(var file in files)if(file.Uploaded is { } existing&&!ready.Contains(existing.Id))file.Uploaded=null;
                    if(files.Sum(f=>f.Uploaded?.Size??f.KnownSize)>api.AttachmentLimit)throw new IOException($"첨부 합계는 {AttachmentLimits.Label(api.AttachmentLimit)}까지입니다.");
                    foreach (var file in files) file.Uploaded ??= await api.Upload(file.Path);
                }
                pending = new ChatPending(api.Address.ToString(), room, Guid.NewGuid().ToString(), BodyBox.Text, files.Select(f => f.Uploaded!.Id).ToArray());
                File.WriteAllText(DraftPath(room), JsonSerializer.Serialize(pending));
                typed = BodyBox.Text; BodyBox.Clear(); files.Clear(); if (withFiles) Freeze(false);
            }
            await api.Send<JsonElement>(HttpMethod.Post, $"api/chats/{room}/messages", pending);
            File.Delete(DraftPath(room)); pending = null; Feedback.Text = "";
            // Without the realtime connection nothing comes back on its own.
            if (!main.Live) await LoadMessages(false);
        }
        catch(ApiRequestException e)when((int)e.StatusCode is 400 or 401 or 403 or 404 or 413 or 415 or 422){var refused=pending;pending=null;File.Delete(DraftPath(room));if(refused is not null&&BodyBox.Text.Length==0)BodyBox.Text=refused.Body;sendAgain=false;throw;}
        catch
        {
            // The line that did not go out comes back into the box (unless something new is being typed) to send again.
            if (pending is not null && BodyBox.Text.Length == 0) { BodyBox.Text = pending.Body; Freeze(true); }
            Feedback.Text = pending is null ? "첨부 업로드 실패. 다시 시도하세요." : "전송 결과 미확인. 보내기를 누르면 보내지 못한 대화부터 다시 보냅니다."; sendAgain = false; throw;
        }
        finally
        {
            busy = false; SendButton.IsEnabled = true; if (pending is null) Freeze(false); if (IsActive) BodyBox.Focus();
            if (sendAgain && pending is null) { sendAgain = false; _ = Run(SendMessage); }
        }
    }
    async void MessageKey(object sender, KeyEventArgs e) { if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0) { e.Handled = true; await Run(SendMessage); } }
    // A picture sent in the chat shows in the line itself. Up to 10MB that is all that shows: it is saved from the large
    // view or its right-click menu. A larger one keeps the button under it.
    void PictureLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not ContentControl { Content: null, Tag: Attachment file } host || !MessagePictures.IsPicture(file.Name) || file.Size > MessageArchive.PictureLimit) return;
        host.Content = MessagePictures.View(() => MessagePictures.Load(main, file.Id), 300, file.Preview ? new PictureFile(file, main) : null);
    }
    void ShowFolder(object sender, RoutedEventArgs e) => Downloads.ShowFile(((FrameworkElement)sender).Tag as Attachment);
    async void Download(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        await Downloads.Receive(this, main.Api, () => button.Tag as Attachment, Run, text => Feedback.Text = text);
    }
    void DownloadLoaded(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        Downloads.Wire(button, this, () => main.Api, () => button.Tag as Attachment, Run, text => Feedback.Text = text);
    }
}
