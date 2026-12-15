using System.Windows;
using System.Windows.Controls;
using SchoolMessenger.Shared;

namespace SchoolMessenger.Desktop;

public partial class MainWindow
{
    bool updateNoticeOpen;
    void OpenDesktopUpdates(object sender, RoutedEventArgs e)=>DesktopUpdater.Settings(this);
    void OpenUpdates(object sender, RoutedEventArgs e) => ShowUpdates(true);

    void ShowUpdates(bool manual = false)
    {
        if (updateNoticeOpen) return;
        try
        {
            var notice = ReleaseNotice.Load("desktop");
            var path = Path.Combine(LocalDirectory, "update-seen.txt");
            var confirmed = 0;
            try { if (File.Exists(path)) int.TryParse(File.ReadAllText(path), out confirmed); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            if (!manual && !notice.ShouldShow(confirmed)) return;
            updateNoticeOpen = true;
            var window = new Window { Owner = this, Title = "업데이트 내역 · " + notice.Version, Width = 430, Height = 440,
                MaxHeight = SystemParameters.WorkArea.Height - 30, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ResizeMode = ResizeMode.NoResize, Style = (Style)FindResource("SchoolWindow") };
            var layout = new DockPanel { Margin = new Thickness(20) };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
            DockPanel.SetDock(buttons, Dock.Bottom);
            var later = new Button { Content = "나중에", IsCancel = true, Padding = new Thickness(14, 8, 14, 8), Margin = new Thickness(0, 0, 8, 0) };
            later.Click += (_, _) => window.DialogResult = false;
            var accept = new Button { Content = "확인", IsDefault = true, Padding = new Thickness(14, 8, 14, 8), Style = (Style)FindResource("PrimaryButton") };
            accept.Click += (_, _) => window.DialogResult = true;
            buttons.Children.Add(later); buttons.Children.Add(accept); layout.Children.Add(buttons);
            layout.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new TextBlock { Text = notice.Text, TextWrapping = TextWrapping.Wrap, FontSize = 13, LineHeight = 23 } });
            window.Content = layout;
            if (window.ShowDialog() == true)
            {
                try
                {
                    if (File.Exists(path) && int.TryParse(File.ReadAllText(path), out var latest)) confirmed = Math.Max(confirmed, latest);
                    File.WriteAllText(path, Math.Max(confirmed, notice.Sequence).ToString());
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { StatusLabel.Text = "업데이트 확인 기록을 저장하지 못했습니다. 다음 로그인에서 다시 안내할 수 있습니다."; }
            }
        }
        catch (Exception error) when (error is IOException or System.Text.Json.JsonException or InvalidOperationException)
        { StatusLabel.Text = "업데이트 내역을 읽지 못했습니다. 프로그램을 다시 설치해 주세요."; }
        finally { updateNoticeOpen = false; }
    }

