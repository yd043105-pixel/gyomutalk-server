using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace SchoolMessenger.Desktop;

// The first password of a new or reset staff account. Every account gets its own, made on this PC and shown once, so
// nobody can sign in as a colleague who has not set a password yet. Each line and the whole note copy with one click,
// for pasting into a message instead of reading it out.
public sealed class InitialPasswordWindow:Window
{
    // No 0/o, 1/l/i: nothing is mistaken when it is read aloud or typed from paper.
    const string Letters="abcdefghjkmnpqrstuvwxyz23456789";
    public static string NewPassword()=>RandomNumberGenerator.GetString(Letters,4)+"-"+RandomNumberGenerator.GetString(Letters,4);
    public string Note{get;}
    public InitialPasswordWindow(string name,string login,string password,string heading)
    {
        Title="교무톡 · 초기 비밀번호";Width=440;SizeToContent=SizeToContent.Height;ResizeMode=ResizeMode.NoResize;WindowStartupLocation=WindowStartupLocation.CenterOwner;
        Note="[교무톡 로그인 안내]\n로그인 이름: "+login+"\n초기 비밀번호: "+password+"\n처음 로그인하면 앞으로 쓸 개인 비밀번호를 정합니다. 30일 안에 로그인해 주세요.";
        var stack=new StackPanel{Margin=new Thickness(24)};AdminUi.Page(this,stack);
        stack.Children.Add(AdminUi.Heading(heading,20));
        var intro=AdminUi.Label(name+" 님께 아래 내용을 전해 주세요. 비밀번호는 이 창을 닫으면 다시 볼 수 없습니다. 잊어버리면 ‘계정 초기화’로 새로 만듭니다.","Muted",13);intro.Margin=new Thickness(0,8,0,16);stack.Children.Add(intro);
        void Line(string label,string value)
        {
            var row=new DockPanel{Margin=new Thickness(0,0,0,10)};
            // A word, not an icon: this window may open where the administrator pictures are not loaded.
            var copy=new Button{Content="복사",MinWidth=64,VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(8,0,0,0)};
            System.Windows.Automation.AutomationProperties.SetName(copy,label+" 복사");DockPanel.SetDock(copy,Dock.Right);row.Children.Add(copy);
            var back=new DispatcherTimer{Interval=System.TimeSpan.FromSeconds(2)};back.Tick+=(_,_)=>{back.Stop();copy.Content="복사";};Closed+=(_,_)=>back.Stop();
            copy.Click+=(_,_)=>{try{Clipboard.SetText(value);copy.Content="복사됨 ✓";back.Stop();back.Start();}catch(System.Runtime.InteropServices.ExternalException){copy.Content="다시 눌러 주세요";}};
            var words=new StackPanel{VerticalAlignment=VerticalAlignment.Center};words.Children.Add(AdminUi.Label(label,"Muted",12));
            var text=AdminUi.Label(value,"Ink",17,true);text.FontFamily=new FontFamily("Consolas, Malgun Gothic");words.Children.Add(text);row.Children.Add(words);
            stack.Children.Add(row);
        }
        Line("로그인 이름",login);Line("초기 비밀번호",password);
        var all=new Button{Content="안내문 모두 복사",Margin=new Thickness(0,8,0,0)};all.SetResourceReference(StyleProperty,"PrimaryButton");
        System.Windows.Automation.AutomationProperties.SetName(all,"안내문 모두 복사");stack.Children.Add(all);
        var done=AdminUi.Label("메시지 창에 붙여 넣어 보내면 됩니다.","Faint",12);done.Margin=new Thickness(0,8,0,0);stack.Children.Add(done);
        var reset=new DispatcherTimer{Interval=System.TimeSpan.FromSeconds(2)};reset.Tick+=(_,_)=>{reset.Stop();all.Content="안내문 모두 복사";};
        all.Click+=(_,_)=>
        {
            try{Clipboard.SetText(Note);all.Content="복사했습니다 ✓";reset.Stop();reset.Start();}
            catch(System.Runtime.InteropServices.ExternalException){done.Text="다른 프로그램이 클립보드를 쓰고 있습니다. 잠시 뒤 다시 눌러 주세요.";}
        };
        Closed+=(_,_)=>reset.Stop();
    }
}
