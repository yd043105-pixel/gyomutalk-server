using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using SchoolMessenger.Shared;

namespace SchoolMessenger.Server;

// 특별활동 신청: first come, first served through a personal link served by the school's own Google Apps Script web app.
// The school server is the only side that talks to Google. Google gets random tokens and seats only: each student's
// name rides in their own link after #, which browsers never send to a server, and the page reads it from there.
// The earlier subject selection (수강신청) kept its tables (CourseRounds, CourseLinks, CourseChoices); nothing reads them now.
public static class CourseSelection
{
    // 2: the first-come activity sign-up. Schools paste the script again when this goes up.
    public const int ScriptVersion = 2;
    // Seats maps a grade ("1".."3") to its seats, or "0" to seats shared by every grade of the round.
    public sealed record Activity(string? Id, string? Name, string? Note, Dictionary<string, int>? Seats);
    public sealed record StudentRow(int Grade, int ClassNo, int Number, string Name);
    record Roster(int[]? Grades, StudentRow[]? Students);
    // Opens maps each grade to its opening minute and Closes is the closing minute, both "yyyy-MM-dd HH:mm" in Korea.
    record RoundRequest(string? Title, int[]? Grades, Dictionary<string, string>? Opens, string? Closes, int Max, Activity[]? Activities);
    record Seat(string? StudentId, string? Activity);
    record Connection(string? Url);
    record Paste(string? Text);
    record Many(string[]? StudentIds, string? Activity);
    record Unlock(string? Password);
    // The window asks for the teacher's own password again, so a teacher PC left signed in cannot be used by someone passing by.
    // An unlock lasts while the sign-in is in use and ends after ten idle minutes; it lives in memory, so a restart asks again.
    static readonly ConcurrentDictionary<string, long> Unlocked = new();
    const long IdleLimit = 600_000;
    static string Sid(HttpContext c) => c.User.FindFirstValue("sid") ?? User(c);
    sealed class CourseException(string message, int status = 400) : Exception(message) { public int Status { get; } = status; }
    static readonly HttpClient Google = new() { Timeout = TimeSpan.FromSeconds(90) };
    static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    static readonly Regex ScriptUrl = new(@"^https://script\.google\.com/macros/s/[A-Za-z0-9_-]{20,200}/exec$", RegexOptions.CultureInvariant);
    static readonly Regex ActivityId = new(@"^a[0-9]{1,4}$", RegexOptions.CultureInvariant);
    static readonly TimeSpan Korea = TimeSpan.FromHours(9);
    static string User(HttpContext c) => c.User.FindFirstValue(ClaimTypes.NameIdentifier)!;
    static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    static string Random64(int bytes) => Convert.ToBase64String(RandomNumberGenerator.GetBytes(bytes)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static void Initialize(Store store)
    {
        store.Execute("""
        CREATE TABLE IF NOT EXISTS CourseSettings(Id INTEGER PRIMARY KEY CHECK(Id=1),Secret TEXT NOT NULL,ScriptUrl TEXT NOT NULL DEFAULT '',ScriptVersion INTEGER NOT NULL DEFAULT 0);
        CREATE TABLE IF NOT EXISTS CourseStudents(Id TEXT PRIMARY KEY,Grade INTEGER NOT NULL,ClassNo INTEGER NOT NULL,Number INTEGER NOT NULL,Name TEXT NOT NULL,UNIQUE(Grade,ClassNo,Number));
        CREATE TABLE IF NOT EXISTS ActivityRounds(Id TEXT PRIMARY KEY,Title TEXT NOT NULL,Grades TEXT NOT NULL,Opens TEXT NOT NULL,Closes INTEGER NOT NULL,MaxPicks INTEGER NOT NULL,Activities TEXT NOT NULL,CreatedAt INTEGER NOT NULL,PublishedAt INTEGER,PulledAt INTEGER);
        CREATE TABLE IF NOT EXISTS ActivityLinks(RoundId TEXT NOT NULL REFERENCES ActivityRounds(Id) ON DELETE CASCADE,StudentId TEXT NOT NULL REFERENCES CourseStudents(Id) ON DELETE CASCADE,Token TEXT NOT NULL UNIQUE,PRIMARY KEY(RoundId,StudentId));
        CREATE TABLE IF NOT EXISTS ActivityPicks(RoundId TEXT NOT NULL,StudentId TEXT NOT NULL,ActivityId TEXT NOT NULL,At INTEGER NOT NULL,PRIMARY KEY(RoundId,StudentId,ActivityId),FOREIGN KEY(RoundId,StudentId) REFERENCES ActivityLinks(RoundId,StudentId) ON DELETE CASCADE);
        """);
        store.Execute("INSERT OR IGNORE INTO CourseSettings(Id,Secret) VALUES(1,$secret)", ("$secret", Random64(32)));
        if (!store.Query("PRAGMA table_info(OfficePermissions)", r => r.GetString(1)).Contains("CourseManager"))
            store.Execute("ALTER TABLE OfficePermissions ADD COLUMN CourseManager INTEGER NOT NULL DEFAULT 0");
    }

    // The sign-up duty alone opens this menu; being an administrator does not, since the results name students.
    public static bool Manager(SqliteConnection db, SqliteTransaction? tx, string id)
    {
        using var c = Store.Command(db, "SELECT 1 FROM Users u JOIN OfficePermissions p ON p.UserId=u.Id WHERE u.Id=$id AND u.Active=1 AND p.CourseManager=1", tx, ("$id", id));
        return c.ExecuteScalar() is not null;
    }

    public static void Map(RouteGroupBuilder api, Store store, DeploymentReview review, IConfiguration config, IWebHostEnvironment environment, PasswordHasher<User> hasher)
    {
        bool Enabled() => store.Query("SELECT 1 FROM SchoolFeatures WHERE Name='courses' AND Enabled=0", r => 1).Count == 0;
        // Every route below checks the duty and the switch first and turns its own refusals into a readable answer.
        async Task<IResult> Guard(HttpContext c, Func<Task<object?>> action)
        {
            try
            {
                using (var db = store.Open()) if (!Manager(db, null, User(c))) return Results.Json(new { error = "특별활동 신청 담당 권한이 필요합니다. 관리자에게 요청하세요." }, statusCode: 403);
                if (!Enabled()) return Results.Json(new { error = "관리자가 특별활동 신청 기능을 꺼 두었습니다." }, statusCode: 403);
                var sid = Sid(c); var now = Maintenance.Now;
                if (!Unlocked.TryGetValue(sid, out var last) || now - last > IdleLimit)
                {
                    Unlocked.TryRemove(sid, out _);
                    return Results.Json(new { error = "10분 넘게 쓰지 않아 잠갔습니다. 교무톡 비밀번호를 다시 넣으세요.", locked = true }, statusCode: 423);
                }
                Unlocked[sid] = now;
                var value = await action();
                return value is IResult result ? result : Results.Ok(value ?? new { ok = true });
            }
            catch (CourseException e) { return Results.Json(new { error = e.Message }, statusCode: e.Status); }
            catch (FilePolicyException e) { return Results.Json(new { error = e.Message }, statusCode: e.Status); }
        }
        // A handler taking only HttpContext would be read as a plain RequestDelegate and its result dropped, hence the unused token.
        // The routes are new (activities, not courses), so a program from before the change hides the menu instead of misreading answers.
        api.MapGet("/activities/access", (HttpContext c) => { using var db = store.Open(); return Results.Ok(new { manager = Manager(db, null, User(c)) && Enabled() }); });
        // The teacher's own 교무톡 password opens the window: a forgotten one is reset in the administrator program like any other.
        api.MapPost("/activities/unlock", (Unlock request, HttpContext c) =>
        {
            var user = store.GetUser(User(c));
            if (user is null || !user.Active) return Results.Json(new { error = "다시 로그인하세요." }, statusCode: 401);
            if (user.LockedUntil > Maintenance.Now) return Results.Json(new { error = "비밀번호를 여러 번 틀려 15분 동안 잠겼습니다. 잠시 뒤 다시 하거나, 잊었으면 관리자에게 ‘계정 초기화’를 요청하세요." }, statusCode: 429);
            if (string.IsNullOrEmpty(request.Password) || request.Password.Length > 256 || hasher.VerifyHashedPassword(user, user.PasswordHash, request.Password) == PasswordVerificationResult.Failed)
            {
                // Wrong guesses count with the sign-in ones, so five in a row stop both for 15 minutes.
                store.Execute("UPDATE Users SET FailedAttempts=CASE WHEN LockedUntil>0 THEN 1 ELSE FailedAttempts+1 END, LockedUntil=CASE WHEN LockedUntil=0 AND FailedAttempts+1>=5 THEN $until ELSE 0 END WHERE Id=$id",
                    ("$until", Maintenance.Now + 900_000), ("$id", user.Id));
                Audit(store, c, "activity.unlock.failed", user.Id);
                return Results.Json(new { error = "비밀번호가 맞지 않습니다. 교무톡에 로그인할 때 쓰는 비밀번호입니다." }, statusCode: 400);
            }
            store.Execute("UPDATE Users SET FailedAttempts=0,LockedUntil=0 WHERE Id=$id", ("$id", user.Id));
            Unlocked[Sid(c)] = Maintenance.Now; Audit(store, c, "activity.unlock", user.Id);
            return Results.Ok(new { ok = true });
        }).RequireRateLimiting("credentials");
        api.MapPost("/activities/lock", (HttpContext c) => { Unlocked.TryRemove(Sid(c), out _); return Results.Ok(new { ok = true }); });
        api.MapGet("/activities/setup", (HttpContext c, CancellationToken _) => Guard(c, () =>
        {
            var (url, _, version) = Settings(store);
            var grades = store.Query("SELECT Grade,COUNT(*) FROM CourseStudents GROUP BY Grade ORDER BY Grade", r => new { grade = r.GetInt32(0), count = r.GetInt32(1) });
            return Task.FromResult<object?>(new { connected = url.Length > 0, scriptUrl = url, scriptCurrent = version == ScriptVersion, grades });
        }));
        api.MapGet("/activities/script", (HttpContext c, CancellationToken _) => Guard(c, () => Task.FromResult<object?>(new { code = Script(Settings(store).Secret), version = ScriptVersion })));
        // A new key for when the old one may have leaked: Google refuses the server until the new code is pasted and deployed.
        api.MapPost("/activities/secret", (HttpContext c, CancellationToken _) => Guard(c, () =>
        {
            store.Execute("UPDATE CourseSettings SET Secret=$secret,ScriptVersion=0 WHERE Id=1", ("$secret", Random64(32)));
            Audit(store, c, "activity.secret", "google");
            return Task.FromResult<object?>(new { ok = true });
        }));
        api.MapPost("/activities/connect", (Connection request, HttpContext c) => Guard(c, async () =>
        {
            var url = (request.Url ?? "").Trim();
            // Development checks point at a local stand-in for Google; a school server only accepts the Apps Script address.
            if (!ScriptUrl.IsMatch(url) && !(environment.IsDevelopment() && url == config["Courses:TestScriptUrl"])) throw new CourseException("배포 후 나온 ‘웹 앱 URL’을 그대로 붙여넣으세요. https://script.google.com/macros/s/…/exec 모양입니다.");
            var answer = await Call(store, review, new { action = "ping" }, url);
            var version = answer.TryGetProperty("version", out var v) && v.TryGetInt32(out var n) ? n : 0;
            store.Execute("UPDATE CourseSettings SET ScriptUrl=$url,ScriptVersion=$version WHERE Id=1", ("$url", url), ("$version", version));
            Audit(store, c, "activity.connect", "google");
            return new { ok = true, scriptCurrent = version == ScriptVersion };
        }));

        api.MapGet("/activities/students", (HttpContext c, CancellationToken _) => Guard(c, () => Task.FromResult<object?>(Students(store))));
        // Reading only shows what a file holds; nothing is saved until the teacher confirms with /import.
        api.MapPost("/activities/students/read", (HttpContext c, CancellationToken _) => Guard(c, async () =>
        {
            if (c.Request.HasFormContentType)
            {
                var form = await c.Request.ReadFormAsync(c.RequestAborted); var file = form.Files.GetFile("file");
                if (file is null || form.Files.Count != 1 || file.Length is < 1 or > 10_485_760) throw new CourseException("명단 파일은 10MB 이하 하나를 올려 주세요.", 413);
                var name = FilePolicy.Name(file.FileName); var extension = Path.GetExtension(name).ToLowerInvariant();
                if (extension is ".xls") throw new CourseException("옛 엑셀(.xls)은 읽지 못합니다. 엑셀에서 ‘다른 이름으로 저장 → Excel 통합 문서(.xlsx)’로 바꾸거나, 명단을 복사해 붙여넣으세요.");
                if (extension is not (".xlsx" or ".csv")) throw new CourseException("나이스에서 받은 .xlsx 또는 .csv 파일을 올려 주세요.");
                var path = Path.Combine(store.Root, "roster-" + Guid.NewGuid().ToString("N") + extension);
                try
                {
                    await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) await file.CopyToAsync(output, c.RequestAborted);
                    await FilePolicy.Scan(path, name, environment.IsDevelopment(), config["School:ScannerPath"], c.RequestAborted);
                    return RosterReader.Read(extension == ".csv" ? [RosterReader.Csv(await File.ReadAllBytesAsync(path))] : TimetableWorkbook.Sheets(path).Select(RosterReader.Rows));
                }
                finally { try { File.Delete(path); } catch (IOException) { } }
            }
            var paste = await c.Request.ReadFromJsonAsync<Paste>(Web, c.RequestAborted);
            if (paste?.Text is not { Length: > 0 and <= 500_000 } text) throw new CourseException("엑셀에서 명단을 머리글(학년·반·번호·성명)까지 복사해 붙여넣으세요.");
            return RosterReader.Read([RosterReader.Text(text)]);
        }));
        api.MapPost("/activities/students/import", (Roster request, HttpContext c) => Guard(c, async () =>
        {
            var rows = request.Students ?? []; var grades = (request.Grades ?? []).Distinct().ToArray();
            if (rows.Length is 0 or > 3000 || grades.Length == 0 || rows.Any(r => !grades.Contains(r.Grade) || !Valid(r)) || rows.DistinctBy(r => (r.Grade, r.ClassNo, r.Number)).Count() != rows.Length)
                throw new CourseException("명단의 학년·반·번호·이름을 확인하세요. 같은 번호가 두 번 있으면 넣을 수 없습니다.");
            using var db = store.Open(); using var tx = db.BeginTransaction(deferred: false);
            var existing = new List<(string Id, StudentRow Row)>();
            foreach (var grade in grades)
            {
                using var q = Store.Command(db, "SELECT Id,Grade,ClassNo,Number,Name FROM CourseStudents WHERE Grade=$g", tx, ("$g", grade));
                using var r = q.ExecuteReader(); while (r.Read()) existing.Add((r.GetString(0), new(r.GetInt32(1), r.GetInt32(2), r.GetInt32(3), r.GetString(4))));
            }
            var incoming = rows.Select(r => r with { Name = r.Name.Trim() }).ToHashSet();
            // A student found again with the same class, number and name keeps their links and seats.
            foreach (var gone in existing.Where(e => !incoming.Contains(e.Row))) { using var d = Store.Command(db, "DELETE FROM CourseStudents WHERE Id=$id", tx, ("$id", gone.Id)); d.ExecuteNonQuery(); }
            var kept = existing.Select(e => e.Row).ToHashSet();
            foreach (var row in incoming.Where(r => !kept.Contains(r))) Insert(db, tx, row);
            StaffAccounts.Audit(db, tx, User(c), "activity.roster", string.Join(",", grades)); tx.Commit();
            var result = new { ok = true, added = incoming.Count(r => !kept.Contains(r)), removed = existing.Count(e => !incoming.Contains(e.Row)) };
            await Resync(store, review, grades);
            return result;
        }));
        api.MapPost("/activities/students", (StudentRow request, HttpContext c) => Guard(c, async () =>
        {
            var row = request with { Name = (request.Name ?? "").Trim() };
            if (!Valid(row)) throw new CourseException("학년(1~3)·반·번호·이름을 확인하세요.");
            using var db = store.Open(); using var tx = db.BeginTransaction(deferred: false);
            try { Insert(db, tx, row); } catch (SqliteException e) when (e.SqliteErrorCode == 19) { throw new CourseException($"{row.Grade}학년 {row.ClassNo}반 {row.Number}번 학생이 이미 있습니다.", 409); }
            StaffAccounts.Audit(db, tx, User(c), "activity.student.add", $"{row.Grade}-{row.ClassNo}-{row.Number}"); tx.Commit();
            await Resync(store, review, [row.Grade]);
            return null;
        }));
        // Class, number and name live only here and in the student's own link, so they change without Google. A new grade
        // drops the student's seats (Google keeps a seat only for the grade it was taken in) and is sent to Google again.
        api.MapPost("/activities/students/{id}", (string id, StudentRow request, HttpContext c) => Guard(c, async () =>
        {
            var row = request with { Name = (request.Name ?? "").Trim() };
            if (!Valid(row)) throw new CourseException("학년(1~3)·반·번호·이름을 확인하세요.");
            var old = store.Query("SELECT Grade FROM CourseStudents WHERE Id=$id", r => r.GetInt32(0), ("$id", id));
            if (old.Count == 0) throw new CourseException("이미 지워진 학생입니다. 화면을 새로 고치세요.", 404);
            using (var db = store.Open())
            {
                using var tx = db.BeginTransaction(deferred: false);
                try { using var u = Store.Command(db, "UPDATE CourseStudents SET Grade=$g,ClassNo=$c,Number=$n,Name=$name WHERE Id=$id", tx, ("$g", row.Grade), ("$c", row.ClassNo), ("$n", row.Number), ("$name", row.Name), ("$id", id)); u.ExecuteNonQuery(); }
                catch (SqliteException e) when (e.SqliteErrorCode == 19) { throw new CourseException($"{row.Grade}학년 {row.ClassNo}반 {row.Number}번 학생이 이미 있습니다.", 409); }
                if (old[0] != row.Grade)
                {
                    using (var p = Store.Command(db, "DELETE FROM ActivityPicks WHERE StudentId=$id", tx, ("$id", id))) p.ExecuteNonQuery();
                    // A link stays only in rounds open to the new grade too; the rest stop working once Google gets the new list.
                    foreach (var round in Rounds(store).Where(r => !r.Grades.Contains(row.Grade)))
                        using (var l = Store.Command(db, "DELETE FROM ActivityLinks WHERE StudentId=$id AND RoundId=$r", tx, ("$id", id), ("$r", round.Id))) l.ExecuteNonQuery();
                }
                StaffAccounts.Audit(db, tx, User(c), "activity.student.edit", $"{row.Grade}-{row.ClassNo}-{row.Number}"); tx.Commit();
            }
            if (old[0] != row.Grade) await Resync(store, review, [old[0], row.Grade]);
            return new { ok = true, gradeChanged = old[0] != row.Grade };
        }));
        api.MapPost("/activities/students/{id}/delete", (string id, HttpContext c) => Guard(c, async () =>
        {
            var grade = store.Query("SELECT Grade FROM CourseStudents WHERE Id=$id", r => r.GetInt32(0), ("$id", id));
            using var db = store.Open(); using var tx = db.BeginTransaction(deferred: false);
            using (var d = Store.Command(db, "DELETE FROM CourseStudents WHERE Id=$id", tx, ("$id", id))) if (d.ExecuteNonQuery() != 1) throw new CourseException("이미 지워진 학생입니다.", 404);
            StaffAccounts.Audit(db, tx, User(c), "activity.student.delete", id); tx.Commit();
            await Resync(store, review, [.. grade]);
            return null;
        }));

        api.MapGet("/activities/rounds", (HttpContext c, CancellationToken _) => Guard(c, () => Task.FromResult<object?>(Rounds(store).Select(r => new
        {
            id = r.Id, title = r.Title, grades = r.Grades, opens = r.Opens, closes = r.Closes, max = r.Max, publishedAt = r.PublishedAt, pulledAt = r.PulledAt,
            students = store.Query($"SELECT COUNT(*) FROM CourseStudents WHERE Grade IN ({string.Join(",", r.Grades)})", q => q.GetInt32(0))[0],
            signed = store.Query("SELECT COUNT(DISTINCT StudentId) FROM ActivityPicks WHERE RoundId=$id", q => q.GetInt32(0), ("$id", r.Id))[0],
            seats = r.Activities.Sum(a => a.Seats!.Values.Sum()),
        }).ToArray())));
        api.MapPost("/activities/rounds", (RoundRequest request, HttpContext c) => Guard(c, () => SaveRound(store, review, c, request, null)));
        api.MapPost("/activities/rounds/{id}", (string id, RoundRequest request, HttpContext c) => Guard(c, () => SaveRound(store, review, c, request, id)));
        api.MapPost("/activities/rounds/{id}/delete", (string id, HttpContext c) => Guard(c, async () =>
        {
            var round = Round(store, id);
            // Taking the round off Google first means no link keeps working for a round that is gone here.
            if (round.PublishedAt is not null) await Call(store, review, new { action = "remove", round = id });
            store.Execute("DELETE FROM ActivityRounds WHERE Id=$id", ("$id", id)); Audit(store, c, "activity.round.delete", id);
            return null;
        }));
        api.MapPost("/activities/rounds/{id}/publish", (string id, HttpContext c) => Guard(c, async () =>
        {
            var count = await Publish(store, review, id); Audit(store, c, "activity.round.publish", id);
            return new { ok = true, students = count };
        }));
        api.MapPost("/activities/rounds/{id}/refresh", (string id, HttpContext c) => Guard(c, async () => { await Pull(store, review, id); return Summary(store, id); }));
        api.MapGet("/activities/rounds/{id}/results", (string id, HttpContext c) => Guard(c, () => Task.FromResult<object?>(Summary(store, id))));
        // The duty teacher puts a student in (a returning member, a special case) or takes one out; the seat counts like any other.
        api.MapPost("/activities/rounds/{id}/add", (string id, Seat request, HttpContext c) => Guard(c, () => Teacher(store, review, c, id, request, true)));
        // Several students not yet signed up go into one activity at once; all of them or none, so seats never half fill.
        api.MapPost("/activities/rounds/{id}/add-many", (string id, Many request, HttpContext c) => Guard(c, async () =>
        {
            var round = Round(store, id);
            if (round.PublishedAt is null) throw new CourseException("먼저 ‘학생 링크 만들기’를 누르세요.");
            var ids = (request.StudentIds ?? []).Distinct().ToArray();
            if (ids.Length is 0 or > 500) throw new CourseException("넣을 학생을 1~500명 고르세요.");
            if (round.Activities.All(a => a.Id != request.Activity)) throw new CourseException("없는 활동입니다. 화면을 새로 고치세요.", 404);
            var tokens = store.Query("SELECT StudentId,Token FROM ActivityLinks WHERE RoundId=$r", r => (Student: r.GetString(0), Token: r.GetString(1)), ("$r", id)).ToDictionary(t => t.Student, t => t.Token);
            if (ids.Any(s => !tokens.ContainsKey(s))) throw new CourseException("이 신청에 링크가 없는 학생이 있습니다. ‘링크 다시 보내기’를 누른 뒤 다시 하세요.");
            await Call(store, review, new { action = "add", round = id, tokens = ids.Select(s => tokens[s]).ToArray(), act = request.Activity });
            await Pull(store, review, id);
            Audit(store, c, "activity.seat.add-many", $"{id}:{ids.Length}");
            return Summary(store, id);
        }));
        api.MapPost("/activities/rounds/{id}/drop", (string id, Seat request, HttpContext c) => Guard(c, () => Teacher(store, review, c, id, request, false)));
        // 폐강: the activity leaves the round with every seat in it, so its students can pick another before the deadline.
        api.MapPost("/activities/rounds/{id}/cancel", (string id, Seat request, HttpContext c) => Guard(c, async () =>
        {
            var round = Round(store, id);
            var left = round.Activities.Where(a => a.Id != request.Activity).ToArray();
            if (left.Length == round.Activities.Length) throw new CourseException("없는 활동입니다. 화면을 새로 고치세요.", 404);
            if (left.Length == 0) throw new CourseException("남은 활동이 없게 됩니다. 신청 자체를 지우세요.");
            void Save(Activity[] activities) => store.Execute("UPDATE ActivityRounds SET Activities=$a WHERE Id=$id", ("$a", JsonSerializer.Serialize(activities, Web)), ("$id", id));
            Save(left);
            if (round.PublishedAt is not null)
            {
                try { await Publish(store, review, id); } catch { Save(round.Activities); throw; }
                await Pull(store, review, id);
            }
            Audit(store, c, "activity.cancel", id + ":" + request.Activity);
            return Summary(store, id);
        }));
        api.MapGet("/activities/rounds/{id}/links",(string id, HttpContext c) => Guard(c, () =>
        {
            var url = Settings(store).Url;
            return Task.FromResult<object?>(store.Query("SELECT s.Grade,s.ClassNo,s.Number,s.Name,l.Token FROM ActivityLinks l JOIN CourseStudents s ON s.Id=l.StudentId WHERE l.RoundId=$id ORDER BY s.Grade,s.ClassNo,s.Number",
                r => new { grade = r.GetInt32(0), classNo = r.GetInt32(1), number = r.GetInt32(2), name = r.GetString(3), link = Link(url, id, r.GetString(4), r.GetInt32(0), r.GetInt32(1), r.GetInt32(2), r.GetString(3)) }, ("$id", id)));
        }));
    }

