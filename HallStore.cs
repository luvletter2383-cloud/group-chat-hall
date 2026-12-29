using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace HallNative;

/// <summary>
/// 原生大厅的数据层。直接读写大厅的 SQLite 库：旧消息、成员令牌和投递单都保留，
/// 现有守门客户端照常能接上。所有写入串行化，读多写少，用一个锁足够。
/// </summary>
public sealed partial class HallStore
{
    public const int QueueCap = 20;
    public const int ReplyLimit = 8;
    private const int OnlineSec = 30;
    private const int AwaySec = 90;
    // 「正在干」的投递单超过这么久没有任何续期（再调一次 working 会刷新 updated），心跳时自动停掉并解除忙碌。
    // 不然客户端半路断了，单子永远卡在「正在干」，成员就永远显示忙碌。
    public const int WorkingTtlSec = 1800;
    private readonly object _gate = new();
    public string DbPath { get; }
    private readonly string _cs;

    public HallStore(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        DbPath = Path.Combine(dataDir, "hall.db");
        _cs = new SqliteConnectionStringBuilder
        {
            DataSource = DbPath, Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared, DefaultTimeout = 15
        }.ToString();
    }

    private static double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
    private static string NewId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();
    private SqliteConnection Open()
    {
        var c = new SqliteConnection(_cs);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA busy_timeout=8000;";
        cmd.ExecuteNonQuery();
        return c;
    }

