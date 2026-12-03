using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DesktopSearch;

internal enum HeatmapMetric { Duration, Apps }
internal enum HeatmapRange { Week, Month, Year }

internal sealed class RuntimeHeatmapView : Grid
{
    private static readonly string[] DayNames = ["周一", "周二", "周三", "周四", "周五", "周六", "周日"];

    public void Render(Dictionary<string, DailyUsageRecord> records, HeatmapMetric metric, HeatmapRange range)
    {
        Children.Clear();
        RowDefinitions.Clear();
        ColumnDefinitions.Clear();

        switch (range)
        {
            case HeatmapRange.Week:
                RenderWeekMatrix(records, metric);
                break;
            case HeatmapRange.Month:
                RenderMonthMatrix(records, metric);
                break;
            default:
                RenderYearMatrix(records, metric);
                break;
        }
    }

    // 7 天：7 行（最近 7 天） × 24 列（0时 ~ 23时），与年度统一的圆角小方格矩阵风格
    private void RenderWeekMatrix(Dictionary<string, DailyUsageRecord> records, HeatmapMetric metric)
    {
        const int hours = 24;
        var today = DateOnly.FromDateTime(DateTime.Now);
        var days = Enumerable.Range(0, 7).Select(i => today.AddDays(-6 + i)).ToArray();
        var mutedBrush = TryFindResource("Secondary") as Brush ?? Brushes.Gray;

        RowDefinitions.Add(new RowDefinition { Height = new GridLength(18) });
        for (var r = 0; r < 7; r++)
            RowDefinitions.Add(new RowDefinition { Height = new GridLength(15) });

        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
        for (var c = 0; c < hours; c++)
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        for (var h = 0; h < hours; h += 3)
        {
            var label = new TextBlock
            {
                Text = $"{h}时",
                FontSize = 11,
                Foreground = mutedBrush,
                VerticalAlignment = VerticalAlignment.Center
            };
            SetRow(label, 0);
            SetColumn(label, h + 1);
            SetColumnSpan(label, Math.Min(3, hours - h));
            Children.Add(label);
        }

        var maxVal = metric == HeatmapMetric.Duration ? 60 : 12;
        foreach (var d in days)
        {
            if (records.TryGetValue(d.ToString("yyyy-MM-dd"), out var rec))
            {
                var arr = metric == HeatmapMetric.Duration ? rec.HourlyMinutes : rec.HourlyPeakApps;
                if (arr is not null)
                    foreach (var v in arr)
                        if (v > maxVal) maxVal = v;
            }
        }

        for (var r = 0; r < 7; r++)
        {
            var date = days[r];
            var dow = ((int)date.DayOfWeek + 6) % 7;
            var dayLabel = new TextBlock
            {
                Text = date == today ? "今天" : $"{DayNames[dow]}",
                FontSize = 11,
                Foreground = mutedBrush,
                FontWeight = date == today ? FontWeights.SemiBold : FontWeights.Normal,
                VerticalAlignment = VerticalAlignment.Center
            };
            SetRow(dayLabel, r + 1);
            SetColumn(dayLabel, 0);
            Children.Add(dayLabel);

            records.TryGetValue(date.ToString("yyyy-MM-dd"), out var rec);
            for (var h = 0; h < hours; h++)
            {
                var mins = rec?.HourlyMinutes is { Length: > 0 } hm && h < hm.Length ? hm[h] : 0;
                var apps = rec?.HourlyPeakApps is { Length: > 0 } hp && h < hp.Length ? hp[h] : 0;
                var val = metric == HeatmapMetric.Duration ? mins : apps;
                var level = Level(val, maxVal);
                var tip = $"{date.Year}年{date.Month}月{date.Day}日 {DayNames[dow]} {h:00}:00–{h:00}:59\n" +
                    (mins <= 0 && apps <= 0 ? "无运行记录" : $"活跃：{mins} 分钟 · 峰值 {apps} 个软件");
                AddMatrixCell(r + 1, h + 1, level, tip, height: 12);
            }
        }
    }

    // 月度：本月 1日 ~ 月末（28~31 列） × 8 行（每行 3 小时时段：0时/3时/.../21时）
    private void RenderMonthMatrix(Dictionary<string, DailyUsageRecord> records, HeatmapMetric metric)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var daysInMonth = DateTime.DaysInMonth(today.Year, today.Month);
        const int slots = 8; // 8 × 3h = 24h
        var mutedBrush = TryFindResource("Secondary") as Brush ?? Brushes.Gray;

