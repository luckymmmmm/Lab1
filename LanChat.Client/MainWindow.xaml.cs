using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LanChat.Contracts;
using Microsoft.Win32;

namespace LanChat.Client;

public partial class MainWindow : Window
{
    private static readonly string[] Emojis =
    [
        "😀", "😁", "😂", "🤣", "😊", "😍", "😘", "😎", "🤔", "😢", "😭", "😡",
        "👍", "👎", "👏", "🙏", "💪", "🎉", "🔥", "✨", "❤️", "💔", "🥳", "😴",
        "🙈", "🤝", "👋", "🌟", "☕", "🍕", "🎵", "⚽"
    ];

    private readonly ObservableCollection<ChatItem> _chats = new();
    private readonly ObservableCollection<MessageViewModel> _messages = new();
    private readonly ObservableCollection<MessageViewModel> _sharedFiles = new();
    private readonly ObservableCollection<NoteItem> _notes = new();
    private readonly ICollectionView _chatsView;
    private readonly ICollectionView _notesView;
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(3.5) };
    private readonly DispatcherTimer _noteSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(700) };

    private LanChat.Server.ChatServer? _server;
    private NetworkClient? _network;
    private Guid? _currentUserId;
    private string _currentUserName = "";
    private string _serverInfo = "";
    private ChatItem? _selectedChat;
    private NoteItem? _currentNote;
    private ImageSource? _myAvatar;
    private bool _loadingNote;
    private bool _notesMode;
    private bool _lightTheme;
    private int _historyRequestId;
    private bool _expectChatRemoval;

    public MainWindow()
    {
        InitializeComponent();

        ChatsList.ItemsSource = _chats;
        MessagesList.ItemsSource = _messages;
        SharedFilesList.ItemsSource = _sharedFiles;
        NotesList.ItemsSource = _notes;

        _chatsView = CollectionViewSource.GetDefaultView(_chats);
        _chatsView.Filter = FilterChat;
        _chatsView.SortDescriptions.Add(new SortDescription(nameof(ChatItem.IsGeneral), ListSortDirection.Descending));
        _chatsView.SortDescriptions.Add(new SortDescription(nameof(ChatItem.IsPinned), ListSortDirection.Descending));
        _chatsView.SortDescriptions.Add(new SortDescription(nameof(ChatItem.SortTime), ListSortDirection.Descending));
        _notesView = CollectionViewSource.GetDefaultView(_notes);
        _notesView.Filter = FilterNote;
        _notesView.SortDescriptions.Add(new SortDescription(nameof(NoteItem.UpdatedAt), ListSortDirection.Descending));

        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); ToastBorder.Visibility = Visibility.Collapsed; };
        _noteSaveTimer.Tick += (_, _) => FlushNotes();

        BuildEmojiPanel();
        ApplyTheme(App.LoadThemePreference());
        SourceInitialized += (_, _) => TitleBarTheme.Apply(this, !_lightTheme);
        _probeTimer.Tick += (_, _) => { _probeTimer.Stop(); _ = ProbeServerAsync(); };
        Loaded += (_, _) => _ = ProbeServerAsync();
        AuthTabLogin.IsChecked = true;
        UserNameBox.Focus();
    }

    // ======================================================================
    //  Тема та розмітка
    // ======================================================================

    private void ApplyTheme(bool light)
    {
        _lightTheme = light;
        ((App)Application.Current).ApplyTheme(light);
        ThemeButton.Content = light ? "\uE708" : "\uE706";
        ThemeButton.ToolTip = light ? "Увімкнути темну тему" : "Увімкнути світлу тему";
        TitleBarTheme.Apply(this, !light);
    }

    private void Theme_Click(object sender, RoutedEventArgs e)
    {
        ApplyTheme(!_lightTheme);
        App.SaveThemePreference(_lightTheme);
    }

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e) => ApplyLayout();

    private void ApplyLayout()
    {
        // Права панель — лише в режимі чатів і коли вікно достатньо широке.
        var showProfile = !_notesMode && ActualWidth >= 1180;
        ProfilePanel.Visibility = showProfile ? Visibility.Visible : Visibility.Collapsed;
        ProfileColumn.Width = new GridLength(showProfile ? 290 : 0);
        ChatListColumn.Width = new GridLength(ActualWidth < 1000 ? 260 : 310);
    }

    // ======================================================================
    //  Підключення: вкладки «Вхід» / «Реєстрація», «Створити сервер», «Вихід»
    // ======================================================================

    private const string LoginHint =
        "Кнопка залежить від того, чи є сервер за вказаною адресою: знайдено — «Приєднання до сервера», не знайдено — «Створити сервер». Немає акаунта — вкладка «Реєстрація».";
    private const string RegisterHint =
        "Сервер знайдено — зареєструйтесь на ньому. Не знайдено — спершу натисніть «Створити сервер», після чого з’явиться кнопка «Зареєструватися».";

    private sealed class AuthFailedException(string message) : InvalidOperationException(message);

    private bool _registerMode;
    private bool _authBusy;

    private enum ServerState { Unknown, Checking, Available, Missing }
    private ServerState _serverState = ServerState.Unknown;
    private int _probeId;
    private readonly DispatcherTimer _probeTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };

    private void AuthTab_Checked(object sender, RoutedEventArgs e) => SetAuthMode(AuthTabRegister.IsChecked == true);

    private void SetAuthMode(bool register)
    {
        _registerMode = register;
        LoginButtons.Visibility = register ? Visibility.Collapsed : Visibility.Visible;
        RegisterButtons.Visibility = ConfirmPanel.Visibility = register ? Visibility.Visible : Visibility.Collapsed;
        AuthSubtitle.Text = register ? "Створіть акаунт, щоб спілкуватися в мережі." : "Увійдіть до чату або створіть власний сервер.";
        SetAuthStatus(register ? RegisterHint : LoginHint, isError: false);
        RefreshAuthButtons();
    }

    private void Auth_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.FocusedElement is not (TextBox or PasswordBox) || _authBusy) return;
        e.Handled = true;
        // Enter виконує ту дію, яку зараз показує основна кнопка.
        if (_serverState == ServerState.Missing)
        {
            if (_registerMode) RegisterCreateServer_Click(sender, e);
            else CreateServer_Click(sender, e);
        }
        else if (_registerMode) Register_Click(sender, e);
        else Join_Click(sender, e);
    }

    private async void Join_Click(object sender, RoutedEventArgs e)
    {
        if (!ValidateAuthFields(requireHost: true, requireConfirm: false)) return;
        await LoginAsync(createdServer: false);
    }

    private async void Register_Click(object sender, RoutedEventArgs e)
    {
        if (!ValidateAuthFields(requireHost: true, requireConfirm: true)) return;
        await RegisterAsync();
    }

    /// <summary>Вкладка «Вхід»: запускає сервер і одразу виконує вхід (якщо акаунта ще немає — відкриває «Реєстрацію»).</summary>
    private async void CreateServer_Click(object sender, RoutedEventArgs e)
    {
        // Як у завданні: спочатку перевіряємо, що введено ім’я; якщо ні — помилка й далі нічого не робимо.
        if (!ValidateAuthFields(requireHost: false, requireConfirm: false)) return;
        var port = int.Parse(ServerPortBox.Text.Trim());

        SetAuthBusy(true, "Запуск сервера… (перший запуск LocalDB може тривати до пів хвилини)");
        try
        {
            if (!await EnsureServerStartedAsync(port)) return;
            ServerHostBox.Text = "127.0.0.1";
            await LoginAsync(createdServer: true);
        }
        finally
        {
            SetAuthBusy(false);
            _ = ProbeServerAsync();
        }
    }

    /// <summary>Вкладка «Реєстрація»: лише запускає сервер, акаунт не створюється й вхід не виконується.</summary>
    private async void RegisterCreateServer_Click(object sender, RoutedEventArgs e)
    {
        if (!ValidateAuthFields(requireHost: false, requireConfirm: false, requirePassword: false)) return;
        var port = int.Parse(ServerPortBox.Text.Trim());

        SetAuthBusy(true, "Запуск сервера… (перший запуск LocalDB може тривати до пів хвилини)");
        try
        {
            if (!await EnsureServerStartedAsync(port)) return;
            ServerHostBox.Text = "127.0.0.1";
            SetAuthStatus("Сервер запущено. Тепер заповніть пароль і натисніть «Зареєструватися».", isError: false, isSuccess: true);
        }
        finally
        {
            SetAuthBusy(false);
            _ = ProbeServerAsync();
        }
    }

    /// <summary>Запускає вбудований сервер, якщо він ще не працює. Повертає false й показує помилку, якщо не вдалося.</summary>
    private async Task<bool> EnsureServerStartedAsync(int port)
    {
        if (_server is not null)
        {
            ServerPortBox.Text = _server.Port.ToString();
            return true;
        }
        var server = new LanChat.Server.ChatServer(port);
        try
        {
            await server.StartAsync();
        }
        catch (SocketException ex)
        {
            await server.DisposeAsync();
            SetAuthStatus($"Не вдалося запустити сервер: порт {port} зайнятий або недоступний ({ex.Message}). Спробуйте інший порт.", true);
            return false;
        }
        catch (Exception ex)
        {
            await server.DisposeAsync();
            SetAuthStatus($"Не вдалося запустити сервер. Перевірте, що встановлено SQL Server LocalDB. Деталі: {ex.Message}", true);
            return false;
        }
        _server = server;
        return true;
    }

    // ----- перевірка, чи є сервер за вказаною адресою -----

    private void ServerFields_TextChanged(object sender, TextChangedEventArgs e)
    {
        _probeTimer.Stop();
        _probeTimer.Start(); // чекаємо, поки користувач закінчить вводити адресу
    }

    private void RecheckServer_Click(object sender, RoutedEventArgs e) => _ = ProbeServerAsync();

    private async Task ProbeServerAsync()
    {
        if (AuthView.Visibility != Visibility.Visible) return;
        var id = ++_probeId;
        var host = ServerHostBox.Text.Trim();
        if (host.Length == 0 || !int.TryParse(ServerPortBox.Text.Trim(), out var port) || port is < 1 or > 65535)
        {
            SetServerState(ServerState.Unknown);
            return;
        }

        SetServerState(ServerState.Checking);
        var found = false;
        try
        {
            using var client = new TcpClient();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await client.ConnectAsync(host, port, cts.Token);
            found = true;
        }
        catch (Exception) { /* не вдалося з’єднатися — сервера за цією адресою немає */ }

        if (id != _probeId) return; // з’явився новіший запит (адресу змінили)
        SetServerState(found ? ServerState.Available : ServerState.Missing);
    }

    private void SetServerState(ServerState state)
    {
        _serverState = state;
        var (text, dotBrush, textBrush) = state switch
        {
            ServerState.Available => ("Сервер знайдено — можна приєднатися.", "SuccessBrush", "SuccessBrush"),
            ServerState.Missing => ("Сервер за цією адресою не знайдено — його можна створити на цьому ПК.", "DangerBrush", "MutedBrush"),
            ServerState.Checking => ("Перевірка сервера…", "MutedBrush", "MutedBrush"),
            _ => ("Вкажіть IP-адресу та порт сервера.", "MutedBrush", "MutedBrush")
        };
        ServerStateText.Text = text;
        ServerStateText.SetResourceReference(TextBlock.ForegroundProperty, textBrush);
        ServerDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, dotBrush);
        RefreshAuthButtons();
    }

    /// <summary>Сервер є — показуємо «Приєднання»/«Зареєструватися»; сервера немає — «Створити сервер».</summary>
    private void RefreshAuthButtons()
    {
        var missing = _serverState == ServerState.Missing;
        var ready = _serverState == ServerState.Available;

        JoinButton.Visibility = RegisterButton.Visibility = missing ? Visibility.Collapsed : Visibility.Visible;
        CreateServerButton.Visibility = RegisterCreateServerButton.Visibility = missing ? Visibility.Visible : Visibility.Collapsed;

        JoinButton.IsEnabled = RegisterButton.IsEnabled = !_authBusy && ready;
        CreateServerButton.IsEnabled = RegisterCreateServerButton.IsEnabled = !_authBusy;
    }

    private void Exit_Click(object sender, RoutedEventArgs e) => Close();

    private bool ValidateAuthFields(bool requireHost, bool requireConfirm, bool requirePassword = true)
    {
        var nick = UserNameBox.Text.Trim();
        if (nick.Length == 0) return Fail("Вкажіть нік (логін) — без нього не можна ні створити сервер, ні приєднатися.", UserNameBox);
        if (nick.Length is < 3 or > 32) return Fail("Нік має містити від 3 до 32 символів.", UserNameBox);
        if (requirePassword && PasswordInput.Password.Length is < 8 or > 128) return Fail("Пароль має містити від 8 до 128 символів.", PasswordInput);
        if (requireConfirm && PasswordInput.Password != ConfirmInput.Password) return Fail("Паролі не збігаються.", ConfirmInput);
        if (requireHost && string.IsNullOrWhiteSpace(ServerHostBox.Text)) return Fail("Вкажіть IP-адресу сервера.", ServerHostBox);
        if (!int.TryParse(ServerPortBox.Text.Trim(), out var port) || port is < 1 or > 65535) return Fail("Порт має бути числом від 1 до 65535.", ServerPortBox);
        return true;

        bool Fail(string message, Control field)
        {
            SetAuthStatus(message, true);
            field.Focus();
            return false;
        }
    }

    private async Task LoginAsync(bool createdServer)
    {
        var host = ServerHostBox.Text.Trim();
        var port = int.Parse(ServerPortBox.Text.Trim());
        SetAuthBusy(true, createdServer ? "Сервер запущено. Вхід у чат…" : $"Підключення до {host}:{port}…");
        try
        {
            var serverInfo = $"{host}:{port}";
            if (createdServer)
            {
                var addresses = LanChat.Server.ChatServer.GetLocalAddresses();
                serverInfo = addresses.Count > 0
                    ? "Ваш сервер · " + string.Join(", ", addresses.Select(a => $"{a}:{port}"))
                    : $"Ваш сервер · порт {port}";
            }
            await SignInAsync(host, port, serverInfo);
            if (createdServer) ShowToast("Сервер запущено. Інші комп’ютери приєднуються за IP-адресою цього ПК та вказаним портом.");
        }
        catch (AuthFailedException ex) when (createdServer)
        {
            // Сервер уже працює, але акаунта ще немає — тут автоматично нічого не створюємо, а відправляємо на реєстрацію.
            AuthTabRegister.IsChecked = true;
            SetAuthStatus($"Сервер запущено, але увійти не вдалося: {ex.Message} Якщо акаунта ще немає — створіть його тут, а потім поверніться на вкладку «Вхід».", true);
        }
        catch (Exception ex) { SetAuthStatus(ex.Message, true); }
        finally { SetAuthBusy(false); }
    }

    private async Task RegisterAsync()
    {
        var host = ServerHostBox.Text.Trim();
        var port = int.Parse(ServerPortBox.Text.Trim());
        var nick = UserNameBox.Text.Trim();
        SetAuthBusy(true, $"Підключення до {host}:{port}…");
        try
        {
            await using var network = await OpenConnectionAsync(host, port, null);
            var result = await network.RequestAsync<AuthResponse>("Register", new AuthRequest(nick, PasswordInput.Password), "AuthResult");
            if (!result.Success) throw new InvalidOperationException(result.Message);

            // Після реєстрації користувач входить окремо — на вкладці «Вхід».
            PasswordInput.Clear();
            ConfirmInput.Clear();
            AuthTabLogin.IsChecked = true;
            SetAuthStatus($"Акаунт «{nick}» створено. Тепер введіть пароль і увійдіть.", isError: false, isSuccess: true);
            PasswordInput.Focus();
        }
        catch (Exception ex) { SetAuthStatus(ex.Message, true); }
        finally { SetAuthBusy(false); }
    }

    private static async Task<NetworkClient> OpenConnectionAsync(string host, int port, Action<Packet>? handler)
    {
        var network = new NetworkClient();
        if (handler is not null) network.EventReceived += handler;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            await network.ConnectAsync(host, port, cts.Token);
            return network;
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or IOException)
        {
            await network.DisposeAsync();
            var reason = ex switch
            {
                OperationCanceledException => "час очікування вичерпано",
                SocketException { SocketErrorCode: SocketError.ConnectionRefused } => "сервер не запущено або порт закритий",
                _ => ex.Message.TrimEnd('.')
            };
            var isLocal = host is "127.0.0.1" or "localhost" or "::1";
            var hint = isLocal
                ? " Спершу запустіть сервер: на вкладці «Вхід» натисніть «Створити сервер» (або запустіть окремий LanChat.Server)."
                : " Перевірте IP-адресу, порт і чи запущено сервер (та дозволено порт у брандмауері).";
            throw new InvalidOperationException($"Не вдалося підключитися до {host}:{port}: {reason}.{hint}");
        }
    }

    private async Task SignInAsync(string host, int port, string serverInfo)
    {
        await CloseNetworkAsync();
        var network = await OpenConnectionAsync(host, port, Network_EventReceived);
        _network = network;
        try
        {
            var request = new AuthRequest(UserNameBox.Text.Trim(), PasswordInput.Password);
            var result = await network.RequestAsync<AuthResponse>("Login", request, "AuthResult");
            if (!result.Success) throw new AuthFailedException(result.Message);
            await EnterChatAsync(result, serverInfo);
        }
        catch
        {
            await CloseNetworkAsync();
            throw;
        }
    }

    private async Task EnterChatAsync(AuthResponse auth, string serverInfo)
    {
        _currentUserId = auth.UserId;
        _currentUserName = auth.DisplayName ?? UserNameBox.Text.Trim();
        _serverInfo = serverInfo;

        _chats.Clear();
        _messages.Clear();
        _sharedFiles.Clear();
        _selectedChat = null;
        SearchBox.Clear();

        var initial = _currentUserName.Length > 0 ? _currentUserName[..1].ToUpperInvariant() : "•";
        RailAvatar.Initial = MyAvatar.Initial = initial;
        MyNameText.Text = _currentUserName;
        Title = $"LanChat · {_currentUserName}";
        SetMyAvatar(null);
        ShowChatHeader(null);

        await LoadOwnAvatarAsync();
        await RefreshChatsAsync();
        LoadNotes();

        PasswordInput.Clear();
        ConfirmInput.Clear();
        AuthView.Visibility = Visibility.Collapsed;
        ChatView.Visibility = Visibility.Visible;
        NavChats.IsChecked = true;
        SetNotesMode(false);

        // Одразу відкриваємо спільну кімнату «Всі повідомлення», як у завданні.
        if (_chats.FirstOrDefault(c => c.IsGeneral) is { } general) ChatsList.SelectedItem = general;
    }

    private void SetAuthBusy(bool busy, string? message = null)
    {
        _authBusy = busy;
        RefreshAuthButtons();
        AuthTabLogin.IsEnabled = AuthTabRegister.IsEnabled = !busy;
        UserNameBox.IsEnabled = PasswordInput.IsEnabled = ConfirmInput.IsEnabled = ServerHostBox.IsEnabled = ServerPortBox.IsEnabled = !busy;
        if (message is not null) SetAuthStatus(message, false);
    }

    private void SetAuthStatus(string text, bool isError, bool isSuccess = false)
    {
        AuthStatus.Text = text;
        AuthStatus.SetResourceReference(TextBlock.ForegroundProperty, isError ? "DangerBrush" : isSuccess ? "SuccessBrush" : "MutedBrush");
    }

    private async Task CloseNetworkAsync()
    {
        var network = _network;
        _network = null;
        if (network is null) return;
        network.EventReceived -= Network_EventReceived;
        await network.DisposeAsync();
    }

    private async void HandleDisconnected()
    {
        FlushNotes();
        await CloseNetworkAsync();
        ChatView.Visibility = Visibility.Collapsed;
        AuthView.Visibility = Visibility.Visible;
        AuthTabLogin.IsChecked = true;
        SetAuthStatus("З’єднання із сервером втрачено. Підключіться знову.", true);
        _ = ProbeServerAsync();
    }

    // ======================================================================
    //  Події від сервера
    // ======================================================================

    private void Network_EventReceived(Packet packet) => Dispatcher.InvokeAsync(() => HandlePacketAsync(packet));

    private async Task HandlePacketAsync(Packet packet)
    {
        try
        {
            switch (packet.Type)
            {
                case "NewMessage":
                    if (packet.Read<MessageDto>() is { } message && _selectedChat?.ChatId == message.ChatId)
                    {
                        AddMessage(message);
                        ScrollToEnd();
                    }
                    break;
                case "ChatListUpdated":
                    if (packet.Read<ChatListResponse>() is { } list) UpdateChats(list.Chats);
                    break;
                case "Disconnected":
                    HandleDisconnected();
                    break;
            }
        }
        catch (Exception ex) { ShowToast(ex.Message); }
        await Task.CompletedTask;
    }

    // ======================================================================
    //  Чати
    // ======================================================================

    private bool FilterChat(object item)
    {
        var query = SearchBox?.Text.Trim();
        return string.IsNullOrEmpty(query) || (item is ChatItem chat && chat.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase));
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => _chatsView.Refresh();

    private async Task RefreshChatsAsync()
    {
        if (_network is null) return;
        var result = await _network.RequestAsync<ChatListResponse>("ListChats", new ChatListRequest(), "ChatList");
        UpdateChats(result.Chats);
    }

    /// <summary>Оновлює список «на місці»: виділений чат і прокручування не скидаються, історія не перезавантажується.</summary>
    private void UpdateChats(IEnumerable<ChatSummary> summaries)
    {
        var list = summaries.ToList();
        var ids = list.Select(s => s.ChatId).ToHashSet();
        var selectionLost = _selectedChat is not null && !ids.Contains(_selectedChat.ChatId);
        foreach (var gone in _chats.Where(c => !ids.Contains(c.ChatId)).ToList()) _chats.Remove(gone);

        var needAvatars = new List<ChatItem>();
        foreach (var summary in list)
        {
            var item = _chats.FirstOrDefault(c => c.ChatId == summary.ChatId);
            if (item is null)
            {
                item = new ChatItem(summary);
                _chats.Add(item);
                needAvatars.Add(item);
            }
            else if (item.Apply(summary)) needAvatars.Add(item);
        }

        _chatsView.Refresh();
        ChatsEmptyText.Visibility = _chats.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (selectionLost)
        {
            // Чат зник зі списку (групу видалено або ми з неї вийшли) — закриваємо його й повертаємось до спільної кімнати.
            _selectedChat = null;
            _historyRequestId++;
            _messages.Clear();
            _sharedFiles.Clear();
            ShowChatHeader(null);
            if (!_expectChatRemoval) ShowToast("Цей чат більше недоступний: групу видалено або вас з неї вилучено.");
            if (_chats.FirstOrDefault(c => c.IsGeneral) is { } general) ChatsList.SelectedItem = general;
        }
        else if (_selectedChat is not null) UpdateChatInfo();
        if (needAvatars.Count > 0) _ = LoadChatAvatarsAsync(needAvatars);
    }

    private async Task LoadChatAvatarsAsync(List<ChatItem> items)
    {
        foreach (var item in items)
        {
            var photo = string.IsNullOrEmpty(item.AvatarKey) ? null : await FetchAvatarAsync(item.PeerUserId);
            item.Avatar = photo;
            if (ReferenceEquals(item, _selectedChat)) HeaderAvatar.Photo = PeerAvatar.Photo = photo;
        }
    }

    private async void ChatsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ChatsList.SelectedItem is not ChatItem chat || _network is null) return;
        if (ReferenceEquals(chat, _selectedChat)) return;
        await OpenChatAsync(chat);
    }

    private async Task OpenChatAsync(ChatItem chat)
    {
        var network = _network;
        if (network is null) return;
        _selectedChat = chat;
        var requestId = ++_historyRequestId;
        _messages.Clear();
        _sharedFiles.Clear();
        ShowChatHeader(chat);
        UpdateMessagesHint();
        try
        {
            var history = await network.RequestAsync<HistoryResponse>("History", new HistoryRequest(chat.ChatId), "HistoryResult");
            if (requestId != _historyRequestId) return; // за цей час користувач відкрив інший чат

            // Повідомлення, що прийшли під час завантаження історії, не дублюємо й не губимо.
            var merged = history.Messages
                .Concat(_messages.Select(m => m.Dto))
                .GroupBy(m => m.MessageId).Select(g => g.First())
                .OrderBy(m => m.SentAt).ToList();
            _messages.Clear();
            _sharedFiles.Clear();
            foreach (var dto in merged) AddMessage(dto);
            ScrollToEnd();
        }
        catch (Exception ex) { ShowToast(ex.Message); }
    }

    private void AddMessage(MessageDto dto)
    {
        if (_messages.Any(m => m.MessageId == dto.MessageId)) return;
        var vm = new MessageViewModel(dto, _currentUserId);
        _messages.Add(vm);
        if (vm.HasAttachment) _sharedFiles.Add(vm);
        UpdateMessagesHint();
        SharedFilesHint.Visibility = _sharedFiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateMessagesHint()
    {
        SharedFilesHint.Visibility = _sharedFiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_selectedChat is null)
        {
            MessagesHint.Text = "Оберіть чат ліворуч або натисніть «Новий чат».";
            MessagesHint.Visibility = Visibility.Visible;
        }
        else if (_messages.Count == 0)
        {
            MessagesHint.Text = "Повідомлень ще немає. Напишіть першим!";
            MessagesHint.Visibility = Visibility.Visible;
        }
        else MessagesHint.Visibility = Visibility.Collapsed;
    }

    private void ShowChatHeader(ChatItem? chat)
    {
        ChatTitle.Text = chat?.Name ?? "Оберіть чат";
        HeaderAvatar.Initial = PeerAvatar.Initial = GroupAvatar.Initial = chat?.Initial ?? "•";
        HeaderAvatar.Photo = PeerAvatar.Photo = chat?.Avatar;
        InputBar.IsEnabled = chat is not null;
        UpdateChatInfo();
        UpdateMessagesHint();
    }

    /// <summary>Оновлює підпис, кнопки та праву панель для вибраного чату (приватний / група / спільна кімната).</summary>
    private void UpdateChatInfo()
    {
        var chat = _selectedChat;
        var serverText = string.IsNullOrEmpty(_serverInfo) ? "TCP · мережевий чат" : $"TCP · {_serverInfo}";
        var isGroup = chat is { IsGroup: true };
        var isPrivate = chat is not null && !chat.IsGeneral && !chat.IsGroup;

        PeerSection.Visibility = isPrivate ? Visibility.Visible : Visibility.Collapsed;
        GroupSection.Visibility = isGroup ? Visibility.Visible : Visibility.Collapsed;
        PinButton.Visibility = chat is not null && !chat.IsGeneral ? Visibility.Visible : Visibility.Collapsed;
        GroupActionButton.Visibility = isGroup ? Visibility.Visible : Visibility.Collapsed;

        if (chat is null) { ChatSubtitle.Text = serverText; return; }
        PeerNameText.Text = chat.Name;
        if (chat.IsGroup)
        {
            var isOwner = chat.OwnerId == _currentUserId;
            ChatSubtitle.Text = $"Група · учасників: {chat.MemberCount}" + (isOwner ? " · ви творець" : "");
            GroupNameText.Text = chat.Name;
            GroupInfoText.Text = $"Учасників: {chat.MemberCount}\n" + (isOwner ? "Ви — творець групи" : $"Творець: {chat.OwnerName}");
            GroupActionButton.Content = isOwner ? "\uE74D" : "\uE711";
            GroupActionButton.ToolTip = isOwner ? "Видалити групу (лише творець)" : "Вийти з групи";
        }
        else ChatSubtitle.Text = chat.IsGeneral ? $"Спільний чат · {serverText}" : serverText;
        UpdatePinButton();
    }

    private void UpdatePinButton()
    {
        if (_selectedChat is null) return;
        PinButton.Content = _selectedChat.IsPinned ? "\uE77A" : "\uE718";
        PinButton.ToolTip = _selectedChat.IsPinned ? "Відкріпити чат" : "Закріпити чат";
    }

    private void ScrollToEnd() => Dispatcher.InvokeAsync(MessagesScroll.ScrollToEnd, DispatcherPriority.Background);

    private async void FindUser_Click(object sender, RoutedEventArgs e)
    {
        if (_network is null) return;
        var dialog = new UserSearchDialog(_network) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.SelectedUserName is not { } userName) return;
        try
        {
            var result = await _network.RequestAsync<StartChatResponse>("StartChat", new StartChatRequest(userName), "StartChatResult");
            if (!result.Success) { ShowToast(result.Message); return; }
            await RefreshChatsAsync();
            SelectChat(result.ChatId);
        }
        catch (Exception ex) { ShowToast(ex.Message); }
    }

    private async void Groups_Click(object sender, RoutedEventArgs e)
    {
        if (_network is null) return;
        var dialog = new GroupsDialog(_network) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        try
        {
            await RefreshChatsAsync();
            SelectChat(dialog.ResultChatId);
        }
        catch (Exception ex) { ShowToast(ex.Message); }
    }

    private void SelectChat(Guid? chatId)
    {
        SearchBox.Clear();
        if (_chats.FirstOrDefault(c => c.ChatId == chatId) is not { } chat) return;
        ChatsList.SelectedItem = chat;
        ChatsList.ScrollIntoView(chat);
    }

    /// <summary>Творець групи — видаляє її для всіх; інший учасник — виходить із групи.</summary>
    private async void GroupAction_Click(object sender, RoutedEventArgs e)
    {
        if (_network is null || _selectedChat is not { IsGroup: true } chat) return;
        var isOwner = chat.OwnerId == _currentUserId;
        var question = isOwner
            ? $"Видалити групу «{chat.Name}» для всіх учасників? Усі повідомлення й файли групи буде втрачено."
            : $"Вийти з групи «{chat.Name}»?";
        if (MessageBox.Show(this, question, "LanChat", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

        _expectChatRemoval = true;
        try
        {
            GroupActionResponse result;
            if (isOwner) result = await _network.RequestAsync<GroupActionResponse>("DeleteGroup", new DeleteGroupRequest(chat.ChatId), "GroupResult");
            else result = await _network.RequestAsync<GroupActionResponse>("LeaveGroup", new LeaveGroupRequest(chat.ChatId), "GroupResult");
            ShowToast(result.Message);
            if (result.Success) await RefreshChatsAsync();
        }
        catch (Exception ex) { ShowToast(ex.Message); }
        finally { _expectChatRemoval = false; }
    }

    private async void PinChat_Click(object sender, RoutedEventArgs e)
    {
        if (_network is null || _selectedChat is null) return;
        try
        {
            await _network.RequestAsync<JsonElementResponse>("PinChat", new PinChatRequest(_selectedChat.ChatId, !_selectedChat.IsPinned), "Ack");
            await RefreshChatsAsync();
        }
        catch (Exception ex) { ShowToast(ex.Message); }
    }

    // ======================================================================
    //  Надсилання повідомлень, емодзі, вкладення
    // ======================================================================

    private async void Send_Click(object sender, RoutedEventArgs e) => await SendMessageAsync();

    private async void MessageInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            await SendMessageAsync();
        }
    }

    private async Task SendMessageAsync()
    {
        if (_network is null || _selectedChat is null || string.IsNullOrWhiteSpace(MessageInput.Text)) return;
        var text = MessageInput.Text.Trim();
        MessageInput.Clear();
        try { await _network.RequestAsync<JsonElementResponse>("SendMessage", new SendMessageRequest(_selectedChat.ChatId, text), "Ack"); }
        catch (Exception ex)
        {
            MessageInput.Text = text; // не губимо набраний текст при помилці
            MessageInput.CaretIndex = text.Length;
            ShowToast(ex.Message);
        }
    }

    private void BuildEmojiPanel()
    {
        foreach (var emoji in Emojis)
        {
            var button = new Button
            {
                Content = emoji, Style = (Style)FindResource("GhostButton"), FontSize = 22, Width = 44, Height = 44,
                Padding = new Thickness(0), FontWeight = FontWeights.Normal
            };
            button.Click += (_, _) => InsertEmoji(emoji);
            EmojiPanel.Children.Add(button);
        }
    }

    private void Emoji_Click(object sender, RoutedEventArgs e) => EmojiPopup.IsOpen = true;

    private void InsertEmoji(string emoji)
    {
        var index = Math.Min(MessageInput.CaretIndex, MessageInput.Text.Length);
        MessageInput.Text = MessageInput.Text.Insert(index, emoji);
        MessageInput.CaretIndex = index + emoji.Length;
        EmojiPopup.IsOpen = false;
        MessageInput.Focus();
    }

    private async void Attach_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedChat is null || _network is null) return;
        var dialog = new OpenFileDialog
        {
            Title = "Виберіть фото, відео або аудіо",
            Filter = "Медіафайли|*.png;*.jpg;*.jpeg;*.webp;*.mp4;*.mov;*.webm;*.mp3;*.wav;*.m4a;*.ogg|Усі файли|*.*"
        };
        if (dialog.ShowDialog(this) != true) return;
        var file = new FileInfo(dialog.FileName);
        if (file.Length > 8 * 1024 * 1024) { ShowToast("Максимальний розмір вкладення — 8 МБ."); return; }
        try
        {
            ShowToast("Надсилання файла…");
            var request = new SendAttachmentRequest(_selectedChat.ChatId, file.Name, ContentType(file.Extension), await File.ReadAllBytesAsync(file.FullName));
            await _network.RequestAsync<JsonElementResponse>("SendAttachment", request, "Ack");
        }
        catch (Exception ex) { ShowToast(ex.Message); }
    }

    private async void Download_Click(object sender, RoutedEventArgs e)
    {
        if (_network is null || (sender as FrameworkElement)?.DataContext is not MessageViewModel { AttachmentId: Guid attachmentId } message) return;
        var dialog = new SaveFileDialog { FileName = message.AttachmentName, Title = "Зберегти вкладення" };
        if (dialog.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dialog.FileName)) return;
        try
        {
            var result = await _network.RequestAsync<AttachmentDownloadResponse>("DownloadAttachment", new AttachmentDownloadRequest(attachmentId), "AttachmentResult");
            await File.WriteAllBytesAsync(dialog.FileName, result.Content);
            ShowToast("Файл збережено.");
        }
        catch (Exception ex) { ShowToast(ex.Message); }
    }

    // ======================================================================
    //  Аватари
    // ======================================================================

    private async void ChangeAvatar_Click(object sender, RoutedEventArgs e)
    {
        if (_network is null || _currentUserId is null) return;
        var dialog = new OpenFileDialog { Title = "Виберіть фото профілю", Filter = "Зображення|*.png;*.jpg;*.jpeg;*.webp" };
        if (dialog.ShowDialog(this) != true) return;
        var file = new FileInfo(dialog.FileName);
        if (file.Length > 5 * 1024 * 1024) { ShowToast("Максимальний розмір фото профілю — 5 МБ."); return; }

        try
        {
            var bytes = await File.ReadAllBytesAsync(file.FullName);
            var preview = DecodeImage(bytes);
            if (preview is null) { ShowToast("Не вдалося прочитати це зображення. Спробуйте PNG або JPG."); return; }

            var previous = _myAvatar;
            SetMyAvatar(preview); // нове фото одразу з’являється у правій панелі, не чекаючи відповіді сервера
            try
            {
                await _network.RequestAsync<JsonElementResponse>("SetAvatar", new SetAvatarRequest(file.Name, ContentType(file.Extension), bytes), "Ack");
                ShowToast("Фото профілю оновлено.");
            }
            catch
            {
                SetMyAvatar(previous); // сервер відхилив — повертаємо попереднє фото
                throw;
            }
        }
        catch (Exception ex) { ShowToast(ex.Message); }
    }

    private void SetMyAvatar(ImageSource? photo)
    {
        _myAvatar = photo;
        MyAvatar.Photo = photo;
        RailAvatar.Photo = photo;
    }

    private async Task LoadOwnAvatarAsync()
    {
        if (_currentUserId is Guid id) SetMyAvatar(await FetchAvatarAsync(id));
    }

    private async Task<ImageSource?> FetchAvatarAsync(Guid userId)
    {
        var network = _network;
        if (network is null || userId == Guid.Empty) return null;
        try
        {
            var result = await network.RequestAsync<AvatarResponse>("GetAvatar", new GetAvatarRequest(userId), "AvatarResult");
            return DecodeImage(result.Content);
        }
        catch (Exception) { return null; } // фото необов’язкове
    }

    private static BitmapImage? DecodeImage(byte[] data)
    {
        if (data.Length == 0) return null;
        try
        {
            var bitmap = new BitmapImage();
            using var stream = new MemoryStream(data);
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = 512;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception) { return null; }
    }

    private static string ContentType(string extension) => extension.ToLowerInvariant() switch
    {
        ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".webp" => "image/webp", ".gif" => "image/gif",
        ".mp4" => "video/mp4", ".mov" => "video/quicktime", ".webm" => "video/webm", ".mp3" => "audio/mpeg",
        ".wav" => "audio/wav", ".m4a" => "audio/mp4", ".ogg" => "audio/ogg", _ => "application/octet-stream"
    };

    // ======================================================================
    //  Нотатки (особисті, зберігаються локально)
    // ======================================================================

    private void NavChats_Checked(object sender, RoutedEventArgs e) => SetNotesMode(false);
    private void NavNotes_Checked(object sender, RoutedEventArgs e) => SetNotesMode(true);

    private void SetNotesMode(bool notes)
    {
        _notesMode = notes;
        ChatsSidebar.Visibility = ChatArea.Visibility = notes ? Visibility.Collapsed : Visibility.Visible;
        NotesSidebar.Visibility = NotesArea.Visibility = notes ? Visibility.Visible : Visibility.Collapsed;
        if (!notes) FlushNotes();
        ApplyLayout();
    }

    private bool FilterNote(object item)
    {
        var query = NotesSearchBox?.Text.Trim();
        return string.IsNullOrEmpty(query)
            || (item is NoteItem note && (note.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                                          || note.Body.Contains(query, StringComparison.CurrentCultureIgnoreCase)));
    }

    private void NotesSearchBox_TextChanged(object sender, TextChangedEventArgs e) => _notesView.Refresh();

    private void LoadNotes()
    {
        _notes.Clear();
        NotesSearchBox.Clear();
        if (_currentUserId is Guid id)
            foreach (var record in NoteStorage.Load(id)) _notes.Add(new NoteItem(record));
        _notesView.Refresh();
        ShowNote(null);
        UpdateNotesEmptyState();
    }

    private void UpdateNotesEmptyState() =>
        NotesEmptyText.Visibility = _notes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    private void ShowNote(NoteItem? note)
    {
        _loadingNote = true;
        try
        {
            _currentNote = note;
            NoteEditor.Visibility = note is null ? Visibility.Collapsed : Visibility.Visible;
            NotesHint.Visibility = note is null ? Visibility.Visible : Visibility.Collapsed;
            NoteTitleBox.Text = note?.Title ?? "";
            NoteBodyBox.Text = note?.Body ?? "";
            NoteStatus.Text = note is null ? "" : $"Змінено: {note.TimeText}";
        }
        finally { _loadingNote = false; }
    }

    private void NewNote_Click(object sender, RoutedEventArgs e)
    {
        FlushNotes();
        NotesSearchBox.Clear();
        var note = NoteItem.CreateNew();
        _notes.Add(note);
        _notesView.Refresh();
        UpdateNotesEmptyState();
        NotesList.SelectedItem = note;
        NotesList.ScrollIntoView(note);
        NoteTitleBox.Focus();
    }

    private void NotesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var next = NotesList.SelectedItem as NoteItem;
        if (next is not null && ReferenceEquals(next, _currentNote)) return;

        FlushNotes();
        var previous = _currentNote;
        ShowNote(next);
        if (previous is not null && previous.IsEmpty && !ReferenceEquals(previous, next))
        {
            _notes.Remove(previous); // порожні нотатки не накопичуємо
            SaveNotes();
        }
        UpdateNotesEmptyState();
    }

    private void NoteEdited(object sender, TextChangedEventArgs e)
    {
        if (_loadingNote || _currentNote is null) return;
        _currentNote.Title = NoteTitleBox.Text;
        _currentNote.Body = NoteBodyBox.Text;
        _currentNote.UpdatedAt = DateTime.UtcNow;
        NoteStatus.Text = "Збереження…";
        _noteSaveTimer.Stop();
        _noteSaveTimer.Start();
    }

    private void DeleteNote_Click(object sender, RoutedEventArgs e)
    {
        if (_currentNote is null) return;
        var note = _currentNote;
        if (!note.IsEmpty && MessageBox.Show(this, $"Видалити нотатку «{note.DisplayTitle}»?", "LanChat",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

        _noteSaveTimer.Stop();
        ShowNote(null);
        _notes.Remove(note);
        NotesList.SelectedItem = null;
        SaveNotes();
        UpdateNotesEmptyState();
    }

    /// <summary>Негайно записує відкладені зміни (при перемиканні, виході, розриві з’єднання).</summary>
    private void FlushNotes()
    {
        if (!_noteSaveTimer.IsEnabled) return;
        _noteSaveTimer.Stop();
        if (SaveNotes())
        {
            if (_currentNote is not null) NoteStatus.Text = $"Збережено о {DateTime.Now:HH:mm}";
            _notesView.Refresh();
        }
    }

    private bool SaveNotes()
    {
        if (_currentUserId is not Guid id) return false;
        try
        {
            NoteStorage.Save(id, _notes.Select(n => n.ToRecord()));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowToast($"Не вдалося зберегти нотатки: {ex.Message}");
            return false;
        }
    }

    // ======================================================================
    //  Службове
    // ======================================================================

    private void ShowToast(string message)
    {
        ToastText.Text = message;
        ToastBorder.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_server is not null && MessageBox.Show(this,
                "Ви запустили сервер у цьому застосунку. Якщо вийти, сервер зупиниться і співрозмовники відключаться. Вийти?",
                "LanChat", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            e.Cancel = true;
            return;
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_noteSaveTimer.IsEnabled) { _noteSaveTimer.Stop(); SaveNotes(); }
        var network = _network;
        var server = _server;
        _network = null;
        _server = null;
        if (network is not null) network.EventReceived -= Network_EventReceived;
        try
        {
            Task.Run(async () =>
            {
                if (network is not null) await network.DisposeAsync();
                if (server is not null) await server.DisposeAsync();
            }).Wait(TimeSpan.FromSeconds(3));
        }
        catch (Exception) { /* під час виходу помилки зупинки не важливі */ }
        base.OnClosed(e);
    }
}
