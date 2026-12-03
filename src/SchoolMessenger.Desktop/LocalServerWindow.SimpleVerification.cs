using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SchoolMessenger.Shared;

namespace SchoolMessenger.Desktop;

public sealed partial class LocalServerWindow
{
    // Synthetic school only: invented name, account and approval file; the generated certificate is removed afterwards.
    internal async Task VerifySimple(string outputDirectory)
    {
        var checks=new List<string>();Directory.CreateDirectory(outputDirectory);
        void Check(bool condition,string text){if(!condition)throw new InvalidOperationException(text);checks.Add(text);}
        SimpleOperation.PortOffset=1000;var card=cards.First(c=>c.Service=="office");var address="https://127.0.0.1:"+SimpleOperation.Port("office");var password="Simple-"+Guid.NewGuid().ToString("N");
        SimpleOperation.Bind="127.0.0.1";CertificatePins.UseFolder(Path.Combine(directory,"client"));
        try
        {
            Check(card.Mode.SelectedIndex==2,"a new office server starts in the recommended simple setup");
            card.SimpleData.Text=Path.Combine(directory,"simple","office");card.Backup.Text=Path.Combine(directory,"simple-backup","office");
            // Two real schools sharing a name: only the address tells them apart.
            var twins=SchoolList.All.Where(s=>s.Address.Length>0).GroupBy(s=>s.Name).First(g=>g.Count()>1).ToArray();var school=twins[1];
            Check(SchoolList.All.Length>12000&&SchoolList.Search(school.Name+" "+school.Address.Split(' ')[0]).Contains(school),"the school list searches by name and region");
            card.School.Text=school.Name;card.AdminUsername.Text="it.manager";
            var approval=Path.Combine(directory,"synthetic-approval.pdf");File.WriteAllText(approval,"synthetic principal approval for verification");
            var (kept,hash)=SimpleOperation.KeepApproval(directory,"office",approval);card.Approval.Text=kept;card.ApprovalSha256=hash;card.ReviewedAt=DateTimeOffset.Now;
            card.Password.Password=card.Confirm.Password=password;SelectCard(card);Refresh();UpdateLayout();
            var ambiguous=false;try{PrepareSimple(card);}catch(InvalidOperationException e){ambiguous=e.Message.Contains("이름이 같은 학교");}
            Check(ambiguous&&card.SchoolPick!.Choice.Text.Contains("같은 이름의 학교"),"a typed school name shared by several schools must be picked from the list by address");
            card.SchoolPick.Set(school.Name,school.Address);Check(card.SchoolPick.Selected==school&&card.SchoolPick.Choice.Text.Contains(school.Address),"the picked school shows its address");
            Check(card.SimpleFields.IsVisible&&card.PasswordFields.IsVisible&&!card.TrialFields.IsVisible&&!card.ProductionFields.IsVisible,"simple setup asks only for school name, administrator account and approval document");
            await Start(card);
            Check(card.Host.Running&&card.Fingerprint.Length==64,"the server starts in production mode with a generated certificate");
            Check(CertificatePins.ValidateFingerprint(new Uri(address+"/"),card.Fingerprint),"the administrator program trusts the certificate it generated for its own sign-in");
            // Opening the administrator pages signs in with this PC's key at once: 127.0.0.1, not localhost, which costs about
            // 2 seconds per connection against a server that listens on IPv4 only.
            var opening=System.Diagnostics.Stopwatch.StartNew();await OpenAdministration("members","office");
            for(var i=0;i<100&&!adminSessions.ContainsKey("office");i++)await Task.Delay(50);
            Check(adminSessions.TryGetValue("office",out var own)&&own.Address.Host=="127.0.0.1"&&opening.ElapsedMilliseconds<1500,$"the administrator pages of this PC's server open without a sign-in wait ({opening.ElapsedMilliseconds} ms)");
            await SignOutAdministrators();
            CertificatePins.UseFolder(Path.Combine(directory,"teacher-pc")); // from here on, act as a teacher PC that has never connected
            async Task<bool> Ready(){using var http=new HttpClient(CertificatePins.Handler(new Uri(address+"/"),new HttpClientHandler())){Timeout=TimeSpan.FromSeconds(2)};for(var i=0;i<80;i++){try{if((await http.GetAsync(address+"/health")).IsSuccessStatusCode)return true;}catch(HttpRequestException){}catch(TaskCanceledException){}await Task.Delay(250);}return false;}
            Check(!await Ready()&&CertificatePins.Pending(address)==card.Fingerprint,"an unconfirmed school certificate is refused and offered for code comparison");
            CertificatePins.Trust(address,card.Fingerprint);
            Check(await Ready(),"after the connection code is confirmed the same certificate is accepted");
            using(var api=new Api(address))
            {
                await api.Login("it.manager",password);
                Check(api.Session?.User?.IsAdmin==true,"the administrator ID chosen at setup signs in over HTTPS");
                var capture=Path.Combine(outputDirectory,"capture.png");File.WriteAllBytes(capture,[137,80,78,71,13,10,26,10,0,0,0,13,73,72,68,82,0,0,0,1,0,0,0,1,8,6,0,0,0,31,21,196,137,0,0,0,10,73,68,65,84,120,156,99,0,1,0,0,5,0,1,13,10,45,180,0,0,0,0,73,69,78,68,174,66,96,130]);
                Check((await api.Upload(capture)).Id.Length>0,"a captured image uploads through this PC's real scanner path, whichever antivirus runs here");
                var info=await api.Get<JsonElement>("server-info");
                var signup=await api.Get<JsonElement>("api/registration/policy");
                Check(signup.GetProperty("canRegister").GetBoolean()&&signup.GetProperty("documents").GetArrayLength()==0&&signup.GetProperty("operator").GetString()==school.Name,"sign-up is open from the first start with no terms to agree to; earlier programs are told the school's name and no documents");
                var applied=await api.Send<JsonElement>(HttpMethod.Post,"api/register",new{username="new.teacher",name="가상 교사",department="교무부",password="Teach-"+Guid.NewGuid().ToString("N")[..2]});
                Check(applied.GetProperty("status").GetString()=="pending","a teacher applies for an account with an eight-character password and waits for approval");
                Check(info.GetProperty("schoolName").GetString()==school.Name&&info.GetProperty("schoolAddress").GetString()==school.Address,"the school name and address identify the server for teacher PCs");
                Check(SchoolList.Mismatch(school,school.Name,school.Address) is null&&SchoolList.Mismatch(twins[0],school.Name,school.Address) is {} wrong&&wrong.Contains(school.Address),"a user who picked the same-named school elsewhere is told the address belongs to another school");
            }
            using(var wrong=new Api(address)){var rejected=false;try{await wrong.Login("admin",password);}catch(InvalidOperationException){rejected=true;}Check(rejected,"the default admin ID is not created when another ID is chosen");}
            var discovery=JsonDocument.Parse(File.ReadAllText(Path.Combine(card.SimpleData.Text,"discovery.json"))).RootElement;
            Check(discovery.GetProperty("enabled").GetBoolean()&&discovery.GetProperty("address").GetString()!.StartsWith("https://",StringComparison.Ordinal),"teacher PC discovery is turned on with the HTTPS address");
            var link=SchoolLink(address,card.Fingerprint,school.Name,school.Address,"office");var linked=MoveFrom(link,0);
            Check(linked.Address==address+"/"&&linked.Fingerprint==card.Fingerprint&&link.Contains(Uri.EscapeDataString(school.Address)),"the school connection link carries the server address, its certificate and the school");
            File.WriteAllText(Path.Combine(outputDirectory,"simple-setup-checks.json"),JsonSerializer.Serialize(new{checks}));
        }
        catch(Exception error){File.WriteAllText(Path.Combine(outputDirectory,"server-manager-error.txt"),error.ToString()+"\n"+card.Host.Output);Environment.ExitCode=1;}
        finally
        {
            try{await card.Host.Stop();}catch(InvalidOperationException){}
            using var store=new X509Store(StoreName.My,StoreLocation.CurrentUser);store.Open(OpenFlags.ReadWrite);
            foreach(var certificate in store.Certificates.Find(X509FindType.FindByThumbprint,File.Exists(Path.Combine(directory,"certificate-office.txt"))?File.ReadAllText(Path.Combine(directory,"certificate-office.txt")).Trim():"-",false))store.Remove(certificate);
            quitting=true;Application.Current.Shutdown(Environment.ExitCode);
        }
    }
    void SaveCapture(string path)
    {
        UpdateLayout();var s=MainWindow.CaptureScale;var image=new System.Windows.Media.Imaging.RenderTargetBitmap((int)(ActualWidth*s),(int)(ActualHeight*s),96*s,96*s,System.Windows.Media.PixelFormats.Pbgra32);image.Render(this);
        var encoder=new System.Windows.Media.Imaging.PngBitmapEncoder();encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(image));using var file=File.Create(path);encoder.Save(file);
    }
    sealed record SchoolPinsProbe(string Address,string Other)
    {
        public bool Rejects()=>!CertificatePins.ValidateFingerprint(new Uri(Address+"/"),Other);
    }
}
