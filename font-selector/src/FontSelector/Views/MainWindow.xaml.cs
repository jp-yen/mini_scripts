using System.Windows;
using System.Windows.Input;
using FontSelector.Services;
using FontSelector.ViewModels;

namespace FontSelector.Views;

/// <summary>
/// MainWindow code-behind.
/// View initialization is delegated to UserControls and ThemeService handles native DWM title bar theming.
/// </summary>
public partial class MainWindow : Window
{
    private readonly IThemeService _themeService;
    private readonly Action<string> _themeChangedHandler;

    public MainWindow(MainViewModel viewModel, IThemeService themeService)
    {
        InitializeComponent();
        DataContext = viewModel;
        _themeService = themeService;

        if (Icon == null)
        {
            try
            {
                Icon = new System.Windows.Media.Imaging.BitmapImage(new Uri("pack://application:,,,/app.ico", UriKind.Absolute));
            }
            catch
            {
                try
                {
                    Icon = new System.Windows.Media.Imaging.BitmapImage(new Uri("pack://application:,,,/app.png", UriKind.Absolute));
                }
                catch
                {
                    // Ignore if resource cannot be loaded
                }
            }
        }

        _themeChangedHandler = _ =>
        {
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Normal, () => _themeService.ApplyTitleBarTheme(this));
        };
        _themeService.ThemeChanged += _themeChangedHandler;

        SourceInitialized += (s, e) => _themeService.ApplyTitleBarTheme(this);
        PreviewKeyDown += MainWindow_PreviewKeyDown;
        Closed += (s, e) => _themeService.ThemeChanged -= _themeChangedHandler;
    }

    private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            SearchBar.FocusSearchBox();
            e.Handled = true;
        }
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] files &&
            files.Any(MainViewModel.IsSupportedFontFile))
        {
            e.Effects = DragDropEffects.Copy;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        if (!e.Data.GetDataPresent(DataFormats.FileDrop) ||
            e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;

        var fontFiles = files.Where(MainViewModel.IsSupportedFontFile).ToArray();
        if (fontFiles.Length > 0)
        {
            await vm.LoadLocalFontsAsync(fontFiles);
        }
    }

    public void UpdateTitleBarTheme() => _themeService.ApplyTitleBarTheme(this);

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        _themeService.ApplyTitleBarTheme(this);
        if (DataContext is MainViewModel vm)
        {
            await vm.InitializeAsync();
        }
    }
}
