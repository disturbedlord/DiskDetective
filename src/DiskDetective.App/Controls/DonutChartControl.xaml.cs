using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace DiskDetective.App.Controls;

public sealed record DonutSlice(string Label, double Value, Brush Fill, string Tooltip);

public partial class DonutChartControl : UserControl
{
    public static readonly DependencyProperty SlicesProperty =
        DependencyProperty.Register(
            nameof(Slices),
            typeof(IReadOnlyList<DonutSlice>),
            typeof(DonutChartControl),
            new PropertyMetadata(null, OnVisualDataChanged));

    public static readonly DependencyProperty CenterTitleProperty =
        DependencyProperty.Register(
            nameof(CenterTitle),
            typeof(string),
            typeof(DonutChartControl),
            new PropertyMetadata(string.Empty, OnTextChanged));

    public static readonly DependencyProperty CenterSubtitleProperty =
        DependencyProperty.Register(
            nameof(CenterSubtitle),
            typeof(string),
            typeof(DonutChartControl),
            new PropertyMetadata(string.Empty, OnTextChanged));

    public static readonly DependencyProperty ThicknessProperty =
        DependencyProperty.Register(
            nameof(Thickness),
            typeof(double),
            typeof(DonutChartControl),
            new PropertyMetadata(24.0, OnVisualDataChanged));

    public IReadOnlyList<DonutSlice>? Slices
    {
        get => (IReadOnlyList<DonutSlice>?)GetValue(SlicesProperty);
        set => SetValue(SlicesProperty, value);
    }

    public string CenterTitle
    {
        get => (string)GetValue(CenterTitleProperty);
        set => SetValue(CenterTitleProperty, value);
    }

    public string CenterSubtitle
    {
        get => (string)GetValue(CenterSubtitleProperty);
        set => SetValue(CenterSubtitleProperty, value);
    }

    public double Thickness
    {
        get => (double)GetValue(ThicknessProperty);
        set => SetValue(ThicknessProperty, value);
    }

    public DonutChartControl()
    {
        InitializeComponent();
    }

    private static void OnVisualDataChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((DonutChartControl)d).RenderChart();

    private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var ctrl = (DonutChartControl)d;
        ctrl.CenterTitleText.Text = ctrl.CenterTitle ?? string.Empty;
        ctrl.CenterSubtitleText.Text = ctrl.CenterSubtitle ?? string.Empty;
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e) => RenderChart();

    private void RenderChart()
    {
        RingCanvas.Children.Clear();
        CenterTitleText.Text = CenterTitle ?? string.Empty;
        CenterSubtitleText.Text = CenterSubtitle ?? string.Empty;

        var size = Math.Min(ActualWidth, ActualHeight);
        if (double.IsNaN(size) || size < 40)
        {
            size = 160;
        }

        RingCanvas.Width = size;
        RingCanvas.Height = size;

        var stroke = Math.Clamp(Thickness, 8, size * 0.35);
        var radius = (size - stroke) / 2.0 - 2.0;
        var cx = size / 2.0;
        var cy = size / 2.0;

        var valid = (Slices ?? []).Where(s => double.IsFinite(s.Value) && s.Value > 0).ToList();
        var total = valid.Sum(s => s.Value);
        if (valid.Count == 0 || total <= 0)
        {
            var emptyRing = new Ellipse
            {
                Width = radius * 2,
                Height = radius * 2,
                Stroke = Application.Current?.TryFindResource("BorderBrushSubtle") as Brush ?? Brushes.LightGray,
                StrokeThickness = stroke
            };
            Canvas.SetLeft(emptyRing, cx - radius);
            Canvas.SetTop(emptyRing, cy - radius);
            RingCanvas.Children.Add(emptyRing);
            return;
        }

        // Single dominant slice (> 99.5%): draw a full ellipse since ArcSegment can't span 360 degrees.
        if (valid.Count == 1 || valid[0].Value / total >= 0.995)
        {
            var only = valid[0];
            var fullRing = new Ellipse
            {
                Width = radius * 2,
                Height = radius * 2,
                Stroke = only.Fill,
                StrokeThickness = stroke,
                ToolTip = only.Tooltip
            };
            Canvas.SetLeft(fullRing, cx - radius);
            Canvas.SetTop(fullRing, cy - radius);
            RingCanvas.Children.Add(fullRing);
            return;
        }

        double currentAngle = -90.0; // Start at 12 o'clock
        foreach (var slice in valid)
        {
            var fraction = slice.Value / total;
            if (fraction < 0.004)
            {
                continue;
            }

            var sweep = Math.Min(359.8, fraction * 360.0);
            var endAngle = currentAngle + sweep;

            var startPt = PolarToCartesian(cx, cy, radius, currentAngle);
            var endPt = PolarToCartesian(cx, cy, radius, endAngle);

            var figure = new PathFigure
            {
                StartPoint = startPt,
                IsClosed = false,
                Segments =
                {
                    new ArcSegment(
                        endPt,
                        new Size(radius, radius),
                        rotationAngle: 0,
                        isLargeArc: sweep > 180.0,
                        SweepDirection.Clockwise,
                        isStroked: true)
                }
            };

            var path = new Path
            {
                Data = new PathGeometry { Figures = { figure } },
                Stroke = slice.Fill,
                StrokeThickness = stroke,
                StrokeStartLineCap = PenLineCap.Flat,
                StrokeEndLineCap = PenLineCap.Flat,
                ToolTip = slice.Tooltip
            };

            RingCanvas.Children.Add(path);
            currentAngle = endAngle;
        }
    }

    private static Point PolarToCartesian(double cx, double cy, double r, double angleDegrees)
    {
        var rad = angleDegrees * Math.PI / 180.0;
        return new Point(cx + r * Math.Cos(rad), cy + r * Math.Sin(rad));
    }
}