    public void Initialize()
    {
        lock (_gate)
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = SchemaSql;
            cmd.ExecuteNonQuery();
            EnsureExtraSchema(c);
            // 空库首次运行给一套能直接看、直接聊的本地默认成员；旧库一字不动。
            using (var count = c.CreateCommand())
            {
                count.CommandText = "SELECT COUNT(*) FROM members";
                if (Convert.ToInt32(count.ExecuteScalar()) == 0) SeedDefault(c);
            }
            using (var wal = c.CreateCommand())
            {
                wal.CommandText = "PRAGMA journal_mode=WAL;";
                try { wal.ExecuteScalar(); } catch { }
            }
        }
    }

    private static void SeedDefault(SqliteConnection c)
    {
        // 初始版什么也不带：只有一个厅主和「大厅」一个群，其余的人自己接。
        using var tx = c.BeginTransaction();
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO members(id,name,kind,role,avatar,token_hash,last_seen) VALUES($i,$n,'人',$r,$a,NULL,0)";
            cmd.Parameters.AddWithValue("$i", "owner"); cmd.Parameters.AddWithValue("$n", "厅主");
            cmd.Parameters.AddWithValue("$r", "大厅主人"); cmd.Parameters.AddWithValue("$a", "主");
            cmd.ExecuteNonQuery();
        }
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO groups(id,name,kind) VALUES($i,$n,'群'); INSERT INTO group_members(group_id,member_id,status,invited_by,invited_at,joined_at,updated_at) VALUES($i,$m,'join','owner',$t,$t,$t)";
            cmd.Parameters.AddWithValue("$i", "hall"); cmd.Parameters.AddWithValue("$n", "大厅");
            cmd.Parameters.AddWithValue("$m", "owner"); cmd.Parameters.AddWithValue("$t", Now());
            cmd.ExecuteNonQuery();
        }
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO messages(id,sender,text,ts,group_id) VALUES($i,'system',$t,$ts,'hall')";
            cmd.Parameters.AddWithValue("$i", NewId());
            cmd.Parameters.AddWithValue("$t", "欢迎使用群聊大厅。点左下角名字切换会话，在下面打字，回车发送，Shift+回车换行；在联系人页点「接入新成员」可以给别人生成接入令牌。");
            cmd.Parameters.AddWithValue("$ts", Now());
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    private static string S(SqliteDataReader r, string name)
    {
        var i = r.GetOrdinal(name);
        return r.IsDBNull(i) ? "" : r.GetString(i);
    }
    private static double D(SqliteDataReader r, string name)
    {
        var i = r.GetOrdinal(name);
        return r.IsDBNull(i) ? 0 : Convert.ToDouble(r.GetValue(i), CultureInfo.InvariantCulture);
    }
    private static long L(SqliteDataReader r, string name)
    {
        var i = r.GetOrdinal(name);
        return r.IsDBNull(i) ? 0 : Convert.ToInt64(r.GetValue(i), CultureInfo.InvariantCulture);
    }

    private static void FillPresence(MemberInfo m, double byeAt = 0)
    {
        var now = Now();
        var age = m.LastSeen > 0 ? Math.Max(0, (int)(now - m.LastSeen)) : -1;
        m.LastSeenAgeSec = Math.Max(0, age);
        if (m.IsDeleted) { m.State = "离线"; m.PresenceLevel = "offline"; m.PresenceText = "已不在大厅"; return; }
        if (string.IsNullOrEmpty(m.TokenHash))
        {
            m.State = "未接通"; m.PresenceLevel = "unpaired"; m.PresenceText = "还没接通"; return;
        }
        // 守门客户端下班会说 bye。bye 后不能继续拿旧心跳冒充在线；再次心跳会清掉这个标记。
        if (byeAt > 0 && byeAt >= m.LastSeen)
        {
            m.State = "离线"; m.PresenceLevel = "offline";
            m.PresenceText = "已说再见" + (age >= 0 ? " · 上次心跳" + AgeText(age) : ""); return;
        }
        if (age < 0 || age > AwaySec)
        {
            m.State = "离线"; m.PresenceLevel = "offline";
            m.PresenceText = age < 0 ? "没心跳过" : "上次心跳" + AgeText(age) + (m.Busy ? " · 上次忙到一半" : ""); return;
        }
        if (m.Busy) { m.State = "忙碌"; m.PresenceLevel = "busy"; m.PresenceText = "忙碌 · 心跳" + AgeText(age); return; }
        if (age > OnlineSec) { m.State = "离开一会儿"; m.PresenceLevel = "away"; m.PresenceText = $"心跳断了{age}秒 · 还没算离线"; return; }
        m.State = "在线"; m.PresenceLevel = "active"; m.PresenceText = "在线 · 心跳" + AgeText(age);
    }
    private static string AgeText(int sec) => sec < 60 ? sec + "秒前" : sec < 3600 ? (sec / 60) + "分钟前" : (sec / 3600) + "小时前";

    public List<MemberInfo> GetMembers(bool includeDeleted = false)
    {
        lock (_gate)
        {
            using var c = Open();
            var list = new List<MemberInfo>();
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "SELECT * FROM members WHERE id<>'fake' ORDER BY CASE id WHEN 'owner' THEN 0 ELSE 9 END, name";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var m = new MemberInfo
                    {
                        Id = S(r, "id"), Name = S(r, "name"), Kind = S(r, "kind"), Role = S(r, "role"),
                        Avatar = S(r, "avatar"), TokenHash = S(r, "token_hash"), LastSeen = D(r, "last_seen"), Busy = L(r, "busy") != 0
                    };
                    var byeOrd = r.GetOrdinal("presence_bye_at");
                    var byeAt = r.IsDBNull(byeOrd) ? 0 : Convert.ToDouble(r.GetValue(byeOrd), CultureInfo.InvariantCulture);
                    FillPresence(m, byeAt); list.Add(m);
                }
            }
            // 旧版大厅的数据库里，厅主是这台电脑上的主人，不一定有 members 行。
            // 界面和统计仍然把他算作在线的一员；不往旧库里补写这一行。
            if (!list.Any(x => x.Id == "owner"))
            {
                var now = Now();
                list.Insert(0, new MemberInfo
                {
                    Id = "owner", Name = "厅主", Kind = "人", Role = "大厅主人", Avatar = "哥",
                    State = "在线", PresenceLevel = "active", PresenceText = "在线 · 这台电脑上的你",
                    LastSeen = now, LastSeenAgeSec = 0, Busy = false, IsDeleted = false
                });
            }
            if (includeDeleted)
            {
                var have = list.Select(x => x.Id).ToHashSet();
                try
                {
                    using var cmd = c.CreateCommand();
                    cmd.CommandText = "SELECT id,name,deleted_at FROM deleted_members ORDER BY deleted_at DESC";
                    using var r = cmd.ExecuteReader();
                    while (r.Read())
                    {
                        var id = S(r, "id"); if (!have.Add(id)) continue;
                        var m = new MemberInfo { Id = id, Name = S(r, "name"), IsDeleted = true, Avatar = S(r, "name").Take(1).FirstOrDefault().ToString() };
                        FillPresence(m); list.Add(m);
                    }
                }
                catch { }
            }
            return list;
        }
    }

    public MemberInfo? GetMemberByToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();
        return GetMembers(false).FirstOrDefault(m => string.Equals(m.TokenHash, hash, StringComparison.OrdinalIgnoreCase));
    }
    public MemberInfo? GetMember(string id) => GetMembers(true).FirstOrDefault(m => m.Id == id);

    public List<MessageItem> GetMessages(string groupId, int limit = 200)
    {
        lock (_gate)
        {
            using var c = Open();
            var names = new Dictionary<string, string>();
            using (var nc = c.CreateCommand())
            {
                nc.CommandText = "SELECT id,name FROM members UNION ALL SELECT id,name FROM deleted_members";
                using var nr = nc.ExecuteReader(); while (nr.Read()) names[S(nr, "id")] = S(nr, "name");
            }
            names["owner"] = "厅主";
            var dmap = new Dictionary<string, List<string>>();
            using (var dc = c.CreateCommand())
            {
                dc.CommandText = "SELECT message_id,member_id,status FROM deliveries ORDER BY ts,rowid";
                using var dr = dc.ExecuteReader();
                while (dr.Read())
                {
                    var mid = S(dr, "message_id");
                    if (!dmap.TryGetValue(mid, out var ls)) dmap[mid] = ls = new List<string>();
                    var who = names.GetValueOrDefault(S(dr, "member_id"), S(dr, "member_id"));
                    var st = S(dr, "status");
                    if (!ls.Any(x => x.StartsWith(who + " "))) ls.Add(who + " " + st);
                }
            }
            var tmp = new List<MessageItem>();
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "SELECT * FROM messages WHERE COALESCE(NULLIF(group_id,''),'hall')=$g ORDER BY ts DESC,rowid DESC LIMIT $l";
                cmd.Parameters.AddWithValue("$g", groupId); cmd.Parameters.AddWithValue("$l", limit);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var id = S(r, "id"); var sender = S(r, "sender");
                    var text = S(r, "text");
                    var mentions = new List<string>();
                    try { mentions = JsonSerializer.Deserialize<List<string>>(S(r, "mentions") is { Length: > 0 } mj ? mj : "[]") ?? new(); } catch { }
                    var recalledFlag = L(r, "recalled") != 0;
                    var deletedFlag = L(r, "deleted") != 0;
                    tmp.Add(new MessageItem
                    {
                        Id = id, Sender = sender, SenderName = sender == "system" ? "系统" : names.GetValueOrDefault(sender, sender),
                        // 撤回/删除只在库里留档；对外返回和界面模型都不再携带原文。
                        Text = recalledFlag || deletedFlag ? "" : text, GroupId = S(r, "group_id") is { Length: > 0 } g ? g : "hall", Ts = D(r, "ts"), Deleted = deletedFlag,
                        Recalled = recalledFlag, Edited = L(r, "edit_count") > 0, Mentions = mentions,
                        QuoteId = S(r, "quote_id"),
                        AttachmentId = S(r, "attachment_id"), AttachmentName = S(r, "attachment_name"),
                        DeliveryText = dmap.TryGetValue(id, out var ds) ? string.Join(" · ", ds) : ""
                    });
                }
            }
            FillQuotes(c, tmp, names);
            FillExtras(c, names, tmp);
            tmp.Reverse();
            return tmp;
        }
    }

    // 引用预览永远按被引用消息的“当前状态”现算：原话改过就跟着改，撤回/删除后只剩占位，不把旧正文带出来。
    private static void FillQuotes(SqliteConnection c, List<MessageItem> items, Dictionary<string, string> names)
    {
        using var q = c.CreateCommand();
        q.CommandText = "SELECT sender,text,COALESCE(recalled,0) recalled,COALESCE(deleted,0) deleted FROM messages WHERE id=$q";
        var p = q.Parameters.Add("$q", SqliteType.Text);
        foreach (var item in items)
        {
            if (string.IsNullOrEmpty(item.QuoteId)) continue;
            if (item.Recalled || item.Deleted) { item.QuoteId = ""; item.QuoteText = ""; continue; }
            p.Value = item.QuoteId;
            using var r = q.ExecuteReader();
            if (!r.Read()) { item.QuoteId = ""; item.QuoteText = ""; continue; }
            var sender = S(r, "sender");
            var preview = L(r, "recalled") != 0 ? "已撤回的消息"
                : L(r, "deleted") != 0 ? "已删除的消息"
                : QuoteClip(S(r, "text"));
            var who = sender == "system" ? "系统" : names.GetValueOrDefault(sender, sender);
            item.QuoteText = $"回复 {who}：{preview}";
        }
    }

    private static string QuoteClip(string text)
    {
        var one = string.Join(" ", (text ?? "").Replace("\r", " ").Replace("\n", " ").Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return one.Length <= 60 ? one : one[..60] + "…";
    }

    /// <summary>只搜仍可见的文字：撤回/删除的消息和已解散的群不参与，私聊保持原群范围。</summary>
    public List<MessageItem> SearchMessages(string query, string? groupId = null, int limit = 100)
    {
        query = (query ?? "").Trim();
        var result = new List<MessageItem>();
        if (query.Length == 0) return result;
        if (query.Length > 100) query = query[..100];
        limit = Math.Clamp(limit, 1, 200);
        groupId = (groupId ?? "").Trim();
        lock (_gate)
        {
            using var c = Open();
            var names = new Dictionary<string, string>();
            using (var nc = c.CreateCommand())
            {
                nc.CommandText = "SELECT id,name FROM members UNION ALL SELECT id,name FROM deleted_members";
                using var nr = nc.ExecuteReader(); while (nr.Read()) names[S(nr, "id")] = S(nr, "name");
            }
            names["owner"] = "厅主"; names["system"] = "系统";
            var groupNames = new Dictionary<string, string>();
            using (var gc = c.CreateCommand())
            {
                gc.CommandText = "SELECT id,name FROM groups";
                using var gr = gc.ExecuteReader(); while (gr.Read()) groupNames[S(gr, "id")] = S(gr, "name");
            }
            var escaped = query.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT * FROM messages WHERE COALESCE(recalled,0)=0 AND COALESCE(deleted,0)=0 AND (text LIKE $q ESCAPE '\\' OR COALESCE(attachment_name,'') LIKE $q ESCAPE '\\') " +
                "AND COALESCE(NULLIF(group_id,''),'hall') NOT IN (SELECT id FROM groups WHERE COALESCE(kind,'')='已删群') " +
                "AND (COALESCE(NULLIF(group_id,''),'hall') NOT LIKE 'dm-%' OR substr(COALESCE(NULLIF(group_id,''),'hall'),4) IN (SELECT id FROM members)) " +
                (groupId.Length > 0 ? "AND COALESCE(NULLIF(group_id,''),'hall')=$g " : "") +
                "ORDER BY ts DESC,rowid DESC LIMIT $l";
            cmd.Parameters.AddWithValue("$q", "%" + escaped + "%");
            cmd.Parameters.AddWithValue("$l", limit);
            if (groupId.Length > 0) cmd.Parameters.AddWithValue("$g", groupId);
            using (var r = cmd.ExecuteReader())
            {
                while (r.Read())
                {
                    var id = S(r, "id"); var sender = S(r, "sender");
                    var gid = S(r, "group_id") is { Length: > 0 } g ? g : "hall";
                    var mentions = new List<string>();
                    try { mentions = JsonSerializer.Deserialize<List<string>>(S(r, "mentions") is { Length: > 0 } mj ? mj : "[]") ?? new(); } catch { }
                    result.Add(new MessageItem
                    {
                        Id = id, Sender = sender, SenderName = sender == "system" ? "系统" : names.GetValueOrDefault(sender, sender),
                        Text = S(r, "text"), GroupId = gid, Ts = D(r, "ts"), Edited = L(r, "edit_count") > 0,
                        Mentions = mentions, QuoteId = S(r, "quote_id"),
                        AttachmentId = S(r, "attachment_id"), AttachmentName = S(r, "attachment_name"),
                        GroupName = groupNames.GetValueOrDefault(gid, gid.StartsWith("dm-") ? "私聊·" + names.GetValueOrDefault(gid[3..], gid[3..]) : gid)
                    });
                }
            }
            FillQuotes(c, result, names);
            FillExtras(c, names, result);
            return result;
        }
    }

    public List<GroupItem> GetGroups()
    {
        lock (_gate)
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT id,name,kind FROM groups WHERE COALESCE(kind,'') NOT IN ('私聊','已删群') ORDER BY CASE id WHEN 'hall' THEN 0 WHEN 'money' THEN 1 WHEN 'game' THEN 2 ELSE 9 END, rowid";
            var list = new List<GroupItem>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var id = S(r, "id");
                list.Add(new GroupItem
                {
                    Id = id, Name = S(r, "name"), Kind = S(r, "kind") is { Length: > 0 } k ? k : "群",
                    ImageUri = id switch
                    {
                        "hall" => "pack://application:,,,/Assets/avatar-default.jpg",
                        "money" => "pack://application:,,,/Assets/avatar-default.jpg",
                        "game" => "pack://application:,,,/Assets/avatar-default.jpg",
                        _ => "pack://application:,,,/Assets/avatar-default.jpg"
                    }
                });
            }
            return list;
        }
    }

    public GroupItem CreateGroup(string name)
    {
        name = (name ?? "").Trim();
        if (name.Length == 0) throw new ArgumentException("群名不能是空的");
        if (name.Length > 30) throw new ArgumentException("群名最多 30 个字");
        lock (_gate)
        {
            using var c = Open();
            using var tx = c.BeginTransaction();
            using (var dup = c.CreateCommand())
            {
                dup.Transaction = tx;
                dup.CommandText = "SELECT COUNT(*) FROM groups WHERE COALESCE(kind,'') NOT IN ('私聊','已删群') AND name=$n";
                dup.Parameters.AddWithValue("$n", name);
                if (Convert.ToInt32(dup.ExecuteScalar()) > 0) throw new ArgumentException("已经有同名的群了");
            }
            var id = "g" + NewId();
            var now = Now();
            using (var ins = c.CreateCommand())
            {
                ins.Transaction = tx;
                ins.CommandText = "INSERT INTO groups(id,name,kind) VALUES($i,$n,'群')";
                ins.Parameters.AddWithValue("$i", id); ins.Parameters.AddWithValue("$n", name);
                ins.ExecuteNonQuery();
            }
            using (var add = c.CreateCommand())
            {
                add.Transaction = tx;
                add.CommandText = "INSERT OR IGNORE INTO group_members(group_id,member_id,status,invited_by,invited_at,joined_at,updated_at) VALUES($g,'owner','join','owner',$t,$t,$t); INSERT OR IGNORE INTO group_members(group_id,member_id,status,invited_by,invited_at,joined_at,updated_at) SELECT $g,id,'join','owner',$t,$t,$t FROM members WHERE id<>'fake'";
                add.Parameters.AddWithValue("$g", id); add.Parameters.AddWithValue("$t", now);
                add.ExecuteNonQuery();
            }
            tx.Commit();
            return new GroupItem { Id = id, Name = name, Kind = "群", ImageUri = "pack://application:,,,/Assets/avatar-default.jpg" };
        }
    }

    private static bool IsBuiltinGroup(string id) => id is "hall" or "money" or "game";

    /// <summary>只让厅主给自建群改名；默认三群保留原语义，私聊跟着联系人名字走。</summary>
    public (int code, string json) RenameGroup(string id, string newName)
    {
        id = (id ?? "").Trim(); newName = (newName ?? "").Trim();
        if (newName.Length == 0) return (400, "{\"error\":\"群名不能是空的\"}");
        if (newName.Length > 30) return (400, "{\"error\":\"群名最多 30 个字\"}");
        if (IsBuiltinGroup(id)) return (403, "{\"error\":\"大厅、赚钱、游戏是默认群，不能改名\"}");
        if (!id.StartsWith("g", StringComparison.Ordinal)) return (404, "{\"error\":\"没有这个自建群\"}");
        lock (_gate)
        {
            using var c = Open(); using var tx = c.BeginTransaction();
            using (var cur = c.CreateCommand())
            {
                cur.Transaction = tx; cur.CommandText = "SELECT kind FROM groups WHERE id=$i"; cur.Parameters.AddWithValue("$i", id);
                var kind = cur.ExecuteScalar() as string;
                if (kind == null || kind == "私聊") return (404, "{\"error\":\"没有这个自建群\"}");
                if (kind == "已删群") return (409, "{\"error\":\"这个群已经解散了\"}");
            }
            using (var dup = c.CreateCommand())
            {
                dup.Transaction = tx;
                dup.CommandText = "SELECT COUNT(*) FROM groups WHERE id<>$i AND COALESCE(kind,'') NOT IN ('私聊','已删群') AND name=$n";
                dup.Parameters.AddWithValue("$i", id); dup.Parameters.AddWithValue("$n", newName);
                if (Convert.ToInt32(dup.ExecuteScalar()) > 0) return (409, "{\"error\":\"已经有同名的群了\"}");
            }
            using (var up = c.CreateCommand())
            {
                up.Transaction = tx; up.CommandText = "UPDATE groups SET name=$n WHERE id=$i";
                up.Parameters.AddWithValue("$n", newName); up.Parameters.AddWithValue("$i", id); up.ExecuteNonQuery();
            }
            tx.Commit();
            return (200, JsonSerializer.Serialize(new { ok = true, id, name = newName }));
        }
    }

    /// <summary>解散自建群：从会话列表撤下、停止未完成投递、禁止再发，历史记录只留库不删除。</summary>
    public (int code, string json) DeleteGroup(string id)
    {
        id = (id ?? "").Trim();
        if (IsBuiltinGroup(id)) return (403, "{\"error\":\"大厅、赚钱、游戏是默认群，不能解散\"}");
        if (!id.StartsWith("g", StringComparison.Ordinal)) return (404, "{\"error\":\"没有这个自建群\"}");
        lock (_gate)
        {
            using var c = Open(); using var tx = c.BeginTransaction();
            using (var cur = c.CreateCommand())
            {
                cur.Transaction = tx; cur.CommandText = "SELECT kind FROM groups WHERE id=$i"; cur.Parameters.AddWithValue("$i", id);
                var kind = cur.ExecuteScalar() as string;
                if (kind == null || kind == "私聊") return (404, "{\"error\":\"没有这个自建群\"}");
                if (kind == "已删群") return (409, "{\"error\":\"这个群已经解散了\"}");
            }
            using (var up = c.CreateCommand())
            {
                up.Transaction = tx; var now = Now();
                up.CommandText = "UPDATE groups SET kind='已删群' WHERE id=$i;" +
                    " UPDATE deliveries SET status='已停止',updated=$t WHERE status NOT IN ('干完','失败','已停止','已撤回') AND message_id IN (SELECT id FROM messages WHERE COALESCE(NULLIF(group_id,''),'hall')=$i);" +
                    " UPDATE members SET busy=CASE WHEN EXISTS(SELECT 1 FROM deliveries d WHERE d.member_id=members.id AND d.status='正在干') THEN 1 ELSE 0 END";
                up.Parameters.AddWithValue("$i", id); up.Parameters.AddWithValue("$t", now); up.ExecuteNonQuery();
            }
            tx.Commit();
            return (200, JsonSerializer.Serialize(new { ok = true, id, deleted = true }));
        }
    }

    private static bool IsJoined(SqliteConnection c, SqliteTransaction tx, string group, string member)
    {
        using var cmd = c.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "SELECT COUNT(*) FROM group_members WHERE group_id=$g AND member_id=$m AND status='join'";
        cmd.Parameters.AddWithValue("$g", group); cmd.Parameters.AddWithValue("$m", member);
        return Convert.ToInt32(cmd.ExecuteScalar()) > 0;
    }
    private static string CleanClientId(string? v)
    {
        v = (v ?? "").Trim();
        return v.Length is > 0 and <= 80 && v.All(ch => char.IsLetterOrDigit(ch) || "-_.".Contains(ch)) ? v : "";
    }

    public SendResult SendMessage(string sender, string text, List<string>? mentions = null, string groupId = "hall", string? clientMsgId = "", string? attachmentId = null, string? quoteId = null)
    {
        text = (text ?? "").Replace("\r\n", "\n").Trim();
        attachmentId = (attachmentId ?? "").Trim();
        if (text.Length == 0 && attachmentId.Length == 0) throw new ArgumentException("写点话再发");
        groupId = string.IsNullOrWhiteSpace(groupId) ? "hall" : groupId.Trim();
        quoteId = (quoteId ?? "").Trim();
        if (quoteId.Length > 80) throw new ArgumentException("引用的消息编号不对");
        mentions = (mentions ?? new()).Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
        clientMsgId = CleanClientId(clientMsgId);
        lock (_gate)
        {
            using var c = Open();
            using var tx = c.BeginTransaction();
            var names = new Dictionary<string, string>(); var kinds = new Dictionary<string, string>();
            using (var nc = c.CreateCommand())
            {
                nc.Transaction = tx; nc.CommandText = "SELECT id,name,kind FROM members WHERE id<>'fake'";
                using var nr = nc.ExecuteReader(); while (nr.Read()) { var mid0 = S(nr, "id"); names[mid0] = S(nr, "name"); kinds[mid0] = S(nr, "kind"); }
                names["owner"] = "厅主"; kinds["owner"] = "人";
            }
            if (sender != "owner" && !names.ContainsKey(sender)) throw new ArgumentException("发信人不在大厅里");
            string attachmentName = "";
            if (attachmentId.Length > 0)
            {
                using var ac = c.CreateCommand(); ac.Transaction = tx;
                ac.CommandText = "SELECT name FROM attachments WHERE id=$i AND deleted_at IS NULL"; ac.Parameters.AddWithValue("$i", attachmentId);
                attachmentName = ac.ExecuteScalar() as string ?? "";
                if (attachmentName.Length == 0) throw new ArgumentException("附件不在大厅里，或者已经删了");
            }
            if (clientMsgId.Length > 0)
            {
                using var old = c.CreateCommand(); old.Transaction = tx;
                old.CommandText = "SELECT id FROM messages WHERE sender=$s AND COALESCE(NULLIF(group_id,''),'hall')=$g AND client_msg_id=$c";
                old.Parameters.AddWithValue("$s", sender); old.Parameters.AddWithValue("$g", groupId); old.Parameters.AddWithValue("$c", clientMsgId);
                var oid = old.ExecuteScalar() as string;
                if (oid != null)
                {
                    var ds = new List<string>();
                    using var dl = c.CreateCommand(); dl.Transaction = tx; dl.CommandText = "SELECT id FROM deliveries WHERE message_id=$m ORDER BY ts,rowid";
                    dl.Parameters.AddWithValue("$m", oid); using var dr = dl.ExecuteReader(); while (dr.Read()) ds.Add(S(dr, "id"));
                    return new SendResult { MessageId = oid, Deliveries = ds, Duplicate = true, SendState = ds.Count > 0 ? $"已叫到 {ds.Count} 人" : "没人可叫" };
                }
            }
            bool isDm = groupId.StartsWith("dm-");
            if (isDm)
            {
                var peer = groupId[3..];
                if (peer == "owner" || !names.ContainsKey(peer)) throw new ArgumentException("私聊对象不在大厅里");
                mentions = sender == "owner" ? new List<string> { peer } : new List<string>();
            }
            else
            {
                using (var gc = c.CreateCommand())
                {
                    gc.Transaction = tx;
                    gc.CommandText = "SELECT COUNT(*) FROM groups WHERE id=$g AND COALESCE(kind,'') NOT IN ('私聊','已删群')";
                    gc.Parameters.AddWithValue("$g", groupId);
                    if (Convert.ToInt32(gc.ExecuteScalar()) == 0) throw new ArgumentException("这个群不在大厅里");
                }
                var joined = new List<string>();
                using (var jc = c.CreateCommand())
                {
                    jc.Transaction = tx; jc.CommandText = "SELECT member_id FROM group_members WHERE group_id=$g AND status='join'";
                    jc.Parameters.AddWithValue("$g", groupId); using var jr = jc.ExecuteReader(); while (jr.Read()) joined.Add(S(jr, "member_id"));
                }
                foreach (var kv in names)
                    if (joined.Contains(kv.Key) && text.Contains("@" + kv.Value) && !mentions.Contains(kv.Key)) mentions.Add(kv.Key);
                if (text.Contains("@全部")) mentions = joined.Where(x => x != "fake").ToList();
                if (sender == "owner" && mentions.Count == 0)
                {
                    // 厅主没 @ 人：叫群里第一个能干活的人（按成员表顺序，不偏袒谁）
                    var first = joined.Where(x => x != "owner" && x != "fake" && kinds.GetValueOrDefault(x) != "工具").OrderBy(x => names.Keys.ToList().IndexOf(x)).FirstOrDefault();
                    if (first != null) mentions.Add(first);
                }
            }
            if (quoteId.Length > 0)
            {
                using var qc = c.CreateCommand();
                qc.Transaction = tx; qc.CommandText = "SELECT COALESCE(NULLIF(group_id,''),'hall') group_id,COALESCE(recalled,0) recalled,COALESCE(deleted,0) deleted FROM messages WHERE id=$q";
                qc.Parameters.AddWithValue("$q", quoteId);
                using var qr = qc.ExecuteReader();
                if (!qr.Read()) throw new ArgumentException("被引用的消息已经不在了");
                if (S(qr, "group_id") != groupId) throw new ArgumentException("只能引用同一个会话里的消息");
                if (L(qr, "recalled") != 0 || L(qr, "deleted") != 0) throw new ArgumentException("已撤回或已删除的消息不能再被引用");
            }
            mentions = mentions.Distinct().Where(x => x != sender && names.ContainsKey(x) && kinds.GetValueOrDefault(x) != "工具").ToList();
            var id = NewId(); var now = Now(); var root = id; var depth = sender == "owner" ? 0 : 1;
            using (var ins = c.CreateCommand())
            {
                ins.Transaction = tx;
                ins.CommandText = "INSERT INTO messages(id,sender,text,mentions,root_id,depth,ts,quote_id,group_id,attachment_id,attachment_name,client_msg_id) VALUES($i,$s,$t,$m,$r,$d,$ts,$q,$g,$a,$an,$c)";
                ins.Parameters.AddWithValue("$i", id); ins.Parameters.AddWithValue("$s", sender); ins.Parameters.AddWithValue("$t", text);
                ins.Parameters.AddWithValue("$m", JsonSerializer.Serialize(mentions)); ins.Parameters.AddWithValue("$r", root);
                ins.Parameters.AddWithValue("$d", depth); ins.Parameters.AddWithValue("$ts", now); ins.Parameters.AddWithValue("$g", groupId);
                ins.Parameters.AddWithValue("$a", attachmentId); ins.Parameters.AddWithValue("$an", attachmentName); ins.Parameters.AddWithValue("$c", clientMsgId);
                ins.Parameters.AddWithValue("$q", quoteId);
                ins.ExecuteNonQuery();
            }
            if (isDm)
            {
                using var gg = c.CreateCommand(); gg.Transaction = tx;
                gg.CommandText = "INSERT OR IGNORE INTO groups(id,name,kind) VALUES($g,$n,'私聊')";
                gg.Parameters.AddWithValue("$g", groupId); gg.Parameters.AddWithValue("$n", "私聊·" + names.GetValueOrDefault(groupId[3..], groupId[3..]));
                gg.ExecuteNonQuery();
                using var gm = c.CreateCommand(); gm.Transaction = tx;
                gm.CommandText = "INSERT OR IGNORE INTO group_members(group_id,member_id,status,invited_by,invited_at,joined_at,updated_at) VALUES($g,$m,'join','owner',$t,$t,$t)";
                gm.Parameters.AddWithValue("$g", groupId); gm.Parameters.AddWithValue("$m", groupId[3..]); gm.Parameters.AddWithValue("$t", now);
                gm.ExecuteNonQuery();
            }
            var created = new List<string>();
            if (depth <= 1)
            {
                foreach (var mid in mentions)
                {
                    if (mid == sender || mid == "fake" || !names.ContainsKey(mid)) continue;
                    if (!IsJoined(c, tx, groupId, mid)) continue;
                    using (var cnt = c.CreateCommand())
                    {
                        cnt.Transaction = tx;
                        cnt.CommandText = "SELECT COUNT(*) FROM deliveries WHERE member_id=$m AND status IN ('没送到','已送到','确认收到','正在干')";
                        cnt.Parameters.AddWithValue("$m", mid);
                        if (Convert.ToInt32(cnt.ExecuteScalar()) >= QueueCap) continue;
                    }
                    var m = GetMember(mid); var online = m != null && m.IsOnline;
                    var did = NewId();
                    using var di = c.CreateCommand(); di.Transaction = tx;
                    di.CommandText = "INSERT INTO deliveries(id,message_id,member_id,status,note,reply_id,ts,updated) VALUES($i,$msg,$m,$st,'','',$ts,$ts)";
                    di.Parameters.AddWithValue("$i", did); di.Parameters.AddWithValue("$msg", id); di.Parameters.AddWithValue("$m", mid);
                    di.Parameters.AddWithValue("$st", online ? "已送到" : "没送到"); di.Parameters.AddWithValue("$ts", now);
                    di.ExecuteNonQuery(); created.Add(did);
                }
            }
            tx.Commit();
            return new SendResult { MessageId = id, Deliveries = created, SendState = created.Count > 0 ? $"已叫到 {created.Count} 人" : (mentions.Count == 0 ? "只存大厅，没叫人" : "没叫到人") };
        }
    }

    public sealed class Paper
    {
        [JsonPropertyName("delivery_id")]
        public string DeliveryId { get; set; } = "";
        public string From { get; set; } = "";
        public string Text { get; set; } = "";
        public string Status { get; set; } = "";
        public List<PaperContext> Context { get; set; } = new();
        [JsonPropertyName("attachment_id")]
        public string AttachmentId { get; set; } = "";
    }
    public sealed class PaperContext { public string Sender { get; set; } = ""; public string Text { get; set; } = ""; }
    public sealed class InboxResult { public string Member { get; set; } = ""; public List<Paper> Papers { get; set; } = new(); public List<string> Working { get; set; } = new(); }

    public InboxResult GetInboxNow(string memberId, bool resume)
    {
        lock (_gate)
        {
            using var c = Open();
            var now = Now();
            using (var mark = c.CreateCommand())
            {
                mark.CommandText = "UPDATE deliveries SET status='已送到',updated=$t WHERE member_id=$m AND status='没送到'";
                mark.Parameters.AddWithValue("$t", now); mark.Parameters.AddWithValue("$m", memberId); mark.ExecuteNonQuery();
            }
            var working = new List<string>();
            using (var wc = c.CreateCommand())
            {
                wc.CommandText = "SELECT id FROM deliveries WHERE member_id=$m AND status='正在干' ORDER BY ts,rowid";
                wc.Parameters.AddWithValue("$m", memberId); using var wr = wc.ExecuteReader(); while (wr.Read()) working.Add(S(wr, "id"));
            }
            var res = new InboxResult { Member = memberId, Working = working };
            if (working.Count > 0 && !resume) return res;
            using var cmd = c.CreateCommand();
            cmd.CommandText = (working.Count > 0
                ? "SELECT d.id delivery_id,d.status,m.sender,m.text,m.ts,m.group_id,m.attachment_id FROM deliveries d JOIN messages m ON m.id=d.message_id WHERE d.member_id=$m AND d.status='正在干' ORDER BY d.ts,d.rowid LIMIT 1"
                : "SELECT d.id delivery_id,d.status,m.sender,m.text,m.ts,m.group_id,m.attachment_id FROM deliveries d JOIN messages m ON m.id=d.message_id WHERE d.member_id=$m AND d.status='已送到' ORDER BY d.ts,d.rowid LIMIT 1");
            cmd.Parameters.AddWithValue("$m", memberId);
            string? gid = null; double ts = 0;
            using (var r = cmd.ExecuteReader())
            {
                if (r.Read())
                {
                    var p = new Paper { DeliveryId = S(r, "delivery_id"), From = S(r, "sender"), Text = S(r, "text"), Status = S(r, "status"), AttachmentId = S(r, "attachment_id") };
                    ts = D(r, "ts"); gid = S(r, "group_id") is { Length: > 0 } g ? g : "hall"; res.Papers.Add(p);
                }
            }
            if (res.Papers.Count > 0)
            {
                using var cc = c.CreateCommand();
                cc.CommandText = "SELECT sender,text FROM messages WHERE ts<=$ts AND recalled=0 AND COALESCE(NULLIF(group_id,''),'hall')=$g ORDER BY ts DESC,rowid DESC LIMIT 12";
                cc.Parameters.AddWithValue("$ts", ts); cc.Parameters.AddWithValue("$g", gid);
                var tmp = new List<PaperContext>(); using var cr = cc.ExecuteReader();
                while (cr.Read()) tmp.Add(new PaperContext { Sender = S(cr, "sender"), Text = S(cr, "text") });
                tmp.Reverse(); res.Papers[0].Context = tmp;
            }
            return res;
        }
    }

    public async Task<InboxResult> WaitInbox(string memberId, int waitSeconds, bool resume, CancellationToken ct = default)
    {
        var until = DateTime.UtcNow.AddSeconds(Math.Clamp(waitSeconds, 0, 30));
        while (true)
        {
            var r = GetInboxNow(memberId, resume);
            if (r.Papers.Count > 0 || DateTime.UtcNow >= until) return r;
            await Task.Delay(200, ct);
        }
    }

    public void Heartbeat(string memberId, bool bye = false)
    {
        lock (_gate)
        {
            using var c = Open(); using var cmd = c.CreateCommand();
            if (bye)
            {
                cmd.CommandText = "UPDATE members SET presence_bye_at=$t WHERE id=$m";
                cmd.Parameters.AddWithValue("$t", Now());
            }
            else
            {
                var now = Now();
                // 先收掉超时没续期的「正在干」，再按剩下的重算忙碌位。
                cmd.CommandText =
                    "UPDATE deliveries SET status='已停止',note='超时没续期，自动停止',updated=$t WHERE member_id=$m AND status='正在干' AND updated<$cut;" +
                    "UPDATE members SET last_seen=$t,presence_bye_at=NULL,busy=EXISTS(SELECT 1 FROM deliveries d WHERE d.member_id=members.id AND d.status='正在干') WHERE id=$m";
                cmd.Parameters.AddWithValue("$t", now);
                cmd.Parameters.AddWithValue("$cut", now - WorkingTtlSec);
            }
            cmd.Parameters.AddWithValue("$m", memberId); cmd.ExecuteNonQuery();
        }
    }

    private (string status, string msgId, string rootId, string groupId)? DeliveryRow(SqliteConnection c, string did, string memberId)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT d.status,d.message_id,m.root_id,COALESCE(NULLIF(m.group_id,''),'hall') group_id FROM deliveries d JOIN messages m ON m.id=d.message_id WHERE d.id=$d AND d.member_id=$m";
        cmd.Parameters.AddWithValue("$d", did); cmd.Parameters.AddWithValue("$m", memberId);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return (S(r, "status"), S(r, "message_id"), S(r, "root_id"), S(r, "group_id"));
    }

    public (int code, string json) Ack(string memberId, string did)
    {
        lock (_gate)
        {
            using var c = Open(); using var tx = c.BeginTransaction();
            var d = DeliveryRow(c, did, memberId); if (d == null) return (404, "{\"error\":\"没有这张单子\"}");
            if (d.Value.status is "干完" or "已停止" or "已撤回" or "失败") return (409, $"{{\"error\":\"这张单子已经结了\",\"status\":\"{d.Value.status}\"}}");
            using var cmd = c.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = "UPDATE deliveries SET status=CASE WHEN status IN ('已送到','没送到') THEN '确认收到' ELSE status END,updated=$t WHERE id=$d; UPDATE members SET last_seen=$t WHERE id=$m";
            cmd.Parameters.AddWithValue("$t", Now()); cmd.Parameters.AddWithValue("$d", did); cmd.Parameters.AddWithValue("$m", memberId); cmd.ExecuteNonQuery(); tx.Commit();
            var status = d.Value.status is "已送到" or "没送到" ? "确认收到" : d.Value.status;
            return (200, $"{{\"ok\":true,\"status\":\"{status}\"}}");
        }
    }

    public (int code, string json) Working(string memberId, string did)
    {
        lock (_gate)
        {
            using var c = Open(); using var tx = c.BeginTransaction();
            var d = DeliveryRow(c, did, memberId); if (d == null) return (404, "{\"error\":\"没有这张单子\"}");
            if (d.Value.status is "已停止" or "已撤回") return (409, "{\"error\":\"已停止\"}");
            if (d.Value.status is "干完" or "失败") return (409, "{\"error\":\"这张单子已经结了\"}");
            using var cmd = c.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = "UPDATE deliveries SET status='正在干',updated=$t WHERE id=$d; UPDATE members SET busy=1,last_seen=$t WHERE id=$m";
            cmd.Parameters.AddWithValue("$t", Now()); cmd.Parameters.AddWithValue("$d", did); cmd.Parameters.AddWithValue("$m", memberId); cmd.ExecuteNonQuery(); tx.Commit();
            return (200, "{\"ok\":true}");
        }
    }

    public (int code, string json) Fail(string memberId, string did, string note)
    {
        lock (_gate)
        {
            using var c = Open(); using var tx = c.BeginTransaction();
            var d = DeliveryRow(c, did, memberId); if (d == null) return (404, "{\"error\":\"没有这张单子\"}");
            if (d.Value.status is "干完" or "已停止" or "已撤回") return (409, "{\"error\":\"这张单子已经结了\"}");
            using var cmd = c.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = "UPDATE deliveries SET status='失败',note=$n,updated=$t WHERE id=$d; UPDATE members SET busy=EXISTS(SELECT 1 FROM deliveries WHERE member_id=$m AND status='正在干'),last_seen=$t WHERE id=$m";
            cmd.Parameters.AddWithValue("$n", note ?? ""); cmd.Parameters.AddWithValue("$t", Now()); cmd.Parameters.AddWithValue("$d", did); cmd.Parameters.AddWithValue("$m", memberId); cmd.ExecuteNonQuery(); tx.Commit();
            return (200, "{\"ok\":true}");
        }
    }

    public (int code, string json) Reply(string memberId, string did, string text, List<string>? mentions = null)
    {
        text = (text ?? "").Replace("\r\n", "\n").Trim();
        if (text.Length == 0) return (400, "{\"error\":\"回话不能是空的\"}");
        lock (_gate)
        {
            using var c = Open(); using var tx = c.BeginTransaction();
            var d = DeliveryRow(c, did, memberId); if (d == null) return (404, "{\"error\":\"没有这张单子\"}");
            if (d.Value.status is "已停止" or "已撤回") return (409, "{\"error\":\"这张单子已停止，回信不摆\"}");
            if (d.Value.status == "失败") return (409, "{\"error\":\"这张单子已报失败\"}");
            if (d.Value.status == "干完")
            {
                using var rc = c.CreateCommand(); rc.Transaction = tx; rc.CommandText = "SELECT reply_id FROM deliveries WHERE id=$d";
                rc.Parameters.AddWithValue("$d", did); var rid = rc.ExecuteScalar() as string;
                if (!string.IsNullOrEmpty(rid)) return (200, $"{{\"ok\":true,\"reply_id\":\"{rid}\",\"duplicate\":true}}");
            }
            var ridNew = NewId(); var now = Now();
            var msgGroup = d.Value.groupId;
            using (var ins = c.CreateCommand())
            {
                ins.Transaction = tx;
                ins.CommandText = "INSERT INTO messages(id,sender,text,mentions,root_id,depth,ts,quote_id,group_id) VALUES($i,$s,$t,'[]',$r,1,$ts,$q,$g)";
                ins.Parameters.AddWithValue("$i", ridNew); ins.Parameters.AddWithValue("$s", memberId); ins.Parameters.AddWithValue("$t", text);
                ins.Parameters.AddWithValue("$r", string.IsNullOrEmpty(d.Value.rootId) ? ridNew : d.Value.rootId); ins.Parameters.AddWithValue("$ts", now);
                ins.Parameters.AddWithValue("$q", d.Value.msgId); ins.Parameters.AddWithValue("$g", msgGroup); ins.ExecuteNonQuery();
            }
            using (var upd = c.CreateCommand())
            {
                upd.Transaction = tx;
                upd.CommandText = "UPDATE deliveries SET status='干完',reply_id=$r,updated=$t WHERE id=$d; UPDATE members SET busy=EXISTS(SELECT 1 FROM deliveries WHERE member_id=$m AND status='正在干'),last_seen=$t WHERE id=$m";
                upd.Parameters.AddWithValue("$r", ridNew); upd.Parameters.AddWithValue("$t", now); upd.Parameters.AddWithValue("$d", did); upd.Parameters.AddWithValue("$m", memberId); upd.ExecuteNonQuery();
            }
            try
            {
                using var dec = c.CreateCommand(); dec.Transaction = tx;
                dec.CommandText = "INSERT INTO decisions(id,delivery_id,member_id,summary,checker,status,ts) VALUES($i,$d,$m,$s,'','等拍板',$t)";
                dec.Parameters.AddWithValue("$i", NewId()); dec.Parameters.AddWithValue("$d", did); dec.Parameters.AddWithValue("$m", memberId);
                dec.Parameters.AddWithValue("$s", text.Length > 200 ? text[..200] : text); dec.Parameters.AddWithValue("$t", now); dec.ExecuteNonQuery();
            }
            catch { }
            tx.Commit();
            return (200, $"{{\"ok\":true,\"reply_id\":\"{ridNew}\"}}");
        }
    }

    /// <summary>改自己发的话。只改文字并记编辑次数，不替换消息 id，也不动已发出的投递单。</summary>
    public (int code, string json) EditMessage(string messageId, string text)
    {
        text = (text ?? "").Replace("\r\n", "\n").Trim();
        if (text.Length == 0) return (400, "{\"error\":\"改完不能是空的\"}");
        lock (_gate)
        {
            using var c = Open(); using var tx = c.BeginTransaction();
            string? sender, recalled; long deleted;
            using (var q = c.CreateCommand())
            {
                q.Transaction = tx;
                q.CommandText = "SELECT sender,COALESCE(recalled,0) recalled,COALESCE(deleted,0) deleted FROM messages WHERE id=$i";
                q.Parameters.AddWithValue("$i", messageId);
                using var r = q.ExecuteReader();
                if (!r.Read()) return (404, "{\"error\":\"没有这条消息\"}");
                sender = S(r, "sender"); recalled = L(r, "recalled").ToString(); deleted = L(r, "deleted");
            }
            if (sender != "owner") return (403, "{\"error\":\"只能改自己发的话\"}");
            if (recalled != "0" || deleted != 0) return (409, "{\"error\":\"这条消息已撤回或已删除，不能再改\"}");
            using (var up = c.CreateCommand())
            {
                up.Transaction = tx; var now = Now();
                up.CommandText = "UPDATE messages SET text=$t,edited_at=$ts,edit_count=COALESCE(edit_count,0)+1 WHERE id=$i";
                up.Parameters.AddWithValue("$t", text); up.Parameters.AddWithValue("$ts", now); up.Parameters.AddWithValue("$i", messageId);
                up.ExecuteNonQuery();
            }
            tx.Commit();
            return (200, JsonSerializer.Serialize(new { ok = true, message_id = messageId, edited = true }));
        }
    }

    /// <summary>撤回自己发的话：界面不再显示原文，还没做完的投递单一并撤回，干活的成员解除忙碌。</summary>
    public (int code, string json) RecallMessage(string messageId)
    {
        lock (_gate)
        {
            using var c = Open(); using var tx = c.BeginTransaction();
            string sender; long recalled, deleted;
            using (var q = c.CreateCommand())
            {
                q.Transaction = tx;
                q.CommandText = "SELECT sender,COALESCE(recalled,0) recalled,COALESCE(deleted,0) deleted FROM messages WHERE id=$i";
                q.Parameters.AddWithValue("$i", messageId);
                using var r = q.ExecuteReader();
                if (!r.Read()) return (404, "{\"error\":\"没有这条消息\"}");
                sender = S(r, "sender"); recalled = L(r, "recalled"); deleted = L(r, "deleted");
            }
            if (sender != "owner") return (403, "{\"error\":\"只能撤回自己发的话\"}");
            if (deleted != 0) return (409, "{\"error\":\"这条消息已删除\"}");
            if (recalled != 0) return (200, JsonSerializer.Serialize(new { ok = true, message_id = messageId, duplicate = true }));
            var now = Now(); int revoked;
            using (var up = c.CreateCommand())
            {
                up.Transaction = tx;
                up.CommandText = "UPDATE messages SET recalled=1,recalled_at=$ts,recalled_by='owner' WHERE id=$i; UPDATE deliveries SET status='已撤回',updated=$ts WHERE message_id=$i AND status NOT IN ('干完','失败','已停止','已撤回'); UPDATE members SET busy=CASE WHEN EXISTS(SELECT 1 FROM deliveries d WHERE d.member_id=members.id AND d.status='正在干') THEN 1 ELSE 0 END";
                up.Parameters.AddWithValue("$ts", now); up.Parameters.AddWithValue("$i", messageId);
                revoked = up.ExecuteNonQuery();
                using var un = c.CreateCommand(); un.Transaction = tx; un.CommandText = "DELETE FROM pins WHERE message_id=$i"; un.Parameters.AddWithValue("$i", messageId); un.ExecuteNonQuery();
            }
            tx.Commit();
            return (200, JsonSerializer.Serialize(new { ok = true, message_id = messageId, recalled = true, updated_rows = revoked }));
        }
    }

    /// <summary>把一段会话整理成可读的纯文本，导出与自测共用同一份格式。</summary>
    public string ExportText(string groupId, string title = "")
    {
        lock (_gate)
        {
            var msgs = GetMessages(groupId, 5000);
            var sb = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(title)) sb.Append("【").Append(title).Append("】").Append(Environment.NewLine);
            foreach (var m in msgs)
            {
                var when = DateTimeOffset.FromUnixTimeSeconds((long)m.Ts).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                var shown = m.DisplayText.Length > 0 ? m.DisplayText : (m.HasAttachment ? m.AttachmentCaption : "");
                sb.Append('[').Append(when).Append("] ").Append(m.SenderName).Append("：").Append(shown);
                if (!string.IsNullOrEmpty(m.QuoteText)) sb.Append("  [").Append(m.QuoteText).Append(']');
                if (!string.IsNullOrEmpty(m.ReactionText)) sb.Append("  （回应 ").Append(m.ReactionText).Append('）');
                if (!string.IsNullOrEmpty(m.DeliveryText)) sb.Append("  （").Append(m.DeliveryText).Append('）');
                sb.Append(Environment.NewLine);
            }
            return sb.ToString();
        }
    }

    public string GetMeta(string key, string fallback = "")
    {
        lock (_gate)
        {
            using var c = Open(); using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT value FROM native_meta WHERE key=$k"; cmd.Parameters.AddWithValue("$k", key);
            return cmd.ExecuteScalar() as string ?? fallback;
        }
    }
    public void SetMeta(string key, string value)
    {
        lock (_gate)
        {
            using var c = Open(); using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO native_meta(key,value) VALUES($k,$v) ON CONFLICT(key) DO UPDATE SET value=excluded.value";
            cmd.Parameters.AddWithValue("$k", key); cmd.Parameters.AddWithValue("$v", value); cmd.ExecuteNonQuery();
        }
    }

    public List<NoteItem> GetNotes()
    {
        lock (_gate)
        {
            using var c = Open(); var list = new List<NoteItem>();
            using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT * FROM notes ORDER BY COALESCE(updated_at,ts) DESC";
            try
            {
                using var r = cmd.ExecuteReader();
                while (r.Read()) list.Add(new NoteItem { Id = S(r, "id"), Author = S(r, "author"), Text = S(r, "text"), Ts = D(r, "ts"), Version = (int)L(r, "version"), UpdatedBy = S(r, "updated_by"), UpdatedAt = D(r, "updated_at") });
            }
            catch { }
            return list;
        }
    }
    public bool AddNote(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        lock (_gate)
        {
            using var c = Open(); using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO notes(id,author,text,ts,version,updated_by,updated_at) VALUES($i,'厅主',$t,$ts,1,'厅主',$ts)";
            cmd.Parameters.AddWithValue("$i", Guid.NewGuid().ToString("N")); cmd.Parameters.AddWithValue("$t", text.Trim()); cmd.Parameters.AddWithValue("$ts", Now()); cmd.ExecuteNonQuery();
            return true;
        }
    }
    public void DeleteNote(string id)
    {
        lock (_gate)
        {
            using var c = Open(); using var cmd = c.CreateCommand(); cmd.CommandText = "DELETE FROM notes WHERE id=$i";
            cmd.Parameters.AddWithValue("$i", id); cmd.ExecuteNonQuery();
        }
    }

    public List<TaskItem> GetTasks()
    {
        lock (_gate)
        {
            using var c = Open(); var list = new List<TaskItem>();
            using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT * FROM tasks ORDER BY ts DESC";
            try
            {
                using var r = cmd.ExecuteReader();
                while (r.Read()) list.Add(new TaskItem { Id = S(r, "id"), Title = S(r, "title"), Owner = S(r, "owner"), Status = S(r, "status"), Ts = D(r, "ts"), GroupId = S(r, "group_id") });
            }
            catch { }
            return list;
        }
    }
    public bool AddTask(string title)
    {
        if (string.IsNullOrWhiteSpace(title)) return false;
        lock (_gate)
        {
            using var c = Open(); using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO tasks(id,title,owner,status,ts,group_id,updated) VALUES($i,$t,'owner','待办',$ts,'hall',$ts)";
            cmd.Parameters.AddWithValue("$i", NewId()); cmd.Parameters.AddWithValue("$t", title.Trim()); cmd.Parameters.AddWithValue("$ts", Now()); cmd.ExecuteNonQuery();
            return true;
        }
    }
    public bool ToggleTask(string id, string newStatus)
    {
        lock (_gate)
        {
            using var c = Open(); using var cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE tasks SET status=$s,updated=$ts,done_at=CASE WHEN $s='干完' THEN $ts ELSE NULL END WHERE id=$i";
            cmd.Parameters.AddWithValue("$s", newStatus); cmd.Parameters.AddWithValue("$ts", Now()); cmd.Parameters.AddWithValue("$i", id);
            return cmd.ExecuteNonQuery() > 0;
        }
    }
    public void DeleteTask(string id)
    {
        lock (_gate)
        {
            using var c = Open(); using var cmd = c.CreateCommand(); cmd.CommandText = "DELETE FROM tasks WHERE id=$i";
            cmd.Parameters.AddWithValue("$i", id); cmd.ExecuteNonQuery();
        }
    }

    /// <summary>删除联系人：移入 deleted_members，历史消息保留，凭据立即失效。</summary>
    public (bool ok, string message) DeleteMember(string id)
    {
        if (id == "owner") return (false, "厅主不能删");
        if (id == "system" || string.IsNullOrWhiteSpace(id)) return (false, "没有这个联系人");
        lock (_gate)
        {
            using var c = Open(); using var tx = c.BeginTransaction();
            using (var chk = c.CreateCommand())
            {
                chk.Transaction = tx; chk.CommandText = "SELECT name FROM members WHERE id=$i AND id<>'fake'";
                chk.Parameters.AddWithValue("$i", id);
                var nm = chk.ExecuteScalar() as string;
                if (nm == null) return (false, "联系人已经不在列表里了");
                using var rec = c.CreateCommand(); rec.Transaction = tx;
                rec.CommandText = "INSERT INTO deleted_members(id,name,deleted_at) VALUES($i,$n,$t) ON CONFLICT(id) DO UPDATE SET name=excluded.name,deleted_at=excluded.deleted_at";
                rec.Parameters.AddWithValue("$i", id); rec.Parameters.AddWithValue("$n", nm); rec.Parameters.AddWithValue("$t", Now());
                rec.ExecuteNonQuery();
            }
            using (var del = c.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM deliveries WHERE member_id=$i; DELETE FROM group_members WHERE member_id=$i; DELETE FROM members WHERE id=$i";
                del.Parameters.AddWithValue("$i", id); del.ExecuteNonQuery();
            }
            tx.Commit();
            return (true, "已删除");
        }
    }

    /// <summary>接入一个新的客户端或 Agent：明文令牌只在这次返回，库里只存哈希。</summary>
    public (bool ok, string message, string id, string token) AddMember(string name, string kind = "Agent", string role = "")
    {
        name = (name ?? "").Trim();
        role = (role ?? "").Trim();
        kind = (kind ?? "").Trim();
        if (kind.Length == 0) kind = "Agent";
        if (kind is not ("Agent" or "客户端" or "成员" or "API")) return (false, "类型只支持 Agent、API、客户端或成员", "", "");
        if (name.Length == 0) return (false, "请给新成员起个名字", "", "");
        if (name.Length > 24) return (false, "名字最多 24 个字", "", "");
        if (role.Length > 40) return (false, "角色说明最多 40 个字", "", "");
        if (role.Length == 0) role = kind == "Agent" ? "AI Agent" : kind;
        lock (_gate)
        {
            using var c = Open(); using var tx = c.BeginTransaction();
            using (var chk = c.CreateCommand())
            {
                chk.Transaction = tx;
                chk.CommandText = "SELECT 1 FROM members WHERE name=$n COLLATE NOCASE UNION ALL SELECT 1 FROM deleted_members WHERE name=$n COLLATE NOCASE LIMIT 1";
                chk.Parameters.AddWithValue("$n", name);
                if (chk.ExecuteScalar() != null) return (false, "这个名字已经有人用了", "", "");
            }
            string id;
            do { id = "a" + NewId(); }
            while (ExistsMemberRow(c, tx, id));
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
            var tokenHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();
            var avatar = name.Take(1).FirstOrDefault().ToString();
            using (var ins = c.CreateCommand())
            {
                ins.Transaction = tx;
                ins.CommandText = "INSERT INTO members(id,name,kind,role,avatar,token_hash,last_seen) VALUES($i,$n,$k,$r,$a,$h,0)";
                ins.Parameters.AddWithValue("$i", id); ins.Parameters.AddWithValue("$n", name);
                ins.Parameters.AddWithValue("$k", kind); ins.Parameters.AddWithValue("$r", role);
                ins.Parameters.AddWithValue("$a", avatar); ins.Parameters.AddWithValue("$h", tokenHash);
                ins.ExecuteNonQuery();
            }
            using (var groups = c.CreateCommand())
            {
                groups.Transaction = tx; groups.CommandText = "SELECT id FROM groups";
                var ids = new List<string>();
                using (var gr = groups.ExecuteReader()) while (gr.Read()) ids.Add(gr.GetString(0));
                foreach (var gid in ids)
                {
                    using var gm = c.CreateCommand(); gm.Transaction = tx;
                    gm.CommandText = "INSERT OR IGNORE INTO group_members(group_id,member_id,status,invited_by,invited_at,joined_at,updated_at) VALUES($g,$m,'join','owner',$t,$t,$t)";
                    gm.Parameters.AddWithValue("$g", gid); gm.Parameters.AddWithValue("$m", id); gm.Parameters.AddWithValue("$t", Now());
                    gm.ExecuteNonQuery();
                }
            }
            tx.Commit();
            return (true, "已添加", id, token);
        }
    }

    private static bool ExistsMemberRow(SqliteConnection c, SqliteTransaction tx, string id)
    {
        using var cmd = c.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "SELECT 1 FROM members WHERE id=$i UNION ALL SELECT 1 FROM deleted_members WHERE id=$i LIMIT 1";
        cmd.Parameters.AddWithValue("$i", id);
        return cmd.ExecuteScalar() != null;
    }

    // 旧库可能不带新表，全部 IF NOT EXISTS，合进来不动原数据。
    private const string SchemaSql = """
CREATE TABLE IF NOT EXISTS members(id TEXT PRIMARY KEY,name TEXT,kind TEXT,role TEXT,avatar TEXT,token_hash TEXT,last_seen REAL DEFAULT 0,busy INTEGER DEFAULT 0,session_no INTEGER DEFAULT 1,session_name TEXT,quota_percent INTEGER,quota_note TEXT DEFAULT '',quota_pct REAL,quota_at REAL,quota_source TEXT DEFAULT '',quota_reset_at REAL,instance_id TEXT DEFAULT '',instance_since REAL,superseded_id TEXT DEFAULT '',superseded_at REAL,presence_bye_at REAL,sched_kind TEXT DEFAULT '',sched_text TEXT DEFAULT '',sched_until REAL,sched_at REAL);
CREATE TABLE IF NOT EXISTS messages(id TEXT PRIMARY KEY,sender TEXT,text TEXT,mentions TEXT,root_id TEXT,depth INTEGER,ts REAL,quote_id TEXT DEFAULT '',recalled INTEGER DEFAULT 0,group_id TEXT DEFAULT 'hall',attachment_id TEXT DEFAULT '',attachment_name TEXT DEFAULT '',deleted INTEGER DEFAULT 0,client_msg_id TEXT DEFAULT '',thread_root_id TEXT DEFAULT '',payload_hash TEXT DEFAULT '',edited_at REAL,edit_count INTEGER DEFAULT 0,recalled_at REAL,recalled_by TEXT DEFAULT '');
CREATE TABLE IF NOT EXISTS deliveries(id TEXT PRIMARY KEY,message_id TEXT,member_id TEXT,status TEXT,note TEXT,reply_id TEXT,ts REAL,updated REAL,approval_status TEXT DEFAULT '',approval_note TEXT DEFAULT '',approval_at REAL,approval_id TEXT DEFAULT '',approval_seq INTEGER DEFAULT 0,approval_decided_at REAL);
CREATE TABLE IF NOT EXISTS groups(id TEXT PRIMARY KEY,name TEXT,kind TEXT);
CREATE TABLE IF NOT EXISTS group_members(group_id TEXT,member_id TEXT,status TEXT,invited_by TEXT,invited_at REAL,joined_at REAL,left_at REAL,history_from_rowid INTEGER DEFAULT 0,updated_at REAL,PRIMARY KEY(group_id,member_id));
CREATE TABLE IF NOT EXISTS notes(id TEXT PRIMARY KEY,author TEXT,text TEXT,ts REAL,version INTEGER DEFAULT 1,updated_by TEXT DEFAULT '',updated_at REAL);
CREATE TABLE IF NOT EXISTS tasks(id TEXT PRIMARY KEY,title TEXT,owner TEXT,status TEXT,ts REAL,budget REAL,spent REAL DEFAULT 0,acceptance TEXT DEFAULT '',evidence TEXT DEFAULT '',reject_reason TEXT DEFAULT '',group_id TEXT DEFAULT 'hall',updated REAL,done_at REAL);
CREATE TABLE IF NOT EXISTS decisions(id TEXT PRIMARY KEY,delivery_id TEXT,member_id TEXT,summary TEXT,checker TEXT,status TEXT,ts REAL);
CREATE TABLE IF NOT EXISTS deleted_members(id TEXT PRIMARY KEY,name TEXT,deleted_at REAL);
CREATE TABLE IF NOT EXISTS native_meta(key TEXT PRIMARY KEY,value TEXT);
""";

    public string SchemaInfo => SchemaSql.Length.ToString();
}
