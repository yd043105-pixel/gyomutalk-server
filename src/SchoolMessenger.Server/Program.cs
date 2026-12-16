using System.Diagnostics;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using SchoolMessenger.Server;
using SchoolMessenger.Shared;
using SchoolMessenger.Contracts;

var checkDeploymentReview=args.Contains("--deployment-review-check");
var retireAppData=args.Contains("--retire-app-data");
var builder = WebApplication.CreateBuilder(args.Where(a=>a is not ("--deployment-review-check" or "--retire-app-data")).ToArray());
if(retireAppData)
{
    var data=Path.GetFullPath(builder.Configuration["School:DataDirectory"]??"data");
    if(!File.Exists(Path.Combine(data,"school.db")))throw new InvalidOperationException("정리할 교내 서버 데이터베이스가 없습니다.");
    using var lease=BackendDatabase.Acquire(data);
    using var db=new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder{DataSource=Path.Combine(data,"school.db"),ForeignKeys=true}.ToString());db.Open();
    using(var wipe=db.CreateCommand()){wipe.CommandText="PRAGMA secure_delete=ON";wipe.ExecuteNonQuery();}
    PcOnlyRetirement.Apply(db,data);BackendDatabase.Check(db);
    Console.WriteLine("PC-only data cleanup completed; verified backups were retained beside the data.");return;
}
if(checkDeploymentReview){Console.WriteLine(JsonSerializer.Serialize(DeploymentReview.Load(builder.Configuration,builder.Environment.IsDevelopment(),"office").Summary()));return;}
if(OperationsCommand.TryRun(builder.Configuration,"School","school.db"))return;
if(BackendRecovery.TryRun(builder.Configuration,"School","school.db"))return;
if(builder.Configuration.GetValue<int>("School:ExternalPort")!=0)throw new InvalidOperationException("PC 전용 버전에서는 앱용 외부 접속 포트를 사용할 수 없습니다. 서버 관리자에서 기존 외부 접속 설정을 해제하세요.");
var deploymentReview=DeploymentReview.Load(builder.Configuration,builder.Environment.IsDevelopment(),"office");
builder.Services.AddSingleton(deploymentReview);
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 210L * 1024 * 1024);
if (builder.Configuration["School:CertificateThumbprint"] is { Length: > 0 } thumbprint)
{
    // CurrentUser holds the certificate the administrator program generated; clients pin it instead of a public CA chain.
    var managed = builder.Configuration["School:CertificateStore"] == "CurrentUser";
    using var certificates = new System.Security.Cryptography.X509Certificates.X509Store(
        System.Security.Cryptography.X509Certificates.StoreName.My, managed ? System.Security.Cryptography.X509Certificates.StoreLocation.CurrentUser : System.Security.Cryptography.X509Certificates.StoreLocation.LocalMachine);
    certificates.Open(System.Security.Cryptography.X509Certificates.OpenFlags.ReadOnly);
    var certificate = certificates.Certificates.Find(System.Security.Cryptography.X509Certificates.X509FindType.FindByThumbprint, thumbprint, !managed)
        .FirstOrDefault(c => c.HasPrivateKey) ?? throw new InvalidOperationException("유효한 서버 인증서와 개인키를 찾을 수 없습니다.");
    builder.WebHost.ConfigureKestrel(o => o.ConfigureHttpsDefaults(https => https.ServerCertificate = certificate));
}
builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(o => o.MultipartBodyLengthLimit = 105L * 1024 * 1024);
// A stop waits at most ten seconds for transfers under way (the default is thirty), then closes them; the PC sends again.
builder.Services.Configure<HostOptions>(o=>o.ShutdownTimeout=TimeSpan.FromSeconds(10));
builder.Services.AddSingleton<Store>();
builder.Services.AddSingleton<AttachmentPolicy>();
builder.Services.AddSingleton<ServerDiscovery>();
builder.Services.AddHostedService(s=>s.GetRequiredService<ServerDiscovery>());
builder.Services.AddSingleton<Timetables>();
builder.Services.AddSingleton<Presence>();
builder.Services.AddSingleton<RemoteSessions>();
builder.Services.AddHostedService(s => s.GetRequiredService<RemoteSessions>());
builder.Services.AddSingleton<Maintenance>();
builder.Services.AddHostedService(s => s.GetRequiredService<Maintenance>());
builder.Services.AddSingleton<PasswordHasher<User>>();
builder.Services.Configure<PasswordHasherOptions>(o => o.IterationCount = 220_000);
builder.Services.AddHostedService<SubmissionReminders>();
builder.Services.AddHostedService<MessageDelivery>();
builder.Services.AddSingleton<ScheduledMessages>();
builder.Services.AddHostedService(s=>s.GetRequiredService<ScheduledMessages>());
builder.Services.AddSignalR(o => o.MaximumReceiveMessageSize = 4096);
builder.Services.AddSignalR().AddHubOptions<RemoteHub>(o => { o.MaximumReceiveMessageSize = 4096; o.MaximumParallelInvocationsPerClient = 1; });
builder.Services.AddAntiforgery(o => { o.HeaderName = "X-CSRF-TOKEN"; o.Cookie.SameSite = SameSiteMode.Strict; o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest; });
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(o =>
{
    o.Cookie.Name = "SchoolMessenger.Session";
    o.Cookie.HttpOnly = true;
    o.Cookie.SameSite = SameSiteMode.Strict;
    o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
    o.ExpireTimeSpan = TimeSpan.FromHours(8);
    o.SlidingExpiration = false;
    o.Events.OnRedirectToLogin = c => { c.Response.StatusCode = 401; return Task.CompletedTask; };
    o.Events.OnRedirectToAccessDenied = c => { c.Response.StatusCode = 403; return Task.CompletedTask; };
    o.Events.OnValidatePrincipal = async c =>
    {
        var user = c.HttpContext.RequestServices.GetRequiredService<Store>().GetUser(c.Principal!.FindFirstValue(ClaimTypes.NameIdentifier)!);
        using var sessionDb=c.HttpContext.RequestServices.GetRequiredService<Store>().Open();
        // A sign-in on another computer ends this one in DeviceSessions (TakeOver), so the address a request comes from is not
        // compared here: a PC whose address changed after sleep stays signed in.
        var ended = user is not { Active: true } ? "inactive" : user.SessionVersion.ToString() != c.Principal!.FindFirstValue("version") ? "changed"
            : DeviceSessions.Ended(sessionDb,user.Id,c.Principal!.FindFirstValue("version"),c.Principal!.FindFirstValue("sid"));
        if (ended is not null)
        {
            // The program says why it was signed out instead of a bare "로그인 만료".
            // The cookie is not cleared: it is dead on the server anyway, and every later request (the realtime connection
            // often comes first) can then still say why.
            c.HttpContext.Response.Headers["X-Session-Ended"] = ended;
            c.RejectPrincipal();
        }
    };
});
builder.Services.AddAuthorization(o => o.AddPolicy("Admin", p => p.RequireRole("Admin")));
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = 429;
    // 600 requests a minute for each person; the screen checks, which click through every window as one teacher, may raise it.
    var perMinute = Math.Clamp(builder.Configuration.GetValue("School:RequestLimitPerMinute", 600), 600, 6000);
    o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(c =>
        RateLimitPartition.GetFixedWindowLimiter(c.User.Identity?.IsAuthenticated==true?"user:"+c.User.FindFirstValue(ClaimTypes.NameIdentifier):"ip:"+(c.Connection.RemoteIpAddress?.ToString() ?? "local"), _ =>
            new FixedWindowRateLimiterOptions { PermitLimit = perMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    o.AddPolicy("login", c => RateLimitPartition.GetFixedWindowLimiter(c.Connection.RemoteIpAddress?.ToString() ?? "local", _ =>
        new FixedWindowRateLimiterOptions { PermitLimit = Math.Clamp(builder.Configuration.GetValue("School:LoginLimitPerMinute",120),20,300), Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    o.AddPolicy("credentials", c => RateLimitPartition.GetFixedWindowLimiter(c.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? c.Connection.RemoteIpAddress?.ToString() ?? "local", _ =>
        new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(15), QueueLimit = 0 }));
    o.AddPolicy("upload", _ => RateLimitPartition.GetConcurrencyLimiter("uploads", _ => new ConcurrencyLimiterOptions { PermitLimit = 4, QueueLimit = 0 }));
    o.AddPolicy("zip", _ => RateLimitPartition.GetConcurrencyLimiter("zip", _ => new ConcurrencyLimiterOptions { PermitLimit = 2, QueueLimit = 0 }));
});

var app = builder.Build();
var store = app.Services.GetRequiredService<Store>();
var attachmentPolicy=app.Services.GetRequiredService<AttachmentPolicy>();
MessageStorage.Migrate(store);
var resources=new ServerResources(store.Root,"School",store.Open,builder.Configuration,app.Environment.IsDevelopment());
var scheduled=app.Services.GetRequiredService<ScheduledMessages>();scheduled.Initialize();
scheduled.Deliver=async(request,sender)=>
{
    var user=store.GetUser(sender)!;
    var context=new DefaultHttpContext{RequestServices=app.Services,User=new ClaimsPrincipal(new ClaimsIdentity(new[]{new Claim(ClaimTypes.NameIdentifier,sender),new Claim("version",user.SessionVersion.ToString())},"scheduled"))};
    context.Response.Body=new MemoryStream();
    await SendStoredMessage(request,context,app.Services.GetRequiredService<IHubContext<MessageHub>>(),null,true).ExecuteAsync(context);
    context.Response.Body.Position=0;using var result=await JsonDocument.ParseAsync(context.Response.Body);
    return(context.Response.StatusCode,result.RootElement.TryGetProperty("id",out var id)?id.GetString():null,result.RootElement.TryGetProperty("error",out var error)?error.GetString():null);
};
StaffAccounts.Initialize(store);
var roster = new RosterFolderStore(store);
OfficeFeatures.Initialize(store);
CourseSelection.Initialize(store);
var hasher = app.Services.GetRequiredService<PasswordHasher<User>>();
// First run: the server account the administrator program works through. It is no person of the school and nobody
// types its password: the administrator program on the server PC signs in with the key below. A password given in
// School__AdminPassword (tests, older setups) still works on this PC.
if (store.Query("SELECT COUNT(*) FROM Users", r => r.GetInt64(0))[0] == 0)
{
    var password = builder.Configuration["School:AdminPassword"];
    if (string.IsNullOrEmpty(password)) password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    else if (!ValidPassword(password)) throw new InvalidOperationException("첫 실행: School__AdminPassword에 8~128자 관리자 비밀번호를 지정하세요.");
    var username = builder.Configuration["School:AdminUsername"] ?? "admin";
    if (!Regex.IsMatch(username, "^[A-Za-z0-9._-]{3,32}$")) throw new InvalidOperationException("관리자 아이디는 영문·숫자·._- 3~32자입니다.");
    var admin = new User(Guid.NewGuid().ToString("N"), username, "서버 관리", "관리", "", true, true, true, 1, 0, 0);
    InsertUser(store, admin, hasher.HashPassword(admin, password!));
    store.Execute("INSERT OR IGNORE INTO BackendRoot(UserId) VALUES($id)", ("$id", admin.Id));
}
// The administrator program can set a new administrator password on a later start. Whoever runs the server PC can
// already reach its data folder, so the old password is not asked; sessions signed in with it end.
if (builder.Configuration["School:ResetAdminPassword"] is { Length: > 0 } newPassword)
{
    if (!ValidPassword(newPassword)) throw new InvalidOperationException("새 관리자 비밀번호는 8~128자로 입력하세요.");
    var username = builder.Configuration["School:AdminUsername"] ?? "admin";
    var admin = (store.FindUser(username) is { IsAdmin: true } found ? found : null)
        ?? throw new InvalidOperationException("관리자 아이디 '" + username + "'를 찾지 못해 비밀번호를 바꾸지 않았습니다.");
    store.Execute("UPDATE Users SET PasswordHash=$hash,SessionVersion=SessionVersion+1,FailedAttempts=0,LockedUntil=0 WHERE Id=$id", ("$hash", hasher.HashPassword(admin, newPassword)), ("$id", admin.Id));
    Console.WriteLine("관리자 비밀번호를 새로 정했습니다.");
}
File.WriteAllText(Path.Combine(store.Root, ".initialized"), "initialized");
var networks = (builder.Configuration["School:AllowedNetworks"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
    .Select(System.Net.IPNetwork.Parse).ToArray();
using var largeUpload = new SemaphoreSlim(1);
var uploadDiskGate=new object();long reservedUploadBytes=0;
// Never accept credentials over plain HTTP from another computer, including Development.
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api") && !(context.Request.Method == "POST" && (context.Request.Path == "/api/attachments" || context.Request.Path == "/api/timetable/import")))
    {
        var limit = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
        if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = context.Request.Path.StartsWithSegments("/api/surveys") ? 524_288 : 131_072;
    }
    if(context.Request.Path=="/api/timetable/import"||context.Request.Path.StartsWithSegments("/api/activities/students"))
    {
        var limit=context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
        if(limit is{IsReadOnly:false})limit.MaxRequestBodySize=12_582_912;
    }
    if(context.Request.Method=="POST"&&context.Request.Path=="/api/attachments"&&context.Request.ContentType=="application/octet-stream")
    {
        var limit=context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
        if(limit is{IsReadOnly:false})limit.MaxRequestBodySize=attachmentPolicy.Limit;
    }
    if (!context.Request.IsHttps && context.Connection.RemoteIpAddress is { } ip && !System.Net.IPAddress.IsLoopback(ip))
    { context.Response.StatusCode = 400; await context.Response.WriteAsync("교내 접속에는 HTTPS가 필요합니다."); return; }
    if (context.Connection.RemoteIpAddress is { } remote && !System.Net.IPAddress.IsLoopback(remote))
    {
        if (remote.IsIPv4MappedToIPv6) remote = remote.MapToIPv4();
        if (!networks.Any(n => n.Contains(remote))) { context.Response.StatusCode = 403; return; }
    }
    if (context.Request.Headers.TryGetValue("Origin", out var origins) &&
        (context.Request.Path.StartsWithSegments("/api") || context.Request.Path.StartsWithSegments("/hub") || context.Request.Path.StartsWithSegments("/remote")))
    {
        var expected = new Uri($"{context.Request.Scheme}://{context.Request.Host}");
        if (origins.Count != 1 || !Uri.TryCreate(origins[0], UriKind.Absolute, out var origin) ||
            origin.GetLeftPart(UriPartial.Authority) != expected.GetLeftPart(UriPartial.Authority) || origin.AbsolutePath != "/" || origin.Query.Length != 0 || origin.Fragment.Length != 0 || origin.UserInfo.Length != 0)
        { context.Response.StatusCode = 403; return; }
    }
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Frame-Options"] = "DENY";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    context.Response.Headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
    if (context.Request.IsHttps) context.Response.Headers["Strict-Transport-Security"] = "max-age=31536000";
    context.Response.Headers["Content-Security-Policy"] = "default-src 'self'; script-src 'self'; style-src 'self'; connect-src 'self'; object-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
    await next();
});
app.UseExceptionHandler(error => error.Run(async context =>
{
    var failure=context.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>()?.Error;
    // The database's own code says which kind of storage trouble it was, without any message content.
    app.Logger.LogError("Request processing failed ({ErrorCode}, {TraceId})",failure is SqliteException database?$"SqliteException {database.SqliteErrorCode}/{database.SqliteExtendedErrorCode}":failure?.GetType().Name??"Unknown",context.TraceIdentifier);
    context.Response.StatusCode = 500;
    await context.Response.WriteAsJsonAsync(new { error = "서버 처리 실패. 저장 공간과 서버 기록을 확인하세요. 전송 재시도 시 같은 요청 번호를 사용하세요." });
}));
app.UseDefaultFiles();
app.UseStaticFiles();
if (app.Environment.IsDevelopment() && Directory.Exists(Path.Combine(AppContext.BaseDirectory, "wwwroot")))
    app.UseStaticFiles(new StaticFileOptions { FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(Path.Combine(AppContext.BaseDirectory, "wwwroot")) });
app.UseRouting();
BackendOperations.UseAudit(app,store.Open,"Server");
app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();
RecoveryGuard.Use(app,store.Open);
app.Use(async (context, next) =>
{
    var profile=context.User.Identity?.IsAuthenticated==true?StaffAccounts.Get(store,UserId(context)):null;
    if(profile?.NeedsActivation==true &&
       (context.Request.Path.StartsWithSegments("/api")||context.Request.Path.StartsWithSegments("/hub")||context.Request.Path.StartsWithSegments("/remote")) &&
       context.Request.Path.Value is not("/api/session" or "/api/activate" or "/api/logout" or "/api/registration/policy"))
    { context.Response.StatusCode=403;context.Response.Headers.CacheControl="no-store";await context.Response.WriteAsJsonAsync(new{error="처음 로그인하면 개인 비밀번호 설정을 먼저 마쳐야 합니다.",activationRequired=true});return; }
    if(profile is{SharedPassword:true,NeedsActivation:false}&&
       (context.Request.Path.StartsWithSegments("/api")||context.Request.Path.StartsWithSegments("/hub")||context.Request.Path.StartsWithSegments("/remote"))&&
       context.Request.Path.Value is not("/api/session" or "/api/password" or "/api/logout" or "/api/registration/policy"))
    {context.Response.StatusCode=403;context.Response.Headers.CacheControl="no-store";await context.Response.WriteAsJsonAsync(new{error="초기 비밀번호를 개인 비밀번호로 변경한 뒤 사용하세요.",passwordChangeRequired=true});return;}
    await next();
});
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api")) context.Response.Headers.CacheControl = "no-store";
    if (context.Request.Path.StartsWithSegments("/api") && context.Request.Method is "POST" or "PUT" or "PATCH" or "DELETE")
    {
        // Native/JSON APIs use the header. Do not let antiforgery read an untrusted multipart form for a fallback token.
        var token = context.Request.Headers["X-CSRF-TOKEN"];
        if (token.Count != 1 || string.IsNullOrWhiteSpace(token.ToString()))
        { context.Response.StatusCode = 400; await context.Response.WriteAsJsonAsync(new { error = "요청 인증 만료. 다시 로그인하세요." }); return; }
        try { await context.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(context); }
        catch (AntiforgeryValidationException)
        { context.Response.StatusCode = 400; await context.Response.WriteAsJsonAsync(new { error = "요청 인증 만료. 다시 로그인하세요." }); return; }
    }
    await next();
});

resources.Use(app);resources.Map(app);
MovingNotice.Use(app, store.Root);
ServerDiscovery.Map(app);
app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
OperationalHealth.Map(app, store.Open, store.Root, "School");
app.MapGet("/api/session", (HttpContext c, IAntiforgery antiforgery) => Results.Ok(new
{
    schoolName = builder.Configuration["School:Name"],
    csrfToken = antiforgery.GetAndStoreTokens(c).RequestToken,
    external = false,
    attachmentLimitBytes=attachmentPolicy.Limit,
    user = c.User.Identity?.IsAuthenticated == true ? PublicUser(store.GetUser(UserId(c))!) : null
}));
// One wording for every failure, so the answer never tells whether an account exists or is locked.
const string LoginFailed = "이름 또는 비밀번호가 맞지 않습니다. 5회 이상 틀리면 15분간 잠깁니다. 비밀번호를 모르면 담당자에게 문의하세요.";
app.MapPost("/api/login", async Task<IResult> (Login request, HttpContext c, Presence presence, IHubContext<MessageHub> hub) =>
{
    if (request.Username is not {Length:>=1 and <=50} || request.Password is null || request.Password.Length > 128) return Error(LoginFailed, 401);
    var user = store.FindUser(request.Username.Trim());
    // People sign in with their name: an account whose login name differs is found by its name when only one has it.
    if (user is null && store.Users().Where(u => u.Name == request.Username.Trim()).Take(2).ToArray() is [var named]) user = named;
    if (user is null && store.FindRegistration(request.Username.Trim()) is { } registration)
    {
        var pendingUser = new User(registration.Id, registration.Username, registration.Name, registration.Department, registration.PasswordHash, false, false, false, 1, 0, 0);
        if (hasher.VerifyHashedPassword(pendingUser, registration.PasswordHash, request.Password) != PasswordVerificationResult.Failed)
            return Error(registration.Status == "pending" ? "관리자 승인 대기 중입니다. 승인 후 로그인할 수 있습니다." : "계정 신청이 반려되었습니다. 정보를 확인하고 다시 신청하세요.", 403);
    }
    if (user is null || user.LockedUntil > Maintenance.Now) return Error(LoginFailed, 401);
    // The server account works only on the server PC; a teacher PC signs in with a teacher's own account that the server program made an administrator.
    if (store.IsServerAccount(user.Id) && c.Connection.RemoteIpAddress is { } from && !System.Net.IPAddress.IsLoopback(from))
        return Error("이 계정은 서버 PC의 관리자 프로그램에서만 씁니다. 교사 PC에서는 관리자로 지정된 본인 계정으로 로그인하세요.", 403);
    var initialProfile=StaffAccounts.Get(store,user.Id);
    if(user.Active&&initialProfile is{NeedsActivation:true}&&initialProfile.ExpiresAt<=Maintenance.Now)return Error("초기 비밀번호를 쓸 수 있는 기간이 지났습니다. 관리자에게 계정 초기화를 요청하세요.",401);
    var verified = hasher.VerifyHashedPassword(user, user.PasswordHash, request.Password);
    if (verified == PasswordVerificationResult.Failed)
    {
        store.Execute("UPDATE Users SET FailedAttempts=CASE WHEN LockedUntil>0 THEN 1 ELSE FailedAttempts+1 END, LockedUntil=CASE WHEN LockedUntil=0 AND FailedAttempts+1>=5 THEN $until ELSE 0 END WHERE Id=$id",
            ("$until", Maintenance.Now + 900_000), ("$id", user.Id));
        return Error(LoginFailed, 401);
    }
    // Only someone with the right password learns the account is stopped, so wrong guesses still look the same and count.
    if (!user.Active) return Error("사용 중지된 계정입니다. 관리자에게 ‘다시 사용’을 요청하세요.", 403);
    // One computer at a time, the newest winning: a teacher who moved to another PC signs in there, and the PC left behind
    // is told it was signed out because of it (below, once the sign-in is made).
    var computer = Presence.Computer(c, app.Environment.IsDevelopment());
    // The shared first password must never open a session from outside, so first-time setup stays inside the school.
    if (verified == PasswordVerificationResult.SuccessRehashNeeded)
        store.Execute("UPDATE Users SET PasswordHash=$hash WHERE Id=$id AND PasswordHash=$old", ("$hash", hasher.HashPassword(user, request.Password)), ("$id", user.Id), ("$old", user.PasswordHash));
    store.Execute("UPDATE Users SET FailedAttempts=0,LockedUntil=0 WHERE Id=$id", ("$id", user.Id));
    var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, user.Id), new(ClaimTypes.Name, user.Name), new("version", user.SessionVersion.ToString()) };
    if (user.IsAdmin) claims.Add(new(ClaimTypes.Role, "Admin"));
    var initial=initialProfile is{NeedsActivation:true}or{SharedPassword:true};
    var expires=DateTimeOffset.UtcNow.Add(initial?TimeSpan.FromMinutes(15):request.RememberLogin?TimeSpan.FromDays(30):TimeSpan.FromHours(8));
    using(var sessionDb=store.Open()){claims.Add(new("sid",DeviceSessions.Create(sessionDb,user.Id,user.SessionVersion.ToString(),expires,computer)));DeviceSessions.TakeOver(sessionDb,user.Id,computer);}
    await presence.SignOutElsewhere(hub,user.Id,computer);
    await c.SignInAsync(new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme)),
        new AuthenticationProperties { IsPersistent = request.RememberLogin && !initial, ExpiresUtc = expires });
    return Results.Ok(PublicUser(user));
}).RequireRateLimiting("login");
// The administrator program on the server PC signs in with a key this server writes into its own data folder at every
// start. Whoever can read that folder already holds every record of the school, so no password is asked or stored, and
// the key is accepted only from this PC.
var localAdminKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
File.WriteAllText(Path.Combine(store.Root, "local-admin.key"), localAdminKey);
app.MapPost("/api/local-admin", async Task<IResult> (HttpContext c) =>
{
    if (c.Connection.RemoteIpAddress is not { } from || !System.Net.IPAddress.IsLoopback(from)) return Error("서버 PC에서만 쓸 수 있습니다.", 403);
    var given = c.Request.Headers["X-Local-Admin-Key"].ToString();
    if (given.Length != localAdminKey.Length || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(given), Encoding.ASCII.GetBytes(localAdminKey)))
        return Error("서버 PC의 관리자 열쇠가 맞지 않습니다. 관리자 프로그램에서 서버를 다시 시작하세요.", 401);
    var root = store.Query("SELECT UserId FROM BackendRoot LIMIT 1", r => r.GetString(0)).FirstOrDefault() is { } id ? store.GetUser(id) : null;
    if (root is null || !root.Active) return Error("서버 관리 계정을 찾지 못했습니다.", 404);
    var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, root.Id), new(ClaimTypes.Name, root.Name), new("version", root.SessionVersion.ToString()), new(ClaimTypes.Role, "Admin") };
    var expires = DateTimeOffset.UtcNow.AddHours(8);
    using (var sessionDb = store.Open()) claims.Add(new("sid", DeviceSessions.Create(sessionDb, root.Id, root.SessionVersion.ToString(), expires, "local")));
    await c.SignInAsync(new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme)), new AuthenticationProperties { IsPersistent = false, ExpiresUtc = expires });
    return Results.Ok(PublicUser(root));
}).RequireRateLimiting("login");
// Staff no longer agree to terms. Programs up to 0.1.2 still read them here before a sign-up or a first setup,
// so they get the school's name and no documents.
app.MapGet("/api/registration/policy",()=>new{revision="none",canRegister=true,draft=false,message="",@operator=builder.Configuration["School:Name"] is{Length:>0} school?school:"학교",contact="학교 정보관리자",documents=Array.Empty<object>()}).RequireRateLimiting("login");
app.MapPost("/api/register", IResult (RegistrationRequest request) =>
{
    // The name is the login name. Two people of one name are told apart by a trailing ".2", which is not shown as their name.
    var username = (string.IsNullOrWhiteSpace(request.Username) ? request.Name : request.Username)?.Trim();
    var displayName = string.IsNullOrWhiteSpace(request.Name) || request.Name.Trim() == username ? Regex.Replace(username ?? "", @"\.\d+$", "") : request.Name.Trim();
    if (!ValidProfile(username, displayName, request.Department) || !ValidPassword(request.Password)) return Error("이름은 띄어쓰기 없이 2~50자(한글·영문·숫자·._-), 부서는 1~50자, 비밀번호는 8~128자입니다.");
    if (store.FindUser(username!) is not null) return Error("이미 사용 중인 이름입니다. 같은 이름이 있으면 이름 뒤에 .2처럼 숫자를 붙여 신청하세요.", 409);
    var user = new User(Guid.NewGuid().ToString("N"), username!, displayName, request.Department!.Trim(), "", false, false, false, 1, 0, 0);
    using var registrationDatabase=store.Open();using var registrationTransaction=registrationDatabase.BeginTransaction();
    using var registrationCommand=Store.Command(registrationDatabase,"""
        INSERT INTO Registrations(Id,Username,Name,Department,PasswordHash,Status,CreatedAt) VALUES($id,$username,$name,$department,$hash,'pending',$now)
        ON CONFLICT(Username) DO UPDATE SET Id=excluded.Id,Name=excluded.Name,Department=excluded.Department,PasswordHash=excluded.PasswordHash,Status='pending',CreatedAt=excluded.CreatedAt WHERE Registrations.Status='rejected'
        """,registrationTransaction, ("$id", user.Id), ("$username", username), ("$name", user.Name), ("$department", user.Department), ("$hash", hasher.HashPassword(user, request.Password!)), ("$now", Maintenance.Now));
    var saved=registrationCommand.ExecuteNonQuery();
    if(saved!=0)registrationTransaction.Commit();
    return saved == 0 ? Error("이미 신청한 이름입니다. 관리자 승인 후 로그인하세요.", 409) : Results.Ok(new { status = "pending", message = "계정 신청 완료. 관리자 승인 후 로그인할 수 있습니다." });
}).RequireRateLimiting("login");
app.MapPost("/api/logout", async (HttpContext c, RemoteSessions sessions) =>
{
    store.Execute("UPDATE Users SET SessionVersion=SessionVersion+1 WHERE Id=$id", ("$id", UserId(c)));
    string[] ids; lock (sessions.Gate) ids = sessions.Sessions.Values.Where(s => s.Offer.HostId == UserId(c) || s.Offer.ViewerId == UserId(c)).Select(s => s.Offer.Id).ToArray();
    foreach (var id in ids) await sessions.End(id, "상대방이 로그아웃했습니다.");
    await c.SignOutAsync(); return Results.Ok();
}).RequireAuthorization();
app.MapPost("/api/password", async Task<IResult> (PasswordChange request, HttpContext c) =>
{
    var user = store.GetUser(UserId(c))!;
    if (!ValidPassword(request.NewPassword) || string.IsNullOrEmpty(request.CurrentPassword) || request.CurrentPassword.Length > 128)
        return Error("새 비밀번호는 8~128자이고, 초기 비밀번호와 달라야 합니다.");
    if (hasher.VerifyHashedPassword(user, user.PasswordHash, request.CurrentPassword) == PasswordVerificationResult.Failed)
        return Error("현재 비밀번호가 일치하지 않습니다.");
    // A reset, deactivation or other password change may finish during password verification.
    // Never let that earlier request overwrite the newer account state.
    var hash=hasher.HashPassword(user,request.NewPassword!);
    using var passwordDb=store.Open();using var passwordTx=passwordDb.BeginTransaction(deferred:false);
    using var update=Store.Command(passwordDb,"UPDATE Users SET PasswordHash=$hash,SessionVersion=SessionVersion+1 WHERE Id=$id AND Active=1 AND SessionVersion=$version AND PasswordHash=$old",passwordTx,
        ("$hash",hash),("$id",user.Id),("$version",c.User.FindFirstValue("version")),("$old",user.PasswordHash));var changed=update.ExecuteNonQuery();
    if (changed != 1) return Error("계정 상태가 변경되었습니다. 다시 로그인하세요.", 409);
    using(var finish=Store.Command(passwordDb,"UPDATE StaffProfiles SET SharedPassword=0 WHERE UserId=$id",passwordTx,("$id",user.Id)))finish.ExecuteNonQuery();
    passwordTx.Commit();
    await c.SignOutAsync();
    return Results.Ok();
}).RequireAuthorization().RequireRateLimiting("credentials");
var api = app.MapGroup("/api").RequireAuthorization();
// A test server only: the school clock is moved so the checks can see a lesson that has started (never mapped on a school server).
if (app.Environment.IsDevelopment())
    api.MapPost("/dev/clock", (DevClock request) => { TimetableData.ClockOverride = request.At is { } at ? DateTimeOffset.FromUnixTimeMilliseconds(at) : null; return Results.Ok(); }).RequireAuthorization("Admin");
