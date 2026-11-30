using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using ClaudeApi = Anthropic.Models.Beta.Messages;

namespace SchoolMessenger.Desktop;

// AI for a teacher's own writing. Each teacher connects their own account on their own PC: ChatGPT by signing in
// (their Plus or Pro plan, OpenAI's sign-in for open-source apps that run locally), OpenRouter or Google AI Studio by
// pasting a key. Everything is kept on this PC, encrypted for this Windows user; the school server never sees it.
public static class Ai
{
    public const string ChatGpt = "chatgpt", Codex = "codex", Claude = "claude", OpenRouter = "openrouter", Google = "google";
    // The order of the AI 연결 screen: free first (Codex, Google AI Studio), then the paid ones.
    public static readonly string[] Providers = [Codex, Google, ChatGpt, Claude, OpenRouter];
    public static bool Free(string provider) => provider is Codex or Google;
    public static string Name(string provider) => provider switch { ChatGpt => "ChatGPT", Codex => "Codex", Claude => "Claude", OpenRouter => "OpenRouter", _ => "Google AI Studio" };
    // Codex answers with the model its ChatGPT plan gives it; there is no list to choose from.
    public const string CodexDefault = "Codex 기본 모델";
    public const string ManageUsage = "https://chatgpt.com/settings/usage";
    public const string OpenRouterKeys = "https://openrouter.ai/keys", GoogleKeys = "https://aistudio.google.com/apikey", ClaudeKeys = "https://platform.claude.com/settings/keys";

    public sealed record Account(string? Key = null, string? Model = null, string? ClientId = null, string? Refresh = null, string? Access = null,
        long Expires = 0, string? IdToken = null, string? Email = null);
    public sealed record Settings(string? Use = null, string? HostId = null, Dictionary<string, Account>? Accounts = null, bool Welcomed = false)
    {
        public Account Of(string provider) => Accounts?.GetValueOrDefault(provider) ?? new();
        public bool Connected(string provider) => provider switch { ChatGpt => Of(provider).Refresh is not null, Codex => Accounts?.ContainsKey(Codex) == true, _ => Of(provider).Key is not null };
        public Settings With(string provider, Account? account)
        {
            var all = new Dictionary<string, Account>(Accounts ?? []);
            if (account is null) all.Remove(provider); else all[provider] = account;
            return this with { Accounts = all, Use = account is null && Use == provider ? Providers.FirstOrDefault(p => p != provider && all.ContainsKey(p)) : Use ?? (account is null ? null : provider) };
        }
    }

