using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;

namespace SchoolMessenger.Shared;

public static class DeviceSessions
{
    public static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    // Which computer a sign-in came from, and why it ended: a teacher told only "로그인 만료" cannot tell a sign-in on
    // another computer from a changed password or one ended from the 다른 PC 접속 list.
    public static void Upgrade(SqliteConnection db)
    {
        using var columns = db.CreateCommand(); columns.CommandText = "PRAGMA table_info(DeviceSessions)";
        var have = new HashSet<string>(); using (var reader = columns.ExecuteReader()) while (reader.Read()) have.Add(reader.GetString(1));
        using var change = db.CreateCommand();
        if (!have.Contains("Computer")) { change.CommandText = "ALTER TABLE DeviceSessions ADD COLUMN Computer TEXT"; change.ExecuteNonQuery(); }
        if (!have.Contains("EndReason")) { change.CommandText = "ALTER TABLE DeviceSessions ADD COLUMN EndReason TEXT"; change.ExecuteNonQuery(); }
    }
    public static string Create(SqliteConnection db, string user, string version, DateTimeOffset expires, string computer = "")
    {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        using var command = db.CreateCommand();
        command.CommandText = "INSERT INTO DeviceSessions(Id,TokenHash,UserId,UserVersion,CreatedAt,ExpiresAt,Computer) VALUES($id,$hash,$user,$version,$now,$expires,$computer)";
        command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("N")); command.Parameters.AddWithValue("$hash", Hash(token));
        command.Parameters.AddWithValue("$user", user); command.Parameters.AddWithValue("$version", version);
        command.Parameters.AddWithValue("$now", Now); command.Parameters.AddWithValue("$expires", expires.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$computer", computer);
        command.ExecuteNonQuery(); return token;
    }
    // The newest computer wins: a sign-in ends the account's sign-ins on other computers (the server PC itself is left alone).
    public static int TakeOver(SqliteConnection db, string user, string computer)
    {
        if (computer == "local") return 0;
        using var command = db.CreateCommand();
        command.CommandText = "UPDATE DeviceSessions SET RevokedAt=$now,EndReason='elsewhere' WHERE UserId=$user AND RevokedAt IS NULL AND ExpiresAt>$now AND (Computer IS NULL OR (Computer<>$computer AND Computer<>'local'))";
        command.Parameters.AddWithValue("$user", user); command.Parameters.AddWithValue("$computer", computer); command.Parameters.AddWithValue("$now", Now);
        return command.ExecuteNonQuery();
    }
    // Why a sign-in no longer works: elsewhere (another computer signed in), revoked (ended from the 다른 PC 접속 list),
    // changed (password or permissions changed), expired; null while it still works.
    public static string? Ended(SqliteConnection db, string user, string? version, string? token)
    {
        if (token is not { Length:64 } || !token.All(Uri.IsHexDigit)) return "expired";
        using var command = db.CreateCommand();
        command.CommandText = "SELECT UserVersion,RevokedAt,EndReason,ExpiresAt FROM DeviceSessions WHERE TokenHash=$hash AND UserId=$user";
        command.Parameters.AddWithValue("$hash", Hash(token)); command.Parameters.AddWithValue("$user", user);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return "expired";
        if (!reader.IsDBNull(1)) return reader.IsDBNull(2) ? "revoked" : reader.GetString(2);
        if (reader.GetString(0) != (version ?? "")) return "changed";
        return reader.GetInt64(3) > Now ? null : "expired";
    }
    public static bool Valid(SqliteConnection db, string user, string? version, string? token)
    {
        if (token is not { Length:64 } || !token.All(Uri.IsHexDigit)) return false;
        using var command = db.CreateCommand();
        command.CommandText = "SELECT 1 FROM DeviceSessions WHERE TokenHash=$hash AND UserId=$user AND UserVersion=$version AND RevokedAt IS NULL AND ExpiresAt>$now";
        command.Parameters.AddWithValue("$hash", Hash(token)); command.Parameters.AddWithValue("$user", user);
        command.Parameters.AddWithValue("$version", version ?? ""); command.Parameters.AddWithValue("$now", Now);
        return command.ExecuteScalar() is not null;
    }
    public static void Map(WebApplication app, Func<SqliteConnection> open)
    {
        app.MapGet("/api/sessions", (HttpContext context) =>
        {
            using var db = open(); using var query = db.CreateCommand();
            query.CommandText = "SELECT Id,CreatedAt,ExpiresAt,TokenHash FROM DeviceSessions WHERE UserId=$user AND UserVersion=$version AND RevokedAt IS NULL AND ExpiresAt>$now ORDER BY CreatedAt DESC";
            query.Parameters.AddWithValue("$user", context.User.FindFirstValue(ClaimTypes.NameIdentifier)!); query.Parameters.AddWithValue("$now", Now);query.Parameters.AddWithValue("$version",context.User.FindFirstValue("version")!);
            using var reader = query.ExecuteReader(); var result = new List<object>();
            while (reader.Read()) result.Add(new { id=reader.GetString(0), createdAt=reader.GetInt64(1), expiresAt=reader.GetInt64(2), current=reader.GetString(3)==Hash(context.User.FindFirstValue("sid") ?? "") });
            return Results.Ok(result);
        }).RequireAuthorization();
        app.MapDelete("/api/sessions/{id}", (string id, HttpContext context) =>
        {
            using var db=open(); using var command=db.CreateCommand();
            command.CommandText="UPDATE DeviceSessions SET RevokedAt=$now,EndReason='revoked' WHERE Id=$id AND UserId=$user AND RevokedAt IS NULL";
            command.Parameters.AddWithValue("$id",id); command.Parameters.AddWithValue("$user",context.User.FindFirstValue(ClaimTypes.NameIdentifier)!); command.Parameters.AddWithValue("$now",Now);
            return command.ExecuteNonQuery()==1 ? Results.Ok() : Results.NotFound();
        }).RequireAuthorization();
    }
}
