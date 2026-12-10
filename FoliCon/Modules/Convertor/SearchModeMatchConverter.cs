namespace FoliCon.Modules.Convertor;

[Localizable(false)]
public sealed class SearchModeMatchConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values.Length == 2 && values[0] is string selected && values[1] is string candidate && selected == candidate;

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