        RowDefinitions.Add(new RowDefinition { Height = new GridLength(18) });
        for (var r = 0; r < slots; r++)
            RowDefinitions.Add(new RowDefinition { Height = new GridLength(14) });

        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
        for (var d = 0; d < daysInMonth; d++)
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        int[] labeledSlots = [0, 2, 4, 6]; // 0时, 6时, 12时, 18时
        foreach (var s in labeledSlots)
        {
            var label = new TextBlock
            {
                Text = $"{s * 3}时",
                FontSize = 11,
                Foreground = mutedBrush,
                VerticalAlignment = VerticalAlignment.Center
            };
            SetRow(label, s + 1);
            SetColumn(label, 0);
            Children.Add(label);
        }

        for (var d = 1; d <= daysInMonth; d++)
        {
            if (d == 1 || d % 5 == 0 || d == daysInMonth)
            {
                if (d == daysInMonth && daysInMonth - (daysInMonth / 5 * 5) < 2)
                    continue;
                var colLabel = new TextBlock
                {
                    Text = $"{d}日",
                    FontSize = 11,
                    Foreground = mutedBrush,
                    VerticalAlignment = VerticalAlignment.Center
                };
                SetRow(colLabel, 0);
                SetColumn(colLabel, d);
                SetColumnSpan(colLabel, Math.Min(3, daysInMonth - d + 1));
                Children.Add(colLabel);
            }
        }

        var maxVal = metric == HeatmapMetric.Duration ? 180 : 12;
        for (var d = 1; d <= daysInMonth; d++)
        {
            var date = new DateOnly(today.Year, today.Month, d);
            if (!records.TryGetValue(date.ToString("yyyy-MM-dd"), out var rec))
                continue;
            for (var s = 0; s < slots; s++)
            {
                var (mins, apps) = SlotStats(rec, s * 3, 3);
                var v = metric == HeatmapMetric.Duration ? mins : apps;
                if (v > maxVal) maxVal = v;
            }
        }

