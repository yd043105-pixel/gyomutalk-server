using System.Globalization;

namespace SchoolMessenger.Contracts;

public record SchoolPeriod(int Number,string Name,string Start,string End,bool Lesson=true)
{
    public string Label=>Name+" · "+Start+"–"+End;
}
public static class SchoolDay
{
    public static readonly TimeSpan KoreaOffset=TimeSpan.FromHours(9);
    public static SchoolPeriod[] Schedule(int grade)
    {
        if(grade is <1 or >3)throw new ArgumentOutOfRangeException(nameof(grade));
        var result=new List<SchoolPeriod>{new(0,"아침 조회","08:30","08:50",false),new(1,"1교시","09:00","09:50"),new(2,"2교시","10:00","10:50"),new(3,"3교시","11:00","11:50")};
        if(grade==3){result.Add(new(-1,"점심시간","11:50","12:50",false));result.Add(new(4,"4교시","12:50","13:40"));}
        else{result.Add(new(4,"4교시","12:00","12:50"));result.Add(new(-1,"점심시간","12:50","13:50",false));}
        result.AddRange(new SchoolPeriod[]{new(5,"5교시","13:50","14:40"),new(6,"6교시","14:50","15:40"),new(7,"7교시","15:50","16:40"),new(-2,"청소시간","16:40","17:00",false),new(8,"8교시","17:00","17:50"),new(-3,"저녁시간","17:50","18:50",false),new(9,"야간1","19:00","19:50"),new(10,"야간2","20:00","20:50")});
        return result.ToArray();
    }
    public static SchoolPeriod[] Lessons(int grade,int last=10)=>Schedule(grade).Where(p=>p.Lesson&&p.Number<=last).ToArray();
    // Several grades in one booking: a lesson runs from the earliest grade's start to the latest grade's end
    // (1·3학년 4교시 = 12:00–13:40, because 3학년 eats lunch first).
    public static SchoolPeriod[] Lessons(int[] grades,int last=10)
    {
        var each=Grades(grades,1).Select(g=>Lessons(g,last)).ToArray();
        return each[0].Select(p=>{var same=each.Select(l=>l.First(x=>x.Number==p.Number)).ToArray();return p with{Start=same.Select(x=>x.Start).Order(StringComparer.Ordinal).First(),End=same.Select(x=>x.End).Order(StringComparer.Ordinal).Last()};}).ToArray();
    }
    // The grades of a booking, sorted; one saved by an earlier program has only Grade.
    public static int[] Grades(int[]? grades,int grade)=>(grades is{Length:>0}?grades:[grade]).Distinct().Order().ToArray();
    public static string GradeText(int[] grades)=>string.Join("·",grades)+"학년";
    public static string PeriodText(IEnumerable<int> periods)
    {
        var sorted=periods.Distinct().Order().ToArray();if(sorted.Length==0)return "";var parts=new List<string>();
        for(var i=0;i<sorted.Length;){var j=i;while(j+1<sorted.Length&&sorted[j+1]==sorted[j]+1)j++;parts.Add(j-i>=2?sorted[i]+"~"+sorted[j]:string.Join("·",sorted[i..(j+1)]));i=j+1;}
        return string.Join("·",parts)+"교시";
    }
    // How a room booking reads: the lessons it covers ("2~4교시"), or the clock for the evening.
    public static string BookingText(int grade,long start,long end)=>BookingText([grade],start,end);
    public static string BookingText(int[] grades,long start,long end)
    {
        var a=DateTimeOffset.FromUnixTimeMilliseconds(start).ToOffset(KoreaOffset).ToString("HH:mm");var b=DateTimeOffset.FromUnixTimeMilliseconds(end).ToOffset(KoreaOffset).ToString("HH:mm");
        if(IsNight(start)||grades.Length==0||grades.Any(g=>g is <1 or >3))return a+"–"+b;
        var lessons=Lessons(grades,7).Where(p=>string.CompareOrdinal(a,p.End)<0&&string.CompareOrdinal(b,p.Start)>0).Select(p=>p.Number).ToArray();
        return lessons.Length>0?PeriodText(lessons):a+"–"+b;
    }
    public static string Label(int grade,int period)=>grade is >=1 and <=3?Lessons(grade).FirstOrDefault(p=>p.Number==period)?.Label??$"{period}교시 · 시각 미등록":$"{period}교시 · 학년 확인 필요";
    public static string Timestamp(DateTime date,string time)=>new DateTimeOffset(DateTime.SpecifyKind(date.Date,DateTimeKind.Unspecified).Add(TimeSpan.ParseExact(time,@"hh\:mm",CultureInfo.InvariantCulture)),KoreaOffset).ToString("yyyy-MM-dd'T'HH:mm:sszzz");
    public static bool RoomRange(int grade,long start,long end)=>RoomRange([grade],start,end);
    public static bool RoomRange(int[] grades,long start,long end)
    {
        if(grades.Length is <1 or >3||grades.Any(g=>g is <1 or >3))return false;
        var a=DateTimeOffset.FromUnixTimeMilliseconds(start).ToOffset(KoreaOffset);var b=DateTimeOffset.FromUnixTimeMilliseconds(end).ToOffset(KoreaOffset);
        if(a.Date!=b.Date||a.Second!=0||b.Second!=0||a.Millisecond!=0||b.Millisecond!=0)return false;
        var periods=Lessons(grades,7);return start<end&&(periods.Any(p=>p.Start==a.ToString("HH:mm"))&&periods.Any(p=>p.End==b.ToString("HH:mm"))||Night(a,b));
    }
    // After the last lesson (7교시 ends 16:40 in every grade) a room is booked by the clock, in 10-minute steps until 23:50.
    public const string NightFrom="16:40",NightUntil="23:50";
    public static bool Night(DateTimeOffset a,DateTimeOffset b)=>a.Minute%10==0&&b.Minute%10==0&&a<b&&
        string.CompareOrdinal(a.ToString("HH:mm"),NightFrom)>=0&&string.CompareOrdinal(b.ToString("HH:mm"),NightUntil)<=0;
    public static bool IsNight(long start)=>string.CompareOrdinal(DateTimeOffset.FromUnixTimeMilliseconds(start).ToOffset(KoreaOffset).ToString("HH:mm"),NightFrom)>=0;
    public static string[] NightTimes()
    {
        var list=new List<string>();for(var t=TimeSpan.ParseExact(NightFrom,@"hh\:mm",CultureInfo.InvariantCulture);t<=TimeSpan.ParseExact(NightUntil,@"hh\:mm",CultureInfo.InvariantCulture);t+=TimeSpan.FromMinutes(10))list.Add(t.ToString(@"hh\:mm"));
        return list.ToArray();
    }
}
