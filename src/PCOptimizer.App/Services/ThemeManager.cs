using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;

namespace PCOptimizer.App.Services;

/// <summary>Follows the Windows app theme (Settings → Personalization → Colors) and switches live.</summary>
public static class ThemeManager
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private static readonly Uri LightUri = new("pack://application:,,,/PCOptimizer;component/Themes/Light.xaml", UriKind.Absolute);
    private static readonly Uri DarkUri = new("pack://application:,,,/PCOptimizer;component/Themes/Dark.xaml", UriKind.Absolute);

    public static bool IsDark { get; private set; }

    public static void Initialize(Application app)
    {
        Apply(app);
        SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color)
                app.Dispatcher.BeginInvoke(() => Apply(app));
        };
    }

    public static void Apply(Application app)
    {
        IsDark = ReadSystemDarkMode();
        var colors = new ResourceDictionary { Source = IsDark ? DarkUri : LightUri };
        var merged = app.Resources.MergedDictionaries;
        if (merged.Count > 0)
            merged[0] = colors;
        else
            merged.Add(colors);

        foreach (Window window in app.Windows)
            ApplyTitleBar(window);
    }

    public static void ApplyTitleBar(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
            return;
        var value = IsDark ? 1 : 0;
        _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref value, sizeof(int));
    }

    private static bool ReadSystemDarkMode()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int light && light == 0;
        }
        catch
        {
            return false;
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
