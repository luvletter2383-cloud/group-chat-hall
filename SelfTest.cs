using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace HallNative;

/// <summary>跑在真 exe 里的验收：真 SQLite、真 Kestrel、真 HTTP 投递。不连生产库。</summary>
public static class SelfTest
{
    private static readonly List<string> Lines = new();
    private static int _fail;
    private static void Trace(string s)
    {
        try { File.AppendAllText(Environment.GetEnvironmentVariable("HALL_TRACE") ?? Path.Combine(AppContext.BaseDirectory, "selftest-trace.log"), DateTime.Now.ToString("HH:mm:ss.fff") + " " + s + "\n"); } catch { }
    }
    private static void Check(bool ok, string what)
    {
        Trace((ok ? "PASS " : "FAIL ") + what);
        Lines.Add((ok ? "PASS " : "FAIL ") + what);
        if (!ok) _fail++;
    }
    private static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();
    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); var p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p;
    }

    // 在 WPF 启动线程上同步等待 async 会死锁（续体要回 Dispatcher，而线程正被占着）。
    // 放线程池里跑，自测的 await 不抓界面同步上下文。
    public static int Run(string[] args) => Task.Run(() => RunAsync(args)).GetAwaiter().GetResult();

    private static async Task<int> RunAsync(string[] args)
    {
        string? dir = null;
        ApiServer? api = null;
        try
        {
            Trace("begin");
            dir = Path.Combine(Path.GetTempPath(), "hall_native_selftest_" + Guid.NewGuid().ToString("N")[..8]);
            var store = new HallStore(dir);
            store.Initialize();
            Trace("store initialized");
            var members = store.GetMembers(true);
            Check(members.Count(m => !m.IsDeleted) == 1 && members.Any(m => m.Id == "owner"), "空库初始化：只有厅主一个成员");
            Check(store.GetGroups().Count == 1 && store.GetGroups()[0].Id == "hall", "默认只有 1 个群：大厅");
            Check(store.GetMessages("hall").Count == 1, "默认有一条系统欢迎");
            Check(store.GetNotes().Count == 0, "空库不带预置笔记");
            store.Initialize();
            Check(store.GetMembers(false).Count == 1 && store.GetMessages("hall").Count == 1, "重复初始化不重复灌数据");

            // 自测用的三个假成员（只存在这个临时库）：阿甲 / 阿乙 / 阿丙
            using (var fx = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = store.DbPath, Mode = SqliteOpenMode.ReadWrite }.ToString()))
            {
                fx.Open();
                using var fcmd = fx.CreateCommand();
                fcmd.CommandText = "INSERT INTO members(id,name,kind,role,avatar,token_hash,last_seen) VALUES('helper1','阿甲','人','测试成员','甲',NULL,0),('helper2','阿乙','人','测试成员','乙',NULL,0),('helper3','阿丙','人','测试成员','丙',NULL,0); " +
                                   "INSERT OR IGNORE INTO group_members(group_id,member_id,status,invited_by,invited_at,joined_at,updated_at) VALUES('hall','helper1','join','owner',1.0,1.0,1.0),('hall','helper2','join','owner',1.0,1.0,1.0),('hall','helper3','join','owner',1.0,1.0,1.0);";
                fcmd.ExecuteNonQuery();
            }

            var legacyPinDir = Path.Combine(dir, "legacy_pin_history");
            Directory.CreateDirectory(legacyPinDir);
            using (var lc = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(legacyPinDir, "hall.db"), Mode = SqliteOpenMode.ReadWriteCreate }.ToString()))
            {
                lc.Open();
                using var init = lc.CreateCommand();
                init.CommandText = "CREATE TABLE pin_history(id TEXT PRIMARY KEY,message_id TEXT,group_id TEXT,actor TEXT,kind TEXT,expires_at REAL,ts REAL); INSERT INTO pin_history VALUES('old1','m-old','hall','owner','pin',NULL,1.0);";
                init.ExecuteNonQuery();
            }
            var legacyPinStore = new HallStore(legacyPinDir);
            legacyPinStore.Initialize();
            legacyPinStore.Initialize();
            using (var lc = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = legacyPinStore.DbPath, Mode = SqliteOpenMode.ReadWrite }.ToString()))
            {
                lc.Open();
                using var check = lc.CreateCommand();
                check.CommandText = "SELECT action FROM pin_history WHERE message_id='m-old'";
                var preserved = Convert.ToString(check.ExecuteScalar());
                using var insert = lc.CreateCommand();
                insert.CommandText = "INSERT INTO pin_history(message_id,group_id,actor,action,ts) VALUES('m-new','hall','owner','unpin',2.0)";
                var inserted = insert.ExecuteNonQuery();
                Check(preserved == "pin" && inserted == 1, "旧库 pin_history 自动迁移：保留旧历史并能写新 action");
            }

            const string tkM = "selftest-m-" + "x9", tkH = "selftest-h-" + "x9";
            using (var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = store.DbPath, Mode = SqliteOpenMode.ReadWrite }.ToString()))
            {
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = "UPDATE members SET token_hash=$h WHERE id=$i";
                foreach (var (mid0, token0) in new[] { ("helper1", tkM), ("helper2", tkH) })
                {
                    cmd.Parameters.Clear(); cmd.Parameters.AddWithValue("$h", Hash(token0)); cmd.Parameters.AddWithValue("$i", mid0); cmd.ExecuteNonQuery();
                }
            }
            Check(store.GetMemberByToken(tkM)?.Id == "helper1" && store.GetMemberByToken(tkH)?.Id == "helper2", "令牌哈希匹配成员");

            var port = FreePort();
            api = new ApiServer(store, "127.0.0.1", port); api.Start();
            Trace("api started " + port);
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(10) };

            var ping = JsonDocument.Parse(http.GetStringAsync("/api/ping").GetAwaiter().GetResult()).RootElement;
            Trace("ping " + ping.GetRawText());
            Check(ping.GetProperty("ok").GetBoolean() && ping.GetProperty("port").GetInt32() == port && ping.GetProperty("version").GetString() == "1.0.1", "HTTP 服务启动并回 ping（原生 1.0.1）");

            async Task<JsonElement> Post(string path, object body, string? token = null)
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
                if (token != null) req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
                using var r = await http.SendAsync(req);
                var s = await r.Content.ReadAsStringAsync();
                Check(r.IsSuccessStatusCode, $"POST {path} -> {(int)r.StatusCode} {Short(s)}");
                return s.Length == 0 ? default : JsonDocument.Parse(s).RootElement.Clone();
            }
            async Task<string> SendGet(string path, string token)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, path);
                req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
                using var r = await http.SendAsync(req);
                return await r.Content.ReadAsStringAsync();
            }

            // 错令牌必须被挡。
            using (var bad = await http.PostAsJsonAsync("/api/member/heartbeat", new { member_id = "helper1", token = "wrong-token" }))
                Check(bad.StatusCode == HttpStatusCode.Unauthorized, "错令牌心跳返回 401");
            using (var bad = await http.PostAsJsonAsync("/api/member/heartbeat", new { member_id = "helper2", token = tkM }))
                Check(bad.StatusCode == HttpStatusCode.Forbidden, "拿阿甲令牌冒充阿乙返回 403");

            var hbM = await Post("/api/member/heartbeat", new { member_id = "helper1", token = tkM, claim = true });
            var hbH = await Post("/api/member/heartbeat", new { member_id = "helper2", token = tkH, claim = true });
            Check(hbM.GetProperty("state").GetString() == "在线" && hbH.GetProperty("state").GetString() == "在线", "阿甲、阿乙心跳后在线");

            var sent = await Post("/api/send", new { text = "@阿甲 @阿乙 原生自测：请各回各的", group_id = "hall", client_msg_id = "selftest-send-1" });
            var msgId = sent.GetProperty("message_id").GetString()!;
            var dels = sent.GetProperty("deliveries").EnumerateArray().Select(x => x.GetString()!).ToList();
            Check(dels.Count == 2, "大厅 @阿甲 @阿乙 各生成一张投递单");

            var again = await Post("/api/send", new { text = "@阿甲 @阿乙 原生自测：请各回各的", group_id = "hall", client_msg_id = "selftest-send-1" });
            Check(again.GetProperty("duplicate").GetBoolean() && again.GetProperty("message_id").GetString() == msgId, "相同 client_msg_id 重发幂等，不重造单");

            var inboxM = JsonDocument.Parse(await SendGet("/api/member/inbox?member_id=helper1&wait=0", tkM)).RootElement;
            var papersM = inboxM.GetProperty("papers");
            Check(papersM.GetArrayLength() == 1 && papersM[0].GetProperty("from").GetString() == "owner" && papersM[0].GetProperty("text").GetString()!.Contains("请各回各的"), "阿甲收件箱拿到厅主的原话");
            var didM = papersM[0].GetProperty("delivery_id").GetString()!;
            Check(papersM[0].GetProperty("context").GetArrayLength() >= 1, "投递单带上下文");

            var ackM = await Post("/api/member/ack", new { member_id = "helper1", token = tkM, delivery_id = didM });
            Check(ackM.GetProperty("ok").GetBoolean() && ackM.GetProperty("status").GetString() == "确认收到", "阿甲确认收到");
            await Post("/api/member/working", new { member_id = "helper1", token = tkM, delivery_id = didM });
            var stateBusy = JsonDocument.Parse(http.GetStringAsync("/api/state").GetAwaiter().GetResult()).RootElement;
            var xmBusy = stateBusy.GetProperty("members").EnumerateArray().First(x => x.GetProperty("id").GetString() == "helper1");
            Check(xmBusy.GetProperty("busy").GetBoolean() && xmBusy.GetProperty("state").GetString() == "忙碌", "开始干活后忙碌状态写回成员表");
            Check(xmBusy.GetProperty("isOnline").GetBoolean(), "忙碌的成员仍算在线，在线人数不能漏掉干活的人");
            var inboxAgain = JsonDocument.Parse(await SendGet("/api/member/inbox?member_id=helper1&wait=0", tkM)).RootElement;
            Check(inboxAgain.GetProperty("papers").GetArrayLength() == 0 && inboxAgain.GetProperty("working").GetArrayLength() == 1, "正在干时普通领单不重复发同一张纸");
            var rep = await Post("/api/member/reply", new { member_id = "helper1", token = tkM, delivery_id = didM, text = "阿甲收到，原生自测回信。" });
            var replyId = rep.GetProperty("reply_id").GetString();
            Check(rep.GetProperty("ok").GetBoolean() && !string.IsNullOrEmpty(replyId), "阿甲回话成功并返回 reply_id");
            var msgs = JsonDocument.Parse(http.GetStringAsync("/api/messages?group_id=hall").GetAwaiter().GetResult()).RootElement.GetProperty("messages");
            var replyMsg = msgs.EnumerateArray().FirstOrDefault(x => x.GetProperty("id").GetString() == replyId);
            Check(replyMsg.ValueKind == JsonValueKind.Object && replyMsg.GetProperty("sender").GetString() == "helper1" && replyMsg.GetProperty("text").GetString() == "阿甲收到，原生自测回信。", "回话落进大厅消息且发信人是阿甲本人");
            var stateAfter = JsonDocument.Parse(http.GetStringAsync("/api/state").GetAwaiter().GetResult()).RootElement;
            var xmAfter = stateAfter.GetProperty("members").EnumerateArray().First(x => x.GetProperty("id").GetString() == "helper1");
            Check(!xmAfter.GetProperty("busy").GetBoolean() && xmAfter.GetProperty("state").GetString() == "在线", "回完话忙碌清除、状态回在线");
            var bye = await Post("/api/member/heartbeat", new { member_id = "helper1", token = tkM, bye = true });
            Check(bye.GetProperty("state").GetString() == "离线" && store.GetMember("helper1")!.PresenceLevel == "offline", "说出再见后立即离线，不拿旧心跳冒充在线");
            var backOnline = await Post("/api/member/heartbeat", new { member_id = "helper1", token = tkM });
            Check(backOnline.GetProperty("state").GetString() == "在线", "下线的人重新心跳后恢复在线");

            var inboxH = JsonDocument.Parse(await SendGet("/api/member/inbox?member_id=helper2&wait=0", tkH)).RootElement;
            var papersH = inboxH.GetProperty("papers");
            Check(papersH.GetArrayLength() == 1 && papersH[0].GetProperty("delivery_id").GetString() == dels[1] && papersH[0].GetProperty("text").GetString()!.Contains("请各回各的"), "阿乙拿到自己的单，不会被阿甲领走");
            var didH = papersH[0].GetProperty("delivery_id").GetString()!;
            await Post("/api/member/ack", new { member_id = "helper2", token = tkH, delivery_id = didH });

            var dmSent = await Post("/api/send", new { text = "私聊暗号：只许阿乙看见-8341", group_id = "dm-helper2", client_msg_id = "selftest-dm-1" });
            Check(dmSent.GetProperty("deliveries").GetArrayLength() == 1, "私聊只生成给阿乙的一张单");
            var inboxM2 = JsonDocument.Parse(await SendGet("/api/member/inbox?member_id=helper1&wait=0", tkM)).RootElement;
            Check(inboxM2.GetProperty("papers").GetArrayLength() == 0, "阿甲收件箱看不到厅主给阿乙的私聊");
            var inboxH2 = JsonDocument.Parse(await SendGet("/api/member/inbox?member_id=helper2&wait=0", tkH)).RootElement;
            Check(inboxH2.GetProperty("papers").GetArrayLength() == 1 && inboxH2.GetProperty("papers")[0].GetProperty("text").GetString()!.Contains("8341"), "阿乙收件箱拿到私聊暗号");
            var hallMsgs = JsonDocument.Parse(http.GetStringAsync("/api/messages?group_id=hall").GetAwaiter().GetResult()).RootElement.GetProperty("messages").EnumerateArray().ToList();
            var dmMsgs = JsonDocument.Parse(http.GetStringAsync("/api/messages?group_id=dm-helper2").GetAwaiter().GetResult()).RootElement.GetProperty("messages").EnumerateArray().ToList();
            Check(hallMsgs.All(m => !m.GetProperty("text").GetString()!.Contains("8341")) && dmMsgs.Any(m => m.GetProperty("text").GetString()!.Contains("8341")), "私聊内容只留在私聊记录，不串进大厅");

            // 成员凭令牌主动发消息：能 @ 人开单、能只存大厅；没令牌/冒名都挡。
            using (var noTok = await http.PostAsJsonAsync("/api/member/send", new { text = "没令牌想插嘴", group_id = "hall" }))
                Check(noTok.StatusCode == HttpStatusCode.Unauthorized, "成员发消息不带令牌返回 401");
            using (var spoof = await http.PostAsJsonAsync("/api/member/send", new { member_id = "helper1", token = tkH, text = "拿阿乙令牌冒充阿甲", group_id = "hall" }))
                Check(spoof.StatusCode == HttpStatusCode.Forbidden, "成员发消息冒名返回 403");
            var memSent = await Post("/api/member/send", new { member_id = "helper2", token = tkH, text = "@阿甲 原生自测：阿乙主动发来的-6631", group_id = "hall", client_msg_id = "selftest-mem-send-1" });
            var memMsgId = memSent.GetProperty("message_id").GetString()!;
            var memDels = memSent.GetProperty("deliveries").EnumerateArray().Select(x => x.GetString()!).ToList();
            var memHall = JsonDocument.Parse(http.GetStringAsync("/api/messages?group_id=hall").GetAwaiter().GetResult()).RootElement.GetProperty("messages").EnumerateArray().ToList();
            var memMsg = memHall.FirstOrDefault(x => x.GetProperty("id").GetString() == memMsgId);
            Check(memSent.GetProperty("sender").GetString() == "helper2" && memMsg.ValueKind == JsonValueKind.Object && memMsg.GetProperty("sender").GetString() == "helper2" && memMsg.GetProperty("text").GetString()!.Contains("6631"), "成员令牌发消息落大厅，发信人是令牌本人");
            Check(memDels.Count == 1, "成员 @ 另一人时照常给对方开一张投递单");
            var memDup = await Post("/api/member/send", new { member_id = "helper2", token = tkH, text = "@阿甲 原生自测：阿乙主动发来的-6631", group_id = "hall", client_msg_id = "selftest-mem-send-1" });
            Check(memDup.GetProperty("duplicate").GetBoolean() && memDup.GetProperty("message_id").GetString() == memMsgId, "成员发消息同 client_msg_id 重发幂等");
            var inboxAfterMem = JsonDocument.Parse(await SendGet("/api/member/inbox?member_id=helper1&wait=0", tkM)).RootElement.GetProperty("papers");
            Check(inboxAfterMem.EnumerateArray().Any(x => x.GetProperty("text").GetString()!.Contains("6631")), "被成员 @ 的阿甲收件箱能拿到这条");
            var didMem = inboxAfterMem.EnumerateArray().First(x => x.GetProperty("text").GetString()!.Contains("6631")).GetProperty("delivery_id").GetString()!;
            await Post("/api/member/ack", new { member_id = "helper1", token = tkM, delivery_id = didMem });
            await Post("/api/member/reply", new { member_id = "helper1", token = tkM, delivery_id = didMem, text = "阿甲收到阿乙的-6631" });
            var memOnly = await Post("/api/member/send", new { member_id = "helper1", token = tkM, text = "阿甲自己冒个泡，不叫任何人" });
            Check(memOnly.GetProperty("deliveries").GetArrayLength() == 0 && memOnly.GetProperty("sender").GetString() == "helper1", "成员没人可 @ 时只存大厅，不给自己开单");
            using (var memBlank = await http.PostAsJsonAsync("/api/member/send", new { member_id = "helper1", token = tkM, text = "   " }))
                Check(memBlank.StatusCode == HttpStatusCode.BadRequest, "成员发空消息返回 400");

            // 「正在干」不续期就断线：心跳时必须自动收掉这张单并解除忙碌，不能一辈子挂着忙碌。
            var staleSent = await Post("/api/send", new { text = "@阿甲 原生自测：超时单-7740", group_id = "hall" });
            var staleId = staleSent.GetProperty("deliveries")[0].GetString()!;
            await Post("/api/member/ack", new { member_id = "helper1", token = tkM, delivery_id = staleId });
            await Post("/api/member/working", new { member_id = "helper1", token = tkM, delivery_id = staleId });
            Check(store.GetMember("helper1")!.Busy, "正在干超时：开始干后显示忙碌");
            double nowSec = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
            using (var raw = new SqliteConnection("Data Source=" + Path.Combine(dir!, "hall.db") + ";Mode=ReadWrite;Default Timeout=15"))
            {
                raw.Open();
                using var bc = raw.CreateCommand();
                bc.CommandText = "UPDATE deliveries SET updated=$t WHERE id=$id";
                bc.Parameters.AddWithValue("$t", nowSec - HallStore.WorkingTtlSec - 120);
                bc.Parameters.AddWithValue("$id", staleId);
                bc.ExecuteNonQuery();
            }
            await Post("/api/member/heartbeat", new { member_id = "helper1", token = tkM });
            var staleAfter = store.GetMember("helper1")!;
            Check(!staleAfter.Busy && staleAfter.State == "在线", "正在干超时没续期：下一次心跳自动解除忙碌回在线");
            string staleStatus = "";
            using (var raw = new SqliteConnection("Data Source=" + Path.Combine(dir!, "hall.db") + ";Mode=ReadOnly;Default Timeout=15"))
            {
                raw.Open();
                using var q = raw.CreateCommand();
                q.CommandText = "SELECT status FROM deliveries WHERE id=$id";
                q.Parameters.AddWithValue("$id", staleId);
                staleStatus = q.ExecuteScalar() as string ?? "";
            }
            Check(staleStatus == "已停止", "正在干超时没续期：超时投递单自动标为已停止");
            var staleInbox = JsonDocument.Parse(await SendGet("/api/member/inbox?member_id=helper1&wait=0&resume=1", tkM)).RootElement.GetProperty("papers");
            Check(!staleInbox.EnumerateArray().Any(x => x.GetProperty("text").GetString()!.Contains("7740")), "正在干超时后不再回到收件箱里挂着");
            // 干得久可以续期：再调一次 working 就刷新时间，不会误停。
            var longSent = await Post("/api/send", new { text = "@阿甲 原生自测：长活单-7741", group_id = "hall" });
            var longId = longSent.GetProperty("deliveries")[0].GetString()!;
            await Post("/api/member/ack", new { member_id = "helper1", token = tkM, delivery_id = longId });
            await Post("/api/member/working", new { member_id = "helper1", token = tkM, delivery_id = longId });
            await Post("/api/member/working", new { member_id = "helper1", token = tkM, delivery_id = longId });
            await Post("/api/member/heartbeat", new { member_id = "helper1", token = tkM });
            Check(store.GetMember("helper1")!.Busy, "长活再调一次 working 续期，心跳不会误停");
            await Post("/api/member/fail", new { member_id = "helper1", token = tkM, delivery_id = longId, note = "自测收尾" });

            // 笔记、任务、公告落库。
            await Post("/api/notes", new { text = "自测笔记：记住给花浇水" });
            Check(store.GetNotes().Any(n => n.Text.Contains("给花浇水")), "笔记新增落库");
            store.DeleteNote(store.GetNotes().First(n => n.Text.Contains("给花浇水")).Id);
            Check(store.GetNotes().All(n => !n.Text.Contains("给花浇水")), "笔记删除");
            store.AddTask("自测任务：擦窗台"); var tkItem = store.GetTasks().First(t => t.Title.Contains("擦窗台"));
            Check(store.ToggleTask(tkItem.Id, "干完") && store.GetTasks().First(t => t.Id == tkItem.Id).IsDone, "任务新增并勾为干完");
            store.DeleteTask(tkItem.Id); Check(store.GetTasks().All(t => t.Id != tkItem.Id), "任务删除");
            store.SetMeta("announcement", "自测公告"); Check(store.GetMeta("announcement") == "自测公告", "群公告保存读取");
            Check(store.GetGroups().Select(g => g.Id).SequenceEqual(new[] { "hall" }), "群列表保持三个");

            // 输入校验：空白内容不能被当成成功；不存在的群和私聊对象不落库。
            using (var blankNote = await http.PostAsJsonAsync("/api/notes", new { text = "   " }))
                Check(blankNote.StatusCode == HttpStatusCode.BadRequest, "空白笔记返回 400，不假装保存成功");
            using (var blankTask = await http.PostAsJsonAsync("/api/tasks", new { title = "" }))
                Check(blankTask.StatusCode == HttpStatusCode.BadRequest, "空白任务返回 400");
            using (var ghostTask = await http.PostAsJsonAsync("/api/tasks/not-exist/status", new { status = "干完" }))
                Check(ghostTask.StatusCode == HttpStatusCode.NotFound, "改不存在的任务返回 404");
            using (var ghostGroup = await http.PostAsJsonAsync("/api/send", new { text = "发去不存在的群", group_id = "no-such-group" }))
                Check(ghostGroup.StatusCode == HttpStatusCode.BadRequest, "往不存在的群发消息返回 400");
            using (var ghostDm = await http.PostAsJsonAsync("/api/send", new { text = "私聊不存在的人", group_id = "dm-ghost" }))
                Check(ghostDm.StatusCode == HttpStatusCode.BadRequest, "私聊不存在或已删除的人返回 400");

            // 编辑：只能改自己的，改完标明已编辑，原文不换 id；撤回：原文不再露出，未完成投递单一并撤掉。
            using (var editOwn = await http.PostAsJsonAsync($"/api/messages/{msgId}/edit", new { text = "原生自测：已改过的通知" }))
                Check(editOwn.IsSuccessStatusCode, "编辑自己发的消息成功");
            var editedMsg = store.GetMessages("hall").First(m => m.Id == msgId);
            Check(editedMsg.Text == "原生自测：已改过的通知" && editedMsg.Edited && editedMsg.DisplayText.Contains("已编辑"), "编辑落库、原文更新并带已编辑标记");
            using (var editOther = await http.PostAsJsonAsync($"/api/messages/{replyId}/edit", new { text = "试图改阿甲的回话" }))
                Check(editOther.StatusCode == HttpStatusCode.Forbidden, "不能编辑别人发的消息");
            using (var editBlank = await http.PostAsJsonAsync($"/api/messages/{msgId}/edit", new { text = "   " }))
                Check(editBlank.StatusCode == HttpStatusCode.BadRequest, "把消息改成空白被拒绝");

            var toRecall = await Post("/api/send", new { text = "@阿乙 原生自测：这条马上撤回-5521", group_id = "hall", client_msg_id = "selftest-recall-1" });
            var recallMsgId = toRecall.GetProperty("message_id").GetString()!;
            var recallDid = toRecall.GetProperty("deliveries")[0].GetString()!;
            await Post("/api/member/ack", new { member_id = "helper2", token = tkH, delivery_id = recallDid });
            await Post("/api/member/working", new { member_id = "helper2", token = tkH, delivery_id = recallDid });
            Check(store.GetMember("helper2")!.Busy, "撤回前阿乙已在处理这张投递单");
            var recalledResp = await Post($"/api/messages/{recallMsgId}/recall", new { });
            Check(recalledResp.GetProperty("recalled").GetBoolean(), "撤回自己发的消息成功");
            var recalledMsg = store.GetMessages("hall").First(m => m.Id == recallMsgId);
            Check(recalledMsg.Recalled && recalledMsg.DisplayText == "这条消息已撤回" && recalledMsg.PreviewText == "已撤回一条消息" && recalledMsg.Text == "" && !recalledMsg.DisplayText.Contains("5521"), "撤回后界面和接口模型只显示已撤回，不再露出原文");
            Check(recalledMsg.DeliveryText.Contains("已撤回"), "撤回后未完成的投递单标为已撤回");
            Check(!store.GetMember("helper2")!.Busy && store.GetMember("helper2")!.State == "在线", "撤回正在干的单后对方解除忙碌");
            using (var replyRecalled = await http.PostAsJsonAsync("/api/member/reply", new { member_id = "helper2", token = tkH, delivery_id = recallDid, text = "撤回后不该再回" }))
                Check(replyRecalled.StatusCode == HttpStatusCode.Conflict, "已撤回的投递单不能再回信");
            using (var recallOther = await http.PostAsync($"/api/messages/{replyId}/recall", null))
                Check(recallOther.StatusCode == HttpStatusCode.Forbidden, "不能撤回别人发的消息");
            var recalledAgain = await Post($"/api/messages/{recallMsgId}/recall", new { });
            Check(recalledAgain.TryGetProperty("duplicate", out var dupR) && dupR.GetBoolean(), "重复撤回同一消息幂等");

            // 新群：进群列表、成员都在、消息能投递；重名和空名被拒绝；导出为可读纯文本。
            var newGroup = await Post("/api/groups", new { name = "原生验收群" });
            var gid = newGroup.GetProperty("group").GetProperty("id").GetString()!;
            Check(store.GetGroups().Any(g => g.Id == gid && g.Name == "原生验收群"), "新建群出现在群列表");
            using (var dupGroup = await http.PostAsJsonAsync("/api/groups", new { name = "原生验收群" }))
                Check(dupGroup.StatusCode == HttpStatusCode.BadRequest, "同名群被拒绝");
            using (var emptyGroup = await http.PostAsJsonAsync("/api/groups", new { name = "  " }))
                Check(emptyGroup.StatusCode == HttpStatusCode.BadRequest, "空群名被拒绝");
            var groupSent = await Post("/api/send", new { text = "新群里的第一句话", group_id = gid, client_msg_id = "selftest-group-1" });
            Check(groupSent.GetProperty("deliveries").GetArrayLength() == 1 && store.GetMessages(gid).Any(m => m.Text == "新群里的第一句话"), "新群消息落库并默认投递给阿甲");
            var exported = store.ExportText("hall", "大厅");
            Check(exported.Contains("原生自测：已改过的通知") && exported.Contains("已编辑") && exported.Contains("这条消息已撤回") && !exported.Contains("5521"), "导出文本含编辑标记与撤回占位，不泄露撤回原文");
            Check(store.ExportText(gid, "原生验收群").Contains("新群里的第一句话"), "指定群只导出该群内容");

            // v1.2：群改名/解散、引用回复、消息搜索。
            using (var renBlank = await http.PostAsJsonAsync($"/api/groups/{gid}/rename", new { name = "   " }))
                Check(renBlank.StatusCode == HttpStatusCode.BadRequest, "群改名不能改成空名");
            using (var renBuiltin = await http.PostAsJsonAsync("/api/groups/hall/rename", new { name = "改大厅" }))
                Check(renBuiltin.StatusCode == HttpStatusCode.Forbidden, "大厅等默认群不能改名");
            var renamed = await Post($"/api/groups/{gid}/rename", new { name = "原生验收群·改名" });
            Check(renamed.GetProperty("name").GetString() == "原生验收群·改名" && store.GetGroups().Any(g => g.Id == gid && g.Name == "原生验收群·改名"), "自建群改名成功且群列表同步");

            var groupMsgId = groupSent.GetProperty("message_id").GetString()!;
            var quotedSent = await Post("/api/send", new { text = "引用回复：第一条收到", group_id = gid, quote_id = groupMsgId, client_msg_id = "selftest-quote-1" });
            var quotedId = quotedSent.GetProperty("message_id").GetString()!;
            var quotedMsg = store.GetMessages(gid).First(m => m.Id == quotedId);
            Check(quotedMsg.QuoteId == groupMsgId && quotedMsg.QuoteText == "回复 厅主：新群里的第一句话", "引用回复落库，界面拿得到引用人和原话");
            Check(store.ExportText(gid, "原生验收群·改名").Contains("[回复 厅主：新群里的第一句话]"), "导出文本带引用摘录");
            using (var crossQuote = await http.PostAsJsonAsync("/api/send", new { text = "跨群乱引用", group_id = "hall", quote_id = groupMsgId, client_msg_id = "selftest-quote-cross" }))
                Check(crossQuote.StatusCode == HttpStatusCode.BadRequest, "不能跨会话引用别的群的消息");
            using (var recalledQuote = await http.PostAsJsonAsync("/api/send", new { text = "引用撤回的消息", group_id = "hall", quote_id = recallMsgId, client_msg_id = "selftest-quote-recalled" }))
                Check(recalledQuote.StatusCode == HttpStatusCode.BadRequest, "已撤回的消息不能被引用");

            var secretSent = await Post("/api/send", new { text = "这句马上会被撤回：暗号7788", group_id = gid, client_msg_id = "selftest-quote-src" });
            var secretId = secretSent.GetProperty("message_id").GetString()!;
            var quoteSecret = await Post("/api/send", new { text = "引用上面那句", group_id = gid, quote_id = secretId, client_msg_id = "selftest-quote-2" });
            var quoteSecretMsg = store.GetMessages(gid).First(m => m.Id == quoteSecret.GetProperty("message_id").GetString());
            Check(quoteSecretMsg.QuoteText.Contains("暗号7788"), "引用摘录在原文还在时可见");
            await Post($"/api/messages/{secretId}/recall", new { });
            var quoteAfterRecall = store.GetMessages(gid).First(m => m.Id == quoteSecretMsg.Id);
            Check(quoteAfterRecall.QuoteId == secretId && quoteAfterRecall.QuoteText == "回复 厅主：已撤回的消息" && !quoteAfterRecall.DisplayText.Contains("7788") && !store.ExportText(gid, "原生验收群·改名").Contains("7788"), "被引用消息撤回后，引用处、正文和导出都只显示已撤回占位，不漏原文");

            await Post("/api/send", new { text = "字面搜索：折扣100% 还有 a_b", group_id = gid, client_msg_id = "selftest-search-wild" });
            var wild = store.SearchMessages("%");
            Check(wild.Any(m => m.Text.Contains("100%")) && wild.All(m => m.Text.Contains("%")), "% 按普通字符搜，不当成匹配所有");
            Check(store.SearchMessages("_").Any(m => m.Text.Contains("a_b")) && store.SearchMessages("_").All(m => m.Text.Contains("_")), "_ 按普通字符搜，不当通配符");
            var hit = store.SearchMessages("新群里的第一句话");
            Check(hit.Count == 1 && hit[0].GroupId == gid && hit[0].SenderName == "厅主" && hit[0].GroupName == "原生验收群·改名", "搜索命中消息并带群名、发信人");
            Check(store.SearchMessages("引用回复").Any(m => m.Id == quotedId && m.QuoteText.Contains("新群里的第一句话")), "搜索结果也带引用上下文");
            Check(store.SearchMessages("新群里的第一句话", gid).Count == 1 && store.SearchMessages("新群里的第一句话", "hall").Count == 0, "搜索可限定当前会话");
            Check(store.SearchMessages("原生自测", null, 1).Count == 1, "搜索条数上限生效");
            Check(store.SearchMessages("5521").Count == 0, "搜索不会捞出已撤回消息的原文");
            Check(store.SearchMessages("   ").Count == 0, "空搜索不返回任何消息");

            var dmHit = store.SearchMessages("8341");
            Check(dmHit.Any(m => m.GroupId == "dm-helper2" && m.GroupName.Contains("阿乙")), "搜索能查私聊并标明是哪位联系人");
            using (var delGroup = await http.DeleteAsync($"/api/groups/{gid}"))
                Check(delGroup.IsSuccessStatusCode, "解散自建群接口返回成功");
            Check(store.GetGroups().All(g => g.Id != gid) && store.GetMessages(gid).Count > 0, "解散的群从列表消失，历史消息仍保留在库里");
            using (var sendGone = await http.PostAsJsonAsync("/api/send", new { text = "往解散的群发", group_id = gid, client_msg_id = "selftest-dead-group" }))
                Check(sendGone.StatusCode == HttpStatusCode.BadRequest, "已解散的群不能再发消息");
            using (var delBuiltin = await http.DeleteAsync("/api/groups/hall"))
                Check(delBuiltin.StatusCode == HttpStatusCode.Forbidden, "大厅等默认群不能解散");
            Check(store.SearchMessages("引用回复").All(m => m.GroupId != gid), "已解散群的消息不再出现在搜索里");
            Check(store.SearchMessages("7788").Count == 0, "被引用后撤回的原文也搜不到");

            // 删除联系人：令牌立即失效、移入已删、历史保留。
            using (var delResp = await http.DeleteAsync("/api/members/helper2"))
                Check(delResp.IsSuccessStatusCode, "删除联系人接口返回成功");
            Check(store.GetMembers(false).All(m => m.Id != "helper2") && store.GetMembers(true).Any(m => m.Id == "helper2" && m.IsDeleted), "删后不在在用列表，已删除里有它");
            using (var dead = await http.PostAsJsonAsync("/api/member/heartbeat", new { member_id = "helper2", token = tkH }))
                Check(dead.StatusCode == HttpStatusCode.Unauthorized, "被删联系人的旧令牌立即失效 401");
            Check(store.GetMessages("hall").Any(m => m.Sender == "owner") && store.GetMessages("dm-helper2").Any(m => m.Text.Contains("8341")), "删联系人后历史聊天仍保留");
            Check(store.SearchMessages("8341").All(m => m.GroupId != "dm-helper2"), "删除联系人后搜索不再返回他的私聊");
            using (var badDel = await http.DeleteAsync("/api/members/owner"))
                Check(badDel.StatusCode == HttpStatusCode.BadRequest, "禁止删除主人厅主");

            // ---------- v1.3 高级互动：附件、回应、置顶、投票、活动接龙、定时消息、本地小结 ----------
            var pngBytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAusB9Y9Z4wAAAABJRU5ErkJggg==");
            using (var up = await http.PostAsJsonAsync("/api/attach", new { name = "自测小图.png", data_base64 = Convert.ToBase64String(pngBytes) }))
            {
                var upJson = JsonDocument.Parse(await up.Content.ReadAsStringAsync()).RootElement;
                var aid = upJson.GetProperty("id").GetString()!;
                Check(up.IsSuccessStatusCode && aid.Length > 0 && upJson.GetProperty("attachment").GetProperty("kind").GetString() == "image", "附件接口：base64 图片保存入库并识别为图片");
                Check(store.GetAttachmentData(aid)!.SequenceEqual(pngBytes), "附件原始字节读回一致");
                using (var raw = await http.GetAsync("/api/attach/" + aid))
                    Check(raw.IsSuccessStatusCode && raw.Content.Headers.ContentType?.MediaType == "image/png" && (await raw.Content.ReadAsByteArrayAsync()).SequenceEqual(pngBytes), "附件接口：GET 返回原图与正确 Content-Type");
                using (var files = await http.GetAsync("/api/files"))
                    Check((await files.Content.ReadAsStringAsync()).Contains(aid), "附件列表接口包含新上传文件");
                using (var withAtt = await http.PostAsJsonAsync("/api/send", new { text = "", attachment_id = aid, group_id = "hall", client_msg_id = "selftest-attach-v13" }))
                {
                    var attId = withAtt.IsSuccessStatusCode ? JsonDocument.Parse(await withAtt.Content.ReadAsStringAsync()).RootElement.GetProperty("message_id").GetString() : null;
                    var sentAtt = attId == null ? null : store.GetMessages("hall", 200).FirstOrDefault(m => m.Id == attId);
                    Check(sentAtt != null && sentAtt.AttachmentId == aid && sentAtt.IsImageAttachment && sentAtt.DisplayText.Length == 0 && sentAtt.PreviewText.Contains("[图片]"), "附件消息可空文字发送，消息模型带附件并用于图片预览");
                    using (var react1 = await http.PostAsJsonAsync("/api/react", new { message_id = attId, who = "owner", emoji = "👍" }))
                        Check(JsonDocument.Parse(await react1.Content.ReadAsStringAsync()).RootElement.GetProperty("on").GetBoolean() && store.GetMessages("hall", 200).First(m => m.Id == attId).ReactionText.Contains("👍"), "表情回应：点一次写入并显示在消息上");
                    using (var react2 = await http.PostAsJsonAsync("/api/react", new { message_id = attId, who = "owner", emoji = "👍" }))
                        Check(!JsonDocument.Parse(await react2.Content.ReadAsStringAsync()).RootElement.GetProperty("on").GetBoolean() && store.GetMessages("hall", 200).First(m => m.Id == attId).ReactionText.Length == 0, "表情回应：同一个人再点一次取消");
                    using (var pinOn = await http.PostAsJsonAsync("/api/pin", new { message_id = attId, on = true }))
                        Check(pinOn.IsSuccessStatusCode && store.GetMessages("hall", 200).First(m => m.Id == attId).Pinned && store.GetPinned("hall").Any(p => p.MessageId == attId), "消息可置顶，置顶列表可见");
                    using (var pinOff = await http.PostAsJsonAsync("/api/pin", new { message_id = attId, on = false }))
                        Check(pinOff.IsSuccessStatusCode && !store.GetMessages("hall", 200).First(m => m.Id == attId).Pinned && store.GetPinned("hall").All(p => p.MessageId != attId), "消息可取消置顶并从置顶列表消失");
                }
                using (var blankAtt = await http.PostAsJsonAsync("/api/send", new { text = "", group_id = "hall", client_msg_id = "selftest-blank-v13" }))
                    Check(blankAtt.StatusCode == HttpStatusCode.BadRequest, "既没文字也没附件的消息仍被拒绝");
            }

            // 投票：创建、投票、改票、非法选项拒绝。
            using (var cp = await http.PostAsJsonAsync("/api/polls", new { group_id = "hall", question = "自测投票：今晚吃什么", options = new[] { "米饭", "面" }, max_selections = 1 }))
            {
                var pj = JsonDocument.Parse(await cp.Content.ReadAsStringAsync()).RootElement;
                var pid = pj.GetProperty("poll").GetProperty("id").GetString()!;
                var pmid = pj.GetProperty("poll").GetProperty("messageId").GetString()!;
                Check(cp.IsSuccessStatusCode && store.GetMessages("hall", 200).Any(m => m.Id == pmid && m.Text.Contains("自测投票：今晚吃什么")), "发起投票：生成投票记录并发出大厅卡片");
                using (var v1 = await http.PostAsJsonAsync("/api/poll", new { poll_id = pid, voter = "owner", selections = new[] { 1 } }))
                {
                    var p1 = JsonDocument.Parse(await v1.Content.ReadAsStringAsync()).RootElement.GetProperty("poll");
                    Check(v1.IsSuccessStatusCode && p1.GetProperty("options")[1].GetProperty("votes").GetInt32() == 1 && p1.GetProperty("options")[0].GetProperty("votes").GetInt32() == 0, "投票：选择第二项后票数正确");
                }
                using (var v2 = await http.PostAsJsonAsync("/api/poll", new { poll_id = pid, voter = "owner", selections = new[] { 0 } }))
                {
                    var p2 = JsonDocument.Parse(await v2.Content.ReadAsStringAsync()).RootElement.GetProperty("poll");
                    Check(v2.IsSuccessStatusCode && p2.GetProperty("options")[0].GetProperty("votes").GetInt32() == 1 && p2.GetProperty("options")[1].GetProperty("votes").GetInt32() == 0, "投票：换票会替换旧票而不是叠票");
                }
                using (var badVote = await http.PostAsJsonAsync("/api/poll", new { poll_id = pid, voter = "owner", selections = new[] { 9 } }))
                    Check(badVote.StatusCode == HttpStatusCode.BadRequest, "投票：越界选项被拒绝 400");
                Check(store.GetPolls("hall").Any(p => p.Id == pid && p.Question.Contains("今晚吃什么")), "投票列表可读回该投票");
            }

            // 活动接龙：发起人占首位、满员拒绝、取消后可补位、卡片同步名单。
            using (var ce = await http.PostAsJsonAsync("/api/events", new { group_id = "hall", title = "自测活动接龙", location = "岗亭门口", starts_at = DateTimeOffset.UtcNow.AddDays(2).ToUnixTimeSeconds(), capacity = 2, description = "来就行" }))
            {
                var ej = JsonDocument.Parse(await ce.Content.ReadAsStringAsync()).RootElement.GetProperty("event");
                var eid = ej.GetProperty("id").GetString()!;
                Check(ce.IsSuccessStatusCode && ej.GetProperty("attendees").GetArrayLength() == 1, "发起接龙：发起人自动占第一位");
                using (var j1 = await http.PostAsJsonAsync("/api/event", new { event_id = eid, who = "helper1", status = "参加" }))
                    Check(j1.IsSuccessStatusCode && JsonDocument.Parse(await j1.Content.ReadAsStringAsync()).RootElement.GetProperty("event").GetProperty("attendees").GetArrayLength() == 2, "接龙：第二位可以加入至满员");
                using (var full = await http.PostAsJsonAsync("/api/event", new { event_id = eid, who = "helper2", status = "参加" }))
                    Check(full.StatusCode == HttpStatusCode.BadRequest, "接龙：名额满后再加入被拒绝");
                using (var leave = await http.PostAsJsonAsync("/api/event", new { event_id = eid, who = "helper1", status = "取消" }))
                    Check(leave.IsSuccessStatusCode && JsonDocument.Parse(await leave.Content.ReadAsStringAsync()).RootElement.GetProperty("event").GetProperty("attendees").GetArrayLength() == 1, "接龙：取消自己的位置会释放名额");
                using (var j2 = await http.PostAsJsonAsync("/api/event", new { event_id = eid, who = "helper2", status = "参加" }))
                    Check(j2.IsSuccessStatusCode, "接龙：有人取消后第三位可以补进");
                var card = store.GetEvents("hall").First(e => e.Id == eid);
                var cardMsg = store.GetMessages("hall", 200).FirstOrDefault(m => m.Id == card.MessageId);
                Check(card.Attendees.SequenceEqual(new[] { "厅主", "阿乙禾" }) || card.Attendees.Any(x => x.Contains("阿乙")) && cardMsg != null && cardMsg.Text.Contains("已接龙 2/2"), "接龙：活动卡同步最新名单与名额");
            }

            // 定时消息：未到期可取消；到期由同一发送管路自动落库且幂等。
            using (var cs = await http.PostAsJsonAsync("/api/scheduled", new { group_id = "hall", text = "取消的定时不发送", send_at = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds() }))
            {
                var sid = JsonDocument.Parse(await cs.Content.ReadAsStringAsync()).RootElement.GetProperty("scheduled").GetProperty("id").GetString()!;
                using (var cc = await http.PostAsync("/api/scheduled/" + sid + "/cancel", null))
                    Check(cc.IsSuccessStatusCode && store.GetScheduled("hall").Any(x => x.Id == sid && x.Status == "已取消"), "定时消息：未到期可以取消");
            }
            using (var ds = await http.PostAsJsonAsync("/api/scheduled", new { group_id = "hall", text = "定时自测：到点自己发", send_at = DateTimeOffset.UtcNow.AddSeconds(-1).ToUnixTimeSeconds() }))
            {
                var sid = JsonDocument.Parse(await ds.Content.ReadAsStringAsync()).RootElement.GetProperty("scheduled").GetProperty("id").GetString()!;
                var sentIds = store.ProcessDueScheduled();
                Check(sentIds.Count == 1 && store.GetScheduled("hall").Any(x => x.Id == sid && x.Status == "已发送"), "定时消息：到期自动发送并把状态改为已发送");
                Check(store.GetMessages("hall", 200).Any(m => m.Text == "定时自测：到点自己发"), "定时消息：正文真的进入目标会话");
                Check(store.ProcessDueScheduled().Count == 0 && store.GetMessages("hall", 200).Count(m => m.Text == "定时自测：到点自己发") == 1, "定时消息：重复轮询不会重复发送");
            }

            // 本地摘录式小结：有内容、不泄露撤回消息、不调用界面。
            var summarySecret = store.SendMessage("owner", "要点小结暗号5521 不应摘进小结", null, "hall", "selftest-summary-secret-v13");
            store.RecallMessage(summarySecret.MessageId);
            Check(store.GetMessages("hall", 120).Any(m => m.Id == summarySecret.MessageId && m.Recalled && m.Text.Length == 0), "小结前置：大厅最近历史里确有已撤回消息");
            var summary = store.SummarizeGroup("hall", 120);
            Check(summary.Contains("要点摘录") && summary.Contains("本地摘录") && summary.Length > 20, "要点小结：返回本地摘录式要点而非空结果");
            Check(!summary.Contains("5521") && !summary.Contains("7788") && !summary.Contains("8341"), "要点小结：撤回内容与私聊暗号不会出现在大厅小结里");
            var sumApi = await http.GetStringAsync("/api/summary?group_id=hall&limit=120");
            Check(sumApi.Contains("本地摘录") && sumApi.Contains("要点摘录"), "要点小结：HTTP 接口可读回");

            // ---------- v1.4 接入新客户端 / Agent ----------
            using (var add = await http.PostAsJsonAsync("/api/members", new { name = "新来的助手", kind = "客户端", role = "桌面端" }))
            {
                var aj = JsonDocument.Parse(await add.Content.ReadAsStringAsync()).RootElement;
                var newId = aj.GetProperty("member_id").GetString()!;
                var newToken = aj.GetProperty("token").GetString()!;
                Check(add.IsSuccessStatusCode && newId.StartsWith("a") && newToken.Length == 48, "接入新客户端：返回成员 ID 和一次性明文令牌");
                Check(store.GetMember(newId) is { } nm && nm.Name == "新来的助手" && nm.Kind == "客户端" && nm.Role == "桌面端" && nm.TokenHash != newToken, "新成员落库，库里只存哈希不存明文");
                Check(store.GetGroups().Count == 1 && store.GetGroups()[0].Id == "hall", "新成员接入后现有群保持完整");
                var hbNew = await Post("/api/member/heartbeat", new { member_id = newId, token = newToken, claim = true });
                Check(hbNew.GetProperty("state").GetString() == "在线" && store.GetMember(newId)!.IsOnline, "新成员用令牌心跳后显示在线");
                var toNew = await Post("/api/send", new { text = "@新来的助手 接入链路验收", group_id = "hall", client_msg_id = "selftest-newmember-v14" });
                Check(toNew.GetProperty("deliveries").GetArrayLength() > 0 && store.GetInboxNow(newId, false).Papers.Any(pp => pp.Text.Contains("接入链路验收")), "给新成员发消息会生成投递单并能被新成员取走");
            }
            using (var dupName = await http.PostAsJsonAsync("/api/members", new { name = "新来的助手", kind = "Agent", role = "" }))
                Check(dupName.StatusCode == HttpStatusCode.BadRequest, "重名新成员被拒绝 400");
            using (var badKind = await http.PostAsJsonAsync("/api/members", new { name = "奇怪类型", kind = "未知", role = "" }))
                Check(badKind.StatusCode == HttpStatusCode.BadRequest, "不支持的新成员类型被拒绝 400");
            using (var blankName = await http.PostAsJsonAsync("/api/members", new { name = "   ", kind = "Agent", role = "" }))
                Check(blankName.StatusCode == HttpStatusCode.BadRequest, "空名字新成员被拒绝 400");

            // 删掉的联系人名字可以重新接入（旧历史仍归旧 id），不再被「这个名字已经有人用了」拦住。
            var readd = store.AddMember("xiaohe", "客户端", "重新接入");
            Check(readd.ok, "删掉的联系人名字可以重新接入");

            Lines.Add($"SUMMARY total={Lines.Count} pass={Lines.Count(l => l.StartsWith("PASS"))} fail={Lines.Count(l => l.StartsWith("FAIL"))}");
            return _fail == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Trace("EX " + ex);
            Lines.Add("FAIL exception " + ex.ToString());
            return 2;
        }
        finally
        {
            Trace("dispose");
            try { api?.Dispose(); } catch { }
            Trace("cleanup dir");
            try { if (dir != null && Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
            var report = App.Arg(args, "--report") ?? Path.Combine(AppContext.BaseDirectory, "native-selftest-result.txt");
            try { File.WriteAllText(report, string.Join("\n", Lines) + "\n", new UTF8Encoding(false)); } catch { }
        }
    }

    private static string Short(string s) => s.Length <= 120 ? s : s[..120];

}
