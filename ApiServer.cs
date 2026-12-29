using System.IO;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HallNative;

/// <summary>
/// 大厅自己的本机 HTTP 口（Kestrel）。只做服务和现有守门客户端兼容，原生界面不经过它。
/// 凭据仍是成员表里的 token_hash；不认识令牌一律 401。
/// </summary>
public sealed class ApiServer : IDisposable
{
    public const string Version = "1.0.0";
    private readonly HallStore _store;
    private readonly string _host;
    private readonly int _port;
    private WebApplication? _app;
    public string BaseUrl => $"http://{(_host is "0.0.0.0" or "+" or "*" ? "127.0.0.1" : _host)}:{_port}";

    public ApiServer(HallStore store, string host, int port)
    { _store = store; _host = host; _port = port; }

    private static void Log(string text)
    {
        try { File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "native-server.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {text}\n"); } catch { }
    }

    public void Start()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 40L * 1024 * 1024);
        builder.WebHost.UseUrls($"http://{_host}:{_port}");
        var app = builder.Build();
        app.Use(async (ctx, next) =>
        {
            Log("req " + ctx.Request.Method + " " + ctx.Request.Path);
            try { await next(); Log("res " + ctx.Response.StatusCode + " " + ctx.Request.Path); }
            catch (ArgumentException ex) { ctx.Response.StatusCode = 400; await ctx.Response.WriteAsJsonAsync(new { error = ex.Message }); }
            catch (JsonException ex) { ctx.Response.StatusCode = 400; await ctx.Response.WriteAsJsonAsync(new { error = "内容格式不对：" + ex.Message }); }
            catch (Exception ex)
            {
                Log("http-error " + ctx.Request.Path + " " + ex.Message);
                if (!ctx.Response.HasStarted) { ctx.Response.StatusCode = 500; await ctx.Response.WriteAsJsonAsync(new { error = ex.Message }); }
            }
        });

        app.MapGet("/api/ping", () => Results.Json(new { ok = true, service = "hall-native", version = Version, pid = Environment.ProcessId, port = _port }));
        app.MapGet("/api/state", () =>
        {
            var st = new
            {
                ok = true, server_time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
                members = _store.GetMembers(true), notes = _store.GetNotes(), tasks = _store.GetTasks(),
                announcement = _store.GetMeta("announcement", ""), engine = "native-csharp"
            };
            return Results.Json(st);
        });

        app.MapGet("/api/messages", (HttpContext ctx) =>
        {
            var g = ctx.Request.Query["group_id"].ToString();
            if (string.IsNullOrWhiteSpace(g)) g = "hall";
            var limit = int.TryParse(ctx.Request.Query["limit"], out var l) ? Math.Clamp(l, 1, 500) : 200;
            return Results.Json(new { group_id = g, messages = _store.GetMessages(g, limit), server_time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0 });
        });
        app.MapGet("/api/messages/{id}", (string id, HttpContext ctx) =>
        {
            // 原生界面直接查库；这是给旧习惯的兼容口。
            var g = ctx.Request.Query["group_id"].ToString();
            var all = _store.GetMessages(string.IsNullOrWhiteSpace(g) ? "hall" : g, 500);
            var m = all.FirstOrDefault(x => x.Id == id);
            return m == null ? Results.Json(new { error = "没有这条消息" }, statusCode: 404) : Results.Json(new { ok = true, message = m });
        });
        app.MapPost("/api/send", async (HttpContext ctx) =>
        {
            var j = await ReadJson(ctx);
            var text = JStr(j, "text"); if (text.Length == 0) text = JStr(j, "msg");
            var res = _store.SendMessage("owner", text, JList(j, "mentions"), JStr(j, "group_id", "groupId", "hall"), JStr(j, "client_msg_id", "clientMsgId"), JStr(j, "attachment_id", "attachmentId"), JStr(j, "quote_id", "quoteId"));
            return Results.Json(new { ok = true, message_id = res.MessageId, deliveries = res.Deliveries, send_state = res.SendState, duplicate = res.Duplicate });
        });

        app.MapGet("/api/announcement", () => Results.Json(new { text = _store.GetMeta("announcement", "") }));
        app.MapPost("/api/announcement", async (HttpContext ctx) =>
        {
            var j = await ReadJson(ctx);
            _store.SetMeta("announcement", JStr(j, "text").Trim());
            return Results.Json(new { ok = true });
        });
        app.MapGet("/api/notes", () => Results.Json(new { notes = _store.GetNotes() }));
        app.MapPost("/api/notes", async (HttpContext ctx) =>
        {
            var j = await ReadJson(ctx);
            if (!_store.AddNote(JStr(j, "text"))) return Results.Json(new { error = "笔记内容不能是空的" }, statusCode: 400);
            return Results.Json(new { ok = true, notes = _store.GetNotes() });
        });
        app.MapDelete("/api/notes/{id}", (string id) => { _store.DeleteNote(id); return Results.Json(new { ok = true }); });
        app.MapGet("/api/tasks", () => Results.Json(new { tasks = _store.GetTasks() }));
        app.MapPost("/api/tasks", async (HttpContext ctx) =>
        {
            var j = await ReadJson(ctx);
            if (!_store.AddTask(JStr(j, "title"))) return Results.Json(new { error = "任务内容不能是空的" }, statusCode: 400);
            return Results.Json(new { ok = true, tasks = _store.GetTasks() });
        });
        app.MapPost("/api/tasks/{id}/status", async (string id, HttpContext ctx) =>
        {
            var j = await ReadJson(ctx);
            if (!_store.ToggleTask(id, JStr(j, "status", "status", "待办"))) return Results.Json(new { error = "没有这条任务" }, statusCode: 404);
            return Results.Json(new { ok = true, tasks = _store.GetTasks() });
        });
        app.MapDelete("/api/tasks/{id}", (string id) => { _store.DeleteTask(id); return Results.Json(new { ok = true }); });
        app.MapPost("/api/groups", async (HttpContext ctx) =>
        {
            var j = await ReadJson(ctx);
            var g = _store.CreateGroup(JStr(j, "name"));
            return Results.Json(new { ok = true, group = g, groups = _store.GetGroups() });
        });
        app.MapPost("/api/groups/{id}/rename", async (string id, HttpContext ctx) =>
        {
            var j = await ReadJson(ctx);
            var (code, json) = _store.RenameGroup(id, JStr(j, "name"));
            return Results.Text(json, "application/json", Encoding.UTF8, code);
        });
        app.MapDelete("/api/groups/{id}", (string id) =>
        {
            var (code, json) = _store.DeleteGroup(id);
            return Results.Text(json, "application/json", Encoding.UTF8, code);
        });
        app.MapGet("/api/search", (HttpContext ctx) =>
        {
            var q = ctx.Request.Query["q"].ToString();
            var g = ctx.Request.Query["group_id"].ToString();
            var limit = int.TryParse(ctx.Request.Query["limit"], out var l) ? l : 100;
            var found = _store.SearchMessages(q, g, limit);
            return Results.Json(new { ok = true, query = q.Trim(), count = found.Count, messages = found });
        });

        // ---------- 原生版 v1.3 高级互动：接口直送，不依赖界面按键 ----------
        app.MapGet("/api/files", () => Results.Json(new { ok = true, files = _store.GetAttachments(200) }));
        app.MapGet("/api/attach/{id}", (string id) =>
        {
            var info = _store.GetAttachmentInfo(id); var data = _store.GetAttachmentData(id);
            if (info == null || data == null) return Results.Json(new { error = "没有这个附件" }, statusCode: 404);
            return Results.File(data, ContentType(info.Name), info.Name);
        });
        app.MapPost("/api/attach", async (HttpContext ctx) =>
        {
            var j = await ReadJson(ctx);
            var b64 = JStr(j, "data", "data_base64", "base64");
            if (b64.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && b64.Contains(',')) b64 = b64[(b64.IndexOf(',') + 1)..];
            byte[] bytes; try { bytes = Convert.FromBase64String(b64); } catch { return Results.Json(new { error = "附件内容不是有效的 base64" }, statusCode: 400); }
            var info = _store.SaveAttachment("owner", JStr(j, "name"), bytes);
            return Results.Json(new { ok = true, attachment = info, id = info.Id });
        });
        app.MapPost("/api/react", async (HttpContext ctx) =>
        {
            var j = await ReadJson(ctx);
            var on = _store.ToggleReaction(JStr(j, "message_id", "messageId"), JStr(j, "who") is { Length: > 0 } w ? w : "owner", JStr(j, "emoji"));
            return Results.Json(new { ok = true, on });
        });
        app.MapPost("/api/pin", async (HttpContext ctx) =>
        {
            var j = await ReadJson(ctx);
            var on = JBool(j, "on");
            return _store.SetPinned(JStr(j, "message_id", "messageId"), on) ? Results.Json(new { ok = true, on }) : Results.Json(new { error = "没有这条消息" }, statusCode: 404);
        });
        app.MapGet("/api/polls", (HttpContext ctx) => Results.Json(new { ok = true, polls = _store.GetPolls(ctx.Request.Query["group_id"].ToString() is { Length: > 0 } g ? g : null) }));
        app.MapPost("/api/polls", async (HttpContext ctx) =>
        {
            var j = await ReadJson(ctx);
            try
            {
                var poll = _store.CreatePoll(JStr(j, "group_id", "groupId", "hall"), JStr(j, "creator") is { Length: > 0 } c ? c : "owner", JStr(j, "question"), JStrList(j, "options"), JInt(j, "max_selections", "maxSelections", 1));
                return Results.Json(new { ok = true, poll });
            }
            catch (ArgumentException ex) { return Results.Json(new { error = ex.Message }, statusCode: 400); }
        });
        app.MapPost("/api/poll", async (HttpContext ctx) =>
        {
            var j = await ReadJson(ctx);
            try
            {
                if (JStr(j, "question").Length > 0)
                {
                    var poll = _store.CreatePoll(JStr(j, "group_id", "groupId", "hall"), JStr(j, "creator") is { Length: > 0 } c ? c : "owner", JStr(j, "question"), JStrList(j, "options"), JInt(j, "max_selections", "maxSelections", 1));
                    return Results.Json(new { ok = true, poll });
                }
                var updated = _store.VotePoll(JStr(j, "poll_id", "pollId"), JStr(j, "voter") is { Length: > 0 } v ? v : "owner", JIntList(j, "selections", "options"));
                return Results.Json(new { ok = true, poll = updated });
            }
            catch (ArgumentException ex) { return Results.Json(new { error = ex.Message }, statusCode: 400); }
        });
        app.MapGet("/api/events", (HttpContext ctx) => Results.Json(new { ok = true, events = _store.GetEvents(ctx.Request.Query["group_id"].ToString() is { Length: > 0 } g ? g : null) }));
        app.MapPost("/api/events", async (HttpContext ctx) =>
        {
            var j = await ReadJson(ctx);
            try
            {
                var ev = _store.CreateEvent(JStr(j, "group_id", "groupId", "hall"), JStr(j, "creator") is { Length: > 0 } c ? c : "owner", JStr(j, "title"), JStr(j, "location"), JDouble(j, "starts_at", "startsAt"), JInt(j, "capacity", "capacity", 0), JStr(j, "description"));
                return Results.Json(new { ok = true, @event = ev });
            }
            catch (ArgumentException ex) { return Results.Json(new { error = ex.Message }, statusCode: 400); }
        });
        app.MapPost("/api/event", async (HttpContext ctx) =>
        {
            var j = await ReadJson(ctx);
            try
            {
                if (JStr(j, "event_id", "eventId").Length > 0)
                {
                    var status = JStr(j, "status"); var join = !(status is "取消" or "cancel" or "no") && !JBool(j, "cancel");
                    var ev = _store.JoinEvent(JStr(j, "event_id", "eventId"), JStr(j, "who", "attendee") is { Length: > 0 } a ? a : "owner", join);
                    return Results.Json(new { ok = true, @event = ev });
                }
                var created = _store.CreateEvent(JStr(j, "group_id", "groupId", "hall"), JStr(j, "creator") is { Length: > 0 } c ? c : "owner", JStr(j, "title"), JStr(j, "location"), JDouble(j, "starts_at", "startsAt"), JInt(j, "capacity", "capacity", 0), JStr(j, "description"));
                return Results.Json(new { ok = true, @event = created });
            }
            catch (ArgumentException ex) { return Results.Json(new { error = ex.Message }, statusCode: 400); }
        });
        app.MapGet("/api/scheduled", (HttpContext ctx) => Results.Json(new { ok = true, scheduled = _store.GetScheduled(ctx.Request.Query["group_id"].ToString() is { Length: > 0 } g ? g : null) }));
        app.MapPost("/api/scheduled", async (HttpContext ctx) =>
        {
            var j = await ReadJson(ctx);
            try
            {
                var s = _store.ScheduleMessage(JStr(j, "group_id", "groupId", "hall"), JStr(j, "text"), JDouble(j, "send_at", "sendAt"), JStr(j, "owner") is { Length: > 0 } o ? o : "owner");
                return Results.Json(new { ok = true, scheduled = s });
            }
            catch (ArgumentException ex) { return Results.Json(new { error = ex.Message }, statusCode: 400); }
        });
        app.MapPost("/api/scheduled/{id}/cancel", (string id) => Results.Json(new { ok = _store.CancelScheduled(id) }));
        app.MapGet("/api/summary", (HttpContext ctx) =>
        {
            var g = ctx.Request.Query["group_id"].ToString(); if (string.IsNullOrWhiteSpace(g)) g = "hall";
            var n = int.TryParse(ctx.Request.Query["limit"], out var k) ? k : 40;
            return Results.Json(new { ok = true, group_id = g, summary = _store.SummarizeGroup(g, n) });
        });

        // 改话、撤回：只动厅主自己发的消息；撤回还会把还没做完的投递单一起收掉。
        app.MapPost("/api/messages/{id}/edit", async (string id, HttpContext ctx) =>
        {
            var j = await ReadJson(ctx);
            var (code, json) = _store.EditMessage(id, JStr(j, "text"));
            return Results.Text(json, "application/json", Encoding.UTF8, code);
        });
        app.MapPost("/api/messages/{id}/recall", (string id) =>
        {
            var (code, json) = _store.RecallMessage(id);
            return Results.Text(json, "application/json", Encoding.UTF8, code);
        });

        // 联系人：界面走这里删除；删完移进 deleted_members，历史保留、令牌作废。
        app.MapDelete("/api/members/{id}", (string id) =>
        {
            var r = _store.DeleteMember(id);
            return r.ok ? Results.Json(new { ok = true, message = r.message }) : Results.Json(new { error = r.message }, statusCode: 400);
        });
        app.MapPost("/api/members", async (HttpContext ctx) =>
        {
            var j = await ReadJson(ctx);
            var name = JStr(j, "name");
            var kind = JStr(j, "kind");
            var role = JStr(j, "role");
            var r = _store.AddMember(name ?? "", string.IsNullOrWhiteSpace(kind) ? "Agent" : kind, role ?? "");
            return r.ok
                ? Results.Json(new { ok = true, member_id = r.id, token = r.token, name, kind = string.IsNullOrWhiteSpace(kind) ? "Agent" : kind, role })
                : Results.Json(new { error = r.message }, statusCode: 400);
        });

        // ---------- 守门客户端接口：沿用成员令牌与投递单号，旧 guard 不用改地址口径 ----------
        app.MapPost("/api/member/heartbeat", async (HttpContext ctx) =>
        {
            var j = await ReadJson(ctx);
            var token = JStr(j, "token"); var mid = JStr(j, "member_id", "memberId");
            var (m, fail) = Auth(ctx, token, mid); if (fail != null) return fail;
            var bye = JBool(j, "bye") || JBool(j, "offline");
            _store.Heartbeat(m!.Id, bye);
            var now = _store.GetMember(m.Id)!;
            return Results.Json(new { ok = true, member_id = now.Id, state = now.State, status = now.PresenceText, busy = now.Busy, name = now.Name });
        });
        app.MapGet("/api/member/inbox", async (HttpContext ctx) =>
        {
            var mid = ctx.Request.Query["member_id"].ToString();
            var (m, fail) = Auth(ctx, null, mid); if (fail != null) return fail;
            var wait = int.TryParse(ctx.Request.Query["wait"], out var w) ? w : 0;
            var resume = ctx.Request.Query["resume"].ToString() is "1" or "true" or "True";
            var r = await _store.WaitInbox(m!.Id, wait, resume, ctx.RequestAborted);
            return Results.Json(r);
        });
        app.MapPost("/api/member/ack", async (HttpContext ctx) =>
        {
            var j = await ReadJson(ctx); var mid = JStr(j, "member_id", "memberId");
            var (m, fail) = Auth(ctx, JStr(j, "token"), mid); if (fail != null) return fail;
            var (code, json) = _store.Ack(m!.Id, JStr(j, "delivery_id", "deliveryId", "did"));
            return Results.Text(json, "application/json", Encoding.UTF8, code);
        });
        app.MapPost("/api/member/working", async (HttpContext ctx) =>
        {
            var j = await ReadJson(ctx); var mid = JStr(j, "member_id", "memberId");
            var (m, fail) = Auth(ctx, JStr(j, "token"), mid); if (fail != null) return fail;
            var (code, json) = _store.Working(m!.Id, JStr(j, "delivery_id", "deliveryId", "did"));
            return Results.Text(json, "application/json", Encoding.UTF8, code);
        });
        app.MapPost("/api/member/reply", async (HttpContext ctx) =>
        {
            var j = await ReadJson(ctx); var mid = JStr(j, "member_id", "memberId");
            var (m, fail) = Auth(ctx, JStr(j, "token"), mid); if (fail != null) return fail;
            var (code, json) = _store.Reply(m!.Id, JStr(j, "delivery_id", "deliveryId", "did"), JStr(j, "text"), JList(j, "mentions"));
            return Results.Text(json, "application/json", Encoding.UTF8, code);
        });
        // 成员凭令牌主动发消息：不必再等一张投递单；@谁照常开单，发信人只能是自己。
        app.MapPost("/api/member/send", async (HttpContext ctx) =>
        {
            var j = await ReadJson(ctx); var mid = JStr(j, "member_id", "memberId");
            var (m, fail) = Auth(ctx, JStr(j, "token"), mid); if (fail != null) return fail;
            try
            {
                var res = _store.SendMessage(m!.Id, JStr(j, "text", "msg"), JList(j, "mentions"), JStr(j, "group_id", "groupId", "hall"), JStr(j, "client_msg_id", "clientMsgId"), JStr(j, "attachment_id", "attachmentId"), JStr(j, "quote_id", "quoteId"));
                return Results.Json(new { ok = true, sender = m.Id, message_id = res.MessageId, deliveries = res.Deliveries, send_state = res.SendState, duplicate = res.Duplicate });
            }
            catch (ArgumentException ex) { return Results.Json(new { error = ex.Message }, statusCode: 400); }
        });
        app.MapPost("/api/member/fail", async (HttpContext ctx) =>
        {
            var j = await ReadJson(ctx); var mid = JStr(j, "member_id", "memberId");
            var (m, fail) = Auth(ctx, JStr(j, "token"), mid); if (fail != null) return fail;
            var (code, json) = _store.Fail(m!.Id, JStr(j, "delivery_id", "deliveryId", "did"), JStr(j, "note"));
            return Results.Text(json, "application/json", Encoding.UTF8, code);
        });

        _app = app;
        app.StartAsync().GetAwaiter().GetResult();
        Log($"started {BaseUrl} pid={Environment.ProcessId}");
    }

    public void Dispose()
    {
        var app = Interlocked.Exchange(ref _app, null);
        if (app == null) return;
        try { app.StopAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult(); } catch { }
        try { app.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
        Log("stopped");
    }

    private (MemberInfo? member, IResult? fail) Auth(HttpContext ctx, string? bodyToken, string? memberId)
    {
        var token = bodyToken ?? "";
        if (token.Length == 0)
        {
            var auth = ctx.Request.Headers.Authorization.ToString();
            if (auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) token = auth[7..].Trim();
        }
        if (token.Length == 0) token = ctx.Request.Headers["X-Member-Token"].ToString();
        if (token.Length == 0) token = ctx.Request.Query["token"].ToString();
        if (token.Length == 0) return (null, Results.Json(new { error = "缺少令牌" }, statusCode: 401));
        var m = _store.GetMemberByToken(token);
        if (m == null) return (null, Results.Json(new { error = "令牌不认，或者联系人已被删除" }, statusCode: 401));
        if (!string.IsNullOrWhiteSpace(memberId) && !string.Equals(memberId, m.Id, StringComparison.Ordinal))
            return (null, Results.Json(new { error = "令牌和成员对不上" }, statusCode: 403));
        return (m, null);
    }

    private static async Task<JsonElement?> ReadJson(HttpContext ctx)
    {
        try
        {
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : null;
        }
        catch (JsonException) { return null; }
    }
    private static string JStr(JsonElement? j, params string[] names)
    {
        if (j is { ValueKind: JsonValueKind.Object } o)
            foreach (var n in names)
                if (o.TryGetProperty(n, out var v))
                    return v.ValueKind switch
                    {
                        JsonValueKind.String => v.GetString() ?? "",
                        JsonValueKind.Null or JsonValueKind.Undefined => "",
                        _ => v.GetRawText()
                    };
        return "";
    }
    private static bool JBool(JsonElement? j, string name)
    {
        if (j is not { ValueKind: JsonValueKind.Object } o || !o.TryGetProperty(name, out var v)) return false;
        return v.ValueKind == JsonValueKind.True || (v.ValueKind == JsonValueKind.Number && v.GetRawText() != "0") || (v.ValueKind == JsonValueKind.String && v.GetString() is "1" or "true" or "True");
    }
    private static int JInt(JsonElement? j, string name, string alt, int fallback)
    {
        if (j is { ValueKind: JsonValueKind.Object } o)
        {
            foreach (var n in new[] { name, alt })
                if (o.TryGetProperty(n, out var v))
                {
                    if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n0)) return n0;
                    if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out var n1)) return n1;
                }
        }
        return fallback;
    }
    private static double JDouble(JsonElement? j, string name, string alt)
    {
        if (j is { ValueKind: JsonValueKind.Object } o)
            foreach (var n in new[] { name, alt })
                if (o.TryGetProperty(n, out var v))
                {
                    if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)) return d;
                    if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), out var d2)) return d2;
                }
        return 0;
    }
    private static List<string> JStrList(JsonElement? j, string name)
    {
        var list = new List<string>();
        if (j is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array)
            foreach (var x in v.EnumerateArray()) list.Add(x.ValueKind == JsonValueKind.String ? x.GetString() ?? "" : x.ToString());
        return list;
    }
    private static List<int> JIntList(JsonElement? j, params string[] names)
    {
        var list = new List<int>();
        if (j is { ValueKind: JsonValueKind.Object } o)
            foreach (var n in names)
                if (o.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Array)
                    foreach (var x in v.EnumerateArray())
                    {
                        if (x.ValueKind == JsonValueKind.Number && x.TryGetInt32(out var i)) list.Add(i);
                        else if (x.ValueKind == JsonValueKind.String && int.TryParse(x.GetString(), out var j0)) list.Add(j0);
                    }
        return list;
    }
    private static string ContentType(string name)
    {
        return Path.GetExtension(name).ToLowerInvariant() switch
        {
            ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".gif" => "image/gif", ".webp" => "image/webp", ".bmp" => "image/bmp", ".ico" => "image/x-icon",
            ".wav" => "audio/wav", ".mp3" => "audio/mpeg", ".m4a" => "audio/mp4", ".ogg" => "audio/ogg", ".aac" => "audio/aac", ".flac" => "audio/flac",
            ".txt" or ".md" => "text/plain; charset=utf-8", ".json" => "application/json", ".pdf" => "application/pdf", _ => "application/octet-stream"
        };
    }
    private static List<string> JList(JsonElement? j, string name)
    {
        var list = new List<string>();
        if (j is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array)
            foreach (var x in v.EnumerateArray()) if (x.ValueKind == JsonValueKind.String) list.Add(x.GetString() ?? "");
        return list;
    }
}
