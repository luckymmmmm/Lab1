using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using LanChat.Contracts;

namespace LanChat.Client;

public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>Елемент списку чатів. Оновлюється «на місці», тому виділення й прокручування не скидаються.</summary>
public sealed class ChatItem : ObservableObject
{
    private string _name = "";
    private string? _lastMessage;
    private DateTime? _lastMessageAt;
    private bool _isPinned;
    private ImageSource? _avatar;

    public ChatItem(ChatSummary summary)
    {
        ChatId = summary.ChatId;
        Apply(summary);
    }

    public Guid ChatId { get; }
    public Guid PeerUserId { get; private set; }
    public string? AvatarKey { get; private set; }

    public string Name { get => _name; private set { _name = value; OnPropertyChanged(); OnPropertyChanged(nameof(Initial)); } }
    public string? LastMessage { get => _lastMessage; private set { _lastMessage = value; OnPropertyChanged(); } }
    public bool IsPinned { get => _isPinned; private set { _isPinned = value; OnPropertyChanged(); } }
    public ImageSource? Avatar { get => _avatar; set { _avatar = value; OnPropertyChanged(); } }

    public DateTime? LastMessageAt
    {
        get => _lastMessageAt;
        private set { _lastMessageAt = value; OnPropertyChanged(); OnPropertyChanged(nameof(SortTime)); OnPropertyChanged(nameof(TimeText)); }
    }

    public bool IsGeneral => ChatId == WellKnown.GeneralChatId;
    public bool IsGroup { get; private set; }
    public Guid? OwnerId { get; private set; }
    public string? OwnerName { get; private set; }
    public int MemberCount { get; private set; }
    public DateTime SortTime => _lastMessageAt ?? DateTime.MinValue;
    public string Initial => IsGeneral ? "#" : Name.Length > 0 ? Name[..1].ToUpperInvariant() : "•";

    public string TimeText
    {
        get
        {
            if (_lastMessageAt is not { } time) return "";
            var local = time.ToLocalTime();
            return local.Date == DateTime.Today ? local.ToString("HH:mm") : local.ToString("dd.MM");
        }
    }

    /// <summary>Застосовує нові дані з сервера. Повертає true, якщо фото співрозмовника треба (пере)завантажити.</summary>
    public bool Apply(ChatSummary summary)
    {
        var avatarChanged = AvatarKey != summary.AvatarKey || PeerUserId != summary.PeerUserId;
        PeerUserId = summary.PeerUserId;
        AvatarKey = summary.AvatarKey;
        Name = summary.DisplayName;
        LastMessage = summary.LastMessage;
        LastMessageAt = summary.LastMessageAt;
        IsPinned = summary.IsPinned;
        IsGroup = summary.IsGroup;
        OwnerId = summary.OwnerId;
        OwnerName = summary.OwnerName;
        MemberCount = summary.MemberCount;
        OnPropertyChanged(nameof(IsGroup));
        return avatarChanged;
    }
}

public sealed class MessageViewModel
{
    public MessageViewModel(MessageDto dto, Guid? currentUserId)
    {
        Dto = dto;
        IsOwn = dto.SenderId == currentUserId;
        TimeText = dto.SentAt.ToLocalTime().ToString("HH:mm");
    }

    public MessageDto Dto { get; }
    public Guid MessageId => Dto.MessageId;
    public bool IsOwn { get; }
    public string SenderName => Dto.SenderName;
    public string Text => Dto.Text;
    public string TimeText { get; }
    public string? AttachmentName => Dto.AttachmentName;
    public Guid? AttachmentId => Dto.AttachmentId;
    public bool HasAttachment => AttachmentId is not null;
    public bool HasText => !HasAttachment && !string.IsNullOrWhiteSpace(Text);
}

public sealed record JsonElementResponse(bool Ok);

// ---------- Нотатки ----------

public sealed class NoteRecord
{
    public Guid Id { get; set; }
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
    public DateTime UpdatedAt { get; set; }
}

/// <summary>Особиста нотатка. Зберігається локально на цьому ПК, на сервер не передається.</summary>
public sealed class NoteItem : ObservableObject
{
    private string _title;
    private string _body;
    private DateTime _updatedAt;

    public NoteItem(NoteRecord record)
    {
        Id = record.Id;
        _title = record.Title;
        _body = record.Body;
        _updatedAt = record.UpdatedAt;
    }

    public static NoteItem CreateNew() => new(new NoteRecord { Id = Guid.NewGuid(), UpdatedAt = DateTime.UtcNow });

    public Guid Id { get; }
    public string Title { get => _title; set { _title = value; Touch(); } }
    public string Body { get => _body; set { _body = value; Touch(); } }
    public DateTime UpdatedAt { get => _updatedAt; set { _updatedAt = value; Touch(); } }

    public bool IsEmpty => string.IsNullOrWhiteSpace(_title) && string.IsNullOrWhiteSpace(_body);

    public string DisplayTitle
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(_title)) return _title.Trim();
            var line = FirstLine(_body);
            return line.Length > 0 ? line : "Нова нотатка";
        }
    }

    public string Preview
    {
        get
        {
            var source = string.IsNullOrWhiteSpace(_title) ? SkipFirstLine(_body) : _body;
            var line = FirstLine(source);
            return line.Length > 0 ? line : "Без тексту";
        }
    }

    public string TimeText
    {
        get
        {
            var local = _updatedAt.ToLocalTime();
            return local.Date == DateTime.Today ? $"Сьогодні, {local:HH:mm}" : local.ToString("dd.MM.yyyy HH:mm");
        }
    }

    public NoteRecord ToRecord() => new() { Id = Id, Title = _title, Body = _body, UpdatedAt = _updatedAt };

    private void Touch()
    {
        OnPropertyChanged(nameof(Title)); OnPropertyChanged(nameof(Body)); OnPropertyChanged(nameof(UpdatedAt));
        OnPropertyChanged(nameof(DisplayTitle)); OnPropertyChanged(nameof(Preview)); OnPropertyChanged(nameof(TimeText));
    }

    private static string FirstLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";

    private static string SkipFirstLine(string text)
    {
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lines.Length > 1 ? string.Join("\n", lines.Skip(1)) : "";
    }
}

public static class NoteStorage
{
    private static string FileFor(Guid userId) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LanChat", "notes", $"{userId:N}.json");

    public static List<NoteRecord> Load(Guid userId)
    {
        try
        {
            var path = FileFor(userId);
            if (!File.Exists(path)) return [];
            return JsonSerializer.Deserialize<List<NoteRecord>>(File.ReadAllText(path)) ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }

    /// <summary>Записує нотатки через тимчасовий файл, щоб збій посеред запису не пошкодив дані.</summary>
    public static void Save(Guid userId, IEnumerable<NoteRecord> notes)
    {
        var path = FileFor(userId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(notes.ToList(), new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temp, path, overwrite: true);
    }
}