// The server account sees itself when it is signed in on the server PC (the screen checks run that way); nobody else sees it.
api.MapGet("/users", (Presence presence, HttpContext c) => store.Users().Concat(store.IsServerAccount(UserId(c)) && store.GetUser(UserId(c)) is { } self ? [self] : []).Where(u => u.Active).Select(u => new
{
    u.Id, u.Name, u.Department, u.Position, u.Homeroom, online = presence.Online(u.Id), away = presence.Away(u.Id), mobile = false
}));
api.MapGet("/roster-folders", () =>
{
    var directory = roster.Read();
    var active = store.Query("SELECT Id FROM Users WHERE Active=1", reader => reader.GetString(0)).ToHashSet();
    return directory with { Folders = directory.Folders.Select(folder =>
        folder with { MemberIds = folder.MemberIds.Where(active.Contains).ToArray() }).ToArray() };
});

api.MapPost("/attachments", async Task<IResult> (HttpContext c) =>
{
    IFormFile? file = null;
    var streamed = c.Request.ContentType == "application/octet-stream";
    string rawName;
    long size;
    if (streamed)
    {
        if (c.Request.ContentLength is not long length || !c.Request.Headers.TryGetValue(AttachmentLimits.NameHeader,out var header) || header.Count!=1 || header.ToString().Length>2400)
            return Error("첨부파일의 이름과 크기를 확인하세요.");
        size=length;rawName=Uri.UnescapeDataString(header.ToString());
    }
    else
    {
        if (!c.Request.HasFormContentType) return Error("파일을 선택하세요.");
        var form=await c.Request.ReadFormAsync(c.RequestAborted);
        if(form.Files.Count!=1)return Error("파일은 한 번에 하나씩 업로드하세요.");
        file=form.Files[0];size=file.Length;rawName=file.FileName;
    }
    string name;
    try { name=FilePolicy.Name(rawName); } catch(FilePolicyException e) { return Error(e.Message,e.Status); }
    if(size<=0)return Error("빈 파일은 첨부할 수 없습니다.");
    var maximum=attachmentPolicy.Limit;
    if(size>(streamed?maximum:AttachmentLimits.LegacyFile))return Error(streamed?$"파일당 {AttachmentLimits.Label(maximum)}까지 첨부할 수 있습니다.":"파일당 100MB까지 첨부할 수 있습니다.",413);
    var large=size>AttachmentLimits.LegacyFile;
    if(large&&!largeUpload.Wait(0)){c.Response.Headers.RetryAfter="2";return Error("대용량 파일을 전송 중입니다. 잠시 후 다시 시도하세요.",429);}
    var reserved=false;
    try
    {
        var owner = UserId(c);
        var staged = store.Query("SELECT COALESCE(SUM(Size),0) FROM Attachments a WHERE OwnerId=$id AND MessageId IS NULL AND NOT EXISTS(SELECT 1 FROM SurveyFiles WHERE AttachmentId=a.Id) AND DeletedAt IS NULL AND NOT EXISTS(SELECT 1 FROM SubmissionFiles sf WHERE sf.AttachmentId=a.Id)",
            r => r.GetInt64(0), ("$id", owner))[0];
        var stagedLimit=maximum+AttachmentLimits.DiskReserve;
        if (staged + size > stagedLimit) return Error("미전송 첨부가 너무 많습니다. 첨부를 정리하거나 메시지를 보내세요.", 413);
        lock(uploadDiskGate)
        {
            if(new DriveInfo(Path.GetPathRoot(store.Root)!).AvailableFreeSpace-reservedUploadBytes<size+AttachmentLimits.DiskReserve)
                return Error("서버 저장 공간이 부족합니다. 관리자에게 문의하세요.",507);
            reservedUploadBytes+=size;reserved=true;
        }
        var id = Guid.NewGuid().ToString("N");
        var path = Path.Combine(store.Files, id);
        var kept=false;
        using(var state=store.Open())StoredFiles.State(state,"office",id,"uploading");
        try
        {
            await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                if(file is null)await c.Request.Body.CopyToAsync(output,c.RequestAborted);
                else await file.CopyToAsync(output,c.RequestAborted);
                if(output.Length!=size)return Error("전송된 파일 크기가 일치하지 않습니다.");
            }
            using(var state=store.Open())StoredFiles.State(state,"office",id,"scanning");
            try { await FilePolicy.Scan(path, name, app.Environment.IsDevelopment(), builder.Configuration["School:ScannerPath"], c.RequestAborted); }
            catch (FilePolicyException e) { return Error(e.Message, e.Status); }
            string hash;
            await using(var input=File.OpenRead(path)) hash=Convert.ToHexString(await SHA256.HashDataAsync(input,c.RequestAborted));
            using var uploadDb=store.Open();using var uploadTx=uploadDb.BeginTransaction();
            using var uploadInsert=Store.Command(uploadDb,"""
                INSERT INTO Attachments(Id,OwnerId,Name,Size,UploadedAt,ExpiresAt)
                SELECT $id,$owner,$name,$size,$now,$expires WHERE
                (SELECT COALESCE(SUM(Size),0) FROM Attachments a WHERE OwnerId=$owner AND MessageId IS NULL AND NOT EXISTS(SELECT 1 FROM SurveyFiles WHERE AttachmentId=a.Id) AND DeletedAt IS NULL AND NOT EXISTS(SELECT 1 FROM SubmissionFiles sf WHERE sf.AttachmentId=a.Id))+$size <= $limit
                """, uploadTx,("$id", id), ("$owner", owner), ("$name", name), ("$size", size), ("$limit",stagedLimit),("$now", Maintenance.Now),("$expires",Maintenance.Now+(app.Environment.IsDevelopment()?Math.Max(1,builder.Configuration.GetValue("School:RetentionSeconds",2_592_000)):2_592_000)*1000L));
            if (uploadInsert.ExecuteNonQuery() == 0) return Error("미전송 첨부가 너무 많습니다.", 413);
            StoredFiles.State(uploadDb,"office",id,"ready",hash,uploadTx);uploadTx.Commit();kept=true;
            return Results.Ok(new { id, name, size });
        }
        finally { if(!kept){File.Delete(path);using var state=store.Open();StoredFiles.State(state,"office",id,"rejected");} }
    }
    finally
    {
        if(reserved)lock(uploadDiskGate)reservedUploadBytes-=size;
        if(large)largeUpload.Release();
    }
}).RequireRateLimiting("upload");
api.MapPost("/attachments/staged/check",(string[] ids,HttpContext c)=>
{
    if(ids.Length>10||ids.Any(id=>!Guid.TryParseExact(id,"N",out _)))return Error("첨부 목록을 확인하세요.");
    var now=Maintenance.Now;
    return Results.Ok(ids.Distinct().Where(id=>File.Exists(Path.Combine(store.Files,id))&&store.Query("""
        SELECT 1 FROM Attachments a WHERE Id=$id AND OwnerId=$owner AND MessageId IS NULL AND NOT EXISTS(SELECT 1 FROM SurveyFiles WHERE AttachmentId=a.Id) AND DeletedAt IS NULL
        AND ExpiresAt>$now AND UploadedAt>$cutoff AND NOT EXISTS(SELECT 1 FROM SubmissionFiles WHERE AttachmentId=a.Id)
        AND NOT EXISTS(SELECT 1 FROM ScheduledAttachments WHERE AttachmentId=a.Id)
        """,r=>r.GetInt32(0),("$id",id),("$owner",UserId(c)),("$now",now),("$cutoff",now-86_400_000)).Count>0).ToArray());
});
api.MapDelete("/attachments/{id}", (string id, HttpContext c) =>
{
    var changed = store.Execute("UPDATE Attachments SET DeletedAt=$now WHERE Id=$id AND OwnerId=$owner AND MessageId IS NULL AND NOT EXISTS(SELECT 1 FROM SurveyFiles WHERE AttachmentId=Attachments.Id) AND DeletedAt IS NULL AND NOT EXISTS(SELECT 1 FROM SubmissionFiles sf WHERE sf.AttachmentId=Attachments.Id) AND NOT EXISTS(SELECT 1 FROM ScheduledAttachments WHERE AttachmentId=Attachments.Id)",
        ("$now", Maintenance.Now), ("$id", id), ("$owner", UserId(c)));
    if (changed == 0) return Results.NotFound();
    File.Delete(Path.Combine(store.Files, id));
    return Results.Ok();
});

