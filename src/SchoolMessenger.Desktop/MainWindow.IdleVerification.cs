using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;

namespace SchoolMessenger.Desktop;

// How much the program does while a teacher leaves it open: signs in to a local test server, sits for a while as a
// teacher's PC would, and writes down the processor time, memory, requests and 조직도 rebuilds it used.
public partial class MainWindow
{
    int treeBuilds;
    async Task VerifyIdle()
    {
        var output=Environment.GetEnvironmentVariable("SCHOOL_UI_OUTPUT")??throw new InvalidOperationException("SCHOOL_UI_OUTPUT가 필요합니다.");
        try
        {
            ServerAddress.Text=Environment.GetEnvironmentVariable("SCHOOL_UI_SERVER")??"";
            if(!Uri.TryCreate(ServerAddress.Text,UriKind.Absolute,out var address)||!address.IsLoopback||address.Scheme!="http")throw new InvalidOperationException("측정은 로컬 HTTP 가상 서버만 사용합니다.");
            UsernameBox.Text=Environment.GetEnvironmentVariable("SCHOOL_UI_USER")??"";PasswordBox.Password=Environment.GetEnvironmentVariable("SCHOOL_UI_PASSWORD")??"";RememberLogin.IsChecked=false;
            await SignIn();
            if(Environment.GetEnvironmentVariable("SCHOOL_UI_HIDDEN")=="1")Hide();
            // Let the sign-in work settle, then count only the time the program sits.
            await Task.Delay(TimeSpan.FromSeconds(5));
            var process=Process.GetCurrentProcess();process.Refresh();
            var cpu=process.TotalProcessorTime;var builds=treeBuilds;var gc=GC.CollectionCount(0);var requests=Api.Requests.ToDictionary(p=>p.Key,p=>p.Value);
            var seconds=int.TryParse(Environment.GetEnvironmentVariable("SCHOOL_UI_IDLE_SECONDS"),out var s)?s:120;
            File.WriteAllText(output+".ready","");
            await Task.Delay(TimeSpan.FromSeconds(seconds));
            process.Refresh();
            var used=Api.Requests.Select(p=>(p.Key,Count:p.Value-requests.GetValueOrDefault(p.Key))).Where(p=>p.Count>0).OrderByDescending(p=>p.Count).ToDictionary(p=>p.Key,p=>p.Count);
            File.WriteAllText(output,JsonSerializer.Serialize(new
            {
                seconds,
                cpuMilliseconds=(int)(process.TotalProcessorTime-cpu).TotalMilliseconds,
                workingSetMegabytes=process.WorkingSet64/1048576,
                privateMegabytes=process.PrivateMemorySize64/1048576,
                treeBuilds=treeBuilds-builds,
                collections=GC.CollectionCount(0)-gc,
                requests=used.Values.Sum(),
                byRoute=used
            },new JsonSerializerOptions{WriteIndented=true}));
        }
        catch(Exception error){File.WriteAllText(output,JsonSerializer.Serialize(new{error=error.ToString()}));}
        finally{exiting=true;Close();Application.Current.Shutdown();}
    }
}
