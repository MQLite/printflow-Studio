using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.App.Views;

public partial class PrnLayoutView : UserControl
{
    public PrnLayoutView() => InitializeComponent();
}

/// <summary>Draws the entire page in millimetres with a uniform scale. The tick follows the original top edge.</summary>
public sealed class PrnPreviewCanvas : FrameworkElement
{
    public static readonly DependencyProperty LayoutProperty = DependencyProperty.Register(nameof(Layout),
        typeof(PrnLayout), typeof(PrnPreviewCanvas), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public PrnLayout? Layout { get => (PrnLayout?)GetValue(LayoutProperty); set => SetValue(LayoutProperty, value); }
    public static readonly DependencyProperty ArtworkProperty = DependencyProperty.Register(nameof(Artwork),
        typeof(IReadOnlyDictionary<Guid, ImageSource>), typeof(PrnPreviewCanvas),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public IReadOnlyDictionary<Guid, ImageSource>? Artwork
    {
        get => (IReadOnlyDictionary<Guid, ImageSource>?)GetValue(ArtworkProperty);
        set => SetValue(ArtworkProperty, value);
    }

    internal static Point OriginalTopEdge(Rect rect, int angle) => angle == 0
        ? new Point(rect.Left + rect.Width / 2, rect.Top) : new Point(rect.Left, rect.Top + rect.Height / 2);

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (Layout is not { } page || ActualWidth <= 6 || ActualHeight <= 6) return;
        var scale = Math.Min((ActualWidth - 6) / page.PageWidthMm, (ActualHeight - 6) / page.HeightMm);
        var x = (ActualWidth - page.PageWidthMm * scale) / 2;
        var y = (ActualHeight - page.HeightMm * scale) / 2;
        var pen = new Pen(Brushes.DarkSlateGray, 1);
        dc.DrawRectangle(Brushes.White, pen, new Rect(x, y, page.PageWidthMm * scale, page.HeightMm * scale));
        foreach (var p in page.Placements)
        {
            var rect = new Rect(x + p.XMm * scale, y + p.YMm * scale, p.WidthMm * scale, p.HeightMm * scale);
            if (Artwork?.TryGetValue(p.ReviewId.Value, out var image) == true)
            {
                if (p.RotationDegrees == 90)
                {
                    var center = new Point(rect.Left + rect.Width / 2, rect.Top + rect.Height / 2);
                    dc.PushTransform(new RotateTransform(-90, center.X, center.Y));
                    dc.DrawImage(image, new Rect(center.X - rect.Height / 2, center.Y - rect.Width / 2, rect.Height, rect.Width));
                    dc.Pop();
                }
                else dc.DrawImage(image, rect);
                dc.DrawRectangle(null, pen, rect);
                continue;
            }
            dc.DrawRectangle(p.RotationDegrees == 0 ? Brushes.LightBlue : Brushes.PaleGoldenrod, pen, rect);
            var mark = OriginalTopEdge(rect, p.RotationDegrees);
            dc.DrawLine(pen, new Point(rect.Left + rect.Width / 2, rect.Top + rect.Height / 2), mark);
        }
    }
}