    static void Audit(Store store, HttpContext c, string action, string resource)
    {
        using var db = store.Open(); using var tx = db.BeginTransaction(); StaffAccounts.Audit(db, tx, User(c), action, resource); tx.Commit();
    }
    static bool Valid(StudentRow r) => r.Grade is >= 1 and <= 3 && r.ClassNo is >= 1 and <= 30 && r.Number is >= 1 and <= 99 && !string.IsNullOrWhiteSpace(r.Name) && r.Name.Trim().Length <= 40 && !r.Name.Any(char.IsControl);
    static void Insert(SqliteConnection db, SqliteTransaction tx, StudentRow row)
    {
        using var add = Store.Command(db, "INSERT INTO CourseStudents VALUES($id,$g,$c,$n,$name)", tx, ("$id", Guid.NewGuid().ToString("N")), ("$g", row.Grade), ("$c", row.ClassNo), ("$n", row.Number), ("$name", row.Name));
        add.ExecuteNonQuery();
    }
    static object Students(Store store) => store.Query("SELECT Id,Grade,ClassNo,Number,Name FROM CourseStudents ORDER BY Grade,ClassNo,Number",
        r => new { id = r.GetString(0), grade = r.GetInt32(1), classNo = r.GetInt32(2), number = r.GetInt32(3), name = r.GetString(4) });
    static (string Url, string Secret, int Version) Settings(Store store) =>
        store.Query("SELECT ScriptUrl,Secret,ScriptVersion FROM CourseSettings WHERE Id=1", r => (r.GetString(0), r.GetString(1), r.GetInt32(2)))[0];
    public static string Script(string secret)
    {
        using var stream = typeof(CourseSelection).Assembly.GetManifestResourceStream("CourseScript.gs")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Replace("__SECRET__", secret).Replace("__VERSION__", ScriptVersion.ToString(CultureInfo.InvariantCulture));
    }

