namespace DiskDetective.Core.Services;

public readonly record struct TreemapRect(double X, double Y, double Width, double Height)
{
    public double Area => Math.Max(0, Width) * Math.Max(0, Height);
}

/// <summary>
/// Implements the Bruls-Huizing-van Wijk squarified treemap layout algorithm.
/// Preserves input order in the returned array; weights &lt;= 0 receive a zero rect.
/// Callers should normally pass items sorted descending by weight for best aspect ratios.
/// </summary>
public static class SquarifiedTreemap
{
    public static IReadOnlyList<TreemapRect> Layout(IReadOnlyList<double> weights, TreemapRect bounds)
    {
        var count = weights.Count;
        var results = new TreemapRect[count];
        if (count == 0 || bounds.Width <= 0 || bounds.Height <= 0)
        {
            return results;
        }

        // Collect positive weights with their original indices.
        var active = new List<(int Index, double Weight)>(count);
        double totalWeight = 0;
        for (var i = 0; i < count; i++)
        {
            var w = weights[i];
            if (double.IsFinite(w) && w > 0)
            {
                active.Add((i, w));
                totalWeight += w;
            }
        }

        if (active.Count == 0 || totalWeight <= 0)
        {
            return results;
        }

        if (active.Count == 1)
        {
            results[active[0].Index] = bounds;
            return results;
        }

        // Scale weights into area units matching bounds.Area.
        var totalArea = bounds.Width * bounds.Height;
        var scale = totalArea / totalWeight;
        var scaled = active.Select(a => (a.Index, Area: a.Weight * scale)).ToList();

        var remaining = bounds;
        var row = new List<(int Index, double Area)>();
        var idx = 0;

        while (idx < scaled.Count)
        {
            var side = Math.Min(remaining.Width, remaining.Height);
            if (side <= 0)
            {
                break;
            }

            var candidate = scaled[idx];
            if (row.Count == 0)
            {
                row.Add(candidate);
                idx++;
                continue;
            }

            var currentWorst = WorstAspectRatio(row, side);
            var newWorst = WorstAspectRatioWith(row, candidate.Area, side);

            if (newWorst <= currentWorst)
            {
                row.Add(candidate);
                idx++;
            }
            else
            {
                remaining = LayoutRow(row, remaining, results);
                row.Clear();
            }
        }

        if (row.Count > 0)
        {
            LayoutRow(row, remaining, results);
        }

        return results;
    }

    private static TreemapRect LayoutRow(List<(int Index, double Area)> row, TreemapRect bounds, TreemapRect[] results)
    {
        double rowArea = 0;
        foreach (var item in row)
        {
            rowArea += item.Area;
        }

        var horizontalStrip = bounds.Width < bounds.Height; // Fill shorter side: horizontal row when taller than wide
        if (horizontalStrip)
        {
            var rowHeight = bounds.Width > 0 ? Math.Min(bounds.Height, rowArea / bounds.Width) : 0;
            var x = bounds.X;
            var maxX = bounds.X + bounds.Width;

            for (var i = 0; i < row.Count; i++)
            {
                var w = i == row.Count - 1
                    ? Math.Max(0, maxX - x)
                    : (rowHeight > 0 ? Math.Min(Math.Max(0, maxX - x), row[i].Area / rowHeight) : 0);

                results[row[i].Index] = new TreemapRect(x, bounds.Y, w, rowHeight);
                x += w;
            }

            return new TreemapRect(bounds.X, bounds.Y + rowHeight, bounds.Width, Math.Max(0, bounds.Height - rowHeight));
        }
        else
        {
            var rowWidth = bounds.Height > 0 ? Math.Min(bounds.Width, rowArea / bounds.Height) : 0;
            var y = bounds.Y;
            var maxY = bounds.Y + bounds.Height;

            for (var i = 0; i < row.Count; i++)
            {
                var h = i == row.Count - 1
                    ? Math.Max(0, maxY - y)
                    : (rowWidth > 0 ? Math.Min(Math.Max(0, maxY - y), row[i].Area / rowWidth) : 0);

                results[row[i].Index] = new TreemapRect(bounds.X, y, rowWidth, h);
                y += h;
            }

            return new TreemapRect(bounds.X + rowWidth, bounds.Y, Math.Max(0, bounds.Width - rowWidth), bounds.Height);
        }
    }

    private static double WorstAspectRatio(List<(int Index, double Area)> row, double sideLength)
    {
        double sum = 0;
        double min = double.MaxValue;
        double max = 0;
        foreach (var item in row)
        {
            sum += item.Area;
            if (item.Area < min) min = item.Area;
            if (item.Area > max) max = item.Area;
        }

        return ComputeWorst(sum, min, max, sideLength);
    }

    private static double WorstAspectRatioWith(List<(int Index, double Area)> row, double extraArea, double sideLength)
    {
        double sum = extraArea;
        double min = extraArea;
        double max = extraArea;
        foreach (var item in row)
        {
            sum += item.Area;
            if (item.Area < min) min = item.Area;
            if (item.Area > max) max = item.Area;
        }

        return ComputeWorst(sum, min, max, sideLength);
    }

    private static double ComputeWorst(double sum, double min, double max, double sideLength)
    {
        if (sum <= 0 || min <= 0 || sideLength <= 0)
        {
            return double.MaxValue;
        }

        var w2 = sideLength * sideLength;
        var s2 = sum * sum;
        return Math.Max((w2 * max) / s2, s2 / (w2 * min));
    }
}
