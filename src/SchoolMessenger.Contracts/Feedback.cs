namespace SchoolMessenger.Contracts;

// Error reports and requests go to the people who make the program, through one Google Form (2026-11-28).
// The school server takes none. The link fills in where it was opened from and the version.
public static class FeedbackSurvey
{
    public const string Address="https://docs.google.com/forms/d/e/1FAIpQLScbF8bCVkZOtQ316J5nV4jCNpeY5rbfjKllkO0cqgoHJyt_Mw/viewform";
    public const string Windows="교사 프로그램 (Windows)",Mac="교사 프로그램 (Mac)";
    public static string For(string where,string version)=>Address+"?usp=pp_url&entry.108781635="+System.Uri.EscapeDataString(where)+"&entry.229243201="+System.Uri.EscapeDataString(version);
}
