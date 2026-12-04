using System.Diagnostics;
using System.Windows;

namespace SchoolMessenger.Desktop;
public sealed partial class LocalServerWindow
{
    readonly List<ServerCard> updateRestart=new();
    internal bool UpdateBusy=>cards.Any(c=>c.Busy)||OwnedWindows.Cast<Window>().Any(w=>w.IsVisible);
    // Servers the administrator stopped with 서버 중지 (and has not started since): an update that began because they were
    // all stopped starts them again afterwards, as one that stopped them itself would.
    readonly HashSet<ServerCard> stoppedByHand=new();
    // unattended: the automatic update, which nobody is there to confirm. restartStopped: it began because the
    // administrator stopped every server, so those come back after it as well.
    internal async Task<bool> PrepareForUpdate(bool unattended=false,bool restartStopped=false)
    {
        // A server that is just being stopped or started is waited for rather than refused.
        for(var i=0;i<260&&cards.Any(c=>c.Busy);i++)await Task.Delay(500);
        if(UpdateBusy)
        {
            if(!unattended)Notice.Show(this,"서버를 켜거나 멈추는 중이거나 다른 창이 열려 있어 업데이트를 시작하지 않았습니다. 그 일을 마치고 창을 닫은 뒤 ‘업데이트 확인’에서 다시 시도하세요.","서버 업데이트");
            return false;
        }
        if(!unattended&&Notice.Show(this,"서버를 정상 중지하고 전체 백업을 완료한 뒤 업데이트합니다. 연결된 사용자의 서비스가 잠시 중단됩니다. 진행할까요?","서버 업데이트",MessageBoxButton.YesNo)!=MessageBoxResult.Yes)return false;
        updateRestart.Clear();updateRestart.AddRange(cards.Where(c=>c.Host.Running||restartStopped&&stoppedByHand.Contains(c)));
        foreach(var card in cards)card.Busy=true;Refresh();
        try
        {
            await SignOutAdministrators();
            foreach(var card in cards)await StopHost(card);
            foreach(var card in cards.Where(c=>c.Host.Installed))
            {
                if(card.Mode.SelectedIndex!=1&&!Initialized(card))continue;
                card.Doing="백업 중…";Refresh();await BackupBeforeUpdate(card);
            }
            SaveSettings();
            // Start precisely the services that were running, even if ordinary auto-start is off.
            File.WriteAllText(Path.Combine(directory,"update-resume.json"),System.Text.Json.JsonSerializer.Serialize(updateRestart.Select(c=>c.Service)));
            return true;
        }
        catch(Exception error){await CancelUpdate();Notice.Show(this,"백업·정상 중지가 완료되지 않아 업데이트를 중단했습니다.\n"+error.Message,"서버 업데이트 중단");return false;}
    }
    async Task BackupBeforeUpdate(ServerCard card)
    {
        var trial=card.Mode.SelectedIndex!=1;
        var start=new ProcessStartInfo(trial?card.Host.Executable:Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),"System32","WindowsPowerShell","v1.0","powershell.exe")){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true,WorkingDirectory=Path.GetDirectoryName(card.Host.Executable)!};
        foreach(var key in start.Environment.Keys.Where(k=>new[]{"School__","Portal__","Operations__","Announcements__","Registration__","FeedbackMail__","YY_MANAGED_"}.Any(p=>k.StartsWith(p,StringComparison.OrdinalIgnoreCase))).ToArray())start.Environment.Remove(key);
        start.StandardErrorEncoding=System.Text.Encoding.UTF8;
        if(trial)
        {
            var prefix=card.Service=="office"?"School":"Portal";
            start.Environment["ASPNETCORE_ENVIRONMENT"]="Development";
            start.Environment[prefix+"__DataDirectory"]=Path.GetFullPath(DataPath(card));
            // Reuse the backend's managed backup location so expiry/graduation erasure also covers update backups.
            start.Environment[prefix+"__BackupDirectory"]=Simple(card)?Path.GetFullPath(card.Backup.Text):Path.Combine(Path.GetFullPath(card.Data.Text),"backups");
            start.Environment[prefix+"__AttachmentBackup"]="true";
            // A lost attachment must not keep the school from updating: everything else is backed up and the loss is reported.
            start.ArgumentList.Add("--operations-backup");start.ArgumentList.Add("--allow-missing-attachments");
        }
        else
        {
            using var config=System.Text.Json.JsonDocument.Parse(File.ReadAllText(card.Config.Text));
            if(!config.RootElement.TryGetProperty("attachmentBackup",out var attachments)||!attachments.GetBoolean())throw new IOException("업데이트 전 전체 백업을 위해 운영 설정의 attachmentBackup을 true로 설정하세요.");
            foreach(var value in new[]{"-NoProfile","-NonInteractive","-ExecutionPolicy","Bypass","-File",Path.Combine(root,"scripts","Server-Operations.ps1"),"-Mode","Backup","-ConfigurationPath",card.Config.Text})start.ArgumentList.Add(value);
        }
        using var process=Process.Start(start)??throw new IOException("백업 프로그램을 시작하지 못했습니다.");
        var stdout=process.StandardOutput.ReadToEndAsync();var stderr=process.StandardError.ReadToEndAsync();await process.WaitForExitAsync();
        await stdout;var failure=await stderr;
        string? Line(string mark)=>failure.Split('\n').LastOrDefault(l=>l.StartsWith(mark,StringComparison.Ordinal))?[mark.Length..].Trim();
        if(process.ExitCode!=0)throw new IOException(Line("BACKUP-ERROR:") is {Length:>0} reason?"서버 백업을 하지 못했습니다.\n원인: "+reason:"서버 백업을 하지 못했습니다("+card.Service+"). 운영 기록을 확인하세요.");
        if(Line("BACKUP-WARNING:") is {Length:>0} warning)card.Host.WriteOutput(warning);
        card.Host.WriteOutput("업데이트 전 백업 완료");
    }
    internal async Task CancelUpdate()
    {
        foreach(var card in cards){card.Busy=false;card.Doing="";}
        var resume=Path.Combine(directory,"update-resume.json");if(File.Exists(resume))File.Delete(resume);
        foreach(var card in updateRestart){card.Host.StartWhenStopped();await Start(card);}updateRestart.Clear();Refresh();
    }
    internal void CompleteUpdateShutdown(){quitting=true;Close();Application.Current.Shutdown();}
    async Task ResumeAfterUpdate()
    {
        var resume=Path.Combine(directory,"update-resume.json");
        if(!File.Exists(resume)){await StartSelected();return;}
        try{var services=System.Text.Json.JsonSerializer.Deserialize<string[]>(File.ReadAllText(resume))??[];File.Delete(resume);foreach(var card in cards.Where(c=>services.Contains(c.Service)))await Start(card);}
        catch(Exception e){Notice.Show(this,e.Message,"업데이트 후 서버 가동 확인");}
    }
}