    sealed record RoundRow(string Id, string Title, int[] Grades, Dictionary<string, long> Opens, long Closes, int Max, Activity[] Activities, long? PublishedAt, long? PulledAt);
    const string RoundColumns = "Id,Title,Grades,Opens,Closes,MaxPicks,Activities,PublishedAt,PulledAt";
    static RoundRow Read(SqliteDataReader r) => new(r.GetString(0), r.GetString(1), JsonSerializer.Deserialize<int[]>(r.GetString(2))!, JsonSerializer.Deserialize<Dictionary<string, long>>(r.GetString(3))!,
        r.GetInt64(4), r.GetInt32(5), JsonSerializer.Deserialize<Activity[]>(r.GetString(6), Web)!, r.IsDBNull(7) ? null : r.GetInt64(7), r.IsDBNull(8) ? null : r.GetInt64(8));
    static List<RoundRow> Rounds(Store store) => store.Query($"SELECT {RoundColumns} FROM ActivityRounds ORDER BY CreatedAt DESC", Read);
    static RoundRow Round(Store store, string id) => store.Query($"SELECT {RoundColumns} FROM ActivityRounds WHERE Id=$id", Read, ("$id", id)).FirstOrDefault()
        ?? throw new CourseException("지워졌거나 없는 신청입니다.", 404);
    static long Minute(string? text, string what) =>
        DateTime.TryParseExact(text, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? new DateTimeOffset(at, Korea).ToUnixTimeMilliseconds() : throw new CourseException(what + "을 고르세요.");
    static string Clock(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).ToOffset(Korea).ToString("M월 d일 HH:mm", CultureInfo.GetCultureInfo("ko-KR"));
    // What Google keeps of a round: the rule for every seat, nothing about students.
    static object Wire(RoundRow r) => new { id = r.Id, title = r.Title, opens = r.Opens, closes = r.Closes, max = r.Max, acts = r.Activities.Select(a => new { id = a.Id, name = a.Name, note = a.Note ?? "", seats = a.Seats }) };

    static async Task<object?> SaveRound(Store store, DeploymentReview review, HttpContext c, RoundRequest request, string? id)
    {
        var title = (request.Title ?? "").Trim();
        if (title.Length is 0 or > 80) throw new CourseException("신청 이름을 80자 안으로 적으세요.");
        var grades = (request.Grades ?? []).Distinct().Order().ToArray();
        if (grades.Length == 0 || grades.Any(g => g is < 1 or > 3)) throw new CourseException("신청하는 학년을 고르세요.");
        var opens = grades.ToDictionary(g => g.ToString(CultureInfo.InvariantCulture), g => Minute(request.Opens?.GetValueOrDefault(g.ToString(CultureInfo.InvariantCulture)), $"{g}학년 시작 시각"));
        var closes = Minute(request.Closes, "마감 시각");
        if (opens.Values.Any(o => o >= closes)) throw new CourseException("마감 시각은 시작 시각보다 뒤여야 합니다.");
        if (request.Max is < 1 or > 10) throw new CourseException("한 학생이 신청할 수 있는 개수는 1~10개입니다.");
        var prior = id is null ? null : Round(store, id);
        var used = (prior?.Activities ?? []).Select(a => a.Id!).ToHashSet();
        var next = used.Select(x => int.Parse(x[1..], CultureInfo.InvariantCulture)).DefaultIfEmpty(0).Max();
        var activities = new List<Activity>();
        foreach (var a in request.Activities ?? [])
        {
            var name = (a.Name ?? "").Trim(); var note = (a.Note ?? "").Trim();
            if (name.Length is 0 or > 40 || name.Any(char.IsControl)) throw new CourseException("활동 이름을 40자 안으로 적으세요.");
            if (note.Length > 60 || note.Any(char.IsControl)) throw new CourseException($"{name}: 설명은 60자 안으로 적으세요.");
            // Either one number shared by every grade ("0"), or one per grade of the round.
            var seats = a.Seats ?? [];
            var split = !seats.ContainsKey("0");
            var clean = split ? grades.ToDictionary(g => g.ToString(CultureInfo.InvariantCulture), g => seats.GetValueOrDefault(g.ToString(CultureInfo.InvariantCulture))) : new Dictionary<string, int> { ["0"] = seats["0"] };
            if (clean.Values.Any(n => n is < 0 or > 999) || clean.Values.Sum() == 0) throw new CourseException($"{name}: 정원을 1~999명으로 적으세요." + (split ? " 학년마다 나눌 때는 받지 않는 학년만 0으로 둡니다." : ""));
            var kept = a.Id is { } given && ActivityId.IsMatch(given) && used.Contains(given) && activities.All(x => x.Id != given) ? given : "a" + (++next).ToString(CultureInfo.InvariantCulture);
            activities.Add(new Activity(kept, name, note.Length == 0 ? null : note, clean));
        }
        if (activities.Count is 0 or > 50) throw new CourseException("활동을 1~50개 넣으세요.");
        if (activities.Select(a => a.Name).Distinct().Count() != activities.Count) throw new CourseException("활동 이름이 겹칩니다.");
        var row = new RoundRow(id ?? Guid.NewGuid().ToString("N"), title, grades, opens, closes, request.Max, [.. activities], prior?.PublishedAt, prior?.PulledAt);
        // Google keeps a round in one value of at most 9KB.
        if (Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(Wire(row), Web)) > 8000) throw new CourseException("활동이 너무 많거나 설명이 깁니다. 설명을 줄이거나 신청을 둘로 나누세요.");
        if (prior?.PublishedAt is not null)
        {
            // Seats already taken decide what may change: the latest seats are fetched first so the check is against Google, not an old copy.
            await Pull(store, review, prior.Id);
            var taken = store.Query("SELECT p.ActivityId,s.Grade,COUNT(*) FROM ActivityPicks p JOIN CourseStudents s ON s.Id=p.StudentId WHERE p.RoundId=$id GROUP BY p.ActivityId,s.Grade", r => (Act: r.GetString(0), Grade: r.GetInt32(1), Count: r.GetInt32(2)), ("$id", prior.Id));
            foreach (var group in taken.GroupBy(t => t.Act))
            {
                var name = prior.Activities.First(a => a.Id == group.Key).Name;
                var now = activities.FirstOrDefault(a => a.Id == group.Key) ?? throw new CourseException($"{name}에 이미 신청한 학생이 있어 뺄 수 없습니다. 학생을 먼저 빼거나 정원만 바꾸세요.", 409);
                foreach (var t in group.Where(t => !grades.Contains(t.Grade))) throw new CourseException($"{t.Grade}학년 학생이 이미 신청해 {t.Grade}학년을 뺄 수 없습니다.", 409);
                if (now.Seats!.TryGetValue("0", out var shared) ? shared < group.Sum(t => t.Count) : group.Any(t => now.Seats.GetValueOrDefault(t.Grade.ToString(CultureInfo.InvariantCulture)) < t.Count))
                    throw new CourseException($"{now.Name}: 이미 신청한 학생 수보다 정원을 줄일 수 없습니다.", 409);
            }
        }
        var values = new (string, object?)[] { ("$id", row.Id), ("$t", title), ("$g", JsonSerializer.Serialize(grades)), ("$o", JsonSerializer.Serialize(opens)), ("$c", closes), ("$m", request.Max), ("$a", JsonSerializer.Serialize(row.Activities, Web)), ("$now", Now) };
        if (prior is null) store.Execute("INSERT INTO ActivityRounds(Id,Title,Grades,Opens,Closes,MaxPicks,Activities,CreatedAt) VALUES($id,$t,$g,$o,$c,$m,$a,$now)", values);
        else store.Execute("UPDATE ActivityRounds SET Title=$t,Grades=$g,Opens=$o,Closes=$c,MaxPicks=$m,Activities=$a WHERE Id=$id", values);
        if (prior?.PublishedAt is not null) await Publish(store, review, row.Id);
        Audit(store, c, "activity.round.save", row.Id);
        return new { id = row.Id };
    }

