using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SchoolMessenger.Contracts;

namespace SchoolMessenger.Desktop;

public sealed partial class OfficeWindow
{
    string? selectedStaff;string staffFilter="all";
    record StaffRow(JsonElement User,string Id,string Name,string Department,string Position,string Username,string Seat,bool Active,bool Pending,bool Admin,bool Broadcast,bool Calendar,bool Rooms,bool Timetable,bool Courses=false,string Homeroom="");
    static string Value(JsonElement row,string key)=>row.TryGetProperty(key,out var value)&&value.ValueKind==JsonValueKind.String?value.GetString()??"":"";
    static bool Flag(JsonElement row,string key)=>row.TryGetProperty(key,out var value)&&value.ValueKind==JsonValueKind.True;
    // Member directory: searchable table on the left, the selected teacher's settings on the right (Figma "구성원 · 교직원·권한").
    async Task StaffList()
    {
        var usersTask=api.Get<JsonElement>("api/admin/users");var permissionsTask=api.Get<JsonElement>("api/admin/office/permissions");var pendingTask=api.Get<JsonElement>("api/admin/registrations");var timetableTask=api.Get<JsonElement>("api/admin/timetable-managers");
        var permissions=(await permissionsTask).EnumerateArray().ToDictionary(p=>Value(p,"userId"),p=>(Calendar:Flag(p,"calendarManager"),Rooms:Flag(p,"roomManager"),Courses:Flag(p,"courseManager")));
        var timetableDuty=(await timetableTask).EnumerateArray().Where(e=>Flag(e,"enabled")).Select(e=>Value(e,"id")).ToHashSet();
        var staff=(await usersTask).EnumerateArray().Select(u=>{var id=Value(u,"id");permissions.TryGetValue(id,out var p);return new StaffRow(u,id,Value(u,"name"),Value(u,"department"),Value(u,"position"),Value(u,"username"),Value(u,"seatIp"),Flag(u,"active"),Flag(u,"activationRequired"),Flag(u,"isAdmin"),Flag(u,"canBroadcast"),p.Calendar,p.Rooms,timetableDuty.Contains(id),p.Courses,Value(u,"homeroom"));}).ToArray();
        var pending=(await pendingTask).GetArrayLength();
        Page(false);Mark("staff");
        Heading("교직원·권한", "교직원 계정과 학교 업무 권한을 한 곳에서 관리합니다.");
        var headerActions = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        body.Children.Add(headerActions);
        var add = new Button { Content = AdminUi.IconLabel("AdminPlusIcon", "교직원 등록"), ToolTip = "교직원 사전 등록 · 가입 승인" };
        add.SetResourceReference(StyleProperty, "PrimaryButton");
        AutomationProperties.SetName(add, "교직원 등록 · 승인");
        var folders = new Button { Content = "조직도 폴더 관리" };
        foreach (var (button, action) in new (Button Button, Func<Task> Action)[]
            { (add, Administration), (folders, EditRosterFolders) })
        {
            button.Margin = new Thickness(0, 0, 8, 6);
            button.Click += async (_, _) => await Run(action);
            headerActions.Children.Add(button);
        }
        // Toolbar: search and status filters; the sign-up filter opens the approval page.
        var toolbar=new DockPanel{Margin=new Thickness(0,0,0,16)};var count=AdminUi.Label("","Faint");count.Margin=new Thickness(2,8,0,0);DockPanel.SetDock(count,Dock.Bottom);toolbar.Children.Add(count);
        var tools=new WrapPanel();toolbar.Children.Add(tools);body.Children.Add(toolbar);
        var searchBox=new Grid{Width=240,Margin=new Thickness(0,0,8,6)};var search=new TextBox{Padding=new Thickness(32,6,8,6),ToolTip="이름 · 부서 · 로그인 이름 · 좌석 IP 검색"};AutomationProperties.SetName(search,"교직원 검색");searchBox.Children.Add(search);
        var glass=AdminUi.Icon("AdminSearchIcon",15,"Faint");glass.HorizontalAlignment=HorizontalAlignment.Left;glass.Margin=new Thickness(10,0,0,0);glass.IsHitTestVisible=false;searchBox.Children.Add(glass);
        var hint=AdminUi.Label("이름 · 부서 · 좌석 IP 검색","Faint",13);hint.IsHitTestVisible=false;hint.Margin=new Thickness(33,0,0,0);hint.VerticalAlignment=VerticalAlignment.Center;searchBox.Children.Add(hint);tools.Children.Add(searchBox);
        var rows=new StackPanel();var panel=new Border();var chips=new List<Button>();
        var content = new Grid();
        var noStaff = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, Visibility = Visibility.Collapsed };
        void Chip(string filter,string label,int number,bool warn=false)
        {
            var content=new StackPanel{Orientation=Orientation.Horizontal};
            if(warn){var dot=new System.Windows.Shapes.Ellipse{Width=7,Height=7,Margin=new Thickness(0,0,6,0),VerticalAlignment=VerticalAlignment.Center};dot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty,"Warning");content.Children.Add(dot);}
            content.Children.Add(new TextBlock{Text=label,FontWeight=FontWeights.SemiBold});content.Children.Add(new TextBlock{Text=" "+number,Opacity=0.65});
            var chip=new Button{Content=content,Uid=filter,Tag=filter==staffFilter?"selected":null};chip.SetResourceReference(StyleProperty,"Chip");AutomationProperties.SetName(chip,label+" "+number+"명");
            chip.Click+=async(_,_)=>{if(filter=="pending"){await Run(Administration);return;}staffFilter=filter;foreach(var c in chips)c.Tag=c.Uid==staffFilter?"selected":null;Rows();};
            chips.Add(chip);tools.Children.Add(chip);
        }
        Chip("all","전체",staff.Length);Chip("active","사용 중",staff.Count(s=>s.Active&&!s.Pending));Chip("stopped","중지",staff.Count(s=>!s.Active));if(pending>0)Chip("pending","가입 신청",pending,true);
        // Table and detail panel; the panel drops below the table on narrow windows.
        content.ColumnDefinitions.Add(new ColumnDefinition());content.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(16)});content.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(340)});content.RowDefinitions.Add(new RowDefinition{Height=GridLength.Auto});content.RowDefinitions.Add(new RowDefinition{Height=GridLength.Auto});body.Children.Add(content);
        var table=new StackPanel();
        Grid Columns(){var grid=new Grid();foreach(var width in new[]{new GridLength(1.3,GridUnitType.Star),new GridLength(1,GridUnitType.Star),new GridLength(1.4,GridUnitType.Star),new GridLength(112)})grid.ColumnDefinitions.Add(new ColumnDefinition{Width=width});grid.ColumnDefinitions[0].MinWidth=140;return grid;}
        var labels=Columns();var titles=new[]{"이름","부서 · 직책","업무 권한","상태"};for(var i=0;i<titles.Length;i++){var text=AdminUi.Label(titles[i],"Muted",12,true);Grid.SetColumn(text,i);labels.Children.Add(text);}
        var header=new Border{Child=labels,Padding=new Thickness(16,11,16,11),BorderThickness=new Thickness(0,0,0,1)};header.SetResourceReference(Border.BackgroundProperty,"Subtle");header.SetResourceReference(Border.BorderBrushProperty,"Line");table.Children.Add(header);table.Children.Add(rows);
        var tableCard=AdminUi.Card(table,0);tableCard.ClipToBounds=true;tableCard.VerticalAlignment=VerticalAlignment.Top;content.Children.Add(tableCard);
        var panelCard=AdminUi.Card(panel,16);panelCard.VerticalAlignment=VerticalAlignment.Top;content.Children.Add(panelCard);
        panelCard.SetResourceReference(Border.BackgroundProperty,"Subtle");
        body.Children.Add(noStaff);
        void ArrangeStaff()
        {
            var wide = content.ActualWidth >= 760;
            Grid.SetColumn(panelCard, wide ? 2 : 0);
            Grid.SetRow(panelCard, wide ? 0 : 1);
            Grid.SetColumnSpan(panelCard, wide ? 1 : 3);
            Grid.SetColumnSpan(tableCard, wide ? 1 : 3);
            panelCard.Margin = new Thickness(0, wide ? 0 : 12, 0, 0);
        }
        ArrangeStaff();
        // The selected teacher's panel stays in view while the long list scrolls under it. A panel taller than the window
        // scrolls inside itself, with its buttons kept at the bottom.
        ScrollViewer? scroller = null;
        void Stick()
        {
            if (scroller is null) return;
            if (Grid.GetColumn(panelCard) != 2) { panelCard.RenderTransform = null; panelCard.ClearValue(MaxHeightProperty); return; }
            panelCard.MaxHeight = Math.Max(260, scroller.ViewportHeight - 16);
            var top = content.TranslatePoint(new Point(0, 0), scroller).Y;
            var shift = Math.Clamp(8 - top, 0, Math.Max(0, content.ActualHeight - panelCard.ActualHeight));
            panelCard.RenderTransform = shift > 0 ? new System.Windows.Media.TranslateTransform(0, shift) : null;
        }
        content.Loaded += (_, _) =>
        {
            DependencyObject? at = content;
            while (at is not null && at is not ScrollViewer) at = System.Windows.Media.VisualTreeHelper.GetParent(at);
            if (at is not ScrollViewer found || found == scroller) return;
            scroller = found; scroller.ScrollChanged += (_, _) => Stick(); Stick();
        };
        content.SizeChanged += (_, _) => { ArrangeStaff(); Stick(); };
        panelCard.SizeChanged += (_, _) => Stick();
        static Border Status(StaffRow s)=>s.Pending?AdminUi.Badge("첫 로그인 전","Warning"):s.Active?AdminUi.Badge("사용 중","Success"):AdminUi.Badge("중지","Neutral");
        void Rows()
        {
            rows.Children.Clear();var query=search.Text.Trim();hint.Visibility=search.Text.Length==0?Visibility.Visible:Visibility.Collapsed;
            var visible=staff.Where(s=>staffFilter switch{"active"=>s.Active&&!s.Pending,"stopped"=>!s.Active,_=>true}).Where(s=>query.Length==0||(s.Name+" "+s.Department+" "+s.Position+" "+s.Username+" "+s.Seat).Contains(query,StringComparison.CurrentCultureIgnoreCase)).ToArray();
            foreach(var s in visible)
            {
                var selected=s.Id==selectedStaff;var row=Columns();
                var person=new DockPanel();var avatar=AdminUi.Avatar(s.Name);if(selected)avatar.SetResourceReference(Border.BackgroundProperty,"Surface");person.Children.Add(avatar);
                var names=new StackPanel{Margin=new Thickness(10,0,8,0),VerticalAlignment=VerticalAlignment.Center};var name=AdminUi.Label(s.Name,"Ink",14,true);name.TextTrimming=TextTrimming.CharacterEllipsis;name.TextWrapping=TextWrapping.NoWrap;names.Children.Add(name);names.Children.Add(AdminUi.Label(s.Seat.Length>0?"좌석 "+s.Seat:"좌석 미지정","Faint",12));person.Children.Add(names);row.Children.Add(person);
                var department=new StackPanel{VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(0,0,8,0)};department.Children.Add(AdminUi.Label(s.Department,"Ink"));var role=string.Join(" · ",new[]{s.Position,s.Homeroom.Length>0?"담임 "+s.Homeroom:""}.Where(t=>t.Length>0));if(role.Length>0)department.Children.Add(AdminUi.Label(role,"Muted",12));Grid.SetColumn(department,1);row.Children.Add(department);
                var roles=new WrapPanel{VerticalAlignment=VerticalAlignment.Center};
                foreach(var (on,label,tone) in new[]{(s.Admin,"관리자","Accent"),(s.Broadcast,"전체 공지","Neutral"),(s.Calendar,"학사일정","Neutral"),(s.Rooms,"특별실","Neutral"),(s.Timetable&&!s.Admin,"시간표","Neutral"),(s.Courses,"교육과정","Neutral")}){if(!on)continue;var badge=AdminUi.Badge(label,tone,false);badge.Margin=new Thickness(0,2,6,2);if(selected)badge.SetResourceReference(Border.BackgroundProperty,"Surface");roles.Children.Add(badge);}
                Grid.SetColumn(roles,2);row.Children.Add(roles);var state=Status(s);Grid.SetColumn(state,3);row.Children.Add(state);
                var line=new Button{Content=row,Tag=selected?"selected":null};line.SetResourceReference(StyleProperty,"TableRow");AutomationProperties.SetName(line,s.Name+" 계정 설정");AutomationProperties.SetItemStatus(line,selected?"선택됨":"");
                line.Click+=(_,_)=>{selectedStaff=s.Id;Rows();Detail();};rows.Children.Add(line);
            }
            content.Visibility = visible.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            noStaff.Visibility = visible.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (visible.Length == 0)
                noStaff.Content = staff.Length == 0
                    ? AdminUi.EmptyCard("등록된 교직원이 없습니다", "위쪽 ‘교직원 등록’에서 학교 계정을 추가할 수 있습니다.")
                    : AdminUi.EmptyCard("일치하는 교직원이 없습니다.", "검색어나 상태 필터를 바꿔 보세요.");
            count.Text=visible.Length==staff.Length?$"전체 {staff.Length}명":$"{visible.Length}명 표시 · 전체 {staff.Length}명";
        }
        void Detail()
        {
            var s=staff.FirstOrDefault(x=>x.Id==selectedStaff);if(s is null){panel.Child=AdminUi.Label("교직원을 선택하세요.","Muted",14);return;}
            var stack=new StackPanel();var frame=new DockPanel();panel.Child=frame;
            var top=new DockPanel{Margin=new Thickness(0,0,0,18)};var state=Status(s);DockPanel.SetDock(state,Dock.Right);top.Children.Add(state);top.Children.Add(AdminUi.Avatar(s.Name,44));
            var who=new StackPanel{Margin=new Thickness(12,0,8,0),VerticalAlignment=VerticalAlignment.Center};who.Children.Add(AdminUi.Heading(s.Name));who.Children.Add(AdminUi.Label(string.Join(" · ",new[]{"로그인 이름 "+s.Username,s.Department,s.Position}.Where(v=>v.Trim().Length>0)),"Muted",11));top.Children.Add(who);stack.Children.Add(top);
            stack.Children.Add(AdminUi.Group("기본 정보"));
            var fields=new Grid();fields.ColumnDefinitions.Add(new ColumnDefinition());fields.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(12)});fields.ColumnDefinitions.Add(new ColumnDefinition());stack.Children.Add(fields);
            TextBox Input(string label,string value,int index,int maxLength)
            {
                if(index%2==0)fields.RowDefinitions.Add(new RowDefinition{Height=GridLength.Auto});
                var cell=new StackPanel{Margin=new Thickness(0,0,0,12)};var caption=AdminUi.Label(label,"Muted",13);caption.Margin=new Thickness(0,0,0,6);cell.Children.Add(caption);
                var box=new TextBox{Text=value,MaxLength=maxLength};AutomationProperties.SetName(box,label);cell.Children.Add(box);Grid.SetRow(cell,index/2);Grid.SetColumn(cell,index%2==0?0:2);fields.Children.Add(cell);return box;
            }
            var name=Input("이름",s.Name,0,40);var position=Input("직책",s.Position,1,50);var department=Input("부서",s.Department,2,60);var seat=Input("좌석 IP",s.Seat,3,15);var homeroom=Input("담임 학반 · 선택",s.Homeroom,4,5);homeroom.ToolTip="예: 3-1 (3학년 1반). 담임이 아니면 비웁니다.";seat.ToolTip="교사 PC 자동 로그인용 IPv4 · 계정 인증을 대신하지 않습니다. 비우면 연결 해제";
            var roles=AdminUi.Group("업무 권한");roles.Margin=new Thickness(0,8,0,0);stack.Children.Add(roles);
            CheckBox Switch(string title,string detail,bool value)
            {
                var text=new StackPanel();text.Children.Add(AdminUi.Label(title,"Ink",14,true));text.Children.Add(AdminUi.Label(detail,"Muted",12));
                var toggle=new CheckBox{Content=text,IsChecked=value};toggle.SetResourceReference(StyleProperty,"Switch");AutomationProperties.SetName(toggle,title);stack.Children.Add(toggle);return toggle;
            }
            var admin=Switch("시스템 관리자","관리자 프로그램에 로그인하고 계정을 관리합니다.",s.Admin);
            var broadcast=Switch("학교 전체 공지","전 교직원에게 공지 메시지를 보낼 수 있습니다.",s.Broadcast);
            var calendar=Switch("학사일정 담당","다른 교직원이 등록한 학사일정도 바꾸거나 취소합니다.",s.Calendar);
            var rooms=Switch("특별실 운영 담당","특별실을 추가하고 예약을 조정합니다.",s.Rooms);
            var timetable=Switch("시간표 담당",s.Admin?"관리자는 기본으로 시간표를 올릴 수 있습니다.":"나이스에서 받은 시간표를 올려 선생님들의 시간표에 반영합니다.",s.Timetable||s.Admin);timetable.IsEnabled=!s.Admin;
            var courses=Switch("특별활동 신청 담당","학생 명단을 올리고 특별활동 선착순 신청 링크를 보내며, 활동별 명단을 보고 학생을 넣거나 뺍니다. 관리자라도 이 권한이 없으면 결과를 볼 수 없습니다.",s.Courses);
            var actions=new DockPanel{Margin=new Thickness(0,18,0,0)};
            var reset=new Button{Content="계정 초기화",ToolTip="이 교사만 쓰는 새 초기 비밀번호를 만듭니다. 다시 로그인하면 개인 비밀번호를 새로 정합니다."};reset.SetResourceReference(StyleProperty,"DangerButton");actions.Children.Add(reset);
            var save=new Button{Content="변경 저장",Margin=new Thickness(8,0,0,0)};save.SetResourceReference(StyleProperty,"PrimaryButton");DockPanel.SetDock(save,Dock.Right);
            var toggleActive=new Button{Content=s.Active?"사용 중지":"다시 사용",Margin=new Thickness(8,0,0,0)};DockPanel.SetDock(toggleActive,Dock.Right);
            actions.Children.Add(save);actions.Children.Add(toggleActive);
            // Only a stopped account can be deleted, so a click on the wrong row cannot remove someone still at work.
            var remove=new Button{Content="계정 삭제",Margin=new Thickness(8,0,0,0),Visibility=s.Active?Visibility.Collapsed:Visibility.Visible,ToolTip="중지한 계정만 삭제할 수 있습니다. 되돌릴 수 없습니다."};remove.SetResourceReference(StyleProperty,"DangerButton");
            System.Windows.Automation.AutomationProperties.SetName(remove,s.Name+" 계정 삭제");DockPanel.SetDock(remove,Dock.Right);actions.Children.Add(remove);
            actions.Children.Add(new Border());DockPanel.SetDock(actions,Dock.Bottom);frame.Children.Add(actions);
            frame.Children.Add(new ScrollViewer{Content=stack,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled,Focusable=false});
            if(!s.Active){var hint=AdminUi.Label("중지된 계정입니다. 다시 쓰지 않을 계정이면 ‘계정 삭제’로 이름·로그인 정보를 지웁니다.","Muted",12);hint.TextWrapping=TextWrapping.Wrap;hint.Margin=new Thickness(0,8,0,0);stack.Children.Add(hint);}
            remove.Click+=async(_,_)=>await Run(async()=>
            {
                if(Notice.Show(InteractionOwner,s.Name+" 님의 계정을 삭제할까요?\n\n이름·부서·직책·로그인 이름·비밀번호를 지우고, 권한·좌석 IP·조직도 폴더에서도 뺍니다. 이미 주고받은 메시지와 등록한 일정은 남고 보낸 사람은 ‘삭제된 사용자’로 보입니다.\n\n되돌릴 수 없습니다. 같은 분이 다시 오면 새로 등록해야 합니다.","계정 삭제",MessageBoxButton.YesNo)!=MessageBoxResult.Yes)return;
                await api.Send<JsonElement>(HttpMethod.Post,"api/admin/users/"+s.Id+"/delete");selectedStaff=null;await StaffList();error.Text=s.Name+" 님의 계정을 삭제했습니다.";
            });
            save.Click+=async(_,_)=>await Run(async()=>
            {
                if (name.Text.Trim() != s.Name || department.Text.Trim() != s.Department || position.Text.Trim() != s.Position || homeroom.Text.Trim() != s.Homeroom ||
                    (admin.IsChecked == true) != s.Admin || (broadcast.IsChecked == true) != s.Broadcast)
                    await api.Send<JsonElement>(HttpMethod.Patch,"api/admin/users/"+s.Id,new{name=name.Text,department=department.Text,position=position.Text,homeroom=homeroom.Text.Trim(),password="",isAdmin=admin.IsChecked==true,canBroadcast=broadcast.IsChecked==true,active=s.Active});
                if(calendar.IsChecked!=s.Calendar||rooms.IsChecked!=s.Rooms||courses.IsChecked!=s.Courses)await api.Send<JsonElement>(HttpMethod.Post,"api/admin/office/permissions",new OfficePermissionRequest(s.Id,calendar.IsChecked==true,rooms.IsChecked==true,courses.IsChecked==true));
                if(admin.IsChecked!=true&&timetable.IsChecked!=s.Timetable)await api.Send<JsonElement>(HttpMethod.Post,"api/admin/timetable-managers",new{userId=s.Id,enabled=timetable.IsChecked==true});
                if(seat.Text.Trim()!=s.Seat)await api.Send<JsonElement>(HttpMethod.Post,"api/admin/staff/"+s.Id+"/seat",new StaffSeatRequest(seat.Text.Trim()));
                await api.RefreshSession();await StaffList();error.Text=s.Name+" 님의 설정을 저장했습니다.";
            });
            toggleActive.Click+=async(_,_)=>await Run(async()=>
            {
                if(s.Active&&Notice.Show(InteractionOwner,s.Name+" 님의 계정을 중지할까요?\n모든 기기에서 바로 로그아웃되고, 다시 사용으로 되돌릴 수 있습니다.","계정 사용 중지",MessageBoxButton.YesNo)!=MessageBoxResult.Yes)return;
                await api.Send<JsonElement>(HttpMethod.Patch,"api/admin/users/"+s.Id,new{name=s.Name,department=s.Department,position=s.Position,password="",isAdmin=s.Admin,canBroadcast=s.Broadcast,active=!s.Active});await api.RefreshSession();await StaffList();
            });
            reset.Click+=async(_,_)=>await Run(async()=>
            {
                if(Notice.Show(InteractionOwner,s.Name+" 님의 계정을 초기화할까요?\n\n이 교사만 쓰는 새 초기 비밀번호를 만들고, 모든 기기에서 로그아웃됩니다. 로그인 이름("+s.Username+")은 바뀌지 않습니다. 다시 로그인하면 개인 비밀번호를 새로 정합니다."+(s.Active?"":"\n\n지금 사용 중지 상태인 계정이며, 초기화하면 다시 사용할 수 있게 됩니다."),"교직원 계정 초기화",MessageBoxButton.YesNo)!=MessageBoxResult.Yes)return;
                var fresh=InitialPasswordWindow.NewPassword();
                await api.Send<JsonElement>(HttpMethod.Post,"api/admin/staff/"+s.Id+"/reset",new StaffAccountRequest(s.Username,s.Name,s.Department,null,fresh));
                // New sign-in details are for handing to this person, so a stopped account comes back with them.
                if(!s.Active)await api.Send<JsonElement>(HttpMethod.Patch,"api/admin/users/"+s.Id,new{name=s.Name,department=s.Department,position=s.Position,password="",isAdmin=s.Admin,canBroadcast=s.Broadcast,active=true});
                new InitialPasswordWindow(s.Name,s.Username,fresh,"계정을 초기화했습니다"){Owner=InteractionOwner}.Show();await StaffList();
            });
        }
        if(staff.All(s=>s.Id!=selectedStaff))selectedStaff=staff.FirstOrDefault()?.Id;
        search.TextChanged+=(_,_)=>Rows();Rows();Detail();
    }
    // The server records short codes; the page says them in words.
    static string AuditAction(string code)=>code switch
    {
        "staff.create"=>"교직원 등록","staff.reset"=>"계정 초기화","staff.stop"=>"계정 사용 중지","staff.resume"=>"계정 다시 사용","staff.delete"=>"계정 삭제","staff.seat"=>"좌석 IP 변경","staff.activate"=>"첫 설정 완료","staff.roster-folders"=>"조직도 폴더 변경",
        "office.permissions"=>"업무 권한 변경","room.save"=>"특별실 저장","booking.save"=>"특별실 예약","booking.cancel"=>"특별실 예약 취소","event.save"=>"학교 일정 저장","event.cancel"=>"학교 일정 취소","attachment.limit"=>"첨부 용량 변경",
        "timetable.enable"=>"시간표 기능 켬","timetable.disable"=>"시간표 기능 끔",
        _=>code.Split('.') is["feature",var name,var change]?(name switch{"chat"=>"채팅","tasks"=>"할 일","survey"=>"설문","calendar"=>"학사일정","rooms"=>"특별실 예약","remote"=>"원격 지원",_=>name})+" 기능 "+(change=="enable"?"켬":"끔"):code
    };
    async Task Audit()
    {
        var rows=await api.Get<JsonElement>("api/admin/office/audit");Page(false);Mark("audit");
        Heading("운영 변경 기록","관리자가 바꾼 계정·권한·학교 설정의 최근 운영 변경 기록입니다. 최대 200건까지 보입니다.",null,Embedded||Tabbed?null:("교직원 등록 · 승인",Administration));
        var list=new StackPanel();
        foreach(var row in rows.EnumerateArray())
        {
            var line=new DockPanel();var time=AdminUi.Label(DateTimeOffset.FromUnixTimeMilliseconds(row.GetProperty("createdAt").GetInt64()).ToOffset(TimeSpan.FromHours(9)).ToString("yyyy.MM.dd HH:mm"),"Faint",11);time.VerticalAlignment=VerticalAlignment.Center;DockPanel.SetDock(time,Dock.Right);line.Children.Add(time);
            var text=new StackPanel{Margin=new Thickness(0,0,12,0)};text.Children.Add(AdminUi.Label(AuditAction(Value(row,"action")),"Ink",14,true));var target=Value(row,"resourceId");
            // Most targets are internal ids that say nothing to a person; a number or a name is shown.
            text.Children.Add(AdminUi.Label(Value(row,"actor")+(target.Length is 0 or>=24||target=="features"?"":" · "+target),"Muted",12));line.Children.Add(text);
            var item=new Border{Child=line,Padding=new Thickness(16,10,16,10),BorderThickness=new Thickness(0,0,0,1)};item.SetResourceReference(Border.BorderBrushProperty,"Line");list.Children.Add(item);
        }
        if(rows.GetArrayLength()==0){var none=AdminUi.Label("아직 기록이 없습니다.","Muted",14);none.Margin=new Thickness(16,20,16,20);list.Children.Add(none);}
        var card=AdminUi.Card(list,0);card.ClipToBounds=true;body.Children.Add(card);
    }
    // Inside the administrator program the rail already links every page, so only the way back is shown.
    bool Embedded=>InteractionOwner is LocalServerWindow;
    void Heading(string title,string description,UIElement? action=null,(string Label,Func<Task> Open)? back=null)
    {
        if(back is{} link){var b=new Button{Content="‹  "+link.Label,HorizontalAlignment=HorizontalAlignment.Left,Margin=new Thickness(-8,0,0,6)};b.SetResourceReference(StyleProperty,"SubtleButton");b.Click+=async(_,_)=>await Run(link.Open);body.Children.Add(b);}
        var heading=new DockPanel{Margin=new Thickness(0,0,0,16)};
        if(action is not null){DockPanel.SetDock(action,Dock.Right);if(action is FrameworkElement e)e.VerticalAlignment=VerticalAlignment.Bottom;heading.Children.Add(action);}
        heading.Children.Add(AdminUi.PageTitle(title,description));body.Children.Add(heading);
    }
    async Task Administration()
    {
        var pending=await api.Get<JsonElement>("api/admin/registrations");
        Page(false);Mark("register");
        // In the administrator program this page is reached from 교직원·권한, so it leads back there; the messenger's window has tabs.
        Heading("교직원 등록 · 승인","새 교직원 계정을 미리 만들거나, 교직원이 보낸 가입 신청을 승인합니다.",null,Tabbed?null:("교직원 목록",StaffList));
        if(!Embedded&&!Tabbed)
        {
            // The teacher messenger has no rail, so its administrators get the other pages as a single row of links.
            var links=new WrapPanel{Margin=new Thickness(0,-6,0,16)};
            foreach(var (label,open) in new (string,Func<Task>)[]{("학사일정 · 특별실 예약",()=>Load(false)),("특별실 목록",async()=>{setup=await api.Get<JsonElement>("api/office/setup");await Rooms();}),("운영 변경 기록",Audit)})
            {var link=new Button{Content=label,Margin=new Thickness(0,0,6,6)};link.SetResourceReference(StyleProperty,"Chip");link.Click+=async(_,_)=>await Run(open);links.Children.Add(link);}
            body.Children.Add(links);
        }
        var recovery=new StackPanel();body.Children.Add(recovery);await RecoveryReview.Add(recovery,api,InteractionOwner,Administration);
        var content=new Grid();content.ColumnDefinitions.Add(new ColumnDefinition());content.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(16)});content.ColumnDefinitions.Add(new ColumnDefinition());content.RowDefinitions.Add(new RowDefinition{Height=GridLength.Auto});content.RowDefinitions.Add(new RowDefinition{Height=GridLength.Auto});body.Children.Add(content);
        // New account form.
        var form=new StackPanel();form.Children.Add(AdminUi.Heading("새 교직원 등록"));var note=AdminUi.Label("등록하면 이 교사만 쓰는 초기 비밀번호가 만들어집니다. 안내문을 복사해 전해 주세요. 처음 로그인할 때 개인 비밀번호로 바꾸며, 30일 안에 로그인하지 않으면 계정 초기화가 필요합니다.","Muted",13);note.Margin=new Thickness(0,4,0,16);form.Children.Add(note);
        var fields=new Grid();fields.ColumnDefinitions.Add(new ColumnDefinition());fields.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(12)});fields.ColumnDefinitions.Add(new ColumnDefinition());form.Children.Add(fields);
        TextBox Input(string label,int index,int maxLength,string? hint=null)
        {
            if(index%2==0)fields.RowDefinitions.Add(new RowDefinition{Height=GridLength.Auto});
            var cell=new StackPanel{Margin=new Thickness(0,0,0,12)};var caption=AdminUi.Label(label,"Muted",13);caption.Margin=new Thickness(0,0,0,6);cell.Children.Add(caption);
            var box=new TextBox{MaxLength=maxLength,ToolTip=hint};AutomationProperties.SetName(box,label);cell.Children.Add(box);Grid.SetRow(cell,index/2);Grid.SetColumn(cell,index%2==0?0:2);fields.Children.Add(cell);return box;
        }
        var name=Input("이름",0,40);var login=Input("로그인 이름",1,40,"기본은 본인 이름입니다. 동명이인은 이름.2처럼 구분하세요.");name.TextChanged+=(_,_)=>login.Text=name.Text.Trim();
        var department=Input("부서",2,60);var position=Input("직책",3,50,"예: 교무부장, 담임");var ip=Input("좌석 IP · 교사 자리 PC 주소 · 선택",4,15,"교사 PC 자동 로그인용 IPv4입니다. 아이디가 아니며 휴대폰 로그인에는 쓰지 않습니다.");var homeroom=Input("담임 학반 · 선택",5,5,"예: 3-1 (3학년 1반). 담임이 아니면 비웁니다. 메신저 조직도에서 이름 뒤에 (3-1)로 보입니다.");
        var register=new Button{Content="교직원 등록",HorizontalAlignment=HorizontalAlignment.Right,Margin=new Thickness(0,4,0,0)};register.SetResourceReference(StyleProperty,"PrimaryButton");form.Children.Add(register);
        register.Click+=async(_,_)=>await Run(async()=>
        {
            var fresh=InitialPasswordWindow.NewPassword();
            await api.Send<JsonElement>(HttpMethod.Post,"api/admin/staff",new StaffAccountRequest(login.Text.Trim(),name.Text,department.Text,ip.Text,fresh,position.Text,false,homeroom.Text.Trim()));
            var added=name.Text.Trim();var loginName=login.Text.Trim();await Administration();error.Text=added+" 님을 등록했습니다. 초기 비밀번호 창에서 안내문을 복사해 전해 주세요.";
            new InitialPasswordWindow(added,loginName,fresh,added+" 님을 등록했습니다"){Owner=InteractionOwner}.Show();
        });
        var formCard=AdminUi.Card(form);formCard.VerticalAlignment=VerticalAlignment.Top;content.Children.Add(formCard);
        // Sign-up requests waiting for approval.
        var requests=new StackPanel();var top=new DockPanel{Margin=new Thickness(0,0,0,12)};var count=AdminUi.Badge(pending.GetArrayLength()+"건",pending.GetArrayLength()>0?"Warning":"Neutral",false);DockPanel.SetDock(count,Dock.Right);top.Children.Add(count);top.Children.Add(AdminUi.Heading("가입 신청"));requests.Children.Add(top);
        foreach(var request in pending.EnumerateArray())
        {
            var row=new DockPanel{Margin=new Thickness(0,0,0,10)};var id=Value(request,"id");var who=Value(request,"name");
            var approve=new Button{Content="승인",Margin=new Thickness(6,0,0,0)};approve.SetResourceReference(StyleProperty,"PrimaryButton");AutomationProperties.SetName(approve,who+" 신청 승인");
            var reject=new Button{Content="반려",Margin=new Thickness(6,0,0,0)};AutomationProperties.SetName(reject,who+" 신청 반려");
            approve.Click+=async(_,_)=>await Run(async()=>{await api.Send<JsonElement>(HttpMethod.Post,"api/admin/registrations/"+id+"/approve");await Administration();error.Text=who+" 님의 가입을 승인했습니다.";});
            reject.Click+=async(_,_)=>await Run(async()=>{if(Notice.Show(InteractionOwner,who+" 님의 가입 신청을 반려할까요?","가입 신청 반려",MessageBoxButton.YesNo)!=MessageBoxResult.Yes)return;await api.Send<JsonElement>(HttpMethod.Post,"api/admin/registrations/"+id+"/reject");await Administration();});
            foreach(var b in new[]{reject,approve}){DockPanel.SetDock(b,Dock.Right);row.Children.Add(b);}
            row.Children.Add(AdminUi.Avatar(who));var text=new StackPanel{Margin=new Thickness(10,0,8,0),VerticalAlignment=VerticalAlignment.Center};text.Children.Add(AdminUi.Label(who,"Ink",14,true));
            var created=request.TryGetProperty("createdAt",out var at)&&at.ValueKind==JsonValueKind.Number?DateTimeOffset.FromUnixTimeMilliseconds(at.GetInt64()).ToOffset(TimeSpan.FromHours(9)).ToString("M월 d일 신청"):"";
            text.Children.Add(AdminUi.Label(string.Join(" · ",new[]{Value(request,"department"),"로그인 이름 "+Value(request,"username"),created}.Where(v=>v.Length>0)),"Muted",11));row.Children.Add(text);requests.Children.Add(row);
        }
        if(pending.GetArrayLength()==0)requests.Children.Add(AdminUi.Label("대기 중인 가입 신청이 없습니다. 교직원이 교사 메신저에서 ‘계정 신청’을 보내면 여기에 표시됩니다.","Muted",13));
        var requestCard=AdminUi.Card(requests);requestCard.VerticalAlignment=VerticalAlignment.Top;content.Children.Add(requestCard);
        content.SizeChanged+=(_,_)=>{var wide=content.ActualWidth>=760;Grid.SetColumn(requestCard,wide?2:0);Grid.SetRow(requestCard,wide?0:1);Grid.SetColumnSpan(formCard,wide?1:3);Grid.SetColumnSpan(requestCard,wide?1:3);requestCard.Margin=new Thickness(0,wide?0:16,0,0);};
    }
}
public sealed partial class OfficeWindow
{
    // The check: on a short window the list is scrolled to its end and the selected teacher's panel, save button and all,
    // is still in view. Returns where the save button ended up, or null when the list was too short to scroll.
    internal async Task<(double Top, double Bottom, double Window)?> VerifyStaffPanel()
    {
        static IEnumerable<T> Find<T>(DependencyObject node) where T : DependencyObject
        {
            for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(node); i++)
            { var child = System.Windows.Media.VisualTreeHelper.GetChild(node, i); if (child is T found) yield return found; foreach (var deeper in Find<T>(child)) yield return deeper; }
        }
        Button? save = null;
        for (var i = 0; i < 100 && save is null; i++) { UpdateLayout(); save = Find<Button>(this).FirstOrDefault(b => b.Content as string == "변경 저장"); if (save is null) await Task.Delay(100); }
        if (save is null) throw new InvalidOperationException("교직원·권한 화면에 변경 저장 버튼이 없음");
        var scroll = (ScrollViewer)surface.Child; UpdateLayout();
        if (scroll.ScrollableHeight <= 0) return null;
        scroll.ScrollToEnd(); UpdateLayout(); await Task.Delay(150); UpdateLayout();
        var top = save.TransformToAncestor(this).Transform(new Point()).Y;
        return (top, top + save.ActualHeight, ActualHeight);
    }
}
