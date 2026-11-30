using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace SchoolMessenger.Desktop;

// How the program feels while sending: signs in to a local test server with a busy mailbox and a long chat room open,
// then sends and receives a chat and a message, and writes down how long the typing box stayed locked, how long the
// screen stood still (the longest wait for the window to answer) and which requests each step made.
public partial class MainWindow
{
    async Task VerifySend()
    {
        var output=Environment.GetEnvironmentVariable("SCHOOL_UI_OUTPUT")??throw new InvalidOperationException("SCHOOL_UI_OUTPUT가 필요합니다.");
        var results=new List<object>();
        try
        {
            ServerAddress.Text=Environment.GetEnvironmentVariable("SCHOOL_UI_SERVER")??"";
            if(!Uri.TryCreate(ServerAddress.Text,UriKind.Absolute,out var address)||!address.IsLoopback||address.Scheme!="http")throw new InvalidOperationException("측정은 로컬 HTTP 가상 서버만 사용합니다.");
            UsernameBox.Text=Environment.GetEnvironmentVariable("SCHOOL_UI_USER")??"";PasswordBox.Password=Environment.GetEnvironmentVariable("SCHOOL_UI_PASSWORD")??"";RememberLogin.IsChecked=false;
            var signInClock=Stopwatch.StartNew();
            try{await SignIn();}
            finally{results.Add(new{step="로그인",lockedMs=(int)signInClock.ElapsedMilliseconds,requests=Api.Requests.Values.Sum(),byRoute=Api.Requests.OrderByDescending(p=>p.Value).Take(12).ToDictionary(p=>p.Key,p=>p.Value)});}
            await Task.Delay(TimeSpan.FromSeconds(61));
            var room=Environment.GetEnvironmentVariable("SCHOOL_UI_ROOM")??throw new InvalidOperationException("SCHOOL_UI_ROOM이 필요합니다.");
            var other=people.First(p=>p.Id!=Api!.Session!.User!.Id);
            // A teacher's usual screen: the inbox, the chat list and the room being talked in.
            OpenMailbox("received");OpenChatList();OpenChatRoom(room);
            await Task.Delay(TimeSpan.FromSeconds(8));
            var chat=SessionWindows.OfType<ChatWindow>().First(w=>w.Single&&w.RoomId==room);

            // The window's answer time, sampled from another thread every 15 ms.
            var waits=new List<(long At,double Ms)>();var clock=Stopwatch.StartNew();var probing=true;
            var probe=new Thread(()=>{while(Volatile.Read(ref probing)){var asked=clock.Elapsed.TotalMilliseconds;try{Dispatcher.Invoke(()=>{},DispatcherPriority.Input);}catch{break;}lock(waits)waits.Add(((long)asked,clock.Elapsed.TotalMilliseconds-asked));Thread.Sleep(15);}}){IsBackground=true};
            probe.Start();
            async Task Step(string name,Func<Task<double>> act,int settleSeconds=5)
            {
                var before=Api.Requests.ToDictionary(p=>p.Key,p=>p.Value);var from=clock.ElapsedMilliseconds;
                var locked=await act();
                await Task.Delay(TimeSpan.FromSeconds(settleSeconds));
                var to=clock.ElapsedMilliseconds;
                (long At,double Ms)[] seen;lock(waits)seen=waits.Where(w=>w.At>=from&&w.At<=to).ToArray();
                var used=Api.Requests.Select(p=>(p.Key,Count:p.Value-before.GetValueOrDefault(p.Key))).Where(p=>p.Count>0).OrderByDescending(p=>p.Count).ToDictionary(p=>p.Key,p=>p.Count);
                results.Add(new{step=name,lockedMs=(int)locked,longestStillMs=(int)(seen.Length>0?seen.Max(w=>w.Ms):0),stillOver100ms=seen.Count(w=>w.Ms>100),stillTotalMs=(int)seen.Where(w=>w.Ms>50).Sum(w=>w.Ms),requests=used.Values.Sum(),byRoute=used});
            }
            async Task<double> Incoming(string kind)
            {
                var flag=output+"."+kind;File.WriteAllText(flag,"");
                for(var i=0;i<100&&File.Exists(flag);i++)await Task.Delay(100);
                return 0;
            }
            await Task.Delay(TimeSpan.FromSeconds(3));
            await Step("가만히 있을 때",()=>Task.FromResult(0d));
            for(var n=1;n<=3;n++)
                await Step("채팅 보내기 "+n,async()=>{chat.BodyBox.Text="측정용 채팅 "+n;var sw=Stopwatch.StartNew();await chat.SendMessage();return sw.Elapsed.TotalMilliseconds;});
            await Step("채팅 받기",()=>Incoming("chat"));
            await Step("빠른 채팅 10개 받기",()=>Incoming("burst"));
            await Step("채팅 연달아 3개 보내기",async()=>{var sw=Stopwatch.StartNew();for(var n=1;n<=3;n++){chat.BodyBox.Text="연달아 "+n;await chat.SendMessage();}return sw.Elapsed.TotalMilliseconds;});
            for(var n=1;n<=2;n++)
                await Step("메시지 보내기 "+n,async()=>
                {
                    var compose=new ComposeWindow(this,people,other.Id,"측정용 메시지 "+n);compose.Show();await Task.Delay(1500);compose.BodyBox.Text="측정용 본문입니다.";
                    var sw=Stopwatch.StartNew();compose.SendButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    for(var i=0;i<200&&compose.IsVisible;i++)await Task.Delay(20);
                    if(compose.IsVisible)throw new InvalidOperationException("메시지 쓰기 창이 닫히지 않음: "+compose.Feedback.Text);
                    return sw.Elapsed.TotalMilliseconds;
                });
            await Step("메시지 받기",()=>Incoming("message"));
            Volatile.Write(ref probing,false);
            File.WriteAllText(output,JsonSerializer.Serialize(results,new JsonSerializerOptions{WriteIndented=true,Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping}));
        }
        catch(Exception error){File.WriteAllText(output,JsonSerializer.Serialize(new{error=error.ToString(),results}));}
        finally{exiting=true;Close();Application.Current.Shutdown();}
    }
}
