using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using YMMProjectManager.Application.PreviewComparison;

namespace YMMProjectManager.Presentation.Views;

internal sealed class ComparisonTimeRuler : FrameworkElement
{
    private const double LabelWidth = 44;
    private const double RightMargin = 8;
    private const double RulerHeight = 24;
    private const double TrackHeight = 18;
    private ProjectComparisonWorkspace? workspace;
    internal event Action<double>? SeekRequested;

    internal void Show(ProjectComparisonWorkspace state)
    {
        workspace = state;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing);
        var palette = SystemColors.ControlBrush;
        var text = SystemColors.ControlTextBrush;
        var line = new Pen(SystemColors.ControlDarkBrush, 1);
        double width = RenderSize.Width;
        double height = RenderSize.Height;
        drawing.DrawRectangle(palette, null, new Rect(0, 0, width, height));
        if (workspace is not { } state || width <= LabelWidth + RightMargin) return;

        double span = state.SeekMaximumSeconds;
        double trackWidth = width - LabelWidth - RightMargin;
        double Position(double seconds) => LabelWidth + trackWidth * Math.Clamp(seconds / span, 0, 1);
        void Line(double x1, double y1, double x2, double y2) => drawing.DrawLine(line, new Point(x1, y1), new Point(x2, y2));
        void Label(string value, double x, double y) =>
            drawing.DrawText(new FormattedText(value, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface("Segoe UI"), 10, text, VisualTreeHelper.GetDpi(this).PixelsPerDip), new Point(x, y));

        for (int row = 0; row <= 2; row++)
            Line(0, RulerHeight + TrackHeight * row, width, RulerHeight + TrackHeight * row);
        Line(LabelWidth, 0, LabelWidth, height);
        Label("元", 8, RulerHeight + 2);
        Label("現", 8, RulerHeight + TrackHeight + 2);
        double target = span * 86 / trackWidth;
        double unit = Math.Pow(10, Math.Floor(Math.Log10(target)));
        double step = unit * (target <= unit ? 1 : target <= 2 * unit ? 2 : target <= 5 * unit ? 5 : 10);
        for (double time = 0; time <= span; time += step)
        {
            var x = Position(time);
            Line(x, 17, x, height);
            if (x + 68 < width) Label(FormatTick(time, step), x + 2, 2);
            for (int sub = 1; sub < 5 && time + step * sub / 5 < span; sub++)
            {
                var tick = Position(time + step * sub / 5);
                Line(tick, 20, tick, RulerHeight);
            }
        }

        if (state.OriginalDuration is { } original) Track(0, original, 0, Brushes.RoyalBlue);
        foreach (var (start, end) in state.CurrentTrackRanges())
            Track(start, end, 1, Brushes.Teal);
        double cursor = Position(state.CommonSeconds);
        drawing.DrawLine(new Pen(Brushes.OrangeRed, 2), new Point(cursor, 0), new Point(cursor, height));

        void Track(double start, double end, int row, Brush color) =>
            drawing.DrawRectangle(color, null, new Rect(Position(start), RulerHeight + TrackHeight * row + 3,
                Position(end) - Position(start), TrackHeight - 6));
    }

    private static string FormatTick(double seconds, double step)
    {
        var time = seconds >= TimeSpan.MaxValue.TotalSeconds ? TimeSpan.MaxValue : TimeSpan.FromSeconds(seconds);
        return time.ToString(step < 1 ? @"hh\:mm\:ss\.ff" : time.Days > 0 ? @"d\.hh\:mm\:ss" : @"hh\:mm\:ss",
            CultureInfo.InvariantCulture);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (workspace is null || e.GetPosition(this).X < LabelWidth) return;
        CaptureMouse();
        Seek(e);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (IsMouseCaptured && e.LeftButton == MouseButtonState.Pressed) Seek(e);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (!IsMouseCaptured) return;
        Seek(e);
        ReleaseMouseCapture();
    }

    private void Seek(MouseEventArgs e)
    {
        if (workspace is not { } state || ActualWidth <= LabelWidth + RightMargin) return;
        var position = (e.GetPosition(this).X - LabelWidth) / (ActualWidth - LabelWidth - RightMargin);
        SeekRequested?.Invoke(Math.Clamp(position, 0, 1) * state.SeekMaximumSeconds);
        e.Handled = true;
    }
}
