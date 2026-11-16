using System.Windows;
using System.Windows.Controls;
using FontSelector.ViewModels;
using Microsoft.Win32;

namespace FontSelector.Views.Controls;

public partial class SearchBarControl : UserControl
{
    public SearchBarControl()
    {
        InitializeComponent();
    }

    public void FocusSearchBox()
    {
        SearchInputBox.Focus();
        SearchInputBox.SelectAll();
    }

    private async void OpenFontFileButton_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;

        var dialog = new OpenFileDialog
        {
            Title = "フォントファイルを開く（一時読み込み）",
            Filter = "フォントファイル (*.ttf;*.otf;*.ttc;*.otc)|*.ttf;*.otf;*.ttc;*.otc|すべてのファイル (*.*)|*.*",
            Multiselect = true
        };

        if (dialog.ShowDialog(Window.GetWindow(this)) == true && dialog.FileNames.Length > 0)
        {
            await vm.LoadLocalFontsAsync(dialog.FileNames);
        }
    }
}
