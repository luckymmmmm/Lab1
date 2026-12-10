using System.IO;
using System.Windows;

namespace LanChat.Client;

public partial class App : Application
{
    private static string ThemeFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LanChat", "theme.txt");

    private bool _light;

    public bool IsLightTheme() => _light;

    /// <summary>Підміняє словник теми (індекс 0 в Application.Resources) — усі DynamicResource оновлюються одразу.</summary>
    public void ApplyTheme(bool light)
    {
        _light = light;
        var dictionary = new ResourceDictionary
        {
            Source = new Uri($"/LanChat.Client;component/Themes/{(light ? "Light" : "Dark")}.xaml", UriKind.Relative)
        };
        Resources.MergedDictionaries[0] = dictionary;
    }

    public static bool LoadThemePreference()
    {
        try { return File.Exists(ThemeFile) && File.ReadAllText(ThemeFile).Trim() == "light"; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public static void SaveThemePreference(bool light)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ThemeFile)!);
            File.WriteAllText(ThemeFile, light ? "light" : "dark");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
