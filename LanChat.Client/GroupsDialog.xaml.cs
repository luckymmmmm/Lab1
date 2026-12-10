using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using LanChat.Contracts;

namespace LanChat.Client;

public sealed record GroupListItem(Guid ChatId, string Name, string Info, bool IsMember)
{
    public bool CanJoin => !IsMember;
    public string Initial => Name.Length > 0 ? Name[..1].ToUpperInvariant() : "•";
}

/// <summary>Пошук груп і приєднання до них, а також створення власної групи.</summary>
public partial class GroupsDialog : Window
{
    private readonly NetworkClient _network;
    private readonly ObservableCollection<GroupListItem> _items = new();
    private readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private int _requestId;

    /// <summary>Група, яку щойно створено або до якої приєднались (її відкриє головне вікно).</summary>
    public Guid? ResultChatId { get; private set; }

    public GroupsDialog(NetworkClient network)
    {
        _network = network;
        InitializeComponent();
        GroupsList.ItemsSource = _items;
        SourceInitialized += (_, _) => TitleBarTheme.Apply(this, !((App)Application.Current).IsLightTheme());
        _debounce.Tick += async (_, _) => { _debounce.Stop(); await SearchAsync(); };
        Loaded += async (_, _) => { await SearchAsync(); };
        TabFind.IsChecked = true;
    }

    private void Tab_Checked(object sender, RoutedEventArgs e)
    {
        var create = TabCreate.IsChecked == true;
        CreatePanel.Visibility = create ? Visibility.Visible : Visibility.Collapsed;
        FindPanel.Visibility = create ? Visibility.Collapsed : Visibility.Visible;
        StatusText.Text = "";
        (create ? GroupNameBox : QueryBox).Focus();
    }

    private void QueryBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _debounce.Stop();
        _debounce.Start();
    }

    private async Task SearchAsync()
    {
        var id = ++_requestId;
        var query = QueryBox.Text.Trim();
        try
        {
            var result = await _network.RequestAsync<SearchGroupsResponse>("SearchGroups", new SearchGroupsRequest(query), "GroupList");
            if (id != _requestId) return;
            _items.Clear();
            foreach (var g in result.Groups)
                _items.Add(new GroupListItem(g.ChatId, g.Name, $"Учасників: {g.MemberCount} · творець: {(g.IsOwner ? "ви" : g.OwnerName)}", g.IsMember));
            StatusText.Text = "";
            EmptyText.Text = query.Length == 0 ? "Груп ще немає. Створіть першу на вкладці «Створити групу»." : "Груп із такою назвою не знайдено.";
            EmptyText.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }

    private async void Join_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not GroupListItem group) return;
        await RunAsync(() => _network.RequestAsync<GroupActionResponse>("JoinGroup", new JoinGroupRequest(group.ChatId), "GroupResult"));
    }

    private async void Create_Click(object sender, RoutedEventArgs e)
    {
        var name = GroupNameBox.Text.Trim();
        if (name.Length is < 3 or > 40) { StatusText.Text = "Назва групи має містити від 3 до 40 символів."; GroupNameBox.Focus(); return; }
        await RunAsync(() => _network.RequestAsync<GroupActionResponse>("CreateGroup", new CreateGroupRequest(name), "GroupResult"));
    }

    private async Task RunAsync(Func<Task<GroupActionResponse>> action)
    {
        try
        {
            var result = await action();
            if (!result.Success) { StatusText.Text = result.Message; return; }
            ResultChatId = result.ChatId;
            DialogResult = true;
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }
}