    void VerifyUpdateNotice()
    {
        var notice = ReleaseNotice.Load("desktop");
        var path = Path.Combine(LocalDirectory, "update-seen.txt");
        if (File.Exists(path)) throw new InvalidOperationException("업데이트 검사는 새 테스트 폴더에서 실행하세요.");
        void Exercise(bool confirm, bool manual, bool expected)
        {
            var appeared = false;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                var popup = SessionWindows.FirstOrDefault(w => w.Title.StartsWith("업데이트 내역 · ", StringComparison.Ordinal));
                if (popup is null) return;
                appeared = true;
                if (confirm)
                {
                    Directory.CreateDirectory("artifacts");
                    SavePreview(popup, "artifacts/update-notice-preview.png");
                    var buttons = ((DockPanel)popup.Content).Children.OfType<StackPanel>().Single().Children.OfType<Button>();
                    buttons.Single(b => b.IsDefault).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                else popup.Close();
            }));
            ShowUpdates(manual);
            Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            if (appeared != expected) throw new InvalidOperationException("업데이트 팝업 표시 조건 오류");
        }
        Exercise(false, false, true);
        if (File.Exists(path)) throw new InvalidOperationException("닫기만 한 버전을 확인 처리했습니다.");
        Exercise(true, false, true);
        if (File.ReadAllText(path) != notice.Sequence.ToString()) throw new InvalidOperationException("업데이트 확인 기록 실패");
        Exercise(false, false, false);
        Exercise(false, true, true);
        File.WriteAllText(path, (notice.Sequence - 1).ToString());
        Exercise(true, false, true);
        File.WriteAllText(path, (notice.Sequence + 1).ToString());
        Exercise(false, false, false);
        File.WriteAllText(path, notice.Sequence.ToString());
        File.WriteAllText("artifacts/update-notice-check.json", System.Text.Json.JsonSerializer.Serialize(new { confirmed = notice.Sequence, checks = 6 }));
    }

    // The offer window reads the notes the release feed carries; a feed without them still offers the version.
    void VerifyUpdateOffer()
    {
        using var stream = typeof(MainWindow).Assembly.GetManifestResourceStream("SchoolMessenger.UpdateNotes.json")!;
        using var bundled = System.Text.Json.JsonDocument.Parse(stream);
        var notes = System.Security.SecurityElement.Escape(bundled.RootElement.GetProperty("audiences").GetProperty("desktop").GetRawText());
        string Feed(string version, string extra) => "<?xml version=\"1.0\"?><rss xmlns:sparkle=\"http://www.andymatuschak.org/xml-namespaces/sparkle\" xmlns:gyomutalk=\"https://gyomutalk-downloads.vercel.app/ns/update\"><channel><item><description>&lt;p&gt;html&lt;/p&gt;</description>"
            + extra + "<enclosure url=\"https://example.invalid/x.exe\" length=\"1234\" sparkle:edSignature=\"c2lnbmF0dXJl\" sparkle:shortVersionString=\"" + version + "\" sparkle:version=\"" + version + "\"/></item></channel></rss>";
        var offer = DesktopUpdater.UpdateOffer.Parse(Feed("0.0.10", "<gyomutalk:notes>" + notes + "</gyomutalk:notes>")) ?? throw new InvalidOperationException("업데이트 피드를 읽지 못했습니다.");
        if (offer.Version != new Version(0, 0, 10) || offer.Sections.Count == 0 || offer.Sections[0].Items.Length == 0) throw new InvalidOperationException("업데이트 피드의 변경 내용 오류");
        // The automatic server update downloads this file itself and hands this signature to the SYSTEM task.
        if (offer.Url != "https://example.invalid/x.exe" || offer.Signature != "c2lnbmF0dXJl" || offer.Length != 1234) throw new InvalidOperationException("업데이트 피드의 설치파일 정보 오류");
        // Before installing only a few short lines show: the release's own, or else the names of what changed.
        if (offer.Brief.Length != 1 || !offer.Brief[0].Contains(offer.Sections[0].Name)) throw new InvalidOperationException("요약 없는 피드의 짧은 안내 오류");
        var brief = DesktopUpdater.UpdateOffer.Parse(Feed("0.0.10", "<gyomutalk:brief>[\"첫째 줄\",\"둘째 줄\",\"셋째 줄\",\"넷째 줄\"]</gyomutalk:brief>")) ?? throw new InvalidOperationException("요약 피드를 읽지 못했습니다.");
        if (!brief.Brief.SequenceEqual(["첫째 줄", "둘째 줄", "셋째 줄"])) throw new InvalidOperationException("업데이트 짧은 안내는 세 줄까지여야 합니다.");
        if (DesktopUpdater.UpdateOffer.Parse(Feed("0.0.9", "")) is not { Sections.Count: 0 }) throw new InvalidOperationException("변경 내용 없는 피드 처리 오류");
        if (DesktopUpdater.UpdateOffer.Parse("<rss><channel/></rss>") is not null) throw new InvalidOperationException("빈 피드에서 새 버전을 찾았습니다.");
        // A failed check says why: no answer, GitHub busy, a blocked address (named), or a list it could not read.
        var blocked = DesktopUpdater.CheckFailed(new System.Net.Http.HttpRequestException("No such host is known. (release-assets.githubusercontent.com:443)"));
        if (!blocked.Contains("학교 인터넷 차단") || !blocked.Contains("release-assets.githubusercontent.com:443")) throw new InvalidOperationException("막힌 주소 안내 오류");
        if (!DesktopUpdater.CheckFailed(new TaskCanceledException()).Contains("20초")) throw new InvalidOperationException("응답 없음 안내 오류");
        if (!DesktopUpdater.CheckFailed(new System.Net.Http.HttpRequestException("busy", null, System.Net.HttpStatusCode.ServiceUnavailable)).Contains("GitHub 응답 503")) throw new InvalidOperationException("GitHub 오류 안내 오류");
        if (!DesktopUpdater.CheckFailed(new System.Xml.XmlException("bad")).Contains("읽지 못했습니다")) throw new InvalidOperationException("목록 읽기 실패 안내 오류");
        var choice = DesktopUpdater.ShowOffer(this, offer, "0.0.9", "교무톡", dialog => Dispatcher.BeginInvoke(new Action(() =>
        {
            SavePreview(dialog, "artifacts/update-offer-preview.png");
            ((DockPanel)((StackPanel)((DockPanel)dialog.Content).Children[1]).Children[1]).Children.OfType<Button>().Single(b => b.IsCancel).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }), System.Windows.Threading.DispatcherPriority.ApplicationIdle));
        if (choice != "later") throw new InvalidOperationException("업데이트 안내 '나중에' 처리 오류");
        // At the start of the program the window counts down and installs without a click.
        var started = DateTime.UtcNow;
        var automatic = DesktopUpdater.ShowOffer(this, brief, "0.0.9", "교무톡", dialog => Dispatcher.BeginInvoke(new Action(() => SavePreview(dialog, "artifacts/update-offer-automatic-preview.png")), System.Windows.Threading.DispatcherPriority.ApplicationIdle), countdown: 2);
        if (automatic != "install" || DateTime.UtcNow - started < TimeSpan.FromSeconds(1.5)) throw new InvalidOperationException("시작할 때 업데이트 자동 설치(카운트다운) 오류");
        // Where a found version goes. A server PC that installs by itself: at night or at the weekend, kept during the day
        // even when the program has just opened, offered when it opens after three days of waiting, and offered with the
        // countdown the moment the administrator stops every server.
        (bool manual, bool startup, bool stopped, bool server, bool unattended, bool tried, bool quiet, string expected)[] routes =
        [
            (true, false, false, true, true, false, false, "offer"),
            (false, true, false, true, true, false, false, "wait"),
            (false, true, false, true, true, false, true, "install"),
            (false, false, false, true, true, false, true, "install"),
            (false, false, false, true, true, false, false, "wait"),
            (false, false, true, true, true, false, false, "countdown"),
            (false, false, true, true, true, true, false, "offer"),
            (false, false, true, true, false, false, false, "offer"),
            (false, true, false, false, false, false, false, "countdown"),
            (false, false, false, false, false, false, true, "offer"),
            (false, true, false, false, false, true, false, "offer"),
        ];
        foreach (var r in routes)
            if (DesktopUpdater.Route(r.manual, r.startup, r.stopped, r.server, r.unattended, r.tried, r.quiet) != r.expected) throw new InvalidOperationException("업데이트 경로 오류: " + r);
        if (DesktopUpdater.Route(false, true, false, true, true, false, false, true) != "offer" || DesktopUpdater.Route(false, false, false, true, true, false, false, true) != "wait"
            || DesktopUpdater.Route(false, true, false, true, true, false, true, true) != "install" || DesktopUpdater.Route(false, true, true, true, true, false, false, true) != "countdown")
            throw new InvalidOperationException("사흘 기다린 업데이트 경로 오류");
        if (!DesktopUpdater.WaitingText("0.2.1", 0).Contains("밤 10시 이후 자동 설치") || !DesktopUpdater.WaitingText("0.2.1", DesktopUpdater.OverdueDays).Contains("3일째"))
            throw new InvalidOperationException("밤 설치 안내 문구 오류");
        var stoppedChoice = DesktopUpdater.ShowOffer(this, brief, "0.0.9", "교무톡 관리자", dialog => Dispatcher.BeginInvoke(new Action(() => SavePreview(dialog, "artifacts/update-offer-stopped-preview.png")), System.Windows.Threading.DispatcherPriority.ApplicationIdle), countdown: 2, note: DesktopUpdater.StoppedNote);
        if (stoppedChoice != "install") throw new InvalidOperationException("서버를 멈춘 뒤 업데이트 안내 오류");
        // A server PC installs by itself with nobody watching, so the note afterwards carries the few lines instead.
        // A failure reported by an older helper is a success when this program already runs the version it installed.
        if (!DesktopUpdater.Arrived("0.1.18", "0.1.18") || !DesktopUpdater.Arrived("0.1.17", "0.1.18") || DesktopUpdater.Arrived("0.1.19", "0.1.18")
            || DesktopUpdater.Arrived(null, "0.1.18") || DesktopUpdater.Arrived("", "0.1.18") || DesktopUpdater.Arrived("x", "0.1.18"))
            throw new InvalidOperationException("업데이트 결과 바로잡기 오류");
        var done = DesktopUpdater.Completed(true, brief.Brief);
        if (!done.Contains("• 첫째 줄") || done.Contains("넷째 줄") || DesktopUpdater.Completed(true, []).Contains("바뀐 내용") || DesktopUpdater.Completed(false, brief.Brief).Contains("첫째 줄"))
            throw new InvalidOperationException("업데이트 완료 안내의 바뀐 내용 오류");
        Dispatcher.BeginInvoke(new Action(() =>
        {
            var note = Application.Current.Windows.OfType<Window>().First(w => w.IsVisible && w.Title == "프로그램 업데이트");
            SavePreview(note, "artifacts/update-completed-preview.png"); note.Close();
        }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        Notice.Show(this, DesktopUpdater.Completed(true, ["교체 판에서 다음 주 수업과 바꿀 수 있습니다", "받은 파일이 문서\\GyomutalkFiles에 바로 저장됩니다", "교무톡을 켜면 바로 새 버전을 확인합니다"]), "프로그램 업데이트");
    }
}
