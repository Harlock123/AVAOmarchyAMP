using Avalonia.Data.Converters;

namespace OmarchyAmp.Avalonia.ViewModels;

public static class Converters
{
    public static readonly IValueConverter IsZero = new FuncValueConverter<int, bool>(v => v == 0);
    public static readonly IValueConverter FilterHint = new FuncValueConverter<bool, string>(tracks =>
        tracks ? "Filter this station's tracks" : "Filter stations, or type a name and search online");
    public static readonly IValueConverter IsOne = new FuncValueConverter<int, bool>(v => v == 1);
}