    // Every student of the round's grades gets a link once; sending again keeps the links already handed out.
    // A roster change reaches the links already sent, so a student taken off loses their link and seat on Google too.
    static async Task Resync(Store store, DeploymentReview review, int[] grades)
    {
        foreach (var round in Rounds(store).Where(r => r.PublishedAt is not null && r.Grades.Intersect(grades).Any()))
        {
            if (store.Query($"SELECT 1 FROM CourseStudents WHERE Grade IN ({string.Join(",", round.Grades)}) LIMIT 1", r => 1).Count > 0) { await Publish(store, review, round.Id); continue; }
            await Call(store, review, new { action = "remove", round = round.Id });
            store.Execute("UPDATE ActivityRounds SET PublishedAt=NULL WHERE Id=$id", ("$id", round.Id));
        }
    }
    static async Task<int> Publish(Store store, DeploymentReview review, string id)
    {
        var round = Round(store, id);
        var students = store.Query($"SELECT Id,Grade FROM CourseStudents WHERE Grade IN ({string.Join(",", round.Grades)})", r => (Id: r.GetString(0), Grade: r.GetInt32(1)));
        if (students.Count == 0) throw new CourseException($"{string.Join("·", round.Grades)}학년 학생 명단이 없습니다. ‘학생 명단’에서 먼저 올리세요.");
        foreach (var s in students) store.Execute("INSERT OR IGNORE INTO ActivityLinks VALUES($r,$s,$t)", ("$r", id), ("$s", s.Id), ("$t", Random64(16)));
        var pairs = store.Query($"SELECT l.Token,s.Grade FROM ActivityLinks l JOIN CourseStudents s ON s.Id=l.StudentId WHERE l.RoundId=$r AND s.Grade IN ({string.Join(",", round.Grades)})", r => new object[] { r.GetString(0), r.GetInt32(1) }, ("$r", id));
        await Call(store, review, new { action = "publish", round = Wire(round), students = pairs });
        store.Execute("UPDATE ActivityRounds SET PublishedAt=$now WHERE Id=$id", ("$now", Now), ("$id", id));
        // Links of a grade taken off the round stay here unused; Google no longer knows them.
        store.Execute($"DELETE FROM ActivityPicks WHERE RoundId=$r AND StudentId IN (SELECT Id FROM CourseStudents WHERE Grade NOT IN ({string.Join(",", round.Grades)}))", ("$r", id));
        return students.Count;
    }
    // Plain UTF-8 keeps Korean names short in the link; the text is base64 so nothing here reaches HTML unescaped.
    static readonly JsonSerializerOptions LinkJson = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    // What the student page shows at the top; it lives only in the link.
    static string Link(string url, string round, string token, int grade, int classNo, int number, string name) =>
        url + "?r=" + round + "&t=" + token + "#" + Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { n = name, g = grade, c = classNo, no = number }, LinkJson))).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    // Google returns every seat of the round; the server keeps only those it can tie to a student and an activity of that grade.
    static async Task Pull(Store store, DeploymentReview review, string id)
    {
        var round = Round(store, id);
        if (round.PublishedAt is null) throw new CourseException("아직 학생 링크를 보내지 않았습니다.");
        var answer = await Call(store, review, new { action = "results", round = id });
        if (!answer.TryGetProperty("picks", out var picks) || picks.ValueKind != JsonValueKind.Array) throw new CourseException("구글 스크립트의 답을 읽지 못했습니다.", 502);
        var tokens = store.Query("SELECT l.Token,l.StudentId,s.Grade FROM ActivityLinks l JOIN CourseStudents s ON s.Id=l.StudentId WHERE l.RoundId=$r", r => (Token: r.GetString(0), Student: r.GetString(1), Grade: r.GetInt32(2)), ("$r", id)).ToDictionary(t => t.Token);
        using var db = store.Open(); using var tx = db.BeginTransaction(deferred: false);
        using (var clear = Store.Command(db, "DELETE FROM ActivityPicks WHERE RoundId=$r", tx, ("$r", id))) clear.ExecuteNonQuery();
        foreach (var row in picks.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() != 3 || row[0].ValueKind != JsonValueKind.String || row[1].ValueKind != JsonValueKind.String || !row[2].TryGetInt64(out var at)) continue;
            if (!tokens.TryGetValue(row[0].GetString()!, out var who) || round.Activities.FirstOrDefault(a => a.Id == row[1].GetString()) is not { } act || Seats(act, who.Grade) <= 0) continue;
            using var save = Store.Command(db, "INSERT OR IGNORE INTO ActivityPicks VALUES($r,$s,$a,$at)", tx, ("$r", id), ("$s", who.Student), ("$a", act.Id), ("$at", at));
            save.ExecuteNonQuery();
        }
        using (var mark = Store.Command(db, "UPDATE ActivityRounds SET PulledAt=$now WHERE Id=$id", tx, ("$now", Now), ("$id", id))) mark.ExecuteNonQuery();
        tx.Commit();
    }
    static int Seats(Activity a, int grade) => a.Seats!.TryGetValue("0", out var shared) ? shared : a.Seats.GetValueOrDefault(grade.ToString(CultureInfo.InvariantCulture));

    static async Task<object?> Teacher(Store store, DeploymentReview review, HttpContext c, string id, Seat request, bool add)
    {
        var round = Round(store, id);
        if (round.PublishedAt is null) throw new CourseException("먼저 ‘학생 링크 만들기’를 누르세요.");
        var token = store.Query("SELECT Token FROM ActivityLinks WHERE RoundId=$r AND StudentId=$s", r => r.GetString(0), ("$r", id), ("$s", request.StudentId ?? "")).FirstOrDefault() ?? throw new CourseException("이 신청에 없는 학생입니다. ‘링크 다시 보내기’를 누른 뒤 다시 하세요.", 404);
        if (round.Activities.All(a => a.Id != request.Activity)) throw new CourseException("없는 활동입니다. 화면을 새로 고치세요.", 404);
        await Call(store, review, new { action = add ? "add" : "drop", round = id, token, act = request.Activity });
        await Pull(store, review, id);
        Audit(store, c, add ? "activity.seat.add" : "activity.seat.drop", id);
        return Summary(store, id);
    }

    static object Summary(Store store, string id)
    {
        var round = Round(store, id);
        var picks = store.Query("SELECT StudentId,ActivityId,At FROM ActivityPicks WHERE RoundId=$r ORDER BY At", r => (Student: r.GetString(0), Act: r.GetString(1), At: r.GetInt64(2)), ("$r", id));
        var students = store.Query($"SELECT s.Id,s.Grade,s.ClassNo,s.Number,s.Name,l.Token IS NOT NULL FROM CourseStudents s LEFT JOIN ActivityLinks l ON l.StudentId=s.Id AND l.RoundId=$r WHERE s.Grade IN ({string.Join(",", round.Grades)}) ORDER BY s.Grade,s.ClassNo,s.Number",
            r => (Id: r.GetString(0), Grade: r.GetInt32(1), ClassNo: r.GetInt32(2), Number: r.GetInt32(3), Name: r.GetString(4), Linked: r.GetBoolean(5)), ("$r", id));
        var byStudent = picks.ToLookup(p => p.Student);
        return new
        {
            round = new { id = round.Id, title = round.Title, grades = round.Grades, opens = round.Opens, closes = round.Closes, max = round.Max, activities = round.Activities, publishedAt = round.PublishedAt, pulledAt = round.PulledAt },
            students = students.Select(s => new { id = s.Id, grade = s.Grade, classNo = s.ClassNo, number = s.Number, name = s.Name, linked = s.Linked, picks = byStudent[s.Id].Select(p => new { activity = p.Act, at = p.At }) })
        };
    }

    static async Task<JsonElement> Call(Store store, DeploymentReview review, object request, string? url = null)
    {
        var (saved, secret, _) = Settings(store); url ??= saved;
        if (url.Length == 0) throw new CourseException("먼저 ‘구글 연결’을 마치세요.", 409);
        try { review.Demand("course-selection", "script.google.com", 443); review.Demand("course-selection", "script.googleusercontent.com", 443); }
        catch (InvalidOperationException) { throw new CourseException("학교 보안 도입 검토 기록에 특별활동 신청 연결(script.google.com, script.googleusercontent.com)이 없습니다. 기록에 추가한 뒤 다시 시도하세요.", 409); }
        var body = JsonSerializer.SerializeToNode(request, Web)!.AsObject(); body["secret"] = secret;
        string text;
        try
        {
            // Apps Script answers a POST with a redirect to the result, which the client follows as a GET.
            using var response = await Google.PostAsync(url, new StringContent(body.ToJsonString(), Encoding.UTF8, "text/plain"));
            text = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode) throw new CourseException($"구글이 요청을 받지 않았습니다({(int)response.StatusCode}). 배포를 다시 확인하세요.", 502);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { throw new CourseException("구글에 연결하지 못했습니다. 학교 서버 PC의 인터넷 연결을 확인하고 다시 누르세요.", 502); }
        JsonElement json;
        try { json = JsonDocument.Parse(text).RootElement.Clone(); }
        catch (JsonException) { throw new CourseException("구글 스크립트가 답하지 않습니다. 배포할 때 ‘실행: 나’, ‘액세스 권한: 모든 사용자’를 골랐는지 확인하세요.", 502); }
        if (json.ValueKind != JsonValueKind.Object) throw new CourseException("구글 스크립트의 답을 읽지 못했습니다.", 502);
        if (json.TryGetProperty("error", out var error)) throw new CourseException(error.GetString() is { } m && m.Contains("알 수 없는 요청") ? "구글 스크립트가 옛 버전입니다. ‘구글 연결’에서 코드를 다시 복사해 붙여넣고 새 버전으로 배포하세요." : "구글 스크립트: " + error.GetString(), 502);
        return json;
    }
}

