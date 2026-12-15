using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using SchoolMessenger.Shared;

namespace SchoolMessenger.Server;

public record ChatSend(string? ClientId, string? Body, string[]? AttachmentIds);
public record ChatCreate(string? Name, string[]? MemberIds);
public record ChatRead(long Sequence);
public record ChatRename(string? Name);
public record SurveyQuestion(string? Text, string? Kind, bool Required, string[]? Options);
// Format: the notice's look, as a message body has it; its pictures are attachments uploaded first. Earlier programs send none.
public record SurveyCreate(string? Title, string? Description, long Deadline, SurveyQuestion[]? Questions, string[]? TargetIds, bool All, bool Anonymous = false, SchoolMessenger.Contracts.MessageFormat? Format = null);
public record SurveyAnswer(string[]? Answers);
public record SurveyBallotsStored(string[]? Ids);

public static class CollaborationFeatures
{
    static string UserId(HttpContext c) => c.User.FindFirstValue(ClaimTypes.NameIdentifier)!;
    static IResult Error(string text, int status = 400) => Results.Json(new { error = text }, statusCode: status);
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static void Map(RouteGroupBuilder api, Store store)
    {
        bool Member(string room, string user) => store.Query("SELECT 1 FROM ChatMembers WHERE RoomId=$room AND UserId=$user", r => r.GetInt32(0), ("$room", room), ("$user", user)).Count > 0;
        api.MapPost("/chats", async Task<IResult> (ChatCreate request, HttpContext c, IHubContext<MessageHub> hub) =>
        {
            if (request.MemberIds is null || request.MemberIds.Length > 1000 || (request.Name?.Length ?? 0) > 100) return Error("대화방 이름은 100자 이내입니다. 참여자를 선택하세요.");
            var ids = request.MemberIds.Append(UserId(c)).Distinct().Order().ToArray();
            if (ids.Length < 2 || ids.Any(id => store.GetUser(id) is not { Active: true })) return Error("활성 교직원을 한 명 이상 선택하세요.");
            var direct = ids.Length == 2 && string.IsNullOrWhiteSpace(request.Name) ? string.Join(":", ids) : null;
            var name = string.IsNullOrWhiteSpace(request.Name) ? "교직원 대화" : request.Name.Trim();
            string id;
            using (var connection = store.Open())
            using (var transaction = connection.BeginTransaction())
            {
                using var find = Store.Command(connection, "SELECT Id FROM ChatRooms WHERE DirectKey=$key", transaction, ("$key", direct));
                if (find.ExecuteScalar() is string existing)
                {
                    using var show = Store.Command(connection, "UPDATE ChatMembers SET Hidden=0 WHERE RoomId=$room AND UserId=$user", transaction, ("$room", existing), ("$user", UserId(c))); show.ExecuteNonQuery();
                    transaction.Commit(); return Results.Ok(new { id = existing });
                }
                id = Guid.NewGuid().ToString("N");
                using var insert = Store.Command(connection, "INSERT INTO ChatRooms VALUES($id,$name,$key,$now)", transaction, ("$id", id), ("$name", name), ("$key", direct), ("$now", Maintenance.Now)); insert.ExecuteNonQuery();
                foreach (var user in ids)
                { using var member = Store.Command(connection, "INSERT INTO ChatMembers(RoomId,UserId) VALUES($room,$user)", transaction, ("$room", id), ("$user", user)); member.ExecuteNonQuery(); }
                transaction.Commit();
            }
            await Notify(hub, ids, "ChatChanged", id);
            return Results.Ok(new { id });
        });
        api.MapGet("/chats", (HttpContext c) => store.Query($"""
            SELECT r.Id,r.Name,r.DirectKey,
              (SELECT COUNT(*) FROM ChatEntries ce JOIN Messages m ON m.Id=ce.MessageId WHERE ce.RoomId=r.Id AND ce.Sequence>cm.LastRead AND m.SenderId<>$user),
              COALESCE((SELECT MAX(m.CreatedAt) FROM ChatEntries ce JOIN Messages m ON m.Id=ce.MessageId WHERE ce.RoomId=r.Id),r.CreatedAt),
              cm.Alias,(SELECT CASE WHEN {MessageStorage.Kept} THEN '' ELSE m.Body END FROM ChatEntries ce JOIN Messages m ON m.Id=ce.MessageId WHERE ce.RoomId=r.Id ORDER BY ce.Sequence DESC LIMIT 1),cm.LastRead
            FROM ChatRooms r JOIN ChatMembers cm ON cm.RoomId=r.Id WHERE cm.UserId=$user AND cm.Hidden=0 ORDER BY 5 DESC,r.Id
            """, r => new
            {
                id = r.GetString(0), name = r.GetString(1), direct = !r.IsDBNull(2), unread = r.GetInt32(3), lastAt = r.GetInt64(4), lastRead = r.GetInt64(7), alias = r.GetString(5), preview = r.IsDBNull(6) ? "" : MessageText.Excerpt(r.GetString(6), 80),
                members = store.Query("SELECT u.Id,u.Name,u.Department FROM ChatMembers cm JOIN Users u ON u.Id=cm.UserId WHERE cm.RoomId=$room ORDER BY u.Name", u => new { id = u.GetString(0), name = u.GetString(1), department = u.GetString(2) }, ("$room", r.GetString(0)))
            }, ("$user", UserId(c))));
        api.MapGet("/chats/{id}/messages", IResult (string id, long? before, HttpContext c) =>
        {
            if (!Member(id, UserId(c))) return Results.NotFound();
            var rows = store.Query($"""
                SELECT ce.Sequence,m.Id,m.SenderId,u.Name,m.Body,m.CreatedAt FROM ChatEntries ce JOIN Messages m ON m.Id=ce.MessageId JOIN Users u ON u.Id=m.SenderId
                WHERE ce.RoomId=$room AND ce.Sequence<$before AND m.Body<>'' AND NOT {MessageStorage.Kept} ORDER BY ce.Sequence DESC LIMIT 100
                """, r => new
                {
                    sequence = r.GetInt64(0), id = r.GetString(1), senderId = r.GetString(2), senderName = r.GetString(3), body = r.GetString(4), createdAt = r.GetInt64(5),
                    attachments = store.Query("SELECT Id,Name,Size,ExpiresAt,DeletedAt FROM Attachments WHERE MessageId=$message", a => new { id = a.GetString(0), name = a.GetString(1), size = a.GetInt64(2), expiresAt = a.GetInt64(3), expired = a.GetInt64(3) <= Maintenance.Now || !a.IsDBNull(4) }, ("$message", r.GetString(1)))
                }, ("$room", id), ("$before", before ?? long.MaxValue), ("$user", UserId(c)));
            return Results.Ok(rows.AsEnumerable().Reverse());
        });
        api.MapPost("/chats/{id}/read", IResult (string id, ChatRead request, HttpContext c) =>
        {
            if (!Member(id, UserId(c))) return Results.NotFound();
            if (request.Sequence < 0 || store.Query("SELECT 1 FROM ChatEntries WHERE RoomId=$room AND Sequence=$sequence", r => r.GetInt32(0), ("$room", id), ("$sequence", request.Sequence)).Count == 0) return Error("확인할 대화 기록이 없습니다.");
            store.Execute("UPDATE ChatMembers SET LastRead=MAX(LastRead,$sequence) WHERE RoomId=$room AND UserId=$user", ("$room", id), ("$user", UserId(c)), ("$sequence", request.Sequence));
            return Results.Ok();
        });
        // The name is only on this person's screen.
        api.MapPost("/chats/{id}/name", IResult (string id, ChatRename request, HttpContext c) =>
        {
            if ((request.Name?.Length ?? 0) > 100) return Error("대화방 이름은 100자 이내입니다.");
            return store.Execute("UPDATE ChatMembers SET Alias=$name WHERE RoomId=$room AND UserId=$user", ("$name", request.Name?.Trim() ?? ""), ("$room", id), ("$user", UserId(c))) > 0 ? Results.Ok() : Results.NotFound();
        });
        // Leaving a group is final. A one-to-one room only leaves this person's list, because the other person can always write again.
        api.MapPost("/chats/{id}/leave", async Task<IResult> (string id, HttpContext c, IHubContext<MessageHub> hub) =>
        {
            var user = UserId(c); if (!Member(id, user)) return Results.NotFound();
            var members = store.Query("SELECT UserId FROM ChatMembers WHERE RoomId=$room", r => r.GetString(0), ("$room", id));
            var direct = store.Query("SELECT 1 FROM ChatRooms WHERE Id=$room AND DirectKey IS NOT NULL", r => r.GetInt32(0), ("$room", id)).Count > 0;
            store.Execute(direct
                ? "UPDATE ChatMembers SET Hidden=1,LastRead=MAX(LastRead,COALESCE((SELECT MAX(Sequence) FROM ChatEntries WHERE RoomId=$room),0)) WHERE RoomId=$room AND UserId=$user"
                : "DELETE FROM ChatMembers WHERE RoomId=$room AND UserId=$user", ("$room", id), ("$user", user));
            if (!direct) MessageStorage.Leave(store, id, user);
            await Notify(hub, members, "ChatChanged", id); return Results.Ok();
        });
        api.MapPost("/surveys", async Task<IResult> (SurveyCreate request, HttpContext c, IHubContext<MessageHub> hub) =>
        {
            if (string.IsNullOrWhiteSpace(request.Title) || request.Title.Length > 200 || (request.Description?.Length ?? 0) > 20_000 || request.Deadline <= Maintenance.Now || request.Deadline > Maintenance.Now + 366L * 86400000 ||
                request.Questions is not { Length: >= 1 and <= 20 } || request.TargetIds is null || request.TargetIds.Length > 1000) return Error("제목·문항·대상·마감일을 확인하세요. 문항은 최대 20개, 마감은 1년 이내입니다.");
            foreach (var question in request.Questions)
                if (question is null || string.IsNullOrWhiteSpace(question.Text) || question.Text.Length > 500 || question.Kind is not ("choice" or "text") ||
                    (question.Kind == "text" && question.Options is { Length: > 0 }) ||
                    (question.Kind == "choice" && (question.Options is not { Length: >= 2 and <= 20 } || question.Options.Any(o => string.IsNullOrWhiteSpace(o) || o.Length > 200) || question.Options.Distinct().Count() != question.Options.Length)))
                    return Error("객관식은 중복 없는 선택지 2~20개가 필요합니다.");
            var pictures = SchoolMessenger.Contracts.MessageFormatRules.Images(request.Format).Distinct().ToArray();
            if (request.Format is not null && (!SchoolMessenger.Contracts.MessageFormatRules.Valid(request.Format, request.Description ?? "") || JsonSerializer.SerializeToUtf8Bytes(request.Format, Json).Length > 80_000))
                return Error("안내문의 서식이 너무 많거나 올바르지 않습니다. 큰 표는 파일로 나누어 보내 주세요.");
            if (pictures.Length > 10 || pictures.Any(p => !Guid.TryParseExact(p, "N", out _))) return Error("안내문 그림은 10개까지 넣을 수 있습니다.");
            var owner = store.GetUser(UserId(c))!;
            var active = store.Users().Where(u => u.Active).Select(u => u.Id).ToArray();
            var targets = (request.All ? active : request.TargetIds.Distinct().ToArray());
            if (targets.Length == 0 || targets.Except(active).Any()) return Error("활성 교직원을 대상으로 선택하세요.");
            if ((request.All || (active.Length > 1 && targets.Length == active.Length)) && !owner.IsAdmin && !owner.CanBroadcast) return Error("전체 발송 권한이 없습니다.", 403);
            var id = Guid.NewGuid().ToString("N");
            using (var connection = store.Open())
            using (var transaction = connection.BeginTransaction())
            {
                // A picture must be one the owner just uploaded and has not put anywhere else yet.
                foreach (var picture in pictures)
                {
                    using var check = Store.Command(connection, "SELECT Name FROM Attachments a WHERE Id=$id AND OwnerId=$owner AND MessageId IS NULL AND DeletedAt IS NULL AND ExpiresAt>$now AND UploadedAt>$cutoff AND NOT EXISTS(SELECT 1 FROM SubmissionFiles WHERE AttachmentId=a.Id) AND NOT EXISTS(SELECT 1 FROM ScheduledAttachments WHERE AttachmentId=a.Id) AND NOT EXISTS(SELECT 1 FROM SurveyFiles WHERE AttachmentId=a.Id)", transaction,
                        ("$id", picture), ("$owner", owner.Id), ("$now", Maintenance.Now), ("$cutoff", Maintenance.Now - 86_400_000));
                    if (check.ExecuteScalar() is not string name || !new[] { ".png", ".jpg", ".jpeg", ".gif", ".bmp" }.Contains(Path.GetExtension(name).ToLowerInvariant()) || !File.Exists(Path.Combine(store.Files, picture))) return Error("안내문 그림을 다시 넣어 주세요.");
                }
                using var insert = Store.Command(connection, "INSERT INTO Surveys(Id,OwnerId,Title,Description,Questions,Deadline,CreatedAt,Anonymous,Format) VALUES($id,$owner,$title,$description,$questions,$deadline,$now,$anonymous,$format)", transaction,
                    ("$format", request.Format is null ? null : JsonSerializer.Serialize(request.Format, Json)), ("$anonymous", request.Anonymous), ("$id", id), ("$owner", owner.Id), ("$title", request.Title.Trim()), ("$description", request.Description ?? ""), ("$questions", JsonSerializer.Serialize(request.Questions, Json)), ("$deadline", request.Deadline), ("$now", Maintenance.Now)); insert.ExecuteNonQuery();
                foreach (var user in targets) { using var target = Store.Command(connection, "INSERT INTO SurveyTargets VALUES($id,$user)", transaction, ("$id", id), ("$user", user)); target.ExecuteNonQuery(); }
                // The pictures stay a year past the deadline, so a closed survey still shows its notice whole.
                foreach (var picture in pictures)
                {
                    using var link = Store.Command(connection, "INSERT INTO SurveyFiles VALUES($id,$file)", transaction, ("$id", id), ("$file", picture)); link.ExecuteNonQuery();
                    using var keep = Store.Command(connection, "UPDATE Attachments SET ExpiresAt=MAX(COALESCE(ExpiresAt,0),$until) WHERE Id=$file", transaction, ("$until", request.Deadline + 366L * 86_400_000), ("$file", picture)); keep.ExecuteNonQuery();
                }
                transaction.Commit();
            }
            await Notify(hub, targets, "SurveyChanged", id); return Results.Ok(new { id });
        });
        api.MapGet("/surveys", (HttpContext c) => store.Query("""
            SELECT s.Id,s.OwnerId,s.Title,u.Name,s.Deadline,s.Closed,
              (SELECT COUNT(*) FROM SurveyTargets WHERE SurveyId=s.Id), (SELECT COUNT(*) FROM SurveyResponses WHERE SurveyId=s.Id)+(SELECT COUNT(*) FROM SurveyVoters WHERE SurveyId=s.Id),
              EXISTS(SELECT 1 FROM SurveyResponses WHERE SurveyId=s.Id AND UserId=$user) OR EXISTS(SELECT 1 FROM SurveyVoters WHERE SurveyId=s.Id AND UserId=$user),
              s.Anonymous,EXISTS(SELECT 1 FROM SurveyTargets WHERE SurveyId=s.Id AND UserId=$user)
            FROM Surveys s JOIN Users u ON u.Id=s.OwnerId WHERE s.OwnerId=$user OR EXISTS(SELECT 1 FROM SurveyTargets WHERE SurveyId=s.Id AND UserId=$user) ORDER BY s.CreatedAt DESC,s.Id
            """, r => new { id = r.GetString(0), ownerId = r.GetString(1), title = r.GetString(2), ownerName = r.GetString(3), deadline = r.GetInt64(4), closed = r.GetBoolean(5) || r.GetInt64(4) <= Maintenance.Now, targetCount = r.GetString(1) == UserId(c) ? r.GetInt32(6) : 0, responseCount = r.GetString(1) == UserId(c) ? r.GetInt32(7) : 0, answered = r.GetBoolean(8), anonymous = r.GetBoolean(9), target = r.GetBoolean(10) }, ("$user", UserId(c))));
        api.MapGet("/surveys/{id}", IResult (string id, HttpContext c) =>
        {
            var survey = GetSurvey(store, id, UserId(c));
            if (survey is null) return Results.NotFound();
            var answer = store.Query("SELECT Answers FROM SurveyResponses WHERE SurveyId=$id AND UserId=$user", r => JsonSerializer.Deserialize<string[]>(r.GetString(0), Json)!, ("$id", id), ("$user", UserId(c))).FirstOrDefault();
            var voted = store.Query("SELECT 1 FROM SurveyVoters WHERE SurveyId=$id AND UserId=$user", r => r.GetInt32(0), ("$id", id), ("$user", UserId(c))).Count > 0;
            var canAnswer = !voted && store.Query("SELECT 1 FROM SurveyTargets WHERE SurveyId=$id AND UserId=$user", r => r.GetInt32(0), ("$id", id), ("$user", UserId(c))).Count > 0;
            return Results.Ok(new { survey.Id, survey.OwnerId, survey.Title, survey.Description, survey.Questions, survey.Deadline, closed = survey.Closed || survey.Deadline <= Maintenance.Now, canAnswer, answers = answer, survey.Anonymous, answered = voted || answer is not null, survey.Format });
        });
        api.MapPost("/surveys/{id}/answers", async Task<IResult> (string id, SurveyAnswer request, HttpContext c, IHubContext<MessageHub> hub) =>
        {
            string owner;
            using (var connection = store.Open())
            using (var transaction = connection.BeginTransaction())
            {
                // A write transaction serializes response updates against the owner's close action.
                var survey = GetSurvey(store, id, UserId(c));
                if (survey is null || store.Query("SELECT 1 FROM SurveyTargets WHERE SurveyId=$id AND UserId=$user", r => r.GetInt32(0), ("$id", id), ("$user", UserId(c))).Count == 0) return Results.NotFound();
                if (survey.Closed || survey.Deadline <= Maintenance.Now) return Error("종료된 설문입니다.", 409);
                if (request.Answers is null || request.Answers.Length != survey.Questions.Length) return Error("모든 문항을 확인하세요.");
                for (var i = 0; i < request.Answers.Length; i++)
                {
                    var q = survey.Questions[i]; var answer = request.Answers[i];
                    if (answer is null || answer.Length > 2000 || (q.Required && string.IsNullOrWhiteSpace(answer)) || (q.Kind == "choice" && answer.Length > 0 && !q.Options!.Contains(answer))) return Error("필수 문항과 선택지를 확인하세요. 주관식은 2,000자 이내입니다.");
                }
                owner = survey.OwnerId;
                if (survey.Anonymous)
                {
                    using var voter = Store.Command(connection, "INSERT INTO SurveyVoters VALUES($id,$user) ON CONFLICT DO NOTHING", transaction, ("$id", id), ("$user", UserId(c)));
                    if (voter.ExecuteNonQuery() == 0) return Error("이미 응답한 익명 설문입니다. 제출한 답은 고칠 수 없습니다.", 409);
                    using var ballot = Store.Command(connection, "INSERT INTO SurveyBallots VALUES($id,$ballot,$answers)", transaction, ("$id", id), ("$ballot", Guid.NewGuid().ToString("N")), ("$answers", JsonSerializer.Serialize(request.Answers, Json))); ballot.ExecuteNonQuery();
                    transaction.Commit();
                    await Notify(hub, new[] { owner, UserId(c) }, "SurveyChanged", id); return Results.Ok();
                }
                using var save = Store.Command(connection, "INSERT INTO SurveyResponses VALUES($id,$user,$answers,$now) ON CONFLICT(SurveyId,UserId) DO UPDATE SET Answers=excluded.Answers,UpdatedAt=excluded.UpdatedAt", transaction,
                    ("$id", id), ("$user", UserId(c)), ("$answers", JsonSerializer.Serialize(request.Answers, Json)), ("$now", Maintenance.Now)); save.ExecuteNonQuery(); transaction.Commit();
            }
            await Notify(hub, new[] { owner, UserId(c) }, "SurveyChanged", id); return Results.Ok();
        });
        // An anonymous answer moves to the owner's PC. Nothing is left here to pair with the list of who has answered.
        api.MapPost("/surveys/{id}/ballots/stored", IResult (string id, SurveyBallotsStored request, HttpContext c) =>
        {
            if (request.Ids is not { Length: <= 1000 }) return Error("응답 번호를 확인하세요.");
            var survey = GetSurvey(store, id, UserId(c));
            if (survey is null || survey.OwnerId != UserId(c)) return Results.NotFound();
            using var connection = store.Open(); using var transaction = connection.BeginTransaction();
            foreach (var ballot in request.Ids) { using var drop = Store.Command(connection, "DELETE FROM SurveyBallots WHERE SurveyId=$id AND Id=$ballot", transaction, ("$id", id), ("$ballot", ballot)); drop.ExecuteNonQuery(); }
            transaction.Commit(); return Results.Ok();
        });
        api.MapPost("/surveys/{id}/close", IResult (string id, HttpContext c) => store.Execute("UPDATE Surveys SET Closed=1 WHERE Id=$id AND OwnerId=$user", ("$id", id), ("$user", UserId(c))) > 0 ? Results.Ok() : Results.NotFound());
        // Who has not answered yet, for the owner to remind. An anonymous survey only knows who voted, never what.
        api.MapGet("/surveys/{id}/pending", IResult (string id, HttpContext c) =>
        {
            var survey = GetSurvey(store, id, UserId(c));
            if (survey is null || survey.OwnerId != UserId(c)) return Results.NotFound();
            return Results.Ok(store.Query("SELECT t.UserId FROM SurveyTargets t JOIN Users u ON u.Id=t.UserId WHERE t.SurveyId=$id AND u.Active=1 AND NOT EXISTS(SELECT 1 FROM SurveyResponses WHERE SurveyId=t.SurveyId AND UserId=t.UserId) AND NOT EXISTS(SELECT 1 FROM SurveyVoters WHERE SurveyId=t.SurveyId AND UserId=t.UserId) ORDER BY u.Name", r => r.GetString(0), ("$id", id)));
        });
        api.MapGet("/surveys/{id}/results", IResult (string id, HttpContext c) =>
        {
            var survey = GetSurvey(store, id, UserId(c));
            if (survey is null || survey.OwnerId != UserId(c)) return Results.NotFound();
            if (survey.Anonymous) return Results.Ok(new { survey.Questions, survey.Anonymous, responses = store.Query("SELECT Id,Answers FROM SurveyBallots WHERE SurveyId=$id ORDER BY Id", r => new { id = r.GetString(0), name = "", department = "", answers = JsonSerializer.Deserialize<string[]>(r.GetString(1), Json), updatedAt = 0L }, ("$id", id)) });
            var responses = store.Query("SELECT u.Id,u.Name,u.Department,r.Answers,r.UpdatedAt FROM SurveyResponses r JOIN Users u ON u.Id=r.UserId WHERE r.SurveyId=$id ORDER BY u.Name", r => new { id = r.GetString(0), name = r.GetString(1), department = r.GetString(2), answers = JsonSerializer.Deserialize<string[]>(r.GetString(3), Json), updatedAt = r.GetInt64(4) }, ("$id", id));
            return Results.Ok(new { survey.Questions, survey.Anonymous, responses });
        });
    }
    sealed record Survey(string Id, string OwnerId, string Title, string Description, SurveyQuestion[] Questions, long Deadline, bool Closed, bool Anonymous, SchoolMessenger.Contracts.MessageFormat? Format);
    static Survey? GetSurvey(Store store, string id, string user) => store.Query("SELECT Id,OwnerId,Title,Description,Questions,Deadline,Closed,Anonymous,Format FROM Surveys s WHERE Id=$id AND (OwnerId=$user OR EXISTS(SELECT 1 FROM SurveyTargets WHERE SurveyId=s.Id AND UserId=$user))",
        r => new Survey(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), JsonSerializer.Deserialize<SurveyQuestion[]>(r.GetString(4), Json)!, r.GetInt64(5), r.GetBoolean(6), r.GetBoolean(7), r.IsDBNull(8) ? null : JsonSerializer.Deserialize<SchoolMessenger.Contracts.MessageFormat>(r.GetString(8), Json)), ("$id", id), ("$user", user)).FirstOrDefault();
    static async Task Notify(IHubContext<MessageHub> hub, IEnumerable<string> users, string name, string id)
    { try { await hub.Clients.Groups(users.Distinct()).SendAsync(name, id); } catch { /* Durable rows are available after reconnection. */ } }
}
