using Avalonia.Data.Converters;

namespace OmarchyAmp.Avalonia.ViewModels;

public static class Converters
{
    public static readonly IValueConverter IsZero = new FuncValueConverter<int, bool>(v => v == 0);
    public static readonly IValueConverter FilterHint = new FuncValueConverter<bool, string>(tracks =>
        tracks ? "Filter this station's tracks" : "Filter stations, or type a name and search online");
    public static readonly IValueConverter IsOne = new FuncValueConverter<int, bool>(v => v == 1);
    public static readonly IValueConverter Bold = new FuncValueConverter<bool, global::Avalonia.Media.FontWeight>(b => b ? global::Avalonia.Media.FontWeight.SemiBold : global::Avalonia.Media.FontWeight.Normal);
    public static readonly IValueConverter IsTwo = new FuncValueConverter<int, bool>(v => v == 2);
    public static readonly IValueConverter IsThree = new FuncValueConverter<int, bool>(v => v == 3);
}
