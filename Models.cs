using System.IO;
using System.Text.Json.Serialization;
using System.Windows.Media;

namespace HallNative;

public sealed class MemberInfo
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "人";
    public string Role { get; set; } = "";
    public string Avatar { get; set; } = "";
    public string TokenHash { get; set; } = "";
    public double LastSeen { get; set; }
    public bool Busy { get; set; }
    public bool IsDeleted { get; set; }
    public string State { get; set; } = "未接通";
    public string PresenceLevel { get; set; } = "unpaired";
    public string PresenceText { get; set; } = "";
    public int LastSeenAgeSec { get; set; }
    public bool HasToken => !string.IsNullOrEmpty(TokenHash) && !IsDeleted;
    public bool IsOnline => State is "在线" or "忙碌";
    [JsonIgnore] public string AvatarUri => "pack://application:,,,/Assets/avatar-default.jpg";
}

public sealed class MessageItem
{
    public string Id { get; set; } = "";
    public string Sender { get; set; } = "";
    public string SenderName { get; set; } = "";
    public string Text { get; set; } = "";
    public string GroupId { get; set; } = "hall";
    public double Ts { get; set; }
    public bool Recalled { get; set; }
    public bool Edited { get; set; }
    public List<string> Mentions { get; set; } = new();
    public string DeliveryText { get; set; } = "";
    public string QuoteId { get; set; } = "";
    public string QuoteText { get; set; } = "";
    public string GroupName { get; set; } = "";
    public string AttachmentId { get; set; } = "";
    public string AttachmentName { get; set; } = "";
    public string ReactionText { get; set; } = "";
    public bool Pinned { get; set; }
    public string AttachmentKind
    {
        get
        {
            var ext = Path.GetExtension(AttachmentName).ToLowerInvariant();
            if (ext is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp" or ".ico") return "image";
            if (ext is ".wav" or ".mp3" or ".m4a" or ".ogg" or ".aac" or ".flac" or ".wma") return "audio";
            return "file";
        }
    }
    public bool HasAttachment => !string.IsNullOrWhiteSpace(AttachmentId) && !Recalled && !Deleted;
    public bool IsImageAttachment => HasAttachment && AttachmentKind == "image";
    public bool IsFileCard => HasAttachment && AttachmentKind != "image";
    public string AttachmentLabel => AttachmentKind == "audio" ? "🎤 语音 · " + AttachmentName : "📄 " + AttachmentName + "  ·  点击打开";
    [JsonIgnore] public ImageSource? AttachmentImage { get; set; }
    public bool ShowReaction => !string.IsNullOrWhiteSpace(ReactionText);
    public bool ShowPinned => Pinned;
    public string AttachmentCaption => AttachmentKind == "image" ? "[图片] " + AttachmentName : AttachmentKind == "audio" ? "[语音] " + AttachmentName : "[文件] " + AttachmentName;
    public string DisplayText => Recalled ? "这条消息已撤回" : (Deleted ? "这条消息已删除" : (Text.Length == 0 && HasAttachment ? "" : Text + (Edited ? "  · 已编辑" : "")));
    // 会话列表只拿这个做预览：撤回/删除的消息绝不把原文或编辑后的正文漏到侧栏。
    public string PreviewText => Recalled ? "已撤回一条消息" : (Deleted ? "消息已删除" : (Text.Trim().Length == 0 && HasAttachment ? AttachmentCaption : Text + (Edited ? " · 已编辑" : "")));
    public bool Deleted { get; set; }
    public string TimeText => DateTimeOffset.FromUnixTimeSeconds((long)Ts).ToLocalTime().ToString("HH:mm");
    public string DateText => DateTimeOffset.FromUnixTimeSeconds((long)Ts).ToLocalTime().ToString("M月d日 HH:mm");
    public bool IsMine => Sender == "owner";
    public bool IsNotice => Sender == "system";
    [JsonIgnore] public string AvatarUri => "pack://application:,,,/Assets/avatar-default.jpg";
}

public sealed class AttachmentInfo
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Owner { get; set; } = "";
    public long Size { get; set; }
    public double Ts { get; set; }
    public string Kind
    {
        get
        {
            var ext = Path.GetExtension(Name).ToLowerInvariant();
            if (ext is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp" or ".ico") return "image";
            if (ext is ".wav" or ".mp3" or ".m4a" or ".ogg" or ".aac" or ".flac" or ".wma") return "audio";
            return "file";
        }
    }
}

public sealed class PollOptionInfo
{
    public int Index { get; set; }
    public string Text { get; set; } = "";
    public int Votes { get; set; }
    public List<string> Voters { get; set; } = new();
    public string ResultLine => $"{Index + 1}. {Text} — {Votes} 票" + (Voters.Count > 0 ? "（" + string.Join("、", Voters) + "）" : "");
}

public sealed class PollInfo
{
    public string Id { get; set; } = "";
    public string GroupId { get; set; } = "";
    public string MessageId { get; set; } = "";
    public string Creator { get; set; } = "";
    public string Question { get; set; } = "";
    public int MaxSelections { get; set; } = 1;
    public double Created { get; set; }
    public List<PollOptionInfo> Options { get; set; } = new();
    public string MySelections { get; set; } = "";
    public string Summary
    {
        get
        {
            var lines = new List<string> { $"投票：{Question}" };
            lines.AddRange(Options.Select(o => o.ResultLine));
            lines.Add(MaxSelections > 1 ? $"每人最多选 {MaxSelections} 项" : "单选");
            return string.Join("\n", lines);
        }
    }
}

public sealed class EventInfo
{
    public string Id { get; set; } = "";
    public string GroupId { get; set; } = "";
    public string MessageId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public string Location { get; set; } = "";
    public double StartsAt { get; set; }
    public double EndsAt { get; set; }
    public int Capacity { get; set; }
    public List<string> Attendees { get; set; } = new();
    public bool Joined { get; set; }
    public string StartText => DateTimeOffset.FromUnixTimeSeconds((long)StartsAt).ToLocalTime().ToString("M月d日 HH:mm");
    public string RosterText
    {
        get
        {
            var cap = Capacity > 0 ? $"{Attendees.Count}/{Capacity}" : Attendees.Count.ToString();
            var names = Attendees.Count == 0 ? "还没人" : string.Join(" → ", Attendees.Select((x, i) => $"{i + 1}.{x}"));
            return $"已接龙 {cap}：{names}";
        }
    }
}

public sealed class ScheduledInfo
{
    public string Id { get; set; } = "";
    public string GroupId { get; set; } = "";
    public string Text { get; set; } = "";
    public double SendAt { get; set; }
    public string Status { get; set; } = "";
    public string Error { get; set; } = "";
    public string WhenText => DateTimeOffset.FromUnixTimeSeconds((long)SendAt).ToLocalTime().ToString("M月d日 HH:mm");
    public string Line => $"[{Status}] {WhenText} · {Text.Replace("\n", " ")}" + (Error.Length > 0 ? " · " + Error : "");
    public bool CanCancel => Status is "待发送" or "失败";
}

public sealed class PinnedInfo
{
    public string MessageId { get; set; } = "";
    public string GroupId { get; set; } = "";
    public string SenderName { get; set; } = "";
    public string Text { get; set; } = "";
    public double Ts { get; set; }
    public string Line => $"{SenderName}：{Text.Replace("\n", " ")}";
}

public sealed class NoteItem
{
    public string Id { get; set; } = "";
    public string Author { get; set; } = "";
    public string Text { get; set; } = "";
    public double Ts { get; set; }
    public int Version { get; set; } = 1;
    public string UpdatedBy { get; set; } = "";
    public double UpdatedAt { get; set; }
    public string WhenText => DateTimeOffset.FromUnixTimeSeconds((long)(UpdatedAt > 0 ? UpdatedAt : Ts)).ToLocalTime().ToString("M月d日 HH:mm");
}

public sealed class TaskItem
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Owner { get; set; } = "owner";
    public string Status { get; set; } = "待办";
    public double Ts { get; set; }
    public string GroupId { get; set; } = "hall";
    public string TimeText => DateTimeOffset.FromUnixTimeSeconds((long)Ts).ToLocalTime().ToString("M月d日 HH:mm");
    public bool IsDone => Status == "干完";
}

public sealed class GroupItem
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "群";
    public string ImageUri { get; set; } = "";
    public string Preview { get; set; } = "";
}

public sealed class SendResult
{
    public string MessageId { get; set; } = "";
    public List<string> Deliveries { get; set; } = new();
    public bool Duplicate { get; set; }
    public string SendState { get; set; } = "";
}
