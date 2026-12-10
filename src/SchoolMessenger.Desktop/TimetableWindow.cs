using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SchoolMessenger.Contracts;

namespace SchoolMessenger.Desktop;

public sealed partial class TimetableWindow:Window,IUnsaved
{
    readonly Api api;readonly Func<string,bool> feature;readonly MainWindow main;
    readonly StackPanel body=new(){Margin=new Thickness(16)};
    readonly TextBlock feedback=new(){TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,12,0,12)};

    readonly ComboBox scope=new(){MinWidth=220};
    bool busy;
    readonly ScrollViewer pageScroll=new(){VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
    // Pages that must not scroll as a whole (the swap board) fill this instead of the scrolling body.
    readonly Border fixedPage=new(){Visibility=Visibility.Collapsed};
    readonly Border scheduleFooter = new() { Visibility = Visibility.Collapsed, Padding = new Thickness(16,6,16,6), BorderThickness = new Thickness(0,1,0,0) };
    JsonElement setup;
    string? candidate,requestId;
    readonly Dictionary<string,ComboBox> classLinks=[];
    readonly Dictionary<(string Name,string? Subject),ComboBox> teacherLinks=[];
    DatePicker? start,end;
    public TimetableWindow(MainWindow main,string? selectedDate=null,bool swapQueue=false)
    { StatusTone.Watch(feedback);
        api=main.Api!;this.main=main;feature=main.Feature;main.RegisterWorkWindow(this);Resources=main.Resources;Title="교무톡 · 시간표";Width=960;Height=740;MinWidth=700;MinHeight=520;FontSize=13;
        Style=(Style)FindResource("SchoolWindow");WindowStartupLocation=WindowStartupLocation.CenterOwner;
        var page=new DockPanel();page.SetResourceReference(Panel.BackgroundProperty,"Surface");
        scheduleFooter.SetResourceReference(Border.BackgroundProperty,"Subtle");scheduleFooter.SetResourceReference(Border.BorderBrushProperty,"Line");
        DockPanel.SetDock(scheduleFooter,Dock.Bottom);page.Children.Add(scheduleFooter);pageScroll.Content=body;var stage=new Grid();stage.Children.Add(pageScroll);stage.Children.Add(fixedPage);page.Children.Add(stage);Content=page;
        feedback.IsVisibleChanged+=(_,_)=>{if(boardHint is not null)boardHint.Visibility=feedback.Visibility==Visibility.Visible?Visibility.Collapsed:Visibility.Visible;};
        if(DateTime.TryParse(selectedDate,out var day)){selected=day;weekly=false;}
        // A swap reminder opens straight onto the requests page.
        Loaded+=async(_,_)=>await Run(async()=>{await Load();if(swapQueue)await SwapQueue();});
    }
    record Choice(string Id,string Name){public override string ToString()=>Name;}
    static string TeacherLabel(JsonElement value)=>value.GetProperty("name").GetString()+" · "+value.GetProperty("department").GetString()+" · "+value.GetProperty("username").GetString();
    static TextBlock Text(string value,int size=14)=>new(){Text=value,FontSize=size,FontWeight=size>=20?FontWeights.Bold:FontWeights.Normal,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,0,0,10)};
    void Action(string label,Func<Task> action){var b=AdminUi.Tone(new Button{Content=label,Margin=new Thickness(0,0,8,10),HorizontalAlignment=HorizontalAlignment.Left},label);b.Click+=async(_,_)=>await Run(action);body.Children.Add(b);}
    async Task Run(Func<Task> action){if(busy)return;busy=true;body.IsEnabled=scheduleFooter.IsEnabled=fixedPage.IsEnabled=false;feedback.Text="";try{await action();}catch(Exception e){feedback.Text=e.Message;}finally{busy=false;body.IsEnabled=scheduleFooter.IsEnabled=fixedPage.IsEnabled=true;}}
    void ResetBody(bool board=false)
    {
        if(!board&&boardRestore is{} was){if(WindowState==WindowState.Normal){Width=was.Width;Height=was.Height;Left=was.Left;Top=was.Top;}boardRestore=null;}
        body.Children.Clear();scheduleFooter.Visibility=Visibility.Collapsed;scheduleFooter.Child=null;
        // The status line is one control that moves between pages.
        (feedback.Parent as Panel)?.Children.Remove(feedback);feedback.Margin=new Thickness(0,12,0,12);
        boardHint=null;fixedPage.Child=null;fixedPage.Visibility=Visibility.Collapsed;pageScroll.Visibility=Visibility.Visible;
    }
    DateTime selected=DateTime.UtcNow.AddHours(9).Date;bool weekly=true;StackPanel view=new();
    FrameworkElement Head()
    {
        var head=new StackPanel{Margin=new Thickness(0,0,0,8)};
        head.Children.Add(AdminUi.PageTitle("시간표","내 수업과 학급별 시간표"));
        var filters=new DockPanel{Margin=new Thickness(0,8,0,0)};
        scope.Margin=new Thickness(8,0,0,0);DockPanel.SetDock(scope,Dock.Right);if(scope.Parent is Panel old)old.Children.Remove(scope);filters.Children.Add(scope);
        System.Windows.Automation.AutomationProperties.SetName(scope,"조회할 시간표");
        var row=new WrapPanel{VerticalAlignment=VerticalAlignment.Center};filters.Children.Add(row);head.Children.Add(filters);
        var mode=new StackPanel{Orientation=Orientation.Horizontal};var pair=new Border{Child=mode,Padding=new Thickness(4),CornerRadius=new CornerRadius(6)};pair.SetResourceReference(Border.BackgroundProperty,"Soft");row.Children.Add(pair);
        Button Mode(string label,bool on,bool week){var b=new Button{Content=label,MinHeight=28,Padding=new Thickness(12,2,12,2),BorderThickness=new Thickness(on?1:0),Background=on?null:Brushes.Transparent};if(on)b.SetResourceReference(Control.BackgroundProperty,"Surface");else b.SetResourceReference(Control.ForegroundProperty,"Muted");b.Click+=async(_,_)=>await Run(async()=>{weekly=week;await Load();});return b;}
        mode.Children.Add(Mode("하루",!weekly,false));mode.Children.Add(Mode("한 주",weekly,true));
        Button Step(string label,int days,string name){var b=new Button{Content=label,Width=32,FontSize=18,Margin=new Thickness(4,0,0,0),Padding=new Thickness(0),HorizontalContentAlignment=HorizontalAlignment.Center,ToolTip=name};b.SetResourceReference(StyleProperty,"SubtleButton");b.Click+=async(_,_)=>await Run(async()=>{selected=selected.AddDays(days);await Load();});System.Windows.Automation.AutomationProperties.SetName(b,name);return b;}
        var monday=selected.AddDays(-((int)selected.DayOfWeek+6)%7);var when=weekly?monday.ToString("M.d")+" ~ "+monday.AddDays(4).ToString("M.d"):selected.ToString("M월 d일 dddd",Korean);
        var label=AdminUi.Label(when,"Ink",13,true);label.VerticalAlignment=VerticalAlignment.Center;label.Margin=new Thickness(4,0,4,0);
        row.Children.Add(Step("‹",weekly?-7:-1,"이전"));row.Children.Add(label);row.Children.Add(Step("›",weekly?7:1,"다음"));
        var today=new Button{Content="오늘",Margin=new Thickness(4,0,0,0)};today.SetResourceReference(StyleProperty,"SubtleButton");today.Click+=async(_,_)=>await Run(async()=>{selected=DateTime.UtcNow.AddHours(9).Date;await Load();});row.Children.Add(today);
        return head;
    }
    async Task Load()
    {
        setup=await api.Get<JsonElement>("api/timetable/setup");ResetBody();pageScroll.ScrollToTop();
        // A homeroom teacher's own class comes right after their own lessons.
        var ownClasses=setup.GetProperty("myClasses").EnumerateArray().Select(c=>c.GetString()).ToArray();var rooms=setup.GetProperty("classes").EnumerateArray().Select(r=>(Id:r.GetProperty("id").GetString()!,Name:r.GetProperty("name").GetString()!)).ToArray();
        var choices=new[]{new Choice("mine","내 수업")}.Concat(rooms.Where(r=>ownClasses.Contains(r.Id)).Select(r=>new Choice(r.Id,"우리 반 · "+r.Name))).Concat(rooms.Where(r=>!ownClasses.Contains(r.Id)).Select(r=>new Choice(r.Id,r.Name))).ToArray();
        var previous=(scope.SelectedItem as Choice)?.Id;scope.SelectionChanged-=ScopeChanged;scope.ItemsSource=choices;scope.SelectedItem=choices.FirstOrDefault(c=>c.Id==previous)??choices[0];scope.SelectionChanged+=ScopeChanged;
        body.Children.Add(Head());body.Children.Add(feedback);
        var notices=await api.Get<TimetableNotice[]>("api/timetable/notices");
        var unread=notices.Where(n=>n.ReadAt is null).OrderBy(n=>n.Date,StringComparer.Ordinal).ToArray();
        if(unread.Length>1){var all=new Button{Content="알림 모두 확인",HorizontalAlignment=HorizontalAlignment.Left,Margin=new Thickness(0,0,0,8)};all.SetResourceReference(StyleProperty,"SubtleButton");all.Click+=async(_,_)=>await Run(async()=>{foreach(var n in unread)await api.Send<JsonElement>(HttpMethod.Post,$"api/timetable/notices/{n.Revision}/read");await Load();});body.Children.Add(all);}
        foreach(var n in unread.Take(5))
        {
            var note=new Button{Content=n.Title,HorizontalAlignment=HorizontalAlignment.Left,Margin=new Thickness(0,0,0,8),ToolTip="누르면 그 날짜의 시간표를 봅니다."};note.SetResourceReference(Control.BackgroundProperty,"ChangeTint");note.SetResourceReference(Control.ForegroundProperty,"ChangeInk");note.BorderThickness=new Thickness(0);
            note.Click+=async(_,_)=>await Run(async()=>{selected=DateTime.Parse(n.Date);weekly=false;var choice=choices.FirstOrDefault(c=>n.ClassIds.Contains(c.Id));if(choice is not null)scope.SelectedItem=choice;await api.Send<JsonElement>(HttpMethod.Post,$"api/timetable/notices/{n.Revision}/read");await Load();});body.Children.Add(note);
        }
        var hasTimetable = await ShowTimetable();
        AddScheduleActions(hasTimetable);
        if(setup.GetProperty("canManage").GetBoolean()||setup.GetProperty("isAdmin").GetBoolean())
        {
            var tools=new WrapPanel{Margin=new Thickness(0,4,0,8)};body.Children.Add(tools);
            void Tool(string label,Func<Task> action){var b=new Button{Content=label,Margin=new Thickness(0,0,4,0)};b.SetResourceReference(StyleProperty,"SubtleButton");b.Click+=async(_,_)=>await Run(action);tools.Children.Add(b);}
            if(CanManageSchedule){if(hasTimetable){Tool("시간표 올리기",Choose);Tool("나이스 파일 받는 방법",()=>{ScheduleGuide(1).ShowDialog();return Task.CompletedTask;});}Tool("게시 이력 · 취소",History);}
            if(setup.GetProperty("isAdmin").GetBoolean())Tool("시간표 담당자 · 담임 연결",Administration);
        }
        var pending=setup.GetProperty("pending").GetInt32();if(pending>0)body.Children.Add(AdminUi.Label("앱 전달 대기 "+pending+"건 · 외부 연결이 복구되면 재시도합니다.","Muted",12));
        if(setup.GetProperty("error").ValueKind==JsonValueKind.String)body.Children.Add(AdminUi.Label(setup.GetProperty("error").GetString()!,"Warning",12));
    }
    async void ScopeChanged(object sender,SelectionChangedEventArgs e){if(!busy)await Run(Load);}
    static readonly System.Globalization.CultureInfo Korean=System.Globalization.CultureInfo.GetCultureInfo("ko-KR");
    async Task<bool> ShowTimetable()
    {
        if(view is not null)body.Children.Remove(view);view=new StackPanel();body.Children.Add(view);
        var choice=scope.SelectedItem as Choice??new Choice("mine","내 수업");var mine=choice.Id=="mine";
        var room=mine?default:setup.GetProperty("classes").EnumerateArray().FirstOrDefault(r=>r.GetProperty("id").GetString()==choice.Id);var grade=!mine&&room.ValueKind==JsonValueKind.Object?room.GetProperty("grade").GetInt32():1;
        var first=weekly?selected.AddDays(-((int)selected.DayOfWeek+6)%7):selected;var count=weekly?7:1;var days=new List<TimetableDay>();long? revision=null;
        for(var i=0;i<count;i++)
        {
            var day=await api.Get<TimetableDay>("api/timetable/day?date="+first.AddDays(i).ToString("yyyy-MM-dd")+(mine?"&mine=true":"&classId="+choice.Id));
            if(revision is not null&&revision!=day.Revision)throw new InvalidOperationException("조회 중 시간표가 갱신되었습니다. 다시 조회하세요.");revision=day.Revision;days.Add(day);
        }
        // School events that take lessons, shown in those lessons. The timetable works without them.
        JsonElement[] events=[];
        if(feature("calendar"))try{events=(await api.Get<JsonElement>("api/office/events?from="+first.ToString("yyyy-MM-dd")+"&to="+first.AddDays(count).ToString("yyyy-MM-dd"))).EnumerateArray().Where(e=>OfficeWindow.Periods(e).Length>0).ToArray();}catch(Exception e)when(e is InvalidOperationException or HttpRequestException or TaskCanceledException or JsonException){}
        JsonElement[] At(DateTime date,int period)=>events.Where(e=>OfficeWindow.Covers(e,date)&&OfficeWindow.Periods(e).Contains(period)).ToArray();
        Border EventTag(JsonElement e,bool lessons)
        {
            var title=e.GetProperty("title").GetString()??"";var text=new TextBlock{FontSize=lessons?12:11,FontWeight=FontWeights.SemiBold,TextTrimming=TextTrimming.CharacterEllipsis,Foreground=Avatar.Ink(title)};
            text.Inlines.Add(new System.Windows.Documents.Run((lessons?SchoolDay.PeriodText(OfficeWindow.Periods(e)):"행사")+" "){FontWeight=FontWeights.Normal});text.Inlines.Add(new System.Windows.Documents.Run(title));
            return new Border{Child=text,Background=Avatar.Back(title),CornerRadius=new CornerRadius(6),Padding=new Thickness(5,1,5,1),Margin=new Thickness(0,0,0,1),ToolTip=title+" · "+SchoolDay.PeriodText(OfficeWindow.Periods(e))+" · "+e.GetProperty("ownerName").GetString()+" 등록"+(e.GetProperty("description").GetString() is{Length:>0} about?"\n"+about:"")};
        }
        printDays = days.ToArray();
        printTitle = choice.Name + " 시간표";
        var lessons=days.SelectMany(d=>d.Slots).Where(s=>s.Subject.Length>0).ToArray();var published=days.Max(d=>d.PublishedAt);
        if (published == 0 && lessons.Length == 0)
        {
            Button? upload = null;
            if (CanManageSchedule)
            {
                upload = new Button { Content = "시간표 올리기" };
                upload.SetResourceReference(StyleProperty, "PrimaryButton");
                upload.Click += async (_, _) => await Run(Choose);
            }
            view.Children.Add(AdminUi.EmptyCard("아직 올라온 시간표가 없습니다",
                CanManageSchedule ? "나이스에서 받은 시간표 파일을 올리면 교직원이 여기서 볼 수 있습니다." : "시간표 담당자가 올리면 여기에 표시됩니다.", upload));
            return false;
        }
        if(days.Any(d=>d.MissingClasses.Length>0))view.Children.Add(AdminUi.Label("일부 학급의 적용 가능한 기초시간표가 없습니다.","Warning",12));
        var periods=SchoolDay.Lessons(grade is >=1 and <=3?grade:1,7).ToList();foreach(var extra in lessons.Select(s=>s.Period).Distinct().Where(p=>p>7).Order())periods.Add(SchoolDay.Lessons(grade is >=1 and <=3?grade:1).FirstOrDefault(p=>p.Number==extra)??new SchoolPeriod(extra,extra+"교시","","",true));
        TextBlock Lesson(TimetableSlot s,double size,bool teacher=true)
        {
            // The teacher sits right beside the subject, as in the NEIS tables; my own lessons say the class instead.
            var line=new TextBlock{TextWrapping=TextWrapping.Wrap,FontSize=size};line.SetResourceReference(TextBlock.ForegroundProperty,s.Changed?"ChangeInk":"Blue");
            line.Inlines.Add(new System.Windows.Documents.Run(s.Subject){FontWeight=FontWeights.SemiBold});if(teacher&&!mine&&s.TeacherName.Length>0)line.Inlines.Add(new System.Windows.Documents.Run(" "+string.Join('⁠',s.TeacherName.ToCharArray())){FontSize=size-1,FontWeight=FontWeights.Normal});return line;
        }
        string? Before(TimetableSlot s)=>s.Changed?"변경 전: "+(s.BeforeSubject.Length==0?"수업 없음":s.BeforeSubject+" · "+s.BeforeTeacher):null;
        if(weekly)
        {
            var shown=days.Select((d,i)=>(Day:d,Date:first.AddDays(i))).Where(x=>x.Date.DayOfWeek is not(DayOfWeek.Saturday or DayOfWeek.Sunday)||x.Day.Slots.Any(s=>s.Subject.Length>0)).ToArray();
            var grid=new Grid();grid.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(72)});foreach(var _ in shown)grid.ColumnDefinitions.Add(new ColumnDefinition());for(var r=0;r<=periods.Count;r++)grid.RowDefinitions.Add(new RowDefinition{Height=GridLength.Auto});
            var today=DateTime.UtcNow.AddHours(9).Date;
            void Place(UIElement e,int r,int c){Grid.SetRow(e,r);Grid.SetColumn(e,c);grid.Children.Add(e);}
            var corner=new Border{Padding=new Thickness(12,8,12,8)};corner.SetResourceReference(Border.BackgroundProperty,"Subtle");corner.Child=AdminUi.Label("교시","Muted",12);Place(corner,0,0);
            for(var c=0;c<shown.Length;c++)
            {
                var isToday=shown[c].Date==today;var head=AdminUi.Label(shown[c].Date.ToString("ddd M.d",Korean)+(isToday?" · 오늘":""),isToday?"Blue":"Muted",12,isToday);head.HorizontalAlignment=HorizontalAlignment.Center;
                var cell=new Border{Child=head,Padding=new Thickness(4,8,4,8)};cell.SetResourceReference(Border.BackgroundProperty,isToday?"Pale":"Subtle");Place(cell,0,c+1);
            }
            for(var r=0;r<periods.Count;r++)
            {
                var side=new StackPanel{Margin=new Thickness(10,2,6,2)};side.Children.Add(AdminUi.Label(periods[r].Label.Split(' ')[0],"Ink",12,true));if(periods[r].Start.Length>0)side.Children.Add(AdminUi.Label(periods[r].Start,"Muted",11));
                var sideCell=new Border{Child=side,BorderThickness=new Thickness(0,1,0,0)};sideCell.SetResourceReference(Border.BorderBrushProperty,"Line");Place(sideCell,r+1,0);
                for(var c=0;c<shown.Length;c++)
                {
                    var slots=shown[c].Day.Slots.Where(s=>s.Period==periods[r].Number&&s.Subject.Length>0).ToArray();var cell=new StackPanel{Margin=new Thickness(3,0,3,0)};
                    foreach(var e in At(shown[c].Date,periods[r].Number))cell.Children.Add(EventTag(e,false));
                    foreach(var s in slots)
                    {
                        // Two lines in every view: the subject, then the class (내 수업) or the teacher (a class), so a class
                        // week is as tall as one's own. A lesson changed from the base timetable (an approved swap, a NEIS
                        // daily file) is yellow with a darker bar on its left, and says what it was on hover.
                        var content=new StackPanel();content.Children.Add(Lesson(s,13,false));
                        var who=mine?s.ClassName:s.TeacherName;var note=who+(s.Changed?(who.Length>0?" · ":"")+"변경":"");
                        if(note.Length>0)content.Children.Add(AdminUi.Label(note,s.Changed?"ChangeInk":"Muted",11));
                        var card=new Border{Child=content,Padding=new Thickness(s.Changed?3:5,0,5,0),CornerRadius=new CornerRadius(6),Margin=new Thickness(0,0,0,1),ToolTip=Before(s),
                            BorderThickness=new Thickness(s.Changed?3:0,0,0,0),Tag=s.Changed?"changed-lesson":"lesson"};
                        card.SetResourceReference(Border.BackgroundProperty,s.Changed?"ChangeTint":"Pale");if(s.Changed)card.SetResourceReference(Border.BorderBrushProperty,"ChangeLine");cell.Children.Add(card);
                    }
                    var host=new Border{Child=cell,BorderThickness=new Thickness(0,1,0,0),MinHeight=34};host.SetResourceReference(Border.BorderBrushProperty,"Line");if(shown[c].Date==today)host.SetResourceReference(Border.BackgroundProperty,"Subtle");Place(host,r+1,c+1);
                }
            }
            var frame=new Border{Child=grid,BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(10),ClipToBounds=true};frame.SetResourceReference(Border.BorderBrushProperty,"Line");view.Children.Add(frame);
        }
        else
        {
            var today=days[0].Slots.Where(s=>s.Subject.Length>0).OrderBy(s=>s.Period).ToArray();
            foreach(var e in events.Where(e=>OfficeWindow.Covers(e,first))){var tag=EventTag(e,true);tag.Padding=new Thickness(10,6,10,6);tag.Margin=new Thickness(0,0,0,8);view.Children.Add(tag);}
            if(today.Length==0)view.Children.Add(AdminUi.Empty(mine?"이 날은 내 수업이 없습니다":"이 날은 수업이 없습니다","다른 날짜로 이동하거나 한 주 보기로 확인하세요."));
            foreach(var s in today)
            {
                var period=periods.FirstOrDefault(p=>p.Number==s.Period);var row=new DockPanel();var left=new StackPanel{Width=112};left.Children.Add(AdminUi.Label(period?.Label.Split(' ')[0]??s.Period+"교시","Ink",13,true));if(period is{Start.Length:>0})left.Children.Add(AdminUi.Label(period.Start+" ~ "+period.End,"Faint",11));DockPanel.SetDock(left,Dock.Left);row.Children.Add(left);
                if(s.Changed){var changed=AdminUi.Label("변경","ChangeInk",12,true);changed.VerticalAlignment=VerticalAlignment.Center;DockPanel.SetDock(changed,Dock.Right);row.Children.Add(changed);}
                var middle=new StackPanel();middle.Children.Add(Lesson(s,13));if(mine)middle.Children.Add(AdminUi.Label(s.ClassName,"Muted",12));if(Before(s) is{} before)middle.Children.Add(AdminUi.Label(before,"ChangeInk",11));row.Children.Add(middle);
                var card=AdminUi.Card(row,16);card.Margin=new Thickness(0,0,0,8);if(s.Changed){card.SetResourceReference(Border.BackgroundProperty,"ChangeTint");card.SetResourceReference(Border.BorderBrushProperty,"ChangeLine");card.BorderThickness=new Thickness(4,1,1,1);}view.Children.Add(card);
            }
            if(!mine&&grade is >=1 and <=3)view.Children.Add(AdminUi.Label(string.Join(" · ",SchoolDay.Schedule(grade).Where(p=>!p.Lesson).Select(p=>p.Label)),"Faint",11));
        }
        if(published>0){var note=AdminUi.Label("마지막 게시 "+DateTimeOffset.FromUnixTimeMilliseconds(published).ToOffset(TimeSpan.FromHours(9)).ToString("M.d HH:mm")+(mine&&weekly?" · 표시 시간은 학년별 일과에 따릅니다":""),"Faint",11);note.Margin=new Thickness(0,8,0,0);view.Children.Add(note);}
        return true;
    }
    readonly List<(string Name,JsonElement Value)> imports=[];
    public async Task Refresh(){if(view.Parent==body)await Run(Load);}
    Task Choose() => Choose([]);
    // gradeFiles: base timetables picked grade by grade; each file must hold exactly that grade.
    async Task Choose(string[] approvalIds, (int Grade, string Path)[]? gradeFiles = null)
    {
        string[] paths;
        if (gradeFiles is null)
        {
            var dialog=new Microsoft.Win32.OpenFileDialog{Title="나이스에서 받은 시간표 파일 선택",Filter="시간표 엑셀 (*.xlsx)|*.xlsx",Multiselect=true};if(dialog.ShowDialog(this)!=true)return;
            paths = dialog.FileNames;
        }
        else paths = gradeFiles.Select(f => f.Path).ToArray();
        if (paths.Length > 20)
            throw new InvalidOperationException("시간표 엑셀은 한 번에 20개까지 선택할 수 있습니다.");
        var selectedFiles = new List<(string Name, FileStream Stream)>();
        try
        {
            // Check every local file before creating any import drafts on the server.
            foreach (var path in paths)
                selectedFiles.Add((Path.GetFileName(path), OpenTimetableFile(path)));
            publishingSwaps = approvalIds;
            imports.Clear();
            for (var i = 0; i < selectedFiles.Count; i++)
            {
                var (name, stream) = selectedFiles[i];
                feedback.Text = name + " 읽는 중…";
                using var form = new MultipartFormDataContent();
                form.Add(new StreamContent(stream), "file", name);
                try
                {
                    imports.Add((name, await api.Send<JsonElement>(HttpMethod.Post, "api/timetable/import", content: form)));
                }
                catch (Exception e)
                {
                    throw new InvalidOperationException(name + ": " + e.Message, e);
                }
                if (gradeFiles is null) continue;
                var book = imports[^1].Value.GetProperty("workbook");
                if (book.GetProperty("kind").GetString() != "base")
                    throw new InvalidOperationException(name + ": 기초시간표 파일이 아닙니다. 나이스에서 기초시간표를 내려받아 올려 주세요.");
                var found = book.GetProperty("cells").EnumerateArray().Select(c => c.GetProperty("grade").GetInt32()).Distinct().Order().ToArray();
                if (found.Length != 1 || found[0] != gradeFiles[i].Grade)
                    throw new InvalidOperationException($"{gradeFiles[i].Grade}학년 칸에 올린 {name}은 {string.Join("·", found)}학년 시간표입니다. 학년에 맞는 파일을 선택하세요.");
            }
        }
        finally
        {
            foreach (var (_, stream) in selectedFiles) stream.Dispose();
        }
        ShowImports();
    }
    // The uploaded files, the dates a base timetable applies to and the accounts to choose for same-named teachers.
    void ShowImports()
    {
        feedback.Text="";candidate=null;requestId=null;teacherLinks.Clear();pageScroll.ScrollToTop();
        ResetBody();body.Children.Add(AdminUi.Heading("시간표 올리기",22));var intro=AdminUi.Label("올린 파일을 확인하세요. 기초시간표에서 달라지는 수업은 노란색으로 표시됩니다.");intro.Margin=new Thickness(0,8,0,16);body.Children.Add(intro);body.Children.Add(feedback);
        var files=new StackPanel();var hasBase=false;
        foreach(var (name,value) in imports)
        {
            var book=value.GetProperty("workbook");var kind=book.GetProperty("kind").GetString();var cells=book.GetProperty("cells").EnumerateArray().ToArray();hasBase|=kind=="base";
            var grades=string.Join("·",cells.Select(c=>c.GetProperty("grade").GetInt32()).Distinct().Order());var dates=cells.Select(c=>c.TryGetProperty("date",out var d)&&d.ValueKind==JsonValueKind.String?d.GetString()!:"").Where(d=>d.Length>0).Distinct().Order().ToArray();
            var range=dates.Length==0?"":dates.Length==1?dates[0]:dates[0]+" ~ "+dates[^1];
            var what=kind=="base"?"기초시간표":kind=="changes"?(cells.Length==0?"변경 수업 · 이번 파일에는 변경이 없습니다":"변경 수업 "+cells.Length+"건 · "+range):"강의실별 수업 · "+range;
            var row=new StackPanel{Margin=new Thickness(0,0,0,12)};row.Children.Add(AdminUi.Label(name,"Ink",13,true));row.Children.Add(AdminUi.Label((grades.Length>0?grades+"학년 · ":"")+what,"Muted",12));files.Children.Add(row);
        }
        body.Children.Add(AdminUi.Card(files,16));
        start=new DatePicker();end=new DatePicker();
        if(hasBase)
        {
            var first=imports.First(i=>i.Value.GetProperty("workbook").GetProperty("kind").GetString()=="base").Value.GetProperty("workbook");var year=first.GetProperty("year").GetInt32();var one=first.GetProperty("semester").GetInt32()==1;
            start.SelectedDate=new DateTime(year,one?3:8,1);end.SelectedDate=one?new DateTime(year,7,31):new DateTime(year+1,2,28);
            var dates=new StackPanel{Orientation=Orientation.Horizontal,Margin=new Thickness(0,16,0,0)};var a=new StackPanel{Width=180,Margin=new Thickness(0,0,12,0)};a.Children.Add(AdminUi.Label("기초시간표 적용 시작일","Muted",12));a.Children.Add(start);var b=new StackPanel{Width=180};b.Children.Add(AdminUi.Label("적용 종료일","Muted",12));b.Children.Add(end);dates.Children.Add(a);dates.Children.Add(b);body.Children.Add(dates);
        }
        var choices=setup.GetProperty("teachers").EnumerateArray().Select(r=>new Choice(r.GetProperty("id").GetString()!,TeacherLabel(r))).ToArray();
        var listed=imports.SelectMany(i=>i.Value.GetProperty("teachers").EnumerateArray()).ToArray();
        var people=listed.DistinctBy(t=>t.GetProperty("source").GetString()).ToArray();
        var alike=people.Where(t=>t.GetProperty("candidates").GetArrayLength()>1).ToArray();
        if(alike.Length>0)
        {
            // Names match accounts by themselves; only a name several accounts share is chosen here, once per subject it teaches,
            // pre-filled with the choice from the last upload.
            var pick=AdminUi.Group("이름이 같은 선생님이 있어 과목마다 계정을 골라 주세요");pick.Margin=new Thickness(0,16,0,4);body.Children.Add(pick);
            var remember=AdminUi.Label("고른 내용은 기억해 두었다가 다음에 시간표를 올릴 때 미리 채웁니다.","Muted",12);remember.Margin=new Thickness(0,0,0,8);body.Children.Add(remember);
            foreach(var t in alike)
            {
                var name=t.GetProperty("source").GetString()!;var ids=t.GetProperty("candidates").EnumerateArray().Select(x=>x.GetString()).ToArray();
                // An older server lists no subjects: one choice then covers the name.
                var subjects=listed.Where(x=>x.GetProperty("source").GetString()==name&&x.TryGetProperty("subjects",out _)).SelectMany(x=>x.GetProperty("subjects").EnumerateArray())
                    .Select(s=>(Subject:(string?)s.GetProperty("subject").GetString()!,Linked:s.GetProperty("linked").ValueKind==JsonValueKind.String?s.GetProperty("linked").GetString():null)).DistinctBy(s=>s.Subject).ToList();
                if(subjects.Count==0)subjects.Add((null,null));
                foreach(var (subject,linked) in subjects)
                {
                    var items=choices.Where(c=>ids.Contains(c.Id)).ToArray();
                    var box=new ComboBox{ItemsSource=items,SelectedItem=items.FirstOrDefault(c=>c.Id==linked),Margin=new Thickness(0,4,0,8),Width=320,HorizontalAlignment=HorizontalAlignment.Left};
                    System.Windows.Automation.AutomationProperties.SetName(box,subject is null?name:$"{name} {subject}");
                    teacherLinks.Add((name,subject),box);body.Children.Add(AdminUi.Label(subject is null?name:$"{name} · {subject}","Ink",13));body.Children.Add(box);
                }
            }
        }
        var none=people.Where(t=>t.GetProperty("candidates").GetArrayLength()==0).Select(t=>t.GetProperty("source").GetString()).ToArray();
        if(none.Length>0){var note=AdminUi.Label($"아직 계정이 없는 선생님 {none.Length}명은 이름만 표시되고, 계정이 만들어지면 이름으로 연결됩니다: "+string.Join(", ",none),"Muted",12);note.Margin=new Thickness(0,16,0,0);body.Children.Add(note);}
        var actions=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right,Margin=new Thickness(0,16,0,0)};body.Children.Add(actions);
        var cancel=new Button{Content="취소",Margin=new Thickness(0,0,8,0)};cancel.SetResourceReference(StyleProperty,"SubtleButton");cancel.Click+=async(_,_)=>await Run(Load);actions.Children.Add(cancel);
        var next=new Button{Content="변경 내용 확인"};next.SetResourceReference(StyleProperty,"PrimaryButton");next.Click+=async(_,_)=>await Run(Preview);actions.Children.Add(next);
    }
    static FileStream OpenTimetableFile(string path)
    {
        try
        {
            return File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (IOException e) when ((e.HResult & 0xffff) is 32 or 33)
        {
            throw new InvalidOperationException($"{Path.GetFileName(path)} 파일을 읽을 수 없습니다. 엑셀이나 파일을 사용 중인 프로그램에서 닫은 뒤 다시 올려주세요.", e);
        }
    }
    // Two accounts sharing one made-up name: the upload page asks for one per subject, with last time's choice already filled in.
    internal async Task VerifySameNames(Action<string> capture)
    {
        var accounts=setup.GetProperty("teachers").EnumerateArray().Select(t=>t.GetProperty("id").GetString()!).Take(2).ToArray();
        if(accounts.Length<2)return;
        var file=JsonSerializer.SerializeToElement(new{draftId="verify",workbook=new{kind="changes",year=2030,semester=1,cells=new[]{new{grade=1,date="2030-03-04"}}},
            teachers=new[]{new{source="가상동명",candidates=accounts,subjects=new object[]{new{subject="수학",linked=accounts[0]},new{subject="영어",linked=(string?)null}}}}});
        imports.Clear();imports.Add(("1학년 변경 수업 조회(주간).xlsx",file));ShowImports();UpdateLayout();
        var math=teacherLinks.GetValueOrDefault(("가상동명","수학"));var english=teacherLinks.GetValueOrDefault(("가상동명","영어"));
        if(teacherLinks.Count!=2||(math?.SelectedItem as Choice)?.Id!=accounts[0]||english?.SelectedItem is not null)throw new InvalidOperationException("이름이 같은 선생님을 과목마다 고르는 칸이 맞지 않습니다.");
        capture("timetable-upload-same-name");
        imports.Clear();await Load();
    }
    async Task Preview()
    {
        var ids=imports.Select(i=>i.Value.GetProperty("draftId").GetString()!).ToArray();
        var links=teacherLinks.Where(c=>c.Value.SelectedItem is Choice).Select(c=>new TimetableLink(c.Key.Name,((Choice)c.Value.SelectedItem).Id,c.Key.Subject)).ToArray();
        var value=await api.Send<JsonElement>(HttpMethod.Post,"api/timetable/preview",new TimetablePreviewRequest(ids[0],start?.SelectedDate?.ToString("yyyy-MM-dd")??"",end?.SelectedDate?.ToString("yyyy-MM-dd")??"",[],links,ids));
        ShowPreview(value);
    }
    // 게시 전 확인: what changes, days left as they were, swaps approved here that the file would undo.
    void ShowPreview(JsonElement value)
    {
        candidate=value.GetProperty("candidateId").GetString();requestId=Guid.NewGuid().ToString("N");pageScroll.ScrollToTop();
        ResetBody();body.Children.Add(AdminUi.Heading(publishingSwaps.Length == 0 ? "게시 전 확인" : $"교체 신청 {publishingSwaps.Length}건 승인·게시",22));var count=value.GetProperty("changedCount").GetInt32();
        var description=count>0?$"달라지는 수업 {count}개 · 게시하면 관련 선생님과 담임 선생님께 알림이 갑니다."
            :publishingSwaps.Length>0?"지금 시간표와 달라지는 수업이 없습니다. 게시하면 관련 선생님께 승인 알림이 갑니다."
            :"지금 시간표와 달라지는 수업이 없습니다. 게시해도 알림은 가지 않습니다.";
        var intro=AdminUi.Label(description);intro.Margin=new Thickness(0,8,0,16);body.Children.Add(intro);body.Children.Add(feedback);
        // An older server sends neither of these: nothing more is shown.
        if(value.TryGetProperty("pastDays",out var past)&&past.GetInt32()>0){var note=AdminUi.Label($"파일의 지난 날짜 {past.GetInt32()}일은 그대로 두고 오늘부터 반영합니다.","Muted",12);note.Margin=new Thickness(0,0,0,12);body.Children.Add(note);}
        if(value.TryGetProperty("undone",out var undone)&&undone.GetArrayLength() is var lost and >0)
        {
            var warn=new StackPanel();warn.Children.Add(AdminUi.Label($"교무톡에서 승인한 교체 {lost}건이 이 파일에는 없어 되돌아갑니다","ChangeInk",13,true));
            var hint=AdminUi.Label("나이스에 아직 입력하지 않았다면 입력한 뒤 다시 받아 올려 주세요. 그대로 게시하면 파일대로 바뀝니다.","Muted",12);hint.TextWrapping=TextWrapping.Wrap;hint.Margin=new Thickness(0,4,0,8);warn.Children.Add(hint);
            foreach(var u in undone.EnumerateArray().Take(10))
            {
                string Lesson(string subject,string teacher)=>u.GetProperty(subject).GetString() is{Length:>0} s?s+(u.GetProperty(teacher).GetString() is{Length:>0} t?"("+t+")":""):"수업 없음";
                warn.Children.Add(AdminUi.Label($"{u.GetProperty("date").GetString()} · {u.GetProperty("className").GetString()} {u.GetProperty("period")}교시 · {Lesson("subject","teacher")} → {Lesson("fileSubject","fileTeacher")}","Ink",12));
            }
            if(lost>10)warn.Children.Add(AdminUi.Label($"외 {lost-10}건","Muted",12));
            var card=AdminUi.Card(warn,14);card.Tag="undone-swaps";card.SetResourceReference(Border.BackgroundProperty,"ChangeTint");card.Margin=new Thickness(0,0,0,12);body.Children.Add(card);
        }
        var list=new StackPanel();var shown=0;
        foreach(var c in value.GetProperty("changes").EnumerateArray())
        {
            if(++shown>40)break;var line=new StackPanel{Margin=new Thickness(0,0,0,10)};string Lesson(string subject,string teacher)=>c.GetProperty(subject).GetString() is{Length:>0} s?s+(c.GetProperty(teacher).GetString() is{Length:>0} t?"("+t+")":""):"수업 없음";
            line.Children.Add(AdminUi.Label($"{c.GetProperty("date").GetString()} · {c.GetProperty("className").GetString()} {c.GetProperty("period")}교시","Ink",13,true));line.Children.Add(AdminUi.Label(Lesson("beforeSubject","beforeTeacher")+" → "+Lesson("subject","teacher"),"Muted",12));list.Children.Add(line);
        }
        if(count>40)list.Children.Add(AdminUi.Label($"외 {count-40}개","Muted",12));if(count>0)body.Children.Add(AdminUi.Card(list,16));
        var actions=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right,Margin=new Thickness(0,16,0,0)};body.Children.Add(actions);
        var cancel=new Button{Content="취소",Margin=new Thickness(0,0,8,0)};cancel.SetResourceReference(StyleProperty,"SubtleButton");cancel.Click+=async(_,_)=>await Run(Load);actions.Children.Add(cancel);
        var publish=new Button{Content=publishingSwaps.Length == 0 ? "게시" : "승인·시간표 게시"};publish.SetResourceReference(StyleProperty,"PrimaryButton");publish.Click+=async(_,_)=>await Run(async()=>{await api.Send<JsonElement>(HttpMethod.Post,"api/timetable/publish",new TimetableCommit(candidate!,requestId!,publishingSwaps));await Load();feedback.Text="게시했습니다.";});actions.Children.Add(publish);
    }
    // One line per published timetable, newest first, with the one thing that can be done to it on the right.
    async Task History()
    {
        var rows=await api.Get<JsonElement[]>("api/timetable/history");SchedulePage("게시 이력");
        if(rows.Length==0){body.Children.Add(AdminUi.EmptyCard("게시한 시간표가 없습니다","시간표를 올려 게시하면 여기에 기록이 남습니다."));return;}
        var list=new StackPanel();
        foreach(var r in rows)
        {
            var line=new DockPanel{Margin=new Thickness(0,list.Children.Count==0?0:12,0,0)};var withdrawn=r.GetProperty("withdrawn").GetBoolean();var swaps=r.TryGetProperty("approvedSwapCount",out var approvals)?approvals.GetInt32():0;
            if(withdrawn){var badge=AdminUi.Badge("취소됨","Warning",false);badge.VerticalAlignment=VerticalAlignment.Center;DockPanel.SetDock(badge,Dock.Right);line.Children.Add(badge);}
            else if(swaps==0)
            {
                var cancel=new Button{Content="게시 취소",VerticalAlignment=VerticalAlignment.Center};cancel.SetResourceReference(StyleProperty,"DangerButton");DockPanel.SetDock(cancel,Dock.Right);line.Children.Add(cancel);
                cancel.Click+=async(_,_)=>await Run(async()=>{if(Notice.Show(this,"일자별 표 취소 시 기초시간표로 돌아갑니다. 취소할까요?","시간표 취소",MessageBoxButton.YesNo)!=MessageBoxResult.Yes)return;await api.Send<JsonElement>(HttpMethod.Post,"api/timetable/"+r.GetProperty("id").GetString()+"/cancel",new TimetableCommit("",Guid.NewGuid().ToString("N")));await History();});
            }
            var text=new StackPanel{VerticalAlignment=VerticalAlignment.Center};var name=AdminUi.Label($"#{r.GetProperty("revision")} · {r.GetProperty("fileName").GetString()}","Ink",13,true);name.TextWrapping=TextWrapping.NoWrap;name.TextTrimming=TextTrimming.CharacterEllipsis;text.Children.Add(name);
            text.Children.Add(AdminUi.Label($"{r.GetProperty("start").GetString()} ~ {r.GetProperty("end").GetString()}"+(swaps>0?$" · 교체 신청 {swaps}건 승인·게시":""),"Muted",12));line.Children.Add(text);list.Children.Add(line);
        }
        body.Children.Add(AdminUi.Card(list,16));
    }
    // Who may publish the timetable, and the homeroom teacher of each class. Each choice is saved as it is made.
    async Task Administration()
    {
        var users=await api.Get<JsonElement[]>("api/admin/timetable-managers");SchedulePage("시간표 담당자 · 담임 연결");
        var people=new StackPanel();people.Children.Add(AdminUi.Heading("시간표 담당자",15));var who=AdminUi.Label("켜 둔 선생님이 시간표를 올리고 수업 교체를 승인합니다. 누르면 바로 저장됩니다.","Muted",12);who.Margin=new Thickness(0,6,0,10);people.Children.Add(who);
        foreach(var user in users)
        {
            var admin=user.GetProperty("isAdmin").GetBoolean();var id=user.GetProperty("id").GetString();
            var check=new CheckBox{Content=TeacherLabel(user)+(admin?" · 관리자는 항상 담당":""),IsChecked=user.GetProperty("enabled").GetBoolean(),IsEnabled=!admin,Margin=new Thickness(0,5,0,5)};people.Children.Add(check);
            check.Click+=async(_,_)=>await Run(async()=>{await api.Send<JsonElement>(HttpMethod.Post,"api/admin/timetable-managers",new{userId=id,enabled=check.IsChecked==true});feedback.Text="저장했습니다.";});
        }
        var managers=AdminUi.Card(people,16);managers.Margin=new Thickness(0,0,0,12);body.Children.Add(managers);
        var teachers=setup.GetProperty("teachers").EnumerateArray().Select(t=>new Choice(t.GetProperty("id").GetString()!,TeacherLabel(t))).ToArray();
        var homes=new StackPanel();homes.Children.Add(AdminUi.Heading("학급 담임",15));var how=AdminUi.Label("담임은 시간표의 자율활동 담당 선생님으로 자동 연결됩니다. 다르면 여기에서 골라 주세요. 고르면 바로 저장됩니다.","Muted",12);how.Margin=new Thickness(0,6,0,10);homes.Children.Add(how);
        var rooms=setup.GetProperty("classes").EnumerateArray().ToArray();if(rooms.Length==0)homes.Children.Add(AdminUi.Label("기초시간표를 올리면 학급이 여기에 나옵니다.","Muted",13));
        foreach(var room in rooms)
        {
            var line=new Grid{Margin=new Thickness(0,4,0,4)};line.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(110)});line.ColumnDefinitions.Add(new ColumnDefinition{MaxWidth=360});
            var name=AdminUi.Label(room.GetProperty("name").GetString()??"","Ink",13);name.VerticalAlignment=VerticalAlignment.Center;line.Children.Add(name);
            var box=new ComboBox{ItemsSource=teachers};Grid.SetColumn(box,1);line.Children.Add(box);System.Windows.Automation.AutomationProperties.SetName(box,room.GetProperty("name").GetString()+" 담임");
            var id=room.GetProperty("id").GetString();var home=setup.GetProperty("homerooms").EnumerateArray().FirstOrDefault(h=>h.GetProperty("classId").GetString()==id);if(home.ValueKind==JsonValueKind.Object)box.SelectedItem=teachers.FirstOrDefault(t=>t.Id==home.GetProperty("teacherId").GetString());
            box.SelectionChanged+=async(_,_)=>{if(box.SelectedItem is Choice teacher)await Run(async()=>{await api.Send<JsonElement>(HttpMethod.Post,"api/admin/timetable-homerooms",new{classId=id,teacherId=teacher.Id});feedback.Text="담임 연결을 저장했습니다.";});};
            homes.Children.Add(line);
        }
        body.Children.Add(AdminUi.Card(homes,16));
    }
}
