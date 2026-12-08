using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace SystemReduct.UI
{
    /// <summary>
    /// Medidor circular vetorial moderno (ArcSegment) para exibir % de uso de cada componente.
    /// </summary>
    public class GaugeControl : Grid
    {
        private readonly Path _arcPath;
        private readonly TextBlock _valueText;
        private readonly TextBlock _labelText;
        private readonly double _size;
        private readonly double _stroke;

        public GaugeControl(double size, double stroke, SolidColorBrush accent, string bottomLabel)
        {
            _size = size;
            _stroke = stroke;
            Width = size;
            Height = size;

            Ellipse track = new Ellipse();
            track.Width = size - stroke;
            track.Height = size - stroke;
            track.Stroke = Theme.BrushFromHex("#243044");
            track.StrokeThickness = stroke;
            track.HorizontalAlignment = HorizontalAlignment.Center;
            track.VerticalAlignment = VerticalAlignment.Center;
            Children.Add(track);

            _arcPath = new Path();
            _arcPath.Stroke = accent;
            _arcPath.StrokeThickness = stroke;
            _arcPath.StrokeStartLineCap = PenLineCap.Round;
            _arcPath.StrokeEndLineCap = PenLineCap.Round;
            Children.Add(_arcPath);

            StackPanel center = new StackPanel();
            center.VerticalAlignment = VerticalAlignment.Center;
            center.HorizontalAlignment = HorizontalAlignment.Center;

            _valueText = new TextBlock();
            _valueText.Text = "0%";
            _valueText.FontFamily = Theme.FontUi;
            _valueText.FontSize = size * 0.22;
            _valueText.FontWeight = FontWeights.Bold;
            _valueText.Foreground = Theme.TextPrimary;
            _valueText.HorizontalAlignment = HorizontalAlignment.Center;
            center.Children.Add(_valueText);

            if (!string.IsNullOrEmpty(bottomLabel))
            {
                _labelText = new TextBlock();
                _labelText.Text = bottomLabel;
                _labelText.FontFamily = Theme.FontUi;
                _labelText.FontSize = 10.5;
                _labelText.Foreground = Theme.TextSecondary;
                _labelText.HorizontalAlignment = HorizontalAlignment.Center;
                center.Children.Add(_labelText);
            }

            Children.Add(center);
            SetValue(0, "0%");
        }

        public void SetValue(double percent, string displayText)
        {
            if (percent < 0) percent = 0;
            if (percent > 100) percent = 100;

            _valueText.Text = displayText ?? string.Format("{0:F0}%", percent);

            if (percent <= 0.5)
            {
                _arcPath.Data = null;
                return;
            }

            // Evita 360 graus exatos onde inicio == fim
            double clamped = percent >= 99.6 ? 99.6 : percent;
            double angleRad = (clamped / 100.0) * 2.0 * Math.PI;

            double cx = _size / 2.0;
            double cy = _size / 2.0;
            double r = (_size - _stroke) / 2.0;

            double startAngle = -Math.PI / 2.0;
            double endAngle = startAngle + angleRad;

            Point start = new Point(cx + r * Math.Cos(startAngle), cy + r * Math.Sin(startAngle));
            Point end = new Point(cx + r * Math.Cos(endAngle), cy + r * Math.Sin(endAngle));

            ArcSegment arc = new ArcSegment();
            arc.Point = end;
            arc.Size = new Size(r, r);
            arc.IsLargeArc = clamped > 50.0;
            arc.SweepDirection = SweepDirection.Clockwise;

            PathFigure fig = new PathFigure();
            fig.StartPoint = start;
            fig.Segments.Add(arc);

            PathGeometry geo = new PathGeometry();
            geo.Figures.Add(fig);
            _arcPath.Data = geo;
        }
    }
}
