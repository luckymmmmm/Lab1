using System.Text.Json;

namespace LanChat.Contracts;

public sealed record Packet(string Id, string Type, JsonElement Payload)
{
    public static Packet Create<T>(string type, T payload, string? id = null) =>
        new(id ?? Guid.NewGuid().ToString("N"), type, JsonSerializer.SerializeToElement(payload, JsonDefaults.Options));

    public T? Read<T>() => Payload.Deserialize<T>(JsonDefaults.Options);
}

public static class JsonDefaults
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };
}

/// <summary>Спільна кімната «Всі повідомлення» (як на рисунку 1 завдання): її бачать усі користувачі.</summary>
public static class WellKnown
{
    public static readonly Guid GeneralChatId = new("6c616e63-6861-7400-0000-000000000001");
    public const string GeneralChatName = "Всі повідомлення";
}

public sealed record AuthRequest(string UserName, string Password);
public sealed record AuthResponse(bool Success, string Message, Guid? UserId = null, string? DisplayName = null);
public sealed record ChatSummary(Guid ChatId, string DisplayName, string? AvatarKey, string? LastMessage, DateTime? LastMessageAt, bool IsPinned, Guid PeerUserId = default,
    bool IsGroup = false, Guid? OwnerId = null, int MemberCount = 0, string? OwnerName = null);
public sealed record ChatListRequest;
public sealed record ChatListResponse(IReadOnlyList<ChatSummary> Chats);
public sealed record StartChatRequest(string UserName);
public sealed record StartChatResponse(bool Success, string Message, Guid? ChatId = null, string? DisplayName = null);
public sealed record PinChatRequest(Guid ChatId, bool IsPinned);
public sealed record HistoryRequest(Guid ChatId);
public sealed record HistoryResponse(IReadOnlyList<MessageDto> Messages);
public sealed record SendMessageRequest(Guid ChatId, string Text);
public sealed record MessageDto(Guid MessageId, Guid ChatId, Guid SenderId, string SenderName, string Text, DateTime SentAt,
    Guid? AttachmentId = null, string? AttachmentName = null, string? AttachmentContentType = null);
public sealed record SendAttachmentRequest(Guid ChatId, string FileName, string ContentType, byte[] Content);
public sealed record AttachmentDownloadRequest(Guid AttachmentId);
public sealed record AttachmentDownloadResponse(string FileName, string ContentType, byte[] Content);
public sealed record SetAvatarRequest(string FileName, string ContentType, byte[] Content);
public sealed record AvatarResponse(string FileName, string ContentType, byte[] Content);
public sealed record GetAvatarRequest(Guid? UserId = null);
// Пошук користувачів і групи
public sealed record SearchUsersRequest(string Query);
public sealed record UserSummary(Guid UserId, string UserName);
public sealed record SearchUsersResponse(IReadOnlyList<UserSummary> Users);
public sealed record CreateGroupRequest(string Name);
public sealed record SearchGroupsRequest(string Query);
public sealed record GroupSummary(Guid ChatId, string Name, string OwnerName, int MemberCount, bool IsMember, bool IsOwner);
public sealed record SearchGroupsResponse(IReadOnlyList<GroupSummary> Groups);
public sealed record JoinGroupRequest(Guid ChatId);
public sealed record LeaveGroupRequest(Guid ChatId);
public sealed record DeleteGroupRequest(Guid ChatId);
public sealed record GroupActionResponse(bool Success, string Message, Guid? ChatId = null);
public sealed record ServerError(string Message);
