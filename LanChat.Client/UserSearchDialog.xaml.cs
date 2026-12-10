using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using LanChat.Contracts;

namespace LanChat.Client;

public sealed record UserListItem(string UserName)
{
    public string Initial => UserName.Length > 0 ? UserName[..1].ToUpperInvariant() : "•";
}

/// <summary>Пошук користувача за ніком для приватного чату.</summary>
public partial class UserSearchDialog : Window
{
    private readonly NetworkClient _network;
    private readonly ObservableCollection<UserListItem> _items = new();
    private readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private int _requestId;

    public string? SelectedUserName { get; private set; }

    public UserSearchDialog(NetworkClient network)
    {
        _network = network;
        InitializeComponent();
        ResultsList.ItemsSource = _items;
        SourceInitialized += (_, _) => TitleBarTheme.Apply(this, !((App)Application.Current).IsLightTheme());
        _debounce.Tick += async (_, _) => { _debounce.Stop(); await SearchAsync(); };
        Loaded += async (_, _) => { QueryBox.Focus(); await SearchAsync(); };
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
            var result = await _network.RequestAsync<SearchUsersResponse>("SearchUsers", new SearchUsersRequest(query), "UserSearchResult");
            if (id != _requestId) return; // прийшла відповідь на застарілий запит
            _items.Clear();
            foreach (var user in result.Users) _items.Add(new UserListItem(user.UserName));
            StatusText.Text = "";
            EmptyText.Text = query.Length == 0 ? "Поки що немає інших користувачів." : "Нікого не знайдено.";
            EmptyText.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }

    private void ResultsList_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        OpenButton.IsEnabled = ResultsList.SelectedItem is UserListItem;

    private void ResultsList_MouseDoubleClick(object sender, MouseButtonEventArgs e) => Confirm();
    private void Open_Click(object sender, RoutedEventArgs e) => Confirm();

    private void Confirm()
    {
        if (ResultsList.SelectedItem is not UserListItem user) return;
        SelectedUserName = user.UserName;
        DialogResult = true;
    }
}
