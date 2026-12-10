using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using LanChat.Contracts;
using Microsoft.EntityFrameworkCore;

namespace LanChat.Server;

/// <summary>
/// TCP-сервер чату. Може працювати як окремий консольний процес (Program.cs)
/// або всередині клієнта — кнопка «Створити сервер».
/// </summary>
public sealed class ChatServer : IAsyncDisposable
{
    public const string DefaultConnectionString =
        "Server=(localdb)\\MSSQLLocalDB;Database=LanChatDb;Trusted_Connection=True;MultipleActiveResultSets=true;TrustServerCertificate=True";

    private readonly ConcurrentDictionary<Guid, ClientSession> _sessions = new();
    private readonly ConcurrentDictionary<ClientSession, byte> _connections = new();
    private readonly DbContextOptions<ChatDbContext> _options;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;

    public ChatServer(int port, string? connectionString = null)
    {
        Port = port;
        _options = new DbContextOptionsBuilder<ChatDbContext>().UseSqlServer(connectionString ?? DefaultConnectionString).Options;
    }

    public int Port { get; }
    public bool IsRunning => _listener is not null;
    public event Action<string>? Log;

    /// <summary>IPv4-адреси цього ПК, за якими до сервера можуть підключитися інші комп’ютери.</summary>
    public static IReadOnlyList<string> GetLocalAddresses()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                .Select(a => a.Address.ToString())
                .Distinct()
                .ToList();
        }
        catch (NetworkInformationException) { return []; }
    }

    /// <summary>Створює БД (за потреби) і починає слухати TCP-порт. SocketException — якщо порт зайнятий.</summary>
    public async Task StartAsync()
    {
        if (_listener is not null) return;
        await using (var db = new ChatDbContext(_options))
        {
            await db.Database.EnsureCreatedAsync();
            await UpgradeSchemaAsync(db);
            await EnsureGeneralChatAsync(db);
        }
        var listener = new TcpListener(IPAddress.Any, Port);
        listener.Start();
        _listener = listener;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _acceptLoop = Task.Run(() => AcceptLoopAsync(listener, token));
        Write($"LanChat server is listening on port {Port}.");
    }

    public async ValueTask DisposeAsync()
    {
        var listener = _listener;
        if (listener is null) return;
        _listener = null;
        _cts?.Cancel();
        try { listener.Stop(); } catch (SocketException) { }
        foreach (var connection in _connections.Keys) connection.Dispose();
        if (_acceptLoop is not null)
        {
            try { await _acceptLoop.ConfigureAwait(false); } catch (Exception) { }
        }
        _cts?.Dispose();
        Write("LanChat server stopped.");
    }

    /// <summary>
    /// EnsureCreated не змінює вже існуючу БД, тому колонки для груп додаємо вручну (команди ідемпотентні).
    /// Це дозволяє користуватися старою базою LanChatDb без її перестворення.
    /// </summary>
    private static async Task UpgradeSchemaAsync(ChatDbContext db)
    {
        await db.Database.ExecuteSqlRawAsync("IF COL_LENGTH('Chats', 'Name') IS NULL ALTER TABLE Chats ADD Name nvarchar(64) NULL");
        await db.Database.ExecuteSqlRawAsync("IF COL_LENGTH('Chats', 'OwnerId') IS NULL ALTER TABLE Chats ADD OwnerId uniqueidentifier NULL");
        await db.Database.ExecuteSqlRawAsync("IF COL_LENGTH('Chats', 'IsGroup') IS NULL ALTER TABLE Chats ADD IsGroup bit NOT NULL CONSTRAINT DF_Chats_IsGroup DEFAULT 0");
    }

    /// <summary>Створює спільну кімнату, якщо її ще немає (ідентифікатор фіксований, схема БД не змінюється).</summary>
    private static async Task EnsureGeneralChatAsync(ChatDbContext db)
    {
        if (await db.Chats.AnyAsync(c => c.Id == WellKnown.GeneralChatId)) return;
        db.Chats.Add(new ChatEntity { Id = WellKnown.GeneralChatId });
        await db.SaveChangesAsync();
    }

    private void Write(string message) => Log?.Invoke(message);

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(ct); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException ex)
            {
                if (ct.IsCancellationRequested) break;
                Write($"Accept failed: {ex.Message}");
                await Task.Delay(200, CancellationToken.None);
                continue;
            }
            _ = Task.Run(() => HandleClientAsync(client));
        }
    }

    private async Task HandleClientAsync(TcpClient tcpClient)
    {
        tcpClient.NoDelay = true;
        var session = new ClientSession(tcpClient);
        _connections[session] = 0;
        try
        {
            while (await Framing.ReadAsync(session.Stream, session.Cancellation.Token) is { } packet)
            {
                try { await DispatchAsync(session, packet); }
                catch (Exception ex) when (!session.Cancellation.IsCancellationRequested)
                {
                    Write($"Request {packet.Type} failed: {ex.Message}");
                    await TrySendAsync(session, Packet.Create("Error", new ServerError("Не вдалося обробити запит."), packet.Id));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or InvalidDataException
                                       or ObjectDisposedException or System.Text.Json.JsonException)
        {
            Write($"Client disconnected ({ex.GetType().Name}): {ex.Message}");
        }
        finally
        {
            _connections.TryRemove(session, out _);
            if (session.UserId is Guid userId && _sessions.TryGetValue(userId, out var current) && ReferenceEquals(current, session))
                _sessions.TryRemove(userId, out _);
            session.Dispose();
        }
    }

    private async Task DispatchAsync(ClientSession session, Packet packet)
    {
        switch (packet.Type)
        {
            case "Register": case "Login": await AuthenticateAsync(session, packet); break;
            case "StartChat": await StartChatAsync(session, packet); break;
            case "ListChats": await ListChatsAsync(session, packet); break;
            case "History": await HistoryAsync(session, packet); break;
            case "SendMessage": await SendMessageAsync(session, packet); break;
            case "SendAttachment": await SendAttachmentAsync(session, packet); break;
            case "DownloadAttachment": await DownloadAttachmentAsync(session, packet); break;
            case "SetAvatar": await SetAvatarAsync(session, packet); break;
            case "GetAvatar": await GetAvatarAsync(session, packet); break;
            case "PinChat": await PinChatAsync(session, packet); break;
            case "SearchUsers": await SearchUsersAsync(session, packet); break;
            case "CreateGroup": await CreateGroupAsync(session, packet); break;
            case "SearchGroups": await SearchGroupsAsync(session, packet); break;
            case "JoinGroup": await JoinGroupAsync(session, packet); break;
            case "LeaveGroup": await LeaveGroupAsync(session, packet); break;
            case "DeleteGroup": await DeleteGroupAsync(session, packet); break;
            default: await ErrorAsync(session, packet, "Невідомий тип запиту."); break;
        }
    }

    // ---------- helpers ----------

    private static Task ErrorAsync(ClientSession session, Packet packet, string message) =>
        TrySendAsync(session, Packet.Create("Error", new ServerError(message), packet.Id));

    private static async Task TrySendAsync(ClientSession target, Packet packet)
    {
        try { await target.SendAsync(packet); }
        catch (Exception) { /* отримувач відключився — це не помилка відправника */ }
    }

    private async Task BroadcastAsync(IEnumerable<Guid> userIds, Packet packet)
    {
        foreach (var id in userIds)
            if (_sessions.TryGetValue(id, out var recipient)) await TrySendAsync(recipient, packet);
    }

    private async Task<bool> RequireUserAsync(ClientSession session, Packet packet)
    {
        if (session.UserId is not null) return true;
        await ErrorAsync(session, packet, "Спочатку потрібно увійти.");
        return false;
    }

    private static byte[] HashPassword(string password, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(password, salt, 310_000, HashAlgorithmName.SHA256, 32);

    // ---------- auth ----------

    private async Task AuthenticateAsync(ClientSession session, Packet packet)
    {
        var request = packet.Read<AuthRequest>();
        var userName = (request?.UserName ?? "").Trim();
        var password = request?.Password ?? "";
        if (userName.Length is < 3 or > 32 || password.Length is < 8 or > 128)
        {
            await TrySendAsync(session, Packet.Create("AuthResult", new AuthResponse(false, "Логін має містити 3–32 символи, пароль — 8–128."), packet.Id));
            return;
        }
        await using var db = new ChatDbContext(_options);
        UserEntity? user;
        if (packet.Type == "Register")
        {
            if (await db.Users.AnyAsync(x => x.UserName == userName))
            {
                await TrySendAsync(session, Packet.Create("AuthResult", new AuthResponse(false, "Цей логін уже зайнятий."), packet.Id));
                return;
            }
            var salt = RandomNumberGenerator.GetBytes(16);
            user = new UserEntity { UserName = userName, DisplayName = userName, PasswordSalt = salt, PasswordHash = HashPassword(password, salt) };
            db.Users.Add(user);
            await db.SaveChangesAsync();
        }
        else
        {
            user = await db.Users.SingleOrDefaultAsync(x => x.UserName == userName);
            if (user is null || !CryptographicOperations.FixedTimeEquals(user.PasswordHash, HashPassword(password, user.PasswordSalt)))
            {
                await TrySendAsync(session, Packet.Create("AuthResult", new AuthResponse(false, "Неправильний логін або пароль."), packet.Id));
                return;
            }
        }
        // Кожен користувач автоматично стає учасником спільної кімнати (і новий, і той, що вже був у БД).
        if (!await db.ChatMembers.AnyAsync(m => m.ChatId == WellKnown.GeneralChatId && m.UserId == user.Id))
        {
            db.ChatMembers.Add(new ChatMemberEntity { ChatId = WellKnown.GeneralChatId, UserId = user.Id });
            await db.SaveChangesAsync();
        }
        if (_sessions.TryGetValue(user.Id, out var previous) && !ReferenceEquals(previous, session)) previous.Dispose();
        session.UserId = user.Id;
        session.DisplayName = user.DisplayName;
        _sessions[user.Id] = session;
        await session.SendAsync(Packet.Create("AuthResult", new AuthResponse(true, "Вхід успішний.", user.Id, user.DisplayName), packet.Id));
    }

    // ---------- chats ----------

    private async Task StartChatAsync(ClientSession session, Packet packet)
    {
        if (!await RequireUserAsync(session, packet)) return;
        var request = packet.Read<StartChatRequest>();
        if (request is null || string.IsNullOrWhiteSpace(request.UserName))
        {
            await TrySendAsync(session, Packet.Create("StartChatResult", new StartChatResponse(false, "Вкажіть логін користувача."), packet.Id));
            return;
        }
        await using var db = new ChatDbContext(_options);
        var peerName = request.UserName.Trim();
        var peer = await db.Users.SingleOrDefaultAsync(x => x.UserName == peerName);
        if (peer is null || peer.Id == session.UserId)
        {
            await TrySendAsync(session, Packet.Create("StartChatResult", new StartChatResponse(false, "Користувача не знайдено."), packet.Id));
            return;
        }
        var chat = await db.Chats
            .Where(c => !c.IsGroup && c.Id != WellKnown.GeneralChatId && c.Members.Count == 2 && c.Members.Any(m => m.UserId == session.UserId) && c.Members.Any(m => m.UserId == peer.Id))
            .FirstOrDefaultAsync();
        if (chat is null)
        {
            chat = new ChatEntity();
            db.Chats.Add(chat);
            db.ChatMembers.AddRange(
                new ChatMemberEntity { Chat = chat, UserId = session.UserId!.Value },
                new ChatMemberEntity { Chat = chat, UserId = peer.Id });
            await db.SaveChangesAsync();
        }
        await TrySendAsync(session, Packet.Create("StartChatResult", new StartChatResponse(true, "Чат готовий.", chat.Id, peer.DisplayName), packet.Id));
        await SendChatListToUserAsync(session.UserId!.Value);
        await SendChatListToUserAsync(peer.Id);
    }

    private async Task<List<ChatSummary>> LoadChatsAsync(Guid userId)
    {
        await using var db = new ChatDbContext(_options);
        var members = await db.ChatMembers
            .Include(x => x.Chat).ThenInclude(x => x.Members).ThenInclude(x => x.User)
            .Where(x => x.UserId == userId).ToListAsync();
        var chats = new List<ChatSummary>();
        foreach (var member in members)
        {
            var last = await db.Messages.Where(m => m.ChatId == member.ChatId).OrderByDescending(m => m.SentAt).FirstOrDefaultAsync();
            if (member.ChatId == WellKnown.GeneralChatId)
            {
                chats.Add(new ChatSummary(member.ChatId, WellKnown.GeneralChatName, null, last?.Text, last?.SentAt, member.IsPinned, Guid.Empty));
                continue;
            }
            var chatEntity = member.Chat;
            if (chatEntity.IsGroup)
            {
                var ownerName = chatEntity.Members.FirstOrDefault(m => m.UserId == chatEntity.OwnerId)?.User.UserName;
                chats.Add(new ChatSummary(member.ChatId, chatEntity.Name ?? "Група", null, last?.Text, last?.SentAt, member.IsPinned, Guid.Empty,
                    true, chatEntity.OwnerId, chatEntity.Members.Count, ownerName));
                continue;
            }
            var peer = member.Chat.Members.FirstOrDefault(m => m.UserId != userId)?.User;
            chats.Add(new ChatSummary(member.ChatId, peer?.DisplayName ?? "Чат", peer?.AvatarKey, last?.Text, last?.SentAt, member.IsPinned, peer?.Id ?? Guid.Empty));
        }
        return chats.OrderByDescending(x => x.IsPinned).ThenByDescending(x => x.LastMessageAt).ToList();
    }

    private async Task ListChatsAsync(ClientSession session, Packet packet)
    {
        if (!await RequireUserAsync(session, packet)) return;
        await TrySendAsync(session, Packet.Create("ChatList", new ChatListResponse(await LoadChatsAsync(session.UserId!.Value)), packet.Id));
    }

    private async Task SendChatListToUserAsync(Guid userId)
    {
        if (_sessions.TryGetValue(userId, out var active))
            await TrySendAsync(active, Packet.Create("ChatListUpdated", new ChatListResponse(await LoadChatsAsync(userId))));
    }

    private async Task HistoryAsync(ClientSession session, Packet packet)
    {
        if (!await RequireUserAsync(session, packet)) return;
        var request = packet.Read<HistoryRequest>();
        if (request is null) { await ErrorAsync(session, packet, "Некоректний запит."); return; }
        await using var db = new ChatDbContext(_options);
        if (!await db.ChatMembers.AnyAsync(x => x.ChatId == request.ChatId && x.UserId == session.UserId))
        { await ErrorAsync(session, packet, "Немає доступу до цього чату."); return; }
        // Беремо ОСТАННІ 300 повідомлень (а не найстаріші) і повертаємо їх у хронологічному порядку.
        var messages = await db.Messages.Where(x => x.ChatId == request.ChatId)
            .OrderByDescending(x => x.SentAt).Take(300)
            .Select(x => new MessageDto(x.Id, x.ChatId, x.SenderId, x.Sender.DisplayName, x.Text, x.SentAt,
                x.Attachments.Select(a => (Guid?)a.Id).FirstOrDefault(),
                x.Attachments.Select(a => a.OriginalName).FirstOrDefault(),
                x.Attachments.Select(a => a.ContentType).FirstOrDefault()))
            .ToListAsync();
        messages.Reverse();
        await TrySendAsync(session, Packet.Create("HistoryResult", new HistoryResponse(messages), packet.Id));
    }

    private async Task SendMessageAsync(ClientSession session, Packet packet)
    {
        if (!await RequireUserAsync(session, packet)) return;
        var request = packet.Read<SendMessageRequest>();
        if (request is null || string.IsNullOrWhiteSpace(request.Text))
        { await ErrorAsync(session, packet, "Повідомлення порожнє."); return; }
        if (request.Text.Length > 4000)
        { await ErrorAsync(session, packet, "Повідомлення задовге (максимум 4000 символів)."); return; }
        await using var db = new ChatDbContext(_options);
        if (!await db.ChatMembers.AnyAsync(x => x.ChatId == request.ChatId && x.UserId == session.UserId))
        { await ErrorAsync(session, packet, "Немає доступу до цього чату."); return; }
        var entity = new MessageEntity { ChatId = request.ChatId, SenderId = session.UserId!.Value, Text = request.Text.Trim() };
        db.Messages.Add(entity);
        await db.SaveChangesAsync();
        var dto = new MessageDto(entity.Id, entity.ChatId, entity.SenderId, session.DisplayName, entity.Text, entity.SentAt);
        var members = await db.ChatMembers.Where(x => x.ChatId == entity.ChatId).Select(x => x.UserId).ToListAsync();
        await BroadcastAsync(members, Packet.Create("NewMessage", dto));
        await TrySendAsync(session, Packet.Create("Ack", new { ok = true }, packet.Id));
        foreach (var member in members) await SendChatListToUserAsync(member);
    }

    private async Task SendAttachmentAsync(ClientSession session, Packet packet)
    {
        if (!await RequireUserAsync(session, packet)) return;
        var request = packet.Read<SendAttachmentRequest>();
        if (request is null || request.Content is null || request.Content.Length is 0 or > 8 * 1024 * 1024 || !IsAllowedMedia(request.FileName ?? "", request.ContentType ?? ""))
        { await ErrorAsync(session, packet, "Файл не підтримується або перевищує ліміт 8 МБ."); return; }
        await using var db = new ChatDbContext(_options);
        if (!await db.ChatMembers.AnyAsync(x => x.ChatId == request.ChatId && x.UserId == session.UserId))
        { await ErrorAsync(session, packet, "Немає доступу до цього чату."); return; }
        var attachmentId = Guid.NewGuid();
        var storageKey = attachmentId.ToString("N");
        var folder = MediaFolder();
        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, storageKey), request.Content);
        var safeName = Path.GetFileName(request.FileName);
        if (safeName.Length > 120) safeName = safeName[^120..];
        var message = new MessageEntity { ChatId = request.ChatId, SenderId = session.UserId!.Value, Text = "📎 " + safeName };
        message.Attachments.Add(new AttachmentEntity { Id = attachmentId, StorageKey = storageKey, OriginalName = safeName, ContentType = request.ContentType!, SizeBytes = request.Content.Length });
        db.Messages.Add(message);
        await db.SaveChangesAsync();
        var dto = new MessageDto(message.Id, message.ChatId, message.SenderId, session.DisplayName, message.Text, message.SentAt, attachmentId, safeName, request.ContentType);
        var members = await db.ChatMembers.Where(x => x.ChatId == message.ChatId).Select(x => x.UserId).ToListAsync();
        await BroadcastAsync(members, Packet.Create("NewMessage", dto));
        await TrySendAsync(session, Packet.Create("Ack", new { ok = true }, packet.Id));
        foreach (var member in members) await SendChatListToUserAsync(member);
    }

    private async Task DownloadAttachmentAsync(ClientSession session, Packet packet)
    {
        if (!await RequireUserAsync(session, packet)) return;
        var request = packet.Read<AttachmentDownloadRequest>();
        if (request is null) { await ErrorAsync(session, packet, "Некоректний запит."); return; }
        await using var db = new ChatDbContext(_options);
        var attachment = await db.Attachments.Include(x => x.Message).SingleOrDefaultAsync(x => x.Id == request.AttachmentId);
        if (attachment is null || !await db.ChatMembers.AnyAsync(x => x.ChatId == attachment.Message.ChatId && x.UserId == session.UserId))
        { await ErrorAsync(session, packet, "Файл не знайдено або доступ заборонено."); return; }
        var path = Path.Combine(MediaFolder(), Path.GetFileName(attachment.StorageKey));
        if (!File.Exists(path)) { await ErrorAsync(session, packet, "Файл більше не доступний на сервері."); return; }
        var content = await File.ReadAllBytesAsync(path);
        await TrySendAsync(session, Packet.Create("AttachmentResult", new AttachmentDownloadResponse(attachment.OriginalName, attachment.ContentType, content), packet.Id));
    }

    // ---------- користувачі й групи ----------

    private static Task GroupResultAsync(ClientSession session, Packet packet, bool success, string message, Guid? chatId = null) =>
        TrySendAsync(session, Packet.Create("GroupResult", new GroupActionResponse(success, message, chatId), packet.Id));

    /// <summary>Розсилає всім учасникам чату оновлений список чатів (змінилась кількість учасників тощо).</summary>
    private async Task NotifyChatMembersAsync(Guid chatId)
    {
        await using var db = new ChatDbContext(_options);
        var memberIds = await db.ChatMembers.Where(m => m.ChatId == chatId).Select(m => m.UserId).ToListAsync();
        foreach (var id in memberIds) await SendChatListToUserAsync(id);
    }

    private async Task SearchUsersAsync(ClientSession session, Packet packet)
    {
        if (!await RequireUserAsync(session, packet)) return;
        var query = (packet.Read<SearchUsersRequest>()?.Query ?? "").Trim();
        if (query.Length > 32) query = query[..32];
        var userId = session.UserId!.Value;
        await using var db = new ChatDbContext(_options);
        var users = await db.Users.Where(u => u.Id != userId && u.UserName.Contains(query))
            .OrderBy(u => u.UserName).Take(20)
            .Select(u => new UserSummary(u.Id, u.UserName)).ToListAsync();
        await TrySendAsync(session, Packet.Create("UserSearchResult", new SearchUsersResponse(users), packet.Id));
    }

    private async Task CreateGroupAsync(ClientSession session, Packet packet)
    {
        if (!await RequireUserAsync(session, packet)) return;
        var name = (packet.Read<CreateGroupRequest>()?.Name ?? "").Trim();
        if (name.Length is < 3 or > 40) { await GroupResultAsync(session, packet, false, "Назва групи має містити від 3 до 40 символів."); return; }
        if (string.Equals(name, WellKnown.GeneralChatName, StringComparison.OrdinalIgnoreCase))
        { await GroupResultAsync(session, packet, false, "Ця назва зарезервована."); return; }
        var userId = session.UserId!.Value;
        await using var db = new ChatDbContext(_options);
        if (await db.Chats.AnyAsync(c => c.IsGroup && c.Name == name))
        { await GroupResultAsync(session, packet, false, "Група з такою назвою вже існує."); return; }
        var chat = new ChatEntity { IsGroup = true, Name = name, OwnerId = userId };
        db.Chats.Add(chat);
        db.ChatMembers.Add(new ChatMemberEntity { Chat = chat, UserId = userId });
        await db.SaveChangesAsync();
        await GroupResultAsync(session, packet, true, $"Групу «{name}» створено.", chat.Id);
        await SendChatListToUserAsync(userId);
    }

    private async Task SearchGroupsAsync(ClientSession session, Packet packet)
    {
        if (!await RequireUserAsync(session, packet)) return;
        var query = (packet.Read<SearchGroupsRequest>()?.Query ?? "").Trim();
        if (query.Length > 40) query = query[..40];
        var userId = session.UserId!.Value;
        await using var db = new ChatDbContext(_options);
        var rows = await db.Chats.Where(c => c.IsGroup && c.Name != null && c.Name.Contains(query))
            .OrderBy(c => c.Name).Take(30)
            .Select(c => new { c.Id, c.Name, c.OwnerId, Count = c.Members.Count, IsMember = c.Members.Any(m => m.UserId == userId) })
            .ToListAsync();
        var ownerIds = rows.Where(r => r.OwnerId != null).Select(r => r.OwnerId!.Value).Distinct().ToList();
        var owners = await db.Users.Where(u => ownerIds.Contains(u.Id)).Select(u => new { u.Id, u.UserName }).ToListAsync();
        var groups = rows.Select(r => new GroupSummary(r.Id, r.Name ?? "", owners.FirstOrDefault(o => o.Id == r.OwnerId)?.UserName ?? "—",
            r.Count, r.IsMember, r.OwnerId == userId)).ToList();
        await TrySendAsync(session, Packet.Create("GroupList", new SearchGroupsResponse(groups), packet.Id));
    }

    private async Task JoinGroupAsync(ClientSession session, Packet packet)
    {
        if (!await RequireUserAsync(session, packet)) return;
        var request = packet.Read<JoinGroupRequest>();
        if (request is null) { await GroupResultAsync(session, packet, false, "Некоректний запит."); return; }
        var chatId = request.ChatId;
        var userId = session.UserId!.Value;
        await using var db = new ChatDbContext(_options);
        var chat = await db.Chats.SingleOrDefaultAsync(c => c.Id == chatId && c.IsGroup);
        if (chat is null) { await GroupResultAsync(session, packet, false, "Групу не знайдено — можливо, її вже видалили."); return; }
        if (!await db.ChatMembers.AnyAsync(m => m.ChatId == chatId && m.UserId == userId))
        {
            db.ChatMembers.Add(new ChatMemberEntity { ChatId = chatId, UserId = userId });
            await db.SaveChangesAsync();
        }
        await GroupResultAsync(session, packet, true, $"Ви приєдналися до групи «{chat.Name}».", chatId);
        await NotifyChatMembersAsync(chatId);
    }

    private async Task LeaveGroupAsync(ClientSession session, Packet packet)
    {
        if (!await RequireUserAsync(session, packet)) return;
        var request = packet.Read<LeaveGroupRequest>();
        if (request is null) { await GroupResultAsync(session, packet, false, "Некоректний запит."); return; }
        var chatId = request.ChatId;
        var userId = session.UserId!.Value;
        await using var db = new ChatDbContext(_options);
        var chat = await db.Chats.SingleOrDefaultAsync(c => c.Id == chatId && c.IsGroup);
        if (chat is null) { await GroupResultAsync(session, packet, false, "Групу не знайдено."); return; }
        if (chat.OwnerId == userId)
        { await GroupResultAsync(session, packet, false, "Творець не може вийти з власної групи — її можна лише видалити."); return; }
        var member = await db.ChatMembers.SingleOrDefaultAsync(m => m.ChatId == chatId && m.UserId == userId);
        if (member is null) { await GroupResultAsync(session, packet, false, "Ви не є учасником цієї групи."); return; }
        db.ChatMembers.Remove(member);
        await db.SaveChangesAsync();
        await GroupResultAsync(session, packet, true, $"Ви вийшли з групи «{chat.Name}».");
        await SendChatListToUserAsync(userId);
        await NotifyChatMembersAsync(chatId);
    }

    /// <summary>Видаляє групу разом з повідомленнями та файлами. Дозволено лише творцю групи — перевірка на сервері.</summary>
    private async Task DeleteGroupAsync(ClientSession session, Packet packet)
    {
        if (!await RequireUserAsync(session, packet)) return;
        var request = packet.Read<DeleteGroupRequest>();
        if (request is null) { await GroupResultAsync(session, packet, false, "Некоректний запит."); return; }
        var chatId = request.ChatId;
        var userId = session.UserId!.Value;
        await using var db = new ChatDbContext(_options);
        var chat = await db.Chats.SingleOrDefaultAsync(c => c.Id == chatId && c.IsGroup);
        if (chat is null) { await GroupResultAsync(session, packet, false, "Групу не знайдено."); return; }
        if (chat.OwnerId != userId)
        { await GroupResultAsync(session, packet, false, "Видалити групу може лише її творець."); return; }

        var memberIds = await db.ChatMembers.Where(m => m.ChatId == chatId).Select(m => m.UserId).ToListAsync();
        var storageKeys = await db.Attachments.Where(a => a.Message.ChatId == chatId).Select(a => a.StorageKey).ToListAsync();
        db.Chats.Remove(chat); // повідомлення, вкладення й учасники видаляються каскадно
        await db.SaveChangesAsync();
        foreach (var key in storageKeys)
        {
            try { File.Delete(Path.Combine(MediaFolder(), Path.GetFileName(key))); } catch (IOException) { }
        }
        await GroupResultAsync(session, packet, true, $"Групу «{chat.Name}» видалено.");
        foreach (var id in memberIds) await SendChatListToUserAsync(id);
    }

    // ---------- avatars ----------

    private async Task SetAvatarAsync(ClientSession session, Packet packet)
    {
        if (!await RequireUserAsync(session, packet)) return;
        var request = packet.Read<SetAvatarRequest>();
        if (request is null || request.Content is null || request.Content.Length is 0 or > 5 * 1024 * 1024
            || !IsAllowedImage(request.FileName ?? "", request.ContentType ?? "") || !LooksLikeImage(request.Content))
        { await ErrorAsync(session, packet, "Аватар має бути зображенням (PNG, JPG або WEBP) до 5 МБ."); return; }

        var key = Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(MediaFolder());
        await File.WriteAllBytesAsync(Path.Combine(MediaFolder(), key), request.Content);

        await using var db = new ChatDbContext(_options);
        var userId = session.UserId!.Value;
        var user = await db.Users.SingleAsync(x => x.Id == userId);
        var oldKey = user.AvatarKey;
        user.AvatarKey = key;
        await db.SaveChangesAsync();
        if (!string.IsNullOrEmpty(oldKey))
        {
            try { File.Delete(Path.Combine(MediaFolder(), Path.GetFileName(oldKey))); } catch (IOException) { }
        }
        await TrySendAsync(session, Packet.Create("Ack", new { ok = true }, packet.Id));

        // Співрозмовники одразу отримують оновлений список чатів із новим AvatarKey і підтягують нове фото.
        var chatIds = await db.ChatMembers.Where(m => m.UserId == userId).Select(m => m.ChatId).ToListAsync();
        var peerIds = await db.ChatMembers.Where(m => chatIds.Contains(m.ChatId) && m.UserId != userId).Select(m => m.UserId).Distinct().ToListAsync();
        foreach (var peerId in peerIds) await SendChatListToUserAsync(peerId);
    }

    private async Task GetAvatarAsync(ClientSession session, Packet packet)
    {
        if (!await RequireUserAsync(session, packet)) return;
        await using var db = new ChatDbContext(_options);
        var request = packet.Read<GetAvatarRequest>();
        var targetUserId = request?.UserId ?? session.UserId!.Value;
        if (targetUserId != session.UserId &&
            !await db.ChatMembers.AnyAsync(m => m.UserId == session.UserId && db.ChatMembers.Any(p => p.ChatId == m.ChatId && p.UserId == targetUserId)))
        { await ErrorAsync(session, packet, "Немає доступу до цього профілю."); return; }
        var key = await db.Users.Where(x => x.Id == targetUserId).Select(x => x.AvatarKey).SingleOrDefaultAsync();
        var path = string.IsNullOrWhiteSpace(key) ? null : Path.Combine(MediaFolder(), Path.GetFileName(key));
        var result = path is not null && File.Exists(path)
            ? new AvatarResponse("avatar", "image/*", await File.ReadAllBytesAsync(path))
            : new AvatarResponse("", "", []);
        await TrySendAsync(session, Packet.Create("AvatarResult", result, packet.Id));
    }

    private async Task PinChatAsync(ClientSession session, Packet packet)
    {
        if (!await RequireUserAsync(session, packet)) return;
        var request = packet.Read<PinChatRequest>();
        if (request is null) { await ErrorAsync(session, packet, "Некоректний запит."); return; }
        await using var db = new ChatDbContext(_options);
        var member = await db.ChatMembers.SingleOrDefaultAsync(x => x.ChatId == request.ChatId && x.UserId == session.UserId);
        if (member is null) { await ErrorAsync(session, packet, "Чат не знайдено."); return; }
        member.IsPinned = request.IsPinned;
        await db.SaveChangesAsync();
        await TrySendAsync(session, Packet.Create("Ack", new { ok = true }, packet.Id));
        await SendChatListToUserAsync(session.UserId!.Value);
    }

    // ---------- validation ----------

    private static string MediaFolder() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LanChatServer", "Media");

    private static bool IsAllowedImage(string fileName, string contentType) =>
        new[] { ".png", ".jpg", ".jpeg", ".webp" }.Contains(Path.GetExtension(fileName).ToLowerInvariant())
        && contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);

    private static bool IsAllowedMedia(string fileName, string contentType) =>
        IsAllowedImage(fileName, contentType) ||
        (new[] { ".mp4", ".mov", ".webm", ".mp3", ".wav", ".m4a", ".ogg" }.Contains(Path.GetExtension(fileName).ToLowerInvariant()) &&
         (contentType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) || contentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase)));

    /// <summary>Перевірка сигнатури файла (PNG / JPEG / WEBP), щоб не довіряти лише розширенню.</summary>
    private static bool LooksLikeImage(byte[] d) =>
        d.Length > 12 && (
            (d[0] == 0x89 && d[1] == 0x50 && d[2] == 0x4E && d[3] == 0x47) ||
            (d[0] == 0xFF && d[1] == 0xD8 && d[2] == 0xFF) ||
            (d[0] == 0x52 && d[1] == 0x49 && d[2] == 0x46 && d[3] == 0x46 && d[8] == 0x57 && d[9] == 0x45 && d[10] == 0x42 && d[11] == 0x50));
}

internal sealed class ClientSession(TcpClient client) : IDisposable
{
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private int _disposed;
    public NetworkStream Stream { get; } = client.GetStream();
    public CancellationTokenSource Cancellation { get; } = new();
    public Guid? UserId { get; set; }
    public string DisplayName { get; set; } = "";
    public Task SendAsync(Packet packet) => Framing.WriteAsync(Stream, packet, _writeGate, Cancellation.Token);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        try { Cancellation.Cancel(); } catch (ObjectDisposedException) { }
        try { if (client.Connected) client.Client.Shutdown(SocketShutdown.Both); } catch (Exception) { }
        try { Stream.Dispose(); } catch (Exception) { }
        client.Dispose();
    }
}
