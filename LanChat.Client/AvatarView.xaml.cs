using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace LanChat.Client;

/// <summary>Круглий аватар: фото користувача або літера на градієнті.</summary>
public partial class AvatarView : UserControl
{
    public static readonly DependencyProperty PhotoProperty = DependencyProperty.Register(
        nameof(Photo), typeof(ImageSource), typeof(AvatarView), new PropertyMetadata(null, OnChanged));

    public static readonly DependencyProperty InitialProperty = DependencyProperty.Register(
        nameof(Initial), typeof(string), typeof(AvatarView), new PropertyMetadata("•", OnChanged));

    public ImageSource? Photo
    {
        get => (ImageSource?)GetValue(PhotoProperty);
        set => SetValue(PhotoProperty, value);
    }

    public string Initial
    {
        get => (string)GetValue(InitialProperty);
        set => SetValue(InitialProperty, value);
    }

    public AvatarView()
    {
        InitializeComponent();
        Refresh();
    }

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((AvatarView)d).Refresh();

    private void Refresh()
    {
        if (PhotoEllipse is null || InitialText is null) return;
        var photo = Photo;
        PhotoEllipse.Fill = photo is null ? null : new ImageBrush(photo) { Stretch = Stretch.UniformToFill };
        PhotoEllipse.Visibility = photo is null ? Visibility.Collapsed : Visibility.Visible;
        InitialText.Text = string.IsNullOrEmpty(Initial) ? "•" : Initial;
        InitialText.Visibility = photo is null ? Visibility.Visible : Visibility.Collapsed;
    }
}
