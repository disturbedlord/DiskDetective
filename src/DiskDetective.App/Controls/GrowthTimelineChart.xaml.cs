using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using DiskDetective.Core.Models;
using DiskDetective.Core.Services;

namespace DiskDetective.App.Controls;

public partial class GrowthTimelineChart : UserControl
{
    public static readonly DependencyProperty PointsProperty =
        DependencyProperty.Register(
            nameof(Points),
            typeof(IEnumerable<StorageSnapshotRecord>),
            typeof(GrowthTimelineChart),
            new PropertyMetadata(null, OnPointsChanged));

    public IEnumerable<StorageSnapshotRecord>? Points
    {
        get => (IEnumerable<StorageSnapshotRecord>?)GetValue(PointsProperty);
        set => SetValue(PointsProperty, value);
    }

    public GrowthTimelineChart()
    {
        InitializeComponent();
        Loaded += (_, _) => Redraw();
    }

    private static void OnPointsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not GrowthTimelineChart chart)
        {
            return;
        }

        if (e.OldValue is INotifyCollectionChanged oldCol)
        {
            oldCol.CollectionChanged -= chart.OnCollectionChanged;
        }

        if (e.NewValue is INotifyCollectionChanged newCol)
        {
            newCol.CollectionChanged += chart.OnCollectionChanged;
        }

        chart.Redraw();
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => Redraw();

    private void ChartCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => Redraw();

    private void Redraw()
    {
        ChartCanvas.Children.Clear();
        var rawItems = Points?.ToList() ?? new List<StorageSnapshotRecord>();
        if (rawItems.Count == 0)
        {
            EmptyText.Visibility = Visibility.Visible;
            return;
        }

        // Bucket to 1 clean node per hour (taking the latest snapshot within each hour so the current hour stays live).
        var items = rawItems
            .GroupBy(p =>
            {
                var local = p.Timestamp.ToLocalTime();
                return new DateTime(local.Year, local.Month, local.Day, local.Hour, 0, 0);
            })
            .OrderBy(g => g.Key)
            .Select(g => g.OrderBy(p => p.Timestamp).Last())
            .ToList();

        EmptyText.Visibility = Visibility.Collapsed;

        var width = ChartCanvas.ActualWidth;
        var height = ChartCanvas.ActualHeight;
        if (width < 80 || height < 60)
        {
            return;
        }

        const double leftPad = 56;
        const double rightPad = 14;
        const double topPad = 12;
        const double bottomPad = 24;
        var plotW = Math.Max(10, width - leftPad - rightPad);
        var plotH = Math.Max(10, height - topPad - bottomPad);

        var accent = TryFindResource("AccentBrush") as Brush ?? Brushes.SteelBlue;
        var gridBrush = TryFindResource("BorderBrushSubtle") as Brush ?? Brushes.LightGray;
        var textMuted = TryFindResource("TextMuted") as Brush ?? Brushes.Gray;

        var minUsed = items.Min(p => p.UsedBytes);
        var maxUsed = items.Max(p => p.UsedBytes);
        if (maxUsed <= minUsed)
        {
            var pad = Math.Max(100L * 1024 * 1024, (long)(maxUsed * 0.01));
            minUsed = Math.Max(0, minUsed - pad);
            maxUsed += pad;
        }
        else
        {
            var span = maxUsed - minUsed;
            minUsed = Math.Max(0, minUsed - span / 8);
            maxUsed += span / 8;
        }

        var yRange = Math.Max(1.0, maxUsed - minUsed);

        // Horizontal gridlines + Y labels (3 lines: max, mid, min)
        for (var i = 0; i < 3; i++)
        {
            var frac = i / 2.0;
            var y = topPad + frac * plotH;
            var valBytes = (long)(maxUsed - frac * yRange);

            var line = new Line
            {
                X1 = leftPad,
                X2 = leftPad + plotW,
                Y1 = y,
                Y2 = y,
                Stroke = gridBrush,
                StrokeThickness = 1,
                StrokeDashArray = new DoubleCollection { 3, 3 }
            };
            ChartCanvas.Children.Add(line);

            var label = new TextBlock
            {
                Text = PathUtil.FormatBytes(valBytes),
                FontSize = 10,
                Foreground = textMuted,
                FontFamily = new FontFamily("Cascadia Mono, Consolas")
            };
            Canvas.SetLeft(label, 2);
            Canvas.SetTop(label, y - 7);
            ChartCanvas.Children.Add(label);
        }

        var polyPoints = new PointCollection();
        var areaPoints = new PointCollection();
        var count = items.Count;

        for (var i = 0; i < count; i++)
        {
            var p = items[i];
            var x = count == 1
                ? leftPad + plotW / 2.0
                : leftPad + (double)i / (count - 1) * plotW;
            var y = topPad + (1.0 - (p.UsedBytes - minUsed) / yRange) * plotH;
            polyPoints.Add(new Point(x, y));
            areaPoints.Add(new Point(x, y));
        }

        if (count >= 2)
        {
            areaPoints.Add(new Point(polyPoints[^1].X, topPad + plotH));
            areaPoints.Add(new Point(polyPoints[0].X, topPad + plotH));

            var area = new Polygon
            {
                Points = areaPoints,
                Fill = accent,
                Opacity = 0.12
            };
            ChartCanvas.Children.Add(area);

            var polyline = new Polyline
            {
                Points = polyPoints,
                Stroke = accent,
                StrokeThickness = 2,
                StrokeLineJoin = PenLineJoin.Round
            };
            ChartCanvas.Children.Add(polyline);
        }

        // Data point dots with tooltips + X-axis labels (first, middle, last)
        for (var i = 0; i < count; i++)
        {
            var pt = polyPoints[i];
            var rec = items[i];
            var dot = new Ellipse
            {
                Width = 7,
                Height = 7,
                Fill = accent,
                ToolTip = $"{rec.Timestamp.ToLocalTime():HH:mm} — {PathUtil.FormatBytes(rec.UsedBytes)} used ({PathUtil.FormatBytes(rec.FreeBytes)} free)"
            };
            Canvas.SetLeft(dot, pt.X - 3.5);
            Canvas.SetTop(dot, pt.Y - 3.5);
            ChartCanvas.Children.Add(dot);

            var isFirst = i == 0;
            var isLast = i == count - 1;
            var isMid = count >= 4 && i == count / 2;
            if (isFirst || isLast || isMid)
            {
                var xLbl = new TextBlock
                {
                    Text = rec.Timestamp.ToLocalTime().ToString("HH:00"),
                    FontSize = 10,
                    Foreground = textMuted,
                    FontFamily = new FontFamily("Cascadia Mono, Consolas")
                };
                var xPos = isLast ? Math.Max(leftPad, pt.X - 32) : isMid ? pt.X - 16 : pt.X;
                Canvas.SetLeft(xLbl, xPos);
                Canvas.SetTop(xLbl, topPad + plotH + 5);
                ChartCanvas.Children.Add(xLbl);
            }
        }
    }
}
