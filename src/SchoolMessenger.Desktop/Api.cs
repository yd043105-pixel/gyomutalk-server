using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using SchoolMessenger.Contracts;
using SchoolMessenger.Shared;

namespace SchoolMessenger.Desktop;

public sealed class Api : IDisposable
{
    // Network failures in words a teacher can act on; everything else already carries a Korean message from the server or the app.
    public static string Explain(Exception error) => error switch
    {
        HttpRequestException { InnerException: System.Security.Authentication.AuthenticationException } => "학교 서버의 보안 인증서를 확인하지 못했습니다. 관리자에게 연결 확인 코드를 문의하세요.",
        HttpRequestException => "학교 서버에 연결하지 못했습니다. 서버 주소가 맞는지, 서버 PC가 켜져 있는지 확인하세요.",
        TaskCanceledException or TimeoutException => "학교 서버가 응답하지 않습니다. 잠시 후 다시 시도하세요.",
        _ => error.Message
    };
    // Every window shows error.Message, so a dropped connection is rethrown with the words above instead of Windows' own
    // socket text. The exception type and its inner error stay the same, so code that tells failures apart keeps working.
    internal static bool Network(Exception error) => error is HttpRequestException or TaskCanceledException or TimeoutException;
    static Exception Rephrase(Exception error) => error switch
    {
        HttpRequestException e => new HttpRequestException(Explain(e), e.InnerException, e.StatusCode),
        TaskCanceledException e => new TaskCanceledException(Explain(e), e.InnerException),
        _ => new TimeoutException(Explain(error), error.InnerException)
    };

