using Avalonia.Data.Converters;
using Avalonia.Media;

namespace MToolSD.App.ViewModels;

public static class Converters
{
    public static readonly IValueConverter BoolToBold =
        new FuncValueConverter<bool, FontWeight>(b => b ? FontWeight.SemiBold : FontWeight.Normal);
}
