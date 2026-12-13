using Avalonia.Controls;
using Avalonia.Input;
using MToolSD.App.ViewModels;

namespace MToolSD.App.Views;

public partial class TranslateView : UserControl
{
    public TranslateView()
    {
        InitializeComponent();
        Grid.SelectionChanged += (_, _) =>
        {
            if (DataContext is not TranslateViewModel vm) return;
            vm.SelectedRows.Clear();
            foreach (var item in Grid.SelectedItems)
                if (item is EntryRow row) vm.SelectedRows.Add(row);
        };
        EditBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && e.KeyModifiers.HasFlag(KeyModifiers.Control) && DataContext is TranslateViewModel vm)
            {
                vm.SaveEditCommand.Execute(null);
                e.Handled = true;
            }
        };
    }
}
