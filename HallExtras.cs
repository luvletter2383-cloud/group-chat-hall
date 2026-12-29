using System.IO;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace HallNative;

// 原生大厅的高级互动：附件/语音、回应/置顶、投票、活动接龙、定时消息和本地要点小结。
// 沿用旧版大厅已经存在的表结构，旧库原地升级；新库由 EnsureExtraSchema 建同样的表。
public sealed partial class HallStore
{
    public const int AttachmentMaxBytes = 25 * 1024 * 1024;

    private static readonly string[] ReactionPalette = { "👍", "😂", "❤️", "😮", "😢", "🎉" };
    public static IReadOnlyList<string> ReactionEmojis => ReactionPalette;
    public static readonly string[] EmojiLibrary =
        "😀 😁 😂 🤣 😊 😇 🙂 😉 😍 🥰 😘 😜 🤪 🤝 😏 😒 😔 😢 😭 😤 😡 🥺 😱 😨 😰 😳 🤯 🥳 😎 🤓 😴 🤔 🤗 👍 👎 👏 🙏 💪 🎉 🌹 ❤️ 💔 🔥 ✨ 🌙 ⭐ 🍚 🐟".Split(' ');

    private static byte[] B(SqliteDataReader r, string name)
    {
        var i = r.GetOrdinal(name);
        if (r.IsDBNull(i)) return Array.Empty<byte>();
        if (r.GetFieldType(i) == typeof(byte[])) return (byte[])r.GetValue(i);
        var s = r.GetString(i);
        try { return Convert.FromBase64String(s); } catch { return Encoding.UTF8.GetBytes(s); }
    }

