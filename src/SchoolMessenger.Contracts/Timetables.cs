namespace SchoolMessenger.Contracts;

public sealed record SchoolClass(string Id,string Name,int Grade);

public record TimetableRawCell(string ClassKey,int Grade,int ClassNumber,int Day,int Period,string Subject,string Teacher,string Address,string? Date=null);
public record TimetableWorkbookData(string Kind,int Year,int Semester,string? Date,TimetableRawCell[] Cells);
// Subject: the account is for this name only where it teaches this subject (same-named teachers); without it, for the name everywhere.
public record TimetableLink(string Source,string Id,string? Subject=null);
public record TimetablePreviewRequest(string DraftId,string Start,string End,TimetableLink[] Classes,TimetableLink[] Teachers,string[]? DraftIds=null);
public record TimetableCommit(string CandidateId,string ClientId,string[]? SwapIds=null);
public record TimetableCell(string ClassId,string ClassName,int Day,int Period,string Subject,string TeacherId,string TeacherName);
public record TimetableBatch(string Id,long Revision,string Owner,string ClientId,string Kind,int Year,int Semester,string Start,string End,string? Date,string FileName,long PublishedAt,bool Withdrawn,TimetableCell[] Cells,string? PublicationCandidateId=null,string[]? ApprovedSwapIds=null);
public record TimetableSlot(string ClassId,string ClassName,int Period,string Subject,string TeacherId,string TeacherName,bool Changed,string BeforeSubject,string BeforeTeacher,string Source);
public record TimetableDay(string Date,long Revision,long PublishedAt,string[] MissingClasses,TimetableSlot[] Slots);
public record TimetableNotice(long Revision,string UserId,string Date,string[] ClassIds,string Title,long CreatedAt,long? ReadAt=null);
public record TimetableHomeroom(string ClassId,string TeacherId);
public record TimetableDelivery(TimetableBatch Batch,TimetableHomeroom[] Homerooms,TimetableNotice[] Notices);

public sealed record TimetablePosition(string Date, string ClassId, int Period);
public sealed record TimetableExchange(TimetablePosition First, TimetablePosition Second);
// Classes: only these classes' lessons (the picker of one lesson's class over several weeks); all classes when left out.
public sealed record TimetableSwapPlanRequest(string[] Dates, string[]? Dependencies, TimetableExchange[]? Exchanges = null, string[]? Classes = null);
// The trades that leave no teacher in two classes at once after a request being drafted, found by the server ("자동으로 정리해 보기").
public sealed record TimetableUntangleRequest(string[] Dates, string[]? Dependencies, TimetableExchange[] Exchanges);
// AllowOverlap: also offer trades that leave a teacher in two classes at once for now, to be untangled by the next trade.
public sealed record TimetableSwapOptionsRequest(string[] Dates, string[]? Dependencies, TimetableExchange[]? Exchanges, TimetablePosition Pick, bool AllowOverlap = false);
// One lesson the picked lesson can trade places with, and every exchange that trade needs (bundled classes move along).
// Overlap: after this trade a teacher still has two lessons at one time, so another trade is needed before sending.
public sealed record TimetableSwapOption(TimetablePosition Target, TimetableExchange[] Exchanges, bool Overlap = false);
// A period a teacher has said they cannot teach: nobody's request may move a lesson of theirs into it.
public sealed record TimetableUnavailable(string TeacherId, string TeacherName, string Date, int Period);
public sealed record TimetableTime(string Date, int Period);
// Replaces one teacher's marks on these dates: the signed-in teacher's own, or (TeacherId) any teacher's for the timetable manager.
public sealed record TimetableUnavailableUpdate(string[] Dates, TimetableTime[] Times, string? TeacherId = null);
// The periods the signed-in teacher needs free; the server answers with whole requests that empty them.
public sealed record TimetableSuggestionRequest(string[] Dates, string[]? Dependencies, TimetableExchange[]? Exchanges, TimetableTime[] Vacate);
// MovedLessons and MovedTeachers: the lessons of other teachers the plan moves, and how many teachers they belong to.
public sealed record TimetableSuggestion(TimetableExchange[] Exchanges, bool SameDay, int MovedLessons = 0, int MovedTeachers = 0);
// Lessons that run at the same time for several classes: wherever these (class, subject) lessons share a period, they move together.
public sealed record TimetableBundleMember(string ClassId, string Subject);
public sealed record TimetableBundleRule(string Id, string Name, TimetableBundleMember[] Members);
public sealed record TimetableBaseLesson(string ClassId, string ClassName, int Grade, string Subject, string Teachers, int Hours);
// Vacated: other teachers' lessons the requester empties with their own (교체 도우미); the manager sees them in the reason.
public sealed record TimetableSwapCreate(string Id, long Revision, TimetableExchange[] Exchanges, string[]? Dependencies, string? Reason, TimetablePosition[]? Vacated = null);
// Note: why the timetable manager turns a request down, for the requester (optional, up to 300 characters).
public sealed record TimetableSwapDecision(string Status, string? Note = null);
// Fixed: the lesson sits in a time the timetable manager keeps out of trades (for example creative activities); only they move it.
public sealed record TimetablePlanSlot(TimetablePosition Position, TimetableSlot Lesson, bool Mine, string? BundleName = null, bool Fixed = false);
// Overlaps: lessons the request being drafted leaves at the same time as another lesson of their teacher.
public sealed record TimetableSwapPlan(long Revision, TimetablePlanSlot[] Slots, TimetablePosition[]? Overlaps = null, TimetableUnavailable[]? Unavailable = null, int? SwapWeeks = null);
// How many school weeks apart two traded lessons may be (0: the same week only). The timetable manager sets it for the school.
public sealed record TimetableSwapRange(int Weeks);
// A weekly time kept out of trades: weekday 1 (Monday) to 5, a period, and a grade (0: every grade). Only the timetable manager trades lessons in it.
public sealed record TimetableFixedTime(int Weekday, int Period, int Grade = 0);

// 과목 찾기: the letters in order, or only their first consonants (ㅎㅂ finds 화법과 작문); spaces do not count.
public static class SubjectSearch
{
    const string Initials = "ㄱㄲㄴㄷㄸㄹㅁㅂㅃㅅㅆㅇㅈㅉㅊㅋㅌㅍㅎ";
    static bool Same(char letter, char typed) => letter == typed ||
        letter is >= '가' and <= '힣' && Initials.Contains(typed) && Initials[(letter - '가') / 588] == typed;
    public static bool Matches(string subject, string query)
    {
        var s = subject.Replace(" ", "").ToLowerInvariant(); var q = query.Replace(" ", "").ToLowerInvariant();
        for (var i = 0; i + q.Length <= s.Length; i++)
        {
            var j = 0;
            while (j < q.Length && Same(s[i + j], q[j])) j++;
            if (j == q.Length) return true;
        }
        return false;
    }
}
public sealed record TimetableSwapChange(TimetablePosition Position, TimetableSlot Before, TimetableSlot After);
public sealed record TimetableSwap(
    string Id, string Owner, string OwnerName, string Status, string Reason, long CreatedAt,
    string[] Dependencies, TimetableExchange[] Exchanges, TimetableSwapChange[] Changes,
    string? Reviewer = null, string? ReviewerName = null, long? ReviewedAt = null, long? PublishedRevision = null,
    // Why a waiting request can no longer be approved (shown, never stored); null when nothing stands in its way.
    string? Hold = null, string? ReviewNote = null);
public sealed record TimetableBundle(string Id, string Name, string Kind, TimetablePosition[] Slots);
