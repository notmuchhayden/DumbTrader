using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace DumbTrader.Services;

internal enum Appearance { Light, Dark }

internal sealed class ApplicationTheme(Application application, string preferenceFile)
{
    private ResourceDictionary? _palette;
    internal Appearance Current { get; private set; } = Appearance.Dark;

    internal void Load()
    {
        var appearance = Appearance.Dark;
        try
        {
            if (File.Exists(preferenceFile) && File.ReadAllText(preferenceFile).Trim() == nameof(Appearance.Light))
                appearance = Appearance.Light;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning("Unable to read the saved appearance: {0}", ex.Message);
        }
        Apply(appearance);
    }

    internal void Select(Appearance appearance)
    {
        if (appearance == Current && _palette is not null) return;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(preferenceFile))!);
        var temporary = preferenceFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, appearance.ToString());
            File.Move(temporary, preferenceFile, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
        Apply(appearance);
    }

    private void Apply(Appearance appearance)
    {
        var palette = new ResourceDictionary
        {
            Source = new Uri($"/DumbTrader;component/Views/Themes/{appearance}.xaml", UriKind.Relative)
        };
#pragma warning disable WPF0001 // .NET 9 Fluent styles and window chrome follow the selected mode.
        application.ThemeMode = appearance == Appearance.Dark ? ThemeMode.Dark : ThemeMode.Light;
#pragma warning restore WPF0001
        var dictionaries = application.Resources.MergedDictionaries;
        var existing = _palette is null ? -1 : dictionaries.IndexOf(_palette);
        if (existing < 0) dictionaries.Add(palette);
        else dictionaries[existing] = palette;
        _palette = palette;
        Current = appearance;
    }

    internal MenuItem CreateMenu()
    {
        var menu = new MenuItem { Header = "테마" };
        var light = new MenuItem { Header = "라이트 (Light)", IsCheckable = true };
        var dark = new MenuItem { Header = "다크 (Dark)", IsCheckable = true };
        menu.Items.Add(light);
        menu.Items.Add(dark);

        void Sync()
        {
            light.IsChecked = Current == Appearance.Light;
            dark.IsChecked = Current == Appearance.Dark;
        }
        void Choose(Appearance appearance)
        {
            try { Select(appearance); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                MessageBox.Show("테마 설정을 저장할 수 없습니다.", "테마", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            Sync();
        }

        menu.SubmenuOpened += (_, _) => Sync();
        light.Click += (_, _) => Choose(Appearance.Light);
        dark.Click += (_, _) => Choose(Appearance.Dark);
        Sync();
        return menu;
    }
}
