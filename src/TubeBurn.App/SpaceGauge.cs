using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using TubeBurn.App.ViewModels;

namespace TubeBurn.App;

/// <summary>A bar showing how much of the disc each submenu takes.</summary>
public sealed class SpaceGauge : Control
{
    public static readonly StyledProperty<IReadOnlyList<SpaceSegment>?> SegmentsProperty =
        AvaloniaProperty.Register<SpaceGauge, IReadOnlyList<SpaceSegment>?>(nameof(Segments));

    private static readonly IBrush Track = new SolidColorBrush(Color.Parse("#35312D"));

    static SpaceGauge() => AffectsRender<SpaceGauge>(SegmentsProperty);

    public IReadOnlyList<SpaceSegment>? Segments
    {
        get => GetValue(SegmentsProperty);
        set => SetValue(SegmentsProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        using var clip = context.PushClip(new RoundedRect(bounds, bounds.Height / 2));
        context.FillRectangle(Track, bounds);
        var x = 0d;
        foreach (var segment in Segments ?? [])
        {
            var width = segment.Share * bounds.Width;
            context.FillRectangle(segment.Brush, new Rect(x, 0, Math.Max(1, width - 2), bounds.Height));
            x += width;
        }
    }
}
