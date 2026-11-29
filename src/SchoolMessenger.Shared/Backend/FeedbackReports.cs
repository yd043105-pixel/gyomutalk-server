using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace SchoolMessenger.Shared;

// The school server no longer takes error reports, requests or privacy requests (2026-11-28).
// Error reports and requests go to the makers through a Google Form (FeedbackSurvey); privacy matters go to the school
// in person. Reports already stored stay untouched in the FeedbackReports table; nothing reads or deletes them.
// Older programs still call these routes, so they get a reply that says what to do instead of a bare 404.
public static class FeedbackReports
{
    public static void Map(WebApplication app)
    {
        static IResult Gone()=>Results.Json(new{error="이 기능은 없어졌습니다. 프로그램을 업데이트한 뒤 설정 → ‘오류 신고 · 개선 의견’에서 설문으로 보내 주세요."},statusCode:410);
        app.MapPost("/api/feedback",Gone).RequireAuthorization();
        app.MapGet("/api/feedback",Gone).RequireAuthorization();
    }
}