    private void EnsureExtraSchema(SqliteConnection c)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
CREATE TABLE IF NOT EXISTS attachments(id TEXT PRIMARY KEY,name TEXT NOT NULL,data BLOB NOT NULL,ts REAL NOT NULL,sha256 TEXT NOT NULL,owner TEXT NOT NULL DEFAULT 'owner',deleted_at REAL,deleted_by TEXT DEFAULT '');
CREATE TABLE IF NOT EXISTS polls(id TEXT PRIMARY KEY,group_id TEXT NOT NULL,message_id TEXT DEFAULT '',creator TEXT NOT NULL,question TEXT NOT NULL,options_json TEXT NOT NULL,max_selections INTEGER NOT NULL DEFAULT 1,anonymous INTEGER DEFAULT 0,undisclosed INTEGER DEFAULT 0,allow_add_option INTEGER DEFAULT 0,closes_at REAL,closed_at REAL,closed_by TEXT DEFAULT '',client_id TEXT DEFAULT '',payload_hash TEXT DEFAULT '',created REAL NOT NULL,updated REAL NOT NULL);
CREATE TABLE IF NOT EXISTS poll_votes(poll_id TEXT NOT NULL,voter TEXT NOT NULL,selections_json TEXT NOT NULL,client_id TEXT DEFAULT '',payload_hash TEXT DEFAULT '',version INTEGER DEFAULT 1,created REAL NOT NULL,updated REAL NOT NULL,PRIMARY KEY(poll_id,voter));
CREATE TABLE IF NOT EXISTS poll_history(id TEXT PRIMARY KEY,poll_id TEXT,actor TEXT,kind TEXT,detail TEXT,ts REAL);
CREATE TABLE IF NOT EXISTS reactions(message_id TEXT NOT NULL,who TEXT NOT NULL,emoji TEXT NOT NULL,ts REAL NOT NULL,PRIMARY KEY(message_id,who,emoji));
CREATE TABLE IF NOT EXISTS pins(message_id TEXT PRIMARY KEY,ts REAL NOT NULL,group_id TEXT NOT NULL,pinned_by TEXT DEFAULT 'owner',expires_at REAL,sort_order REAL);
CREATE TABLE IF NOT EXISTS pin_history(message_id TEXT,group_id TEXT,actor TEXT,action TEXT,ts REAL);
CREATE TABLE IF NOT EXISTS chat_events(id TEXT PRIMARY KEY,group_id TEXT NOT NULL,message_id TEXT DEFAULT '',creator TEXT NOT NULL,title TEXT NOT NULL,description TEXT DEFAULT '',location TEXT DEFAULT '',starts_at REAL NOT NULL,ends_at REAL DEFAULT 0,capacity INTEGER DEFAULT 0,rsvp_deadline REAL DEFAULT 0,cancelled_at REAL,cancelled_by TEXT DEFAULT '',client_id TEXT DEFAULT '',payload_hash TEXT DEFAULT '',created REAL NOT NULL,updated REAL NOT NULL);
CREATE TABLE IF NOT EXISTS event_rsvps(event_id TEXT NOT NULL,attendee TEXT NOT NULL,status TEXT NOT NULL,note TEXT DEFAULT '',client_id TEXT DEFAULT '',payload_hash TEXT DEFAULT '',version INTEGER DEFAULT 1,created REAL NOT NULL,updated REAL NOT NULL,PRIMARY KEY(event_id,attendee));
CREATE TABLE IF NOT EXISTS event_history(id TEXT PRIMARY KEY,event_id TEXT,actor TEXT,kind TEXT,detail TEXT,ts REAL);
CREATE TABLE IF NOT EXISTS scheduled_messages(id TEXT PRIMARY KEY,owner TEXT NOT NULL,group_id TEXT NOT NULL,text TEXT NOT NULL,mentions TEXT DEFAULT '[]',quote_id TEXT DEFAULT '',send_at REAL NOT NULL,status TEXT NOT NULL DEFAULT '待发送',client_id TEXT DEFAULT '',payload_hash TEXT DEFAULT '',sent_message_id TEXT DEFAULT '',error TEXT DEFAULT '',late INTEGER DEFAULT 0,created REAL NOT NULL,updated REAL NOT NULL,attempts INTEGER DEFAULT 0,next_retry_at REAL DEFAULT 0,last_attempt_at REAL DEFAULT 0,failure_kind TEXT DEFAULT '',dead_letter_at REAL DEFAULT 0);
CREATE TABLE IF NOT EXISTS schedule_history(id TEXT PRIMARY KEY,member_id TEXT,kind TEXT,text TEXT,until REAL,action TEXT,ts REAL);
""";
        cmd.ExecuteNonQuery();
        EnsurePinHistorySchema(c);
    }

    // 生产旧库里 pin_history 是 Python 定版的形状：id/kind，没有 action。
    // CREATE TABLE IF NOT EXISTS 不会改已存在的表，新写入直接报
    // “table pin_history has no column named action”。保留旧历史，重建为新形状。
    private static void EnsurePinHistorySchema(SqliteConnection c)
    {
        bool exists = false, hasAction = false;
        using (var info = c.CreateCommand())
        {
            info.CommandText = "PRAGMA table_info(pin_history)";
            using var r = info.ExecuteReader();
            while (r.Read())
            {
                exists = true;
                if (string.Equals(r.GetString(1), "action", StringComparison.OrdinalIgnoreCase)) hasAction = true;
            }
        }
        if (!exists || hasAction) return;
        using var tx = c.BeginTransaction();
        using var migrate = c.CreateCommand();
        migrate.Transaction = tx;
        migrate.CommandText = """
ALTER TABLE pin_history RENAME TO pin_history_legacy_v130;
CREATE TABLE pin_history(message_id TEXT,group_id TEXT,actor TEXT,action TEXT,ts REAL);
INSERT INTO pin_history(message_id,group_id,actor,action,ts)
SELECT message_id,group_id,actor,COALESCE(kind,''),ts FROM pin_history_legacy_v130;
DROP TABLE pin_history_legacy_v130;
""";
        migrate.ExecuteNonQuery();
        tx.Commit();
    }

    // ---------- 图片、文件和语音 ----------
    public AttachmentInfo SaveAttachment(string owner, string name, byte[] data)
    {
        owner = string.IsNullOrWhiteSpace(owner) ? "owner" : owner.Trim();
        name = Path.GetFileName((name ?? "").Replace('\\', '/')).Trim();
        if (name.Length == 0) name = "附件";
        if (name.Length > 180) name = name[..120] + Path.GetExtension(name);
        if (data == null || data.Length == 0) throw new ArgumentException("附件是空的");
        if (data.Length > AttachmentMaxBytes) throw new ArgumentException("附件太大，单个最多 25MB");
        lock (_gate)
        {
            using var c = Open();
            var id = NewId(); var now = Now();
            var sha = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO attachments(id,name,data,ts,sha256,owner,deleted_at,deleted_by) VALUES($i,$n,$d,$t,$h,$o,NULL,'')";
            cmd.Parameters.AddWithValue("$i", id); cmd.Parameters.AddWithValue("$n", name); cmd.Parameters.Add("$d", SqliteType.Blob).Value = data;
            cmd.Parameters.AddWithValue("$t", now); cmd.Parameters.AddWithValue("$h", sha); cmd.Parameters.AddWithValue("$o", owner);
            cmd.ExecuteNonQuery();
            return new AttachmentInfo { Id = id, Name = name, Owner = owner, Size = data.Length, Ts = now };
        }
    }

    public AttachmentInfo? GetAttachmentInfo(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        lock (_gate)
        {
            using var c = Open(); using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT id,name,owner,LENGTH(data) size,ts FROM attachments WHERE id=$i AND deleted_at IS NULL";
            cmd.Parameters.AddWithValue("$i", id);
            using var r = cmd.ExecuteReader();
            return r.Read() ? new AttachmentInfo { Id = S(r, "id"), Name = S(r, "name"), Owner = S(r, "owner"), Size = L(r, "size"), Ts = D(r, "ts") } : null;
        }
    }

    public byte[]? GetAttachmentData(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        lock (_gate)
        {
            using var c = Open(); using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT data FROM attachments WHERE id=$i AND deleted_at IS NULL";
            cmd.Parameters.AddWithValue("$i", id);
            using var r = cmd.ExecuteReader();
            return r.Read() ? B(r, "data") : null;
        }
    }

    public List<AttachmentInfo> GetAttachments(int limit = 100)
    {
        limit = Math.Clamp(limit, 1, 500);
        lock (_gate)
        {
            using var c = Open(); using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT id,name,owner,LENGTH(data) size,ts FROM attachments WHERE deleted_at IS NULL ORDER BY ts DESC LIMIT $l";
            cmd.Parameters.AddWithValue("$l", limit);
            using var r = cmd.ExecuteReader(); var list = new List<AttachmentInfo>();
            while (r.Read()) list.Add(new AttachmentInfo { Id = S(r, "id"), Name = S(r, "name"), Owner = S(r, "owner"), Size = L(r, "size"), Ts = D(r, "ts") });
            return list;
        }
    }

    private void FillExtras(SqliteConnection c, Dictionary<string, string> names, List<MessageItem> tmp)
    {
        var byId = tmp.ToDictionary(x => x.Id);
        using (var a = c.CreateCommand())
        {
            a.CommandText = "SELECT id,name FROM attachments WHERE deleted_at IS NULL";
            using var ar = a.ExecuteReader();
            var attNames = new Dictionary<string, string>();
            while (ar.Read()) attNames[S(ar, "id")] = S(ar, "name");
            foreach (var m in tmp)
            {
                if (m.AttachmentId.Length > 0 && m.AttachmentName.Length == 0 && attNames.TryGetValue(m.AttachmentId, out var n)) m.AttachmentName = n;
                if (m.Recalled || m.Deleted) { m.AttachmentName = ""; }
            }
        }
        using (var rc = c.CreateCommand())
        {
            rc.CommandText = "SELECT message_id,who,emoji FROM reactions ORDER BY ts,rowid";
            using var rr = rc.ExecuteReader();
            var groups = new Dictionary<string, Dictionary<string, int>>();
            while (rr.Read())
            {
                var mid = S(rr, "message_id"); var who = S(rr, "who"); var emoji = S(rr, "emoji");
                if (!byId.TryGetValue(mid, out var msg) || msg.Recalled || msg.Deleted) continue;
                if (!groups.TryGetValue(mid, out var gm)) groups[mid] = gm = new Dictionary<string, int>();
                gm[emoji] = gm.GetValueOrDefault(emoji) + 1;
            }
            foreach (var kv in groups) if (byId.TryGetValue(kv.Key, out var msg))
                msg.ReactionText = string.Join("  ", kv.Value.Select(x => x.Key + " " + x.Value));
        }
        using (var pc = c.CreateCommand())
        {
            pc.CommandText = "SELECT message_id FROM pins WHERE expires_at IS NULL OR expires_at=0 OR expires_at>$n";
            pc.Parameters.AddWithValue("$n", Now());
            using var pr = pc.ExecuteReader();
            while (pr.Read()) if (byId.TryGetValue(S(pr, "message_id"), out var msg) && !msg.Recalled && !msg.Deleted) msg.Pinned = true;
        }
    }

    // ---------- 表情回应和置顶 ----------
    public bool ToggleReaction(string messageId, string who, string emoji)
    {
        if (string.IsNullOrWhiteSpace(emoji)) throw new ArgumentException("表情不能是空的");
        who = string.IsNullOrWhiteSpace(who) ? "owner" : who.Trim();
        lock (_gate)
        {
            using var c = Open(); using var tx = c.BeginTransaction();
            using (var q = c.CreateCommand())
            {
                q.Transaction = tx; q.CommandText = "SELECT COALESCE(recalled,0) r,COALESCE(deleted,0) d FROM messages WHERE id=$m"; q.Parameters.AddWithValue("$m", messageId);
                using var rr = q.ExecuteReader(); if (!rr.Read() || L(rr, "r") != 0 || L(rr, "d") != 0) return false;
            }
            bool on;
            using (var d = c.CreateCommand())
            {
                d.Transaction = tx; d.CommandText = "DELETE FROM reactions WHERE message_id=$m AND who=$w AND emoji=$e"; d.Parameters.AddWithValue("$m", messageId); d.Parameters.AddWithValue("$w", who); d.Parameters.AddWithValue("$e", emoji);
                on = d.ExecuteNonQuery() == 0;
            }
            if (on)
            {
                using var i = c.CreateCommand();
                i.Transaction = tx; i.CommandText = "INSERT INTO reactions(message_id,who,emoji,ts) VALUES($m,$w,$e,$t)";
                i.Parameters.AddWithValue("$m", messageId); i.Parameters.AddWithValue("$w", who); i.Parameters.AddWithValue("$e", emoji); i.Parameters.AddWithValue("$t", Now()); i.ExecuteNonQuery();
            }
            tx.Commit(); return on;
        }
    }

    public bool SetPinned(string messageId, bool pinned, string who = "owner")
    {
        lock (_gate)
        {
            using var c = Open(); using var tx = c.BeginTransaction();
            string group;
            using (var q = c.CreateCommand())
            {
                q.Transaction = tx; q.CommandText = "SELECT COALESCE(NULLIF(group_id,''),'hall') g,COALESCE(recalled,0) r,COALESCE(deleted,0) d FROM messages WHERE id=$m";
                q.Parameters.AddWithValue("$m", messageId);
                using var rr = q.ExecuteReader(); if (!rr.Read() || L(rr, "r") != 0 || L(rr, "d") != 0) return false; group = S(rr, "g");
            }
            using (var d = c.CreateCommand()) { d.Transaction = tx; d.CommandText = "DELETE FROM pins WHERE message_id=$m"; d.Parameters.AddWithValue("$m", messageId); d.ExecuteNonQuery(); }
            if (pinned)
            {
                using var i = c.CreateCommand();
                i.Transaction = tx; i.CommandText = "INSERT INTO pins(message_id,ts,group_id,pinned_by,expires_at,sort_order) VALUES($m,$t,$g,$w,NULL,$s)";
                i.Parameters.AddWithValue("$m", messageId); i.Parameters.AddWithValue("$t", Now()); i.Parameters.AddWithValue("$g", group); i.Parameters.AddWithValue("$w", who); i.Parameters.AddWithValue("$s", Now()); i.ExecuteNonQuery();
                using var h = c.CreateCommand(); h.Transaction = tx; h.CommandText = "INSERT OR IGNORE INTO pin_history(message_id,group_id,actor,action,ts) VALUES($m,$g,$w,'pin',$t)";
                h.Parameters.AddWithValue("$m", messageId); h.Parameters.AddWithValue("$g", group); h.Parameters.AddWithValue("$w", who); h.Parameters.AddWithValue("$t", Now()); h.ExecuteNonQuery();
            }
            tx.Commit(); return true;
        }
    }

    public bool IsPinned(string messageId)
    {
        lock (_gate)
        {
            using var c = Open(); using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM pins WHERE message_id=$m"; cmd.Parameters.AddWithValue("$m", messageId);
            return Convert.ToInt32(cmd.ExecuteScalar()) > 0;
        }
    }

    public List<PinnedInfo> GetPinned(string groupId, int limit = 50)
    {
        lock (_gate)
        {
            using var c = Open();
            var names = new Dictionary<string, string> { ["owner"] = "厅主" };
            using (var nc = c.CreateCommand())
            {
                nc.CommandText = "SELECT id,name FROM members UNION ALL SELECT id,name FROM deleted_members";
                using var nr = nc.ExecuteReader(); while (nr.Read()) names[S(nr, "id")] = S(nr, "name");
            }
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT m.id,m.group_id,m.sender,m.text,m.ts,m.recalled,m.deleted FROM pins p JOIN messages m ON m.id=p.message_id WHERE m.group_id=$g ORDER BY p.ts DESC LIMIT $l";
            cmd.Parameters.AddWithValue("$g", groupId); cmd.Parameters.AddWithValue("$l", Math.Clamp(limit, 1, 200));
            using var r = cmd.ExecuteReader(); var list = new List<PinnedInfo>();
            while (r.Read())
            {
                if (L(r, "recalled") != 0 || L(r, "deleted") != 0) continue;
                var sender = S(r, "sender");
                list.Add(new PinnedInfo { MessageId = S(r, "id"), GroupId = S(r, "group_id"), SenderName = names.GetValueOrDefault(sender, sender), Text = S(r, "text"), Ts = D(r, "ts") });
            }
            return list;
        }
    }

    // ---------- 投票 ----------
    private static string ClipLine(string s, int n)
    {
        s = string.Join(" ", (s ?? "").Replace("\r", " ").Split('\n', StringSplitOptions.RemoveEmptyEntries)).Trim();
        return s.Length <= n ? s : s[..n] + "…";
    }

    public PollInfo CreatePoll(string groupId, string creator, string question, List<string> options, int maxSelections = 1)
    {
        groupId = string.IsNullOrWhiteSpace(groupId) ? "hall" : groupId.Trim();
        creator = string.IsNullOrWhiteSpace(creator) ? "owner" : creator.Trim();
        question = (question ?? "").Trim();
        options = (options ?? new()).Select(x => (x ?? "").Trim()).Where(x => x.Length > 0).ToList();
        if (question.Length == 0) throw new ArgumentException("投票问题不能是空的");
        if (question.Length > 200) throw new ArgumentException("投票问题最多 200 个字");
        if (options.Count < 2 || options.Count > 10) throw new ArgumentException("选项要 2 到 10 个，一行写一个");
        if (options.Any(x => x.Length > 100)) throw new ArgumentException("每个选项最多 100 个字");
        maxSelections = Math.Clamp(maxSelections, 1, options.Count);
        var id = NewId(); var now = Now();
        var text = $"📊 投票：{question}\n" + string.Join("\n", options.Select((x, i) => $"{i + 1}. {x}")) + $"\n（{(maxSelections > 1 ? "最多选 " + maxSelections + " 项" : "单选")} · 打开大厅「更多」→ 投票参与）";
        var sent = SendMessage(creator, text, null, groupId, "poll-" + id, null, null);
        lock (_gate)
        {
            using var c = Open(); using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO polls(id,group_id,message_id,creator,question,options_json,max_selections,anonymous,undisclosed,allow_add_option,closes_at,closed_at,closed_by,client_id,payload_hash,created,updated) VALUES($i,$g,$m,$c,$q,$o,$x,0,0,0,0,0,'',$cl,$h,$t,$t)";
            cmd.Parameters.AddWithValue("$i", id); cmd.Parameters.AddWithValue("$g", groupId); cmd.Parameters.AddWithValue("$m", sent.MessageId); cmd.Parameters.AddWithValue("$c", creator); cmd.Parameters.AddWithValue("$q", question);
            cmd.Parameters.AddWithValue("$o", JsonSerializer.Serialize(options)); cmd.Parameters.AddWithValue("$x", maxSelections); cmd.Parameters.AddWithValue("$cl", id);
            cmd.Parameters.AddWithValue("$h", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(question + "\n" + string.Join("\n", options)))).ToLowerInvariant()); cmd.Parameters.AddWithValue("$t", now);
            cmd.ExecuteNonQuery();
        }
        return GetPolls(groupId).First(p => p.Id == id);
    }

    private static List<int> ReadIndexArray(string json, int optionCount, List<string>? optionTexts = null)
    {
        var result = new List<int>();
        try
        {
            using var d = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json);
            if (d.RootElement.ValueKind != JsonValueKind.Array) return result;
            foreach (var x in d.RootElement.EnumerateArray())
            {
                int idx = -1;
                if (x.ValueKind == JsonValueKind.Number && x.TryGetInt32(out var n)) idx = n;
                else if (x.ValueKind == JsonValueKind.String)
                {
                    var s = x.GetString() ?? "";
                    if (int.TryParse(s, out var sN)) idx = sN;
                    else if (optionTexts != null) idx = optionTexts.IndexOf(s);
                }
                if (idx >= 0 && idx < optionCount && !result.Contains(idx)) result.Add(idx);
            }
        }
        catch { }
        return result;
    }

    public PollInfo VotePoll(string pollId, string voter, IEnumerable<int> selections)
    {
        voter = string.IsNullOrWhiteSpace(voter) ? "owner" : voter.Trim();
        lock (_gate)
        {
            using var c = Open(); using var tx = c.BeginTransaction();
            string optionsJson, question; int max;
            using (var q = c.CreateCommand())
            {
                q.Transaction = tx; q.CommandText = "SELECT question,options_json,max_selections FROM polls WHERE id=$p"; q.Parameters.AddWithValue("$p", pollId);
                using var r = q.ExecuteReader(); if (!r.Read()) throw new ArgumentException("没有这个投票"); question = S(r, "question"); optionsJson = S(r, "options_json"); max = Math.Max(1, (int)L(r, "max_selections"));
            }
            var options = new List<string>();
            try { using var d = JsonDocument.Parse(optionsJson); foreach (var x in d.RootElement.EnumerateArray()) options.Add(x.ValueKind == JsonValueKind.String ? x.GetString() ?? "" : x.GetProperty("text").GetString() ?? ""); } catch { }
            var picked = selections.Distinct().Where(x => x >= 0 && x < options.Count).ToList();
            if (picked.Count == 0) throw new ArgumentException("至少选一个选项");
            if (picked.Count > max) throw new ArgumentException($"这个投票最多选 {max} 项");
            var now = Now(); var json = JsonSerializer.Serialize(picked);
            using (var ex = c.CreateCommand())
            {
                ex.Transaction = tx; ex.CommandText = "SELECT version FROM poll_votes WHERE poll_id=$p AND voter=$v"; ex.Parameters.AddWithValue("$p", pollId); ex.Parameters.AddWithValue("$v", voter);
                var ver = ex.ExecuteScalar(); long vno = ver == null || ver == DBNull.Value ? 0 : Convert.ToInt64(ver);
                using var up = c.CreateCommand();
                up.Transaction = tx;
                if (ver == null || ver == DBNull.Value)
                {
                    up.CommandText = "INSERT INTO poll_votes(poll_id,voter,selections_json,client_id,payload_hash,version,created,updated) VALUES($p,$v,$s,'',$h,1,$t,$t)";
                    up.Parameters.AddWithValue("$h", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(pollId + voter + json))).ToLowerInvariant());
                    up.Parameters.AddWithValue("$t", now);
                }
                else
                {
                    up.CommandText = "UPDATE poll_votes SET selections_json=$s,version=$ver,updated=$t WHERE poll_id=$p AND voter=$v";
                    up.Parameters.AddWithValue("$ver", vno + 1); up.Parameters.AddWithValue("$t", now);
                }
                up.Parameters.AddWithValue("$p", pollId); up.Parameters.AddWithValue("$v", voter); up.Parameters.AddWithValue("$s", json); up.ExecuteNonQuery();
            }
            using (var u = c.CreateCommand()) { u.Transaction = tx; u.CommandText = "UPDATE polls SET updated=$t WHERE id=$p"; u.Parameters.AddWithValue("$t", now); u.Parameters.AddWithValue("$p", pollId); u.ExecuteNonQuery(); }
            tx.Commit();
        }
        return GetPolls(null, pollId).First(p => p.Id == pollId);
    }

    public List<PollInfo> GetPolls(string? groupId = null, string? pollId = null)
    {
        lock (_gate)
        {
            using var c = Open();
            var names = new Dictionary<string, string> { ["owner"] = "厅主" };
            using (var nc = c.CreateCommand())
            {
                nc.CommandText = "SELECT id,name FROM members UNION ALL SELECT id,name FROM deleted_members";
                using var nr = nc.ExecuteReader(); while (nr.Read()) names[S(nr, "id")] = S(nr, "name");
            }
            var rows = new List<(string id, string gid, string mid, string creator, string q, string opt, int max, double created)>();
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "SELECT id,group_id,message_id,creator,question,options_json,max_selections,created FROM polls WHERE ($g IS NULL OR group_id=$g) AND ($i IS NULL OR id=$i) ORDER BY created DESC";
                cmd.Parameters.AddWithValue("$g", (object?)groupId ?? DBNull.Value); cmd.Parameters.AddWithValue("$i", (object?)pollId ?? DBNull.Value);
                using var r = cmd.ExecuteReader(); while (r.Read()) rows.Add((S(r, "id"), S(r, "group_id"), S(r, "message_id"), S(r, "creator"), S(r, "question"), S(r, "options_json"), (int)L(r, "max_selections"), D(r, "created")));
            }
            var result = new List<PollInfo>();
            foreach (var row in rows)
            {
                var opts = new List<string>();
                try
                {
                    using var d = JsonDocument.Parse(row.opt);
                    foreach (var x in d.RootElement.EnumerateArray())
                        opts.Add(x.ValueKind == JsonValueKind.String ? x.GetString() ?? "" : x.TryGetProperty("text", out var t) ? t.GetString() ?? "" : x.ToString());
                }
                catch { }
                var p = new PollInfo { Id = row.id, GroupId = row.gid, MessageId = row.mid, Creator = row.creator, Question = row.q, MaxSelections = row.max, Created = row.created };
                for (var i = 0; i < opts.Count; i++) p.Options.Add(new PollOptionInfo { Index = i, Text = opts[i] });
                using (var vc = c.CreateCommand())
                {
                    vc.CommandText = "SELECT voter,selections_json FROM poll_votes WHERE poll_id=$p ORDER BY created,rowid"; vc.Parameters.AddWithValue("$p", row.id);
                    using var vr = vc.ExecuteReader();
                    while (vr.Read())
                    {
                        var voter = S(vr, "voter"); var picks = ReadIndexArray(S(vr, "selections_json"), opts.Count, opts);
                        foreach (var ix in picks)
                        {
                            p.Options[ix].Votes++;
                            var nm = names.GetValueOrDefault(voter, voter);
                            if (!p.Options[ix].Voters.Contains(nm)) p.Options[ix].Voters.Add(nm);
                        }
                        if (voter == "owner") p.MySelections = string.Join(",", picks.Select(x => x + 1));
                    }
                }
                result.Add(p);
            }
            return result;
        }
    }

    // ---------- 活动接龙 ----------
    private EventInfo? ReadEvent(SqliteConnection c, string eventId, Dictionary<string, string> names)
    {
        string gid, mid, creator, title, desc, loc; double starts, ends, created; int cap;
        using (var q = c.CreateCommand())
        {
            q.CommandText = "SELECT * FROM chat_events WHERE id=$e AND cancelled_at IS NULL"; q.Parameters.AddWithValue("$e", eventId);
            using var r = q.ExecuteReader(); if (!r.Read()) return null;
            gid = S(r, "group_id"); mid = S(r, "message_id"); creator = S(r, "creator"); title = S(r, "title"); desc = S(r, "description"); loc = S(r, "location"); starts = D(r, "starts_at"); ends = D(r, "ends_at"); cap = (int)L(r, "capacity"); created = D(r, "created");
        }
        var ev = new EventInfo { Id = eventId, GroupId = gid, MessageId = mid, Title = title, Description = desc, Location = loc, StartsAt = starts, EndsAt = ends, Capacity = cap };
        using (var rr = c.CreateCommand())
        {
            rr.CommandText = "SELECT attendee,status FROM event_rsvps WHERE event_id=$e ORDER BY updated,rowid"; rr.Parameters.AddWithValue("$e", eventId);
            using var r2 = rr.ExecuteReader();
            while (r2.Read())
            {
                var attendee = S(r2, "attendee"); var st = S(r2, "status");
                if (st == "参加") ev.Attendees.Add(names.GetValueOrDefault(attendee, attendee));
                if (attendee == "owner" && st == "参加") ev.Joined = true;
            }
        }
        return ev;
    }

    private string EventCardText(EventInfo ev)
    {
        var when = DateTimeOffset.FromUnixTimeSeconds((long)ev.StartsAt).ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        var cap = ev.Capacity > 0 ? $"{ev.Attendees.Count}/{ev.Capacity}" : ev.Attendees.Count.ToString();
        var roster = ev.Attendees.Count == 0 ? "还没人报名" : string.Join(" → ", ev.Attendees.Select((x, i) => $"{i + 1}.{x}"));
        var loc = string.IsNullOrWhiteSpace(ev.Location) ? "地点待定" : ev.Location;
        return $"📅 活动接龙：{ev.Title}\n时间：{when}  ·  地点：{loc}\n已接龙 {cap}：{roster}\n参加或取消：打开大厅「更多」→ 活动接龙";
    }

    private void UpdateEventCard(string eventId)
    {
        lock (_gate)
        {
            using var c = Open();
            var names = new Dictionary<string, string> { ["owner"] = "厅主" };
            using (var nc = c.CreateCommand()) { nc.CommandText = "SELECT id,name FROM members UNION ALL SELECT id,name FROM deleted_members"; using var nr = nc.ExecuteReader(); while (nr.Read()) names[S(nr, "id")] = S(nr, "name"); }
            var ev = ReadEvent(c, eventId, names); if (ev == null || ev.MessageId.Length == 0) return;
            using var u = c.CreateCommand();
            u.CommandText = "UPDATE messages SET text=$t WHERE id=$m AND COALESCE(recalled,0)=0 AND COALESCE(deleted,0)=0";
            u.Parameters.AddWithValue("$t", EventCardText(ev)); u.Parameters.AddWithValue("$m", ev.MessageId); u.ExecuteNonQuery();
        }
    }

    public EventInfo CreateEvent(string groupId, string creator, string title, string location, double startsAt, int capacity = 0, string description = "")
    {
        groupId = string.IsNullOrWhiteSpace(groupId) ? "hall" : groupId.Trim(); creator = string.IsNullOrWhiteSpace(creator) ? "owner" : creator.Trim();
        title = (title ?? "").Trim(); location = (location ?? "").Trim(); description = (description ?? "").Trim();
        if (title.Length == 0) throw new ArgumentException("活动名字不能是空的"); if (title.Length > 80) throw new ArgumentException("活动名字最多 80 个字");
        if (startsAt <= 0) throw new ArgumentException("活动时间不对"); if (capacity < 0 || capacity > 10000) throw new ArgumentException("人数上限不对");
        var id = NewId(); var now = Now();
        using (var c = Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO chat_events(id,group_id,message_id,creator,title,description,location,starts_at,ends_at,capacity,rsvp_deadline,cancelled_at,cancelled_by,client_id,payload_hash,created,updated) VALUES($i,$g,'',$c,$t,$d,$l,$s,0,$cap,0,NULL,'',$cl,$h,$n,$n)";
            cmd.Parameters.AddWithValue("$i", id); cmd.Parameters.AddWithValue("$g", groupId); cmd.Parameters.AddWithValue("$c", creator); cmd.Parameters.AddWithValue("$t", title); cmd.Parameters.AddWithValue("$d", description); cmd.Parameters.AddWithValue("$l", location); cmd.Parameters.AddWithValue("$s", startsAt); cmd.Parameters.AddWithValue("$cap", capacity); cmd.Parameters.AddWithValue("$cl", id); cmd.Parameters.AddWithValue("$h", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(title + startsAt))).ToLowerInvariant()); cmd.Parameters.AddWithValue("$n", now); cmd.ExecuteNonQuery();
        }
        // 发起人先占第 1 位；满了也至少能发起。
        using (var c = Open()) using (var r = c.CreateCommand())
        {
            r.CommandText = "INSERT INTO event_rsvps(event_id,attendee,status,note,client_id,payload_hash,version,created,updated) VALUES($e,$a,'参加','',$cl,$h,1,$n,$n)";
            r.Parameters.AddWithValue("$e", id); r.Parameters.AddWithValue("$a", creator); r.Parameters.AddWithValue("$cl", id); r.Parameters.AddWithValue("$h", id); r.Parameters.AddWithValue("$n", now); r.ExecuteNonQuery();
        }
        var ev = GetEvents(groupId).First(x => x.Id == id);
        var sent = SendMessage(creator, EventCardText(ev), null, groupId, "event-" + id, null, null);
        using (var c = Open()) using (var u = c.CreateCommand()) { u.CommandText = "UPDATE chat_events SET message_id=$m WHERE id=$i"; u.Parameters.AddWithValue("$m", sent.MessageId); u.Parameters.AddWithValue("$i", id); u.ExecuteNonQuery(); }
        return GetEvents(groupId).First(x => x.Id == id);
    }

    public List<EventInfo> GetEvents(string? groupId = null)
    {
        lock (_gate)
        {
            using var c = Open(); var names = new Dictionary<string, string> { ["owner"] = "厅主" };
            using (var nc = c.CreateCommand()) { nc.CommandText = "SELECT id,name FROM members UNION ALL SELECT id,name FROM deleted_members"; using var nr = nc.ExecuteReader(); while (nr.Read()) names[S(nr, "id")] = S(nr, "name"); }
            var ids = new List<string>();
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "SELECT id FROM chat_events WHERE cancelled_at IS NULL AND ($g IS NULL OR group_id=$g) ORDER BY starts_at"; cmd.Parameters.AddWithValue("$g", (object?)groupId ?? DBNull.Value);
                using var r = cmd.ExecuteReader(); while (r.Read()) ids.Add(S(r, "id"));
            }
            return ids.Select(id => ReadEvent(c, id, names)).Where(x => x != null).Select(x => x!).ToList();
        }
    }

    public EventInfo JoinEvent(string eventId, string attendee, bool join)
    {
        attendee = string.IsNullOrWhiteSpace(attendee) ? "owner" : attendee.Trim();
        lock (_gate)
        {
            using var c = Open();
            var names = new Dictionary<string, string> { ["owner"] = "厅主" };
            using (var nc = c.CreateCommand()) { nc.CommandText = "SELECT id,name FROM members UNION ALL SELECT id,name FROM deleted_members"; using var nr = nc.ExecuteReader(); while (nr.Read()) names[S(nr, "id")] = S(nr, "name"); }
            var ev = ReadEvent(c, eventId, names) ?? throw new ArgumentException("这个活动不在了");
            if (attendee != "owner" && !names.ContainsKey(attendee)) throw new ArgumentException("参加人不在大厅里");
            var existing = false; var oldVer = 0L;
            using (var q = c.CreateCommand()) { q.CommandText = "SELECT status,COALESCE(version,0) AS version FROM event_rsvps WHERE event_id=$e AND attendee=$a"; q.Parameters.AddWithValue("$e", eventId); q.Parameters.AddWithValue("$a", attendee); using var qr = q.ExecuteReader(); if (qr.Read()) { existing = true; oldVer = L(qr, "version"); } }
            var wasAttending = (existing && ev.Attendees.Contains(names.GetValueOrDefault(attendee, attendee)));
            if (join && !wasAttending && ev.Capacity > 0 && ev.Attendees.Count >= ev.Capacity) throw new ArgumentException("人已经满了，先问发起人能不能加位");
            var status = join ? "参加" : "取消"; var now = Now();
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = existing
                    ? "UPDATE event_rsvps SET status=$s,version=$v,updated=$t WHERE event_id=$e AND attendee=$a"
                    : "INSERT INTO event_rsvps(event_id,attendee,status,note,client_id,payload_hash,version,created,updated) VALUES($e,$a,$s,'',$cl,$h,1,$t,$t)";
                cmd.Parameters.AddWithValue("$e", eventId); cmd.Parameters.AddWithValue("$a", attendee); cmd.Parameters.AddWithValue("$s", status); cmd.Parameters.AddWithValue("$t", now);
                if (existing) cmd.Parameters.AddWithValue("$v", oldVer + 1); else { cmd.Parameters.AddWithValue("$cl", eventId); cmd.Parameters.AddWithValue("$h", eventId); }
                cmd.ExecuteNonQuery();
            }
            using (var u = c.CreateCommand()) { u.CommandText = "UPDATE chat_events SET updated=$t WHERE id=$e"; u.Parameters.AddWithValue("$t", now); u.Parameters.AddWithValue("$e", eventId); u.ExecuteNonQuery(); }
        }
        UpdateEventCard(eventId);
        return GetEvents().First(x => x.Id == eventId);
    }

    // ---------- 定时消息 ----------
    public ScheduledInfo ScheduleMessage(string groupId, string text, double sendAt, string owner = "owner")
    {
        groupId = string.IsNullOrWhiteSpace(groupId) ? "hall" : groupId.Trim(); owner = string.IsNullOrWhiteSpace(owner) ? "owner" : owner.Trim();
        text = (text ?? "").Replace("\r\n", "\n").Trim();
        if (text.Length == 0) throw new ArgumentException("定时发送的内容不能是空的");
        if (text.Length > 5000) throw new ArgumentException("定时消息最多 5000 个字");
        if (double.IsNaN(sendAt) || sendAt <= 0) throw new ArgumentException("发送时间不对");
        if (_storeGroupInvalid(groupId)) throw new ArgumentException("这个会话不发定时消息");
        var id = NewId(); var now = Now();
        lock (_gate)
        {
            using var c = Open(); using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO scheduled_messages(id,owner,group_id,text,mentions,quote_id,send_at,status,client_id,payload_hash,sent_message_id,error,late,created,updated,attempts,next_retry_at,last_attempt_at,failure_kind,dead_letter_at) VALUES($i,$o,$g,$t,'[]','',$a,'待发送',$cl,$h,'','',0,$n,$n,0,0,0,'',0)";
            cmd.Parameters.AddWithValue("$i", id); cmd.Parameters.AddWithValue("$o", owner); cmd.Parameters.AddWithValue("$g", groupId); cmd.Parameters.AddWithValue("$t", text); cmd.Parameters.AddWithValue("$a", sendAt); cmd.Parameters.AddWithValue("$cl", id);
            cmd.Parameters.AddWithValue("$h", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(owner + "|" + groupId + "|" + text + "|" + sendAt.ToString(CultureInfo.InvariantCulture)))).ToLowerInvariant()); cmd.Parameters.AddWithValue("$n", now); cmd.ExecuteNonQuery();
        }
        return GetScheduled(groupId).First(x => x.Id == id);
    }

    private bool _storeGroupInvalid(string groupId)
    {
        using var c = Open();
        if (groupId.StartsWith("dm-", StringComparison.Ordinal)) return false;
        using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT COUNT(*) FROM groups WHERE id=$g AND COALESCE(kind,'') NOT IN ('私聊','已删群')"; cmd.Parameters.AddWithValue("$g", groupId);
        return Convert.ToInt32(cmd.ExecuteScalar()) == 0;
    }

    public List<ScheduledInfo> GetScheduled(string? groupId = null)
    {
        lock (_gate)
        {
            using var c = Open(); using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT id,group_id,text,send_at,status,error FROM scheduled_messages WHERE ($g IS NULL OR group_id=$g) ORDER BY CASE status WHEN '待发送' THEN 0 WHEN '失败' THEN 1 ELSE 2 END, send_at DESC";
            cmd.Parameters.AddWithValue("$g", (object?)groupId ?? DBNull.Value);
            using var r = cmd.ExecuteReader(); var list = new List<ScheduledInfo>();
            while (r.Read()) list.Add(new ScheduledInfo { Id = S(r, "id"), GroupId = S(r, "group_id"), Text = S(r, "text"), SendAt = D(r, "send_at"), Status = S(r, "status"), Error = S(r, "error") });
            return list;
        }
    }

    public bool CancelScheduled(string id)
    {
        lock (_gate)
        {
            using var c = Open(); using var cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE scheduled_messages SET status='已取消',updated=$t WHERE id=$i AND status IN ('待发送','失败')";
            cmd.Parameters.AddWithValue("$t", Now()); cmd.Parameters.AddWithValue("$i", id);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    public List<string> ProcessDueScheduled()
    {
        var due = new List<(string id, string owner, string gid, string text, string mentions, string quote, double at)>();
        var now = Now();
        lock (_gate)
        {
            using var c = Open(); using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT id,owner,group_id,text,mentions,quote_id,send_at FROM scheduled_messages WHERE status='待发送' AND send_at<=$n ORDER BY send_at,rowid";
            cmd.Parameters.AddWithValue("$n", now);
            using var r = cmd.ExecuteReader();
            while (r.Read()) due.Add((S(r, "id"), S(r, "owner"), S(r, "group_id"), S(r, "text"), S(r, "mentions"), S(r, "quote_id"), D(r, "send_at")));
        }
        var sent = new List<string>();
        foreach (var d in due)
        {
            var mentions = new List<string>();
            try { mentions = JsonSerializer.Deserialize<List<string>>(d.mentions) ?? new(); } catch { }
            try
            {
                var res = SendMessage(d.owner, d.text, mentions, d.gid, "sched-" + d.id, null, d.quote.Length > 0 ? d.quote : null);
                lock (_gate)
                {
                    using var c = Open(); using var u = c.CreateCommand();
                    u.CommandText = "UPDATE scheduled_messages SET status='已发送',sent_message_id=$m,error='',updated=$t,late=$late,attempts=COALESCE(attempts,0)+1,last_attempt_at=$t WHERE id=$i AND status='待发送'";
                    u.Parameters.AddWithValue("$m", res.MessageId); u.Parameters.AddWithValue("$t", Now()); u.Parameters.AddWithValue("$late", Now() - d.at > 60 ? 1 : 0); u.Parameters.AddWithValue("$i", d.id); u.ExecuteNonQuery();
                }
                sent.Add(res.MessageId);
            }
            catch (Exception ex)
            {
                lock (_gate)
                {
                    using var c = Open(); using var u = c.CreateCommand();
                    u.CommandText = "UPDATE scheduled_messages SET status='失败',error=$e,updated=$t,attempts=COALESCE(attempts,0)+1,last_attempt_at=$t,failure_kind='send' WHERE id=$i AND status='待发送'";
                    u.Parameters.AddWithValue("$e", ex.Message.Length > 240 ? ex.Message[..240] : ex.Message); u.Parameters.AddWithValue("$t", Now()); u.Parameters.AddWithValue("$i", d.id); u.ExecuteNonQuery();
                }
            }
        }
        return sent;
    }

    // ---------- 本地摘录式要点小结（不调用模型，不把已撤回/删除内容拿出来） ----------
    private static readonly HashSet<string> SummaryStop = new()
    {
        "这个","那个","我们","你们","他们","她们","可以","没有","就是","不是","然后","什么","怎么","因为","所以","但是","还是","已经","一个","一下","这里","那里","现在","今天","明天","大家","消息","图片","文件","语音","这种","那种","如果","虽然","而且","或者","自己","知道","觉得","时候","还有","应该","可能","需要"
    };

    public string SummarizeGroup(string groupId, int maxMessages = 40)
    {
        maxMessages = Math.Clamp(maxMessages, 5, 120);
        var src = GetMessages(groupId, maxMessages).Where(m => !m.Recalled && !m.Deleted && m.Sender != "system").ToList();
        if (src.Count == 0) return "【最近消息要点】\n这段时间还没有可总结的消息。";
        var tokensByMsg = new List<HashSet<string>>();
        var freq = new Dictionary<string, int>();
        foreach (var m in src)
        {
            var body = m.Text.Trim().Length > 0 ? m.Text : m.AttachmentName;
            var set = new HashSet<string>();
            foreach (Match hit in Regex.Matches(body, @"[\u4e00-\u9fff]{2,}|[A-Za-z0-9]{2,}"))
            {
                var run = hit.Value.ToLowerInvariant();
                if (Regex.IsMatch(run, @"^[a-z0-9]+$")) { if (run.Length >= 2) set.Add(run); }
                else for (var i = 0; i + 1 < run.Length; i++) { var t = run.Substring(i, 2); if (!SummaryStop.Contains(t)) set.Add(t); }
            }
            tokensByMsg.Add(set);
            foreach (var t in set) freq[t] = freq.GetValueOrDefault(t) + 1;
        }
        var ranked = new List<(int ix, double score)>();
        for (var i = 0; i < src.Count; i++)
        {
            var body = (src[i].Text.Trim().Length > 0 ? src[i].Text : src[i].AttachmentName).Trim();
            if (body.Length < 2) continue;
            var score = tokensByMsg[i].Where(t => freq.GetValueOrDefault(t) >= 2).Sum(t => (double)freq[t]);
            score += i * 0.015; // 同样有信息量时略偏向新一点的话
            if (src[i].Text.Contains('\n') && (src[i].Text.StartsWith("📊") || src[i].Text.StartsWith("📅"))) score -= 3;
            ranked.Add((i, score));
        }
        var picked = ranked.OrderByDescending(x => x.score).ThenBy(x => x.ix).Take(Math.Min(6, ranked.Count)).Select(x => x.ix).OrderBy(i => i).ToList();
        if (picked.Count == 0) picked = Enumerable.Range(Math.Max(0, src.Count - 3), Math.Min(3, src.Count)).ToList();
        var sb = new StringBuilder($"【最近 {src.Count} 条里的要点摘录】\n");
        foreach (var i in picked)
        {
            var body = ClipLine(src[i].Text.Trim().Length > 0 ? src[i].Text : src[i].AttachmentName, 120);
            sb.Append("• ").Append(src[i].SenderName).Append("：").Append(body).Append('\n');
        }
        sb.Append("（本地摘录，不替大家改口风；撤回或删除的内容不参与）");
        return sb.ToString();
    }
}