    // Test runs point these at a local stand-in; real runs use the companies' addresses.
    static string Base(string name, string real) => Environment.GetEnvironmentVariable("YY_AI_" + name) ?? real;
    static string AuthBase => Base("OPENAI_AUTH", "https://auth.openai.com");
    static string OpenAiBase => Base("OPENAI_API", "https://api.openai.com/v1");
    static string OpenRouterBase => Base("OPENROUTER", "https://openrouter.ai/api/v1");
    static string GoogleBase => Base("GOOGLE", "https://generativelanguage.googleapis.com/v1beta/openai");

    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(90) };
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    static string? file;
    static readonly SemaphoreSlim Gate = new(1, 1);
    public static Settings Current { get; private set; } = new();

    public static void Load(string localDirectory)
    {
        file = Path.Combine(localDirectory, "ai.dpapi");
        try { Current = File.Exists(file) ? JsonSerializer.Deserialize<Settings>(ProtectedData.Unprotect(File.ReadAllBytes(file), null, DataProtectionScope.CurrentUser), Json) ?? new() : new(); }
        catch (Exception e) when (e is IOException or CryptographicException or JsonException or UnauthorizedAccessException) { Current = new(); }
    }
    public static void Save(Settings settings)
    {
        Current = settings;
        if (file is null) return;
        var temporary = file + ".tmp";
        File.WriteAllBytes(temporary, ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(settings, Json), null, DataProtectionScope.CurrentUser));
        File.Move(temporary, file, true);
    }

    static bool Usable(string provider) => Current.Connected(provider) && Current.Of(provider).Model is { Length: > 0 };
    // The chosen AI, or the first connected one when the chosen one is not connected: a ChatGPT sign-in that was started
    // and not finished leaves ChatGPT chosen, and Codex connected afterwards must still work.
    public static string? InUse => Current.Use is { } use && Usable(use) ? use : Providers.FirstOrDefault(Usable);
    public static bool Ready => InUse is not null;

    // ── Asking ──
    public static async Task<string> Ask(string instructions, string text, CancellationToken cancel)
    {
        var provider = InUse ?? throw new AiException("설정 → AI 연결에서 먼저 AI를 연결하고 모델을 고르세요.");
        var account = Current.Of(provider);
        try
        {
            // Whatever the AI writes, a date's weekday comes from the calendar.
            return StyleCheck.FixWeekdays(provider switch { ChatGpt => await AskChatGpt(account, instructions, text, cancel), Codex => await AskCodex(account, instructions, text, cancel), Claude => await AskClaude(account, instructions, text, cancel), _ => await AskCompatible(provider, account, instructions, text, cancel) });
        }
        catch (HttpRequestException) { throw new AiException(Name(provider) + "에 연결하지 못했습니다. 인터넷 연결이나 학교 방화벽을 확인하세요."); }
        catch (TaskCanceledException) when (!cancel.IsCancellationRequested) { throw new AiException(Name(provider) + "의 응답이 너무 늦습니다. 잠시 뒤 다시 하세요."); }
    }

    static async Task<string> AskCompatible(string provider, Account account, string instructions, string text, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, (provider == OpenRouter ? OpenRouterBase : GoogleBase) + "/chat/completions")
        {
            Content = JsonContent(new { model = account.Model, messages = new object[] { new { role = "system", content = instructions }, new { role = "user", content = text } } })
        };
        Authorize(request, provider, account.Key!);
        using var response = await Http.SendAsync(request, cancel);
        var body = await response.Content.ReadAsStringAsync(cancel);
        if (!response.IsSuccessStatusCode) throw Failure(provider, response.StatusCode, body);
        using var json = JsonDocument.Parse(body);
        var answer = json.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString();
        return string.IsNullOrWhiteSpace(answer) ? throw new AiException(Name(provider) + "가 빈 답을 보냈습니다. 다른 모델을 골라 보세요.") : answer.Trim();
    }

    static void Authorize(HttpRequestMessage request, string provider, string key)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        // OpenRouter asks apps to name themselves; header values must be plain ASCII.
        if (provider == OpenRouter) { request.Headers.TryAddWithoutValidation("HTTP-Referer", "https://github.com/yd043105-pixel/gyomutalk-server"); request.Headers.TryAddWithoutValidation("X-Title", "GyomuTalk"); }
    }

    static AiException Failure(string provider, HttpStatusCode status, string body)
    {
        var detail = "";
        try { using var json = JsonDocument.Parse(body); var root = json.RootElement; var error = root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0 ? root[0].GetProperty("error") : root.GetProperty("error"); detail = error.ValueKind == JsonValueKind.String ? error.GetString() ?? "" : error.TryGetProperty("message", out var m) ? m.GetString() ?? "" : ""; }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { }
        var what = status switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "열쇠가 맞지 않거나 만료되었습니다. 설정 → AI 연결에서 다시 연결하세요.",
            HttpStatusCode.PaymentRequired => "이 계정의 잔액·크레딧이 부족합니다. 무료 모델을 고르거나 충전하세요.",
            HttpStatusCode.TooManyRequests => "사용 한도에 도달했습니다. 잠시 뒤 다시 하거나 다른 모델을 고르세요.",
            HttpStatusCode.NotFound => "고른 모델을 찾지 못했습니다. 설정 → AI 연결에서 모델을 다시 고르세요.",
            _ => "요청을 처리하지 못했습니다."
        };
        return new AiException(Name(provider) + ": " + what + (detail.Length > 0 ? " (" + (detail.Length > 160 ? detail[..160] + "…" : detail) + ")" : ""));
    }

    // ── Models ──
    public static async Task<string[]> Models(string provider, CancellationToken cancel)
    {
        if (provider == Codex) return [CodexDefault];
        if (provider == Claude) return await ClaudeModels(Current.Of(Claude).Key!, cancel);
        var account = Current.Of(provider);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, (provider switch { ChatGpt => OpenAiBase, OpenRouter => OpenRouterBase, _ => GoogleBase }) + "/models");
            if (provider == ChatGpt) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await AccessToken(cancel));
            else Authorize(request, provider, account.Key!);
            using var response = await Http.SendAsync(request, cancel);
            var body = await response.Content.ReadAsStringAsync(cancel);
            if (!response.IsSuccessStatusCode) throw Failure(provider, response.StatusCode, body);
            using var json = JsonDocument.Parse(body);
            var ids = json.RootElement.GetProperty("data").EnumerateArray()
                .Where(m => provider != ChatGpt || !m.TryGetProperty("visibility", out var v) || v.GetString() == "list")
                .Select(m => m.GetProperty("id").GetString() ?? "").Select(id => id.StartsWith("models/", StringComparison.Ordinal) ? id[7..] : id)
                // Google lists embedding, image and speech models too; only text models can rewrite a message.
                .Where(id => id.Length > 0 && (provider != Google || id.Contains("gemini", StringComparison.OrdinalIgnoreCase) && !id.Contains("embedding", StringComparison.OrdinalIgnoreCase) && !id.Contains("tts", StringComparison.OrdinalIgnoreCase) && !id.Contains("image", StringComparison.OrdinalIgnoreCase)))
                .Distinct().ToArray();
            // Free OpenRouter models first, so a school can start without paying.
            return provider == OpenRouter ? ids.OrderBy(id => id.EndsWith(":free", StringComparison.Ordinal) ? 0 : 1).ThenBy(id => id, StringComparer.Ordinal).ToArray() : ids.OrderBy(id => id, StringComparer.Ordinal).ToArray();
        }
        catch (HttpRequestException) { throw new AiException(Name(provider) + "에 연결하지 못했습니다. 인터넷 연결이나 학교 방화벽을 확인하세요."); }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException and not AiException) { throw new AiException(Name(provider) + "의 모델 목록을 읽지 못했습니다."); }
    }

    // A pasted key is checked by listing the models with it before it is kept.
    public static async Task<string[]> Connect(string provider, string key, CancellationToken cancel)
    {
        key = key.Trim();
        if (key.Length < 10 || key.Any(char.IsWhiteSpace)) throw new AiException("열쇠를 끝까지 정확히 붙여넣으세요.");
        var before = Current;
        Current = Current.With(provider, Current.Of(provider) with { Key = key });
        try { var models = await Models(provider, cancel); Save(Current); return models; }
        catch { Current = before; throw; }
    }

    // ── ChatGPT sign-in (OAuth with PKCE on a 127.0.0.1 loopback) ──
    const string Scopes = "openid profile email offline_access resource.invoke chatgpt.tokens.use.direct";
    static string Url64(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    static string Random64() => Url64(RandomNumberGenerator.GetBytes(32));

    // One host ID per PC, made and kept before the first sign-in (it used to be kept only after a success, so every failed
    // try came from a "new" PC), and the issued client ID kept as soon as the callback brings it, before the code exchange:
    // OpenAI's advice after invalid_grant is a fresh sign-in with the same registration. Same requests as IeumOffice's
    // open-source sign-in (packages/ai-provider/src/chatgpt/oauth.ts), which works with this kind of account.
    // Trace: a test run can see what came back (field names, granted scopes, a refused token answer); never codes or tokens.
    public static Action<string>? Trace { get; set; }
    public static async Task SignIn(Action<string> openBrowser, CancellationToken cancel)
    {
        if (Current.HostId is null) Save(Current with { HostId = "urn:uuid:" + Guid.NewGuid() });
        var saved = Current.Of(ChatGpt);
        var listener = Listen();
        try
        {
            var redirect = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/auth/callback";
            string verifier = Random64(), state = Random64(), nonce = Random64();
            var challenge = Url64(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
            var query = new List<(string, string)>
            {
                ("client_id", saved.ClientId ?? "dynamic_agent_client"), ("response_type", "code"), ("redirect_uri", redirect), ("scope", Scopes),
                ("resource", "https://api.openai.com/v1"), ("state", state), ("nonce", nonce), ("code_challenge_method", "S256"), ("code_challenge", challenge),
                ("ext_agent_host_id", Current.HostId!)
            };
            if (saved.ClientId is null) query.Add(("agent_name_hint", "교무톡"));
            openBrowser(AuthBase + "/api/accounts/authorize?" + string.Join("&", query.Select(q => q.Item1 + "=" + Uri.EscapeDataString(q.Item2))));
            var callback = await Callback(listener, cancel);
            Trace?.Invoke("callback fields: " + string.Join(", ", callback.Keys) + " | scope=" + callback.GetValueOrDefault("scope") + " | client_id=" + (callback.GetValueOrDefault("client_id") is { } issued ? issued[..Math.Min(8, issued.Length)] + "…" : "none"));
            if (callback.GetValueOrDefault("state") != state) throw new AiException("로그인 응답이 이 요청과 맞지 않습니다. 다시 로그인하세요.");
            if (callback.TryGetValue("error", out var refused))
            {
                // A registration ChatGPT no longer knows (removed from the account's connected apps) can never sign in again: forget it.
                if (saved.ClientId is not null && refused is "invalid_client" or "unauthorized_client") Save(Current.With(ChatGpt, saved with { ClientId = null }));
                throw new AiException(refused == "access_denied" ? "ChatGPT 로그인을 취소했거나 플랜 사용을 허용하지 않았습니다." : "ChatGPT 로그인에 실패했습니다 (" + refused + Described(callback.GetValueOrDefault("error_description")) + "). 다시 로그인하세요.", refused);
            }
            var clientId = callback.GetValueOrDefault("client_id");
            if (clientId is not null && (clientId == "dynamic_agent_client" || !System.Text.RegularExpressions.Regex.IsMatch(clientId, "^[A-Za-z0-9_-]{1,200}$")))
                throw new AiException("로그인 응답의 앱 정보가 올바르지 않습니다. 다시 로그인하세요.");
            if (saved.ClientId is not null && clientId is not null && clientId != saved.ClientId) throw new AiException("로그인 응답의 앱 정보가 맞지 않습니다. 다시 로그인하세요.");
            clientId ??= saved.ClientId ?? throw new AiException("ChatGPT가 이 프로그램을 등록하지 않았습니다. 다시 로그인하세요.");
            var code = callback.GetValueOrDefault("code") ?? throw new AiException("ChatGPT 로그인 응답에 승인 코드가 없습니다.");
            if (saved.ClientId is null) { saved = saved with { ClientId = clientId }; Save(Current.With(ChatGpt, saved)); }
            var tokens = await Token(new() { ["grant_type"] = "authorization_code", ["client_id"] = clientId, ["code"] = code, ["code_verifier"] = verifier, ["redirect_uri"] = redirect, ["resource"] = "https://api.openai.com/v1" }, cancel);
            if (tokens.Scope is { } scope && !scope.Split(' ').Contains("chatgpt.tokens.use.direct")) throw new AiException("ChatGPT 플랜 사용을 허용하지 않았습니다. 다시 로그인해 ‘플랜 사용’을 허용하세요.");
            Save(Current.With(ChatGpt, saved with { Refresh = tokens.Refresh, Access = tokens.Access, Expires = tokens.Expires, IdToken = tokens.IdToken ?? saved.IdToken, Email = Email(tokens.IdToken) ?? saved.Email }));
        }
        finally { listener.Stop(); }
    }
    // ChatGPT's own explanation, shortened, so a teacher can pass the exact words on.
    static string Described(string? description) => string.IsNullOrWhiteSpace(description) ? "" : ": " + description.Trim()[..Math.Min(description.Trim().Length, 160)];

    // http://127.0.0.1:<free port>/auth/callback: OpenAI lets only the port vary, and a fixed 1455 can be taken by other
    // sign-ins on the same PC (Codex uses it), so Windows picks a free one each time.
    static TcpListener Listen()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        try { listener.Start(); return listener; }
        catch (SocketException) { throw new AiException("로그인을 받을 자리를 열지 못했습니다. 보안 프로그램이 이 PC 안의 연결(127.0.0.1)을 막는지 확인하세요."); }
    }

    static async Task<Dictionary<string, string>> Callback(TcpListener listener, CancellationToken cancel)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel); timeout.CancelAfter(TimeSpan.FromMinutes(5));
        while (true)
        {
            using var client = await listener.AcceptTcpClientAsync(timeout.Token);
            using var stream = client.GetStream();
            var reader = new StreamReader(stream, Encoding.ASCII);
            var line = await reader.ReadLineAsync(timeout.Token) ?? "";
            var parts = line.Split(' ');
            var target = parts.Length > 1 ? parts[1] : "";
            var found = target.StartsWith("/auth/callback?", StringComparison.Ordinal);
            var page = found ? "<h2>교무톡 로그인이 끝났습니다.</h2><p>이 창을 닫고 교무톡으로 돌아가세요.</p>" : "<p>교무톡</p>";
            var html = Encoding.UTF8.GetBytes("<!doctype html><meta charset=utf-8><title>교무톡</title><body style=\"font-family:'Malgun Gothic',sans-serif;padding:40px\">" + page);
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {html.Length}\r\nConnection: close\r\n\r\n").Concat(html).ToArray(), timeout.Token);
            if (found) return target[(target.IndexOf('?') + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2))
                .ToDictionary(p => Uri.UnescapeDataString(p[0]), p => p.Length > 1 ? Uri.UnescapeDataString(p[1].Replace('+', ' ')) : "");
        }
    }

    sealed record Tokens(string Access, string? Refresh, long Expires, string? IdToken, string? Scope);
    static async Task<Tokens> Token(Dictionary<string, string> form, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, AuthBase + "/api/accounts/oauth/token") { Content = new FormUrlEncodedContent(form) };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await Http.SendAsync(request, cancel);
        var body = await response.Content.ReadAsStringAsync(cancel);
        JsonDocument json;
        try { json = JsonDocument.Parse(body.Length == 0 ? "{}" : body); }
        catch (JsonException) { json = JsonDocument.Parse("{}"); }
        using var _ = json;
        var root = json.RootElement;
        if (!response.IsSuccessStatusCode || !root.TryGetProperty("access_token", out var access))
        {
            Trace?.Invoke($"token {form["grant_type"]}: HTTP {(int)response.StatusCode} request-id={string.Join(",", response.Headers.TryGetValues("x-request-id", out var ids) ? ids : [])} body={body[..Math.Min(body.Length, 600)]}");
            string? Field(string name) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var error = Field("error") ?? $"HTTP {(int)response.StatusCode}";
            // The issued client ID is already kept, so pressing the button again starts a fresh sign-in with the same registration (OpenAI's advice for this error).
            throw new AiException(form["grant_type"] == "refresh_token" ? "ChatGPT 로그인이 만료되었습니다. 설정 → AI 연결에서 다시 로그인하세요."
                : $"ChatGPT 로그인을 마치지 못했습니다 ({error}{Described(Field("error_description"))}). ‘Continue with ChatGPT’를 한 번 더 눌러 주세요. 계속 같은 문구가 나오면 이 문구를 그대로 알려 주세요.", Field("error"));
        }
        string? Text(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var seconds = root.TryGetProperty("expires_in", out var e2) && e2.TryGetInt64(out var s) ? s : 3600;
        return new(access.GetString()!, Text("refresh_token"), DateTimeOffset.UtcNow.AddSeconds(seconds).ToUnixTimeSeconds(), Text("id_token"), Text("scope"));
    }

    // The e-mail is only shown next to "연결됨"; nothing is decided from the ID token, so its signature is not checked here.
    static string? Email(string? idToken)
    {
        try
        {
            if (idToken?.Split('.') is not [_, var payload, ..]) return null;
            var padded = payload.Replace('-', '+').Replace('_', '/'); padded += new string('=', (4 - padded.Length % 4) % 4);
            using var json = JsonDocument.Parse(Convert.FromBase64String(padded));
            return json.RootElement.TryGetProperty("email", out var e) ? e.GetString() : null;
        }
        catch (Exception e) when (e is FormatException or JsonException) { return null; }
    }

    static async Task<string> AccessToken(CancellationToken cancel)
    {
        await Gate.WaitAsync(cancel);
        try
        {
            var account = Current.Of(ChatGpt);
            if (account.Access is { } access && account.Expires > DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeSeconds()) return access;
            if (account.Refresh is null || account.ClientId is null) throw new AiException("설정 → AI 연결에서 ChatGPT로 다시 로그인하세요.");
            try
            {
                var tokens = await Token(new() { ["grant_type"] = "refresh_token", ["refresh_token"] = account.Refresh, ["client_id"] = account.ClientId, ["resource"] = "https://api.openai.com/v1" }, cancel);
                Save(Current.With(ChatGpt, account with { Access = tokens.Access, Refresh = tokens.Refresh ?? account.Refresh, Expires = tokens.Expires, IdToken = tokens.IdToken ?? account.IdToken }));
                return tokens.Access;
            }
            catch (AiException e) when (e.Code is "invalid_grant" or "invalid_refresh_token" or "token_expired" or "refresh_token_expired" or "refresh_token_invalidated" or "refresh_token_reused")
            {
                // The sign-in is gone; keep the issued app registration so signing in again skips registering.
                Save(Current.With(ChatGpt, account with { Refresh = null, Access = null, Expires = 0 }));
                throw;
            }
        }
        finally { Gate.Release(); }
    }

    static async Task<string> AskChatGpt(Account account, string instructions, string text, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, OpenAiBase + "/responses")
        {
            Content = JsonContent(new { model = account.Model, instructions, input = text, store = false, stream = true })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await AccessToken(cancel));
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel);
        if (!response.IsSuccessStatusCode) throw ChatGptFailure(await response.Content.ReadAsStringAsync(cancel), response.StatusCode);
        var answer = new StringBuilder();
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cancel));
        while (await reader.ReadLineAsync(cancel) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = line[5..].Trim(); if (data.Length == 0 || data == "[DONE]") continue;
            using var json = JsonDocument.Parse(data);
            var type = json.RootElement.TryGetProperty("type", out var t) ? t.GetString() : null;
            if (type == "response.output_text.delta") answer.Append(json.RootElement.GetProperty("delta").GetString());
            else if (type == "response.completed") return answer.Length > 0 ? answer.ToString().Trim() : throw new AiException("ChatGPT가 빈 답을 보냈습니다.");
            else if (type is "response.failed" or "response.incomplete" or "error") throw ChatGptFailure(data, null);
        }
        throw new AiException("ChatGPT 응답이 중간에 끊겼습니다. 다시 하세요.");
    }

    static AiException ChatGptFailure(string body, HttpStatusCode? status)
    {
        string? code = null;
        try
        {
            using var json = JsonDocument.Parse(body);
            var root = json.RootElement;
            var error = root.TryGetProperty("response", out var r) && r.TryGetProperty("error", out var e1) ? e1 : root.TryGetProperty("error", out var e2) ? e2 : default;
            if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("code", out var c)) code = c.GetString();
        }
        catch (JsonException) { }
        return new AiException(code switch
        {
            "subscription_sharing_usage_limit_exceeded" => "ChatGPT 플랜의 사용 한도에 도달했습니다. ChatGPT 설정 → 사용량에서 확인하세요.",
            "subscription_sharing_usage_unavailable" => "ChatGPT 플랜을 지금 쓸 수 없습니다. 잠시 뒤 다시 하세요.",
            "subscription_sharing_user_not_eligible" => "OpenAI가 이 ChatGPT 계정은 지금 이 프로그램에서 쓸 수 없다고 알려 왔습니다. 잠시 뒤 다시 하거나 OpenRouter·Google AI Studio를 연결하세요.",
            "subscription_sharing_invalid_user" => "ChatGPT 로그인이 해제되었습니다. 설정 → AI 연결에서 다시 로그인하세요.",
            _ when status is HttpStatusCode.Unauthorized => "ChatGPT 로그인이 해제되었습니다. 설정 → AI 연결에서 다시 로그인하세요.",
            _ => "ChatGPT가 요청을 처리하지 못했습니다" + (code is null ? "." : $" ({code}).")
        }, code);
    }

    // ── Claude (the teacher's own Anthropic API key, billed by use), through Anthropic's official C# SDK ──
    // Claude's personal plans (Pro/Max) cannot be used from other programs, so a key from platform.claude.com is the way in.
    static string AnthropicBase => Base("ANTHROPIC", "https://api.anthropic.com");
    static Anthropic.AnthropicClient ClaudeClient(string key) => new() { ApiKey = key, BaseUrl = AnthropicBase, MaxRetries = 1 };
    // Models whose refusals the API can hand to another model in the same call (server-side fallback).
    static readonly string[] ClaudeFallbackModels = ["claude-fable-5-2", "claude-fable-5-1", "claude-opus-5-5", "claude-opus-5", "claude-sonnet-5-5"];

    static async Task<string[]> ClaudeModels(string key, CancellationToken cancel)
    {
        try
        {
            var page = await ClaudeClient(key).Models.List(new Anthropic.Models.Models.ModelListParams { Limit = 100 }, cancel);
            return page.Items.Select(m => m.ID).Where(id => id.StartsWith("claude-", StringComparison.Ordinal)).Distinct().OrderBy(id => id, StringComparer.Ordinal).ToArray();
        }
        catch (Exception e) when (e is Anthropic.Exceptions.AnthropicException) { throw ClaudeFailure(e); }
    }

    static async Task<string> AskClaude(Account account, string instructions, string text, CancellationToken cancel)
    {
        try
        {
            var model = account.Model!;
            var request = ClaudeFallbackModels.Contains(model)
                ? new ClaudeApi.MessageCreateParams
                {
                    Model = model, MaxTokens = 16000, System = instructions,
                    Messages = [new ClaudeApi.BetaUserMessageParam { Content = text }],
                    // A declined request is answered by another model in the same call instead of failing.
                    Betas = ["server-side-fallback-2026-07-01"], Fallbacks = new ClaudeApi.Default(),
                }
                : new ClaudeApi.MessageCreateParams
                {
                    Model = model, MaxTokens = 16000, System = instructions,
                    Messages = [new ClaudeApi.BetaUserMessageParam { Content = text }],
                };
            var message = await ClaudeClient(account.Key!).Beta.Messages.Create(request, cancel);
            if (message.StopReason == "refusal") throw new AiException("Claude가 이 글을 다듬지 않았습니다. 내용을 바꾸거나 다른 AI를 쓰세요.");
            var answer = string.Concat(message.Content.Select(b => b.TryPickText(out var t) ? t.Text : "")).Trim();
            return answer.Length > 0 ? answer : throw new AiException("Claude가 빈 답을 보냈습니다. 다른 모델을 골라 보세요.");
        }
        catch (Exception e) when (e is Anthropic.Exceptions.AnthropicException) { throw ClaudeFailure(e); }
    }

    static AiException ClaudeFailure(Exception e) => new("Claude: " + e switch
    {
        Anthropic.Exceptions.AnthropicUnauthorizedException or Anthropic.Exceptions.AnthropicForbiddenException => "열쇠가 맞지 않거나 만료되었습니다. 설정 → AI 연결에서 다시 연결하세요.",
        Anthropic.Exceptions.AnthropicRateLimitException => "사용 한도에 도달했습니다. 잠시 뒤 다시 하거나 platform.claude.com에서 한도를 확인하세요.",
        Anthropic.Exceptions.AnthropicNotFoundException => "고른 모델을 찾지 못했습니다. 설정 → AI 연결에서 모델을 다시 고르세요.",
        Anthropic.Exceptions.AnthropicBadRequestException when e.Message.Contains("credit", StringComparison.OrdinalIgnoreCase) => "이 계정의 크레딧이 부족합니다. platform.claude.com에서 결제 상태를 확인하세요.",
        Anthropic.Exceptions.AnthropicIOException => "연결하지 못했습니다. 인터넷 연결이나 학교 방화벽을 확인하세요.",
        Anthropic.Exceptions.Anthropic5xxException => "Claude 서버가 잠시 응답하지 않습니다. 잠시 뒤 다시 하세요.",
        _ => "요청을 처리하지 못했습니다." + Described(e.Message)
    });

    // ── Codex (OpenAI's own program, signed in with the teacher's ChatGPT account) ──
    // The installer brings Codex in a "codex" folder next to 교무톡; an installed Codex app is used when that is missing.
    // Codex keeps its sign-in in the Windows user's own folder, so it is shared with other programs on the PC that use Codex.
    public static string? CodexProgram()
    {
        if (Environment.GetEnvironmentVariable("YY_AI_CODEX") is { Length: > 0 } test) return test;
        var bundled = Path.Combine(AppContext.BaseDirectory, "codex", "codex.exe");
        if (File.Exists(bundled)) return bundled;
        var app = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "OpenAI", "Codex", "bin", "codex.exe");
        if (File.Exists(app)) return app;
        return (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(folder => { try { return Path.Combine(folder.Trim('"'), "codex.exe"); } catch (ArgumentException) { return ""; } }).FirstOrDefault(File.Exists);
    }

    public enum CodexLogin { Missing, SignedOut, ChatGpt, ApiKey }
    public static async Task<CodexLogin> CodexStatus(CancellationToken cancel)
    {
        if (CodexProgram() is null) return CodexLogin.Missing;
        var (_, output) = await RunCodex(["login", "status"], null, TimeSpan.FromSeconds(30), cancel);
        // "Logged in using ChatGPT" / "Logged in using an API key - ..." / "Not logged in"
        return output.Contains("using ChatGPT", StringComparison.OrdinalIgnoreCase) ? CodexLogin.ChatGpt
            : output.Contains("API key", StringComparison.OrdinalIgnoreCase) ? CodexLogin.ApiKey : CodexLogin.SignedOut;
    }

    // Connects Codex for 교무톡. A ChatGPT sign-in only: an API-key sign-in is billed by use, which a teacher never agreed to.
    public static async Task CodexConnect(CancellationToken cancel)
    {
        switch (await CodexStatus(cancel))
        {
            case CodexLogin.Missing: throw new AiException("이 PC에서 Codex를 찾지 못했습니다. 교무톡을 최신 버전으로 다시 설치하세요.");
            case CodexLogin.ApiKey: throw new AiException("이 PC의 Codex가 API 키로 로그인되어 있습니다. 이 방법은 쓴 만큼 요금이 나가서 교무톡은 쓰지 않습니다. ‘다른 계정으로 로그인’으로 ChatGPT 계정에 로그인하세요.");
            case CodexLogin.SignedOut: throw new AiException("Codex에 로그인되어 있지 않습니다. ‘Codex 로그인’을 눌러 ChatGPT 계정으로 로그인하세요.");
        }
        Save(Current.With(Codex, Current.Of(Codex) with { Model = CodexDefault }));
    }

    // Codex opens the browser for the ChatGPT sign-in itself and waits for it. Another account first signs this PC's Codex out.
    public static async Task CodexSignIn(bool anotherAccount, CancellationToken cancel)
    {
        if (CodexProgram() is null) throw new AiException("이 PC에서 Codex를 찾지 못했습니다. 교무톡을 최신 버전으로 다시 설치하세요.");
        if (anotherAccount) await RunCodex(["logout"], null, TimeSpan.FromSeconds(30), cancel);
        // Not captured: the browser Codex opens could hold on to captured output and keep 교무톡 waiting after the sign-in.
        await RunCodex(["login"], null, TimeSpan.FromMinutes(10), cancel, "브라우저 로그인을 10분 안에 마치지 못했습니다. ‘Codex로 연결’을 다시 눌러 주세요.", capture: false);
        if (await CodexStatus(cancel) != CodexLogin.ChatGpt) throw new AiException("Codex 로그인을 마치지 못했습니다. 브라우저에서 ChatGPT 로그인을 끝까지 마친 뒤 다시 눌러 주세요.");
        await CodexConnect(cancel);
    }

    static async Task<string> AskCodex(Account account, string instructions, string text, CancellationToken cancel)
    {
        // An empty folder of its own, read-only and not kept: Codex only writes its answer, to a file outside that folder.
        var folder = Path.Combine(Path.GetTempPath(), "gyomutalk-codex-" + Guid.NewGuid().ToString("N"));
        var answerFile = folder + "-answer.txt";
        Directory.CreateDirectory(folder);
        try
        {
            List<string> arguments = ["exec", "--skip-git-repo-check", "--ephemeral", "--ignore-user-config", "--sandbox", "read-only", "--color", "never", "-C", folder, "-o", answerFile];
            if (account.Model is { Length: > 0 } model && model != CodexDefault) { arguments.Add("-m"); arguments.Add(model); }
            arguments.Add("-");
            var prompt = instructions + "\n\n명령을 실행하거나 파일을 열지 말고, 아래 글에 대한 결과 글만 답하세요.\n\n---\n" + text;
            var (code, output) = await RunCodex(arguments, prompt, TimeSpan.FromMinutes(3), cancel);
            var answer = File.Exists(answerFile) ? (await File.ReadAllTextAsync(answerFile, cancel)).Trim() : "";
            if (code == 0 && answer.Length > 0) return answer;
            throw CodexFailure(output);
        }
        finally
        {
            try { Directory.Delete(folder, true); File.Delete(answerFile); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    static AiException CodexFailure(string output)
    {
        if (System.Text.RegularExpressions.Regex.Match(output, @"usage limit.*?try again at ([^\r\n]+?)\.?\s*$", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase) is { Success: true } limit)
            return new AiException($"이 ChatGPT 계정의 사용 한도를 다 썼습니다. {limit.Groups[1].Value.Trim()}부터 다시 쓸 수 있습니다. 그 전에는 ‘다른 계정으로 로그인’하거나 OpenRouter·Google AI Studio를 연결하세요.", "usage_limit");
        if (output.Contains("usage limit", StringComparison.OrdinalIgnoreCase))
            return new AiException("이 ChatGPT 계정의 사용 한도를 다 썼습니다. 한도가 풀린 뒤 다시 하거나 ‘다른 계정으로 로그인’하세요.", "usage_limit");
        if (output.Contains("Not logged in", StringComparison.OrdinalIgnoreCase) || output.Contains("401", StringComparison.Ordinal) || output.Contains("log in again", StringComparison.OrdinalIgnoreCase))
            return new AiException("Codex 로그인이 풀렸습니다. 설정 → AI 연결에서 Codex로 다시 로그인하세요.", "signed_out");
        return new AiException("Codex가 답하지 못했습니다" + Described(LastLine(output)) + ". 잠시 뒤 다시 하세요.");
    }
    static string? LastLine(string output) => output.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith("ERROR", StringComparison.OrdinalIgnoreCase))
        ?? output.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0);

    // Runs this PC's Codex without a window. The text to work on goes in on standard input, never on the command line.
    static async Task<(int Code, string Output)> RunCodex(IEnumerable<string> arguments, string? input, TimeSpan limit, CancellationToken cancel, string? tooSlow = null, bool capture = true)
    {
        var program = CodexProgram() ?? throw new AiException("이 PC에서 Codex를 찾지 못했습니다. 교무톡을 최신 버전으로 다시 설치하세요.");
        var start = new ProcessStartInfo(program)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = capture, RedirectStandardError = capture, RedirectStandardInput = input is not null
        };
        if (capture) { start.StandardOutputEncoding = Encoding.UTF8; start.StandardErrorEncoding = Encoding.UTF8; }
        if (input is not null) start.StandardInputEncoding = new UTF8Encoding(false);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        Process process;
        try { process = Process.Start(start) ?? throw new AiException("Codex를 시작하지 못했습니다."); }
        catch (System.ComponentModel.Win32Exception) { throw new AiException("Codex를 시작하지 못했습니다. 보안 프로그램이 막았는지 확인하거나 교무톡을 다시 설치하세요."); }
        using (process)
        {
            var output = capture ? process.StandardOutput.ReadToEndAsync(cancel) : Task.FromResult(""); var errors = capture ? process.StandardError.ReadToEndAsync(cancel) : Task.FromResult("");
            if (input is not null) { await process.StandardInput.WriteAsync(input); process.StandardInput.Close(); }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel); timeout.CancelAfter(limit);
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                try { process.Kill(true); } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                if (cancel.IsCancellationRequested) throw;
                throw new AiException(tooSlow ?? "Codex의 응답이 너무 늦습니다. 잠시 뒤 다시 하세요.");
            }
            return (process.ExitCode, await output + "\n" + await errors);
        }
    }

    public static void SignOut(string provider) => Save(provider == ChatGpt ? Current.With(ChatGpt, Current.Of(ChatGpt) is { ClientId: { } id } ? new Account(ClientId: id) : null) : Current.With(provider, null));

    static StringContent JsonContent(object value) => new(JsonSerializer.Serialize(value, Json), Encoding.UTF8, "application/json");

    // ── What the teacher asks for ──
    // Dated: the rewrite turns words like ‘내일’ into dates, so it is told what today is when it is asked.
    public sealed record Rewrite(string Label, string Instructions, bool Dated = false)
    {
        public string Prompt(DateTime today) => Dated ? Instructions + " 오늘은 " + StyleCheck.Day(today) + "입니다." : Instructions;
    }
    const string Keep = " 사실·날짜·시간·장소·숫자·사람 이름·요청 사항은 바꾸지 말고, 없는 내용을 지어내지 마세요. 설명이나 인사말 없이 고친 글만 출력하세요." + StyleCheck.Guide;
    public static readonly Rewrite[] Rewrites =
    [
        new("맞춤법·문장 다듬기", "다음은 한국 고등학교 교사가 동료 교직원에게 보내는 업무 메시지 초안입니다. 맞춤법과 띄어쓰기를 고치고 어색한 문장을 자연스럽게 다듬으세요." + Keep),
        new("더 짧게", "다음은 한국 고등학교 교사가 동료 교직원에게 보내는 업무 메시지 초안입니다. 핵심만 남겨 더 짧고 읽기 쉽게 줄이세요." + Keep),
        new("정중한 안내 말투로", "다음은 한국 고등학교 교사가 동료 교직원에게 보내는 업무 메시지 초안입니다. 교직원 전체에게 보내는 정중한 업무 안내 말투(‘~하시기 바랍니다’)로 바꾸세요." + Keep),
        new("공식 행사 안내로 정리", "다음은 한국 고등학교 교사가 동료 교직원에게 보내는 행사·업무 안내 초안입니다. 공식 행사 안내문으로 정리하세요. 첫 줄에 ‘[안내] 행사 이름’처럼 제목을 한 줄 쓰고 한 줄을 비운 뒤, ‘일시 : ’, ‘장소 : ’, ‘대상 : ’, ‘내용 : ’, ‘준비물 : ’, ‘문의 : ’ 순서로 항목마다 한 줄씩 쓰세요. 초안에 정보가 없는 항목은 그 줄을 빼세요. 초안에 이 여섯 가지에 들어가지 않는 정보(예: 복장, 신청 방법, 제출 기한)가 있으면 알맞은 항목 이름을 붙여 줄을 더하세요. 일시는 ‘2026. 11. 20.(금) 15:00’처럼 쓰고, ‘내일’·‘모레’·‘다음 주 금요일’처럼 날을 가리키는 말은 끝에 적은 오늘 날짜를 기준으로 실제 날짜로 바꾸세요. 같은 날을 정확히 적는 것이니 날짜를 바꾸는 것이 아닙니다." + Keep, true),
    ];
}

public sealed class AiException(string message, string? code = null) : InvalidOperationException(message)
{
    public string? Code { get; } = code;
}
