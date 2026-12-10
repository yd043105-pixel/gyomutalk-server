using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace SchoolMessenger.Desktop;

// This PC copy is the only home of messages, chat and anonymous answers: the server just passes them on.
// With no copy here there is nothing to show, even under the same account.
// DPAPI protects against other Windows accounts; it does not protect a compromised signed-in account.
public sealed class MessageArchive(string root,Api api)
{
    readonly string directory=Path.Combine(root,"messages",Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(api.Address.AbsoluteUri+"|"+api.Session!.User!.Id))));
    readonly HashSet<string> recalled=new();
    readonly SemaphoreSlim gate=new(1,1);
    readonly Dictionary<string,ChatEntry[]> rooms=new();
    string Named(string prefix,string id){if(!Guid.TryParseExact(id,"N",out _))throw new InvalidOperationException("번호가 올바르지 않습니다.");return Path.Combine(directory,prefix+id+".dpapi");}
    void Write<T>(string path,T value)
    {
        Directory.CreateDirectory(directory);var temporary=path+".tmp";
        try{File.WriteAllBytes(temporary,ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(value),null,DataProtectionScope.CurrentUser));File.Move(temporary,path,true);}
        finally{if(File.Exists(temporary))File.Delete(temporary);}
    }
    static T? Read<T>(string path)
    {
        if(!File.Exists(path))return default;
        try{return JsonSerializer.Deserialize<T>(ProtectedData.Unprotect(File.ReadAllBytes(path),null,DataProtectionScope.CurrentUser));}
        catch(Exception error)when(error is IOException or JsonException or CryptographicException){return default;}
    }
    // ponytail: one file per room rewritten on every save; split by month if rooms grow past a few MB.
    public ChatEntry[] ChatEntries(string room)
    {
        if(!rooms.TryGetValue(room,out var entries))rooms[room]=entries=Read<ChatEntry[]>(Named("chat-",room))??[];
        return entries;
    }
    public string? ChatPreview(string room)=>ChatEntries(room).LastOrDefault() is{} last?SchoolMessenger.Shared.MessageText.Excerpt(last.Body,80):null;
    // A room's number counts what can be read here: messages only another PC holds would stay unread for good.
    public async Task<ChatRoom[]> LocalRooms(ChatRoom[] server)
    {
        var me=api.Session!.User!.Id;var result=new List<ChatRoom>();
        foreach(var room in server)
        {
            if(room.Unread>0)try{await KeepRoom(room.Id);}catch(ApiRequestException){}
            result.Add(room with{Unread=ChatEntries(room.Id).Count(e=>e.Sequence>room.LastRead&&e.SenderId!=me),Preview=ChatPreview(room.Id)??room.Preview});
        }
        return result.ToArray();
    }
    public void DropRoom(string room){rooms.Remove(room);File.Delete(Named("chat-",room));}
    // Lines pushed by the server (ChatEntry) join the room here at once; KeepRoom saves them and tells the server a moment later.
    public ChatEntry[] Append(string room,IEnumerable<ChatEntry> entries)
    {
        var known=ChatEntries(room);var have=known.Select(e=>e.Sequence).ToHashSet();
        var added=entries.Where(e=>have.Add(e.Sequence)).OrderBy(e=>e.Sequence).ToArray();
        if(added.Length>0)rooms[room]=known.Concat(added).OrderBy(e=>e.Sequence).ToArray();
        return added;
    }
    // Saved first and confirmed after, so a crash in between only means fetching the same messages again. Returns the lines
    // that were not here yet (a push that never arrived).
    public async Task<ChatEntry[]> KeepRoom(string room)
    {
        await gate.WaitAsync();
        try
        {
            var kept=ChatEntries(room).ToDictionary(e=>e.Sequence);var before0=kept.Keys.ToHashSet();var found=new List<ChatEntry>();long newest=0;long? before=null;
            while(true)
            {
                var page=await api.Get<ChatEntry[]>($"api/chats/{room}/messages"+(before is{}?"?before="+before:""));
                foreach(var entry in page){kept[entry.Sequence]=entry;newest=Math.Max(newest,entry.Sequence);}
                if(page.Length<100)break;before=page[0].Sequence;
            }
            if(newest==0)return [];
            // Lines pushed while the server was asked stay too.
            foreach(var entry in ChatEntries(room))kept.TryAdd(entry.Sequence,entry);
            var all=kept.Values.OrderBy(e=>e.Sequence).ToArray();Write(Named("chat-",room),all);rooms[room]=all;
            found.AddRange(all.Where(e=>!before0.Contains(e.Sequence)));
            // A server not yet updated cannot take the confirmation; it hands the same messages out again until it can.
            try{await api.Send<JsonElement>(HttpMethod.Post,$"api/chats/{room}/stored",new{sequence=newest});}catch(ApiRequestException){}
            return found.ToArray();
        }
        finally{gate.Release();}
    }
    public int BallotCount(string survey)=>Read<SurveyResponse[]>(Named("survey-",survey))?.Length??0;
    // Anonymous answers move here from the server. The answers kept here are all the owner will ever see.
    public async Task<SurveyResults> KeepBallots(SurveyResults server,string survey)
    {
        await gate.WaitAsync();
        try
        {
            var path=Named("survey-",survey);var merged=(Read<SurveyResponse[]>(path)??[]).Concat(server.Responses).DistinctBy(r=>r.Id).OrderBy(r=>r.Id,StringComparer.Ordinal).ToArray();
            if(server.Responses.Length>0)
            {
                Write(path,merged);
                foreach(var part in server.Responses.Select(r=>r.Id).Chunk(500))await api.Send<JsonElement>(HttpMethod.Post,$"api/surveys/{survey}/ballots/stored",new{ids=part});
            }
            return server with{Responses=merged};
        }
        finally{gate.Release();}
    }
    public bool Has(string id)=>File.Exists(FilePath(id));
    // Messages from before suggestions moved here are not looked through again.
    static readonly long SuggestionsFrom=new DateTimeOffset(2026,11,4,0,0,0,TimeSpan.FromHours(9)).ToUnixTimeMilliseconds();
    Dictionary<string,Suggestion[]>? suggestions;
    string SuggestionsPath=>Path.Combine(directory,"suggestions.dpapi");
    Dictionary<string,Suggestion[]> Book()
    {
        if(suggestions is not null)return suggestions;
        suggestions=Read<Dictionary<string,Suggestion[]>>(SuggestionsPath)??new();
        // Suggestions saved before only requests with a deadline were suggested are sorted out once, on first use.
        // The message stays in the book, emptied, so it is not looked through again.
        var stale=suggestions.Where(p=>p.Value.Any(s=>!TaskCandidates.StillSuggested(s.DueDate,s.Evidence))).Select(p=>p.Key).ToArray();
        foreach(var message in stale)suggestions[message]=suggestions[message].Where(s=>TaskCandidates.StillSuggested(s.DueDate,s.Evidence)).ToArray();
        if(stale.Length!=0)try{Write(SuggestionsPath,suggestions);}catch(Exception error)when(error is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException){}
        return suggestions;
    }
    // Decided suggestions stay as an empty entry so the same message is not suggested twice.
    void Suggest(Detail value)
    {
        var me=api.Session!.User!.Id;var m=value.Message;var book=Book();
        if(m.Purged||m.SenderId==me||m.CreatedAt<SuggestionsFrom||book.ContainsKey(m.Id)||value.Recipients.All(r=>r.Id!=me)||m.Body.StartsWith("[시스템 자동 알림]",StringComparison.Ordinal))return;
        book[m.Id]=TaskCandidates.Candidates(m.Body,m.CreatedAt).Select(c=>new Suggestion(Guid.NewGuid().ToString("N"),m.Id,c.Title,c.Evidence,c.DueDate,m.CreatedAt,c.DueTime)).ToArray();
        Write(SuggestionsPath,book);
    }
    public Suggestion[] Suggestions(string message)=>Book().GetValueOrDefault(message)??[];
    public Suggestion[] AllSuggestions()=>Book().Values.SelectMany(s=>s).OrderBy(s=>s.DueDate is null).ThenBy(s=>s.DueDate,StringComparer.Ordinal).ThenBy(s=>s.DueTime is null).ThenBy(s=>s.DueTime,StringComparer.Ordinal).ToArray();
    public void Decide(string message,string suggestion)
    {
        var book=Book();if(!book.TryGetValue(message,out var rows))return;
        book[message]=rows.Where(s=>s.Id!=suggestion).ToArray();Write(SuggestionsPath,book);
    }
    string FilePath(string id){if(!Guid.TryParseExact(id,"N",out _))throw new InvalidOperationException("메시지 번호가 올바르지 않습니다.");return Path.Combine(directory,id+".dpapi");}
    public void Save(Detail value)
    {
        if(recalled.Contains(value.Message.Id))return;
        value=Private(value);
        Directory.CreateDirectory(directory);var path=FilePath(value.Message.Id);var temporary=path+".tmp";
        try{File.WriteAllBytes(temporary,ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(value),null,DataProtectionScope.CurrentUser));File.Move(temporary,path,true);}
        finally{if(File.Exists(temporary))File.Delete(temporary);}
        details[value.Message.Id]=value;
        Suggest(value);
    }
    public void Remove(string id)
    {
        // A recalled or deleted message takes the pictures shown in its body with it.
        foreach(var image in SchoolMessenger.Contracts.MessageFormatRules.Images(Load(id)?.Message.Format))if(Guid.TryParseExact(image,"N",out _))File.Delete(Named("picture-",image));
        recalled.Add(id);details.Remove(id);File.Delete(FilePath(id));if(Book().Remove(id))Write(SuggestionsPath,Book());
    }
    // A picture in a message or chat is kept here, locked like the message itself, so it still shows after the server
    // deletes the attachment (30 days). Pictures over 20MB are not kept and are opened from the attachment instead.
    public const long PictureLimit=20*1024*1024;
    public async Task<byte[]?> Picture(string id)
    {
        var path=Named("picture-",id);
        if(File.Exists(path))try{return ProtectedData.Unprotect(await File.ReadAllBytesAsync(path),null,DataProtectionScope.CurrentUser);}catch(CryptographicException){}
        Directory.CreateDirectory(directory);
        var download=Path.Combine(directory,"picture-"+id+".download");var temporary=path+".tmp";
        try
        {
            await api.Download(id,download);
            if(new FileInfo(download).Length>PictureLimit)return null;
            var bytes=await File.ReadAllBytesAsync(download);
            await File.WriteAllBytesAsync(temporary,ProtectedData.Protect(bytes,null,DataProtectionScope.CurrentUser));File.Move(temporary,path,true);
            return bytes;
        }
        finally{if(File.Exists(download))File.Delete(download);if(File.Exists(temporary))File.Delete(temporary);}
    }
    // Each copy is unlocked from disk once and then kept: the mailbox fills up to 100 titles from here on every refresh, and
    // opening and decrypting each file again (with the virus scanner looking at every one) was what made the list stutter.
    readonly Dictionary<string,Detail?> details=new();
    // Who read a message is the sender's to see. Copies saved before 0.1.19 kept everyone's read times; they lose
    // them the first time this PC reads them.
    Detail Private(Detail value)
    {
        var me=api.Session?.User?.Id;
        if(me is null||value.Message.SenderId==me||value.Recipients.All(r=>r.Id==me||r.ReadAt is null))return value;
        return value with{Recipients=value.Recipients.Select(r=>r.Id==me?r:r with{ReadAt=null}).ToArray()};
    }
    public Detail? Load(string id)
    {
        if(details.TryGetValue(id,out var known))return known;
        var path=FilePath(id);if(!File.Exists(path))return null;
        Detail? value;
        try{value=JsonSerializer.Deserialize<Detail>(ProtectedData.Unprotect(File.ReadAllBytes(path),null,DataProtectionScope.CurrentUser));}
        catch(Exception error)when(error is IOException or JsonException or CryptographicException){return null;}
        if(value is not null&&!ReferenceEquals(Private(value),value))
            try{Save(value);if(details.TryGetValue(id,out var saved))return saved;}
            catch(Exception error)when(error is IOException or UnauthorizedAccessException or CryptographicException){}
        return details[id]=value is null?null:Private(value);
    }
    // Server answers carry fresh receipts and attachment state; the body comes from here once the server let it go.
    public Detail Merge(Detail server)
    {
        if(!server.Message.Purged){Save(server);return server;}
        return Load(server.Message.Id) is{} local?server with{Message=server.Message with{Title=local.Message.Title,Body=local.Message.Body,Format=local.Message.Format,Purged=false}}:server;
    }
    public IEnumerable<Detail> Search(string query)
    {
        if(!Directory.Exists(directory))yield break;
        // Chat, survey and suggestion files sit beside the messages under other names.
        foreach(var path in Directory.EnumerateFiles(directory,"*.dpapi").Where(p=>Guid.TryParseExact(Path.GetFileNameWithoutExtension(p),"N",out _)))
            if(Load(Path.GetFileNameWithoutExtension(path)) is{} value&&(value.Message.Title.Contains(query,StringComparison.CurrentCultureIgnoreCase)||value.Message.Body.Contains(query,StringComparison.CurrentCultureIgnoreCase)))yield return value;
    }
    // Returns whether the copy is here, so the server can be told (in one request for many: Confirm).
    async Task<bool> Fetch(string id)
    {
        if(Load(id) is not null)return true;
        // A network failure propagates so the sync cursor stays put; a refusal (recalled, no access) is final.
        Detail value;try{value=await api.Get<Detail>("api/messages/"+id+"?peek=true");}catch(ApiRequestException){return false;}
        if(value.Message.Purged)return false;Save(value);return true;
    }
    async Task Confirm(IReadOnlyCollection<string> ids)
    {
        foreach(var part in ids.Chunk(500))
        {
            try{await api.Send<JsonElement>(HttpMethod.Post,"api/messages/stored",new{ids=part});continue;}
            catch(ApiRequestException error)when(error.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.MethodNotAllowed){}
            // A server not yet updated takes them one by one.
            foreach(var id in part)try{await api.Send<JsonElement>(HttpMethod.Post,"api/messages/"+id+"/stored");}catch(ApiRequestException){}
        }
    }
    // surveys: also look for anonymous answers to keep, which only the full check every few minutes needs (it asked for the
    // whole survey list on every new message).
    public async Task Synchronize(bool surveys=true)
    {
        Directory.CreateDirectory(directory);var cursorPath=Path.Combine(directory,"cursor");
        var cursor=File.Exists(cursorPath)&&long.TryParse(File.ReadAllText(cursorPath),out var saved)?saved:0;
        for(var page=0;page<10;page++)
        {
            var changes=await api.Get<JsonElement>("api/messages/changes?after="+cursor);
            // Each message and each room once: 200 chat lines in one room are one fetch of that room, not 200 (a morning sign-in
            // after a busy evening went past the server's 600 requests a minute).
            var events=changes.GetProperty("events").EnumerateArray().Select(e=>(Kind:e.GetProperty("kind").GetString(),Id:e.GetProperty("resourceId").GetString()!)).ToArray();
            // Recalled by the sender, or deleted by this teacher on another PC: the copy here goes.
            var gone=events.Where(e=>e.Kind is "MessageRecalled" or "MessageDeleted").Select(e=>e.Id).ToHashSet();
            var kept=new List<string>();
            foreach(var id in events.Where(e=>e.Kind is "NewMessage" or "SentMessage").Select(e=>e.Id).Distinct().Where(id=>!gone.Contains(id)))if(await Fetch(id))kept.Add(id);
            if(kept.Count>0)await Confirm(kept);
            foreach(var id in gone)Remove(id);
            foreach(var room in events.Where(e=>e.Kind=="ChatChanged").Select(e=>e.Id).Distinct())try{await KeepRoom(room);}catch(ApiRequestException){}
            var next=changes.GetProperty("cursor").GetInt64();
            // Written only when it moves: a file rewritten every few seconds keeps the PC's virus scanner busy.
            if(next!=cursor){cursor=next;var temporary=cursorPath+".tmp";File.WriteAllText(temporary,cursor.ToString(System.Globalization.CultureInfo.InvariantCulture));File.Move(temporary,cursorPath,true);}
            if(!changes.GetProperty("hasMore").GetBoolean())break;
        }
        var me=api.Session!.User!.Id;
        if(surveys)foreach(var survey in await api.Get<SurveyItem[]>("api/surveys"))
            if(survey.Anonymous&&survey.OwnerId==me&&survey.ResponseCount>BallotCount(survey.Id))await KeepBallots(await api.Get<SurveyResults>($"api/surveys/{survey.Id}/results"),survey.Id);
        // Once per PC: keep chat that was on the server before PCs became its store.
        var chatsBackfilled=Path.Combine(directory,"chats-backfilled");
        if(!File.Exists(chatsBackfilled))
        {
            foreach(var room in await api.Get<ChatRoom[]>("api/chats"))try{await KeepRoom(room.Id);}catch(ApiRequestException){}
            File.WriteAllText(chatsBackfilled,"");
        }
        // Once per PC: keep the messages this account received or sent before PCs became the message store.
        var backfilled=Path.Combine(directory,"backfilled");if(File.Exists(backfilled))return;
        foreach(var box in new[]{"received","sent"})
            for(var offset=0;;offset+=100)
            {
                var rows=await api.Get<MessageItem[]>("api/messages?box="+box+"&offset="+offset);
                var kept=new List<string>();foreach(var row in rows)if(await Fetch(row.Id))kept.Add(row.Id);
                if(kept.Count>0)await Confirm(kept);
                if(rows.Length<100)break;
            }
        File.WriteAllText(backfilled,"");
    }
    internal void Verify(Detail value)
    {
        var bytes=File.ReadAllBytes(FilePath(value.Message.Id));
        var restored=JsonSerializer.Deserialize<Detail>(ProtectedData.Unprotect(bytes,null,DataProtectionScope.CurrentUser));
        if(JsonSerializer.Serialize(restored?.Message)!=JsonSerializer.Serialize(value.Message)||bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(value.Message.Body))>=0)throw new InvalidOperationException("메시지 사본 암호화·복원 검증 실패");
        if(Merge(value with{Message=value.Message with{Body="",Format=null,Purged=true}}).Message.Body!=value.Message.Body)throw new InvalidOperationException("서버가 본문을 지운 뒤 PC 사본으로 복원하지 못했습니다.");
        Remove(value.Message.Id);
        Save(value);
        if(File.Exists(FilePath(value.Message.Id)))throw new InvalidOperationException("회수된 메시지 사본이 다시 저장되었습니다.");
    }
}
