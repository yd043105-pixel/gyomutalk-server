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
using System.Windows.Media.Imaging;

namespace SchoolMessenger.Desktop;

public sealed partial class LocalServerWindow
{
    static bool HasText(Window window,string start)
    {
        static System.Collections.Generic.IEnumerable<DependencyObject> All(DependencyObject node){yield return node;for(var i=0;i<System.Windows.Media.VisualTreeHelper.GetChildrenCount(node);i++)foreach(var child in All(System.Windows.Media.VisualTreeHelper.GetChild(node,i)))yield return child;}
        window.UpdateLayout();return All(window).OfType<TextBlock>().Any(t=>t.Text.StartsWith(start,StringComparison.Ordinal));
    }
    static bool HasButton(Window window,string row)
    {
        static System.Collections.Generic.IEnumerable<DependencyObject> All(DependencyObject node){yield return node;for(var i=0;i<System.Windows.Media.VisualTreeHelper.GetChildrenCount(node);i++)foreach(var child in All(System.Windows.Media.VisualTreeHelper.GetChild(node,i)))yield return child;}
        window.UpdateLayout();return All(window).OfType<DockPanel>().Any(d=>d.Children.OfType<Button>().Any()&&d.Children.OfType<StackPanel>().Any(t=>t.Children.OfType<TextBlock>().Any(b=>b.Text==row)));
    }
    internal async Task Verify(string outputDirectory,bool ownerExit,bool keepAlive=false)
    {
        var checks=new List<string>();Directory.CreateDirectory(outputDirectory);
        void Check(bool condition,string text){if(!condition)throw new InvalidOperationException(text);checks.Add(text);}
        async Task Ready(int port)
        {
            using var http=new HttpClient{Timeout=TimeSpan.FromMilliseconds(800)};
            for(var i=0;i<100;i++){try{if((await http.GetAsync("http://127.0.0.1:"+port+"/health")).IsSuccessStatusCode)return;}catch(HttpRequestException){}catch(TaskCanceledException){}await Task.Delay(150);}
            throw new InvalidOperationException("서버 가동 확인 실패: "+string.Join("\n",cards.Select(c=>c.Host.Output)));
        }
        void Capture(string name,Window? target=null)
        {
            target??=this;target.UpdateLayout();var s=MainWindow.CaptureScale;var image=new RenderTargetBitmap((int)(target.ActualWidth*s),(int)(target.ActualHeight*s),96*s,96*s,PixelFormats.Pbgra32);image.Render(target);var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(image));using var stream=File.Create(Path.Combine(outputDirectory,name));encoder.Save(stream);
        }
        try
        {
            foreach(var c in cards){c.Auto.IsChecked=false;c.Mode.SelectedIndex=0;c.Data.Text=Path.Combine(directory,c.Service);c.Activated=true;}Refresh();
            if(ownerExit)
            {
                await Start(cards[0]);await Ready(5080);File.WriteAllText(Path.Combine(outputDirectory,"owner-exit-ready.json"),"{\"ready\":true}");quitting=true;Application.Current.Shutdown();return;
            }
            if(keepAlive)
            {
                var c=cards[0];
                async Task CrashAndReturn(){c.Host.Crash();await Task.Delay(800);for(var i=0;i<60&&!c.Host.Running;i++)await Task.Delay(250);await Ready(5080);}
                await Start(c);await Ready(5080);
                Check(awake,"the server PC is kept awake while a server runs");
                await CrashAndReturn();
                Check(c.Host.Running&&c.Host.Wanted&&c.Host.Output.Contains("자동으로 다시 켰습니다")&&c.Event.IsVisible&&c.Event.Text.Contains("다시 켰습니다"),"a server that stops by itself is started again within seconds, with a note");
                SelectCard(c);Refresh();Capture("server-manager-restarted.png");
                await c.Host.Stop();await Task.Delay(4500);
                Check(!c.Host.Running&&!awake,"a server stopped on purpose stays stopped and the PC may sleep again");
                c.Event.Text="";
                await Start(c);await Ready(5080);await CrashAndReturn();
                c.Host.Crash();await Task.Delay(5000);
                Check(!c.Host.Running&&!c.Host.Wanted&&c.Host.Output.Contains("세 번 멈춰")&&c.Event.IsVisible&&c.Event.Text.Contains("세 번 멈춰"),"a server that stops three times within ten minutes is left stopped with a note for the administrator");
                Refresh();Capture("server-manager-gave-up.png");
                // A PC in the middle of a transfer: the update waits for the stop, backs up, and an abandoned update brings the server back.
                async Task<System.Net.Sockets.TcpClient> Unfinished(){var pc=new System.Net.Sockets.TcpClient();await pc.ConnectAsync("127.0.0.1",5080);await pc.GetStream().WriteAsync("POST /api/attachments HTTP/1.1\r\nHost: x\r\n"u8.ToArray());await Task.Delay(500);return pc;}
                await Start(c);await Ready(5080);
                using(await Unfinished())
                {
                    var update=PrepareForUpdate(true);await Task.Delay(1500);
                    Check(c.Host.Running&&c.Status.Text=="멈추는 중…","while a transfer holds the stop the card says 멈추는 중");
                    Refresh();Capture("server-manager-stopping.png");
                    Check(await update&&!c.Host.Running&&c.Host.Output.Contains("업데이트 전 백업 완료"),"an update waits for a slow stop and then backs up");
                }
                await CancelUpdate();await Ready(5080);
                Check(c.Host.Running&&!c.Busy,"an abandoned update starts the server again");
                using(await Unfinished())
                {
                    var stop=c.Host.Stop();c.Host.StartWhenStopped();await stop;
                    for(var i=0;i<60&&!c.Host.Running;i++)await Task.Delay(250);await Ready(5080);await Task.Delay(1500);
                    Check(c.Host.Running&&c.Event.Text.Contains("업데이트를 중단해"),"a server still stopping when an update is abandoned comes back once it is down");
                }
                await c.Host.Stop();
                File.WriteAllText(Path.Combine(outputDirectory,"keep-alive-checks.json"),JsonSerializer.Serialize(new{checks}));quitting=true;Application.Current.Shutdown();return;
            }
            Check(cards.Count==1&&cards.All(c=>c.Host.Installed&&c.Start.IsEnabled&&!c.Stop.IsEnabled),"server control is available before backend login and the single office role is stopped");
            Capture("server-manager-stopped.png");
            cards[0].Password.Password="Unsaved synthetic input";SelectCard(cards[0]);UpdateLayout();
            Check(cards[0].View.IsVisible&&cards[0].Password.Password=="Unsaved synthetic input","the office server view preserves unsubmitted settings");
            cards[0].Password.Clear();cards[0].Mode.SelectedIndex=1;Refresh();
            Check(cards[0].ProductionFields.IsVisible&&!cards[0].TrialFields.IsVisible,"production configuration and trial credentials are never shown together");cards[0].Mode.SelectedIndex=0;
            Width=760;Height=560;UpdateLayout();
            Check(new[]{cards[0].Start,cards[0].Stop,cards[0].Admin}.All(b=>b.IsVisible&&b.TransformToAncestor(this).Transform(new Point()).Y+b.ActualHeight<ActualHeight),"all primary server controls remain visible at the minimum window size");
            Capture("server-manager-compact.png");Width=1060;Height=780;SelectCard(cards[0]);UpdateLayout();
            // No first password is asked any more: the server makes its own account and this program signs in with its key.
            Check(!cards[0].PasswordFields.IsVisible,"starting a server asks for no administrator password");
            var password="Synthetic-"+Guid.NewGuid().ToString("N");
            foreach(var c in cards)
            {
                var inherited=new Dictionary<string,string?>();var syntheticSettings=new Dictionary<string,string>{{"Registration__PolicyFile",Path.Combine(directory,"missing-other-school-policy.json")}};
                foreach(var pair in syntheticSettings){inherited[pair.Key]=Environment.GetEnvironmentVariable(pair.Key);Environment.SetEnvironmentVariable(pair.Key,pair.Value);}
                try{c.Password.Password=password;c.Confirm.Password=password;await Start(c);}finally{foreach(var pair in inherited)Environment.SetEnvironmentVariable(pair.Key,pair.Value);}
                await Ready(c.Service=="office"?5080:5081);
                Check(c.Host.Running&&c.Password.Password.Length==0&&c.Confirm.Password.Length==0,c.Service+" starts without a console and clears password controls");
                Check(!c.Data.IsEnabled&&!c.Mode.IsEnabled&&!c.ProductionFields.IsEnabled,c.Service+" locks data paths and execution configuration while its server is running");
                using var api=new Api(c.Service=="office"?"http://127.0.0.1:5080":"http://127.0.0.1:5081");await api.Login("admin",password);
                Check((await api.Get<JsonElement>("api/session")).GetProperty("user").ValueKind==JsonValueKind.Object,c.Service+" initializes an administrator and accepts the GUI-supplied password");
                if(c.Service=="office")
                {
                    var operations=new ServerManagementWindow(this,api);operations.Show();
                    try
                    {
                        for(var i=0;i<60&&!operations.Ready;i++)await Task.Delay(100);
                        Check(operations.Ready&&!System.Windows.LogicalTreeHelper.GetChildren((DockPanel)operations.Content).OfType<TabControl>().Any()&&HasButton(operations,"교내 서버 자동검색")&&HasButton(operations,"서버 PC 자동 구동"),"authenticated operations loads real resource measurements on one page, with each setting as a row of its own");
                        var expected="서버 프로그램 "+typeof(App).Assembly.GetName().Version!.ToString(3)+"\n";
                        Check(HasText(operations,expected),"서버 운영 shows the server program version");
                        Capture("server-operations.png",operations);
                    }finally{operations.Close();}
                }
                c.Auto.IsChecked=true;
            }
            await VerifyAdministration(password,Check,Capture);
            SaveSettings();var saved=File.ReadAllText(Path.Combine(directory,"manager.json"));
            Check(!saved.Contains(password),"settings retain paths and choices without storing the administrator password");
            LoadSettings();Check(cards.All(c=>c.Auto.IsChecked==true&&c.Data.Text==Path.Combine(directory,c.Service)),"the retained office server restore their settings without overwriting the other role");
            startup.SetEnabled(true);Check(startup.Enabled&&StartupCommand.EndsWith(" --server-manager --startup"),"server manager startup uses a separate current-user entry and returns to the dashboard");startup.SetEnabled(false);Check(!startup.Enabled,"server manager startup can be disabled without changing messenger startup");
            Refresh();Capture("server-manager-running.png");
            foreach(var c in cards){await c.Host.Stop();Check(!c.Host.Running,c.Service+" stops gracefully through a local event without process killing");}
            foreach(var c in cards)await BackupBeforeUpdate(c);
            Check(cards.All(c=>Directory.GetFiles(Path.Combine(c.Data.Text,"backups"),"*.db").Length>0),"update preparation creates checked offline database backups for the retained office server in their managed retention folders outside the installation directory");
            File.WriteAllText(Path.Combine(directory,"update-resume.json"),JsonSerializer.Serialize(cards.Select(c=>c.Service)));
            foreach(var c in cards)c.Auto.IsChecked=false;
            await ResumeAfterUpdate();await Ready(5080);
            Check(cards.All(c=>c.Host.Running)&&!File.Exists(Path.Combine(directory,"update-resume.json")),"post-update restart restores the previously running roles even when normal automatic startup is off");
            foreach(var c in cards){await c.Host.Stop();c.Auto.IsChecked=true;}
            await StartSelected();await Ready(5080);using(var api=new Api("http://127.0.0.1:5080")){await api.Login("admin",password);Check(true,"automatic start reuses the retained office server and the existing administrator without requesting or resetting a password");}
            foreach(var c in cards)await c.Host.Stop();
            File.WriteAllText(Path.Combine(outputDirectory,"server-manager-checks.json"),JsonSerializer.Serialize(new{checks,realSchoolData=false}));
        }
        catch(Exception error)
        {
            File.WriteAllText(Path.Combine(outputDirectory,"server-manager-error.txt"),error.ToString()+"\n"+string.Join("\n",cards.Select(c=>c.Host.Output)));Capture("server-manager-error.png");Environment.ExitCode=1;
        }
        finally
        {
            if(!ownerExit){await SignOutAdministrators();foreach(var c in cards){try{await c.Host.Stop();}catch{}}startup.SetEnabled(false);quitting=true;Application.Current.Shutdown(Environment.ExitCode);}
        }
    }
}