api.MapPost("/messages", (SendMessage request, HttpContext c, IHubContext<MessageHub> hub) => SendStoredMessage(request, c, hub));
api.MapPost("/chats/{roomId}/messages", (string roomId, ChatSend request, HttpContext c, IHubContext<MessageHub> hub) =>
    SendStoredMessage(new SendMessage(request.ClientId, "대화", request.Body, [], request.AttachmentIds, false, null), c, hub, roomId));
// Several teachers sending at once can find the database busy for a moment. The whole send is tried again then: the
// transaction was rolled back, and the request number makes a send that did go through answer as a duplicate.
IResult SendStoredMessage(SendMessage request, HttpContext c, IHubContext<MessageHub> hub, string? roomId = null,bool scheduledDelivery=false)
{
    for (var attempt = 1; ; attempt++)
    {
        try { return SendStoredMessageOnce(request, c, hub, roomId, scheduledDelivery); }
        catch (SqliteException busy) when (busy.SqliteErrorCode is 5 or 6 && attempt < 4)
        {
            app.Logger.LogWarning("Message send retried after a busy database ({ErrorCode}/{Extended}, attempt {Attempt})", busy.SqliteErrorCode, busy.SqliteExtendedErrorCode, attempt);
            Thread.Sleep(Random.Shared.Next(50, 150) * attempt);
        }
    }
}
IResult SendStoredMessageOnce(SendMessage request, HttpContext c, IHubContext<MessageHub> hub, string? roomId, bool scheduledDelivery)
{
    if (request.SubmissionDeadline is not null && roomId is not null) return Error("제출 요청은 쪽지에서 작성하세요.");
    if (request.SubmissionDeadline is { } rawDeadline)
    {
        if (rawDeadline < 0 || rawDeadline > 253_402_267_199_999) return Error("제출 마감 날짜를 확인하세요.");
        var day = TaskFeatures.KoreanDate(rawDeadline);
        request = request with { SubmissionDeadline = new DateTimeOffset(day.ToDateTime(new TimeOnly(23, 59, 59)), TimeSpan.FromHours(9)).ToUnixTimeMilliseconds() };
    }
    if (roomId is not null)
    {
        var room = store.Query("SELECT r.Name FROM ChatRooms r JOIN ChatMembers cm ON cm.RoomId=r.Id WHERE r.Id=$room AND cm.UserId=$user", r => r.GetString(0), ("$room", roomId), ("$user", UserId(c))).FirstOrDefault();
        if (room is null) return Results.NotFound();
        var members = store.Query("SELECT cm.UserId FROM ChatMembers cm JOIN Users u ON u.Id=cm.UserId WHERE RoomId=$room AND u.Active=1", r => r.GetString(0), ("$room", roomId));
        request = request with { Title = room, RecipientIds = members.ToArray(), All = false, Department = null };
        if (string.IsNullOrWhiteSpace(request.Body) && request.AttachmentIds is { Length: > 0 }) request = request with { Body = "첨부파일" };
    }
    if ((request.Title?.Length ?? 0) <= 200 && string.IsNullOrWhiteSpace(request.Title) && request.Body is { Length: <= 20_000 })
        request = request with { Title = MessageText.Excerpt(request.Body, 80) };
    if (!Guid.TryParse(request.ClientId, out _) || string.IsNullOrWhiteSpace(request.Title) || request.Title.Length > 200 ||
        string.IsNullOrWhiteSpace(request.Body) || request.Body.Length > 20_000 || request.RecipientIds is null || request.AttachmentIds is null ||
        request.RecipientIds.Length > 1000 || request.AttachmentIds.Length > 10 || (request.Department?.Length ?? 0) > 50)
        return Error("제목·본문·수신자를 확인하세요. 첨부는 최대 10개입니다.");
    var sender = store.GetUser(UserId(c))!;
    if (!MessageFormatRules.Valid(request.Format, request.Body!)) return Error("본문 서식과 내용을 확인하세요.");
    // A picture in the body must be one of this message's own attachments, so readers can only be shown what they may download.
    if (MessageFormatRules.Images(request.Format).Any(image => !request.AttachmentIds.Contains(image))) return Error("본문 그림을 첨부에서 찾지 못했습니다. 그림을 다시 넣어 주세요.");
    if(request.ScheduledAt is not null)return roomId is null?scheduled.Add(request,c):Error("채팅에는 예약 발송을 사용할 수 없습니다.");
    if(!scheduledDelivery&&scheduled.Exists(sender.Id,request.ClientId!))return Error("예약에 사용한 요청 번호로 즉시 전송할 수 없습니다.",409);
    // Preserve fingerprints for ordinary messages queued by an older desktop version.
    var fingerprintJson = roomId is null ? request.SubmissionDeadline is null ? JsonSerializer.Serialize(new
    { request.Title, request.Body, request.All, request.Department, recipients = request.RecipientIds.Distinct().Order(), attachments = request.AttachmentIds.Distinct().Order() }) : JsonSerializer.Serialize(new
    { request.Title, request.Body, request.All, request.Department, request.SubmissionDeadline, recipients = request.RecipientIds.Distinct().Order(), attachments = request.AttachmentIds.Distinct().Order() }) : JsonSerializer.Serialize(new
    { request.Title, request.Body, request.All, request.Department, roomId, recipients = request.RecipientIds.Distinct().Order(), attachments = request.AttachmentIds.Distinct().Order() });
    if (request.Format is not null) fingerprintJson += JsonSerializer.Serialize(request.Format);
    var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprintJson)));
    string id;
    List<string> recipients;
    using (var connection = store.Open())
    using (var transaction = connection.BeginTransaction())
    {
        using(var authorized=Store.Command(connection,"SELECT 1 FROM Users WHERE Id=$id AND Active=1 AND SessionVersion=$version",transaction,("$id",sender.Id),("$version",c.User.FindFirstValue("version"))))if(authorized.ExecuteScalar() is null)return Error("계정 상태가 변경되었습니다. 다시 로그인하세요.",401);
        using (var existing = Store.Command(connection, "SELECT Id,Fingerprint FROM Messages WHERE SenderId=$sender AND ClientId=$client", transaction,
            ("$sender", sender.Id), ("$client", request.ClientId)))
        using (var reader = existing.ExecuteReader())
            if (reader.Read()) return reader.GetString(1) == fingerprint ? Results.Ok(new { id = reader.GetString(0), duplicate = true }) : Error("같은 요청 번호로 다른 메시지를 보낼 수 없습니다.", 409);
        var active = store.Users().Where(u => u.Active).ToList();
        if (request.SubmissionDeadline is { } deadline && (deadline <= Maintenance.Now || TaskFeatures.KoreanDate(deadline) > TaskFeatures.KoreanDate(Maintenance.Now).AddDays(366))) return Error("제출 마감은 오늘 이후 1년 이내로 지정하세요.");
        recipients = request.RecipientIds.Distinct().ToList();
        if (recipients.Any(id => active.All(u => u.Id != id))) return Error("존재하지 않거나 비활성화된 수신자입니다.");
        if (!string.IsNullOrEmpty(request.Department)) recipients.AddRange(active.Where(u => u.Department == request.Department).Select(u => u.Id));
        if (request.All) recipients.AddRange(active.Select(u => u.Id));
        recipients = recipients.Distinct().ToList();
        if (recipients.Count == 0) return Error("받는 사람을 선택하세요.");
        if (request.SubmissionDeadline is not null && recipients.All(u => u == sender.Id)) return Error("본인 외의 제출 대상자를 선택하세요.");
        if ((request.All || (roomId is null && active.Count > 1 && recipients.Count == active.Count)) && !sender.CanBroadcast && !sender.IsAdmin)
            return Error("전체 발송 권한이 없습니다.", 403);
        long total = 0;
        foreach (var fileId in request.AttachmentIds.Distinct())
        {
            using var command = Store.Command(connection, "SELECT Size FROM Attachments a WHERE Id=$id AND OwnerId=$owner AND MessageId IS NULL AND NOT EXISTS(SELECT 1 FROM SurveyFiles WHERE AttachmentId=a.Id) AND DeletedAt IS NULL AND ExpiresAt>$now AND (UploadedAt>$cutoff OR $scheduled=1 AND EXISTS(SELECT 1 FROM ScheduledAttachments sa JOIN ScheduledMessages sm ON sm.Id=sa.ScheduleId WHERE sa.AttachmentId=a.Id AND sm.SenderId=$owner AND sm.ClientId=$client AND sm.State='pending')) AND NOT EXISTS(SELECT 1 FROM SubmissionFiles sf WHERE sf.AttachmentId=a.Id) AND NOT EXISTS(SELECT 1 FROM ScheduledAttachments sa JOIN ScheduledMessages sm ON sm.Id=sa.ScheduleId WHERE sa.AttachmentId=a.Id AND ($scheduled=0 OR sm.SenderId!=$owner OR sm.ClientId!=$client))", transaction,
                ("$id", fileId), ("$owner", sender.Id), ("$cutoff", Maintenance.Now - 86_400_000),("$now",Maintenance.Now),("$scheduled",scheduledDelivery),("$client",request.ClientId));
            var size = command.ExecuteScalar();
            if (size is null || !Guid.TryParseExact(fileId, "N", out _) || !File.Exists(Path.Combine(store.Files, fileId))) return Error("사용할 수 없는 첨부파일입니다.");
            total += Convert.ToInt64(size);
        }
        var maximum=scheduledDelivery?AttachmentLimits.Maximum:attachmentPolicy.Limit;
        if (total > maximum) return Error($"메시지당 첨부 합계는 {AttachmentLimits.Label(maximum)}입니다.", 413);
        id = Guid.NewGuid().ToString("N");
        var now = Maintenance.Now;
        using (var insert = Store.Command(connection, "INSERT INTO Messages(Id,SenderId,ClientId,Fingerprint,Title,Body,CreatedAt) VALUES($id,$sender,$client,$fingerprint,$title,$body,$now)", transaction,
            ("$id", id), ("$sender", sender.Id), ("$client", request.ClientId), ("$fingerprint", fingerprint), ("$title", request.Title.Trim()), ("$body", request.Body), ("$now", now))) insert.ExecuteNonQuery();
        if (request.Format is not null)
        {
            using var format = Store.Command(connection, "INSERT INTO MessageFormats VALUES($id,$payload)", transaction, ("$id", id), ("$payload", JsonSerializer.Serialize(request.Format)));
            format.ExecuteNonQuery();
        }
        foreach (var recipient in recipients)
        {
            using var insert = Store.Command(connection, "INSERT INTO Recipients(MessageId,UserId) VALUES($message,$user)", transaction, ("$message", id), ("$user", recipient));
            insert.ExecuteNonQuery();
        }
        var seconds = app.Environment.IsDevelopment() ? Math.Max(1, builder.Configuration.GetValue("School:RetentionSeconds", 2_592_000)) : 2_592_000;
        foreach (var fileId in request.AttachmentIds.Distinct())
        {
            using var update = Store.Command(connection, "UPDATE Attachments SET MessageId=$message,ExpiresAt=MIN(COALESCE(ExpiresAt,UploadedAt+2592000000),$expires) WHERE Id=$id", transaction,
                ("$message", id), ("$expires", now + seconds * 1000L), ("$id", fileId));
            update.ExecuteNonQuery();
        }
        if (roomId is not null)
        {
            using var entry = Store.Command(connection, "INSERT INTO ChatEntries(RoomId,MessageId) VALUES($room,$message)", transaction, ("$room", roomId), ("$message", id)); entry.ExecuteNonQuery();
            // A one-to-one room someone cleared from their list comes back with the next message.
            using var show = Store.Command(connection, "UPDATE ChatMembers SET Hidden=0 WHERE RoomId=$room AND Hidden=1", transaction, ("$room", roomId)); show.ExecuteNonQuery();
        }
        if (request.SubmissionDeadline is { } due)
        {
            using var taskRequest = Store.Command(connection, "INSERT INTO SubmissionRequests(MessageId,Deadline) VALUES($id,$due)", transaction, ("$id", id), ("$due", due)); taskRequest.ExecuteNonQuery();
            foreach (var recipient in recipients.Where(u => u != sender.Id))
            { using var target = Store.Command(connection, "INSERT INTO SubmissionTargets(RequestId,UserId) VALUES($id,$user)", transaction, ("$id", id), ("$user", recipient)); target.ExecuteNonQuery(); }
        }
        foreach (var recipient in recipients)
            MessageDelivery.Enqueue(connection, transaction, "message:" + id + ":" + recipient, recipient, roomId is null ? "NewMessage" : "ChatChanged", roomId ?? id, now);
        if(!recipients.Contains(sender.Id))MessageDelivery.Enqueue(connection,transaction,"sent:"+id+":"+sender.Id,sender.Id,"SentMessage",id,now);
        transaction.Commit();
    }
    if (roomId is not null)
    {
        // The talk itself goes straight to the room's members, so their programs add one line instead of fetching the room
        // again. ChatChanged (queued above) still follows, for older programs and for a computer that was not connected.
        var entry = store.Query("SELECT ce.Sequence,m.CreatedAt,m.Body FROM ChatEntries ce JOIN Messages m ON m.Id=ce.MessageId WHERE ce.MessageId=$id",
            r => new { sequence = r.GetInt64(0), createdAt = r.GetInt64(1), body = r.GetString(2) }, ("$id", id)).FirstOrDefault();
        if (entry is not null)
        {
            var attachments = store.Query("SELECT Id,Name,Size,ExpiresAt,DeletedAt FROM Attachments WHERE MessageId=$message", a => new { id = a.GetString(0), name = a.GetString(1), size = a.GetInt64(2), expiresAt = a.GetInt64(3), expired = a.GetInt64(3) <= Maintenance.Now || !a.IsDBNull(4) }, ("$message", id));
            _ = hub.Clients.Groups(recipients).SendAsync("ChatEntry", roomId, new { entry.sequence, id, senderId = sender.Id, senderName = sender.Name, entry.body, entry.createdAt, attachments });
        }
    }
    return Results.Ok(new { id, duplicate = false });
}
api.MapGet("/messages", (HttpContext c, string? box, string? q, string? person, long? from, long? to, int? offset) =>
{
    if ((q?.Length ?? 0) > 200) return Error("검색어는 200자 이내입니다.");
    var sent = box == "sent";
    var sql = $"""
        SELECT m.Id,m.Title,m.Body,m.CreatedAt,u.Name,
          (SELECT ReadAt FROM Recipients WHERE MessageId=m.Id AND UserId=$user),
          (SELECT COUNT(*) FROM Recipients WHERE MessageId=m.Id),
          CASE WHEN m.SenderId=$user THEN (SELECT COUNT(*) FROM Recipients WHERE MessageId=m.Id AND ReadAt IS NOT NULL) ELSE 0 END,
          (SELECT COUNT(*) FROM Attachments WHERE MessageId=m.Id),m.SenderId,
          {MessageStorage.Kept}
        FROM Messages m JOIN Users u ON u.Id=m.SenderId
        WHERE
        """ + (box == "conversation" ? " (m.SenderId=$user OR EXISTS(SELECT 1 FROM Recipients r WHERE r.MessageId=m.Id AND r.UserId=$user)) " : sent ? " m.SenderId=$user " : " EXISTS(SELECT 1 FROM Recipients r WHERE r.MessageId=m.Id AND r.UserId=$user) ") +
        " AND NOT EXISTS(SELECT 1 FROM MessageRecalls mr WHERE mr.MessageId=m.Id) AND NOT EXISTS(SELECT 1 FROM ChatEntries ce WHERE ce.MessageId=m.Id) AND NOT EXISTS(SELECT 1 FROM MessageDeletions md WHERE md.UserId=$user AND md.MessageId=m.Id) AND ($person='' OR m.SenderId=$person OR EXISTS(SELECT 1 FROM Recipients r WHERE r.MessageId=m.Id AND r.UserId=$person)) " +
        (box == "unread" ? " AND EXISTS(SELECT 1 FROM Recipients r WHERE r.MessageId=m.Id AND r.UserId=$user AND r.ReadAt IS NULL) " : "") +
        " AND ($q='' OR instr(u.Name,$q)>0 OR (NOT " + MessageStorage.Kept + " AND (instr(m.Title,$q)>0 OR instr(m.Body,$q)>0))) AND m.CreatedAt>=$from AND m.CreatedAt<=$to ORDER BY m.CreatedAt DESC,m.Id DESC LIMIT 100 OFFSET $offset";
    var rows = store.Query(sql, r => new
    {
        id = r.GetString(0), title = r.GetBoolean(10) ? "" : r.GetString(1), preview = r.GetBoolean(10) ? "" : MessageText.Excerpt(r.GetString(2)),
        createdAt = r.GetInt64(3), senderName = r.GetString(4), readAt = r.IsDBNull(5) ? (long?)null : r.GetInt64(5),
        recipientCount = r.GetInt32(6), readCount = r.GetInt32(7), attachmentCount = r.GetInt32(8), senderId = r.GetString(9)
    }, ("$user", UserId(c)), ("$q", q ?? ""), ("$person", person ?? ""), ("$from", from ?? 0), ("$to", to ?? long.MaxValue), ("$offset", Math.Clamp(offset ?? 0, 0, 1_000_000)));
    return Results.Ok(rows);
});
api.MapGet("/messages/{id}", (string id, bool? peek, HttpContext c) =>
{
    // peek lets a PC save its copy of a new message without marking it read.
    using(var opened=store.Open())using(var tx=opened.BeginTransaction()){if(!MessageRecall.Read(opened,tx,id,UserId(c),peek!=true))return Results.NotFound();tx.Commit();}
    var messages = store.Query($"""
        SELECT m.Id,m.SenderId,u.Name,m.Title,m.Body,m.CreatedAt,f.Payload,
          {MessageStorage.Kept}
        FROM Messages m JOIN Users u ON u.Id=m.SenderId LEFT JOIN MessageFormats f ON f.MessageId=m.Id
        WHERE m.Id=$id AND (m.SenderId=$user OR EXISTS(SELECT 1 FROM Recipients WHERE MessageId=m.Id AND UserId=$user))
        """, r => new { id = r.GetString(0), senderId = r.GetString(1), senderName = r.GetString(2), title = r.GetBoolean(7) ? "" : r.GetString(3), body = r.GetBoolean(7) ? "" : r.GetString(4), createdAt = r.GetInt64(5), format = r.GetBoolean(7) || r.IsDBNull(6) ? null : JsonSerializer.Deserialize<MessageFormat>(r.GetString(6)), purged = r.GetBoolean(7) || r.GetString(4).Length == 0 }, ("$id", id), ("$user", UserId(c)));
    if (messages.Count == 0) return Results.NotFound();
    var attachments = store.Query("SELECT Id,Name,Size,ExpiresAt,DeletedAt FROM Attachments WHERE MessageId=$id", r => new
    { id = r.GetString(0), name = r.GetString(1), size = r.GetInt64(2), expiresAt = r.GetInt64(3), expired = r.GetInt64(3) <= Maintenance.Now || !r.IsDBNull(4) }, ("$id", id));
    // Who has read it is the sender's to see: the other recipients get the names, and a read time only for themselves.
    var me = UserId(c); var sender = messages[0].senderId == me;
    var recipients = store.Query("SELECT u.Id,u.Name,u.Department,r.ReadAt FROM Recipients r JOIN Users u ON u.Id=r.UserId WHERE r.MessageId=$id ORDER BY u.Name", r => new
    { id = r.GetString(0), name = r.GetString(1), department = r.GetString(2), readAt = r.IsDBNull(3) || !sender && r.GetString(0) != me ? (long?)null : r.GetInt64(3) }, ("$id", id));
    var submissionRequestId = store.Query("SELECT MessageId FROM SubmissionRequests WHERE MessageId=$id UNION SELECT RequestId FROM SubmissionReminders WHERE MessageId=$id", r => r.GetString(0), ("$id", id)).FirstOrDefault();
    return Results.Ok(new { message = messages[0], attachments, recipients, submissionRequest = submissionRequestId is not null, submissionRequestId });
});
api.MapGet("/messages/changes", (HttpContext c, long? after) =>
{
    if (after < 0) return Error("동기화 위치를 확인하세요.");
    var events = store.Query("SELECT Sequence,Kind,ResourceId,CreatedAt FROM MessageEvents WHERE RecipientId=$user AND Sequence>$after ORDER BY Sequence LIMIT 200",
        r => new { sequence=r.GetInt64(0), kind=r.GetString(1), resourceId=r.GetString(2), createdAt=r.GetInt64(3) }, ("$user", UserId(c)), ("$after", after ?? 0));
    return Results.Ok(new { events, cursor=events.LastOrDefault()?.sequence ?? after ?? 0, hasMore=events.Count==200 });
});
api.MapPost("/messages/{id}/read", (string id, HttpContext c) =>
{
    using var connection=store.Open();using var transaction=connection.BeginTransaction();
    if(!MessageRecall.Read(connection,transaction,id,UserId(c)))return Results.NotFound();
    transaction.Commit();return Results.Ok();
});
api.MapGet("/attachments/{id}/download", (string id, HttpContext c) =>
{
    var rows = store.Query("""
        SELECT a.Name,a.ExpiresAt,a.DeletedAt FROM Attachments a
        WHERE a.Id=$id AND (
          EXISTS(SELECT 1 FROM Messages m WHERE m.Id=a.MessageId AND NOT EXISTS(SELECT 1 FROM MessageRecalls WHERE MessageId=m.Id) AND (m.SenderId=$user OR EXISTS(SELECT 1 FROM Recipients WHERE MessageId=m.Id AND UserId=$user))) OR
          EXISTS(SELECT 1 FROM SubmissionFiles sf JOIN Submissions s ON s.Id=sf.SubmissionId JOIN Messages m ON m.Id=s.RequestId WHERE sf.AttachmentId=a.Id AND NOT EXISTS(SELECT 1 FROM SubmissionWithdrawals w WHERE w.SubmissionId=s.Id) AND (s.UserId=$user OR m.SenderId=$user)) OR
          EXISTS(SELECT 1 FROM SurveyFiles vf JOIN Surveys v ON v.Id=vf.SurveyId WHERE vf.AttachmentId=a.Id AND (v.OwnerId=$user OR EXISTS(SELECT 1 FROM SurveyTargets WHERE SurveyId=v.Id AND UserId=$user))))
        """, r => new { name = r.GetString(0), expires = r.GetInt64(1), deleted = !r.IsDBNull(2) }, ("$id", id), ("$user", UserId(c)));
    if (rows.Count == 0) return Results.NotFound();
    if (rows[0].expires <= Maintenance.Now || rows[0].deleted) return Error("첨부파일 보관 기간이 만료되었습니다.", 410);
    if (!Guid.TryParseExact(id, "N", out _)) return Results.NotFound();
    var path = Path.Combine(store.Files, id);
    using var verification=store.Open();
    if (!StoredFiles.Ready(verification,"office",id,path,out var hash)) return Error("첨부파일이 없거나 무결성 검사를 통과하지 못했습니다.", 410);
    var source=store.Query("SELECT MessageId FROM Attachments WHERE Id=$id AND MessageId IS NOT NULL UNION SELECT s.RequestId FROM SubmissionFiles sf JOIN Submissions s ON s.Id=sf.SubmissionId WHERE sf.AttachmentId=$id",r=>r.GetString(0),("$id",id)).FirstOrDefault();
    if(source is not null)using(var opened=store.Open())using(var tx=opened.BeginTransaction()){if(!MessageRecall.Read(opened,tx,source,UserId(c)))return Results.NotFound();tx.Commit();}
    var tag=hash is null?null:new Microsoft.Net.Http.Headers.EntityTagHeaderValue($"\"{hash}\"");
    return Results.File(path,"application/octet-stream",rows[0].name,entityTag:tag,enableRangeProcessing:tag is not null);
});