// Reads a student list from NEIS exports or pasted rows: a header row naming 학년·반·번호·성명 (or 학번) and the rows under it.
public static class RosterReader
{
    public sealed record Result(CourseSelection.StudentRow[] Students, int Skipped, string Columns);
    static string Clean(string s) => Regex.Replace(s ?? "", @"\s+", "");
    static int Digits(string s) { var m = Regex.Match(s ?? "", @"\d+"); return m.Success && m.Value.Length <= 3 ? int.Parse(m.Value, CultureInfo.InvariantCulture) : 0; }
    public static List<string[]> Rows(TimetableWorkbook.Sheet sheet)
    {
        if (sheet.Values.Count == 0) return [];
        var rows = sheet.Values.Keys.Max(k => k.Row); var cols = Math.Min(sheet.Values.Keys.Max(k => k.Col), 60);
        return Enumerable.Range(1, rows).Select(r => Enumerable.Range(1, cols).Select(c => sheet.Get(r, c)).ToArray()).ToList();
    }
    public static List<string[]> Text(string text)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var tabs = lines.Any(l => l.Contains('\t'));
        return tabs ? lines.Select(l => l.Split('\t')).ToList() : Csv(Encoding.UTF8.GetBytes(text));
    }
    public static List<string[]> Csv(byte[] bytes)
    {
        string text;
        try { text = new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException) { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); text = Encoding.GetEncoding(949).GetString(bytes); }
        var rows = new List<string[]>(); var row = new List<string>(); var cell = new StringBuilder(); var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (quoted) { if (ch == '"' && i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; } else if (ch == '"') quoted = false; else cell.Append(ch); continue; }
            if (ch == '"') quoted = true;
            else if (ch == ',') { row.Add(cell.ToString()); cell.Clear(); }
            else if (ch is '\n' or '\r') { if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++; row.Add(cell.ToString()); cell.Clear(); rows.Add([.. row]); row.Clear(); }
            else if (ch != '﻿') cell.Append(ch);
        }
        if (cell.Length > 0 || row.Count > 0) { row.Add(cell.ToString()); rows.Add([.. row]); }
        return rows;
    }
    public static Result Read(IEnumerable<List<string[]>> sheets)
    {
        foreach (var rows in sheets)
        {
            for (var h = 0; h < Math.Min(rows.Count, 40); h++)
            {
                var head = rows[h].Select(Clean).ToArray();
                int Find(params string[] names) => Array.FindIndex(head, c => names.Contains(c));
                var name = Find("성명", "이름", "학생명", "학생성명", "학생이름"); if (name < 0) continue;
                var grade = Find("학년"); var room = Find("반", "학급"); var number = Find("번호", "번", "출석번호"); var id = Find("학번");
                // Some NEIS lists print the grade only in the title above the table.
                var titleGrade = Enumerable.Range(0, h).SelectMany(r => rows[r]).Select(c => Regex.Match(c ?? "", @"([1-3])\s*학년")).FirstOrDefault(m => m.Success) is { } t ? int.Parse(t.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
                if (!(room >= 0 && number >= 0 && (grade >= 0 || titleGrade > 0)) && id < 0) continue;
                var found = new List<CourseSelection.StudentRow>(); var skipped = 0;
                foreach (var cells in rows.Skip(h + 1))
                {
                    string At(int i) => i >= 0 && i < cells.Length ? (cells[i] ?? "").Trim() : "";
                    if (cells.All(c => string.IsNullOrWhiteSpace(c))) continue;
                    var studentName = At(name);
                    int g, c, n;
                    if (room >= 0 && number >= 0 && (grade >= 0 || titleGrade > 0)) { g = grade >= 0 ? Digits(At(grade)) : titleGrade; c = Digits(At(room)); n = Digits(At(number)); }
                    else { var digits = Regex.Replace(At(id), @"\D", ""); if (digits.Length != 5) { skipped++; continue; } g = digits[0] - '0'; c = int.Parse(digits[1..3], CultureInfo.InvariantCulture); n = int.Parse(digits[3..], CultureInfo.InvariantCulture); }
                    var row = new CourseSelection.StudentRow(g, c, n, studentName);
                    if (g is < 1 or > 3 || c is < 1 or > 30 || n is < 1 or > 99 || studentName.Length is 0 or > 40) { skipped++; continue; }
                    found.Add(row);
                }
                if (found.Count == 0) continue;
                var twice = found.GroupBy(r => (r.Grade, r.ClassNo, r.Number)).FirstOrDefault(g => g.Count() > 1);
                if (twice is not null) throw new FilePolicyException($"{twice.Key.Grade}학년 {twice.Key.ClassNo}반 {twice.Key.Number}번이 두 번 있습니다. 명단을 확인하세요.");
                var columns = id >= 0 && !(room >= 0 && number >= 0) ? "학번 · 성명" : (grade >= 0 ? "학년 · " : "") + "반 · 번호 · 성명";
                return new([.. found.OrderBy(r => r.Grade).ThenBy(r => r.ClassNo).ThenBy(r => r.Number)], skipped, columns);
            }
        }
        throw new FilePolicyException("명단의 머리글(학년·반·번호·성명, 또는 학번·성명)을 찾지 못했습니다. 나이스에서 받은 명단을 머리글 줄까지 함께 올려 주세요.");
    }
}
