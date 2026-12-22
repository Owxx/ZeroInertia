using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace SystemOptimizer.Components
{
    public partial class MiniRingGauge : UserControl
    {
        public static readonly DependencyProperty PercentageProperty =
            DependencyProperty.Register(nameof(Percentage), typeof(double), typeof(MiniRingGauge),
                new PropertyMetadata(double.NaN, OnVisualPropertyChanged));

        public static readonly DependencyProperty RingBrushProperty =
            DependencyProperty.Register(nameof(RingBrush), typeof(Brush), typeof(MiniRingGauge),
                new PropertyMetadata(null, OnVisualPropertyChanged));

        public static readonly DependencyProperty TrackBrushProperty =
            DependencyProperty.Register(nameof(TrackBrush), typeof(Brush), typeof(MiniRingGauge),
                new PropertyMetadata(null, OnVisualPropertyChanged));

        public static readonly DependencyProperty RingSizeProperty =
            DependencyProperty.Register(nameof(RingSize), typeof(double), typeof(MiniRingGauge),
                new PropertyMetadata(22.0, OnVisualPropertyChanged));

        public static readonly DependencyProperty StrokeThicknessProperty =
            DependencyProperty.Register(nameof(StrokeThickness), typeof(double), typeof(MiniRingGauge),
                new PropertyMetadata(3.0, OnVisualPropertyChanged));

        public double Percentage
        {
            get => (double)GetValue(PercentageProperty);
            set => SetValue(PercentageProperty, value);
        }

        public Brush? RingBrush
        {
            get => (Brush?)GetValue(RingBrushProperty);
            set => SetValue(RingBrushProperty, value);
        }

        public Brush? TrackBrush
        {
            get => (Brush?)GetValue(TrackBrushProperty);
            set => SetValue(TrackBrushProperty, value);
        }

        public double RingSize
        {
            get => (double)GetValue(RingSizeProperty);
            set => SetValue(RingSizeProperty, value);
        }

        public double StrokeThickness
        {
            get => (double)GetValue(StrokeThicknessProperty);
            set => SetValue(StrokeThicknessProperty, value);
        }

        public MiniRingGauge()
        {
            InitializeComponent();
            Loaded += (_, _) => RebuildGeometry();
            RebuildGeometry();
        }

        private static void OnVisualPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is MiniRingGauge gauge)
            {
                gauge.RebuildGeometry();
            }
        }

        internal void RebuildGeometry()
        {
            double size = double.IsFinite(RingSize) ? Math.Clamp(RingSize, 12.0, 96.0) : 22.0;
            double stroke = double.IsFinite(StrokeThickness) ? Math.Clamp(StrokeThickness, 1.5, size * 0.35) : 3.0;

            RootGrid.Width = size;
            RootGrid.Height = size;
            TrackEllipse.StrokeThickness = stroke;
            ValueArcPath.StrokeThickness = stroke;

            if (TrackBrush != null) TrackEllipse.Stroke = TrackBrush;
            else TrackEllipse.SetResourceReference(Shape.StrokeProperty, "BorderMuted");

            if (RingBrush != null) ValueArcPath.Stroke = RingBrush;
            else ValueArcPath.SetResourceReference(Shape.StrokeProperty, "AccentPrimary");

            double pct = Percentage;
            if (!double.IsFinite(pct) || pct <= 0.0)
            {
                ValueArcPath.Data = null;
                ValueArcPath.Visibility = Visibility.Collapsed;
                return;
            }

            pct = Math.Clamp(pct, 0.0, 100.0);
            double sweep = (pct / 100.0) * 359.9;
            if (sweep < 1.0) sweep = 1.0;

            double radius = Math.Max(1.0, (size - stroke) / 2.0);
            double cx = size / 2.0;
            double cy = size / 2.0;
            double startRad = -Math.PI / 2.0;
            double endRad = ((-90.0 + sweep) * Math.PI) / 180.0;

            double x1 = cx + radius * Math.Cos(startRad);
            double y1 = cy + radius * Math.Sin(startRad);
            double x2 = cx + radius * Math.Cos(endRad);
            double y2 = cy + radius * Math.Sin(endRad);

            var figure = new PathFigure
            {
                StartPoint = new Point(x1, y1),
                IsClosed = false
            };
            figure.Segments.Add(new ArcSegment
            {
                Point = new Point(x2, y2),
                Size = new Size(radius, radius),
                IsLargeArc = sweep > 180.0,
                SweepDirection = SweepDirection.Clockwise
            });

            var geometry = new PathGeometry();
            geometry.Figures.Add(figure);
            geometry.Freeze();

            ValueArcPath.Data = geometry;
            ValueArcPath.Visibility = Visibility.Visible;
        }
    }
}