        for (var d = 1; d <= daysInMonth; d++)
        {
            var date = new DateOnly(today.Year, today.Month, d);
            var dow = ((int)date.DayOfWeek + 6) % 7;
            records.TryGetValue(date.ToString("yyyy-MM-dd"), out var rec);
            for (var s = 0; s < slots; s++)
            {
                var startH = s * 3;
                var endH = startH + 3;
                var (mins, apps) = SlotStats(rec, startH, 3);
                var val = metric == HeatmapMetric.Duration ? mins : apps;
                var level = date > today ? 0 : Level(val, maxVal);
                var tip = $"{date.Year}年{date.Month}月{date.Day}日 {DayNames[dow]} {startH:00}:00–{endH:00}:00\n" +
                    (date > today ? "尚未到达" : mins <= 0 && apps <= 0 ? "无运行记录" : $"活跃：{FormatMinutes(mins)} · 峰值 {apps} 个软件");
                AddMatrixCell(s + 1, d, level, tip, height: 11, future: date > today);
            }
        }
    }

    // 年度：本自然年 1月1日 ~ 12月31日（1月 ~ 12月不重复） × 7 行（周一 ~ 周日）
    private void RenderYearMatrix(Dictionary<string, DailyUsageRecord> records, HeatmapMetric metric)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var year = today.Year;
        var jan1 = new DateOnly(year, 1, 1);
        var dec31 = new DateOnly(year, 12, 31);
        var jan1Dow = ((int)jan1.DayOfWeek + 6) % 7;
        var startMonday = jan1.AddDays(-jan1Dow);
        var totalDays = dec31.DayNumber - startMonday.DayNumber + 1;
        var weeks = (totalDays + 6) / 7;

        RowDefinitions.Add(new RowDefinition { Height = new GridLength(18) });
        for (var r = 0; r < 7; r++)
            RowDefinitions.Add(new RowDefinition { Height = new GridLength(14) });

        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
        for (var c = 0; c < weeks; c++)
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var mutedBrush = TryFindResource("Secondary") as Brush ?? Brushes.Gray;
        int[] labeledRows = [0, 2, 4, 6];
        foreach (var r in labeledRows)
        {
            var label = new TextBlock
            {
                Text = DayNames[r],
                FontSize = 11,
                Foreground = mutedBrush,
                VerticalAlignment = VerticalAlignment.Center
            };
            SetRow(label, r + 1);
            SetColumn(label, 0);
            Children.Add(label);
        }

        var maxVal = metric == HeatmapMetric.Duration ? 480 : 16;
        foreach (var rec in records.Values)
        {
            var v = metric == HeatmapMetric.Duration ? rec.ActiveMinutes : rec.PeakApps;
            if (v > maxVal) maxVal = v;
        }

        var labeledMonths = new HashSet<int>();
        for (var c = 0; c < weeks; c++)
        {
            // Find the first day of this column belonging to the current year to place month label accurately.
            for (var r = 0; r < 7; r++)
            {
                var date = startMonday.AddDays(c * 7 + r);
                if (date.Year == year && date.Day == 1 && labeledMonths.Add(date.Month))
                {
                    var monthLabel = new TextBlock
                    {
                        Text = $"{date.Month}月",
                        FontSize = 11,
                        Foreground = mutedBrush,
                        VerticalAlignment = VerticalAlignment.Center,
                        HorizontalAlignment = HorizontalAlignment.Left,
                        Margin = new Thickness(1, 0, 0, 0)
                    };
                    SetRow(monthLabel, 0);
                    SetColumn(monthLabel, c + 1);
                    SetColumnSpan(monthLabel, Math.Min(4, weeks - c));
                    Children.Add(monthLabel);
                }
            }

            for (var r = 0; r < 7; r++)
            {
                var date = startMonday.AddDays(c * 7 + r);
                if (date.Year != year)
                    continue;
                records.TryGetValue(date.ToString("yyyy-MM-dd"), out var rec);
                var val = rec is null ? 0 : metric == HeatmapMetric.Duration ? rec.ActiveMinutes : rec.PeakApps;
                var level = date > today ? 0 : Level(val, maxVal);
                var tip = FormatDayTooltip(date, r, rec, date > today);
                AddMatrixCell(r + 1, c + 1, level, tip, height: 11, future: date > today);
            }
        }
    }

    private void AddMatrixCell(int row, int col, int level, string tooltip, double height, bool future = false)
    {
        var cell = new Border
        {
            Height = height,
            Margin = new Thickness(1.5),
            CornerRadius = new CornerRadius(2.5),
            BorderThickness = new Thickness(1),
            BorderBrush = Brushes.Transparent,
            Opacity = future ? 0.45 : 1.0,
            SnapsToDevicePixels = true,
            ToolTip = tooltip
        };
        cell.SetResourceReference(Border.BackgroundProperty, $"Heatmap{level}");
        cell.MouseEnter += (_, _) => cell.SetResourceReference(Border.BorderBrushProperty, "Ink");
        cell.MouseLeave += (_, _) => cell.BorderBrush = Brushes.Transparent;
        SetRow(cell, row);
        SetColumn(cell, col);
        Children.Add(cell);
    }

    private static (int Minutes, int PeakApps) SlotStats(DailyUsageRecord? rec, int startHour, int span)
    {
        if (rec is null)
            return (0, 0);
        var mins = 0;
        var peak = 0;
        for (var h = startHour; h < startHour + span && h < 24; h++)
        {
            if (rec.HourlyMinutes is { Length: > 0 } hm && h < hm.Length)
                mins += hm[h];
            if (rec.HourlyPeakApps is { Length: > 0 } hp && h < hp.Length && hp[h] > peak)
                peak = hp[h];
        }
        return (mins, peak);
    }

    private static int Level(int value, int max)
    {
        if (value <= 0)
            return 0;
        var ratio = (double)value / Math.Max(1, max);
        if (ratio < 0.25) return 1;
        if (ratio < 0.50) return 2;
        if (ratio < 0.78) return 3;
        return 4;
    }

    private static string FormatMinutes(int mins)
    {
        var h = mins / 60;
        var m = mins % 60;
        return h > 0 ? $"{h} 小时 {m} 分钟" : $"{m} 分钟";
    }

    private static string FormatDayTooltip(DateOnly date, int dow, DailyUsageRecord? rec, bool future)
    {
        var header = $"{date.Year}年{date.Month}月{date.Day}日 {DayNames[dow]}";
        if (future)
            return $"{header}\n尚未到达";
        if (rec is null || (rec.ActiveMinutes <= 0 && rec.PeakApps <= 0))
            return $"{header}\n无运行记录";
        return $"{header}\n活跃时长：{FormatMinutes(rec.ActiveMinutes)}\n峰值运行：{rec.PeakApps} 个软件";
    }
}
