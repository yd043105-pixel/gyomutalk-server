using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using SchoolMessenger.Contracts;

namespace SchoolMessenger.Desktop;

public sealed partial class OfficeWindow
{
    // A booking is by lesson (1~7교시, the grade decides the times) or, after the last lesson, by the clock (야간).
    // period: a lesson to start on, 0 for the evening, null when nothing was picked.
    Task BookingEditor(JsonElement? existing,string? roomId=null,int? period=null,DateTime? day=null)
    {
        Page();
        var back=new Button{Content="‹  예약 현황으로",HorizontalAlignment=HorizontalAlignment.Left,Margin=new Thickness(-8,0,0,4)};back.SetResourceReference(StyleProperty,"SubtleButton");back.Click+=async(_,_)=>await Run(()=>Load(true));body.Children.Add(back);
        body.Children.Add(Text(existing is null?"특별실 예약":"특별실 예약 변경",22));
        var summary=AdminUi.Label("","Blue",13,true);var summaryBox=new Border{Child=summary,CornerRadius=new CornerRadius(10),Padding=new Thickness(14,10,14,10),Margin=new Thickness(0,8,0,4)};summaryBox.SetResourceReference(Border.BackgroundProperty,"Pale");body.Children.Add(summaryBox);
        var title=Field("예약 제목",existing?.GetProperty("title").GetString()??"");title.MaxLength=200;
        var start=existing is{} value?DateTimeOffset.FromUnixTimeMilliseconds(value.GetProperty("start").GetInt64()).ToOffset(SchoolDay.KoreaOffset):DateTimeOffset.UtcNow.ToOffset(SchoolDay.KoreaOffset).AddDays(1);
        var end=existing is{} last?DateTimeOffset.FromUnixTimeMilliseconds(last.GetProperty("end").GetInt64()).ToOffset(SchoolDay.KoreaOffset):start;
        var rooms=setup.GetProperty("rooms").EnumerateArray().Where(r=>r.GetProperty("active").GetBoolean()).Select(r=>new Choice(r.GetProperty("id").GetString()!,r.GetProperty("name").GetString()!)).ToArray();
        var room=new ComboBox{ItemsSource=rooms,SelectedIndex=rooms.Length>0?0:-1};if(roomId is not null)room.SelectedItem=rooms.FirstOrDefault(r=>r.Id==roomId);if(existing is{} previous)room.SelectedItem=rooms.FirstOrDefault(r=>r.Id==previous.GetProperty("roomId").GetString());
        var date=new DatePicker{SelectedDate=day??start.Date};
        Pair(()=>Put("특별실",room),()=>Put("날짜",date));
        // 교시로 / 야간: two choices side by side, the chosen one filled.
        var night=existing is{} wasNight?SchoolDay.IsNight(wasNight.GetProperty("start").GetInt64()):period==0;
        body.Children.Add(Text("시간"));
        var modes=new StackPanel{Orientation=Orientation.Horizontal};var byLesson=new Button{Content="교시로",Margin=new Thickness(0,0,8,0),MinWidth=110};var byClock=new Button{Content="야간 · 시각 직접",MinWidth=130};
        System.Windows.Automation.AutomationProperties.SetName(byLesson,"교시로 예약");System.Windows.Automation.AutomationProperties.SetName(byClock,"야간 시각으로 예약");modes.Children.Add(byLesson);modes.Children.Add(byClock);body.Children.Add(modes);
        var lessonPanel=new StackPanel();var clockPanel=new StackPanel();body.Children.Add(lessonPanel);body.Children.Add(clockPanel);
        column=lessonPanel;
        // Several grades can share one booking (1·2학년 합동). The lessons then run from the earliest grade's start to the latest grade's end.
        var saved=existing is{} old?BookedGrades(old):[1];
        var gradeChecks=Enumerable.Range(1,3).Select(n=>new CheckBox{Content=n+"학년",IsChecked=saved.Contains(n),Margin=new Thickness(0,4,20,4)}).ToArray();
        var gradeRow=new WrapPanel();foreach(var check in gradeChecks){System.Windows.Automation.AutomationProperties.SetName(check,check.Content+" 예약");gradeRow.Children.Add(check);}
        Put("학년 · 여러 학년을 함께 고를 수 있습니다 (3학년은 점심시간과 4교시가 다릅니다)",gradeRow);
        int[] Grades()=>gradeChecks.Select((check,i)=>(check,i)).Where(x=>x.check.IsChecked==true).Select(x=>x.i+1).ToArray();
        column=null;
        var first=new ComboBox{DisplayMemberPath="Name"};var lastPeriod=new ComboBox{DisplayMemberPath="Name"};
        var lessonPair=new Grid();lessonPair.ColumnDefinitions.Add(new ColumnDefinition());lessonPair.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(12)});lessonPair.ColumnDefinitions.Add(new ColumnDefinition());lessonPanel.Children.Add(lessonPair);
        var a=new StackPanel();var b=new StackPanel();Grid.SetColumn(b,2);lessonPair.Children.Add(a);lessonPair.Children.Add(b);column=a;Put("시작 교시",first);column=b;Put("마지막 교시",lastPeriod);column=null;
        var times=SchoolDay.NightTimes();var from=new ComboBox{ItemsSource=times[..^1]};var until=new ComboBox{ItemsSource=times[1..]};
        var clockPair=new Grid();clockPair.ColumnDefinitions.Add(new ColumnDefinition());clockPair.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(12)});clockPair.ColumnDefinitions.Add(new ColumnDefinition());clockPanel.Children.Add(clockPair);
        var c=new StackPanel();var d=new StackPanel();Grid.SetColumn(d,2);clockPair.Children.Add(c);clockPair.Children.Add(d);column=c;Put("시작 시각",from);column=d;Put("끝 시각",until);column=null;
        from.SelectedItem=night&&existing is not null?start.ToString("HH:mm"):"18:00";until.SelectedItem=night&&existing is not null?end.ToString("HH:mm"):"20:00";
        var rule=AdminUi.Label("","Faint",12);rule.TextWrapping=TextWrapping.Wrap;rule.Margin=new Thickness(0,10,0,0);body.Children.Add(rule);
        void Choices()
        {
            var periods=SchoolDay.Lessons(Grades() is{Length:>0} chosen?chosen:[1],7);var oldFirst=(first.SelectedItem as SchoolPeriod)?.Number;var oldLast=(lastPeriod.SelectedItem as SchoolPeriod)?.Number;
            first.ItemsSource=lastPeriod.ItemsSource=periods;
            first.SelectedItem=periods.FirstOrDefault(p=>p.Number==oldFirst)??periods.FirstOrDefault(p=>p.Start==start.ToString("HH:mm"))??periods[0];
            lastPeriod.SelectedItem=periods.FirstOrDefault(p=>p.Number==oldLast)??periods.FirstOrDefault(p=>p.End==end.ToString("HH:mm"))??first.SelectedItem;
        }
        foreach(var check in gradeChecks){check.Checked+=(_,_)=>{Choices();Summary();};check.Unchecked+=(_,_)=>{Choices();Summary();};}Choices();
        if(period is{} chosenPeriod and >0&&((SchoolPeriod[])first.ItemsSource).FirstOrDefault(p=>p.Number==chosenPeriod) is{} slot)first.SelectedItem=lastPeriod.SelectedItem=slot;
        void Mode(bool clock)
        {
            night=clock;lessonPanel.Visibility=clock?Visibility.Collapsed:Visibility.Visible;clockPanel.Visibility=clock?Visibility.Visible:Visibility.Collapsed;
            byLesson.SetResourceReference(StyleProperty,clock?"SubtleButton":"PrimaryButton");byClock.SetResourceReference(StyleProperty,clock?"PrimaryButton":"SubtleButton");
            rule.Text=clock?"야간은 7교시가 끝난 "+SchoolDay.NightFrom+"부터 "+SchoolDay.NightUntil+"까지 10분 단위로 정합니다.":"1~7교시 가운데 고릅니다. 여러 교시를 고르면 중간 쉬는 시간도 예약에 들어갑니다.";Summary();
        }
        void Summary()
        {
            var when=date.SelectedDate is{} selected?selected.ToString("M월 d일(ddd)",Korean):"날짜를 고르세요";
            var time=night?$"{from.SelectedItem}–{until.SelectedItem}":first.SelectedItem is SchoolPeriod x&&lastPeriod.SelectedItem is SchoolPeriod y?SchoolDay.PeriodText(Enumerable.Range(x.Number,Math.Max(1,y.Number-x.Number+1))):"";
            summary.Text=string.Join(" · ",new[]{when,night||Grades().Length==0?"":SchoolDay.GradeText(Grades()),time,(room.SelectedItem as Choice)?.Name??""}.Where(s=>s.Length>0));
        }
        byLesson.Click+=(_,_)=>Mode(false);byClock.Click+=(_,_)=>Mode(true);
        foreach(var box in new System.Windows.Controls.Primitives.Selector[]{room,first,lastPeriod,from,until})box.SelectionChanged+=(_,_)=>Summary();date.SelectedDateChanged+=(_,_)=>Summary();
        Mode(night);
        var client=existing?.GetProperty("clientId").GetString()??Guid.NewGuid().ToString("N");
        var actions=new StackPanel{Orientation=Orientation.Horizontal,Margin=new Thickness(0,18,0,8)};body.Children.Add(actions);
        Button Action(string label,Func<Task> run,string style){var button=new Button{Content=label,Margin=new Thickness(0,0,8,0),MinWidth=120};button.SetResourceReference(StyleProperty,style);button.Click+=async(_,_)=>await Run(run);actions.Children.Add(button);return button;}
        Action(existing is null?"예약하기":"변경 저장",async()=>
        {
            if(date.SelectedDate is not{} selected||room.SelectedItem is not Choice chosen)throw new InvalidOperationException("날짜와 특별실을 고르세요.");
            string begin,finish;
            if(night){if(from.SelectedItem is not string f||until.SelectedItem is not string u||string.CompareOrdinal(f,u)>=0)throw new InvalidOperationException("끝 시각을 시작 시각보다 늦게 정하세요.");begin=f;finish=u;}
            else{if(Grades().Length==0)throw new InvalidOperationException("학년을 하나 이상 고르세요.");if(first.SelectedItem is not SchoolPeriod x||lastPeriod.SelectedItem is not SchoolPeriod y||x.Number>y.Number)throw new InvalidOperationException("마지막 교시를 시작 교시와 같거나 뒤로 고르세요.");begin=x.Start;finish=y.End;}
            var packet=new OfficeBookingRequest(client,chosen.Id,title.Text,SchoolDay.Timestamp(selected,begin),SchoolDay.Timestamp(selected,finish),existing?.GetProperty("revision").GetInt32()??0,(Grades() is{Length:>0} picked?picked:[1])[0],Grades() is{Length:>0} all?all:[1]);
            await api.Send<JsonElement>(HttpMethod.Post,"api/office/bookings"+(existing is{} old?"/"+old.GetProperty("id").GetString():""),packet);
            officeDate=selected.Date;bookingDay=true;await Load(true);
        },"PrimaryButton");
        if(existing is{} current)Action("예약 취소",async()=>
        {
            if(Notice.Show(InteractionOwner,"이 특별실 예약을 취소할까요?","예약 취소",MessageBoxButton.YesNo)!=MessageBoxResult.Yes)return;
            await api.Send<JsonElement>(HttpMethod.Post,"api/office/bookings/"+current.GetProperty("id").GetString()+"/cancel",new OfficeRevision(current.GetProperty("revision").GetInt32()));await Load(true);
        },"DangerButton");
        return Task.CompletedTask;
    }
    // The grades a booking is for. One made by an earlier program has only "grade".
    static int[] BookedGrades(JsonElement booking)=>SchoolDay.Grades(booking.TryGetProperty("grades",out var list)&&list.ValueKind==JsonValueKind.Array?list.EnumerateArray().Select(x=>x.GetInt32()).Where(x=>x is>=1 and<=3).ToArray():null,
        booking.TryGetProperty("grade",out var one)&&one.ValueKind==JsonValueKind.Number&&one.GetInt32() is>=1 and<=3?one.GetInt32():1);
}
