using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace SystemReduct.UI
{
    /// <summary>
    /// Grafico sparkline com linha suave e preenchimento em gradiente para historico em tempo real.
    /// </summary>
    public class SparklineCanvas : Canvas
    {
        private readonly Polyline _line;
        private readonly Polygon _area;
        private readonly Line _midGrid;
        private double[] _lastValues;

        public SparklineCanvas(Color accentColor, double height)
        {
            Height = height;
            ClipToBounds = true;
            Background = Brushes.Transparent;

            _midGrid = new Line();
            _midGrid.Stroke = Theme.BrushFromHex("#1F293B");
            _midGrid.StrokeThickness = 1;
            _midGrid.StrokeDashArray = new DoubleCollection(new double[] { 3, 3 });
            Children.Add(_midGrid);

            LinearGradientBrush grad = new LinearGradientBrush();
            grad.StartPoint = new Point(0, 0);
            grad.EndPoint = new Point(0, 1);
            grad.GradientStops.Add(new GradientStop(Color.FromArgb(95, accentColor.R, accentColor.G, accentColor.B), 0.0));
            grad.GradientStops.Add(new GradientStop(Color.FromArgb(6, accentColor.R, accentColor.G, accentColor.B), 1.0));
            grad.Freeze();

            _area = new Polygon();
            _area.Fill = grad;
            Children.Add(_area);

            SolidColorBrush strokeBrush = new SolidColorBrush(accentColor);
            strokeBrush.Freeze();

            _line = new Polyline();
            _line.Stroke = strokeBrush;
            _line.StrokeThickness = 1.8;
            _line.StrokeLineJoin = PenLineJoin.Round;
            Children.Add(_line);

            SizeChanged += delegate { Redraw(); };
        }

        public void UpdateData(double[] values)
        {
            _lastValues = values;
            Redraw();
        }

        private void Redraw()
        {
            double w = ActualWidth;
            double h = ActualHeight;
            if (w <= 4 || h <= 4 || _lastValues == null || _lastValues.Length < 2) return;

            _midGrid.X1 = 0;
            _midGrid.X2 = w;
            _midGrid.Y1 = h * 0.5;
            _midGrid.Y2 = h * 0.5;

            PointCollection linePts = new PointCollection(_lastValues.Length);
            PointCollection areaPts = new PointCollection(_lastValues.Length + 2);

            double stepX = w / (_lastValues.Length - 1);
            double topPad = 3.0;
            double usableH = Math.Max(1.0, h - topPad - 2.0);

            areaPts.Add(new Point(0, h));

            for (int i = 0; i < _lastValues.Length; i++)
            {
                double v = _lastValues[i];
                if (v < 0) v = 0;
                if (v > 100) v = 100;

                double x = i * stepX;
                double y = topPad + (1.0 - (v / 100.0)) * usableH;

                Point pt = new Point(x, y);
                linePts.Add(pt);
                areaPts.Add(pt);
            }

            areaPts.Add(new Point(w, h));

            _line.Points = linePts;
            _area.Points = areaPts;
        }
    }
}
