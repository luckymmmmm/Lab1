using Microsoft.EntityFrameworkCore;

namespace LanChat.Server;

public sealed class ChatDbContext(DbContextOptions<ChatDbContext> options) : DbContext(options)
{
    public DbSet<UserEntity> Users => Set<UserEntity>();
    public DbSet<ChatEntity> Chats => Set<ChatEntity>();
    public DbSet<ChatMemberEntity> ChatMembers => Set<ChatMemberEntity>();
    public DbSet<MessageEntity> Messages => Set<MessageEntity>();
    public DbSet<AttachmentEntity> Attachments => Set<AttachmentEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<UserEntity>().HasIndex(x => x.UserName).IsUnique();
        modelBuilder.Entity<UserEntity>().Property(x => x.UserName).HasMaxLength(32);
        modelBuilder.Entity<UserEntity>().Property(x => x.DisplayName).HasMaxLength(64);
        modelBuilder.Entity<UserEntity>().Property(x => x.PasswordHash).HasMaxLength(256);
        modelBuilder.Entity<UserEntity>().Property(x => x.PasswordSalt).HasMaxLength(128);
        modelBuilder.Entity<ChatEntity>().Property(x => x.Name).HasMaxLength(64);
        modelBuilder.Entity<ChatMemberEntity>().HasKey(x => new { x.ChatId, x.UserId });
        modelBuilder.Entity<ChatMemberEntity>().HasOne(x => x.Chat).WithMany(x => x.Members).HasForeignKey(x => x.ChatId);
        modelBuilder.Entity<ChatMemberEntity>().HasOne(x => x.User).WithMany(x => x.ChatMemberships).HasForeignKey(x => x.UserId);
        modelBuilder.Entity<MessageEntity>().HasOne(x => x.Chat).WithMany(x => x.Messages).HasForeignKey(x => x.ChatId);
        modelBuilder.Entity<MessageEntity>().HasOne(x => x.Sender).WithMany().HasForeignKey(x => x.SenderId).OnDelete(DeleteBehavior.NoAction);
        modelBuilder.Entity<AttachmentEntity>().HasOne(x => x.Message).WithMany(x => x.Attachments).HasForeignKey(x => x.MessageId);
    }
}

public sealed class UserEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string UserName { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public byte[] PasswordHash { get; set; } = [];
    public byte[] PasswordSalt { get; set; } = [];
    public string? AvatarKey { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public List<ChatMemberEntity> ChatMemberships { get; set; } = [];
}

public sealed class ChatEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    /// <summary>true — група, створена користувачем; Name — її назва, OwnerId — творець (лише він може видалити групу).</summary>
    public bool IsGroup { get; set; }
    public string? Name { get; set; }
    public Guid? OwnerId { get; set; }
    public List<ChatMemberEntity> Members { get; set; } = [];
    public List<MessageEntity> Messages { get; set; } = [];
}

public sealed class ChatMemberEntity
{
    public Guid ChatId { get; set; }
    public ChatEntity Chat { get; set; } = null!;
    public Guid UserId { get; set; }
    public UserEntity User { get; set; } = null!;
    public bool IsPinned { get; set; }
    public DateTime JoinedAt { get; set; } = DateTime.UtcNow;
}

public sealed class MessageEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ChatId { get; set; }
    public ChatEntity Chat { get; set; } = null!;
    public Guid SenderId { get; set; }
    public UserEntity Sender { get; set; } = null!;
    public string Text { get; set; } = "";
    public DateTime SentAt { get; set; } = DateTime.UtcNow;
    public List<AttachmentEntity> Attachments { get; set; } = [];
}

public sealed class AttachmentEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid MessageId { get; set; }
    public MessageEntity Message { get; set; } = null!;
    public string StorageKey { get; set; } = "";
    public string OriginalName { get; set; } = "";
    public string ContentType { get; set; } = "application/octet-stream";
    public long SizeBytes { get; set; }
}
