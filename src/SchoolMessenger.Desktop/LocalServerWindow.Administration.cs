using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace SchoolMessenger.Desktop;

public sealed partial class LocalServerWindow
{
    readonly Dictionary<string,Api> adminSessions=new();
    readonly Grid administrationView=new();
    readonly TextBlock adminIdentity=Note("관리자 로그인이 필요합니다."),adminRole=AdminUi.Label("","Faint",12);
    readonly Border adminAvatar=AdminUi.Avatar("관");
    readonly Button signOut=new(){Content="이 서버 로그아웃",Visibility=Visibility.Collapsed};
    readonly List<Button> administrationNavigation=new();
    readonly DispatcherTimer sessionTimer=new(){Interval=TimeSpan.FromSeconds(15)};
    Window? administrationController;
    string activeService="office",activePage="server";
    int viewRevision;
    bool closingPage,checkingSessions,signingIn;
    static string RoleName(string role)=>"교내 업무";

    void CloseAdministrationPage()
    {
        viewRevision++;closingPage=true;
        try
        {
            administrationView.Children.Clear();
            foreach(var window in OwnedWindows.Cast<Window>().ToArray())window.Close();
            administrationController=null;
        }finally{closingPage=false;}
    }
    void UpdateAdminIdentity()
    {
        var authenticated=adminSessions.TryGetValue(activeService,out var source);
        var name=authenticated?source!.Session?.User?.Name??"관리자":"로그인 필요";
        adminIdentity.Text=name;adminRole.Text=RoleName(activeService)+" 관리자";((TextBlock)adminAvatar.Child).Text=authenticated&&name.Length>0?name[..1]:"관";
        signOut.Visibility=authenticated?Visibility.Visible:Visibility.Collapsed;
    }
    internal void ShowServerControls()=>SelectCard(cards.First(c=>c.Service==activeService));
    internal void ShowServer(string service)=>SelectCard(cards.First(c=>c.Service==service));
    async Task<bool> SignInAdministrator(string service,string address,string username,string password,int expectedRevision,string? localKey=null)
    {
        if(signingIn)return false;signingIn=true;Api? candidate=null;
        try
        {
            candidate=new Api(address);if(localKey is not null)await candidate.LocalAdmin(localKey);else await candidate.Login(username,password,false);
            // This endpoint verifies administrator authority on both distinct services.
            // Announcement accounts use a different role model from office accounts.
            await candidate.Get<JsonElement>("api/admin/server-resources");
            if(expectedRevision!=viewRevision||!IsVisible)return false;
            if(adminSessions.Remove(service,out var previous)){try{await previous.Send<JsonElement>(HttpMethod.Post,"api/logout");}finally{previous.Dispose();}}
            if(expectedRevision!=viewRevision||!IsVisible)return false;
            adminSessions[service]=candidate;candidate=null;UpdateAdminIdentity();return true;
        }
        finally
        {
            if(candidate is not null){try{if(candidate.Session?.User is not null)await candidate.Send<JsonElement>(HttpMethod.Post,"api/logout");}catch{}candidate.Dispose();}
            signingIn=false;
        }
    }
    async Task SignOutAdministrator(string service)
    {
        var visible=activeService==service;
        if(visible)CloseAdministrationPage();
        var revision=viewRevision;var page=activePage;
        if(adminSessions.Remove(service,out var source))
        {
            try{await source.Send<JsonElement>(HttpMethod.Post,"api/logout");}catch{}finally{source.Dispose();}
        }
        UpdateAdminIdentity();
        if(visible&&revision==viewRevision&&activeService==service&&page!="server")ShowAdministratorLogin(service,page,"로그아웃했습니다.");
    }
    async Task SignOutAdministrators()
    {
        CloseAdministrationPage();var sessions=adminSessions.Values.ToArray();adminSessions.Clear();UpdateAdminIdentity();
        if(activePage!="server")ShowAdministratorLogin(activeService,activePage,"관리자 계정이 로그아웃되었습니다.");
        foreach(var source in sessions){try{await source.Send<JsonElement>(HttpMethod.Post,"api/logout");}catch{}finally{source.Dispose();}}
    }
    async Task CheckAdministratorSessions()
    {
        if(checkingSessions||!IsVisible)return;checkingSessions=true;
        try
        {
            foreach(var pair in adminSessions.ToArray())
            {
                try{await pair.Value.Get<JsonElement>("api/admin/server-resources");}
                catch(ApiRequestException e)when(e.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden){if(adminSessions.TryGetValue(pair.Key,out var current)&&ReferenceEquals(current,pair.Value))await SignOutAdministrator(pair.Key);}
                catch{} // A temporary outage does not grant authority or change server settings.
            }
        }finally{checkingSessions=false;}
    }
    internal async Task OpenAdministration(string page,string? service=null)
    {
        var role=service??activeService;CloseAdministrationPage();activeService=role;activePage=page;
        serverViews.Visibility=Visibility.Collapsed;administrationView.Visibility=Visibility.Visible;UpdateAdminIdentity();
        foreach(var card in cards)NavigationState(card.Navigation,false);
        foreach(var button in administrationNavigation)NavigationState(button,button.Uid==page);
        if(!adminSessions.TryGetValue(role,out var source)){ShowAdministratorLogin(role,page);return;}
        var revision=viewRevision;
        administrationView.Children.Add(Surface(Note("관리자 권한을 확인하고 있습니다…")));
        try
        {
            await source.Get<JsonElement>("api/admin/server-resources");
            if(revision!=viewRevision||!adminSessions.TryGetValue(role,out var current)||!ReferenceEquals(source,current))return;
            if(page=="features") { await ShowFeatures(source,revision); return; }
            if(page=="attachment-limit") { await ShowAttachmentLimit(source,revision); return; }
            administrationView.Children.Clear();
            Window controller=page switch
            {
                "members"=>new OfficeWindow(this,source,true,"staff"),
                "roster"=>new OfficeWindow(this,source,true,"roster"),
                "rooms"=>new OfficeWindow(this,source,true,"rooms"),
                "calendar"=>new OfficeWindow(this,source,true,"calendar"),
                "audit"=>new OfficeWindow(this,source,true,"audit"),
                _=>new ServerManagementWindow(this,source,role=="office")
            };
            var view=(FrameworkElement)controller.Content;controller.Content=null;view.Resources=controller.Resources;
            administrationController=controller;
            controller.Closed+=(_,_)=>{if(!closingPage&&ReferenceEquals(administrationController,controller))_ = SignOutAdministrator(role);};
            // Every page draws its own title and cards, so it sits directly on the canvas.
            if(view is Border sheet)sheet.Background=null;
            administrationView.Children.Add(view);
        }
        catch(ApiRequestException e)when(e.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden){await SignOutAdministrator(role);}
        catch(Exception e){if(revision==viewRevision){var panel=new StackPanel();panel.Children.Add(Note(e.Message));var retry=new Button{Content="다시 연결",HorizontalAlignment=HorizontalAlignment.Left};retry.Click+=async(_,_)=>await OpenAdministration(page,role);panel.Children.Add(retry);administrationView.Children.Add(Surface(panel));}}
    }
    // Every page drawn here has the frame of the office pages: title and one line of description on the canvas, cards under it.
    void ShowPage(string title,string description,params FrameworkElement[] cards)
    {
        var page=new StackPanel{Margin=new Thickness(0,0,6,0)};page.Children.Add(AdminUi.PageTitle(title,description));
        foreach(var card in cards){card.Margin=new Thickness(0,16,0,0);page.Children.Add(card);}
        administrationView.Children.Clear();
        administrationView.Children.Add(new ScrollViewer{Content=page,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled});
    }
    async Task ShowAttachmentLimit(Api source,int revision)
    {
        await source.RefreshAttachmentLimit();
        if(revision!=viewRevision)return;
        var panel=new StackPanel();
        var caption=AdminUi.Label("메시지 하나에 붙일 수 있는 최대 용량 (GiB)","Muted",13);caption.Margin=new Thickness(0,0,0,6);panel.Children.Add(caption);
        var limit=new ComboBox{ItemsSource=Enumerable.Range(2,9).ToArray(),SelectedItem=(int)(source.AttachmentLimit/SchoolMessenger.Contracts.AttachmentLimits.GiB),Width=140,HorizontalAlignment=HorizontalAlignment.Left};
        System.Windows.Automation.AutomationProperties.SetName(limit,"메시지당 최대 첨부 용량 (GiB)");panel.Children.Add(limit);
        var actions=new StackPanel{Orientation=Orientation.Horizontal,Margin=new Thickness(0,16,0,0)};
        var save=new Button{Content="설정 저장"};save.SetResourceReference(StyleProperty,"PrimaryButton");actions.Children.Add(save);
        var status=Note("기본값 2GiB · 설정 범위 2~10GiB");status.VerticalAlignment=VerticalAlignment.Center;status.Margin=new Thickness(12,0,0,0);actions.Children.Add(status);panel.Children.Add(actions);
        save.Click+=async(_,_)=>
        {
            save.IsEnabled=limit.IsEnabled=false;
            try
            {
                var result=await source.Send<JsonElement>(HttpMethod.Post,"api/admin/attachment-policy",new { limitGiB=(int)limit.SelectedItem });
                status.Text=$"{SchoolMessenger.Contracts.AttachmentLimits.Label(result.GetProperty("maxBytes").GetInt64())}로 저장했습니다.";
            }
            catch(Exception error){status.Text=error.Message;}
            finally{save.IsEnabled=limit.IsEnabled=true;}
        };
        ShowPage("첨부 용량","일반 메시지·채팅의 파일 한 개와 메시지 전체에 같은 상한을 적용합니다. 폴더는 ZIP 크기를 기준으로 계산합니다.",Surface(panel));
    }
    // The optional menus of the teacher program. A switch saves as soon as it is pressed and connected teachers follow at once.
    static readonly (string Name,string Title,string Detail)[] FeatureChoices=
    [
        ("timetable","시간표","시간표 조회, 수업 교체 신청, 기초시간표 등록. 끄면 서버도 시간표 자료를 내주지 않습니다."),
        ("chat","채팅","교직원끼리 대화방에서 주고받는 채팅."),
        ("tasks","할 일 · 파일 제출","할 일 목록과, 메시지를 보내며 파일 제출을 받는 기능."),
        ("survey","설문","설문 만들기와 응답, 결과 보기."),
        ("calendar","학사일정","학교 일정 달력."),
        ("rooms","특별실 예약","특별실 예약 표. 특별실 목록은 왼쪽 ‘특별실’에서 관리합니다."),
        ("remote","원격 지원","다른 교직원의 PC 화면을 함께 보며 돕는 원격 지원."),
        ("ai","AI 글 다듬기","선생님이 자기 ChatGPT 계정(Codex 포함)이나 Google AI Studio·Claude·OpenRouter 열쇠를 PC에 연결해 메시지 초안을 다듬는 기능. 글은 그 선생님이 고른 AI 회사로 전송되고, 학교 서버는 열쇠를 받지 않습니다."),
        ("courses","특별활동 신청","동아리·방과후 같은 특별활동을 학생 개별 링크로 선착순 신청받는 기능. ‘특별활동 신청 담당’ 권한을 받은 선생님에게만 보이고, 학생 화면은 학교가 만든 구글 계정에서 열립니다."),
    ];
    async Task ShowFeatures(Api source,int revision)
    {
        Dictionary<string,bool> current;
        try{current=await source.Get<Dictionary<string,bool>>("api/features");}
        catch(ApiRequestException e)when(e.StatusCode==HttpStatusCode.NotFound)
        {
            if(revision==viewRevision)ShowPage("기능 설정","교직원 메신저에 보일 기능을 고릅니다.",Surface(Note("이 서버는 기능 설정을 지원하지 않는 이전 버전입니다. 왼쪽 아래 ‘업데이트 확인’으로 서버를 먼저 업데이트하세요.")));
            return;
        }
        if(revision!=viewRevision)return;
        var panel=new StackPanel();var status=Note("스위치를 누르면 바로 저장됩니다.");
        foreach(var (name,title,detail) in FeatureChoices)
        {
            var text=new StackPanel();text.Children.Add(AdminUi.Label(title,"Ink",14,true));text.Children.Add(AdminUi.Label(detail,"Muted",12));
            var toggle=new CheckBox{Content=text,IsChecked=current.GetValueOrDefault(name,true)};toggle.SetResourceReference(StyleProperty,"Switch");
            System.Windows.Automation.AutomationProperties.SetName(toggle,title);
            toggle.Click+=async(_,_)=>
            {
                var on=toggle.IsChecked==true;panel.IsEnabled=false;
                try
                {
                    var saved=await source.Send<Dictionary<string,bool>>(HttpMethod.Post,"api/admin/features",new{name,enabled=on});
                    toggle.IsChecked=saved.GetValueOrDefault(name,on);
                    status.Text=toggle.IsChecked==true?$"저장했습니다. 교직원 메신저에 ‘{title}’ 메뉴가 표시됩니다.":$"저장했습니다. 교직원 메신저에서 ‘{title}’ 메뉴를 숨깁니다.";
                }
                catch(Exception error){toggle.IsChecked=!on;status.Text=error.Message;}
                finally{panel.IsEnabled=true;}
            };
            panel.Children.Add(toggle);
        }
        status.Margin=new Thickness(0,12,0,0);panel.Children.Add(status);
        ShowPage("기능 설정","학교에서 쓰는 기능만 켜 두세요. 끈 기능은 접속 중인 교직원 메신저 메뉴에서 바로 사라지고, 다시 켜면 기존 자료가 그대로 보입니다.",Surface(panel),
            Note("메시지·파일 보내기·조직도·즐겨찾기는 메신저의 기본 기능이라 항상 켜져 있습니다."));
    }
    void ShowAdministratorLogin(string service,string page,string? message=null)
    {
        var revision=viewRevision;
        var content=new StackPanel{MaxWidth=520,HorizontalAlignment=HorizontalAlignment.Left};
        StackPanel Field(string label,FrameworkElement input){var field=new StackPanel{Margin=new Thickness(0,0,0,14)};var caption=AdminUi.Label(label,"Muted",13);caption.Margin=new Thickness(0,0,0,6);field.Children.Add(caption);field.Children.Add(input);content.Children.Add(field);return field;}
        var card=cards.First(c=>c.Service==service);var local=card.Host.Installed&&card.Activated;
        // The server on this PC listens on IPv4 only. "localhost" makes Windows try IPv6 first and wait about 2 seconds for
        // every new connection, so the administrator pages felt like signing in again; 127.0.0.1 connects at once.
        var address=new TextBox{Text=local&&card.Mode.SelectedIndex==0?(service=="office"?"http://127.0.0.1:5080":"http://127.0.0.1:5081"):local&&Simple(card)?"https://127.0.0.1:"+SimpleOperation.Port(service):"",MinWidth=360,ToolTip="학교에서 안내한 해당 서버의 HTTPS 주소"};
        // The same certificate was trusted for localhost when this server was set up; 127.0.0.1 takes that trust over.
        if(local&&Simple(card)){var port=SimpleOperation.Port(service);if(CertificatePins.Pinned("https://127.0.0.1:"+port) is null&&CertificatePins.Pinned("https://localhost:"+port) is{} known)CertificatePins.Trust("https://127.0.0.1:"+port,known);}
        var addressField=Field("서버 주소",address);
        // The server on this PC needs no address typing; another server's address stays one click away.
        Button? other=null;DockPanel? here=null;
        if(local&&address.Text.Length>0)
        {
            addressField.Visibility=Visibility.Collapsed;
            here=new DockPanel{Margin=new Thickness(0,0,0,14)};other=new Button{Content="다른 서버 주소 입력",FontSize=13};other.SetResourceReference(StyleProperty,"SubtleButton");DockPanel.SetDock(other,Dock.Right);here.Children.Add(other);
            var where=AdminUi.Label("이 PC에서 실행 중인 "+RoleName(service)+" 서버","Ink",14,true);where.VerticalAlignment=VerticalAlignment.Center;here.Children.Add(where);content.Children.Add(here);
        }
        // The server on this PC is opened with the key it keeps in its data folder: no account, no password. Another
        // server is opened with a teacher account that its server program made an administrator.
        var keyFile=Path.Combine(DataPath(card),"local-admin.key");var keyed=local&&address.Text.Length>0&&File.Exists(keyFile);
        var username=new TextBox();var nameField=Field("관리자로 지정된 교사의 로그인 이름",username);
        var password=new PasswordBox{MinHeight=38};var passwordField=Field("비밀번호",password);
        var actions=new StackPanel{Orientation=Orientation.Horizontal};
        var login=new Button{MinWidth=140,IsDefault=true};login.SetResourceReference(StyleProperty,"PrimaryButton");actions.Children.Add(login);
        var status=Note("");status.VerticalAlignment=VerticalAlignment.Center;status.Margin=new Thickness(12,0,0,0);actions.Children.Add(status);content.Children.Add(actions);
        void Show(){nameField.Visibility=passwordField.Visibility=keyed?Visibility.Collapsed:Visibility.Visible;login.Content=keyed?"관리자 화면 열기":"관리자 로그인";status.Text=message??(keyed?"이 PC의 서버는 따로 로그인하지 않고 엽니다.":"비밀번호와 로그인 정보는 파일에 저장하지 않습니다.");}
        Show();
        if(other is not null&&here is not null)other.Click+=(_,_)=>{here.Visibility=Visibility.Collapsed;addressField.Visibility=Visibility.Visible;keyed=false;Show();address.Focus();};
        async Task Open()
        {
            login.IsEnabled=false;
            try{var key=keyed?(await File.ReadAllTextAsync(keyFile)).Trim():null;if(await SignInAdministrator(service,address.Text,username.Text,password.Password,revision,key))await OpenAdministration(page,service);}
            catch(Exception e){status.Text=e is IOException or UnauthorizedAccessException?"서버 데이터 폴더의 관리자 열쇠를 읽지 못했습니다. 이 프로그램을 서버를 설치한 Windows 계정으로 실행하세요.":e.Message;}
            finally{password.Clear();login.IsEnabled=true;}
        }
        password.Loaded+=(_,_)=>{if(!keyed)password.Focus();};
        login.Click+=async(_,_)=>await Open();
        // Coming here on its own (not after signing out), the server on this PC opens straight away.
        if(keyed&&message is null)content.Loaded+=async(_,_)=>{if(login.IsEnabled)await Open();};
        ShowPage(RoleName(service)+" 관리",keyed?"이 PC에서 실행 중인 서버의 구성원과 학교 설정을 관리합니다.":"다른 서버는 그 서버의 관리자 프로그램에서 관리자로 지정한 교사 계정으로 로그인하세요.",Surface(content),
            Note("서버가 꺼져 있다면 왼쪽 서버 메뉴에서 먼저 시작하세요."));
    }
}