var adminApi = app.MapGroup("/api/admin").RequireAuthorization("Admin");
// A staff or org chart change reaches every open messenger at once: their people and folders reload on PresenceChanged.
adminApi.AddEndpointFilter(async (context, next) =>
{
    var result = await next(context);
    var request = context.HttpContext.Request; var path = request.Path.Value ?? "";
    if (!HttpMethods.IsGet(request.Method) && result is Microsoft.AspNetCore.Http.IStatusCodeHttpResult { StatusCode: >= 200 and < 300 }
        && (path.Contains("/users", StringComparison.Ordinal) || path.Contains("/staff", StringComparison.Ordinal) || path.Contains("/roster-folders", StringComparison.Ordinal) || path.Contains("/registrations", StringComparison.Ordinal)))
        try { await context.HttpContext.RequestServices.GetRequiredService<IHubContext<MessageHub>>().Clients.All.SendAsync("PresenceChanged"); }
        catch (Exception) { /* Messengers also reload the list when they sign in or someone comes online. */ }
    return result;
});
AttachmentPolicy.Map(api,adminApi,attachmentPolicy);
StaffAccounts.Map(app,adminApi,store,hasher);
OfficeFeatures.Map(api,adminApi,store);
CourseSelection.Map(api,store,deploymentReview,app.Configuration,app.Environment,hasher);
CollaborationFeatures.Map(api, store);
TaskFeatures.Map(api, store);
SubmissionFeatures.Map(api, store, app.Configuration, app.Environment);
scheduled.Map(api);
MessageRecall.Map(api,store);
MessageStorage.Map(api,store);
adminApi.MapGet("/registrations", () => store.PendingRegistrations().Select(r => new { r.Id, r.Username, r.Name, r.Department, r.CreatedAt }));
adminApi.MapPost("/registrations/{id}/approve", (string id) => DecideRegistration(id, true));
adminApi.MapPost("/registrations/{id}/reject", (string id) => DecideRegistration(id, false));
IResult DecideRegistration(string id, bool approve)
{
    using var connection = store.Open(); using var transaction = connection.BeginTransaction();
    Registration registration;
    using (var command = Store.Command(connection, "SELECT * FROM Registrations WHERE Id=$id AND Status='pending'", transaction, ("$id", id)))
    using (var reader = command.ExecuteReader())
    { if (!reader.Read()) return Error("처리할 승인 대기 신청이 없습니다.", 409); registration = Store.ReadRegistration(reader); }
    if (approve)
    {
        using var create = Store.Command(connection, "INSERT INTO Users(Id,Username,Name,Department,PasswordHash,IsAdmin,CanBroadcast) VALUES($id,$username,$name,$department,$hash,0,0)", transaction,
            ("$id", registration.Id), ("$username", registration.Username), ("$name", registration.Name), ("$department", registration.Department), ("$hash", registration.PasswordHash));
        try { create.ExecuteNonQuery(); } catch (SqliteException error) when (error.SqliteErrorCode == 19) { return Error("동일한 계정이 이미 등록되었습니다. 신청 정보를 확인하세요.", 409); }
    }
    using var decide = Store.Command(connection, "UPDATE Registrations SET Status=$status WHERE Id=$id", transaction, ("$status", approve ? "approved" : "rejected"), ("$id", id));
    decide.ExecuteNonQuery(); transaction.Commit(); return Results.Ok();
}
// The server account: the administrator account created on the first run (its login name is School__AdminUsername, admin by default).
store.Execute("INSERT OR IGNORE INTO BackendRoot(UserId) SELECT Id FROM Users WHERE Username=$name AND IsAdmin=1 AND NOT EXISTS(SELECT 1 FROM BackendRoot)", ("$name", builder.Configuration["School:AdminUsername"] ?? "admin"));
store.Execute("INSERT OR IGNORE INTO BackendRoot(UserId) SELECT Id FROM Users WHERE IsAdmin=1 AND Deleted=0 AND NOT EXISTS(SELECT 1 FROM BackendRoot) ORDER BY rowid LIMIT 1");
bool Root(HttpContext c)=>store.Query("SELECT 1 FROM BackendRoot WHERE UserId=$id",r=>r.GetInt32(0),("$id",UserId(c))).Count==1;
adminApi.MapGet("/users", () => store.Users().Select(PublicUser));
adminApi.MapGet("/roster-folders", roster.Read);
adminApi.MapPut("/roster-folders", (RosterFolders request, HttpContext c) => roster.Save(request, UserId(c)));
adminApi.MapPost("/users", IResult (CreateUser request,HttpContext c) =>
{
    if(request.IsAdmin&&!Root(c))return Error("관리자 권한은 서버 PC의 관리자 프로그램에서 줍니다.",403);
    if (!ValidProfile(request.Username, request.Name, request.Department) || !ValidPassword(request.Password)) return Error("로그인 이름은 띄어쓰기 없이 2~50자(한글·영문·숫자·._-), 이름·부서는 1~50자, 비밀번호는 8~128자입니다.");
    if (store.FindUser(request.Username!) is not null) return Error("이미 사용 중인 로그인 이름입니다.", 409);
    var user = new User(Guid.NewGuid().ToString("N"), request.Username!, request.Name!.Trim(), request.Department!.Trim(), "", request.IsAdmin, request.CanBroadcast, true, 1, 0, 0);
    try { InsertUser(store, user, hasher.HashPassword(user, request.Password!)); }
    catch (SqliteException e) when (e.SqliteErrorCode == 19) { return Error("이미 사용 중인 로그인 이름입니다.", 409); }
    return Results.Ok(PublicUser(user));
});
adminApi.MapPatch("/users/{id}", IResult (string id, UpdateUser request, HttpContext c) =>
{
    var user = store.GetUser(id);
    if (user is null) return Results.NotFound();
    // A teacher administrator keeps the school's details up to date for everyone, administrators included; giving or taking
    // administration, and stopping an administrator's account, stay with the administrator program on the server PC.
    if(!Root(c)&&(request.IsAdmin!=user.IsAdmin||user.IsAdmin&&(request.Active!=user.Active||request.CanBroadcast!=user.CanBroadcast)))return Error("관리자 권한을 주거나 빼는 일과 관리자 계정을 멈추는 일은 서버 PC의 관리자 프로그램에서 합니다.",403);
    if(request.IsAdmin&&StaffAccounts.Get(store,id)?.SharedPassword==true)return Error("초기 비밀번호 상태인 계정에는 관리자 권한을 부여할 수 없습니다. 별도의 관리자 계정을 사용하세요.");
    if(store.Query("SELECT 1 FROM BackendRoot WHERE UserId=$id",r=>r.GetInt32(0),("$id",id)).Count==1&&(!request.Active||!request.IsAdmin))return Error("최고관리자 계정을 비활성화하거나 권한을 해제할 수 없습니다.",403);
    if(!string.IsNullOrEmpty(request.Password)&&StaffAccounts.Get(store,id) is not null)return Error("사전 등록된 교사는 계정 초기화로 비밀번호를 되돌리세요.");
    if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Length > 50 || string.IsNullOrWhiteSpace(request.Department) || request.Department.Length > 50 ||
        (request.Position is not null&&!StaffAccounts.Position(request.Position))||!StaffAccounts.Homeroom(request.Homeroom?.Trim())||(!string.IsNullOrEmpty(request.Password) && !ValidPassword(request.Password))) return Error("이름·부서·직책·비밀번호와 담임 학반(예: 3-1) 형식을 확인하세요.");
    if (id == UserId(c) && (!request.Active || !request.IsAdmin)) return Error("자신의 관리자 권한을 해제하거나 계정을 비활성화할 수 없습니다.");
    // Only a change of access signs the person out (a new password, a stopped account, administration or 전체 메시지 changed).
    // A name, department, position or homeroom does not: editing them, one's own row included, kept signing people out.
    var access=!string.IsNullOrEmpty(request.Password)||request.Active!=user.Active||request.IsAdmin!=user.IsAdmin||request.CanBroadcast!=user.CanBroadcast;
    store.Execute("UPDATE Users SET Name=$name,Department=$department,Position=$position,Homeroom=$homeroom,Active=$active,IsAdmin=$admin,CanBroadcast=$broadcast,PasswordHash=$hash,SessionVersion=SessionVersion+$bump,FailedAttempts=0,LockedUntil=0 WHERE Id=$id",
        ("$name", request.Name.Trim()), ("$department", request.Department.Trim()),("$position",(request.Position??user.Position).Trim()),("$homeroom",(request.Homeroom??user.Homeroom).Trim()), ("$active", request.Active), ("$admin", request.IsAdmin), ("$broadcast", request.CanBroadcast),
        ("$hash", string.IsNullOrEmpty(request.Password) ? user.PasswordHash : hasher.HashPassword(user, request.Password)), ("$bump", access ? 1 : 0), ("$id", id));
    if (request.Active != user.Active) store.Execute("INSERT INTO OfficeAudit(ActorId,Action,ResourceId,CreatedAt) VALUES($actor,$action,$id,$now)", ("$actor", UserId(c)), ("$action", request.Active ? "staff.resume" : "staff.stop"), ("$id", id), ("$now", Maintenance.Now));
    return Results.Ok();
});
// 계정 삭제: only a stopped account, never the top administrator or oneself, an administrator account only by the top
// administrator. Name, department, title, login name and password go; permissions, seat and folders go; messages and
// events stay and show "삭제된 사용자". It cannot be undone.
adminApi.MapPost("/users/{id}/delete", IResult (string id, HttpContext c) =>
{
    var user = store.GetUser(id);
    if (user is null || store.Query("SELECT Deleted FROM Users WHERE Id=$id", r => r.GetBoolean(0), ("$id", id))[0]) return Results.NotFound();
    if (id == UserId(c) || store.Query("SELECT 1 FROM BackendRoot WHERE UserId=$id", r => r.GetInt32(0), ("$id", id)).Count == 1) return Error("이 계정은 삭제할 수 없습니다.", 403);
    if (user.IsAdmin && !Root(c)) return Error("관리자 계정은 서버 PC의 관리자 프로그램에서 삭제합니다.", 403);
    if (user.Active) return Error("먼저 ‘사용 중지’한 계정만 삭제할 수 있습니다.");
    using var db = store.Open();
    using var tx = db.BeginTransaction();
    void Run(string sql) { using var command = Store.Command(db, sql, tx, ("$id", id), ("$name", "deleted-" + id), ("$hash", hasher.HashPassword(user, Convert.ToHexString(RandomNumberGenerator.GetBytes(32))))); command.ExecuteNonQuery(); }
    Run("UPDATE Users SET Username=$name,Name='삭제된 사용자',Department='',Position='',Homeroom='',PasswordHash=$hash,IsAdmin=0,CanBroadcast=0,Active=0,Deleted=1,SessionVersion=SessionVersion+1 WHERE Id=$id");
    foreach (var table in new[] { "StaffProfiles", "OfficePermissions", "TimetableManagers" }) Run($"DELETE FROM {table} WHERE UserId=$id");
    RosterFolderStore.Remove(db, tx, id);
    using (var audit = Store.Command(db, "INSERT INTO OfficeAudit(ActorId,Action,ResourceId,CreatedAt) VALUES($actor,'staff.delete',$id,$now)", tx, ("$actor", UserId(c)), ("$id", id), ("$now", Maintenance.Now))) audit.ExecuteNonQuery();
    tx.Commit();
    return Results.Ok();
});
adminApi.MapGet("/status", (Maintenance maintenance, Presence presence) =>
{
    var drive = new DriveInfo(Path.GetPathRoot(store.Root)!);
    return Results.Ok(new { online = presence.Connections.Values.Distinct().Count(), users = store.Users().Count(u => u.Active),
        filesBytes = Directory.EnumerateFiles(store.Files).Sum(f => new FileInfo(f).Length), freeBytes = drive.AvailableFreeSpace,
        maintenance.LastCleanup, maintenance.LastBackup, maintenance.LastError,
        attachmentBackup = store.AttachmentBackupEnabled, retentionDays = 30, messageRetention = "각 PC에 저장 · 모두 저장하면 서버 본문 삭제(최대 30일)" });
});
adminApi.MapPost("/maintenance", (Maintenance maintenance) => { maintenance.Cleanup(); maintenance.Backup(); return Results.Ok(); });
app.MapHub<MessageHub>("/hub", options => options.CloseOnAuthenticationExpiration = true);
app.MapHub<RemoteHub>("/remote", options => { options.CloseOnAuthenticationExpiration = true; options.ApplicationMaxBufferSize = 4096; options.TransportMaxBufferSize = 4096; });
// Cleanup before accepting connections also handles expiry while the server was offline.
app.Services.GetRequiredService<Maintenance>().Cleanup();
Timetables.Map(app, app.Services.GetRequiredService<Timetables>());
SchoolFeatures.Map(app, store, app.Services.GetRequiredService<Timetables>());
BackendOperations.Map(app,store.Open);
DeploymentReview.Map(app,deploymentReview);
DeviceSessions.Map(app,store.Open);
FeedbackReports.Map(app);
ManagedServerLifetime.Attach(app);
app.Run();

