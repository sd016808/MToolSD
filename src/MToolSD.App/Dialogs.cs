using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace MToolSD.App;

/// <summary>簡單的對話框與檔案選擇。</summary>
public static class Dialogs
{
    private static IStorageProvider? Storage => App.MainWindow?.StorageProvider;

    public static async Task<string?> PickFileAsync(string title, params (string Name, string[] Patterns)[] filters)
    {
        if (Storage == null) return null;
        var res = await Storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter = filters.Select(f => new FilePickerFileType(f.Name) { Patterns = f.Patterns }).ToList(),
        });
        return res.Count > 0 ? res[0].TryGetLocalPath() : null;
    }

    public static async Task<string?> PickFolderAsync(string title)
    {
        if (Storage == null) return null;
        var res = await Storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, AllowMultiple = false });
        return res.Count > 0 ? res[0].TryGetLocalPath() : null;
    }

    public static async Task<string?> SaveFileAsync(string title, string suggestedName, string? startDir, params (string Name, string[] Patterns)[] filters)
    {
        if (Storage == null) return null;
        IStorageFolder? start = null;
        if (startDir != null && Directory.Exists(startDir)) start = await Storage.TryGetFolderFromPathAsync(startDir);
        var res = await Storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedName,
            SuggestedStartLocation = start,
            FileTypeChoices = filters.Select(f => new FilePickerFileType(f.Name) { Patterns = f.Patterns }).ToList(),
        });
        return res?.TryGetLocalPath();
    }

    public static Task<bool> ConfirmAsync(string title, string message, string ok = "確定", bool danger = false) =>
        ShowAsync(title, message, ok, "取消", danger);

    public static Task InfoAsync(string title, string message) => ShowAsync(title, message, "確定", null, false);

    private static async Task<bool> ShowAsync(string title, string message, string ok, string? cancel, bool danger)
    {
        if (App.MainWindow == null) return false;
        var result = false;
        var win = new Window
        {
            Title = title,
            Width = 460,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
        };
        var okButton = new Button { Content = ok, MinWidth = 80, IsDefault = true };
        okButton.Classes.Add(danger ? "danger" : "primary");
        okButton.Click += (_, _) => { result = true; win.Close(); };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        if (cancel != null)
        {
            var cancelButton = new Button { Content = cancel, MinWidth = 80, IsCancel = true };
            cancelButton.Click += (_, _) => win.Close();
            buttons.Children.Add(cancelButton);
        }
        buttons.Children.Add(okButton);
        win.Content = new StackPanel
        {
            Margin = new Thickness(18),
            Spacing = 16,
            Children =
            {
                new SelectableTextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxHeight = 420 },
                buttons,
            },
        };
        await win.ShowDialog(App.MainWindow);
        return result;
    }

    /// <summary>多行文字編輯對話框（詞彙表等）。回傳 null 表示取消。</summary>
    public static async Task<string?> EditTextAsync(string title, string hint, string text)
    {
        if (App.MainWindow == null) return null;
        string? result = null;
        var box = new TextBox
        {
            Text = text,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            Height = 360,
            FontFamily = (FontFamily)Application.Current!.FindResource("MonoFont")!,
        };
        var win = new Window
        {
            Title = title,
            Width = 640,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
        };
        var ok = new Button { Content = "儲存", MinWidth = 80 };
        ok.Classes.Add("primary");
        ok.Click += (_, _) => { result = box.Text ?? ""; win.Close(); };
        var cancel = new Button { Content = "取消", MinWidth = 80, IsCancel = true };
        cancel.Click += (_, _) => win.Close();
        win.Content = new StackPanel
        {
            Margin = new Thickness(16),
            Spacing = 10,
            Children =
            {
                new TextBlock { Text = hint, TextWrapping = TextWrapping.Wrap, Foreground = Brushes.DimGray },
                box,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, ok } },
            },
        };
        await win.ShowDialog(App.MainWindow);
        return result;
    }
}
