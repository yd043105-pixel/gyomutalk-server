using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using SchoolMessenger.Contracts;

namespace SchoolMessenger.Desktop;

public partial class MainWindow
{
    // Swap requests the timetable manager has not looked at: a notice when one arrives and every five minutes after,
    // like unread mail, until the requests page has shown them.
    static readonly TimeSpan SwapReminder=TimeSpan.FromMinutes(5);
    readonly HashSet<string> swapsNoticed=[];HashSet<string>? swapsSeen;string? swapsSeenUser;
    bool? swapManager;string? swapRoleFor;DateTime swapRoleAt,swapNoticeAt;
    string SwapsSeenFile(string user)=>Path.Combine(LocalDirectory,"swap-requests-seen-"+user+".txt");
    HashSet<string> SwapsSeen(string user)
    {
        if(swapsSeen is null||swapsSeenUser!=user)
        {
            swapsSeenUser=user;try{swapsSeen=File.Exists(SwapsSeenFile(user))?File.ReadAllLines(SwapsSeenFile(user)).Where(l=>l.Length>0).ToHashSet():[];}catch(IOException){swapsSeen=[];}
        }
        return swapsSeen;
    }
    // The requests page calls this with what it showed; only requests still waiting are kept in the file.
    internal void MarkSwapsSeen(IEnumerable<string> shown,IEnumerable<string> pending)
    {
        if(Api?.Session?.User?.Id is not{} user)return;var seen=SwapsSeen(user);var changed=false;
        foreach(var id in shown)changed|=seen.Add(id);var waiting=pending.ToHashSet();changed|=seen.RemoveWhere(id=>!waiting.Contains(id))>0;
        if(!changed)return;try{Directory.CreateDirectory(LocalDirectory);File.WriteAllLines(SwapsSeenFile(user),seen);}catch(IOException){}catch(UnauthorizedAccessException){}
    }
    async Task RemindSwaps()
    {
        var source=Api;if(source?.Session?.User?.Id is not{} me||TimetableButton.Visibility!=Visibility.Visible)return;
        try
        {
            // Whether this teacher handles the timetable is looked up again every five minutes.
            if(swapManager is null||swapRoleFor!=me||DateTime.UtcNow-swapRoleAt>SwapReminder){swapManager=(await source.Get<JsonElement>("api/timetable/setup")).GetProperty("canManage").GetBoolean();swapRoleFor=me;swapRoleAt=DateTime.UtcNow;}
            if(swapManager!=true||source!=Api)return;
            var seen=SwapsSeen(me);
            var waiting=(await source.Get<TimetableSwap[]>("api/timetable/swaps")).Where(s=>s.Status is "pending" or "review"&&s.Owner!=me&&!seen.Contains(s.Id)).OrderBy(s=>s.CreatedAt).ToArray();
            if(waiting.Length==0||source!=Api)return;
            var fresh=false;foreach(var swap in waiting)fresh|=swapsNoticed.Add(swap.Id);
            if(!fresh&&DateTime.UtcNow-swapNoticeAt<SwapReminder)return;
            swapNoticeAt=DateTime.UtcNow;var first=waiting[0];
            var where=first.Changes.Length>0?$" · {first.Changes[0].Position.Date} {first.Changes[0].Before.ClassName} {first.Changes[0].Position.Period}교시":"";
            ShowToast(waiting.Length==1?"수업 교체 신청을 확인하세요":$"확인하지 않은 수업 교체 신청 {waiting.Length}건",first.OwnerName+where,"swaps");
        }
        // The reminder never gets in the way of the rest of the refresh.
        catch(Exception e)when(e is InvalidOperationException or HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException){}
    }
    // A request of this teacher's that the timetable manager turned down: a notice with the reason, when one was given.
    // Looked at once after signing in (for what happened while this PC was off) and whenever the server says one was decided.
    string? rejectionsCheckedFor;
    internal string? LastRejectionNotice { get; private set; }
    string RejectionsSeenFile(string user)=>Path.Combine(LocalDirectory,"swap-rejections-seen-"+user+".txt");
    async Task NotifyRejections(bool pushed=false)
    {
        var source=Api;if(source?.Session?.User?.Id is not{} me||TimetableButton.Visibility!=Visibility.Visible||!pushed&&rejectionsCheckedFor==me)return;
        try
        {
            var swaps=await source.Get<TimetableSwap[]>("api/timetable/swaps");if(source!=Api)return;rejectionsCheckedFor=me;
            var file=RejectionsSeenFile(me);HashSet<string> seen;
            try{seen=File.Exists(file)?File.ReadAllLines(file).Where(l=>l.Length>0).ToHashSet():[];}catch(IOException){seen=[];}
            // Three days back is enough: older ones are no news, and the file keeps only these.
            var since=DateTimeOffset.UtcNow.AddDays(-3).ToUnixTimeMilliseconds();
            var fresh=swaps.Where(s=>s.Owner==me&&s.Status=="rejected"&&s.Reviewer!=me&&s.ReviewedAt>since&&!seen.Contains(s.Id)).OrderBy(s=>s.ReviewedAt).ToArray();
            if(fresh.Length==0)return;
            seen.UnionWith(fresh.Select(s=>s.Id));
            try{Directory.CreateDirectory(LocalDirectory);File.WriteAllLines(file,swaps.Where(s=>seen.Contains(s.Id)&&s.ReviewedAt>since).Select(s=>s.Id));}catch(IOException){}catch(UnauthorizedAccessException){}
            var last=fresh[^1];
            var where=last.Changes.Length>0?$"{last.Changes[0].Position.Date} {last.Changes[0].Before.ClassName} {last.Changes[0].Position.Period}교시 · ":"";
            var heading=fresh.Length==1?"수업 교체 신청이 반려되었습니다":$"수업 교체 신청 {fresh.Length}건이 반려되었습니다";
            var detail=where+(last.ReviewNote is{Length:>0} note?"사유: "+note:(last.ReviewerName??"시간표 담당")+" 선생님이 반려했습니다");
            LastRejectionNotice=heading+"|"+detail;ShowToast(heading,detail,"swaps");
        }
        catch(Exception e)when(e is InvalidOperationException or HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException){}
    }
}