static string UserId(HttpContext c) => c.User.FindFirstValue(ClaimTypes.NameIdentifier)!;
object PublicUser(User u)
{var profile=StaffAccounts.Get(store,u.Id);return new { u.Id, u.Username, u.Name, u.Department,u.Position,u.Homeroom, u.IsAdmin, u.CanBroadcast, u.Active, activationRequired=profile?.NeedsActivation==true,seatIp=profile?.SeatIp,sharedPassword=profile?.SharedPassword==true,passwordChangeRequired=profile is{SharedPassword:true,NeedsActivation:false} };}
static IResult Error(string message, int status = 400) => Results.Json(new { error = message }, statusCode: status);
static bool ValidPassword(string? password) => StaffAccounts.PersonalPassword(password);
static bool ValidProfile(string? username, string? name, string? department) => StaffAccounts.LoginName(username) &&
    !string.IsNullOrWhiteSpace(name) && name.Length <= 50 && !string.IsNullOrWhiteSpace(department) && department.Length <= 50;
static void InsertUser(Store store, User u, string hash) => store.Execute("INSERT INTO Users(Id,Username,Name,Department,PasswordHash,IsAdmin,CanBroadcast) VALUES($id,$username,$name,$department,$hash,$admin,$broadcast)",
    ("$id", u.Id), ("$username", u.Username), ("$name", u.Name), ("$department", u.Department), ("$hash", hash), ("$admin", u.IsAdmin), ("$broadcast", u.CanBroadcast));
record Login(string? Username, string? Password, bool RememberLogin = false);
record RegistrationRequest(string? Username, string? Name, string? Department, string? Password);
record PasswordChange(string? CurrentPassword, string? NewPassword);
record SendMessage(string? ClientId, string? Title, string? Body, string[]? RecipientIds, string[]? AttachmentIds, bool All, string? Department, long? SubmissionDeadline = null,long? ScheduledAt=null,[property: System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] MessageFormat? Format=null);
record CreateUser(string? Username, string? Name, string? Department, string? Password, bool IsAdmin, bool CanBroadcast);
record UpdateUser(string? Name, string? Department, string? Password, bool IsAdmin, bool CanBroadcast, bool Active,string? Position=null,string? Homeroom=null);
record DevClock(long? At);
