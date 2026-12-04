using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SchoolMessenger.Desktop;

internal sealed class LocalServerProcess(string root,string service)
{
    Process? child;
    EventWaitHandle? signal;
    bool production;
    readonly Queue<string> output=new();
    public string Executable=>Path.Combine(root,"server","SchoolMessenger.Server.exe");
    public bool Installed=>service=="office"&&File.Exists(Executable);
    public bool Running=>child is not null&&!child.HasExited;
    // Started here and not stopped on purpose since: a server that is wanted but no longer running stopped by itself.
    public bool Wanted{get;private set;}
    public void GiveUp()=>Wanted=false;
    // Between the stop signal and the end of the server, for the status shown.
    public bool Stopping{get;private set;}
    // Still stopping when the wait ended: the caller wants it back, so it is started again once it is down.
    public bool StoppedLate{get;private set;}
    public void StartWhenStopped(){if(Running)Wanted=StoppedLate=true;}
    // The server itself drops unfinished transfers after ten seconds (Program.cs); the rest is time for a slow PC.
    const int StopSeconds=120;
    // Verification only: ends the server the way a crash would, without the stop signal.
    internal void Crash(){if(Running)child!.Kill(true);}
    public string Output{get{lock(output)return string.Join("\n",output);}}
    public void WriteOutput(string? text){if(string.IsNullOrWhiteSpace(text))return;lock(output){output.Enqueue(text.Length>600?text[..600]:text);while(output.Count>25)output.Dequeue();}}
    static string PowerShell=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),"System32","WindowsPowerShell","v1.0","powershell.exe");
    ProcessStartInfo Prepare(string file)
    {
        if(Running)throw new InvalidOperationException("이미 이 프로그램에서 가동 중입니다.");
        if(!Installed)throw new InvalidOperationException("선택한 서버 역할이 설치되지 않았습니다.");
        StoppedLate=false;child?.Dispose();child=null;signal?.Dispose();signal=null;lock(output)output.Clear();
        var start=new ProcessStartInfo(file){UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=Path.GetDirectoryName(Executable)!,RedirectStandardOutput=true,RedirectStandardError=true};
        foreach(var key in start.Environment.Keys.Where(k=>new[]{"School__","Portal__","Announcements__","FeedbackMail__","Feedback__","Operations__","Registration__"}.Any(prefix=>k.StartsWith(prefix,StringComparison.OrdinalIgnoreCase))).ToArray())start.Environment.Remove(key);
        return start;
    }
    string CheckData(string data,string password)
    {
        data=Path.GetFullPath(data);
        if(data.Equals(root,StringComparison.OrdinalIgnoreCase)||data.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("데이터는 프로그램 설치 폴더 밖에 저장하세요.");
        // No password is set up any more: the server makes its own account and this program signs in with the server's key.
        if(password.Length>0&&(password.Length is <8 or >128||string.IsNullOrWhiteSpace(password)))throw new InvalidOperationException("관리자 비밀번호는 8~128자로 입력하세요.");
        return data;
    }
    // Office server with an administrator-generated certificate; see SimpleOperation.
    public void StartSimple(SimpleSetup setup,string password,string thumbprint,string review)
    {
        if(service!="office")throw new InvalidOperationException("간편 설정은 교내 업무 서버에서 사용합니다.");
        var start=Prepare(Executable);var data=CheckData(setup.Data,password);
        start.Environment["ASPNETCORE_ENVIRONMENT"]="Production";
        start.Environment["Operations__AlertMailEnabled"]="false";
        start.Environment["ASPNETCORE_FORWARDEDHEADERS_ENABLED"]="false";start.Environment["DOTNET_FORWARDEDHEADERS_ENABLED"]="false";
        start.Environment["Operations__SecurityReviewFile"]=review;start.Environment["Operations__SchoolId"]=setup.SchoolId;
        start.Environment["School__Name"]=setup.School;start.Environment["School__Address"]=setup.SchoolAddress;
        // Sign-ups use the documents the school confirmed in the administrator program; without them none are taken.
        start.Environment["School__AllowedNetworks"]=SimpleOperation.AllowedNetworks();
        start.Environment["School__DataDirectory"]=data;start.Environment["School__BackupDirectory"]=Path.GetFullPath(setup.Backup);start.Environment["School__AttachmentBackup"]="true";
        start.Environment["School__CertificateThumbprint"]=thumbprint;start.Environment["School__CertificateStore"]="CurrentUser";
        start.Environment["School__AdminUsername"]=setup.AdminUsername;
        if(!File.Exists(Path.Combine(data,".initialized")))start.Environment["School__AdminPassword"]=password;
        // An existing server keeps its administrator password unless a new one is given for this start.
        else if(password.Length>0)
        {
            if(password.Length is <8 or >128||string.IsNullOrWhiteSpace(password))throw new InvalidOperationException("새 관리자 비밀번호는 8~128자로 입력하세요.");
            start.Environment["School__ResetAdminPassword"]=password;
        }
        start.ArgumentList.Add("--urls");start.ArgumentList.Add(SimpleOperation.Listener(service));
        start.Environment["School__ExternalHost"]="";start.Environment["School__ExternalPort"]="0";
        Launch(start,true);
    }
    public void Start(bool trial,string data,string config,string password)
    {
        var start=Prepare(trial?Executable:PowerShell);
        if(trial)
        {
            data=CheckData(data,password);
            const string prefix="School";
            start.Environment["ASPNETCORE_ENVIRONMENT"]="Development";
            start.Environment["Operations__AlertMailEnabled"]="false";start.Environment["Portal__TunnelOnly"]="false";
            start.Environment["Registration__PolicyFile"]="";start.Environment["Operations__SecurityReviewFile"]="";start.Environment["Operations__SchoolId"]="";
            start.Environment["ASPNETCORE_FORWARDEDHEADERS_ENABLED"]="false";start.Environment["DOTNET_FORWARDEDHEADERS_ENABLED"]="false";start.Environment["backend-restore"]="";
            start.Environment[prefix+"__DataDirectory"]=data;
            if(!File.Exists(Path.Combine(data,".initialized")))start.Environment[prefix+"__AdminPassword"]=password;
            start.ArgumentList.Add("--urls");start.ArgumentList.Add("http://127.0.0.1:5080");
        }
        else
        {
            start.Environment["ASPNETCORE_ENVIRONMENT"]="Production";
            using var parsed=JsonDocument.Parse(File.ReadAllText(config));var value=parsed.RootElement;
            if(value.GetProperty("service").GetString()!=service||!Path.GetFullPath(value.GetProperty("executable").GetString()!).Equals(Executable,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("선택한 역할과 설치 경로에 맞는 운영 설정 파일을 선택하세요.");
            EnsureNoScheduledOwner(service);
            var script=Path.Combine(root,"scripts","Server-Operations.ps1");
            foreach(var argument in new[]{"-NoProfile","-NonInteractive","-File",script,"-Mode","Start","-ConfigurationPath",Path.GetFullPath(config)})start.ArgumentList.Add(argument);
        }
        Launch(start,!trial);
    }
    void Launch(ProcessStartInfo start,bool productionMode)
    {
        var name=@"Local\YeoyangMessenger.Stop."+Guid.NewGuid().ToString("N");signal=new EventWaitHandle(false,EventResetMode.ManualReset,name);
        using(var parent=Process.GetCurrentProcess()){start.Environment["YY_MANAGED_PARENT_PID"]=parent.Id.ToString();start.Environment["YY_MANAGED_PARENT_START"]=parent.StartTime.ToUniversalTime().Ticks.ToString();}
        start.Environment["YY_MANAGED_STOP_EVENT"]=name;
        var process=new Process{StartInfo=start};process.OutputDataReceived+=(_,e)=>WriteOutput(e.Data);process.ErrorDataReceived+=(_,e)=>WriteOutput(e.Data);
        try{if(!process.Start())throw new InvalidOperationException("서버 프로세스를 시작하지 못했습니다.");child=process;production=productionMode;Wanted=true;process.BeginOutputReadLine();process.BeginErrorReadLine();}
        catch{child=null;process.Dispose();signal.Dispose();signal=null;throw;}
        finally{start.Environment.Remove("School__AdminPassword");start.Environment.Remove("Portal__AdminPassword");start.Environment.Remove("Portal__BridgeKey");start.Environment.Remove("Announcements__BridgeKey");}
    }
    static void EnsureNoScheduledOwner(string service)
    {
        // Mixing a GUI-owned process with an active monitor could restart a stopped server.
        dynamic scheduler=Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service")!)!;scheduler.Connect();
        dynamic tasks=scheduler.GetFolder(@"\").GetTasks(1);
        foreach(dynamic task in tasks)
            if((((string)task.Name).Equals("YeoyangMessenger-"+service+"-Start",StringComparison.OrdinalIgnoreCase)||((string)task.Name).Equals("YeoyangMessenger-"+service+"-Monitor",StringComparison.OrdinalIgnoreCase))&&(bool)task.Enabled)
                throw new InvalidOperationException("기존 자동 구동·감시 작업이 켜져 있습니다. 운영 담당자가 기존 작업을 전환한 뒤 이 프로그램에서 가동하세요.");
    }
    public async Task Stop()
    {
        Wanted=false;
        if(!Running)return;if(production)EnsureNoScheduledOwner(service);signal!.Set();
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(StopSeconds));Stopping=true;
        try{await child!.WaitForExitAsync(timeout.Token);child.WaitForExit();}
        catch(OperationCanceledException){throw new InvalidOperationException("서버가 2분이 지나도 멈추지 않았습니다. 강제로 끄지 않았으니, ‘중지됨’으로 바뀔 때까지 기다린 뒤 다시 시도하세요.");}
        finally{Stopping=false;}
    }
}
