using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;

namespace Raven.Converters;

public partial class HideElementConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) =>
        IsEmptyOrZero(value) ? Visibility.Collapsed : Visibility.Visible;

    private static bool IsEmptyOrZero(object value)
    {
        if (value is null)
        {
            return true;
        }

        if (value is string s)
        {
            return string.IsNullOrWhiteSpace(s);
        }

        if (value is System.Collections.ICollection collection)
        {
            return collection.Count == 0;
        }

        return value switch
        {
            byte v => v == 0,
            sbyte v => v == 0,
            short v => v == 0,
            ushort v => v == 0,
            int v => v == 0,
            uint v => v == 0,
            long v => v == 0,
            ulong v => v == 0,
            float v => v == 0,
            double v => v == 0,
            decimal v => v == 0,
            _ => false,
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
    {
        throw new NotImplementedException();
    }
}
