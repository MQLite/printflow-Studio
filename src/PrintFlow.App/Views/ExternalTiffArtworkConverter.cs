using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;
using PrintFlow.App.ViewModels;

namespace PrintFlow.App.Views;

public sealed class ExternalTiffArtworkConverter : IValueConverter
{
    private readonly PreviewPayloadConverter _images = new();

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var artwork = new Dictionary<Guid, ImageSource>();
        if (value is IEnumerable<ExternalTiffDraftLine> lines)
            foreach (var line in lines)
                if (_images.Convert(line.Thumbnail, typeof(ImageSource), null, culture) is ImageSource image)
                    artwork[line.Item.Id] = image;
        return artwork;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