    public CookieContainer Cookies { get; } = new();
    public Uri Address { get; }
    public HttpClient Http { get; }
    readonly HttpClient transfers;
    public Session? Session { get; private set; }
    public long AttachmentLimit { get; private set; }=AttachmentLimits.Message;
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal static JsonSerializerOptions JsonOptions => Json;
    public Api(string address)
    {
        if(!Uri.TryCreate(address.TrimEnd('/')+'/',UriKind.Absolute,out var uri)||uri.AbsolutePath!="/"||uri.UserInfo.Length>0||uri.Query.Length>0||uri.Fragment.Length>0)throw new InvalidOperationException("학교에서 안내한 서버 기본 주소를 입력하세요.");
        Address = uri;
        if (Address.Scheme != "https" && !(Address.Scheme == "http" && Address.IsLoopback))
            throw new InvalidOperationException("교내 서버 주소는 HTTPS여야 합니다. HTTP는 이 PC의 개발 서버에만 허용됩니다.");
        var handler=CertificatePins.Handler(Address,new HttpClientHandler { CookieContainer=Cookies,AllowAutoRedirect=false });
        Http=new HttpClient(handler){BaseAddress=Address,Timeout=TimeSpan.FromSeconds(90)};
        transfers=new HttpClient(handler,false){BaseAddress=Address,Timeout=TimeSpan.FromHours(2)};
        foreach(var client in new[]{Http,transfers})
        {
            client.DefaultRequestHeaders.Add("X-YY-Product","windows");
            client.DefaultRequestHeaders.Add("X-YY-Version",typeof(Api).Assembly.GetName().Version?.ToString(3)??"1.0.0");
        }
    }
    public async Task RefreshSession(CancellationToken cancellationToken = default)
    {
        Session=await Get<Session>("api/session",cancellationToken);
        AttachmentLimit=Session.AttachmentLimitBytes is >=AttachmentLimits.Message and <=AttachmentLimits.Maximum ? Session.AttachmentLimitBytes : AttachmentLimits.Message;
    }
    public async Task RefreshAttachmentLimit()
    {
        try
        {
            var value=(await Get<JsonElement>("api/attachments/policy")).GetProperty("maxBytes").GetInt64();
            if(value is >=AttachmentLimits.Message and <=AttachmentLimits.Maximum)AttachmentLimit=value;
        }
        catch(ApiRequestException error)when(error.StatusCode==HttpStatusCode.NotFound){}
    }
    public async Task<HashSet<string>> StagedAttachments(string[] ids)
    {
        if(ids.Length==0)return [];
        try { return (await Send<string[]>(HttpMethod.Post,"api/attachments/staged/check",ids)).ToHashSet(); }
        catch(ApiRequestException error)when(error.StatusCode==HttpStatusCode.NotFound){return ids.ToHashSet();}
    }
    // How many requests this program made, by route (the idle measurement reads it; nothing else does).
    public static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> Requests = new();
    static void Counted(string path) => Requests.AddOrUpdate(System.Text.RegularExpressions.Regex.Replace(path.Split('?')[0], "[0-9a-fA-F-]{32,36}", "{id}"), 1, (_, n) => n + 1);
    public async Task<T> Get<T>(string path, CancellationToken cancellationToken = default)
    {
        Counted(path);
        try
        {
            using var response = await Http.GetAsync(path, cancellationToken);
            await Check(response);
            return (await response.Content.ReadFromJsonAsync<T>(Json))!;
        }
        catch (Exception error) when (Network(error) && !cancellationToken.IsCancellationRequested) { throw Rephrase(error); }
    }
    public async Task<T> Send<T>(HttpMethod method, string path, object? value = null, HttpContent? content = null)
    {
        if (Session is null) await RefreshSession();
        Counted(path);
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-CSRF-TOKEN", Session!.CsrfToken);
        request.Content = content ?? JsonContent.Create(value ?? new { });
        try
        {
            using var response = await (content?.Headers.ContentType?.MediaType=="application/octet-stream" ? transfers : Http).SendAsync(request);
            await Check(response);
            if (response.Content.Headers.ContentLength == 0) return default!;
            var text = await response.Content.ReadAsStringAsync();
            return string.IsNullOrEmpty(text) ? default! : JsonSerializer.Deserialize<T>(text, Json)!;
        }
        catch (Exception error) when (Network(error)) { throw Rephrase(error); }
    }
    // The administrator program on the server PC: the key the local server keeps in its data folder instead of a password.
    public async Task LocalAdmin(string key)
    {
        if (Session is null) await RefreshSession();
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/local-admin") { Content = JsonContent.Create(new { }) };
        request.Headers.Add("X-CSRF-TOKEN", Session!.CsrfToken); request.Headers.Add("X-Local-Admin-Key", key);
        using var response = await Http.SendAsync(request);
        await Check(response);
        await RefreshSession();
    }
    public async Task Login(string username, string password, bool rememberLogin = false)
    {
        await Send<JsonElement>(HttpMethod.Post, "api/login", new { username, password, rememberLogin });
        await RefreshSession();
    }
    public async Task<Attachment> Upload(string path)
    {
        var file=new FileInfo(path);
        if(file.Length>AttachmentLimit)throw new InvalidOperationException($"파일당 {AttachmentLimits.Label(AttachmentLimit)}까지 첨부할 수 있습니다.");
        if(file.Length>AttachmentLimits.LegacyFile)
        {
            using var stream=new StreamContent(file.OpenRead());
            stream.Headers.ContentType=new("application/octet-stream");
            stream.Headers.ContentLength=file.Length;
            stream.Headers.Add(AttachmentLimits.NameHeader,Uri.EscapeDataString(file.Name));
            return await Send<Attachment>(HttpMethod.Post,"api/attachments",content:stream);
        }
        using var content = new MultipartFormDataContent();
        content.Add(new StreamContent(file.OpenRead()), "file", file.Name);
        return await Send<Attachment>(HttpMethod.Post, "api/attachments", content: content);
    }
    public Task Download(string id,string destination,Action<AttachmentProgress>? progress=null,CancellationToken cancellation=default) =>
        AttachmentDownload.Save(transfers,$"api/attachments/{id}/download",Session!.User!.Id,destination,Check,progress,cancellation);
    public async Task DownloadPath(string path, string destination)
    {
        HttpResponseMessage response;
        try { response = await Http.GetAsync(path, HttpCompletionOption.ResponseHeadersRead); }
        catch (Exception error) when (Network(error)) { throw Rephrase(error); }
        using var _ = response;
        await Check(response);
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            await using (var output = File.Create(temporary)) await response.Content.CopyToAsync(output);
            File.Move(temporary, destination, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    // Why the server stopped taking this sign-in, when it said (X-Session-Ended): see EndedText.
    public string? Ended { get; private set; }
    // No such address at all (the server's own refusals carry their reason): the school server is older than this
    // program, as on the day of an update before the server PC has installed it.
    internal const string OlderServerText = "학교 서버가 아직 이 기능이 없는 이전 버전입니다. 서버 PC가 새 버전으로 업데이트되면(보통 그날 밤) 쓸 수 있습니다.";
    public static string EndedText(string? reason) => reason switch
    {
        "elsewhere" => "다른 컴퓨터에서 같은 계정으로 로그인해 이 PC의 로그인이 끝났습니다. 이 PC에서 계속 쓰려면 다시 로그인하세요. 그러면 그 컴퓨터의 로그인이 끝납니다.",
        "revoked" => "‘다른 PC 접속’ 목록에서 이 PC의 로그인을 끝냈습니다. 다시 로그인하세요.",
        "changed" => "비밀번호나 계정 권한이 바뀌어 다시 로그인해야 합니다.",
        "inactive" => "사용 중지된 계정입니다. 관리자에게 ‘다시 사용’을 요청하세요.",
        _ => "로그인 기간이 끝났습니다. 다시 로그인하세요."
    };
    async Task Check(HttpResponseMessage response)
    {
        if (response.Headers.TryGetValues("X-Session-Ended", out var ended)) Ended = ended.FirstOrDefault();
        if (response.IsSuccessStatusCode) return;
        var message = response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => EndedText(Ended),
            HttpStatusCode.Forbidden => "권한이 없습니다.",
            HttpStatusCode.TooManyRequests => "요청이 많습니다. 잠시 후 다시 시도하세요.",
            HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed => OlderServerText,
            _ => "서버 요청 실패. 연결 상태를 확인하세요."
        };
        try
        {
            var error = await response.Content.ReadFromJsonAsync<JsonElement>();
            if (error.TryGetProperty("error", out var property)) message = property.GetString() ?? message;
        }
        catch (JsonException) { }
        throw new ApiRequestException(response.StatusCode,message);
    }
    public void Dispose() { transfers.Dispose();Http.Dispose(); }
}
internal sealed class ApiRequestException(HttpStatusCode status,string message):InvalidOperationException(message)
{public HttpStatusCode StatusCode{get;}=status;}
public record UserInfo(string Id, string Username, string Name, string Department, bool IsAdmin, bool CanBroadcast, bool Active, bool ActivationRequired=false, string? SeatIp=null,string Position="",bool SharedPassword=false,bool PasswordChangeRequired=false);
public record Session(string SchoolName, string CsrfToken, UserInfo? User,long AttachmentLimitBytes=AttachmentLimits.Message);
public record Person(string Id, string Name, string Department, bool Online,string Position="",bool Away=false,bool Mobile=false,string Homeroom="")
{
    public string Label => $"{Name} · {Department}";
    public bool Selected { get; set; }
    public bool Favorite { get; set; }
    public bool Available=>Online?!Away:Mobile;
    public string Presence => Online ? (Away ? "자리비움" : "온라인") : Mobile ? "휴대폰 접속" : "오프라인";
}
public record MessageItem(string Id, string Title, string Preview, long CreatedAt, string SenderName,
    long? ReadAt, int RecipientCount, int ReadCount, int AttachmentCount, string SenderId = "")
{
    public string Date => DateTimeOffset.FromUnixTimeMilliseconds(CreatedAt).ToLocalTime().ToString("MM.dd HH:mm");
    public string Summary => $"{SenderName}   ·   {Date}";
    public bool IsSent { get; init; }
    public string ReadLabel => IsSent ? $"{ReadCount}/{RecipientCount}명 확인" : ReadAt is null ? "미확인" : "확인";
    public string DisplayTitle => SchoolMessenger.Shared.MessageText.Excerpt(string.IsNullOrWhiteSpace(Title) ? Preview : SchoolMessenger.Shared.MessageText.Tidy(Title), 200);
    // A reply and the messages it answers are one row in the list (the newest), opened to show the others.
    [System.Text.Json.Serialization.JsonIgnore] public int ThreadCount { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public bool ThreadOpen { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public bool ThreadUnread { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public bool InThread { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public string ThreadLabel => ThreadCount > 1 ? $"대화 {ThreadCount}개 {(ThreadOpen ? "접기 ▴" : "펼치기 ▾")}" : "";
    [System.Text.Json.Serialization.JsonIgnore] public System.Windows.Visibility ThreadVisibility => ThreadCount > 1 ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
    [System.Text.Json.Serialization.JsonIgnore] public System.Windows.Thickness Indent => InThread ? new(22, 0, 0, 0) : new(0);
    public string FilesLabel => AttachmentCount > 0 ? $"첨부 {AttachmentCount}" : "";
    [System.Text.Json.Serialization.JsonIgnore] public string Initial => Avatar.Initial(SenderName);
    [System.Text.Json.Serialization.JsonIgnore] public System.Windows.Media.Brush AvatarBack => Avatar.Back(SenderName);
    [System.Text.Json.Serialization.JsonIgnore] public System.Windows.Media.Brush AvatarInk => Avatar.Ink(SenderName);
    [System.Text.Json.Serialization.JsonIgnore] public bool IsUnread => !IsSent && ReadAt is null || ThreadUnread;
    [System.Text.Json.Serialization.JsonIgnore] public bool HasFiles => AttachmentCount > 0;
    [System.Text.Json.Serialization.JsonIgnore] public string PreviewLine => string.IsNullOrWhiteSpace(Title) ? "" : SchoolMessenger.Shared.MessageText.Excerpt(Preview, 120);
    [System.Text.Json.Serialization.JsonIgnore] public string SentLabel => IsSent ? ReadLabel : "";
    // Screen readers and UI Automation read list rows through ToString.
    public override string ToString() => $"{SenderName}, {DisplayTitle}, {Date}{(IsUnread ? ", 안 읽음" : "")}{(ThreadCount > 1 ? $", 대화 {ThreadCount}개" : "")}";
}
public record MessageContent(string Id, string SenderId, string SenderName, string Title, string Body, long CreatedAt, SchoolMessenger.Contracts.MessageFormat? Format = null, bool Purged = false);
public record Attachment(string Id, string Name, long Size, long ExpiresAt = 0, bool Expired = false)
{
    public bool Available => !Expired;
    // A picture up to 10MB is shown as the picture itself in a chat, without its name and button.
    [System.Text.Json.Serialization.JsonIgnore] public bool Preview => Size <= 10 * 1_048_576 && MessagePictures.IsPicture(Name);
    public string Description => Expired ? $"{Name} · 보관 기간 만료" : $"{Name} · {SizeText(Size)}";
    // The part after the name, kept whole when a long name is cut short.
    [System.Text.Json.Serialization.JsonIgnore] public string SizeNote => " · " + (Expired ? "보관 기간 만료" : SizeText(Size));
    // Rounded up so a small file never reads as 0KB; the same wording as the compose window.
    public static string SizeText(long bytes) => bytes < 1_048_576 ? Math.Max(1, (bytes + 1023) / 1024) + "KB" : (bytes / 1_048_576.0).ToString("0.#") + "MB";
    public override string ToString() => Description;
    public string Expiry => ExpiresAt > 0 ? $"{DateTimeOffset.FromUnixTimeMilliseconds(ExpiresAt).ToLocalTime():yyyy.MM.dd HH:mm}까지 다운로드" : "";
}
public record Receipt(string Id, string Name, string Department, long? ReadAt)
{
    public string Label => $"{Name} · {Department}   {(ReadAt is null ? "미확인" : DateTimeOffset.FromUnixTimeMilliseconds(ReadAt.Value).ToLocalTime().ToString("MM.dd HH:mm 확인"))}";
    public override string ToString() => Label;
}
public record Detail(MessageContent Message, Attachment[] Attachments, Receipt[] Recipients, bool SubmissionRequest = false, string? SubmissionRequestId = null);
